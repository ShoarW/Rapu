# Improving search quality

Search quality is rarely fixed in one pass. The reliable workflow is: **log what users search and click in your app → find the highest-impact failure mode → apply the right lever in your data or `search.json` → verify on a query set.**

---

## 1. Measure first (at the application layer)

Rapu handles retrieval and returns diagnostic metadata on every `SearchResult`, but **analytics belong in your host application**, not inside the search engine:

- The engine never sees clicks, add-to-cart, dwell time, purchases, or whether a user immediately re-typed a different query.
- Search-as-you-type sends a request on every keystroke (`i`, `ip`, `iph`, `ipho`…). Your UI or API needs to collapse a typing burst into one committed query before logging.
- Logging queries in your existing analytics store (Postgres, ClickHouse, BigQuery, PostHog, etc.) keeps write amplification, retention, and PII compliance out of your search index.

### Two-event schema

Most teams start with two append-only events linked by a generated `search_id` and `session_id`:

```json
// 1. search_performed (emit after ~500-800ms typing debounce, Enter, or click)
{
  "search_id": "s_9f2a...",
  "session_id": "u_4c10...",
  "query_raw": "airfryer liner",
  "query_norm": "airfryer liner",
  "filters": ["category:Kitchen"],
  "sort": null,
  "distinct": "style_id",
  "total": 42,
  "pass": 1,
  "auto_corrected": false,
  "corrections": {},
  "path": "fast",
  "took_ms": 1.4,
  "top_ids": ["sku-101", "sku-204", "sku-88"]
}

// 2. search_clicked (and optionally add_to_cart / purchase)
{
  "search_id": "s_9f2a...",
  "session_id": "u_4c10...",
  "doc_id": "sku-204",
  "position": 2,
  "action": "click"
}
```

Everything in `search_performed` comes straight off `SearchResult`: `r.Total`, `r.Pass`, `r.AutoCorrected`, `r.Corrections`, `r.Path`, `r.TookMs`, and `r.Hits`.

### Four metrics worth tracking

| Metric | What it measures | Healthy direction |
| --- | --- | --- |
| **Zero-result rate** | `%` of committed searches with `total == 0` | Down (note: unfiltered vs filtered separately) |
| **No-click rate** | `%` of searches with `total > 0` and zero clicks | Down |
| **CTR@3 / MRR** | Share of clicks in positions 1–3, or mean `1 / position` of first click | Up |
| **Reformulation rate** | User searches `A`, clicks nothing, searches `B` within ~30 s | Down — and the `(A → B)` pairs tell you what to fix |

Always split metrics into **head** (top ~100–500 queries by volume, often 40–60% of traffic) and **tail** (rare, multi-word, natural-language, or typo queries). Head queries are worth fixing directly; tail queries measure whether your systemic settings (tokenization, typos, synonyms, hybrid vectors) are working.

---

## 2. Diagnose by symptom

Once you have a week of logs, sort your worst queries by volume and match the symptom to the right fix:

| Symptom in analytics | Likely cause | What to do in Rapu |
| --- | --- | --- |
| **Zero results (`total == 0`) for valid intent** | Vocabulary mismatch (`sneakers` vs `trainers`, `nyc` vs `new york city`) | Add single- or multi-word rules to `synonyms` in `search.json` (live reload, no rebuild). Use one-way `=>` when a term is narrower (`iphone => smartphone`). |
| **Zero results only when a filter is active** | Sticky facet filter left on from an earlier query | Clear filters on new search in your UI, or show a one-click "Search all categories" fallback when `total == 0` with active filters. |
| **Zero results on SKUs, model codes, or jargon** | Missing alternate names in indexed documents | Add model codes, abbreviations, and common alternate names to `DocInput.Aliases` (or `title`). |
| **Accessories / parts outrank main items** (`iphone` → phone cases) | Accessories repeat the product name in title & body | Configure `categoryMatch` in `search.json` with your hierarchical category fields and separator (e.g. `"fields": ["department", "category", "subcategory"], "separator": " › ", "weight": 1000`). Rapu boosts named categories and demotes accessory branches automatically. |
| **Right item exists, buried on position #6–#20** | Weak popularity/quality signal or noisy descriptions | Add a `boost` in `search.json` backed by a numeric facet or live [column](indexing.md#columns) (sales, clicks, reviews, rating; `scale: "log"` for counts, `"linear"` for bounded ratings). Tune `fields.title` (default `2.5`) vs `body` (`1.0`). |
| **Exact product/article titles aren't #1** | Generic terms match longer descriptions | Ensure `titleMatch` is enabled (default weight `50`) and populate `aliases` for common short names. |
| **Multi-word queries match scattered words** | Words appear far apart across the description | Tune `phrase` (`weight`, `distance`, `window`) in `search.json`. |
| **Same product floods page 1 in 10 colours/sizes** | Variant documents indexed as separate docs | Pass `SearchOptions.DistinctField` (e.g. `"style_id"`) and `DistinctMax = 1` (or `2`). Exact totals and facet counts stay group-deduped, and `Hit.GroupTotal` lets your UI show `+N variants`. |
| **Wrong auto-correction hijacks a brand or term** | Rare legitimate term corrected to a frequent neighbour | Inspect `r.Corrections` in logs. Ensure the term appears in `title`/`aliases` across relevant docs, add a synonym rule, or disable `Fuzzy` for strict lookup modes (SKU/code search). |
| **Reformulation chains (`A → B` → click)** | Users guess phrasing `A`, don't see what they want, re-type `B` | Mine top `(A, B)` pairs where `B` got a click. Add `"A => B"` (or `"A, B"`) to `synonyms` in `search.json`. |
| **Long-tail descriptive queries miss relevant items** (`"quiet keyboard for office"`, `"waterproof hiking gift"`) | Pure lexical mismatch — none of the user's words appear literally | Enable opt-in [hybrid vector + BM25 RRF search](search.md#vector-and-hybrid-search) (`DocSearch embed` + `SearchOptions.Vector` + `HybridWeight`). Keep lexical as the default and turn hybrid on selectively (or on tail/low-hit queries) if CPU budget is tight. |
| **Campaign / editorial override needed for a specific query** | Business rule, not a general ranking issue | Use `pins` in `search.json` or `SearchOptions.Pins` per request. Keep pins minimal so they don't go stale. |
| **Power users in docs/wikis can't filter out noise** | No way to exclude an unwanted topic or tag | Expose `-term` in the query box (built in: `jaguar -car`) and `exclude=` / `FacetQuery.Exclude` for facet exclusions. |

