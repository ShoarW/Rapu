using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Rapu;

/// <summary>
/// Where one search spent its time (`profile=1`): consecutive steps on the request thread (they add up to
/// the total) plus work on other threads, listed with "(overlapped)" since it ran alongside them.
/// </summary>
public sealed class SearchProfile
{
    readonly long t0 = Stopwatch.GetTimestamp();
    long last;
    /// <summary>At: ms from the start of the search to the start of the step (for a timeline).</summary>
    public readonly List<(string Step, double Ms, string? Note, double At)> Steps = new();

    /// <summary>Starts the clock. Pass it as <see cref="SearchOptions.Profile"/>, then read <see cref="Steps"/>.</summary>
    public SearchProfile() => last = t0;

    /// <summary>Time since the previous mark, as `step`.</summary>
    public void Mark(string step, string? note = null)
    {
        lock (Steps)
        {
            long now = Stopwatch.GetTimestamp();
            Steps.Add((step, Stopwatch.GetElapsedTime(last, now).TotalMilliseconds, note, Stopwatch.GetElapsedTime(t0, last).TotalMilliseconds));
            last = now;
        }
    }

    /// <summary>Work measured elsewhere (another thread), added as it ends: listed, not part of the sequence.</summary>
    internal void Add(string step, double ms, string? note = null)
    {
        double at = Math.Max(0, Stopwatch.GetElapsedTime(t0).TotalMilliseconds - ms);
        lock (Steps) Steps.Add((step, ms, note, at));
    }

    /// <summary>Milliseconds since the profile was created.</summary>
    public double TotalMs => Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
}

/// <summary>What one search asks for: page size, filters and counts, sorting, preferences, pins and switches.</summary>
public sealed class SearchOptions
{
    /// <summary>Record where the time goes (slower: also builds notes).</summary>
    public SearchProfile? Profile;
    /// <summary>Results to return. Default 10.</summary>
    public int Limit = 10;
    /// <summary>Treat the last word as a prefix (search-as-you-type).</summary>
    public bool Prefix = true;
    /// <summary>Max terms a prefix expands to (default by prefix length: 4/8/16).</summary>
    public int? Expansions;
    /// <summary>Skip the fast path (reference results).</summary>
    public bool Exhaustive;
    /// <summary>Use the engine's result cache. Default true; searches with preferences skip it anyway.</summary>
    public bool Cache = true;
    /// <summary>Typo tolerance (see FuzzyExpand). Off: exact words only.</summary>
    public bool Fuzzy = true;
    /// <summary>Filters and facet counts (null: none).</summary>
    public FacetQuery? Facets;
    /// <summary>Stops the search between steps (segments, passes, counting) by throwing OperationCanceledException.</summary>
    public CancellationToken Cancel;
    /// <summary>Rank at least this many (the phrase window): the page is still Limit, decisions go by Limit.</summary>
    internal int Window;
    /// <summary>Order by a number field instead of relevance (null: relevance). See SortTop.</summary>
    public SortSpec? Sort;
    /// <summary>Request-time preferences (RankLayers.cs): the top PreferWindow results are re-ranked by them. Not used with Sort.</summary>
    public List<Preference>? Prefer;
    /// <summary>How many top results <see cref="Prefer"/> re-ranks. Default 50, at most <see cref="MaxLayerWindow"/>.</summary>
    public int PreferWindow = 50;
    /// <summary>Results placed at fixed positions (Pin), after every other ranking step; with search.json "pins" for this query. Not used with Sort.</summary>
    public List<Pin>? Pins;
    /// <summary>Optional dense query vector for pure vector or hybrid search (null: lexical only). Must match the index's <see cref="SearchIndex.VectorDims"/>.</summary>
    public float[]? Vector;
    /// <summary>Blend weight in [0, 1] when both query text and <see cref="Vector"/> are provided (0 = lexical only, 1 = pure vector, default 0.5 = hybrid RRF).</summary>
    public double HybridWeight = 0.5;
    /// <summary>IVF clusters to probe per large vector segment (0 = auto, &gt; 0 = exact count; ignored when <see cref="Exhaustive"/> is true or segment uses flat vectors).</summary>
    public int VectorProbes;
    /// <summary>Collapse hits sharing the same keyword value of this facet field (e.g. "style_id" or "color_id"); null disables collapsing.</summary>
    public string? DistinctField;
    /// <summary>Maximum hits to keep per distinct group when <see cref="DistinctField"/> is set. Default 1.</summary>
    public int DistinctMax = 1;
    /// <summary>The most top results any rank layer, preferences or pins can re-rank: 500.</summary>
    public const int MaxLayerWindow = 500;
    /// <summary>
    /// A search run for another (categoryMatch): no ranking steps after the engine, only this pass (1: words as
    /// typed, 2: with typo candidates), so its hits rank on the same terms as the outer search's.
    /// </summary>
    internal int ForcePass;
    /// <summary>Prevents recursive multi-word synonym sub-queries.</summary>
    internal bool SkipMultiSyn;
    internal SearchOptions With(int window)
    {
        var c = (SearchOptions)MemberwiseClone();
        c.Window = window;
        return c;
    }
}

/// <summary>One search result: a document, its best chunk, and how it ranked.</summary>
public sealed class Hit
{
    /// <summary>The document's id.</summary>
    public string Id = "";
    /// <summary>The document's title (empty when it has none).</summary>
    public string Title = "";
    /// <summary>The document's meta JSON as written, or null.</summary>
    public string? MetaJson;
    /// <summary>The doc's facets as JSON (built when read).</summary>
    public string? FacetsJson => Seg.DocFacetsJson((int)Seg.ChunkDoc[Chunk]);
    /// <summary>The document's facets as JSON, with only the fields in `only` (null: all of them). Read it inside the search's read lock.</summary>
    public string? FacetsJsonOf(IReadOnlySet<string>? only) => Seg.DocFacetsJson((int)Seg.ChunkDoc[Chunk], only);
    /// <summary>The document's facets to read in code, with only the fields in `only` (null: all of them); empty when it has none. Read it inside the search's read lock.</summary>
    public System.Text.Json.Nodes.JsonObject GetFacets(IReadOnlySet<string>? only = null) =>
        FacetsJsonOf(only) is { } j ? System.Text.Json.Nodes.JsonNode.Parse(j)!.AsObject() : new();
    /// <summary>The document's meta to read in code, or null when it has none.</summary>
    public System.Text.Json.Nodes.JsonNode? GetMeta() => MetaJson is { Length: > 0 } j ? System.Text.Json.Nodes.JsonNode.Parse(j) : null;
    /// <summary>The text score (BM25) of the best chunk, before boosts and bonuses.</summary>
    public float Score;
    /// <summary>Query words matched by the best chunk.</summary>
    public int Matched;
    /// <summary>Words matched without a typo (only tracked when the query had typo candidates).</summary>
    public int Exact;
    /// <summary>Words matched only through a typo candidate.</summary>
    public int Typos;
    internal Segment Seg = null!;
    /// <summary>The best chunk's position in its segment, used to build snippets.</summary>
    public int Chunk;
    /// <summary>The doc's static boost (search.json "boost").</summary>
    public float Boost;
    /// <summary>Added after ranking: title match and phrase bonuses (search.json "titleMatch", "phrase").</summary>
    public double Bonus;
    /// <summary>False when the query has a quoted phrase this result lacks (such results go last).</summary>
    public bool PhraseOk = true;
    /// <summary>Placed at its position by a pin (SearchOptions.Pins, search.json "pins"), not by its rank. Whether to show that is up to the caller.</summary>
    public bool Pinned;
    /// <summary>Cosine similarity from dense vector search (0 when not scored by vector search).</summary>
    public float VectorScore;
    /// <summary>When <see cref="SearchOptions.DistinctField"/> is set, how many matching documents belonged to this hit's group (0 when distinct is off).</summary>
    public int GroupTotal;
    /// <summary>When set (hybrid/vector search), base rank score replacing BM25+Matched; bonuses added after fusion still add on top.</summary>
    internal double? HybridScore;
    internal double HybridBonusBase;
    /// <summary>The chunk's stored text, when already read (phrase scoring).</summary>
    internal StoredChunk? Stored;
    /// <summary>Words matched, then typo-free words (fewer typos first), then BM25 plus boosts. Scores stay far below 1e5.</summary>
    public double Rank => HybridScore is { } hs
        ? hs + (Bonus - HybridBonusBase)
        : Matched * 1e6 + Exact * 1e5 + Score + Boost + Bonus;
}

/// <summary>What a search returns: the hits, the total, corrections, facet counts and timings.</summary>
public sealed class SearchResult
{
    /// <summary>The engine's ThreadsPerSearch when the search ran (0: no limit), for MakeSnippets.</summary>
    internal int ThreadLimit;
    /// <summary>The results for the page, best first.</summary>
    public List<Hit> Hits = new();
    /// <summary>Docs matching every query word.</summary>
    public int Total;
    /// <summary>Words searched for, each with its terms (prefix expansions).</summary>
    public List<string[]> Groups = new();
    /// <summary>The last word, when it was searched as a prefix; otherwise null.</summary>
    public string? Prefix;
    /// <summary>fast, fast-narrowed, full or empty.</summary>
    public string Path = "";
    /// <summary>Milliseconds the search took.</summary>
    public double TookMs;
    /// <summary>Whether the result came from the engine's result cache.</summary>
    public bool Cached;
    /// <summary>Typed word -&gt; correction, for words that matched nothing as typed.</summary>
    public Dictionary<string, string> Corrections = new();
    /// <summary>Time spent finding typo candidates.</summary>
    public double FuzzyMs;
    /// <summary>Facet counts, when requested.</summary>
    public FacetResult? Facets;
    /// <summary>Which pass gave the hits: 1 words as typed, 2 with typo candidates (Exact is tracked).</summary>
    internal int Pass = 1;
    /// <summary>True when pass 2 found an overwhelming 1-edit auto-correction (e.g. "ipone" -&gt; "iphone").</summary>
    internal bool AutoCorrected;
    /// <summary>Cached term -&gt; query group mask for MakeSnippet (built once per SearchResult, reused across hits).</summary>
    internal Dictionary<string, uint>? SnippetTerms;
}

/// <summary>A passage to show under a result (<see cref="SearchIndex.MakeSnippet"/>).</summary>
/// <param name="Parts">The passage in pieces, in order; <c>Match</c> marks the query's words, to highlight.</param>
/// <param name="LocJson">The chunk's location JSON as written, or null.</param>
public sealed record Snippet(List<(string Text, bool Match)> Parts, string? LocJson);

[StructLayout(LayoutKind.Sequential)]
struct Slot
{
    public float Score;
    public uint Mask;
    /// <summary>Prefix groups: current term's score (Ts) and the group's best term so far (Gs).</summary>
    public float Ts;
    public float Gs;
}

/// <summary>
/// Per-query scratch, pooled. All per-chunk state is one 16-byte Slot, so a posting costs one cache
/// miss instead of one per array.
/// </summary>
sealed class Accum
{
    public readonly int Capacity, DfCapacity;
    public readonly Slot[] Slots;
    public readonly int[] Touched;
    public int NTouched;
    public readonly int[] TTouched, GTouched, Cand;
    public readonly uint[] Ids, Tfs;
    /// <summary>Per-chunk candidate marks (all zero between uses).</summary>
    public readonly byte[] Mark;
    public readonly uint[] TmpA = new uint[Postings.Block], TmpB = new uint[Postings.Block];
    /// <summary>SeedFromBestBlocks' per-chunk sums (reused; a Dictionary's Clear zeroed its whole capacity once per term).</summary>
    public readonly ChunkSums SeedSums = new();
    /// <summary>Per doc, nonzero = skip (deletions, plus failed filters): set per segment evaluation.</summary>
    public byte[] Excl = [];
    public bool ExclAny;
    /// <summary>Per doc static boost of the segment being evaluated (null: none), and its maximum.</summary>
    public float[]? Boost;
    public float MaxBoost;
    /// <summary>Max boost per 128-chunk window.</summary>
    public float[]? WinBoost;

    public Accum(int chunks, int maxDf)
    {
        Capacity = chunks;
        DfCapacity = maxDf;
        Slots = new Slot[chunks];
        Touched = new int[chunks];
        TTouched = new int[chunks];
        GTouched = new int[chunks];
        Cand = new int[chunks];
        Ids = new uint[maxDf];
        Tfs = new uint[maxDf];
        Mark = new byte[chunks];
    }
}

/// <summary>
/// Slot.Mask layout. Normally bit g = word g matched (up to 32 words). When typo candidates are in
/// play (up to 16 words) the upper half also records "word g matched without a typo".
/// </summary>
readonly record struct Masks(uint Full, uint Low, uint Exact);

sealed class Entry(string term, byte[] bytes, int f, int nSegs)
{
    public readonly string Term = term;
    public readonly byte[] Bytes = bytes;
    public readonly int F = f;
    public double W;
    public long Df;
    /// <summary>A typo candidate (not the word as typed, nor one of its prefix completions).</summary>
    public bool Fuzzy;
    /// <summary>Per segment: dictionary lookup result (looked up once per query).</summary>
    public readonly TermRef[] Refs = new TermRef[nSegs];
}

sealed class Group
{
    public uint Bit;
    /// <summary>Bit recording a typo-free match of this word (0 when not tracked).</summary>
    public uint ExactBit;
    /// <summary>Ordered by term, then field.</summary>
    public List<Entry> Entries = new();
    public long Df;
    public bool Multi;
}

/// <summary>
/// One consistent view of the index: frozen segments (with this view's deletions) plus a live
/// segment for ops from the WAL. Searches run under a read lock; applying ops takes the write lock.
/// </summary>
public sealed class SearchIndex
{
    const double K1 = Fmt.K1;
    static readonly double[] B = Fmt.B;
    const int MaxGroups = 32;
    /// <summary>Text terms in more than this fraction of chunks never seed candidates in the fast path.</summary>
    const double StopDf = 0.1;
    const int SkipNone = 0, SkipDeleted = 1, SkipNonCand = 2, SkipNonMarked = 3;

    internal readonly List<FrozenSegment> Frozen = new();
    /// <summary>Distinct terms of the frozen segments, for typo tolerance (null: fuzzy off).</summary>
    internal volatile Vocabulary? Vocab;
    /// <summary>Small incremental vocabulary for newly-frozen segments since the last full Vocab build (avoids full rebuild on every Freeze).</summary>
    internal volatile Vocabulary? ExtraVocab;

    volatile SearchConfig config = SearchConfig.Default;

    /// <summary>Ranking settings (search.json); setting them drops cached results.</summary>
    public SearchConfig Config
    {
        get => config;
        internal set
        {
            config = value;
            Changed();
        }
    }

    /// <summary>Install a (re)built vocabulary; cached results from before it may lack typo matches.</summary>
    internal void SetVocab(Vocabulary v)
    {
        Vocab = v;
        ExtraVocab = null;
        Interlocked.Increment(ref gen);
        cache.Clear();
    }

    /// <summary>Install the small incremental vocabulary for newly-frozen segments.</summary>
    internal void SetExtraVocab(Vocabulary? v)
    {
        ExtraVocab = v;
    }
    internal LiveSegment Live = new();
    /// <summary>Columns by name (Columns.cs): numbers per doc kept beside the index. Shared with every segment.</summary>
    internal readonly ColumnHolder Cols = new();
    internal IReadOnlyDictionary<string, Column> Columns => Cols.Map;
    /// <summary>The host's rank layers (RankLayers.cs), in the order they run. Replaced whole on a change.</summary>
    volatile IRankLayer[] layers = [];
    /// <summary>The rank layers added with <see cref="RapuEngine.AddLayer"/>, in the order they run.</summary>
    public IReadOnlyList<IRankLayer> Layers => layers;

    /// <summary>Caller holds the write lock (or owns the index exclusively).</summary>
    internal void SetLayers(IRankLayer[] l)
    {
        layers = l;
        Changed();
    }

    internal SearchIndex() => Live.ColHolder = Cols;

    /// <summary>Replace the set of columns. Caller holds the write lock (or owns the index exclusively).</summary>
    internal void SetColumns(Dictionary<string, Column> map)
    {
        Cols.Map = map;
        Changed();
    }
    /// <summary>Id -&gt; (segment, ordinal) of each live doc; hashed ids, not strings (see IdMap).</summary>
    readonly IdMap docMap = new();
    internal readonly ReaderWriterLockSlim Lock = new(LockRecursionPolicy.NoRecursion);
    long gen;
    /// <summary>Bounded LIFO pool of per-query scratch (most recently used first for cache warmth).</summary>
    readonly List<Accum> pool = new();
    static readonly int MaxAccumPool = int.TryParse(Tuning.Get("DOCSEARCH_ACCUM_POOL"), out int map)
        ? map : Math.Clamp(Environment.ProcessorCount * 3 / 4, 4, 24);
    /// <summary>
    /// Bounds simultaneously active searches so heavy client bursts queue cleanly instead of allocating hundreds of MB of LOH
    /// accumulators. Searches are memory-bound and already parallel inside, so more at once adds no throughput: 7.26M enwiki,
    /// 32 logical cores, UI requests, cache off: at most 24 at once collapsed at 32 clients (7 req/s, +3 GB, Gen2 thrash); at
    /// most 12 held ~90 req/s from 16 to 64 clients with memory flat. DOCSEARCH_MAX_CONCURRENT overrides.
    /// </summary>
    static readonly int MaxConcurrentSearches = int.TryParse(Tuning.Get("DOCSEARCH_MAX_CONCURRENT"), out int mc)
        ? mc : Math.Clamp(Environment.ProcessorCount / 2, 2, 12);
    SemaphoreSlim searchGate = new(MaxConcurrentSearches);
    /// <summary>Engine.Options.MaxConcurrentSearches: replaces the default limit before the first search.</summary>
    internal void LimitSearches(int n) => searchGate = new SemaphoreSlim(n);
    internal SemaphoreSlim SearchGate => searchGate;
    /// <summary>The index whose search gate this thread already holds (Engine.ReadAsync): its searches don't wait for it again.</summary>
    [ThreadStatic] internal static SearchIndex? GateHeld;
    readonly ConcurrentDictionary<string, SearchResult> cache = new();
    readonly ConcurrentDictionary<string, DistinctMap?> distinctCache = new(StringComparer.Ordinal);
    /// <summary>Goes up on every change to what a search would return (docs, settings, vocabulary): a key for caching answers.</summary>
    public long Gen => Volatile.Read(ref gen);

    /// <summary>Whether `field` holds numbers in any segment, so it can be sorted on (SearchOptions.Sort). Caller holds the read lock (Engine.Read).</summary>
    public bool IsNumberField(string field) => SortTop.IsNumberField(Segments, field);

    sealed record NormSnap(long Gen, double N, double[] Avgs, double[][] Norms);
    volatile NormSnap? normSnap;

    NormSnap GetNorms(Segment[] segs, long snapGen)
    {
        if (normSnap is { } snap && snap.Gen == snapGen) return snap;
        double N = 0;
        var sumLen = new double[Fmt.NumFields];
        foreach (var s in segs)
        {
            N += s.NumChunks;
            for (int f = 0; f < Fmt.NumFields; f++) sumLen[f] += s.SumLen[f];
        }
        var norms = new double[Fmt.NumFields][];
        var avgs = new double[Fmt.NumFields];
        for (int f = 0; f < Fmt.NumFields; f++)
        {
            double avg = N > 0 ? sumLen[f] / N : 1;
            if (avg == 0 || double.IsNaN(avg)) avg = 1;
            avgs[f] = avg;
            norms[f] = new double[256];
            for (int code = 0; code < 256; code++) norms[f][code] = K1 * (1 - B[f] + B[f] * Fmt.LenDecode(code) / avg);
        }
        snap = new NormSnap(snapGen, N, avgs, norms);
        if (Volatile.Read(ref gen) == snapGen) normSnap = snap;
        return snap;
    }

    internal IEnumerable<Segment> Segments => Frozen.Cast<Segment>().Append(Live);

    /// <summary>Register a frozen segment in load order: later segments win on duplicate ids.</summary>
    internal void AddFrozen(FrozenSegment seg)
    {
        seg.ColHolder = Cols;
        Frozen.Add(seg);
        docMap.Reserve(seg.NumDocs);
        for (int d = 0; d < seg.NumDocs; d++)
        {
            if (seg.Deleted[d] != 0) continue;
            string id = seg.Data.DocId(d);
            if (docMap.TryGet(id, out var prev)) prev.Seg.MarkDeleted(prev.Ord);
            docMap.Set(id, seg, d);
        }
        Changed();
    }

    /// <summary>Apply a WAL op. Caller holds the write lock (or owns the index exclusively).</summary>
    internal void Add(DocInput doc)
    {
        Delete(doc.Id);
        int ord = Live.Add(doc);
        docMap.Set(doc.Id, Live, ord);
        Changed();
    }

    internal bool Delete(string id)
    {
        if (!docMap.Remove(id, out var loc)) return false;
        loc.Seg.MarkDeleted(loc.Ord);
        if (loc.Seg is FrozenSegment fs) fs.DelDirty = true;
        Changed();
        return true;
    }

    /// <summary>Whether a live (not deleted) document has this id.</summary>
    public bool Contains(string id) => docMap.Contains(id);

    /// <summary>A live doc by id with its facets and every stored chunk in order, or null. Call under the read lock.</summary>
    public (DocEntry Doc, string? FacetsJson, List<StoredChunk> Chunks)? Get(string id)
    {
        if (!docMap.TryGet(id, out var loc)) return null;
        int n = loc.Seg.DocChunks(loc.Ord, out int first);
        var chunks = new List<StoredChunk>(n);
        for (int c = first; c < first + n; c++) chunks.Add(loc.Seg.ReadChunk(c));
        return (loc.Seg.Doc(loc.Ord), loc.Seg.DocFacetsJson(loc.Ord), chunks);
    }

    /// <summary>
    /// The live segment's docs were written as `seg` (live docs in order, deleted ones left out):
    /// it becomes the last frozen segment and a new, empty live segment starts. Caller holds the write lock.
    /// </summary>
    internal void FreezeLive(FrozenSegment seg)
    {
        seg.ColHolder = Cols;
        Frozen.Add(seg);
        docMap.Reserve(seg.NumDocs);
        for (int d = 0; d < seg.NumDocs; d++) docMap.Set(seg.Data.DocId(d), seg, d);
        docMap.Forget(Live);
        Live = new LiveSegment { ColHolder = Cols };
        Changed();
    }

    /// <summary>The live segment had no docs left (all deleted): start a new, empty one. Caller holds the write lock.</summary>
    internal void ResetLive()
    {
        docMap.Forget(Live);
        Live = new LiveSegment { ColHolder = Cols };
        Changed();
    }

    /// <summary>
    /// Replace `sources` by `merged`, which holds their docs as of a snapshot. Docs deleted or
    /// replaced since then (no longer mapped to a source) are deleted in `merged`. Caller holds the
    /// write lock.
    /// </summary>
    internal void ReplaceSegments(IReadOnlyList<FrozenSegment> sources, IReadOnlyList<FrozenSegment> mergedParts)
    {
        var src = sources.ToHashSet();
        int at = Frozen.FindIndex(s => src.Contains(s));
        Frozen.RemoveAll(s => src.Contains(s));
        foreach (var m in mergedParts) m.ColHolder = Cols;
        Frozen.InsertRange(Math.Max(0, at), mergedParts);
        foreach (var merged in mergedParts)
        for (int d = 0; d < merged.NumDocs; d++)
        {
            string id = merged.Data.DocId(d);
            if (docMap.TryGet(id, out var loc) && loc.Seg is FrozenSegment fs && src.Contains(fs)) docMap.Set(id, merged, d);
            else
            {
                merged.MarkDeleted(d);
                merged.DelDirty = true;
            }
        }
        foreach (var s in sources) docMap.Forget(s);
        facetGlobals.Invalidate(sources); // only drop maps referencing merged-away segments
        Changed();
    }

    void Changed()
    {
        Interlocked.Increment(ref gen);
        cache.Clear();
        expandMemo.Clear();
        compoundMemo.Clear();
        inflectMemo.Clear();
        joinMemo.Clear();
        distinctCache.Clear();
    }

    /// <summary>Live documents, chunks (deleted documents' included) and deleted documents not yet merged away.</summary>
    public (int Docs, int Chunks, int Deleted) Stats()
    {
        int docs = 0, chunks = 0, deleted = 0;
        foreach (var s in Segments)
        {
            docs += s.NumDocs;
            chunks += s.NumChunks;
            deleted += s.NumDeleted;
        }
        return (docs - deleted, chunks, deleted);
    }

    /// <summary>The segment files, oldest first, for a stats page. The in-memory segment is <see cref="LiveDocs"/>.</summary>
    public IReadOnlyList<IndexSegment> SegmentStats() => [.. Frozen.Select(s => new IndexSegment(s.Name, s.NumDocs, s.NumChunks))];

    /// <summary>Documents in the in-memory segment, not yet written to a segment file.</summary>
    public int LiveDocs => Live.NumDocs;

    /// <summary>Vector dimensionality of the index (0 when no segment has vectors).</summary>
    public int VectorDims
    {
        get
        {
            foreach (var s in Segments)
                if (s.VectorDims > 0) return s.VectorDims;
            return 0;
        }
    }

