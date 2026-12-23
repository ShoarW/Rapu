using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Rapu;

/// <summary>Writes a new index from documents, one segment per list, to a folder or any IIndexStorage.</summary>
static class Builder
{
    /// <summary>Writes a new index into the folder `dir`, one segment per list of documents. Throws if the folder already holds an index.</summary>
    public static void WriteIndex(string dir, IReadOnlyList<IReadOnlyList<DocInput>> segments, bool reorder, int maxChunks,
        Action<string> log) => WriteIndex(new FolderStorage(dir), segments, reorder, maxChunks, log);

    /// <summary>Writes a new index into `output`, one segment per list of documents. Throws if the storage already holds an index.</summary>
    public static void WriteIndex(IIndexStorage output, IReadOnlyList<IReadOnlyList<DocInput>> segments, bool reorder, int maxChunks,
        Action<string> log)
    {
        if (output.Exists("manifest.json")) throw new IOException($"{output.Location} already holds an index");
        var names = new List<(string Name, int Docs, int Chunks)>();
        int seq = 0;
        foreach (var docs in segments)
        {
            names.AddRange(SegmentWriter.Write(output, () => $"s{DateTime.UtcNow.Ticks:x}{seq++:x3}", docs, reorder, maxChunks, log));
        }
        WriteManifest(output, names);
    }

    /// <summary>
    /// BuildStreaming from one .jsonl file or a folder of them (taken in natural name order: part2 before part10)
    /// into the folder `dir`.
    /// </summary>
    public static void BuildStreaming(string input, string dir, int limit, bool reorder, int maxChunks, Action<string> log,
        (int Keep, int Of)? sample = null, int writers = 1)
    {
        var paths = Directory.Exists(input)
            ? Directory.GetFiles(input, "*.jsonl").OrderBy(f => Path.GetFileName(f), NaturalOrder.Instance).ToList()
            : [input];
        if (paths.Count == 0) throw new FileNotFoundException($"no .jsonl files in {input}");
        var files = new List<IStorageFile>();
        try
        {
            foreach (string p in paths) files.Add(FolderStorage.OpenFile(p));
            BuildStreaming(files, new FolderStorage(dir), limit, reorder, maxChunks, log, sample, writers);
        }
        finally
        {
            foreach (var f in files) f.Dispose();
        }
    }

