using System.Buffers;
using System.Runtime.CompilerServices;

namespace Rapu;

internal sealed record DistinctMap(int[]?[] LocalGroups, int[]?[] GlobalMap, int[] LocalNumValues, int NumGroups);

/// <summary>
/// Query-time hit collapsing by a keyword facet field (<see cref="SearchOptions.DistinctField"/> and
/// <see cref="SearchOptions.DistinctMax"/>).
///
/// Maps each document to an integer group ID via cached per-segment <see cref="FacetIndex"/> lookups
/// (and a per-generation cached cross-segment map when multiple segments hold the field), so hot loops check
/// membership with array reads instead of string allocations.
/// </summary>
internal sealed class DistinctRun : IDisposable
{
    /// <summary>Dense flat array counting threshold (256k groups = 1 MB pooled int[], O(1) with zero hashing).</summary>
    internal const int FlatCountLimit = 262_144;

    public readonly string Field;
    public readonly int MaxPerGroup;
    readonly Segment[] segs;
    readonly int[]?[] localGroups;
    readonly int[]?[] globalMap;
    readonly int[] localNumValues;
    public readonly int NumGroups;

    /// <summary>Per-group exact match count across segments: flat pooled array when NumGroups &lt;= FlatCountLimit, else Dictionary.</summary>
    readonly object countLock = new();
    int[]? flatCounts;
    int[]? flatTouched;
    int flatTouchedN;
    Dictionary<int, int>? dictCounts;
    int distinctGroups;
    int singletons;

    DistinctRun(string field, int maxPerGroup, Segment[] segs, int[]?[] localGroups, int[]?[] globalMap, int[] localNumValues, int numGroups)
    {
        Field = field;
        MaxPerGroup = maxPerGroup;
        this.segs = segs;
        this.localGroups = localGroups;
        this.globalMap = globalMap;
        this.localNumValues = localNumValues;
        NumGroups = numGroups;
    }

    public void Dispose()
    {
        lock (countLock)
        {
            if (flatCounts != null)
            {
                for (int i = 0; i < flatTouchedN; i++) flatCounts[flatTouched![i]] = 0;
                ArrayPool<int>.Shared.Return(flatCounts);
                flatCounts = null;
            }
            if (flatTouched != null)
            {
                ArrayPool<int>.Shared.Return(flatTouched);
                flatTouched = null;
            }
            flatTouchedN = 0;
            distinctGroups = 0;
            singletons = 0;
        }
    }

