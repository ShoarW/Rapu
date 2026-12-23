using System.Text;
using System.Text.Json;

namespace DocSearch.Tests;

/// <summary>The HTTP sample's JSON API (SearchApi), called without a web server; and Engine.ReadAsync, which it searches through.</summary>
public sealed class ApiTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    static Func<string, IEnumerable<string?>> Query(params (string Key, string Value)[] ps) =>
        name => ps.Where(p => p.Key == name).Select(p => p.Value);

    static JsonElement Json(ApiResponse r)
    {
        var bytes = new byte[r.Length];
        r.Head.CopyTo(bytes);
        r.Body.CopyTo(bytes.AsMemory(r.Head.Length));
        return JsonDocument.Parse(bytes).RootElement;
    }

    const string Docs = """
        {"id":"p1","title":"Paris","facets":{"type":"Place","population":2102650},"chunks":[{"text":"Paris is the capital of France."}]}
        {"id":"p2","title":"Lyon","facets":{"type":"Place","population":522250},"chunks":[{"text":"Lyon is a city in France."}]}
        {"id":"p3","title":"Marie Curie","facets":{"type":"Person"},"chunks":[{"text":"Marie Curie worked in Paris, France."}]}
        """;

    [Fact]
    public async Task SearchAddDeleteWithoutAWebFramework()
    {
        using var engine = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        var api = new SearchApi(engine);
        Assert.Equal("3", Json(api.AddDocs(Docs)).GetProperty("added").GetString());

        var r = Json(await api.SearchAsync(Query(("q", "france"), ("facets", "type"), ("filter", "type:Place"), ("sort", "population:desc")), "?1", TestContext.Current.CancellationToken));
        Assert.Equal(2, r.GetProperty("total").GetInt32());
        Assert.Equal(["p1", "p2"], r.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("id").GetString()));
        Assert.False(r.GetProperty("cached").GetBoolean());
        Assert.True(r.GetProperty("facets").GetProperty("type").GetProperty("values").GetArrayLength() >= 2);
        // Same raw query, same index state: the stored bytes.
        Assert.True(Json(await api.SearchAsync(Query(("q", "france"), ("facets", "type"), ("filter", "type:Place"), ("sort", "population:desc")), "?1", TestContext.Current.CancellationToken)).GetProperty("cached").GetBoolean());

        Assert.Equal(400, (await api.SearchAsync(Query(("q", "x"), ("filter", "nocolon")), "?2", TestContext.Current.CancellationToken)).Status);
        Assert.Equal(400, (await api.SearchAsync(Query(("q", "x"), ("sort", "type")), "?3", TestContext.Current.CancellationToken)).Status);
        Assert.Equal(400, api.AddDocs("{\"title\":\"no id\"}").Status);

        Assert.Equal("Paris", Json(api.Doc("p1")).GetProperty("title").GetString());
        Assert.Equal(404, api.Doc("nope").Status);
        Assert.Equal("true", Json(api.Delete("p1")).GetProperty("deleted").GetString());
        Assert.Equal(404, api.Doc("p1").Status);
        Assert.Equal(2, Json(api.Stats()).GetProperty("docs").GetInt32());
        Assert.Equal("1", Json(api.Commit()).GetProperty("segments").GetString());

        // Typed results, under the read lock.
        Assert.Equal(["Lyon"], engine.Read(ix => ix.Search("lyon", new SearchOptions { Cache = false }).Hits.Select(h => h.Title).ToList()));
    }

    [Fact]
    public async Task ReadOnlyRefusesWritesAndAbortedSearchesThrow()
    {
        using (var e = RapuEngine.Open(dir))
        {
            new SearchApi(e).AddDocs(Docs);
            e.Commit();
        }
        using var engine = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var api = new SearchApi(engine, readOnly: true);
        Assert.Equal(403, api.AddDocs(Docs).Status);
        Assert.Equal(403, api.Delete("p1").Status);
        Assert.Equal(403, api.Commit().Status);
        Assert.Equal(3, Json(await api.SearchAsync(Query(("q", "france")), "?q=france", TestContext.Current.CancellationToken)).GetProperty("total").GetInt32());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => api.SearchAsync(Query(("q", "france"), ("cache", "0")), null, new CancellationToken(true)));
    }

    [Fact]
    public async Task CachedResponsesGoWhenTheIndexChanges()
    {
        using var engine = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        var api = new SearchApi(engine);
        api.AddDocs(Docs);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(3, Json(await api.SearchAsync(Query(("q", "france")), "?q=france", ct)).GetProperty("total").GetInt32());
        Assert.True(Json(await api.SearchAsync(Query(("q", "france")), "?q=france", ct)).GetProperty("cached").GetBoolean());
        Assert.Equal(1, api.Responses.Count);

        // A write is a new index state: the stored answer is dropped, not served.
        api.Delete("p2");
        var after = Json(await api.SearchAsync(Query(("q", "france")), "?q=france", ct));
        Assert.False(after.GetProperty("cached").GetBoolean());
        Assert.Equal(2, after.GetProperty("total").GetInt32());
        Assert.Equal(1, api.Responses.Count);
    }

    [Fact]
    public async Task SearchesInsideReadAsyncDontWaitForATurnAgain()
    {
        using var engine = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        engine.Add(Ingest.ParseDocs(Docs));
        var ct = TestContext.Current.CancellationToken;
        var gate = engine.Current.SearchGate;
        // Every turn but one taken: ReadAsync gets the last, so a search inside it that waited for another would never run.
        int others = gate.CurrentCount - 1;
        for (int i = 0; i < others; i++) gate.Wait(ct);
        try
        {
            var inside = Task.Run(() => engine.ReadAsync(ix => ix.Search("france", new SearchOptions { Cache = false }).Total, ct), ct);
            Assert.Equal(3, await inside.WaitAsync(TimeSpan.FromSeconds(10), ct));
        }
        finally
        {
            gate.Release(others);
        }
        // The turn was given back, and a plain search still takes one of its own.
        Assert.Equal(others + 1, gate.CurrentCount);
        Assert.Equal(2, engine.Read(ix => ix.Search("paris", new SearchOptions { Cache = false }).Total));
    }
}
