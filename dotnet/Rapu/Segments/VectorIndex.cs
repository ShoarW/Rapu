using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Rapu;

/// <summary>
/// Per-segment mmap'd int8 scalar-quantized dense vector store inside .seg:
///
/// Format 1 — "RPV1" (flat row-major int8, used for segments with &lt; <see cref="IvfMinDocs"/> vectors):
///   [u32 magic "RPV1"][i32 dims][i32 numDocs][u32 reserved=0]
///   [bitset hasVec: Align4((numDocs + 7) / 8) bytes]
///   [float32 scales: numDocs * 4 bytes]
///   [sbyte data: numDocs * dims bytes]
///
/// Format 2 — "RPV2" (IVF-Flat int8 ANN index, used automatically for segments with &gt;= <see cref="IvfMinDocs"/> vectors):
///   [u32 magic "RPV2"][i32 dims][i32 numDocs][i32 numClusters K][i32 numVecs M][u32 reserved=0]
///   [float32 centroids: K * dims * 4 bytes]     (L2-normalized unit centroids, row-major)
///   [i32 listOff: (K + 1) * 4 bytes]            (CSR offsets per cluster, listOff[K] == M)
///   [i32 listDocs: M * 4 bytes]                 (doc ordinal for each clustered entry)
///   [float32 listScales: M * 4 bytes]           (int8 scale for each clustered entry)
///   [sbyte listData: M * dims bytes]            (contiguous int8 vectors per cluster)
///   [i32 docSlot: numDocs * 4 bytes]            (slot in [0..M-1] for O(1) Decode(d), or -1)
///
/// Zero GC heap copies: reads directly from the segment's mmap'd SegBytes and scores with AVX2 SIMD
/// (16 int8 multiply-adds per instruction) while honoring FacetRun / deletion exclusions natively.
/// </summary>
internal sealed class VectorIndex
{
    public const uint MagicV1 = 0x31565052; // "RPV1"
    public const uint MagicV2 = 0x32565052; // "RPV2"

    /// <summary>Segments with at least this many vectors build an IVF-int8 (RPV2) index; smaller segments stay flat (RPV1).</summary>
    internal static int IvfMinDocs = 8_192;

    readonly SegBytes buf;
    readonly bool isIvf;
    public readonly int Dims, NumDocs, NumClusters, NumVecs;

    // RPV1 offsets
    readonly int hasVecAt, scalesAt, dataAt;
    // RPV2 offsets
    readonly int centroidsAt, listOffAt, listDocsAt, listScalesAt, listDataAt, docSlotAt;

    VectorIndex(SegBytes buf, int offset)
    {
        this.buf = buf;
        var hdr = buf.AsSpan(offset, 16);
        uint magic = BitConverter.ToUInt32(hdr);
        Dims = BitConverter.ToInt32(hdr[4..]);
        NumDocs = BitConverter.ToInt32(hdr[8..]);
        if (Dims <= 0 || NumDocs < 0)
            throw new InvalidDataException($"VectorIndex: bad header dims={Dims} numDocs={NumDocs}");

        if (magic == MagicV1)
        {
            isIvf = false;
            hasVecAt = offset + 16;
            int bitBytes = AlignUp((NumDocs + 7) >> 3, 4);
            scalesAt = hasVecAt + bitBytes;
            dataAt = scalesAt + NumDocs * 4;
            NumClusters = 0;
            NumVecs = NumDocs;
        }
        else if (magic == MagicV2)
        {
            isIvf = true;
            var hdr2 = buf.AsSpan(offset, 24);
            NumClusters = BitConverter.ToInt32(hdr2[12..]);
            NumVecs = BitConverter.ToInt32(hdr2[16..]);
            if (NumClusters <= 0 || NumVecs < 0)
                throw new InvalidDataException($"VectorIndex: bad RPV2 header K={NumClusters} M={NumVecs}");
            centroidsAt = offset + 24;
            listOffAt = centroidsAt + NumClusters * Dims * 4;
            listDocsAt = listOffAt + (NumClusters + 1) * 4;
            listScalesAt = listDocsAt + NumVecs * 4;
            listDataAt = listScalesAt + NumVecs * 4;
            docSlotAt = AlignUp(listDataAt + NumVecs * Dims, 4);
        }
        else
        {
            throw new InvalidDataException("VectorIndex: bad magic");
        }
    }

    public static VectorIndex Open(SegBytes buf, int offset) => new(buf, offset);

