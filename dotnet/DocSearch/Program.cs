using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DocSearch;

/*
 * docsearch: a search engine over normalized JSONL documents ({"id","title"?,"meta"?,"chunks":[{"text","loc"?}]}).
 *   DocSearch normalize <dump.xml.bz2> <docs.jsonl> [--bunzip2 path]       MediaWiki dump (any wiki) -> docs with facets
 *   DocSearch links    <dump.xml.bz2 or folder> <patch.jsonl>                  MediaWiki dump -> per article: inlinks (facet) and aliases (redirect titles)
 *   DocSearch patch    <docs.jsonl or folder> <patch.jsonl> <out>            merge patch lines (id, aliases, facets) into docs by id
 *   DocSearch watch    <build.log> [--port 8780]   live page for a build: progress, per-segment steps, memory/CPU/disk
 *   DocSearch build    <docs.jsonl> <indexDir> [--no-reorder] [--segment-chunks N] [--limit N] [--sample a/b] [--writers 1] [--threads N] [--memory-gb N] [--io-mbps N]   index a file or folder (default budget: 90% of the cores, 90% of RAM, disk unpaced, low priority)
 *                      (streams: memory is one segment's worth; --sample keeps ids hashing to a of b)
 *   DocSearch serve    <indexDir> [--port 8766] [--client <dir>] [--freeze N] [--name <text>] [--docs docs]   HTTP API + web UI + docs at /docs; accepts writes (name: shown in the UI)
 *   DocSearch serve    <root> --catalog [--port 8766] [--freeze N] [--read-only] [--docs docs]   named indexes under one folder: /api/indexes (create, ingest, search by name)
 *   DocSearch ingest   <docs.jsonl> <indexDir> [--no-reorder] [--segment-chunks N] [--memory-mb N] [--limit N]   index one file through the Ingest API (what a host calls)
 *   DocSearch optimize <indexDir>                                           merge everything into one segment
 *   DocSearch verify   <indexDir>                                           read every segment whole and compare with its checksums (exit 1 when damaged)
 *   DocSearch bench    <indexDir> [--threads N]
 *   DocSearch tput     <indexDir> <queries.txt>... [--threads 1,8,16,32] [--seconds 8] [--no-facets]   in-process searches/s and CPU per search (Throughput.cs)
 *   DocSearch dump     <indexDir> <queries.txt> <out.jsonl> [--fuzzy] [--exhaustive] [--filter f:v] [--range f:a..b] [--facets f1,f2]   results, for comparing builds
 *   DocSearch compare  <a.jsonl> <b.jsonl> [--any-path] [--counts-only]  diff two dumps (ties allowed to reorder; facet counts must match)
 *   DocSearch hardqueries <queries.txt> <out.txt>                         few-match queries for pruning work (data/hard.txt)
 * Against a running server (<server>: a port or a URL; see ServerBench.cs):
 *   DocSearch latency  <server> <queries.txt> [--n 300] [--vs <server>]   server time p50/p95/p99: search, + UI facets, sorted
 *   DocSearch slowest  <server> <queries.txt> [--n 300] [--top 12]        slowest queries and their biggest steps
 *   DocSearch profile  <server> <query>... [--no-facets] [--prefix 0|1]   time per step
 *   DocSearch servercmp <server> <server> <queries.txt> [--params &k=v]   totals, hits and facet counts must match
 *   DocSearch typing   <server> <queries.txt> [--n 200]                  every prefix of every query, as typed
 *   DocSearch stress   <server> <queries.txt>... [--mode ui|search|typing] [--levels 1,2,4,..] [--seconds 15] [--rates r,..]   load test (Stress.cs)
 */
// The DOCSEARCH_* experiment knobs (docs/cli.md) reach the engine only through the CLI; a host app gets the defaults.
Tuning.Source = Environment.GetEnvironmentVariable;

