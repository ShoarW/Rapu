namespace DocSearch.Tests;

/// <summary>search.json "categoryMatch": a query naming a category puts the products in it first, exactly.</summary>
public sealed class CategoryMatchTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
    readonly RapuEngine e;

    const string Config = """
        {
          "fields": { "title": 2.5, "body": 1.0 },
          "categoryMatch": { "fields": ["shelf", "section"], "weight": 1000 }
        }
        """;

    public CategoryMatchTests()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "search.json"), Config);
        e = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        var docs = new List<DocInput>();
        // Accessories say "laptop" over and over: on text alone they all beat the laptops.
        for (int i = 0; i < 40; i++)
            docs.Add(Doc($"acc{i}", $"Laptop Sleeve {i} for Laptop, Laptop Case, Laptop Bag", "Electronics › Laptop Accessories", null,
                "A laptop sleeve for your laptop. Fits every laptop."));
        docs.Add(Doc("lap1", "Acme Notebook 15 inch laptop computer", "Electronics › Computers", "Electronics › Computers › Traditional Laptops",
            "Fast and light."));
        docs.Add(Doc("lap2", "Zeta 2-in-1 laptop with touch screen", "Electronics › Computers", "Electronics › Computers › 2 in 1 Laptops",
            "Folds into a tablet."));
        docs.Add(Doc("bag", "Laptop shoulder bag", "Electronics › Laptop & Messenger Bags", null, "Carries a laptop."));
        docs.Add(Doc("strap", "Camera strap for camera, camera neck strap", "Electronics › Camera & Photo", null, "Fits any camera."));
        docs.Add(Doc("cam", "Pixel 20MP digital camera", "Electronics › Camera & Photo", "Electronics › Camera & Photo › Digital Cameras", "Zoom."));
        docs.Add(Doc("tv", "Crisp 55 inch smart tv", "Electronics › LED & LCD TVs", null, "A television."));
        for (int i = 0; i < 20; i++)
            docs.Add(Doc($"ant{i}", $"TV antenna {i} for tv, tv antenna, indoor tv", "Electronics › TV Antennas", null, "Free tv channels for any tv."));
        e.Add(docs);
        e.Commit(); // frozen (a segment on disk), then more in the live segment
        e.Add([Doc("lap3", "Brand new budget laptop", "Electronics › Computers", "Electronics › Computers › Traditional Laptops", "Cheap."),
            Doc("lap4", "Acme budget laptop", "Electronics › Computers", "Electronics › Computers › Laptops", "Also cheap.")]);
    }

    public void Dispose()
    {
        e.Dispose();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    static DocInput Doc(string id, string title, string shelf, string? section, string text)
    {
        string facets = section == null ? $"{{\"shelf\":\"{shelf}\"}}" : $"{{\"shelf\":\"{shelf}\",\"section\":\"{section}\"}}";
        var d = new DocInput { Id = id, Title = title, FacetsJson = facets };
        d.Chunks.Add((text, null));
        return d;
    }

    List<string> Ids(string q, SearchOptions? o = null) =>
        e.Current.Search(q, o ?? new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList();

    [Theory]
    [InlineData("laptop")]
    [InlineData("Laptop")]
    public void NamedCategoryComesFirst(string q)
    {
        var ids = Ids(q);
        // All four laptops (two only in the live segment), though 40 sleeves score higher on text alone.
        Assert.Equal(["lap1", "lap2", "lap3", "lap4"], ids.Take(4).Order());
        // "Laptop & Messenger Bags" is about bags; "Laptop Accessories" about accessories.
        Assert.DoesNotContain("bag", ids.Take(4));
    }

    [Fact]
    public void ListedNamesShareTheHeadWord()
    {
        Assert.Equal("tv", Ids("tv")[0]); // "LED & LCD TVs": LED TVs, LCD TVs
        Assert.Equal("tv", Ids("led tv")[0]);
    }

    [Fact]
    public void OnlyTheMostSpecificCategory()
    {
        // "Camera & Photo" names "camera" too, but holds "Digital Cameras": only the latter counts.
        var ids = Ids("camera");
        Assert.Equal("cam", ids[0]);
        Assert.Equal("strap", ids[1]);
    }

    [Fact]
    public void QueryEndingWithACategoryName()
    {
        // Ends with a whole category name ("Laptops"): lap4 first; lap3 matches both words too, in "Traditional Laptops".
        var ids = Ids("budget laptop");
        Assert.Equal("lap4", ids[0]);
        Assert.Equal("lap3", ids[1]);
    }

    [Fact]
    public void OtherQueriesRankAsBefore()
    {
        Assert.StartsWith("acc", Ids("laptop sleeve")[0]);
        Assert.StartsWith("ant", Ids("tv antenna")[0]);
    }

    [Fact]
    public void UserFiltersStillApply()
    {
        var f = new FacetQuery();
        f.Filters.Add(new FacetFilter { Field = "section", Values = ["Electronics › Computers › 2 in 1 Laptops"] });
        Assert.Equal(["lap2"], Ids("laptop", new SearchOptions { Cache = false, Facets = f }));
        var g = new FacetQuery();
        g.Filters.Add(new FacetFilter { Field = "shelf", Values = ["Electronics › Laptop Accessories"] });
        Assert.All(Ids("laptop", new SearchOptions { Cache = false, Facets = g }), id => Assert.StartsWith("acc", id));
    }

    [Theory]
    [InlineData("laptop")]
    [InlineData("tv")]
    [InlineData("laptpo")] // typo: the category comes from the correction
    public void FastEqualsExhaustive(string q)
    {
        foreach (int limit in new[] { 3, 10, 30 })
        {
            var fast = Ids(q, new SearchOptions { Cache = false, Limit = limit });
            var full = Ids(q, new SearchOptions { Cache = false, Limit = limit, Exhaustive = true });
            Assert.Equal(full, fast);
        }
    }

    /// <summary>
    /// Against ranking every match plainly, then adding the weight to each doc in a named category (full
    /// evaluation both ways: this checks the merge; FastEqualsExhaustive checks the fast path).
    /// </summary>
    [Theory]
    [InlineData("laptop")]
    [InlineData("camera")]
    [InlineData("tv")]
    [InlineData("budget laptop")]
    [InlineData("laptop sleeve")]
    [InlineData("acme")]
    public void SameAsBoostingEveryMatch(string q)
    {
        var ix = e.Current;
        var keep = ix.Config;
        const string Bare = """{ "titleMatch": { "weight": 0 }, "phrase": { "weight": 0 }""";
        try
        {
            ix.Config = SearchConfig.Parse(Bare + "}");
            var all = ix.Search(q, new SearchOptions { Cache = false, Limit = 1000, Exhaustive = true }).Hits;
            ix.Config = SearchConfig.Parse(Bare + """, "categoryMatch": { "fields": ["shelf", "section"], "weight": 1000 } }""");
            var plan = CategoryMatch.Match(q, ix.Segments.ToArray(), ix.Config);
            var inside = plan != null ? new CategoryMatch.Members(plan) : null;
            var want = all.Select(h => h.Rank + (inside?.Has(h.Seg, (int)h.Seg.ChunkDoc[h.Chunk]) == true ? 1000 : 0)).OrderDescending().ToList();
            foreach (int limit in new[] { 1, 3, 10 })
            {
                var got = ix.Search(q, new SearchOptions { Cache = false, Limit = limit, Exhaustive = true }).Hits.Select(h => h.Rank);
                Assert.Equal(want.Take(limit).Select(x => Math.Round(x, 3)), got.Select(x => Math.Round(x, 3)));
            }
        }
        finally
        {
            ix.Config = keep;
        }
    }

    [Theory]
    [InlineData("LED & LCD TVs", "led tv|lcd tv")]
    [InlineData("Laptop & Messenger Bags", "laptop bag|messenger bag")]
    [InlineData("Vacuums & Floor Care", "vacuum|floor care")]
    [InlineData("Coffee & Espresso Machine Parts & Accessories", "coffee part|espresso machine part|accessory")]
    [InlineData("Coffee, Tea & Espresso", "coffee|tea|espresso")]
    [InlineData("Glasses", "glass")]
    public void SplitsNames(string leaf, string want) =>
        Assert.Equal(want, string.Join('|', CategoryMatch.Split(leaf).Select(w => string.Join(' ', w))));

    [Fact]
    public void ProductPrecisionBeatsAccessories()
    {
        var mem = new MemoryStorage("precision");
        var cfg = new SearchConfig
        {
            CategoryFields = ["aisle", "shelf", "section"],
            CategoryWeight = 1000,
        };
        using var eng = RapuEngine.Open(mem, new RapuEngine.Options { FreezeChunks = int.MaxValue, Config = cfg });
        static DocInput P(string id, string title, string aisle, string? shelf, string? section, string text)
        {
            var d = new DocInput { Id = id, Title = title };
            d.Facets["aisle"] = aisle;
            if (shelf != null) d.Facets["shelf"] = shelf;
            if (section != null) d.Facets["section"] = section;
            return d.AddChunk(text);
        }
        eng.Add([
            // iPhone vs stuffed screen protectors & cases
            P("sp1", "JETech Screen Protector for iPhone 11, iPhone 12, iPhone 13, iPhone 14",
                "Cell Phones & Accessories › Accessories", "Cell Phones & Accessories › Accessories › Screen Protectors", null,
                "Tempered glass screen protector for iPhone 11 iPhone 12 iPhone 13 iPhone 14."),
            P("case1", "Miracase iPhone 14 Case, iPhone 13 Case Silicone Cover",
                "Cell Phones & Accessories › Cases, Holsters & Sleeves", "Cell Phones & Accessories › Cases, Holsters & Sleeves › Basic Cases", null,
                "Silicone case for iPhone 14 and iPhone 13."),
            P("ph1", "Apple iPhone 14, 128GB, Blue - Unlocked",
                "Cell Phones & Accessories › Cell Phones", null, null,
                "Smartphone with 128GB storage."),
            // Air Fryer vs mis-categorized Air Fryer Liners inside the SAME Air Fryers category
            P("liner1", "2Pcs Silicone Air Fryer Liners 8.5 inch Reusable Air Fryer Pot",
                "Home & Kitchen › Small Appliances", "Home & Kitchen › Small Appliances › Air Fryers", null,
                "Silicone air fryer liners and air fryer basket pot."),
            P("rack1", "Air Fryer Rack for Ninja Air Fryer",
                "Home & Kitchen › Small Appliances", "Home & Kitchen › Small Appliances › Air Fryers", null,
                "Stainless rack for air fryer."),
            P("fryer1", "Gotham Steel 4 Qt Air Fryer, Small Air Fryer with Nonstick Basket",
                "Home & Kitchen › Small Appliances", "Home & Kitchen › Small Appliances › Air Fryers", null,
                "Compact 4 quart air fryer."),
            // Smart TV vs TV remote & antenna (multi-word query + multi-word leaf "LED & LCD TVs")
            P("rem1", "Universal Smart TV Remote Control for Samsung Smart TV, LED LCD",
                "Electronics › Television & Video", "Electronics › Television & Video › Accessories", "Electronics › Television & Video › Accessories › Remote Controls",
                "Replacement remote for smart tv."),
            P("tv1", "TCL 32-Inch 720p Roku Smart LED TV",
                "Electronics › Television & Video", "Electronics › Television & Video › Televisions", "Electronics › Television & Video › Televisions › LED & LCD TVs",
                "Smart television with Roku."),
            // iPad vs Keyboards › iPad ancestor trap
            P("kb1", "ZAGG Bluetooth Keyboard for iPad 2/3/4",
                "Electronics › Tablet Keyboards, Stands, & Styluses", "Electronics › Tablet Keyboards, Stands, & Styluses › Keyboards", "Electronics › Tablet Keyboards, Stands, & Styluses › Keyboards › iPad",
                "Keyboard case for iPad."),
            P("ipad1", "Apple iPad 10.2-inch WiFi 64GB",
                "Electronics › Computers & Accessories", "Electronics › Computers & Accessories › Tablets", null,
                "Tablet computer."),
            // Battery vs mixed umbrella aisle "Household Batteries, Chargers & Accessories"
            P("org1", "Battery Daddy Battery Organizer Storage Case with Tester",
                "Electronics › Household Batteries, Chargers & Accessories", "Electronics › Household Batteries, Chargers & Accessories › Battery Storage Containers", null,
                "Stores 180 batteries."),
            P("bat1", "Duracell AA Alkaline Battery, 24 Count",
                "Electronics › Household Batteries, Chargers & Accessories", "Electronics › Household Batteries, Chargers & Accessories › Household Batteries", null,
                "Long lasting AA batteries."),
        ]);
        eng.Commit();

        List<string> Top(string q) => eng.Read(ix => ix.Search(q, new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList());

        Assert.Equal("ph1", Top("iphone")[0]);
        Assert.Equal("ph1", Top("iphone 14")[0]);
        Assert.Equal("case1", Top("iphone case")[0]);
        Assert.Equal("fryer1", Top("air fryer")[0]);
        Assert.Equal("liner1", Top("air fryer liner")[0]);
        Assert.Equal("tv1", Top("smart tv")[0]);
        Assert.Equal("ipad1", Top("ipad")[0]);
        Assert.Equal("bat1", Top("battery")[0]);
    }
}
