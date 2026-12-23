# Rapu

Rapu is an embedded full-text and faceted search engine for .NET 11. It runs in-process with zero external dependencies, supports Native AOT, and stores indexes as immutable segment files on disk or in any custom `IIndexStorage`.

## Scope

- **Target runtime:** .NET 11 (Windows, Linux, macOS), Native AOT-compatible.
- **Deployment model:** Single-server, embedded in your host process. Multi-node sharding and replication are not supported.
- **Language support:** Space-delimited scripts (Unicode NFKD, case-folded, diacritics stripped). Languages requiring word segmentation (Chinese, Japanese, Thai) are not yet supported.
- **Retrieval model:** Lexical by default (BM25F, prefixes, Damerau-Levenshtein typos, singular/plural & compound matching, synonyms, phrases, exact facets, numeric sorting), with opt-in dense vector and hybrid RRF search (int8-quantized vectors stored in `.seg`; embeddings supplied by your own model or server).

## Quick start

Add the library (`dotnet add package Rapu` or reference `dotnet/Rapu/Rapu.csproj`):

```csharp
using Rapu;

using var engine = RapuEngine.Open("data/index");

engine.Add([
    new DocInput { Id = "kb-17", Title = "Reset your password", Facets = { ["type"] = "Article", ["views"] = 18250 } }
        .AddChunk("Open the sign-in page and select Forgot password to request a reset link."),
    new DocInput { Id = "kb-42", Title = "Configure two-factor authentication", Facets = { ["type"] = "Article", ["views"] = 9400 } }
        .AddChunk("Enable an authenticator app under Account Security to protect sign-in."),
]);

// Search inside ReadAsync; materialize what you need before the delegate returns.
var hits = await engine.ReadAsync(ix =>
{
    var r = ix.Search("pasword res", new SearchOptions { Limit = 10 });
    return r.Hits.Select(h => new { h.Id, h.Title, h.Score }).ToList();
});

// Filter and count facets
var facets = new FacetQuery();
facets.Filter("type").Values.Add("Article");
facets.Requests.Add(new FacetRequest { Field = "type" });

var (total, counts) = await engine.ReadAsync(ix =>
{
    var r = ix.Search("password", new SearchOptions { Facets = facets });
    return (r.Total, r.Facets!.Counts[0].Values.ToList());
});

engine.Commit(); // optional flush of in-memory writes to a segment before Dispose
```

## Core types

| Type | Role |
| --- | --- |
| `RapuEngine` | Owns one open index: WAL, background segment freezes/merges, live `search.json` reloads, and concurrency limits. Keep one singleton per index for the process lifetime. |
| `SearchIndex` | Consistent point-in-time snapshot passed to `engine.Read` / `engine.ReadAsync`. Exposes `Search`, `Get`, `Contains`, and `Stats`. |
| `Ingest` | Write-only bulk builder for creating a new index without WAL or search overhead. |
| `RapuCatalog` | Manages multiple named indexes under one root with atomic swap-in rebuilds while serving traffic. |
| `IIndexStorage` | Storage abstraction (`FolderStorage`, `MemoryStorage`, or a custom implementation). |

## Architecture at a glance

- **Documents and chunks:** A document consists of an `id`, optional `title`, `aliases`, `facets`, `meta`, and one or more text `chunks` (50–300 words each). Scoring runs per chunk; each document appears at most once in results using its best-scoring chunk.
- **Segments:** An index is a set of immutable `.seg` (postings, dictionary, facets) and `.store` (zstd-compressed chunk text) segment pairs, plus an in-memory live segment backed by a write-ahead log (`wal-*.jsonl`).
- **Concurrency:** Readers observe an immutable snapshot while writes and background merges proceed. One process holds the writer lock (`write.lock`); other processes can open the same folder with `ReadOnly = true`.
- **Generations:** `engine.Current.Gen` increments on any change that can alter search output (writes, merges, config reloads, column updates). Include it in external cache keys.
- **Exactness:** Pruning shortcuts skip postings blocks that cannot enter the top *k*, and are verified against exhaustive scans so results and facet counts match a full evaluation.

## Repository tools

For bulk builds from JSONL files, benchmarks, and interactive exploration, build the CLI:

```sh
cd dotnet/DocSearch && dotnet publish -c Release -o ../publish && cd ../..
dotnet/publish/DocSearch.exe build data/docs.jsonl data/index
dotnet/publish/DocSearch.exe serve data/index --port 8766
```

`DocSearch serve` runs a local demo server (`samples/Rapu.Http`) with a web UI at `http://localhost:8766` and these docs at `http://localhost:8766/docs`. Production applications should call the `Rapu` library directly from their own endpoints rather than deploying the demo server.
