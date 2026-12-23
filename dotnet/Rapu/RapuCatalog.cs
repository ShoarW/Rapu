using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Rapu;

/// <summary>
/// Several indexes, each with a name, in one folder or any ICatalogStorage: create one, fill it, search it, rebuild it, drop it.
///
///   using var catalog = RapuCatalog.Open("data/indexes");
///   using (var ingest = catalog.Begin("products"))      // a new index, or a new copy of an existing one
///   {
///       ingest.Add(docs);
///       ingest.Complete();                              // searches move to the new copy here
///   }
///   var hits = catalog["products"].Engine.Read(ix => ix.Search("red shoes").Hits.Select(h => h.Id).ToList());
///
/// A rebuild is written beside the index being searched, which keeps answering until Complete; the old copy is
/// then closed and removed after <see cref="Options.RetireAfter"/>. Ask the catalog for the index on each
/// request (it is one dictionary read): an <see cref="Index"/> kept across a rebuild is the old copy.
///
/// Where: an ICatalogStorage. In a folder (RapuCatalog.Open(path), FolderCatalogStorage), &lt;root&gt;/&lt;name&gt;/current names the
/// copy in use (g1, g2, ...), each copy an ordinary index folder.
/// </summary>
public sealed partial class RapuCatalog : IDisposable
{
    /// <summary>Settings for <see cref="Open(string, Options?)"/>.</summary>
    public sealed class Options
    {
        /// <summary>Engine settings for an index, by name. Null: the defaults.</summary>
        public Func<string, RapuEngine.Options>? Engine;
        /// <summary>Open every index for searching only: Create, Begin and Drop are refused.</summary>
        public bool ReadOnly;
        /// <summary>How long a replaced copy stays open for searches already running on it.</summary>
        public TimeSpan RetireAfter = TimeSpan.FromSeconds(30);
        /// <summary>One line per catalog event: an index created, a new copy put in use, an index dropped. Default: none.</summary>
        public Action<string> Log = _ => { };
    }

    /// <summary>One copy of a named index, open.</summary>
    public sealed class Index
    {
        /// <summary>The index's name in the catalog.</summary>
        public required string Name { get; init; }
        /// <summary>The open engine for this copy. Search and write through it.</summary>
        public required RapuEngine Engine { get; init; }
        /// <summary>Where this copy's files are.</summary>
        public required IIndexStorage Storage { get; init; }
        /// <summary>This copy's folder, for a catalog in a folder (FolderCatalogStorage); otherwise its storage's location.</summary>
        public string Directory => Storage is FolderStorage f ? f.Path : Storage.Location;
        /// <summary>1 for the first copy, one more for each rebuild.</summary>
        public required int Generation { get; init; }
    }

    readonly ICatalogStorage storage;
    readonly Options opt;
    readonly object gate = new();
    readonly ConcurrentDictionary<string, Index> open = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Ingest> ingests = new(StringComparer.OrdinalIgnoreCase);
    readonly List<Index> retired = new();
    bool disposed;
    IDisposable? writeLock;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex NameRe();

    /// <summary>Letters, digits, _ and -, starting with a letter or digit, at most 64.</summary>
    public static bool ValidName(string? name) => name != null && NameRe().IsMatch(name);

    RapuCatalog(ICatalogStorage storage, Options opt)
    {
        this.storage = storage;
        this.opt = opt;
    }

    /// <summary>The catalog's folder for one in a folder (FolderCatalogStorage), otherwise its storage's location.</summary>
    public string Root => storage is FolderCatalogStorage f ? f.Root : storage.Location;
    /// <summary>Where the catalog's indexes live.</summary>
    public ICatalogStorage Storage => storage;
    /// <summary>Whether the catalog was opened for searching only (<see cref="Options.ReadOnly"/>).</summary>
    public bool ReadOnly => opt.ReadOnly;

    /// <summary>Open every index under the folder `root` (created when missing).</summary>
    public static RapuCatalog Open(string root, Options? opt = null) => Open(new FolderCatalogStorage(root), opt);

