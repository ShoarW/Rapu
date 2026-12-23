namespace Rapu;

/// <summary>
/// The thread limit for the search running on this flow (Engine.Options.ThreadsPerSearch). Every parallel loop on
/// the search path asks <see cref="Limit"/> for its degree. Without a limit (the default) nothing is set and each loop
/// keeps its own degree. Parallel.For and Task.Run carry the value to their workers.
/// </summary>
static class Threads
{
    static readonly AsyncLocal<int> cap = new();

    /// <summary>A loop's degree of parallelism (-1: no limit of its own) under the current search's limit.</summary>
    internal static int Limit(int degree)
    {
        int c = cap.Value;
        return c <= 0 ? degree : degree <= 0 ? c : Math.Min(degree, c);
    }

    /// <summary>Options for a loop with no limit of its own.</summary>
    internal static ParallelOptions Options() => new() { MaxDegreeOfParallelism = Limit(-1) };

    /// <summary>Sets the limit for this flow; returns the one to put back with <see cref="Exit"/>.</summary>
    internal static int Enter(int limit)
    {
        int prev = cap.Value;
        cap.Value = limit;
        return prev;
    }

    internal static void Exit(int prev) => cap.Value = prev;
}
