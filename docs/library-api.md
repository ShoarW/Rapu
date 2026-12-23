# Library API

Public surface of `Rapu` (`dotnet/Rapu`, namespace `Rapu`). Targets .NET 11, AOT-compatible, zero external NuGet dependencies.

## `RapuEngine`

Thread-safe owner of one open index.

| Member | Notes |
| --- | --- |
| `RapuEngine.Open(string dir \| IIndexStorage storage, RapuEngine.Options? options)` | Opens or creates index and replays WAL. |
| `Read<T>(Func<SearchIndex, T>)` | Runs synchronously under the read lock. |
| `ReadAsync<T>(Func<SearchIndex, T>, CancellationToken)` | Waits for a `MaxConcurrentSearches` slot, then runs under the read lock. |
| `Add(IEnumerable<DocInput> docs)` | Inserts or replaces whole documents. |
| `Delete(string id)` | Marks document deleted; returns whether it existed. |
| `Commit()` | Flushes in-memory live segment to disk. |
| `Optimize()` | Merges segments within `MaxSegmentChunks` and `MemoryLimitMB`. |
| `Verify()` | Full CRC-32C check; returns `VerifyResult(Segments, WithoutChecksums, Problems)`. |
| `SetColumn(name, values, merge = false)` / `DropColumn(name)` | Replaces, merges (`double.NaN` deletes), or drops a numeric sidecar column. `RapuEngine.IsValidColumnName(name)` validates names. |
| `AddLayer(IRankLayer)` / `ClearLayers()` | Registers or clears custom rank layers. |
| `SetConfig(SearchConfig)` | Applies code config and stops polling `search.json`. |
| `CheckConfig(bool force)` | Polls/reloads `search.json`. |
| `Current`, `Storage`, `ConfigFromCode`, `ConfigPath`, `ConfigError` | Active snapshot (direct read only when no writer runs), storage provider, and config diagnostics. |
| `RapuEngine.DefaultSegmentChunks` | `1_000_000`. |
| `Dispose()` | Stops background tasks and closes file handles. |

### `RapuEngine.Options`

`ReadOnly` (`false`), `SyncWal` (`false`), `VerifyOnOpen` (`false`), `FreezeChunks` (`5_000`), `MaxSegmentChunks` (`1_000_000`), `MemoryLimitMB` (`min(RAM/4, 4096)`), `MergeFactor` (`8`), `MaxConcurrentSearches` (`clamp(cores/2, 2, 12)`), `ThreadsPerSearch` (`null`), `CompressionLevel` (`3`), `Config` (`null`), `Log` (`null`).

## `SearchIndex`

Immutable snapshot passed to `RapuEngine.Read` / `ReadAsync`.

| Member | Notes |
| --- | --- |
| `Search(string query, SearchOptions? options)` | Executes search and returns `SearchResult`. |
| `Get(string id)` | Returns `(DocEntry Doc, string? FacetsJson, List<StoredChunk> Chunks)?`. |
| `Contains(string id)` | Returns whether a live document with `id` exists. |
| `Stats()` | Returns `(Docs, Chunks, Deleted)`. |
| `Gen` | Monotonic generation counter for external cache keys. |
| `Config`, `Layers` | Active `SearchConfig` (with `Source` JSON) and registered `IRankLayer` list. |
| `SegmentStats()`, `LiveDocs`, `VectorDims`, `FieldStats()`, `ColumnStats()` | Diagnostic metadata (`IndexSegment`, `IndexField`, vector dimensionality, column counts). |
| `WarmFacets()` | Pre-builds global facet merge tables eagerly. |
| `IsNumberField(string field)` | Checks if a field or column holds numeric values. |
| `SearchIndex.MakeSnippets(hits, result, maxWords = 36)` / `MakeSnippet(...)` | Extracts `Snippet(Parts, LocJson)` from `.store`. |

## Query, facet, and ranking types

