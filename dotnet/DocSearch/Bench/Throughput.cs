using System.Diagnostics;

namespace DocSearch;

/// <summary>
/// In-process throughput (`DocSearch tput`): N threads searching back to back, each doing what the web
/// UI's request does (search with the UI's facets and hit facets, then snippets), cache off. No HTTP, so
/// it measures the engine alone and suits a profiler (dotnet-trace on a JIT build).
///
///   tput &lt;indexDir&gt; &lt;queries.txt&gt;... [--threads 1,8,16,32] [--seconds 8] [--facets spec] [--no-facets] [--typing]
///        [--steps] [--per-query] [--alloc]
/// </summary>
static class Throughput
{
    public static int Run(string dir, string[] args)
    {
        string Opt(string name, string def)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var files = new List<string>();
        for (int i = 2; i < args.Length; i++)
            if (args[i] is "--no-facets" or "--per-query" or "--alloc" or "--steps" or "--typing") continue;
            else if (args[i].StartsWith("--", StringComparison.Ordinal)) i++;
            else files.Add(args[i]);
        var rnd = new Random(1);
        var qs = files.SelectMany(File.ReadLines).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct()
            .OrderBy(_ => rnd.Next()).ToArray();
        // --typing: every prefix of every query, in typing order (what search-as-you-type sends).
        if (args.Contains("--typing"))
            qs = qs.SelectMany(q => Enumerable.Range(1, q.Length).Select(i => q[..i])).Where(p => p.Trim().Length > 0).ToArray();
        bool facets = !args.Contains("--no-facets");
        string facetSpec = Opt("--facets", "type:15,category:20");
        double seconds = double.Parse(Opt("--seconds", "8"), System.Globalization.CultureInfo.InvariantCulture);
        var hitFacets = new HashSet<string>(["type", "born", "died", "occupation"], StringComparer.Ordinal);

        // --alloc: sample allocations by type (GC AllocationTick events: one per ~100 KB; JIT builds only).
        using var allocs = args.Contains("--alloc") ? new AllocSampler() : null;
        using var e = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        e.WaitForVocab();
        var ix = e.Current;
        SearchOptions Opts(SearchProfile? p) => new()
        {
            Profile = p,
            Cache = false,
            Limit = 10,
            Facets = facets ? FacetQuery.Parse(k => k switch
            {
                "facets" => [facetSpec],
                _ => [],
            }) : null,
        };
        long One(string q, Dictionary<string, double>? st = null)
        {
            var p = st != null ? new SearchProfile() : null;
            var r = ix.Search(q, Opts(p));
            long t0 = Stopwatch.GetTimestamp();
            long n = r.Hits.Count;
            foreach (var h in r.Hits)
            {
                n += SearchIndex.MakeSnippet(h, r).Parts.Count;
                n += h.FacetsJsonOf(hitFacets)?.Length ?? 0;
            }
            if (st != null)
            {
                foreach (var (step, ms, _, _) in p!.Steps) st[step] = st.GetValueOrDefault(step) + ms;
                st["(snippets)"] = st.GetValueOrDefault("(snippets)") + Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            }
            return n;
        }
        foreach (var q in qs) One(q); // warm
        Console.WriteLine($"{qs.Length} distinct queries{(facets ? " with the UI's facets" : "")}, snippets, cache off; {Environment.ProcessorCount} logical cores");
        Console.WriteLine($"{"threads",7} {"searches/s",10} {"mean ms",8} {"cpu ms/search",13} {"cores",6} {"KB alloc/search",15}");
        // Per query: total ms and runs at each thread count (--per-query: which queries slow down under load).
        bool perQuery = args.Contains("--per-query");
        // --steps: where a search spends its time (its Profile steps, summed), at each thread count.
        bool steps = args.Contains("--steps");
        var stepLevels = new List<(int N, long Done, Dictionary<string, double> Ms)>();
        var levels = new List<(int N, double[] Ms, int[] Runs)>();
        var self = Process.GetCurrentProcess();
        foreach (int n in Opt("--threads", "1,8,16,32").Split(',').Select(int.Parse))
        {
            var qMs = new double[qs.Length];
            var qRuns = new int[qs.Length];
            long done = 0, sink = 0;
            var levelSteps = new Dictionary<string, double>();
            int next = 0;
            double sumMs = 0;
            self.Refresh();
            var cpu0 = self.TotalProcessorTime;
            long alloc0 = GC.GetTotalAllocatedBytes(false);
            var sw = Stopwatch.StartNew();
            var ts = Enumerable.Range(0, n).Select(_ => new Thread(() =>
            {
                long local = 0, s = 0;
                double ms = 0;
                var st = steps ? new Dictionary<string, double>() : null;
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    long t = Stopwatch.GetTimestamp();
                    int qi = Interlocked.Increment(ref next) % qs.Length;
                    s += One(qs[qi], st);
                    double one = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                    ms += one;
                    if (perQuery) lock (qRuns) { qMs[qi] += one; qRuns[qi]++; }
                    local++;
                }
                Interlocked.Add(ref done, local);
                Interlocked.Add(ref sink, s);
                lock (qs) sumMs += ms;
                if (st != null)
                    lock (levelSteps)
                        foreach (var (k, v) in st) levelSteps[k] = levelSteps.GetValueOrDefault(k) + v;
            })).ToList();
            ts.ForEach(t => t.Start());
            ts.ForEach(t => t.Join());
            double wall = sw.Elapsed.TotalSeconds;
            self.Refresh();
            double cpuMs = (self.TotalProcessorTime - cpu0).TotalMilliseconds;
            Console.WriteLine($"{n,7} {done / wall,10:F0} {sumMs / done,8:F2} {cpuMs / done,13:F2} {cpuMs / 1000 / wall,6:F1} " +
                              $"{(GC.GetTotalAllocatedBytes(false) - alloc0) / 1024.0 / done,15:F0}");
            levels.Add((n, qMs, qRuns));
            stepLevels.Add((n, done, levelSteps));
        }
        allocs?.Print();
        if (steps) PrintSteps(stepLevels);
        if (perQuery && levels.Count >= 2)
            PerQuery(qs, levels[0], levels[^1]);
        return 0;
    }

