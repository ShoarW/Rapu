namespace DocSearch.Tests;

/// <summary>Columns: numbers per doc kept beside the index must act exactly like the same numbers inside the docs.</summary>
public sealed class ColumnTests : IDisposable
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

    static RapuEngine Open(string dir)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "search.json"), IndexFixture.Config); // boost: inlinks
        return RapuEngine.Open(dir, new RapuEngine.Options { FreezeChunks = int.MaxValue, MergeFactor = 1000 });
    }

    static readonly FacetQuery Counts = new() { Requests = { new FacetRequest { Field = "type", Size = 10 }, new FacetRequest { Field = "born" } } };

    static FacetQuery Range(double lo, double hi) => new()
    {
        Filters = { new FacetFilter { Field = "inlinks", HasRange = true, Min = lo, Max = hi } },
        Requests = { new FacetRequest { Field = "type", Size = 10 } },
    };

    static void Same(RapuEngine a, RapuEngine b, IEnumerable<string> qs, Func<SearchOptions> opts)
    {
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in qs)
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, a.Current.Search(q, opts())), Compare.ResultJson(q, b.Current.Search(q, opts())),
                anyPath: true, countsOnly: false, out _, ref delta));
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
    }

    static void SameEveryWay(RapuEngine a, RapuEngine b, List<string> qs)
    {
        Same(a, b, qs, () => new SearchOptions { Cache = false, Fuzzy = false, Facets = Counts });
        Same(a, b, qs, () => new SearchOptions { Cache = false, Fuzzy = false, Limit = 30, Sort = new SortSpec("inlinks", true) });
        Same(a, b, qs, () => new SearchOptions { Cache = false, Fuzzy = false, Limit = 30, Sort = new SortSpec("inlinks", false) });
        Same(a, b, qs.Append(""), () => new SearchOptions { Cache = false, Fuzzy = false, Facets = Range(100, 5000) });
        Same(a, b, qs, () => new SearchOptions { Cache = false, Fuzzy = false, Facets = Range(double.NegativeInfinity, 3) });
        // In sort order, exactly (ties go by boost then index order, the same on both sides).
        foreach (var q in qs.Take(40))
        {
            var o = new SearchOptions { Cache = false, Fuzzy = false, Limit = 50, Sort = new SortSpec("inlinks", true) };
            Assert.Equal(a.Current.Search(q, o).Hits.Select(h => h.Id), b.Current.Search(q, o).Hits.Select(h => h.Id));
        }
    }

    [Fact]
    public void ColumnActsLikeTheDocsOwnNumbers()
    {
        var corpus = new Corpus(11);
        var docs = corpus.Docs(6_000, "d");
        var qs = corpus.Queries(docs, 8);
        string dirA = NewDir(), dirB = NewDir();
        using var a = Open(dirA);
        var b = Open(dirB);
        try
        {
            var column = docs.Where(d => d.Inlinks != null).Select(d => KeyValuePair.Create(d.Id, (double)d.Inlinks!.Value)).ToList();
            // Before any doc exists: the values wait for their docs.
            b.SetColumn("inlinks", column.Take(column.Count / 2));
            int part = 0;
            foreach (var chunk in docs.Chunk(1_500))
            {
                a.Add(chunk.Select(d => d.ToInput()).ToList());
                b.Add(chunk.Select(d =>
                {
                    int? keep = d.Inlinks;
                    d.Inlinks = null; // the same doc without the number inside it
                    var input = d.ToInput();
                    d.Inlinks = keep;
                    return input;
                }).ToList());
                if (++part < 4)
                {
                    a.Commit();
                    b.Commit();
                } // three frozen segments and a live one
            }
            b.SetColumn("inlinks", column.Skip(column.Count / 2), merge: true);
            Assert.Equal(column.Count, b.Current.Columns["inlinks"].Count);
            SameEveryWay(a, b, qs);

            // Counted against the docs themselves.
            int want = docs.Count(d => d.Inlinks is >= 100 and <= 5000);
            Assert.Equal(want, b.Current.Search("", new SearchOptions { Cache = false, Facets = Range(100, 5000) }).Total);

            // Kept across a restart, and through a merge (docs get new places; the column follows their ids).
            b.Dispose();
            b = Open(dirB);
            SameEveryWay(a, b, qs);
            b.Commit();
            b.Optimize();
            a.Commit();
            a.Optimize();
            SameEveryWay(a, b, qs);
        }
        finally
        {
            b.Dispose();
        }
    }

    [Fact]
    public void ReplaceMergeAndDrop()
    {
        using var e = Open(NewDir());
        var docs = new[] { "one", "two", "three", "four" }.Select(id =>
        {
            var d = new DocInput { Id = id, Title = id, FacetsJson = "{\"inlinks\":5}" };
            d.Chunks.Add(("alpha beta " + id, null));
            return d;
        }).ToList();
        e.Add(docs);
        List<string> Order(string field, bool desc) =>
            e.Current.Search("alpha", new SearchOptions { Cache = false, Sort = new SortSpec(field, desc) }).Hits.Select(h => h.Id).ToList();

        e.SetColumn("rank", [new("one", 4), new("two", 3), new("three", 2), new("ghost", 9)]);
        Assert.Equal(["one", "two", "three", "four"], Order("rank", true)); // no value: last
        Assert.Equal(["three", "two", "one", "four"], Order("rank", false));

        e.SetColumn("rank", [new("four", 10), new("one", double.NaN)], merge: true);
        Assert.Equal(["four", "two", "three", "one"], Order("rank", true));

        e.SetColumn("rank", [new("three", 1)]); // the whole column now
        Assert.Equal(["three"], Order("rank", true).Take(1));
        Assert.Equal(1, e.Current.Columns["rank"].Count);

        // A column wins over the docs' own field of the same name: here it decides the boost (config: inlinks).
        var plain = e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList();
        e.SetColumn("inlinks", [new("four", 1_000_000)]);
        Assert.Equal("four", e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits[0].Id);
        Assert.True(e.DropColumn("inlinks"));
        Assert.Equal(plain, e.Current.Search("alpha", new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList());

        Assert.True(e.DropColumn("rank"));
        Assert.False(e.DropColumn("rank"));
        Assert.False(SortTop.IsNumberField(e.Current.Segments, "rank"));
        Assert.Throws<ArgumentException>(() => e.SetColumn("../x", []));
    }
}
