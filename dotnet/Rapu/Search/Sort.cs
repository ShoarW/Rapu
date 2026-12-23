using System.Runtime.CompilerServices;

namespace Rapu;

/// <summary>sort=field or field:asc / field:desc: results ordered by a number field instead of relevance.</summary>
public sealed record SortSpec(string Field, bool Desc)
{
    /// <summary>Reads "price", "price:asc" or "popularity:desc" (ascending unless ":desc"); null for "" or "relevance".</summary>
    public static SortSpec? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s == "relevance") return null;
        int i = s.LastIndexOf(':');
        string dir = i > 0 ? s[(i + 1)..] : "";
        if (dir is "asc" or "desc") return new SortSpec(s[..i], dir == "desc");
        return new SortSpec(s, false);
    }

    /// <summary>The text form <see cref="Parse"/> reads: "field:asc" or "field:desc".</summary>
    public override string ToString() => $"{Field}:{(Desc ? "desc" : "asc")}";
}

/// <summary>
/// The first `k` docs in sort order, collected while the match set is walked (no scoring). Order, exact
/// across segments: docs with the field first, by its value (several values: the largest when descending,
/// the smallest when ascending, as Elasticsearch does; so it agrees with range filters), then
/// the static boost (search.json "boost", e.g. popularity; higher first), then index order (segment, doc).
/// Docs without the field come last, in boost then index order.
/// </summary>
sealed class SortTop
{
    public readonly SortSpec Spec;
    readonly int k;
    readonly SearchConfig cfg;
    readonly DistinctRun? distinct;
    readonly int distinctMax;
    /// <summary>Per segment: its best k so far (worst on top of the queue).</summary>
    readonly PriorityQueue<Entry, Entry>?[] perSeg;
    readonly DistinctTopK<Entry>?[]? perSegDistinct;

    public readonly record struct Entry(double V, float B, int Si, int Doc, int Chunk);

    public SortTop(SortSpec spec, int k, int segments, SearchConfig cfg, DistinctRun? distinct = null, int distinctMax = 1)
    {
        Spec = spec;
        this.k = Math.Max(1, k);
        this.cfg = cfg;
        this.distinct = distinct;
        this.distinctMax = Math.Max(1, distinctMax);
        perSeg = new PriorityQueue<Entry, Entry>?[segments];
        if (distinct != null) perSegDistinct = new DistinctTopK<Entry>?[segments];
    }

    /// <summary>-1: a before b. NaN (no value) sorts after every value.</summary>
    public int Compare(in Entry a, in Entry b)
    {
        bool an = double.IsNaN(a.V), bn = double.IsNaN(b.V);
        if (an != bn) return an ? 1 : -1;
        if (!an && a.V != b.V) return (a.V < b.V) == Spec.Desc ? 1 : -1;
        if (a.B != b.B) return a.B > b.B ? -1 : 1;
        if (a.Si != b.Si) return a.Si < b.Si ? -1 : 1;
        return a.Doc.CompareTo(b.Doc);
    }

    /// <summary>A collector for one segment (call from one thread per segment).</summary>
    public Seg For(int si, Segment seg)
    {
        var vals = Values(seg, Spec.Field, Spec.Desc);
        var boost = SearchIndex.Boosts(seg, cfg).B;
        if (distinct != null)
        {
            var dq = new DistinctTopK<Entry>(k, distinctMax, (a, b) => Compare(a, b));
            perSegDistinct![si] = dq;
            return new Seg(this, si, vals, boost, null, dq, distinct);
        }
        var worstFirst = Comparer<Entry>.Create((a, b) => Compare(b, a));
        var q = new PriorityQueue<Entry, Entry>(k + 1, worstFirst);
        perSeg[si] = q;
        return new Seg(this, si, vals, boost, q, null, null);
    }

