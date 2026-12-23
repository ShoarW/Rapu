# Rapu

Rapu is a C# library that searches your own catalogue (documents, products, web pages, links, records) inside your
own .NET server. It indexes, syncs, rebuilds, boosts and searches the catalogue with no database or service to run, and
you can add and delete documents while the index is in full use. Performance is core to Rapu.

![The demo UI over one million products: a search for "laptop" with departments, brands, colours and product cards](docs/screens/store.png)

This repository holds the engine (`dotnet/Rapu`, .NET 11, AOT-compatible, no web framework), the `DocSearch`
command-line tool (one native executable that builds, checks and benchmarks indexes), and a demo server with a web UI
(`samples/Rapu.Http`, `client/`) for looking at an index and tuning it. The demo is a sample to read; your app calls the
library from its own endpoints.

Rapu is designed to run on a single server, either alongside the host or with the host. If you want a multi-shard or
multi-server solution, Rapu is not that, but it could be on the roadmap if people need it.

## Use it as a library

`dotnet add package Rapu`, or reference `dotnet/Rapu/Rapu.csproj`. It depends on nothing but .NET 11.

```csharp
using Rapu;

using var engine = RapuEngine.Open("data/index");          // creates the folder if it is new

// Typed: search under the read lock and take what you need from the hits inside it.
var titles = engine.Read(ix => ix.Search("eifel towre").Hits.Select(h => h.Title).ToList());

// In a server: the same, but first wait (without holding a thread) for a turn among the searches allowed to
// run at once, so a burst of requests queues instead of all searching together.
var ids = await engine.ReadAsync(ix => ix.Search(q).Hits.Select(h => h.Id).ToList(), requestAborted);

// Writes: searchable when the call returns, kept across a crash.
engine.Add(Ingest.ParseDocs(json));                      // one doc, an array, or one per line
engine.Delete("doc-123");
engine.Commit();                                         // on shutdown: write what is still in memory
```

The library has no web framework or JSON request API. Write your own search and browse endpoints over
`engine.ReadAsync`; [ASP.NET Core & hosting](docs/hosting.md) shows the controller and Minimal API patterns.

## Try the demo