    void EnsureFlatLocked()
    {
        if (flatCounts != null) return;
        flatCounts = ArrayPool<int>.Shared.Rent(NumGroups);
        flatCounts.AsSpan(0, NumGroups).Clear();
        flatTouched = ArrayPool<int>.Shared.Rent(Math.Min(NumGroups, 1024));
        flatTouchedN = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void AddFlatLocked(int g, int delta)
    {
        if (flatCounts![g] == 0)
        {
            distinctGroups++;
            if (flatTouchedN == flatTouched!.Length)
            {
                var next = ArrayPool<int>.Shared.Rent(Math.Min(NumGroups, flatTouched.Length * 2));
                Array.Copy(flatTouched, next, flatTouchedN);
                ArrayPool<int>.Shared.Return(flatTouched);
                flatTouched = next;
            }
            flatTouched[flatTouchedN++] = g;
        }
        flatCounts[g] += delta;
    }

    sealed record LocalSnap(int Docs, int[]? Groups);
    sealed class LocalBox { public readonly Dictionary<string, LocalSnap> ByField = new(StringComparer.Ordinal); }
    static readonly ConditionalWeakTable<object, LocalBox> localCache = new();

    /// <summary>Per segment: doc ordinal -&gt; local keyword valueId for `field` (-1 when absent), cached on the segment.</summary>
    static int[]? LocalGroups(Segment seg, string field)
    {
        var box = localCache.GetValue(seg is FrozenSegment fs ? fs.Data : seg, _ => new LocalBox());
        lock (box)
        {
            if (box.ByField.TryGetValue(field, out var snap) && snap.Docs == seg.NumDocs) return snap.Groups;
            int[]? g = null;
            if (seg.Facets.Fields.TryGetValue(field, out var f) && f.NumKeywordDocs > 0)
            {
                g = new int[seg.NumDocs];
                Array.Fill(g, -1);
                var docs = f.KDocs;
                var start = f.KStart;
                var vals = f.KVals;
                for (int i = 0; i < docs.Length; i++)
                {
                    int d = docs[i];
                    if ((uint)d < (uint)g.Length && start[i] < start[i + 1])
                        g[d] = vals[start[i]];
                }
            }
            box.ByField[field] = new LocalSnap(seg.NumDocs, g);
            return g;
        }
    }

    /// <summary>Returns null when distinct is disabled or no segment has keyword values for `field`.</summary>
    public static DistinctRun? Create(string? field, int maxPerGroup, Segment[] segs,
        System.Collections.Concurrent.ConcurrentDictionary<string, DistinctMap?>? cache = null)
    {
        if (string.IsNullOrWhiteSpace(field)) return null;
        int max = Math.Clamp(maxPerGroup, 1, 100);
        DistinctMap? map;
        if (cache != null)
            map = cache.GetOrAdd(field, static (f, s) => BuildMap(f, s), segs);
        else
            map = BuildMap(field, segs);
        return map != null ? new DistinctRun(field, max, segs, map.LocalGroups, map.GlobalMap, map.LocalNumValues, map.NumGroups) : null;
    }

    static DistinctMap? BuildMap(string field, Segment[] segs)
    {
        var local = new int[]?[segs.Length];
        var localNv = new int[segs.Length];
        int activeSegs = 0, onlySi = -1;
        for (int si = 0; si < segs.Length; si++)
        {
            local[si] = LocalGroups(segs[si], field);
            if (local[si] != null)
            {
                localNv[si] = segs[si].Facets.Fields[field].NumValues;
                activeSegs++;
                onlySi = si;
            }
        }
        if (activeSegs == 0) return null;

        var gmap = new int[]?[segs.Length];
        int numGroups;
        if (activeSegs == 1)
        {
            numGroups = localNv[onlySi];
        }
        else
        {
            var dict = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int si = 0; si < segs.Length; si++)
            {
                if (local[si] == null) continue;
                var f = segs[si].Facets.Fields[field];
                int nv = f.NumValues;
                var m = new int[nv];
                for (int v = 0; v < nv; v++)
                {
                    string s = f.Value(v);
                    if (!dict.TryGetValue(s, out int gid))
                    {
                        gid = dict.Count;
                        dict[s] = gid;
                    }
                    m[v] = gid;
                }
                gmap[si] = m;
            }
            numGroups = dict.Count;
        }
        return new DistinctMap(local, gmap, localNv, numGroups);
    }

    /// <summary>Global integer group ID for (si, doc), or -1 if the doc lacks the distinct field (singleton).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GroupId(int si, int doc)
    {
        var lg = localGroups[si];
        if (lg == null || (uint)doc >= (uint)lg.Length) return -1;
        int lv = lg[doc];
        if (lv < 0) return -1;
        var gm = globalMap[si];
        return gm != null ? gm[lv] : lv;
    }

    /// <summary>Global integer group ID by segment reference and doc ordinal, or -1 if singleton.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GroupId(Segment seg, int doc)
    {
        for (int si = 0; si < segs.Length; si++)
            if (ReferenceEquals(segs[si], seg)) return GroupId(si, doc);
        return -1;
    }

    /// <summary>Stable unique key for a doc: non-negative global group ID, or a unique negative key for singletons.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GroupKey(int si, int doc)
    {
        int g = GroupId(si, doc);
        return g >= 0 ? g : -(((long)si << 32) | (uint)doc) - 1;
    }

