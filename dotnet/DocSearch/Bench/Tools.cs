using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DocSearch;


/// <summary>
/// Diff of two result dumps. Hits may differ only by the order of equal scores (doc order is an
/// index detail): per query, the score lists must be equal, and the ids equal as sets within each
/// run of equal scores (except the last run, which a page boundary may cut at different docs).
/// </summary>
public static class Compare
{
    /// <summary>One result as a dump line: {"q", "total", "path", "hits": [[id, score, matched], ...], "facets"?}.</summary>
    public static void WriteResult(Utf8JsonWriter w, string q, SearchResult r)
    {
        w.WriteStartObject();
        w.WriteString("q", q);
        w.WriteNumber("total", r.Total);
        w.WriteString("path", r.Path);
        w.WriteStartArray("hits");
        foreach (var h in r.Hits)
        {
            w.WriteStartArray();
            w.WriteStringValue(h.Id);
            w.WriteNumberValue((double)h.Score);
            w.WriteNumberValue(h.Matched);
            w.WriteEndArray();
        }
        w.WriteEndArray();
        if (r.Facets != null) SearchApi.WriteFacets(w, r.Facets);
        w.WriteEndObject();
    }

    public static string ResultJson(string q, SearchResult r)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) WriteResult(w, q, r);
        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    public static int Run(string a, string b, bool anyPath = false, bool countsOnly = false)
    {
        var la = File.ReadAllLines(a).Where(l => l.Length > 0).ToList();
        var lb = File.ReadAllLines(b).Where(l => l.Length > 0).ToList();
        if (la.Count != lb.Count) Console.WriteLine($"query counts differ: {la.Count} vs {lb.Count}");
        int same = 0, ties = 0, diff = 0;
        double maxDelta = 0;
        for (int i = 0; i < Math.Min(la.Count, lb.Count); i++)
        {
            var issues = Diff(la[i], lb[i], anyPath, countsOnly, out bool exact, ref maxDelta);
            if (issues.Count > 0)
            {
                if (diff++ < 10) Console.WriteLine(issues[0]);
            }
            else if (exact) same++;
            else ties++;
        }
        Console.WriteLine($"{same} identical, {ties} differ only in tie order, {diff} differ (of {la.Count}); max score delta {maxDelta:G3}");
        return diff == 0 ? 0 : 1;
    }

    /// <summary>
    /// The differences between two dump lines of the same query, as one line ("query": issue; issue),
    /// or none. exact: also the same hit order.
    /// </summary>
    public static List<string> Diff(string a, string b, bool anyPath, bool countsOnly, out bool exact, ref double maxDelta)
    {
        using var x = JsonDocument.Parse(a);
        using var y = JsonDocument.Parse(b);
        var xr = x.RootElement;
        var yr = y.RootElement;
        string q = xr.GetProperty("q").GetString()!;
        var issues = new List<string>();
        if (q != yr.GetProperty("q").GetString()) throw new InvalidDataException($"different queries: {q} vs {yr.GetProperty("q")}");
        if (xr.GetProperty("total").GetInt32() != yr.GetProperty("total").GetInt32())
            issues.Add($"total {xr.GetProperty("total")} vs {yr.GetProperty("total")}");
        static string P(string s) => s == "pruned" ? "full" : s;
        if (xr.TryGetProperty("facets", out var fx) != yr.TryGetProperty("facets", out var fy) ||
            (fx.ValueKind != JsonValueKind.Undefined && FacetsText(fx, fy) != FacetsText(fy, fx)))
            issues.Add($"facet counts differ\n    {Cut(FacetsText(fx, fy))}\n    {Cut(FacetsText(fy, fx))}");
        if (!anyPath && P(xr.GetProperty("path").GetString()!) != P(yr.GetProperty("path").GetString()!))
            issues.Add($"path {xr.GetProperty("path")} vs {yr.GetProperty("path")}");
        var hx = xr.GetProperty("hits").EnumerateArray().Select(h => (Id: h[0].GetString()!, S: h[1].GetDouble())).ToList();
        var hy = yr.GetProperty("hits").EnumerateArray().Select(h => (Id: h[0].GetString()!, S: h[1].GetDouble())).ToList();
        if (countsOnly) { hx.Clear(); hy.Clear(); }
        exact = hx.Select(h => h.Id).SequenceEqual(hy.Select(h => h.Id)) && hx.Select(h => h.S).SequenceEqual(hy.Select(h => h.S));
        bool tieOnly = false;
        if (!exact && hx.Count == hy.Count)
        {
            tieOnly = true;
            for (int k = 0; k < hx.Count; k++)
            {
                maxDelta = Math.Max(maxDelta, Math.Abs(hx[k].S - hy[k].S));
                if (hx[k].S != hy[k].S) tieOnly = false;
            }
            if (tieOnly)
            {
                for (int s = 0; s < hx.Count;)
                {
                    int e = s;
                    while (e < hx.Count && hx[e].S == hx[s].S) e++;
                    if (e < hx.Count && !hx.Skip(s).Take(e - s).Select(h => h.Id).Order()
                            .SequenceEqual(hy.Skip(s).Take(e - s).Select(h => h.Id).Order()))
                        tieOnly = false;
                    s = e;
                }
            }
        }
        if (!exact && !tieOnly)
            issues.Add($"hits\n    {string.Join(" ", hx.Select(h => $"{h.Id}:{h.S:F4}"))}\n    {string.Join(" ", hy.Select(h => $"{h.Id}:{h.S:F4}"))}");
        return issues.Count == 0 ? issues : [$"{JsonSerializer.Serialize(q, AppJsonStr2.Default.String)}: {string.Join("; ", issues)}"];
    }

    static string Cut(string s) => s.Length <= 400 ? s : s[..400] + "...";

    /// <summary>The facets as text, without a field's "more" when the other dump left it out (top values found without counting the rest).</summary>
    static string FacetsText(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != JsonValueKind.Object) return a.GetRawText();
        var sb = new System.Text.StringBuilder();
        foreach (var field in a.EnumerateObject())
        {
            sb.Append(field.Name).Append('{');
            bool otherHasMore = b.ValueKind == JsonValueKind.Object && b.TryGetProperty(field.Name, out var bf) &&
                                bf.ValueKind == JsonValueKind.Object && bf.TryGetProperty("more", out _);
            if (field.Value.ValueKind != JsonValueKind.Object) sb.Append(field.Value.GetRawText());
            else
                foreach (var p in field.Value.EnumerateObject())
                    if (p.Name != "more" || otherHasMore) sb.Append(p.Name).Append('=').Append(p.Value.GetRawText()).Append(';');
            sb.Append('}');
        }
        return sb.ToString();
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
partial class AppJsonStr2 : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>Dev aid: decode speed of the postings codec over every list with at least one full block.</summary>
internal static class CodecBench
{
    public static void Run(SegmentData s)
    {
        var lists = new List<(int Post, int Df)>();
        s.ForEachTerm((_, d0, d1, p0, p1) =>
        {
            if (d0 >= 128) lists.Add((p0, d0));
            if (d1 >= 128) lists.Add((p1, d1));
        });
        long total = lists.Sum(x => (long)x.Df);
        var ids = new uint[s.NumChunks];
        var tfs = new uint[s.NumChunks];
        long sink = 0;
        for (int rep = 0; rep < 2; rep++)
            foreach (var (p, df) in lists) sink += Postings.Decode(s.Buf, p, df, ids, tfs);
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int rep = 0; rep < 5; rep++)
            foreach (var (p, df) in lists) sink += Postings.Decode(s.Buf, p, df, ids, tfs);
        double ns = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalNanoseconds / (5.0 * total);
        // Scoring-like scatter: decode + accumulate into a per-chunk array.
        var acc = new float[s.NumChunks];
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int rep = 0; rep < 5; rep++)
            foreach (var (p, df) in lists)
            {
                int n = Postings.Decode(s.Buf, p, df, ids, tfs);
                for (int i = 0; i < n; i++) acc[ids[i]] += tfs[i];
            }
        double ns2 = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalNanoseconds / (5.0 * total);
        Console.WriteLine($"{lists.Count} lists, {total} postings: decode {ns:F2} ns/posting, decode+accumulate {ns2:F2} ns/posting ({sink & 1})");
    }
}

