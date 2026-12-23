using System.Runtime.CompilerServices;

namespace Rapu;

/// <summary>Shared constants and small helpers of the index format and scoring.</summary>
static class Fmt
{
    public const int FTitle = 0, FText = 1, NumFields = 2;
    /// <summary>BM25F parameters (also baked into stored block bounds).</summary>
    public const double K1 = 1.2;
    public static readonly double[] B = [0.5, 0.75];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Varint(ReadOnlySpan<byte> b, ref int p)
    {
        uint x = b[p++], v = x & 127;
        int shift = 7;
        while ((x & 128) != 0)
        {
            x = b[p++];
            v |= (x & 127) << shift;
            shift += 7;
        }
        return v;
    }

    /// <summary>Length codes: exact below 128, then buckets of 8 (Lucene-style norms).</summary>
    public static int LenCode(int len) => len < 128 ? len : Math.Min(255, 128 + ((len - 128) >> 3));
    public static int LenDecode(int code) => code < 128 ? code : 128 + ((code - 128) << 3) + 4;
}

/// <summary>Keeps the k items with the highest score; ties keep insertion order.</summary>
sealed class TopK<T>(int k)
{
    public readonly List<(int Score, T Item)> Items = new();

    public bool WouldAdd(int s) => Items.Count < k || s > Items[^1].Score;

    public void Add(int s, T item)
    {
        if (!WouldAdd(s)) return;
        int i = Items.Count;
        while (i > 0 && Items[i - 1].Score < s) i--;
        Items.Insert(i, (s, item));
        if (Items.Count > k) Items.RemoveAt(Items.Count - 1);
    }
}