    public bool IsIvf => isIvf;

    /// <summary>Encodes doc vectors (in segment order) into an RPV1 (flat) or RPV2 (IVF-int8) blob, or empty if none.</summary>
    public static byte[] Encode(int numDocs, Func<int, float[]?> getVector)
    {
        int dims = 0, numVecs = 0;
        for (int d = 0; d < numDocs; d++)
        {
            var v = getVector(d);
            if (v is { Length: > 0 })
            {
                if (dims == 0) dims = v.Length;
                else if (v.Length != dims)
                    throw new ArgumentException($"vector dimension mismatch: got {v.Length}, expected {dims}");
                numVecs++;
            }
        }
        if (dims == 0 || numVecs == 0) return [];
        return numVecs >= IvfMinDocs
            ? EncodeIvf(numDocs, numVecs, dims, getVector)
            : EncodeFlat(numDocs, dims, getVector);
    }

    static byte[] EncodeFlat(int numDocs, int dims, Func<int, float[]?> getVector)
    {
        int bitBytes = AlignUp((numDocs + 7) >> 3, 4);
        long total = 16L + bitBytes + 4L * numDocs + (long)numDocs * dims;
        if (total > int.MaxValue) throw new InvalidOperationException($"vector section too large ({total} bytes)");
        var blob = new byte[(int)total];
        var span = blob.AsSpan();
        BitConverter.TryWriteBytes(span, MagicV1);
        BitConverter.TryWriteBytes(span[4..], dims);
        BitConverter.TryWriteBytes(span[8..], numDocs);
        BitConverter.TryWriteBytes(span[12..], 0u);

        int hasVecOff = 16;
        int scalesOff = hasVecOff + bitBytes;
        int dataOff = scalesOff + numDocs * 4;

        Parallel.For(0, numDocs, d =>
        {
            var v = getVector(d);
            if (v is not { Length: > 0 }) return;
            if (!TryQuantize(v, MemoryMarshal.Cast<byte, sbyte>(blob.AsSpan(dataOff + d * dims, dims)), out float scale))
                return;
            BitConverter.TryWriteBytes(blob.AsSpan(scalesOff + d * 4, 4), scale);
        });
        for (int d = 0; d < numDocs; d++)
        {
            if (BitConverter.ToSingle(blob, scalesOff + d * 4) > 0)
                blob[hasVecOff + (d >> 3)] |= (byte)(1 << (d & 7));
        }
        return blob;
    }

