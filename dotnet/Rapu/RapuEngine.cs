using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rapu;

/// <summary>
/// An index, read and written by this process. Its files, in its IIndexStorage (a folder by default):
///   manifest.json        segments in order, with their deletion files, and the WAL generation
///   &lt;seg&gt;.seg/.store     immutable segments (SegmentWriter); &lt;seg&gt;-&lt;n&gt;.del: deletions (1 byte per doc)
///   wal-&lt;gen&gt;.jsonl      ops not yet in a segment ({"op":"add","doc":...} / {"op":"del","id":...})
///
/// Writes append to the WAL and apply to the live (in-memory) segment at once, so they're searchable
/// immediately. When the live segment reaches FreezeChunks it's written as a small segment; segments
/// of the same size tier are merged in the background (tiered, MergeFactor at a time), with doc
/// reordering once large. Searches run on `Current` under its read lock; changes take the write lock
/// only to swap in finished work.
/// </summary>
public sealed partial class RapuEngine : IDisposable
{
    /// <summary>
    /// Segment size cap (chunks): bigger indexes are split into segments of about this size. Fewer, bigger
    /// segments give the lowest latency (one 740k-chunk segment: 0.20ms mean); smaller ones keep each
    /// query's per-chunk accumulators cache-sized, which matters under heavy concurrency (32 threads:
    /// 8k queries/s with one segment, 16k with three, 22k with six). Tune with build --segment-chunks.
    /// </summary>
    public const int DefaultSegmentChunks = 1_000_000;

    /// <summary>Settings for <see cref="Open(string, Options?)"/>.</summary>
    public sealed class Options
    {
        /// <summary>Chunks the in-memory segment holds before it is written to a segment file. Default 5,000.</summary>
        public int FreezeChunks = 5_000;
        /// <summary>The largest segment a merge produces, in chunks. Default <see cref="DefaultSegmentChunks"/>.</summary>
        public int MaxSegmentChunks = DefaultSegmentChunks;
        /// <summary>How many segments of a similar size trigger a background merge. Default 8.</summary>
        public int MergeFactor = 8;
        /// <summary>
        /// Zstandard level for the stored text that snippets and Get read: 1 to 22, default 3. Higher levels make smaller
        /// files and write more slowly; reading stays about as fast.
        /// </summary>
        public int? CompressionLevel;
        /// <summary>
        /// About how much memory merging segments may use, in MB. A merge reads its segments' documents back into memory,
        /// so segments are only merged while the estimate fits. Null: a quarter of the memory available to the process,
        /// at most 4 GB. It is a target for Rapu's own data; the garbage collector may hold more before it collects.
        /// </summary>
        public int? MemoryLimitMB;
        /// <summary>Open for searching only: no WAL writer, no merges (dev tools; another process may write).</summary>
        public bool ReadOnly;
        /// <summary>fsync the WAL on every write batch (durable against power loss, slower writes).</summary>
        public bool SyncWal;
        /// <summary>
        /// Read every segment whole on open and compare it with its checksums (RapuEngine.Verify); a damaged one stops
        /// the open with InvalidDataException. Off by default: it reads the whole index, so open takes as long as that.
        /// </summary>
        public bool VerifyOnOpen;
        /// <summary>
        /// Searches through <see cref="ReadAsync"/> that run at once; the rest wait their turn without holding a thread. Null:
        /// half the cores, between 2 and 12. More at once adds no throughput (searches are already parallel inside) and costs
        /// memory under bursts.
        /// </summary>
        public int? MaxConcurrentSearches;
        /// <summary>
        /// The most threads one search uses, for counting facets and searching several segments at once. Null: no limit
        /// (each step picks its own, up to half the cores or all of them while few searches run). Lower it when Rapu
        /// shares the machine with other work; 1 runs each search on the calling thread only.
        /// </summary>
        public int? ThreadsPerSearch;
        /// <summary>
        /// Ranking settings to use instead of the index's search.json, which is then never read. Change them later
        /// with <see cref="SetConfig"/>. Default: null (search.json, or the defaults without one).
        /// </summary>
        public SearchConfig? Config;
        /// <summary>One line per engine event: segments written and merged, the log replayed, problems found. Default: none.</summary>
        public Action<string> Log = _ => { };
    }

    readonly IIndexStorage storage;
    readonly Options opt;
    readonly SearchIndex ix = new();
    readonly object writeGate = new();
    int manifestVersion, walGen;
    /// <summary>WAL generation recorded in the manifest: files from it on hold ops not yet in a segment.</summary>
    int manifestWalGen;
    IStorageLog? wal;
    /// <summary>Held while this engine may write the index: a second writer cannot open it (IIndexStorage.LockForWriting).</summary>
    IDisposable? writeLock;
    readonly HashSet<SegmentData> pendingRelease = new(ReferenceEqualityComparer.Instance);
    /// <summary>Newly-frozen small segments covered by ExtraVocab since the last full Vocab rebuild. Guarded by writeGate.</summary>
    readonly List<FrozenSegment> extraVocabSegs = new();
    Task merging = Task.CompletedTask;
    Task vocabTask = Task.CompletedTask;
    int vocabWanted;
    bool disposed;

