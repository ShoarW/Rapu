using System.Diagnostics;
using System.Text.Json;

namespace Rapu;

/// <summary>
/// Builds a new index from documents, in a folder or any IIndexStorage. It only writes: there is no search structure, cache or write-ahead
/// log in memory, just the docs waiting for the next segment, so a bulk load costs less than adding the same
/// docs to an open <see cref="RapuEngine"/>. The storage holds an index once <see cref="Complete"/> writes its
/// manifest; open it with RapuEngine.Open. Dispose without Complete removes what was written.
///
///   using var ingest = Ingest.Create("data/products");
///   foreach (var batch in source) ingest.Add(batch);
///   ingest.Complete();
///
/// Docs with the same id: the one added last is kept. Add may be called from several threads.
/// For an index a host serves by name, and for rebuilding one that is being searched, see RapuCatalog.Begin.
/// </summary>
public sealed class Ingest : IDisposable
{
    /// <summary>Settings for <see cref="Create(string, Options?)"/>.</summary>
    public sealed class Options
    {
        /// <summary>Docs are written as segments of about this many chunks (RapuEngine.DefaultSegmentChunks).</summary>
        public int SegmentChunks = RapuEngine.DefaultSegmentChunks;
        /// <summary>Order similar docs next to each other within a segment: smaller files and faster searches, a slower build.</summary>
        public bool Reorder = true;
        /// <summary>
        /// Zstandard level for the stored text that snippets and Get read: 1 to 22, default 3. Higher levels make smaller
        /// files and write more slowly; reading stays about as fast.
        /// </summary>
        public int? CompressionLevel;
        /// <summary>
        /// About how much memory the ingest may use, in MB: the documents waiting for their segment, and the segment being
        /// written. A segment is written once its documents reach about a sixth of this, or SegmentChunks. Null: a quarter
        /// of the memory available to the process, at most 4 GB. A target for Rapu's own data; the garbage collector may
        /// hold more before it collects.
        /// </summary>
        public int? MemoryLimitMB;
        /// <summary>Ranking settings written to the new index as its search.json. Null: none is written (the defaults apply, or the old copy's in a catalog rebuild).</summary>
        public SearchConfig? Config;
        /// <summary>One line per batch of segments written, and one when the ingest completes. Default: none.</summary>
        public Action<string> Log = _ => { };
    }

    readonly IIndexStorage storage;
    readonly Options opt;
    /// <summary>Runs when the ingest is abandoned, after its files are removed (Create(path): the folder it made).</summary>
    Action? onAbort;
    IDisposable? writeLock;
    readonly object gate = new();
    readonly List<string> files = new();
    readonly List<(string Name, int Docs, int Chunks)> segments = new();
    List<DocInput?> buffer = new();
    /// <summary>Estimated bytes of the docs in `buffer`, and the estimate at which they are written as a segment.</summary>
    long bufferBytes, flushBytes;
    Dictionary<string, int> inBuffer = new(StringComparer.Ordinal);
    long bufferChunks, docs, chunks;
    int nameSeq, state; // 0 open, 1 completed, 2 aborted
    Task flushing = Task.CompletedTask;
    readonly long started = Stopwatch.GetTimestamp();

    /// <summary>Set by Catalog: runs at the end of Complete (the swap), and when the ingest ends either way.</summary>
    internal Action<Ingest>? Completed, Ended;

    /// <summary>Where the new index is: a folder path for one in a folder (FolderStorage), else its storage's location.</summary>
    public string Directory => storage is FolderStorage f ? f.Path : storage.Location;
    /// <summary>The storage the new index is written to.</summary>
    public IIndexStorage Storage => storage;
    /// <summary>
    /// Docs added so far. A doc sent again counts once while the first is still waiting to be written; one whose
    /// segment is already on disk counts again (the index itself keeps only the later doc).
    /// </summary>
    public long Docs => Interlocked.Read(ref docs);
    /// <summary>Chunks added so far, counted the same way as <see cref="Docs"/>.</summary>
    public long Chunks => Interlocked.Read(ref chunks);
    /// <summary>Whether <see cref="Complete"/> has finished, so the storage holds an index.</summary>
    public bool IsCompleted => Volatile.Read(ref state) == 1;
    /// <summary>The segment files written so far, with their documents and chunks.</summary>
    public IReadOnlyList<(string Name, int Docs, int Chunks)> Segments => segments;

