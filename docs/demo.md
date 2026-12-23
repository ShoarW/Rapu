# Demo server & web UI

> [!WARNING]
> `DocSearch serve` (`samples/Rapu.Http`) and `client/` are local development tools for inspecting indexes, testing `search.json`, and running HTTP benchmarks. Do not deploy them to production or couple production apps to their routes.

Start the demo:

```sh
DocSearch serve data/index --port 8766 --name "Catalogue"
```

Binds to `localhost` with no authentication. Serves the web UI at `/`, JSON endpoints under `/api/`, and these docs at `/docs`. With `--catalog`, endpoints are mounted under `/api/indexes/{name}/` instead of `/api/` and the web UI is disabled.

## HTTP API

Responses are UTF-8 JSON. Errors return `{"error": "<message>"}` with status `400` (bad input), `403` (`--read-only`), `404` (missing doc or index), or `409` (catalog name/ingest conflict).

### Search (`GET` or form-encoded `POST /api/search`)

`POST /api/search` (`application/x-www-form-urlencoded`) merges body parameters with query-string parameters for large payloads (e.g. preference lists exceeding URL length limits).

| Parameter | Default | Description |
| --- | --- | --- |
| `q` | `""` | Query string (`"..."` for phrases; empty with filters browses). |
| `limit`, `offset` | `10`, `0` | Result slice (`limit` `1–100`, `offset + limit ≤ 100`). |
| `prefix`, `fuzzy` | `1`, `1` | Set `0` to disable prefix expansion or typo tolerance. |
| `filter`, `range`, `exclude`, `excludeRange`, `facets`, `facetSize`, `interval`, `fields`, `then` | — | Passed to [`FacetQuery.Parse`](search.md#parsing-from-query-strings). |
| `sort` | — | `field:asc` or `field:desc` (`400` if not a numeric field). |
| `prefer` | — | Repeatable (max `1,000`): `field:value*w`, `_id:doc*w`, or `field*w`. |
| `preferWindow` | `50` | Candidate pool size (max `500`). |
| `pin` | — | Repeatable (max `20`): `id@position` (1-based). |
| `hybrid` | `0` (or `--embed-weight`) | Hybrid vector weight in `0..1` (`0` = lexical only, `1` = pure vector). Active only when started with `--embedder <url>` on a vector index. |
| `vectorProbes` | `0` (auto) | IVF clusters to probe per large vector segment (`0` = auto, `1–1024`). |
| `distinct`, `distinctMax` | none, `1` | Collapse hits by a keyword facet field (e.g. `distinct=style_id&distinctMax=1`; max `20`). |
| `snippets` | `1` | `0` omits snippets. |
| `hitFacets` | all | Comma-separated facet whitelist per hit (empty omits all). |
| `cache` | `1` | `0` bypasses the demo response cache. |
| `profile` | `0` | `1` attaches step timings and GC stats (uncached). |

Example:

```sh
curl "http://localhost:8766/api/search?q=paris&limit=2&facets=type"
```

```json
{
  "engine": "dotnet", "tookMs": 0.6803, "snippetMs": 0.0294, "cached": false,
  "total": 2, "path": "full", "fuzzyMs": 0, "corrections": {}, "offset": 0,
  "facets": {
    "type": { "values": [["Person", 1], ["Place", 1]], "more": 0, "docs": 2 }
  },
  "hits": [
    {
      "id": "doc-1", "title": "Paris",
      "meta": { "url": "https://example.org/paris" },
      "facets": { "type": "Place", "population": 2102650 },
      "score": 2.2149, "matched": 1,
      "snippet": [["The Eiffel Tower in ", false], ["Paris", true], [" was finished in 1889.", false]]
    }
  ]
}
```

Number facets include `"numbers": {"docs", "min", "max", "interval", "low", "high", "buckets": [[start, count], ...]}`. Hits scored by vector or hybrid search also include `"vectorScore"` (cosine similarity), and collapsed hits include `"groupTotal"`. When `profile=1`, `"profile"` returns `{"totalMs", "gcPauseMs", "gcs", "steps": [{"step", "ms", "at", "note"}]}`.

### Documents, columns, and diagnostics

| Endpoint | Maps to | Behavior |
| --- | --- | --- |
| `POST /api/docs` | `RapuEngine.Add` | Body is a JSON array or JSONL. Returns `{"added":"N","ms":"..."}` (`400` rejects batch on error). |
| `DELETE /api/docs/{id}` | `RapuEngine.Delete` | URL-encoded `id`. Returns `{"deleted":"true"\|"false"}`. |
| `GET /api/doc?id=...` | `SearchIndex.Get` | Returns `{id, title, meta, facets, chunks}` or `404`. |
| `POST /api/commit` | `RapuEngine.Commit` | Returns `{"segments":"N"}`. |
| `GET /api/columns` | `ColumnStats` | Returns `{"columns":{"<name>":count}}`. |
| `PUT /api/columns/{name}` | `SetColumn(..., merge: false)` | Replaces column from `{"<id>": number}` body. |
| `POST /api/columns/{name}` | `SetColumn(..., merge: true)` | Merges `{"<id>": number\|null}` (`null` removes ID). |
| `DELETE /api/columns/{name}` | `DropColumn` | Returns `{"dropped":"true"\|"false"}`. |
| `GET /api/fields` | `FieldStats` | Lists `{name, docs, numberDocs, values}` per facet field. |
| `GET /api/config` | `RapuEngine.Current.Config` | Returns `{from, file, error, warnings, settings}`. |
| `GET /api/stats` | `Stats` / GC / cache | Document/chunk/segment counts, `vectorDims` (and `embedder` when configured), cache metrics, GC/memory stats, manifest/WAL versions, and optional `display`. |

### Catalog routes (`serve <root> --catalog`)

All single-index routes above are exposed at `/api/indexes/{name}/...`, plus catalog management:

| Endpoint | Behavior |
| --- | --- |
| `GET /api/indexes` | Lists indexes with doc/chunk/segment counts, generation, and active ingest progress. |
| `PUT /api/indexes/{name}` | Creates an empty index (optional `search.json` body). `201` or `409`. |
| `DELETE /api/indexes/{name}` | Drops index and files (`404` if missing). |
| `POST /api/indexes/{name}/ingest` | Starts new or replacement ingest (optional `search.json` body; empty inherits existing). |
| `POST /api/indexes/{name}/ingest/docs` | Appends JSONL or JSON array of documents (`400` rejects batch, `404` if no open ingest). |
| `GET /api/indexes/{name}/ingest` | Returns received doc/chunk counts. |
| `POST /api/indexes/{name}/ingest/complete` | Completes ingest and swaps generation live. |
| `DELETE /api/indexes/{name}/ingest` | Abandons open ingest without touching active index. |

### Docs site routes

- `GET /docs`, `GET /docs/{slug}`: rendered HTML pages from `--docs` (default `docs/` relative to working directory).
- `GET /docs/{slug}.md`: raw Markdown source.
- `GET /docs/search?q=`: in-memory Rapu search over documentation sections (`{"ms", "hits": [{"url", "page", "heading", "snippet"}]}`).

## Web UI and `display.json`

`client/` is a buildless HTML/CSS/JS frontend supporting search-as-you-type (`AbortController` cancellation per keystroke), multi-select facet sidebars, numeric histograms and presets, drill-down hierarchies, list or card layouts, an inline document reader (`?doc=<id>`), and a clickable latency/profile drawer (`?profile=1`).

Place an optional `display.json` in the index folder to configure the demo UI (forwarded in `/api/stats` as `display`; never read by `Rapu`):

```json
{
  "layout": "cards",
  "noun": ["product", "products"],
  "facets": ["type", "brand", "color", "price", "rating"],
  "hierarchy": { "fields": ["type", "aisle", "shelf"], "separator": " › " },
  "labels": { "type": "Department" },
  "formats": { "price": "money", "rating": "stars", "color": "swatch" },
  "swatches": { "Silver": "linear-gradient(135deg, #f4f5f7, #b8bcc4)", "Clear": "transparent" },
  "presets": { "price": [[null, 9.99, "Under $10"], [10, 24.99, "$10 – $25"], [25, null, "$25 & above"]] },
  "card": { "image": "image", "brand": "brand", "price": "price", "rating": "rating", "reviews": "reviews" },
  "distinct": "style_id",
  "distinctLabel": "Collapse colourways",
  "distinctNoun": ["colour", "colours"],
  "popularity": "Most reviewed",
  "pageSize": 20,
  "examples": ["wireless earbuds", { "label": "coffee under $15", "q": "coffee", "range": "price:..15" }]
}
```

| Key | Default | Description |
| --- | --- | --- |
| `layout` | `"list"` | `"list"` (text hits + snippets) or `"cards"` (product grid). |
| `snippets` | `true` (list) / `false` (cards) | Whether to request snippets from `/api/search`. |
| `noun` | `["page", "pages"]` | Singular/plural hit label. |
| `facets` | `["type", "category"]` | Ordered sidebar facet list (`type` requests 15 values; others 20). |
| `hierarchy` | none | `{fields, separator}` rendered as one drill-down tree filter. |
| `typeFacets`, `hitFields` | Wikipedia defaults | Conditional facets (`then`) and hit tag fields per `type`. |
| `labels` | none | Display overrides (`{"type": "Department"}`). |
| `formats` | none | Per-field formatters: `"money"`, `"stars"`, `"swatch"`, `"year"`. |
| `swatches`, `currency` | CSS color name, `"$"` | Custom CSS backgrounds for swatches; currency symbol for `"money"`. |
| `presets` | none | Range preset buttons `[min, max, label]` (`null` = open bound). |
| `card` | none | Card slot mapping (`image` reads `meta[key]`; others read facets). |
| `distinct`, `distinctLabel`, `distinctNoun` | none, `"Collapse variants"`, `["variant", "variants"]` | Keyword facet to collapse on by default in the UI (adds a toolbar toggle and clickable `"+N …"` variant pill on cards). |
| `popularity`, `popularityTag` | `"Most linked"`, `"Linked from {n} pages"` | Sort menu label and hit tag for the boost field. |
| `pageSize`, `examples` | `10`, none | Hits per page; start-page example queries (`string` or `{label, q, range}`). |

All keys are also documented at the top of `client/js/fields.js`.
