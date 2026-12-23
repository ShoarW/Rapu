# Performance, durability & limits

## Benchmarks

Measured on a 16-core / 32-thread desktop (Native AOT build, engine time with caches disabled unless noted).

### Simple English Wikipedia (287k articles, 739k chunks)

| Metric | Result | Conditions |
| --- | --- | --- |
| 600 everyday queries | `0.058 ms` p50, `0.205 ms` mean, `2.02 ms` p99 | Typo tolerance off |
| 600 everyday queries (fuzzy on) | `0.231 ms` mean | Typo tolerance on |
| 400 hard queries (rare + common words) | `0.80 ms` mean, `2.23 ms` p95, `3.29 ms` p99, `4.4 ms` max | Typo tolerance off (`0.81 ms` mean on) |
| Cached repeat search | `1.0 µs` | Demo server response cache |
| Full demo UI search over HTTP (cache off) | `6,500 req/s` peak (`5,000 req/s` at `13 ms` p99) | 6 segments |
| Typing load, 64 clients (50% unique) | `39,100 req/s`, `13 ms` p99 (`10,700 req/s` cache off) | 85% response cache hit rate |
| Column sort / range vs. document facet | `0.42 ms` / `0.55 ms` vs. `0.42 ms` / `0.56 ms` | Identical speed |
| Column full replace (250k IDs) | `0.12 s` | Atomic sidecar swap |
| Full index build (tokenize, reorder, write) | `12.6 s` | `79 MB` `.seg` + `117 MB` `.store` |
| Full checksum verification (`Verify`) | `90 ms` | Warm OS page cache (`329 MB` total) |

### 1M Amazon products

- Build: `~31 s`, `1.2 GB` on disk.
- Uncached search with 9 store facets: `1.4–7 ms` (`21 ms` for `"the"` matching 830k docs).
- Segment sizing: 6 segments vs. 3 improved 32-client throughput by 14% and reduced hard-query p99 from `13.9 ms` to `9.3 ms`.

## Tuning

### Segment sizing and throughput

Each search allocates/borrows scratch buffers proportional to segment chunk count. Smaller segments keep scratch working sets inside CPU caches and improve both single-thread latency and multi-core throughput:

| `--segment-chunks` (Simple Wikipedia) | 1 thread (req/s, mean) | 32 threads (req/s) |
| --- | --- | --- |
| `1,000,000` (1 segment) | `783` (`1.28 ms`) | `3,524` |
| `131,072` (6 segments) | `1,090` (`0.92 ms`) | `7,079` |
| `65,536` (12 segments) | `743` | `5,869` |
| `32,768` (23 segments) | `950` | `5,035` |

*In-process `DocSearch tput` running the full demo UI query (facets + snippets), cache off.*

For busy servers, start with `128,000–800,000` chunks per segment (`--segment-chunks`, `Ingest.Options.SegmentChunks`, and `RapuEngine.Options.MaxSegmentChunks`) and measure. Segment splits do not change search results beyond exact score ties.

### Concurrency, GC, and payload size

- **Concurrency:** Use `engine.ReadAsync` with `RapuEngine.Options.MaxConcurrentSearches` (default `cores / 2`, clamped to `2–12`). Over-subscribing searches thrashes CPU caches and memory bandwidth; on full English Wikipedia, capping concurrency held ~90 req/s at 32 clients with flat memory vs. 7 req/s uncapped.
- **Threads per search:** Segments search in parallel once postings exceed `DOCSEARCH_PARALLEL_MIN` (`100,000`). Set `RapuEngine.Options.ThreadsPerSearch` when Rapu shares the host with other CPU-heavy workloads.
- **Server GC without DATAS:** Set `<ServerGarbageCollection>true</ServerGarbageCollection>` and `<GarbageCollectionAdaptationMode>0</GarbageCollectionAdaptationMode>`. On 1M products under 12 concurrent searches, disabling DATAS reduced max GC pause from `276 ms` to `7 ms` and p99.9 search latency from `435 ms` to `80 ms`.
- **Memory:** `.seg` files are memory-mapped (clean OS pages reclaimable under memory pressure), IDs are stored as 64-bit hashes (`IdMap`), and scratch buffers use a bounded pool. Inspect live heap breakdown with `DocSearch mem <dir>`.
- **Response work:** Only request facets displayed on screen, use `Hit.FacetsJsonOf(fields)`, and skip `MakeSnippets` when the UI does not render text excerpts.
- **A/B methodology:** Benchmark changes on the same machine and corpus in both orders (`A→B` and `B→A`) using `DocSearch timefile`, `tput`, `latency --vs`, and `stress`.

## Durability and integrity

### Crash safety

