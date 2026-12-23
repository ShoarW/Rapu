# Ranking & configuration

## Sort key and pipeline

Hits are compared lexicographically by:

1. **`Hit.Matched`** — number of query terms matched in the document's best chunk.
2. **`Hit.Exact`** — number of those terms matched as typed rather than via typo correction.
3. **Total score** — `Hit.Score` (BM25F) + `Hit.Boost` (static boost) + `Hit.Bonus` (post-ranking bonuses).

Because term count and exact-match count precede score, no boost or bonus lifts a partial match above a full match, or a typo match above an exact match. The sole exception is `titleMatch`, which counts as matching every query term.

### Ranking stages

| Stage | Mechanism | Configured by |
| --- | --- | --- |
| 1. Text score | BM25F over `title` and chunk `text` | `fields` |
| 2. Synonyms | Expanded terms weighted relative to typed term | `synonyms` |
| 3. Static boost | Per-document numeric signal added to every match | `boost` |
| 4. Category match | Boosts documents in a category named by the query | `categoryMatch` |
| 5. Title match | Exact title/alias match counts as full match + bonus | `titleMatch` |
| 6. Phrase | Proximity bonus and quoted-phrase ordering | `phrase` |
| 7. Preferences | Per-request user/context affinity | `SearchOptions.Prefer` |
| 8. Rank layers | Custom C# re-ranking logic | `RapuEngine.AddLayer` |
| 9. Pins | Fixed result slot placements | `pins` / `SearchOptions.Pins` |

Stages **1–4** are integrated into block-level pruning bounds, so they determine which candidates reach the top *k*. Stages **5–8** re-rank a top candidate window (`phrase.window` defaults to `30`; `PreferWindow` defaults to `50`, max `500`) and cannot pull documents from outside that window. Stage **9** (`pins`) can insert any matching document from anywhere in the index. Stages **5–9** are skipped on sorted searches.

### Score scale

BM25F scores typically fall around **5–40 per matched term** (title defaults to `2.5×` body, prefixes `0.7×`, synonyms `0.9×`, 1-edit typos `0.6×`, 2-edit typos `0.4×`). Size boosts and bonuses on the same scale:
- `1–3`: tie-breaker / subtle nudge
- `5–10`: noticeable reordering among equal-match results
- `50+`: overrides BM25F among equal-match results (`titleMatch` defaults to `50`; `categoryMatch` commonly uses `1000`)

## Configuration (`SearchConfig` and `search.json`)

Ranking settings apply immediately on the next search with no rebuild. Provide them either in code via `RapuEngine.SetConfig` / `RapuEngine.Options.Config` or as a `search.json` file in the index folder.

### From code

```csharp
var config = new SearchConfig
{
    Boosts = [new Boost("popularity", 0.5), new Boost("rating", 1, BoostScale.Linear)],
    Synonyms = ["soda, cola, pop", "car => automobile"],
    CategoryFields = ["shelf", "section"],
    Pins = [new PinRule("kettle", "sku-1042", 3)],
};
engine.SetConfig(config);
```

- Once `SetConfig` or `RapuEngine.Options.Config` is used, `search.json` on disk is ignored (`engine.ConfigFromCode == true`).
- Code configs are not persisted automatically; pass them via `RapuEngine.Options.Config` (or `RapuCatalog.Options.Engine` for catalogs) on startup.
- Serialize/deserialize via `config.ToJson()` and `SearchConfig.Parse(json)`. Invalid values throw at call time.

### From `search.json`

When no code config is active, the engine polls `<index>/search.json` roughly once per second (or immediately via `engine.CheckConfig(force: true)`). Every key is optional:

```json
{
  "fields":        { "title": 2.5, "body": 1.0 },
  "boost":         { "field": "popularity", "weight": 0.5, "scale": "log" },
  "synonyms":      { "weight": 0.9, "rules": ["soda => cola", "film, movie", "car, automobile"] },
  "titleMatch":    { "weight": 50 },
  "phrase":        { "weight": 3, "distance": 4, "window": 30 },
  "categoryMatch": { "fields": ["shelf", "section"], "weight": 1000, "separator": " › " },
  "pins":          [{ "query": "cheese", "id": "sku-1042", "position": 3 }]
}
```

