using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Rapu;

/// <summary>
/// Builds one segment (format v3, see SegmentData and Postings) from documents: tokenizes in
/// parallel (zero-alloc per-thread vocabularies merged in UTF-8 order), optionally reorders docs by
/// graph bisection, inverts and encodes postings in parallel, compresses stored chunks in parallel
/// slabs, and streams &lt;name&gt;.seg and &lt;name&gt;.store directly to disk.
/// Indexing rules: the title is indexed on every chunk of its doc (field 0), the chunk text in field 1;
/// per chunk and field a length code (Fmt.LenCode).
/// </summary>
internal static class SegmentWriter
{
    /// <summary>Docs below this count aren't reordered (small segments merge soon anyway).</summary>
    public const int ReorderMinDocs = 20_000;
    const int StoreBlockBytes = 8 << 10;
    /// <summary>
    /// Stored text layout. Default: one record per chunk (one read per snippet), each zstd-compressed on its own
    /// with a dictionary trained on the segment's records (~2.6x smaller than raw on product text, ~2us to decode
    /// a record). DOCSEARCH_STORE=raw: uncompressed records; =deflate: 8KB deflated blocks (the oldest layout).
    /// </summary>
    static readonly string StoreMode = Tuning.Get("DOCSEARCH_STORE") ?? "zstd";
    static readonly bool RawStore = StoreMode != "deflate";
    /// <summary>Fewer chunks than this: records stay raw (too few to train a dictionary on, and merged away soon).</summary>
    const int ZstdMinChunks = 2000;
    const int ZstdDictBytes = 256 << 10, ZstdSamples = 50_000;
    /// <summary>
    /// The most a segment's files can hold: offsets into a .seg are signed 32-bit (it is addressed as one span), and
    /// offsets into a .store unsigned 32-bit. A part that would pass either is written as two segments instead.
    /// </summary>
    public const long MaxSegBytes = int.MaxValue - (16L << 20), MaxStoreBytes = uint.MaxValue;

    static SegmentTooLargeException TooLarge(int docs, int chunks, string file, long bytes, long max) =>
        new($"a segment of {docs} docs / {chunks} chunks needs a {file} of {bytes >> 20} MB (the limit is {max >> 20} MB)");
    /// <summary>Zstandard level for stored text when the caller gives none (DOCSEARCH_ZSTD_LEVEL in the command-line tool).</summary>
    internal static readonly int DefaultCompressionLevel = int.TryParse(Tuning.Get("DOCSEARCH_ZSTD_LEVEL"), out int zl) ? zl : 3;

    /// <summary>Flat per-partition tokenized postings (avoids millions of tiny per-chunk arrays).</summary>
    sealed class TokPart
    {
        public int DocFrom, DocTo;
        public List<string> Terms = new();
        public List<int> Ids = new(), Tfs = new();
        /// <summary>Per doc (indexed by d - DocFrom): slice in Ids/Tfs for title, word count of title, slice in Chunks.</summary>
        public int[] TitleStart = [], TitleCount = [], TitleWordLen = [];
        public int[] DocChunkStart = [], DocChunkCount = [];
        /// <summary>Per chunk in this partition: slice in Ids/Tfs and word count.</summary>
        public List<int> ChunkStart = new(), ChunkCount = new(), ChunkWordLen = new();
    }

    /// <summary>Global tokenized corpus view across all partitions.</summary>
    sealed class TokCorpus
    {
        public required TokPart[] Parts;
        public required int[] DocPart;
        public required byte[][] TermBytes; // sorted in UTF-8 byte order; index == global term id
        public int NumTerms => TermBytes.Length;
    }

    /// <summary>One segment named `name` (freezes, small merges).</summary>
    public static (int Docs, int Chunks) Write(IIndexStorage dir, string name, IReadOnlyList<DocInput> docs, bool reorder,
        Action<string>? log = null, int compressionLevel = 0)
    {
        var r = Write(dir, () => name, docs, reorder, int.MaxValue, log, compressionLevel: compressionLevel);
        return (r[0].Docs, r[0].Chunks);
    }

    /// <summary>
    /// Segments of at most about maxChunks chunks each (balanced), named by newName. With reorder the
    /// docs are ordered once, over all of them, and the parts are consecutive ranges of that order.
    /// `enqueueWrite`: optional background disk writer so disk flushes overlap the next segment's CPU.
    /// </summary>
    public static List<(string Name, int Docs, int Chunks)> Write(IIndexStorage dir, Func<string> newName, IReadOnlyList<DocInput> docs,
        bool reorder, int maxChunks, Action<string>? log = null, Action<Action>? enqueueWrite = null, long maxSegBytes = MaxSegBytes,
        long maxStoreBytes = MaxStoreBytes, int compressionLevel = 0)
    {
        if (compressionLevel == 0) compressionLevel = DefaultCompressionLevel;
        log ??= _ => { };
        var sw = Stopwatch.StartNew();
        void Mark(string what) => log($"  {what}: {sw.ElapsedMilliseconds}ms");
        int nDocs = docs.Count;

        // 1. Tokenize in parallel with thread-local vocabularies (zero per-word string allocations,
        //    zero ConcurrentDictionary contention), then merge vocabularies directly in UTF-8 byte order.
        var corpus = TokenizeAll(docs);
        Mark($"tokenized {nDocs} docs, {corpus.NumTerms} terms");

        // 2. Doc order.
        int[] order;
        if (reorder && nDocs >= ReorderMinDocs) order = DocOrder(corpus, nDocs, log);
        else
        {
            order = new int[nDocs];
            for (int i = 0; i < nDocs; i++) order[i] = i;
        }
        if (reorder) Mark("reordered");

        // 3. Cut the ordered docs into parts of balanced size (each part one segment).
        long total = 0;
        for (int d = 0; d < nDocs; d++) total += docs[d].Chunks.Count;
        int k = (int)Math.Max(1, (total + maxChunks - 1) / maxChunks);
        var res = new List<(string, int, int)>();
        if (nDocs == 0)
        {
            string name = newName();
            var (pd, pc) = WritePart(dir, name, docs, corpus, [], false, log, sw, enqueueWrite, maxSegBytes, maxStoreBytes, compressionLevel);
            res.Add((name, pd, pc));
            return res;
        }
        bool reordered = reorder && nDocs >= ReorderMinDocs;
        // One part, order[from..to): when it comes out bigger than a segment file can be, it is cut in two (by
        // chunks) and each half written instead. Sizes are known before any byte reaches the disk.
        void WriteRange(int from, int to)
        {
            string name = newName();
            try
            {
                var (pd, pc) = WritePart(dir, name, docs, corpus, order[from..to], reordered, log, sw, enqueueWrite, maxSegBytes, maxStoreBytes, compressionLevel);
                res.Add((name, pd, pc));
            }
            catch (SegmentTooLargeException e) when (to - from > 1)
            {
                log($"  {e.Message}: writing it as two segments");
                long half = 0, all = 0;
                for (int i = from; i < to; i++) all += docs[order[i]].Chunks.Count;
                int mid = from;
                while (mid < to - 1 && (half += docs[order[mid]].Chunks.Count) * 2 < all) mid++;
                mid = Math.Clamp(mid + 1, from + 1, to - 1);
                WriteRange(from, mid);
                WriteRange(mid, to);
            }
        }

        long acc = 0;
        int cut = 0, start = 0;
        for (int i = 0; i < nDocs; i++)
        {
            acc += docs[order[i]].Chunks.Count;
            if (i == nDocs - 1 || acc * k >= total * (cut + 1))
            {
                WriteRange(start, i + 1);
                cut++;
                start = i + 1;
            }
        }
        return res;
    }