    Ingest(IIndexStorage storage, Options opt)
    {
        this.storage = storage;
        this.opt = opt;
    }

    /// <summary>Start a new index in the folder `dir` (created when missing). Throws when the folder already holds an index.</summary>
    public static Ingest Create(string dir, Options? opt = null)
    {
        var storage = new FolderStorage(dir);
        bool created = !storage.FolderExists;
        return Create(storage, opt, created ? storage.RemoveFolder : null);
    }

    /// <summary>Start a new index in `storage`. Throws when it already holds an index.</summary>
    public static Ingest Create(IIndexStorage storage, Options? opt = null) => Create(storage, opt, null);

    static Ingest Create(IIndexStorage storage, Options? opt, Action? onAbort)
    {
        opt ??= new Options();
        RapuEngine.CheckCompressionLevel(opt.CompressionLevel);
        long limit = RapuEngine.MemoryLimit(opt.MemoryLimitMB);
        if (storage.Exists("manifest.json")) throw new IOException($"{storage.Location} already holds an index");
        var ingest = new Ingest(storage, opt) { onAbort = onAbort, flushBytes = (long)(limit / FlushShare) };
        try
        {
            ingest.writeLock = storage.LockForWriting(); // one writer per index, the same rule as an open Engine
        }
        catch
        {
            ingest.Abort();
            throw;
        }
        if (opt.Config != null) ingest.WriteConfig(opt.Config);
        return ingest;
    }

    void WriteConfig(SearchConfig config)
    {
        string json = config.Source ?? config.ToJson(); // as the caller wrote it, comments and all, when it came from JSON
        storage.WriteAll(SearchConfig.FileName, System.Text.Encoding.UTF8.GetBytes(json));
        files.Add(SearchConfig.FileName);
    }

    /// <summary>Adds one document. It replaces any earlier one with the same id. Safe to call from several threads.</summary>
    public void Add(DocInput doc)
    {
        lock (gate)
        {
            Open();
            AddLocked(doc);
        }
    }

    /// <summary>Adds documents, each replacing any earlier one with the same id. Safe to call from several threads.</summary>
    public void Add(IEnumerable<DocInput> docs)
    {
        lock (gate)
        {
            Open();
            foreach (var d in docs) AddLocked(d);
        }
    }

    /// <summary>Add docs from JSON text: one doc, an array of docs, or one doc per line. Returns how many. Nothing is added when any is malformed (FormatException).</summary>
    public int AddJson(string json)
    {
        var parsed = ParseDocs(json);
        Add(parsed);
        return parsed.Count;
    }