    public sealed class Seg(SortTop top, int si, double[]? vals, float[]? boost, PriorityQueue<Entry, Entry>? q,
        DistinctTopK<Entry>? dq, DistinctRun? distinct)
    {
        /// <summary>Offer a matching doc (chunk: its first matching chunk, or -1 to find later).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Offer(int doc, int chunk)
        {
            var e = new Entry(vals != null && doc < vals.Length ? vals[doc] : double.NaN, boost != null && doc < boost.Length ? boost[doc] : 0, si, doc, chunk);
            if (dq != null)
            {
                if (dq.WouldBeatWorst(in e)) dq.Offer(in e, distinct!.GroupKey(si, doc));
                return;
            }
            if (q!.Count < top.k) q.Enqueue(e, e);
            else if (top.Compare(e, q.Peek()) < 0) q.EnqueueDequeue(e, e);
        }

        /// <summary>Docs kept, for filling in chunks (-1) while the segment's match bitset is still at hand.</summary>
        public IEnumerable<Entry> Kept => dq != null ? dq.ToList() : q!.UnorderedItems.Select(x => x.Element);

        public void SetChunks(Func<Entry, int> chunkOf)
        {
            if (dq != null)
            {
                var items = dq.ToList();
                var fresh = new DistinctTopK<Entry>(top.k, top.distinctMax, (a, b) => top.Compare(a, b));
                foreach (var e in items)
                {
                    var f = e.Chunk >= 0 ? e : e with { Chunk = chunkOf(e) };
                    fresh.Offer(in f, distinct!.GroupKey(si, f.Doc));
                }
                top.perSegDistinct![si] = fresh;
                return;
            }
            var qItems = q!.UnorderedItems.Select(x => x.Element).ToList();
            q.Clear();
            foreach (var e in qItems)
            {
                var f = e.Chunk >= 0 ? e : e with { Chunk = chunkOf(e) };
                q.Enqueue(f, f);
            }
        }
    }

    /// <summary>The first k over all segments, best first.</summary>
    public List<Hit> Hits(Segment[] segs)
    {
        List<Entry> chosen;
        if (distinct != null)
        {
            var merged = new DistinctTopK<Entry>(k, distinctMax, (a, b) => Compare(a, b));
            for (int si = 0; si < perSegDistinct!.Length; si++)
            {
                if (perSegDistinct[si] is not { } dq) continue;
                foreach (var e in dq.ToList())
                    merged.Offer(in e, distinct.GroupKey(e.Si, e.Doc));
            }
            chosen = merged.ToList();
        }
        else
        {
            var all = new List<Entry>();
            foreach (var q in perSeg)
                if (q != null) all.AddRange(q.UnorderedItems.Select(x => x.Element));
            all.Sort((a, b) => Compare(a, b));
            chosen = all.Count > k ? all.GetRange(0, k) : all;
        }
        var hits = new List<Hit>(chosen.Count);
        foreach (var e in chosen)
        {
            var seg = segs[e.Si];
            int chunk = e.Chunk;
            if (chunk < 0) seg.DocChunks(e.Doc, out chunk);
            hits.Add(new Hit
            {
                Seg = seg, Chunk = chunk, Boost = e.B,
                GroupTotal = distinct != null ? distinct.GroupTotalOf(seg, e.Doc) : 0,
            });
        }
        return hits;
    }

    sealed record ValSnap(int Docs, double[]? V);
    sealed class ValBox { public readonly Dictionary<string, ValSnap> ByField = new(StringComparer.Ordinal); }
    /// <summary>Per segment data (shared by every view of a frozen segment): per sort field and direction, each doc's value (NaN: none).</summary>
    static readonly ConditionalWeakTable<object, ValBox> valCache = new();

    static double[]? Values(Segment seg, string field, bool desc)
    {
        // A column of this name stands in for the docs' own values (one value per doc: the same either way round).
        if (seg.ColumnDef(field) is { } col) return seg.ColumnValues(col).V;
        string key = desc ? field + "\0max" : field + "\0min";
        var box = valCache.GetValue(seg is FrozenSegment fs ? fs.Data : seg, _ => new ValBox());
        lock (box)
        {
            if (box.ByField.TryGetValue(key, out var snap) && snap.Docs == seg.NumDocs) return snap.V;
            double[]? v = null;
            if (seg.Facets.Fields.TryGetValue(field, out var f) && f.NumNumberDocs > 0)
            {
                v = new double[seg.NumDocs];
                Array.Fill(v, double.NaN);
                var docs = f.NDocs;
                var start = f.NStart;
                var nums = f.Nums;
                for (int i = 0; i < docs.Length; i++)
                {
                    if (docs[i] >= v.Length) continue;
                    double x = nums[start[i]];
                    for (int j = start[i] + 1; j < start[i + 1]; j++) x = desc ? Math.Max(x, nums[j]) : Math.Min(x, nums[j]);
                    v[docs[i]] = x;
                }
            }
            box.ByField[key] = new ValSnap(seg.NumDocs, v);
            return v;
        }
    }

    /// <summary>Whether any segment has the field as numbers, or a column has its name (else sorting by it means nothing).</summary>
    public static bool IsNumberField(IEnumerable<Segment> segs, string field) =>
        segs.Any(s => s.ColumnDef(field) != null || (s.Facets.Fields.TryGetValue(field, out var f) && f.NumNumberDocs > 0));
}
