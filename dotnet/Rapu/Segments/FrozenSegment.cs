using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rapu;

/// <summary>
/// Immutable contents of one segment (format v3, written by SegmentWriter): &lt;name&gt;.seg is read in place
/// (by address, see SegBytes), &lt;name&gt;.store (chunk text) is read by range or in place. Both come from the index's
/// IIndexStorage. Shared by every index view that includes the segment; deletions live in FrozenSegment.
///
/// .seg layout: postings region (see Postings), term dictionary, doc table, per-chunk arrays, then a
/// JSON footer with section offsets, its length (u32) and the magic "DSG3".
/// Dictionary: one sorted list of terms (UTF-8 byte order) for both fields, in front-coded blocks of
/// 16: [shared (not for a block's first)][suffix len][suffix][df title][df text], then per field with
/// df &gt; 0 the list's offset in the postings region (absolute for a block's first list, else the delta
/// from the previous list).
/// </summary>
internal sealed class SegmentData : IDisposable
{
    public const uint Magic = 0x33475344; // "DSG3"
    public const int DictBlock = 16;

    public readonly string Name;
    public readonly SegBytes Buf;
    public readonly int NumDocs, NumChunks;
    public readonly double[] SumLen;
    public readonly uint[] ChunkDoc;
    /// <summary>Byte offsets in Buf of the mmap'd segment tables (zero GC heap copies).</summary>
    readonly int docFirstAt, docOffAt, dictBlockOffAt, storeFirstAt, storeOffAt, storeBlocks;
    readonly int[] chunkLenAt;
    public ReadOnlySpan<uint> DocFirst => U32Span(docFirstAt, NumDocs + 1);
    ReadOnlySpan<uint> DocOff => U32Span(docOffAt, NumDocs + 1);
    ReadOnlySpan<uint> DictBlockOff => U32Span(dictBlockOffAt, dictBlocks);
    ReadOnlySpan<uint> StoreFirst => U32Span(storeFirstAt, storeBlocks + 1);
    ReadOnlySpan<uint> StoreOff => U32Span(storeOffAt, storeBlocks + 1);
    public ReadOnlySpan<byte> ChunkLenSpan(int field) => Buf.AsSpan(chunkLenAt[field], NumChunks);
    public readonly ulong[] DocStartBits, DocEndBits;
    public readonly int NumTerms;
    /// <summary>Largest postings list df in this segment (for sizing decode scratch).</summary>
    public int MaxDf { get; private set; }
    /// <summary>Facet values (FacetIndex.Empty for segments written before facets).</summary>
    public readonly FacetIndex Facets;
    /// <summary>Dense int8-quantized vectors (null when the segment has no vectors).</summary>
    public readonly VectorIndex? Vectors;
    readonly int docData;
    readonly int dictStart, dictBlocks;
    readonly int postStart;
    /// <summary>One record per chunk (raw, or zstd with storeDict): storeOff[c] .. storeOff[c + 1].</summary>
    readonly bool storeRaw;
    readonly IStorageFile store;
    /// <summary>
    /// The store, memory-mapped (raw stores under 2 GB): a passage is a copy from memory. Reading by handle
    /// instead serialized every search thread on the file object (Windows serializes synchronous I/O on
    /// one handle): on Simple Wikipedia 16 threads kept only 8 cores busy.
    /// </summary>
    readonly SegBytes? storeMap;
    /// <summary>The store's zstd dictionary (null: records are raw), and decoders for it (not thread-safe: one per read).</summary>
    readonly ZstandardDictionary? storeDict;
    readonly ConcurrentBag<ZstandardDecoder> decoders = new();
    /// <summary>Records are zstd-compressed (with a trained dictionary).</summary>
    public bool StoreCompressed => storeDict != null;
    /// <summary>The stored-text file's size, for estimating what rewriting the segment costs in memory.</summary>
    public long StoreBytes => store.Length;
    readonly ConcurrentDictionary<int, byte[]> blockCache = new();
    readonly ConcurrentDictionary<string, (string, int)[]> prefixMemo = new();
    readonly ConcurrentDictionary<int, ListBounds> bounds = new();

