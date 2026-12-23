namespace DocSearch.Tests;

/// <summary>
/// Query-time collapsing by a keyword facet field (<see cref="SearchOptions.DistinctField"/> /
/// <see cref="SearchOptions.DistinctMax"/>) for product variants: lexical, multi-segment + live,
/// preferences, exact group-deduped facets, sort, browse, and vector/hybrid search.
/// </summary>
public sealed class DistinctTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-distinct-{Guid.NewGuid():N}");

    public DistinctTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); }
        catch { }
    }

    static DocInput Sku(string id, string title, string text, string? styleId, string? colorId,
        string brand, string color, string size, double price, float[]? vec = null)
    {
        var d = new DocInput { Id = id, Title = title, Vector = vec };
        d.AddChunk(text);
        d.Facets["category"] = "Polo";
        d.Facets["brand"] = brand;
        d.Facets["color"] = color;
        d.Facets["size"] = size;
        d.Facets["price"] = price;
        if (styleId != null) d.Facets["style_id"] = styleId;
        if (colorId != null) d.Facets["color_id"] = colorId;
        return d;
    }

    static float[] Unit(params float[] v)
    {
        double s = 0;
        foreach (float x in v) s += (double)x * x;
        float inv = (float)(1.0 / Math.Sqrt(s));
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = v[i] * inv;
        return r;
    }

    static List<DocInput> ApparelCatalog() =>
    [
        // Style 1 (Lacoste Classic Pique Polo): 3 Red, 3 Navy, 2 Green = 8 SKUs
        Sku("p1-red-s",   "Classic Pique Polo - Red (S)",   "Breathable cotton pique polo shirt in vibrant red.",  "polo-1", "polo-1:red",   "Lacoste",    "Red",   "S", 89, Unit(0.95f, 0.31f, 0, 0)),
        Sku("p1-red-m",   "Classic Pique Polo - Red (M)",   "Breathable cotton pique polo shirt in vibrant red.",  "polo-1", "polo-1:red",   "Lacoste",    "Red",   "M", 89, Unit(0.94f, 0.34f, 0, 0)),
        Sku("p1-red-l",   "Classic Pique Polo - Red (L)",   "Breathable cotton pique polo shirt in vibrant red.",  "polo-1", "polo-1:red",   "Lacoste",    "Red",   "L", 79, Unit(0.93f, 0.36f, 0, 0)),
        Sku("p1-navy-s",  "Classic Pique Polo - Navy (S)",  "Breathable cotton pique polo shirt in classic navy.", "polo-1", "polo-1:navy",  "Lacoste",    "Navy",  "S", 85, Unit(0.60f, 0.80f, 0, 0)),
        Sku("p1-navy-m",  "Classic Pique Polo - Navy (M)",  "Breathable cotton pique polo shirt in classic navy.", "polo-1", "polo-1:navy",  "Lacoste",    "Navy",  "M", 85, Unit(0.59f, 0.81f, 0, 0)),
        Sku("p1-navy-l",  "Classic Pique Polo - Navy (L)",  "Breathable cotton pique polo shirt in classic navy.", "polo-1", "polo-1:navy",  "Lacoste",    "Navy",  "L", 85, Unit(0.58f, 0.81f, 0, 0)),
        Sku("p1-green-m", "Classic Pique Polo - Green (M)", "Breathable cotton pique polo shirt in forest green.", "polo-1", "polo-1:green", "Lacoste",    "Green", "M", 95, Unit(0.40f, 0.91f, 0, 0)),
        Sku("p1-green-l", "Classic Pique Polo - Green (L)", "Breathable cotton pique polo shirt in forest green.", "polo-1", "polo-1:green", "Lacoste",    "Green", "L", 95, Unit(0.39f, 0.92f, 0, 0)),

        // Style 2 (Icebreaker Merino Polo): 2 Red (M, L), 2 Black (S, M) = 4 SKUs
        Sku("p2-red-m",   "Merino Everyday Polo - Red (M)",   "Lightweight merino wool polo shirt in crimson red.", "polo-2", "polo-2:red",   "Icebreaker", "Red",   "M", 110, Unit(0.90f, 0.43f, 0, 0)),
        Sku("p2-red-l",   "Merino Everyday Polo - Red (L)",   "Lightweight merino wool polo shirt in crimson red.", "polo-2", "polo-2:red",   "Icebreaker", "Red",   "L", 105, Unit(0.89f, 0.45f, 0, 0)),
        Sku("p2-blk-s",   "Merino Everyday Polo - Black (S)", "Lightweight merino wool polo shirt in jet black.",   "polo-2", "polo-2:black", "Icebreaker", "Black", "S", 120, Unit(0.20f, 0.98f, 0, 0)),
        Sku("p2-blk-m",   "Merino Everyday Polo - Black (M)", "Lightweight merino wool polo shirt in jet black.",   "polo-2", "polo-2:black", "Icebreaker", "Black", "M", 120, Unit(0.19f, 0.98f, 0, 0)),

        // Standalone doc with no style_id (singleton)
        Sku("gift-polo",  "Polo Club Gift Card", "Digital gift card for polo shirts and apparel.", null, null, "Store", "White", "OneSize", 50, Unit(0, 0, 1, 0)),
    ];

    [Fact]
    public void RedPolo_CollapsesByStyleOrColorAndSupportsShowingAllVariants()
    {
        string d = Path.Combine(dir, "basic");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add(ApparelCatalog());
        e.Commit();

        // 1. General query collapsed by style_id (max 1): 2 styles + 1 singleton = 3 hits.
        var byStyle = e.Read(ix => ix.Search("polo", new SearchOptions { DistinctField = "style_id", DistinctMax = 1, Limit = 10 }));
        Assert.Equal(3, byStyle.Total);
        Assert.Equal(3, byStyle.Hits.Count);
        var p1 = byStyle.Hits.Single(h => h.Id.StartsWith("p1-"));
        var p2 = byStyle.Hits.Single(h => h.Id.StartsWith("p2-"));
        var gift = byStyle.Hits.Single(h => h.Id == "gift-polo");
        Assert.Equal(8, p1.GroupTotal);
        Assert.Equal(4, p2.GroupTotal);
        Assert.Equal(1, gift.GroupTotal);

        // 2. "red polo" collapsed by style_id: Red variant wins for BOTH styles (2 full matches, plus partial gift-polo behind them)!
        var redByStyle = e.Read(ix => ix.Search("red polo", new SearchOptions { DistinctField = "style_id", DistinctMax = 1, Limit = 10 }));
        Assert.Equal(2, redByStyle.Total);
        var fullRed = redByStyle.Hits.Take(2).ToList();
        Assert.All(fullRed, h => { Assert.Equal(2, h.Matched); Assert.Contains("-red-", h.Id); });
        Assert.Equal(3, fullRed.Single(h => h.Id.StartsWith("p1-")).GroupTotal);
        Assert.Equal(2, fullRed.Single(h => h.Id.StartsWith("p2-")).GroupTotal);
        if (redByStyle.Hits.Count > 2) Assert.Equal(1, redByStyle.Hits[2].Matched);

        // 3. Collapsed by color_id: shows every colour-way (5 colour-ways + 1 singleton = 6), zero duplicate sizes!
        var byColor = e.Read(ix => ix.Search("polo", new SearchOptions { DistinctField = "color_id", DistinctMax = 1, Limit = 10 }));
        Assert.Equal(6, byColor.Total);
        Assert.Equal(6, byColor.Hits.Count);

        // 4. DistinctMax = 2 by style_id: up to 2 variants per style (2 + 2 + 1 = 5).
        var maxTwo = e.Read(ix => ix.Search("polo", new SearchOptions { DistinctField = "style_id", DistinctMax = 2, Limit = 10 }));
        Assert.Equal(3, maxTwo.Total);
        Assert.Equal(5, maxTwo.Hits.Count);
        Assert.Equal(2, maxTwo.Hits.Count(h => h.Id.StartsWith("p1-")));
        Assert.Equal(2, maxTwo.Hits.Count(h => h.Id.StartsWith("p2-")));

        // 5. DistinctField = null: shows ALL 13 matching SKUs.
        var allVariants = e.Read(ix => ix.Search("polo", new SearchOptions { Limit = 20 }));
        Assert.Equal(13, allVariants.Total);
        Assert.Equal(13, allVariants.Hits.Count);
        Assert.All(allVariants.Hits, h => Assert.Equal(0, h.GroupTotal));

        // 6. Exact cross-variant filtering: Red + Size S matches ONLY polo-1 (polo-2 has Red only in M/L and S only in Black).
        var fq = new FacetQuery
        {
            Filters =
            [
                new FacetFilter { Field = "color", Values = ["Red"] },
                new FacetFilter { Field = "size", Values = ["S"] },
            ],
        };
        var exactVar = e.Read(ix => ix.Search("polo", new SearchOptions { Facets = fq, DistinctField = "style_id", Limit = 10 }));
        Assert.Equal(1, exactVar.Total);
        Assert.Single(exactVar.Hits);
        Assert.Equal("p1-red-s", exactVar.Hits[0].Id);
        Assert.Equal(1, exactVar.Hits[0].GroupTotal);
    }

    [Fact]
    public void Distinct_DeduplicatesFacetCountsByGroupAndHonorsSelfFilter()
    {
        string d = Path.Combine(dir, "facets");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add(ApparelCatalog());
        e.Commit();

        // Unfiltered facet counts over "polo" with distinct=style_id:
        //   brand: Lacoste=1 (8 SKUs -> 1 style), Icebreaker=1 (4 SKUs -> 1 style), Store=1
        //   color: Red=2 (both styles have Red), Navy=1, Green=1, Black=1, White=1
        var fq = new FacetQuery
        {
            Requests =
            [
                new FacetRequest { Field = "brand", Size = 10 },
                new FacetRequest { Field = "color", Size = 10 },
                new FacetRequest { Field = "price" },
            ],
        };
        var r = e.Read(ix => ix.Search("polo", new SearchOptions { Facets = fq, DistinctField = "style_id", Limit = 10 }));
        Assert.Equal(3, r.Total);
        var brands = r.Facets!.Counts[0].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.Equal(1, brands["Lacoste"]);
        Assert.Equal(1, brands["Icebreaker"]);
        Assert.Equal(1, brands["Store"]);
        var colors = r.Facets.Counts[1].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.Equal(2, colors["Red"]);
        Assert.Equal(1, colors["Navy"]);
        Assert.Equal(1, colors["Green"]);
        Assert.Equal(1, colors["Black"]);
        Assert.Equal(3, r.Facets.Counts[2].NumDocs);
        Assert.Equal(50, r.Facets.Counts[2].Min);
        Assert.Equal(120, r.Facets.Counts[2].Max);

        // Multi-select filter on color=Navy: hits & brand narrow to Lacoste (1), while color still counts all 5 colours!
        var fqFiltered = new FacetQuery
        {
            Filters = [new FacetFilter { Field = "color", Values = ["Navy"] }],
            Requests =
            [
                new FacetRequest { Field = "brand", Size = 10 },
                new FacetRequest { Field = "color", Size = 10 },
            ],
        };
        var rf = e.Read(ix => ix.Search("polo", new SearchOptions { Facets = fqFiltered, DistinctField = "style_id", Limit = 10 }));
        Assert.Equal(1, rf.Total);
        Assert.Single(rf.Hits);
        Assert.Equal(3, rf.Hits[0].GroupTotal); // 3 Navy SKUs in polo-1
        var fBrands = rf.Facets!.Counts[0].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.Single(fBrands);
        Assert.Equal(1, fBrands["Lacoste"]);
        var fColors = rf.Facets.Counts[1].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.Equal(2, fColors["Red"]);
        Assert.Equal(1, fColors["Navy"]);
    }

    [Fact]
    public void Distinct_CollapsesAcrossMultipleFrozenSegmentsAndLiveSegment()
    {
        string d = Path.Combine(dir, "multiseg");
        var docs = ApparelCatalog();
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000 });
        // Spread polo-1 and polo-2 variants across 2 frozen segments + 1 live segment!
        e.Add([docs[0], docs[3], docs[8]]);           // seg 1: p1-red-s, p1-navy-s, p2-red-m
        e.Commit();
        e.Add([docs[1], docs[4], docs[6], docs[9]]);  // seg 2: p1-red-m, p1-navy-m, p1-green-m, p2-red-l
        e.Commit();
        e.Add([docs[2], docs[5], docs[7], docs[10], docs[11], docs[12]]); // live segment

        var fq = new FacetQuery { Requests = [new FacetRequest { Field = "color", Size = 10 }] };
        var r = e.Read(ix => ix.Search("polo", new SearchOptions { Facets = fq, DistinctField = "style_id", Limit = 10 }));
        Assert.Equal(3, r.Total);
        Assert.Equal(3, r.Hits.Count);
        Assert.Equal(8, r.Hits.Single(h => h.Id.StartsWith("p1-")).GroupTotal);
        Assert.Equal(4, r.Hits.Single(h => h.Id.StartsWith("p2-")).GroupTotal);
        Assert.Equal(1, r.Hits.Single(h => h.Id == "gift-polo").GroupTotal);
        var colors = r.Facets!.Counts[0].Values.ToDictionary(x => x.Value, x => x.Count);
        Assert.Equal(2, colors["Red"]);
        Assert.Equal(1, colors["Navy"]);
    }

    [Fact]
    public void Distinct_WorksWithSortBrowseVectorHybridAndPreferences()
    {
        string d = Path.Combine(dir, "modes");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add(ApparelCatalog());
        e.Commit();

        // 1. Sort by price:asc picks the CHEAPEST variant of each style!
        //    gift-polo ($50), p1-red-l ($79), p2-red-l ($105).
        var sorted = e.Read(ix => ix.Search("polo", new SearchOptions
        {
            Sort = new SortSpec("price", Desc: false),
            DistinctField = "style_id",
            Limit = 10,
        }));
        Assert.Equal("sorted", sorted.Path);
        Assert.Equal(3, sorted.Total);
        Assert.Equal(["gift-polo", "p1-red-l", "p2-red-l"], sorted.Hits.Select(h => h.Id).ToArray());
        Assert.Equal(8, sorted.Hits[1].GroupTotal);
        Assert.Equal(4, sorted.Hits[2].GroupTotal);

        // 2. Browse mode (empty query + facet filter + distinct)
        var browseFq = new FacetQuery
        {
            Filters = [new FacetFilter { Field = "category", Values = ["Polo"] }],
            Requests = [new FacetRequest { Field = "brand", Size = 10 }],
        };
        var browsed = e.Read(ix => ix.Search("", new SearchOptions { Facets = browseFq, DistinctField = "style_id", Limit = 10 }));
        Assert.Equal("browse", browsed.Path);
        Assert.Equal(3, browsed.Total);
        Assert.Equal(3, browsed.Hits.Count);
        Assert.Equal(1, browsed.Facets!.Counts[0].Values.Single(v => v.Value == "Lacoste").Count);

        // 3. Pure vector search with distinct: 3 Red SKUs of polo-1 don't crowd out polo-2!
        var vec = e.Read(ix => ix.Search("", new SearchOptions
        {
            Vector = Unit(0.95f, 0.31f, 0, 0),
            DistinctField = "style_id",
            Limit = 2,
        }));
        Assert.Equal("vector", vec.Path);
        Assert.Equal(3, vec.Total);
        Assert.Equal(2, vec.Hits.Count);
        Assert.StartsWith("p1-red-", vec.Hits[0].Id);
        Assert.StartsWith("p2-red-", vec.Hits[1].Id);

        // 4. Hybrid search with distinct on a conceptual query ("summer shirt")
        var hyb = e.Read(ix => ix.Search("summer shirt", new SearchOptions
        {
            Vector = Unit(0.95f, 0.31f, 0, 0),
            HybridWeight = 0.5,
            DistinctField = "style_id",
            Limit = 2,
        }));
        Assert.Equal("hybrid", hyb.Path);
        Assert.Equal(2, hyb.Hits.Count);
        Assert.StartsWith("p1-red-", hyb.Hits[0].Id);
        Assert.StartsWith("p2-red-", hyb.Hits[1].Id);

        // 5. Preferences promote a specific colour variant to win its style group!
        var pref = e.Read(ix => ix.Search("polo", new SearchOptions
        {
            DistinctField = "style_id",
            Prefer = [new Preference("color", "Green", 20)],
            Limit = 10,
        }));
        var p1Pref = pref.Hits.Single(h => h.Id.StartsWith("p1-"));
        Assert.Contains("-green-", p1Pref.Id);
    }
}