    /// <summary>Per-segment local group ID array (for fast single-segment scans without cross-segment lookup).</summary>
    public int[]? LocalGroupArray(int si) => localGroups[si];

    /// <summary>Number of local distinct values in segment `si` (0 when absent).</summary>
    public int LocalNumValues(int si) => localNumValues[si];

    /// <summary>Returns a lightweight clone sharing cached group maps with empty match counts (for pass 2 retries).</summary>
    public DistinctRun WithFreshCounts() => new(Field, MaxPerGroup, segs, localGroups, globalMap, localNumValues, NumGroups);

    /// <summary>Resets recorded match counts (e.g. before pass 2 typo retry).</summary>
    public void ResetCounts()
    {
        lock (countLock)
        {
            if (flatCounts != null)
            {
                for (int i = 0; i < flatTouchedN; i++) flatCounts[flatTouched![i]] = 0;
                flatTouchedN = 0;
            }
            dictCounts?.Clear();
            distinctGroups = 0;
            singletons = 0;
        }
    }

    /// <summary>Records one full-match doc's group membership (thread-safe).</summary>
    public void RecordMatch(int si, int doc)
    {
        int g = GroupId(si, doc);
        lock (countLock)
        {
            if (g < 0) { singletons++; return; }
            if (NumGroups <= FlatCountLimit)
            {
                EnsureFlatLocked();
                AddFlatLocked(g, 1);
            }
            else
            {
                dictCounts ??= new Dictionary<int, int>();
                if (!dictCounts.TryGetValue(g, out int prev)) distinctGroups++;
                dictCounts[g] = prev + 1;
            }
        }
    }

    /// <summary>Merges a segment-local group count map and singleton count into the global totals (thread-safe).</summary>
    public void MergeSegmentCounts(int si, Dictionary<int, int>? localCounts, int localSingletons)
    {
        lock (countLock)
        {
            singletons += localSingletons;
            if (localCounts == null || localCounts.Count == 0) return;
            var gm = globalMap[si];
            if (NumGroups <= FlatCountLimit)
            {
                EnsureFlatLocked();
                foreach (var (lv, c) in localCounts)
                    AddFlatLocked(gm != null ? gm[lv] : lv, c);
            }
            else
            {
                dictCounts ??= new Dictionary<int, int>(localCounts.Count);
                foreach (var (lv, c) in localCounts)
                {
                    int g = gm != null ? gm[lv] : lv;
                    if (!dictCounts.TryGetValue(g, out int prev)) distinctGroups++;
                    dictCounts[g] = prev + c;
                }
            }
        }
    }

    /// <summary>Merges a flat pooled segment-local count array and touched-list into the global totals (zero hashing).</summary>
    public void MergeSegmentCountsFlat(int si, int[] localCounts, int[] touched, int touchedN, int localSingletons)
    {
        lock (countLock)
        {
            singletons += localSingletons;
            if (touchedN == 0) return;
            var gm = globalMap[si];
            if (NumGroups <= FlatCountLimit)
            {
                EnsureFlatLocked();
                if (gm == null)
                {
                    for (int i = 0; i < touchedN; i++)
                    {
                        int lv = touched[i];
                        AddFlatLocked(lv, localCounts[lv]);
                    }
                }
                else
                {
                    for (int i = 0; i < touchedN; i++)
                    {
                        int lv = touched[i];
                        AddFlatLocked(gm[lv], localCounts[lv]);
                    }
                }
            }
            else
            {
                dictCounts ??= new Dictionary<int, int>(touchedN);
                for (int i = 0; i < touchedN; i++)
                {
                    int lv = touched[i];
                    int g = gm != null ? gm[lv] : lv;
                    if (!dictCounts.TryGetValue(g, out int prev)) distinctGroups++;
                    dictCounts[g] = prev + localCounts[lv];
                }
            }
        }
    }

