# Searching, facets & sorting

All reads execute against a consistent `SearchIndex` snapshot inside `engine.Read` (tools/jobs) or `engine.ReadAsync` (request handlers):

```csharp
var page = await engine.ReadAsync(ix =>
{
    var r = ix.Search("pasword reset", new SearchOptions { Limit = 10, Cancel = ct });
    var snippets = SearchIndex.MakeSnippets(r.Hits, r);
    return new
    {
        r.Total,
        r.Corrections, // {"pasword": "password"}
        Hits = r.Hits.Select((h, i) => new { h.Id, h.Title, Snippet = snippets[i].Parts }).ToList(),
    };
}, ct);
```

Copy all needed values out inside the delegate. Do not retain `Hit` objects, call write methods on `RapuEngine`, or `await` inside `Read`/`ReadAsync`—merged segments can be retired once the delegate returns.

## Query semantics

| Input | Behavior |
| --- | --- |
| `reset password` | Multi-term query. Documents matching all terms rank above partial matches; `Total` counts full-match documents. |
| `reset pass` | Final token is expanded as a prefix (`Prefix = true` by default). |
| `pasword` | Rare/missing tokens are checked for typo fixes (`Fuzzy = true` by default). |
| `"red wine"` | Quoted phrase: terms must appear adjacent and in order; matching hits rank first within the phrase window. An unclosed quote extends to end-of-query for search-as-you-type. |
| `jaguar -car` | Standalone `-word` (outside quotes, followed by a letter) excludes documents containing that word (and its singular/plural inflections when `Fuzzy = true`). Hyphenated words (`usb-c`, `t-shirt`) and negative numbers (`-10`) stay positive. |
| `""` with filters/counts | Browse mode: returns filtered documents (combine with `Sort`) and facet counts. |
| `""` without filters | Returns zero hits. |

Case, diacritics, and punctuation are ignored. There is no query syntax (`AND`, `OR`, `-term`, `field:value`); express structured constraints via `FacetQuery`.

## `SearchOptions` and results

| Option | Default | Description |
| --- | --- | --- |
| `Limit` | `10` | Number of top hits to rank and return. |
| `Prefix` | `true` | Expand the final query token as a prefix. Set `false` for non-interactive/submitted queries if exact words are required. |
| `Expansions` | `4` / `8` / `16` | Max prefix completions for 1-, 2-, and 3+-character prefixes respectively. |
| `Fuzzy` | `true` | Enable two-pass typo tolerance. Set `false` for SKUs, part numbers, or exact codes. |
| `Facets` | `null` | `FacetQuery` specifying filters, ranges, and count requests. |
| `Sort` | `null` | `SortSpec` for numeric ordering instead of relevance. |
| `Prefer` | `null` | Per-request `Preference` boosts/demotions. |
| `PreferWindow` | `50` | Candidate pool size re-ranked by preferences and rank layers (max `500`). |
| `Pins` | `null` | Per-request `Pin` placements. |
| `Vector` | `null` | Optional dense query embedding for vector or hybrid search (must match `SearchIndex.VectorDims`). |
| `HybridWeight` | `0.5` | Blend weight in `[0, 1]` when both query text and `Vector` are supplied (`0` = lexical only, `1` = pure vector, `0..1` = hybrid RRF). |
| `VectorProbes` | `0` | IVF clusters to probe per large vector segment (`0` = auto; ignored for flat segments or when `Exhaustive = true`). |
| `DistinctField` | `null` | Keyword facet field to collapse hits on (e.g. `"style_id"` or `"color_id"`). `null` disables collapsing. |
| `DistinctMax` | `1` | Maximum hits kept per group when `DistinctField` is set. |
| `Cache` | `true` | Use internal prefix and result caches (automatically bypassed when `Prefer` or `Vector` is set). |
| `Cancel` | `default` | `CancellationToken` checked between search stages (`OperationCanceledException`). |
| `Profile` | `null` | `SearchProfile` instance populated with per-step timings and GC info. |
| `Exhaustive` | `false` | Disable pruning shortcuts (reference path used for verification). |

### `SearchResult` and `Hit`

