namespace DocSearch.Tests;

/// <summary>
/// Recall improvements: possessive 's normalization, singular/plural folding, data-driven compound
/// splitting and joining, and overwhelming 1-edit typo auto-correction on noisy corpora.
/// </summary>
public sealed class RecallTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-recall-{Guid.NewGuid():N}");
    readonly RapuEngine e;

    public RecallTests()
    {
        Directory.CreateDirectory(dir);
        e = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        var docs = new List<DocInput>
        {
            // Possessives & singular/plural
            Doc("brooks", "Brooks Men's Ghost 14 Neutral Running Shoe", "Cushioned neutral running shoe."),
            Doc("nb", "New Balance Men Running Shoes", "Lightweight road running shoes for men."),
            Doc("mens_no_ap", "Mens Trail Running Shoes", "Durable trail shoe."),
            Doc("bat1", "Duracell AA Alkaline Battery, 24 Pack", "Long lasting battery."),
            Doc("bat2", "Energizer AAA Batteries, 16 Count", "Household batteries."),
            Doc("cookie1", "Chocolate Chip Cookie Mix", "Fresh baked cookie."),
            Doc("knife1", "Chef's Knife 8 Inch Stainless Steel", "Sharp kitchen knife."),
            // Compounds ("air fryer" <-> "airfryer", "usb-c" <-> "usbc", "t-shirt" <-> "tshirt")
            Doc("af1", "Philips Premium Airfryer XXL", "Rapid air technology airfryer."),
            Doc("af2", "GoWISE Digital Air Fryer 5.8 Qt", "Electric air fryer oven."),
            Doc("af3", "DASH Compact Air Fryer", "Small air fryer for healthy cooking."),
            Doc("af4", "Ninja DualZone Air Fryer", "Two-basket air fryer."),
            Doc("usbc1", "Anker USB-C to HDMI Cable 6ft", "4K USB-C video adapter."),
            Doc("usbc2", "CableCreation USB C to HDMI Adapter", "Braided USB C cable."),
            Doc("usbc3", "uni USBC to HDMI Cord", "Compact usbc connector."),
            // Non-compound control: "carpet" must NOT split into "car pet"
            Doc("carpet1", "Plush Shag Area Carpet 5x7", "Soft living room carpet."),
            Doc("car1", "Car Seat Cover for Pet Dogs", "Waterproof pet hammock."),
            Doc("car2", "Car Vacuum Cleaner", "Portable car cleaner."),
            Doc("pet1", "Pet Grooming Brush", "Dog and cat brush."),
        };
        // Noise corpus for smart fuzzy auto-correction: 220 real "iphone" docs + 1 dirty body typo "ipone".
        for (int i = 0; i < 220; i++)
            docs.Add(Doc($"ip{i}", $"Apple iPhone {11 + (i % 4)} Smartphone", "Unlocked Apple iPhone mobile phone."));
        docs.Add(Doc("typo_bag", "Leather Crossbody Purse", "Large purse fits wallet and ipone easily."));
        // Rare real word ("jeshua" in title) vs common neighbour ("joshua"): must NOT auto-override as-typed.
        for (int i = 0; i < 40; i++)
            docs.Add(Doc($"josh{i}", $"Joshua Tree Guide {i}", "National park hiking book."));
        docs.Add(Doc("jeshua1", "Jeshua Historical Biography", "Study of Jeshua in ancient texts."));

        e.Add(docs);
        e.Commit();
        e.WaitForVocab();
    }

    public void Dispose()
    {
        e.Dispose();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    static DocInput Doc(string id, string title, string text) => new DocInput { Id = id, Title = title }.AddChunk(text);

    SearchResult S(string q, SearchOptions? o = null) => e.Read(ix => ix.Search(q, o ?? new SearchOptions { Cache = false }));
    List<string> Ids(string q, SearchOptions? o = null) => S(q, o).Hits.Select(h => h.Id).ToList();

    [Fact]
    public void PossessiveApostropheNormalized()
    {
        Assert.Equal(["men", "running", "shoes"], Tokenizer.Tokenize("Men's Running Shoes"));
        Assert.Equal(["chef", "knife"], Tokenizer.Tokenize("Chef’s Knife"));

        // "men's running shoes", "men running shoes", and "mens running shoes" all find all three shoes.
        foreach (var q in new[] { "men's running shoes", "men running shoes", "mens running shoes" })
        {
            var ids = Ids(q);
            Assert.Contains("brooks", ids);
            Assert.Contains("nb", ids);
            Assert.Contains("mens_no_ap", ids);
        }
    }

    [Fact]
    public void SingularPluralInflectionsMatchBothWays()
    {
        // Plural query finds singular doc (even with Prefix = false)
        var shoes = Ids("running shoes", new SearchOptions { Cache = false, Prefix = false });
        Assert.Contains("brooks", shoes);
        Assert.Contains("nb", shoes);

        // -ies <-> -y ("batteries" <-> "battery") and -ies <-> -ie ("cookies" -> "cookie") and -ves <-> -fe ("knives" -> "knife")
        var bats = Ids("batteries", new SearchOptions { Cache = false, Prefix = false });
        Assert.Contains("bat1", bats);
        Assert.Contains("bat2", bats);

        var bat = Ids("battery", new SearchOptions { Cache = false, Prefix = false });
        Assert.Contains("bat1", bat);
        Assert.Contains("bat2", bat);

        Assert.Contains("cookie1", Ids("cookies", new SearchOptions { Cache = false, Prefix = false }));
        Assert.Contains("knife1", Ids("knives", new SearchOptions { Cache = false, Prefix = false }));

        // Fuzzy = false remains strict literal matching.
        var strict = Ids("batteries", new SearchOptions { Cache = false, Prefix = false, Fuzzy = false });
        Assert.Equal(["bat2"], strict);
    }

    [Fact]
    public void CompoundSplittingAndJoining()
    {
        // "air fryer" finds "Philips Premium Airfryer XXL" too.
        var af = Ids("air fryer");
        Assert.Contains("af1", af);
        Assert.Contains("af2", af);

        // "airfryer" splits to "air fryer" + joins "airfryer", finding all four.
        var afJoined = Ids("airfryer");
        Assert.Contains("af1", afJoined);
        Assert.Contains("af2", afJoined);
        Assert.Contains("af3", afJoined);
        Assert.Contains("af4", afJoined);

        // "usbc to hdmi" finds "USB-C to HDMI" and vice versa.
        var usbc = Ids("usbc to hdmi");
        Assert.Contains("usbc1", usbc);
        Assert.Contains("usbc2", usbc);
        Assert.Contains("usbc3", usbc);

        // Non-compound "carpet" must not match "Car Seat Cover for Pet Dogs".
        var carpet = Ids("carpet");
        Assert.Equal(["carpet1"], carpet);
    }

    [Fact]
    public void OverwhelmingTypoAutoCorrectsEvenWithBodyHits()
    {
        // Even with Limit = 1 (so pass 1's 1 dirty body hit "typo_bag" fills the page),
        // "ipone" (1 body hit, 0 title hits) vs "iphone" (220 docs, 220x ratio) auto-corrects to "iphone".
        var r = S("ipone", new SearchOptions { Cache = false, Limit = 1 });
        Assert.Equal("iphone", r.Corrections["ipone"]);
        Assert.StartsWith("ip", r.Hits[0].Id);

        // A rare real name present in a title with moderate ratio ("jeshua" vs 40x "joshua") stays as-typed.
        var j = S("jeshua", new SearchOptions { Cache = false, Limit = 1 });
        Assert.Equal("jeshua1", j.Hits[0].Id);
    }
}