    SegmentData(IIndexStorage storage, string name)
    {
        Name = name;
        Buf = SegBytes.Open(storage.OpenRead(name + ".seg"), name + ".seg");
        var b = Buf.Span;
        if (b.Length < 8 || BitConverter.ToUInt32(b[^4..]) != Magic) throw new InvalidDataException($"{name}: not a v3 segment");
        int footLen = (int)BitConverter.ToUInt32(b[^8..]);
        if (footLen < 2 || footLen > b.Length - 8) throw new InvalidDataException($"{name}.seg: damaged (footer length {footLen})");
        var foot = b.Slice(b.Length - 8 - footLen, footLen);
        bodyEnd = b.Length - 8 - footLen;
        // Written last, over every footer byte before it: a footer that does not match is not trusted for offsets.
        int crcAt = foot.LastIndexOf(",\"footerCrc\":"u8);
        if (crcAt >= 0 && (!System.Buffers.Text.Utf8Parser.TryParse(foot[(crcAt + 13)..^1], out uint want, out _) || Crc.Of(foot[..crcAt]) != want))
            throw new InvalidDataException($"{name}.seg: the footer's checksum does not match (the file is damaged)");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(foot.ToArray());
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"{name}.seg: damaged (footer: {e.Message})");
        }
        using var footerDoc = doc;
        var f = doc.RootElement;
        int I(string k) => f.GetProperty(k).GetInt32();
        if (!f.TryGetProperty("codec", out var codec) || codec.GetString() != Postings.Codec)
            throw new InvalidDataException($"{name}: postings codec {(f.TryGetProperty("codec", out var c2) ? c2.GetString() : "?")}, expected {Postings.Codec} (rebuild the index)");
        NumDocs = I("numDocs");
        NumChunks = I("numChunks");
        NumTerms = I("numTerms");
        SumLen = f.GetProperty("sumLen").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        docOffAt = I("docOff");
        docData = I("docData");
        docFirstAt = I("docFirst");
        chunkLenAt = f.GetProperty("chunkLen").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        dictStart = I("dict");
        dictBlocks = (NumTerms + DictBlock - 1) / DictBlock;
        dictBlockOffAt = I("dictBlockOff");
        postStart = I("postings");
        storeBlocks = I("storeBlocks");
        storeFirstAt = I("storeFirst");
        storeOffAt = I("storeOff");
        storeRaw = f.TryGetProperty("storeRaw", out var sr) && sr.GetBoolean();
        if (f.TryGetProperty("bodyCrc", out var bc) && f.TryGetProperty("storeCrc", out var sc) && f.TryGetProperty("storeBytes", out var sb))
        {
            HasChecksums = true;
            bodyCrc = bc.GetUInt32();
            storeCrc = sc.GetUInt32();
            storeBytes = sb.GetInt64();
            // A segment with checksums always has one for its footer: without it the footer above was not checked.
            if (crcAt < 0) throw new InvalidDataException($"{name}.seg: the footer's checksum is missing (the file is damaged)");
        }
        if (f.TryGetProperty("storeZstd", out var zs))
            storeDict = ZstandardDictionary.Create(Buf.AsSpan(zs.GetInt32(), f.GetProperty("storeZstdLen").GetInt32()));
        var docFirst = DocFirst;
        ChunkDoc = new uint[NumChunks];
        for (int d = 0; d < NumDocs; d++)
            for (uint c = docFirst[d]; c < docFirst[d + 1]; c++) ChunkDoc[c] = (uint)d;
        DocStartBits = new ulong[(NumChunks + 63) >> 6];
        DocEndBits = new ulong[(NumChunks + 63) >> 6];
        for (int d = 0; d < NumDocs; d++)
        {
            if (docFirst[d] == docFirst[d + 1]) continue;
            uint s = docFirst[d], e = docFirst[d + 1] - 1;
            DocStartBits[s >> 6] |= 1UL << (int)(s & 63);
            DocEndBits[e >> 6] |= 1UL << (int)(e & 63);
        }
        store = storage.OpenRead(name + ".store");
        if (HasChecksums && store.Length != storeBytes)
        {
            long have = store.Length;
            store.Dispose();
            Buf.Dispose();
            throw new InvalidDataException($"{name}.store is {have} bytes, the segment was written with {storeBytes} (cut short or damaged)");
        }
        // Raw records are read from the store's own memory when the storage gives an address.
        if (storeRaw && store.Length is > 0 and < int.MaxValue && store.Map() is var at && at != 0)
            storeMap = SegBytes.View(at, (int)store.Length);
        dense = BuildDense();
        Facets = f.TryGetProperty("facets", out var fp) ? FacetIndex.Open(Buf, fp.GetInt32()) : FacetIndex.Empty;
        Vectors = f.TryGetProperty("vec", out var vp) ? VectorIndex.Open(Buf, vp.GetInt32()) : null;
    }

    readonly int bodyEnd;
    readonly uint bodyCrc, storeCrc;
    readonly long storeBytes;
    /// <summary>False for a segment written before files carried checksums: it opens, and cannot be verified.</summary>
    public bool HasChecksums { get; }

    /// <summary>
    /// Read both files whole and compare them with the checksums taken when they were written. Null when they
    /// match; otherwise what is wrong. Opening a segment only checks its footer and the store's size, so that
    /// opening stays independent of the index's size; this is the full check.
    /// </summary>
    public string? Verify()
    {
        if (!HasChecksums) return null;
        uint body = 0;
        for (int at = 0; at < bodyEnd; at += 4 << 20) body = Crc.Add(body, Buf.AsSpan(at, Math.Min(4 << 20, bodyEnd - at)));
        if (body != bodyCrc) return $"{Name}.seg: checksum {body:x8}, written as {bodyCrc:x8}";
        var buf = new byte[1 << 20];
        uint st = 0;
        long pos = 0;
        for (int n; (n = store.Read(buf, pos)) > 0; pos += n) st = Crc.Add(st, buf.AsSpan(0, n));
        if (pos != storeBytes) return $"{Name}.store: {pos} bytes, written as {storeBytes}";
        return st == storeCrc ? null : $"{Name}.store: checksum {st:x8}, written as {storeCrc:x8}";
    }

    /// <summary>Lists in at least 1/DenseDiv of the chunks get a bitmap form (see DenseList). 0 = none.</summary>
    public static readonly int DenseDiv =
        int.TryParse(Tuning.Get("DOCSEARCH_DENSE"), out int dd) ? dd : 16;
    const int DenseMinChunks = 4096;
    readonly Dictionary<int, DenseList> dense;
    public long DenseBytes { get; private set; }
    public long DenseTfBytes => dense.Values.Sum(d => d.TfBytes);

    public DenseList? Dense(int post) => dense.GetValueOrDefault(post);

    Dictionary<int, DenseList> BuildDense()
    {
        var res = new Dictionary<int, DenseList>();
        int min = DenseDiv > 0 && NumChunks >= DenseMinChunks ? NumChunks / DenseDiv : int.MaxValue;
        int maxDf = 0;
        var lists = new List<(int Post, int Df)>();
        ForEachDf((d0, d1, p0, p1) =>
        {
            if (d0 > maxDf) maxDf = d0;
            if (d1 > maxDf) maxDf = d1;
            if (d0 >= min) lists.Add((p0, d0));
            if (d1 >= min) lists.Add((p1, d1));
        });
        MaxDf = maxDf;
        if (lists.Count == 0) return res;
        var built = new DenseList?[lists.Count];
        Parallel.For(0, lists.Count, i =>
        {
            var (p, df) = lists[i];
            var ids = new uint[df];
            var tfs = new uint[df];
            Postings.Decode(Buf, p, df, ids, tfs);
            built[i] = DenseList.Build(NumChunks, ids, tfs, df);
        });
        for (int i = 0; i < lists.Count; i++)
        {
            if (built[i] is not { } dl) continue;
            res[lists[i].Post] = dl;
            DenseBytes += dl.Bytes;
        }
        return res;
    }

    /// <summary>What this segment keeps on the GC heap, by part (bytes). The .seg itself is mapped, not counted.</summary>
    public IEnumerable<(string Part, long Bytes)> HeapParts()
    {
        yield return ("ChunkDoc", ChunkDoc.Length * 4L);
        yield return ("doc start/end bits", (DocStartBits.Length + DocEndBits.Length) * 8L);
        yield return ($"dense lists ({dense.Count}): bitmaps + rank", DenseBytes - DenseTfBytes);
        yield return ($"dense lists: tf bytes", DenseTfBytes);
    }

    ReadOnlySpan<uint> U32Span(int off, int n) => MemoryMarshal.Cast<byte, uint>(Buf.AsSpan(off, n * 4));

    public static SegmentData Load(IIndexStorage storage, string name) => new(storage, name);

    int refCount = 1;
    int disposedFlag;
    Action? onDisposed;

    /// <summary>Acquire a reference so background tasks (vocab, facet warming) cannot have the segment unmapped underneath them.</summary>
    public bool TryAddRef()
    {
        while (true)
        {
            int c = Volatile.Read(ref refCount);
            if (c <= 0) return false;
            if (Interlocked.CompareExchange(ref refCount, c + 1, c) == c) return true;
        }
    }

    /// <summary>Optional cleanup (deleting obsolete segment files) run immediately after the last reference releases and unmaps.</summary>
    public void SetOnDisposed(Action cleanup) => onDisposed = cleanup;

    public void Release()
    {
        if (Interlocked.Decrement(ref refCount) == 0) Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        storeMap?.Dispose();
        while (decoders.TryTake(out var dec)) dec.Dispose();
        storeDict?.Dispose();
        store.Dispose();
        Buf.Dispose();
        onDisposed?.Invoke();
    }

    /// <summary>This segment's average length of a field (reference for its list bounds).</summary>
    public double AvgRef(int field) => AvgOf(SumLen[field], NumChunks);

    public static double AvgOf(double sum, int chunks)
    {
        double avg = chunks > 0 ? sum / chunks : 1;
        return avg > 0 && !double.IsNaN(avg) ? avg : 1;
    }

    /// <summary>Block-max bounds of a postings list (from its skip table), cached.</summary>
    public ListBounds Bounds(int post, int df) =>
        bounds.TryGetValue(post, out var lb) ? lb : bounds.GetOrAdd(post, static (p, a) => ListBounds.Read(a.Buf, p, a.df), (Buf, df));

    // --- docs ---------------------------------------------------------------------------------

    public DocEntry Doc(int d)
    {
        ReadOnlySpan<byte> b = Buf.Span;
        int p = docData + (int)DocOff[d];
        string id = Str(b, ref p), title = Str(b, ref p), meta = Str(b, ref p);
        return new DocEntry(id, title, meta.Length > 0 ? meta : null);
    }

    public string DocId(int d)
    {
        int p = docData + (int)DocOff[d];
        return Str(Buf.Span, ref p);
    }

    static string Str(ReadOnlySpan<byte> b, ref int p)
    {
        int n = (int)Fmt.Varint(b, ref p);
        string s = Encoding.UTF8.GetString(b.Slice(p, n));
        p += n;
        return s;
    }

    /// <summary>A doc with its stored chunks (for merges).</summary>
    public DocInput ReadDoc(int d)
    {
        var e = Doc(d);
        var di = new DocInput { Id = e.Id, Title = e.Title, MetaJson = e.MetaJson, FacetsJson = Facets.DocJson(d, null, hidden: true), Vector = Vectors?.Decode(d) };
        for (int c = (int)DocFirst[d]; c < DocFirst[d + 1]; c++)
        {
            var (text, loc) = ReadChunk(c);
            di.Chunks.Add((text, loc));
        }
        return di;
    }

    // --- dictionary ---------------------------------------------------------------------------

    /// <summary>Last block whose first term is &lt;= tb (&lt; tb when strict), or -1.</summary>
    int FindBlock(ReadOnlySpan<byte> tb, bool strict)
    {
        ReadOnlySpan<byte> b = Buf.Span;
        var dbo = DictBlockOff;
        int lo = 0, hi = dictBlocks - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            int p = dictStart + (int)dbo[mid];
            int len = (int)Fmt.Varint(b, ref p);
            int c = b.Slice(p, len).SequenceCompareTo(tb);
            if (c < 0 || (c == 0 && !strict))
            {
                ans = mid;
                lo = mid + 1;
            }
            else hi = mid - 1;
        }
        return ans;
    }

    /// <summary>Reads dictionary entries one at a time from a block's start.</summary>
    ref struct DictCursor
    {
        readonly ReadOnlySpan<byte> b;
        readonly int postStart;
        int p, i, prevOff;
        public readonly Span<byte> Term;
        public int Len, Df0, Df1, Post0, Post1;

        public DictCursor(ReadOnlySpan<byte> buf, int at, int postStart, Span<byte> term)
        {
            b = buf;
            p = at;
            this.postStart = postStart;
            Term = term;
        }

        public void Next()
        {
            int shared = i > 0 ? (int)Fmt.Varint(b, ref p) : 0;
            int suf = (int)Fmt.Varint(b, ref p);
            b.Slice(p, suf).CopyTo(Term[shared..]);
            p += suf;
            Len = shared + suf;
            Df0 = (int)Fmt.Varint(b, ref p);
            Df1 = (int)Fmt.Varint(b, ref p);
            if (Df0 > 0)
            {
                prevOff = i == 0 && Df0 > 0 ? (int)Fmt.Varint(b, ref p) : prevOff + (int)Fmt.Varint(b, ref p);
                Post0 = postStart + prevOff;
            }
            if (Df1 > 0)
            {
                prevOff = i == 0 && Df0 == 0 ? (int)Fmt.Varint(b, ref p) : prevOff + (int)Fmt.Varint(b, ref p);
                Post1 = postStart + prevOff;
            }
            i++;
        }

        public void NextMetaOnly()
        {
            if (i > 0) _ = Fmt.Varint(b, ref p);
            int suf = (int)Fmt.Varint(b, ref p);
            p += suf;
            Df0 = (int)Fmt.Varint(b, ref p);
            Df1 = (int)Fmt.Varint(b, ref p);
            if (Df0 > 0)
            {
                prevOff = i == 0 && Df0 > 0 ? (int)Fmt.Varint(b, ref p) : prevOff + (int)Fmt.Varint(b, ref p);
                Post0 = postStart + prevOff;
            }
            if (Df1 > 0)
            {
                prevOff = i == 0 && Df0 == 0 ? (int)Fmt.Varint(b, ref p) : prevOff + (int)Fmt.Varint(b, ref p);
                Post1 = postStart + prevOff;
            }
            i++;
        }

        public int Df(int f) => f == 0 ? Df0 : Df1;
        public int Post(int f) => f == 0 ? Post0 : Post1;
    }

    public bool Lookup(int field, ReadOnlySpan<byte> tb, out int df, out int post)
    {
        LookupBoth(tb, out int d0, out int p0, out int d1, out int p1);
        if (field == 0) { df = d0; post = p0; }
        else { df = d1; post = p1; }
        return df > 0;
    }

    public void LookupBoth(ReadOnlySpan<byte> tb, out int df0, out int post0, out int df1, out int post1)
    {
        df0 = post0 = df1 = post1 = 0;
        int blk = FindBlock(tb, false);
        if (blk < 0) return;
        Span<byte> term = stackalloc byte[256];
        var cur = new DictCursor(Buf.Span, dictStart + (int)DictBlockOff[blk], postStart, term);
        int count = Math.Min(DictBlock, NumTerms - blk * DictBlock);
        for (int i = 0; i < count; i++)
        {
            cur.Next();
            int c = term[..cur.Len].SequenceCompareTo(tb);
            if (c == 0)
            {
                df0 = cur.Df0;
                post0 = cur.Post0;
                df1 = cur.Df1;
                post1 = cur.Post1;
                return;
            }
            if (c > 0) return;
        }
    }

    /// <summary>Every term's df and postings offsets without decoding term strings.</summary>
    public void ForEachDf(Action<int, int, int, int> cb)
    {
        var dbo = DictBlockOff;
        for (int blk = 0; blk < dictBlocks; blk++)
        {
            var cur = new DictCursor(Buf.Span, dictStart + (int)dbo[blk], postStart, default);
            int count = Math.Min(DictBlock, NumTerms - blk * DictBlock);
            for (int i = 0; i < count; i++)
            {
                cur.NextMetaOnly();
                cb(cur.Df0, cur.Df1, cur.Post0, cur.Post1);
            }
        }
    }

    /// <summary>Every term with its df in each field, in dictionary order.</summary>
    public void ForEachTerm(Action<string, int, int, int, int> cb)
    {
        Span<byte> term = stackalloc byte[256];
        var dbo = DictBlockOff;
        for (int blk = 0; blk < dictBlocks; blk++)
        {
            var cur = new DictCursor(Buf.Span, dictStart + (int)dbo[blk], postStart, term);
            int count = Math.Min(DictBlock, NumTerms - blk * DictBlock);
            for (int i = 0; i < count; i++)
            {
                cur.Next();
                cb(Encoding.UTF8.GetString(term[..cur.Len]), cur.Df0, cur.Df1, cur.Post0, cur.Post1);
            }
        }
    }

    /// <summary>Every term of a field with its df, in dictionary order.</summary>
    public void ForEachTerm(int field, Action<string, int> cb) =>
        ForEachTerm((t, d0, d1, _, _) =>
        {
            int df = field == 0 ? d0 : d1;
            if (df > 0) cb(t, df);
        });

    internal int DictBlockCount => dictBlocks;

    /// <summary>First term (UTF-8 bytes) of dictionary block `blk` (for parallel range cuts in Vocabulary.Build).</summary>
    internal byte[] DictBlockFirstTerm(int blk)
    {
        var b = Buf.Span;
        int p = dictStart + (int)DictBlockOff[blk];
        int len = (int)Fmt.Varint(b, ref p);
        return b.Slice(p, len).ToArray();
    }

    /// <summary>First dictionary block that may contain terms &gt;= `key`.</summary>
    internal int FindStartBlock(ReadOnlySpan<byte> key) => Math.Max(0, FindBlock(key, strict: false));

    /// <summary>Zero-allocation streaming cursor over this segment's sorted UTF-8 dictionary (terms + total df).</summary>
    internal sealed class TermStream
    {
        readonly SegmentData seg;
        int blk, p, inBlk, blkCount;
        readonly byte[] term = new byte[256];
        public int Len, Df;
        public ReadOnlySpan<byte> TermSpan => term.AsSpan(0, Len);

        public TermStream(SegmentData seg, int startBlock)
        {
            this.seg = seg;
            blk = startBlock;
            inBlk = 0;
            blkCount = 0;
        }

        public bool MoveNext()
        {
            var b = seg.Buf.Span;
            if (inBlk >= blkCount)
            {
                if (blk >= seg.dictBlocks) return false;
                p = seg.dictStart + (int)seg.DictBlockOff[blk];
                blkCount = Math.Min(DictBlock, seg.NumTerms - blk * DictBlock);
                inBlk = 0;
                blk++;
            }
            int shared = inBlk > 0 ? (int)Fmt.Varint(b, ref p) : 0;
            int suf = (int)Fmt.Varint(b, ref p);
            b.Slice(p, suf).CopyTo(term.AsSpan(shared));
            p += suf;
            Len = shared + suf;
            int d0 = (int)Fmt.Varint(b, ref p);
            int d1 = (int)Fmt.Varint(b, ref p);
            if (d0 > 0) _ = Fmt.Varint(b, ref p);
            if (d1 > 0) _ = Fmt.Varint(b, ref p);
            Df = d0 + d1;
            inBlk++;
            return true;
        }
    }

    internal TermStream OpenTermStream(int startBlock = 0) => new(this, startBlock);

    public (string, int)[] PrefixTerms(int field, string prefix, byte[] pb, int limit)
    {
        string? key = pb.Length <= 3 ? $"{field}\0{limit}\0{prefix}" : null;
        if (key != null && prefixMemo.TryGetValue(key, out var hit)) return hit;
        var r = ScanPrefix(field, pb, limit);
        if (key != null) prefixMemo[key] = r;
        return r;
    }

    (string, int)[] ScanPrefix(int field, byte[] pb, int limit)
    {
        if (NumTerms == 0) return [];
        var top = new TopK<byte[]>(limit);
        Span<byte> term = stackalloc byte[256];
        int plen = pb.Length;
        var dbo = DictBlockOff;
        for (int blk = Math.Max(0, FindBlock(pb, true)); blk < dictBlocks; blk++)
        {
            var cur = new DictCursor(Buf.Span, dictStart + (int)dbo[blk], postStart, term);
            int count = Math.Min(DictBlock, NumTerms - blk * DictBlock);
            for (int i = 0; i < count; i++)
            {
                cur.Next();
                int len = cur.Len;
                int k = 0;
                while (k < plen && k < len && term[k] == pb[k]) k++;
                if (k == plen)
                {
                    int df = cur.Df(field);
                    if (df > 0 && top.WouldAdd(df)) top.Add(df, term[..len].ToArray());
                }
                else if (k < len && term[k] > pb[k]) goto done; // past the prefix range
            }
        }
        done:
        return top.Items.Select(x => (Encoding.UTF8.GetString(x.Item), x.Score)).ToArray();
    }

    // --- stored text --------------------------------------------------------------------------

    /// <summary>Dev aid: per-block cost of reading and decoding the store, and of alternative codecs.</summary>
    public void StoreBench()
    {
        if (storeRaw)
        {
            Console.WriteLine(storeDict != null ? "store: one zstd record per chunk (trained dictionary)" : "store: one raw record per chunk");
            return;
        }
        int nb = Math.Min(4000, storeBlocks);
        var comp = new byte[nb][];
        var raw = new byte[nb][];
        double T(Action a) { long t = System.Diagnostics.Stopwatch.GetTimestamp(); a(); return System.Diagnostics.Stopwatch.GetElapsedTime(t).TotalMilliseconds * 1000 / nb; }
        byte[] Read(int i)
        {
            var so = StoreOff;
            var b = new byte[so[i + 1] - so[i]];
            store.Read(b, so[i]);
            return b;
        }
        for (int i = 0; i < nb; i++) { comp[i] = Read(i); raw[i] = Inflate(comp[i]); }
        Console.WriteLine($"{nb} blocks: raw {raw.Average(x => x.Length):F0} B, deflate {comp.Average(x => x.Length):F0} B");
        Console.WriteLine($"  pread only      {T(() => { for (int i = 0; i < nb; i++) Read(i); }):F1}us");
        Console.WriteLine($"  pread + deflate {T(() => { for (int i = 0; i < nb; i++) Inflate(Read(i)); }):F1}us");
        Console.WriteLine($"  deflate only    {T(() => { for (int i = 0; i < nb; i++) Inflate(comp[i]); }):F1}us");
        var outBuf = new byte[1 << 20];
        foreach (int q in new[] { 4, 6, 9, 11 })
        {
            var br = new byte[nb][];
            for (int i = 0; i < nb; i++)
            {
                var dst = new byte[raw[i].Length + 1024];
                System.IO.Compression.BrotliEncoder.TryCompress(raw[i], dst, out int w, q, 22);
                br[i] = dst[..w];
            }
            double us = T(() => { for (int i = 0; i < nb; i++) System.IO.Compression.BrotliDecoder.TryDecompress(br[i], outBuf, out _); });
            Console.WriteLine($"  brotli q{q}: {br.Average(x => x.Length):F0} B, decode {us:F1}us");
        }
    }

    /// <summary>Dev aid: forget decompressed store blocks.</summary>
    public void ClearStoreCache() => blockCache.Clear();

    /// <summary>A chunk's stored record as written: raw, or zstd with the segment's dictionary.</summary>
    StoredChunk Record(ReadOnlySpan<byte> rec)
    {
        if (storeDict == null) return Segment.RecordAt(rec, 0);
        if (!ZstandardDecoder.TryGetMaxDecompressedLength(rec, out long size) || size > int.MaxValue)
            throw new InvalidDataException($"{Name}.store: zstd record without its size");
        int n = (int)size;
        byte[]? rented = n > 8192 ? Pool<byte>.Shared.Rent(n) : null;
        Span<byte> dst = rented != null ? rented.AsSpan(0, n) : stackalloc byte[8192];
        if (!decoders.TryTake(out var dec)) dec = new ZstandardDecoder(storeDict);
        try
        {
            dec.Reset();
            if (dec.Decompress(rec, dst, out _, out int got) != System.Buffers.OperationStatus.Done)
                throw new InvalidDataException($"{Name}.store: bad zstd record");
            return Segment.RecordAt(dst[..got], 0);
        }
        finally
        {
            decoders.Add(dec);
            if (rented != null) Pool<byte>.Shared.Return(rented);
        }
    }

    internal bool TryDocOffRange(int d, out MemPrefetch.Range r)
    {
        if (Buf.IsMapped && (uint)d < (uint)NumDocs)
        {
            r = new MemPrefetch.Range { Addr = Buf.Addr(docOffAt + d * 4), Len = 8 };
            return true;
        }
        r = default;
        return false;
    }

    internal bool TryDocDataRange(int d, out MemPrefetch.Range r)
    {
        if (Buf.IsMapped && (uint)d < (uint)NumDocs)
        {
            var docOff = DocOff;
            int off = (int)docOff[d];
            int len = (int)(docOff[d + 1] - docOff[d]);
            if (len > 0)
            {
                r = new MemPrefetch.Range { Addr = Buf.Addr(docData + off), Len = (nuint)len };
                return true;
            }
        }
        r = default;
        return false;
    }

    internal bool TryStoreOffRange(int c, out MemPrefetch.Range r)
    {
        if (storeRaw && Buf.IsMapped && (uint)c < (uint)storeBlocks)
        {
            r = new MemPrefetch.Range { Addr = Buf.Addr(storeOffAt + c * 4), Len = 8 };
            return true;
        }
        r = default;
        return false;
    }

    internal bool TryStoreChunkRange(int c, out MemPrefetch.Range r)
    {
        if (storeRaw && storeMap is { IsMapped: true } && (uint)c < (uint)storeBlocks)
        {
            var storeOff = StoreOff;
            int off = (int)storeOff[c];
            int len = (int)(storeOff[c + 1] - storeOff[c]);
            if (len > 0)
            {
                r = new MemPrefetch.Range { Addr = storeMap.Addr(off), Len = (nuint)len };
                return true;
            }
        }
        r = default;
        return false;
    }

    public StoredChunk ReadChunk(int c)
    {
        var storeOff = StoreOff;
        if (storeRaw)
        {
            // One small read: the chunk's record, straight from the file (the OS caches hot pages).
            int len = (int)(storeOff[c + 1] - storeOff[c]);
            if (storeMap != null) return Record(storeMap.AsSpan((int)storeOff[c], len));
            byte[]? rented = len > 4096 ? Pool<byte>.Shared.Rent(len) : null;
            Span<byte> stack = stackalloc byte[4096];
            Span<byte> buf = rented != null ? rented.AsSpan(0, len) : stack[..len];
            try
            {
                int got = 0;
                while (got < len)
                {
                    int r = store.Read(buf[got..], storeOff[c] + got);
                    if (r <= 0) throw new EndOfStreamException($"{Name}.store: short read");
                    got += r;
                }
                return Record(buf);
            }
            finally
            {
                if (rented != null) Pool<byte>.Shared.Return(rented);
            }
        }
        var storeFirst = StoreFirst;
        int lo = 0, hi = storeFirst.Length - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (storeFirst[mid] <= c) lo = mid;
            else hi = mid - 1;
        }
        if (!blockCache.TryGetValue(lo, out var block))
        {
            var raw = new byte[storeOff[lo + 1] - storeOff[lo]];
            int n = 0;
            while (n < raw.Length)
            {
                int r = store.Read(raw.AsSpan(n), storeOff[lo] + n);
                if (r <= 0) throw new EndOfStreamException($"{Name}.store: short read");
                n += r;
            }
            block = Inflate(raw);
            if (blockCache.Count >= 256) blockCache.Clear();
            blockCache[lo] = block;
        }
        return Segment.RecordAt(block, c - (int)storeFirst[lo]);
    }

    static byte[] Inflate(byte[] comp)
    {
        using var ds = new DeflateStream(new MemoryStream(comp), CompressionMode.Decompress);
        using var ms = new MemoryStream(comp.Length * 4);
        ds.CopyTo(ms);
        return ms.ToArray();
    }
}

