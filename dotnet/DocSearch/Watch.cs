using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DocSearch;

/// <summary>
/// `watch &lt;build.log&gt;`: a live page for a build in progress (or finished). It serves the log as
/// written so far, plus samples of the build process taken every 2 s: memory, cores busy, and bytes
/// read and written. The page (client/build.html) does the parsing and drawing. Cheap by design:
/// one small file read per page poll, one process query per sample.
/// </summary>
static partial class Watch
{
    /// <summary>One sample: unix ms, working set GB, cores busy, read MB/s, write MB/s.</summary>
    readonly record struct Sample(long T, double Gb, double Cores, double ReadMBps, double WriteMBps);

    public static int Run(string logPath, int port, string clientDir, Action<string> log)
    {
        var samples = new List<Sample>();
        var sampler = new Thread(() => SampleLoop(logPath, samples)) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        sampler.Start();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://localhost:{port}");
        var app = builder.Build();
        string page = Path.GetFullPath(Path.Combine(clientDir, "build.html"));
        string fonts = Path.GetFullPath(Path.Combine(clientDir, "fonts"));
        app.MapGet("/", () => Results.File(page, "text/html; charset=utf-8"));
        app.MapGet("/fonts/space-grotesk.woff2", () => Results.File(Path.Combine(fonts, "space-grotesk.woff2"), "font/woff2"));
        app.MapGet("/api/build", async (HttpContext ctx) =>
        {
            Sample[] s;
            lock (samples) s = samples.ToArray();
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("path", Path.GetFullPath(logPath));
                w.WriteString("log", ReadShared(logPath));
                w.WriteNumber("now", DateTimeOffset.Now.ToUnixTimeMilliseconds());
                w.WriteNumber("tzOffsetMin", (int)DateTimeOffset.Now.Offset.TotalMinutes);
                w.WriteNumber("machineCores", Environment.ProcessorCount);
                w.WriteBoolean("alive", s.Length > 0 && DateTimeOffset.Now.ToUnixTimeMilliseconds() - s[^1].T < 6000);
                w.WriteStartArray("samples");
                foreach (var x in s)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(x.T);
                    w.WriteNumberValue(Math.Round(x.Gb, 2));
                    w.WriteNumberValue(Math.Round(x.Cores, 2));
                    w.WriteNumberValue(Math.Round(x.ReadMBps, 1));
                    w.WriteNumberValue(Math.Round(x.WriteMBps, 1));
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            ctx.Response.ContentType = "application/json";
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.Body.WriteAsync(ms.GetBuffer().AsMemory(0, (int)ms.Length));
        });
        log($"watching {logPath} on http://localhost:{port}");
        app.Run();
        return 0;
    }

    static string ReadShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(fs);
            return r.ReadToEnd();
        }
        catch (IOException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"\(pid (\d+)\)")]
    private static partial Regex PidRe();

    /// <summary>
    /// The build process: the pid its log names, else (older logs) the DocSearch process with the
    /// largest working set other than this one; the launcher it runs under is tiny.
    /// </summary>
    static Process? FindBuild(string logPath)
    {
        var m = PidRe().Match(ReadShared(logPath));
        if (m.Success)
            try
            {
                var p = Process.GetProcessById(int.Parse(m.Groups[1].Value));
                return p.HasExited ? null : p;
            }
            catch (ArgumentException)
            {
                return null;
            }
        int self = Environment.ProcessId;
        return Process.GetProcessesByName("DocSearch").Where(p => p.Id != self).MaxBy(p => p.WorkingSet64);
    }

    static void SampleLoop(string logPath, List<Sample> samples)
    {
        Process? p = null;
        TimeSpan cpu0 = default;
        ulong read0 = 0, write0 = 0;
        long t0 = 0;
        while (true)
        {
            try
            {
                if (p == null || p.HasExited)
                {
                    p = FindBuild(logPath);
                    t0 = 0;
                }
                if (p != null)
                {
                    p.Refresh();
                    long t = Stopwatch.GetTimestamp();
                    var cpu = p.TotalProcessorTime;
                    Io(p, out ulong read, out ulong write);
                    if (t0 != 0)
                    {
                        double secs = Stopwatch.GetElapsedTime(t0, t).TotalSeconds;
                        var s = new Sample(DateTimeOffset.Now.ToUnixTimeMilliseconds(), p.WorkingSet64 / (double)(1L << 30),
                            (cpu - cpu0).TotalSeconds / secs, (read - read0) / secs / (1 << 20), (write - write0) / secs / (1 << 20));
                        lock (samples)
                        {
                            samples.Add(s);
                            if (samples.Count > 20_000) samples.RemoveRange(0, 5_000);
                        }
                    }
                    (t0, cpu0, read0, write0) = (t, cpu, read, write);
                }
            }
            catch (Exception)
            {
                // The process exited between calls, or can't be queried: look again next time.
                p = null;
            }
            Thread.Sleep(2000);
        }
    }

    static void Io(Process p, out ulong read, out ulong write)
    {
        read = write = 0;
        if (OperatingSystem.IsWindows() && GetProcessIoCounters(p.Handle, out var c))
        {
            read = c.ReadTransferCount;
            write = c.WriteTransferCount;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