    static byte[] EncodeIvf(int numDocs, int expectedVecs, int dims, Func<int, float[]?> getVector)
    {
        // Collect normalized unit vectors and their doc ordinals.
        var validDocs = new int[expectedVecs];
        var unitVecs = new float[expectedVecs][];
        int m = 0;
        for (int d = 0; d < numDocs; d++)
        {
            var v = getVector(d);
            if (v is not { Length: > 0 }) continue;
            var u = Normalize(v);
            if (u == null) continue;
            validDocs[m] = d;
            unitVecs[m] = u;
            m++;
        }
        if (m == 0) return [];
        if (m < 16) return EncodeFlat(numDocs, dims, getVector);

        int k = Math.Clamp((int)Math.Round(Math.Sqrt(m)), 8, 1024);
        if (k > m) k = m;

        // Train K unit centroids via deterministic mini-batch spherical k-means (8 Lloyd iterations).
        int trainN = Math.Min(m, Math.Max(k * 32, 32_768));
        var sample = new float[trainN][];
        for (int i = 0; i < trainN; i++)
            sample[i] = unitVecs[(int)((long)i * m / trainN)];

        var centroids = new float[k * dims];
        // Deterministic spread-out initial centroids (golden-ratio stride avoids periodic cluster aliasing).
        var usedSeed = new HashSet<int>(k);
        long stride = Math.Max(1, (long)(trainN * 0.6180339887498949));
        long cur = 0;
        for (int c = 0; c < k; c++)
        {
            int idx = (int)(cur % trainN);
            while (!usedSeed.Add(idx)) idx = (idx + 1) % trainN;
            Array.Copy(sample[idx], 0, centroids, c * dims, dims);
            cur += stride;
        }

        var trainAssign = new int[trainN];
        var sums = new double[k * dims];
        var counts = new int[k];
        const int Iters = 8;
        for (int it = 0; it < Iters; it++)
        {
            Parallel.For(0, trainN, i =>
            {
                var v = sample[i];
                int best = 0;
                float bestDot = float.NegativeInfinity;
                for (int c = 0; c < k; c++)
                {
                    float dot = DotFloat(v, centroids.AsSpan(c * dims, dims));
                    if (dot > bestDot) { bestDot = dot; best = c; }
                }
                trainAssign[i] = best;
            });

            Array.Clear(sums);
            Array.Clear(counts);
            for (int i = 0; i < trainN; i++)
            {
                int c = trainAssign[i];
                counts[c]++;
                var v = sample[i];
                int off = c * dims;
                for (int j = 0; j < dims; j++) sums[off + j] += v[j];
            }
            int reseedCur = it * 997;
            for (int c = 0; c < k; c++)
            {
                int off = c * dims;
                if (counts[c] == 0)
                {
                    // Reseed empty cluster deterministically from sample.
                    int pick = Math.Abs((reseedCur + c * 7919) % trainN);
                    Array.Copy(sample[pick], 0, centroids, off, dims);
                    continue;
                }
                double norm2 = 0;
                for (int j = 0; j < dims; j++) { double x = sums[off + j]; norm2 += x * x; }
                if (!(norm2 > 0)) continue;
                float inv = (float)(1.0 / Math.Sqrt(norm2));
                for (int j = 0; j < dims; j++) centroids[off + j] = (float)(sums[off + j] * inv);
            }
        }

        // Assign every vector to its nearest centroid in parallel.
        var assign = new int[m];
        Parallel.For(0, m, i =>
        {
            var v = unitVecs[i];
            int best = 0;
            float bestDot = float.NegativeInfinity;
            for (int c = 0; c < k; c++)
            {
                float dot = DotFloat(v, centroids.AsSpan(c * dims, dims));
                if (dot > bestDot) { bestDot = dot; best = c; }
            }
            assign[i] = best;
        });

        // Build CSR offsets and slot mapping.
        var listOff = new int[k + 1];
        for (int i = 0; i < m; i++) listOff[assign[i] + 1]++;
        for (int c = 0; c < k; c++) listOff[c + 1] += listOff[c];

        var cursor = (int[])listOff.Clone();
        var slotOfVec = new int[m];
        for (int i = 0; i < m; i++) slotOfVec[i] = cursor[assign[i]]++;

        int centroidsOff = 24;
        int listOffOff = centroidsOff + k * dims * 4;
        int listDocsOff = listOffOff + (k + 1) * 4;
        int listScalesOff = listDocsOff + m * 4;
        int listDataOff = listScalesOff + m * 4;
        int docSlotOff = AlignUp(listDataOff + m * dims, 4);
        long total = docSlotOff + 4L * numDocs;
        if (total > int.MaxValue) throw new InvalidOperationException($"IVF vector section too large ({total} bytes)");

        var blob = new byte[(int)total];
        var span = blob.AsSpan();
        BitConverter.TryWriteBytes(span, MagicV2);
        BitConverter.TryWriteBytes(span[4..], dims);
        BitConverter.TryWriteBytes(span[8..], numDocs);
        BitConverter.TryWriteBytes(span[12..], k);
        BitConverter.TryWriteBytes(span[16..], m);
        BitConverter.TryWriteBytes(span[20..], 0u);

        MemoryMarshal.AsBytes(centroids.AsSpan()).CopyTo(span.Slice(centroidsOff, k * dims * 4));
        MemoryMarshal.AsBytes(listOff.AsSpan()).CopyTo(span.Slice(listOffOff, (k + 1) * 4));

        var docSlots = MemoryMarshal.Cast<byte, int>(span.Slice(docSlotOff, numDocs * 4));
        docSlots.Fill(-1);
        for (int i = 0; i < m; i++)
            docSlots[validDocs[i]] = slotOfVec[i];

        Parallel.For(0, m, i =>
        {
            int slot = slotOfVec[i];
            int d = validDocs[i];
            BitConverter.TryWriteBytes(blob.AsSpan(listDocsOff + slot * 4, 4), d);
            TryQuantizeNormalized(unitVecs[i], MemoryMarshal.Cast<byte, sbyte>(blob.AsSpan(listDataOff + slot * dims, dims)), out float scale);
            BitConverter.TryWriteBytes(blob.AsSpan(listScalesOff + slot * 4, 4), scale);
        });
        return blob;
    }

