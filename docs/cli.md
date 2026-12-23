# CLI (`DocSearch`)

`DocSearch.exe` is a standalone Native AOT tool for building, verifying, benchmarking, and inspecting indexes.

Build:

```sh
cd dotnet/DocSearch && dotnet publish -c Release -o ../publish
```

## Index management

| Command | Description |
| --- | --- |
| `build <docs.jsonl\|dir> <outDir>` | Parallel bulk build from JSONL. Flags: `--segment-chunks`, `--no-reorder`, `--limit`, `--sample a/b`, `--writers`, `--threads`, `--memory-gb`, `--io-mbps`. See [CLI bulk builds](indexing.md#cli-bulk-builds-docsearch-build). |
| `watch <build.log> [--port 8780]` | Live web dashboard for a running `build` (progress, ETA, per-stage timings, CPU/RAM/IO against limits). |
| `ingest <docs.jsonl> <outDir>` | Builds via the `Ingest` library API (`--segment-chunks`, `--memory-mb`, `--no-reorder`, `--limit`). |
| `optimize <dir>` | Merges segments within `MaxSegmentChunks` and reclaims deleted documents. |
| `verify <dir>` | Full CRC-32C verification of every segment, deletion bitset, and column. Exits `1` on corruption. |
| `mem <dir> [--queries file] [--facets ...]` | Reports live managed/unmanaged memory breakdown by component. |

## Demo server

| Command | Description |
| --- | --- |
| `serve <dir>` | Runs the demo HTTP API, web UI, and docs site (`samples/Rapu.Http`). Flags: `--port 8766`, `--name "..."`, `--freeze 5000`, `--read-only`, `--client client`, `--docs docs`, `--embedder <url>`, `--embed-dims N`, `--embed-weight 0`. |
| `serve <root> --catalog` | Runs the demo server over a `RapuCatalog` under `/api/indexes` (no web UI). Flags: `--port`, `--freeze`, `--read-only`, `--docs`. |

## Corpus utilities

| Command | Description |
| --- | --- |
| `normalize <dump.xml.bz2> <out.jsonl> [--bunzip2 path]` | Converts a MediaWiki XML dump to JSONL with extracted facets. |
| `links <dump.xml.bz2\|dir> <patch.jsonl>` | Extracts article `inlinks` and redirect `aliases` (supports `build` budget flags). |
| `patch <docs.jsonl\|dir> <patch.jsonl> <out>` | Merges `{"id", "aliases"?, "facets"?}` lines into documents by `id`. |
| `embed <in.jsonl> <out.jsonl> --embedder <url>` | Calls an OpenAI-compatible `/v1/embeddings` endpoint (e.g. `llama-server --embeddings`) to attach `"vector"` arrays to every JSONL document for `build`. Flags: `--dims 0` (Matryoshka truncation), `--batch 16`, `--threads 4`, `--max-chars 1200`, `--raw` (skip EmbeddingGemma prompt prefixes). |

## In-process benchmarks and diagnostics

These commands open the index directory directly in-process:

| Command | Description |
| --- | --- |
| `bench <dir> [--threads N]` | Quick benchmark: 16 queries, typo queries, snippets, throughput. |
| `timefile <dir> <queries.txt> [--fuzzy]` | Latency distribution (`mean`, `p50`, `p95`, `p99`, `max`, `p99.9`), slowest queries, GC counts, and allocations/search. Accepts `dump` facet flags. |
| `tput <dir> <queries.txt>... [--threads 1,8,16,32]` | Throughput and CPU/search under the demo UI workload. Flags: `--facets f:n,...`, `--no-facets`, `--typing`, `--steps`, `--per-query`, `--alloc`. |
| `q <dir> "query"...` | Prints median latency, execution path, and expanded terms for ad-hoc queries. |
| `words <dir> <word>` | Lists typo-automaton neighbors and lookup time. |
| `snipprof <dir> <queries.txt>` | Breaks down snippet latency (store read, tokenization, formatting). |
| `codecbench <dir>` | Microbenchmarks postings decoding throughput. |
| `fuzzcheck <dir> <queries.txt>` | Verifies trie Levenshtein automaton output against two reference implementations. |

## HTTP server benchmarks

Run against a live `DocSearch serve` instance (`<server>` is a port number or base URL):

| Command | Description |
| --- | --- |
| `latency <server> <queries.txt> [--n 300] [--vs <server>]` | Server and round-trip `p50`/`p95`/`p99` for plain, faceted, and sorted searches. `--vs` interleaves two servers query-by-query and reports regressions. |
| `slowest <server> <queries.txt> [--n 300] [--top 12]` | Lists slowest queries and their top 3 timing stages. |
| `profile <server> "query"... [--no-facets] [--prefix 0\|1]` | Prints full per-stage profile for each query. |
| `typing <server> <queries.txt> [--n 200]` | Times every prefix of every query. |
| `cpu <server> <queries.txt>... [--reps 5] [--no-facets]` | Single-threaded server CPU per search and costliest queries. |
| `stress <server> <queries.txt>...` | Load generator reporting throughput, latency, busy cores, and server RAM. Flags: `--levels 1,2,4,8,16`, `--rates 20,40,...`, `--mode ui\|search\|typing\|users`, `--unique 0.5`, `--zipf 1`, `--seconds 15`, `--max-grow-gb 3`, `--cache`. |
| `servercmp <serverA> <serverB> <queries.txt> [--params &k=v]` | Verifies identical totals, hits, and facet counts between two servers. |

## Exactness checks

| Command | Description |
| --- | --- |
| `dump <dir> <queries.txt> <out.jsonl>` | Writes full results per query. Flags: `--fuzzy`, `--exhaustive`, `--filter f:v`, `--range f:a..b`, `--facets f,...`, `--fields 1`. |
| `compare <a.jsonl> <b.jsonl> [--any-path] [--counts-only]` | Diffs two dumps (tolerating swaps only on exact score ties). |
| `hardqueries <queries.txt> <out.txt>` | Selects low-match queries for pruning stress tests. |

Run `dotnet/exactcheck.sh [index] [queries...]` to verify all fast paths against reference paths on a real index.

## Environment variables

Read only by `DocSearch` (the `Rapu` library itself is configured through C# options).

### Demo server

| Variable | Description |
| --- | --- |
| `DOCSEARCH_MAX_CONCURRENT=N` | Max concurrent searches (maps to `RapuEngine.Options.MaxConcurrentSearches`). |
| `DOCSEARCH_CACHE_MB=N` | Response cache memory cap in MB (default `128`). |
| `DOCSEARCH_SLOWLOG=1` | Logs HTTP handlers exceeding `5 ms`. |

### Engine experiments (A/B testing)

| Variable | Description |
| --- | --- |
| `DOCSEARCH_STORE=raw\|deflate` | Build-time flag to emit legacy `.store` formats (all three formats remain readable). |
| `DOCSEARCH_NOMMAP=1` | Disables memory mapping (`new FolderStorage(path, memoryMap: false)`). |
| `DOCSEARCH_PARALLEL_MIN=N` | Postings threshold for parallel segment search (default `100000`). |
| `DOCSEARCH_PARALLEL_DEGREE=N` | Max threads per parallel search (`RapuEngine.Options.ThreadsPerSearch`). |
| `DOCSEARCH_FACET_PARALLEL_MIN=N` | Threshold for parallel facet counting (default `0`). |
| `DOCSEARCH_NOOVERLAP=1` | Runs facet counting serially after ranking instead of on a worker thread. |
| `DOCSEARCH_WINDOW=N` | Chunk window size for scoring large lists (default `16384`; `0` disables). |
| `DOCSEARCH_SPARSE_DIV=N` | Sparse facet counting threshold `1/N` (default `4`). |
| `DOCSEARCH_COUNTFIRST_MIN=N` | Match threshold for bitset count-first short-prefix path (default `50000`). |
| `DOCSEARCH_DENSE=N` | Dense-term bitmap threshold as `1/N` of chunks (`0` disables). |
| `DOCSEARCH_NOGLOBALFACETS=1` | Disables global facet value IDs during cross-segment merges. |
| `DOCSEARCH_NOPRUNE=1` | Disables pruning (output must remain identical). |
| `DOCSEARCH_NOFLOOR=1` | Disables cross-segment pruning score floor. |
| `DOCSEARCH_TRACE=1` | Prints pruning trace decisions. |
