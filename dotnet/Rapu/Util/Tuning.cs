namespace Rapu;

/// <summary>
/// Knobs for experiments and benchmarks (DOCSEARCH_* in the CLI docs). The library reads no environment variables, so
/// a host app always gets the defaults; the DocSearch CLI points <see cref="Source"/> at the environment before it
/// touches the engine.
/// </summary>
static class Tuning
{
    internal static Func<string, string?>? Source;

    internal static string? Get(string name) => Source?.Invoke(name);
}
