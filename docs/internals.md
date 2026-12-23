# Internals

An index consists of immutable on-disk segments plus an optional in-memory live segment. Queries evaluate every segment and merge results, propagating the current *k*-th best score floor from earlier segments into later segments to tighten pruning.

## Segment files

- **`.seg` (format v3):** Contains postings, a unified front-coded term dictionary covering both `title` and `body`, the document table, chunk offset ranges, 1-byte length codes, facet indices, an optional `RPV1` int8 vector block, and a JSON footer with CRC-32C checksums. Memory-mapped via `FolderStorage` so pages fault in on demand and remain clean/evictable by the OS.
- **`.store`:** One independently compressed Zstandard record per chunk, using a 256 KB dictionary trained on the segment's chunks and stored inside `.seg` (segments under 2,000 chunks stay uncompressed). A single snippet requires one positional read and ~2 µs of decompression.

## Postings codec and reordering

- **SIMD postings:** Postings lists (chunk IDs and term frequencies) are packed in blocks of 128. Full blocks use a 4-lane vertical bit-packed layout unpacked with SIMD instructions and in-register prefix sums (`0.82 ns/posting` vs. `3.06 ns/posting` scalar).
- **Skip tables:** Each list stores per-block `(lastDocId, byteOffset, maxScoreBound)`. Upper bounds are precomputed at write time and incorporate static `boost` per 128-chunk window, requiring no query-time warm-up.
- **Recursive graph bisection:** Builds and merges of ≥ 20,000 documents reorder document IDs in parallel via recursive graph bisection (Dhulipala et al., 2016) so documents sharing vocabulary receive adjacent IDs. This shrinks delta gaps, improves compression, and concentrates high-scoring chunks into fewer blocks so pruning skips more blocks.

## Exact pruning and dense terms

Rapu avoids scoring documents that cannot enter the top *k* while producing exact BM25F results:

1. **Fast path:** Seeds candidates from the rarest query term and filters/scores against remaining terms. Exact whenever at least `Limit` full-match documents exist; otherwise falls back to MaxScore pruning.
2. **MaxScore pruning:** Evaluates term groups rarest-first using block upper bounds. The score threshold θ is seeded from each group's top 32 highest-bound blocks. Once remaining groups' upper bounds cannot lift an unseen chunk past θ, those groups only score existing candidates. Any block whose upper bound is below θ and contains no active candidate is skipped without decoding.
3. **Bit-identical rescoring:** Surviving candidates are rescored in canonical query order using standard kernels so scores match an unpruned run bit-for-bit.
4. **Count-first short prefixes:** When total match count is unknown and full evaluation would touch large lists (e.g. 1–2 letter prefixes), matches are counted on bitsets first (`DOCSEARCH_COUNTFIRST_MIN`, default `50,000`) so ranking can prune immediately.
5. **Windowed scoring:** Large postings lists are scored in L2-sized chunk windows (`DOCSEARCH_WINDOW`, default `16,384`).
6. **Dense-term bitmaps:** At open time, terms appearing in ≥ 1/16 of chunks (`DOCSEARCH_DENSE`) build a bitmap with per-word popcounts and term frequencies. Checking candidate membership becomes a bit test instead of decoding long lists (~15 MB on Simple Wikipedia).
7. **Category match:** Checks whether plain top results already belong to matched categories; if not, executes one filtered sub-search over the matched categories and merges the two sets.

### Measured impact of optimizations (Simple Wikipedia)

| Change | 400 hard queries (mean) | 600 everyday queries (mean) |
| --- | --- | --- |
| Legacy format (3 segments) | `1.55 ms` | `0.271 ms` |
| .NET v3 format (3 segments, byte-identical results) | `1.53 ms` | `0.277 ms` |
| Single reordered segment | `1.29 ms` | `0.227 ms` |
| + Dense-term bitmaps | `0.85 ms` | `0.214 ms` |
| + 4-lane SIMD postings codec | `0.79 ms` | `0.198 ms` |

## Typo automaton