    /// <summary>Open every index in `storage`.</summary>
    public static RapuCatalog Open(ICatalogStorage storage, Options? opt = null)
    {
        var c = new RapuCatalog(storage, opt ?? new Options());
        if (!c.opt.ReadOnly) c.writeLock = storage.LockForWriting(); // one catalog writes a storage
        try
        {
            foreach (string name in storage.Names().Where(ValidName).Order(StringComparer.Ordinal))
            {
                int gen = c.CurrentGen(name);
                if (gen > 0) c.open[name] = c.OpenCopy(name, gen);
                if (!c.opt.ReadOnly) c.RemoveOtherCopies(name, gen);
            }
        }
        catch
        {
            c.Dispose();
            throw;
        }
        return c;
    }

    /// <summary>The copy in use, or 0 (also when the pointer names a copy that holds no index).</summary>
    int CurrentGen(string name)
    {
        int gen = storage.Current(name);
        return gen > 0 && storage.Copy(name, gen).Exists("manifest.json") ? gen : 0;
    }

    int NextGen(string name) => storage.Copies(name).DefaultIfEmpty(0).Max() + 1;

    /// <summary>Copies an ingest left unfinished, or a rebuild replaced, before the process stopped.</summary>
    void RemoveOtherCopies(string name, int keep)
    {
        foreach (int g in storage.Copies(name).ToList())
            if (g != keep) storage.Remove(name, g);
        if (keep == 0) RemoveIfEmpty(name);
    }

    /// <summary>A name with no copies and nothing in use leaves no trace.</summary>
    void RemoveIfEmpty(string name)
    {
        if (storage.Current(name) == 0 && !storage.Copies(name).Any()) storage.Remove(name);
    }

    Index OpenCopy(string name, int gen)
    {
        var eo = opt.Engine?.Invoke(name) ?? new RapuEngine.Options { Log = opt.Log };
        if (opt.ReadOnly) eo.ReadOnly = true;
        var copy = storage.Copy(name, gen);
        var engine = RapuEngine.Open(copy, eo);
        return new Index { Name = name, Engine = engine, Storage = copy, Generation = gen };
    }

    /// <summary>The names of the indexes that can be searched, in order.</summary>
    public IReadOnlyList<string> Names => open.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The index in use under this name, or null.</summary>
    public Index? Find(string? name) => name != null && open.TryGetValue(name, out var ix) ? ix : null;

    /// <summary>The copy in use of the index `name`. Throws <see cref="KeyNotFoundException"/> when there is none; use <see cref="Find"/> to get null instead.</summary>
    public Index this[string name] => Find(name) ?? throw new KeyNotFoundException($"no index named \"{name}\"");

    /// <summary>The ingest open for this name (Begin), or null.</summary>
    public Ingest? Ingesting(string? name)
    {
        if (name == null) return null;
        lock (gate) return ingests.GetValueOrDefault(name);
    }

    void Writable(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (opt.ReadOnly) throw new InvalidOperationException("read-only");
        if (!ValidName(name)) throw new ArgumentException($"index name \"{name}\": letters, digits, _ and - (at most 64)");
    }

    /// <summary>
    /// A new, empty index that takes docs as they come (RapuEngine.Add), for when there is no bulk load to start from.
    /// `config`: ranking settings written as its search.json (null: the defaults). Throws InvalidOperationException when
    /// the name is taken.
    /// </summary>
    public Index Create(string name, SearchConfig? config = null)
    {
        Writable(name);
        lock (gate)
        {
            if (open.ContainsKey(name)) throw new InvalidOperationException($"index \"{name}\" already exists");
            if (ingests.ContainsKey(name)) throw new InvalidOperationException($"an ingest is open for \"{name}\"");
            // An index with no docs is an ingest that added none.
            int gen = NextGen(name);
            try
            {
                using var empty = Ingest.Create(storage.Copy(name, gen), new Ingest.Options { Config = config, Log = opt.Log });
                empty.Complete();
            }
            catch
            {
                Abandoned(name, gen);
                throw;
            }
            var ix = OpenCopy(name, gen);
            storage.SetCurrent(name, gen);
            open[name] = ix;
            opt.Log($"index {name}: created");
            return ix;
        }
    }

    /// <summary>A copy that never came into use: removed, and the name too when it has nothing else.</summary>
    void Abandoned(string name, int gen)
    {
        storage.Remove(name, gen);
        RemoveIfEmpty(name);
    }

