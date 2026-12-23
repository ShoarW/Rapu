using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rapu;

/// <summary>
/// Postings codec (format v3, codec "vbp128"). A list of df postings (chunk id ascending, tf &gt;= 1) at offset P:
///
///   nb = ceil(df / 128) blocks
///   nb == 1: [f32 bound]                                   then the block
///   nb &gt;  1: nb x [u32 lastId][u32 blockOff from P][f32 bound]  then the blocks
///   block of n = min(128, rest) postings:
///     [u8 bwD][u8 bwT][n x bwD bits: gap-1][n x bwT bits: tf-1]
///   full blocks (n = 128) use a 4-lane vertical bit layout (SIMD unpack, see UnpackIdsV); the last
///   partial block packs values one after another, LSB first (each part byte-padded)
///
/// The gap of a block's first posting is from the previous block's last id (-1 for the first block).
/// Bounds are block maxima of tf / (tf + K1 (1 - b + b len / avgRef)) for the segment's own average
/// field length (see ListBounds). Width 0 means "all gaps 1" / "all tfs 1". The postings region is
/// padded with 8 zero bytes so unaligned 32-bit loads never run past the buffer.
/// </summary>
static class Postings
{
    public const int Block = 128;
    public const string Codec = "vbp128";

    public static int Blocks(int df) => (df + Block - 1) / Block;

    /// <summary>Offset of the first block (after the skip table).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FirstBlock(int p, int df) => df <= Block ? p + 4 : p + 12 * Blocks(df);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Load32(ref byte b0, int at) => Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref b0, at));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PackedBytes(int n, int width) => (n * width + 7) >> 3;

