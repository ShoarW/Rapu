namespace DocSearch.Tests;

/// <summary>What a user sees on a small hand-written index: prefixes, folding, titles, snippets, filters.</summary>
public sealed class BasicsTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
    readonly RapuEngine e;

    public BasicsTests()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "search.json"), IndexFixture.Config);
        e = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([
            Doc("a", "Paris", """{"type":"Place","inlinks":900}""", ("Paris is the capital of France.", null), ("The Eiffel Tower is in Paris.", null)),
            Doc("b", "Berlin", """{"type":"Place","inlinks":500}""", ("Berlin is the capital of Germany. Café culture.", null)),
            Doc("c", "France", """{"type":"Country","inlinks":1200}""", ("France is a country in Europe. Its capital is Paris.", null)),
            Doc("d", "Ünïcödé", null, ("Crème brûlée and naïve façades.", """{"page":3}""")),
            Doc("e", "Soda", """{"type":"Thing"}""", ("A sweet fizzy drink.", null)),
        ]);
        e.Commit(); // a segment on disk (typo candidates come from those)
        e.WaitForVocab();
    }

    public void Dispose()
    {
        e.Dispose();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    static DocInput Doc(string id, string title, string? facets, params (string, string?)[] chunks)
    {
        var d = new DocInput { Id = id, Title = title, FacetsJson = facets };
        d.Chunks.AddRange(chunks);
        return d;
    }

    SearchResult S(string q, SearchOptions? o = null) => e.Current.Search(q, o ?? new SearchOptions { Cache = false });
    List<string> Ids(string q, SearchOptions? o = null) => S(q, o).Hits.Select(h => h.Id).ToList();

    [Fact]
    public void TitleMatchComesFirst()
    {
        Assert.Equal("a", Ids("paris")[0]);
        Assert.Equal("c", Ids("france")[0]);
        Assert.Equal(3, S("capital").Total);
    }

    [Fact]
    public void TotalCountsOnlyDocsMatchingEveryWord()
    {
        // Docs with only "capital" fill the rest of the page; the total is the one doc with both words.
        var r = S("capital germany", new SearchOptions { Cache = false, Fuzzy = false, Prefix = false });
        Assert.Equal(1, r.Total);
        Assert.Equal("b", r.Hits[0].Id);
        Assert.True(r.Hits.Count > 1);
    }

    [Fact]
    public void PrefixWhileTyping()
    {
        var r = S("eiff");
        Assert.Equal("eiff", r.Prefix);
        Assert.Equal(["a"], r.Hits.Select(h => h.Id));
        Assert.Empty(Ids("eiff ")); // a trailing space ends the word: exact words only
        Assert.Empty(Ids("eiff", new SearchOptions { Cache = false, Prefix = false, Fuzzy = false }));
        var g = S("capital of germ", new SearchOptions { Cache = false, Fuzzy = false });
        Assert.Equal(1, g.Total);
        Assert.Equal("b", g.Hits[0].Id);
    }

    [Fact]
    public void CaseAndAccentsFold()
    {
        Assert.Equal(["d"], Ids("CRÈME"));
        Assert.Equal(["d"], Ids("creme brulee"));
        Assert.Equal(["d"], Ids("unicode"));
        Assert.Equal(["b"], Ids("cafe"));
    }

    [Fact]
    public void TyposAreCorrected()
    {
        var r = S("captial"); // words in at least two docs are typo candidates
        Assert.Equal(["a", "b", "c"], r.Hits.Select(h => h.Id).Order());
        Assert.Equal("capital", r.Corrections["captial"]);
        Assert.Empty(Ids("captial", new SearchOptions { Cache = false, Fuzzy = false }));
    }

    [Fact]
    public void Synonyms()
    {
        Assert.Equal(["e"], Ids("cola")); // "soda, cola, pop" in search.json
    }

    [Fact]
    public void SnippetsMarkMatchesAndKeepTheLocation()
    {
        var r = S("brulee");
        var s = SearchIndex.MakeSnippet(r.Hits[0], r);
        Assert.Equal("""{"page":3}""", s.LocJson);
        Assert.Contains(s.Parts, p => p.Match && p.Text == "brûlée");
    }

    [Fact]
    public void FiltersAndCounts()
    {
        var fq = new FacetQuery
        {
            Filters = { new FacetFilter { Field = "type", Values = { "Place" } } },
            Requests = { new FacetRequest { Field = "type", Size = 10 } },
        };
        var r = S("capital", new SearchOptions { Cache = false, Facets = fq });
        Assert.Equal(["a", "b"], r.Hits.Select(h => h.Id).Order());
        // A filtered field's counts ignore its own filter (so the other values can be offered).
        Assert.Equal([("Place", 2), ("Country", 1)], r.Facets!.Counts.Single().Values);
    }

    [Fact]
    public void SortByNumber()
    {
        var r = S("capital", new SearchOptions { Cache = false, Sort = new SortSpec("inlinks", Desc: true) });
        Assert.Equal(["c", "a", "b"], r.Hits.Select(h => h.Id));
    }
}