| Type | Key members |
| --- | --- |
| `SearchOptions` | `Limit`, `Prefix`, `Expansions`, `Fuzzy`, `Facets`, `Sort`, `Prefer`, `PreferWindow`, `Pins`, `Vector`, `HybridWeight`, `VectorProbes`, `DistinctField`, `DistinctMax`, `Cache`, `Cancel`, `Profile`, `Exhaustive`. |
| `SearchResult` | `Hits`, `Total`, `Corrections`, `Facets`, `Groups`, `Path`, `TookMs`, `FuzzyMs`, `Cached`. |
| `Hit` | `Id`, `Title`, `MetaJson`, `FacetsJson`, `FacetsJsonOf(fields)`, `GetFacets(fields?)`, `GetMeta()`, `Score`, `VectorScore`, `GroupTotal`, `Matched`, `Exact`, `Typos`, `Boost`, `Bonus`, `Rank`, `Pinned`, `PhraseOk`. |
| `FacetQuery` | `Filter(field)`, `Exclude(field)`, `Requests`, `Fields`, `Then`, `MaxFilterFields` (`8`), `FacetQuery.Parse(lookup)`. |
| `FacetFilter`, `FacetRequest` | `Values`, `HasRange`, `Min`, `Max`, `Negate`; `Field`, `Size`, `Interval`. |
| `FacetResult`, `FacetCount` | `Counts`, `Fields`; `Values`, `More`, `Docs`, `NumDocs`, `Min`, `Max`, `Interval`, `Buckets`, `Low`, `High`. |
| `SortSpec` | `SortSpec(string Field, bool Desc)`, `SortSpec.Parse(string)`. |
| `Preference` | `Preference(string Field, string? Value, double Weight)`, `Preference.IdField` (`"_id"`), `Preference.Parse(string)`. |
| `Pin`, `PinRule` | `Pin(string Id, int Position)`, `Pin.Parse(string)`; `PinRule(string Query, string Id, int Position)`. |
| `SearchConfig`, `Boost`, `BoostScale` | `TitleWeight`, `BodyWeight`, `Boosts`, `Synonyms`, `SynonymWeight`, `TitleMatchWeight`, `PhraseWeight`, `PhraseDistance`, `PhraseWindow`, `CategoryFields`, `CategoryWeight`, `CategorySeparator`, `Pins`, `Warnings`, `ToJson()`, `Parse(json)`. |
| `IRankLayer`, `RankRequest`, `RankContext` | `Name`, `Window(RankRequest)`, `Apply(RankContext)`; `Hits`, `Add`, `Number`, `Has`, `Request`. |
| `SearchProfile` | Per-step timings and GC pause metrics (`Steps`). |

## Documents, ingest, catalog, and storage

| Type | Key members |
| --- | --- |
| `DocInput` | `Id`, `Title`, `Aliases`, `Facets`/`Meta` (`JsonObject`), `FacetsJson`/`MetaJson`, `Chunks`, `Vector`, `AddChunk(text, loc?)`, `DocInput.Parse(JsonElement)`. |
| `DocEntry`, `StoredChunk` | Stored document metadata (`Id`, `Title`, meta) and `(Text, LocJson)`. |
| `Ingest`, `Ingest.Options` | `Create(dir \| storage, options?)`, `Add`, `AddJson`, `ParseDocs`, `SetColumn`, `Complete`, `Dispose`, `Docs`, `Chunks`, `Segments`, `IsCompleted`. |
| `RapuCatalog`, `RapuCatalog.Index`, `RapuCatalog.Options` | `Open(root \| storage, options?)`, `this[name]`, `Find`, `Names`, `Begin`, `Ingesting`, `Create`, `Drop`, `Commit`, `ValidName`. |
| `IIndexStorage`, `IStorageFile`, `IStorageOutput`, `IStorageLog` | Single-index storage contracts. |
| `ICatalogStorage` | Multi-index catalog storage contract. |
| `FolderStorage`, `MemoryStorage`, `FolderCatalogStorage`, `MemoryCatalogStorage` | Built-in disk and in-memory storage providers. |
