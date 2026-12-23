using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Rapu;

/// <summary>
/// Pooled scratch arrays for searches: one process-wide pool per power-of-two size. Small arrays: at
/// most 16 per size. Large-object-heap arrays (85,000 bytes and up) are all kept: a miss would allocate
/// one and a full bucket would drop one, and either brings on full garbage collections, which pause every
/// search (12 searches at once on 1M products: 26 full collections in 15 s, pauses up to 276 ms). What the
/// pool keeps is what the searches running at once (SearchIndex's gate) needed at their peak.
/// DOCSEARCH_POOL_PER_SIZE overrides the small-bucket cap (0 = ArrayPool&lt;T&gt;.Shared for A/B);
/// DOCSEARCH_POOL_LARGE_CAP caps the large buckets (the old caps: 8 under 4 MB, 4 from 4 MB).
/// </summary>
static class Pool<T>
{
    public static readonly ArrayPool<T> Shared = PoolSettings.PerSize > 0
        ? new TieredArrayPool<T>(PoolSettings.PerSize)
        : ArrayPool<T>.Shared;
}

sealed class TieredArrayPool<T>(int smallCap) : ArrayPool<T>
{
    sealed class Bucket
    {
        public readonly Lock Gate = new();
        public readonly Stack<T[]> Stack = new();
    }

    readonly Bucket[] buckets = Enumerable.Range(0, 31).Select(_ => new Bucket()).ToArray();
    static readonly int ElemBytes = Unsafe.SizeOf<T>();

    int CapFor(int b) => PoolSettings.CapFor((1L << b) * ElemBytes, smallCap);

    public override T[] Rent(int minimumLength)
    {
        if (minimumLength <= 0) return [];
        int b = minimumLength <= 16 ? 4 : 32 - BitOperations.LeadingZeroCount((uint)(minimumLength - 1));
        if (b >= buckets.Length) return new T[minimumLength];
        var bk = buckets[b];
        lock (bk.Gate)
        {
            if (bk.Stack.TryPop(out var a)) return a;
        }
        return new T[1 << b];
    }

    public override void Return(T[] array, bool clearArray = false)
    {
        if (array.Length == 0 || (array.Length & (array.Length - 1)) != 0) return;
        int b = BitOperations.Log2((uint)array.Length);
        if (b < 4 || b >= buckets.Length) return;
        int cap = CapFor(b);
        var bk = buckets[b];
        if (clearArray) Array.Clear(array);
        lock (bk.Gate)
        {
            if (bk.Stack.Count < cap) bk.Stack.Push(array);
        }
    }
}

static class PoolSettings
{
    public static readonly int PerSize = int.TryParse(Tuning.Get("DOCSEARCH_POOL_PER_SIZE"), out int n) ? n : 16;

    /// <summary>Arrays this size and up go to the large object heap.</summary>
    public const int LargeBytes = 85_000;

    /// <summary>-1: keep every large array (the default); otherwise the old tiered caps, for A/B runs.</summary>
    static readonly int LargeCap = Tuning.Get("DOCSEARCH_POOL_LARGE_CAP") == "old" ? -2
        : int.TryParse(Tuning.Get("DOCSEARCH_POOL_LARGE_CAP"), out int c) ? c : -1;

    /// <summary>How many arrays of this many bytes a bucket keeps.</summary>
    public static int CapFor(long bytes, int smallCap)
    {
        if (bytes < LargeBytes) return bytes <= 16_384 ? Math.Max(smallCap, 64) : Math.Max(smallCap, 32);
        if (LargeCap == -1) return int.MaxValue;
        if (LargeCap >= 0) return LargeCap;
        return bytes >= 4 << 20 ? Math.Min(smallCap, 4) : bytes >= 1 << 20 ? Math.Min(smallCap, 8) : smallCap;
    }
}