    /// <summary>L2-normalizes `v` and returns a new unit float[], or null if zero/non-finite.</summary>
    public static float[]? Normalize(ReadOnlySpan<float> v)
    {
        double sum = 0;
        for (int i = 0; i < v.Length; i++)
        {
            float x = v[i];
            if (!float.IsFinite(x)) return null;
            sum += (double)x * x;
        }
        if (!(sum > 0)) return null;
        float inv = (float)(1.0 / Math.Sqrt(sum));
        var res = new float[v.Length];
        for (int i = 0; i < v.Length; i++) res[i] = v[i] * inv;
        return res;
    }

    /// <summary>L2-normalizes `src` and quantizes into `dst` (int8 in [-127, 127]), returning per-unit scale.</summary>
    public static bool TryQuantize(ReadOnlySpan<float> src, Span<sbyte> dst, out float scale)
    {
        double sum = 0;
        for (int i = 0; i < src.Length; i++)
        {
            float x = src[i];
            if (!float.IsFinite(x)) { scale = 0; return false; }
            sum += (double)x * x;
        }
        if (!(sum > 0)) { scale = 0; return false; }
        float invNorm = (float)(1.0 / Math.Sqrt(sum));
        float maxAbs = 0;
        for (int i = 0; i < src.Length; i++)
        {
            float a = MathF.Abs(src[i] * invNorm);
            if (a > maxAbs) maxAbs = a;
        }
        if (!(maxAbs > 0)) { scale = 0; return false; }
        scale = maxAbs / 127f;
        float invScale = 127f / maxAbs;
        for (int i = 0; i < src.Length; i++)
        {
            int q = (int)MathF.Round(src[i] * invNorm * invScale);
            dst[i] = (sbyte)Math.Clamp(q, -127, 127);
        }
        return true;
    }

    static void TryQuantizeNormalized(ReadOnlySpan<float> unit, Span<sbyte> dst, out float scale)
    {
        float maxAbs = 0;
        for (int i = 0; i < unit.Length; i++)
        {
            float a = MathF.Abs(unit[i]);
            if (a > maxAbs) maxAbs = a;
        }
        if (!(maxAbs > 0)) { scale = 0; dst.Clear(); return; }
        scale = maxAbs / 127f;
        float invScale = 127f / maxAbs;
        for (int i = 0; i < unit.Length; i++)
            dst[i] = (sbyte)Math.Clamp((int)MathF.Round(unit[i] * invScale), -127, 127);
    }

    /// <summary>Reconstructs an approximate unit float[] for doc `d` (used when merging segments), or null if absent.</summary>
    public float[]? Decode(int d)
    {
        if ((uint)d >= (uint)NumDocs) return null;
        if (isIvf)
        {
            int slot = MemoryMarshal.Cast<byte, int>(buf.AsSpan(docSlotAt, NumDocs * 4))[d];
            if ((uint)slot >= (uint)NumVecs) return null;
            float scale = MemoryMarshal.Cast<byte, float>(buf.AsSpan(listScalesAt, NumVecs * 4))[slot];
            if (!(scale > 0)) return null;
            var q = MemoryMarshal.Cast<byte, sbyte>(buf.AsSpan(listDataAt + slot * Dims, Dims));
            var res = new float[Dims];
            for (int i = 0; i < Dims; i++) res[i] = q[i] * scale;
            return res;
        }
        var bits = buf.AsSpan(hasVecAt, (NumDocs + 7) >> 3);
        if ((bits[d >> 3] & (1 << (d & 7))) == 0) return null;
        float sc = MemoryMarshal.Cast<byte, float>(buf.AsSpan(scalesAt, NumDocs * 4))[d];
        if (!(sc > 0)) return null;
        var q1 = MemoryMarshal.Cast<byte, sbyte>(buf.AsSpan(dataAt + d * Dims, Dims));
        var r1 = new float[Dims];
        for (int i = 0; i < Dims; i++) r1[i] = q1[i] * sc;
        return r1;
    }