// Arguments each command reads by position (after the command itself); the others need one.
var needs = new Dictionary<string, int>
{
    ["build"] = 2, ["embed"] = 2, ["ingest"] = 2, ["links"] = 2, ["normalize"] = 2, ["snipprof"] = 2, ["hardqueries"] = 2, ["compare"] = 2, ["timefile"] = 2,
    ["patch"] = 3, ["dump"] = 3,
};
if (args.Length < 2 || args.Length - 1 < needs.GetValueOrDefault(args[0], 1))
{
    Console.Error.WriteLine("usage: DocSearch <command> ... (arguments: docs/cli.md)\n" +
                            "  index:   normalize links patch build ingest watch serve optimize verify\n" +
                            "  measure: bench timefile q mem tput dump compare hardqueries words fuzzcheck codecbench snipprof\n" +
                            "  server:  latency slowest profile servercmp typing cpu stress");
    if (args.Length > 0 && needs.TryGetValue(args[0], out int need)) Console.Error.WriteLine($"{args[0]}: needs {need} arguments");
    return 2;
}
string Opt(string name, string def)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}
void Log(string m) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {m}");

string cmd = args[0], dir = args[1];
switch (cmd)
{
    case "watch":
        return Watch.Run(dir, int.Parse(Opt("--port", "8780")), Opt("--client", "client"), Log);
    case "serve" when args.Contains("--catalog"):
        return RapuHttp.RunCatalog(dir, int.Parse(Opt("--port", "8766")), int.Parse(Opt("--freeze", "5000")), Log, args.Contains("--read-only"), Opt("--docs", "docs"));
    case "ingest":
    {
        // The same docs through the Ingest API, as a host would send them (build reads files faster: it parses in parallel).
        var t0 = Stopwatch.GetTimestamp();
        using var ingest = Ingest.Create(args[2], new Ingest.Options
        {
            Log = Log,
            Reorder = !args.Contains("--no-reorder"),
            SegmentChunks = int.Parse(Opt("--segment-chunks", RapuEngine.DefaultSegmentChunks.ToString())),
            MemoryLimitMB = Opt("--memory-mb", "") is { Length: > 0 } mb ? int.Parse(mb) : null,
        });
        int limit = int.Parse(Opt("--limit", int.MaxValue.ToString()));
        var batch = new List<DocInput>(1000);
        foreach (string line in File.ReadLines(dir))
        {
            if (line.Length == 0) continue;
            if (limit-- <= 0) break;
            using var jd = JsonDocument.Parse(line);
            batch.Add(DocInput.Parse(jd.RootElement));
            if (batch.Count < 1000) continue;
            ingest.Add(batch);
            batch.Clear();
        }
        ingest.Add(batch);
        ingest.Complete();
        Log($"ingested {ingest.Docs} docs into {args[2]} in {Stopwatch.GetElapsedTime(t0).TotalSeconds:F1}s, peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB");
        return 0;
    }
    case "embed":
        return Embed.Run(dir, args[2], Opt("--embedder", ""), int.Parse(Opt("--dims", "0")),
            int.Parse(Opt("--batch", "16")), int.Parse(Opt("--threads", "4")),
            int.Parse(Opt("--max-chars", "1200")), !args.Contains("--raw"), Log);
    case "serve":
        return RapuHttp.Run(dir, int.Parse(Opt("--port", "8766")), Opt("--client", "client"), int.Parse(Opt("--freeze", "5000")), Log,
            Opt("--name", ""), args.Contains("--read-only"), Opt("--docs", "docs"),
            Opt("--embedder", ""), int.Parse(Opt("--embed-dims", "0")),
            double.Parse(Opt("--embed-weight", "0"), CultureInfo.InvariantCulture));
    case "build":
    {
        string outDir = args[2];
        var (threads, memGb) = Budget.DefaultBudget();
        if (Budget.RunLimited(args, int.Parse(Opt("--threads", threads.ToString())),
                double.Parse(Opt("--memory-gb", memGb.ToString("F1", CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture),
                double.Parse(Opt("--io-mbps", "0"), CultureInfo.InvariantCulture), Log) is int code)
            return code;
        int limit = int.Parse(Opt("--limit", int.MaxValue.ToString()));
        var t0 = Stopwatch.GetTimestamp();
        Builder.BuildStreaming(dir, outDir, limit, !args.Contains("--no-reorder"),
            int.Parse(Opt("--segment-chunks", RapuEngine.DefaultSegmentChunks.ToString())), Log,
            Opt("--sample", "") is { Length: > 0 } sm ? (int.Parse(sm.Split('/')[0]), int.Parse(sm.Split('/')[1])) : null,
            int.Parse(Opt("--writers", "1")));
        Log($"built {outDir} in {Stopwatch.GetElapsedTime(t0).TotalSeconds:F1}s");
        return 0;
    }
    case "links":
    case "patch":
    {
        // Same budget as build: 90% of the cores, 90% of RAM, low priority.
        var (threads, memGb) = Budget.DefaultBudget();
        int th = int.Parse(Opt("--threads", threads.ToString()));
        if (Budget.RunLimited(args, th,
                double.Parse(Opt("--memory-gb", memGb.ToString("F1", CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture),
                double.Parse(Opt("--io-mbps", "0"), CultureInfo.InvariantCulture), Log) is int code)
            return code;
        if (cmd == "links") WikiLinks.Run(dir, args[2], Opt("--bunzip2", "bunzip2"), Math.Max(1, Environment.ProcessorCount / 2), Log);
        else Patch.Run(dir, args[2], args[3], Math.Max(1, Environment.ProcessorCount / 4), Log);
        return 0;
    }
    case "normalize":
        Normalize.Run(dir, args[2], Opt("--bunzip2", "bunzip2"), Log);
        return 0;
    case "verify":
    {
        // Every segment read whole and compared with the checksums taken when it was written. Exit 1 when any differs.
        var t0 = Stopwatch.GetTimestamp();
        using var e = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true, Log = Log });
        double openMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var t1 = Stopwatch.GetTimestamp();
        var r = e.Verify();
        foreach (string p in r.Problems) Console.WriteLine($"DAMAGED {p}");
        Console.WriteLine($"{r.Segments} segments read in {Stopwatch.GetElapsedTime(t1).TotalMilliseconds:F0}ms (opened in {openMs:F0}ms): {r.Problems.Count} damaged" +
                          (r.WithoutChecksums > 0 ? $", {r.WithoutChecksums} written before checksums (not checked; optimize or rebuild to give them one)" : ""));
        return r.Problems.Count > 0 ? 1 : 0;
    }
    case "optimize":
    {
        using var e = RapuEngine.Open(dir, new RapuEngine.Options { Log = Log });
        e.Commit();
        e.Optimize();
        return 0;
    }
    case "snipprof":
        SnipProf.Run(dir, args[2]);
        return 0;
    case "codecbench":
    {
        using var e = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        foreach (var s in e.Current.Frozen) CodecBench.Run(s.Data);
        return 0;
    }
    case "latency" or "slowest" or "profile" or "servercmp" or "typing" or "cpu":
        return ServerBench.Run(cmd, args);
    case "stress":
        return Stress.Run(args);
    case "hardqueries":
        HardQueries.Write(args[1], args[2]);
        return 0;
    case "compare":
        return Compare.Run(args[1], args[2], args.Contains("--any-path"), args.Contains("--counts-only"));
    case "bench":
        Bench.Run(dir, int.Parse(Opt("--threads", Environment.ProcessorCount.ToString())));
        return 0;
    case "dump":
        Dump(dir, args[2], args[3], args.Contains("--fuzzy"), args.Contains("--exhaustive"),
            FacetQuery.Parse(k => args.Select((a, i) => (a, i)).Where(x => x.a == "--" + k && x.i + 1 < args.Length).Select(x => args[x.i + 1])));
        return 0;
    case "tput":
        return Throughput.Run(dir, args);
    case "timefile":
    {
        // Dev aid: latency over a query file (fuzzy off unless --fuzzy), plus the slowest queries.
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var ix = d.Current;
        var qs = File.ReadAllLines(args[2]).Where(x => x.Length > 0).ToList();
        var o = new SearchOptions
        {
            Cache = false, Fuzzy = args.Contains("--fuzzy"),
            Facets = FacetQuery.Parse(k => args.Select((a, i) => (a, i)).Where(x => x.a == "--" + k && x.i + 1 < args.Length).Select(x => args[x.i + 1])),
        };
        for (int rep = 0; rep < 3; rep++) foreach (var q in qs) ix.Search(q, o);
        var per = new List<(double Ms, string Q, string Path)>();
        var single = new List<double>();
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        long alloc0 = GC.GetTotalAllocatedBytes(true);
        foreach (var q in qs)
        {
            var ts = new List<double>();
            SearchResult r = null!;
            for (int i = 0; i < 5; i++) { r = ix.Search(q, o); ts.Add(r.TookMs); single.Add(r.TookMs); }
            ts.Sort();
            per.Add((ts[2], q, r.Path));
        }
        var all = per.Select(x => x.Ms).OrderBy(x => x).ToList();
        double P(double f) => all[Math.Min(all.Count - 1, (int)(f * all.Count))];
        Console.WriteLine($"dense lists: {ix.Frozen.Sum(s => s.Data.DenseBytes) >> 20}MB, index {ix.Frozen.Sum(s => (long)s.Data.Buf.Length) >> 20}MB");
        Console.WriteLine($"{qs.Count} queries: mean {all.Average():F3}ms p50 {P(0.5):F3} p95 {P(0.95):F3} p99 {P(0.99):F3} max {all[^1]:F3}");
        single.Sort();
        Console.WriteLine($"single runs: p99 {single[(int)(0.99 * single.Count)]:F3} p99.9 {single[(int)(0.999 * single.Count)]:F3} max {single[^1]:F3}; GCs gen0/1/2 {GC.CollectionCount(0) - g0}/{GC.CollectionCount(1) - g1}/{GC.CollectionCount(2) - g2}; {(GC.GetTotalAllocatedBytes(true) - alloc0) / (double)single.Count / 1024:F0} KB allocated per search");
        foreach (var (ms, q, path) in per.OrderByDescending(x => x.Ms).Take(6)) Console.WriteLine($"  {ms,8:F3}ms {path,-14} {q}");
        return 0;
    }
    case "q":
    {
        // Dev aid: time queries with fuzzy off and on.
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var ix = d.Current;
        foreach (var q in args.Skip(2))
            foreach (bool fz in new[] { false, true })
            {
                var o = new SearchOptions { Cache = false, Fuzzy = fz };
                for (int i = 0; i < 30; i++) ix.Search(q, o);
                var ts = new List<double>();
                SearchResult r = null!;
                for (int i = 0; i < 60; i++) { r = ix.Search(q, o); ts.Add(r.TookMs); }
                ts.Sort();
                Console.WriteLine($"{q,-28} fuzzy={(fz ? 1 : 0)} p50 {ts[30]:F3}ms path={r.Path} total={r.Total} fuzzyMs={r.FuzzyMs:F3} " +
                                  string.Join(" | ", r.Groups.Select(g => string.Join(",", g))));
            }
        return 0;
    }
    case "mem":
    {
        // Dev aid: what the GC heap holds once an index is open the way serve opens it, step by step
        // (live bytes: a full blocking GC before each reading), then after some searches (--queries file).
        static long Live() { GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Forced, true, true); return GC.GetTotalMemory(false); }
        static string Mb(long b) => $"{b / 1048576.0,8:F1} MB";
        long l0 = Live();
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var ix = d.Current;
        long l1 = Live();
        Console.WriteLine($"open (segments, no vocabulary yet)  {Mb(l1 - l0)}");
        var parts = new Dictionary<string, long>();
        foreach (var s in ix.Frozen)
            foreach (var (p, b) in s.Data.HeapParts()) parts[p] = parts.GetValueOrDefault(p) + b;
        foreach (var (p, b) in parts.OrderByDescending(x => x.Value)) Console.WriteLine($"    {p,-32} {Mb(b)}");
        while (ix.Vocab == null) Thread.Sleep(50);
        Console.WriteLine($"    {"vocabulary + trie",-32} {Mb(ix.Vocab.Bytes)}");
        Console.WriteLine($"    {"(rest of open)",-32} {Mb(l1 - l0 - parts.Values.Sum() - ix.Vocab.Bytes)}");
        while (ix.Vocab == null) Thread.Sleep(50);
        long l2 = Live();
        Console.WriteLine($"vocabulary ({ix.Vocab.Count:N0} terms)        {Mb(l2 - l1)}");
        int nf = ix.WarmFacets();
        long l3 = Live();
        Console.WriteLine($"facet value maps ({nf} fields)          {Mb(l3 - l2)}");
        string? qf = args.SkipWhile(a => a != "--queries").Skip(1).FirstOrDefault();
        string? fq = args.SkipWhile(a => a != "--facets").Skip(1).FirstOrDefault();
        if (qf != null)
        {
            var o = new SearchOptions { Cache = false, Facets = FacetQuery.Parse(k => k == "facets" && fq != null ? [fq] : []) };
            var qs = File.ReadAllLines(qf).Where(x => x.Length > 0).ToList();
            foreach (var q in qs) ix.Search(q, o);
            long a0 = GC.GetTotalAllocatedBytes(true);
            foreach (var q in qs) ix.Search(q, o);
            Console.WriteLine($"allocated per search (2nd pass)       {Mb((GC.GetTotalAllocatedBytes(true) - a0) / qs.Count)}");
            foreach (var q in qs)
            {
                long b0 = GC.GetTotalAllocatedBytes(true);
                ix.Search(q, o);
                long b = GC.GetTotalAllocatedBytes(true) - b0;
                if (b > 1 << 20) Console.WriteLine($"    {q,-30} {Mb(b)}");
            }
            long l4 = Live();
            Console.WriteLine($"after searches (pools, lazy indexes)  {Mb(l4 - l3)}");
            var (na, ab) = ix.AccumPool();
            Console.WriteLine($"    score accumulators ({na} pooled)    {Mb(ab)}");
            l3 = l4;
        }
        var gi = GC.GetGCMemoryInfo();
        Console.WriteLine($"total live                            {Mb(l3)}   (heap size {Mb(gi.HeapSizeBytes)}, committed {Mb(gi.TotalCommittedBytes)}, working set {Mb(Environment.WorkingSet)})");
        return 0;
    }
    case "words":
    {
        // Dev aid: df of each word and its typo neighbours (1-2 edits, first letter fixed).
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var v = d.Current.Vocab!;
        Console.WriteLine($"vocabulary: {v.Count:N0} of {v.AllTerms:N0} terms");
        foreach (var w in args.Skip(2))
        {
            int kk = w.Length >= 9 ? 2 : 1;
            for (int pm = 0; pm < 2; pm++)
            {
                int hits = 0;
                for (int i = 0; i < 50; i++) v.Fuzzy(w, kk, pm == 1, (_, _, _) => hits++);
                long t = Stopwatch.GetTimestamp();
                for (int i = 0; i < 200; i++) v.Fuzzy(w, kk, pm == 1, (_, _, _) => hits++);
                Console.WriteLine($"  {w} k={kk} {(pm == 1 ? "prefix" : "word  ")}: {Stopwatch.GetElapsedTime(t).TotalMilliseconds / 200 * 1000:F1}us");
            }
            var near = new Dictionary<string, int>();
            v.Fuzzy(w, 2, false, (i, _, dist) => near.TryAdd(v.Term(i), dist));
            Console.WriteLine($"{w} df={v.Df(w)}: " + string.Join(" ", near.Where(x => x.Key != w)
                .OrderBy(x => x.Value).ThenByDescending(x => v.Df(x.Key)).Take(8).Select(x => $"{x.Key}[{x.Value}]={v.Df(x.Key)}")));
        }
        return 0;
    }
    case "fuzzcheck":
    {
        // Dev aid: the automaton walk must report exactly what the DP walk reports; and timing.
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var v = d.Current.Vocab!;
        Console.WriteLine($"vocabulary: {v.Count:N0} terms, trie: {v.TrieNodes:N0} nodes");
        var words = new List<string>();
        foreach (var f in args.Skip(2))
        foreach (var line in File.ReadLines(f))
        foreach (var t in line.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (t.Length >= 3) words.Add(t);
        // Vocabulary terms with a random typo (substitution, deletion, insertion or swap).
        var rnd = new Random(7);
        for (int i = 0; i < v.Count; i += 251)
        {
            var t = v.Term(i).ToCharArray().ToList();
            if (t.Count < 4) continue;
            int p = 1 + rnd.Next(t.Count - 1);
            switch (rnd.Next(4))
            {
                case 0: t[p] = (char)('a' + rnd.Next(26)); break;
                case 1: t.RemoveAt(p); break;
                case 2: t.Insert(p, (char)('a' + rnd.Next(26))); break;
                default: if (p + 1 < t.Count) (t[p], t[p + 1]) = (t[p + 1], t[p]); break;
            }
            words.Add(new string(t.ToArray()));
        }
        words = words.Distinct().ToList();
        int bad = 0;
        long calls = 0;
        foreach (int kk in new[] { 1, 2 })
        foreach (bool pm in new[] { false, true })
        {
            foreach (var w in words)
            {
                var a = new List<(int, int, int)>();
                var b = new List<(int, int, int)>();
                v.FuzzyDp(w, kk, pm, (lo, hi, dd) => a.Add((lo, hi, dd)));
                v.Fuzzy(w, kk, pm, (lo, hi, dd) => b.Add((lo, hi, dd)));
                calls += a.Count;
                if (!a.SequenceEqual(b) && bad++ < 10)
                    Console.WriteLine($"MISMATCH {w} k={kk} prefix={pm}: dp {a.Count} calls, dfa {b.Count}");
            }
            int sink = 0;
            double Time(Action<string> run)
            {
                foreach (var w in words) run(w);
                long t0 = Stopwatch.GetTimestamp();
                for (int rep = 0; rep < 3; rep++)
                foreach (var w in words) run(w);
                return Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 1000 / (3.0 * words.Count);
            }
            double tDp = Time(w => v.FuzzyDp(w, kk, pm, (_, _, _) => sink++));
            double tImp = Time(w => v.FuzzyImplicit(w, kk, pm, (_, _, _) => sink++));
            double tDfa = Time(w => v.Fuzzy(w, kk, pm, (_, _, _) => sink++));
            Console.WriteLine($"k={kk} {(pm ? "prefix" : "word  ")}: {words.Count} words, dp {tDp:F1}us, automaton+array {tImp:F1}us, automaton+trie {tDfa:F1}us per word");
        }
        Console.WriteLine(bad == 0 ? $"identical: {calls} reports" : $"{bad} MISMATCHES");
        return bad == 0 ? 0 : 1;
    }
    default:
        Console.Error.WriteLine($"unknown command {cmd}");
        return 2;
}

static void Dump(string dir, string queriesPath, string outPath, bool fuzzy, bool exhaustive, FacetQuery? fq)
{
    using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
    var ix = d.Current;
    using var outFile = File.Create(outPath);
    using var w = new Utf8JsonWriter(outFile);
    var nl = new byte[] { (byte)'\n' };
    foreach (var q in File.ReadAllLines(queriesPath))
    {
        if (q.Length == 0) continue;
        var r = ix.Search(q, new SearchOptions { Cache = false, Fuzzy = fuzzy, Exhaustive = exhaustive, Facets = fq });
        w.Reset(outFile);
        Compare.WriteResult(w, q, r);
        w.Flush();
        outFile.Write(nl);
    }
}

static class Bench
{
    static readonly string[] Queries =
    [
        "paris", "photosynthesis", "capital of france", "albert einstein relativity", "world war",
        "united states president", "the", "the history of the world", "new york city", "football club england",
        "quantum mechanics", "pyth", "ein", "a", "chocolate cake recipe", "xyzzyqq",
    ];

    static readonly (string Typo, string Right)[] Typos =
    [
        ("photosythesis", "photosynthesis"), ("einstien", "einstein"), ("albert einstien relativty", "albert einstein relativity"),
        ("capitol of frnace", "capital of france"), ("pythogoras", "pythagoras"), ("eifel towre", "eiffel tower"),
        ("quantom mechanics", "quantum mechanics"), ("chocolat cake recipie", "chocolate cake recipe"),
        ("new yrok city", "new york city"), ("eisnt", "einst"), ("photosynthes", "photosynthes"), ("mississipi river", "mississippi river"),
    ];

    static double Pct(List<double> xs, double p)
    {
        var s = xs.OrderBy(x => x).ToList();
        return s[Math.Min(s.Count - 1, (int)(s.Count * p))];
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "An empty Location is how we detect native AOT.")]
    public static void Run(string dir, int threads)
    {
        var t0 = Stopwatch.GetTimestamp();
        using var d = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        var ix = d.Current;
        var st = ix.Stats();
        Console.WriteLine($"open: {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms  docs={st.Docs} chunks={st.Chunks} " +
                          $"segments={ix.Frozen.Count}  (.NET {Environment.Version}, " +
                          $"{(string.IsNullOrEmpty(typeof(Bench).Assembly.Location) ? "native AOT" : "JIT")})");
        var nc = new SearchOptions { Cache = false };
        t0 = Stopwatch.GetTimestamp();
        ix.Search("warm up", nc);
        Console.WriteLine($"first query: {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1}ms\n");

        // JIT warm-up (tiered compilation + dynamic PGO need a few hundred calls to settle).
        for (int i = 0; i < 60; i++)
            foreach (var q in Queries) ix.Search(q, nc);

        Console.WriteLine($"{"query",-30} {"p50ms",7} {"p95ms",7} {"total",7} {"path",-14} top hits");
        var all = new List<double>();
        foreach (var q in Queries)
        {
            var times = new List<double>();
            SearchResult r = ix.Search(q, nc);
            for (int i = 0; i < 40; i++)
            {
                long a = Stopwatch.GetTimestamp();
                r = ix.Search(q, nc);
                times.Add(Stopwatch.GetElapsedTime(a).TotalMilliseconds);
            }
            all.AddRange(times);
            Console.WriteLine($"{JsonSerializer.Serialize(q, AppJsonStr.Default.String),-30} {Pct(times, 0.5),7:F3} {Pct(times, 0.95),7:F3} " +
                              $"{r.Total,7} {r.Path,-14} {string.Join(" | ", r.Hits.Take(3).Select(h => h.Title))}");
        }
        Console.WriteLine($"\nall queries: p50={Pct(all, 0.5):F3}ms p95={Pct(all, 0.95):F3}ms p99={Pct(all, 0.99):F3}ms");

        {
            var w = ix.Search("volcano", nc);
            foreach (var h in w.Hits) SearchIndex.MakeSnippet(h, w);
            var r = ix.Search("eiffel tower", nc);
            long a = Stopwatch.GetTimestamp();
            var snips = r.Hits.Select(h => SearchIndex.MakeSnippet(h, r)).ToList();
            Console.WriteLine($"10 snippets, store blocks read from disk: {Stopwatch.GetElapsedTime(a).TotalMilliseconds:F2}ms");
            Console.WriteLine("  \"" + string.Concat(snips[0].Parts.Select(p => p.Match ? $"[{p.Text}]" : p.Text)) + "\"");
        }
        // Typos: as typed, and the same query spelled right.
        Console.WriteLine();
        Console.WriteLine($"{"typo query",-30} {"p50ms",7} {"fuzzyMs",7} {"total",7} {"fixed p50",9}  top hits (corrections)");
        foreach (var (typo, right) in Typos)
        {
            for (int i = 0; i < 20; i++) ix.Search(typo, nc);
            var times = new List<double>();
            var fz = new List<double>();
            SearchResult r = ix.Search(typo, nc);
            for (int i = 0; i < 40; i++)
            {
                long a = Stopwatch.GetTimestamp();
                r = ix.Search(typo, nc);
                times.Add(Stopwatch.GetElapsedTime(a).TotalMilliseconds);
                fz.Add(r.FuzzyMs);
            }
            var rt = new List<double>();
            for (int i = 0; i < 40; i++)
            {
                long a = Stopwatch.GetTimestamp();
                ix.Search(right, nc);
                rt.Add(Stopwatch.GetElapsedTime(a).TotalMilliseconds);
            }
            Console.WriteLine($"{JsonSerializer.Serialize(typo, AppJsonStr.Default.String),-30} {Pct(times, 0.5),7:F3} {Pct(fz, 0.5),7:F3} " +
                              $"{r.Total,7} {Pct(rt, 0.5),9:F3}  {string.Join(" | ", r.Hits.Take(3).Select(h => h.Title))}" +
                              $"  ({string.Join(", ", r.Corrections.Select(c => $"{c.Key}->{c.Value}"))})");
        }
        Console.WriteLine();
        {
            ix.Search("photosynthes");
            long a = Stopwatch.GetTimestamp();
            for (int i = 0; i < 10000; i++) ix.Search("photosynthes");
            Console.WriteLine($"cached repeat query: {Stopwatch.GetElapsedTime(a).TotalMicroseconds / 10000:F2}us per query");
        }

        // Throughput: every thread runs the 16-query mix, no result cache.
        foreach (int n in new[] { 1, threads }.Distinct())
        {
            long done = 0;
            var stop = Stopwatch.StartNew();
            var ts = Enumerable.Range(0, n).Select(k => new Thread(() =>
            {
                long local = 0;
                int qi = k;
                while (stop.ElapsedMilliseconds < 3000)
                {
                    ix.Search(Queries[qi++ % Queries.Length], nc);
                    local++;
                }
                Interlocked.Add(ref done, local);
            })).ToList();
            ts.ForEach(t => t.Start());
            ts.ForEach(t => t.Join());
            Console.WriteLine($"throughput, {n,2} thread(s): {done / stop.Elapsed.TotalSeconds,9:F0} queries/s (16-query mix, no cache)");
        }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
partial class AppJsonStr : System.Text.Json.Serialization.JsonSerializerContext;