/// <summary>Dev aid: where snippet time goes (store read + inflate, record parse, tokenize, the rest).</summary>
static class SnipProf
{
    public static void Run(string dir, string queryFile)
    {
        using var e = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var ix = e.Current;
        var o = new SearchOptions { Cache = false, Fuzzy = true };
        var results = File.ReadAllLines(queryFile).Where(x => x.Length > 0).Select(q => ix.Search(q, o)).ToList();
        int nHits = results.Sum(r => r.Hits.Count);
        foreach (var s in ix.Frozen) s.Data.StoreBench();
        void Clear() { foreach (var s in ix.Frozen) s.Data.ClearStoreCache(); }
        double Time(Action a) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); a(); return System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds; }
        for (int rep = 0; rep < 2; rep++)
        {
            Clear();
            double cold = Time(() => { foreach (var r in results) foreach (var h in r.Hits) SearchIndex.MakeSnippet(h, r); });
            double warm = Time(() => { foreach (var r in results) foreach (var h in r.Hits) SearchIndex.MakeSnippet(h, r); });
            Clear();
            double read = Time(() => { foreach (var r in results) foreach (var h in r.Hits) h.Seg.ReadChunk(h.Chunk); });
            double readWarm = Time(() => { foreach (var r in results) foreach (var h in r.Hits) h.Seg.ReadChunk(h.Chunk); });
            var texts = results.SelectMany(r => r.Hits.Select(h => h.Seg.ReadChunk(h.Chunk).Text)).ToList();
            double tok = Time(() => { foreach (var t in texts) Tokenizer.Spans(t); });
            Console.WriteLine($"{nHits} snippets: cold cache {cold / nHits * 1000:F1}us each, warm {warm / nHits * 1000:F1}us | " +
                $"ReadChunk cold {read / nHits * 1000:F1}us warm {readWarm / nHits * 1000:F1}us | tokenize {tok / nHits * 1000:F1}us | " +
                $"avg text {texts.Average(t => t.Length):F0} chars");
        }
    }
}

