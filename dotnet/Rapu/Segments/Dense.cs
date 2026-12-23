using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// A second form of a very common term's postings, built at load: a bitmap over the segment's chunks,
/// cumulative popcounts per 64-bit word, and the tfs in list order. Filtering candidates against it
/// costs one bit test per candidate (plus a popcount for a hit) instead of decoding the whole list,
/// which for "the" or "of" is most of the segment.
/// </summary>
internal sealed class DenseList
{
    readonly ulong[] bits;
    /// <summary>Cumulative popcounts every 4 words (256 chunks): 1/4 the memory of per-word rank, same cache line.</summary>
    readonly uint[] rank;
    /// <summary>0 = all tfs are 1 (empty array), 4 = 4-bit (tf-1, maxTf &lt;= 16), 8 = 1 byte per posting.</summary>
    readonly byte tfBits;
    readonly byte[] tf;

    DenseList(ulong[] bits, uint[] rank, byte tfBits, byte[] tf)
    {
        this.bits = bits;
        this.rank = rank;
        this.tfBits = tfBits;
        this.tf = tf;
    }

    public long Bytes => bits.Length * 8L + rank.Length * 4L + tf.Length;
    public long TfBytes => tf.Length;
    internal ulong[] Bits => bits;

    /// <summary>From a decoded list; null if a tf doesn't fit a byte.</summary>
    public static DenseList? Build(int numChunks, uint[] ids, uint[] tfs, int df)
    {
        uint maxTf = 0;
        for (int i = 0; i < df; i++)
        {
            uint t = tfs[i];
            if (t > 255) return null;
            if (t > maxTf) maxTf = t;
        }
        var bits = new ulong[(numChunks + 63) >> 6];
        for (int i = 0; i < df; i++) bits[ids[i] >> 6] |= 1UL << (int)(ids[i] & 63);
        byte mode;
        byte[] tf;
        if (maxTf <= 1)
        {
            mode = 0;
            tf = [];
        }
        else if (maxTf <= 16)
        {
            mode = 4;
            tf = new byte[(df + 1) >> 1];
            for (int i = 0; i < df; i++) tf[i >> 1] |= (byte)((tfs[i] - 1) << ((i & 1) << 2));
        }
        else
        {
            mode = 8;
            tf = new byte[df];
            for (int i = 0; i < df; i++) tf[i] = (byte)tfs[i];
        }
        var rank = new uint[(bits.Length + 3) >> 2];
        uint r = 0;
        for (int w = 0; w < bits.Length; w++)
        {
            if ((w & 3) == 0) rank[w >> 2] = r;
            r += (uint)BitOperations.PopCount(bits[w]);
        }
        return new DenseList(bits, rank, mode, tf);
    }

    /// <summary>dst |= this list's chunk bitmap (dst: at least as many words).</summary>
    public void OrInto(ulong[] dst) => BitOps.Or(dst, bits, bits.Length);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int RankAt(ref ulong b0, ref uint r0, int wi, ulong below)
    {
        int r = (int)Unsafe.Add(ref r0, wi >> 2) + BitOperations.PopCount(below) - 1;
        int b4 = wi & ~3;
        if (wi > b4) r += BitOperations.PopCount(Unsafe.Add(ref b0, b4));
        if (wi > b4 + 1) r += BitOperations.PopCount(Unsafe.Add(ref b0, b4 + 1));
        if (wi > b4 + 2) r += BitOperations.PopCount(Unsafe.Add(ref b0, b4 + 2));
        return r;
    }

