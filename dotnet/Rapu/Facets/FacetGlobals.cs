using System.Collections.Concurrent;
using System.Text;

namespace Rapu;

/// <summary>
/// Index-wide ids for one keyword field's values, over the segments that hold many of them, so
/// that merging per-segment counts is integer adds through a map (no value strings) and only the
/// top values get decoded. Global ids follow UTF-8 byte order (= code-point order), the order each
/// segment's own ids already have, so ties break exactly as before.
/// </summary>
sealed class GlobalValues
{
    /// <summary>The fields mapped, by reference (a segment's FacetField for this field).</summary>
    public readonly FacetField[] Parts;
    /// <summary>Per part: local value id -&gt; global id.</summary>
    public readonly int[][] Map;
    public readonly int Count;
    /// <summary>Global id -&gt; one part holding it, and its id there (to decode or compare it).</summary>
    readonly int[] ownerPart, ownerId;

    public GlobalValues(FacetField[] parts)
    {
        Parts = parts;
        int np = parts.Length;
        Map = new int[np][];
        for (int p = 0; p < np; p++) Map[p] = new int[parts[p].NumValues];
        // A k-way merge of the parts' sorted value lists, cut into ranges at values of the biggest part
        // so the ranges merge on separate cores (categories: 16M values in 92 parts, 7.9s -> well under 1s);
        // then each range's ids move up by the values in the ranges before it.
        long all = 0;
        foreach (var f in parts) all += f.NumValues;
        int nr = all >= 200_000 ? Math.Min(256, Environment.ProcessorCount * 8) : 1;
        var big = parts.MaxBy(f => f.NumValues)!;
        if (big.NumValues < nr * 4) nr = 1;
        var cut = new byte[nr - 1][];
        for (int i = 1; i < nr; i++) cut[i - 1] = big.ValueBytes((int)((long)big.NumValues * i / nr)).ToArray();
        // bounds[p][i]: part p's first id with a value >= cut i (0 and NumValues at the ends).
        var bounds = new int[np][];
        Parallel.For(0, np, Threads.Options(), p =>
        {
            var b = bounds[p] = new int[nr + 1];
            b[nr] = parts[p].NumValues;
            for (int i = 1; i < nr; i++) b[i] = parts[p].LowerBound(cut[i - 1], b[i - 1]);
        });
        var rOwnerPart = new int[nr][];
        var rOwnerId = new int[nr][];
        Parallel.For(0, nr, Threads.Options(), ri =>
        {
            var pos = new int[np];
            var heap = new PriorityQueue<int, int>(np, new PartOrder(parts, pos));
            for (int p = 0; p < np; p++)
            {
                pos[p] = bounds[p][ri];
                if (pos[p] < bounds[p][ri + 1]) heap.Enqueue(p, p);
            }
            var op = new List<int>();
            var oi = new List<int>();
            int g = -1;
            while (heap.Count > 0)
            {
                int p = heap.Dequeue();
                int id = pos[p];
                if (g < 0 || !parts[p].ValueBytes(id).SequenceEqual(parts[op[g]].ValueBytes(oi[g])))
                {
                    g++;
                    op.Add(p);
                    oi.Add(id);
                }
                Map[p][id] = g;
                if (++pos[p] < bounds[p][ri + 1]) heap.Enqueue(p, p);
            }
            rOwnerPart[ri] = op.ToArray();
            rOwnerId[ri] = oi.ToArray();
        });
        var off = new int[nr + 1];
        for (int ri = 0; ri < nr; ri++) off[ri + 1] = off[ri] + rOwnerPart[ri].Length;
        Count = off[nr];
        Parallel.For(0, np, Threads.Options(), p =>
        {
            var map = Map[p];
            for (int ri = 1; ri < nr; ri++)
                for (int id = bounds[p][ri]; id < bounds[p][ri + 1]; id++) map[id] += off[ri];
        });
        ownerPart = new int[Count];
        ownerId = new int[Count];
        for (int ri = 0; ri < nr; ri++)
        {
            rOwnerPart[ri].CopyTo(ownerPart, off[ri]);
            rOwnerId[ri].CopyTo(ownerId, off[ri]);
        }
    }

