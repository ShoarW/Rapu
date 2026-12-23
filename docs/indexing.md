# Indexing, writes & columns

Choose the write path that matches your workload:

| Workload | API / Tool |
| --- | --- |
| Build a new index from application data | `Ingest.Create` |
| Build a large index from JSONL files under resource budgets | `DocSearch build` |
| Incremental updates on a live index | `RapuEngine.Add`, `RapuEngine.Delete` |
| Zero-downtime full rebuilds or multiple named indexes | `RapuCatalog` (`RapuCatalog.Begin` / `Complete`) |
| Frequent updates to numeric fields (stock, price, popularity) | `RapuEngine.SetColumn` / `DropColumn` |

For initial loads of millions of documents, `Ingest` or `DocSearch build` is roughly twice as fast as `RapuEngine.Add` and writes clean reordered segments directly without WAL or intermediate merge overhead.

## Bulk ingest (`Ingest`)

`Ingest` is a write-only builder with no search structures, cache, or WAL. It buffers documents up to a segment boundary and writes segments in the background while you continue adding.

```csharp
using Rapu;

using (var ingest = Ingest.Create("data/products", new Ingest.Options { Config = settings }))
{
    foreach (var batch in source.Batches(1000))
        ingest.Add(batch.Select(ToDoc));
    ingest.SetColumn("stock", stockByDocId);
    ingest.Complete();
}
using var engine = RapuEngine.Open("data/products");
```

`Ingest` is atomic: `manifest.json` is written last inside `Complete()`. If the process exits or `Dispose()` runs before `Complete()`, all files written by the ingest are cleaned up and the target folder contains no index.

### `Ingest` members

| Member | Description |
| --- | --- |
| `Ingest.Create(dir \| storage, options?)` | Starts a new index. Throws `IOException` if an index already exists or another writer holds the lock. |
| `Add(doc)`, `Add(docs)` | Adds documents (thread-safe). Duplicate IDs replace earlier ones. |
| `AddJson(text)` | Parses and adds a JSON array or JSONL string; returns count. Throws `FormatException` and adds nothing on invalid input. |
| `Ingest.ParseDocs(text)` | Parses a JSON array or JSONL string into `List<DocInput>`. |
| `SetColumn(name, values)` | Attaches a numeric column to the new index. |
| `Complete()` | Flushes the final segment and writes `manifest.json`. Call once. |
| `Dispose()` | Deletes partial files if `Complete()` was not called. |
| `Docs`, `Chunks`, `Segments`, `IsCompleted` | Current progress and completion state. |

### `Ingest.Options`

| Option | Default | Description |
| --- | --- | --- |
| `SegmentChunks` | `1_000_000` | Maximum chunks per segment (may flush earlier to stay under `MemoryLimitMB`). |
| `MemoryLimitMB` | `min(RAM / 4, 4096)` | Approximate working-memory budget. Flushes a segment when buffered data approaches ~1/6 of the limit. Allocate ~1.5× this limit to the process for GC headroom. |
| `Reorder` | `true` | Applies recursive graph bisection reordering per segment for smaller files and faster pruning at higher build cost. |
| `Config` | `null` | `SearchConfig` written as `search.json` in the new index. |
| `CompressionLevel` | `3` | Zstandard compression level (`1`–`22`) for `.store` text. |
| `Log` | `null` | `Action<string>` callback receiving segment/build log lines. |

## CLI bulk builds (`DocSearch build`)

`DocSearch build` streams JSONL files (or a directory of `.jsonl` files in natural sort order) into a new index folder under configurable CPU, memory, and I/O limits.

```sh
DocSearch build data/docs.jsonl data/index
DocSearch build data/parts/ data/index --segment-chunks 250000 --threads 12 --memory-gb 16
```

The build runs in a child process at below-normal CPU priority:
1. Scans inputs in parallel to deduplicate IDs (last occurrence wins).
2. Parses whole-line chunks in parallel (applying `--sample` if set) and preserves input order for deterministic segment output.
3. Buffers up to `--segment-chunks`, reorders documents (unless `--no-reorder`), and writes segments while filling the next buffer.
4. Writes `manifest.json` last.

| Flag | Default | Description |
| --- | --- | --- |
| `--segment-chunks N` | `1000000` | Maximum chunks per segment. A 1M-chunk segment uses up to ~10 GB during build regardless of total corpus size. |
| `--no-reorder` | off | Skip document reordering for faster builds (larger files, slower queries). |
| `--limit N` | all | Stop after `N` documents. |
| `--sample a/b` | all | Deterministic hash-based subset (`1/7` is a strict subset of `3/7`). |
| `--writers N` | `1` | Concurrent segment writers (`N + 1` segments buffered in memory). |
| `--threads N` | 90% of cores | CPU core budget (process affinity pinned). |
| `--memory-gb N` | 90% of RAM | Hard heap cap; fails with OOM instead of paging. |
| `--io-mbps N` | unpaced | Throttle read/write throughput (low I/O priority is always set). |