    /// <summary>The postings of chunks cand[0..nCand) (any order is kept), into ids/tfs; returns the count.</summary>
    public int Probe(int[] cand, int nCand, uint[] ids, uint[] tfs)
    {
        ref int c0 = ref MemoryMarshal.GetArrayDataReference(cand);
        ref ulong b0 = ref MemoryMarshal.GetArrayDataReference(bits);
        ref uint r0 = ref MemoryMarshal.GetArrayDataReference(rank);
        ref uint i0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint f0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        int outN = 0;
        if (tfBits == 0)
        {
            for (int i = 0; i < nCand; i++)
            {
                int c = Unsafe.Add(ref c0, i);
                if (((Unsafe.Add(ref b0, c >> 6) >> c) & 1) == 0) continue;
                Unsafe.Add(ref i0, outN) = (uint)c;
                Unsafe.Add(ref f0, outN++) = 1u;
            }
            return outN;
        }
        ref byte t0 = ref MemoryMarshal.GetArrayDataReference(tf);
        if (tfBits == 4)
        {
            for (int i = 0; i < nCand; i++)
            {
                int c = Unsafe.Add(ref c0, i);
                int wi = c >> 6;
                ulong below = Unsafe.Add(ref b0, wi) << (63 - (c & 63));
                if ((long)below >= 0) continue;
                int r = RankAt(ref b0, ref r0, wi, below);
                Unsafe.Add(ref i0, outN) = (uint)c;
                Unsafe.Add(ref f0, outN++) = (((uint)Unsafe.Add(ref t0, r >> 1) >> ((r & 1) << 2)) & 0xFu) + 1u;
            }
            return outN;
        }
        for (int i = 0; i < nCand; i++)
        {
            int c = Unsafe.Add(ref c0, i);
            int wi = c >> 6;
            ulong below = Unsafe.Add(ref b0, wi) << (63 - (c & 63));
            if ((long)below >= 0) continue;
            int r = RankAt(ref b0, ref r0, wi, below);
            Unsafe.Add(ref i0, outN) = (uint)c;
            Unsafe.Add(ref f0, outN++) = Unsafe.Add(ref t0, r);
        }
        return outN;
    }
}

static class BitOps
{
    /// <summary>dst[0..n) |= src[0..n).</summary>
    public static void Or(ulong[] dst, ulong[] src, int n)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
            for (; i + Vector<ulong>.Count <= n; i += Vector<ulong>.Count)
                (new Vector<ulong>(dst, i) | new Vector<ulong>(src, i)).CopyTo(dst, i);
        for (; i < n; i++) dst[i] |= src[i];
    }

    /// <summary>dst[from..to) |= src[from..to).</summary>
    public static void OrRange(ulong[] dst, ulong[] src, int from, int to)
    {
        int i = from;
        if (Vector.IsHardwareAccelerated)
            for (; i + Vector<ulong>.Count <= to; i += Vector<ulong>.Count)
                (new Vector<ulong>(dst, i) | new Vector<ulong>(src, i)).CopyTo(dst, i);
        for (; i < to; i++) dst[i] |= src[i];
    }

    /// <summary>dst[0..n) &amp;= src[0..n); false if the result is all zero.</summary>
    public static bool And(ulong[] dst, ulong[] src, int n)
    {
        int i = 0;
        var any = Vector<ulong>.Zero;
        if (Vector.IsHardwareAccelerated)
            for (; i + Vector<ulong>.Count <= n; i += Vector<ulong>.Count)
            {
                var v = new Vector<ulong>(dst, i) & new Vector<ulong>(src, i);
                v.CopyTo(dst, i);
                any |= v;
            }
        ulong rest = 0;
        for (; i < n; i++) rest |= dst[i] &= src[i];
        return rest != 0 || any != Vector<ulong>.Zero;
    }

    /// <summary>dst[lo..hi] &amp;= src[lo..hi], shrinking [lo..hi] to tight non-zero bounds; false if all zero.</summary>
    public static bool AndRange(ulong[] dst, ulong[] src, ref int lo, ref int hi)
    {
        int i = lo, to = hi + 1;
        if (Vector.IsHardwareAccelerated)
            for (; i + Vector<ulong>.Count <= to; i += Vector<ulong>.Count)
                (new Vector<ulong>(dst, i) & new Vector<ulong>(src, i)).CopyTo(dst, i);
        for (; i < to; i++) dst[i] &= src[i];
        int a = lo, b = hi;
        while (a <= b && dst[a] == 0) a++;
        if (a > b) return false;
        while (b > a && dst[b] == 0) b--;
        lo = a;
        hi = b;
        return true;
    }
}