    static TokCorpus TokenizeAll(IReadOnlyList<DocInput> docs)
    {
        int nDocs = docs.Count;
        if (nDocs == 0) return new TokCorpus { Parts = [], DocPart = [], TermBytes = [] };

        int nParts = Math.Clamp(Environment.ProcessorCount * 2, 1, Math.Max(1, (nDocs + 255) / 256));
        var parts = new TokPart[nParts];
        var docPart = new int[nDocs];

        Parallel.For(0, nParts, p =>
        {
            int dFrom = (int)((long)nDocs * p / nParts);
            int dTo = (int)((long)nDocs * (p + 1) / nParts);
            int count = dTo - dFrom;
            var tp = new TokPart
            {
                DocFrom = dFrom,
                DocTo = dTo,
                TitleStart = new int[count],
                TitleCount = new int[count],
                TitleWordLen = new int[count],
                DocChunkStart = new int[count],
                DocChunkCount = new int[count],
            };
            var localMap = new Dictionary<string, int>(Math.Min(65536, Math.Max(256, count * 8)), StringComparer.Ordinal);
            var lookup = localMap.GetAlternateLookup<ReadOnlySpan<char>>();
            var terms = tp.Terms;
            var ids = tp.Ids;
            var tfs = tp.Tfs;
            int[] epoch = new int[4096];
            int[] tfBuf = new int[4096];
            int[] compatEpoch = new int[4096];
            int curEpoch = 0, curCompatEpoch = 0;
            var touched = new List<int>(128);
            var compatIds = new List<int>(32);

            int Intern(ReadOnlySpan<char> word)
            {
                if (!lookup.TryGetValue(word, out int lid))
                {
                    string s = word.ToString();
                    lid = terms.Count;
                    terms.Add(s);
                    localMap[s] = lid;
                    if (lid >= epoch.Length)
                    {
                        int next = epoch.Length * 2;
                        Array.Resize(ref epoch, next);
                        Array.Resize(ref tfBuf, next);
                        Array.Resize(ref compatEpoch, next);
                    }
                }
                return lid;
            }

            void CountTitle(string? text, out int start, out int distinct, out int wordLen)
            {
                start = ids.Count;
                compatIds.Clear();
                if (string.IsNullOrEmpty(text))
                {
                    distinct = 0;
                    wordLen = 0;
                    return;
                }
                int compatAt = TitleIntent.CompatIndex(text);
                Span<char> scratch = stackalloc char[Tokenizer.MaxTokenLen];
                curEpoch++;
                if (curEpoch == int.MaxValue) { Array.Clear(epoch); curEpoch = 1; }
                if (compatAt != int.MaxValue)
                {
                    curCompatEpoch++;
                    if (curCompatEpoch == int.MaxValue) { Array.Clear(compatEpoch); curCompatEpoch = 1; }
                }
                touched.Clear();
                int wl = 0;
                var words = new Tokenizer.Words(text, scratch);
                while (words.Next())
                {
                    int lid = Intern(words.Word);
                    if (wl < compatAt)
                    {
                        // Cap title TF at 1 so repeating a keyword in a long title doesn't beat a concise title.
                        if (epoch[lid] != curEpoch)
                        {
                            epoch[lid] = curEpoch;
                            tfBuf[lid] = 1;
                            touched.Add(lid);
                        }
                    }
                    else if (compatEpoch[lid] != curCompatEpoch)
                    {
                        compatEpoch[lid] = curCompatEpoch;
                        compatIds.Add(lid);
                    }
                    wl++;
                }
                wordLen = wl;
                distinct = touched.Count;
                for (int k = 0; k < distinct; k++)
                {
                    int lid = touched[k];
                    ids.Add(lid);
                    tfs.Add(tfBuf[lid]);
                }
            }

            void CountChunk(string? text, out int start, out int distinct, out int wordLen)
            {
                start = ids.Count;
                if (string.IsNullOrEmpty(text) && compatIds.Count == 0)
                {
                    distinct = 0;
                    wordLen = 0;
                    return;
                }
                Span<char> scratch = stackalloc char[Tokenizer.MaxTokenLen];
                curEpoch++;
                if (curEpoch == int.MaxValue) { Array.Clear(epoch); curEpoch = 1; }
                touched.Clear();
                int wl = 0;
                if (!string.IsNullOrEmpty(text))
                {
                    var words = new Tokenizer.Words(text, scratch);
                    while (words.Next())
                    {
                        wl++;
                        int lid = Intern(words.Word);
                        if (epoch[lid] != curEpoch)
                        {
                            epoch[lid] = curEpoch;
                            tfBuf[lid] = 1;
                            touched.Add(lid);
                        }
                        else
                        {
                            tfBuf[lid]++;
                        }
                    }
                }
                // Title compatibility-clause tokens are still searchable at body weight (tf=1 if absent from chunk).
                for (int k = 0; k < compatIds.Count; k++)
                {
                    int lid = compatIds[k];
                    if (epoch[lid] != curEpoch)
                    {
                        epoch[lid] = curEpoch;
                        tfBuf[lid] = 1;
                        touched.Add(lid);
                        wl++;
                    }
                }
                wordLen = wl;
                distinct = touched.Count;
                for (int k = 0; k < distinct; k++)
                {
                    int lid = touched[k];
                    ids.Add(lid);
                    tfs.Add(tfBuf[lid]);
                }
            }

            for (int d = dFrom; d < dTo; d++)
            {
                docPart[d] = p;
                int di = d - dFrom;
                var doc = docs[d];
                CountTitle(doc.Title, out tp.TitleStart[di], out tp.TitleCount[di], out tp.TitleWordLen[di]);
                tp.DocChunkStart[di] = tp.ChunkStart.Count;
                tp.DocChunkCount[di] = doc.Chunks.Count;
                for (int c = 0; c < doc.Chunks.Count; c++)
                {
                    CountChunk(doc.Chunks[c].Text, out int cs, out int cc, out int cw);
                    tp.ChunkStart.Add(cs);
                    tp.ChunkCount.Add(cc);
                    tp.ChunkWordLen.Add(cw);
                }
            }
            parts[p] = tp;
        });

        // Sort each partition's unique terms by UTF-8 bytes in parallel, then k-way merge into sorted global ids.
        var partBytes = new byte[nParts][][];
        var partOrder = new int[nParts][];
        Parallel.For(0, nParts, p =>
        {
            var terms = parts[p].Terms;
            int m = terms.Count;
            var bs = new byte[m][];
            var ord = new int[m];
            for (int i = 0; i < m; i++)
            {
                bs[i] = Encoding.UTF8.GetBytes(terms[i]);
                ord[i] = i;
            }
            Array.Sort(ord, (a, b) => bs[a].AsSpan().SequenceCompareTo(bs[b]));
            partBytes[p] = bs;
            partOrder[p] = ord;
            parts[p].Terms = []; // release string references early
        });

        long totalLocal = 0;
        int biggestPart = 0;
        for (int p = 0; p < nParts; p++)
        {
            totalLocal += partOrder[p].Length;
            if (partOrder[p].Length > partOrder[biggestPart].Length) biggestPart = p;
        }

        int nr = totalLocal >= 200_000 ? Math.Min(64, Environment.ProcessorCount * 2) : 1;
        if (partOrder[biggestPart].Length < nr * 4) nr = 1;

        var cuts = new byte[nr - 1][];
        for (int i = 1; i < nr; i++)
        {
            int idx = (int)((long)partOrder[biggestPart].Length * i / nr);
            cuts[i - 1] = partBytes[biggestPart][partOrder[biggestPart][idx]];
        }

        var bounds = new int[nParts][];
        Parallel.For(0, nParts, p =>
        {
            var b = bounds[p] = new int[nr + 1];
            var bs = partBytes[p];
            var ord = partOrder[p];
            b[nr] = ord.Length;
            for (int i = 1; i < nr; i++)
            {
                int lo = b[i - 1], hi = ord.Length;
                var key = cuts[i - 1];
                while (lo < hi)
                {
                    int mid = (lo + hi) >>> 1;
                    if (bs[ord[mid]].AsSpan().SequenceCompareTo(key) < 0) lo = mid + 1;
                    else hi = mid;
                }
                b[i] = lo;
            }
        });

        var remap = new int[nParts][];
        for (int p = 0; p < nParts; p++) remap[p] = new int[partOrder[p].Length];

        var rangeTerms = new byte[nr][][];
        Parallel.For(0, nr, ri =>
        {
            var pos = new int[nParts];
            var heap = new PriorityQueue<int, int>(nParts, new MergeComparer(partBytes, partOrder, pos));
            for (int p = 0; p < nParts; p++)
            {
                pos[p] = bounds[p][ri];
                if (pos[p] < bounds[p][ri + 1]) heap.Enqueue(p, p);
            }
            var outBytes = new List<byte[]>();
            int g = -1;
            byte[]? last = null;
            while (heap.Count > 0)
            {
                int p = heap.Dequeue();
                int sortedPos = pos[p];
                int origId = partOrder[p][sortedPos];
                var tb = partBytes[p][origId];
                if (last == null || !tb.AsSpan().SequenceEqual(last))
                {
                    g++;
                    outBytes.Add(tb);
                    last = tb;
                }
                remap[p][origId] = g;
                if (++pos[p] < bounds[p][ri + 1]) heap.Enqueue(p, p);
            }
            rangeTerms[ri] = outBytes.ToArray();
        });

        var rangeOff = new int[nr + 1];
        for (int ri = 0; ri < nr; ri++) rangeOff[ri + 1] = rangeOff[ri] + rangeTerms[ri].Length;
        var globalBytes = new byte[rangeOff[nr]][];
        for (int ri = 0; ri < nr; ri++) rangeTerms[ri].CopyTo(globalBytes, rangeOff[ri]);

        // Add per-range offset to remap and remap each partition's flat Ids in parallel.
        Parallel.For(0, nParts, p =>
        {
            var rm = remap[p];
            var ord = partOrder[p];
            for (int ri = 1; ri < nr; ri++)
            {
                int add = rangeOff[ri];
                for (int s = bounds[p][ri]; s < bounds[p][ri + 1]; s++) rm[ord[s]] += add;
            }
            var idSpan = CollectionsMarshal.AsSpan(parts[p].Ids);
            for (int i = 0; i < idSpan.Length; i++) idSpan[i] = rm[idSpan[i]];
        });

        return new TokCorpus { Parts = parts, DocPart = docPart, TermBytes = globalBytes };
    }

