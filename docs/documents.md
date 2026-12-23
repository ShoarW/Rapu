# Documents & tokenization

Rapu is schemaless: fields exist because documents contain them, and different documents in the same index can carry different fields. The same document shape is accepted by `DocInput`, `Ingest.AddJson`, `Ingest.ParseDocs`, and `DocSearch build`.

## Document schema

```json
{
  "id": "kb-17",
  "title": "Reset your password",
  "meta": { "url": "https://help.example.com/reset-password", "image": "https://help.example.com/img/reset.png" },
  "aliases": ["Forgot password", "Password reset"],
  "facets": { "type": "Article", "views": 18250, "products": ["Web", "Mobile"], "featured": true },
  "chunks": [
    { "text": "Open the sign-in page and choose Forgot password. We email you a link.", "loc": { "section": "On the web" } },
    { "text": "In the app, tap your avatar, then Security, then Reset password.", "loc": { "section": "In the app" } }
  ]
}
```

| Field | Type | Behavior |
| --- | --- | --- |
| `id` | `string` (required) | Unique document key. Indexing an existing `id` replaces the entire document. If duplicate `id`s appear in a bulk input file, the last occurrence wins. |
| `chunks` | `array` (required) | Searchable passages (`text` and optional `loc`). |
| `chunks[].text` | `string` | Tokenized, indexed, and stored in `.store` for snippets and `Get()`. |
| `chunks[].loc` | any JSON | Arbitrary location metadata (section, anchor, page number) returned verbatim on snippets and `Get()`. |
| `title` | `string` | Indexed alongside every chunk at 2.5× body weight by default. Also used for exact title matching. |
| `aliases` | `string[]` | Alternate names (abbreviations, redirects, SKUs, former names) used for exact title matching. Stored in the internal `_name` facet and never returned on hits. Up to 2,000 names of 200 characters each per document. |
| `facets` | `object` | Typed fields for filtering, counting, histograms, sorting, boosts, preferences, and `categoryMatch`. |
| `meta` | any JSON | Stored and returned verbatim in `Hit.MetaJson`. Not indexed or filterable. Keep small to minimize hit payload size. |
| `vector` | `number[]` | Optional dense embedding vector for [vector and hybrid search](search.md#vector-and-hybrid-search). Must share the same dimensionality across documents in a segment. |

## Chunking

Matching and BM25F scoring operate per chunk. Each document appears at most once in search results, ranked by its highest-scoring chunk, which also supplies the snippet. A document whose query terms are split across different chunks ranks below one where all terms appear in a single chunk.

- Target **50–300 words** per chunk (roughly one paragraph or logical section). Short items like product descriptions fit in a single chunk.
- Split on headings and store the heading or anchor in `chunks[].loc`.
- Do not repeat `title` inside `chunks[].text`; the title is already indexed with every chunk.
- **One document per item vs. per section:** For catalogs or records where `Total` should count items, use one document per item with multiple chunks. For long manuals or documentation sites where results should link directly to headings, create one document per section (`id = "{page}#{anchor}"`, `title = heading`, `meta.url = ...`).

## Facet value types

A facet value's JSON type determines how it is indexed:

| JSON type | Indexed as | Operations |
| --- | --- | --- |
| String (`"Article"`) | Keyword | Exact-match filters, value counts, preferences, `categoryMatch` |
| Number (`18250`, `34.99`) | Numeric (`double`) | Range filters, min/max/histograms, sorting, `boost` |
| Boolean (`true` / `false`) | Keyword `"true"` / `"false"` | Exact-match filters and counts |
| Array (`["Web", "Mobile"]`) | Multi-valued | Matches a filter if any element matches; counted once per value |

Notes:
- Numeric strings (e.g. `"1879"`) are indexed as keywords, not numbers. Emit JSON numbers for ranges, histograms, and sorts.
- A field may hold strings in some documents and numbers in others; keyword and numeric operations read their respective types independently.
- Strings are trimmed; empty strings, `null`, and nested objects are ignored.
- Field names prefixed with `_` are reserved (`_name` for titles/aliases, `_id` for document-ID preferences).
- Represent hierarchical categories as one field per level storing the full path (e.g., `"aisle": "Home & Kitchen › Small Appliances"`). See [Hierarchies](search.md#hierarchies).
- For numbers that change frequently (stock, live pricing, popularity), use [columns](indexing.md#columns) instead of re-indexing the document.
- If multiple entity types share one index, use a prefixed `id` (e.g. `sku:1042`, `kb:17`) and a `type` facet.

## Building documents in C#

```csharp
using System.Text.Json.Nodes;
using Rapu;

var doc = new DocInput
{
    Id = "kb-17",
    Title = "Reset your password",
    Aliases = ["Forgot password"],
    Meta = { ["url"] = "https://help.example.com/reset-password" },
    Facets =
    {
        ["type"] = "Article",
        ["views"] = 18250,
        ["products"] = new JsonArray("Web", "Mobile"),
    },
};
doc.AddChunk(
    "Open the sign-in page and choose Forgot password.",
    new JsonObject { ["section"] = "On the web" });

engine.Add([doc]);
```

- `Facets` and `Meta` are `JsonObject` instances. If you already have serialized JSON strings, assign `FacetsJson` / `MetaJson` instead (do not set both forms on the same `DocInput`).
- Set `doc.Vector` (`float[]`) when indexing embeddings for vector or hybrid search; Rapu L2-normalizes and quantizes vectors to `int8` when freezing a segment.
- `Ingest.ParseDocs(string json)` parses either a JSON array or newline-delimited JSON (JSONL) into `List<DocInput>`. Any malformed document or missing `id`/`chunks` throws `FormatException` and rejects the entire batch.
- `DocInput.Parse(JsonElement)` parses a single JSON element.

## Tokenization

- Tokens are contiguous runs of Unicode letters, digits, and combining marks; all other characters act as delimiters.
- Text undergoes Unicode NFKD normalization, diacritic stripping, and case folding (`Café`, `cafe`, and `CAFÉ` produce the same token).
- Tokens longer than **40 characters** are dropped.
- **No stemming:** `run` and `running` are distinct terms. Prefix matching covers the final query token; use [synonyms](ranking.md#synonyms) for morphological variants you want linked.
- **No stop-word removal:** All terms are indexed. High-frequency terms are accelerated via bitmaps at load time.
- **Space-delimited scripts only:** Without a word segmenter, unspaced scripts (Chinese, Japanese, Thai) form overlong runs and are not searchable.
