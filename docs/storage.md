# Storage

All index and catalog I/O passes through `IIndexStorage` and `ICatalogStorage`. Passing a directory path to `RapuEngine.Open`, `Ingest.Create`, or `RapuCatalog.Open` is shorthand for `new FolderStorage(path)` or `new FolderCatalogStorage(path)`.

```csharp
var storage = new MemoryStorage();
using (var ingest = Ingest.Create(storage))
{
    ingest.Add(docs);
    ingest.Complete();
}
using var engine = RapuEngine.Open(storage);

using var remote = RapuEngine.Open(new MyHttpStorage(url), new RapuEngine.Options { ReadOnly = true });
```

## Built-in providers

| Type | Behavior |
| --- | --- |
| `FolderStorage(path, memoryMap = true)` | Default disk storage. Memory-maps `.seg` files; writes new files via `<name>.tmp` and atomic rename. Pass `memoryMap: false` on filesystems with poor mmap support. |
| `MemoryStorage(name?)` | Stores all files in pinned managed arrays in-process (including WAL across close/reopen while the object lives). Exposes total size via `Bytes`. |
| `FolderCatalogStorage(root)` | Default catalog storage (`<root>/<name>/g<n>` directories plus a `current` file). |
| `MemoryCatalogStorage()` | In-memory catalog storage. |

## Index file layout

| File | Purpose |
| --- | --- |
| `manifest.json` | Active segment list, deletion filenames, and WAL generation. Written last on creation. |
| `<seg>.seg` | Immutable segment postings, front-coded term dictionary, doc table, facets, optional `RPV1` int8 vectors, and CRC-32C footer. |
| `<seg>.store` | Zstandard-compressed chunk text for snippets and `Get()`. |
| `<seg>-<v>.del` | Deleted/replaced document bitset for a segment at manifest version `v`. |
| `wal-<gen>.jsonl` | Write-ahead log of mutations not yet frozen to a segment; replayed on open. |
| `<name>.col` | Numeric sidecar column (16 bytes per ID). |
| `search.json` | Optional ranking configuration; polled for version changes (~1/s). |
| `write.lock` | Exclusive lock file held by the active writer and removed on close. |

## `IIndexStorage` contract

Implementations must be thread-safe across concurrent readers.

| Member | Contract |
| --- | --- |
| `Location` | Display identifier (path, URL) for diagnostics. |
| `List()` | Lists existing filenames in any order (empty if new). |
| `Exists(name)` | Returns whether `name` exists. |
| `Version(name)` | Monotonic/changing version token per replacement (`0` if absent). Used to detect `search.json` updates. |
| `OpenRead(name)` | Returns `IStorageFile`, or throws `FileNotFoundException`. Must remain readable until disposed even if deleted or replaced. |
| `Create(name)` | Returns `IStorageOutput`. Must not become visible under `name` until `Commit()`. |
| `OpenLog(name)` | Opens or creates an `IStorageLog` for WAL appends (read back via `OpenRead` on open). |
| `Delete(name)` | Deletes a file. Missing files must not throw; transient `IOException` is retried on the next cleanup cycle. |
| `LockForWriting()` | Acquires an exclusive writer handle; throws `IOException` if already held. |

### Supporting interfaces

- **`IStorageFile`**:
  - `Length`: file size in bytes.
  - `Read(Span<byte> span, long offset)`: thread-safe positional read returning bytes read (short reads only at EOF).
  - `Map()`: returns a pointer (`nint`) to the full file valid until `Dispose()`, or `0` if mapping is unsupported.
- **`IStorageOutput`**:
  - `Write(ReadOnlySpan<byte>)`: buffers/writes bytes.
  - `Commit()`: makes the file durable and atomically publishes it under `name` (replacing any previous version). Readers must never see partial writes. Disposing without `Commit()` discards the temporary data.
- **`IStorageLog`**:
  - `Append(ReadOnlySpan<byte>)`: sequential append.
  - `Flush(bool durable)`: makes appended data visible to subsequent opens; when `durable` is `true` (`SyncWal`), must survive power loss.

### `Map()` vs. ranged reads

Searches operate directly over memory addresses for `.seg` files:
- When `Map()` returns a non-zero address (`FolderStorage`, `MemoryStorage`), segments are read in place with zero extra copy and OS-managed paging.
- When `Map()` returns `0` (e.g. HTTP or object storage), `RapuEngine.Open` loads every `.seg` file into managed memory at startup and reads `.store` records on demand via ranged `Read` calls during snippet generation. Startup time and heap usage then scale with total `.seg` size.

### Read-only custom storage

An engine opened with `ReadOnly = true` only invokes `List`, `Exists`, `Version`, and `OpenRead`. Write methods may throw `NotSupportedException`:

```csharp
sealed class HttpStorage(HttpClient http, string baseUrl, string[] files) : IIndexStorage
{
    public string Location => baseUrl;
    public IEnumerable<string> List() => files;
    public bool Exists(string name) => files.Contains(name);
    public long Version(string name) => Exists(name) ? 1 : 0;
    public IStorageFile OpenRead(string name) => new HttpRangeFile(http, $"{baseUrl}/{name}");
    public IStorageOutput Create(string name) => throw new NotSupportedException();
    public IStorageLog OpenLog(string name) => throw new NotSupportedException();
    public void Delete(string name) => throw new NotSupportedException();
    public IDisposable LockForWriting() => throw new NotSupportedException();
}
```

See `dotnet/DocSearch.Tests/StorageTests.cs` for a complete range-only storage test implementation.

## `ICatalogStorage` contract

Used by `RapuCatalog.Open(storage, options?)` to manage named indexes and numbered generations:

| Member | Contract |
| --- | --- |
| `Location` | Display identifier for diagnostics. |
| `Names()` | Returns stored index names (invalid names per `RapuCatalog.ValidName` are ignored). |
| `Copies(name)` | Returns generation numbers stored for `name`. |
| `Copy(name, n)` | Returns the `IIndexStorage` for generation `n` (may be created lazily on write). |
| `Current(name)` / `SetCurrent(name, n)` | Reads active generation (`0` if none) or atomically updates it. |
| `Remove(name, n)` / `Remove(name)` | Best-effort deletion of a retired generation or entire index; leftover files are retried on next open. |
| `LockForWriting()` | Exclusive writer lock for the catalog. |

A read-only catalog only calls `Names`, `Copies`, `Copy`, and `Current`.

## Implementation checklist

- **Atomic `Commit()`:** Upload to a temp key and rename or use conditional puts; a torn `manifest.json` corrupts the index.
- **Open-file semantics:** Keep deleted files readable until existing `IStorageFile` handles are disposed (in-flight searches may still read merged-away segments).
- **Distinct `Version()` values:** Use modification timestamps, ETag hashes, or a counter so `search.json` reloads trigger reliably.
- **Thread-safe `Read()`:** Concurrent searches read the same `IStorageFile` simultaneously.