/// <summary>A segment as seen by one index view: shared immutable data plus its own deletions.</summary>
internal sealed class FrozenSegment : Segment
{
    public readonly SegmentData Data;
    /// <summary>Deletions not yet written to a .del file.</summary>
    public bool DelDirty;
    public string? DelFile;
    /// <summary>The checksum of DelFile as written (null: none recorded, a file from before checksums).</summary>
    public uint? DelCrc;

    public FrozenSegment(SegmentData data, byte[]? deleted, string? delFile)
    {
        Data = data;
        DelFile = delFile;
        Name = data.Name;
        NumDocs = data.NumDocs;
        NumChunks = data.NumChunks;
        SumLen = data.SumLen;
        ChunkDoc = data.ChunkDoc;
        DocStartBits = data.DocStartBits;
        DocEndBits = data.DocEndBits;
        if (deleted != null && deleted.Length != data.NumDocs)
            throw new InvalidDataException($"{data.Name}: corrupt deletion file ({deleted.Length} != {data.NumDocs})");
        Deleted = deleted ?? new byte[data.NumDocs];
        foreach (byte x in Deleted) NumDeleted += x;
    }

    public override ReadOnlySpan<byte> ChunkLenSpan(int field) => Data.ChunkLenSpan(field);

    public override DocEntry Doc(int d) => Data.Doc(d);
    internal override string IdOf(int d) => Data.DocId(d);
    private protected override bool KeepIdHashes => true;