    /// <summary>Unpack n (gap-1) values into ids after prev; returns the last id. Partial blocks: scalar layout.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint UnpackIds(ref byte b0, int p, int width, uint prev, ref uint o0, int n)
    {
        if (n == Block) return UnpackIdsV(ref Unsafe.Add(ref b0, p), width, prev, ref o0);
        if (width == 0)
        {
            for (int i = 0; i < n; i++) Unsafe.Add(ref o0, i) = ++prev;
            return prev;
        }
        uint mask = (1u << width) - 1;
        int bit = 0;
        uint acc = prev;
        for (int i = 0; i < n; i++)
        {
            acc += ((Load32(ref b0, p + (bit >> 3)) >> (bit & 7)) & mask) + 1;
            Unsafe.Add(ref o0, i) = acc;
            bit += width;
        }
        return acc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void UnpackTfs(ref byte b0, int p, int width, ref uint o0, int n)
    {
        if (n == Block)
        {
            UnpackTfsV(ref Unsafe.Add(ref b0, p), width, ref o0);
            return;
        }
        if (width == 0)
        {
            for (int i = 0; i < n; i++) Unsafe.Add(ref o0, i) = 1;
            return;
        }
        uint mask = (1u << width) - 1;
        int bit = 0;
        for (int i = 0; i < n; i++)
        {
            Unsafe.Add(ref o0, i) = ((Load32(ref b0, p + (bit >> 3)) >> (bit & 7)) & mask) + 1;
            bit += width;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint TfAt(ref byte b0, int p, int width, int i)
    {
        if (width == 0) return 1;
        int bit = i * width;
        return ((Load32(ref b0, p + (bit >> 3)) >> (bit & 7)) & ((1u << width) - 1)) + 1;
    }

    // --- full blocks: 4-lane vertical layout, unpacked with SIMD ----------------------------------
    // Value i of a full block is in lane i & 3, slot i >> 2. Lane l's 32 values are packed LSB first
    // into w 32-bit words, interleaved with the other lanes: word k of lane l is u32 #(4k + l). So one
    // 16-byte load holds word k of all four lanes, and four consecutive values unpack together. Same
    // size as the scalar layout (16 w bytes); the first value is still the low w bits of the first u32.

    /// <summary>Unpack 128 (gap-1) values into ids after prev; returns the last id.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint UnpackIdsV(ref byte src, int w, uint prev, ref uint dst)
    {
        if (w == 0)
        {
            var step = Vector128.Create(1u, 2, 3, 4);
            var four = Vector128.Create(4u);
            var v = Vector128.Create(prev) + step;
            for (int j = 0; j < Block / 4; j++, v += four) v.StoreUnsafe(ref dst, (nuint)(4 * j));
            return prev + Block;
        }
        ref uint s0 = ref Unsafe.As<byte, uint>(ref src);
        var mask = Vector128.Create((1u << w) - 1);
        var run = Vector128.Create(prev);
        int bit = 0;
        for (int j = 0; j < Block / 4; j++, bit += w)
        {
            int k = bit >> 5, s = bit & 31;
            var v = Vector128.ShiftRightLogical(Vector128.LoadUnsafe(ref s0, (nuint)(4 * k)), s);
            if (s + w > 32) v |= Vector128.ShiftLeft(Vector128.LoadUnsafe(ref s0, (nuint)(4 * k + 4)), 32 - s);
            v = (v & mask) + Vector128<uint>.One;
            // Inclusive prefix sum of the four gaps, plus the previous last id.
            v += Sse2.ShiftLeftLogical128BitLane(v, 4);
            v += Sse2.ShiftLeftLogical128BitLane(v, 8);
            v += run;
            v.StoreUnsafe(ref dst, (nuint)(4 * j));
            run = Vector128.Shuffle(v, Vector128.Create(3u));
        }
        return run.ToScalar();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void UnpackTfsV(ref byte src, int w, ref uint dst)
    {
        if (w == 0)
        {
            for (int j = 0; j < Block / 4; j++) Vector128<uint>.One.StoreUnsafe(ref dst, (nuint)(4 * j));
            return;
        }
        ref uint s0 = ref Unsafe.As<byte, uint>(ref src);
        var mask = Vector128.Create((1u << w) - 1);
        int bit = 0;
        for (int j = 0; j < Block / 4; j++, bit += w)
        {
            int k = bit >> 5, s = bit & 31;
            var v = Vector128.ShiftRightLogical(Vector128.LoadUnsafe(ref s0, (nuint)(4 * k)), s);
            if (s + w > 32) v |= Vector128.ShiftLeft(Vector128.LoadUnsafe(ref s0, (nuint)(4 * k + 4)), 32 - s);
            ((v & mask) + Vector128<uint>.One).StoreUnsafe(ref dst, (nuint)(4 * j));
        }
    }

    /// <summary>Value i of a full block's part at p (vertical layout), plus one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint AtV(ref byte b0, int p, int w, int i)
    {
        if (w == 0) return 1;
        int bit = (i >> 2) * w, k = bit >> 5, s = bit & 31, at = p + 4 * (4 * k + (i & 3));
        uint v = Load32(ref b0, at) >> s;
        if (s + w > 32) v |= Load32(ref b0, at + 16) << (32 - s);
        return (v & ((1u << w) - 1)) + 1;
    }

    static void PackV(ByteBuf wr, ReadOnlySpan<uint> vals, int w)
    {
        if (w == 0) return;
        int start = wr.Reserve(16 * w);
        var dst = MemoryMarshal.Cast<byte, uint>(wr.Data.AsSpan(start, 16 * w));
        dst.Clear();
        for (int i = 0; i < Block; i++)
        {
            int bit = (i >> 2) * w, k = bit >> 5, s = bit & 31, lane = i & 3;
            ulong x = (ulong)vals[i] << s;
            dst[4 * k + lane] |= (uint)x;
            if (s + w > 32) dst[4 * (k + 1) + lane] |= (uint)(x >> 32);
        }
    }

    public static int Decode(SegBytes buf, int p, int df, uint[] ids, uint[] tfs)
    {
        if (ids.Length < df || tfs.Length < df) throw new ArgumentException("scratch too small");
        ref byte b0 = ref buf.Ref;
        ref uint i0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint t0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        int q = FirstBlock(p, df), k = 0;
        uint prev = uint.MaxValue;
        // Full blocks with a constant count (the JIT/AOT compiler unrolls and folds them), then the rest.
        for (int full = df & ~(Block - 1); k < full; k += Block)
        {
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            prev = UnpackIds(ref b0, q, bwD, prev, ref Unsafe.Add(ref i0, k), Block);
            q += 16 * bwD;
            UnpackTfs(ref b0, q, bwT, ref Unsafe.Add(ref t0, k), Block);
            q += 16 * bwT;
        }
        if (k < df)
        {
            int n = df - k;
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIds(ref b0, q, bwD, prev, ref Unsafe.Add(ref i0, k), n);
            UnpackTfs(ref b0, q + PackedBytes(n, bwD), bwT, ref Unsafe.Add(ref t0, k), n);
        }
        return df;
    }

    /// <summary>
    /// Only the postings whose chunk is marked (mark[c] != 0), in list order. Ids are unpacked and
    /// tested on the fly; a tf is read (by its bit position) only for a hit. For dense filtering, where
    /// every block holds a few candidates and none can be skipped.
    /// </summary>
    public static int DecodeMarked(SegBytes buf, int p, int df, byte[] mark, uint[] ids, uint[] tfs)
    {
        ref byte b0 = ref buf.Ref;
        ref byte m0 = ref MemoryMarshal.GetArrayDataReference(mark);
        ref uint i0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint t0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        int q = FirstBlock(p, df), outN = 0, k = 0;
        uint acc = uint.MaxValue;
        Span<uint> tmp = stackalloc uint[Block];
        ref uint x0 = ref MemoryMarshal.GetReference(tmp);
        for (int full = df & ~(Block - 1); k < full; k += Block)
        {
            // Full block: SIMD unpack, then test the marks.
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            int pt = q + 16 * bwD;
            acc = UnpackIdsV(ref Unsafe.Add(ref b0, q), bwD, acc, ref x0);
            for (int i = 0; i < Block; i++)
            {
                uint c = Unsafe.Add(ref x0, i);
                if (Unsafe.Add(ref m0, (nint)c) != 0)
                {
                    Unsafe.Add(ref i0, outN) = c;
                    Unsafe.Add(ref t0, outN++) = AtV(ref b0, pt, bwT, i);
                }
            }
            q = pt + 16 * bwT;
        }
        if (k < df) MarkedBlock(ref b0, q, df - k, ref acc, ref m0, ref i0, ref t0, ref outN);
        return outN;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int MarkedBlock(ref byte b0, int q, int n, ref uint accRef, ref byte m0, ref uint i0, ref uint t0, ref int outRef)
    {
        int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
        q += 2;
        int pt = q + PackedBytes(n, bwD);
        uint acc = accRef;
        int outN = outRef;
        if (bwD == 0)
        {
            for (int i = 0; i < n; i++)
            {
                acc++;
                if (Unsafe.Add(ref m0, (nint)acc) != 0)
                {
                    Unsafe.Add(ref i0, outN) = acc;
                    Unsafe.Add(ref t0, outN++) = TfAt(ref b0, pt, bwT, i);
                }
            }
        }
        else
        {
            uint mask = (1u << bwD) - 1;
            int bit = 0;
            for (int i = 0; i < n; i++)
            {
                acc += ((Load32(ref b0, q + (bit >> 3)) >> (bit & 7)) & mask) + 1;
                bit += bwD;
                if (Unsafe.Add(ref m0, (nint)acc) != 0)
                {
                    Unsafe.Add(ref i0, outN) = acc;
                    Unsafe.Add(ref t0, outN++) = TfAt(ref b0, pt, bwT, i);
                }
            }
        }
        accRef = acc;
        outRef = outN;
        return pt + PackedBytes(n, bwT);
    }

    /// <summary>Last chunk id of block b in a multi-block list at offset p.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint LastIdOf(SegBytes buf, int p, int b) => Load32(ref buf.Ref, p + 12 * b);

    /// <summary>Decode block b of the list at p (df postings) into ids/tfs; returns the block's posting count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DecodeBlock(SegBytes buf, int p, int df, int b, uint[] ids, uint[] tfs)
    {
        if (df <= Block) return DecodeBlockAt(buf, p + 4, uint.MaxValue, df, ids, tfs);
        ref byte b0 = ref buf.Ref;
        uint prev = b == 0 ? uint.MaxValue : Load32(ref b0, p + 12 * (b - 1));
        int q = p + (int)Load32(ref b0, p + 12 * b + 4);
        int rem = df - b * Block;
        if (rem >= Block)
        {
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIdsV(ref Unsafe.Add(ref b0, q), bwD, prev, ref MemoryMarshal.GetArrayDataReference(ids));
            UnpackTfsV(ref Unsafe.Add(ref b0, q + 16 * bwD), bwT, ref MemoryMarshal.GetArrayDataReference(tfs));
            return Block;
        }
        return DecodeBlockAt(buf, q, prev, rem, ids, tfs);
    }

    /// <summary>One block at byte offset q (its header included), after chunk id prev; n postings.</summary>
    public static int DecodeBlockAt(SegBytes buf, int q, uint prev, int n, uint[] ids, uint[] tfs)
    {
        ref byte b0 = ref buf.Ref;
        int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
        q += 2;
        UnpackIds(ref b0, q, bwD, prev, ref MemoryMarshal.GetArrayDataReference(ids), n);
        UnpackTfs(ref b0, q + PackedBytes(n, bwD), bwT, ref MemoryMarshal.GetArrayDataReference(tfs), n);
        return n;
    }

    /// <summary>First chunk id of the block at q, after chunk id prev.</summary>
    public static uint FirstIdAt(SegBytes buf, int q, uint prev)
    {
        int bwD = buf[q];
        if (bwD == 0) return prev + 1;
        return prev + (Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref buf.Ref, q + 2)) & ((1u << bwD) - 1)) + 1;
    }

    /// <summary>Decode a list except the blocks flagged in skip. Jumps over skipped blocks via the skip table.</summary>
    public static int DecodeSkipping(SegBytes buf, int p, int df, bool[] skip, uint[] ids, uint[] tfs)
    {
        ref byte b0 = ref buf.Ref;
        ref uint i0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint t0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        if (df <= Block)
        {
            if (skip[0]) return 0;
            int q = p + 4;
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIds(ref b0, q, bwD, uint.MaxValue, ref i0, df);
            UnpackTfs(ref b0, q + PackedBytes(df, bwD), bwT, ref t0, df);
            return df;
        }
        int nb = Blocks(df), outN = 0;
        for (int b = 0; b < nb; b++)
        {
            if (skip[b]) continue;
            int n = Math.Min(Block, df - b * Block);
            uint prev = b == 0 ? uint.MaxValue : Load32(ref b0, p + 12 * (b - 1));
            int q = p + (int)Load32(ref b0, p + 12 * b + 4);
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIds(ref b0, q, bwD, prev, ref Unsafe.Add(ref i0, outN), n);
            UnpackTfs(ref b0, q + PackedBytes(n, bwD), bwT, ref Unsafe.Add(ref t0, outN), n);
            outN += n;
        }
        return outN;
    }

    /// <summary>First block &gt;= b whose lastId &gt;= target (nb if none), galloping the skip table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int GallopSkip(ref byte b0, int p, int nb, int b, uint target)
    {
        if (Load32(ref b0, p + 12 * b) >= target) return b;
        int lo = b, step = 1, hi = b + 1;
        while (hi < nb && Load32(ref b0, p + 12 * hi) < target)
        {
            lo = hi;
            step <<= 1;
            hi = lo + step;
        }
        if (hi > nb) hi = nb;
        while (lo + 1 < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (Load32(ref b0, p + 12 * mid) < target) lo = mid;
            else hi = mid;
        }
        return hi;
    }

    /// <summary>Postings whose chunk is in cand[0..nCand) (sorted); skips blocks via the skip table and reads TFs lazily on hits.</summary>
    public static int DecodeFiltered(SegBytes buf, int p, int df, int[] cand, int nCand, uint[] ids, uint[] tfs,
        uint[] tmpA, uint[] tmpB)
    {
        if (nCand == 0) return 0;
        ref byte b0 = ref buf.Ref;
        ref uint a0 = ref MemoryMarshal.GetArrayDataReference(tmpA);
        ref uint i0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint t0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        int outN = 0, ci = 0;
        if (df <= Block)
        {
            int q = p + 4;
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIds(ref b0, q, bwD, uint.MaxValue, ref a0, df);
            ci = Segment.Gallop(cand, nCand, 0, (int)a0);
            if (ci >= nCand || (uint)cand[ci] > Unsafe.Add(ref a0, df - 1)) return 0;
            int pt = q + PackedBytes(df, bwD);
            bool full = df == Block;
            for (int i = 0; i < df && ci < nCand; i++)
            {
                int c = (int)Unsafe.Add(ref a0, i);
                ci = Segment.Gallop(cand, nCand, ci, c);
                if (ci < nCand && cand[ci] == c)
                {
                    Unsafe.Add(ref i0, outN) = (uint)c;
                    Unsafe.Add(ref t0, outN++) = bwT == 0 ? 1u : (full ? AtV(ref b0, pt, bwT, i) : TfAt(ref b0, pt, bwT, i));
                }
            }
            return outN;
        }
        int nb = Blocks(df);
        for (int b = 0; b < nb && ci < nCand; b++)
        {
            b = GallopSkip(ref b0, p, nb, b, (uint)cand[ci]);
            if (b >= nb) break;
            int n = Math.Min(Block, df - b * Block);
            uint prev = b == 0 ? uint.MaxValue : Load32(ref b0, p + 12 * (b - 1));
            int q = p + (int)Load32(ref b0, p + 12 * b + 4);
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            UnpackIds(ref b0, q, bwD, prev, ref a0, n);
            ci = Segment.Gallop(cand, nCand, ci, (int)a0);
            if (ci >= nCand) break;
            if ((uint)cand[ci] > Unsafe.Add(ref a0, n - 1)) continue;
            int pt = q + PackedBytes(n, bwD);
            bool full = n == Block;
            for (int i = 0; i < n && ci < nCand; i++)
            {
                int c = (int)Unsafe.Add(ref a0, i);
                ci = Segment.Gallop(cand, nCand, ci, c);
                if (ci < nCand && cand[ci] == c)
                {
                    Unsafe.Add(ref i0, outN) = (uint)c;
                    Unsafe.Add(ref t0, outN++) = bwT == 0 ? 1u : (full ? AtV(ref b0, pt, bwT, i) : TfAt(ref b0, pt, bwT, i));
                }
            }
        }
        return outN;
    }

    /// <summary>Set bits in dst for every chunk id in the list, skipping TF unpacking and avoiding scratch arrays.</summary>
    public static void OrIdsInto(SegBytes buf, int p, int df, ulong[] dst)
    {
        ref byte b0 = ref buf.Ref;
        ref ulong d0 = ref MemoryMarshal.GetArrayDataReference(dst);
        Span<uint> tmp = stackalloc uint[Block];
        ref uint x0 = ref MemoryMarshal.GetReference(tmp);
        int q = FirstBlock(p, df), k = 0;
        uint prev = uint.MaxValue;
        for (int full = df & ~(Block - 1); k < full; k += Block)
        {
            int bwD = Unsafe.Add(ref b0, q), bwT = Unsafe.Add(ref b0, q + 1);
            q += 2;
            prev = UnpackIdsV(ref Unsafe.Add(ref b0, q), bwD, prev, ref x0);
            q += 16 * bwD + 16 * bwT;
            for (int i = 0; i < Block; i++)
            {
                uint c = Unsafe.Add(ref x0, i);
                Unsafe.Add(ref d0, (nint)(c >> 6)) |= 1UL << (int)(c & 63);
            }
        }
        if (k < df)
        {
            int n = df - k;
            int bwD = Unsafe.Add(ref b0, q);
            UnpackIds(ref b0, q + 2, bwD, prev, ref x0, n);
            for (int i = 0; i < n; i++)
            {
                uint c = Unsafe.Add(ref x0, i);
                Unsafe.Add(ref d0, (nint)(c >> 6)) |= 1UL << (int)(c & 63);
            }
        }
    }

    /// <summary>Set bits in dst for chunk ids in [minC, maxC], jumping over outside blocks (and blocks with no bits in `mask`) via the skip table.</summary>
    public static void OrIdsIntoRange(SegBytes buf, int p, int df, ulong[] dst, uint minC, uint maxC, ulong[]? mask = null)
    {
        ref byte b0 = ref buf.Ref;
        ref ulong d0 = ref MemoryMarshal.GetArrayDataReference(dst);
        Span<uint> tmp = stackalloc uint[Block];
        ref uint x0 = ref MemoryMarshal.GetReference(tmp);
        uint span = maxC - minC;
        if (df <= Block)
        {
            int q = p + 4;
            int bwD = Unsafe.Add(ref b0, q);
            UnpackIds(ref b0, q + 2, bwD, uint.MaxValue, ref x0, df);
            if (x0 > maxC || Unsafe.Add(ref x0, df - 1) < minC) return;
            for (int i = 0; i < df; i++)
            {
                uint c = Unsafe.Add(ref x0, i);
                if (c - minC <= span) Unsafe.Add(ref d0, (nint)(c >> 6)) |= 1UL << (int)(c & 63);
            }
            return;
        }
        int nb = Blocks(df);
        ref ulong m0 = ref (mask != null ? ref MemoryMarshal.GetArrayDataReference(mask) : ref Unsafe.NullRef<ulong>());
        for (int b = GallopSkip(ref b0, p, nb, 0, minC); b < nb; b++)
        {
            uint prev = b == 0 ? uint.MaxValue : Load32(ref b0, p + 12 * (b - 1));
            if (b > 0 && prev >= maxC) break;
            if (mask != null)
            {
                uint blockLo = b == 0 ? minC : Math.Max(minC, prev + 1);
                uint blockHi = Math.Min(maxC, Load32(ref b0, p + 12 * b));
                int w0 = (int)(blockLo >> 6), w1 = (int)(blockHi >> 6);
                bool any = false;
                for (int w = w0; w <= w1; w++)
                {
                    if (Unsafe.Add(ref m0, (nint)w) != 0) { any = true; break; }
                }
                if (!any) continue;
            }
            int q = p + (int)Load32(ref b0, p + 12 * b + 4);
            int n = Math.Min(Block, df - b * Block);
            int bwD = Unsafe.Add(ref b0, q);
            UnpackIds(ref b0, q + 2, bwD, prev, ref x0, n);
            if (x0 > maxC) break;
            if (Unsafe.Add(ref x0, n - 1) < minC) continue;
            for (int i = 0; i < n; i++)
            {
                uint c = Unsafe.Add(ref x0, i);
                if (c - minC <= span) Unsafe.Add(ref d0, (nint)(c >> 6)) |= 1UL << (int)(c & 63);
            }
        }
    }

    // --- writing ------------------------------------------------------------------------------

    static int Bits(uint v) => v == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount(v);

    static void Pack(ByteBuf w, ReadOnlySpan<uint> vals, int width)
    {
        if (vals.Length == Block)
        {
            PackV(w, vals, width);
            return;
        }
        if (width == 0) return;
        int bytes = PackedBytes(vals.Length, width);
        int start = w.Reserve(bytes);
        var dst = w.Data.AsSpan(start, bytes);
        dst.Clear();
        int bit = 0;
        foreach (uint v in vals)
        {
            ulong x = (ulong)v << (bit & 7);
            int at = bit >> 3;
            for (int j = 0; x != 0; j++, x >>= 8) dst[at + j] |= (byte)x;
            bit += width;
        }
    }

    /// <summary>
    /// Append one list (ids ascending) using precomputed BM25 length-norm table `lenNorm[chunkLen[id]]`
    /// (zero delegate overhead per posting).
    /// </summary>
    public static void Encode(ByteBuf w, ReadOnlySpan<uint> ids, ReadOnlySpan<uint> tfs,
        ReadOnlySpan<byte> chunkLen, ReadOnlySpan<double> lenNorm)
    {
        int df = ids.Length, nb = Blocks(df);
        int p = w.Length;
        int table = w.Reserve(nb == 1 ? 4 : 12 * nb);
        Span<uint> gaps = stackalloc uint[Block], tv = stackalloc uint[Block];
        uint prev = uint.MaxValue;
        for (int b = 0; b < nb; b++)
        {
            int from = b * Block, n = Math.Min(Block, df - from);
            uint orD = 0, orT = 0;
            double max = 0;
            for (int i = 0; i < n; i++)
            {
                uint id = ids[from + i];
                gaps[i] = id - prev - 1;
                prev = id;
                uint tfu = tfs[from + i];
                tv[i] = tfu - 1;
                orD |= gaps[i];
                orT |= tv[i];
                double tf = tfu;
                double s = tf / (tf + lenNorm[chunkLen[(int)id]]);
                if (s > max) max = s;
            }
            int bwD = Bits(orD), bwT = Bits(orT);
            if (nb == 1) BitConverter.TryWriteBytes(w.Data.AsSpan(table), RoundUp(max));
            else
            {
                var e = w.Data.AsSpan(table + 12 * b);
                BitConverter.TryWriteBytes(e, prev);
                BitConverter.TryWriteBytes(e[4..], (uint)(w.Length - p));
                BitConverter.TryWriteBytes(e[8..], RoundUp(max));
            }
            w.Byte((byte)bwD);
            w.Byte((byte)bwT);
            Pack(w, gaps[..n], bwD);
            Pack(w, tv[..n], bwT);
        }
    }

    /// <summary>Append one list (ids ascending). `sat(i)` is posting i's saturation term (for block bounds).</summary>
    public static void Encode(ByteBuf w, ReadOnlySpan<uint> ids, ReadOnlySpan<uint> tfs, Func<int, double> sat)
    {
        int df = ids.Length, nb = Blocks(df);
        int p = w.Length;
        int table = w.Reserve(nb == 1 ? 4 : 12 * nb);
        Span<uint> gaps = stackalloc uint[Block], tv = stackalloc uint[Block];
        uint prev = uint.MaxValue;
        for (int b = 0; b < nb; b++)
        {
            int from = b * Block, n = Math.Min(Block, df - from);
            uint orD = 0, orT = 0;
            double max = 0;
            for (int i = 0; i < n; i++)
            {
                uint id = ids[from + i];
                gaps[i] = id - prev - 1;
                prev = id;
                tv[i] = tfs[from + i] - 1;
                orD |= gaps[i];
                orT |= tv[i];
                max = Math.Max(max, sat(from + i));
            }
            int bwD = Bits(orD), bwT = Bits(orT);
            if (nb == 1) BitConverter.TryWriteBytes(w.Data.AsSpan(table), RoundUp(max));
            else
            {
                var e = w.Data.AsSpan(table + 12 * b);
                BitConverter.TryWriteBytes(e, prev);
                BitConverter.TryWriteBytes(e[4..], (uint)(w.Length - p));
                BitConverter.TryWriteBytes(e[8..], RoundUp(max));
            }
            w.Byte((byte)bwD);
            w.Byte((byte)bwT);
            Pack(w, gaps[..n], bwD);
            Pack(w, tv[..n], bwT);
        }
    }

    public static float RoundUp(double v)
    {
        float f = (float)v;
        return f < v ? MathF.BitIncrement(f) : f;
    }
}

/// <summary>Growable byte buffer for writing.</summary>
sealed class ByteBuf(int capacity = 1 << 16)
{
    public byte[] Data = new byte[capacity];
    public int Length;

    public int Reserve(int n)
    {
        if (Length + n > Data.Length) Array.Resize(ref Data, Math.Max(Length + n, Data.Length * 2));
        int at = Length;
        Length += n;
        return at;
    }

    public void Byte(byte b)
    {
        int at = Reserve(1);
        Data[at] = b;
    }

    public void Bytes(ReadOnlySpan<byte> b)
    {
        int at = Reserve(b.Length); // (Reserve may replace Data: read it after)
        b.CopyTo(Data.AsSpan(at));
    }

    public void Varint(uint v)
    {
        while (v >= 128)
        {
            Byte((byte)(v | 128));
            v >>= 7;
        }
        Byte((byte)v);
    }

    public void U32(uint v)
    {
        int at = Reserve(4);
        BitConverter.TryWriteBytes(Data.AsSpan(at), v);
    }

    public void Str(string s)
    {
        int n = System.Text.Encoding.UTF8.GetByteCount(s);
        Varint((uint)n);
        int at = Reserve(n);
        System.Text.Encoding.UTF8.GetBytes(s, Data.AsSpan(at));
    }

    public void Align(int a)
    {
        while (Length % a != 0) Byte(0);
    }

    public ReadOnlySpan<byte> Span => Data.AsSpan(0, Length);
}