/// <summary>
/// Deterministic "hard" queries for pruning work (data/hard.txt): few full matches mixed with stop
/// words, missing words, prefixes and typos, made from the words of a query file. The generator's
/// arithmetic copies the original script's (double-precision multiply, then the low 31 bits), so the
/// same file comes out.
/// </summary>
public static class HardQueries
{
    public static void Write(string queriesPath, string outPath)
    {
        var qs = File.ReadAllText(queriesPath).Trim().Split('\n');
        int seed = 12345;
        double Rnd()
        {
            double p = (double)seed * 1103515245.0 + 12345.0;
            seed = (int)((long)p & 0x7fffffff);
            return seed / (double)0x7fffffff;
        }
        T Pick<T>(T[] a) => a[(int)Math.Floor(Rnd() * a.Length)];
        string[] stop = ["of", "the", "and", "in", "a", "to", "is", "was", "for", "on", "with", "by", "as", "at", "from"];
        string[] common = ["france", "war", "city", "river", "music", "film", "school", "king", "church", "world", "history", "people"];
        var words = qs.SelectMany(q => System.Text.RegularExpressions.Regex.Split(q.ToLowerInvariant(), @"\s+")).Where(w => w.Length > 3).ToArray();
        var lines = new List<string>();
        for (int i = 0; i < 400; i++)
        {
            string w = Pick(words), c = Pick(common), s = Pick(stop);
            lines.Add((i % 8) switch
            {
                0 => $"{w} {s} {c}",
                1 => $"{s} {w} {(s == "the" ? "of" : "the")} {c}",
                2 => $"{w} {Pick(words)} {s}",
                3 => $"{c} {s} {w[..3]}", // prefix last word
                4 => $"{w}zq {s} {c}", // missing word
                5 => $"{w[..^1]}{(w[^1] == 'e' ? "a" : "e")} {s} {c} ", // typo, no prefix
                6 => $"{s} {c}",
                _ => $"{c} {Pick(common)} {s} {Pick(stop)} {w}",
            });
        }
        File.WriteAllText(outPath, string.Join("\n", lines) + "\n");
    }
}