    /// <summary>Mean ms per search in each step, per thread count (steps ordered by time at the last count).</summary>
    static void PrintSteps(List<(int N, long Done, Dictionary<string, double> Ms)> levels)
    {
        var names = levels[^1].Ms.OrderByDescending(x => x.Value).Select(x => x.Key).ToList();
        Console.WriteLine($"ms per search by step: {string.Join("", levels.Select(l => $"{l.N + " thr",9}"))}");
        foreach (var name in names)
            Console.WriteLine($"  {(name.Length > 50 ? name[..50] : name),-50}{string.Join("", levels.Select(l => $"{l.Ms.GetValueOrDefault(name) / Math.Max(1, l.Done),9:F3}"))}");
    }

    /// <summary>Which queries slow down most from the first thread count to the last (mean ms per run, and share of the added time).</summary>
    static void PerQuery(string[] qs, (int N, double[] Ms, int[] Runs) a, (int N, double[] Ms, int[] Runs) b)
    {
        var rows = Enumerable.Range(0, qs.Length).Where(i => a.Runs[i] > 0 && b.Runs[i] > 0)
            .Select(i => (Q: qs[i], A: a.Ms[i] / a.Runs[i], B: b.Ms[i] / b.Runs[i])).ToList();
        double added = rows.Sum(r => r.B - r.A);
        Console.WriteLine($"per query, {a.N} vs {b.N} threads: mean {rows.Average(r => r.A):F2} -> {rows.Average(r => r.B):F2} ms; slowed most (share of the added time):");
        foreach (var r in rows.OrderByDescending(r => r.B - r.A).Take(15))
            Console.WriteLine($"  {r.A,7:F2} -> {r.B,7:F2} ms  x{r.B / r.A,4:F1}  {(r.B - r.A) / added,5:P1}  {r.Q}");
        foreach (double f in new[] { 0.05, 0.25 })
        {
            int k = (int)(f * rows.Count);
            Console.WriteLine($"  top {f:P0} of queries: {rows.OrderByDescending(r => r.B - r.A).Take(k).Sum(r => r.B - r.A) / added:P0} of the added time");
        }
        var cheap = rows.Where(r => r.A < 0.5).ToList();
        if (cheap.Count > 0) Console.WriteLine($"  queries under 0.5 ms alone ({cheap.Count}): {cheap.Average(r => r.A):F2} -> {cheap.Average(r => r.B):F2} ms");
        double all = rows.Sum(r => r.B);
        Console.WriteLine($"costliest at {b.N} threads (share of all time):");
        foreach (var r in rows.OrderByDescending(r => r.B).Take(20))
            Console.WriteLine($"  {r.A,7:F2} -> {r.B,7:F2} ms  {r.B / all,5:P1}  {r.Q}");
        var sorted = rows.Select(r => r.B).OrderByDescending(x => x).ToList();
        foreach (double f in new[] { 0.01, 0.05, 0.25 })
            Console.WriteLine($"  costliest {f:P0}: {sorted.Take((int)(f * sorted.Count)).Sum() / all:P0} of all time");
    }
}

/// <summary>Sampled allocations by type, from the runtime's AllocationTick events.</summary>
sealed class AllocSampler : System.Diagnostics.Tracing.EventListener
{
    readonly Dictionary<string, long> bytes = new();
    bool on;

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
        {
            on = true;
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload == null) return;
        int ti = e.PayloadNames!.IndexOf("TypeName"), ai = e.PayloadNames.IndexOf("AllocationAmount64");
        if (ti < 0) return;
        string type = e.Payload[ti]?.ToString() ?? "?";
        long amount = ai >= 0 ? Convert.ToInt64(e.Payload[ai]) : 100_000;
        lock (bytes) bytes[type] = bytes.GetValueOrDefault(type) + amount;
    }

    public void Print()
    {
        if (!on) Console.WriteLine("allocations: no runtime events (a Native AOT build? use the JIT build)");
        long all = 0;
        lock (bytes) all = bytes.Values.Sum();
        Console.WriteLine($"allocations sampled by type ({all >> 20} MB):");
        lock (bytes)
            foreach (var (t, b) in bytes.OrderByDescending(x => x.Value).Take(20))
                Console.WriteLine($"  {b / (double)all,6:P1}  {t}");
    }
}
