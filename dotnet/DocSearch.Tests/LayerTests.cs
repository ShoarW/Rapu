namespace DocSearch.Tests;

/// <summary>Rank layers: request-time preferences and host layers reorder the top results; without them nothing changes.</summary>
public sealed class LayerTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
    readonly RapuEngine e;

    public LayerTests()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "search.json"), IndexFixture.Config);
        e = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000 });
        var docs = new List<DocInput>();
        for (int i = 0; i < 40; i++)
        {
            var d = new DocInput { Id = $"p{i}", Title = $"item {i}", FacetsJson = $"{{\"colour\":\"{(i % 4 == 0 ? "red" : "blue")}\",\"stock\":{i % 7}}}" };
            d.Chunks.Add(("alpha beta gamma " + string.Join(' ', Enumerable.Repeat("filler", i)), null)); // shorter text ranks higher
            docs.Add(d);
        }
        e.Add(docs.Take(25).ToList());
        e.Commit(); // a frozen segment and a live one
        e.Add(docs.Skip(25).ToList());
    }

    public void Dispose()
    {
        e.Dispose();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    List<string> Ids(SearchOptions o) => e.Current.Search("alpha", o).Hits.Select(h => h.Id).ToList();

    [Fact]
    public void PreferencesReorderTheTopResults()
    {
        var plain = Ids(new SearchOptions { Cache = false });
        Assert.Equal("p0", plain[0]);

        // A doc id: from outside the page (it is inside the window) to the top.
        var byId = Ids(new SearchOptions { Cache = false, Prefer = [new Preference(Preference.IdField, "p30", 100)] });
        Assert.Equal("p30", byId[0]);
        Assert.Equal(plain.Take(9), byId.Skip(1));

        // A field value, in the frozen and the live segment alike.
        var red = Ids(new SearchOptions { Cache = false, Prefer = [Preference.Parse("colour:red*100")!] });
        Assert.Equal(["p0", "p4", "p8", "p12", "p16", "p20", "p24", "p28", "p32", "p36"], red);

        // A number field, and a column of the same kind; negative weights demote.
        var stock = Ids(new SearchOptions { Cache = false, Limit = 5, Prefer = [Preference.Parse("stock*100")!] });
        Assert.All(stock, id => Assert.Equal(6, int.Parse(id[1..]) % 7));
        e.SetColumn("seen", [new("p0", 1), new("p1", 1)]);
        var unseen = Ids(new SearchOptions { Cache = false, Limit = 3, Prefer = [Preference.Parse("seen*-100")!] });
        Assert.Equal(["p2", "p3", "p4"], unseen);

        // Only the window is re-ranked, and the plain search is as it was.
        var narrow = Ids(new SearchOptions { Cache = false, PreferWindow = 10, Prefer = [new Preference(Preference.IdField, "p30", 100)] });
        Assert.Equal(plain, narrow);
        Assert.Equal(plain, Ids(new SearchOptions { Cache = false }));
        Assert.Equal(plain, Ids(new SearchOptions()));

        Assert.Equal(new Preference("a", "b:c", 1), Preference.Parse("a:b:c"));
        Assert.Equal(new Preference("a", "b*x", 1), Preference.Parse("a:b*x"));
        Assert.Null(Preference.Parse(" "));
    }

    sealed class EvenFirst : IRankLayer
    {
        public string Name => "even";
        public int Calls;
        public int Window(RankRequest r) => 20;

        public bool Apply(RankContext c)
        {
            Calls++;
            Assert.True(c.Hits.Count >= 20);
            foreach (var h in c.Hits)
            {
                Assert.Equal(c.Has(h, "colour", "red"), int.Parse(h.Id[1..]) % 4 == 0);
                Assert.Equal(int.Parse(h.Id[1..]) % 7, c.Number(h, "stock"));
                if (int.Parse(h.Id[1..]) % 2 == 0) c.Add(h, 100);
            }
            return true;
        }
    }

    [Fact]
    public void HostLayerRunsAfterTheEngine()
    {
        var plain = Ids(new SearchOptions { Cache = false });
        var layer = new EvenFirst();
        e.AddLayer(layer);
        Assert.Equal(["p0", "p2", "p4", "p6", "p8", "p10", "p12", "p14", "p16", "p18"], Ids(new SearchOptions { Cache = false }));
        Assert.Equal(1, layer.Calls);
        // Sorted results are in sort order: no layers.
        Ids(new SearchOptions { Cache = false, Sort = new SortSpec("stock", true) });
        Assert.Equal(1, layer.Calls);
        e.ClearLayers();
        Assert.Equal(plain, Ids(new SearchOptions()));
    }

    [Fact]
    public async Task ApiTakesPreferencesAndColumns()
    {
        var api = new SearchApi(e);
        async Task<string> Search(params string[] prefer)
        {
            var r = await api.SearchAsync(k => k == "q" ? ["alpha"] : k == "prefer" ? prefer : [], "q=alpha&" + string.Join('&', prefer), TestContext.Current.CancellationToken);
            return System.Text.Encoding.UTF8.GetString(r.Body.Span);
        }
        string plain = await Search();
        string pref = await Search("_id:p30*100");
        Assert.True(pref.IndexOf("\"p30\"", StringComparison.Ordinal) is > 0 and var at && at < pref.IndexOf("\"p0\"", StringComparison.Ordinal));
        Assert.Equal(plain, await Search());

        Assert.Equal(200, api.SetColumn("score", "{\"p39\":5,\"p38\":4}", merge: false).Status);
        Assert.Equal(200, api.SetColumn("score", "{\"p38\":null,\"p1\":9}", merge: true).Status);
        Assert.Equal(2, e.Current.Columns["score"].Count);
        Assert.Equal(["p1", "p39"], Ids(new SearchOptions { Cache = false, Limit = 2, Sort = new SortSpec("score", true) }));
        Assert.Contains("\"score\":2", System.Text.Encoding.UTF8.GetString(api.Columns().Body.Span));
        Assert.Equal(400, api.SetColumn("score", "[1]", merge: false).Status);
        Assert.Equal(400, api.SetColumn("a/b", "{}", merge: false).Status);
        Assert.Equal(200, api.DropColumn("score").Status);
        Assert.Equal(403, new SearchApi(e, readOnly: true).SetColumn("score", "{}", false).Status);
    }
}