    /// <summary>
    /// JSONL -&gt; new index, holding a few segments' worth of docs at a time instead of the whole input.
    /// The input is JSONL files, one after another, read as pieces of whole lines: ids are scanned in parallel
    /// first (later lines win on duplicate ids), then pieces are parsed in parallel and handed on in input order,
    /// so the segments are the same however many threads run. Lines outside the sample are skipped before
    /// parsing. Reordering, when on, is within each segment.
    /// </summary>
    public static void BuildStreaming(IReadOnlyList<IStorageFile> files, IIndexStorage output, int limit, bool reorder, int maxChunks,
        Action<string> log, (int Keep, int Of)? sample = null, int writers = 1)
    {
        // A stable sample by id: nested across Keep (1/7 is inside 3/7), the same on every run.
        bool In(string id) => sample is not { } s || (uint)(Fnv1a(id) % (uint)s.Of) < (uint)s.Keep;
        if (output.Exists("manifest.json")) throw new IOException($"{output.Location} already holds an index");
        if (files.Count == 0) throw new ArgumentException("no input files", nameof(files));
        long t0 = Stopwatch.GetTimestamp();
        var pieces = Pieces(files);
        bool singlePassReverse = limit == int.MaxValue;

        // With no --limit (the normal full build), read pieces in reverse order (last line first) so the
        // first occurrence of each id IS the last line in the input: exact "later line wins" dedup in one
        // disk pass instead of reading the whole corpus twice. With --limit, keep forward Pass 1 so the
        // first `limit` lines are taken.
        long[] first = [];
        Dictionary<string, long>? last = null;
        bool dups = false;
        if (!singlePassReverse)
        {
            var ids = new string[pieces.Count][];
            Parallel.For(0, pieces.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
            {
                var l = new List<string>();
                EachLine(pieces[i], line => l.Add(IdOf(line.Span)));
                ids[i] = l.ToArray();
            });
            first = new long[pieces.Count];
            last = new Dictionary<string, long>(StringComparer.Ordinal);
            long g = 0, lines = 0;
            for (int i = 0; i < pieces.Count; i++)
            {
                first[i] = g;
                foreach (string id in ids[i])
                {
                    if (g >= limit) break;
                    if (In(id))
                    {
                        last[id] = g;
                        lines++;
                    }
                    g++;
                }
                ids[i] = null!;
            }
            dups = last.Count < lines;
            log($"{lines} docs in {files.Count} file(s), {lines - last.Count} replaced by later lines ({Stopwatch.GetElapsedTime(t0).TotalSeconds:F1}s)");
            if (!dups) last.Clear();
        }

        List<DocInput> ParseForward(int i)
        {
            var docs = new List<DocInput>();
            long li = first[i];
            EachLine(pieces[i], line =>
            {
                long at = li++;
                if (at >= limit) return;
                string id = IdOf(line.Span);
                if (!In(id) || (dups && last![id] != at)) return;
                using var jd = JsonDocument.Parse(line);
                docs.Add(DocInput.Parse(jd.RootElement));
            });
            return docs;
        }

        List<DocInput> ParseReverse(int i)
        {
            var docs = new List<DocInput>();
            EachLineReverse(pieces[i], line =>
            {
                string id = IdOf(line.Span);
                if (!In(id)) return;
                using var jd = JsonDocument.Parse(line);
                docs.Add(DocInput.Parse(jd.RootElement));
            });
            return docs;
        }

        // 2. Pieces parse in parallel, a bounded number ahead of the one being batched.
        int nPieces = pieces.Count;
        var parsed = Enumerable.Range(0, nPieces)
            .Select(_ => new TaskCompletionSource<List<DocInput>>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var slots = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
        using var stop = new CancellationTokenSource();
        var launcher = Task.Factory.StartNew(() =>
        {
            for (int step = 0; step < nPieces; step++)
            {
                slots.Wait(stop.Token);
                int s = step;
                int pieceIdx = singlePassReverse ? nPieces - 1 - s : s;
                Task.Run(() =>
                {
                    try
                    {
                        parsed[s].SetResult(singlePassReverse ? ParseReverse(pieceIdx) : ParseForward(pieceIdx));
                    }
                    catch (Exception e)
                    {
                        parsed[s].SetException(e);
                    }
                });
            }
        }, TaskCreationOptions.LongRunning);

        // 3. Batches in deterministic order; background disk writer overlaps segment N's .store/.seg flush
        //    with segment N+1's CPU work (without doubling raw DocInput batches like --writers 2).
        var batches = new BlockingCollection<(int Index, List<DocInput> Docs)>(1);
        var reader = Task.Factory.StartNew(() =>
        {
            try
            {
                var seen = singlePassReverse ? new HashSet<string>(StringComparer.Ordinal) : null;
                long totalSeen = 0, replaced = 0;
                var batch = new List<DocInput>();
                long chunks = 0;
                int n = 0;
                for (int s = 0; s < nPieces; s++)
                {
                    var docs = parsed[s].Task.GetAwaiter().GetResult();
                    parsed[s] = null!;
                    slots.Release();
                    foreach (var doc in docs)
                    {
                        if (seen != null)
                        {
                            totalSeen++;
                            if (!seen.Add(doc.Id)) { replaced++; continue; }
                        }
                        if (batch.Count > 0 && chunks + doc.Chunks.Count > maxChunks)
                        {
                            batches.Add((n++, batch));
                            batch = new List<DocInput>();
                            chunks = 0;
                        }
                        batch.Add(doc);
                        chunks += doc.Chunks.Count;
                    }
                }
                if (batch.Count > 0) batches.Add((n, batch));
                if (seen != null)
                    log($"{totalSeen} docs in {files.Count} file(s), {replaced} replaced by later lines (single pass)");
            }
            finally
            {
                stop.Cancel();
                batches.CompleteAdding();
            }
        }, TaskCreationOptions.LongRunning);
        var parts = new ConcurrentDictionary<int, List<(string Name, int Docs, int Chunks)>>();
        int seq = -1, written = 0;
        long done = 0;
        var ioQueue = new BlockingCollection<Action>(1);
        using var ioFail = new CancellationTokenSource();
        var diskWriter = Task.Factory.StartNew(() =>
        {
            try
            {
                foreach (var write in ioQueue.GetConsumingEnumerable()) write();
            }
            catch
            {
                ioFail.Cancel();
                throw;
            }
        }, TaskCreationOptions.LongRunning);
        var workers = Enumerable.Range(0, Math.Max(1, writers)).Select(_ => Task.Factory.StartNew(() =>
        {
            foreach (var (index, batch) in batches.GetConsumingEnumerable())
            {
                int batchDocs = batch.Count;
                int segIdx = index + 1;
                var segs = SegmentWriter.Write(output, () => $"s{DateTime.UtcNow.Ticks:x}{Interlocked.Increment(ref seq):x3}",
                    batch, reorder, maxChunks, m => log($"[seg {segIdx}] {m}"),
                    writeAction => ioQueue.Add(() =>
                    {
                        writeAction();
                        long d = Interlocked.Add(ref done, batchDocs);
                        log($"[seg {segIdx}] segment {Interlocked.Increment(ref written)} written: {d} docs so far, {Stopwatch.GetElapsedTime(t0).TotalSeconds:F0}s, " +
                            $"process {Environment.WorkingSet >> 30} GB");
                    }, ioFail.Token));
                parts[index] = segs;
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        try
        {
            Task.WaitAll(workers);
            ioQueue.CompleteAdding();
            diskWriter.Wait();
        }
        finally
        {
            if (workers.Any(w => w.IsFaulted)) while (batches.TryTake(out _, 100) || !batches.IsCompleted) { }
            if (!ioQueue.IsAddingCompleted) ioQueue.CompleteAdding();
            if (diskWriter.IsFaulted) while (ioQueue.TryTake(out _)) { }
            try { diskWriter.Wait(); } catch (AggregateException) { }
            reader.Wait();
            try
            {
                launcher.Wait();
            }
            catch (AggregateException e) when (e.InnerException is OperationCanceledException) { }
        }
        WriteManifest(output, parts.OrderBy(p => p.Key).SelectMany(p => p.Value).ToList());
    }

    static uint Fnv1a(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return h;
    }

    /// <summary>Whole lines [Start, End) of one file (the File'th input).</summary>
    readonly record struct Piece(IStorageFile Source, int File, long Start, long End);

    /// <summary>The files cut into pieces of about `size` bytes, each ending at a line end.</summary>
    static List<Piece> Pieces(IReadOnlyList<IStorageFile> files, long size = 16 << 20)
    {
        var list = new List<Piece>();
        var buf = new byte[1 << 16];
        for (int fi = 0; fi < files.Count; fi++)
        {
            var h = files[fi];
            long len = h.Length, at = 0;
            if (len >= 3 && h.Read(buf.AsSpan(0, 3), 0) == 3 && buf.AsSpan(0, 3).SequenceEqual("﻿"u8)) at = 3;
            while (at < len)
            {
                long end = len;
                for (long pos = at + size; pos < len;)
                {
                    int n = h.Read(buf, pos);
                    if (n <= 0) throw new EndOfStreamException($"input file {fi + 1}: short read");
                    int nl = buf.AsSpan(0, n).IndexOf((byte)'\n');
                    if (nl >= 0)
                    {
                        end = pos + nl + 1;
                        break;
                    }
                    pos += n;
                }
                list.Add(new Piece(h, fi, at, end));
                at = end;
            }
        }
        return list;
    }

    static readonly ConcurrentBag<byte[]> PieceBufPool = new();

    static byte[] RentPieceBuf(int n)
    {
        while (PieceBufPool.TryTake(out var b))
            if (b.Length >= n) return b;
        return new byte[Math.Max(n, 16 << 20)];
    }

    static void ReturnPieceBuf(byte[] b)
    {
        if (PieceBufPool.Count < 4) PieceBufPool.Add(b);
    }

    static byte[] ReadPiece(Piece p, out int n)
    {
        n = checked((int)(p.End - p.Start));
        var buf = RentPieceBuf(n);
        // One piece is read at a time (parsing stays parallel), paced by the disk budget.
        Io.ReadGate.Wait();
        try
        {
            for (int got = 0; got < n;)
            {
                int want = Math.Min(n - got, 4 << 20);
                Io.Take(want);
                int r = p.Source.Read(buf.AsSpan(got, want), p.Start + got);
                if (r <= 0) throw new EndOfStreamException($"input file {p.File + 1}: short read");
                got += r;
            }
        }
        catch
        {
            ReturnPieceBuf(buf);
            throw;
        }
        finally
        {
            Io.ReadGate.Release();
        }
        return buf;
    }

    /// <summary>Each non-empty line of a piece, as UTF-8 without its line end.</summary>
    static void EachLine(Piece p, Action<ReadOnlyMemory<byte>> each)
    {
        var buf = ReadPiece(p, out int n);
        try
        {
            var rest = buf.AsMemory(0, n);
            while (rest.Length > 0)
            {
                int nl = rest.Span.IndexOf((byte)'\n');
                var line = nl < 0 ? rest : rest[..nl];
                rest = nl < 0 ? default : rest[(nl + 1)..];
                if (line.Length > 0 && line.Span[^1] == (byte)'\r') line = line[..^1];
                if (line.Length > 0) each(line);
            }
        }
        finally
        {
            ReturnPieceBuf(buf);
        }
    }

    /// <summary>Each non-empty line of a piece in reverse order (last line first), as UTF-8 without its line end.</summary>
    static void EachLineReverse(Piece p, Action<ReadOnlyMemory<byte>> each)
    {
        var buf = ReadPiece(p, out int n);
        try
        {
            int end = n;
            var span = buf.AsSpan(0, n);
            while (end > 0)
            {
                int prevNl = span[..end].LastIndexOf((byte)'\n');
                int start = prevNl + 1;
                int len = end - start;
                if (len > 0 && span[start + len - 1] == (byte)'\r') len--;
                if (len > 0) each(buf.AsMemory(start, len));
                end = prevNl;
            }
        }
        finally
        {
            ReturnPieceBuf(buf);
        }
    }

    /// <summary>The top-level "id" of one JSON line, without building the document (fast path when "id" comes first).</summary>
    static string IdOf(ReadOnlySpan<byte> line)
    {
        // Fast path: {"id":"<unescaped>"} (over 99.9% of normalized JSONL lines).
        int i = 0;
        while (i < line.Length && line[i] <= (byte)' ') i++;
        if (i < line.Length && line[i] == (byte)'{')
        {
            i++;
            while (i < line.Length && line[i] <= (byte)' ') i++;
            if (i + 5 < line.Length && line[i] == (byte)'"' && line[i + 1] == (byte)'i' && line[i + 2] == (byte)'d' && line[i + 3] == (byte)'"')
            {
                i += 4;
                while (i < line.Length && line[i] <= (byte)' ') i++;
                if (i < line.Length && line[i] == (byte)':')
                {
                    i++;
                    while (i < line.Length && line[i] <= (byte)' ') i++;
                    if (i < line.Length && line[i] == (byte)'"')
                    {
                        int s = ++i;
                        while (i < line.Length)
                        {
                            byte c = line[i];
                            if (c == (byte)'"') return Encoding.UTF8.GetString(line[s..i]);
                            if (c == (byte)'\\') break; // escaped: fall back to Utf8JsonReader
                            i++;
                        }
                    }
                }
            }
        }
        var r = new Utf8JsonReader(line);
        r.Read();
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            bool id = r.ValueTextEquals("id"u8);
            r.Read();
            if (id) return r.GetString() ?? throw new InvalidDataException("null id");
            r.Skip();
        }
        throw new InvalidDataException($"line without an id: {Encoding.UTF8.GetString(line[..Math.Min(80, line.Length)])}");
    }

    /// <summary>Names with numbers compared by value: part2 &lt; part10.</summary>
    sealed class NaturalOrder : IComparer<string>
    {
        public static readonly NaturalOrder Instance = new();

        public int Compare(string? a, string? b)
        {
            a ??= "";
            b ??= "";
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
                {
                    int si = i, sj = j;
                    while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                    while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                    var da = a.AsSpan(si, i - si).TrimStart('0');
                    var db = b.AsSpan(sj, j - sj).TrimStart('0');
                    int c = da.Length != db.Length ? da.Length.CompareTo(db.Length) : da.SequenceCompareTo(db);
                    if (c != 0) return c;
                }
                else
                {
                    int c = a[i].CompareTo(b[j]);
                    if (c != 0) return c;
                    i++;
                    j++;
                }
            }
            int rest = (a.Length - i).CompareTo(b.Length - j);
            return rest != 0 ? rest : string.CompareOrdinal(a, b);
        }
    }

    /// <summary>The manifest of a new index: written whole, then put in place, so a storage never holds half of one.</summary>
    internal static void WriteManifest(IIndexStorage output, IReadOnlyList<(string Name, int Docs, int Chunks)> names)
    {
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteNumber("walGen", 1);
            w.WriteStartArray("segments");
            foreach (var (name, nd, nc) in names)
            {
                w.WriteStartObject();
                w.WriteString("name", name);
                w.WriteNumber("docs", nd);
                w.WriteNumber("chunks", nc);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        output.WriteAll("manifest.json", ms.GetBuffer().AsSpan(0, (int)ms.Length));
    }
}
