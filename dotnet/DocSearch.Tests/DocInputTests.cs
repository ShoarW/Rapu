using System.Text.Json.Nodes;

namespace DocSearch.Tests;

/// <summary>Documents built in code: typed facets, meta, aliases and chunk locations, against the JSON forms.</summary>
public sealed class DocInputTests
{
    static DocInput Typed(string id, string title, string brand, double price, params string[] colors)
    {
        var d = new DocInput { Id = id, Title = title, Facets = { ["brand"] = brand, ["price"] = price }, Meta = { ["url"] = $"/p/{id}" } };
        if (colors.Length > 0) d.Facets.Add("color", new JsonArray([.. colors.Select(c => (JsonNode)c)]));
        return d.AddChunk($"{title} with \"quotes\" and a back\\slash", 3);
    }

    static DocInput FromJson(string id, string title, string brand, double price, params string[] colors)
    {
        var d = new DocInput
        {
            Id = id, Title = title, MetaJson = $$"""{"url": "/p/{{id}}"}""",
            FacetsJson = colors.Length > 0
                ? $$"""{"brand": "{{brand}}", "price": {{price}}, "color": [{{string.Join(", ", colors.Select(c => $"\"{c}\""))}}]}"""
                : $$"""{"brand": "{{brand}}", "price": {{price}}}""",
        };
        d.Chunks.Add(($"{title} with \"quotes\" and a back\\slash", "3"));
        return d;
    }

    static string Summary(RapuEngine e)
    {
        var q = new FacetQuery();
        q.Filter("color").Values.Add("red");
        q.Requests.Add(new FacetRequest { Field = "brand" });
        return e.Read(ix =>
        {
            var r = ix.Search("kettle", new SearchOptions { Facets = q, Sort = new SortSpec("price", Desc: true), Cache = false });
            var snip = SearchIndex.MakeSnippets(r.Hits, r);
            return string.Join(" | ", r.Hits.Select((h, i) => $"{h.Id} {h.GetFacets()["price"]} {h.GetMeta()?["url"]} {snip[i].LocJson}"))
                + " || " + string.Join(", ", r.Facets!.Counts[0].Values.Select(v => $"{v.Value}={v.Count}"));
        });
    }

    [Fact]
    public void TypedFacetsAndMetaIndexLikeTheirJson()
    {
        using var typed = RapuEngine.Open(new MemoryStorage("typed"));
        using var json = RapuEngine.Open(new MemoryStorage("json"));
        typed.Add([Typed("k1", "Steel kettle", "Acme", 30, "red", "blue"), Typed("k2", "Glass kettle", "Zest", 45.5, "red"), Typed("k3", "Kettle descaler", "Acme", 9)]);
        json.Add([FromJson("k1", "Steel kettle", "Acme", 30, "red", "blue"), FromJson("k2", "Glass kettle", "Zest", 45.5, "red"), FromJson("k3", "Kettle descaler", "Acme", 9)]);
        string a = Summary(typed);
        Assert.Equal(Summary(json), a);
        Assert.Equal("k2 45.5 /p/k2 3 | k1 30 /p/k1 3 || Acme=1, Zest=1", a);
    }

    [Fact]
    public void AliasesPutTheDocumentFirst()
    {
        using var e = RapuEngine.Open(new MemoryStorage("aliases"));
        var alias = new DocInput { Id = "us", Title = "United States", Aliases = ["USA", "America"] }.AddChunk("A country in North America.");
        var other = new DocInput { Id = "usa-today", Title = "USA Today newspaper" }.AddChunk("A newspaper. USA USA USA.");
        e.Add([other, alias]);
        Assert.Equal("us", e.Read(ix => ix.Search("usa", new SearchOptions { Cache = false }).Hits[0].Id));
    }

    [Fact]
    public void BothFormsAtOnceIsAnError()
    {
        using var e = RapuEngine.Open(new MemoryStorage("both"));
        var d = new DocInput { Id = "x", FacetsJson = """{"a": 1}""", Facets = { ["b"] = 2 } }.AddChunk("text");
        Assert.Throws<ArgumentException>(() => e.Add([d]));
    }

    [Fact]
    public void TheSameDocCanBeAddedAgainAfterAChange()
    {
        using var e = RapuEngine.Open(new MemoryStorage("again"));
        var d = new DocInput { Id = "x", Title = "Steel kettle", Facets = { ["price"] = 30 } }.AddChunk("kettle");
        e.Add([d]);
        d.Facets["price"] = 25;
        e.Add([d]);
        Assert.Equal("25", e.Read(ix => ix.Search("kettle").Hits.Single().GetFacets()["price"]!.ToJsonString()));
    }

    [Fact]
    public void IngestTakesTypedDocs()
    {
        var mem = new MemoryStorage("ingest");
        using (var ingest = Ingest.Create(mem))
        {
            ingest.Add(Typed("k1", "Steel kettle", "Acme", 30, "red"));
            ingest.Complete();
        }
        using var e = RapuEngine.Open(mem);
        Assert.Equal("Acme", e.Read(ix => ix.Search("kettle").Hits.Single().GetFacets()["brand"]!.GetValue<string>()));
    }
}
