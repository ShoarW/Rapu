using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DocSearch;

/// <summary>
/// Load test against a running server (`DocSearch stress`), cache off so every request is a real search.
///
///   stress &lt;server&gt; &lt;queries.txt&gt;... [--mode ui|search|typing] [--levels 1,2,4,8,16,32,64] [--seconds 15]
///          [--cache]
///          [--rates 100,200,...] [--pid N] [--max-grow-gb 3]
///
/// Closed loop (--levels): N clients, each sending its next request as soon as the last one answers. Gives the
/// most searches per second the server sustains, and latency at each level of concurrency.
/// Open loop (--rates): requests arrive at a fixed rate whatever the server does, as users would; latency is
/// counted from when a request was due, so a server falling behind shows up as queueing time (no "coordinated
/// omission"). Gives latency at a given load: what a deployment can promise.
///
/// Modes: ui = what the web UI sends (search + facets + snippets), search = plain search with snippets,
/// typing = every prefix of every query with the UI's facets (search-as-you-type).
/// The server's CPU (cores busy) and memory are read from its process (--pid, or the only other DocSearch running).
/// </summary>
static class Stress
{
    const string UiFacets = "&facets=type:15,category:20&hitFacets=type,born,died,occupation";

    [DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint ms);

    sealed class Level
    {
        public readonly List<double> Lat = new(), Took = new();
        public long Errors, Dropped;
        public long Cached;
        public string? FirstError;
    }