Terms with document frequency ≥ 2 are indexed in a compact trie (`336k` terms / `857k` nodes on Simple Wikipedia, sibling children stored contiguously). Typo lookups walk the trie with a lazily constructed Damerau-Levenshtein automaton using table lookups; once edit budget reaches zero, the walk intersects remaining suffix characters directly with trie children (~`23 µs` for 1 edit, `~105 µs` for 2 edits).

## Facet evaluation

- **Filtering:** Active filters resolve to an excluded-document bitset consumed by the same skip path as `.del` deletions, leaving ranking and pruning logic unchanged.
- **Counting:** Full-match documents are computed as per-chunk bitsets AND-ed across query groups, and facet counts are accumulated directly from matching bits without scoring. High-cardinality fields merge across segments using global value IDs so strings are only materialized for returned top values.
- **Concurrency:** Facet counting runs on a dedicated worker thread overlapped with top-*k* ranking (`DOCSEARCH_NOOVERLAP=1` disables overlap for measurement).

## Dense vectors and hybrid RRF

- **Format (`RPV1` flat / `RPV2` IVF-Flat int8):** When any document in a segment carries a `Vector`, `SegmentWriter` writes an optional 8-byte-aligned vector block inside `.seg` (covered by the segment CRC-32C) with zero GC heap copies:
  - **`RPV1`** (`< 8,192` vectors): presence bitset, per-doc `float32` scale (`max(|u|) / 127`), and row-major `sbyte[numDocs × dims]`.
  - **`RPV2`** (`≥ 8,192` vectors): `K = clamp(round(sqrt(M)), 8, 1024)` spherical k-means unit centroids, CSR cluster offsets, contiguous per-cluster doc ordinals, scales, and `sbyte` int8 rows, plus an O(1) `docSlot` table for merges.
- **SIMD scan & adaptive IVF probing:** `VectorIndex.Search` evaluates dot products directly over mmap'd `sbyte` rows using AVX2 (`ConvertToVector256Int16` + `MultiplyAddAdjacent`, 16 elements/step) with a portable `Vector<sbyte>` fallback, skipping deleted and facet-excluded documents before any dot product. `RPV2` probes the top `clamp(K/16, 8, 64)` clusters by centroid similarity (overridable via `SearchOptions.VectorProbes`, or all clusters when `Exhaustive = true`), and automatically probes additional clusters if a selective facet filter leaves fewer than `Limit` hits.
- **Hybrid RRF:** When both query text and `SearchOptions.Vector` are supplied (`0 < HybridWeight < 1`), vector search overlaps with lexical evaluation on a background thread and fuses the precision-ranked lexical list with top vector neighbors via cosine-weighted Reciprocal Rank Fusion (`k = 60`). Segment merges reconstruct approximate unit vectors via `VectorIndex.Decode` so vectors survive `Optimize`.

## Memory management and caches

- **`IdMap`:** Document IDs map via 64-bit hashes verified against the segment on lookup rather than retaining full ID strings on heap.
- **Scratch pool:** Search working buffers come from a single bounded pool (16 arrays per size class) rather than `ArrayPool<T>.Shared` per-core caches.
- **Caches:** The engine caches prefix expansions, per-segment short-prefix term lists, and recent search results. Any index mutation, merge, column update, or config change invalidates all caches.

## Verification

Every fast path is continuously checked against an exhaustive reference implementation:

- `dotnet test dotnet/DocSearch.Tests -c Release` generates a 42,000-document corpus (reordered frozen segments + live segment with inserts, replacements, and deletes) and verifies pruned vs. unpruned (`Exhaustive` / `DOCSEARCH_NOPRUNE=1`), multi-segment equivalence (1 vs. 2 vs. 3 segments), brute-force totals/hits/facets/sorts, WAL replay, checksums, storage providers, and docs link integrity.
- `dotnet/exactcheck.sh [index] [queries...]` runs the same fast-vs-exhaustive comparisons on real corpora via `DocSearch dump` and `DocSearch compare`.

## Planned improvements

- Per-term pruning within prefix expansion groups (to accelerate common word + short prefix queries).
- Patched Frame-of-Reference (PFOR) postings compression to better exploit reordering's small gaps.
- Positional postings for full-index phrase queries.
- Browser/WASM read-only engine target.
