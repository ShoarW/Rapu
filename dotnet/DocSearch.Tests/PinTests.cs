using System.Text;
using System.Text.Json;

namespace DocSearch.Tests;

/// <summary>Pins (a result at a fixed position: search.json "pins", SearchOptions.Pins, pin=) and preferences in bulk.</summary>
public sealed class PinTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
    readonly RapuEngine e;

    /// <summary>"alpha" ranks p0..p39 in order (shorter text first), then promo last; "other" has none of the words.</summary>
    public PinTests()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "search.json"), """
            { "titleMatch": { "weight": 0 }, "phrase": { "weight": 0 },
              "pins": [ { "query": ["alpha", "Ålpha gamma"], "id": "promo", "position": 3 } ] }
            """);
        e = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000 });
        var docs = new List<DocInput>();
        for (int i = 0; i < 40; i++)
        {
            var d = new DocInput { Id = $"p{i}", Title = $"item {i}", FacetsJson = $"{{\"colour\":\"{(i % 4 == 0 ? "red" : "blue")}\",\"stock\":{i % 7}}}" };
            d.Chunks.Add(("alpha beta gamma " + string.Join(' ', Enumerable.Repeat("filler", i)), null));
            docs.Add(d);
        }
        var promo = new DocInput { Id = "promo", Title = "promoted", FacetsJson = """{"colour":"blue","stock":1}""" };
        promo.Chunks.Add(("alpha " + string.Join(' ', Enumerable.Repeat("filler", 400)), null));
        var other = new DocInput { Id = "other", Title = "zeta", FacetsJson = """{"colour":"green"}""" };
        other.Chunks.Add(("zeta only", null));
        e.Add(docs.Take(25).ToList());
        e.Commit(); // a frozen segment and a live one
        e.Add([.. docs.Skip(25), promo, other]);
    }

    public void Dispose()
    {
        e.Dispose();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    List<Hit> Hits(string q, SearchOptions o) => e.Read(ix => ix.Search(q, o).Hits.ToList());
    List<string> Ids(string q, SearchOptions o) => Hits(q, o).Select(h => h.Id).ToList();
    static List<string> P(params int[] ns) => ns.Select(n => $"p{n}").ToList();

    [Fact]
    public void RulesPutTheDocAtItsPosition()
    {
        // search.json: "alpha" -> promo at #3, though it ranks last; once, marked, the rest in rank order.
        var hits = Hits("alpha", new SearchOptions { Cache = false });
        Assert.Equal(["p0", "p1", "promo", .. P(2, 3, 4, 5, 6, 7, 8)], hits.Select(h => h.Id));
        Assert.Equal(["promo"], hits.Where(h => h.Pinned).Select(h => h.Id));
        Assert.Equal("promoted", hits[2].Title); // materialized like any result
        Assert.Single(Ids("alpha", new SearchOptions { Cache = false, Limit = 45 }), "promo");

        // The rule's words, case and accents folded; other queries (more words, a prefix) are left alone.
        Assert.Equal("promo", Ids("ALPHA", new SearchOptions { Cache = false })[2]);
        Assert.Equal("promo", Ids("alpha gamma", new SearchOptions { Cache = false })[2]);
        Assert.DoesNotContain("promo", Ids("alpha beta", new SearchOptions { Cache = false }));
        Assert.DoesNotContain("promo", Ids("alph", new SearchOptions { Cache = false }));

        // The search's filters still hold: a red-only search doesn't get the blue promo; a blue one does.
        FacetQuery Colour(string c) => new() { Filters = { new FacetFilter { Field = "colour", Values = { c } } } };
        Assert.DoesNotContain("promo", Ids("alpha", new SearchOptions { Cache = false, Facets = Colour("red") }));
        Assert.Equal("promo", Ids("alpha", new SearchOptions { Cache = false, Facets = Colour("blue") })[2]);

        // Sorted results are in exact order: no pins.
        Assert.DoesNotContain(Hits("alpha", new SearchOptions { Cache = false, Limit = 45, Sort = SortSpec.Parse("stock:desc") }), h => h.Pinned);

        // Cached and uncached alike; a deleted doc is skipped.
        Assert.Equal("promo", Ids("alpha", new SearchOptions())[2]);
        Assert.Equal("promo", Ids("alpha", new SearchOptions())[2]);
        e.Delete("promo");
        Assert.Equal(P(0, 1, 2, 3, 4, 5, 6, 7, 8, 9), Ids("alpha", new SearchOptions()));
    }

    [Fact]
    public void RequestPinsAnyDocAnywhere()
    {
        var plain = Ids("alpha beta", new SearchOptions { Cache = false });
        Assert.Equal(P(0, 1, 2, 3, 4, 5, 6, 7, 8, 9), plain);
        SearchOptions With(params string[] pins) => new() { Cache = false, Pins = pins.Select(s => Pin.Parse(s)!).ToList() };

        // A doc without the words, at #1; one already on the page moves (not shown twice).
        Assert.Equal(["other", .. plain.Take(9)], Ids("alpha beta", With("other@1")));
        Assert.Equal(P(5, 0, 1, 2, 3, 4, 6, 7, 8, 9), Ids("alpha beta", With("p5@1")));
        // Two pins on one position keep their order; unknown ids and repeats are skipped.
        Assert.Equal(P(0, 9, 8, 1, 2, 3, 4, 5, 6, 7), Ids("alpha beta", With("p9@2", "nope@1", "p8@2", "p9@5")));
        // Fewer results than the position: last. Past the page asked for: only taken out of the ranked list.
        Assert.Equal(["other", "p1"], Ids("zeta", With("p1@5")));
        Assert.Equal(P(1, 2, 3), Ids("alpha beta", new SearchOptions { Cache = false, Limit = 3, Pins = [new Pin("p0", 4)] }));
        Assert.Equal(P(1, 2, 3, 0, 4), Ids("alpha beta", new SearchOptions { Cache = false, Limit = 5, Pins = [new Pin("p0", 4)] }));

        // The library's result cache keys on the pins.
        Assert.Equal("p30", Ids("alpha beta", new SearchOptions { Pins = [new Pin("p30", 1)] })[0]);
        Assert.Equal(plain, Ids("alpha beta", new SearchOptions()));

        Assert.Equal(new Pin("a@b", 3), Pin.Parse("a@b@3"));
        Assert.Null(Pin.Parse("a@0"));
        Assert.Null(Pin.Parse("a"));
        Assert.Null(Pin.Parse("@2"));
    }

    static JsonElement Json(ApiResponse r) =>
        JsonDocument.Parse(Encoding.UTF8.GetString(r.Head.Span) + Encoding.UTF8.GetString(r.Body.Span)).RootElement;

    static Func<string, IEnumerable<string?>> Query(params (string Key, string Value)[] ps) =>
        name => ps.Where(p => p.Key == name).Select(p => p.Value);

    [Fact]
    public async Task ApiPagesShowAPinnedDocOnce()
    {
        var api = new SearchApi(e);
        var ct = TestContext.Current.CancellationToken;
        async Task<List<(string Id, bool Pinned)>> Page(int offset, params (string, string)[] more)
        {
            var r = Json(await api.SearchAsync(Query([("q", "alpha beta"), ("limit", "2"), ("offset", offset.ToString()), .. more]), $"?o={offset}&{string.Join('&', more)}", ct));
            return r.GetProperty("hits").EnumerateArray()
                .Select(h => (h.GetProperty("id").GetString()!, h.TryGetProperty("pinned", out var p) && p.GetBoolean())).ToList();
        }
        // p0 ranks first; pinned at #3 it leaves page 1 and is page 2's first, once.
        var pin = ("pin", "p0@3");
        Assert.Equal([("p1", false), ("p2", false)], await Page(0, pin));
        Assert.Equal([("p0", true), ("p3", false)], await Page(2, pin));
        Assert.Equal([("p4", false), ("p5", false)], await Page(4, pin));

        Assert.Equal(400, (await api.SearchAsync(Query(("q", "alpha"), ("pin", "p0")), "?bad", ct)).Status);
        Assert.Equal(400, (await api.SearchAsync(Query([("q", "alpha"), .. Enumerable.Range(0, 21).Select(i => ("pin", $"p{i}@1"))]), "?many", ct)).Status);
        var thousand = Enumerable.Range(0, 1000).Select(i => ("prefer", $"_id:x{i}*2")).ToArray();
        Assert.Equal(200, (await api.SearchAsync(Query([("q", "alpha"), .. thousand]), null, ct)).Status);
        Assert.Equal(400, (await api.SearchAsync(Query([("q", "alpha"), .. thousand, ("prefer", "colour:red")]), null, ct)).Status);
    }

    [Fact]
    public void BadRulesAreReported()
    {
        var c = SearchConfig.Parse("""{"pins": [{"query": "a", "position": 2}, {"query": "b", "id": "x", "position": 1, "colour": 1}]}""");
        Assert.Equal(2, c.Warnings.Count);
        Assert.Equal([new Pin("x", 1)], c.PinsFor("B"));
        Assert.Throws<FormatException>(() => SearchConfig.Parse("""{"pins": [{"query": "a", "id": "x", "position": 0}]}"""));
        Assert.Throws<FormatException>(() => SearchConfig.Parse("""{"pins": {"query": "a"}}"""));
    }

    [Fact]
    public void ManyPreferencesAddUpPerValue()
    {
        // Values grouped by field: a doc gains each preferred value it has; repeats add; 2,000 others cost nothing here.
        var prefs = new List<Preference> { Preference.Parse("colour:blue*0.5")!, Preference.Parse("colour:blue*0.25")!, Preference.Parse("stock*0.01")! };
        prefs.AddRange(Enumerable.Range(0, 1000).Select(i => new Preference("colour", $"none{i}", 5)));
        prefs.AddRange(Enumerable.Range(0, 1000).Select(i => new Preference(Preference.IdField, $"none{i}", 5)));
        var plain = Hits("alpha beta", new SearchOptions { Cache = false, Limit = 40 }).ToDictionary(h => h.Id);
        var on = Hits("alpha beta", new SearchOptions { Cache = false, Limit = 40, Prefer = prefs });
        foreach (var h in on)
        {
            int n = int.Parse(h.Id[1..]);
            double want = (n % 4 == 0 ? 0 : 0.75) + 0.01 * (n % 7);
            Assert.Equal(want, h.Bonus - plain[h.Id].Bonus, 9);
        }
    }
}