Monitor a running build by redirecting stdout and running `DocSearch watch`:

```sh
DocSearch build data/enwiki_parts data/index_en > build.log
DocSearch watch build.log --port 8780
```

### Wikipedia dump helpers

For test corpora at scale, `DocSearch normalize` converts MediaWiki `.xml.bz2` dumps into JSONL (requires `bunzip2` on `PATH` or `--bunzip2 <path>`). It generates `<dbname>:<pageId>` IDs, chunks sections (~160 words) with headings in `loc`, and extracts `type`, `born`, `died`, `category`, and infobox facets.

```sh
DocSearch normalize data/raw/simplewiki-latest-pages-articles.xml.bz2 data/simplewiki.jsonl
DocSearch links data/raw/enwiki data/enwiki_links.jsonl
DocSearch patch data/enwiki_parts data/enwiki_links.jsonl data/enwiki_parts_v2
```

`links` extracts article `inlinks` and redirect `aliases`; `patch` merges arbitrary `{"id", "aliases"?, "facets"?}` JSONL updates into document files by ID. For multi-part downloads, `dotnet/normalize_parts.sh <dumpDir> <outDir> <N>` normalizes completed parts incrementally.

## Live writes (`RapuEngine`)

`RapuEngine.Add` and `RapuEngine.Delete` are thread-safe, serialize behind an internal write lock, and do not block concurrent searches.

```csharp
engine.Add(docs);                  // inserts or replaces whole documents; searchable on return
bool existed = engine.Delete("doc-123");
engine.Commit();                   // flush in-memory live segment to disk
```

There are no partial document updates—re-sending an existing `id` replaces the entire document. Batch calls to `Add` rather than writing one document at a time.

### Write lifecycle

1. **WAL:** Every `Add` and `Delete` is appended to `wal-<gen>.jsonl` and flushed to the OS before the call returns. Set `SyncWal = true` to also `fsync` against power loss.
2. **Live segment:** Documents enter an in-memory live segment immediately visible to searches.
3. **Freeze:** When the live segment reaches `FreezeChunks` (default `5_000`) or `Commit()` is called, it is written out as an immutable `.seg`/`.store` pair.
4. **Merge:** When `MergeFactor` (default `8`) similarly sized segments accumulate, a background thread merges and reorders them up to `MaxSegmentChunks` (`1_000_000`) and `MemoryLimitMB`.
5. **Manifest swap:** `manifest.json` is atomically replaced, then superseded WAL and segment files are removed. Deletions and replacements in existing segments are tracked in `.del` files until the next merge reclaims their space.

`engine.Optimize()` (or `DocSearch optimize <dir>`) forces segment merges within `MaxSegmentChunks` and `MemoryLimitMB` to reclaim space after heavy deletions. Because smaller segments often yield higher concurrent throughput, do not run `Optimize()` routinely for query speed.

### Write options (`RapuEngine.Options`)

```csharp
using var engine = RapuEngine.Open("data/index", new RapuEngine.Options
{
    FreezeChunks = 5_000,
    MergeFactor = 8,
    MaxSegmentChunks = 1_000_000,
    MemoryLimitMB = 4_096,
    SyncWal = false,
    ReadOnly = false,
    Log = Console.WriteLine,
});
```

Only one writer may open an index (`write.lock`). Additional processes can open the same folder with `ReadOnly = true`; read-only engines see the snapshot present at open time, perform no merges, and throw `InvalidOperationException` on write calls.

## Catalogs and zero-downtime rebuilds

`RapuCatalog` manages multiple named indexes under one root and supports atomic generation swaps while serving live traffic.

```csharp
using Rapu;

using var catalog = RapuCatalog.Open("data/indexes");

using (var ingest = catalog.Begin("products"))
{
    ingest.Add(docs);
    ingest.Complete(); // opens new generation, warms it with one search, swaps pointer
}

var hits = await catalog["products"].Engine.ReadAsync(ix =>
    ix.Search("red shoes").Hits.Select(h => h.Id).ToList());

catalog.Create("notes");
catalog["notes"].Engine.Add(noteDocs);
catalog.Drop("notes");
```

### Rebuild mechanics

