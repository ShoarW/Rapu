using System.Diagnostics;
using System.Text.Json;

namespace DocSearch;

/// <summary>
/// Benchmarks and checks against a running server (`serve`), over HTTP like the web UI, so they measure
/// the server as it runs and don't open a second copy of the index. &lt;server&gt; is a port or a URL.
///
///   latency   &lt;server&gt; &lt;queries.txt&gt; [--n 300] [--vs &lt;server&gt;]   server time p50/p95/p99 (and round trip):
///             search, search + the UI's facets, sorted by inlinks; --vs: both servers, and the queries
///             that got slower
///   slowest   &lt;server&gt; &lt;queries.txt&gt; [--n 300] [--top 12]        slowest queries with their biggest steps
///   profile   &lt;server&gt; &lt;query&gt;... [--no-facets] [--prefix 0|1]   where the time goes, step by step
///   servercmp &lt;server&gt; &lt;server&gt; &lt;queries.txt&gt; [--params &amp;k=v]   totals, hits and facet counts must match
///   typing    &lt;server&gt; &lt;queries.txt&gt; [--n 200]                  every prefix of every query, as typed
///   cpu       &lt;server&gt; &lt;queries.txt&gt;... [--n all] [--reps 5] [--no-facets] [--top 15]
///             the server's CPU time per search (all its threads), one search at a time: what limits
///             throughput under load, and which queries cost the most of it
/// </summary>
static class ServerBench
{
    /// <summary>What the UI sends with every search.</summary>
    const string UiFacets = "&facets=type:15,category:20&hitFacets=type,born,died,occupation";

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };

    public static int Run(string cmd, string[] args)
    {
        string Opt(string name, string def)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        // Positional args: those not taken by an option.
        var pos = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] is "--n" or "--vs" or "--top" or "--prefix" or "--params" or "--reps" or "--pid") i++;
            else if (args[i] != "--no-facets") pos.Add(args[i]);
        }
        int n = int.Parse(Opt("--n", cmd == "typing" ? "200" : "300"));
        switch (cmd)
        {
            case "latency":
                Latency(Url(pos[0]), Queries(pos[1], n), Opt("--vs", "") is { Length: > 0 } vs ? Url(vs) : null);
                return 0;
            case "slowest":
                Slowest(Url(pos[0]), Queries(pos[1], n), int.Parse(Opt("--top", "12")));
                return 0;
            case "profile":
                Profile(Url(pos[0]), pos.Skip(1).ToList(), !args.Contains("--no-facets"), Opt("--prefix", ""));
                return 0;
            case "servercmp":
                return ServerCmp(Url(pos[0]), Url(pos[1]), Queries(pos[2], int.MaxValue), Opt("--params", ""));
            case "typing":
                Typing(Url(pos[0]), Queries(pos[1], n));
                return 0;
            case "cpu":
                Cpu(Url(pos[0]), pos.Skip(1).SelectMany(f => Queries(f, Opt("--n", "") is { Length: > 0 } ns ? int.Parse(ns) : int.MaxValue)).Distinct().ToList(),
                    int.Parse(Opt("--reps", "5")), !args.Contains("--no-facets"), int.Parse(Opt("--top", "15")), Opt("--pid", ""));
                return 0;
        }
        return 2;
    }

    static string Url(string s) => (int.TryParse(s, out _) ? $"http://localhost:{s}" : s.TrimEnd('/')) + "/api/search";

    static List<string> Queries(string file, int n) =>
        File.ReadLines(file).Select(l => l.Trim()).Where(l => l.Length > 0).Take(n).ToList();

    static string Q(string q) => Uri.EscapeDataString(q);

    /// <summary>GET and parse; also the round trip in ms. Throws on an HTTP error (with the server's message).</summary>
    static (JsonDocument Json, double Ms) Get(string url)
    {
        long t0 = Stopwatch.GetTimestamp();
        using var res = http.GetAsync(url).GetAwaiter().GetResult();
        var body = res.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)res.StatusCode} from {url}: {System.Text.Encoding.UTF8.GetString(body)}");
        return (JsonDocument.Parse(body), ms);
    }

    static double Took(JsonDocument j) => j.RootElement.GetProperty("tookMs").GetDouble();

    static double Pct(List<double> xs, double p)
    {
        if (xs.Count == 0) return double.NaN;
        var s = xs.Order().ToList();
        return s[Math.Min(s.Count - 1, (int)(s.Count * p))];
    }

    static string Pcts(List<double> xs) => $"{Pct(xs, 0.5),6:F2} {Pct(xs, 0.95),6:F2} {Pct(xs, 0.99),6:F2}";

    static readonly (string Name, string Params)[] Modes =
    [
        ("search", ""),
        ("search + facets", UiFacets),
        ("sort by inlinks", UiFacets + "&sort=inlinks:desc"),
    ];

    /// <summary>
    /// Per mode: one warm-up pass, then two timed passes (cache off). Server time is the search's own
    /// (tookMs); round trip adds snippets, JSON and HTTP. With a second server the two are timed
    /// query by query in turn, so a busy moment hits both.
    /// </summary>
    static void Latency(string a, List<string> qs, string? b)
    {
        string[] servers = b == null ? [a] : [a, b];
        Console.WriteLine($"{qs.Count} queries, server ms p50 / p95 / p99" + (b == null ? " (round trip p50 / p95)" : $": {a} | {b}"));
        var perQuery = new Dictionary<string, double>[servers.Length];
        foreach (var (name, extra) in Modes)
        {
            var took = servers.Select(_ => new List<double>()).ToArray();
            var rt = servers.Select(_ => new List<double>()).ToArray();
            var best = servers.Select(_ => new Dictionary<string, double>()).ToArray();
            string? error = null;
            try
            {
                for (int pass = 0; pass < 3; pass++)
                    foreach (var q in qs)
                        for (int s = 0; s < servers.Length; s++)
                        {
                            var (j, ms) = Get($"{servers[s]}?q={Q(q)}&cache=0{extra}");
                            using (j)
                            {
                                if (pass == 0) continue;
                                double t = Took(j);
                                took[s].Add(t);
                                rt[s].Add(ms);
                                best[s][q] = Math.Min(best[s].GetValueOrDefault(q, double.MaxValue), t);
                            }
                        }
            }
            catch (HttpRequestException e)
            {
                error = e.Message.Split('\n')[0];
            }
            if (error != null)
            {
                Console.WriteLine($"  {name,-16} n/a ({error})");
                continue;
            }
            Console.WriteLine($"  {name,-16} {Pcts(took[0])}" + (b == null ? $"   ({Pct(rt[0], 0.5):F2} / {Pct(rt[0], 0.95):F2})" : $"  |  {Pcts(took[1])}"));
            if (name == "search + facets") perQuery = best;
        }
        if (b == null || perQuery[0] == null || perQuery[0].Count == 0) return;
        var rows = qs.Distinct().Select(q => (Q: q, A: perQuery[0][q], B: perQuery[1][q])).OrderByDescending(r => r.B - r.A).ToList();
        Console.WriteLine("\nsearch + facets, best of 2 per query: most slower, then most faster");
        foreach (var r in rows.Take(10).Concat(rows.TakeLast(6).Reverse()))
            Console.WriteLine($"  {r.Q,-30} {r.A,7:F1} -> {r.B,7:F1}");
    }

    /// <summary>One warm-up pass, then one profiled pass (profiling adds a little time of its own).</summary>
    static void Slowest(string url, List<string> qs, int top)
    {
        foreach (var q in qs) Get($"{url}?q={Q(q)}&cache=0{UiFacets}").Json.Dispose();
        var rows = new List<(double Ms, string Q, string Steps)>();
        foreach (var q in qs)
        {
            using var j = Get($"{url}?q={Q(q)}&cache=0&profile=1{UiFacets}").Json;
            rows.Add((Took(j), q, string.Join("; ", Steps(j).OrderByDescending(s => s.Ms).Take(3).Select(s => $"{s.Step} {s.Ms:F1}"))));
        }
        foreach (var r in rows.OrderByDescending(r => r.Ms).Take(top))
            Console.WriteLine($"{r.Ms,7:F1} ms  {r.Q,-28} {r.Steps}");
    }

    static IEnumerable<(string Step, double Ms, string Note)> Steps(JsonDocument j) =>
        j.RootElement.TryGetProperty("profile", out var p)
            ? p.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("step").GetString()!, s.GetProperty("ms").GetDouble(),
                s.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "")).ToList()
            : [];

    static void Profile(string url, List<string> qs, bool facets, string prefix)
    {
        string[] prefixes = prefix.Length > 0 ? [prefix] : ["1", "0"];
        foreach (var q in qs)
            foreach (var p in prefixes)
            {
                string u = $"{url}?q={Q(q)}&prefix={p}&cache=0&profile=1" + (facets ? UiFacets : "");
                for (int i = 0; i < 3; i++) Get(u).Json.Dispose();
                using var j = Get(u).Json;
                var r = j.RootElement;
                Console.WriteLine($"{JsonSerializer.Serialize(q, AppJsonStr.Default.String)} prefix={p}: total {r.GetProperty("total")}, path {r.GetProperty("path")}, {Took(j):F1} ms");
                foreach (var s in Steps(j)) Console.WriteLine($"  {s.Ms,7:F1}  {s.Step}  {s.Note}");
            }
    }

    /// <summary>
    /// The same queries on two servers (say the live one and a test build): totals, hits and facet counts
    /// must match. A facet's "more" is compared only when both servers gave it (the top-values path
    /// leaves it out).
    /// </summary>
    static int ServerCmp(string a, string b, List<string> qs, string extra)
    {
        const string F = "&facets=type:15,category:20,occupation:20,country:20&hitFacets=type";
        int bad = 0, top = 0;
        foreach (var q in qs)
        {
            string u = $"?q={Q(q)}&cache=0{F}{extra}";
            var ta = Task.Run(() => Get(a + u).Json);
            var tb = Task.Run(() => Get(b + u).Json);
            using var x = ta.Result;
            using var y = tb.Result;
            JsonElement xr = x.RootElement, yr = y.RootElement;
            var errs = new List<string>();
            if (xr.GetProperty("total").GetInt32() != yr.GetProperty("total").GetInt32())
                errs.Add($"total {xr.GetProperty("total")} vs {yr.GetProperty("total")}");
            static string Ids(JsonElement r) => string.Join(" ", r.GetProperty("hits").EnumerateArray().Select(h => h.GetProperty("id").GetString()));
            if (Ids(xr) != Ids(yr)) errs.Add($"hits\n    {Ids(xr)}\n    {Ids(yr)}");
            if (xr.TryGetProperty("facets", out var fx))
                foreach (var f in fx.EnumerateObject())
                {
                    if (!yr.TryGetProperty("facets", out var fy) || !fy.TryGetProperty(f.Name, out var g))
                    {
                        errs.Add($"{f.Name} missing");
                        continue;
                    }
                    string vx = f.Value.GetProperty("values").GetRawText(), vy = g.GetProperty("values").GetRawText();
                    if (vx != vy) errs.Add($"{f.Name} values {Cut(vx)} vs {Cut(vy)}");
                    if (f.Value.GetProperty("docs").GetInt32() != g.GetProperty("docs").GetInt32())
                        errs.Add($"{f.Name} docs {f.Value.GetProperty("docs")} vs {g.GetProperty("docs")}");
                    bool mx = f.Value.TryGetProperty("more", out var m1), my = g.TryGetProperty("more", out var m2);
                    if (mx && my && m1.GetInt32() != m2.GetInt32()) errs.Add($"{f.Name} more {m1} vs {m2}");
                    if (mx != my) top++;
                }
            if (errs.Count > 0 && bad++ < 20) Console.WriteLine($"{JsonSerializer.Serialize(q, AppJsonStr.Default.String)}: {string.Join("; ", errs)}");
        }
        Console.WriteLine($"{qs.Count} queries, {bad} differ (top values without the rest counted on one side: {top} facets)");
        return bad == 0 ? 0 : 1;
    }

    static string Cut(string s) => s.Length <= 200 ? s : s[..200] + "...";

    /// <summary>Every prefix of every query, as the UI sends while typing in a "Person" filter view.</summary>
    static void Typing(string url, List<string> qs)
    {
        const string F = "&filter=type:Person&facets=type:15,category:20,born:20,died:20,occupation:20,nationality:20&limit=10";
        var times = new List<(double Ms, string Q)>();
        foreach (var q in qs)
            for (int i = 1; i <= q.Length; i++)
            {
                using var j = Get($"{url}?q={Q(q[..i])}{F}").Json;
                if (!j.RootElement.TryGetProperty("cached", out var c) || !c.GetBoolean()) times.Add((Took(j), q[..i]));
            }
        var ms = times.Select(t => t.Ms).ToList();
        Console.WriteLine($"{ms.Count} searches not from the cache: mean {ms.Average():F2} p50 {Pct(ms, 0.5):F2} p95 {Pct(ms, 0.95):F2} p99 {Pct(ms, 0.99):F2} max {ms.Max():F2} ms");
        Console.WriteLine("slowest: " + string.Join("  ", times.OrderByDescending(t => t.Ms).Take(8).Select(t => $"{t.Q}={t.Ms:F1}")));
    }

    /// <summary>
    /// Server CPU per search: each query `reps` times in a row (cache off), the server's process CPU time
    /// around them. Windows counts thread time in clock ticks, so one search is too short to time on its
    /// own: the reps, and the totals over many queries, are what's accurate.
    /// </summary>
    static void Cpu(string url, List<string> qs, int reps, bool facets, int top, string pid)
    {
        var server = pid.Length > 0 ? Process.GetProcessById(int.Parse(pid))
            : Process.GetProcessesByName("DocSearch").Single(p => p.Id != Environment.ProcessId);
        TimeSpan Now()
        {
            server.Refresh();
            return server.TotalProcessorTime;
        }
        server.Refresh();
        var k0 = server.PrivilegedProcessorTime;
        var all0 = server.TotalProcessorTime;
        var rows = new List<(string Q, double Cpu, double Wall, double Took, string Path)>();
        foreach (var q in qs)
        {
            string u = $"{url}?q={Q(q)}&cache=0" + (facets ? UiFacets : "");
            Get(u).Json.Dispose(); // warm
            double wall = 0, took = 0;
            string path = "";
            var c0 = Now();
            for (int i = 0; i < reps; i++)
            {
                var (j, ms) = Get(u);
                using (j)
                {
                    wall += ms;
                    took += Took(j);
                    path = j.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                }
            }
            rows.Add((q, (Now() - c0).TotalMilliseconds / reps, wall / reps, took / reps, path));
        }
        server.Refresh();
        double kernel = (server.PrivilegedProcessorTime - k0) / (server.TotalProcessorTime - all0);
        double sumCpu = rows.Sum(r => r.Cpu), sumWall = rows.Sum(r => r.Wall);
        Console.WriteLine($"kernel time: {kernel:P0} of the server's CPU (page faults on the mapped index show up here)");
        var cpu = rows.Select(r => r.Cpu).ToList();
        Console.WriteLine($"{rows.Count} queries x {reps}{(facets ? " with the UI's facets" : "")}: server CPU per search mean {sumCpu / rows.Count:F1} ms " +
                          $"(p50 {Pct(cpu, 0.5):F1} p90 {Pct(cpu, 0.9):F1} p99 {Pct(cpu, 0.99):F1}), wall mean {sumWall / rows.Count:F1} ms, " +
                          $"{sumCpu / sumWall:F1} cores busy per search; {Environment.ProcessorCount} cores: at most {Environment.ProcessorCount * 1000.0 / (sumCpu / rows.Count):F0} searches/s");
        var sorted = rows.OrderByDescending(r => r.Cpu).ToList();
        foreach (double f in new[] { 0.01, 0.05, 0.1, 0.25 })
        {
            int k = Math.Max(1, (int)(f * rows.Count));
            Console.WriteLine($"  costliest {f:P0} of queries ({k}): {sorted.Take(k).Sum(r => r.Cpu) / sumCpu:P0} of the CPU");
        }
        Console.WriteLine("by path:");
        foreach (var g in rows.GroupBy(r => r.Path).OrderByDescending(g => g.Sum(r => r.Cpu)))
            Console.WriteLine($"  {g.Key,-14} {g.Count(),5} queries  {g.Sum(r => r.Cpu) / sumCpu,4:P0} of CPU  mean {g.Average(r => r.Cpu),7:F1} ms CPU {g.Average(r => r.Took),6:F1} ms server time");
        Console.WriteLine($"{"cpu ms",8} {"wall",6} {"cores",5}  query");
        foreach (var r in sorted.Take(top))
            Console.WriteLine($"{r.Cpu,8:F0} {r.Wall,6:F1} {r.Cpu / r.Wall,5:F1}  {r.Path,-14} {r.Q}");
    }
}