    public static int Run(string[] args)
    {
        string Opt(string name, string def)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
        }
        var pos = new List<string>();
        for (int i = 1; i < args.Length; i++)
            if (args[i] == "--cache") continue;
            else if (args[i].StartsWith("--", StringComparison.Ordinal)) i++;
            else pos.Add(args[i]);
        string url = (int.TryParse(pos[0], out _) ? $"http://localhost:{pos[0]}" : pos[0].TrimEnd('/')) + "/api/search";
        string mode = Opt("--mode", "ui");
        var qs = pos.Skip(1).SelectMany(File.ReadLines).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();
        if (mode == "typing") qs = qs.SelectMany(q => Enumerable.Range(1, q.Length).Select(i => q[..i])).ToList();
        bool users = mode == "users";
        var typists = users ? Typists(qs, double.Parse(Opt("--unique", "0.5"), System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(Opt("--zipf", "1"), System.Globalization.CultureInfo.InvariantCulture), new Random(7)).GetEnumerator() : null;
        string extra = mode switch
        {
            "ui" => UiFacets,
            "search" => "",
            "typing" or "users" => UiFacets + "&limit=10",
            _ => throw new ArgumentException($"--mode {mode}: ui, search, typing or users"),
        };
        // Shuffled (fixed seed): neighbouring requests shouldn't be the same kind of query.
        var rnd = new Random(1);
        // --cache: leave the response cache on (after the warm-up every request is a hit: the HTTP layer's ceiling).
        string cacheArg = args.Contains("--cache") || users ? "" : "&cache=0";
        string UrlOf(string q) => $"{url}?q={Uri.EscapeDataString(q)}{cacheArg}{extra}";
        var urls = users ? [] : qs.Select(UrlOf).OrderBy(_ => rnd.Next()).ToArray();
        // Users: an endless stream of keystrokes (a fixed list would wrap and replay what the cache already holds).
        Func<long, string> urlAt = typists != null
            ? _ =>
            {
                lock (typists)
                {
                    typists.MoveNext();
                    return UrlOf(typists.Current);
                }
            }
            : k => urls[k % urls.Length];
        double seconds = double.Parse(Opt("--seconds", "15"), System.Globalization.CultureInfo.InvariantCulture);
        var server = FindServer(Opt("--pid", ""));
        if (OperatingSystem.IsWindows()) timeBeginPeriod(1);
        ThreadPool.SetMinThreads(256, 256);
        using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 4096, PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        double maxGrow = double.Parse(Opt("--max-grow-gb", "3"), System.Globalization.CultureInfo.InvariantCulture);
        server?.Refresh();
        long mem0 = server?.PrivateMemorySize64 ?? 0;
        // Watchdog: a step stops early when the server's private memory grows past --max-grow-gb (no paging the machine).
        var watch = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(250);
                if (server == null) continue;
                server.Refresh();
                if (server.PrivateMemorySize64 - mem0 > maxGrow * 1e9) Volatile.Write(ref abort, true);
            }
        }) { IsBackground = true };
        watch.Start();
        Console.WriteLine($"{(users ? "endless" : urls.Length + " distinct")} {mode} requests, cache {(cacheArg.Length == 0 ? "on" : "off")}, {seconds:F0}s per step (+2s warm-up); " +
                          $"server pid {server?.Id.ToString() ?? "?"}, {Environment.ProcessorCount} logical cores");

        string ratesArg = Opt("--rates", "");
        bool open = ratesArg.Length > 0;
        var steps = (open ? ratesArg : Opt("--levels", "1,2,4,8,16,32,64")).Split(',').Select(s => int.Parse(s.Trim())).ToArray();
        Console.WriteLine(open
            ? $"{"rate/s",7} {"done/s",7} {"p50",7} {"p95",7} {"p99",7} {"max",7}   {"server p50",10} {"p99",6}  {"cores",5} {"client",6} {"mem GB",6} {"cached",6}  errors"
            : $"{"clients",7} {"req/s",7} {"p50",7} {"p95",7} {"p99",7} {"max",7}   {"server p50",10} {"p99",6}  {"cores",5} {"client",6} {"mem GB",6} {"cached",6}  errors");
        foreach (int s in steps)
        {
            var lv = new Level();
            var self = Process.GetCurrentProcess();
            TimeSpan c0 = Cpu(server), s0 = self.TotalProcessorTime;
            long t0 = Stopwatch.GetTimestamp();
            if (open) OpenLoop(http, urlAt, s, seconds, lv).GetAwaiter().GetResult();
            else ClosedLoop(http, urlAt, s, seconds, lv).GetAwaiter().GetResult();
            double wall = Stopwatch.GetElapsedTime(t0).TotalSeconds;
            self.Refresh();
            double cores = (Cpu(server) - c0).TotalSeconds / wall, client = (self.TotalProcessorTime - s0).TotalSeconds / wall;
            server?.Refresh();
            double mem = server != null ? server.PrivateMemorySize64 / 1e9 : double.NaN;
            double rate = lv.Lat.Count / seconds;
            string errs = lv.Errors + lv.Dropped == 0 ? "0" : $"{lv.Errors} errors, {lv.Dropped} not sent (over 4000 waiting){(lv.FirstError != null ? ": " + lv.FirstError : "")}";
            Console.WriteLine($"{s,7} {rate,7:F0} {P(lv.Lat, 0.5),7:F1} {P(lv.Lat, 0.95),7:F1} {P(lv.Lat, 0.99),7:F1} {(lv.Lat.Count > 0 ? lv.Lat.Max() : double.NaN),7:F0}   " +
                              $"{P(lv.Took, 0.5),10:F1} {P(lv.Took, 0.99),6:F1}  {cores,5:F1} {client,6:F1} {mem,6:F1} {(lv.Lat.Count > 0 ? 100.0 * lv.Cached / lv.Lat.Count : 0),5:F0}%  {errs}");
            // Stop climbing once the server is clearly past saturation.
            if (Volatile.Read(ref abort))
            {
                Console.WriteLine($"stopped: the server's memory grew over {maxGrow} GB");
                break;
            }
            if (open && P(lv.Lat, 0.5) > 2000) break;
            if (lv.Errors > lv.Lat.Count / 10 + 10) break;
        }
        return 0;
    }

    /// <summary>
    /// Simulated typists (--mode users): each picks a query by popularity (Zipf with exponent `s` over the
    /// queries in a fixed shuffled order) or, with probability `unique`, types a query of its own (a popular
    /// one plus a word from another query: shares its prefixes, then goes its own way), and sends every
    /// prefix of it in order. Neighbouring keystrokes go to different clients, like interleaved users.
    /// </summary>
    static IEnumerable<string> Typists(List<string> qs, double unique, double s, Random rnd)
    {
        qs = qs.OrderBy(_ => rnd.Next()).ToList();
        var cum = new double[qs.Count];
        double sum = 0;
        for (int i = 0; i < qs.Count; i++) cum[i] = sum += 1 / Math.Pow(i + 1, s);
        var vocab = qs.SelectMany(q => q.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Distinct().ToArray();
        while (true)
        {
            int i = Array.BinarySearch(cum, rnd.NextDouble() * sum);
            string q = qs[Math.Min(i < 0 ? ~i : i, qs.Count - 1)].TrimEnd();
            if (rnd.NextDouble() < unique) q += " " + vocab[rnd.Next(vocab.Length)];
            for (int k = 1; k <= q.Length; k++) yield return q[..k];
        }
    }

    static bool abort;

    static double P(List<double> xs, double p)
    {
        if (xs.Count == 0) return double.NaN;
        xs.Sort();
        return xs[Math.Min(xs.Count - 1, (int)(xs.Count * p))];
    }

    static Process? FindServer(string pid)
    {
        if (pid.Length > 0) return Process.GetProcessById(int.Parse(pid));
        int me = Environment.ProcessId;
        var ps = Process.GetProcessesByName("DocSearch").Where(p => p.Id != me).ToList();
        return ps.Count == 1 ? ps[0] : null;
    }

    static TimeSpan Cpu(Process? p)
    {
        if (p == null) return TimeSpan.Zero;
        p.Refresh();
        return p.TotalProcessorTime;
    }

    /// <summary>One request; returns false on failure. Latency is from `due` (the scheduled time) to the last byte.</summary>
    static async Task Send(HttpClient http, string url, long due, long recordFrom, long recordTo, Level lv)
    {
        try
        {
            using var res = await http.GetAsync(url);
            var body = await res.Content.ReadAsByteArrayAsync();
            long end = Stopwatch.GetTimestamp();
            if (due < recordFrom || due >= recordTo) return;
            if (!res.IsSuccessStatusCode)
            {
                lock (lv)
                {
                    lv.Errors++;
                    lv.FirstError ??= $"HTTP {(int)res.StatusCode}";
                }
                return;
            }
            double ms = Stopwatch.GetElapsedTime(due, end).TotalMilliseconds;
            bool cached = body.AsSpan(0, Math.Min(body.Length, 200)).IndexOf("\"cached\":true"u8) >= 0;
            double took = TookMs(body);
            lock (lv)
            {
                lv.Lat.Add(ms);
                if (cached) lv.Cached++;
                if (!double.IsNaN(took)) lv.Took.Add(took);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            if (due < recordFrom || due >= recordTo) return;
            lock (lv)
            {
                lv.Errors++;
                lv.FirstError ??= e.GetType().Name + ": " + e.Message;
            }
        }
    }

    /// <summary>The server's own search time ("tookMs"), read straight from the bytes.</summary>
    static double TookMs(byte[] body)
    {
        ReadOnlySpan<byte> key = "\"tookMs\":"u8;
        int i = body.AsSpan().IndexOf(key);
        if (i < 0) return double.NaN;
        var rest = body.AsSpan(i + key.Length);
        int n = 0;
        while (n < rest.Length && (char.IsDigit((char)rest[n]) || rest[n] is (byte)'.' or (byte)'-' or (byte)'e' or (byte)'E' or (byte)'+')) n++;
        return System.Buffers.Text.Utf8Parser.TryParse(rest[..n], out double v, out _) ? v : double.NaN;
    }

    static async Task ClosedLoop(HttpClient http, Func<long, string> urlAt, int clients, double seconds, Level lv)
    {
        long start = Stopwatch.GetTimestamp();
        long from = start + (long)(2 * Stopwatch.Frequency), to = from + (long)(seconds * Stopwatch.Frequency);
        int next = 0;
        var workers = Enumerable.Range(0, clients).Select(_ => Task.Run(async () =>
        {
            while (true)
            {
                long now = Stopwatch.GetTimestamp();
                if (now >= to || Volatile.Read(ref abort)) break;
                int i = Interlocked.Increment(ref next);
                await Send(http, urlAt(i), now, from, to, lv);
            }
        })).ToArray();
        await Task.WhenAll(workers);
    }

    static async Task OpenLoop(HttpClient http, Func<long, string> urlAt, int rate, double seconds, Level lv)
    {
        long start = Stopwatch.GetTimestamp();
        long from = start + (long)(2 * Stopwatch.Frequency), to = from + (long)(seconds * Stopwatch.Frequency);
        double every = Stopwatch.Frequency / (double)rate;
        var inFlight = new List<Task>();
        int pending = 0;
        long k = 0;
        while (true)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= to || Volatile.Read(ref abort)) break;
            // Every request due by now goes out (the timer wakes about once a millisecond).
            for (long due = start + (long)(k * every); due <= now && due < to; due = start + (long)(++k * every))
            {
                if (Volatile.Read(ref pending) > 4000)
                {
                    if (due >= from) Interlocked.Increment(ref lv.Dropped);
                    continue;
                }
                Interlocked.Increment(ref pending);
                long d = due;
                string u = urlAt(k);
                inFlight.Add(Task.Run(async () =>
                {
                    try { await Send(http, u, d, from, to, lv); }
                    finally { Interlocked.Decrement(ref pending); }
                }));
            }
            Thread.Sleep(1);
        }
        await Task.WhenAll(inFlight);
    }
}