If `search.json` fails to parse or has a type error, the previous valid config stays active and `engine.ConfigError` holds the reason. Unknown keys, empty synonym rules, and empty pin queries are skipped and recorded in `engine.Current.Config.Warnings`.

| Key | `SearchConfig` property | Default |
| --- | --- | --- |
| `fields` | `TitleWeight`, `BodyWeight` | `2.5`, `1.0` |
| `boost` | `Boosts` | empty |
| `synonyms` | `Synonyms`, `SynonymWeight` | empty, `0.9` |
| `titleMatch` | `TitleMatchWeight` | `50` |
| `phrase` | `PhraseWeight`, `PhraseDistance`, `PhraseWindow` | `3`, `4`, `30` |
| `categoryMatch` | `CategoryFields`, `CategoryWeight`, `CategorySeparator` | empty, `0`, `" › "` |
| `pins` | `Pins` | empty |

### `fields`

Controls relative BM25F weight of `title` vs. chunk `text`. Raise `title` for short, canonical names (products, documentation headings); lower it for noisy or clickbait headlines.

### `boost`

Adds a numeric score per document from a numeric facet or [column](indexing.md#columns) (documents missing the field receive `0`). Accepts either a single object or an array whose terms are summed once per segment:

```json
"boost": [
  { "field": "sales", "weight": 0.5, "scale": "log" },
  { "field": "rating", "weight": 1.0, "scale": "linear" }
]
```

- `"log"` (default): `weight × ln(1 + v)`
- `"linear"`: `weight × v`

The combined boost also breaks ties in sorted searches.

### `synonyms`

Single-word and multi-word (up to 6 words per phrase) expansion rules applied at query time:
- `"a, b, c"`: symmetric (each expands to all others, e.g. `"ice cream, gelato"`, `"running shoe, athletic sneaker"`).
- `"a => b, c"`: one-way (`a` also matches `b` and `c`, not vice versa—use to widen specific terms without narrowing general ones, e.g. `"new york => nyc, big apple"`).

Synonym hits score at `weight` (default `0.9`) relative to the typed term. Single-word and multi-to-single rules expand inline inside the query's term groups; rules with multi-word targets run alternate expanded queries and merge hits cleanly at `weight`.

### `titleMatch`

When the normalized full query (including typo-corrected forms) equals a document's `title` or any entry in `aliases`, that document is treated as matching all query terms and receives `weight` (default `50`). Filters still apply. Set `weight: 0` to disable.

### `phrase`

For each adjacent query-term pair appearing in order within `distance` tokens (default `4`) in the title or best chunk, adds `weight / gap` (where adjacent tokens have `gap = 1`). Evaluates over the top `window` hits (default `30`).

Quoted `"phrases"` require exact adjacency and promote matching hits within the window (`Hit.PhraseOk`). Setting `weight: 0` disables proximity bonuses while keeping quoted phrases active.

### `categoryMatch`

Promotes documents belonging to a hierarchy category named by the query (e.g., ensuring `"air fryer"` ranks actual air fryers above air fryer liners). Inspects the leaf segment after the final `separator` in each configured hierarchy field. A query matches a leaf when:
- The leaf ends with the query tokens (`"laptop"` matches `"Traditional Laptops"`, not `"Laptop Accessories"`).
- Any `&`/`,`-separated item in the leaf ends with the query tokens (`"tv"` matches `"LED & LCD TVs"`, not `"TV Antennas"`).
- The query ends with the full leaf name (`"black air fryer"` matches `"Air Fryers"`).

Basic English plural folding is applied, and only the most specific matching hierarchy levels are kept. Executes at most one filtered sub-search when the plain top hits are not already in the matched categories.

## Per-request preferences

Pass `SearchOptions.Prefer` to re-rank the top `PreferWindow` hits (default `50`, max `500`) for a specific user or context without storing per-user state in the index:

```csharp
var r = ix.Search("coffee", new SearchOptions
{
    Prefer =
    [
        new Preference("brand", "Lavazza", 4),                // keyword match
        new Preference(Preference.IdField, "sku-3307", 8),    // specific document (_id)
        new Preference("popularity", null, 0.01),             // numeric field/column × weight
    ],
    PreferWindow = 50,
});
```

- Negative weights demote matching hits.
- `Preference.Parse("brand:Acme*3")` parses `field:value*w`, `_id:<id>*w`, and `field*w`.
- Preferences are evaluated by hash lookup against candidates in the window, so you can pass a user's full profile without pre-filtering to query-relevant items.
- Searches with preferences bypass the engine's result cache; do not cache personalized responses under a shared external cache key.

## Pins

Pins place specific document IDs at 1-based positions after all other ranking stages.

```csharp tab="Per-request"
var r = ix.Search("cheese", new SearchOptions
{
    Pins = [new Pin("sku-1042", 3), new Pin("sku-2210", 1)],
});
// Text form: Pin.Parse("sku-2210@1")
```

```json tab="search.json"
"pins": [
  { "query": "cheese", "id": "sku-1042", "position": 3 },
  { "query": ["cheddar", "cheddar cheese"], "id": "sku-2210", "position": 1 }
]
```

Rules:
- `search.json` pin rules match only when the normalized query equals `query` exactly (`"Cheese"` matches `"cheese"`, `"cheese slices"` does not). In code, use `new PinRule(query, id, position)`.
- Pinned documents need not match the query text, but **must** pass active filters and ranges. Unknown or deleted IDs are silently ignored.
- Pinned hits appear once at their target slot (or last if fewer hits exist), have `Hit.Pinned == true`, and are deduplicated from lower slots/pages.
- Colliding positions preserve order, with per-request pins taking precedence over `search.json` rules.
- Ignored on sorted searches.

## Custom rank layers (`IRankLayer`)

Implement `IRankLayer` to inject arbitrary C# re-ranking logic (business rules, freshness decay, diversity, inventory boosts) after built-in layers:

```csharp
sealed class InStockFirst : IRankLayer
{
    public string Name => "in-stock";
    public int Window(RankRequest request) => 50; // 0 = page limit only; max 500
    public bool Apply(RankContext c)
    {
        foreach (var hit in c.Hits)
            if (c.Number(hit, "stock") > 0) c.Add(hit, 5);
        return true; // true triggers re-sort
    }
}

engine.AddLayer(new InStockFirst()); // registered in memory; re-add on startup
```

`RankContext` exposes `Hits`, `Add(hit, bonus)`, `Number(hit, field)` (`NaN` if absent; reads columns and numeric facets), `Has(hit, field, value)` (keyword facet check), and `Request` (`Query`, `Limit`, `Preferences`).

- `engine.ClearLayers()` removes all registered layers.
- Keep `Apply` allocation-light and self-contained (read sidecar columns rather than making external network calls).
- If a layer reads mutable external state outside Rapu, either set `SearchOptions.Cache = false` or re-register the layer whenever external state changes to clear the engine cache.

## Inspecting ranking

- Populate `SearchOptions.Profile = new SearchProfile()` to inspect per-step timings and notes (`SearchProfile.Steps`).
- Inspect `Hit.Matched`, `Hit.Exact`, `Hit.Score`, `Hit.Boost`, and `Hit.Bonus` to see why a result landed where it did.
- Check `engine.ConfigError` and `engine.Current.Config.Warnings` after editing `search.json`.
- Use `DocSearch q <dir> "query"` to print the execution path and expanded terms, and `DocSearch servercmp <urlA> <urlB> <queries.txt>` to diff result rankings across two configurations.