- `Begin(name)` opens an `Ingest` writing to the next numbered generation folder (`<root>/<name>/g<n>`) beside the active generation. Calling `Begin` again while an ingest is open throws `InvalidOperationException`.
- `Complete()` finishes writing, opens the new `RapuEngine`, runs a single warm-up search, updates the `current` pointer atomically, and schedules the previous generation to close and delete after `RapuCatalog.Options.RetireAfter` (default `30s`).
- `search.json` and columns carry over to the new generation automatically unless overridden via `Ingest.Options.Config` or `keepColumns: false`.
- Live writes made to the old generation during the rebuild do **not** automatically carry over.
- Disposing the ingest without calling `Complete()` deletes its partial files and leaves the active generation untouched.

> [!IMPORTANT]
> Resolve `catalog[name]` per request (a single dictionary lookup). Caching `RapuCatalog.Index` or `RapuEngine` across requests holds a stale reference that breaks once the old generation retires.

### Multi-part rebuilds

An ingest opened with `catalog.Begin(name)` can stay open across multiple jobs or HTTP requests; look it up with `catalog.Ingesting(name)` and call `Add` concurrently from any thread:

```csharp
public sealed class ExportHandler(RapuCatalog catalog)
{
    public void Started(string name) => catalog.Begin(name);
    public void Page(string name, IReadOnlyList<Product> items) =>
        catalog.Ingesting(name)!.Add(items.Select(ToDocument));
    public void Finished(string name) => catalog.Ingesting(name)?.Complete();
    public void Failed(string name) => catalog.Ingesting(name)?.Dispose();
}
```

### On-disk layout

```text
data/indexes/
  products/
    current          # contains e.g. "g2"
    g2/              # standard index folder (manifest.json, segments, search.json, *.col)
  notes/
    current
    g1/
```

Each generation folder is a standalone index usable directly with `DocSearch verify`, `bench`, etc. Ensure disk space for two generations during rebuilds.

### `RapuCatalog` members and options

| Member | Description |
| --- | --- |
| `RapuCatalog.Open(root \| storage, options?)` | Opens all valid named indexes under `root`. |
| `catalog[name]` / `Find(name)` | Returns the active `RapuCatalog.Index` (`Name`, `RapuEngine`, `Generation`, `Storage`, `Directory`), throwing `KeyNotFoundException` or returning `null` if missing. |
| `Names` | Ordered list of searchable index names. |
| `Begin(name, options?, keepColumns = true)` | Starts a new or replacement `Ingest`. |
| `Ingesting(name)` | Returns the active `Ingest` for `name`, or `null`. |
| `Create(name, config?)` | Creates a new empty index ready for `RapuEngine.Add`. |
| `Drop(name)` | Deletes an index and cancels any open ingest; returns whether it existed. |
| `Commit()` | Commits all open indexes' live segments (call on shutdown). |
| `RapuCatalog.ValidName(name)` | Validates name format: `[A-Za-z0-9_-]`, max 64 chars. |

`RapuCatalog.Options`: `RetireAfter` (`30s`), `RapuEngine` (`Func<string, RapuEngine.Options>` per index), `ReadOnly` (`false`), `Log` (`Action<string>`).

## Columns

A column is a sidecar `<name>.col` file storing one `double` per document ID (16 bytes/ID on disk, 8 bytes/doc in memory per loaded segment). Updating a column replaces the sidecar atomically without re-indexing documents and invalidates internal search caches.

```csharp
// Replace entire column
engine.SetColumn("popularity", values); // IEnumerable<KeyValuePair<string, double>>

// Partial merge (double.NaN removes an ID)
engine.SetColumn("stock", changes, merge: true);

engine.DropColumn("stock");
```

### Capabilities and rules

- **Precedence:** A column overrides any numeric document facet of the same name for `boost`, `SortSpec`, numeric range filters, numeric `Preference` weights, and `RankContext.Number`.
- **Facets/histograms:** Columns are not aggregated by `FacetRequest`. Store the value in document facets as well if you need histograms or min/max facet metadata.
- **Persistence:** Column values bind by document ID and survive merges, restarts, and `RapuCatalog` rebuilds (`keepColumns: true`). Values set for unknown IDs take effect automatically when those documents are later indexed.
- **Naming:** `[A-Za-z0-9_.-]`, max 64 characters (validated by `RapuEngine.IsValidColumnName`).
- **Regional / variant columns:** Maintain separate columns per region (e.g., `stock-north`, `price-north`) and select the column name per query without duplicating the index:

```csharp
var inStock = facets.Filter($"stock-{region}");
inStock.HasRange = true;
inStock.Min = 1;
var options = new SearchOptions
{
    Facets = facets,
    Sort = new SortSpec($"price-{region}", Desc: false),
};
```