This downloads Simple English Wikipedia (about 360 MB), builds the benchmark index and opens it in the demo UI. To search
your own catalogue from code, start at [Overview & quick start](docs/README.md#quick-start).

You need the .NET 11 SDK, its [native AOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)
and `bunzip2` (Git Bash on Windows includes it). Run these in Bash from the repository root; on Linux and macOS the
binary is `dotnet/publish/DocSearch`, without `.exe`.

```sh
cd dotnet/DocSearch && dotnet publish -c Release -o ../publish && cd ../..
mkdir -p data/raw
curl -L -o data/raw/simplewiki-latest-pages-articles.xml.bz2 https://dumps.wikimedia.org/simplewiki/latest/simplewiki-latest-pages-articles.xml.bz2
dotnet/publish/DocSearch.exe normalize data/raw/simplewiki-latest-pages-articles.xml.bz2 data/simplewiki_facets.jsonl  # ~51s
dotnet/publish/DocSearch.exe build data/simplewiki_facets.jsonl data/index_facets
dotnet/publish/DocSearch.exe serve data/index_facets --port 8766 --name "Simple English Wikipedia"  # http://localhost:8766
```

[Wikipedia dump helpers](docs/indexing.md#wikipedia-dump-helpers) lists the facets it extracts and how to add inlinks and
redirects. The demo also serves these docs at http://localhost:8766/docs, with a search box that runs on Rapu.
[Examples](examples/README.md) has converters that turn two Amazon product datasets into a store demo.

### Search with typo tolerance and facets

![Results for "albert einstien", corrected to einstein, with type and category filters and a birth-year histogram](docs/screens/search.png)

### Where the time went

![The profile panel beside the results, listing the time each search step took](docs/screens/profile.png)

### Read a result

![The reader showing the Eiffel Tower article with its matches highlighted, contents and an info panel](docs/screens/reader.png)

## Numbers (Simple Wikipedia: 287k articles, 739k chunks; native AOT)

One desktop with 16 cores and 32 threads. The query sets are `data/queries.txt` (600 title-derived queries) and
`data/hard.txt` (400 queries mixing rare or missing words with stop words).

| Measure | Value |
| --- | --- |
| 600 queries: mean, p50, p99 | 0.205, 0.058, 2.02 ms |
| 600 queries, typo tolerance on: mean | 0.231 ms |
| 400 hard queries: mean, p95, p99, max | 0.80, 2.23, 3.29, 4.4 ms |
| Cached repeat query | 1.0 µs |
| The demo UI's full search over HTTP, 6 segments, cache off | 6,500/s at saturation; 5,000/s at p99 13 ms |
| Typing load, 64 clients, half typing their own queries, cache on | 39,100 req/s, p99 13 ms |
| Full build (tokenize, reorder, write) | 12.6 s |
| Index on disk | 79 MB + 117 MB stored text |

[Performance, durability & limits](docs/performance.md) has the rest, including segment sizes against throughput.
`dotnet test dotnet/DocSearch.Tests -c Release` checks every fast path against its reference path and against brute
force; [Internals](docs/internals.md#verification) describes the checks and what each speed-up bought.

## Documentation

The [docs](docs/README.md) are Markdown pages in `docs/`:

- [ASP.NET Core & hosting](docs/hosting.md) — DI registration, search/browse endpoints, Minimal APIs/AOT, concurrency, caching, and GC tuning.
- [E-commerce example](docs/ecommerce-example.md) — end-to-end store setup: product mapping, hierarchy/brand/color/size/price/rating/stock facets, `RapuCatalog` rebuilds, and endpoints.
- [Documents & tokenization](docs/documents.md) — document schema, chunking, facet types, `DocInput`, and text normalization.
- [Indexing, writes & columns](docs/indexing.md) — `Ingest`, `DocSearch build`, live `RapuEngine` writes, `RapuCatalog` rebuilds, and numeric columns.
- [Storage](docs/storage.md) — built-in storage providers, index file layout, and custom `IIndexStorage`/`ICatalogStorage`.
- [Searching, facets & sorting](docs/search.md) — query semantics, prefixes, typo tolerance, exact facets/hierarchies, sorting, and paging.
- [Ranking & configuration](docs/ranking.md) — ranking pipeline, `SearchConfig`/`search.json`, preferences, pins, and custom `IRankLayer`.
- [Improving search quality](docs/improving-search.md) — measuring relevance with a golden query set, and what to tune for each kind of miss.
- [Performance, durability & limits](docs/performance.md) — benchmarks, segment sizing, WAL/checksums, hard limits, and error diagnosis.
- [CLI (`DocSearch`)](docs/cli.md) — commands and `DOCSEARCH_*` environment variables.
- [Demo server & web UI](docs/demo.md) — demo HTTP API and `display.json`.
- [Internals](docs/internals.md) — `.seg`/`.store` layout, SIMD postings, reordering, exact pruning, and verification.
- [Library API](docs/library-api.md) — public types and members in `Rapu`.

## Layout

```
dotnet/Rapu/              the engine, a library with no web framework in it
  RapuEngine.cs, RapuCatalog.cs     one index (WAL, freeze, merges, manifest); named indexes under one folder
  Ingest/                   write-only builder, and `build` under a CPU / memory / disk budget
  Search/                   query evaluation, pruning, ranking steps, search.json, sort
  Facets/                   filters and exact counts
  Segments/                 segment writer and readers, postings codec, reordering, columns, id map
  Storage/                  IIndexStorage, folder and memory storage
  Text/                     tokenizer, typo tolerance
  Util/                     disk pacing, scratch pools, CRC-32C, the writer lock
samples/Rapu.Http/        the demo `serve` runs (public API only): read it for examples, don't reference it
dotnet/DocSearch/         the command-line tool: commands, Wikipedia import, benchmarks, load tests
dotnet/DocSearch.Tests/   xUnit tests: a generated corpus against brute force, writes, the API, storage, the docs
dotnet/exactcheck.sh      fast paths against reference paths on a real index
docs/                     the documentation: Markdown pages, _sidebar.md (the menu), assets/ (the site's css and js),
                          screens/ (the pictures in this README)
examples/                 converters for other datasets, each with its search.json (amazon-products: a store)
client/                   the demo web UI: plain HTML, CSS and JS, no build step
data/                     the benchmark query sets; dumps and indexes you build go here and stay out of git
```
