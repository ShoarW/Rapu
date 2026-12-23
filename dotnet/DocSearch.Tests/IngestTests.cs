using System.Text;

namespace DocSearch.Tests;

/// <summary>Ingest (a write-only builder) and Catalog (named indexes, rebuilt and swapped while being searched).</summary>
public sealed class IngestTests : IDisposable
{
    readonly List<string> dirs = new();

    string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
        dirs.Add(d);
        return d;
    }

    public void Dispose()
    {
        foreach (var d in dirs)
            try { Directory.Delete(d, true); } catch (IOException) { }
    }

    static DocInput Doc(string id, string text, string? facets = null)
    {
        var d = new DocInput { Id = id, Title = id, FacetsJson = facets };
        d.Chunks.Add((text, null));
        return d;
    }

    static List<string> Ids(RapuEngine e, string q, SearchOptions? o = null) =>
        e.Read(ix => ix.Search(q, o ?? new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList());

    static string Text(ApiResponse r) => Encoding.UTF8.GetString(r.Head.Span) + Encoding.UTF8.GetString(r.Body.Span);

    [Fact]
    public void IngestBuildsTheSameIndexAsTheEngine()
    {
        var corpus = new Corpus(23);
        var docs = corpus.Docs(5_000, "d");
        var qs = corpus.Queries(docs, 8);
        string dirA = NewDir(), dirB = NewDir();
        Directory.CreateDirectory(dirA);
        File.WriteAllText(Path.Combine(dirA, "search.json"), IndexFixture.Config);
        using var a = RapuEngine.Open(dirA, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        a.Add(docs.Select(d => d.ToInput()).ToList());
        a.Commit();

        // Small segments, so the docs span several; some ids sent twice (the later one is kept, in or across segments).
        using (var ingest = Ingest.Create(dirB, new Ingest.Options { Config = SearchConfig.Parse(IndexFixture.Config), SegmentChunks = 3_000 }))
        {
            ingest.Add(Doc(docs[0].Id, "an earlier version that must not be found: zzzearlier"));
            ingest.Add(Doc(docs[4_000].Id, "another earlier version: zzzearlier"));
            Parallel.ForEach(docs.Chunk(500), chunk => ingest.Add(chunk.Select(d => d.ToInput())));
            Assert.False(File.Exists(Path.Combine(dirB, "manifest.json"))); // not an index until Complete
            ingest.Complete();
            Assert.InRange(ingest.Docs, docs.Count, docs.Count + 2); // a doc replaced after its segment was written counts again
            Assert.True(ingest.Segments.Count > 1);
            Assert.Throws<InvalidOperationException>(() => ingest.Add(Doc("late", "x")));
        }
        Assert.Throws<IOException>(() => Ingest.Create(dirB));

        using var b = RapuEngine.Open(dirB);
        Assert.Equal(docs.Count, b.Read(ix => ix.Stats().Docs));
        Assert.Empty(Ids(b, "zzzearlier"));
        // The two replaced docs still count in the word statistics until a merge drops them (as any deleted doc does);
        // after it, segments differ (and so the order of equal scores) but the results must not.
        b.Optimize();
        var bad = new List<string>();
        double delta = 0;
        var facets = new FacetQuery { Requests = { new FacetRequest { Field = "type", Size = 10 } } };
        foreach (var q in qs.Append(""))
        {
            SearchOptions O() => new() { Cache = false, Fuzzy = false, Facets = facets };
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, a.Current.Search(q, O())), Compare.ResultJson(q, b.Current.Search(q, O())),
                anyPath: true, countsOnly: false, out _, ref delta));
        }
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
    }

    [Fact]
    public void AnAbandonedIngestLeavesNothing()
    {
        string dir = NewDir();
        using (var ingest = Ingest.Create(dir, new Ingest.Options { SegmentChunks = 2 }))
        {
            ingest.Add([Doc("a", "alpha"), Doc("b", "beta"), Doc("c", "gamma")]);
            ingest.SetColumn("rank", [new("a", 1)]);
        }
        Assert.False(Directory.Exists(dir));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SearchConfig.Parse("{ not json")); // bad settings fail before an ingest starts
        Assert.False(Directory.Exists(dir));
        using var empty = Ingest.Create(dir);
        Assert.Throws<FormatException>(() => empty.AddJson("{\"title\":\"no id\"}"));
        Assert.Equal(2, empty.AddJson("{\"id\":\"1\",\"chunks\":[{\"text\":\"one\"}]}\n{\"id\":\"2\",\"chunks\":[{\"text\":\"two\"}]}\n"));
    }

    [Fact]
    public void CatalogRebuildsAnIndexWhileItIsSearched()
    {
        string root = NewDir();
        var retire = TimeSpan.FromMilliseconds(200);
        using (var catalog = RapuCatalog.Open(root, new RapuCatalog.Options { RetireAfter = retire }))
        {
            Assert.Empty(catalog.Names);
            using (var first = catalog.Begin("products"))
            {
                Assert.Null(catalog.Find("products")); // nothing to search until Complete
                first.Add([Doc("p1", "red running shoes"), Doc("p2", "blue running shoes"), Doc("p3", "red kettle")]);
                Assert.Throws<InvalidOperationException>(() => catalog.Begin("products"));
                first.Complete();
            }
            var v1 = catalog["products"];
            Assert.Equal(1, v1.Generation);
            Assert.Equal(["p1", "p2"], Ids(v1.Engine, "shoes").Order());
            v1.Engine.SetColumn("stock", [new("p1", 5), new("p9", 7)]);
            File.WriteAllText(v1.Engine.ConfigPath, "{ \"fields\": { \"title\": 9 } }");

            // A second, unrelated index beside it, filled as docs come.
            var notes = catalog.Create("notes", new SearchConfig { TitleWeight = 3 });
            notes.Engine.Add([Doc("n1", "remember the kettle")]);
            Assert.Throws<InvalidOperationException>(() => catalog.Create("notes"));
            Assert.Throws<ArgumentException>(() => catalog.Create("../up"));
            Assert.Equal(["notes", "products"], catalog.Names);

            // Rebuild: the old docs answer until Complete, the new ones after; config and columns come along.
            using (var rebuild = catalog.Begin("products"))
            {
                rebuild.Add([Doc("p2", "blue trail shoes"), Doc("p9", "green trail shoes")]);
                Assert.Equal(["p1", "p2"], Ids(catalog["products"].Engine, "shoes").Order());
                Assert.NotNull(catalog.Ingesting("products"));
                rebuild.Complete();
            }
            Assert.Null(catalog.Ingesting("products"));
            var v2 = catalog["products"];
            Assert.Equal(2, v2.Generation);
            Assert.Equal(["p2", "p9"], Ids(v2.Engine, "shoes").Order());
            Assert.Empty(Ids(v2.Engine, "kettle"));
            Assert.Equal(9, v2.Engine.Current.Config.TitleWeight);
            Assert.Equal(["p9", "p2"], Ids(v2.Engine, "shoes", new SearchOptions { Cache = false, Sort = new SortSpec("stock", true) }));
            Assert.Equal(["n1"], Ids(catalog["notes"].Engine, "kettle"));

            // The replaced copy is closed and removed once its grace period is over.
            for (int i = 0; i < 100 && Directory.Exists(v1.Directory); i++) Thread.Sleep(50);
            Assert.False(Directory.Exists(v1.Directory));

            // An abandoned rebuild changes nothing.
            using (var abandoned = catalog.Begin("products")) abandoned.Add(Doc("p100", "purple shoes"));
            Assert.Null(catalog.Ingesting("products"));
            Assert.Equal(["p2", "p9"], Ids(catalog["products"].Engine, "shoes").Order());
            catalog.Commit();
        }

        // Reopened: the same indexes, on the copies that were in use.
        using (var catalog = RapuCatalog.Open(root))
        {
            Assert.Equal(["notes", "products"], catalog.Names);
            Assert.Equal(2, catalog["products"].Generation);
            Assert.Equal(["p2", "p9"], Ids(catalog["products"].Engine, "shoes").Order());
            Assert.Equal(["n1"], Ids(catalog["notes"].Engine, "kettle"));
            Assert.Equal(["g2"], Directory.GetDirectories(Path.Combine(root, "products")).Select(Path.GetFileName));
            Assert.True(catalog.Drop("notes"));
            Assert.False(catalog.Drop("notes"));
            Assert.False(Directory.Exists(Path.Combine(root, "notes")));
            Assert.Equal(["products"], catalog.Names);
        }
    }

    [Fact]
    public void CatalogApiTakesAnIngestOverSeveralRequests()
    {
        using var catalog = RapuCatalog.Open(NewDir());
        var api = new CatalogApi(catalog);
        Assert.Equal(404, api.AddDocs("shop", "[]").Status);
        Assert.Equal(400, api.Begin("bad name", null).Status);
        Assert.Equal(201, api.Begin("shop", null).Status);
        Assert.Equal(409, api.Begin("shop", null).Status);
        Assert.Null(api.Api("shop"));
        Assert.Contains("\"added\":2", Text(api.AddDocs("shop", "[{\"id\":\"a\",\"title\":\"Red shoes\",\"chunks\":[{\"text\":\"red shoes\"}]},{\"id\":\"b\",\"chunks\":[{\"text\":\"blue shoes\"}]}]")));
        Assert.Contains("\"added\":1", Text(api.AddDocs("shop", "{\"id\":\"c\",\"chunks\":[{\"text\":\"green hat\"}]}")));
        Assert.Equal(400, api.AddDocs("shop", "{\"chunks\":[]}").Status);
        Assert.Contains("\"docs\":3", Text(api.Progress("shop")));
        var done = api.Complete("shop");
        Assert.Equal(200, done.Status);
        Assert.Contains("\"docs\":3", Text(done));
        Assert.Equal(404, api.Complete("shop").Status);

        var search = api.Api("shop")!;
        var found = search.SearchAsync(name => name == "q" ? ["shoes"] : [], "q=shoes").Result;
        Assert.Contains("\"total\":2", Text(found));
        Assert.Contains("\"name\":\"shop\",\"docs\":3", Text(api.List()));
        Assert.Equal(409, api.Create("shop", null).Status);
        Assert.Equal(201, api.Create("other", "").Status);
        Assert.Equal(400, api.Create("third", "{ nope").Status);
        Assert.Equal(200, api.Drop("other").Status);
        Assert.Equal(404, api.Drop("other").Status);
        Assert.Equal(404, api.NotFound("other").Status);
    }
}
