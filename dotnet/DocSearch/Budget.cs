using System.Diagnostics;

namespace DocSearch;

/// <summary>The resource budget the CLI runs builds under (build, links, patch).</summary>
static class Budget
{
    /// <summary>
    /// Builds run in a child process held to a budget, so a big build can't take over the machine:
    /// at most `threads` cores (the runtime, thread pool and Parallel loops all see that many), a GC
    /// heap capped at `memGb` (past it the build fails with out-of-memory instead of paging the
    /// machine to a halt), the workstation GC (the server GC keeps a heap per core) and below-normal
    /// priority; disk reads and writes are paced to ioMBps (0 = unpaced) at low disk priority.
    /// Returns the child's exit code, or null when this is the child.
    /// </summary>
    public static int? RunLimited(string[] args, int threads, double memGb, double ioMBps, Action<string> log)
    {
        if (Environment.GetEnvironmentVariable("DOCSEARCH_BUILD_CHILD") == "1")
        {
            Io.MBps = ioMBps;
            Io.Low = true;
            log($"build budget (pid {Environment.ProcessId}): {Environment.ProcessorCount} threads, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (double)(1L << 30):F1} GB, " +
                $"disk {(ioMBps > 0 ? $"{ioMBps:F0} MB/s" : "unpaced")}, low disk priority");
            return null;
        }
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (string a in args) psi.ArgumentList.Add(a);
        psi.Environment["DOCSEARCH_BUILD_CHILD"] = "1";
        psi.Environment["DOTNET_PROCESSOR_COUNT"] = threads.ToString();
        psi.Environment["DOTNET_gcServer"] = "0";
        psi.Environment["DOTNET_GCHeapHardLimit"] = ((long)(memGb * (1L << 30))).ToString("x");
        using var child = Process.Start(psi)!;
        try
        {
            child.PriorityClass = ProcessPriorityClass.BelowNormal;
            // A hard CPU cap: the thread pool can add threads past DOTNET_PROCESSOR_COUNT when work blocks.
            if (threads < Environment.ProcessorCount && Environment.ProcessorCount <= 64 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
                child.ProcessorAffinity = (nint)(((1L << threads) - 1) << (Environment.ProcessorCount - threads));
        }
        catch (Exception)
        {
            // Not allowed: run at normal priority.
        }
        child.WaitForExit();
        return child.ExitCode;
    }

    /// <summary>Default budget: 90% of the cores and 90% of physical memory, leaving a little for the rest of the machine.</summary>
    public static (int Threads, double MemGb) DefaultBudget() =>
        (Math.Max(1, Environment.ProcessorCount * 9 / 10), Math.Max(1, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes * 0.9 / (1L << 30)));
}
