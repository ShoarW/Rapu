using System.Numerics;

namespace Rapu;

/// <summary>
/// Pooled int arrays that are all zero when rented. Sparse facet counting writes a few entries and
/// zeroes exactly those before returning the array, so neither side pays for the array's length:
/// a field with millions of values (categories) costs what the matches touch, not what exists.
/// Process-wide per size bucket, like Pool&lt;T&gt;: small sizes bounded, large-object-heap sizes all kept.
/// </summary>
static class ZeroInts
{
    sealed class Bucket
    {
        public readonly Lock Gate = new();
        public readonly Stack<int[]> Stack = new();
    }

    static readonly Bucket[] buckets = Enumerable.Range(0, 32).Select(_ => new Bucket()).ToArray();

    static int MaxFor(int bucketIndex)
    {
        int cap = PoolSettings.PerSize > 0 ? PoolSettings.PerSize : 16;
        // Large-object-heap arrays are all kept, as in Pool<T> (see there); the old cap was 4 from 1M ints.
        return PoolSettings.CapFor((1L << bucketIndex) * sizeof(int), cap);
    }

    /// <summary>At least n zeros (a power-of-two length).</summary>
    public static int[] Rent(int n)
    {
        int b = n <= 1 ? 0 : 32 - BitOperations.LeadingZeroCount((uint)(n - 1));
        var bk = buckets[b];
        lock (bk.Gate)
        {
            if (bk.Stack.TryPop(out var a)) return a;
        }
        return new int[1 << b];
    }

    /// <summary>Pools an array whose entries are already all zero.</summary>
    public static void ReturnClean(int[] a)
    {
        if (a.Length == 0 || (a.Length & (a.Length - 1)) != 0) return;
        int b = BitOperations.Log2((uint)a.Length);
        int cap = MaxFor(b);
        var bk = buckets[b];
        lock (bk.Gate)
        {
            if (bk.Stack.Count < cap) bk.Stack.Push(a);
        }
    }

    /// <summary>Zeroes a[touched[0..n]] and pools it; every other entry must already be zero.</summary>
    public static void Return(int[] a, int[] touched, int n)
    {
        int b = BitOperations.Log2((uint)a.Length);
        int cap = MaxFor(b);
        var bk = buckets[b];
        // Quick check before zeroing: if the bucket is already full, let the GC collect it without touching memory.
        lock (bk.Gate)
        {
            if (bk.Stack.Count >= cap) return;
        }
        for (int i = 0; i < n; i++) a[touched[i]] = 0;
        lock (bk.Gate)
        {
            if (bk.Stack.Count < cap) bk.Stack.Push(a);
        }
    }
}