    /// <summary>
    /// SIMD int8 scan over non-excluded docs in this segment (flat for RPV1, IVF cluster probe for RPV2),
    /// collecting top `limit` (doc, cosine) pairs &gt;= `minScore` into `top` (sorted descending by cosine).
    /// `probes`: 0 = auto, &gt; 0 = probe that many IVF clusters, &lt; 0 = exhaustive (all clusters).
    /// </summary>
    public void Search(ReadOnlySpan<float> qNorm, ReadOnlySpan<sbyte> qVec, float qScale, byte[] excl, bool exclAny,
        int limit, float minScore, List<(int Doc, float Score)> top,
        int[]? localGroups = null, int maxPerGroup = 0, int probes = 0)
    {
        if (limit <= 0 || NumDocs == 0 || qVec.Length != Dims) return;
        if (isIvf)
        {
            SearchIvf(qNorm, qVec, qScale, excl, exclAny, limit, minScore, top, localGroups, maxPerGroup, probes);
            return;
        }
        SearchFlat(qVec, qScale, excl, exclAny, limit, minScore, top, localGroups, maxPerGroup);
    }

    readonly struct ClusterScoreDesc : IComparer<(int Cluster, float Score)>
    {
        public int Compare((int Cluster, float Score) a, (int Cluster, float Score) b) => b.Score.CompareTo(a.Score);
    }

    unsafe void SearchFlat(ReadOnlySpan<sbyte> qVec, float qScale, byte[] excl, bool exclAny, int limit, float minScore,
        List<(int Doc, float Score)> top, int[]? localGroups, int maxPerGroup)
    {
        var bits = buf.AsSpan(hasVecAt, (NumDocs + 7) >> 3);
        var scales = MemoryMarshal.Cast<byte, float>(buf.AsSpan(scalesAt, NumDocs * 4));
        var data = MemoryMarshal.Cast<byte, sbyte>(buf.AsSpan(dataAt, NumDocs * Dims));

        ref float sBase = ref MemoryMarshal.GetReference(scales);
        ref byte bBase = ref MemoryMarshal.GetReference(bits);
        ref byte eBase = ref exclAny && excl.Length >= NumDocs ? ref MemoryMarshal.GetArrayDataReference(excl) : ref Unsafe.NullRef<byte>();
        bool checkExcl = !Unsafe.IsNullRef(ref eBase);

        int dims = Dims;
        int n = NumDocs;
        float cut = minScore;
        fixed (sbyte* pq = qVec)
        fixed (sbyte* pd = data)
        {
            if (localGroups != null && maxPerGroup > 0)
            {
                var dq = new DistinctTopK<(int Doc, float Score)>(limit, maxPerGroup, (a, b) =>
                {
                    int c = b.Score.CompareTo(a.Score);
                    return c != 0 ? c : a.Doc.CompareTo(b.Doc);
                });
                for (int d = 0; d < n; d++)
                {
                    if (checkExcl && Unsafe.Add(ref eBase, d) != 0) continue;
                    if ((Unsafe.Add(ref bBase, d >> 3) & (1 << (d & 7))) == 0) continue;
                    int dot = DotInt8Ptr(pq, pd + (nint)d * dims, dims);
                    float cos = dot * (qScale * Unsafe.Add(ref sBase, d));
                    if (cos < cut) continue;
                    if (dq.IsFull && cos <= dq.Worst.Score) continue;
                    int lg = (uint)d < (uint)localGroups.Length ? localGroups[d] : -1;
                    long key = lg >= 0 ? lg : -(long)d - 1;
                    dq.Offer((d, cos), key);
                    if (dq.IsFull && dq.Worst.Score > cut) cut = dq.Worst.Score;
                }
                top.AddRange(dq.ToList());
                return;
            }

            int cnt = top.Count;
            if (cnt >= limit && top[^1].Score > cut) cut = top[^1].Score;
            for (int d = 0; d < n; d++)
            {
                if (checkExcl && Unsafe.Add(ref eBase, d) != 0) continue;
                if ((Unsafe.Add(ref bBase, d >> 3) & (1 << (d & 7))) == 0) continue;
                int dot = DotInt8Ptr(pq, pd + (nint)d * dims, dims);
                float cos = dot * (qScale * Unsafe.Add(ref sBase, d));
                if (cos < cut) continue;
                if (cnt >= limit && cos <= top[^1].Score) continue;
                int at = cnt;
                while (at > 0 && top[at - 1].Score < cos) at--;
                top.Insert(at, (d, cos));
                if (top.Count > limit) top.RemoveAt(limit);
                cnt = top.Count;
                if (cnt == limit && top[^1].Score > cut) cut = top[^1].Score;
            }
        }
    }