    /// <summary>
    /// Start building a copy of the index `name`, new or existing. Nothing changes for searches until the ingest's
    /// Complete: the copy then takes the name, and for an existing index it replaces every doc (docs added to the
    /// old copy meanwhile are not carried over). Unless the ingest brings its own, the index's search.json comes
    /// along, and with `keepColumns` so do its columns. One ingest per name at a time; Dispose abandons it.
    /// </summary>
    public Ingest Begin(string name, Ingest.Options? options = null, bool keepColumns = true)
    {
        Writable(name);
        lock (gate)
        {
            if (ingests.ContainsKey(name)) throw new InvalidOperationException($"an ingest is already open for \"{name}\"");
            int gen = NextGen(name);
            options ??= new Ingest.Options { Log = opt.Log };
            Ingest ingest;
            try
            {
                ingest = Ingest.Create(storage.Copy(name, gen), options);
            }
            catch
            {
                Abandoned(name, gen);
                throw;
            }
            ingest.Completed = done => Swap(name, gen, done, keepColumns);
            ingest.Ended = ended =>
            {
                lock (gate)
                {
                    if (ingests.TryGetValue(name, out var mine) && ReferenceEquals(mine, ended)) ingests.Remove(name);
                    // An abandoned build leaves no trace (and a first one, not even the name).
                    if (!ended.IsCompleted) Abandoned(name, gen);
                }
            };
            ingests[name] = ingest;
            return ingest;
        }
    }

    /// <summary>The finished copy takes the name. Runs inside Ingest.Complete.</summary>
    void Swap(string name, int gen, Ingest done, bool keepColumns)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var t0 = Stopwatch.GetTimestamp();
            var old = Find(name);
            if (old != null)
            {
                // What belongs to the index and not to its docs comes along, unless the ingest brought its own.
                var from = old.Engine.Storage;
                if (!done.HasFile(SearchConfig.FileName) && from.Exists(SearchConfig.FileName))
                    from.CopyFile(SearchConfig.FileName, done.Storage);
                if (keepColumns)
                    foreach (string col in from.List().Where(n => n.EndsWith(".col", StringComparison.OrdinalIgnoreCase)).ToList())
                        if (!done.HasFile(col)) from.CopyFile(col, done.Storage);
            }
            var next = OpenCopy(name, gen);
            next.Engine.Read(ix => ix.Search("warm up")); // the first search on the new copy is not a visitor's
            storage.SetCurrent(name, gen);
            open[name] = next;
            opt.Log($"index {name}: copy g{gen} in use ({done.Docs} docs), opened in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms");
            if (old != null) Retire(old);
        }
    }

    /// <summary>Close a replaced copy and remove its files, once searches still running on it have had time to end.</summary>
    void Retire(Index old)
    {
        retired.Add(old);
        _ = Task.Delay(opt.RetireAfter).ContinueWith(_ =>
        {
            lock (gate)
            {
                if (!retired.Remove(old)) return;
                Close(old, remove: true);
            }
        }, TaskScheduler.Default);
    }

    void Close(Index ix, bool remove)
    {
        ix.Engine.Dispose();
        if (remove) storage.Remove(ix.Name, ix.Generation);
    }

    /// <summary>Remove an index and its files. An ingest open for the name is abandoned. False when there is no such index.</summary>
    public bool Drop(string name)
    {
        Writable(name);
        Ingest? ingest;
        lock (gate) ingest = ingests.GetValueOrDefault(name);
        ingest?.Dispose();
        lock (gate)
        {
            if (!open.TryRemove(name, out var ix)) return false;
            Close(ix, remove: true);
            foreach (var r in retired.Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                retired.Remove(r);
                Close(r, remove: true);
            }
            storage.Remove(name);
            opt.Log($"index {name}: dropped");
            return true;
        }
    }

    /// <summary>Write every index's pending docs to its segments (hosts call this when they stop).</summary>
    public void Commit()
    {
        foreach (var ix in open.Values) ix.Engine.Commit();
    }

    /// <summary>Closes every index. Open ingests are abandoned.</summary>
    public void Dispose()
    {
        List<Ingest> pending;
        lock (gate)
        {
            if (disposed) return;
            pending = ingests.Values.ToList();
        }
        foreach (var i in pending) i.Dispose();
        lock (gate)
        {
            disposed = true;
            foreach (var r in retired) Close(r, remove: !opt.ReadOnly);
            retired.Clear();
            foreach (var ix in open.Values) Close(ix, remove: false);
            open.Clear();
            writeLock?.Dispose();
        }
    }
}
