using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>A stored document's id, title and meta (<see cref="SearchIndex.Get"/>).</summary>
public sealed class DocEntry
{
    internal DocEntry(string id, string title, string? metaJson) => (Id, Title, MetaJson) = (id, title, metaJson);

    /// <summary>The document's id.</summary>
    public readonly string Id;
    /// <summary>The document's title (empty when it has none).</summary>
    public readonly string Title;
    /// <summary>Raw JSON of the doc's meta, or null.</summary>
    public readonly string? MetaJson;
}

/// <summary>One stored chunk of a document (<see cref="SearchIndex.Get"/>).</summary>
/// <param name="Text">The chunk's text as indexed.</param>
/// <param name="LocJson">The chunk's location JSON as written, or null.</param>
public readonly record struct StoredChunk(string Text, string? LocJson);

/// <summary>Result of a dictionary lookup in one segment: enough to decode the postings list.</summary>
internal struct TermRef
{
    public int Df;
    /// <summary>Frozen: absolute offset of the postings list in the .idx bytes.</summary>
    public int Post;
    /// <summary>Live: the [chunk, tf, chunk, tf, ...] list.</summary>
    public List<int>? Live;
}

/// <summary>
/// A searchable segment. The arrays are exposed directly so the scoring kernels can run over them
/// without virtual calls; only per-term operations are virtual.
/// </summary>
internal abstract class Segment
{
    public string Name = "";
    public int NumDocs;
    public int NumChunks;
    public double[] SumLen = new double[Fmt.NumFields];
    /// <summary>Chunk ordinal -&gt; doc ordinal (doc chunks are contiguous).</summary>
    public uint[] ChunkDoc = [];
    /// <summary>Per field: chunk ordinal -&gt; length code (LiveSegment array; FrozenSegment overrides ChunkLenSpan from mmap).</summary>
    public byte[][] ChunkLen = [[], []];
    public virtual ReadOnlySpan<byte> ChunkLenSpan(int field) => ChunkLen[field];
    /// <summary>Doc ordinal -&gt; 1 if deleted.</summary>
    public byte[] Deleted = [];
    public int NumDeleted;
    /// <summary>Bit c set when chunk c is its doc's first / last chunk (frozen segments; null otherwise).</summary>
    public ulong[]? DocStartBits, DocEndBits;

    public void MarkDeleted(int d)
    {
        if (Deleted[d] == 0)
        {
            Deleted[d] = 1;
            NumDeleted++;
        }
    }

    public abstract DocEntry Doc(int d);
    public abstract bool Lookup(int field, string term, byte[] termBytes, out TermRef r);
    /// <summary>Look up both fields (title and text) in a single dictionary search.</summary>
    public virtual void LookupBoth(string term, byte[] termBytes, out TermRef r0, out TermRef r1)
    {
        Lookup(0, term, termBytes, out r0);
        Lookup(1, term, termBytes, out r1);
    }
    /// <summary>Decode all postings into ids/tfs; returns the count.</summary>
    public abstract int Decode(in TermRef r, uint[] ids, uint[] tfs);
    /// <summary>Set bits in dst for every chunk id in the list (membership only, no TFs).</summary>
    public abstract void OrIdsInto(in TermRef r, ulong[] dst);
    /// <summary>Decode only chunks in cand[0..nCand) (sorted); skips blocks without candidates.</summary>
    public abstract int DecodeFiltered(in TermRef r, int[] cand, int nCand, uint[] ids, uint[] tfs, uint[] tmpA, uint[] tmpB);
    /// <summary>Up to `limit` terms starting with prefix, highest df first.</summary>
    public abstract IReadOnlyList<(string Term, int Df)> PrefixTerms(int field, string prefix, byte[] prefixBytes, int limit);
    public abstract StoredChunk ReadChunk(int c);
    /// <summary>Facet values of the docs (FacetIndex.Empty without any).</summary>
    public abstract FacetIndex Facets { get; }
    /// <summary>Doc d's facets as JSON, or null (built on demand: only shown hits need it).</summary>
    public abstract string? DocFacetsJson(int d, IReadOnlySet<string>? only = null);
    /// <summary>Doc d's chunks are first .. first + count - 1.</summary>
    public abstract int DocChunks(int d, out int first);

    /// <summary>Vector dimensionality of this segment (0 when no vectors were indexed).</summary>
    public virtual int VectorDims => 0;