    /// <summary>Total distinct matching groups (each doc lacking the distinct field counts as 1).</summary>
    public int DistinctTotal
    {
        get
        {
            lock (countLock) return distinctGroups + singletons;
        }
    }

    /// <summary>How many matching docs belonged to this hit's group (0 when none were recorded, 1 for singletons).</summary>
    public int GroupTotalOf(Segment seg, int doc)
    {
        int g = GroupId(seg, doc);
        if (g < 0) return 1;
        int r = RecordedGroupTotal(g);
        return r > 0 ? r : 1;
    }

    int RecordedGroupTotal(int g)
    {
        lock (countLock)
        {
            if (flatCounts != null) return (uint)g < (uint)NumGroups ? flatCounts[g] : 0;
            return dictCounts != null ? dictCounts.GetValueOrDefault(g, 0) : 0;
        }
    }

    /// <summary>
    /// Collapses a ranked hit list in place to at most <paramref name="maxPerGroup"/> hits per distinct group
    /// (preserving order) and populates <see cref="Hit.GroupTotal"/> on each surviving hit.
    /// </summary>
    public void CollapseHits(List<Hit> hits, int limit, int maxPerGroup)
    {
        if (hits.Count == 0) return;
        var keptPerGroup = new Dictionary<int, int>(Math.Min(hits.Count, 64));
        var seenInList = new Dictionary<int, int>(Math.Min(hits.Count, 64));
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            int g = GroupId(h.Seg, (int)h.Seg.ChunkDoc[h.Chunk]);
            if (g >= 0) seenInList[g] = seenInList.GetValueOrDefault(g) + 1;
        }

        int w = 0;
        for (int i = 0; i < hits.Count && w < limit; i++)
        {
            var h = hits[i];
            int d = (int)h.Seg.ChunkDoc[h.Chunk];
            int g = GroupId(h.Seg, d);
            if (g >= 0)
            {
                int n = keptPerGroup.GetValueOrDefault(g);
                if (n >= maxPerGroup) continue;
                keptPerGroup[g] = n + 1;
                int recorded = RecordedGroupTotal(g);
                h.GroupTotal = recorded > 0 ? recorded : seenInList.GetValueOrDefault(g, 1);
            }
            else
            {
                h.GroupTotal = 1;
            }
            hits[w++] = h;
        }
        if (w < hits.Count) hits.RemoveRange(w, hits.Count - w);
    }
}

/// <summary>
/// Exact group-aware Top-K collector: retains at most <c>cap</c> items overall and at most <c>perGroup</c>
/// items per group key, sorted best-first by <c>compare</c> (&lt; 0 means a is better than b).
///
/// Invariant: every rejected item is strictly worse than either <c>perGroup</c> kept items in its own group
/// or <c>cap</c> legal kept items globally. So once <c>Count == cap</c>, any item worse than <c>Worst</c>
/// can be skipped in O(1) without even looking up its group key.
/// </summary>
internal sealed class DistinctTopK<T>
{
    readonly int cap, perGroup;
    readonly Comparison<T> compare;
    readonly List<(T Item, long Key)> items;
    readonly Dictionary<long, int> perKey;

    public DistinctTopK(int cap, int perGroup, Comparison<T> compare)
    {
        this.cap = Math.Max(1, cap);
        this.perGroup = Math.Max(1, perGroup);
        this.compare = compare;
        items = new List<(T, long)>(Math.Min(this.cap + 1, 256));
        perKey = new Dictionary<long, int>(Math.Min(this.cap + 1, 256));
    }

    public int Count => items.Count;
    public bool IsFull => items.Count >= cap;
    public T Worst => items[^1].Item;

    /// <summary>Quick check: false guarantees <see cref="Offer"/> would reject <paramref name="item"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool WouldBeatWorst(in T item) => items.Count < cap || compare(item, items[^1].Item) < 0;