    /// <summary>Docs from JSON text: one doc, an array of docs, or one doc per line. FormatException when any is malformed.</summary>
    public static List<DocInput> ParseDocs(string json)
    {
        var list = new List<DocInput>();
        var body = json.AsSpan().Trim();
        try
        {
            if (body.StartsWith("["))
            {
                using var jd = JsonDocument.Parse(json);
                foreach (var e in jd.RootElement.EnumerateArray()) list.Add(DocInput.Parse(e));
            }
            else
            {
                foreach (var range in body.Split('\n'))
                {
                    var line = body[range].Trim();
                    if (line.Length == 0) continue;
                    using var jd = JsonDocument.Parse(line.ToString());
                    list.Add(DocInput.Parse(jd.RootElement));
                }
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new FormatException($"doc needs id and chunks: {e.Message}", e);
        }
        return list;
    }

    void Open()
    {
        if (state != 0) throw new InvalidOperationException(state == 1 ? "the ingest is complete" : "the ingest was aborted");
    }

    /// <summary>
    /// The share of the memory limit a buffer may fill before it is written. Writing a segment takes several times its
    /// documents' estimated size, and the next buffer fills meanwhile. Measured on 1M products under a heap capped at the
    /// limit: 4.5 ran out at 1 GB when a full buffer met a write at its peak; 6 fits at 512 MB to 4 GB.
    /// </summary>
    const double FlushShare = 6;

    void AddLocked(DocInput doc)
    {
        if (string.IsNullOrEmpty(doc.Id)) throw new FormatException("a doc needs an id");
        doc.Prepare(); // typed facets and meta to JSON; a doc built in code has no title key yet (DocInput.Parse adds it)
        if (inBuffer.TryGetValue(doc.Id, out int at))
        {
            // Same id again before its segment is written: the later doc takes the earlier one's place.
            int was = buffer[at]!.Chunks.Count;
            bufferChunks -= was;
            bufferBytes -= buffer[at]!.MemoryEstimate();
            Interlocked.Add(ref chunks, -was);
            buffer[at] = null;
        }
        else Interlocked.Increment(ref docs);
        inBuffer[doc.Id] = buffer.Count;
        buffer.Add(doc);
        bufferChunks += doc.Chunks.Count;
        bufferBytes += doc.MemoryEstimate();
        Interlocked.Add(ref chunks, doc.Chunks.Count);
        if (bufferChunks >= opt.SegmentChunks || bufferBytes >= flushBytes) Flush();
    }

    /// <summary>
    /// Hand the waiting docs to the segment writer. One segment is written at a time, in the background, so the
    /// caller goes on adding while it is; a second full buffer waits for the first. Caller holds the gate.
    /// </summary>
    void Flush()
    {
        flushing.GetAwaiter().GetResult(); // also rethrows a failed write
        if (bufferChunks == 0 && inBuffer.Count == 0) return;
        var batch = new List<DocInput>(inBuffer.Count);
        foreach (var d in buffer)
            if (d != null) batch.Add(d);
        buffer = new();
        inBuffer = new(StringComparer.Ordinal);
        bufferChunks = 0;
        bufferBytes = 0;
        if (batch.Count == 0) return;
        flushing = Task.Run(() =>
        {
            var t0 = Stopwatch.GetTimestamp();
            var parts = SegmentWriter.Write(storage, NewName, batch, opt.Reorder, opt.SegmentChunks, compressionLevel: opt.CompressionLevel ?? 0);
            lock (segments) segments.AddRange(parts);
            opt.Log($"ingest: wrote {parts.Count} segment(s), {batch.Count} docs in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
        });
    }

    string NewName()
    {
        string name = $"s{DateTime.UtcNow.Ticks:x}{Interlocked.Increment(ref nameSeq) & 0xfff:x3}";
        lock (files)
        {
            files.Add(name + ".seg");
            files.Add(name + ".store");
        }
        return name;
    }

    /// <summary>
    /// A column for the new index: a number per doc id, kept beside the index (RapuEngine.SetColumn). Calling it again
    /// with the same name replaces the earlier values.
    /// </summary>
    public void SetColumn(string name, IEnumerable<KeyValuePair<string, double>> values)
    {
        if (!Column.ValidName(name)) throw new ArgumentException($"column name \"{name}\": letters, digits, _ - . (at most 64)");
        lock (gate)
        {
            Open();
            Column.Build(name, null, values).Save(storage, name + ".col");
            lock (files) files.Add(name + ".col");
        }
    }

    internal bool HasFile(string name)
    {
        lock (files) return files.Contains(name);
    }

    /// <summary>Write the last segment and the manifest: the folder is now an index. Call once.</summary>
    public void Complete()
    {
        lock (gate)
        {
            Open();
            try
            {
                Flush();
                flushing.GetAwaiter().GetResult();
                Builder.WriteManifest(storage, segments);
                writeLock?.Dispose(); // the folder is an index now: whoever opens it takes the lock
                writeLock = null;
            }
            catch
            {
                Abort();
                throw;
            }
            state = 1;
            opt.Log($"ingest: {Docs} docs / {Chunks} chunks in {segments.Count} segment(s), {Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s");
            try
            {
                Completed?.Invoke(this);
            }
            finally
            {
                Ended?.Invoke(this);
            }
        }
    }

    /// <summary>Caller holds the gate (or is the only user). Removes what this ingest wrote.</summary>
    void Abort()
    {
        if (state != 0) return;
        state = 2;
        try
        {
            flushing.Wait();
        }
        catch (AggregateException)
        {
        }
        writeLock?.Dispose();
        writeLock = null;
        lock (files)
        {
            foreach (string f in files)
            {
                try
                {
                    storage.Delete(f);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        onAbort?.Invoke();
        Ended?.Invoke(this);
    }

    /// <summary>Ends an ingest that was not completed: its files are removed.</summary>
    public void Dispose()
    {
        lock (gate) Abort();
    }
}
