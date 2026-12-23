namespace DocSearch.Tests;

/// <summary>Writes: the live segment, freezing, deletes and replacements, the WAL, merges.</summary>
public sealed class WriteTests : IDisposable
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

    RapuEngine Open(string dir, bool readOnly = false)
    {
        if (!readOnly && !File.Exists(Path.Combine(dir, "search.json")))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "search.json"), IndexFixture.Config);
        }
        return RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000, ReadOnly = readOnly });
    }

    static readonly FacetQuery Fq = new()
    {
        Requests = { new FacetRequest { Field = "type", Size = 10 }, new FacetRequest { Field = "category", Size = 20 }, new FacetRequest { Field = "born" } },
    };

    /// <summary>Typo tolerance off unless asked: its candidates come from frozen segments only, built in the background.</summary>
    static string Json(RapuEngine e, string q, bool fuzzy = false, bool prefix = true) =>
        Compare.ResultJson(q, e.Current.Search(q, new SearchOptions { Cache = false, Facets = Fq, Fuzzy = fuzzy, Prefix = prefix }));

    /// <summary>Same results (ties may reorder: doc order is an index detail; scores must be equal).</summary>
    static void Same(RapuEngine a, RapuEngine b, IEnumerable<string> qs, bool fuzzy = false)
    {
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in qs) bad.AddRange(Compare.Diff(Json(a, q, fuzzy), Json(b, q, fuzzy), anyPath: true, countsOnly: false, out _, ref delta));
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
    }

    [Fact]
    public void LiveFrozenAndMergedGiveTheSameResults()
    {
        var corpus = new Corpus(7);
        var docs = corpus.Docs(3_000, "d");
        var qs = corpus.Queries(docs, 8);
        using var live = Open(NewDir());
        live.Add(docs.Select(d => d.ToInput()).ToList());

        using var frozen = Open(NewDir());
        foreach (var part in docs.Chunk(1_000))
        {
            frozen.Add(part.Select(d => d.ToInput()).ToList());
            frozen.Commit(); // three segments
        }
        Assert.Equal(0, frozen.Current.Live.NumDocs);
        Assert.Equal(3, frozen.Current.Frozen.Count);
        Same(live, frozen, qs);

        frozen.Optimize();
        Assert.Single(frozen.Current.Frozen);
        Same(live, frozen, qs);
    }

    [Fact]
    public void DeletesAndReplacements()
    {
        using var e = Open(NewDir());
        e.Add([Doc("a", "Alpha page", "zebra crossing in the city"), Doc("b", "Beta page", "zebra stripes and lions")]);
        e.Commit();
        e.Add([Doc("c", "Gamma page", "a zebra at the zoo")]);
        Assert.Equal(3, e.Current.Search("zebra").Total);

        Assert.True(e.Delete("a")); // frozen
        Assert.True(e.Delete("c")); // live
        Assert.False(e.Delete("nope"));
        var r = e.Current.Search("zebra", new SearchOptions { Cache = false });
        Assert.Equal(["b"], r.Hits.Select(h => h.Id));

        e.Add([Doc("b", "Beta page", "now about giraffes")]); // replace: the old text is gone
        Assert.Equal(0, e.Current.Search("zebra", new SearchOptions { Cache = false }).Total);
        Assert.Equal(["b"], e.Current.Search("giraffes", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
        Assert.Equal(1, e.Current.Search("page", new SearchOptions { Cache = false }).Total);
    }

    [Fact]
    public void WalReplayAndReopen()
    {
        var corpus = new Corpus(11);
        var docs = corpus.Docs(1_500, "d");
        var qs = corpus.Queries(docs, 5);
        string dir = NewDir();
        List<string> before;
        using (var e = Open(dir))
        {
            e.Add(docs.Take(1_000).Select(d => d.ToInput()).ToList());
            e.Commit();
            e.WaitForVocab();
            e.Add(docs.Skip(1_000).Select(d => d.ToInput()).ToList());
            for (int i = 0; i < 1_500; i += 7) e.Delete($"d{i}");

            // Another process opening the folder now replays the writes from the WAL: the same index.
            using (var reader = Open(dir, readOnly: true)) Same(e, reader, qs, fuzzy: true);
            before = qs.Select(q => Json(e, q)).ToList();
        }
        // Opened again: the same results (exactly). And the same matches and counts as an index that never
        // held the deleted docs; scores may differ a little, as deleted docs still count in a segment's word
        // statistics until it is rewritten (as in Lucene). Whole words only: which completions a prefix gets
        // depends on those statistics too.
        var reference = Open(NewDir());
        reference.Add(docs.Where((_, i) => i % 7 != 0).Select(d => d.ToInput()).ToList());
        using (reference)
        using (var e = Open(dir))
        {
            var bad = new List<string>();
            double delta = 0;
            for (int i = 0; i < qs.Count; i++)
            {
                bad.AddRange(Compare.Diff(before[i], Json(e, qs[i]), anyPath: true, countsOnly: false, out _, ref delta));
                bad.AddRange(Compare.Diff(Json(reference, qs[i], prefix: false), Json(e, qs[i], prefix: false), anyPath: true, countsOnly: true, out _, ref delta));
            }
            Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
        }
    }

    [Fact]
    public void MergeDoesNotCrashInFlightSnippetRead()
    {
        string dir = NewDir();
        using var e = Open(dir);
        for (int seg = 0; seg < 3; seg++)
        {
            var batch = Enumerable.Range(0, 200)
                .Select(i => Doc($"d{seg}-{i}", $"Alpha doc {seg}-{i}", $"alpha beta gamma content {seg} {i}"))
                .ToList();
            e.Add(batch);
            e.Commit();
        }
        var r = e.Current.Search("alpha", new SearchOptions { Cache = false, Limit = 5 });
        Assert.Equal(5, r.Hits.Count);
        e.Optimize(); // merges the 3 segments; old segments stay mapped during the grace period
        var snip = SearchIndex.MakeSnippet(r.Hits[0], r);
        Assert.Contains(snip.Parts, p => p.Match);
    }

    [Fact]
    public void TornWalTailDoesNotCorruptNextWrite()
    {
        string dir = NewDir();
        using (var e = Open(dir))
            e.Add([Doc("d1", "First", "alpha beta")]);
        // Simulate a crash leaving a torn line without a trailing newline in the latest WAL.
        string walPath = Directory.GetFiles(dir, "wal-*.jsonl").Single();
        File.AppendAllText(walPath, "{\"op\":\"add\",\"doc\":{\"id\":\"torn\"");
        using (var e = Open(dir))
        {
            Assert.Equal(["d1"], e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
            e.Add([Doc("d2", "Second", "gamma delta")]);
        }
        // Reopen again: both d1 and d2 must survive.
        using (var e = Open(dir))
        {
            Assert.Equal(["d1"], e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
            Assert.Equal(["d2"], e.Current.Search("gamma", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
        }
    }

    /// <summary>A crash can cut off just the newline of a complete op: the next write must not land on that line.</summary>
    [Fact]
    public void WalLineWithoutNewlineDoesNotSwallowNextWrite()
    {
        string dir = NewDir();
        using (var e = Open(dir))
            e.Add([Doc("d1", "First", "alpha beta")]);
        string walPath = Directory.GetFiles(dir, "wal-*.jsonl").Single();
        File.AppendAllText(walPath, "{\"op\":\"add\",\"doc\":{\"id\":\"d2\",\"title\":\"Second\",\"chunks\":[{\"text\":\"gamma delta\"}]}}");
        using (var e = Open(dir))
        {
            Assert.Equal(["d2"], e.Current.Search("gamma", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
            e.Add([Doc("d3", "Third", "epsilon zeta")]);
        }
        using (var e = Open(dir))
        {
            Assert.Equal(["d1"], e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
            Assert.Equal(["d2"], e.Current.Search("gamma", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
            Assert.Equal(["d3"], e.Current.Search("epsilon", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
        }
    }

    /// <summary>An unreadable line in the middle of the WAL is reported, and the ops around it still apply.</summary>
    [Fact]
    public void DamagedWalLineIsReportedAndTheRestApplies()
    {
        string dir = NewDir();
        using (var e = Open(dir))
            e.Add([Doc("d1", "First", "alpha beta")]);
        string walPath = Directory.GetFiles(dir, "wal-*.jsonl").Single();
        File.AppendAllText(walPath, "{\"op\":\"add\",\"doc\":{\"id\":\"bad\"\n" +
                                    "{\"op\":\"add\",\"doc\":{\"id\":\"d2\",\"title\":\"Second\",\"chunks\":[{\"text\":\"gamma delta\"}]}}\n");
        var log = new List<string>();
        using var e2 = RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000, Log = log.Add });
        Assert.Contains(log, m => m.Contains("skipped 1 unreadable line"));
        Assert.Equal(["d1"], e2.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
        Assert.Equal(["d2"], e2.Current.Search("gamma", new SearchOptions { Cache = false }).Hits.Select(h => h.Id));
    }

    /// <summary>The server looks a request up twice (before and after its gate): that is one miss, not two.</summary>
    [Fact]
    public void ResponseCacheCountsOneMissPerRequest()
    {
        var c = new ResponseCache(1 << 20);
        Assert.False(c.TryGetValue("k", out _, countMiss: false));
        Assert.False(c.TryGetValue("k", out _));
        c.Add("k", [1, 2, 3]);
        Assert.True(c.TryGetValue("k", out _, countMiss: false));
        Assert.Equal((1L, 1L), (c.Hits, c.Misses));
    }

    [Fact]
    public void ExtremeNumericFacetsDoNotOverflow()
    {
        string dir = NewDir();
        using var e = Open(dir);
        var d1 = Doc("n1", "Low", "metric value");
        d1.FacetsJson = "{\"x\":-1e200}";
        var d2 = Doc("n2", "High", "metric value");
        d2.FacetsJson = "{\"x\":1e200}";
        e.Add([d1, d2]);
        e.Commit();
        var fq = new FacetQuery { Requests = { new FacetRequest { Field = "x", Interval = 1 } } };
        var r = e.Current.Search("metric", new SearchOptions { Cache = false, Facets = fq });
        Assert.Equal(2, r.Total);
        Assert.Equal(2, r.Facets!.Counts.Single().NumDocs);
    }

    [Fact]
    public void QuotedPhraseRequiresContiguousSequence()
    {
        string dir = NewDir();
        using var e = Open(dir);
        e.Add([
            Doc("split", "red car", "filler words here and car blue elsewhere"),
            Doc("exact", "misc", "a red car blue painted nicely"),
            Doc("rep1", "once", "very nice car"),
            Doc("rep2", "twice", "very very nice car"),
        ]);
        var r = e.Current.Search("\"red car blue\"", new SearchOptions { Cache = false, Prefix = false });
        Assert.Equal("exact", r.Hits[0].Id);
        Assert.True(r.Hits[0].PhraseOk);
        Assert.False(r.Hits.Single(h => h.Id == "split").PhraseOk);

        var r2 = e.Current.Search("\"very very\"", new SearchOptions { Cache = false, Prefix = false });
        Assert.Equal("rep2", r2.Hits[0].Id);
        Assert.True(r2.Hits[0].PhraseOk);
        Assert.False(r2.Hits.Single(h => h.Id == "rep1").PhraseOk);
    }

    [Fact]
    public void SnippetPrefersDistinctQueryWords()
    {
        string dir = NewDir();
        using var e = Open(dir);
        // 50 words of "the" repeated, then a passage with both "the" and "telescope".
        string repeated = string.Join(' ', Enumerable.Repeat("the filler", 25));
        e.Add([Doc("s1", "Astronomy", repeated + " " + string.Join(' ', Enumerable.Repeat("plain", 40)) + " the telescope observed mars")]);
        var r = e.Current.Search("the telescope", new SearchOptions { Cache = false, Prefix = false });
        var snip = SearchIndex.MakeSnippet(r.Hits[0], r, maxWords: 12);
        string text = string.Concat(snip.Parts.Select(p => p.Text));
        Assert.Contains("telescope", text);
    }

    [Fact]
    public void BuildStreamingSinglePassLaterLineWins()
    {
        string work = NewDir();
        Directory.CreateDirectory(work);
        string jsonl = Path.Combine(work, "docs.jsonl");
        File.WriteAllLines(jsonl, [
            "{\"id\":\"a\",\"title\":\"Old A\",\"chunks\":[{\"text\":\"obsolete content alpha\"}]}",
            "{\"id\":\"b\",\"title\":\"Only B\",\"chunks\":[{\"text\":\"steady content beta\"}]}",
            "{\"id\":\"a\",\"title\":\"New A\",\"chunks\":[{\"text\":\"fresh content gamma\"}]}",
        ]);
        string outDir = Path.Combine(work, "idx");
        Builder.BuildStreaming(jsonl, outDir, int.MaxValue, reorder: false, maxChunks: 1000, _ => { });
        using var e = RapuEngine.Open(outDir, new RapuEngine.Options { ReadOnly = true });
        Assert.Equal(2, e.Current.Stats().Docs);
        Assert.Empty(e.Current.Search("obsolete", new SearchOptions { Cache = false }).Hits);
        var r = e.Current.Search("fresh", new SearchOptions { Cache = false });
        Assert.Single(r.Hits);
        Assert.Equal("New A", r.Hits[0].Title);
        var snips = SearchIndex.MakeSnippets(r.Hits, r);
        Assert.Single(snips);
        Assert.Contains(snips[0].Parts, p => p.Match);
    }

    [Fact]
    public void FreezeUsesIncrementalExtraVocabForTypos()
    {
        string dir = NewDir();
        using var e = Open(dir);
        e.Add([
            Doc("b1", "Base one", "encyclopedia history"),
            Doc("b2", "Base two", "encyclopedia science"),
        ]);
        e.Commit();
        e.WaitForVocab();
        var baseVocab = e.Current.Vocab;
        Assert.NotNull(baseVocab);
        Assert.Null(e.Current.ExtraVocab);

        // Add new docs with a brand-new term and freeze: base Vocab stays untouched, ExtraVocab serves typos.
        e.Add([
            Doc("n1", "New one", "astrophysics observatory"),
            Doc("n2", "New two", "astrophysics telescope"),
        ]);
        e.Commit();
        e.WaitForVocab();
        Assert.Same(baseVocab, e.Current.Vocab);
        Assert.NotNull(e.Current.ExtraVocab);

        var r = e.Current.Search("astrophsics", new SearchOptions { Cache = false, Fuzzy = true });
        Assert.Equal(2, r.Total);
        Assert.True(r.Corrections.TryGetValue("astrophsics", out var fix) && fix == "astrophysics");
    }

    static DocInput Doc(string id, string title, params string[] chunks)
    {
        var d = new DocInput { Id = id, Title = title };
        foreach (var c in chunks) d.Chunks.Add((c, null));
        return d;
    }
}