    unsafe void SearchIvf(ReadOnlySpan<float> qNorm, ReadOnlySpan<sbyte> qVec, float qScale, byte[] excl, bool exclAny,
        int limit, float minScore, List<(int Doc, float Score)> top, int[]? localGroups, int maxPerGroup, int probes)
    {
        int k = NumClusters;
        int dims = Dims;
        int targetProbes = probes < 0 ? k : probes > 0 ? Math.Min(k, probes) : Math.Clamp(k / 16, 8, 64);
        if (targetProbes > k) targetProbes = k;

        // Rank clusters by similarity to query centroid (stackalloc when k <= 1024: zero heap allocation).
        var centroids = MemoryMarshal.Cast<byte, float>(buf.AsSpan(centroidsAt, k * dims * 4));
        Span<(int Cluster, float Score)> order = k <= 1024
            ? stackalloc (int Cluster, float Score)[k]
            : new (int Cluster, float Score)[k];
        if (targetProbes < k)
        {
            for (int c = 0; c < k; c++)
                order[c] = (c, DotFloat(qNorm, centroids.Slice(c * dims, dims)));
            order.Sort(default(ClusterScoreDesc));
        }
        else
        {
            for (int c = 0; c < k; c++) order[c] = (c, 0f);
        }

        var listOff = MemoryMarshal.Cast<byte, int>(buf.AsSpan(listOffAt, (k + 1) * 4));
        var listDocs = MemoryMarshal.Cast<byte, int>(buf.AsSpan(listDocsAt, NumVecs * 4));
        var listScales = MemoryMarshal.Cast<byte, float>(buf.AsSpan(listScalesAt, NumVecs * 4));
        var listData = MemoryMarshal.Cast<byte, sbyte>(buf.AsSpan(listDataAt, NumVecs * dims));

        ref float sBase = ref MemoryMarshal.GetReference(listScales);
        ref int docBase = ref MemoryMarshal.GetReference(listDocs);
        ref byte eBase = ref exclAny && excl.Length >= NumDocs ? ref MemoryMarshal.GetArrayDataReference(excl) : ref Unsafe.NullRef<byte>();
        bool checkExcl = !Unsafe.IsNullRef(ref eBase);

        float cut = minScore;
        bool useDistinct = localGroups != null && maxPerGroup > 0;
        var dq = useDistinct
            ? new DistinctTopK<(int Doc, float Score)>(limit, maxPerGroup, (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.Doc.CompareTo(b.Doc);
            })
            : null;
        int cnt = top.Count;
        if (!useDistinct && cnt >= limit && top[^1].Score > cut) cut = top[^1].Score;

        fixed (sbyte* pq = qVec)
        fixed (sbyte* pd = listData)
        {
            for (int pi = 0; pi < k; pi++)
            {
                // Stop once targetProbes clusters are scanned — unless a selective filter left us short of `limit` hits.
                if (pi >= targetProbes && (!checkExcl || (useDistinct ? dq!.Count : cnt) >= limit)) break;
                int c = order[pi].Cluster;
                int start = listOff[c], end = listOff[c + 1];
                for (int slot = start; slot < end; slot++)
                {
                    int d = Unsafe.Add(ref docBase, slot);
                    if (checkExcl && Unsafe.Add(ref eBase, d) != 0) continue;
                    int dot = DotInt8Ptr(pq, pd + (nint)slot * dims, dims);
                    float cos = dot * (qScale * Unsafe.Add(ref sBase, slot));
                    if (cos < cut) continue;
                    if (useDistinct)
                    {
                        if (dq!.IsFull && cos <= dq.Worst.Score) continue;
                        int lg = (uint)d < (uint)localGroups!.Length ? localGroups[d] : -1;
                        long key = lg >= 0 ? lg : -(long)d - 1;
                        dq.Offer((d, cos), key);
                        if (dq.IsFull && dq.Worst.Score > cut) cut = dq.Worst.Score;
                    }
                    else
                    {
                        if (cnt >= limit && cos <= top[^1].Score) continue;
                        int at = cnt;
                        while (at > 0 && top[at - 1].Score < cos) at--;
                        top.Insert(at, (d, cos));
                        if (top.Count > limit) top.RemoveAt(limit);
                        cnt = top.Count;
                        if (cnt == limit && top[^1].Score > cut) cut = top[^1].Score;
                    }
                }
            }
        }
        if (useDistinct) top.AddRange(dq!.ToList());
    }