    public void Offer(in T item, long key)
    {
        if (items.Count >= cap && compare(item, items[^1].Item) >= 0) return;
        int cur = perKey.GetValueOrDefault(key);
        if (cur >= perGroup)
        {
            // Find the worst existing item of this group (last occurrence in sorted `items`).
            int worstIdx = -1;
            for (int i = items.Count - 1; i >= 0; i--)
                if (items[i].Key == key) { worstIdx = i; break; }
            if (worstIdx < 0 || compare(item, items[worstIdx].Item) >= 0) return;
            items.RemoveAt(worstIdx);
            Insert(item, key);
            return;
        }
        if (items.Count >= cap)
        {
            long evicted = items[^1].Key;
            items.RemoveAt(items.Count - 1);
            int ec = perKey[evicted] - 1;
            if (ec <= 0) perKey.Remove(evicted);
            else perKey[evicted] = ec;
        }
        Insert(item, key);
        perKey[key] = cur + 1;
    }

    void Insert(in T item, long key)
    {
        // Binary search for insertion point (preserving stability: equal items go after existing ones).
        int lo = 0, hi = items.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (compare(item, items[mid].Item) < 0) hi = mid;
            else lo = mid + 1;
        }
        items.Insert(lo, (item, key));
    }

    public List<T> ToList()
    {
        var r = new List<T>(items.Count);
        for (int i = 0; i < items.Count; i++) r.Add(items[i].Item);
        return r;
    }
}

/// <summary>
/// Specialized zero-delegate Top-K collector for distinct ranking (descending by <c>double rank</c>),
/// using a flat array, binary search, and array copies instead of virtual delegate calls.
/// </summary>
internal struct DistinctRankTopK<T>
{
    readonly int cap, perGroup;
    readonly (T Item, double Rank, long Key)[] items;
    readonly Dictionary<long, int> perKey;
    int count;

    public DistinctRankTopK(int cap, int perGroup)
    {
        this.cap = Math.Max(1, cap);
        this.perGroup = Math.Max(1, perGroup);
        items = new (T, double, long)[this.cap];
        perKey = new Dictionary<long, int>(Math.Min(this.cap + 1, 256));
        count = 0;
    }

    public readonly int Count => count;
    public readonly bool IsFull => count >= cap;
    public readonly double WorstRank => items[count - 1].Rank;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Offer(in T item, double rank, long key)
    {
        if (count >= cap && rank <= items[count - 1].Rank) return;
        int cur = perKey.GetValueOrDefault(key);
        if (cur >= perGroup)
        {
            int worstIdx = -1;
            for (int i = count - 1; i >= 0; i--)
                if (items[i].Key == key) { worstIdx = i; break; }
            if (worstIdx < 0 || rank <= items[worstIdx].Rank) return;
            // Find new position in [0 .. worstIdx]
            int lo = 0, hi = worstIdx;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (rank > items[mid].Rank) hi = mid;
                else lo = mid + 1;
            }
            if (lo < worstIdx)
                Array.Copy(items, lo, items, lo + 1, worstIdx - lo);
            items[lo] = (item, rank, key);
            return;
        }
        if (count >= cap)
        {
            long evicted = items[count - 1].Key;
            count--;
            int ec = perKey[evicted] - 1;
            if (ec <= 0) perKey.Remove(evicted);
            else perKey[evicted] = ec;
        }
        int ins = 0, hi2 = count;
        while (ins < hi2)
        {
            int mid = (ins + hi2) >> 1;
            if (rank > items[mid].Rank) hi2 = mid;
            else ins = mid + 1;
        }
        if (ins < count)
            Array.Copy(items, ins, items, ins + 1, count - ins);
        items[ins] = (item, rank, key);
        count++;
        perKey[key] = cur + 1;
    }

    public readonly ref readonly T At(int i) => ref items[i].Item;
}
