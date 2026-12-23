using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Rapu;

/// <summary>
/// Disk budget for builds, so one doesn't starve the rest of the machine: reads of the input go one
/// at a time, reads and writes together are paced to MBps (0 = unpaced, the default; the server
/// leaves it there), and with Low set the build's files get Windows' low I/O priority hint, so
/// other programs' disk requests go first. (Whole-process background mode was tried: it also trims
/// the working set, so the build page-faults constantly and runs ~20x slower.)
/// </summary>
static class Io
{
    public static double MBps;
    public static bool Low;
    public static readonly SemaphoreSlim ReadGate = new(1);
    static readonly object gate = new();
    /// <summary>When (Stopwatch ticks) the budget is next free.</summary>
    static long next;

    /// <summary>
    /// Charges `bytes` to the budget, sleeping only once the debt reaches 50 ms (and then all of it):
    /// a sleep lasts at least a timer tick (~1-15 ms), so sleeping per small write (a store record)
    /// would turn a 0.6 GB file of tiny records into hours.
    /// </summary>
    public static void Take(long bytes)
    {
        if (MBps <= 0) return;
        long wait;
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            if (next < now) next = now;
            next += (long)(bytes / (MBps * (1 << 20)) * Stopwatch.Frequency);
            wait = next - now;
        }
        if (wait >= Stopwatch.Frequency / 20) Thread.Sleep(TimeSpan.FromSeconds(wait / (double)Stopwatch.Frequency));
    }

    /// <summary>Writes in 4 MB slices, each paced.</summary>
    public static void Write(IStorageOutput o, ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            int n = Math.Min(data.Length, 4 << 20);
            Take(n);
            o.Write(data[..n]);
            data = data[n..];
        }
    }

    /// <summary>Low I/O priority for a file of FolderStorage's, when Low is set.</summary>
    public static void Hint(SafeFileHandle h)
    {
        if (!Low || !OperatingSystem.IsWindows()) return;
        // Low, not VeryLow: very-low I/O is held back whenever anything else touches the disk, which
        // stretched 5 s segment writes to over a minute.
        int low = 1;
        SetFileInformationByHandle(h, 12 /* FileIoPriorityHintInfo */, ref low, sizeof(int));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref int info, int size);
}