    /// <summary>Every facet field in the index, most common first: documents with it, documents with numbers, and its distinct keyword values (the most in any one segment).</summary>
    public IReadOnlyList<IndexField> FieldStats()
    {
        var all = new Dictionary<string, (int Docs, int NumberDocs, int Values)>(StringComparer.Ordinal);
        foreach (var seg in Segments)
            foreach (var f in seg.Facets.FieldList)
            {
                var (d, n, v) = all.GetValueOrDefault(f.Name);
                all[f.Name] = (d + f.Docs, n + f.NumNumberDocs, Math.Max(v, f.NumValues));
            }
        return [.. all.OrderByDescending(x => x.Value.Docs).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new IndexField(x.Key, x.Value.Docs, x.Value.NumberDocs, x.Value.Values))];
    }

    /// <summary>The <see cref="RapuEngine.SetColumn"/> columns by name, with how many document ids each holds.</summary>
    public IReadOnlyDictionary<string, int> ColumnStats() => Cols.Map.ToDictionary(c => c.Key, c => c.Value.Count, StringComparer.Ordinal);

    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Does not take `Lock`: a caller that searches while another thread may write (Engine.Add, Delete, Commit, merges)
    /// holds the read lock around the search and whatever it then reads from the hits (snippets, facets), as the
    /// server does. One-shot tools on an index nobody writes need no lock.
    /// </summary>
    public SearchResult Search(string query, SearchOptions? o = null)
    {
        if (ThreadLimit <= 0) return SearchCore(query, o);
        int prev = Threads.Enter(ThreadLimit);
        try
        {
            var r = SearchCore(query, o);
            r.ThreadLimit = ThreadLimit;
            return r;
        }
        finally
        {
            Threads.Exit(prev);
        }
    }

    SearchResult SearchCore(string query, SearchOptions? o)
    {
        o ??= new SearchOptions();
        // Preferences differ per caller, and vector queries carry large float arrays: skip the in-memory result cache.
        if (!o.Cache || o.Prefer is { Count: > 0 } || o.Vector is { Length: > 0 }) return SearchUncached(query, o);
        long t0 = Stopwatch.GetTimestamp();
        string key = $"{Volatile.Read(ref gen)}\0{o.Limit}\0{o.Prefix}\0{o.Expansions}\0{o.Exhaustive}\0{o.Fuzzy}\0{o.Facets?.Key()}\0{o.Sort}\0{o.DistinctField}\0{(o.DistinctField != null ? o.DistinctMax : 0)}\0{(o.Pins is { Count: > 0 } ps ? string.Join(' ', ps) : "")}\0{query}";
        if (cache.TryGetValue(key, out var hit))
        {
            return new SearchResult
            {
                Hits = hit.Hits, Total = hit.Total, Groups = hit.Groups, Prefix = hit.Prefix, Path = hit.Path,
                Cached = true, TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds, Corrections = hit.Corrections,
                FuzzyMs = hit.FuzzyMs, Facets = hit.Facets,
            };
        }
        var r = SearchUncached(query, o);
        if (cache.Count >= 4096) cache.Clear();
        cache[key] = r;
        return r;
    }

    /// <summary>
    /// Pass 1 searches the words as typed (exact words only). Only when fewer than `limit`
    /// docs match every word does pass 2 add typo candidates, so well-spelled queries pay nothing.
    /// </summary>
    internal static bool Trace = Tuning.Get("DOCSEARCH_TRACE") == "1";

    [ThreadStatic] static CancellationToken cancel;

    /// <summary>
    /// Searches running in this process (all indexes). Splitting one search over several threads (segments in
    /// parallel, facets counted alongside ranking) only pays while cores are idle: under load each split costs
    /// CPU other searches need (Simple Wikipedia, 32 threads: facets inline 5,812 -&gt; 5,990 searches/s, and
    /// 18% less CPU per search at 16 threads). So a search splits only while few others run.
    /// </summary>
    static int searching;
    internal static bool FewSearching(int perCores) => Volatile.Read(ref searching) * perCores <= Environment.ProcessorCount;

    SearchResult SearchUncached(string query, SearchOptions o)
    {
        bool acquired = GateHeld != this;
        if (acquired) searchGate.Wait(o.Cancel);
        var outer = cancel;
        cancel = o.Cancel;
        Interlocked.Increment(ref searching);
        try
        {
            cancel.ThrowIfCancellationRequested();
            return SearchUncachedCore(query, o);
        }
        finally
        {
            Interlocked.Decrement(ref searching);
            cancel = outer;
            if (acquired) searchGate.Release();
        }
    }

    SearchResult SearchUncachedCore(string query, SearchOptions o)
    {
        long t0 = Stopwatch.GetTimestamp();
        var cfg = config;
        long snapGen = Volatile.Read(ref gen);
        var segs = Segments.ToArray();
        // Pin frozen segments for the duration of this search so a concurrent merge cannot unmap them mid-search.
        var pinned = new List<SegmentData>(segs.Length);
        foreach (var s in segs)
            if (s is FrozenSegment fs && fs.Data.TryAddRef()) pinned.Add(fs.Data);
        try
        {
            // Extract standalone negated query terms ("jaguar -car -sedan") before tokenization.
            // Hyphens inside words ("usb-c", "t-shirt"), inside quotes, or before digits ("-10") are left intact.
            string posQuery = ExtractNegatedTerms(query, out var excludedTerms);
            // Data-driven compound splitting ("airfryer" -> "air fryer", "usbc" -> "usb c", "tshirt" -> "t shirt")
            // runs once here so CategoryMatch, PostRank, and SearchPass all see the canonical split words.
            string effectiveQuery = o.Fuzzy && o.ForcePass == 0 && !posQuery.Contains('"')
                ? RewriteCompounds(posQuery, segs, GetNorms(segs, snapGen).N)
                : posQuery;
            FacetQuery? activeFq = o.Facets;
            byte[]?[]? excludedMasks = null;
            if (excludedTerms is { Count: > 0 })
            {
                var baseFilters = activeFq?.Filters ?? [];
                if (baseFilters.Count < FacetQuery.MaxFilterFields)
                {
                    var filters = new List<FacetFilter>(baseFilters.Count + 1);
                    filters.AddRange(baseFilters);
                    var exList = excludedTerms;
                    bool exInflect = o.Fuzzy;
                    // Memoize per-segment excluded mask across primary, CategoryMatch, and MergePhraseSynonyms
                    // (and return rented byte[] buffers in the finally block below).
                    excludedMasks = new byte[]?[segs.Length];
                    var maskDone = new bool[segs.Length];
                    var maskLock = new object();
                    var segArr = segs;
                    filters.Add(new FacetFilter
                    {
                        Field = "\u0001excludeTerm",
                        Negate = true,
                        DocMask = seg =>
                        {
                            int si = Array.IndexOf(segArr, seg);
                            if (si < 0) return ExcludedTermsMask(seg, exList, exInflect, pooled: false);
                            lock (maskLock)
                            {
                                if (!maskDone[si])
                                {
                                    excludedMasks[si] = ExcludedTermsMask(seg, exList, exInflect, pooled: true);
                                    maskDone[si] = true;
                                }
                                return excludedMasks[si];
                            }
                        },
                    });
                    activeFq = new FacetQuery
                    {
                        Filters = filters,
                        Requests = activeFq?.Requests ?? [],
                        Fields = activeFq?.Fields ?? false,
                        Then = activeFq?.Then ?? [],
                    };
                }
            }
            // Sorted results skip the ranking steps after the engine's (title match and phrase reorder).
            var post = o.Sort == null && o.ForcePass == 0 ? new PostRank(effectiveQuery, cfg, o, layers) : null;
            double vecWeight = o.Vector is { Length: > 0 } && o.Sort == null && o.ForcePass == 0
                ? Math.Clamp(o.HybridWeight, 0.0, 1.0)
                : 0.0;
            bool hasVecs = vecWeight > 0 && HasVectors(segs, o.Vector!.Length);
            int hybWindow = hasVecs && vecWeight < 1.0
                ? Math.Clamp(Math.Max(o.Limit * 5, 100), o.Limit, SearchOptions.MaxLayerWindow)
                : 0;
            int targetWindow = Math.Max(post?.Window ?? 0, hybWindow);
            if (targetWindow > o.Limit) o = o.With(targetWindow);
            try
            {
            using var fr = activeFq is { Active: true } fq ? new FacetRun(fq, segs, facetGlobals) : null;
            using var distinct = DistinctRun.Create(o.DistinctField, o.DistinctMax, segs, distinctCache);
            int stagePerGroup = distinct != null
                ? (o.Sort != null ? distinct.MaxPerGroup
                    : (o.Prefer is { Count: > 0 } || layers.Length > 0) ? Math.Max(distinct.MaxPerGroup, 16)
                    : Math.Max(distinct.MaxPerGroup, 3))
                : 1;
            o.Profile?.Mark("set up", fr != null ? $"{segs.Length} segments, facet run" : $"{segs.Length} segments");
            if (hasVecs && (vecWeight >= 1.0 || string.IsNullOrWhiteSpace(effectiveQuery) || Tokenizer.Tokenize(effectiveQuery).Count == 0))
                return VectorOnly(o.Vector!, o, segs, fr, post, t0, distinct, stagePerGroup);
            bool fuzzy = o.Fuzzy && Vocab != null;
            if (o.ForcePass != 0)
            {
                using var df = distinct?.WithFreshCounts();
                var rf = (o.ForcePass == 2 ? SearchPass(effectiveQuery, o, segs, snapGen, fr, true, false, df, stagePerGroup) : null);
                if (rf == null)
                {
                    df?.ResetCounts();
                    rf = SearchPass(effectiveQuery, o, segs, snapGen, fr, false, false, df, stagePerGroup)!;
                }
                rf.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return rf;
            }
            Task<List<(Segment Seg, int Doc, float Score)>>? vecTask = null;
            if (hasVecs)
            {
                var qv = o.Vector!;
                var ct = o.Cancel;
                int vecCap = distinct != null ? hybWindow * stagePerGroup : hybWindow;
                int probes = o.Exhaustive ? -1 : o.VectorProbes;
                if (FewSearching(8) && Threads.Limit(-1) != 1)
                    vecTask = Task.Run(() => VectorSearch(qv, segs, fr, vecCap, 0f, ct, distinct, stagePerGroup, probes), ct);
            }
            try
            {
                using var cats = o.Sort == null ? StartCategories(effectiveQuery, o, segs, cfg, activeFq) : null;
                SearchResult Finish(SearchResult r, DistinctRun? activeDistinct)
                {
                    CategoryMatch.Members? catInside = null;
                    if (o.Sort == null) r = Categories(effectiveQuery, o, r, segs, cfg, cats, out catInside, activeFq, activeDistinct, stagePerGroup);
                    Action<SearchResult>? fuse = null;
                    if (hasVecs)
                    {
                        int vecCap = activeDistinct != null ? hybWindow * stagePerGroup : hybWindow;
                        int probes = o.Exhaustive ? -1 : o.VectorProbes;
                        var vHits = vecTask != null
                            ? vecTask.GetAwaiter().GetResult()
                            : VectorSearch(o.Vector!, segs, fr, vecCap, 0f, o.Cancel, activeDistinct, stagePerGroup, probes);
                        vecTask = null;
                        fuse = res => FuseHybrid(res, vHits, segs, fr, vecWeight, vecCap, o.Profile, activeDistinct);
                    }
                    if (post != null) r = post.Apply(r, o.Limit, segs, fr, t0, o.Profile, catInside, docMap, fuse, activeDistinct);
                    else if (r.Hits.Count > o.Limit) r.Hits.RemoveRange(o.Limit, r.Hits.Count - o.Limit);
                    if (!o.SkipMultiSyn && cfg.PhraseSynonyms.Count > 0 && !effectiveQuery.Contains('"'))
                        MergePhraseSynonyms(r, effectiveQuery, o, cfg, activeFq, activeDistinct, t0);
                    r.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    return r;
                }
                // With fuzzy on, pass 1 skips the expensive full-evaluation fallback: if the fast path
                // can't fill the page, pass 2 (or, without typo candidates, the fallback) runs instead.
                using var d1 = distinct?.WithFreshCounts();
                var r = SearchPass(effectiveQuery, o, segs, snapGen, fr, false, fastOnly: fuzzy, d1, stagePerGroup);
                if (r != null && (!fuzzy || (r.Total >= o.Limit && (r.Total >= FuzzySkipDf || !HasRareWord(r, segs)))))
                    return Finish(r, d1);
                cancel.ThrowIfCancellationRequested();
                long t1 = Stopwatch.GetTimestamp();
                using var d2 = distinct?.WithFreshCounts();
                var typo = SearchPass(effectiveQuery, o, segs, snapGen, fr, true, false, d2, stagePerGroup);
                if (typo != null) typo.Pass = 2;
                // When pass 1 already filled the page (r.Total >= Limit), only adopt pass 2 if it found an
                // overwhelming auto-correction (e.g. "ipone" 24 body typos -> "iphone" 50,000 docs).
                SearchResult r2;
                DistinctRun? chosenDistinct;
                using var d3 = (r == null && typo == null) ? distinct?.WithFreshCounts() : null;
                if (r != null && r.Total >= o.Limit)
                {
                    if (typo is { AutoCorrected: true }) { r2 = typo; chosenDistinct = d2; }
                    else { r2 = r; chosenDistinct = d1; }
                }
                else if (typo != null) { r2 = typo; chosenDistinct = d2; }
                else if (r != null) { r2 = r; chosenDistinct = d1; }
                else
                {
                    chosenDistinct = d3;
                    r2 = SearchPass(effectiveQuery, o, segs, snapGen, fr, false, false, chosenDistinct, stagePerGroup)!;
                }
                if (Trace) Console.WriteLine($"  pass1 {Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds:F3}ms pass2 {Stopwatch.GetElapsedTime(t1).TotalMilliseconds:F3}ms path={r2.Path}");
                r2.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return Finish(r2, chosenDistinct);
            }
            finally
            {
                if (vecTask != null)
                    try { vecTask.Wait(); }
                    catch (AggregateException) { }
            }
            }
            finally
            {
                if (excludedMasks != null)
                {
                    for (int si = 0; si < excludedMasks.Length; si++)
                        if (excludedMasks[si] is { } mb) ArrayPool<byte>.Shared.Return(mb);
                }
            }
        }
        finally
        {
            foreach (var d in pinned) d.Release();
        }
    }

    /// <summary>
    /// search.json "categoryMatch": when the query names categories (CategoryMatch), docs in them gain the weight.
    /// Exact: a doc outside every named category that makes the boosted top n is in the plain top n (only docs
    /// inside gained), and one inside is in the named categories' plain top n (all docs there gained alike). So
    /// the plain results (each checked: inside or not) plus one search filtered to the named categories (same
    /// pass, same window) hold the boosted top n. When every plain result is inside, they all gained alike and
    /// nothing else can pass them: no second search. The filtered search starts alongside the plain one
    /// (StartCategories) when the query as typed names categories; it is only redone when the plain search
    /// needed its typo pass.
    /// </summary>
    SearchResult Categories(string query, SearchOptions o, SearchResult r, Segment[] segs, SearchConfig cfg, CategorySearch? cs, out CategoryMatch.Members? insideOut, FacetQuery? activeFq = null, DistinctRun? distinct = null, int stagePerGroup = 1)
    {
        insideOut = null;
        if (cfg.CategoryFields.Count == 0 || cfg.CategoryWeight == 0 || r.Hits.Count == 0) return r;
        var plan = cs?.Plan;
        if (r.Corrections.Count > 0)
            plan = CategoryMatch.Match(string.Join(' ', Tokenizer.Tokenize(query).Select(w => r.Corrections.GetValueOrDefault(w, w))), segs, cfg);
        if (plan == null) return r;
        int window = Math.Max(o.Limit, o.Window);
        int keepCap = distinct != null ? window * stagePerGroup : window;
        var inside = insideOut = new CategoryMatch.Members(plan);
        var byDoc = new Dictionary<(Segment, int), Hit>();
        int gained = 0, outside = 0;
        // When distinct is active, r.Hits holds up to window*stagePerGroup staged variants; only check whether any
        // hit within the top `window` distinct groups is outside the preferred categories before triggering a sub-search.
        HashSet<int>? seenGroups = distinct != null ? new HashSet<int>(window) : null;
        int seenDistinct = 0;
        foreach (var h in r.Hits)
        {
            int d = (int)h.Seg.ChunkDoc[h.Chunk];
            if (!byDoc.TryAdd((h.Seg, d), h)) continue;
            bool inWindow = true;
            if (distinct != null)
            {
                int g = distinct.GroupId(h.Seg, d);
                if (g < 0 || seenGroups!.Add(g)) seenDistinct++;
                inWindow = seenDistinct <= window;
            }
            if (inside.Has(h.Seg, d))
            {
                h.Bonus += cfg.CategoryWeight;
                gained++;
            }
            else if (inWindow) outside++;
        }
        string how = "every result already in them";
        if (outside > 0)
        {
            SearchResult? c = null;
            if (cs?.Early != null && r.Pass == 1 && ReferenceEquals(plan, cs.Plan))
            {
                c = cs.Early.GetAwaiter().GetResult();
                how = "searched them alongside";
            }
            else if (CategoryOptions(o, plan, r.Pass, o.Cancel, activeFq) is { } oc)
            {
                c = SearchUncachedCore(query, oc);
                how = "searched them";
            }
            foreach (var h in c?.Hits ?? [])
                if (byDoc.TryAdd((h.Seg, (int)h.Seg.ChunkDoc[h.Chunk]), h))
                {
                    h.Bonus += cfg.CategoryWeight;
                    r.Hits.Add(h);
                    gained++;
                }
        }
        if (gained > 0 && outside > 0)
        {
            // Stable: equal ranks keep the engine's order.
            var sorted = r.Hits.OrderByDescending(h => h.Rank).Take(keepCap).ToList();
            r.Hits.Clear();
            r.Hits.AddRange(sorted);
        }
        o.Profile?.Mark("category match", $"{plan.Note}; {how}");
        return r;
    }

    /// <summary>The categories the query names (or non-accessory preference), and their filtered search when started early (see Categories).</summary>
    sealed class CategorySearch : IDisposable
    {
        public required CategoryMatch.Plan Plan;
        public Task<SearchResult>? Early;
        public CancellationTokenSource? Stop;

        /// <summary>Never outlives the search that started it (that one holds the index lock): stopped and waited for.</summary>
        public void Dispose()
        {
            if (Early is { } t)
            {
                if (!t.IsCompleted) Stop!.Cancel();
                try { t.Wait(); }
                catch (AggregateException) { } // cancelled, or failed: unused either way
            }
            Stop?.Dispose();
        }
    }

    /// <summary>When the query has a categoryMatch plan: which, and (cores permitting) its filtered search, started now.</summary>
    CategorySearch? StartCategories(string query, SearchOptions o, Segment[] segs, SearchConfig cfg, FacetQuery? activeFq = null)
    {
        if (cfg.CategoryFields.Count == 0 || cfg.CategoryWeight == 0) return null;
        var plan = CategoryMatch.Match(query, segs, cfg);
        if (plan == null) return null;
        var cs = new CategorySearch { Plan = plan };
        // Only run the filtered search eagerly for positive named categories (which usually need it).
        // Non-accessory preference runs lazily in Categories() only when an accessory appears in the plain hits,
        // avoiding wasted work on empty or already-clean queries.
        if (plan.Named != null && FewSearching(8) && Threads.Limit(-1) != 1) // a search held to one thread runs the category search after
        {
            cs.Stop = CancellationTokenSource.CreateLinkedTokenSource(o.Cancel);
            if (CategoryOptions(o, plan, 1, cs.Stop.Token, activeFq) is { } oc)
                cs.Early = Task.Run(() =>
                {
                    var outer = cancel;
                    cancel = oc.Cancel;
                    Interlocked.Increment(ref searching);
                    try
                    {
                        return SearchUncachedCore(query, oc);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref searching);
                        cancel = outer;
                    }
                });
        }
        return cs;
    }

    /// <summary>The filtered search for categoryMatch: the user's filters stay, the categoryMatch predicate is one more.</summary>
    static SearchOptions? CategoryOptions(SearchOptions o, CategoryMatch.Plan plan, int pass, CancellationToken ct, FacetQuery? activeFq = null)
    {
        var filters = new List<FacetFilter>((activeFq ?? o.Facets)?.Filters ?? []);
        if (filters.Count >= FacetQuery.MaxFilterFields) return null;
        if (plan.Named != null)
            filters.Add(new FacetFilter { Field = "\u0001categoryMatch", AnyOf = plan.Named });
        else
            filters.Add(new FacetFilter
            {
                Field = "\u0001categoryMatch",
                DocMask = seg => CategoryMatch.AccessoryMask(seg, plan.Fields, plan.Separator),
                Negate = true,
            });
        var oc = o.With(o.Window);
        oc.ForcePass = pass;
        oc.Profile = null;
        oc.Cancel = ct;
        oc.Facets = new FacetQuery { Filters = filters };
        return oc;
    }

    /// <summary>
    /// Evaluates alternate queries produced by multi-word RHS synonym rules (e.g. "gelato" =&gt; "ice cream",
    /// "nyc" =&gt; "new york") and merges their hits into the primary result at <see cref="SearchConfig.SynonymWeight"/>.
    /// </summary>
    void MergePhraseSynonyms(SearchResult primary, string effectiveQuery, SearchOptions o, SearchConfig cfg,
        FacetQuery? activeFq, DistinctRun? distinct, long t0)
    {
        var toks = Tokenizer.Tokenize(effectiveQuery);
        if (toks.Count == 0) return;
        var map = cfg.PhraseSynonyms;
        int maxLen = Math.Min(cfg.MaxMultiSynWords, toks.Count);
        var alts = new List<string>();
        var seenQ = new HashSet<string>(StringComparer.Ordinal) { string.Join(' ', toks) };
        for (int i = 0; i < toks.Count && alts.Count < 4; i++)
        {
            for (int len = Math.Min(maxLen, toks.Count - i); len >= 1 && alts.Count < 4; len--)
            {
                string key = len == 1 ? toks[i] : string.Join(' ', toks.GetRange(i, len));
                if (!map.TryGetValue(key, out var targets)) continue;
                foreach (var target in targets)
                {
                    if (alts.Count >= 4) break;
                    var parts = new List<string>(toks.Count - len + target.Length);
                    for (int k = 0; k < i; k++) parts.Add(toks[k]);
                    parts.AddRange(target);
                    for (int k = i + len; k < toks.Count; k++) parts.Add(toks[k]);
                    string qText = string.Join(' ', parts);
                    if (seenQ.Add(qText)) alts.Add(qText);
                }
            }
        }
        if (alts.Count == 0) return;

        var byDoc = new Dictionary<(Segment, int), Hit>(primary.Hits.Count + 16);
        foreach (var h in primary.Hits)
            byDoc[(h.Seg, (int)h.Seg.ChunkDoc[h.Chunk])] = h;

        int primaryGroups = Math.Max(1, primary.Groups.Count);
        double sw = Math.Clamp(cfg.SynonymWeight, 0.05, 1.0);
        int extraFull = 0;
        var extraDocs = new HashSet<(Segment, int)>();
        foreach (var h in primary.Hits)
            if (h.Matched >= primaryGroups) extraDocs.Add((h.Seg, (int)h.Seg.ChunkDoc[h.Chunk]));

        foreach (var altQ in alts)
        {
            var altOpts = o.With(o.Window);
            altOpts.SkipMultiSyn = true;
            altOpts.Facets = activeFq != null
                ? new FacetQuery { Filters = activeFq.Filters }
                : null;
            altOpts.Profile = null;
            var ar = SearchUncachedCore(altQ, altOpts);
            int altGroups = Math.Max(1, ar.Groups.Count);
            foreach (var h in ar.Hits)
            {
                int d = (int)h.Seg.ChunkDoc[h.Chunk];
                // Normalize full-match tier to primary query's group count and apply SynonymWeight to BM25 score.
                if (h.Matched >= altGroups)
                {
                    h.Matched = primaryGroups;
                    if (primary.Pass == 2) h.Exact = primaryGroups;
                    if (extraDocs.Add((h.Seg, d))) extraFull++;
                }
                else
                {
                    h.Matched = Math.Min(h.Matched, primaryGroups - 1);
                }
                h.Score *= (float)sw;
                if (byDoc.TryGetValue((h.Seg, d), out var cur))
                {
                    if (h.Rank > cur.Rank) byDoc[(h.Seg, d)] = h;
                }
                else
                {
                    byDoc[(h.Seg, d)] = h;
                }
            }
        }

        if (byDoc.Count == primary.Hits.Count) return;
        var merged = byDoc.Values.OrderByDescending(h => h.PhraseOk).ThenByDescending(h => h.Rank).ToList();
        if (distinct != null) distinct.CollapseHits(merged, o.Limit, distinct.MaxPerGroup);
        else if (merged.Count > o.Limit) merged.RemoveRange(o.Limit, merged.Count - o.Limit);
        primary.Hits.Clear();
        primary.Hits.AddRange(merged);
        primary.Total = Math.Max(primary.Total + extraFull, merged.Count(h => h.Matched >= primaryGroups));
        o.Profile?.Mark("multi-word synonyms", $"{alts.Count} alt query(ies)");
    }

    /// <summary>
    /// Extracts standalone <c>-word</c> exclusions outside quotes (preceded by start-of-string or whitespace and
    /// followed by a letter, so <c>usb-c</c>, <c>t-shirt</c>, and <c>-10</c> stay untouched).
    /// </summary>
    static string ExtractNegatedTerms(string query, out List<string>? excluded)
    {
        excluded = null;
        if (!query.Contains('-')) return query;
        var sb = new StringBuilder(query.Length);
        bool inQuotes = false;
        int i = 0, n = query.Length;
        while (i < n)
        {
            char c = query[i];
            if (c is '"' or '“' or '”')
            {
                inQuotes = !inQuotes;
                sb.Append(c);
                i++;
                continue;
            }
            if (!inQuotes && c == '-' && (i == 0 || char.IsWhiteSpace(query[i - 1])) && i + 1 < n && char.IsLetter(query[i + 1]))
            {
                int j = i + 1;
                while (j < n && !char.IsWhiteSpace(query[j]) && query[j] is not ('"' or '“' or '”')) j++;
                var toks = Tokenizer.Tokenize(query[(i + 1)..j]);
                if (toks.Count > 0)
                {
                    excluded ??= new List<string>(2);
                    foreach (var t in toks)
                        if (!excluded.Contains(t)) excluded.Add(t);
                    i = j;
                    continue;
                }
            }
            sb.Append(c);
            i++;
        }
        return excluded != null ? sb.ToString() : query;
    }

    /// <summary>Builds a per-doc byte mask (1 = doc contains any excluded term in title or text) for one segment.</summary>
    static byte[]? ExcludedTermsMask(Segment seg, List<string> terms, bool inflect, bool pooled)
    {
        if (seg.NumDocs == 0 || seg.NumChunks == 0) return null;
        var all = new HashSet<string>(terms, StringComparer.Ordinal);
        if (inflect)
        {
            var tmp = new List<string>(4);
            foreach (var t in terms)
            {
                tmp.Clear();
                Morphology.Inflections(t, tmp);
                foreach (var v in tmp) all.Add(v);
            }
        }
        int words = (seg.NumChunks + 63) >> 6;
        ulong[]? bits = null;
        try
        {
            foreach (var t in all)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(t);
                seg.LookupBoth(t, bytes, out var r0, out var r1);
                for (int f = 0; f < 2; f++)
                {
                    var r = f == 0 ? r0 : r1;
                    if (r.Df == 0) continue;
                    if (bits == null)
                    {
                        bits = ArrayPool<ulong>.Shared.Rent(words);
                        bits.AsSpan(0, words).Clear();
                    }
                    if (seg is FrozenSegment fs && fs.Data.Dense(r.Post) is { } dl)
                    {
                        var src = dl.Bits;
                        int len = Math.Min(words, src.Length);
                        for (int w = 0; w < len; w++) bits[w] |= src[w];
                    }
                    else
                    {
                        // Membership-only decode: skips TFs and allocates zero ids/tfs arrays.
                        seg.OrIdsInto(r, bits);
                    }
                }
            }
            if (bits == null) return null;
            byte[] mask = pooled ? ArrayPool<byte>.Shared.Rent(seg.NumDocs) : new byte[seg.NumDocs];
            mask.AsSpan(0, seg.NumDocs).Clear();
            var chunkDoc = seg.ChunkDoc;
            int nChunks = chunkDoc.Length;
            for (int w = 0; w < words; w++)
            {
                ulong x = bits[w];
                while (x != 0)
                {
                    int c = (w << 6) + BitOperations.TrailingZeroCount(x);
                    x &= x - 1;
                    if ((uint)c < (uint)nChunks) mask[chunkDoc[c]] = 1;
                }
            }
            return mask;
        }
        finally
        {
            if (bits != null) ArrayPool<ulong>.Shared.Return(bits);
        }
    }

    /// <summary>
    /// One evaluation; with `fuzzy`, returns null when no word has typo candidates. With `fastOnly`,
    /// returns null instead of falling back to full evaluation after the fast path came up short.
    /// </summary>
    SearchResult? SearchPass(string query, SearchOptions o, Segment[] segs, long snapGen, FacetRun? fr, bool fuzzy, bool fastOnly,
        DistinctRun? distinct = null, int stagePerGroup = 1)
    {
        long t0 = Stopwatch.GetTimestamp();
        int limit = Math.Max(o.Limit, o.Window);
        int stageCap = distinct != null ? limit * stagePerGroup : limit;
        var res = new SearchResult();
        var prof = o.Profile;
        string P = fuzzy ? "typo pass: " : "";

        // 1. Query words -> term groups. The last word may expand as a prefix.
        var words = new List<string>();
        HashSet<string>? seen = null;
        foreach (var w in Tokenizer.Tokenize(query))
        {
            if (words.Count < 8)
            {
                if (!words.Contains(w)) words.Add(w);
            }
            else
            {
                seen ??= new HashSet<string>(words, StringComparer.Ordinal);
                if (seen.Add(w) && words.Count < MaxGroups) words.Add(w);
            }
        }
        if (words.Count == 0 && o.Facets is { Active: true } && fr != null)
            return fuzzy ? null : Browse(segs, fr, limit, res, t0, o.Sort != null ? new SortTop(o.Sort, limit, segs.Length, config, distinct, distinct?.MaxPerGroup ?? 1) : null, distinct);
        bool usePrefix = o.Prefix && words.Count > 0 && Tokenizer.EndsWithWordChar(query);
        var termGroups = new List<string[]>(words.Count);
        for (int i = 0; i < words.Count; i++) termGroups.Add([words[i]]);
        string? prefix = null;
        if (usePrefix)
        {
            prefix = words[^1];
            termGroups[^1] = ExpandPrefix(prefix, o.Expansions ?? (prefix.Length <= 1 ? 4 : prefix.Length == 2 ? 8 : 16), segs);
        }
        prof?.Mark(P + "words + prefix expansion", prof != null ? string.Join(" ", termGroups.Select(g => g.Length == 1 ? g[0] : $"{g[0]}(+{g.Length - 1})")) : null);
        // Typo tolerance: words that are rare or missing as typed gain much more common neighbours.
        Dictionary<string, double>? mult = null;
        HashSet<string>? autoCorrect = null;
        if (fuzzy)
        {
            if (words.Count > 16) return null;
            mult = new Dictionary<string, double>();
            autoCorrect = new HashSet<string>(StringComparer.Ordinal);
            var confident = new HashSet<string>();
            long f0 = Stopwatch.GetTimestamp();
            for (int g = 0; g < termGroups.Count; g++)
            {
                bool isPrefix = prefix != null && g == termGroups.Count - 1;
                var extra = FuzzyExpand(words[g], isPrefix, termGroups[g], segs, mult, confident, autoCorrect, out string? correction);
                if (extra.Count == 0) continue;
                termGroups[g] = [.. termGroups[g], .. extra];
                if (correction != null) res.Corrections[words[g]] = correction;
            }
            if (mult.Count == 0) return null;
            res.AutoCorrected = autoCorrect.Count > 0;
            res.FuzzyMs = Stopwatch.GetElapsedTime(f0).TotalMilliseconds;
            prof?.Mark(P + "typo candidates", $"{mult.Count} candidates");
        }
        // Global BM25 stats (cached per index generation).
        var ns = GetNorms(segs, snapGen);
        double N = ns.N;
        var norms = ns.Norms;
        var avgs = ns.Avgs;

        // Query-time singular/plural inflections and adjacent compound joining ("running shoes" <-> "running shoe",
        // "batteries" <-> "battery", "air fryer" -> also matches "airfryer", "non stick" -> "nonstick").
        // Only active when Fuzzy is enabled (Fuzzy = false stays strict literal-word matching).
        HashSet<string>?[]? variantTerms = null;
        if (o.Fuzzy && words.Count > 0)
        {
            void MarkVariant(int g, string term)
            {
                variantTerms ??= new HashSet<string>?[termGroups.Count];
                (variantTerms[g] ??= new HashSet<string>(StringComparer.Ordinal)).Add(term);
            }
            // 1a. Inflections (singular <-> plural) for every word in the query (memoized per generation).
            for (int g = 0; g < words.Count; g++)
            {
                var found = InflectionsInIndex(words[g], segs);
                if (found.Length == 0) continue;
                List<string>? toAdd = null;
                foreach (var v in found)
                {
                    bool already = false;
                    var cur = termGroups[g];
                    for (int k = 0; k < cur.Length; k++) if (cur[k] == v) { already = true; break; }
                    if (already)
                    {
                        // Upgrade a prefix-expanded plural ("shoe" -> "shoes") from 0.7 to 0.95.
                        MarkVariant(g, v);
                        continue;
                    }
                    (toAdd ??= new List<string>(2)).Add(v);
                    MarkVariant(g, v);
                }
                if (toAdd != null) termGroups[g] = [.. termGroups[g], .. toAdd];
            }
            // 1b. Adjacent compound joining ("air fryer" -> also matches "airfryer" in both groups, memoized).
            for (int g = 0; g + 1 < words.Count; g++)
            {
                var joined = JoinedInIndex(words[g], words[g + 1], segs, N);
                if (joined.Length == 0) continue;
                foreach (var cand in joined)
                    for (int side = g; side <= g + 1; side++)
                    {
                        bool already = false;
                        var cur = termGroups[side];
                        for (int k = 0; k < cur.Length; k++) if (cur[k] == cand) { already = true; break; }
                        if (!already) termGroups[side] = [.. cur, cand];
                        MarkVariant(side, cand);
                    }
            }
        }
        // Synonyms (search.json): single-word and multi-word -> single-word rules expand inline at SynonymWeight.
        var cfg = config;
        HashSet<string>?[]? synTerms = null;
        void AddSynTerm(int g, string cand)
        {
            var cur = termGroups[g];
            for (int k = 0; k < cur.Length; k++) if (cur[k] == cand) return;
            termGroups[g] = [.. cur, cand];
            synTerms ??= new HashSet<string>?[termGroups.Count];
            (synTerms[g] ??= new HashSet<string>(StringComparer.Ordinal)).Add(cand);
        }
        var synMap = cfg.SynonymMap;
        if (synMap.Count > 0)
            for (int g = 0; g < termGroups.Count; g++)
                if (synMap.TryGetValue(words[g], out var syns))
                    foreach (var s in syns) AddSynTerm(g, s);
        var multiSingle = cfg.MultiToSingleSynonyms;
        if (multiSingle.Count > 0 && words.Count >= 2)
        {
            int maxLen = Math.Min(cfg.MaxMultiSynWords, words.Count);
            for (int g = 0; g < words.Count; g++)
                for (int len = 2; len <= maxLen && g + len <= words.Count; len++)
                {
                    string key = string.Join(' ', words.GetRange(g, len));
                    if (!multiSingle.TryGetValue(key, out var syns)) continue;
                    foreach (var s in syns)
                        for (int side = g; side < g + len; side++)
                            AddSynTerm(side, s);
                }
        }
        res.Groups = termGroups;
        res.Prefix = prefix;

        bool hasFuzzy = mult is { Count: > 0 } && (autoCorrect == null || mult.Count > autoCorrect.Count);
        bool dual = hasFuzzy;
        // 3. Per (group, term, field): weight = boost * idf; dictionary lookups happen once here (both fields per lookup).
        var groups = new List<Group>(termGroups.Count);
        var refs0 = new TermRef[segs.Length];
        var refs1 = new TermRef[segs.Length];
        for (int g = 0; g < termGroups.Count; g++)
        {
            var terms = termGroups[g];
            var grp = new Group { Bit = 1u << g, ExactBit = dual ? 1u << (g + 16) : 0, Multi = terms.Length > 1 };
            double fieldDf0 = 0, fieldDf1 = 0, fuzzyDf0 = 0, fuzzyDf1 = 0;
            int nExact = !dual ? terms.Length : terms.Count(t => !mult!.ContainsKey(t) || autoCorrect!.Contains(t));
            foreach (var term in terms)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(term);
                long df0 = 0, df1 = 0;
                for (int si = 0; si < segs.Length; si++)
                {
                    segs[si].LookupBoth(term, bytes, out refs0[si], out refs1[si]);
                    df0 += refs0[si].Df;
                    df1 += refs1[si].Df;
                }
                bool isFuzzy = dual && mult!.ContainsKey(term) && !autoCorrect!.Contains(term);
                if (df0 > 0)
                {
                    var e = new Entry(term, bytes, 0, segs.Length) { Df = df0, Fuzzy = isFuzzy };
                    Array.Copy(refs0, e.Refs, segs.Length);
                    if (isFuzzy) fuzzyDf0 += df0; else fieldDf0 += df0;
                    grp.Entries.Add(e);
                }
                if (df1 > 0)
                {
                    var e = new Entry(term, bytes, 1, segs.Length) { Df = df1, Fuzzy = isFuzzy };
                    Array.Copy(refs1, e.Refs, segs.Length);
                    if (isFuzzy) fuzzyDf1 += df1; else fieldDf1 += df1;
                    grp.Entries.Add(e);
                }
            }
            var synSet = synTerms?[g];
            var varSet = variantTerms?[g];
            foreach (var e in grp.Entries)
            {
                // terms[0] is the word as typed; inflections/compounds weigh 0.95, synonyms SynonymWeight, prefix 0.7, typos less.
                bool exact = e.Term == terms[0];
                double idf;
                if (!e.Fuzzy && nExact == 1) idf = Math.Log(1 + (N - e.Df + 0.5) / (e.Df + 0.5));
                else
                {
                    double fdf = e.Fuzzy ? (e.F == 0 ? fuzzyDf0 : fuzzyDf1) : (e.F == 0 ? fieldDf0 : fieldDf1);
                    double df = Math.Min(fdf, N);
                    idf = Math.Log(1 + (N - df + 0.5) / (df + 0.5));
                }
                double m = mult != null && mult.TryGetValue(e.Term, out double fm) ? fm
                    : exact ? 1
                    : varSet?.Contains(e.Term) == true ? 0.95
                    : synSet?.Contains(e.Term) == true ? cfg.SynonymWeight
                    : 0.7;
                e.W = cfg.FieldWeight(e.F) * idf * m;
            }
            grp.Df = (long)(fieldDf0 + fieldDf1 + fuzzyDf0 + fuzzyDf1);
            groups.Add(grp);
        }
        prof?.Mark(P + "dictionary lookups", prof != null ? $"{groups.Sum(g => g.Entries.Count)} lists, {groups.Sum(g => g.Df):N0} postings" : null);
        if (o.Sort != null) return Sorted(o.Sort);
        uint fullMask = groups.Count >= 32 ? 0xffffffffu : (1u << groups.Count) - 1;
        var mk = dual ? new Masks(fullMask, 0xffffu, 0xffff0000u) : new Masks(fullMask, 0xffffffffu, 0);

        // Facets need only the words, not the ranking: count them on another thread meanwhile. Their
        // match set also gives the exact total, which ranking would otherwise count separately.
        Task<(int Total, FacetResult Facets)>? facetTask = null;
        if (distinct == null && fr?.Counting == true && OverlapFacets && FewSearching(4) && Threads.Limit(-1) != 1 && !o.Exhaustive && groups.All(g => g.Entries.Count > 0))
        {
            var ct = cancel;
            facetTask = Task.Run(() =>
            {
                cancel = ct;
                try
                {
                    long ft = Stopwatch.GetTimestamp();
                    var c = new SegCounts?[segs.Length];
                    int t = MatchSet(segs, fr, groups, c);
                    long fm = Stopwatch.GetTimestamp();
                    var fres = fr.Finish(c);
                    prof?.Add(P + "facet counts: match + count (overlapped)", Stopwatch.GetElapsedTime(ft, fm).TotalMilliseconds, $"{t:N0} docs");
                    prof?.Add(P + "facet counts: merge segments (overlapped)", Stopwatch.GetElapsedTime(fm).TotalMilliseconds);
                    return (t, fres);
                }
                finally
                {
                    cancel = default;
                }
            });
        }
        int CountAll() => facetTask != null ? facetTask.GetAwaiter().GetResult().Total : MatchSet(segs, fr, groups, null, null, distinct);

        SearchResult Done(List<Hit> hits, int total, string path)
        {
            prof?.Mark(P + $"rank ({path})", $"{hits.Count} hits");
            Materialize(hits);
            prof?.Mark(P + "read titles");
            if (fr?.Counting == true)
            {
                cancel.ThrowIfCancellationRequested();
                long tm = Stopwatch.GetTimestamp();
                bool overlapped = facetTask != null;
                if (distinct != null)
                {
                    var dDocs = new int[]?[segs.Length];
                    var dN = new int[segs.Length];
                    try
                    {
                        total = MatchSet(segs, fr, groups, null, null, distinct, dDocs, dN);
                        res.Facets = fr.CountDistinct(distinct, dDocs, dN);
                        FollowRules(res, fr.Q, segs, fr.Globals, fr2 => fr2.CountDistinct(distinct, dDocs, dN));
                    }
                    finally
                    {
                        for (int si = 0; si < segs.Length; si++)
                            if (dDocs[si] != null) Pool<int>.Shared.Return(dDocs[si]!);
                    }
                    prof?.Mark(P + "distinct facet counts");
                }
                else
                {
                    if (facetTask != null)
                    {
                        (total, res.Facets) = facetTask.GetAwaiter().GetResult();
                        facetTask = null;
                    }
                    else
                    {
                        var counts = new SegCounts?[segs.Length];
                        total = MatchSet(segs, fr, groups, counts);
                        res.Facets = fr.Finish(counts);
                    }
                    prof?.Mark(P + (overlapped ? "wait for facet counts" : "facet counts"));
                    long tf = Stopwatch.GetTimestamp();
                    FollowRules(res, fr.Q, segs, fr.Globals, fr2 =>
                    {
                        var c = new SegCounts?[segs.Length];
                        // Same filters, so the same docs count: reuse the first count's doc lists.
                        if (fr.KeptAll)
                            Parallel.For(0, segs.Length, new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(FewSearching(8) ? -1 : 1) }, si =>
                            {
                                if (fr.Kept(si) is { } k) c[si] = fr2.CountSegment(si, k.Docs, k.N);
                            });
                        else MatchSet(segs, fr2, groups, c);
                        return fr2.Finish(c);
                    });
                    prof?.Mark(P + "type-specific facets (then rules)", fr.Q.Then.Count > 0 ? $"{fr.Q.Then.Count} rules" : null);
                    if (Trace)
                        Console.WriteLine($"  facets: before {Stopwatch.GetElapsedTime(t0, tm).TotalMilliseconds:F3}ms match+count {Stopwatch.GetElapsedTime(tm, tf).TotalMilliseconds:F3}ms finish {Stopwatch.GetElapsedTime(tf).TotalMilliseconds:F3}ms terms {groups.Sum(g => g.Entries.Count)}");
                }
            }
            res.Hits = hits;
            res.Total = total;
            res.Path = path;
            res.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return res;
        }

        // Sorted: one walk over the docs matching every word (no scoring) gives the total, the facet
        // counts and the first `limit` in sort order.
        SearchResult? Sorted(SortSpec sort)
        {
            if (groups.Any(g => g.Entries.Count == 0) && fastOnly) return null; // let the typo pass try
            var top = new SortTop(sort, limit, segs.Length, cfg, distinct, distinct?.MaxPerGroup ?? 1);
            int total;
            if (distinct != null)
            {
                var dDocs = fr?.Counting == true ? new int[]?[segs.Length] : null;
                var dN = fr?.Counting == true ? new int[segs.Length] : null;
                try
                {
                    total = MatchSet(segs, fr, groups, null, top, distinct, dDocs, dN);
                    var hits = top.Hits(segs);
                    prof?.Mark(P + $"match + sort by {sort}", $"{total:N0} groups{(dDocs != null ? ", facet counts" : "")}");
                    Materialize(hits);
                    prof?.Mark(P + "read titles");
                    if (dDocs != null)
                    {
                        res.Facets = fr!.CountDistinct(distinct, dDocs, dN!);
                        FollowRules(res, fr.Q, segs, fr.Globals, fr2 => fr2.CountDistinct(distinct, dDocs, dN!));
                        prof?.Mark(P + "distinct facet counts");
                    }
                    res.Hits = hits;
                    res.Total = total;
                    res.Path = "sorted";
                    res.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    return res;
                }
                finally
                {
                    if (dDocs != null)
                        for (int si = 0; si < segs.Length; si++)
                            if (dDocs[si] != null) Pool<int>.Shared.Return(dDocs[si]!);
                }
            }
            var counts = fr?.Counting == true ? new SegCounts?[segs.Length] : null;
            total = MatchSet(segs, fr, groups, counts, top);
            var sHits = top.Hits(segs);
            prof?.Mark(P + $"match + sort by {sort}", $"{total:N0} docs{(counts != null ? ", facet counts" : "")}");
            Materialize(sHits);
            prof?.Mark(P + "read titles");
            if (counts != null)
            {
                res.Facets = fr!.Finish(counts);
                FollowRules(res, fr.Q, segs, fr.Globals, fr2 =>
                {
                    var c = new SegCounts?[segs.Length];
                    if (fr.KeptAll)
                        Parallel.For(0, segs.Length, new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(FewSearching(8) ? -1 : 1) }, si =>
                        {
                            if (fr.Kept(si) is { } k) c[si] = fr2.CountSegment(si, k.Docs, k.N);
                        });
                    else MatchSet(segs, fr2, groups, c);
                    return fr2.Finish(c);
                });
                prof?.Mark(P + "facet counts: merge, then rules");
            }
            res.Hits = sHits;
            res.Total = total;
            res.Path = "sorted";
            res.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return res;
        }

        // Postings this query will touch: decides whether segments are worth evaluating in parallel.
        long work = groups.Sum(g => g.Df);
        bool parallel = ParallelDegree > 1 && segs.Length > 1 && work >= ParallelMinPostings && FewSearching(8);
        // Docs matching every word, when already known exactly (lets the fallback prune: see below).
        long knownTotal = -1;
        bool totalLater = fr?.Counting == true;
        try
        {
            if (o.Exhaustive) { }
            else if (groups.Count == 0 || groups.Any(g => g.Entries.Count == 0)) // no words at all: nothing matches
            {
                if (groups.All(g => g.Entries.Count == 0)) return Done(new List<Hit>(), 0, "empty");
                if (fastOnly) return null; // a word matches nothing: no full matches; let pass 2 try
                knownTotal = 0;
            }
            else
            {
                // 4a. Fast path: the rarest word seeds candidates; other words only filter and score.
                var order = groups.OrderBy(g => g.Df).ToList(); // stable
                var seed = order[0];
                long groupTextDf = seed.Entries.Where(e => e.F == Fmt.FText).Sum(e => e.Df);
                bool commonGroup = seed.Multi && groupTextDf > StopDf * N;
                var seedEntries = seed.Entries.Where(e => !(e.F == Fmt.FText && (commonGroup || e.Df > StopDf * N))).ToList();
                bool narrowed = seedEntries.Count > 0 && seedEntries.Count < seed.Entries.Count;
                if (order.Count > 1 || narrowed)
                {
                    var (top, total) = PerSegment(segs, parallel, stageCap,
                        (seg, si, acc, segTop, floor) => FastSegment(seg, si, acc, segTop, stageCap, mk, order,
                            narrowed ? seedEntries : seed.Entries, norms, floor, distinct, stagePerGroup), fr, null, distinct, stagePerGroup);
                    int filled = distinct != null ? total : top.Count;
                    if (filled >= Math.Min(limit, o.Limit))
                    {
                        // The narrowed seed skipped common text terms, so its count is short: count exactly.
                        if (narrowed && fr?.Counting != true) total = CountAll();
                        return Done(top, total, narrowed ? "fast-narrowed" : "fast");
                    }
                    if (fastOnly) return null;
                    // Not narrowed: the fast path saw every full match, so its count is exact.
                    if (!narrowed) knownTotal = total;
                    distinct?.ResetCounts();
                }
            }

            // Total not known yet (e.g. one word, or a prefix with many expansions): count it on bitsets,
            // exactly, so ranking can prune. When facets are counting (totalLater), the total comes from
            // facets for free, so pruning can engage at a much lower posting count.
            if (Trace && knownTotal < 0) Console.WriteLine($"  count-first? work={work} chunks={segs.Sum(s => (long)s.NumChunks)} groups={groups.Count}");
            long cfMin = totalLater
                ? (PruneFacetMin >= 0 ? PruneFacetMin : Math.Max(16_384L, (long)segs.Length * 8192))
                : (CountFirstMin >= 0 ? CountFirstMin : (long)((parallel ? CountFirstFracParallel : CountFirstFrac) * segs.Sum(s => (long)s.NumChunks)));
            if (distinct == null && knownTotal < 0 && !o.Exhaustive && Pruning && work >= cfMin && (!dual || groups.Count <= 10))
                knownTotal = totalLater ? 0 : CountAll(); // with facets, Done takes the exact total from their count
            if (knownTotal >= 0 && !totalLater) prof?.Mark(P + "count matches first (bitsets)", $"{knownTotal:N0} docs");

            // 4b. Full evaluation: pruned when the total is already known. Ranks are matched words
            // first (1e6 per word, plus 1e5 per typo-free word), so a full match always outranks a
            // partial one and dual-mode tiers stay ordered up to 10 words.
            if (distinct == null && knownTotal >= 0 && Pruning && (!dual || groups.Count <= 10))
            {
                var shared = parallel && SharedFloor ? new SharedTop(segs, limit) : null;
                double[]? segBounds = null;
                double[]?[]? preBounds = null;
                if (!parallel && segs.Length > 1 && SharedFloor)
                {
                    segBounds = new double[segs.Length];
                    preBounds = new double[]?[segs.Length];
                    for (int si = 0; si < segs.Length; si++)
                    {
                        if (segs[si] is FrozenSegment fs)
                        {
                            var ub = preBounds[si] = GroupBounds(fs, si, groups, avgs);
                            double sum = BoostsWin(fs, cfg).Max;
                            foreach (double x in ub) sum += x;
                            segBounds[si] = sum;
                        }
                        else segBounds[si] = double.PositiveInfinity;
                    }
                }
                var (top, _) = PerSegment(segs, parallel, limit, (seg, si, acc, segTop, floor) =>
                    seg is FrozenSegment fs
                        ? PrunedSegment(fs, si, acc, segTop, limit, mk, groups, norms, avgs, floor, shared, preBounds?[si])
                        : FullSegment(seg, si, acc, segTop, limit, mk, groups, norms), fr, segBounds);
                return Done(top, (int)knownTotal, "pruned");
            }
            {
                var (top, total) = PerSegment(segs, parallel, stageCap, (seg, si, acc, segTop, floor) =>
                {
                    foreach (var g in groups) EvalGroup(seg, si, acc, g, g.Entries, norms, null, 0, 0);
                    return Collect(seg, acc, segTop, stageCap, mk, false, null, 0, floor, distinct, si, stagePerGroup);
                }, fr, null, distinct, stagePerGroup);
                return Done(top, total, "full");
            }
        }
        finally
        {
            // Unused (pass 1 came up short, or an error): let it finish before fr is reused or disposed.
            // Finish already reset fr's direct counts, so pass 2 starts clean.
            if (facetTask != null)
                try { facetTask.Wait(); }
                catch (AggregateException) { }
        }
    }

    /// <summary>
    /// Facet counting is memory-latency bound (a cache miss or two per matching doc), so it pays to
    /// spread segments over cores even for small queries: einstein 4.4 -&gt; 1.8ms, typical p50 4.3 -&gt; 2.7ms.
    /// </summary>
    static readonly long FacetParallelMin = long.TryParse(Tuning.Get("DOCSEARCH_FACET_PARALLEL_MIN"), out long fpm) ? fpm : 0;

    /// <summary>DOCSEARCH_NOOVERLAP=1: count facets after ranking, on the same thread (for A/B runs).</summary>
    static readonly bool OverlapFacets = Tuning.Get("DOCSEARCH_NOOVERLAP") != "1";

    // Full scoring that touches at least this fraction of the index's chunks counts first (bitsets) so it
    // can prune instead; below it the count costs more than it saves. Measured: 7% splits winners from
    // losers both on 739k chunks (Simple Wikipedia: e, Ba, Tim 2.8 -> 1.1ms) and on 10M (English sample:
    // K 82 -> 15ms; Bart, at 0.3%, would go 3.5 -> 23ms). DOCSEARCH_COUNTFIRST_MIN=N sets an absolute count.
    const double CountFirstFrac = 0.07;
    /// <summary>With segments in parallel, counting (parallel) and pruning (shared floor) are cheaper: 2% won on the English 3M sample (no facets p95 12 -&gt; 9.8ms, with facets p99 34 -&gt; 27ms).</summary>
    const double CountFirstFracParallel = 0.02;
    static readonly long CountFirstMin = Tuning.Get("DOCSEARCH_NOCOUNTFIRST") == "1" ? long.MaxValue
        : long.TryParse(Tuning.Get("DOCSEARCH_COUNTFIRST_MIN"), out long cf) ? cf : -1;
    /// <summary>When facets already compute the total, pruning needs no separate bitset count (-1: auto per segment).</summary>
    static readonly long PruneFacetMin = long.TryParse(Tuning.Get("DOCSEARCH_PRUNE_FACET_MIN"), out long pfm) ? pfm : -1;

    /// <summary>
    /// Segments of one query run in parallel when it touches at least this many postings. On Simple
    /// Wikipedia (1 segment) this never applies; on the English 3M sample (20 segments) it took world war
    /// 45 -&gt; 20ms, paris 15 -&gt; 3.5ms, typical p95 34 -&gt; 15ms. Scaling is sublinear: each worker scatters
    /// into its own cold accumulator (16MB per 1M chunks), so they contend for L3 and memory bandwidth.
    /// </summary>
    /// <summary>Workers per parallel query: each reuses a warm accumulator; more workers each touch a cold one.</summary>
    static readonly int DefaultParallelDegree = int.TryParse(Tuning.Get("DOCSEARCH_PARALLEL_DEGREE"), out int pd) ? pd : Math.Max(1, Environment.ProcessorCount / 2);
    /// <summary>Workers for a search over several segments, under the search's thread limit (1: not parallel).</summary>
    static int ParallelDegree => Threads.Limit(DefaultParallelDegree);
    /// <summary>Engine.Options.ThreadsPerSearch: the most threads one search uses (0: no limit).</summary>
    internal int ThreadLimit;

    static readonly long ParallelMinPostings =
        long.TryParse(Tuning.Get("DOCSEARCH_PARALLEL_MIN"), out long v) ? v : 100_000;

    delegate int SegmentWork(Segment seg, int si, Accum acc, List<Hit> segTop, double floor);
    static readonly bool SharedFloor = Tuning.Get("DOCSEARCH_NOFLOOR") != "1";

    /// <summary>
    /// Run `work` for every segment (in parallel when worthwhile), each with its own accumulators and
    /// top-k, then merge the per-segment top-k lists in segment order. Ties keep segment order, then
    /// doc order: exactly what a sequential pass over the segments produces.
    /// Sequentially, the largest segments go first and each later one gets `floor`: the k-th best rank
    /// found so far in any segment, a lower bound of the final k-th best (pruning may skip below it).
    /// </summary>
    (List<Hit> Top, int Total) PerSegment(Segment[] segs, bool parallel, int limit, SegmentWork work, FacetRun? fr,
        double[]? segBounds = null, DistinctRun? distinct = null, int stagePerGroup = 1)
    {
        var cfg = config;
        var tops = new List<Hit>[segs.Length];
        var totals = new int[segs.Length];
        var best = new List<double>(); // the k best ranks so far, descending
        void One(int si)
        {
            var seg = segs[si];
            tops[si] = new List<Hit>();
            if (seg.NumChunks == 0) return;
            double floor = distinct == null && !parallel && SharedFloor && best.Count >= limit ? best[limit - 1] : double.NegativeInfinity;
            if (distinct == null && segBounds != null && segBounds[si] < floor - PruneMargin) return;
            var acc = Rent(seg.NumChunks, seg is FrozenSegment fseg ? fseg.Data.MaxDf : seg.NumChunks);
            try
            {
                // Filters act exactly like deletions.
                acc.Excl = fr?.Excl(si, false) ?? seg.Deleted;
                acc.ExclAny = seg.NumDeleted > 0 || fr?.Filtered == true;
                (acc.Boost, acc.MaxBoost, acc.WinBoost) = BoostsWin(seg, cfg);
                totals[si] = work(seg, si, acc, tops[si], floor);
            }
            finally
            {
                Return(acc);
            }
        }
        if (parallel) Parallel.For(0, segs.Length, new ParallelOptions { MaxDegreeOfParallelism = ParallelDegree }, One);
        else
        {
            Span<int> segOrder = segs.Length <= 64 ? stackalloc int[segs.Length] : new int[segs.Length];
            for (int i = 0; i < segs.Length; i++) segOrder[i] = i;
            // Insertion sort (stable): descending by segBounds (if present), then descending by NumChunks.
            for (int i = 1; i < segOrder.Length; i++)
            {
                int cur = segOrder[i];
                double cb = segBounds != null ? segBounds[cur] : 0;
                int cc = segs[cur].NumChunks;
                int j = i - 1;
                while (j >= 0)
                {
                    int prev = segOrder[j];
                    bool less = segBounds != null
                        ? (segBounds[prev] < cb || (segBounds[prev] == cb && segs[prev].NumChunks < cc))
                        : segs[prev].NumChunks < cc;
                    if (!less) break;
                    segOrder[j + 1] = prev;
                    j--;
                }
                segOrder[j + 1] = cur;
            }
            for (int oi = 0; oi < segOrder.Length; oi++)
            {
                int si = segOrder[oi];
                cancel.ThrowIfCancellationRequested();
                One(si);
                if (distinct == null)
                    foreach (var h in tops[si])
                    {
                        double r = h.Rank;
                        if (best.Count >= limit && r <= best[^1]) break;
                        int at = best.Count;
                        while (at > 0 && best[at - 1] < r) at--;
                        best.Insert(at, r);
                        if (best.Count > limit) best.RemoveAt(limit);
                    }
            }
        }
        if (distinct != null)
        {
            var merged = new DistinctTopK<Hit>(limit, stagePerGroup, (a, b) => b.Rank.CompareTo(a.Rank));
            for (int si = 0; si < segs.Length; si++)
            {
                foreach (var h in tops[si])
                {
                    if (!merged.WouldBeatWorst(in h)) break;
                    merged.Offer(in h, distinct.GroupKey(si, (int)h.Seg.ChunkDoc[h.Chunk]));
                }
            }
            return (merged.ToList(), distinct.DistinctTotal);
        }
        var top = new List<Hit>();
        int total = 0;
        for (int si = 0; si < segs.Length; si++)
        {
            total += totals[si];
            foreach (var h in tops[si])
            {
                if (top.Count >= limit && h.Rank <= top[^1].Rank) break; // segment lists are sorted
                InsertSorted(top, h, limit);
            }
        }
        return (top, total);
    }

    /// <summary>
    /// No query words, only filters or facets: every doc passing the filters, in index order (no
    /// scores). Docs without text can't be shown and are left out, as in searches.
    /// </summary>
    static SearchResult Browse(Segment[] segs, FacetRun fr, int limit, SearchResult res, long t0, SortTop? top = null, DistinctRun? distinct = null)
    {
        var hits = new List<Hit>();
        int total = 0;
        var counts = distinct == null && fr.Counting ? new SegCounts?[segs.Length] : null;
        var dDocs = distinct != null && fr.Counting ? new int[]?[segs.Length] : null;
        var dN = distinct != null && fr.Counting ? new int[segs.Length] : null;
        var seenKept = distinct != null && top == null ? new Dictionary<long, int>() : null;
        try
        {
            for (int si = 0; si < segs.Length; si++)
            {
                var seg = segs[si];
                byte[] rank = fr.Excl(si, false), cnt = fr.Excl(si, true);
                var matched = fr.Counting ? Pool<int>.Shared.Rent(Math.Max(1, seg.NumDocs)) : null;
                int nMatched = 0;
                var sorter = top?.For(si, seg);
                for (int d = 0; d < seg.NumDocs; d++)
                {
                    if (cnt[d] != 0 || seg.DocChunks(d, out int first) == 0) continue;
                    if (matched != null) matched[nMatched++] = d;
                    if (rank[d] != 0) continue;
                    if (distinct != null)
                    {
                        distinct.RecordMatch(si, d);
                        if (sorter != null) sorter.Offer(d, first);
                        else if (hits.Count < limit)
                        {
                            long key = distinct.GroupKey(si, d);
                            int c = seenKept!.GetValueOrDefault(key);
                            if (c < distinct.MaxPerGroup)
                            {
                                seenKept![key] = c + 1;
                                hits.Add(new Hit { Seg = seg, Chunk = first });
                            }
                        }
                    }
                    else
                    {
                        total++;
                        if (sorter != null) sorter.Offer(d, first);
                        else if (hits.Count < limit) hits.Add(new Hit { Seg = seg, Chunk = first });
                    }
                }
                if (matched != null)
                {
                    if (dDocs != null) { dDocs[si] = matched; dN![si] = nMatched; }
                    else
                    {
                        counts![si] = fr.CountSegment(si, matched, nMatched);
                        Pool<int>.Shared.Return(matched);
                    }
                }
            }
            if (top != null) hits = top.Hits(segs);
            else if (distinct != null)
                foreach (var h in hits)
                    h.GroupTotal = distinct.GroupTotalOf(h.Seg, (int)h.Seg.ChunkDoc[h.Chunk]);
            Materialize(hits);
            res.Hits = hits;
            res.Total = distinct != null ? distinct.DistinctTotal : total;
            res.Path = top != null ? "sorted" : "browse";
            if (dDocs != null)
            {
                res.Facets = fr.CountDistinct(distinct!, dDocs, dN!);
                FollowRules(res, fr.Q, segs, fr.Globals, fr2 => fr2.CountDistinct(distinct!, dDocs, dN!));
            }
            else if (counts != null)
            {
                res.Facets = fr.Finish(counts);
                FollowRules(res, fr.Q, segs, fr.Globals, fr2 => Browse(segs, fr2, 0, new SearchResult(), t0).Facets);
            }
            res.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return res;
        }
        finally
        {
            if (dDocs != null)
                for (int si = 0; si < segs.Length; si++)
                    if (dDocs[si] != null) Pool<int>.Shared.Return(dDocs[si]!);
        }
    }

    static bool HasVectors(Segment[] segs, int dims)
    {
        for (int i = 0; i < segs.Length; i++)
            if (segs[i].VectorDims == dims) return true;
        return false;
    }

    /// <summary>
    /// Exact SIMD vector search across all segments (honoring deletions and facet filters), returning
    /// the top `limit` (seg, doc, cosine) pairs with cosine &gt;= `minScore`, descending by cosine.
    /// </summary>
    static List<(Segment Seg, int Doc, float Score)> VectorSearch(
        float[] queryVec, Segment[] segs, FacetRun? fr, int limit, float minScore, CancellationToken ct,
        DistinctRun? distinct = null, int maxPerGroup = 1, int probes = 0)
    {
        var qNorm = VectorIndex.Normalize(queryVec);
        if (qNorm == null || limit <= 0) return [];
        var qQuant = new sbyte[qNorm.Length];
        if (!VectorIndex.TryQuantize(qNorm, qQuant, out float qScale)) return [];

        int active = 0;
        for (int si = 0; si < segs.Length; si++)
            if (segs[si].VectorDims == qNorm.Length) active++;
        if (active == 0) return [];

        var perSeg = new List<(int Doc, float Score)>?[segs.Length];
        bool parallel = ParallelDegree > 1 && active > 1 && FewSearching(8);
        if (parallel)
        {
            Parallel.For(0, segs.Length, new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(ParallelDegree), CancellationToken = ct }, si =>
            {
                var seg = segs[si];
                if (seg.VectorDims != qNorm.Length) return;
                var list = new List<(int Doc, float Score)>(Math.Min(limit + 1, 256));
                byte[] excl = fr?.Excl(si, false) ?? seg.Deleted;
                bool exclAny = fr != null || seg.NumDeleted > 0;
                seg.SearchVectors(qNorm, qQuant, qScale, excl, exclAny, limit, minScore, list, distinct?.LocalGroupArray(si), distinct != null ? maxPerGroup : 0, probes);
                if (list.Count > 0) perSeg[si] = list;
            });
        }
        else
        {
            for (int si = 0; si < segs.Length; si++)
            {
                ct.ThrowIfCancellationRequested();
                var seg = segs[si];
                if (seg.VectorDims != qNorm.Length) continue;
                var list = new List<(int Doc, float Score)>(Math.Min(limit + 1, 256));
                byte[] excl = fr?.Excl(si, false) ?? seg.Deleted;
                bool exclAny = fr != null || seg.NumDeleted > 0;
                seg.SearchVectors(qNorm, qQuant, qScale, excl, exclAny, limit, minScore, list, distinct?.LocalGroupArray(si), distinct != null ? maxPerGroup : 0, probes);
                if (list.Count > 0) perSeg[si] = list;
            }
        }

        if (distinct != null)
        {
            var dq = new DistinctTopK<(Segment Seg, int Doc, float Score)>(limit, maxPerGroup, (a, b) => b.Score.CompareTo(a.Score));
            for (int si = 0; si < segs.Length; si++)
            {
                var list = perSeg[si];
                if (list == null) continue;
                var seg = segs[si];
                foreach (var (d, score) in list)
                {
                    if (dq.IsFull && score <= dq.Worst.Score) break;
                    dq.Offer((seg, d, score), distinct.GroupKey(si, d));
                }
            }
            return dq.ToList();
        }

        var merged = new List<(Segment Seg, int Doc, float Score)>(Math.Min(limit, 256));
        for (int si = 0; si < segs.Length; si++)
        {
            var list = perSeg[si];
            if (list == null) continue;
            var seg = segs[si];
            foreach (var (d, score) in list)
            {
                if (merged.Count >= limit && score <= merged[^1].Score) break;
                int at = merged.Count;
                while (at > 0 && merged[at - 1].Score < score) at--;
                merged.Insert(at, (seg, d, score));
                if (merged.Count > limit) merged.RemoveAt(limit);
            }
        }
        return merged;
    }

    /// <summary>Pure dense vector search (no query words, or HybridWeight &gt;= 1), with exact facet filtering and counting.</summary>
    SearchResult VectorOnly(float[] queryVec, SearchOptions o, Segment[] segs, FacetRun? fr, PostRank? post, long t0,
        DistinctRun? distinct = null, int stagePerGroup = 1)
    {
        int limit = Math.Max(o.Limit, post?.Window ?? o.Limit);
        int vecCap = distinct != null ? limit * stagePerGroup : limit;
        int probes = o.Exhaustive ? -1 : o.VectorProbes;
        var vecHits = VectorSearch(queryVec, segs, fr, vecCap, float.NegativeInfinity, o.Cancel, distinct, stagePerGroup, probes);
        var hits = new List<Hit>(vecHits.Count);
        foreach (var (seg, d, cos) in vecHits)
        {
            if (seg.DocChunks(d, out int first) == 0) continue;
            hits.Add(new Hit { Seg = seg, Chunk = first, Score = cos, VectorScore = cos, HybridScore = cos });
        }
        Materialize(hits);
        var res = new SearchResult { Hits = hits, Path = "vector" };
        if (fr?.Counting == true)
        {
            var browsed = Browse(segs, fr, 0, new SearchResult(), t0, null, distinct);
            res.Total = distinct != null ? browsed.Total : Math.Max(browsed.Total, hits.Count);
            res.Facets = browsed.Facets;
        }
        else if (distinct != null)
        {
            for (int si = 0; si < segs.Length; si++)
            {
                var seg = segs[si];
                if (seg.VectorDims != queryVec.Length) continue;
                var excl = fr?.Excl(si, false) ?? seg.Deleted;
                for (int d = 0; d < seg.NumDocs; d++)
                    if (excl[d] == 0) distinct.RecordMatch(si, d);
            }
            res.Total = distinct.DistinctTotal;
        }
        else if (fr != null)
        {
            int total = 0;
            for (int si = 0; si < segs.Length; si++)
            {
                var seg = segs[si];
                if (seg.VectorDims != queryVec.Length) continue;
                var excl = fr.Excl(si, false);
                for (int d = 0; d < seg.NumDocs; d++)
                    if (excl[d] == 0) total++;
            }
            res.Total = Math.Max(total, hits.Count);
        }
        else
        {
            int total = 0;
            for (int si = 0; si < segs.Length; si++)
                if (segs[si].VectorDims == queryVec.Length) total += segs[si].NumDocs - segs[si].NumDeleted;
            res.Total = Math.Max(total, hits.Count);
        }
        o.Profile?.Mark("vector search", $"{hits.Count} hits, {res.Total:N0} total");
        if (post != null) return post.Apply(res, o.Limit, segs, fr, t0, o.Profile, null, docMap, null, distinct);
        if (distinct != null) distinct.CollapseHits(res.Hits, o.Limit, distinct.MaxPerGroup);
        else if (res.Hits.Count > o.Limit) res.Hits.RemoveRange(o.Limit, res.Hits.Count - o.Limit);
        res.TookMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        return res;
    }

    /// <summary>
    /// Cosine-weighted Reciprocal Rank Fusion (RRF, k=60) combining the precision-ranked lexical list with
    /// dense vector neighbors. Exact lexical matches dominate low-cosine noise; strong semantic neighbors
    /// fill conceptual queries and beat weak partial lexical matches.
    /// </summary>
    static void FuseHybrid(SearchResult r, List<(Segment Seg, int Doc, float Score)> vecHits,
        Segment[] segs, FacetRun? fr, double vecWeight, int window, SearchProfile? prof, DistinctRun? distinct = null)
    {
        if (vecHits.Count == 0) return;
        const double RrfK = 60.0;
        double lexWeight = 1.0 - vecWeight;
        int nGroups = r.Groups.Count;
        int lexTotal = r.Total;

        var byDoc = new Dictionary<(Segment, int), (Hit Hit, double Rrf)>(r.Hits.Count + vecHits.Count);
        for (int i = 0; i < r.Hits.Count; i++)
        {
            var h = r.Hits[i];
            int d = (int)h.Seg.ChunkDoc[h.Chunk];
            double matchFrac = nGroups > 0 ? Math.Min(1.0, (double)h.Matched / nGroups) : 1.0;
            double lexRrf = lexWeight * matchFrac / (RrfK + i + 1);
            byDoc[(h.Seg, d)] = (h, lexRrf);
        }

        var vecOnly = new List<Hit>();
        for (int j = 0; j < vecHits.Count; j++)
        {
            var (seg, d, cos) = vecHits[j];
            double vecRrf = vecWeight * Math.Clamp(cos, 0f, 1f) / (RrfK + j + 1);
            if (byDoc.TryGetValue((seg, d), out var cur))
            {
                cur.Hit.VectorScore = cos;
                byDoc[(seg, d)] = (cur.Hit, cur.Rrf + vecRrf);
            }
            else
            {
                if (seg.DocChunks(d, out int first) == 0) continue;
                var h = new Hit { Seg = seg, Chunk = first, VectorScore = cos };
                vecOnly.Add(h);
                byDoc[(seg, d)] = (h, vecRrf);
            }
        }

        if (vecOnly.Count > 0) Materialize(vecOnly);

        var fused = new List<(Hit Hit, double Rrf)>(byDoc.Count);
        foreach (var entry in byDoc.Values)
        {
            entry.Hit.HybridScore = entry.Rrf * 1000.0;
            entry.Hit.HybridBonusBase = entry.Hit.Bonus;
            fused.Add(entry);
        }
        fused.Sort((a, b) =>
        {
            int p = b.Hit.PhraseOk.CompareTo(a.Hit.PhraseOk);
            return p != 0 ? p : b.Rrf.CompareTo(a.Rrf);
        });

        int take = Math.Min(window, fused.Count);
        r.Hits.Clear();
        for (int i = 0; i < take; i++) r.Hits.Add(fused[i].Hit);
        if (distinct != null)
        {
            if (lexTotal == 0)
            {
                var groups = new HashSet<long>();
                foreach (var h in r.Hits)
                {
                    int d = (int)h.Seg.ChunkDoc[h.Chunk];
                    int g = distinct.GroupId(h.Seg, d);
                    groups.Add(g >= 0 ? g : -(((long)h.Chunk << 32) | (uint)d) - 1);
                }
                r.Total = groups.Count;
            }
        }
        else r.Total = Math.Max(r.Total, r.Hits.Count);
        r.Path = "hybrid";

        // When lexical matched 0 docs (pure conceptual query), count facets over the vector hits so filters stay useful.
        if (lexTotal == 0 && fr?.Counting == true && vecHits.Count > 0)
            CountFacetsForDocs(r, segs, fr, vecHits, distinct);

        prof?.Mark("hybrid vector + RRF", $"{vecHits.Count} vec, {r.Hits.Count} fused");
    }

    static void CountFacetsForDocs(SearchResult res, Segment[] segs, FacetRun fr, List<(Segment Seg, int Doc, float Score)> docs, DistinctRun? distinct = null)
    {
        var bySeg = new List<int>?[segs.Length];
        for (int i = 0; i < docs.Count; i++)
        {
            int si = Array.IndexOf(segs, docs[i].Seg);
            if (si < 0) continue;
            (bySeg[si] ??= new List<int>()).Add(docs[i].Doc);
        }
        if (distinct != null)
        {
            var dDocs = new int[]?[segs.Length];
            var dN = new int[segs.Length];
            for (int si = 0; si < segs.Length; si++)
            {
                if (bySeg[si] is not { Count: > 0 } list) continue;
                list.Sort();
                dDocs[si] = list.ToArray();
                dN[si] = list.Count;
            }
            res.Facets = fr.CountDistinct(distinct, dDocs, dN);
            FollowRules(res, fr.Q, segs, fr.Globals, fr2 => fr2.CountDistinct(distinct, dDocs, dN));
            return;
        }
        var counts = new SegCounts?[segs.Length];
        for (int si = 0; si < segs.Length; si++)
        {
            if (bySeg[si] is not { Count: > 0 } list) continue;
            list.Sort();
            var arr = list.ToArray();
            counts[si] = fr.CountSegment(si, arr, arr.Length);
        }
        res.Facets = fr.Finish(counts);
        FollowRules(res, fr.Q, segs, fr.Globals, fr2 =>
        {
            var c = new SegCounts?[segs.Length];
            for (int si = 0; si < segs.Length; si++)
            {
                if (bySeg[si] is not { Count: > 0 } list) continue;
                var arr = list.ToArray();
                c[si] = fr2.CountSegment(si, arr, arr.Length);
            }
            return fr2.Finish(c);
        });
    }

    /// <summary>FacetQuery.Then: count each rule's fields whose value leads its field, over the same docs.</summary>
    static void FollowRules(SearchResult res, FacetQuery q, Segment[] segs, FacetGlobals? globals, Func<FacetRun, FacetResult?> count)
    {
        if (q.Then.Count == 0 || res.Facets == null) return;
        var have = new HashSet<string>(q.Requests.Select(r => r.Field));
        var extra = new List<FacetRequest>();
        foreach (var (field, value, reqs) in q.Then)
        {
            var fc = res.Facets.Counts.Find(c => c.Field == field);
            if (fc == null || fc.Values.Count == 0 || fc.Values[0].Value != value || fc.Values[0].Count * 2 < fc.Docs) continue;
            foreach (var r in reqs) if (have.Add(r.Field)) extra.Add(r);
        }
        if (extra.Count == 0) return;
        using var fr2 = new FacetRun(new FacetQuery { Filters = q.Filters, Requests = extra }, segs, globals);
        if (count(fr2) is { } more) res.Facets.Counts.AddRange(more.Counts);
    }

    /// <summary>
    /// The docs matching every word, by membership alone (ranking may prune and never see most of
    /// them): returns how many pass the filters (the exact total), and with `counts` also counts their
    /// facets. Per segment: a chunk bitset per word (the OR of its terms' postings, both fields; very
    /// common terms OR their prebuilt bitmaps), ANDed over the words, rarest first. Nothing is scored.
    /// </summary>
    int MatchSet(Segment[] segs, FacetRun? fr, List<Group> groups, SegCounts?[]? counts, SortTop? top = null,
        DistinctRun? distinct = null, int[]?[]? outDocs = null, int[]? outN = null)
    {
        if (groups.Count == 0 || groups.Any(g => g.Entries.Count == 0)) return 0; // a word matches nothing
        var order = groups.OrderBy(g => g.Df).ToList();
        var totals = new int[segs.Length];
        if (distinct != null) distinct.ResetCounts();
        // Segments are independent (facet counts fold into global ids atomically): big ones run in parallel.
        bool parallel = ParallelDegree > 1 && segs.Length > 1 && groups.Sum(g => g.Df) >= (counts != null || outDocs != null || top != null ? FacetParallelMin : ParallelMinPostings) && FewSearching(8);
        long tBits = 0, tDocs = 0, tCount = 0, tMs0 = Stopwatch.GetTimestamp();
        var ct = cancel;
        if (counts != null) fr!.ClearKept();
        if (parallel) Parallel.For(0, segs.Length, new ParallelOptions { MaxDegreeOfParallelism = ParallelDegree, CancellationToken = ct }, One);
        else
            for (int si = 0; si < segs.Length; si++)
            {
                ct.ThrowIfCancellationRequested();
                One(si);
            }
        if (counts != null) fr!.KeptAll = true;
        if (Trace) Console.WriteLine($"  matchset cpu: bitsets {tBits / 1e4:F1}ms docs {tDocs / 1e4:F1}ms count {tCount / 1e4:F1}ms (wall {Stopwatch.GetElapsedTime(tMs0).TotalMilliseconds:F1}ms)");
        if (Trace)
            foreach (var (fname, a) in FacetRun.TraceField)
            {
                Console.WriteLine($"    field {fname}: {a[0] / 1e4:F1}ms cpu, {a[1]:N0} docs, {a[2]:N0} values over {a[3]} segs");
                Array.Clear(a);
            }
        if (distinct != null) return distinct.DistinctTotal;
        int sum = 0;
        foreach (int t in totals) sum += t;
        return sum;

        void One(int si)
        {
            int total = 0;
            var seg = segs[si];
            if (seg.NumChunks == 0) return;
            int words = (seg.NumChunks + 63) >> 6;
            ulong[]? set = null, cur = null;
            try
            {
                long tb0 = Stopwatch.GetTimestamp();
                ulong[] bits;
                int loW = 0, hiW = words - 1;
                bool any = true;
                if (order.Count == 1 && order[0].Entries.Count == 1 && seg is FrozenSegment fs0 &&
                    seg.DocStartBits != null && seg.DocEndBits != null &&
                    order[0].Entries[0].Refs[si] is { Df: > 0 } r0 && fs0.Data.Dense(r0.Post) is { } dl0)
                {
                    // Safe read-only alias: DocStartBits/DocEndBits are non-null, so we take the SpreadToDocEnd branch (never mutates bits).
                    bits = dl0.Bits;
                }
                else
                {
                    set = Pool<ulong>.Shared.Rent(words);
                    bits = set;
                    for (int gi = 0; gi < order.Count && any; gi++)
                    {
                        if (gi == 0)
                        {
                            var e0s = order[0].Entries;
                            if (e0s.Count == 1 && seg is FrozenSegment fs1 && e0s[0].Refs[si] is { Df: > 0 } r1 && fs1.Data.Dense(r1.Post) is { } dl1)
                            {
                                Array.Copy(dl1.Bits, set, words);
                            }
                            else
                            {
                                Array.Clear(set, 0, words);
                                foreach (var e in e0s)
                                {
                                    ref readonly TermRef r = ref e.Refs[si];
                                    if (r.Df == 0) continue;
                                    if (seg is FrozenSegment fs && fs.Data.Dense(r.Post) is { } dl) dl.OrInto(set);
                                    else seg.OrIdsInto(r, set);
                                }
                            }
                            while (loW < words && set[loW] == 0) loW++;
                            if (loW == words) { any = false; break; }
                            while (hiW > loW && set[hiW] == 0) hiW--;
                        }
                        else
                        {
                            var eis = order[gi].Entries;
                            if (eis.Count == 1 && seg is FrozenSegment fs2)
                            {
                                ref readonly TermRef r2 = ref eis[0].Refs[si];
                                if (r2.Df == 0) { any = false; break; }
                                if (fs2.Data.Dense(r2.Post) is { } dl2)
                                {
                                    any = BitOps.AndRange(set, dl2.Bits, ref loW, ref hiW);
                                    continue;
                                }
                            }
                            cur ??= Pool<ulong>.Shared.Rent(words);
                            Array.Clear(cur, loW, hiW - loW + 1);
                            uint minC = (uint)(loW << 6);
                            uint maxC = (uint)Math.Min(seg.NumChunks - 1, ((hiW + 1) << 6) - 1);
                            foreach (var e in eis)
                            {
                                ref readonly TermRef r = ref e.Refs[si];
                                if (r.Df == 0) continue;
                                if (seg is FrozenSegment fs)
                                {
                                    if (fs.Data.Dense(r.Post) is { } dl) BitOps.OrRange(cur, dl.Bits, loW, hiW + 1);
                                    else Postings.OrIdsIntoRange(fs.Data.Buf, r.Post, r.Df, cur, minC, maxC, set);
                                }
                                else seg.OrIdsInto(r, cur);
                            }
                            any = BitOps.AndRange(set, cur, ref loW, ref hiW);
                        }
                    }
                }
                long tb1 = Stopwatch.GetTimestamp();
                if (Trace) Interlocked.Add(ref tBits, Stopwatch.GetElapsedTime(tb0, tb1).Ticks);
                if (!any) return;
                // Only a count, nothing excluded: count on the bitsets directly.
                if (distinct == null && counts == null && outDocs == null && top == null && fr?.Filtered != true && seg.NumDeleted == 0 && seg.DocStartBits != null)
                {
                    totals[si] = DocsWithAnyBit(bits, seg.DocStartBits, seg.DocEndBits!, words, loW, hiW);
                    return;
                }
                // Matching chunks -> their docs (a doc's chunks are contiguous).
                var rank = fr?.Excl(si, false) ?? seg.Deleted;
                bool collectDocs = counts != null || outDocs != null;
                var excl = collectDocs ? fr!.Excl(si, true) : null;
                var chunkDoc = seg.ChunkDoc;
                var matched = collectDocs ? Pool<int>.Shared.Rent(seg.NumDocs) : null;
                int nMatched = 0;
                var sorter = top?.For(si, seg);
                var localG = distinct?.LocalGroupArray(si);
                int localNv = distinct != null ? distinct.LocalNumValues(si) : 0;
                bool useFlatLocal = distinct != null && localG != null && localNv > 0 && localNv <= DistinctRun.FlatCountLimit;
                int[]? localFlat = useFlatLocal ? ArrayPool<int>.Shared.Rent(localNv) : null;
                int[]? localTouched = useFlatLocal ? ArrayPool<int>.Shared.Rent(Math.Min(localNv, 1024)) : null;
                int localTouchedN = 0;
                if (localFlat != null) localFlat.AsSpan(0, localNv).Clear();
                Dictionary<int, int>? localCounts = distinct != null && localG != null && !useFlatLocal ? new Dictionary<int, int>() : null;
                int localSingletons = 0;
                try
                {
                if (seg.DocStartBits is { } dStart && seg.DocEndBits is { } dEnd)
                {
                    // 64 chunks at a time: spread matches to their doc's last chunk, then visit those.
                    ulong carry = 0;
                    for (int w = loW; w < words && (w <= hiW || carry != 0); w++)
                    {
                        ulong s = SpreadToDocEnd(bits[w], dStart[w], ref carry) & dEnd[w];
                        while (s != 0)
                        {
                            int d = (int)chunkDoc[(w << 6) + BitOperations.TrailingZeroCount(s)];
                            s &= s - 1;
                            if (rank[d] == 0)
                            {
                                total++;
                                if (distinct != null)
                                {
                                    int lv = localG != null && (uint)d < (uint)localG.Length ? localG[d] : -1;
                                    if (lv < 0) localSingletons++;
                                    else if (localFlat != null)
                                    {
                                        if (localFlat[lv] == 0)
                                        {
                                            if (localTouchedN == localTouched!.Length)
                                            {
                                                var nt = ArrayPool<int>.Shared.Rent(Math.Min(localNv, localTouched.Length * 2));
                                                Array.Copy(localTouched, nt, localTouchedN);
                                                ArrayPool<int>.Shared.Return(localTouched);
                                                localTouched = nt;
                                            }
                                            localTouched[localTouchedN++] = lv;
                                        }
                                        localFlat[lv]++;
                                    }
                                    else localCounts![lv] = localCounts.GetValueOrDefault(lv) + 1;
                                }
                                sorter?.Offer(d, -1);
                            }
                            if (excl != null && excl[d] == 0) matched![nMatched++] = d;
                        }
                    }
                    // The kept docs' first matching chunk (for their snippets): the set is untouched here.
                    sorter?.SetChunks(e =>
                    {
                        int n = seg.DocChunks(e.Doc, out int first);
                        for (int c = first; c < first + n; c++)
                            if ((bits[c >> 6] >> (c & 63) & 1) != 0) return c;
                        return first;
                    });
                }
                // After a doc's first matching chunk, resume at its next doc: one step per doc, not per chunk.
                else for (int w = loW; any && w <= hiW;)
                {
                    ulong x = bits[w];
                    if (x == 0)
                    {
                        w++;
                        continue;
                    }
                    int c0 = (w << 6) + BitOperations.TrailingZeroCount(x);
                    int d = (int)chunkDoc[c0];
                    if (rank[d] == 0)
                    {
                        total++;
                        if (distinct != null)
                        {
                            int lv = localG != null && (uint)d < (uint)localG.Length ? localG[d] : -1;
                            if (lv < 0) localSingletons++;
                            else if (localFlat != null)
                            {
                                if (localFlat[lv] == 0)
                                {
                                    if (localTouchedN == localTouched!.Length)
                                    {
                                        var nt = ArrayPool<int>.Shared.Rent(Math.Min(localNv, localTouched.Length * 2));
                                        Array.Copy(localTouched, nt, localTouchedN);
                                        ArrayPool<int>.Shared.Return(localTouched);
                                        localTouched = nt;
                                    }
                                    localTouched[localTouchedN++] = lv;
                                }
                                localFlat[lv]++;
                            }
                            else localCounts![lv] = localCounts.GetValueOrDefault(lv) + 1;
                        }
                        sorter?.Offer(d, c0);
                    }
                    if (excl != null && excl[d] == 0) matched![nMatched++] = d;
                    int next = seg.DocChunks(d, out int first) + first;
                    if (next >= seg.NumChunks) break;
                    if (next >> 6 != w) w = next >> 6;
                    Debug.Assert(set != null, "shared dense bitmap must not be mutated");
                    bits[w] &= ~0UL << (next & 63);
                }
                if (distinct != null)
                {
                    if (localFlat != null) distinct.MergeSegmentCountsFlat(si, localFlat, localTouched!, localTouchedN, localSingletons);
                    else distinct.MergeSegmentCounts(si, localCounts, localSingletons);
                }
                }
                finally
                {
                    if (localFlat != null) ArrayPool<int>.Shared.Return(localFlat);
                    if (localTouched != null) ArrayPool<int>.Shared.Return(localTouched);
                }
                long tb2 = Stopwatch.GetTimestamp();
                if (Trace) Interlocked.Add(ref tDocs, Stopwatch.GetElapsedTime(tb1, tb2).Ticks);
                if (matched != null)
                {
                    if (outDocs != null) { outDocs[si] = matched; outN![si] = nMatched; }
                    else
                    {
                        counts![si] = fr!.CountSegment(si, matched, nMatched);
                        fr.Keep(si, matched, nMatched); // then-rules count more fields over the same docs
                        if (Trace) Interlocked.Add(ref tCount, Stopwatch.GetElapsedTime(tb2).Ticks);
                    }
                }
                totals[si] = total;
            }
            finally
            {
                if (set != null) Pool<ulong>.Shared.Return(set);
                if (cur != null) Pool<ulong>.Shared.Return(cur);
            }
        }
    }

    /// <summary>
    /// Docs with at least one chunk set in `set`, 64 chunks at a time: spread each set bit up to the
    /// end of its doc (a prefix-OR that stops at doc starts: shifts of 1, 2, 4 .. 32, each masked to
    /// positions with no doc start in between, plus a carry into the next word), then count the docs
    /// whose last chunk got a bit.
    /// </summary>
    static int DocsWithAnyBit(ulong[] set, ulong[] docStart, ulong[] docEnd, int words, int loW, int hiW)
    {
        int n = 0;
        ulong carry = 0;
        for (int w = loW; w < words && (w <= hiW || carry != 0); w++)
            n += BitOperations.PopCount(SpreadToDocEnd(set[w], docStart[w], ref carry) & docEnd[w]);
        return n;
    }

    /// <summary>One word of DocsWithAnyBit's spread: `carry` says the doc running into this word already matched.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong SpreadToDocEnd(ulong s, ulong ds, ref ulong carry)
    {
        // The doc running in from the previous word owns the bits below this word's first doc start.
        if (carry != 0) s |= ds == 0 ? ~0UL : (ds & (0 - ds)) - 1;
        if (s == 0)
        {
            carry = 0;
            return 0;
        }
        ulong m = ~ds; // bit i may take from bit i-1 only if i doesn't start a doc
        s |= (s << 1) & m;
        m &= m << 1;
        s |= (s << 2) & m;
        m &= m << 2;
        s |= (s << 4) & m;
        m &= m << 4;
        s |= (s << 8) & m;
        m &= m << 8;
        s |= (s << 16) & m;
        m &= m << 16;
        s |= (s << 32) & m;
        carry = s >> 63;
        return s;
    }

    /// <summary>Fast path for one segment: seed from the rarest group, filter by the others.</summary>
    static int FastSegment(Segment seg, int si, Accum acc, List<Hit> segTop, int limit, Masks mk, List<Group> order,
        List<Entry> seedEntries, double[][] norms, double floor = double.NegativeInfinity,
        DistinctRun? distinct = null, int stagePerGroup = 1)
    {
        var seed = order[0];
        long ft0 = Stopwatch.GetTimestamp();
        EvalGroup(seg, si, acc, seed, seedEntries, norms, null, 0, 0);
        if (order.Count == 1) return Collect(seg, acc, segTop, limit, mk, true, null, 0, floor, distinct, si, stagePerGroup);
        long ft1 = Stopwatch.GetTimestamp();
        // Sorted candidates; later groups only decode postings blocks that contain candidates.
        int nCand = SortedCandidates(seg, acc);
        long ft2 = Stopwatch.GetTimestamp();
        int seedCand = nCand;
        uint prev = seed.Bit;
        for (int i = 1; i < order.Count && nCand > 0; i++)
        {
            // Cand is exactly the chunks holding every earlier group, so marking them selects the
            // same postings as the mask check, and lets dense lists use the fused decode.
            var mark = acc.Mark;
            for (int j = 0; j < nCand; j++) mark[acc.Cand[j]] = 1;
            EvalGroup(seg, si, acc, order[i], order[i].Entries, norms, acc.Cand, nCand, prev, marked: true);
            for (int j = 0; j < nCand; j++) mark[acc.Cand[j]] = 0;
            prev |= order[i].Bit;
            int k = 0;
            var cand = acc.Cand;
            var slots = acc.Slots;
            for (int j = 0; j < nCand; j++)
            {
                int c = cand[j];
                if ((slots[c].Mask & prev) == prev) cand[k++] = c;
            }
            nCand = k;
        }
        long ft3 = Stopwatch.GetTimestamp();
        int res = Collect(seg, acc, segTop, limit, mk, true, acc.Cand, nCand, floor, distinct, si, stagePerGroup);
        if (Trace)
            Console.WriteLine($"    [{seg.Name}] fast seed {Stopwatch.GetElapsedTime(ft0, ft1).TotalMilliseconds:F3}ms ({acc.NTouched} touched) " +
                              $"sort {Stopwatch.GetElapsedTime(ft1, ft2).TotalMilliseconds:F3}ms ({seedCand}) filter {Stopwatch.GetElapsedTime(ft2, ft3).TotalMilliseconds:F3}ms ({nCand} left) " +
                              $"collect {Stopwatch.GetElapsedTime(ft3).TotalMilliseconds:F3}ms");
        return res;
    }

    /// <summary>Off with DOCSEARCH_NOPRUNE=1 (for A/B comparisons; tests switch it).</summary>
    internal static bool Pruning = Tuning.Get("DOCSEARCH_NOPRUNE") != "1";
    /// <summary>Slack for float rounding between the approximate and exact passes (scores are ~0..100).</summary>
    const double PruneMargin = 0.01;

    /// <summary>Exhaustive evaluation of one segment (the reference semantics).</summary>
    static int FullSegment(Segment seg, int si, Accum acc, List<Hit> segTop, int limit, Masks mk, List<Group> groups,
        double[][] norms)
    {
        foreach (var g in groups) EvalGroup(seg, si, acc, g, g.Entries, norms, null, 0, 0);
        return Collect(seg, acc, segTop, limit, mk, false, null, 0);
    }

    /// <summary>
    /// Upper bound of each group's contribution to a chunk's rank in this segment (0: no postings):
    /// 1e6 for matching, 1e5 if typo-free, plus its best term's score bound (fields summed).
    /// </summary>
    static double[] GroupBounds(FrozenSegment seg, int si, List<Group> groups, double[] avgs)
    {
        var u = new double[groups.Count];
        for (int g = 0; g < groups.Count; g++)
        {
            var entries = groups[g].Entries;
            double best = 0;
            bool any = false;
            for (int i = 0; i < entries.Count;)
            {
                string term = entries[i].Term;
                double sum = 0;
                for (; i < entries.Count && entries[i].Term == term; i++)
                {
                    var e = entries[i];
                    ref readonly TermRef r = ref e.Refs[si];
                    if (r.Df == 0) continue;
                    any = true;
                    var lb = seg.Data.Bounds(r.Post, r.Df);
                    sum += e.W * (K1 + 1) * lb.Max * Math.Max(1, avgs[e.F] / seg.Data.AvgRef(e.F));
                }
                best = Math.Max(best, sum);
            }
            if (any) u[g] = 1e6 + (groups[g].ExactBit != 0 ? 1e5 : 0) + best * (1 + 1e-6) + 1e-3;
        }
        return u;
    }

    /// <summary>
    /// Rank-safe top-k for one segment (MaxScore over word groups, term-at-a-time):
    ///  1. Groups in decreasing bound order. While the remaining groups' bounds could lift an untouched
    ///     chunk to the current k-th best doc, a group may add new chunks; after that it only scores
    ///     candidates, and candidates that can no longer reach the k-th best are dropped.
    ///  2. The survivors are rescored from scratch in query order with the exhaustive path's kernels,
    ///     so scores are bit-identical and the top-k (and its ties) match exhaustive evaluation.
    /// Every dropped chunk's rank is provably below the final k-th: it can't be in the top-k, and it
    /// can't be its doc's best chunk if that doc is.
    /// </summary>
    static int PrunedSegment(FrozenSegment seg, int si, Accum a, List<Hit> segTop, int limit, Masks mk,
        List<Group> groups, double[][] norms, double[] avgs, double floor, SharedTop? shared = null, double[]? preU = null)
    {
        var u = preU ?? GroupBounds(seg, si, groups, avgs);
        var order = Enumerable.Range(0, groups.Count).Where(g => u[g] > 0).OrderByDescending(g => u[g]).ToList();
        if (order.Count == 0) return 0;
        double mb = a.MaxBoost, rem = mb;
        foreach (int g in order) rem += u[g];
        double theta = Math.Max(floor, shared?.Kth ?? double.NegativeInfinity);
        if (rem < theta - PruneMargin) return 0;
        if (order.Count >= 2 && CheapSeeds(seg, si, a, segTop, limit, mk, groups, norms, u, order, theta)) return 0;
        // Cheapest first: the long lists come last, when theta is highest and the remaining bound
        // lowest, so most of their blocks can be skipped (or only candidates scored).
        if (ByDf) order = order.OrderBy(g => GroupDf(groups[g], si)).ToList();
        // The static boost is a bound no group evaluation lowers: it stays in rem until the final rank.
        int nCand = -1; // -1: chunks may still be added
        foreach (int g in order)
        {
            TopDocs? top = null;
            if (nCand < 0)
            {
                // k-th best doc so far, raised by lower bounds from this group's best blocks.
                top = new TopDocs(limit);
                for (int i = 0; i < a.NTouched; i++)
                {
                    int c = a.Touched[i];
                    int d = (int)seg.ChunkDoc[c];
                    // The doc's static boost is part of its final rank (as in KthDocRank): leaving it out made
                    // this bound, and so theta, low enough that stop-word groups skipped almost nothing.
                    top.Add(d, ChunkRank(a.Slots[c], mk) + (a.Boost != null ? a.Boost[d] : 0));
                }
                SeedFromBestBlocks(seg, si, a, groups[g], norms, mk, top);
                // Segments running in parallel pool these bounds: the pooled k-th lifts every segment's floor.
                shared?.Offer(si, top);
                theta = Math.Max(Math.Max(theta, top.Kth), shared?.Kth ?? double.NegativeInfinity);
                if (rem < theta - PruneMargin)
                {
                    nCand = SortedCandidates(seg, a);
                    nCand = Prune(a.Cand, nCand, a.Slots, mk, rem - mb, theta - PruneMargin, seg.ChunkDoc, a.Boost);
                }
            }
            if (nCand < 0)
            {
                double remAfter = rem - u[g];
                var grp = groups[g];
                bool canSkip = grp.ExactBit == 0 || !grp.Entries.Any(e => e.Fuzzy);
                long tg = Stopwatch.GetTimestamp();
                if (grp.Multi && canSkip)
                {
                    EvalPrunedMultiGroup(seg, si, a, grp, norms, avgs, mk, remAfter - mb, top!, ref theta, shared, out int sk, out int tot);
                    if (Trace)
                        Console.WriteLine($"    [{seg.Name}] OR-terms g{g} u={u[g] - 1e6:F2} theta={theta - 1e6 * Math.Floor(theta / 1e6):F2}+{Math.Floor(theta / 1e6)}e6 " +
                                          $"remAfter={remAfter:F1} skipped blocks={sk}/{tot} touched={a.NTouched} " +
                                          $"{Stopwatch.GetElapsedTime(tg).TotalMilliseconds:F3}ms");
                }
                else
                {
                    bool[][]? skip = null;
                    // With typo candidates a group scores by its typo-free terms first: no skipping there. Without
                    // them every match gets the same tiers (word + typo-free), so block bounds hold as usual.
                    if (!double.IsNegativeInfinity(theta) && canSkip)
                        skip = SkipBlocks(seg, si, a, grp, avgs, theta - PruneMargin - (remAfter - mb), a.WinBoost);
                    EvalGroup(seg, si, a, grp, grp.Entries, norms, null, 0, 0, skipBlocks: skip);
                    if (Trace)
                    {
                        int sk = 0, tot = 0;
                        foreach (var x in skip ?? []) if (x != null) { tot += x.Length; sk += x.Count(y => y); }
                        Console.WriteLine($"    [{seg.Name}] OR g{g} u={u[g] - 1e6:F2} theta={theta - 1e6 * Math.Floor(theta / 1e6):F2}+{Math.Floor(theta / 1e6)}e6 " +
                                          $"remAfter={remAfter:F1} skipped blocks={sk}/{tot} touched={a.NTouched} " +
                                          $"{Stopwatch.GetElapsedTime(tg).TotalMilliseconds:F3}ms");
                    }
                }
                rem = remAfter;
                continue;
            }
            if (nCand == 0) break;
            long tf0 = Stopwatch.GetTimestamp();
            EvalMarked(seg, si, a, groups[g], norms, nCand);
            if (Trace) Console.WriteLine($"    [{seg.Name}] filter g{g} cand={nCand} {Stopwatch.GetElapsedTime(tf0).TotalMilliseconds:F3}ms");
            rem -= u[g];
            theta = Math.Max(Math.Max(theta, KthDocRank(a.Cand, nCand, a.Slots, seg.ChunkDoc, mk, limit, a.Boost)), shared?.Kth ?? double.NegativeInfinity);
            nCand = Prune(a.Cand, nCand, a.Slots, mk, rem - mb, theta - PruneMargin, seg.ChunkDoc, a.Boost);
        }
        long tPr = Stopwatch.GetTimestamp();
        if (nCand < 0)
        {
            // The k-th best doc first (one pass, any order), then sort only the chunks that can reach it:
            // the same survivors, in the same order, as sorting everything and pruning after.
            theta = Math.Max(Math.Max(theta, KthDocRank(a.Touched, a.NTouched, a.Slots, seg.ChunkDoc, mk, limit, a.Boost)), shared?.Kth ?? double.NegativeInfinity);
            nCand = SortedCandidatesAbove(a, mk, theta - PruneMargin, seg.ChunkDoc);
        }
        else if (nCand > 0)
        {
            theta = Math.Max(Math.Max(theta, KthDocRank(a.Cand, nCand, a.Slots, seg.ChunkDoc, mk, limit, a.Boost)), shared?.Kth ?? double.NegativeInfinity);
            nCand = Prune(a.Cand, nCand, a.Slots, mk, 0, theta - PruneMargin, seg.ChunkDoc, a.Boost);
        }
        if (Trace) Console.WriteLine($"    [{seg.Name}] candidates+prune {Stopwatch.GetElapsedTime(tPr).TotalMilliseconds:F3}ms");
        if (Trace) Console.WriteLine($"    [{seg.Name}] final theta={theta - 1e6 * Math.Floor(theta / 1e6):F2}+{Math.Floor(theta / 1e6)}e6 cand={nCand}");
        PruneStats?.Invoke(seg.NumChunks, a.NTouched, nCand);
        if (nCand == 0)
        {
            ResetTouched(a);
            return 0;
        }
        long tRs = Stopwatch.GetTimestamp();
        // Single-group non-fuzzy queries already accumulated bit-identical scores in query order (field 0 then 1,
        // and MaxInto is commutative), and no field of a winning chunk could have been skipped below theta.
        if (groups.Count == 1 && mk.Exact == 0)
            Collect(seg, a, segTop, limit, mk, false, a.Cand, nCand, floor);
        else
            Rescore(seg, si, a, segTop, limit, mk, groups, norms, nCand, floor);
        if (Trace) Console.WriteLine($"    [{seg.Name}] rescore {Stopwatch.GetElapsedTime(tRs).TotalMilliseconds:F3}ms");
        return 0; // the caller supplies the (already known) total
    }

    /// <summary>Exact rescoring of the survivors a.Cand[0..nCand), in query order (bit-identical scores).</summary>
    static void Rescore(FrozenSegment seg, int si, Accum a, List<Hit> segTop, int limit, Masks mk,
        List<Group> groups, double[][] norms, int nCand, double floor = double.NegativeInfinity)
    {
        ResetTouched(a);
        if (nCand == 0) return;
        foreach (var g in groups) EvalMarked(seg, si, a, g, norms, nCand);
        Collect(seg, a, segTop, limit, mk, false, a.Cand, nCand, floor);
    }

    /// <summary>
    /// Per-term pruning inside a multi-term (prefix/synonym) group in OR mode: evaluates the group's distinct
    /// terms in decreasing upper-bound order, raising `theta` from each term's scored chunks so later (longer,
    /// lower-weight) prefix completions skip whole terms or most blocks. Exact because a group's score is max
    /// over its terms (order-independent) and chunks touched by earlier groups are never skipped.
    /// </summary>
    static void EvalPrunedMultiGroup(FrozenSegment seg, int si, Accum a, Group g, double[][] norms, double[] avgs,
        Masks mk, double remOther, TopDocs top, ref double theta, SharedTop? shared, out int skippedTotal, out int blocksTotal)
    {
        const int Shift = 7;
        skippedTotal = 0;
        blocksTotal = 0;
        var entries = g.Entries;
        int ne = entries.Count;
        int nWin = (seg.NumChunks >> Shift) + 1;
        int touchMode = a.ExclAny ? SkipDeleted : SkipNone;
        double tier = 1e6 + (g.ExactBit != 0 ? 1e5 : 0);
        double baseOffset = remOther + tier;
        var winBoost = a.WinBoost;
        double maxBoost = a.MaxBoost;

        var lbs = new ListBounds?[ne];
        var cs = new double[ne];
        int maxBlocks = 0;
        for (int i = 0; i < ne; i++)
        {
            var e = entries[i];
            ref readonly TermRef r = ref e.Refs[si];
            if (r.Df == 0) continue;
            var lb = lbs[i] = seg.Data.Bounds(r.Post, r.Df);
            if (lb.Block.Length > maxBlocks) maxBlocks = lb.Block.Length;
            cs[i] = e.W * (K1 + 1) * Math.Max(1, avgs[e.F] / seg.Data.AvgRef(e.F)) * (1 + 1e-6);
        }

        // Group consecutive entries by Term and sort terms descending by whole-term score bound.
        Span<(int Start, int Count, double Max)> terms = ne <= 64 ? stackalloc (int, int, double)[ne] : new (int, int, double)[ne];
        int nTerms = 0;
        for (int i = 0; i < ne;)
        {
            string term = entries[i].Term;
            int s = i;
            double max = 0;
            for (; i < ne && entries[i].Term == term; i++)
                if (lbs[i] != null) max += cs[i] * lbs[i]!.Max;
            if (max > 0) terms[nTerms++] = (s, i - s, max + 1e-3);
        }
        for (int i = 1; i < nTerms; i++)
        {
            var cur = terms[i];
            int j = i - 1;
            while (j >= 0 && terms[j].Max < cur.Max) { terms[j + 1] = terms[j]; j--; }
            terms[j + 1] = cur;
        }

        bool[]? hasCand = null;
        if (a.NTouched > 0)
        {
            hasCand = Pool<bool>.Shared.Rent(nWin);
            Array.Clear(hasCand, 0, nWin);
            var touched = a.Touched;
            for (int i = 0; i < a.NTouched; i++) hasCand[touched[i] >> Shift] = true;
        }
        float[]? fw0 = null, fw1 = null;
        bool[]? skipBuf = maxBlocks > 0 ? Pool<bool>.Shared.Rent(maxBlocks) : null;
        int ng = 0;
        try
        {
            var boost = a.Boost;
            var chunkDoc = seg.ChunkDoc;
            var slots = a.Slots;
            var tt = a.TTouched;
            bool exactTerm = g.ExactBit != 0; // caller guarantees no fuzzy entries in this group

            for (int ti = 0; ti < nTerms; ti++)
            {
                var (start, count, termMax) = terms[ti];
                double budget = theta - PruneMargin - baseOffset;
                bool hasTheta = !double.IsNegativeInfinity(theta);

                // Whole-term skip when no earlier group touched any chunk and even this term's max + maxBoost cannot reach theta.
                if (hasCand == null && hasTheta && termMax + maxBoost < budget)
                {
                    for (int k = 0; k < count; k++)
                        if (lbs[start + k] is { } lbSkip) { skippedTotal += lbSkip.Block.Length; blocksTotal += lbSkip.Block.Length; }
                    continue;
                }

                // Build per-window maxima only when this term appears in both fields and we have a threshold.
                bool dualField = false;
                int e0 = -1, e1 = -1;
                if (hasTheta && count >= 2)
                {
                    for (int k = 0; k < count; k++)
                    {
                        if (lbs[start + k] == null) continue;
                        if (e0 < 0) e0 = start + k;
                        else { e1 = start + k; break; }
                    }
                    if (e1 >= 0)
                    {
                        dualField = true;
                        fw0 ??= Pool<float>.Shared.Rent(nWin);
                        fw1 ??= Pool<float>.Shared.Rent(nWin);
                        Array.Clear(fw0, 0, nWin);
                        Array.Clear(fw1, 0, nWin);
                        var lb0 = lbs[e0]!;
                        for (int b = 0; b < lb0.Block.Length; b++)
                        {
                            float m = lb0.Block[b];
                            for (int w = (int)(lb0.FirstId[b] >> Shift), w1 = (int)(lb0.Last[b] >> Shift); w <= w1; w++)
                                if (m > fw0[w]) fw0[w] = m;
                        }
                        var lb1 = lbs[e1]!;
                        for (int b = 0; b < lb1.Block.Length; b++)
                        {
                            float m = lb1.Block[b];
                            for (int w = (int)(lb1.FirstId[b] >> Shift), w1 = (int)(lb1.Last[b] >> Shift); w <= w1; w++)
                                if (m > fw1[w]) fw1[w] = m;
                        }
                    }
                }

                int nt = 0;
                for (int k = 0; k < count; k++)
                {
                    int ei = start + k;
                    var lb = lbs[ei];
                    if (lb == null) continue;
                    var p = entries[ei];
                    int nb = lb.Block.Length;
                    blocksTotal += nb;

                    int skipped = 0;
                    if (hasTheta)
                    {
                        float[]? otherFw = dualField ? (ei == e0 ? fw1 : fw0) : null;
                        double otherC = dualField ? (ei == e0 ? cs[e1] : cs[e0]) : 0;
                        double ownC = cs[ei];
                        var blk = lb.Block;
                        var fIds = lb.FirstId;
                        var lIds = lb.Last;
                        for (int b = 0; b < nb; b++)
                        {
                            double own = ownC * blk[b] + 1e-3;
                            if (own >= budget) { skipBuf![b] = false; continue; }
                            bool ok = true;
                            for (int w = (int)(fIds[b] >> Shift), w1 = (int)(lIds[b] >> Shift); w <= w1; w++)
                            {
                                if (hasCand != null && hasCand[w]) { ok = false; break; }
                                double other = otherFw != null ? otherC * otherFw[w] : 0;
                                if (own + other + (winBoost != null ? winBoost[w] : 0) >= budget) { ok = false; break; }
                            }
                            skipBuf![b] = ok;
                            if (ok) skipped++;
                        }
                        skippedTotal += skipped;
                        if (skipped == nb) continue; // every block of this list skipped
                    }

                    int n = skipped > 0
                        ? Postings.DecodeSkipping(seg.Data.Buf, p.Refs[si].Post, p.Refs[si].Df, skipBuf!, a.Ids, a.Tfs)
                        : seg.Decode(p.Refs[si], a.Ids, a.Tfs);
                    if (n > 0)
                        nt = AccTerm(a.Ids, a.Tfs, n, seg.ChunkLenSpan(p.F), norms[p.F], p.W * (K1 + 1), tt, nt, touchMode,
                            0, slots, a.Excl, chunkDoc);
                }

                // Raise theta from chunks scored by this term before MaxInto clears s.Ts.
                if (nt > 0)
                {
                    double thresh = top.Kth;
                    double tierAdj = tier - 1e-4;
                    double prevKth = thresh;
                    for (int j = 0; j < nt; j++)
                    {
                        int c = tt[j];
                        ref Slot s = ref slots[c];
                        int d = (int)chunkDoc[c];
                        double r = (s.Mask != 0 ? ChunkRank(s, mk) : 0) + tierAdj + s.Ts + (boost != null ? boost[d] : 0);
                        if (r > thresh)
                        {
                            top.Add(d, r);
                            thresh = top.Kth;
                        }
                    }
                    if (thresh > prevKth)
                    {
                        shared?.Offer(si, top);
                        theta = Math.Max(Math.Max(theta, thresh), shared?.Kth ?? double.NegativeInfinity);
                    }
                    ng = MaxInto(slots, tt, nt, a.GTouched, ng, exactTerm);
                }
            }
            a.NTouched = AddGroup(slots, a.GTouched, ng, a.Touched, a.NTouched, g.Bit, g.ExactBit);
        }
        finally
        {
            if (hasCand != null) Pool<bool>.Shared.Return(hasCand);
            if (fw0 != null) Pool<float>.Shared.Return(fw0);
            if (fw1 != null) Pool<float>.Shared.Return(fw1);
            if (skipBuf != null) Pool<bool>.Shared.Return(skipBuf);
        }
    }

    static void ResetTouched(Accum a)
    {
        var slots = a.Slots;
        for (int i = 0; i < a.NTouched; i++) slots[a.Touched[i]] = default;
        a.NTouched = 0;
    }

    static long GroupDf(Group g, int si)
    {
        long df = 0;
        foreach (var e in g.Entries) df += e.Refs[si].Df;
        return df;
    }

    /// <summary>
    /// MaxScore with the cheapest lists as the essential ones. Seeds = the j groups with the fewest
    /// postings (OR), the rest only score those chunks. A chunk outside the seeds matches at most the
    /// other groups, so ranks at most the sum of their bounds: once the k-th best seeded doc is above
    /// that, nothing else can enter the top k. Typical win: two stop words plus rarer words, where the
    /// plain loop would OR a stop word because few docs match the rare words. On failure the
    /// accumulators are reset and the caller proceeds as usual.
    /// </summary>
    static bool CheapSeeds(FrozenSegment seg, int si, Accum a, List<Hit> segTop, int limit, Masks mk,
        List<Group> groups, double[][] norms, double[] u, List<int> order, double floor)
    {
        var byDf = order.Select(g => (G: g, Df: GroupDf(groups[g], si))).OrderBy(x => x.Df).ToList();
        // One seed group = the AND of the groups with postings here: worth trying only if some group
        // has none (otherwise fewer than k docs match them all, or the fast path would have answered).
        int j0 = order.Count < groups.Count ? 1 : 2;
        for (int j = j0; j < byDf.Count; j++)
        {
            long seedDf = 0, restDf = 0;
            double rest = a.MaxBoost;
            for (int i = 0; i < byDf.Count; i++)
            {
                if (i < j) seedDf += byDf[i].Df;
                else
                {
                    restDf += byDf[i].Df;
                    rest += u[byDf[i].G];
                }
            }
            if (seedDf * CheapSeedRatio > restDf) return false;
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < j; i++)
            {
                var g = groups[byDf[i].G];
                EvalGroup(seg, si, a, g, g.Entries, norms, null, 0, 0);
            }
            int nCand = SortedCandidates(seg, a);
            if (Trace) Console.WriteLine($"      seeds: {nCand} cand {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F3}ms");
            double theta = floor, remAfter = rest;
            // Most expensive last: by then pruning has had every chance to shrink the candidates.
            for (int i = j; i < byDf.Count && nCand > 0; i++)
            {
                EvalMarked(seg, si, a, groups[byDf[i].G], norms, nCand);
                remAfter -= u[byDf[i].G];
                theta = Math.Max(theta, KthDocRank(a.Cand, nCand, a.Slots, seg.ChunkDoc, mk, limit, a.Boost));
                // Candidates can't reach theta with the remaining groups: drop (exact, theta is a lower bound).
                nCand = Prune(a.Cand, nCand, a.Slots, mk, remAfter - a.MaxBoost, theta - PruneMargin, seg.ChunkDoc, a.Boost);
                if (Trace) Console.WriteLine($"      g{byDf[i].G} df={byDf[i].Df}: {nCand} cand {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F3}ms");
            }
            bool ok = theta - PruneMargin > rest;
            if (Trace)
                Console.WriteLine($"    [{seg.Name}] cheap seeds j={j} seedDf={seedDf} restDf={restDf} ok={ok} cand={nCand} " +
                                  $"{Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F3}ms");
            if (ok)
            {
                PruneStats?.Invoke(seg.NumChunks, a.NTouched, nCand);
                Rescore(seg, si, a, segTop, limit, mk, groups, norms, nCand, floor);
                return true;
            }
            ResetTouched(a);
        }
        return false;
    }

    static readonly bool ByDf = Tuning.Get("DOCSEARCH_BYBOUND") != "1";

    /// <summary>Seeds are tried while (their postings) * this &lt;= (the other groups' postings).</summary>
    const int CheapSeedRatio = 4;

    /// <summary>Blocks (over all of a group's lists) decoded up front to seed the threshold.</summary>
    static readonly int SeedBlocks = int.TryParse(Tuning.Get("DOCSEARCH_SEEDBLOCKS"), out int sb) ? sb : 32;

    /// <summary>
    /// Lower bounds from a group's highest-bound blocks: a chunk there ranks at least its current
    /// partial rank + 1e6 (it matches the group) + this list's contribution. Scratch only: the
    /// accumulators are untouched. Raises the k-th best before any skipping decision.
    /// </summary>
    /// <summary>Adds x as h[n] to the min-heap h[0..n) (by V).</summary>
    static void SeedHeapUp(Span<(double V, int E, int B)> h, int n, (double V, int E, int B) x)
    {
        while (n > 0)
        {
            int p = (n - 1) >> 1;
            if (h[p].V <= x.V) break;
            h[n] = h[p];
            n = p;
        }
        h[n] = x;
    }

    /// <summary>Replaces the smallest of the min-heap h[0..n) with x.</summary>
    static void SeedHeapDown(Span<(double V, int E, int B)> h, int n, (double V, int E, int B) x)
    {
        int i = 0;
        while (true)
        {
            int c = 2 * i + 1;
            if (c >= n) break;
            if (c + 1 < n && h[c + 1].V < h[c].V) c++;
            if (x.V <= h[c].V) break;
            h[i] = h[c];
            i = c;
        }
        h[i] = x;
    }

    static void SeedFromBestBlocks(FrozenSegment seg, int si, Accum a, Group g, double[][] norms, Masks mk, TopDocs top)
    {
        // The group's SeedBlocks highest-bound blocks over all its lists (by weighted bound).
        var entries = g.Entries;
        // Kept as a min-heap on V while scanning, so common terms (tens of thousands of blocks) cost
        // no list of every block and no sort of it: that list was a large-object allocation per search.
        Span<(double V, int E, int B)> heap = SeedBlocks <= 64 ? stackalloc (double, int, int)[SeedBlocks] : new (double, int, int)[SeedBlocks];
        int nc = 0;
        var lbs = new ListBounds?[entries.Count];
        var wb = a.WinBoost;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            ref readonly TermRef r = ref e.Refs[si];
            // A typo term's score isn't a lower bound when the chunk also has a typo-free term.
            if (r.Df == 0 || e.Fuzzy) continue;
            var lb = lbs[i] = seg.Data.Bounds(r.Post, r.Df);
            double wk = e.W * (K1 + 1);
            var blk = lb.Block;
            if (wb != null)
            {
                var fIds = lb.FirstId;
                var lIds = lb.Last;
                for (int b = 0; b < blk.Length; b++)
                {
                    int w0 = (int)(fIds[b] >> 7), w1 = (int)(lIds[b] >> 7);
                    float mb = wb[w0];
                    for (int wi = w0 + 1; wi <= w1; wi++) if (wb[wi] > mb) mb = wb[wi];
                    double v = wk * blk[b] + mb;
                    if (nc < heap.Length) SeedHeapUp(heap, nc++, (v, i, b));
                    else if (nc > 0 && v > heap[0].V) SeedHeapDown(heap, nc, (v, i, b)); // nc 0: DOCSEARCH_SEEDBLOCKS=0
                }
            }
            else
            {
                for (int b = 0; b < blk.Length; b++)
                {
                    double v = wk * blk[b];
                    if (nc < heap.Length) SeedHeapUp(heap, nc++, (v, i, b));
                    else if (nc > 0 && v > heap[0].V) SeedHeapDown(heap, nc, (v, i, b)); // nc 0: DOCSEARCH_SEEDBLOCKS=0
                }
            }
        }
        var cands = heap[..nc];
        // Sum per (term, chunk) over the seeded blocks of the term's fields; max over terms.
        cands.Sort(static (x, y) => x.E.CompareTo(y.E));
        var sums = a.SeedSums;
        int ci = 0;
        while (ci < cands.Length)
        {
            string term = entries[cands[ci].E].Term;
            sums.Reset();
            for (; ci < cands.Length && entries[cands[ci].E].Term == term; ci++)
            {
                var e = entries[cands[ci].E];
                var lb = lbs[cands[ci].E]!;
                double wk = e.W * (K1 + 1);
                var lens = seg.ChunkLenSpan(e.F);
                var norm = norms[e.F];
                int cnt = lb.DecodeBlock(seg.Data.Buf, cands[ci].B, a.TmpA, a.TmpB);
                for (int k = 0; k < cnt; k++)
                {
                    int c = (int)a.TmpA[k];
                    double tf = a.TmpB[k];
                    sums.Add(c, wk * tf / (tf + norm[lens[c]]));
                }
            }
            for (int i = 0; i < sums.Count; i++)
            {
                var (c, v) = sums.At(i);
                int d = (int)seg.ChunkDoc[c];
                if (a.Excl[d] != 0) continue;
                double partial = a.Slots[c].Mask != 0 ? ChunkRank(a.Slots[c], mk) : 0;
                // Seeded terms are typo-free, so in dual mode the chunk also gets the group's typo-free tier.
                // 1e-4 below: float accumulation in the real kernels may round a little lower.
                top.Add(d, partial + 1e6 + (g.ExactBit != 0 ? 1e5 : 0) + v + (a.Boost != null ? a.Boost[d] : 0) - 1e-4);
            }
        }
    }

    /// <summary>Score candidates a.Cand[0..nCand) only: marks them, so dense lists can be decoded whole.</summary>
    static void EvalMarked(Segment seg, int si, Accum a, Group g, double[][] norms, int nCand)
    {
        var mark = a.Mark;
        var cand = a.Cand;
        for (int i = 0; i < nCand; i++) mark[cand[i]] = 1;
        EvalGroup(seg, si, a, g, g.Entries, norms, cand, nCand, 0, marked: true);
        for (int i = 0; i < nCand; i++) mark[cand[i]] = 0;
    }

    /// <summary>
    /// Blocks of a group's lists that can be skipped (per entry, indexed like the list's blocks).
    /// A group scores a chunk by its best term (fields summed), so a block of term t can be skipped if
    /// t's contribution there (this block's max + t's other fields in the same 128-chunk window) can't
    /// reach `budget` (= theta - margin - remaining groups' bounds - 1e6), and no chunk in it was
    /// scored by an earlier group. A chunk whose best term lost a block then ranks below theta; one
    /// whose best term was decoded gets the exact group contribution.
    /// </summary>
    static bool[][] SkipBlocks(FrozenSegment seg, int si, Accum a, Group g, double[] avgs, double budget, float[]? winBoost)
    {
        const int Shift = 7;
        budget -= 1e6 + (g.ExactBit != 0 ? 1e5 : 0);
        int nWin = (seg.NumChunks >> Shift) + 1;
        // Scratch from the pool (per-window arrays are large: one entry per 128 chunks, per list).
        var hasCand = Pool<bool>.Shared.Rent(nWin);
        Array.Clear(hasCand, 0, nWin);
        var rentedWin = new List<float[]>();
        for (int i = 0; i < a.NTouched; i++) hasCand[a.Touched[i] >> Shift] = true;
        var entries = g.Entries;
        var lbs = new ListBounds?[entries.Count];
        var cs = new double[entries.Count];
        var fwin = new float[entries.Count][];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            ref readonly TermRef r = ref e.Refs[si];
            if (r.Df == 0) continue;
            var lb = lbs[i] = seg.Data.Bounds(r.Post, r.Df);
            cs[i] = e.W * (K1 + 1) * Math.Max(1, avgs[e.F] / seg.Data.AvgRef(e.F)) * (1 + 1e-6);
            // Other fields of the same term need window maxima; single-field terms don't.
            bool shared = (i > 0 && entries[i - 1].Term == e.Term) || (i + 1 < entries.Count && entries[i + 1].Term == e.Term);
            if (!shared) continue;
            var fw = fwin[i] = Pool<float>.Shared.Rent(nWin);
            Array.Clear(fw, 0, nWin);
            rentedWin.Add(fw);
            for (int b = 0; b < lb.Block.Length; b++)
            {
                float m = lb.Block[b];
                for (int w = (int)(lb.FirstId[b] >> Shift), w1 = (int)(lb.Last[b] >> Shift); w <= w1; w++)
                    if (m > fw[w]) fw[w] = m;
            }
        }
        var res = new bool[entries.Count][];
        for (int i = 0; i < entries.Count; i++)
        {
            var lb = lbs[i];
            if (lb == null) continue;
            var skip = res[i] = new bool[lb.Block.Length];
            for (int b = 0; b < lb.Block.Length; b++)
            {
                double own = cs[i] * lb.Block[b] + 1e-3;
                if (own >= budget) continue;
                bool ok = true;
                for (int w = (int)(lb.FirstId[b] >> Shift), w1 = (int)(lb.Last[b] >> Shift); w <= w1 && ok; w++)
                {
                    if (hasCand[w])
                    {
                        ok = false;
                        break;
                    }
                    double other = 0;
                    for (int j = i - 1; j >= 0 && entries[j].Term == entries[i].Term; j--)
                        if (fwin[j] != null) other += cs[j] * fwin[j]![w];
                    for (int j = i + 1; j < entries.Count && entries[j].Term == entries[i].Term; j++)
                        if (fwin[j] != null) other += cs[j] * fwin[j]![w];
                    // A new chunk here also gets its doc's boost: at most the window's max.
                    ok = own + other + (winBoost != null ? winBoost[w] : 0) < budget;
                }
                skip[b] = ok;
            }
        }
        Pool<bool>.Shared.Return(hasCand);
        foreach (var fw in rentedWin) Pool<float>.Shared.Return(fw);
        return res;
    }

    /// <summary>The k best docs by (lower-bound) rank, deduplicated by doc.</summary>
    sealed class TopDocs(int k)
    {
        readonly int[] docs = new int[k];
        readonly double[] rk = new double[k];
        int cnt, minAt;

        public int Count => cnt;
        public int DocAt(int i) => docs[i];
        public double RankAt(int i) => rk[i];
        double min = double.NegativeInfinity;

        public double Kth => cnt == k ? min : double.NegativeInfinity;

        public void Add(int d, double r)
        {
            if (cnt == k && r <= min) return;
            int at = docs.AsSpan(0, cnt).IndexOf(d);
            if (at >= 0)
            {
                if (r <= rk[at]) return;
                rk[at] = r;
            }
            else if (cnt < k)
            {
                docs[cnt] = d;
                rk[cnt++] = r;
            }
            else
            {
                docs[minAt] = d;
                rk[minAt] = r;
            }
            if (cnt == k)
            {
                minAt = 0;
                for (int j = 1; j < k; j++)
                    if (rk[j] < rk[minAt]) minAt = j;
                min = rk[minAt];
            }
        }
    }

    /// <summary>
    /// Doc-rank lower bounds pooled from segments ranking in parallel (keys: doc ids offset per segment).
    /// Its k-th is at most the query's true k-th best doc, so it's a safe floor for every segment, as the
    /// sequential floor (k-th best of the segments already done) is.
    /// </summary>
    sealed class SharedTop
    {
        readonly TopDocs top;
        readonly int[] docBase;
        double kth = double.NegativeInfinity;

        public SharedTop(Segment[] segs, int k)
        {
            top = new TopDocs(k);
            docBase = new int[segs.Length];
            for (int i = 1; i < segs.Length; i++) docBase[i] = docBase[i - 1] + segs[i - 1].NumDocs;
        }

        public double Kth => Volatile.Read(ref kth);

        public void Offer(int si, TopDocs t)
        {
            lock (top)
            {
                for (int i = 0; i < t.Count; i++) top.Add(docBase[si] + t.DocAt(i), t.RankAt(i));
                Volatile.Write(ref kth, top.Kth);
            }
        }
    }

    /// <summary>Diagnostics hook: (segment chunks, chunks touched, candidates rescored).</summary>
    internal static Action<int, int, int>? PruneStats;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double ChunkRank(in Slot s, Masks mk) =>
        mk.Exact == 0
            ? BitOperations.PopCount(s.Mask & mk.Low) * 1e6 + s.Score
            : BitOperations.PopCount(s.Mask & mk.Low) * 1e6 + BitOperations.PopCount(s.Mask & mk.Exact) * 1e5 + s.Score;

    /// <summary>Touched chunks ranked at least `bound`, ascending (all of them when bound is -inf).</summary>
    static int SortedCandidatesAbove(Accum a, Masks mk, double bound, uint[] chunkDoc)
    {
        int k = 0;
        var t = a.Touched;
        var cand = a.Cand;
        if (double.IsNegativeInfinity(bound))
        {
            Array.Copy(t, cand, a.NTouched);
            k = a.NTouched;
        }
        else if (a.Boost is { } boost)
            for (int i = 0; i < a.NTouched; i++)
            {
                if (ChunkRank(a.Slots[t[i]], mk) + boost[chunkDoc[t[i]]] >= bound) cand[k++] = t[i];
            }
        else
            for (int i = 0; i < a.NTouched; i++)
                if (ChunkRank(a.Slots[t[i]], mk) >= bound) cand[k++] = t[i];
        Array.Sort(cand, 0, k);
        return k;
    }

    /// <summary>Keep candidates whose rank plus `rem` can still reach `theta`.</summary>
    static int Prune(int[] cand, int n, Slot[] slots, Masks mk, double rem, double theta, uint[]? chunkDoc = null, float[]? boost = null)
    {
        if (double.IsNegativeInfinity(theta)) return n;
        int k = 0;
        if (boost != null)
        {
            for (int i = 0; i < n; i++)
            {
                int c = cand[i];
                if (ChunkRank(slots[c], mk) + boost[chunkDoc![c]] + rem >= theta) cand[k++] = c;
            }
            return k;
        }
        for (int i = 0; i < n; i++)
        {
            int c = cand[i];
            if (ChunkRank(slots[c], mk) + rem >= theta) cand[k++] = c;
        }
        return k;
    }

    /// <summary>
    /// Lower bound of the k-th best doc rank among these chunks (a doc ranks by its best chunk; ranks
    /// only grow as groups are added): -inf when fewer than k docs. Keeps k distinct docs in a tiny
    /// array; most chunks are rejected by one compare.
    /// </summary>
    static double KthDocRank(int[] list, int n, Slot[] slots, uint[] chunkDoc, Masks mk, int k, float[]? boost = null)
    {
        if (n < k) return double.NegativeInfinity;
        Span<int> docs = k <= 128 ? stackalloc int[k] : new int[k];
        Span<double> rk = k <= 128 ? stackalloc double[k] : new double[k];
        int cnt = 0, minAt = 0;
        double min = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            int c = list[i];
            double r = ChunkRank(slots[c], mk);
            if (boost != null) r += boost[chunkDoc[c]];
            if (cnt == k && r <= min) continue;
            int d = (int)chunkDoc[c];
            int at = docs[..cnt].IndexOf(d);
            if (at >= 0)
            {
                if (r <= rk[at]) continue;
                rk[at] = r;
            }
            else if (cnt < k)
            {
                docs[cnt] = d;
                rk[cnt++] = r;
            }
            else
            {
                docs[minAt] = d;
                rk[minAt] = r;
            }
            if (cnt == k)
            {
                minAt = 0;
                for (int j = 1; j < k; j++)
                    if (rk[j] < rk[minAt]) minAt = j;
                min = rk[minAt];
            }
        }
        return cnt == k ? min : double.NegativeInfinity;
    }

    sealed record BoostSnap(IReadOnlyList<Boost> Boosts, int Docs, Column?[] Cols, float[]? B, float Max, float[]? Win);
    /// <summary>The latest boosts and the ones before, so searches still on the old settings don't evict the new ones.</summary>
    sealed class BoostBox { public BoostSnap? Snap, Prev; }
    /// <summary>
    /// Per segment data (shared by every view of a frozen segment): boosts, by the boosts they were built from, so a
    /// settings change that leaves the boosts alone (synonyms, pins, weights) doesn't rebuild them.
    /// </summary>
    static readonly ConditionalWeakTable<object, BoostBox> boostCache = new();

    /// <summary>
    /// Per doc static boost: the sum over the config's boosts of weight * ln(1 + v) (or weight * v) of the doc's first
    /// value of the boost's field; null when the config has none or no doc here has a boost.
    /// </summary>
    internal static (float[]? B, float Max) Boosts(Segment seg, SearchConfig cfg)
    {
        var (b, max, _) = BoostsWin(seg, cfg);
        return (b, max);
    }

    /// <summary>Also the max boost per 128-chunk window (SkipBlocks' granularity): blocks far from popular docs still skip.</summary>
    internal static (float[]? B, float Max, float[]? Win) BoostsWin(Segment seg, SearchConfig cfg)
    {
        var boosts = cfg.Boosts;
        if (boosts.Count == 0) return (null, 0, null);
        var box = boostCache.GetValue(seg is FrozenSegment fs ? fs.Data : seg, _ => new BoostBox());
        var snap = Volatile.Read(ref box.Snap);
        if (!Fits(snap, boosts, seg))
        {
            var prev = Volatile.Read(ref box.Prev);
            if (Fits(prev, boosts, seg)) snap = prev;
            else snap = null;
        }
        if (snap == null)
        {
            var cols = new Column?[boosts.Count];
            float[]? b = null;
            for (int i = 0; i < boosts.Count; i++)
            {
                var bo = boosts[i];
                var col = cols[i] = seg.ColumnDef(bo.Field);
                if (bo.Weight <= 0) continue;
                bool log = bo.Scale == BoostScale.Log;
                if (col != null)
                {
                    var cv = seg.ColumnValues(col).V;
                    for (int d = 0; d < seg.NumDocs; d++)
                    {
                        double v = cv[d];
                        if (!(v > 0)) continue; // also NaN: no value
                        (b ??= new float[seg.NumDocs])[d] += (float)(bo.Weight * (log ? Math.Log(1 + v) : v));
                    }
                }
                else if (seg.Facets.Fields.TryGetValue(bo.Field, out var f) && f.NumNumberDocs > 0)
                {
                    var docs = f.NDocs;
                    var start = f.NStart;
                    var nums = f.Nums;
                    for (int k = 0; k < docs.Length; k++)
                    {
                        double v = nums[start[k]];
                        if (!(v > 0) || docs[k] >= seg.NumDocs) continue;
                        (b ??= new float[seg.NumDocs])[docs[k]] += (float)(bo.Weight * (log ? Math.Log(1 + v) : v));
                    }
                }
            }
            float max = 0;
            if (b != null) foreach (float x in b) max = Math.Max(max, x);
            if (max == 0) b = null;
            float[]? win = null;
            if (b != null)
            {
                win = new float[(seg.NumChunks >> 7) + 1];
                var cd = seg.ChunkDoc;
                for (int c = 0; c < seg.NumChunks; c++)
                    if (b[cd[c]] > win[c >> 7]) win[c >> 7] = b[cd[c]];
            }
            snap = new BoostSnap(boosts, seg.NumDocs, cols, b, max, win);
            Volatile.Write(ref box.Prev, box.Snap);
            Volatile.Write(ref box.Snap, snap);
        }
        return (snap!.B, snap.Max, snap.Win);
    }

    /// <summary>Whether `snap` was built from these boosts, on the segment as it is now (docs, and the columns standing in for fields).</summary>
    static bool Fits(BoostSnap? snap, IReadOnlyList<Boost> boosts, Segment seg)
    {
        if (snap == null || snap.Docs != seg.NumDocs || snap.Boosts.Count != boosts.Count) return false;
        for (int i = 0; i < boosts.Count; i++)
        {
            if (!ReferenceEquals(snap.Boosts, boosts) && !snap.Boosts[i].Equals(boosts[i])) return false;
            // A column of a boost field's name stands in for the docs' own values (replaceable without re-posting docs).
            if (snap.Cols[i] != seg.ColumnDef(boosts[i].Field)) return false;
        }
        return true;
    }

    /// <summary>Build the boosts of `cfg` for these segments now, so no search waits for them after a settings change.</summary>
    internal static void WarmBoosts(IReadOnlyList<Segment> segs, SearchConfig cfg)
    {
        if (cfg.Boosts.Count == 0) return;
        Parallel.ForEach(segs, Threads.Options(), s => BoostsWin(s, cfg));
    }

    Accum Rent(int chunks, int maxDf)
    {
        int needC = Math.Max(1024, chunks), needDf = Math.Max(1024, maxDf);
        lock (pool)
        {
            // LIFO scan: pick the most recently used fitting Accum, drop undersized ones left over from growth.
            for (int i = pool.Count - 1; i >= 0; i--)
            {
                var a = pool[i];
                if (a.Capacity >= needC && a.DfCapacity >= needDf)
                {
                    pool.RemoveAt(i);
                    return a;
                }
            }
            pool.Clear();
        }
        // Size for the largest frozen segment without 25% slack (frozen segments don't grow); only pad a growing live segment.
        int maxFrozenC = 1024, maxFrozenDf = 1024;
        foreach (var s in Frozen)
        {
            if (s.NumChunks > maxFrozenC) maxFrozenC = s.NumChunks;
            if (s.Data.MaxDf > maxFrozenDf) maxFrozenDf = s.Data.MaxDf;
        }
        int capC = needC > maxFrozenC ? (int)(needC * 1.25) : maxFrozenC;
        int capDf = needDf > maxFrozenDf ? (int)(needDf * 1.25) : maxFrozenDf;
        return new Accum(capC, capDf);
    }

    /// <summary>Pooled per-query scratch: (sets, bytes).</summary>
    internal (int Count, long Bytes) AccumPool()
    {
        lock (pool) return (pool.Count, pool.Sum(a => (long)a.Capacity * (16 + 4 * 4 + 1) + (long)a.DfCapacity * 8));
    }

    void Return(Accum a)
    {
        lock (pool)
        {
            if (pool.Count < MaxAccumPool) pool.Add(a);
        }
    }

    /// <summary>A word whose best exact df reaches this is taken as spelled right: no typo candidates.</summary>
    const int FuzzySkipDf = 50;
    /// <summary>A typo candidate must be this many times more frequent than the word as typed.</summary>
    const int FuzzyRatio = 2;
    /// <summary>
    /// ...and from this many times it's offered as "did you mean". Ranking never trusts this: as-typed
    /// matches always stay above typo matches (rare names like "jeshua"/"joshua" look just like typos).
    /// </summary>
    const int ConfidentRatio = 20;
    /// <summary>
    /// Overwhelming 1-edit auto-correction ratio (with at most 3 exact title hits): e.g. "ipone" (24
    /// body typos) vs "iphone" (50,000 docs, 2,000x ratio) promotes the correction to the exact tier.
    /// </summary>
    const int AutoCorrectRatio = 200;
    const int MaxFuzzyTerms = 4;
    /// <summary>In prefix mode, how many completions of one near-prefix are considered.</summary>
    const int FuzzyScanCap = 4096;
    static readonly double[] FuzzyWeight = [1, 0.6, 0.4]; // by edit distance

    /// <summary>True when at least one typed word of `r` is eligible for fuzzy expansion (len &gt;= 4 and exact df &lt; FuzzySkipDf).</summary>
    static bool HasRareWord(SearchResult r, Segment[] segs)
    {
        foreach (var g in r.Groups)
        {
            if (g.Length == 0 || g[0].Length < 4) continue;
            string w = g[0];
            byte[] wb = Encoding.UTF8.GetBytes(w);
            int df = 0;
            foreach (var seg in segs)
            {
                seg.LookupBoth(w, wb, out var tr0, out var tr1);
                df += tr0.Df + tr1.Df;
                if (df >= FuzzySkipDf) break;
            }
            if (df < FuzzySkipDf) return true;
        }
        return false;
    }

    /// <summary>
    /// Typo candidates for one query word: 1 edit from 5 letters, 2 from 9 (adjacent swaps count once,
    /// first letter fixed). Only when the word as typed is rare (best exact df &lt; FuzzySkipDf), and only
    /// neighbours FuzzyRatio times more frequent than it, so correctly spelled queries are unchanged.
    /// For the last word (search-as-you-type) any prefix of a term may be the near match.
    /// </summary>
    List<string> FuzzyExpand(string word, bool isPrefix, string[] existing, Segment[] segs, Dictionary<string, double> mult,
        HashSet<string> confident, HashSet<string> autoCorrect, out string? correction)
    {
        correction = null;
        var vocab = Vocab!;
        int k = word.Length >= 9 ? 2 : word.Length >= 4 ? 1 : 0;
        if (k == 0) return [];
        // The word itself, not its completions: "recipie" is a prefix of "recipient" but meant "recipe".
        int exactDf = 0, exactTitleDf = 0;
        byte[] wb = Encoding.UTF8.GetBytes(word);
        foreach (var seg in segs)
        {
            seg.LookupBoth(word, wb, out var tr0, out var tr1);
            exactTitleDf += tr0.Df;
            exactDf += tr0.Df + tr1.Df;
        }
        if (exactDf >= FuzzySkipDf) return [];
        // Indices of the word itself / its completions, which are not typo candidates.
        var (xLo, xHi) = isPrefix ? vocab.PrefixRange(word) : vocab.IndexOf(word) is int wi and >= 0 ? (wi, wi + 1) : (0, 0);
        int minDf = Math.Max(2, FuzzyRatio * exactDf + 1);
        var extra = ExtraVocab;
        if ((extra == null || extra.Count == 0) && Live.NumDocs == 0)
        {
            // Fast path: committed index (no ExtraVocab, no LiveSegment). Keep top 4 at d=1 and top 8 at d=2
            // directly by (df desc, vocabIdx asc = ordinal) without Dictionary<int, int> or intermediate Term strings.
            var top1 = new int[MaxFuzzyTerms];
            var top1Df = new int[MaxFuzzyTerms];
            var top2 = new int[MaxFuzzyTerms * 2];
            var top2Df = new int[MaxFuzzyTerms * 2];
            int n1 = 0, n2 = 0;
            vocab.Fuzzy(word, k, isPrefix, (lo, hi, d) =>
            {
                if (d < 1 || d > 2) return;
                int end = Math.Min(hi, lo + FuzzyScanCap);
                int[] ids = d == 1 ? top1 : top2;
                int[] dfs = d == 1 ? top1Df : top2Df;
                int cap = ids.Length;
                int n = d == 1 ? n1 : n2;
                for (int i = lo; i < end; i++)
                {
                    int df = vocab.DfAt(i);
                    if (df < minDf || (i >= xLo && i < xHi)) continue;
                    if (n == cap && (df < dfs[cap - 1] || (df == dfs[cap - 1] && i >= ids[cap - 1]))) continue;
                    bool dup = false;
                    for (int j = 0; j < n; j++) if (ids[j] == i) { dup = true; break; }
                    if (dup) continue;
                    int p = n < cap ? n++ : cap - 1;
                    while (p > 0 && (dfs[p - 1] < df || (dfs[p - 1] == df && ids[p - 1] > i)))
                    {
                        ids[p] = ids[p - 1];
                        dfs[p] = dfs[p - 1];
                        p--;
                    }
                    ids[p] = i;
                    dfs[p] = df;
                }
                if (d == 1) n1 = n; else n2 = n;
            });
            var outList = new List<string>(MaxFuzzyTerms);
            bool CheckExisting(string t)
            {
                for (int j = 0; j < existing.Length; j++) if (existing[j] == t) return true;
                return false;
            }
            for (int j = 0; j < n1 && outList.Count < MaxFuzzyTerms; j++)
            {
                string t = vocab.Term(top1[j]);
                if (CheckExisting(t)) continue;
                int df = top1Df[j];
                if (df >= ConfidentRatio * Math.Max(exactDf, 1)) confident.Add(t);
                bool auto = exactTitleDf <= 3 && df >= AutoCorrectRatio * Math.Max(exactDf, 1);
                if (auto) autoCorrect.Add(t);
                mult[t] = (auto ? 0.95 : FuzzyWeight[1]) * (isPrefix ? 0.85 : 1);
                if (outList.Count == 0 && (exactDf == 0 || confident.Contains(t))) correction = t;
                outList.Add(t);
            }
            for (int j = 0; j < n2 && outList.Count < MaxFuzzyTerms; j++)
            {
                int id = top2[j];
                bool in1 = false;
                for (int u = 0; u < n1; u++) if (top1[u] == id) { in1 = true; break; }
                if (in1) continue;
                string t = vocab.Term(id);
                if (CheckExisting(t)) continue;
                int df = top2Df[j];
                if (df >= ConfidentRatio * Math.Max(exactDf, 1)) confident.Add(t);
                mult[t] = FuzzyWeight[2] * (isPrefix ? 0.85 : 1);
                if (outList.Count == 0 && (exactDf == 0 || confident.Contains(t))) correction = t;
                outList.Add(t);
            }
            return outList;
        }
        var best = new Dictionary<int, int>(); // vocab index -> distance
        vocab.Fuzzy(word, k, isPrefix, (lo, hi, d) =>
        {
            // The range's most frequent eligible terms (one term in whole-word mode).
            int n = 0;
            int end = Math.Min(hi, lo + FuzzyScanCap);
            Span<int> top = stackalloc int[MaxFuzzyTerms];
            for (int i = lo; i < end; i++)
            {
                int df = vocab.DfAt(i);
                if (df < minDf || (i >= xLo && i < xHi)) continue;
                if (n == top.Length && df <= vocab.DfAt(top[n - 1])) continue;
                int p = n < top.Length ? n++ : n - 1;
                while (p > 0 && vocab.DfAt(top[p - 1]) < df) { top[p] = top[p - 1]; p--; }
                top[p] = i;
            }
            for (int t = 0; t < n; t++)
                best[top[t]] = best.TryGetValue(top[t], out int bd) ? Math.Min(bd, d) : d;
        });
        var cands = new Dictionary<string, (int Dist, int Df)>();
        foreach (var (i, d) in best)
        {
            string t = vocab.Term(i);
            cands[t] = (d, vocab.DfAt(i) + (extra?.Df(t) ?? 0) + Live.Df(t));
        }
        if (extra != null && extra.Count > 0)
        {
            var (exLo, exHi) = isPrefix ? extra.PrefixRange(word) : extra.IndexOf(word) is int ei and >= 0 ? (ei, ei + 1) : (0, 0);
            var exBest = new Dictionary<int, int>();
            extra.Fuzzy(word, k, isPrefix, (lo, hi, d) =>
            {
                int n = 0;
                int end = Math.Min(hi, lo + FuzzyScanCap);
                Span<int> top = stackalloc int[MaxFuzzyTerms];
                for (int i = lo; i < end; i++)
                {
                    int df = extra.DfAt(i);
                    if (df < minDf || (i >= exLo && i < exHi)) continue;
                    if (n == top.Length && df <= extra.DfAt(top[n - 1])) continue;
                    int p = n < top.Length ? n++ : n - 1;
                    while (p > 0 && extra.DfAt(top[p - 1]) < df) { top[p] = top[p - 1]; p--; }
                    top[p] = i;
                }
                for (int t = 0; t < n; t++)
                    exBest[top[t]] = exBest.TryGetValue(top[t], out int bd) ? Math.Min(bd, d) : d;
            });
            foreach (var (i, d) in exBest)
            {
                string t = extra.Term(i);
                if (cands.TryGetValue(t, out var cur)) cands[t] = (Math.Min(cur.Dist, d), cur.Df);
                else cands[t] = (d, vocab.Df(t) + extra.DfAt(i) + Live.Df(t));
            }
        }
        var live = new Dictionary<string, (int Dist, int Df)>();
        Live.Fuzzy(word, k, isPrefix, (t, d, df) =>
            live[t] = live.TryGetValue(t, out var c) ? (Math.Min(c.Dist, d), c.Df + df) : (d, df));
        foreach (var (t, (d, df)) in live)
            cands[t] = cands.TryGetValue(t, out var c) ? (Math.Min(c.Dist, d), c.Df + df) : (d, df);
        var have = new HashSet<string>(existing);
        var picked = cands
            .Where(x => x.Value.Dist >= 1 && !have.Contains(x.Key) && x.Value.Df >= 2 && x.Value.Df > FuzzyRatio * exactDf)
            .OrderBy(x => x.Value.Dist).ThenByDescending(x => x.Value.Df).ThenBy(x => x.Key, StringComparer.Ordinal)
            .Take(MaxFuzzyTerms).ToList();
        foreach (var (t, (d, df)) in picked)
        {
            if (df >= ConfidentRatio * Math.Max(exactDf, 1)) confident.Add(t);
            bool auto = d == 1 && exactTitleDf <= 3 && df >= AutoCorrectRatio * Math.Max(exactDf, 1);
            if (auto) autoCorrect.Add(t);
            mult[t] = (auto ? 0.95 : FuzzyWeight[d]) * (isPrefix ? 0.85 : 1);
        }
        if (picked.Count > 0 && (exactDf == 0 || confident.Contains(picked[0].Key))) correction = picked[0].Key;
        return picked.Select(x => x.Key).ToList();
    }

    readonly ConcurrentDictionary<string, (string Left, string Right)?> compoundMemo = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string[]> inflectMemo = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string[]> joinMemo = new(StringComparer.Ordinal);

    string[] InflectionsInIndex(string word, Segment[] segs)
    {
        if (inflectMemo.TryGetValue(word, out var cached)) return cached;
        var buf = new List<string>(4);
        Morphology.Inflections(word, buf);
        List<string>? found = null;
        foreach (var v in buf)
        {
            if (v == word) continue;
            byte[] tb = Encoding.UTF8.GetBytes(v);
            long df = 0;
            for (int si = 0; si < segs.Length; si++)
            {
                segs[si].LookupBoth(v, tb, out var r0, out var r1);
                df += r0.Df + r1.Df;
                if (df > 0) break;
            }
            if (df > 0) (found ??= new List<string>(2)).Add(v);
        }
        var arr = found != null ? found.ToArray() : [];
        if (inflectMemo.Count >= 50_000) inflectMemo.Clear();
        inflectMemo[word] = arr;
        return arr;
    }

    string[] JoinedInIndex(string left, string right, Segment[] segs, double N)
    {
        if (!Morphology.CanJoinPair(left, right)) return [];
        string joined = left + right;
        if (joinMemo.TryGetValue(joined, out var cached)) return cached;
        int minTitle = N >= 5_000 ? 3 : 1;
        int minTotal = N >= 5_000 ? 10 : 1;
        List<string>? found = null;
        void Check(string cand)
        {
            byte[] tb = Encoding.UTF8.GetBytes(cand);
            long df0 = 0, df1 = 0;
            for (int si = 0; si < segs.Length; si++)
            {
                segs[si].LookupBoth(cand, tb, out var r0, out var r1);
                df0 += r0.Df;
                df1 += r1.Df;
            }
            if (df0 >= minTitle && df0 + df1 >= minTotal) (found ??= new List<string>(2)).Add(cand);
        }
        Check(joined);
        var buf = new List<string>(4);
        Morphology.Inflections(joined, buf);
        foreach (var ji in buf) Check(ji);
        var arr = found != null ? found.ToArray() : [];
        if (joinMemo.Count >= 50_000) joinMemo.Clear();
        joinMemo[joined] = arr;
        return arr;
    }

    /// <summary>
    /// Data-driven compound splitting: rewrites a query token like "airfryer", "usbc", "tshirt", "nonstick",
    /// "hairdryer", or "powerbank" into two tokens when the index's titles overwhelmingly use the two-word form
    /// with strong co-occurrence lift (prevents false splits like "carpet" -&gt; "car pet" or "whiteboard" -&gt; "white board").
    /// Compound joining in SearchPass then attaches the original joined token back onto both groups.
    /// </summary>
    string RewriteCompounds(string query, Segment[] segs, double N)
    {
        if (N <= 0 || query.Length < 4) return query;
        var toks = Tokenizer.Tokenize(query);
        if (toks.Count == 0 || toks.Count > 8) return query;
        List<string>? rewritten = null;
        for (int i = 0; i < toks.Count; i++)
        {
            string w = toks[i];
            if (w.Length >= 4 && Morphology.IsAsciiLetters(w) && !Morphology.IsStopWord(w)
                && TrySplitCompound(w, segs, N) is { } pair)
            {
                if (rewritten == null)
                {
                    rewritten = new List<string>(toks.Count + 2);
                    for (int j = 0; j < i; j++) rewritten.Add(toks[j]);
                }
                rewritten.Add(pair.Left);
                rewritten.Add(pair.Right);
            }
            else rewritten?.Add(w);
        }
        if (rewritten == null) return query;
        bool trailSpace = !Tokenizer.EndsWithWordChar(query);
        return string.Join(' ', rewritten) + (trailSpace ? " " : "");
    }

    (string Left, string Right)? TrySplitCompound(string word, Segment[] segs, double N)
    {
        if (compoundMemo.TryGetValue(word, out var cached)) return cached;
        var result = FindCompoundSplit(word, segs, N);
        if (compoundMemo.Count >= 20_000) compoundMemo.Clear();
        compoundMemo[word] = result;
        return result;
    }

    static (string Left, string Right)? FindCompoundSplit(string word, Segment[] segs, double N)
    {
        long TitleDf(string t)
        {
            byte[] tb = Encoding.UTF8.GetBytes(t);
            long df = 0;
            for (int si = 0; si < segs.Length; si++)
                if (segs[si].Lookup(Fmt.FTitle, t, tb, out var tr)) df += tr.Df;
            return df;
        }
        long wordDf0 = TitleDf(word);
        long minHalfDf = N >= 50_000 ? 10 : N >= 5_000 ? 3 : 2;
        long minCooccur = Math.Max(N >= 50_000 ? 20 : N >= 5_000 ? 5 : 2, wordDf0);
        double minLift = N >= 50_000 ? 8.0 : 2.0;

        (string Left, string Right)? best = null;
        long bestCo = 0;
        for (int k = 1; k < word.Length; k++)
        {
            string left = word[..k], right = word[k..];
            if (!Morphology.CanSplitPair(left, right)) continue;
            long dfL = TitleDf(left);
            if (dfL < minHalfDf || dfL <= wordDf0) continue;
            long dfR = TitleDf(right);
            if (dfR < minHalfDf || dfR <= wordDf0) continue;
            long co = TitleCooccur(left, right, segs);
            if (co < minCooccur) continue;
            // PMI lift: observed title co-occurrence must beat random expectation by at least minLift.
            if (co * N < minLift * dfL * dfR) continue;
            if (co > bestCo)
            {
                bestCo = co;
                best = (left, right);
            }
        }
        return best;
    }

    /// <summary>Number of chunks whose title contains both `left` and `right` (fast sorted postings intersection).</summary>
    static long TitleCooccur(string left, string right, Segment[] segs)
    {
        byte[] lb = Encoding.UTF8.GetBytes(left), rb = Encoding.UTF8.GetBytes(right);
        long total = 0;
        for (int si = 0; si < segs.Length; si++)
        {
            var seg = segs[si];
            if (!seg.Lookup(Fmt.FTitle, left, lb, out var rL) || rL.Df == 0) continue;
            if (!seg.Lookup(Fmt.FTitle, right, rb, out var rR) || rR.Df == 0) continue;
            if (rL.Df > rR.Df) (rL, rR) = (rR, rL);
            var idsL = Pool<uint>.Shared.Rent(rL.Df);
            var tfsL = Pool<uint>.Shared.Rent(rL.Df);
            uint[]? idsR = null, tfsR = null;
            try
            {
                int nL = seg.Decode(rL, idsL, tfsL);
                if (seg is FrozenSegment fs && fs.Data.Dense(rR.Post) is { } dl)
                {
                    var bits = dl.Bits;
                    for (int i = 0; i < nL; i++)
                    {
                        uint c = idsL[i];
                        if ((bits[c >> 6] >> (int)(c & 63) & 1UL) != 0) total++;
                    }
                }
                else
                {
                    idsR = Pool<uint>.Shared.Rent(rR.Df);
                    tfsR = Pool<uint>.Shared.Rent(rR.Df);
                    int nR = seg.Decode(rR, idsR, tfsR);
                    int i = 0, j = 0;
                    while (i < nL && j < nR)
                    {
                        uint a = idsL[i], b = idsR[j];
                        if (a == b) { total++; i++; j++; }
                        else if (a < b) i++;
                        else j++;
                    }
                }
            }
            finally
            {
                Pool<uint>.Shared.Return(idsL);
                Pool<uint>.Shared.Return(tfsL);
                if (idsR != null) Pool<uint>.Shared.Return(idsR);
                if (tfsR != null) Pool<uint>.Shared.Return(tfsR);
            }
        }
        return total;
    }

    /// <summary>
    /// The prefix itself plus the max - 1 other terms starting with it with the highest df (both
    /// fields, all segments; ties by ordinal), exactly, however the index is split into segments.
    /// Each segment lists only its own top k per field, so a sum over the lists can come up short:
    /// candidates get exact sums (looked up where a full list left them out), and k grows until no
    /// unlisted term could still make the cut. Memoized until the next change.
    /// </summary>
    string[] ExpandPrefix(string prefix, int max, Segment[] segs)
    {
        string key = max + ":" + prefix;
        if (expandMemo.TryGetValue(key, out var memo)) return memo;
        var r = ExpandPrefixExact(prefix, max, segs);
        if (expandMemo.Count >= 50_000) expandMemo.Clear();
        expandMemo[key] = r;
        return r;
    }

    readonly ConcurrentDictionary<string, string[]> expandMemo = new();
    /// <summary>Index-wide facet value ids for multi-segment counting (see FacetGlobals).</summary>
    readonly FacetGlobals facetGlobals = new();

    /// <summary>Map facet values index-wide now (see FacetGlobals.Warm).</summary>
    public int WarmFacets()
    {
        if (ThreadLimit <= 0) return WarmFacetsCore();
        int prev = Threads.Enter(ThreadLimit);
        try
        {
            return WarmFacetsCore();
        }
        finally
        {
            Threads.Exit(prev);
        }
    }

    int WarmFacetsCore()
    {
        Segment[] segs;
        var pinned = new List<SegmentData>();
        Lock.EnterReadLock();
        try
        {
            segs = Segments.ToArray();
            foreach (var s in segs)
                if (s is FrozenSegment fs && fs.Data.TryAddRef()) pinned.Add(fs.Data);
        }
        finally { Lock.ExitReadLock(); }
        try
        {
            return facetGlobals.Warm(segs);
        }
        finally
        {
            foreach (var d in pinned) d.Release();
        }
    }

    static string[] ExpandPrefixExact(string prefix, int max, Segment[] segs)
    {
        byte[] pb = Encoding.UTF8.GetBytes(prefix);
        int m = max - 1;
        if (m <= 0) return [prefix];
        for (int k = max; ; k *= 4)
        {
            // Per (segment, field) list: full lists may have left terms out (each such term's df
            // there is at most the list's last df); a list that isn't full is complete.
            var partial = new Dictionary<string, long>(StringComparer.Ordinal);
            var full = new List<(Segment Seg, int F, HashSet<string> Names, int MinDf)>();
            long unseen = 0;
            foreach (var s in segs)
                foreach (int f in (ReadOnlySpan<int>)[Fmt.FText, Fmt.FTitle])
                {
                    var l = s.PrefixTerms(f, prefix, pb, k);
                    foreach (var (t, df) in l) partial[t] = partial.GetValueOrDefault(t) + df;
                    if (l.Count >= k)
                    {
                        int min = l[^1].Df;
                        unseen += min;
                        full.Add((s, f, new HashSet<string>(l.Select(x => x.Term), StringComparer.Ordinal), min));
                    }
                }
            partial.Remove(prefix);
            // Bounds per candidate: lower = listed sum, upper = plus every full list's minimum it's missing from.
            var cand = new List<(string T, long Lo, long Hi)>(partial.Count);
            foreach (var (t, lo) in partial)
            {
                long hi = lo;
                foreach (var fl in full) if (!fl.Names.Contains(t)) hi += fl.MinDf;
                cand.Add((t, lo, hi));
            }
            long cut = cand.Count >= m ? cand.Select(c => c.Lo).OrderDescending().ElementAt(m - 1) : long.MinValue;
            var exact = new List<(string T, long Df)>();
            foreach (var (t, lo, hi) in cand)
            {
                if (hi < cut) continue; // m others are known to have at least `cut`
                long sum = lo;
                if (hi > lo)
                {
                    byte[] tb = Encoding.UTF8.GetBytes(t);
                    foreach (var fl in full)
                        if (!fl.Names.Contains(t) && fl.Seg.Lookup(fl.F, t, tb, out var tr)) sum += tr.Df;
                }
                exact.Add((t, sum));
            }
            exact.Sort((a, b) => a.Df != b.Df ? b.Df.CompareTo(a.Df) : string.CompareOrdinal(a.T, b.T));
            // An unlisted term has at most `unseen`: done when that's strictly below the cut (a tie
            // could still win on ordinal), or when nothing was left out.
            if (unseen == 0 || (exact.Count >= m && exact[m - 1].Df > unseen))
                return [prefix, .. exact.Take(m).Select(x => x.T)];
        }
    }

    /// <summary>
    /// Score one word group into the accumulators. Without cand: touch mode (chunks added as they
    /// match). With cand (sorted): filter mode, only those chunks are scored. A multi-term group
    /// (prefix expansions) scores each chunk by its best term.
    /// </summary>
    static void EvalGroup(Segment seg, int si, Accum a, Group g, List<Entry> entries, double[][] norms,
        int[]? cand, int nCand, uint need, bool sparse = false, bool[][]? skipBlocks = null, bool marked = false)
    {
        uint bit = g.Bit;
        int touchMode = a.ExclAny ? SkipDeleted : SkipNone;
        if (cand == null && seg is FrozenSegment fsWin && entries.Count > 1 && Window > 0 && seg.NumChunks >= 2 * Window)
        {
            long postings = 0;
            foreach (var e in entries) postings += e.Refs[si].Df;
            if (postings >= WindowMinPostings)
            {
                EvalGroupWindowed(fsWin, si, a, g, entries, norms, touchMode, skipBlocks);
                return;
            }
        }
        if (!g.Multi)
        {
            int nt = a.NTouched;
            for (int ei = 0; ei < entries.Count; ei++)
            {
                var p = entries[ei];
                int n = Decode(seg, si, a, p, cand, nCand, touchMode, sparse, skipBlocks?[ei], marked, out int mode);
                nt = AccSingle(a.Ids, a.Tfs, n, seg.ChunkLenSpan(p.F), norms[p.F], p.W * (K1 + 1), bit | g.ExactBit, a.Slots, a.Touched,
                    nt, mode, need, mode == SkipNonMarked ? a.Mark : a.Excl, seg.ChunkDoc);
            }
            a.NTouched = nt;
            return;
        }
        int ng = 0;
        for (int i = 0; i < entries.Count;)
        {
            string term = entries[i].Term;
            bool exactTerm = g.ExactBit != 0 && !entries[i].Fuzzy;
            int nt = 0;
            for (; i < entries.Count && entries[i].Term == term; i++)
            {
                var p = entries[i];
                int n = Decode(seg, si, a, p, cand, nCand, touchMode, sparse, skipBlocks?[i], marked, out int mode);
                nt = AccTerm(a.Ids, a.Tfs, n, seg.ChunkLenSpan(p.F), norms[p.F], p.W * (K1 + 1), a.TTouched, nt, mode,
                    need, a.Slots, mode == SkipNonMarked ? a.Mark : a.Excl, seg.ChunkDoc);
            }
            ng = MaxInto(a.Slots, a.TTouched, nt, a.GTouched, ng, exactTerm);
        }
        a.NTouched = AddGroup(a.Slots, a.GTouched, ng, a.Touched, a.NTouched, bit, g.ExactBit);
    }

    /// <summary>
    /// Chunks per window of EvalGroupWindowed (16 bytes of Slot each: 16k = 256KB, an L2's worth).
    /// DOCSEARCH_WINDOW=0 turns windowing off.
    /// </summary>
    static readonly int Window = int.TryParse(Tuning.Get("DOCSEARCH_WINDOW"), out int wnd) ? wnd : 16384;
    static readonly long WindowMinPostings = long.TryParse(Tuning.Get("DOCSEARCH_WINDOW_MIN"), out long wmp) ? wmp : 32768;

    /// <summary>
    /// EvalGroup without candidates, cache-friendly and zero-buffer: streams postings blocks one 128-posting
    /// block at a time directly into L1-resident a.TmpA/a.TmpB as chunk windows of 16k advance (slots stay
    /// in L2 while all lists pass through the window). Only a 128-element carry-over per list is needed for
    /// blocks straddling a window edge — no multi-MB decoded list copies. Float ops run in the exact same
    /// order as EvalGroup, so scores are bit-identical.
    /// </summary>
    static void EvalGroupWindowed(FrozenSegment seg, int si, Accum a, Group g, List<Entry> entries, double[][] norms,
        int touchMode, bool[][]? skipBlocks)
    {
        int ne = entries.Count;
        var buf = seg.Data.Buf;
        var carryIds = Pool<uint>.Shared.Rent(ne * Postings.Block);
        var carryTfs = Pool<uint>.Shared.Rent(ne * Postings.Block);
        Span<int> curBlk = ne <= 64 ? stackalloc int[ne] : new int[ne];
        Span<int> nBlks = ne <= 64 ? stackalloc int[ne] : new int[ne];
        Span<int> carryPos = ne <= 64 ? stackalloc int[ne] : new int[ne];
        Span<int> carryLen = ne <= 64 ? stackalloc int[ne] : new int[ne];
        curBlk.Clear();
        carryPos.Clear();
        carryLen.Clear();
        for (int i = 0; i < ne; i++)
        {
            int df = entries[i].Refs[si].Df;
            nBlks[i] = df > 0 ? Postings.Blocks(df) : 0;
        }
        try
        {
            int nt = a.NTouched, ng = 0;
            uint bitFull = g.Bit | g.ExactBit;
            for (int lo = 0; lo < seg.NumChunks; lo += Window)
            {
                uint hi = (uint)Math.Min(seg.NumChunks, lo + Window);
                if (!g.Multi)
                {
                    for (int i = 0; i < ne; i++)
                    {
                        int nb = nBlks[i];
                        if (nb == 0) continue;
                        var p = entries[i];
                        ref readonly TermRef r = ref p.Refs[si];
                        var lens = seg.ChunkLenSpan(p.F);
                        var norm = norms[p.F];
                        double wk = p.W * (K1 + 1);
                        int cBase = i * Postings.Block;
                        int cp = carryPos[i], cl = carryLen[i];
                        if (cp < cl)
                        {
                            int ce = cp;
                            while (ce < cl && carryIds[cBase + ce] < hi) ce++;
                            if (ce > cp)
                                nt = AccSingle(carryIds, carryTfs, cBase + ce, lens, norm, wk, bitFull, a.Slots, a.Touched, nt, touchMode, 0, a.Excl, seg.ChunkDoc, cBase + cp);
                            carryPos[i] = ce;
                            if (ce < cl) continue;
                        }
                        var sk = skipBlocks?[i];
                        while (curBlk[i] < nb)
                        {
                            int b = curBlk[i];
                            if (sk != null && sk[b]) { curBlk[i] = b + 1; continue; }
                            if (b > 0 && Postings.LastIdOf(buf, r.Post, b - 1) >= hi) break;
                            curBlk[i] = b + 1;
                            int cnt = Postings.DecodeBlock(buf, r.Post, r.Df, b, a.TmpA, a.TmpB);
                            if (a.TmpA[cnt - 1] < hi)
                                nt = AccSingle(a.TmpA, a.TmpB, cnt, lens, norm, wk, bitFull, a.Slots, a.Touched, nt, touchMode, 0, a.Excl, seg.ChunkDoc);
                            else
                            {
                                int s = 0;
                                while (s < cnt && a.TmpA[s] < hi) s++;
                                if (s > 0)
                                    nt = AccSingle(a.TmpA, a.TmpB, s, lens, norm, wk, bitFull, a.Slots, a.Touched, nt, touchMode, 0, a.Excl, seg.ChunkDoc);
                                int rem = cnt - s;
                                Array.Copy(a.TmpA, s, carryIds, cBase, rem);
                                Array.Copy(a.TmpB, s, carryTfs, cBase, rem);
                                carryPos[i] = 0;
                                carryLen[i] = rem;
                                break;
                            }
                        }
                    }
                    continue;
                }
                for (int i = 0; i < ne;)
                {
                    string term = entries[i].Term;
                    bool exactTerm = g.ExactBit != 0 && !entries[i].Fuzzy;
                    int tn = 0;
                    for (; i < ne && entries[i].Term == term; i++)
                    {
                        int nb = nBlks[i];
                        if (nb == 0) continue;
                        var p = entries[i];
                        ref readonly TermRef r = ref p.Refs[si];
                        var lens = seg.ChunkLenSpan(p.F);
                        var norm = norms[p.F];
                        double wk = p.W * (K1 + 1);
                        int cBase = i * Postings.Block;
                        int cp = carryPos[i], cl = carryLen[i];
                        if (cp < cl)
                        {
                            int ce = cp;
                            while (ce < cl && carryIds[cBase + ce] < hi) ce++;
                            if (ce > cp)
                                tn = AccTerm(carryIds, carryTfs, cBase + ce, lens, norm, wk, a.TTouched, tn, touchMode, 0, a.Slots, a.Excl, seg.ChunkDoc, cBase + cp);
                            carryPos[i] = ce;
                            if (ce < cl) continue;
                        }
                        var sk = skipBlocks?[i];
                        while (curBlk[i] < nb)
                        {
                            int b = curBlk[i];
                            if (sk != null && sk[b]) { curBlk[i] = b + 1; continue; }
                            if (b > 0 && Postings.LastIdOf(buf, r.Post, b - 1) >= hi) break;
                            curBlk[i] = b + 1;
                            int cnt = Postings.DecodeBlock(buf, r.Post, r.Df, b, a.TmpA, a.TmpB);
                            if (a.TmpA[cnt - 1] < hi)
                                tn = AccTerm(a.TmpA, a.TmpB, cnt, lens, norm, wk, a.TTouched, tn, touchMode, 0, a.Slots, a.Excl, seg.ChunkDoc);
                            else
                            {
                                int s = 0;
                                while (s < cnt && a.TmpA[s] < hi) s++;
                                if (s > 0)
                                    tn = AccTerm(a.TmpA, a.TmpB, s, lens, norm, wk, a.TTouched, tn, touchMode, 0, a.Slots, a.Excl, seg.ChunkDoc);
                                int rem = cnt - s;
                                Array.Copy(a.TmpA, s, carryIds, cBase, rem);
                                Array.Copy(a.TmpB, s, carryTfs, cBase, rem);
                                carryPos[i] = 0;
                                carryLen[i] = rem;
                                break;
                            }
                        }
                    }
                    ng = MaxInto(a.Slots, a.TTouched, tn, a.GTouched, ng, exactTerm);
                }
            }
            if (g.Multi) a.NTouched = AddGroup(a.Slots, a.GTouched, ng, a.Touched, a.NTouched, g.Bit, g.ExactBit);
            else a.NTouched = nt;
        }
        finally
        {
            Pool<uint>.Shared.Return(carryIds);
            Pool<uint>.Shared.Return(carryTfs);
        }
    }

    /// <summary>Decode one entry's postings in this segment; picks the skip mode for the kernel.</summary>
    static int Decode(Segment seg, int si, Accum a, Entry p, int[]? cand, int nCand, int touchMode, bool sparse,
        bool[]? skipBlock, bool marked, out int mode)
    {
        ref readonly TermRef r = ref p.Refs[si];
        if (r.Df == 0)
        {
            mode = SkipNone;
            return 0;
        }
        if (cand == null)
        {
            mode = touchMode;
            if (skipBlock != null && seg is FrozenSegment fs)
                return Postings.DecodeSkipping(fs.Data.Buf, r.Post, r.Df, skipBlock, a.Ids, a.Tfs);
            return seg.Decode(r, a.Ids, a.Tfs);
        }
        // A very common term: probe its bitmap per candidate instead of decoding the list.
        if (seg is FrozenSegment ds && nCand < r.Df && ds.Data.Dense(r.Post) is { } dl)
        {
            mode = SkipNone;
            return dl.Probe(cand, nCand, a.Ids, a.Tfs);
        }
        // Dense candidates: decode all and test the mask; sparse: skip blocks without candidates.
        if (marked && seg is FrozenSegment mf && (long)nCand * 64 >= r.Df)
        {
            // Only candidates come out (already live), so the kernel keeps every posting.
            mode = SkipNone;
            return Postings.DecodeMarked(mf.Data.Buf, r.Post, r.Df, a.Mark, a.Ids, a.Tfs);
        }
        if (!sparse && (long)nCand * 64 >= r.Df)
        {
            mode = marked ? SkipNonMarked : SkipNonCand;
            return seg.Decode(r, a.Ids, a.Tfs);
        }
        mode = SkipNone;
        return seg.DecodeFiltered(r, cand, nCand, a.Ids, a.Tfs, a.TmpA, a.TmpB);
    }

    struct RawHit
    {
        public double Rank;
        public float Score, Boost;
        public int Matched, Exact, Chunk;
    }

    /// <summary>
    /// Best chunk per doc, merged straight into a value-type top-k buffer in one pass (allocating Hit
    /// objects only for the surviving top-k); resets the accumulators. Returns the number of docs matching every group.
    /// </summary>
    static int Collect(Segment seg, Accum a, List<Hit> top, int limit, Masks mk, bool onlyFull, int[]? full, int nFull,
        double floor = double.NegativeInfinity, DistinctRun? distinct = null, int si = 0, int stagePerGroup = 1)
    {
        if (distinct != null) return CollectDistinct(seg, si, a, top, limit, mk, onlyFull, full, nFull, distinct, stagePerGroup);
        int n = full != null ? nFull : SortedCandidates(seg, a);
        var list = full ?? a.Cand;
        var chunkDoc = seg.ChunkDoc;
        var slots = a.Slots;
        var boost = a.Boost;
        uint fullMask = mk.Full, low = mk.Low, exactBits = mk.Exact;
        Span<RawHit> buf = limit <= 128 ? stackalloc RawHit[Math.Max(1, limit)] : new RawHit[limit];
        int cnt = 0;
        double minRank = limit > 0 ? -1 : double.PositiveInfinity;
        int curDoc = -1, bestC = 0, total = 0;
        double bestR = 0;
        for (int i = 0; i < n; i++)
        {
            int c = list[i];
            int d = (int)chunkDoc[c];
            if (d != curDoc)
            {
                if (bestR > 0)
                {
                    double rank = boost != null ? bestR + boost[curDoc] : bestR;
                    ref Slot sPrev = ref slots[bestC];
                    if ((sPrev.Mask & low) == fullMask) total++;
                    if (rank > minRank && rank >= floor)
                    {
                        int at = cnt;
                        while (at > 0 && buf[at - 1].Rank < rank) at--;
                        if (cnt < limit) cnt++;
                        for (int j = cnt - 1; j > at; j--) buf[j] = buf[j - 1];
                        buf[at] = new RawHit
                        {
                            Rank = rank, Score = sPrev.Score, Boost = boost != null ? boost[curDoc] : 0,
                            Matched = BitOperations.PopCount(sPrev.Mask & low),
                            Exact = BitOperations.PopCount(sPrev.Mask & exactBits),
                            Chunk = bestC,
                        };
                        if (cnt == limit) minRank = buf[limit - 1].Rank;
                    }
                }
                curDoc = d;
                bestR = 0;
            }
            ref Slot s = ref slots[c];
            if (onlyFull && (s.Mask & low) != fullMask) continue;
            double r = BitOperations.PopCount(s.Mask & low) * 1e6 + BitOperations.PopCount(s.Mask & exactBits) * 1e5 + s.Score;
            if (r > bestR)
            {
                bestR = r;
                bestC = c;
            }
        }
        if (bestR > 0)
        {
            double rank = boost != null ? bestR + boost[curDoc] : bestR;
            ref Slot sPrev = ref slots[bestC];
            if ((sPrev.Mask & low) == fullMask) total++;
            if (rank > minRank && rank >= floor)
            {
                int at = cnt;
                while (at > 0 && buf[at - 1].Rank < rank) at--;
                if (cnt < limit) cnt++;
                for (int j = cnt - 1; j > at; j--) buf[j] = buf[j - 1];
                buf[at] = new RawHit
                {
                    Rank = rank, Score = sPrev.Score, Boost = boost != null ? boost[curDoc] : 0,
                    Matched = BitOperations.PopCount(sPrev.Mask & low),
                    Exact = BitOperations.PopCount(sPrev.Mask & exactBits),
                    Chunk = bestC,
                };
            }
        }
        if (cnt > 0)
        {
            bool empty = top.Count == 0;
            if (top.Capacity < top.Count + cnt) top.Capacity = Math.Min(limit, top.Count + cnt);
            for (int i = 0; i < cnt; i++)
            {
                ref RawHit rh = ref buf[i];
                var h = new Hit
                {
                    Score = rh.Score, Matched = rh.Matched, Exact = rh.Exact,
                    Typos = exactBits != 0 ? rh.Matched - rh.Exact : 0,
                    Seg = seg, Chunk = rh.Chunk, Boost = rh.Boost,
                };
                if (empty) top.Add(h);
                else InsertSorted(top, h, limit);
            }
        }
        var touched = a.Touched;
        for (int i = 0; i < a.NTouched; i++) slots[touched[i]] = default;
        a.NTouched = 0;
        return total;
    }

    static int CollectDistinct(Segment seg, int si, Accum a, List<Hit> top, int cap, Masks mk, bool onlyFull, int[]? full, int nFull,
        DistinctRun distinct, int perGroup)
    {
        int n = full != null ? nFull : SortedCandidates(seg, a);
        var list = full ?? a.Cand;
        var chunkDoc = seg.ChunkDoc;
        var slots = a.Slots;
        var boost = a.Boost;
        uint fullMask = mk.Full, low = mk.Low, exactBits = mk.Exact;
        var localG = distinct.LocalGroupArray(si);
        int localNv = distinct.LocalNumValues(si);
        bool useFlatLocal = localG != null && localNv > 0 && localNv <= DistinctRun.FlatCountLimit;
        int[]? localFlat = useFlatLocal ? ArrayPool<int>.Shared.Rent(localNv) : null;
        int[]? localTouched = useFlatLocal ? ArrayPool<int>.Shared.Rent(Math.Min(localNv, 1024)) : null;
        int localTouchedN = 0;
        if (localFlat != null) localFlat.AsSpan(0, localNv).Clear();
        var localCounts = localG != null && !useFlatLocal ? new Dictionary<int, int>() : null;
        int localSingletons = 0;
        var dq = new DistinctRankTopK<RawHit>(cap, perGroup);
        double minRank = cap > 0 ? -1 : double.PositiveInfinity;
        int curDoc = -1, bestC = 0, total = 0;
        double bestR = 0;

        try
        {
            for (int i = 0; i <= n; i++)
            {
                int c = i < n ? list[i] : 0;
                int d = i < n ? (int)chunkDoc[c] : -1;
                if (d != curDoc)
                {
                    if (bestR > 0)
                    {
                        double rank = boost != null ? bestR + boost[curDoc] : bestR;
                        ref Slot sPrev = ref slots[bestC];
                        int lv = localG != null && (uint)curDoc < (uint)localG.Length ? localG[curDoc] : -1;
                        if ((sPrev.Mask & low) == fullMask)
                        {
                            total++;
                            if (lv < 0) localSingletons++;
                            else if (localFlat != null)
                            {
                                if (localFlat[lv] == 0)
                                {
                                    if (localTouchedN == localTouched!.Length)
                                    {
                                        var nt = ArrayPool<int>.Shared.Rent(Math.Min(localNv, localTouched.Length * 2));
                                        Array.Copy(localTouched, nt, localTouchedN);
                                        ArrayPool<int>.Shared.Return(localTouched);
                                        localTouched = nt;
                                    }
                                    localTouched[localTouchedN++] = lv;
                                }
                                localFlat[lv]++;
                            }
                            else localCounts![lv] = localCounts.GetValueOrDefault(lv) + 1;
                        }
                        if (rank > minRank)
                        {
                            var rh = new RawHit
                            {
                                Rank = rank, Score = sPrev.Score, Boost = boost != null ? boost[curDoc] : 0,
                                Matched = BitOperations.PopCount(sPrev.Mask & low),
                                Exact = BitOperations.PopCount(sPrev.Mask & exactBits),
                                Chunk = bestC,
                            };
                            long key = lv >= 0 ? lv : -(long)curDoc - 1;
                            dq.Offer(in rh, rank, key);
                            if (dq.IsFull) minRank = dq.WorstRank;
                        }
                    }
                    if (i == n) break;
                    curDoc = d;
                    bestR = 0;
                }
                ref Slot s = ref slots[c];
                if (onlyFull && (s.Mask & low) != fullMask) continue;
                double r = BitOperations.PopCount(s.Mask & low) * 1e6 + BitOperations.PopCount(s.Mask & exactBits) * 1e5 + s.Score;
                if (r > bestR)
                {
                    bestR = r;
                    bestC = c;
                }
            }
            if (localFlat != null) distinct.MergeSegmentCountsFlat(si, localFlat, localTouched!, localTouchedN, localSingletons);
            else distinct.MergeSegmentCounts(si, localCounts, localSingletons);
        }
        finally
        {
            if (localFlat != null) ArrayPool<int>.Shared.Return(localFlat);
            if (localTouched != null) ArrayPool<int>.Shared.Return(localTouched);
        }
        int kept = dq.Count;
        if (top.Capacity < top.Count + kept) top.Capacity = top.Count + kept;
        for (int i = 0; i < kept; i++)
        {
            ref readonly RawHit rh = ref dq.At(i);
            top.Add(new Hit
            {
                Score = rh.Score, Matched = rh.Matched, Exact = rh.Exact,
                Typos = exactBits != 0 ? rh.Matched - rh.Exact : 0,
                Seg = seg, Chunk = rh.Chunk, Boost = rh.Boost,
            });
        }
        var touched = a.Touched;
        for (int i = 0; i < a.NTouched; i++) slots[touched[i]] = default;
        a.NTouched = 0;
        return total;
    }

    static void InsertSorted(List<Hit> top, Hit h, int limit)
    {
        double r = h.Rank;
        int i = top.Count;
        while (i > 0 && top[i - 1].Rank < r) i--;
        top.Insert(i, h);
        if (top.Count > limit) top.RemoveAt(top.Count - 1);
    }

    /// <summary>id/title/meta are decoded only for the final hits.</summary>
    internal static void Materialize(List<Hit> hits)
    {
        if (hits.Count > 1 && OperatingSystem.IsWindows())
        {
            Span<MemPrefetch.Range> ranges = hits.Count <= 128 ? stackalloc MemPrefetch.Range[hits.Count] : new MemPrefetch.Range[hits.Count];
            int n = 0;
            foreach (var h in hits)
                if (h.Seg is FrozenSegment fs && fs.Data.TryDocOffRange((int)fs.ChunkDoc[h.Chunk], out var r)) ranges[n++] = r;
            MemPrefetch.Touch(ranges[..n]);
            n = 0;
            foreach (var h in hits)
                if (h.Seg is FrozenSegment fs && fs.Data.TryDocDataRange((int)fs.ChunkDoc[h.Chunk], out var r)) ranges[n++] = r;
            MemPrefetch.Touch(ranges[..n]);
        }
        foreach (var h in hits)
        {
            var e = h.Seg.Doc((int)h.Seg.ChunkDoc[h.Chunk]);
            h.Id = e.Id;
            h.Title = e.Title;
            h.MetaJson = e.MetaJson;
        }
    }

    /// <summary>
    /// Touched chunks, sorted, into a.Cand. Touched is a concatenation of ascending runs (one per
    /// decoded list), so merging runs beats sorting.
    /// </summary>
    static int SortedCandidates(Segment seg, Accum a)
    {
        int n = a.NTouched;
        if (n == 0) return 0;
        var t = a.Touched;
        Span<int> starts = stackalloc int[65];
        int ns = 1;
        starts[0] = 0;
        for (int i = 1; i < n && ns <= 64; i++)
        {
            if (t[i] < t[i - 1]) starts[ns++] = i;
        }
        // Three or more runs over a good share of the segment: one pass through a bitset of the segment's
        // chunks (16 KB for 128k chunks) beats merge passes that each copy every candidate.
        if (ns > 2 && (long)n * 256 >= seg.NumChunks)
        {
            int words = (seg.NumChunks + 63) >> 6;
            var bits = MemoryMarshal.Cast<int, ulong>(a.TTouched.AsSpan(0, words * 2));
            bits.Clear();
            for (int i = 0; i < n; i++)
            {
                int c = t[i];
                bits[c >> 6] |= 1UL << c;
            }
            var cand = a.Cand;
            int k = 0;
            for (int w = 0; w < words; w++)
                for (ulong x = bits[w]; x != 0; x &= x - 1) cand[k++] = (w << 6) + BitOperations.TrailingZeroCount(x);
            return k;
        }
        if (ns <= 64)
        {
            int[] src = a.Cand, dst = a.TTouched;
            Array.Copy(t, src, n);
            Span<int> next = stackalloc int[65];
            while (ns > 1)
            {
                int nn = 0;
                for (int r = 0; r < ns; r += 2)
                {
                    int s0 = starts[r], e0 = r + 1 < ns ? starts[r + 1] : n;
                    next[nn++] = s0;
                    if (r + 1 >= ns)
                    {
                        Array.Copy(src, s0, dst, s0, n - s0);
                        break;
                    }
                    int e1 = r + 2 < ns ? starts[r + 2] : n;
                    int i = s0, j = e0, o = s0;
                    while (i < e0 && j < e1) dst[o++] = src[i] <= src[j] ? src[i++] : src[j++];
                    while (i < e0) dst[o++] = src[i++];
                    while (j < e1) dst[o++] = src[j++];
                }
                next[..nn].CopyTo(starts);
                ns = nn;
                (src, dst) = (dst, src);
            }
            if (!ReferenceEquals(src, a.Cand)) Array.Copy(src, a.Cand, n);
            return n;
        }
        if ((long)n * 16 > seg.NumChunks)
        {
            int k = 0;
            var slots = a.Slots;
            var cand = a.Cand;
            for (int c = 0; c < seg.NumChunks; c++)
                if (slots[c].Mask != 0) cand[k++] = c;
            return k;
        }
        Array.Copy(t, a.Cand, n);
        Array.Sort(a.Cand, 0, n);
        return n;
    }

    // --- kernels ------------------------------------------------------------------------------
    // Hot loops use unchecked refs: chunk ids are validated per decoded list (ascending, last < numChunks).

    static int AccSingle(uint[] ids, uint[] tfs, int n, ReadOnlySpan<byte> lens, double[] norm, double wk, uint bit, Slot[] slots,
        int[] touched, int nt, int mode, uint need, byte[] deleted, uint[] chunkDoc, int start = 0)
    {
        ref uint id0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint tf0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        ref byte len0 = ref MemoryMarshal.GetReference(lens);
        ref double norm0 = ref MemoryMarshal.GetArrayDataReference(norm);
        ref Slot s0 = ref MemoryMarshal.GetArrayDataReference(slots);
        ref int t0 = ref MemoryMarshal.GetArrayDataReference(touched);
        for (int k = start; k < n; k++)
        {
            nint c = (nint)Unsafe.Add(ref id0, k);
            ref Slot s = ref Unsafe.Add(ref s0, c);
            uint m = s.Mask;
            if (mode == SkipDeleted)
            {
                if (m == 0 && deleted[chunkDoc[c]] != 0) continue;
            }
            else if (mode == SkipNonCand)
            {
                if ((m & need) != need) continue;
            }
            else if (mode == SkipNonMarked)
            {
                if (deleted[c] == 0) continue; // 'deleted' is the per-chunk candidate mark here
            }
            if (m == 0) Unsafe.Add(ref t0, nt++) = (int)c;
            s.Mask = m | bit;
            double tf = Unsafe.Add(ref tf0, k);
            s.Score = (float)(s.Score + wk * tf / (tf + Unsafe.Add(ref norm0, Unsafe.Add(ref len0, c))));
        }
        return nt;
    }

    static int AccTerm(uint[] ids, uint[] tfs, int n, ReadOnlySpan<byte> lens, double[] norm, double wk, int[] tTouched,
        int nt, int mode, uint need, Slot[] slots, byte[] deleted, uint[] chunkDoc, int start = 0)
    {
        ref uint id0 = ref MemoryMarshal.GetArrayDataReference(ids);
        ref uint tf0 = ref MemoryMarshal.GetArrayDataReference(tfs);
        ref byte len0 = ref MemoryMarshal.GetReference(lens);
        ref double norm0 = ref MemoryMarshal.GetArrayDataReference(norm);
        ref Slot s0 = ref MemoryMarshal.GetArrayDataReference(slots);
        ref int tt0 = ref MemoryMarshal.GetArrayDataReference(tTouched);
        for (int k = start; k < n; k++)
        {
            nint c = (nint)Unsafe.Add(ref id0, k);
            ref Slot s = ref Unsafe.Add(ref s0, c);
            if (mode == SkipDeleted)
            {
                if (deleted[chunkDoc[c]] != 0) continue;
            }
            else if (mode == SkipNonCand)
            {
                if ((s.Mask & need) != need) continue;
            }
            else if (mode == SkipNonMarked)
            {
                if (deleted[c] == 0) continue; // 'deleted' is the per-chunk candidate mark here
            }
            if (s.Ts == 0) Unsafe.Add(ref tt0, nt++) = (int)c;
            double tf = Unsafe.Add(ref tf0, k);
            s.Ts = (float)(s.Ts + wk * tf / (tf + Unsafe.Add(ref norm0, Unsafe.Add(ref len0, c))));
        }
        return nt;
    }

    /// <summary>
    /// Gs = max(Gs, Ts) over the term's chunks; clears Ts. A negative Gs means "some typo-free term
    /// of the group matched" (scores are positive, so the sign is free to carry that flag).
    /// </summary>
    static int MaxInto(Slot[] slots, int[] tTouched, int nt, int[] gTouched, int ng, bool exactTerm)
    {
        for (int j = 0; j < nt; j++)
        {
            int c = tTouched[j];
            ref Slot s = ref slots[c];
            float v = s.Ts;
            s.Ts = 0;
            float g = s.Gs;
            if (g == 0) gTouched[ng++] = c;
            // Once a typo-free term matched, typo candidates no longer raise the score (they come last).
            float mag = exactTerm ? (g < 0 ? Math.Max(-g, v) : v) : g < 0 ? -g : Math.Max(g, v);
            s.Gs = g < 0 || exactTerm ? -mag : mag;
        }
        return ng;
    }

    static int AddGroup(Slot[] slots, int[] gTouched, int ng, int[] touched, int nt, uint bit, uint exactBit)
    {
        for (int j = 0; j < ng; j++)
        {
            int c = gTouched[j];
            ref Slot s = ref slots[c];
            float g = s.Gs;
            if (s.Mask == 0) touched[nt++] = c;
            s.Mask |= g < 0 ? bit | exactBit : bit;
            s.Score += Math.Abs(g);
            s.Gs = 0;
        }
        return nt;
    }

    // --- snippets -----------------------------------------------------------------------------

    /// <summary>Batch-prefetch the mmap'd StoreOff and .store byte ranges for all uncached hits so cold page faults run in parallel.</summary>
    internal static void PrefetchChunks(IReadOnlyList<Hit> hits)
    {
        if (hits.Count <= 1 || !OperatingSystem.IsWindows()) return;
        Span<MemPrefetch.Range> ranges = hits.Count <= 128 ? stackalloc MemPrefetch.Range[hits.Count] : new MemPrefetch.Range[hits.Count];
        int n = 0;
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            if (h.Stored == null && h.Seg is FrozenSegment fs && fs.Data.TryStoreOffRange(h.Chunk, out var r)) ranges[n++] = r;
        }
        MemPrefetch.Touch(ranges[..n]);
        n = 0;
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            if (h.Stored == null && h.Seg is FrozenSegment fs && fs.Data.TryStoreChunkRange(h.Chunk, out var r)) ranges[n++] = r;
        }
        MemPrefetch.Touch(ranges[..n]);
    }

    internal static Dictionary<string, uint> GetSnippetTerms(SearchResult result)
    {
        var map = result.SnippetTerms;
        if (map != null) return map;
        map = new Dictionary<string, uint>(StringComparer.Ordinal);
        for (int g = 0; g < result.Groups.Count && g < 32; g++)
        {
            uint bit = 1u << g;
            foreach (var t in result.Groups[g]) map[t] = map.GetValueOrDefault(t) | bit;
        }
        result.SnippetTerms = map;
        return map;
    }

    /// <summary>Build snippets for a page of hits: prefetches all cold store pages in one batch and parallelizes cold reads when cores are free.</summary>
    public static Snippet[] MakeSnippets(IReadOnlyList<Hit> hits, SearchResult result, int maxWords = 36)
    {
        if (result.ThreadLimit <= 0) return MakeSnippetsCore(hits, result, maxWords);
        int prev = Threads.Enter(result.ThreadLimit);
        try
        {
            return MakeSnippetsCore(hits, result, maxWords);
        }
        finally
        {
            Threads.Exit(prev);
        }
    }

    static Snippet[] MakeSnippetsCore(IReadOnlyList<Hit> hits, SearchResult result, int maxWords)
    {
        int n = hits.Count;
        if (n == 0) return [];
        var snips = new Snippet[n];
        if (n == 1)
        {
            snips[0] = MakeSnippet(hits[0], result, maxWords);
            return snips;
        }
        PrefetchChunks(hits);
        GetSnippetTerms(result);
        int uncached = 0;
        for (int i = 0; i < n; i++) if (hits[i].Stored == null) uncached++;
        if (uncached >= 2 && FewSearching(4))
        {
            Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = Threads.Limit(Math.Min(n, 8)) },
                i => snips[i] = MakeSnippet(hits[i], result, maxWords));
        }
        else
        {
            for (int i = 0; i < n; i++) snips[i] = MakeSnippet(hits[i], result, maxWords);
        }
        return snips;
    }

    /// <summary>Best passage of a hit's chunk with query terms marked (prefers distinct query words, then total matches).</summary>
    public static Snippet MakeSnippet(Hit hit, SearchResult result, int maxWords = 36)
    {
        var (text, loc) = hit.Stored ?? hit.Seg.ReadChunk(hit.Chunk);
        var map = GetSnippetTerms(result);
        var terms = map.GetAlternateLookup<ReadOnlySpan<char>>();
        uint prefixBit = result.Prefix != null && result.Groups.Count > 0 ? 1u << Math.Min(result.Groups.Count - 1, 31) : 0;
        // Word positions and matched group masks in stack buffers (pooled fallback for > 256 words).
        const int StackWords = 256;
        Span<int> sStart = stackalloc int[StackWords];
        Span<int> sEnd = stackalloc int[StackWords];
        Span<uint> sMask = stackalloc uint[StackWords];
        int[]? rStart = null, rEnd = null;
        uint[]? rMask = null;
        Span<int> starts = sStart, ends = sEnd;
        Span<uint> hitMask = sMask;
        int nWords = 0;
        Span<char> scratch = stackalloc char[Tokenizer.MaxTokenLen];
        try
        {
            var words = new Tokenizer.Words(text, scratch);
            while (words.Next())
            {
                if (nWords == starts.Length)
                {
                    int nextCap = starts.Length * 2;
                    var ns = Pool<int>.Shared.Rent(nextCap);
                    var ne = Pool<int>.Shared.Rent(nextCap);
                    var nm = Pool<uint>.Shared.Rent(nextCap);
                    starts[..nWords].CopyTo(ns);
                    ends[..nWords].CopyTo(ne);
                    hitMask[..nWords].CopyTo(nm);
                    if (rStart != null) { Pool<int>.Shared.Return(rStart); Pool<int>.Shared.Return(rEnd!); Pool<uint>.Shared.Return(rMask!); }
                    rStart = ns; rEnd = ne; rMask = nm;
                    starts = ns; ends = ne; hitMask = nm;
                }
                starts[nWords] = words.Start;
                ends[nWords] = words.End;
                uint m = terms.TryGetValue(words.Word, out uint tm) ? tm : 0;
                if (prefixBit != 0 && words.Word.StartsWith(result.Prefix, StringComparison.Ordinal)) m |= prefixBit;
                hitMask[nWords++] = m;
            }
            int best = 0, bestStart = 0, curHits = 0, distinct = 0;
            Span<int> gCount = stackalloc int[32];
            for (int i = 0; i < nWords; i++)
            {
                uint add = hitMask[i];
                if (add != 0)
                {
                    curHits++;
                    for (uint x = add; x != 0; x &= x - 1)
                        if (gCount[BitOperations.TrailingZeroCount(x)]++ == 0) distinct++;
                }
                if (i >= maxWords)
                {
                    uint rem = hitMask[i - maxWords];
                    if (rem != 0)
                    {
                        curHits--;
                        for (uint x = rem; x != 0; x &= x - 1)
                            if (--gCount[BitOperations.TrailingZeroCount(x)] == 0) distinct--;
                    }
                }
                int score = (distinct << 16) + curHits;
                if (score > best)
                {
                    best = score;
                    bestStart = Math.Max(0, i - maxWords + 1);
                }
            }
            int end = Math.Min(nWords, bestStart + maxWords);
            int from = bestStart == 0 ? 0 : starts[bestStart];
            int to = end >= nWords ? text.Length : ends[end - 1];
            var parts = new List<(string, bool)>(8);
            if (from > 0) parts.Add(("… ", false));
            int pos = from;
            for (int i = bestStart; i < end; i++)
            {
                if (hitMask[i] == 0) continue;
                if (starts[i] > pos) parts.Add((text[pos..starts[i]], false));
                parts.Add((text[starts[i]..ends[i]], true));
                pos = ends[i];
            }
            if (to > pos) parts.Add((text[pos..to], false));
            if (to < text.Length) parts.Add((" …", false));
            return new Snippet(parts, loc);
        }
        finally
        {
            if (rStart != null)
            {
                Pool<int>.Shared.Return(rStart);
                Pool<int>.Shared.Return(rEnd!);
                Pool<uint>.Shared.Return(rMask!);
            }
        }
    }
}