- Every `Add` and `Delete` appends to `wal-<gen>.jsonl` and flushes to the OS before returning. Reopened indexes replay the WAL automatically.
- Enable `RapuEngine.Options.SyncWal = true` to `fsync` each write batch against power loss (higher write latency).
- New segments and `manifest.json` are written to temporary files and atomically renamed into place, with `manifest.json` updated last. Orphaned temporary files, old WALs, and superseded segments are cleaned up on open.
- A truncated final WAL line from an interrupted write is discarded on replay; corruption mid-log raises an error rather than silently skipping writes.

### Checksums and verification

CRC-32C checksums cover each segment's `.seg` body, `.seg` footer, `.store` file, `.del` bitset (recorded in `manifest.json`), and `.col` column files.

- **On open:** Validates footers, `.del` files, `.col` files, and `.store` sizes so startup time stays independent of index size. Footer, `.del`, or `.store` size errors throw `InvalidDataException`; corrupt columns are skipped and logged.
- **Full check:** Call `engine.Verify()`, run `DocSearch verify <dir>` (exits `1` on errors), or enable `RapuEngine.Options.VerifyOnOpen = true` to read and validate every byte. Older segments written without checksums are counted in `VerifyResult.WithoutChecksums` until merged or rebuilt.

### Writer lock and backups

- `write.lock` enforces a single writer per index folder (released automatically by the OS on crash; ignored by `ReadOnly = true` opens).
- Immutable segment files never change once written. Back up by pausing writes + calling `Commit()` and copying the folder, copying from a filesystem/volume snapshot, or keeping your source data and re-running `Ingest` / `build`. Run `DocSearch verify` on restored copies.

## Hard limits

| Category | Limit | Notes |
| --- | --- | --- |
| Filtered fields per query | `8` | `FacetQuery.MaxFilterFields` (throws `ArgumentException` if exceeded). Values per field are unbounded. |
| Counted values per facet | `1–1,000` | `FacetRequest.Size`. |
| Re-rank window (`PreferWindow` / `IRankLayer`) | `500` | `SearchOptions.MaxLayerWindow`. |
| Word length | `40 chars` | Longer tokens are skipped during tokenization. |
| Titles + aliases per doc | `2,000` (max `200 chars` each) | Stored in `_name`. |
| `.seg` file size | `2 GB` | 32-bit offsets; segments auto-split before exceeding this limit. |
| `.store` file size | `4 GB` | Same; only a single document exceeding one segment fails. |
| Writers per index | `1` | Readers unlimited. |
| Index / column names | `64 chars` | Index: `[A-Za-z0-9_-]`. Column: `[A-Za-z0-9_.-]`. |
| Page depth, pins, preferences | Host-enforced | Bound these in your own endpoints. |

## Common errors and diagnosis

| Symptom / Exception | Cause & fix |
| --- | --- |
| `IOException: ... is already open for writing` | Another `RapuEngine`, `Ingest`, or `RapuCatalog` holds `write.lock` (the lock file contains the PID). Close the other writer or open with `ReadOnly = true`. |
| `IOException: ... already holds an index` | `Ingest.Create` and `DocSearch build` require an empty target directory. Build into a new directory or use `RapuCatalog.Begin`. |
| `InvalidDataException` on open | Checksum mismatch or truncated `.store`. Run `DocSearch verify <dir>`, then rebuild or restore from backup. |
| `FormatException: doc needs id and chunks` | Missing required `id` or `chunks` array, or multi-line JSON object outside a JSON array `[...]`. |
| `InvalidOperationException: read-only` | Write method called on a `ReadOnly = true` engine. |
| `ArgumentException` from `Search` | More than 8 filtered fields, or malformed `FacetQuery.Parse` parameter. |
| Slow `RapuEngine.Open` | Uncommitted WAL replay (call `Commit()` on shutdown), or custom `IIndexStorage` with `Map() == 0` reading `.seg` files into memory on open. |
| `search.json` edits ignored | Check `engine.ConfigFromCode`, `engine.ConfigError`, and `engine.Current.Config.Warnings`. |
| Sort has no effect | Field contains no numeric values or column. Check `ix.IsNumberField(field)` and ensure numbers are indexed as JSON numbers, not strings. |
| Document missing from search | Verify presence with `ix.Contains(id)` / `ix.Get(id)`. Check chunk boundaries (terms in one chunk count toward `Total`), case-sensitive filter values, and tokenization limits. |
| Stale results after index change | Include `engine.Current.Gen` in external cache keys; for `IRankLayer` reading external state, disable caching or re-add the layer on state change. |
| Typo not corrected | Fuzzy pass only runs when Pass 1 returns `< Limit` full matches, skips words `< 4` chars or in `≥ 50` chunks, and never changes the first letter. |