    /// <summary>The index as it is now. Use it directly only when nothing else writes; otherwise go through <see cref="Read{T}"/> or <see cref="ReadAsync{T}"/>.</summary>
    public SearchIndex Current => ix;

    /// <summary>
    /// Run `read` under the index's read lock: the way to search, and to read what the hits point to (snippets,
    /// facets, stored text), while writes and merges go on. Take what you need out of the results inside `read`;
    /// don't start a write from it, and don't await in it.
    ///
    ///   var titles = engine.Read(ix =&gt; ix.Search("paris", new SearchOptions { Cache = false }).Hits.Select(h =&gt; h.Title).ToList());
    /// </summary>
    public T Read<T>(Func<SearchIndex, T> read)
    {
        ix.Lock.EnterReadLock();
        try
        {
            return read(ix);
        }
        finally
        {
            ix.Lock.ExitReadLock();
        }
    }

    /// <summary>
    /// <see cref="Read{T}"/> for servers: first waits, without holding a thread, for a turn among the searches
    /// allowed to run at once (a burst of requests queues here instead of all searching together), then runs
    /// `read` under the read lock. Searches inside `read` don't wait for a turn again. `cancel` stops the wait.
    ///
    ///   var ids = await engine.ReadAsync(ix =&gt; ix.Search(q, opts).Hits.Select(h =&gt; h.Id).ToList(), requestAborted);
    /// </summary>
    public async Task<T> ReadAsync<T>(Func<SearchIndex, T> read, CancellationToken cancel = default)
    {
        await ix.SearchGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            SearchIndex.GateHeld = ix;
            return Read(read);
        }
        finally
        {
            SearchIndex.GateHeld = null;
            ix.SearchGate.Release();
        }
    }

    /// <summary>The manifest's version: goes up each time segments are written or merged. For stats pages.</summary>
    public int ManifestVersion => manifestVersion;
    /// <summary>The write-ahead log file in use (wal-N.jsonl): goes up each time the in-memory segment is written out. For stats pages.</summary>
    public int WalGen => walGen;
    /// <summary>Whether a background merge is running.</summary>
    public bool Merging => !merging.IsCompleted;

    [GeneratedRegex(@"^wal-(\d+)\.jsonl$")]
    private static partial Regex WalRe();

    RapuEngine(IIndexStorage storage, Options opt)
    {
        this.storage = storage;
        this.opt = opt;
        if (opt.MaxConcurrentSearches is int n) ix.LimitSearches(Math.Max(1, n));
        if (opt.ThreadsPerSearch is int t) ix.ThreadLimit = Math.Max(1, t);
        CheckCompressionLevel(opt.CompressionLevel);
        memoryLimit = MemoryLimit(opt.MemoryLimitMB);
    }

    /// <summary>The index in the folder `dir` (<see cref="FolderStorage"/>), created when missing.</summary>
    public static RapuEngine Open(string dir, Options? opt = null) => Open(new FolderStorage(dir), opt);

    /// <summary>The index in `storage` (a new, empty one when it holds none). Every file the engine reads or writes goes through it.</summary>
    public static RapuEngine Open(IIndexStorage storage, Options? opt = null)
    {
        var e = new RapuEngine(storage, opt ?? new Options());
        try
        {
            e.Load();
        }
        catch
        {
            e.Abandon();
            throw;
        }
        return e;
    }

    /// <summary>An open that failed half way lets go of what it took.</summary>
    void Abandon()
    {
        disposed = true;
        wal?.Dispose();
        foreach (var s in ix.Frozen) s.Data.Release();
        ix.Frozen.Clear();
        writeLock?.Dispose();
    }

    sealed record SegInfo(string Name, string? Del, uint? DelCrc);

    /// <summary>Where the index's files are.</summary>
    public IIndexStorage Storage => storage;

    void Load()
    {
        if (!opt.ReadOnly) writeLock = storage.LockForWriting();
        if (!storage.Exists(ManifestFile))
        {
            walGen = 1;
            if (!opt.ReadOnly) WriteManifest();
        }
        else
        {
            using var m = JsonDocument.Parse(storage.ReadText(ManifestFile));
            var root = m.RootElement;
            manifestVersion = root.GetProperty("version").GetInt32();
            walGen = root.GetProperty("walGen").GetInt32();
            var segs = root.GetProperty("segments").EnumerateArray()
                .Select(s => new SegInfo(s.GetProperty("name").GetString()!,
                    s.TryGetProperty("del", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
                    s.TryGetProperty("delCrc", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetUInt32() : null))
                .ToList();
            var datas = new SegmentData[segs.Count];
            try
            {
                Parallel.For(0, segs.Count, i => datas[i] = SegmentData.Load(storage, segs[i].Name));
            }
            catch (AggregateException e)
            {
                // One bad segment stops the open: say which, as the error it is, and let go of the others.
                foreach (var d in datas) d?.Release();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            }
            for (int i = 0; i < segs.Count; i++)
            {
                byte[]? del = segs[i].Del != null ? storage.ReadAll(segs[i].Del!) : null;
                if (del != null && (del.Length < datas[i].NumDocs || (segs[i].DelCrc is { } want && Crc.Of(del.AsSpan(0, datas[i].NumDocs)) != want)))
                    throw new InvalidDataException($"{segs[i].Del}: the deletions file does not match its checksum or its segment (damaged)");
                ix.AddFrozen(new FrozenSegment(datas[i], del, segs[i].Del) { DelCrc = segs[i].DelCrc });
            }
        }
        manifestWalGen = walGen;
        // Replay WAL generations not yet in a segment.
        var gens = storage.List()
            .Select(f => WalRe().Match(f))
            .Where(x => x.Success).Select(x => int.Parse(x.Groups[1].Value)).Where(g => g >= walGen).Order().ToList();
        int replayed = 0;
        bool hadTorn = false;
        foreach (int g in gens) replayed += ReplayWal(g, ref hadTorn);
        if (replayed > 0) opt.Log($"replayed {replayed} ops from the WAL");
        if (gens.Count > 0) walGen = gens[^1];
        if (hadTorn) walGen++; // never append new JSONL onto a torn line without a trailing newline
        if (!opt.ReadOnly)
        {
            OpenWal();
            RemoveOrphans();
        }
        LoadColumns();
        if (opt.VerifyOnOpen && Verify() is { Problems.Count: > 0 } bad)
            throw new InvalidDataException($"{storage.Location}: {bad.Problems.Count} damaged file(s): {string.Join("; ", bad.Problems)}");
        if (opt.Config != null) SetConfig(opt.Config);
        else CheckConfig(force: true);
        RebuildVocab();
        if (opt.ReadOnly) vocabTask.Wait(); // one-shot tools want typo tolerance from the start
        else lock (writeGate) MaybeMerge();
    }

    // --- checksums ----------------------------------------------------------------------------

    /// <summary>What Verify found: how many segments it read, how many of them carry no checksums (written before files had them), and what is damaged.</summary>
    public sealed record VerifyResult(int Segments, int WithoutChecksums, IReadOnlyList<string> Problems);

    /// <summary>
    /// Read every segment's files whole and compare them with the checksums taken when they were written.
    /// Searches go on meanwhile. Opening an index checks only each segment's footer, the size of its stored text,
    /// and the small files it reads anyway (deletions, columns); this is the full check, and it takes about as
    /// long as reading the index from disk.
    /// </summary>
    public VerifyResult Verify()
    {
        var datas = new List<SegmentData>();
        ix.Lock.EnterReadLock();
        try
        {
            foreach (var f in ix.Frozen)
                if (f.Data.TryAddRef()) datas.Add(f.Data);
        }
        finally
        {
            ix.Lock.ExitReadLock();
        }
        var problems = new System.Collections.Concurrent.ConcurrentBag<string>();
        try
        {
            Parallel.ForEach(datas, d =>
            {
                if (d.Verify() is { } p) problems.Add(p);
            });
        }
        finally
        {
            foreach (var d in datas) d.Release();
        }
        return new VerifyResult(datas.Count, datas.Count(d => !d.HasChecksums), problems.Order(StringComparer.Ordinal).ToList());
    }

    // --- columns (Columns.cs) -----------------------------------------------------------------

    void LoadColumns()
    {
        var map = new Dictionary<string, Column>(StringComparer.Ordinal);
        foreach (var file in storage.List().Where(f => f.EndsWith(".col", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var c = Column.Load(storage, file);
                map[c.Name] = c;
            }
            catch (Exception e) when (e is IOException or InvalidDataException)
            {
                opt.Log($"column {file} not loaded: {e.Message}");
            }
        }
        if (map.Count > 0) ix.SetColumns(map);
    }

    /// <summary>Whether a name can be a column: 1 to 64 letters, digits, "_", "-" or ".". <see cref="SetColumn"/> throws on any other.</summary>
    public static bool IsValidColumnName(string name) => Column.ValidName(name);

    /// <summary>
    /// Set a column: a number per doc id, kept beside the index and read wherever a number field of that name is
    /// (search.json "boost", sort=, range=, rank layers), in place of the docs' own values. `merge` false: these
    /// values are the whole column; true: they are laid over what it holds (NaN removes an id). Searches see the
    /// old column or the new one, never a mix. Ids with no doc yet are kept for when one arrives.
    /// </summary>
    public void SetColumn(string name, IEnumerable<KeyValuePair<string, double>> values, bool merge = false)
    {
        if (opt.ReadOnly) throw new InvalidOperationException("read-only");
        if (!Column.ValidName(name)) throw new ArgumentException($"column name \"{name}\": letters, digits, _ - . (at most 64)");
        lock (writeGate)
        {
            ix.Columns.TryGetValue(name, out var old);
            var col = Column.Build(name, merge ? old : null, values);
            col.Save(storage, name + ".col");
            // Segments already reading this column get the new values ready before the swap, so no search waits for them.
            foreach (var seg in ix.Segments.ToList())
                if (old != null && seg.HasColumnValues(old)) seg.ColumnValues(col);
            var map = new Dictionary<string, Column>(ix.Columns, StringComparer.Ordinal) { [name] = col };
            ix.Lock.EnterWriteLock();
            try
            {
                ix.SetColumns(map);
            }
            finally
            {
                ix.Lock.ExitWriteLock();
            }
        }
    }

    /// <summary>Removes a column, so searches go back to the documents' own values for that field. Returns false when there was no such column.</summary>
    public bool DropColumn(string name)
    {
        if (opt.ReadOnly) throw new InvalidOperationException("read-only");
        lock (writeGate)
        {
            if (!ix.Columns.ContainsKey(name)) return false;
            var map = new Dictionary<string, Column>(ix.Columns, StringComparer.Ordinal);
            map.Remove(name);
            ix.Lock.EnterWriteLock();
            try
            {
                ix.SetColumns(map);
            }
            finally
            {
                ix.Lock.ExitWriteLock();
            }
            TryDelete(name + ".col");
            return true;
        }
    }

    // --- rank layers (RankLayers.cs) ----------------------------------------------------------

    /// <summary>
    /// Add a host rank layer: it runs over the top results of every relevance search, after the engine's own
    /// layers and those added before it. Not saved: add layers each time the index is opened. A layer whose
    /// answers change on their own (it reads something outside the index) should be paired with searches that
    /// skip the cache, or followed by ClearLayers/AddLayer when its data changes.
    /// </summary>
    public void AddLayer(IRankLayer layer) => SetLayers([.. ix.Layers, layer]);

    /// <summary>Removes every rank layer added with <see cref="AddLayer"/>.</summary>
    public void ClearLayers() => SetLayers([]);

    void SetLayers(IRankLayer[] layers)
    {
        lock (writeGate)
        {
            ix.Lock.EnterWriteLock();
            try
            {
                ix.SetLayers(layers);
            }
            finally
            {
                ix.Lock.ExitWriteLock();
            }
        }
    }

    // --- ranking settings (search.json) -------------------------------------------------------

    /// <summary>
    /// Applies ranking settings now, in place of search.json, which is no longer read (<see cref="CheckConfig"/> does
    /// nothing from then on). Searches already running finish with the old settings, and cached results are dropped.
    /// Nothing is written: keep the settings wherever you like and apply them again after each open, or pass them in
    /// <see cref="Options.Config"/>.
    /// </summary>
    public void SetConfig(SearchConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _ = config.Rules; // build the synonym and pin lookups here, not in the first search
        WarmBoosts(config);
        lock (configLock)
        {
            configFromCode = true;
            ConfigError = null;
            ix.Config = config;
        }
        if (config.Warnings.Count > 0) opt.Log($"settings applied: {string.Join("; ", config.Warnings)}");
    }

    /// <summary>Per-document boosts for new settings, built before they apply: the first search after a change doesn't pay for them.</summary>
    void WarmBoosts(SearchConfig config)
    {
        List<Segment> segs;
        lock (writeGate) segs = [.. ix.Segments];
        SearchIndex.WarmBoosts(segs, config);
    }

    /// <summary>The memory limit in bytes: the option, or a quarter of what the process may use, between 256 MB and 4 GB.</summary>
    internal static long MemoryLimit(int? mb)
    {
        if (mb is int m) return m > 0 ? m * (1L << 20) : throw new ArgumentOutOfRangeException(nameof(Options.MemoryLimitMB), mb, "expected a positive number of MB");
        return Math.Clamp(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4, 256L << 20, 4L << 30);
    }

    /// <summary>
    /// About how much memory merging this segment takes: its live chunks at about 20 times their compressed stored text
    /// each (the documents back as text, then the writer's postings), and at least 2 KB. Measured on 1M products: a
    /// merge of 1.6M chunks needed 6 to 10 GB.
    /// </summary>
    static long MergeBytes(FrozenSegment s)
    {
        long live = Math.Max(1, (long)s.NumChunks * (s.NumDocs - s.NumDeleted) / Math.Max(1, s.NumDocs));
        long perChunk = Math.Max(2048, 20 * s.Data.StoreBytes / Math.Max(1, s.NumChunks));
        return live * perChunk;
    }

    /// <summary>The segments to merge next from `candidates`, smallest first, as many as fit the memory limit (at most `max`).</summary>
    List<FrozenSegment> Fitting(IEnumerable<FrozenSegment> candidates, int max)
    {
        var group = new List<FrozenSegment>();
        long sum = 0;
        foreach (var s in candidates.OrderBy(MergeBytes))
        {
            long b = MergeBytes(s);
            if (group.Count >= max || sum + b > memoryLimit) break;
            group.Add(s);
            sum += b;
        }
        return group;
    }

    /// <summary>Throws for a compression level outside 1 to 22 (null: the default).</summary>
    internal static void CheckCompressionLevel(int? level)
    {
        if (level is < 1 or > 22) throw new ArgumentOutOfRangeException(nameof(Options.CompressionLevel), level, "expected 1 to 22");
    }

    /// <summary>Whether the settings came from <see cref="SetConfig"/> or <see cref="Options.Config"/> rather than search.json.</summary>
    public bool ConfigFromCode => configFromCode;
    volatile bool configFromCode;

    /// <summary>Where search.json is: a path for an index in a folder, otherwise the storage's location and the name.</summary>
    public string ConfigPath => storage is FolderStorage f
        ? Path.Combine(f.Path, SearchConfig.FileName)
        : $"{storage.Location}/{SearchConfig.FileName}";
    /// <summary>Why the file couldn't be read (the previous settings stay), or null.</summary>
    public string? ConfigError { get; private set; }
    long configChecked;
    /// <summary>The storage's Version of search.json when it was last read (0: none).</summary>
    long configStamp;
    readonly object configLock = new();

    /// <summary>Re-read search.json when it changed (checked at most once a second unless forced). Does nothing once settings came from code.</summary>
    public void CheckConfig(bool force = false)
    {
        if (configFromCode) return;
        long now = Environment.TickCount64;
        if (!force && now - Volatile.Read(ref configChecked) < 1000) return;
        Volatile.Write(ref configChecked, now);
        long stamp = storage.Version(SearchConfig.FileName);
        if (stamp == configStamp) return;
        lock (configLock)
        {
            if (configFromCode || stamp == configStamp) return;
            try
            {
                var c = SearchConfig.Load(storage);
                _ = c.Rules;
                WarmBoosts(c);
                ix.Config = c;
                configStamp = stamp;
                ConfigError = null;
                if (c.Source != null) opt.Log($"search.json loaded{(c.Warnings.Count > 0 ? ": " + string.Join("; ", c.Warnings) : "")}");
            }
            catch (Exception e) when (e is IOException or FormatException or System.Text.Json.JsonException or InvalidOperationException)
            {
                // Transient IOException (e.g. editor still saving): leave configStamp untouched so we retry next check.
                if (e is not IOException) configStamp = stamp;
                ConfigError = e.Message;
                opt.Log($"search.json not applied ({e.Message}): keeping the previous settings");
            }
        }
    }

    /// <summary>
    /// Apply one WAL generation. `hadTorn` is set when the file must not be appended to: a line a crash cut
    /// short, or a last line without its newline (a complete op whose "\n" never reached the file: appending
    /// would join the next op onto it, and neither would parse on the following open).
    /// </summary>
    int ReplayWal(int gen, ref bool hadTorn)
    {
        int n = 0, lineNo = 0, skipped = 0, lastSkipped = 0;
        // A read-only tool may replay the WAL of an index a server is writing: it reads what was there when it opened.
        using var walFile = storage.OpenRead(WalFile(gen));
        if (walFile.Length > 0)
        {
            Span<byte> last = stackalloc byte[1];
            walFile.ReadExactly(last, walFile.Length - 1, WalFile(gen));
            if (last[0] != '\n') hadTorn = true;
        }
        using var walReader = new StreamReader(new StorageIo.ReadStream(walFile), System.Text.Encoding.UTF8, true, 1 << 16);
        while (walReader.ReadLine() is { } line)
        {
            lineNo++;
            if (line.Length == 0) continue;
            DocInput? add = null;
            string? del = null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                switch (e.GetProperty("op").GetString())
                {
                    case "add":
                        add = DocInput.Parse(e.GetProperty("doc"));
                        break;
                    case "del":
                        del = e.GetProperty("id").GetString()!;
                        break;
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
            {
                // A torn line from a crash: everything before it was applied; open a fresh WAL generation next.
                hadTorn = true;
                skipped++;
                lastSkipped = lineNo;
                continue;
            }
            // Applied outside the try: an engine error here is not a torn line.
            if (add != null) ix.Add(add);
            else if (del != null) ix.Delete(del);
            n++;
        }
        // A torn line is the last one. Anything else is damage worth knowing about.
        if (skipped > 1 || (skipped == 1 && lastSkipped != lineNo))
            opt.Log($"wal-{gen}.jsonl: skipped {skipped} unreadable line(s) (last: line {lastSkipped} of {lineNo})");
        return n;
    }

    void OpenWal()
    {
        wal?.Dispose();
        wal = null;
        wal = storage.OpenLog(WalFile(walGen));
    }

    static string WalFile(int gen) => $"wal-{gen}.jsonl";

    const string ManifestFile = "manifest.json";

    // --- writes -------------------------------------------------------------------------------

    /// <summary>Add or replace docs (same id = replace). Searchable when this returns.</summary>
    public void Add(IReadOnlyList<DocInput> docs)
    {
        if (opt.ReadOnly) throw new InvalidOperationException("read-only");
        lock (writeGate)
        {
            var ms = new MemoryStream();
            foreach (var d in docs)
            {
                // A doc built in code (not parsed from JSON) has no title key yet: without it, title match
                // would only find the doc after a restart, when the WAL is parsed.
                d.Prepare();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteString("op", "add");
                    w.WritePropertyName("doc");
                    d.WriteJson(w);
                    w.WriteEndObject();
                }
                ms.WriteByte((byte)'\n');
            }
            AppendWal(ms);
            ix.Lock.EnterWriteLock();
            try
            {
                foreach (var d in docs) ix.Add(d);
            }
            finally
            {
                ix.Lock.ExitWriteLock();
            }
            if (ix.Live.NumChunks >= opt.FreezeChunks) Freeze();
        }
    }

    /// <summary>Deletes the document with this id. It stops matching as soon as the call returns. Returns false when no document had the id.</summary>
    public bool Delete(string id)
    {
        if (opt.ReadOnly) throw new InvalidOperationException("read-only");
        lock (writeGate)
        {
            if (!ix.Contains(id)) return false;
            var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("op", "del");
                w.WriteString("id", id);
                w.WriteEndObject();
            }
            ms.WriteByte((byte)'\n');
            AppendWal(ms);
            ix.Lock.EnterWriteLock();
            try
            {
                return ix.Delete(id);
            }
            finally
            {
                ix.Lock.ExitWriteLock();
            }
        }
    }

    void AppendWal(MemoryStream ms)
    {
        wal!.Append(ms.GetBuffer().AsSpan(0, (int)ms.Length));
        wal.Flush(opt.SyncWal);
    }

    /// <summary>Write the live segment and pending deletions now (also done on shutdown).</summary>
    public void Commit()
    {
        if (opt.ReadOnly) return;
        lock (writeGate) Freeze();
    }

    /// <summary>Caller holds writeGate.</summary>
    void Freeze()
    {
        var live = ix.Live;
        var docs = new List<DocInput>();
        for (int d = 0; d < live.NumDocs; d++)
            if (live.Deleted[d] == 0) docs.Add(live.Inputs[d]);
        if (docs.Count == 0 && live.NumDocs == 0 && !ix.Frozen.Any(s => s.DelDirty)) return;
        var t0 = Stopwatch.GetTimestamp();
        FrozenSegment? seg = null;
        if (docs.Count > 0)
        {
            string name = NewName();
            SegmentWriter.Write(storage, name, docs, reorder: false, compressionLevel: opt.CompressionLevel ?? 0);
            seg = new FrozenSegment(SegmentData.Load(storage, name), null, null);
        }
        int fromGen = manifestWalGen; // every generation from the manifest's on is now in segments
        walGen++;
        OpenWal();
        ix.Lock.EnterWriteLock();
        try
        {
            if (seg != null) ix.FreezeLive(seg);
            else ix.ResetLive();
        }
        finally
        {
            ix.Lock.ExitWriteLock();
        }
        WriteManifest();
        for (int g = fromGen; g < walGen; g++) TryDelete(WalFile(g));
        if (seg != null)
        {
            opt.Log($"froze {docs.Count} docs / {seg.NumChunks} chunks in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
            // Incremental delta vocab for small freezes onto an existing populated index:
            // avoids rescanning all big segments on every 5k-chunk freeze.
            if (ix.Vocab is { Count: > 0 } && extraVocabSegs.Count + 1 < opt.MergeFactor &&
                extraVocabSegs.Sum(s => (long)s.NumChunks) + seg.NumChunks < 50_000)
            {
                extraVocabSegs.Add(seg);
                RebuildExtraVocab(extraVocabSegs.ToList());
            }
            else
            {
                extraVocabSegs.Clear();
                RebuildVocab();
            }
        }
        MaybeMerge();
    }

    // --- merges -------------------------------------------------------------------------------

    /// <summary>Start a tiered merge if a size tier has MergeFactor segments (one merge at a time). Caller holds writeGate.</summary>
    /// <summary>RapuEngine.Options.MemoryLimitMB in bytes (merges).</summary>
    long memoryLimit;
    /// <summary>Whether the last merge failed (Optimize stops instead of trying the same group again).</summary>
    volatile bool mergeFailed;

    void MaybeMerge()
    {
        if (opt.ReadOnly || disposed || !merging.IsCompleted) return;
        int f = opt.MergeFactor, b = opt.FreezeChunks;
        var tiers = new SortedDictionary<int, List<FrozenSegment>>();
        foreach (var s in ix.Frozen)
        {
            // Segments near the cap are done, unless deletions have hollowed them out. 40%, not half: a build
            // with --segment-chunks 500000 writes segments just under 500k, which must not all merge on open.
            if (s.NumChunks >= opt.MaxSegmentChunks * 2 / 5 && s.NumDeleted * 5 < s.NumDocs) continue;
            double live = (double)s.NumChunks * (s.NumDocs - s.NumDeleted) / Math.Max(1, s.NumDocs);
            int tier = Math.Max(0, (int)Math.Floor(Math.Log(Math.Max(1.0, live) / b) / Math.Log(f) + 1e-9));
            if (!tiers.TryGetValue(tier, out var l)) tiers[tier] = l = new();
            l.Add(s);
        }
        // The first tier with enough segments, merging as many of them as fit the memory limit.
        foreach (var l in tiers.Values)
        {
            if (l.Count < f) continue;
            var sources = Fitting(l, f);
            if (sources.Count < 2) continue;
            merging = Task.Run(() => Merge(sources));
            return;
        }
    }

    /// <summary>
    /// Merges segments, and drops deleted documents, until everything is one segment or the next merge wouldn't fit
    /// <see cref="Options.MemoryLimitMB"/>. Waits until done.
    /// </summary>
    public void Optimize()
    {
        while (true)
        {
            merging.Wait();
            lock (writeGate)
            {
                if (!merging.IsCompleted) continue;
                var all = ix.Frozen.ToList();
                var group = Fitting(all, int.MaxValue);
                if (group.Count < 2)
                {
                    // Nothing pairs up: still rewrite one segment that has deletions, if it fits.
                    var hollow = all.Where(s => s.NumDeleted > 0 && MergeBytes(s) <= memoryLimit).OrderBy(MergeBytes).FirstOrDefault();
                    if (hollow == null) return;
                    group = [hollow];
                }
                mergeFailed = false;
                merging = Task.Run(() => Merge(group));
            }
            merging.Wait();
            if (mergeFailed) return;
        }
    }

    void Merge(List<FrozenSegment> sources)
    {
        try
        {
            var t0 = Stopwatch.GetTimestamp();
            // Snapshot of the docs to keep; later deletions are carried over at the swap.
            var keep = new List<(FrozenSegment Seg, int Doc)>();
            ix.Lock.EnterReadLock();
            try
            {
                foreach (var s in sources)
                    for (int d = 0; d < s.NumDocs; d++)
                        if (s.Deleted[d] == 0) keep.Add((s, d));
            }
            finally
            {
                ix.Lock.ExitReadLock();
            }
            var docs = new DocInput[keep.Count];
            Parallel.For(0, keep.Count, i => docs[i] = keep[i].Seg.Data.ReadDoc(keep[i].Doc));
            var parts = SegmentWriter.Write(storage, NewName, docs, reorder: true, opt.MaxSegmentChunks, compressionLevel: opt.CompressionLevel ?? 0);
            var merged = parts.Select(p => new FrozenSegment(SegmentData.Load(storage, p.Name), null, null)).ToList();
            lock (writeGate)
            {
                ix.Lock.EnterWriteLock();
                try
                {
                    ix.ReplaceSegments(sources, merged);
                }
                finally
                {
                    ix.Lock.ExitWriteLock();
                }
                WriteManifest();
                opt.Log($"merged {sources.Count} segments -> {merged.Count} ({merged.Sum(m => m.NumDocs)} docs / {merged.Sum(m => m.NumChunks)} chunks) in " +
                        $"{Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
                // Grace period for callers holding a returned Hit (e.g. MakeSnippet after Optimize),
                // combined with refcounting so background readers (search, vocab, warming) taking >30s stay safe.
                foreach (var s in sources)
                {
                    var data = s.Data;
                    var name = s.Name;
                    var delFile = s.DelFile;
                    data.SetOnDisposed(() =>
                    {
                        TryDelete(name + ".seg");
                        TryDelete(name + ".store");
                        if (delFile != null) TryDelete(delFile);
                    });
                    pendingRelease.Add(data);
                    _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => ReleasePending(data), TaskScheduler.Default);
                }
                extraVocabSegs.Clear();
                RebuildVocab();
            }
        }
        catch (Exception e)
        {
            opt.Log($"merge failed: {e}");
            mergeFailed = true;
            return;
        }
        lock (writeGate) MaybeMerge();
    }

    // --- files --------------------------------------------------------------------------------

    /// <summary>Write pending .del files and a new manifest (atomically). Caller holds writeGate.</summary>
    void WriteManifest()
    {
        manifestVersion++;
        manifestWalGen = walGen;
        var obsolete = new List<string>();
        foreach (var s in ix.Frozen)
        {
            if (!s.DelDirty) continue;
            string del = $"{s.Name}-{manifestVersion}.del";
            storage.WriteAll(del, s.Deleted.AsSpan(0, s.NumDocs));
            if (s.DelFile != null) obsolete.Add(s.DelFile);
            s.DelFile = del;
            s.DelCrc = Crc.Of(s.Deleted.AsSpan(0, s.NumDocs));
            s.DelDirty = false;
        }
        var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", manifestVersion);
            w.WriteNumber("walGen", walGen);
            w.WriteStartArray("segments");
            foreach (var s in ix.Frozen)
            {
                w.WriteStartObject();
                w.WriteString("name", s.Name);
                w.WriteNumber("docs", s.NumDocs);
                w.WriteNumber("chunks", s.NumChunks);
                if (s.DelFile != null) w.WriteString("del", s.DelFile);
                if (s.DelFile != null && s.DelCrc is { } crc) w.WriteNumber("delCrc", crc);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        storage.WriteAll(ManifestFile, ms.GetBuffer().AsSpan(0, (int)ms.Length));
        foreach (var f in obsolete) TryDelete(f);
    }

    /// <summary>Files a crash left behind: segments merged away (or half written), old .del files, old WALs.</summary>
    void RemoveOrphans(IReadOnlyList<FrozenSegment>? active = null)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestFile };
        foreach (var s in active ?? ix.Frozen)
        {
            keep.Add(s.Name + ".seg");
            keep.Add(s.Name + ".store");
            if (s.DelFile != null) keep.Add(s.DelFile);
        }
        foreach (string n in storage.List().ToList())
        {
            bool ours = n.EndsWith(".seg") || n.EndsWith(".store") || n.EndsWith(".del") || n.EndsWith(".tmp") ||
                        (WalRe().Match(n) is { Success: true } m && int.Parse(m.Groups[1].Value) < manifestWalGen);
            if (ours && !keep.Contains(n)) TryDelete(n);
        }
    }

    void TryDelete(string file)
    {
        try
        {
            storage.Delete(file);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    static int nameSeq;

    static string NewName() =>
        $"s{DateTime.UtcNow.Ticks:x}{Interlocked.Increment(ref nameSeq) & 0xfff:x3}";

    /// <summary>Typo-tolerance vocabulary over the frozen segments, rebuilt in the background after changes.</summary>
    /// <summary>Wait for the typo-tolerance vocabulary to catch up with the segments (it is rebuilt in the background).</summary>
    internal void WaitForVocab() => vocabTask.Wait();

    void RebuildExtraVocab(List<FrozenSegment> segs)
    {
        int want = Interlocked.Increment(ref vocabWanted);
        var datas = new List<SegmentData>(segs.Count);
        foreach (var f in segs)
            if (f.Data.TryAddRef()) datas.Add(f.Data);
        vocabTask = vocabTask.ContinueWith(_ =>
        {
            try
            {
                if (Volatile.Read(ref vocabWanted) != want) return;
                var v = Vocabulary.Build(datas, minDf: Vocabulary.MinDf);
                ix.SetExtraVocab(v);
            }
            finally
            {
                foreach (var d in datas) d.Release();
            }
        }, TaskScheduler.Default);
    }

    void RebuildVocab()
    {
        int want = Interlocked.Increment(ref vocabWanted);
        vocabTask = vocabTask.ContinueWith(_ =>
        {
            if (Volatile.Read(ref vocabWanted) != want) return; // a newer rebuild is queued
            List<SegmentData> datas;
            ix.Lock.EnterReadLock();
            try
            {
                datas = new List<SegmentData>(ix.Frozen.Count);
                foreach (var f in ix.Frozen)
                    if (f.Data.TryAddRef()) datas.Add(f.Data);
            }
            finally
            {
                ix.Lock.ExitReadLock();
            }
            try
            {
                var tv = Stopwatch.GetTimestamp();
                var v = Vocabulary.Build(datas);
                ix.SetVocab(v);
                opt.Log($"vocabulary: {v.Count:N0} of {v.AllTerms:N0} distinct terms (df >= {Vocabulary.MinDf}) in " +
                        $"{Stopwatch.GetElapsedTime(tv).TotalMilliseconds:F0}ms");
            }
            finally
            {
                foreach (var d in datas) d.Release();
            }
        }, TaskScheduler.Default);
    }

    void ReleasePending(SegmentData data)
    {
        bool owned;
        lock (writeGate) owned = pendingRelease.Remove(data);
        if (owned) data.Release();
    }

    /// <summary>Waits for background work, then closes the files. Call <see cref="Commit"/> first so the next open is quicker.</summary>
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { merging.Wait(); }
        catch (AggregateException) { }
        try { vocabTask.Wait(); }
        catch (AggregateException) { }
        wal?.Dispose();
        // Close all mapped segment views and store handles cleanly before orphan cleanup.
        List<FrozenSegment> active;
        ix.Lock.EnterWriteLock();
        try
        {
            active = ix.Frozen.ToList();
            ix.Frozen.Clear();
        }
        finally
        {
            ix.Lock.ExitWriteLock();
        }
        foreach (var s in active) s.Data.Release();
        List<SegmentData> pending;
        lock (writeGate)
        {
            pending = pendingRelease.ToList();
            pendingRelease.Clear();
        }
        foreach (var d in pending) d.Release();
        if (!opt.ReadOnly) lock (writeGate) RemoveOrphans(active);
        writeLock?.Dispose();
    }
}