    /// <summary>Scan this segment's vectors (respecting `excl`), collecting top `limit` (doc, cosine) pairs &gt;= `minScore`.</summary>
    public virtual void SearchVectors(ReadOnlySpan<float> qNorm, ReadOnlySpan<sbyte> qQuant, float qScale,
        byte[] excl, bool exclAny, int limit, float minScore, List<(int Doc, float Score)> top,
        int[]? localGroups = null, int maxPerGroup = 0, int probes = 0) { }


    // --- columns (Columns.cs) -------------------------------------------------------------------

    /// <summary>The index's columns; set when the index takes the segment.</summary>
    internal ColumnHolder? ColHolder;
    readonly Dictionary<string, ColumnValues> colCache = new(StringComparer.Ordinal);
    /// <summary>Per doc: its id's hash, once a column needed it (segments that keep their docs keep it).</summary>
    ulong[]? idHashes;

    /// <summary>The column of this name, if the index has one (no lock: read on every search).</summary>
    internal Column? ColumnDef(string name)
    {
        var m = ColHolder?.Map;
        return m != null && m.Count > 0 && m.TryGetValue(name, out var c) ? c : null;
    }

    internal bool HasColumnValues(Column col)
    {
        lock (colCache) return colCache.TryGetValue(col.Name, out var cv) && cv.Source == col && cv.V.Length == NumDocs;
    }

    /// <summary>Doc d's id (frozen segments read it from the segment file).</summary>
    internal virtual string IdOf(int d) => Doc(d).Id;
    /// <summary>Frozen segments' docs never change: their id hashes are worth keeping.</summary>
    private protected virtual bool KeepIdHashes => false;

    /// <summary>`col` as one value per doc of this segment (NaN: none); built on first use, then kept until the column or the docs change.</summary>
    internal ColumnValues ColumnValues(Column col)
    {
        lock (colCache)
        {
            if (colCache.TryGetValue(col.Name, out var cv) && cv.Source == col && cv.V.Length == NumDocs) return cv;
            int n = NumDocs;
            var hs = idHashes;
            if (hs == null || hs.Length != n)
            {
                var fresh = new ulong[n];
                Each(n, d => fresh[d] = IdMap.Hash(IdOf(d)));
                hs = fresh;
                if (KeepIdHashes) idHashes = hs;
            }
            var v = new double[n];
            Each(n, d => col.TryGet(hs[d], out v[d]));
            if (ColHolder?.Map is { } defined)
                foreach (var name in colCache.Keys.Where(k => !defined.ContainsKey(k)).ToList()) colCache.Remove(name);
            return colCache[col.Name] = new ColumnValues(col, v);
        }

        static void Each(int n, Action<int> f)
        {
            if (n >= 50_000) Parallel.For(0, n, f);
            else for (int d = 0; d < n; d++) f(d);
        }
    }

    /// <summary>First index &gt;= i with cand[index] &gt;= c (or n). Galloping search.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Gallop(int[] cand, int n, int i, int c)
    {
        if (i >= n || cand[i] >= c) return i;
        int lo = i, step = 1, hi = i + 1;
        while (hi < n && cand[hi] < c)
        {
            lo = hi;
            step <<= 1;
            hi = lo + step;
        }
        if (hi > n) hi = n;
        while (lo + 1 < hi)
        {
            int mid = (int)((uint)(lo + hi) >> 1);
            if (cand[mid] < c) lo = mid;
            else hi = mid;
        }
        return hi;
    }

    /// <summary>Parse the k-th record of an uncompressed store block: [textLen][text][locLen][loc json].</summary>
    public static StoredChunk RecordAt(ReadOnlySpan<byte> block, int k)
    {
        int p = 0;
        for (int i = 0; i < k; i++)
        {
            // Not "p += Varint(ref p)": that adds to p's value from before the varint was read.
            int n = (int)Fmt.Varint(block, ref p);
            p += n;
            n = (int)Fmt.Varint(block, ref p);
            p += n;
        }
        int tl = (int)Fmt.Varint(block, ref p);
        string text = System.Text.Encoding.UTF8.GetString(block.Slice(p, tl));
        p += tl;
        int ll = (int)Fmt.Varint(block, ref p);
        return new StoredChunk(text, ll > 0 ? System.Text.Encoding.UTF8.GetString(block.Slice(p, ll)) : null);
    }
}