    /// <summary>Orders parts by their current value (pos[part]); the heap's priority is the part index.</summary>
    sealed class PartOrder(FacetField[] parts, int[] pos) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            int c = parts[a].ValueBytes(pos[a]).SequenceCompareTo(parts[b].ValueBytes(pos[b]));
            return c != 0 ? c : a.CompareTo(b);
        }
    }

    public string Value(int g) => Parts[ownerPart[g]].Value(ownerId[g]);

    /// <summary>Global id of a value, or -1.</summary>
    public int Find(ReadOnlySpan<byte> v)
    {
        int lo = 0, hi = Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            int c = Parts[ownerPart[mid]].ValueBytes(ownerId[mid]).SequenceCompareTo(v);
            if (c == 0) return mid;
            if (c < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    public int Find(string v) => Find(Encoding.UTF8.GetBytes(v));

    public int PartOf(FacetField f)
    {
        for (int p = 0; p < Parts.Length; p++) if (ReferenceEquals(Parts[p], f)) return p;
        return -1;
    }

    /// <summary>
    /// The values with the most docs (over all parts, deleted ones included: an upper bound of any
    /// count), most first, ties by lower id: the order top-k counting visits them in (see
    /// FacetRun.TopByBits). The first RankedMax of them, each with its local id in every part.
    /// </summary>
    public sealed class Ranking
    {
        /// <summary>Global ids, most docs first.</summary>
        public required int[] Order;
        /// <summary>Order[i]'s docs over all parts.</summary>
        public required int[] Df;
        /// <summary>Local id of Order[i] in part p at [i * parts + p]; -1 when the part doesn't have it.</summary>
        public required int[] Local;
        /// <summary>Read[i]: the docs of Order[0..i) together (Read.Length = Order.Length + 1).</summary>
        public required long[] Read;
        /// <summary>Docs of the first value past the list (0 when the list has every value).</summary>
        public required int DfAfter;
    }

    public const int RankedMax = 1 << 16; // 64k values x parts x 4 bytes: 24MB for categories
    Ranking? ranking;

    public Ranking Ranked()
    {
        if (Volatile.Read(ref ranking) is { } r) return r;
        lock (Map)
        {
            if (ranking != null) return ranking;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int np = Parts.Length;
            var df = new int[Count];
            for (int p = 0; p < np; p++)
            {
                ReadOnlySpan<int> vs = Parts[p].VStart;
                var map = Map[p];
                for (int v = 0; v < map.Length; v++) df[map[v]] += vs[v + 1] - vs[v];
            }
            // Most docs first, then lower id: one sort of packed keys.
            var keys = new long[Count];
            for (int g = 0; g < Count; g++) keys[g] = ((long)(int.MaxValue - df[g]) << 32) | (uint)g;
            Array.Sort(keys);
            int m = Math.Min(Count, RankedMax);
            var order = new int[m];
            var odf = new int[m];
            var rankOf = new int[Count];
            Array.Fill(rankOf, -1);
            for (int i = 0; i < m; i++)
            {
                order[i] = (int)(keys[i] & 0xFFFFFFFF);
                odf[i] = df[order[i]];
                rankOf[order[i]] = i;
            }
            var local = new int[m * np];
            Array.Fill(local, -1);
            for (int p = 0; p < np; p++)
            {
                var map = Map[p];
                for (int v = 0; v < map.Length; v++)
                    if (rankOf[map[v]] is int i and >= 0) local[i * np + p] = v;
            }
            var read = new long[m + 1];
            for (int i = 0; i < m; i++) read[i + 1] = read[i] + odf[i];
            ranking = new Ranking { Order = order, Df = odf, Read = read, Local = local, DfAfter = m < Count ? df[(int)(keys[m] & 0xFFFFFFFF)] : 0 };
            if (SearchIndex.Trace) Console.WriteLine($"  ranked {Count:N0} values over {np} parts in {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
            return ranking;
        }
    }
}

/// <summary>
/// GlobalValues per field, built on first use for the current segments and rebuilt when the set of
/// large parts changes (merges). Segments holding few values of a field (the live segment, freshly
/// frozen ones) aren't mapped: their values are found by binary search, so writes don't force a
/// rebuild. Fields with few values in total keep the plain string merge, which is cheap for them.
/// </summary>
sealed class FacetGlobals
{
    /// <summary>A segment is mapped on demand when it holds at least this many values of the field.</summary>
    const int MinPart = 256;
    /// <summary>A field gets global ids on demand when its mapped parts hold at least this many values in all.</summary>
    const int MinTotal = 1024;
    /// <summary>Background startup warming only pre-builds truly huge fields (avoids warming dozens of unqueried fields on multi-segment indexes).</summary>
    const int WarmMinPart = 4096;
    const int WarmMinTotal = 50_000;

    readonly ConcurrentDictionary<string, GlobalValues> cache = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);

    static readonly bool Off = Tuning.Get("DOCSEARCH_NOGLOBALFACETS") == "1";

    public GlobalValues? Get(string field, Segment[] segs)
    {
        if (Off) return null;
        var parts = new List<FacetField>();
        long total = 0;
        foreach (var s in segs)
            if (s.Facets.Fields.TryGetValue(field, out var f) && f.NumValues >= MinPart)
            {
                parts.Add(f);
                total += f.NumValues;
            }
        if (total < MinTotal) return null;
        if (cache.TryGetValue(field, out var g) && Same(g.Parts, parts)) return g;
        lock (locks.GetOrAdd(field, _ => new object()))
        {
            if (cache.TryGetValue(field, out g) && Same(g.Parts, parts)) return g;
            g = new GlobalValues(parts.ToArray());
            cache[field] = g;
            return g;
        }
    }

    static bool ShouldWarm(string field, Segment[] segs)
    {
        long total = 0;
        foreach (var s in segs)
            if (s.Facets.Fields.TryGetValue(field, out var f) && f.NumValues >= WarmMinPart)
                total += f.NumValues;
        return total >= WarmMinTotal;
    }

    static bool Same(FacetField[] a, List<FacetField> b)
    {
        if (a.Length != b.Count) return false;
        for (int i = 0; i < a.Length; i++) if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    /// <summary>Drop every map (full reset).</summary>
    public void Clear() => cache.Clear();

    /// <summary>Drop only maps that reference one of the removed segments (avoids rebuilding big maps on tiny merges).</summary>
    public void Invalidate(IReadOnlyList<FrozenSegment> removed)
    {
        if (cache.IsEmpty || removed.Count == 0) return;
        var dead = new HashSet<FacetField>(ReferenceEqualityComparer.Instance);
        foreach (var s in removed)
            foreach (var f in s.Facets.FieldList)
                dead.Add(f);
        foreach (var (key, gv) in cache)
        {
            foreach (var p in gv.Parts)
            {
                if (dead.Contains(p))
                {
                    cache.TryRemove(key, out _);
                    break;
                }
            }
        }
    }

    /// <summary>Build huge fields' maps (and value rankings) now, so the first searches after a start don't pay for them. Returns the fields mapped.</summary>
    public int Warm(Segment[] segs)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in segs) foreach (var f in s.Facets.FieldList) if (!f.Name.StartsWith('_')) names.Add(f.Name); // hidden ones (_name) are never counted
        int n = 0;
        foreach (var name in names)
            if (ShouldWarm(name, segs) && Get(name, segs) is { } g)
            {
                g.Ranked();
                n++;
            }
        return n;
    }
}