    /// <summary>SIMD int8 × int8 dot product: 2x unrolled AVX2 (32 elements/step, zero overflow up to 65k dims).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe int DotInt8(ref sbyte a, ref sbyte b, int n)
    {
        fixed (sbyte* pa = &a)
        fixed (sbyte* pb = &b)
            return DotInt8Ptr(pa, pb, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe int DotInt8Ptr(sbyte* pa, sbyte* pb, int n)
    {
        int i = 0;
        int sum = 0;
        if (Avx2.IsSupported && n >= 16)
        {
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i + 32 <= n; i += 32)
            {
                var va0 = Avx2.ConvertToVector256Int16(pa + i);
                var vb0 = Avx2.ConvertToVector256Int16(pb + i);
                var va1 = Avx2.ConvertToVector256Int16(pa + i + 16);
                var vb1 = Avx2.ConvertToVector256Int16(pb + i + 16);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va0, vb0));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(va1, vb1));
            }
            for (; i + 16 <= n; i += 16)
            {
                var va = Avx2.ConvertToVector256Int16(pa + i);
                var vb = Avx2.ConvertToVector256Int16(pb + i);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va, vb));
            }
            sum = Vector256.Sum(Avx2.Add(acc0, acc1));
        }
        else if (Vector.IsHardwareAccelerated && n >= Vector<sbyte>.Count)
        {
            var acc = Vector<int>.Zero;
            int step = Vector<sbyte>.Count;
            ref sbyte ra = ref *pa;
            ref sbyte rb = ref *pb;
            for (; i + step <= n; i += step)
            {
                var va = Vector.LoadUnsafe(ref ra, (nuint)i);
                var vb = Vector.LoadUnsafe(ref rb, (nuint)i);
                Vector.Widen(va, out var aLo, out var aHi);
                Vector.Widen(vb, out var bLo, out var bHi);
                var pLo = aLo * bLo;
                var pHi = aHi * bHi;
                Vector.Widen(pLo, out var p0, out var p1);
                Vector.Widen(pHi, out var p2, out var p3);
                acc += (p0 + p1) + (p2 + p3);
            }
            sum = Vector.Sum(acc);
        }
        for (; i < n; i++)
            sum += pa[i] * pb[i];
        return sum;
    }

    /// <summary>Exact float × float dot product for centroids and LiveSegment unit vectors (2x unrolled FMA/AVX).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float DotFloat(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int i = 0, n = a.Length;
        float sum = 0;
        if (Avx.IsSupported && n >= 16)
        {
            var acc0 = Vector256<float>.Zero;
            var acc1 = Vector256<float>.Zero;
            ref float ra = ref MemoryMarshal.GetReference(a);
            ref float rb = ref MemoryMarshal.GetReference(b);
            if (Fma.IsSupported)
            {
                for (; i + 16 <= n; i += 16)
                {
                    acc0 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref ra, (nuint)i), Vector256.LoadUnsafe(ref rb, (nuint)i), acc0);
                    acc1 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref ra, (nuint)(i + 8)), Vector256.LoadUnsafe(ref rb, (nuint)(i + 8)), acc1);
                }
            }
            else
            {
                for (; i + 16 <= n; i += 16)
                {
                    acc0 = Avx.Add(acc0, Avx.Multiply(Vector256.LoadUnsafe(ref ra, (nuint)i), Vector256.LoadUnsafe(ref rb, (nuint)i)));
                    acc1 = Avx.Add(acc1, Avx.Multiply(Vector256.LoadUnsafe(ref ra, (nuint)(i + 8)), Vector256.LoadUnsafe(ref rb, (nuint)(i + 8))));
                }
            }
            for (; i + 8 <= n; i += 8)
                acc0 = Avx.Add(acc0, Avx.Multiply(Vector256.LoadUnsafe(ref ra, (nuint)i), Vector256.LoadUnsafe(ref rb, (nuint)i)));
            sum = Vector256.Sum(Avx.Add(acc0, acc1));
        }
        else if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count)
        {
            var acc = Vector<float>.Zero;
            int step = Vector<float>.Count;
            ref float ra = ref MemoryMarshal.GetReference(a);
            ref float rb = ref MemoryMarshal.GetReference(b);
            for (; i + step <= n; i += step)
            {
                var va = Vector.LoadUnsafe(ref ra, (nuint)i);
                var vb = Vector.LoadUnsafe(ref rb, (nuint)i);
                acc += va * vb;
            }
            sum = Vector.Sum(acc);
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    static int AlignUp(int v, int a) => (v + a - 1) & ~(a - 1);
}
