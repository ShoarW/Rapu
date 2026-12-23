namespace DocSearch.Tests;

/// <summary>
/// Negated facet filters (<see cref="FacetQuery.Exclude"/>, <see cref="FacetFilter.Negate"/>),
/// query-level <c>-term</c> exclusions, and multi-word synonym rules.
/// </summary>
public sealed class ExcludeAndSynonymTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-exsyn-{Guid.NewGuid():N}");

    public ExcludeAndSynonymTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); }
        catch { }
    }

    static DocInput Doc(string id, string title, string text, string? type = null, string? tag = null, double? price = null)
    {
        var d = new DocInput { Id = id, Title = title };
        d.AddChunk(text);
        if (type != null) d.Facets["type"] = type;
        if (tag != null) d.Facets["tag"] = tag;
        if (price.HasValue) d.Facets["price"] = price.Value;
        return d;
    }

    [Fact]
    public void NegatedFacetFilters_ExcludeValuesAndRangesAndWorkInParse()
    {
        string d = Path.Combine(dir, "neg-facet");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([
            Doc("jag-cat",   "Jaguar", "Large spotted wild cat native to the Americas.", "Animal", "Mammal", 0),
            Doc("jag-car",   "Jaguar Cars", "British luxury vehicle manufacturer.", "Company", "Auto", 50000),
            Doc("jag-os",    "Mac OS X Jaguar", "Operating system release by Apple.", "Software", "OS", 129),
            Doc("jag-disam", "Jaguar (disambiguation)", "Jaguar may refer to the animal or car.", "Disambiguation", "Meta", 0),
        ]);
        e.Commit();

        // Exclude type=Company and type=Disambiguation via FacetQuery.Exclude
        var fq = new FacetQuery();
        fq.Exclude("type").Values.AddRange(["Company", "Disambiguation"]);
        fq.Requests.Add(new FacetRequest { Field = "type", Size = 10 });
        var r = e.Read(ix => ix.Search("jaguar", new SearchOptions { Facets = fq }));
        Assert.Equal(2, r.Total);
        Assert.Equal(["jag-cat", "jag-os"], r.Hits.Select(h => h.Id).Order().ToArray());
        // Excluded types must NOT appear in facet counts.
        var types = r.Facets!.Counts[0].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.False(types.ContainsKey("Company"));
        Assert.False(types.ContainsKey("Disambiguation"));
        Assert.Equal(1, types["Animal"]);
        Assert.Equal(1, types["Software"]);

        // Parse exclude= and excludeRange= from query-string lookup
        var parsed = FacetQuery.Parse(k => k switch
        {
            "exclude" => ["type:Disambiguation"],
            "excludeRange" => ["price:100.."],
            _ => [],
        });
        Assert.NotNull(parsed);
        var r2 = e.Read(ix => ix.Search("jaguar", new SearchOptions { Facets = parsed }));
        Assert.Single(r2.Hits);
        Assert.Equal("jag-cat", r2.Hits[0].Id);

        // Positive filter + negated filter on the same field (and cache key must distinguish them!)
        var posOnly = new FacetQuery();
        posOnly.Filter("type").Values.AddRange(["Animal", "Company"]);
        var posAndNeg = new FacetQuery();
        posAndNeg.Filter("type").Values.AddRange(["Animal", "Company"]);
        posAndNeg.Exclude("type").Values.Add("Company");
        Assert.NotEqual(posOnly.Key(), posAndNeg.Key());
        var rPos = e.Read(ix => ix.Search("jaguar", new SearchOptions { Facets = posOnly }));
        var rBoth = e.Read(ix => ix.Search("jaguar", new SearchOptions { Facets = posAndNeg }));
        Assert.Equal(2, rPos.Total);
        Assert.Equal(1, rBoth.Total);
        Assert.Equal("jag-cat", rBoth.Hits[0].Id);
    }

    [Fact]
    public void QueryNegatedTerms_ExcludeMatchingDocsWithoutBreakingHyphensOrNumbers()
    {
        string d = Path.Combine(dir, "neg-term");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([
            Doc("jag-cat",  "Jaguar", "Large spotted wild cat of South America.", "Animal"),
            Doc("jag-car",  "Jaguar Cars", "Luxury British sports cars and sedans.", "Company"),
            Doc("jag-os",   "Mac OS X Jaguar", "Desktop operating system release.", "Software"),
            Doc("usbc",     "Anker USB-C Cable", "Fast charging USB-C cord.", "Cable"),
            Doc("usbc-min", "Mini USB-C Cable", "Compact mini cord.", "Cable"),
            Doc("cold",     "Arctic Winter Jacket", "Rated down to -10 degrees Celsius.", "Apparel"),
        ]);
        e.Commit();

        // "jaguar -car": excludes Jaguar Cars (inflection "cars" also excluded when Fuzzy=true!)
        var r1 = e.Read(ix => ix.Search("jaguar -car"));
        Assert.Equal(2, r1.Total);
        Assert.DoesNotContain(r1.Hits, h => h.Id == "jag-car");

        // Multiple exclusions: "jaguar -car -operating" -> only the wild cat!
        var r2 = e.Read(ix => ix.Search("jaguar -car -operating"));
        Assert.Equal(1, r2.Total);
        Assert.Equal("jag-cat", r2.Hits[0].Id);

        // Hyphen inside word ("usb-c") stays positive, standalone "-mini" excludes mini!
        var r3 = e.Read(ix => ix.Search("usb-c -mini"));
        Assert.Single(r3.Hits);
        Assert.Equal("usbc", r3.Hits[0].Id);

        // Negative number "-10" is NOT treated as an exclusion!
        var r4 = e.Read(ix => ix.Search("-10 degrees"));
        Assert.Single(r4.Hits);
        Assert.Equal("cold", r4.Hits[0].Id);

        // Standalone exclusion without positive terms or user facets returns 0 hits (doesn't browse the whole index).
        var r5 = e.Read(ix => ix.Search("-car"));
        Assert.Empty(r5.Hits);
    }

    [Fact]
    public void MultiWordSynonyms_WorkInAllDirections()
    {
        string d = Path.Combine(dir, "multi-syn");
        var cfg = new SearchConfig
        {
            Synonyms =
            [
                "ice cream, gelato",
                "new york => nyc, big apple",
                "running shoe, athletic sneaker",
                "t shirt, tee",
            ],
        };
        Assert.Empty(cfg.Warnings);

        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue, Config = cfg });
        e.Add([
            Doc("gelato",  "Vanilla Bean Gelato", "Rich Italian vanilla gelato.", "Dessert"),
            Doc("icec",    "Vanilla Ice Cream", "Creamy vanilla ice cream tub.", "Dessert"),
            Doc("nyc",     "Best NYC Pizza", "Thin crust pizza in NYC.", "Food"),
            Doc("ny",      "New York Style Pizza", "Classic New York slice.", "Food"),
            Doc("bigapp",  "Big Apple Pizza Guide", "Top slices across the Big Apple.", "Food"),
            Doc("sneaker", "Aero Athletic Sneaker", "Cushioned athletic sneaker for daily miles.", "Shoes"),
            Doc("runner",  "Trail Running Shoe", "Grippy running shoe for trails.", "Shoes"),
            Doc("tee",     "Organic Cotton Tee", "Soft everyday cotton tee.", "Apparel"),
            Doc("tshirt",  "Heavyweight T Shirt", "Boxy cotton t shirt.", "Apparel"),
        ]);
        e.Commit();

        // 1. Multi -> single ("vanilla ice cream" finds both Ice Cream and Gelato; Ice Cream ranks first!)
        var m2s = e.Read(ix => ix.Search("vanilla ice cream"));
        Assert.Equal(["icec", "gelato"], m2s.Hits.Select(h => h.Id).ToArray());

        // 2. Single -> multi ("vanilla gelato" finds both Gelato and Ice Cream; Gelato ranks first!)
        var s2m = e.Read(ix => ix.Search("vanilla gelato"));
        Assert.Equal(["gelato", "icec"], s2m.Hits.Select(h => h.Id).ToArray());

        // 3. One-way multi -> single + multi ("new york pizza" finds NY, NYC, AND Big Apple; "nyc pizza" does NOT expand back to New York!)
        var oneWay = e.Read(ix => ix.Search("new york pizza"));
        Assert.Contains(oneWay.Hits, h => h.Id == "ny");
        Assert.Contains(oneWay.Hits, h => h.Id == "nyc");
        Assert.Contains(oneWay.Hits, h => h.Id == "bigapp");
        var back = e.Read(ix => ix.Search("nyc pizza"));
        Assert.Equal(1, back.Total);
        Assert.Equal("nyc", back.Hits[0].Id);
        Assert.Equal(2, back.Hits[0].Matched);
        Assert.All(back.Hits.Skip(1), h => Assert.Equal(1, h.Matched)); // partial matches on "pizza" only, no reverse expansion

        // 4. Multi <-> multi ("running shoe" <-> "athletic sneaker")
        var m2m1 = e.Read(ix => ix.Search("running shoe"));
        Assert.Contains(m2m1.Hits, h => h.Id == "runner");
        Assert.Contains(m2m1.Hits, h => h.Id == "sneaker");
        var m2m2 = e.Read(ix => ix.Search("athletic sneaker"));
        Assert.Contains(m2m2.Hits, h => h.Id == "sneaker");
        Assert.Contains(m2m2.Hits, h => h.Id == "runner");

        // 5. "tee" <-> "t shirt"
        var teeHits = e.Read(ix => ix.Search("cotton tee"));
        Assert.Contains(teeHits.Hits, h => h.Id == "tee");
        Assert.Contains(teeHits.Hits, h => h.Id == "tshirt");
    }
}