    sealed class MergeComparer(byte[][][] bytes, int[][] ord, int[] pos) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            int c = bytes[a][ord[a][pos[a]]].AsSpan().SequenceCompareTo(bytes[b][ord[b][pos[b]]]);
            return c != 0 ? c : a.CompareTo(b);
        }
    }

    /// <summary>Write one segment of the docs order[0..] (already tokenized).</summary>
    static (int Docs, int Chunks) WritePart(IIndexStorage dir, string name, IReadOnlyList<DocInput> docs, TokCorpus corpus,
        int[] order, bool reordered, Action<string> log, Stopwatch sw, Action<Action>? enqueueWrite, long maxSegBytes, long maxStoreBytes, int compressionLevel)
    {
        void Mark(string what) => log($"  {what}: {sw.ElapsedMilliseconds}ms");
        int nDocs = order.Length;
        int idSpace = corpus.NumTerms;
        var parts = corpus.Parts;
        var docPart = corpus.DocPart;

        // Chunk ids in the new order, lengths.
        var docFirst = new uint[nDocs + 1];
        int nChunks = 0;
        for (int i = 0; i < nDocs; i++)
        {
            docFirst[i] = (uint)nChunks;
            nChunks += docs[order[i]].Chunks.Count;
        }
        docFirst[nDocs] = (uint)nChunks;
        var lens = new[] { new byte[nChunks], new byte[nChunks] };
        var sumLen = new double[Fmt.NumFields];
        for (int i = 0; i < nDocs; i++)
        {
            int d = order[i];
            var tp = parts[docPart[d]];
            int di = d - tp.DocFrom;
            byte tCode = (byte)Fmt.LenCode(tp.TitleWordLen[di]);
            double tDec = Fmt.LenDecode(tCode);
            int cStart = tp.DocChunkStart[di];
            int cCount = tp.DocChunkCount[di];
            int c0 = (int)docFirst[i];
            for (int j = 0; j < cCount; j++)
            {
                int c = c0 + j;
                lens[0][c] = tCode;
                byte bCode = (byte)Fmt.LenCode(tp.ChunkWordLen[cStart + j]);
                lens[1][c] = bCode;
                sumLen[0] += tDec;
                sumLen[1] += Fmt.LenDecode(bCode);
            }
        }

        // 4. Postings, per field: parallel slice count -> prefix sum -> lock-free parallel scatter (ascending chunk order).
        // Each slice holds 24 bytes per term, so slices are capped at 240 MB in all and, for a small segment, at about
        // 12 bytes per token: without that, a 60k-doc segment spent more on slices than on its postings.
        long tokens = 0;
        foreach (var tp in parts) tokens += tp.Ids.Count;
        int maxInvSlices = idSpace > 0
            ? (int)Math.Max(1, Math.Min(Math.Min(Environment.ProcessorCount, 10_000_000 / idSpace), tokens / (2L * idSpace)))
            : 1;
        int nInvSlices = nDocs >= 4096 ? Math.Min(maxInvSlices, Math.Max(1, nDocs / 1024)) : 1;
        var sliceDfs0 = new int[nInvSlices][];
        var sliceDfs1 = new int[nInvSlices][];
        for (int s = 0; s < nInvSlices; s++)
        {
            sliceDfs0[s] = new int[idSpace];
            sliceDfs1[s] = new int[idSpace];
        }
        Parallel.For(0, nInvSlices, s =>
        {
            int iFrom = (int)((long)nDocs * s / nInvSlices);
            int iTo = (int)((long)nDocs * (s + 1) / nInvSlices);
            var d0 = sliceDfs0[s];
            var d1 = sliceDfs1[s];
            for (int i = iFrom; i < iTo; i++)
            {
                int d = order[i];
                var tp = parts[docPart[d]];
                int di = d - tp.DocFrom;
                var idSpan = CollectionsMarshal.AsSpan(tp.Ids);
                int cCount = tp.DocChunkCount[di];
                if (cCount == 0) continue;
                int ts = tp.TitleStart[di], tc = tp.TitleCount[di];
                for (int k = 0; k < tc; k++) d0[idSpan[ts + k]] += cCount;
                int cBase = tp.DocChunkStart[di];
                for (int j = 0; j < cCount; j++)
                {
                    int cs = tp.ChunkStart[cBase + j], cc = tp.ChunkCount[cBase + j];
                    for (int k = 0; k < cc; k++) d1[idSpan[cs + k]]++;
                }
            }
        });
        var dfs = new[] { new int[idSpace], new int[idSpace] };
        var start = new[] { new long[idSpace + 1], new long[idSpace + 1] };
        var sliceOff0 = new long[nInvSlices][];
        var sliceOff1 = new long[nInvSlices][];
        for (int s = 0; s < nInvSlices; s++)
        {
            sliceOff0[s] = new long[idSpace];
            sliceOff1[s] = new long[idSpace];
        }
        long acc0 = 0, acc1 = 0;
        for (int id = 0; id < idSpace; id++)
        {
            start[0][id] = acc0;
            start[1][id] = acc1;
            int sum0 = 0, sum1 = 0;
            for (int s = 0; s < nInvSlices; s++)
            {
                sliceOff0[s][id] = acc0 + sum0;
                sum0 += sliceDfs0[s][id];
                sliceOff1[s][id] = acc1 + sum1;
                sum1 += sliceDfs1[s][id];
            }
            dfs[0][id] = sum0;
            dfs[1][id] = sum1;
            acc0 += sum0;
            acc1 += sum1;
        }
        start[0][idSpace] = acc0;
        start[1][idSpace] = acc1;
        sliceDfs0 = null!;
        sliceDfs1 = null!;

        var pIds = new[] { new uint[acc0], new uint[acc1] };
        var pTfs = new[] { new uint[acc0], new uint[acc1] };
        Parallel.For(0, nInvSlices, s =>
        {
            int iFrom = (int)((long)nDocs * s / nInvSlices);
            int iTo = (int)((long)nDocs * (s + 1) / nInvSlices);
            var off0 = sliceOff0[s];
            var off1 = sliceOff1[s];
            uint[] pIds0 = pIds[0], pTfs0 = pTfs[0], pIds1 = pIds[1], pTfs1 = pTfs[1];
            for (int i = iFrom; i < iTo; i++)
            {
                int d = order[i];
                var tp = parts[docPart[d]];
                int di = d - tp.DocFrom;
                var idSpan = CollectionsMarshal.AsSpan(tp.Ids);
                var tfSpan = CollectionsMarshal.AsSpan(tp.Tfs);
                int cCount = tp.DocChunkCount[di];
                int ts = tp.TitleStart[di], tc = tp.TitleCount[di];
                int cBase = tp.DocChunkStart[di];
                uint c0 = docFirst[i];
                for (int j = 0; j < cCount; j++)
                {
                    uint c = c0 + (uint)j;
                    for (int k = 0; k < tc; k++)
                    {
                        int id = idSpan[ts + k];
                        long at = off0[id]++;
                        pIds0[at] = c;
                        pTfs0[at] = (uint)tfSpan[ts + k];
                    }
                    int cs = tp.ChunkStart[cBase + j], cc = tp.ChunkCount[cBase + j];
                    for (int k = 0; k < cc; k++)
                    {
                        int id = idSpan[cs + k];
                        long at = off1[id]++;
                        pIds1[at] = c;
                        pTfs1[at] = (uint)tfSpan[cs + k];
                    }
                }
            }
        });
        sliceOff0 = null!;
        sliceOff1 = null!;
        Mark($"inverted {pIds[0].Length + pIds[1].Length} postings");

        // 5. Active terms are already in exact UTF-8 byte order from TokenizeAll.
        int nActive = 0;
        for (int id = 0; id < idSpace; id++)
            if (dfs[0][id] + dfs[1][id] > 0) nActive++;
        var sorted = new int[nActive];
        for (int id = 0, w = 0; id < idSpace; id++)
            if (dfs[0][id] + dfs[1][id] > 0) sorted[w++] = id;

        // 6. Encode postings in parallel slices (zero-delegate inline BM25 saturation), then build dictionary.
        var lenNorm = new double[2][];
        for (int f = 0; f < 2; f++)
        {
            double a = Fmt.K1 * (1 - Fmt.B[f]);
            double bt = Fmt.K1 * Fmt.B[f] / SegmentData.AvgOf(sumLen[f], nChunks);
            lenNorm[f] = new double[256];
            for (int code = 0; code < 256; code++) lenNorm[f][code] = a + bt * Fmt.LenDecode(code);
        }
        int nEncSlices = nActive >= 1024 ? Math.Clamp(Environment.ProcessorCount * 2, 1, Math.Max(1, nActive / 256)) : 1;
        var postSlices = new ByteBuf[nEncSlices];
        var postOff0 = new int[nActive];
        var postOff1 = new int[nActive];
        Parallel.For(0, nEncSlices, e =>
        {
            int from = (int)((long)nActive * e / nEncSlices);
            int to = (int)((long)nActive * (e + 1) / nEncSlices);
            var buf = new ByteBuf(Math.Max(1 << 16, (int)((acc0 + acc1) * 2 / nEncSlices)));
            var l0 = lens[0];
            var l1 = lens[1];
            var ln0 = lenNorm[0];
            var ln1 = lenNorm[1];
            for (int si = from; si < to; si++)
            {
                int id = sorted[si];
                int df0 = dfs[0][id];
                if (df0 > 0)
                {
                    postOff0[si] = buf.Length;
                    Postings.Encode(buf, pIds[0].AsSpan((int)start[0][id], df0), pTfs[0].AsSpan((int)start[0][id], df0), l0, ln0);
                }
                int df1 = dfs[1][id];
                if (df1 > 0)
                {
                    postOff1[si] = buf.Length;
                    Postings.Encode(buf, pIds[1].AsSpan((int)start[1][id], df1), pTfs[1].AsSpan((int)start[1][id], df1), l1, ln1);
                }
            }
            postSlices[e] = buf;
        });
        pIds = null!;
        pTfs = null!;

        var sliceBase = new int[nEncSlices + 1];
        long postLong = 8; // + 8 bytes zero padding for unaligned loads
        foreach (var ps in postSlices) postLong += ps.Length;
        if (postLong > maxSegBytes) throw TooLarge(nDocs, nChunks, ".seg", postLong, maxSegBytes);
        for (int e = 0; e < nEncSlices; e++) sliceBase[e + 1] = sliceBase[e] + postSlices[e].Length;
        int postTotalBytes = (int)postLong;

        var dict = new ByteBuf(Math.Max(1 << 16, nActive * 16));
        var blockOff = new List<uint>((nActive + SegmentData.DictBlock - 1) / SegmentData.DictBlock);
        byte[] prevTerm = [];
        int prevOff = 0;
        var termBytes = corpus.TermBytes;
        for (int e = 0; e < nEncSlices; e++)
        {
            int from = (int)((long)nActive * e / nEncSlices);
            int to = (int)((long)nActive * (e + 1) / nEncSlices);
            int bOff = sliceBase[e];
            for (int i = from; i < to; i++)
            {
                int id = sorted[i];
                var tb = termBytes[id];
                bool first = i % SegmentData.DictBlock == 0;
                if (first)
                {
                    blockOff.Add((uint)dict.Length);
                    dict.Varint((uint)tb.Length);
                    dict.Bytes(tb);
                }
                else
                {
                    int shared = 0;
                    while (shared < tb.Length && shared < prevTerm.Length && tb[shared] == prevTerm[shared]) shared++;
                    dict.Varint((uint)shared);
                    dict.Varint((uint)(tb.Length - shared));
                    dict.Bytes(tb.AsSpan(shared));
                }
                int df0 = dfs[0][id], df1 = dfs[1][id];
                dict.Varint((uint)df0);
                dict.Varint((uint)df1);
                bool firstList = first;
                if (df0 > 0)
                {
                    int abs = bOff + postOff0[i];
                    dict.Varint((uint)(firstList ? abs : abs - prevOff));
                    prevOff = abs;
                    firstList = false;
                }
                if (df1 > 0)
                {
                    int abs = bOff + postOff1[i];
                    dict.Varint((uint)(firstList ? abs : abs - prevOff));
                    prevOff = abs;
                }
                prevTerm = tb;
            }
        }
        Mark($"encoded postings {postTotalBytes >> 20}MB, dictionary {dict.Length >> 20}MB");

        // 7. Stored text, in chunk order: slab-packed zstd/raw records (parallel, zero per-chunk byte[] allocs),
        //    or 8KB deflated blocks (legacy deflate mode).
        byte[]? zdict = null;
        ByteBuf[] storeSlabs;
        uint[] storeFirstArr, storeOff;
        if (RawStore)
        {
            storeFirstArr = new uint[nChunks + 1];
            for (int c = 0; c <= nChunks; c++) storeFirstArr[c] = (uint)c;
            storeOff = new uint[nChunks + 1];
            if (StoreMode == "zstd" && nChunks >= ZstdMinChunks)
                zdict = TrainStoreDict(docs, order, nChunks);

            int nStoreSlices = nDocs >= 1024 ? Math.Clamp(Environment.ProcessorCount * 2, 1, Math.Max(1, nDocs / 256)) : 1;
            storeSlabs = new ByteBuf[nStoreSlices];
            using var cd = zdict != null ? ZstandardDictionary.Create(zdict, compressionLevel) : null;
            Parallel.For(0, nStoreSlices, s =>
            {
                int iFrom = (int)((long)nDocs * s / nStoreSlices);
                int iTo = (int)((long)nDocs * (s + 1) / nStoreSlices);
                int estChunks = (int)(docFirst[iTo] - docFirst[iFrom]);
                var slab = new ByteBuf(Math.Max(1 << 16, estChunks * 256));
                var raw = new ByteBuf(4096);
                byte[] dst = [];
                using var enc = cd != null ? new ZstandardEncoder(cd) : null;
                for (int i = iFrom; i < iTo; i++)
                {
                    int c = (int)docFirst[i];
                    foreach (var (text, loc) in docs[order[i]].Chunks)
                    {
                        raw.Length = 0;
                        raw.Str(text);
                        raw.Str(loc ?? "");
                        if (enc != null)
                        {
                            int maxOut = (int)ZstandardEncoder.GetMaxCompressedLength(raw.Length);
                            if (dst.Length < maxOut) dst = new byte[Math.Max(maxOut, dst.Length * 2)];
                            enc.Reset();
                            enc.SetSourceLength(raw.Length);
                            if (enc.Compress(raw.Span, dst, out _, out int w, true) != System.Buffers.OperationStatus.Done)
                                throw new InvalidOperationException("zstd: record did not compress");
                            slab.Bytes(dst.AsSpan(0, w));
                            storeOff[c + 1] = (uint)w;
                        }
                        else
                        {
                            slab.Bytes(raw.Span);
                            storeOff[c + 1] = (uint)raw.Length;
                        }
                        c++;
                    }
                }
                storeSlabs[s] = slab;
            });
            long storeLong = 0;
            for (int c = 1; c <= nChunks; c++) storeLong += storeOff[c];
            if (storeLong > maxStoreBytes) throw TooLarge(nDocs, nChunks, ".store", storeLong, maxStoreBytes);
            for (int c = 0; c < nChunks; c++) storeOff[c + 1] = storeOff[c] + storeOff[c + 1];
            if (zdict != null) Mark($"store dictionary {zdict.Length >> 10}KB");
            Mark($"store {storeOff[^1] >> 20}MB");
        }
        else
        {
            var rawBlocks = new List<byte[]>();
            var sf = new List<uint> { 0 };
            var cur = new ByteBuf(StoreBlockBytes * 2);
            int c = 0;
            for (int i = 0; i < nDocs; i++)
            {
                foreach (var (text, loc) in docs[order[i]].Chunks)
                {
                    cur.Str(text);
                    cur.Str(loc ?? "");
                    c++;
                    if (cur.Length >= StoreBlockBytes)
                    {
                        rawBlocks.Add(cur.Span.ToArray());
                        sf.Add((uint)c);
                        cur.Length = 0;
                    }
                }
            }
            if (cur.Length > 0)
            {
                rawBlocks.Add(cur.Span.ToArray());
                sf.Add((uint)c);
            }
            storeFirstArr = sf.ToArray();
            var comp = new byte[rawBlocks.Count][];
            Parallel.For(0, rawBlocks.Count, i =>
            {
                using var ms = new MemoryStream();
                using (var ds = new DeflateStream(ms, CompressionLevel.Optimal)) ds.Write(rawBlocks[i]);
                comp[i] = ms.ToArray();
            });
            long storeLong = comp.Sum(b => (long)b.Length);
            if (storeLong > maxStoreBytes) throw TooLarge(nDocs, nChunks, ".store", storeLong, maxStoreBytes);
            storeOff = new uint[comp.Length + 1];
            var all = new ByteBuf(Math.Max(1 << 16, comp.Sum(b => b.Length)));
            for (int i = 0; i < comp.Length; i++)
            {
                storeOff[i + 1] = checked(storeOff[i] + (uint)comp[i].Length);
                all.Bytes(comp[i]);
            }
            storeSlabs = [all];
            Mark($"store {storeOff[^1] >> 20}MB");
        }

        // 8. Build doc table & facets, compute exact .seg section offsets, and stream directly to disk
        //    (no giant 200 MB seg copy buffer; optionally overlapped with next segment's CPU via enqueueWrite).
        var docData = new ByteBuf(Math.Max(1 << 16, nDocs * 64));
        var docOff = new uint[nDocs + 1];
        for (int i = 0; i < nDocs; i++)
        {
            var d = docs[order[i]];
            docOff[i] = (uint)docData.Length;
            docData.Str(d.Id);
            docData.Str(d.Title ?? "");
            docData.Str(d.MetaJson ?? "");
        }
        docOff[nDocs] = (uint)docData.Length;

        var facetBlob = FacetIndex.Encode(nDocs, i => docs[order[i]].FacetsJson);
        Mark("facets");

        var vecBlob = VectorIndex.Encode(nDocs, i => docs[order[i]].Vector);
        if (vecBlob.Length > 0) Mark($"vectors {vecBlob.Length >> 10}KB");

        var blockOffArr = blockOff.ToArray();
        // Offsets in a .seg are 32-bit: past the limit the part is not written (the caller splits it).
        long segLong = postLong + dict.Length + docData.Length + facetBlob.Length + lens[0].Length + lens[1].Length + (zdict?.Length ?? 0) + vecBlob.Length +
                       4L * (docOff.Length + docFirst.Length + blockOffArr.Length + storeFirstArr.Length + storeOff.Length) + 4096;
        if (segLong > maxSegBytes) throw TooLarge(nDocs, nChunks, ".seg", segLong, maxSegBytes);
        static int AlignUp(int v, int a) => (v + a - 1) & ~(a - 1);
        int dictAt = postTotalBytes;
        int docDataAt = dictAt + dict.Length;
        int docOffAt = AlignUp(docDataAt + docData.Length, 4);
        int docFirstAt = docOffAt + docOff.Length * 4;
        int dictBlockOffAt = docFirstAt + docFirst.Length * 4;
        int storeFirstAt = dictBlockOffAt + blockOffArr.Length * 4;
        int storeOffAt = storeFirstAt + storeFirstArr.Length * 4;
        int facetsAt = AlignUp(storeOffAt + storeOff.Length * 4, 8);
        int len0At = facetsAt + facetBlob.Length;
        int len1At = len0At + lens[0].Length;
        int zdictAt = len1At + lens[1].Length;
        int vecAt = vecBlob.Length > 0 ? AlignUp(zdictAt + (zdict?.Length ?? 0), 8) : 0;

        // The footer is written last, once the bytes before it and the store have been checksummed on their way to disk.
        byte[] Footer(uint bodyCrc, uint storeCrc)
        {
            var footer = new MemoryStream();
            using (var w = new Utf8JsonWriter(footer))
            {
                w.WriteStartObject();
                w.WriteNumber("v", 3);
                w.WriteString("codec", Postings.Codec);
                w.WriteNumber("numDocs", nDocs);
                w.WriteNumber("numChunks", nChunks);
                w.WriteNumber("numTerms", nActive);
                w.WriteStartArray("sumLen");
                foreach (double s in sumLen) w.WriteNumberValue(s);
                w.WriteEndArray();
                w.WriteNumber("postings", 0);
                w.WriteNumber("dict", dictAt);
                w.WriteNumber("dictBlockOff", dictBlockOffAt);
                w.WriteNumber("docOff", docOffAt);
                w.WriteNumber("docData", docDataAt);
                w.WriteNumber("docFirst", docFirstAt);
                w.WriteStartArray("chunkLen");
                w.WriteNumberValue(len0At);
                w.WriteNumberValue(len1At);
                w.WriteEndArray();
                w.WriteNumber("storeBlocks", storeOff.Length - 1);
                w.WriteNumber("storeFirst", storeFirstAt);
                w.WriteNumber("storeOff", storeOffAt);
                w.WriteBoolean("storeRaw", RawStore);
                if (zdict != null)
                {
                    w.WriteNumber("storeZstd", zdictAt);
                    w.WriteNumber("storeZstdLen", zdict.Length);
                }
                w.WriteBoolean("reordered", reordered);
                w.WriteNumber("facets", facetsAt);
                if (vecBlob.Length > 0) w.WriteNumber("vec", vecAt);
                w.WriteNumber("storeBytes", storeOff[^1]);
                w.WriteNumber("storeCrc", storeCrc);
                w.WriteNumber("bodyCrc", bodyCrc);
                w.WriteEndObject();
            }
            // Its own checksum goes in as the last property, over every byte before it.
            var open = footer.ToArray().AsSpan()[..^1];
            var tail = Encoding.UTF8.GetBytes($",\"footerCrc\":{Crc.Of(open)}}}");
            return [.. open, .. tail];
        }
        int segTotalLen = vecBlob.Length > 0 ? vecAt + vecBlob.Length : zdictAt + (zdict?.Length ?? 0);
        uint storeTotalBytes = storeOff[^1];

        void WriteFiles()
        {
            uint storeCrc = 0, bodyCrc = 0;
            // Both files are written, then put in place store first: a crash leaves both or neither under their names
            // (or an orphaned store, which the next open removes), never a .seg without its .store.
            using var store = dir.Create(name + ".store");
            foreach (var slab in storeSlabs)
                if (slab.Length > 0)
                {
                    storeCrc = Crc.Add(storeCrc, slab.Span);
                    Io.Write(store, slab.Span);
                }
            Mark("store file");
            using var seg = dir.Create(name + ".seg");
            void Body(ReadOnlySpan<byte> bytes)
            {
                bodyCrc = Crc.Add(bodyCrc, bytes);
                Io.Write(seg, bytes);
            }
            Span<byte> zero = stackalloc byte[8];
            foreach (var ps in postSlices)
                if (ps.Length > 0) Body(ps.Span);
            Body(zero); // 8-byte padding after postings
            if (dict.Length > 0) Body(dict.Span);
            if (docData.Length > 0) Body(docData.Span);
            int pad4 = docOffAt - (docDataAt + docData.Length);
            if (pad4 > 0) Body(zero[..pad4]);
            Body(MemoryMarshal.AsBytes(docOff.AsSpan()));
            Body(MemoryMarshal.AsBytes(docFirst.AsSpan()));
            Body(MemoryMarshal.AsBytes(blockOffArr.AsSpan()));
            Body(MemoryMarshal.AsBytes(storeFirstArr.AsSpan()));
            Body(MemoryMarshal.AsBytes(storeOff.AsSpan()));
            int pad8 = facetsAt - (storeOffAt + storeOff.Length * 4);
            if (pad8 > 0) Body(zero[..pad8]);
            if (facetBlob.Length > 0) Body(facetBlob);
            if (lens[0].Length > 0) Body(lens[0]);
            if (lens[1].Length > 0) Body(lens[1]);
            if (zdict != null && zdict.Length > 0) Body(zdict);
            if (vecBlob.Length > 0)
            {
                int padVec = vecAt - (zdictAt + (zdict?.Length ?? 0));
                if (padVec > 0) Body(zero[..padVec]);
                Body(vecBlob);
            }
            var footerBytes = Footer(bodyCrc, storeCrc);
            Io.Write(seg, footerBytes);
            Span<byte> tail = stackalloc byte[8];
            BitConverter.TryWriteBytes(tail, (uint)footerBytes.Length);
            BitConverter.TryWriteBytes(tail[4..], SegmentData.Magic);
            Io.Write(seg, tail);
            store.Commit();
            seg.Commit();
            Mark($"wrote {name}: {segTotalLen >> 20}MB + {storeTotalBytes >> 20}MB");
        }

        if (enqueueWrite != null) enqueueWrite(WriteFiles);
        else WriteFiles();
        return (nDocs, nChunks);
    }

    /// <summary>Doc-level graph bisection over terms in at least two docs (both fields), zero per-doc HashSet/Sort.</summary>
    static int[] DocOrder(TokCorpus corpus, int nDocs, Action<string> log)
    {
        int idSpace = corpus.NumTerms;
        var parts = corpus.Parts;
        var docPart = corpus.DocPart;
        var docTerms = new int[nDocs][];
        Parallel.For(0, parts.Length, () => (Seen: new int[idSpace], Epoch: 0, Buf: new List<int>(256)), (p, _, st) =>
        {
            var tp = parts[p];
            var idSpan = CollectionsMarshal.AsSpan(tp.Ids);
            var seen = st.Seen;
            int epoch = st.Epoch;
            var buf = st.Buf;
            for (int d = tp.DocFrom; d < tp.DocTo; d++)
            {
                epoch++;
                if (epoch == int.MaxValue)
                {
                    Array.Clear(seen);
                    epoch = 1;
                }
                buf.Clear();
                int di = d - tp.DocFrom;
                int ts = tp.TitleStart[di], tc = tp.TitleCount[di];
                for (int k = 0; k < tc; k++)
                {
                    int id = idSpan[ts + k];
                    if (seen[id] != epoch) { seen[id] = epoch; buf.Add(id); }
                }
                int cBase = tp.DocChunkStart[di], cCount = tp.DocChunkCount[di];
                for (int j = 0; j < cCount; j++)
                {
                    int cs = tp.ChunkStart[cBase + j], cc = tp.ChunkCount[cBase + j];
                    for (int k = 0; k < cc; k++)
                    {
                        int id = idSpan[cs + k];
                        if (seen[id] != epoch) { seen[id] = epoch; buf.Add(id); }
                    }
                }
                docTerms[d] = buf.ToArray();
            }
            st.Epoch = epoch;
            return st;
        }, _ => { });

        var docDf = new int[idSpace];
        for (int d = 0; d < nDocs; d++)
            foreach (int id in docTerms[d]) docDf[id]++;
        var remap = new int[idSpace];
        int nTerms = 0;
        for (int id = 0; id < idSpace; id++) remap[id] = docDf[id] >= 2 ? nTerms++ : -1;
        var off = new int[nDocs + 1];
        for (int d = 0; d < nDocs; d++)
        {
            int k = 0;
            foreach (int id in docTerms[d]) if (remap[id] >= 0) k++;
            off[d + 1] = off[d] + k;
        }
        var terms = new int[off[nDocs]];
        Parallel.For(0, nDocs, d =>
        {
            int k = off[d];
            foreach (int id in docTerms[d]) if (remap[id] >= 0) terms[k++] = remap[id];
        });
        docTerms = null!;
        var t0 = Stopwatch.GetTimestamp();
        var order = Reorder.Bp(nDocs, off, terms, nTerms);
        log($"  bisection: {nDocs} docs, {nTerms} terms, {terms.Length} edges in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
        return order;
    }

    /// <summary>
    /// A zstd dictionary for the store, trained on up to ZstdSamples records spread over the segment; null when
    /// there are too few records or training fails (the store is then written raw).
    /// </summary>
    static byte[]? TrainStoreDict(IReadOnlyList<DocInput> docs, int[] order, int nChunks)
    {
        if (nChunks < ZstdMinChunks) return null;
        int step = Math.Max(1, nChunks / ZstdSamples);
        var buf = new ByteBuf(1 << 20);
        var lens = new List<int>(Math.Min(nChunks, ZstdSamples + 16));
        int next = 0, c = 0;
        for (int i = 0; i < order.Length; i++)
        {
            var chunks = docs[order[i]].Chunks;
            if (c + chunks.Count <= next)
            {
                c += chunks.Count;
                continue;
            }
            for (int j = 0; j < chunks.Count; j++, c++)
            {
                if (c < next) continue;
                int before = buf.Length;
                buf.Str(chunks[j].Text);
                buf.Str(chunks[j].LocJson ?? "");
                lens.Add(buf.Length - before);
                next = c + step;
            }
        }
        try
        {
            return ZstandardDictionary.Train(buf.Span, lens.ToArray(), ZstdDictBytes);
        }
        catch (Exception)
        {
            return null; // e.g. records too uniform to learn from: the store is written raw instead
        }
    }
}
