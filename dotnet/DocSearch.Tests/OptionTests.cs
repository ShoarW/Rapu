namespace DocSearch.Tests;

/// <summary>RapuEngine.Options.ThreadsPerSearch, FolderStorage's memoryMap and CompressionLevel change speed and size, never results.</summary>
[Collection("index")]
public class OptionTests(IndexFixture fx)
{
    static FacetQuery UiFacets()
    {
        var q = new FacetQuery();
        foreach (var (f, n) in new[] { ("type", 15), ("category", 20), ("born", 10) }) q.Requests.Add(new FacetRequest { Field = f, Size = n });
        return q;
    }

    [Fact]
    public void OneThreadAndNoMemoryMapsFindTheSame()
    {
        var ro = new RapuEngine.Options { ReadOnly = true };
        using var a = RapuEngine.Open(fx.Dir, ro);
        using var b = RapuEngine.Open(new FolderStorage(fx.Dir, memoryMap: false), new RapuEngine.Options { ReadOnly = true, ThreadsPerSearch = 1 });
        Assert.True(a.Current.SegmentStats().Count > 1, "the parallel paths need several segments");
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in fx.Corpus.Queries(fx.Docs.Values.ToList()).Append(""))
        {
            SearchOptions O() => new() { Cache = false, Fuzzy = false, Facets = UiFacets(), Limit = 20 };
            var ra = a.Current.Search(q, O());
            var rb = b.Current.Search(q, O());
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, ra), Compare.ResultJson(q, rb), anyPath: false, countsOnly: false, out _, ref delta));
            var sa = SearchIndex.MakeSnippets(ra.Hits, ra);
            var sb = SearchIndex.MakeSnippets(rb.Hits, rb);
            for (int i = 0; i < sa.Length; i++)
                if (!sa[i].Parts.SequenceEqual(sb[i].Parts)) bad.Add($"{q}: snippet {i} differs");
        }
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
    }

    [Fact]
    public void CompressionLevelChangesSizeNotText()
    {
        var docs = fx.Corpus.Docs(3_000, "z").Select(d => d.ToInput()).ToList();
        string Build(MemoryStorage mem, int level)
        {
            using (var ingest = Ingest.Create(mem, new Ingest.Options { CompressionLevel = level }))
            {
                ingest.Add(docs);
                ingest.Complete();
            }
            using var e = RapuEngine.Open(mem, new RapuEngine.Options { ReadOnly = true });
            return e.Read(ix => string.Join("\n", docs.Take(200).Select(d => string.Join("|", ix.Get(d.Id)!.Value.Chunks.Select(c => c.Text)))));
        }
        Assert.Equal(Build(new MemoryStorage("z1"), 1), Build(new MemoryStorage("z19"), 19));
        Assert.Throws<ArgumentOutOfRangeException>(() => Ingest.Create(new MemoryStorage("bad"), new Ingest.Options { CompressionLevel = 30 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RapuEngine.Open(new MemoryStorage("bad2"), new RapuEngine.Options { CompressionLevel = 0 }));
    }

    [Fact]
    public void MemoryLimitSplitsSegmentsNotResults()
    {
        var docs = fx.Corpus.Docs(3_000, "m").Select(d => d.ToInput()).ToList();
        MemoryStorage Build(string name, int? mb)
        {
            var mem = new MemoryStorage(name);
            using var ingest = Ingest.Create(mem, new Ingest.Options { MemoryLimitMB = mb });
            ingest.Add(docs);
            ingest.Complete();
            return mem;
        }
        var ro = new RapuEngine.Options { ReadOnly = true };
        using var whole = RapuEngine.Open(Build("whole", null), ro);
        using var split = RapuEngine.Open(Build("split", 2), ro);
        Assert.Single(whole.Current.SegmentStats());
        Assert.True(split.Current.SegmentStats().Count > 2, $"{split.Current.SegmentStats().Count} segments under 2 MB");

        var bad = new List<string>();
        double delta = 0;
        foreach (var q in fx.Corpus.Queries(fx.Docs.Values.ToList()).Take(150).Append(""))
        {
            SearchOptions O() => new() { Cache = false, Fuzzy = false, Facets = UiFacets(), Limit = 20 };
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, whole.Current.Search(q, O())), Compare.ResultJson(q, split.Current.Search(q, O())),
                anyPath: false, countsOnly: false, out _, ref delta));
        }
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
        Assert.Throws<ArgumentOutOfRangeException>(() => Ingest.Create(new MemoryStorage("bad"), new Ingest.Options { MemoryLimitMB = 0 }));
    }

    [Fact]
    public void OptimizeMergesOnlyWhatFits()
    {
        var docs = fx.Corpus.Docs(3_000, "o").Select(d => d.ToInput()).ToList();
        var mem = new MemoryStorage("optimize");
        using (var ingest = Ingest.Create(mem, new Ingest.Options { MemoryLimitMB = 2 }))
        {
            ingest.Add(docs);
            ingest.Complete();
        }
        int before;
        using (var tight = RapuEngine.Open(mem, new RapuEngine.Options { MemoryLimitMB = 1 }))
        {
            before = tight.Current.SegmentStats().Count;
            tight.Optimize(); // no two segments fit in 1 MB, so nothing merges
            Assert.Equal(before, tight.Current.SegmentStats().Count);
        }
        using var roomy = RapuEngine.Open(mem);
        roomy.Optimize();
        Assert.Single(roomy.Current.SegmentStats());
        Assert.Equal(docs.Count, roomy.Current.SegmentStats().Single().Docs);
    }
}