    public override bool Lookup(int field, string term, byte[] termBytes, out TermRef r)
    {
        r = default;
        return Data.Lookup(field, termBytes, out r.Df, out r.Post);
    }

    public override void LookupBoth(string term, byte[] termBytes, out TermRef r0, out TermRef r1)
    {
        r0 = default;
        r1 = default;
        Data.LookupBoth(termBytes, out r0.Df, out r0.Post, out r1.Df, out r1.Post);
    }

    public override int Decode(in TermRef r, uint[] ids, uint[] tfs)
    {
        int n = Postings.Decode(Data.Buf, r.Post, r.Df, ids, tfs);
        if (n > 0 && ids[n - 1] >= (uint)NumChunks) throw new InvalidDataException($"{Name}: corrupt postings");
        return n;
    }

    public override void OrIdsInto(in TermRef r, ulong[] dst) => Postings.OrIdsInto(Data.Buf, r.Post, r.Df, dst);

    public override int DecodeFiltered(in TermRef r, int[] cand, int nCand, uint[] ids, uint[] tfs, uint[] tmpA, uint[] tmpB) =>
        Postings.DecodeFiltered(Data.Buf, r.Post, r.Df, cand, nCand, ids, tfs, tmpA, tmpB);

    public override IReadOnlyList<(string Term, int Df)> PrefixTerms(int field, string prefix, byte[] pb, int limit) =>
        Data.PrefixTerms(field, prefix, pb, limit);

    public override StoredChunk ReadChunk(int c) => Data.ReadChunk(c);

    public override FacetIndex Facets => Data.Facets;

    public override string? DocFacetsJson(int d, IReadOnlySet<string>? only = null) => Data.Facets.DocJson(d, only);

    public override int DocChunks(int d, out int first)
    {
        first = (int)Data.DocFirst[d];
        return (int)Data.DocFirst[d + 1] - first;
    }

    public override int VectorDims => Data.Vectors?.Dims ?? 0;

    public override void SearchVectors(ReadOnlySpan<float> qNorm, ReadOnlySpan<sbyte> qQuant, float qScale,
        byte[] excl, bool exclAny, int limit, float minScore, List<(int Doc, float Score)> top,
        int[]? localGroups = null, int maxPerGroup = 0, int probes = 0)
        => Data.Vectors?.Search(qNorm, qQuant, qScale, excl, exclAny, limit, minScore, top, localGroups, maxPerGroup, probes);
}
