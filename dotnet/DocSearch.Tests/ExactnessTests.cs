namespace DocSearch.Tests;

/// <summary>
/// Speed-ups must not change results: each fast path against its reference path (the in-process
/// version of dotnet/exactcheck.sh), and the reference paths against brute force over the generated docs.
/// </summary>
[Collection("index")]
public class ExactnessTests(IndexFixture fx)
{
    static FacetQuery Facets(params (string Field, int Size)[] fields)
    {
        var q = new FacetQuery();
        foreach (var (f, n) in fields) q.Requests.Add(new FacetRequest { Field = f, Size = n });
        return q;
    }

    static readonly FacetQuery UiFacets = Facets(("type", 15), ("category", 20), ("born", 10));

    List<string> Queries => fx.Corpus.Queries(fx.Docs.Values.ToList());

    /// <summary>Each query through `a` and `b` (settings switched by `set`), differences as text.</summary>
    List<string> Diffs(IEnumerable<string> qs, Func<SearchOptions> opts, Action<bool> set, bool anyPath = false, bool countsOnly = false,
        Func<SearchOptions>? optsB = null)
    {
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in qs)
        {
            set(false);
            string a = Compare.ResultJson(q, fx.Ix.Search(q, opts()));
            set(true);
            string b;
            try { b = Compare.ResultJson(q, fx.Ix.Search(q, (optsB ?? opts)())); }
            finally { set(false); }
            bad.AddRange(Compare.Diff(a, b, anyPath, countsOnly, out _, ref delta));
        }
        return bad;
    }

    static void Empty(List<string> bad, int of) =>
        Assert.True(bad.Count == 0, $"{bad.Count} of {of} queries differ:\n{string.Join("\n", bad.Take(5))}");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PrunedEqualsUnpruned(bool fuzzy, bool facets)
    {
        var qs = Queries;
        foreach (bool prefix in new[] { true, false })
            Empty(Diffs(qs, () => new SearchOptions { Cache = false, Fuzzy = fuzzy, Prefix = prefix, Facets = facets ? UiFacets : null },
                off => SearchIndex.Pruning = !off), qs.Count);
    }

    [Fact]
    public void PrunedEqualsUnprunedDeepPages()
    {
        var qs = Queries;
        Empty(Diffs(qs, () => new SearchOptions { Cache = false, Limit = 100 }, off => SearchIndex.Pruning = !off), qs.Count);
    }

    [Fact]
    public void TopFacetValuesEqualFullCount()
    {
        int was = FacetRun.TopMinDocs;
        FacetRun.TopMinDocs = 500; // the test index is small: let mid-sized matches take the top-values path too
        try
        {
            var qs = Queries;
            var fq = Facets(("type", 3), ("category", 20), ("born", 10));
            Empty(Diffs(qs, () => new SearchOptions { Cache = false, Facets = fq }, off => FacetRun.TopOff = off), qs.Count);
            // And the path was taken (it leaves "more" out).
            int used = qs.Sum(q => fx.Ix.Search(q, new SearchOptions { Cache = false, Facets = fq }).Facets!.Counts.Count(c => c.More < 0));
            Assert.True(used > 10, $"top-values path used on {used} facets");
        }
        finally
        {
            FacetRun.TopMinDocs = was;
        }
    }

    [Fact]
    public void FastEqualsExhaustiveCounts()
    {
        var qs = Queries;
        Empty(Diffs(qs, () => new SearchOptions { Cache = false, Facets = UiFacets }, _ => { },
            anyPath: true, countsOnly: true, optsB: () => new SearchOptions { Cache = false, Facets = UiFacets, Exhaustive = true }), qs.Count);
    }

    /// <summary>Totals and hits against brute force: docs with a chunk holding every word.</summary>
    [Fact]
    public void MatchesEqualBruteForce()
    {
        var bad = new List<string>();
        var qs = fx.Corpus.PlainQueries(120);
        foreach (var q in qs)
        {
            var words = q.Split(' ');
            var want = fx.Docs.Values.Where(d => d.Matches(words)).Select(d => d.Id).ToHashSet();
            // One more than match: the page is filled with docs matching some of the words, which mustn't count.
            var r = fx.Ix.Search(q, new SearchOptions { Cache = false, Prefix = false, Fuzzy = false, Limit = Math.Min(want.Count, 3000) + 1 });
            var got = r.Hits.Where(h => h.Matched == words.Distinct().Count()).Select(h => h.Id).ToHashSet();
            if (r.Total != want.Count)
                bad.Add($"{q}: total {r.Total}, brute force {want.Count}; only found: {string.Join(" ", got.Except(want).Take(5))}; only brute force: {string.Join(" ", want.Except(got).Take(5))}");
            else if (want.Count <= 3000 && !got.SetEquals(want)) bad.Add($"{q}: hits differ");
        }
        Empty(bad, qs.Count);
    }

    /// <summary>Facet counts against brute force over every matching doc.</summary>
    [Fact]
    public void FacetCountsEqualBruteForce()
    {
        var bad = new List<string>();
        var qs = fx.Corpus.PlainQueries(120);
        var fq = Facets(("type", 100), ("category", 1000), ("born", 10));
        foreach (var q in qs)
        {
            var words = q.Split(' ');
            var docs = fx.Docs.Values.Where(d => d.Matches(words)).ToList();
            var r = fx.Ix.Search(q, new SearchOptions { Cache = false, Prefix = false, Fuzzy = false, Facets = fq });
            var c = r.Facets!.Counts.ToDictionary(x => x.Field);
            void Check(string field, IEnumerable<string> values, int size)
            {
                var want = values.GroupBy(v => v).Select(g => (g.Key, Count: g.Count()))
                    .OrderByDescending(x => x.Count).ThenBy(x => x.Key, StringComparer.Ordinal).Take(size).ToList();
                var got = c.TryGetValue(field, out var fc) ? fc.Values : [];
                if (!got.SequenceEqual(want))
                    bad.Add($"{q}: {field} {string.Join(",", got.Take(4))} vs brute force {string.Join(",", want.Take(4))}");
            }
            Check("type", docs.Select(d => d.Type), 100);
            Check("category", docs.SelectMany(d => d.Cats), 1000);
            if (docs.Count == 0) continue;
            if (c["type"].Docs != docs.Count) bad.Add($"{q}: type docs {c["type"].Docs} vs {docs.Count}");
            var born = docs.Where(d => d.Born != null).Select(d => (double)d.Born!.Value).ToList();
            if (c["born"].NumDocs != born.Count || (born.Count > 0 && (c["born"].Min != born.Min() || c["born"].Max != born.Max())))
                bad.Add($"{q}: born {c["born"].NumDocs} {c["born"].Min}..{c["born"].Max} vs {born.Count}");
        }
        Empty(bad, qs.Count);
    }

    /// <summary>
    /// sort=: the page is the first `limit` of every match in sort order: docs with the field by value
    /// (ties: higher boost first), then docs without it (by boost). Filters and range filters too.
    /// </summary>
    [Theory]
    [InlineData("born", false)]
    [InlineData("born", true)]
    [InlineData("inlinks", true)]
    [InlineData("inlinks", false)]
    public void SortEqualsBruteForce(string field, bool desc)
    {
        var bad = new List<string>();
        var qs = fx.Corpus.PlainQueries(60);
        var filters = new (string Name, Func<TDoc, bool> Keep, FacetQuery? Q)[]
        {
            ("none", _ => true, null),
            ("type:Person", d => d.Type == "Person", new FacetQuery { Filters = { new FacetFilter { Field = "type", Values = { "Person" } } } }),
            ("born:1800..1950", d => d.Born is >= 1800 and <= 1950,
                new FacetQuery { Filters = { new FacetFilter { Field = "born", HasRange = true, Min = 1800, Max = 1950 } } }),
        };
        foreach (var q in qs)
        foreach (var (name, keep, fq) in filters)
        foreach (int limit in new[] { 10, 200 })
        {
            var words = q.Split(' ');
            int? Val(TDoc d) => field == "born" ? d.Born : d.Inlinks;
            var want = fx.Docs.Values.Where(d => keep(d) && d.Matches(words))
                .OrderBy(d => Val(d) == null ? 1 : 0)
                .ThenBy(d => Val(d) is int v ? (desc ? -v : v) : 0)
                .ThenByDescending(d => d.Inlinks ?? 0)
                .Select(d => (Val(d), d.Inlinks ?? 0)).ToList();
            var r = fx.Ix.Search(q, new SearchOptions { Cache = false, Prefix = false, Fuzzy = false, Limit = limit, Facets = fq, Sort = new SortSpec(field, desc) });
            var got = r.Hits.Select(h => fx.Docs[h.Id]).Select(d => (Val(d), d.Inlinks ?? 0)).ToList();
            if (r.Total != want.Count) bad.Add($"{q} [{name}]: total {r.Total} vs {want.Count}");
            else if (!got.SequenceEqual(want.Take(limit)))
                bad.Add($"{q} [{name}] limit {limit}: {string.Join(",", got.Take(6))} vs {string.Join(",", want.Take(6))}");
        }
        Empty(bad, qs.Count * filters.Length * 2);
    }
}