---

## 3. Shape your documents well

Better documents beat clever ranking tweaks almost every time. Before tuning weights heavily, check four things in your indexing pipeline:

1. **Keep `title` clean and concise.** Title matches get `2.5×` weight by default and power `titleMatch` and title-intent scoring. Don't stuff categories, SKUs, or promo text (`"FREE SHIPPING!"`) into `title` — put categories in `facets`, SKUs in `aliases`, and specs in `chunks`.
2. **Use `aliases` deliberately.** `DocInput.Aliases` are indexed in the title field and participate in exact `titleMatch` without cluttering the displayed title. Great for SKUs, abbreviations (`"2FA"` for `"Two-factor authentication"`), former names, and regional spellings.
3. **Strip boilerplate from `chunks`.** Repeated shipping disclaimers, navigation menus, cookie banners, or warranty footers pollute BM25 term frequencies and trigger false matches (`"returns"`, `"free"`, `"contact"`). Keep chunks to 50–300 words of real content.
4. **Separate structured signals into `facets` and `columns`.**
   - Put clean, normalized category hierarchies in keyword facets (`"Men › Tops › Polos"` or separate `department` / `category` / `subcategory` fields) so both UI filtering and `categoryMatch` work cleanly.
   - Put frequently changing ranking signals (inventory score, 30-day sales, CTR, page views) in [columns](indexing.md#columns) so you can update them in milliseconds without re-indexing documents.

---

## 4. Tune in the right order

Changes in `search.json` reload live (~1 s) with no rebuild. Work through levers in this order so you don't mask a data problem with brittle overrides:

1. **Data & schema** — clean titles, stripped boilerplate, structured category facets, `aliases`.
2. **Synonyms** — fix verified zero-result and reformulation misses from your logs. Remember Rapu already handles singular/plural inflections and adjacent compound splits/joins (`airfryer` ↔ `air fryer`, `tshirt` ↔ `t shirt`) when `Fuzzy` is on, so don't bloat `synonyms` with simple plurals.
3. **Category & phrase ranking** — configure `categoryMatch` and `phrase` (`window` 30–50).
4. **Static boosts & live columns** — add `log`-scaled popularity/sales and `linear`-scaled quality/rating boosts. Keep boost magnitudes in the `1–10` range unless you explicitly want a signal to override BM25F (`50+`).
5. **Collapsing (`DistinctField`) & exclusions** — collapse SKU variants where appropriate; exclude out-of-stock or archived items via `FacetQuery.Exclude` / `exclude=`.
6. **Per-request `Prefer` / `IRankLayer`** — personalize by user brand/category affinity or apply custom business logic on the top window.
7. **Opt-in hybrid vectors** — add embeddings when lexical recall on conceptual/long-tail queries is the remaining bottleneck.
8. **Pins** — last resort for specific merchandising or editorial placements.

---

## 5. Verify before shipping

Never tune `search.json` against a single query — fixing one query by cranking a weight often breaks ten others.

### Keep a small golden query file

Maintain a `golden.txt` of 30–50 representative queries:
- 10–15 top **head** queries
- 10–15 **problem** queries (accessories vs main product, multi-word phrases, synonyms, exclusions)
- 10–15 **tail / typo** queries

Before and after a config or indexing change, snapshot results with [`DocSearch dump`](cli.md) and diff them with `DocSearch compare`:

```sh
DocSearch dump data/index golden.txt before.jsonl --fuzzy
# edit data/index/search.json
DocSearch dump data/index golden.txt after.jsonl --fuzzy
DocSearch compare before.jsonl after.jsonl
```

### Check latency when adding stages

Increasing `phrase.window`, `PreferWindow`, or enabling multi-word phrase synonyms / hybrid vectors does more work per query. Spot-check p50/p95/p99 and per-step timings with `SearchProfile` (or `DocSearch latency` / `DocSearch profile` against the demo server):

```csharp
var prof = new SearchProfile();
var r = engine.Read(ix => ix.Search("running shoes", new SearchOptions { Cache = false, Profile = prof }));
foreach (var s in prof.Steps)
    Console.WriteLine($"{s.Ms,6:F2} ms  {s.Step}  {s.Note}");
```

### Roll out with A/B tests when traffic allows

Because `RapuEngine` applies `SearchConfig` cleanly and `SearchOptions` controls per-request features (`DistinctField`, `HybridWeight`, `Prefer`, `Pins`), you can split traffic between control and treatment and compare **CTR@3**, **MRR**, **zero-result rate**, and **conversion** on real users before making a change permanent.