- **`SearchResult`**: `Hits`, `Total` (full-match count after filters), `Corrections` (`Dictionary<string, string>` of typo fixes), `Facets`, `Groups` (expanded term groups), `Path` (`fast`, `fast-narrowed`, `full`, `pruned`, `vector`, `hybrid`, `sorted`, `browse`, or `empty`), `TookMs`, `FuzzyMs`, `Cached`.
- **`Hit`**: `Id`, `Title`, `MetaJson`, `FacetsJson`, `FacetsJsonOf(fields)`, `GetFacets(fields?)`, `GetMeta()`, `Score` (BM25F of best chunk, or cosine in pure vector mode), `VectorScore` (cosine similarity when vector search ran, else `0`), `GroupTotal` (matching documents in this hit's distinct group, or `0` when distinct is off), `Matched` (matched query terms), `Exact` (exact-matched terms), `Typos` (typo-only terms), `Boost` (static config boost), `Bonus` (post-ranking bonuses), `Rank`, `Pinned`, `PhraseOk`.

### Snippets and document reads

`SearchIndex.MakeSnippets(hits, result, maxWords = 36)` (or `MakeSnippet` for one hit) reads and decompresses each hit's best chunk from `.store`, returning `Snippet(Parts, LocJson)` where `Parts` is `(string Text, bool Match)`:

```csharp
var snippets = SearchIndex.MakeSnippets(r.Hits, r);
string html = string.Concat(snippets[0].Parts.Select(p =>
    p.Match ? $"<mark>{WebUtility.HtmlEncode(p.Text)}</mark>" : WebUtility.HtmlEncode(p.Text)));
```

Generate snippets only for the slice of hits actually displayed (skip for card grids without text excerpts).

For full document retrieval and index inspection inside `Read`:
- `ix.Get(id)` returns `(DocEntry Doc, string? FacetsJson, List<StoredChunk> Chunks)` or `null`.
- `ix.Contains(id)` checks whether a live document with `id` exists.
- `ix.Stats()` returns `(Docs, Chunks, Deleted)`.

## Prefixes and typo tolerance

### Prefix expansion

Only the last token is treated as a prefix (`tim hor` expands `hor`, not `tim`). Completions are selected by global document frequency across all segments and both fields (ties broken alphabetically), so segment layout does not change results. Prefix completions score at `0.7×` exact term weight.

### Two-pass typo tolerance

1. **Pass 1** searches query terms as typed.
2. **Pass 2** runs only when Pass 1 yields fewer than `Limit` full-match documents. It expands rare query tokens (those in fewer than 50 chunks) using Damerau-Levenshtein edits (insert, delete, substitute, adjacent transposition):
   - Length `< 4`: exact match only.
   - Length `4–8`: max 1 edit.
   - Length `≥ 9`: max 2 edits.
   - The first character is never edited.
   - Candidates must have at least 2× the document frequency of the typed term (so valid rarer words like `form` are not rewritten to `from`).
   - Prefix and typo matching combine on the final token (`eisnt` → `einstein`).

Exact matches always outrank typo matches (`Hit.Exact` precedes score in the sort tuple). Typo matches score at `0.6×` (1 edit) or `0.4×` (2 edits) using the candidate's IDF.

`SearchResult.Corrections` records a mapping whenever a typed word is absent from the index or ≥ 20× rarer than its replacement, suitable for rendering a "Showing results for …" banner.

## Facets and filters

Any field present in documents' `facets` object can be filtered and aggregated with no schema declaration.

```csharp
var q = new FacetQuery();
q.Filter("brand").Values.AddRange(["Acme", "Zest"]); // Acme OR Zest

var price = q.Filter("price");
price.HasRange = true;
price.Max = 40;                                      // AND price <= 40

q.Requests.Add(new FacetRequest { Field = "brand", Size = 20 });
q.Requests.Add(new FacetRequest { Field = "color" });
q.Requests.Add(new FacetRequest { Field = "price" });
```

### Filter semantics

- Values within a single field are **OR-ed**; distinct fields are **AND-ed**.
- At most **8 fields** can be filtered per query (`FacetQuery.MaxFilterFields`; adding a 9th throws `ArgumentException`). Values per field are unbounded.
- Keyword matching is exact and case-sensitive after trimming. Booleans match `"true"` / `"false"`.
- Numeric ranges set `HasRange = true` with inclusive `Min`, `Max`, or both (omitting either end leaves it open). Ranges work on numeric facets and [columns](indexing.md#columns). Combining `Values` and `HasRange` on the same field ORs them.
- **Exclusions (`NOT`):** Use `q.Exclude("type").Values.Add("Disambiguation")` (or set `FacetFilter.Negate = true`) to exclude matching documents from hits and facet counts. A field can hold both a positive `Filter(field)` and a negated `Exclude(field)` at the same time.

### Exact counts and histograms

Each `FacetRequest` computes exact counts (no sampling) over all full-match documents, up to `Size` values (default `10`, max `1_000`). A filtered field's own counts ignore its own filter while still respecting all other filters, supporting multi-select filter sidebars in a single query.

`FacetCount` fields:

| Member | Description |
| --- | --- |
| `Values` | `(Value, Count)` sorted by descending count then alphabetically. Actively filtered values are always included even with low/zero counts. |
| `More` | Count of distinct values beyond `Values`, or `-1` when top values were found without enumerating the tail. |
| `Docs` | Matching documents holding a keyword value in this field. |
| `NumDocs`, `Min`, `Max` | Matching documents holding a number, plus observed min/max. |
| `Interval`, `Buckets` | Histogram of ascending `(From, Count)` buckets of width `Interval` (auto-selected unless `FacetRequest.Interval` is set). |
| `Low`, `High` | 1st–99th percentile bounds (snapped to bucket starts) so charts can ignore extreme outliers. |

### Dynamic and conditional facets

- `FacetQuery.Fields = true` populates `r.Facets.Fields` with `(Field, DocCount)` for every field present on matching documents, ordered by frequency.
- `FacetQuery.Then` conditionally counts extra fields in the same pass when a specified value is the top value of a trigger field and covers at least 50% of documents having that field (include the trigger field in `Requests`):

```csharp
q.Then.Add(("type", "Product", [
    new FacetRequest { Field = "brand", Size = 20 },
    new FacetRequest { Field = "price" },
]));
```

### Hierarchies

Model category trees by storing each level as its own keyword field containing the full path:

```json
"facets": {
  "department": "Pet Supplies",
  "aisle": "Pet Supplies › Dogs",
  "shelf": "Pet Supplies › Dogs › Food"
}
```

Full paths prevent collisions between identically named child categories under different parents. To drill down, filter on the selected level (e.g. `aisle`) and request counts for the next level (`shelf`). The same fields drive [category matching](ranking.md#categorymatch).

### Parsing from query strings

For internal/admin tools, `FacetQuery.Parse(Func<string, IEnumerable<string>>)` parses a compact URL parameter syntax (returns `null` if no facet parameters exist; throws `ArgumentException` on invalid syntax):

| Parameter | Syntax |
| --- | --- |
| `filter` | `field:value` (repeatable; value is everything after first `:`) |
| `range` | `field:min..max` (either end optional: `price:..15`, `rating:4..`) |
| `exclude` | `field:value` (repeatable; excludes matching documents) |
| `excludeRange` | `field:min..max` (excludes documents within the numeric range) |
| `facets` | `f1,f2:50` (optional `:size` per field) |
| `facetSize` | Default `Size` |
| `interval` | `field:width` |
| `fields` | `1` to enable `FacetQuery.Fields` |
| `then` | `field:value=>f1,f2:20` |

## Sorting and paging

### Numeric sorting

Pass `SortSpec(string Field, bool Desc)` to sort all full-match documents by a numeric facet or [column](indexing.md#columns):

```csharp
var r = ix.Search("kettle", new SearchOptions { Sort = new SortSpec("price", Desc: false), Limit = 24 });
```

- Sorted searches return only full-match documents (no partial-term fallback).
- Multi-valued numeric fields sort by max value (`Desc: true`) or min value (`Desc: false`).
- Ties break by the configured static `boost`, then index order.
- Documents lacking a numeric value sort last in both directions. Verify field type with `ix.IsNumberField(field)` or map a fixed allowlist of sort names in your endpoint.
- Sorted searches bypass relevance-only steps (`Prefer`, `Pins`, `IRankLayer`, `titleMatch`, and `phrase`), while filters, ranges, and facet counts still apply.
- `SortSpec.Parse("price:desc")` parses `field[:asc|desc]` and returns `null` for `""` or `"relevance"`.

### Paging

Rapu uses offset paging over `Limit`: for 1-based `page` of size `pageSize`, request `Limit = page * pageSize` and skip `(page - 1) * pageSize` hits.

- **Cap page depth** in your endpoint (e.g., top 100–200 results). Pruning skips fewer postings blocks as `Limit` grows.
- `Total` always reflects the full match count regardless of `Limit`.
- Concurrent writes between page requests can shift offsets. For stable exports or deep iteration, paginate by range filter over a monotonic numeric field instead of offset.

## Vector and hybrid search

Vector retrieval is opt-in and model-agnostic: Rapu does not ship an ML runtime. Attach `float[]` embeddings to documents (`DocInput.Vector` or JSONL `"vector"`), and pass a query embedding on `SearchOptions.Vector` when you want semantic or hybrid retrieval:

```csharp
// Hybrid search (lexical + semantic via cosine-weighted RRF)
var r = ix.Search("cheeseboard accompaniments", new SearchOptions
{
    Vector = queryEmbedding,
    HybridWeight = 0.5, // 0 = lexical only, 1 = pure vector
    Facets = facets,
    Limit = 20,
});

// Pure vector search (empty query or HybridWeight = 1)
var knn = ix.Search("", new SearchOptions { Vector = queryEmbedding, Limit = 10 });
```

Behavior:
- **Disabled by default:** Leaving `SearchOptions.Vector` as `null` runs pure lexical search with zero vector overhead. Passing a vector against an index with no matching vectors (`ix.VectorDims != queryEmbedding.Length`) falls back to lexical cleanly.
- **Exact pre-filtering:** Deletions, keyword filters, and numeric ranges (`FacetQuery`) exclude documents before vector scoring, so filtered kNN and hybrid queries always return exact top-*k* matches.
- **Hybrid RRF fusion:** Runs vector search alongside the full lexical pipeline (`categoryMatch`, `titleMatch`, `phrase`), fuses both ranked lists with cosine-weighted Reciprocal Rank Fusion (`k = 60`), populates `Hit.VectorScore`, and then runs `Prefer`, host `IRankLayer`s, and `Pins`. When lexical matches 0 documents on a conceptual query, facet counts are computed from the vector hits.
- **Sorted searches:** When `SearchOptions.Sort` is set, vector scoring is skipped and results follow the requested numeric order.
- **Storage & lifecycle:** Frozen segments store L2-normalized vectors as memory-mapped `int8` (~1 byte/dimension/doc, scanned with AVX2 SIMD). Segments with fewer than 8,192 vectors use flat scan (`RPV1`); larger segments automatically build an mmap'd **IVF-Flat int8** index (`RPV2`, configurable via `SearchOptions.VectorProbes`, with automatic extra-cluster probing when selective facet filters are active). Live segments score `float32` vectors in memory, and `Commit` / `Optimize` preserve vectors automatically.

For offline embedding and local demo testing against an OpenAI-compatible server (such as `llama-server --embeddings`), see [`DocSearch embed`](cli.md#corpus-utilities) and [`--embedder`](demo.md#search-get-or-form-encoded-post-apisearch).

## Collapsing variants (`DistinctField`)

When indexing one document per SKU or colour-way, set `SearchOptions.DistinctField` to a keyword facet (e.g. `"style_id"` or `"color_id"`) to collapse duplicate variants at query time:

```csharp
// "red polo": Red SKUs outscore other colours, so Red wins for each style and duplicate sizes collapse to 1 card
var r = ix.Search("red polo", new SearchOptions
{
    DistinctField = "style_id",
    DistinctMax = 1,
    Facets = facets,
    Limit = 20,
});
```

- **Mode switching at query time:** Pass `DistinctField = "style_id"` for one card per product, `"color_id"` for one card per colour-way (deduplicating sizes), `DistinctMax = 2` for up to 2 variants per group, or `null` to show every matching SKU.
- **Exact group counts:** `SearchResult.Total` counts distinct matching groups, `Hit.GroupTotal` reports how many matching documents belonged to that hit's group (for `"+4 more variants"` badges), and `FacetCount` values/histograms deduplicate by group while preserving multi-select self-filter counts.
- **Works across modes:** Supported for lexical search, numeric `Sort` (e.g. `price:asc` picks the cheapest variant per group), `Browse`, vector/hybrid search, `Prefer`, and `Pins`. Documents without the distinct field are kept as singletons (`GroupTotal = 1`).
