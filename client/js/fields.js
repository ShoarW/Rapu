// What the UI knows about the index's fields: which facets each type gets, labels, number formats.
// The defaults suit Wikipedia. An index's display.json (sent as "display" in /api/stats) overrides them, so the
// same UI shows any kind of document:
//
//   display.json: {
//     "layout": "cards",                     list (default), or cards: image, title, brand, rating, price
//     "snippets": false,                     ask the server for a passage per result (default: on for list, off for
//                                            cards, which don't show one; off saves a stored-text read per result)
//     "noun": ["product", "products"],       what one / many results are called
//     "facets": ["type", "brand", "price"],  the Filters panel, in order ("type" gets 15 values, others 20)
//     "hierarchy": { "fields": ["type", "aisle", "shelf"], "separator": " › " },
//                                            levels of one tree (department › aisle › shelf), each field holding
//                                            the full path ("Pet Supplies › Dogs"): one drill-down filter
//     "typeFacets": { "Person": ["born"] },  more facets when results are mostly of one type
//     "hitFields": { "Person": ["born"] },   facets on a list result's tag line, by type
//     "labels": { "type": "Department" },    field names as shown
//     "formats": { "price": "money", "rating": "stars", "color": "swatch", "born": "year" },
//     "swatches": { "Clear": "transparent", "Multi": "conic-gradient(red, yellow, lime, aqua, blue, magenta, red)" },
//                                            a swatch field's CSS backgrounds by value (default: the value as a CSS color)
//     "currency": "$",
//     "presets": { "price": [[null, 25, "Under $25"], [25, null, "$25 & above"]] },  fixed ranges to pick from
//     "card": { "image": "image", "brand": "brand", "price": "price", "rating": "rating", "reviews": "reviews" },
//                                            card slots: "image" is a meta key, the rest facet fields
//     "distinct": "style_id",                collapse variants on this keyword facet by default (adds a toggle and "+N" pill)
//     "distinctLabel": "Collapse colourways", label for the distinct toggle
//     "distinctNoun": ["colour", "colours"], singular/plural label for the "+N" variant pill on cards
//     "popularity": "Most reviewed",         the Sort menu's name for the boost field
//     "popularityTag": "{n} reviews",        a result's line when sorted by it
//     "pageSize": 20,
//     "examples": ["dog food", { "label": "coffee under $15", "q": "coffee", "range": "price:..15" }]
//   }
//
// Without display.json (or for keys it leaves out) the Wikipedia settings below apply.

/** Results per page, and pages: the server ranks at most 100 hits per query. */
export let PAGE = 10;
export let MAX_PAGES = 10;
export const SHOW = 6; // facet values shown before "Show more"

/** The index's display settings, defaults filled in (applyDisplay). */
export const D = {
  layout: "list",
  snippets: true,
  noun: ["page", "pages"],
  facets: ["type", "category"],
  card: null,
  currency: "$",
  popularity: "Most linked",
  popularityTag: "Linked from {n} pages",
  /** { fields: [top level, …], separator } or null. */
  hierarchy: null,
  examples: null,
  /** Optional distinct field from display.json (e.g. "style_id"), plus UI toggle label & noun. */
  distinct: null,
  distinctLabel: "Collapse variants",
  distinctNoun: ["variant", "variants"],
};

/** What one result (n = 1) or several are called: "page" / "pages". */
export const noun = (n = 2) => D.noun[n === 1 ? 0 : 1];

/** Facets shown for each type: when it is filtered on, or when most results are of it. */
export const TYPE_FACETS = {};
const WIKI_TYPE_FACETS = {
  Person: ["born", "died", "occupation", "nationality"],
  Place: ["country", "population", "region"],
  Country: ["government_type", "currency"],
  Music: ["genre", "released", "artist", "label"],
  Organization: ["founded", "country", "industry"],
  "Film & TV": ["genre", "released", "first_aired", "country", "language"],
  "Living thing": ["status", "classis", "ordo"],
  Event: ["date", "country"],
  Building: ["opened", "country", "architect"],
  Software: ["genre", "developer", "platforms", "released"],
  Language: ["familycolor", "region"],
};

/** The facet values shown under a list result, by its type. */
export const HIT_FIELDS = {};
const WIKI_HIT_FIELDS = {
  Person: ["born", "died", "occupation"],
  Place: ["country", "population"],
  Music: ["genre", "released", "artist"],
  Organization: ["founded", "country", "industry"],
  "Film & TV": ["released", "genre", "country"],
  "Living thing": ["status", "classis"],
  Event: ["date", "country"],
  Building: ["opened", "country"],
  Software: ["genre", "developer", "released"],
};

const LABELS = {};
const WIKI_LABELS = {
  type: "Type", category: "Category", born: "Born", died: "Died", occupation: "Occupation",
  nationality: "Nationality", country: "Country", population: "Population", region: "Region",
  genre: "Genre", released: "Released", artist: "Artist", label: "Record label", founded: "Founded",
  industry: "Industry", first_aired: "First aired", language: "Language", status: "Conservation status",
  classis: "Class", ordo: "Order", date: "Date", opened: "Opened", architect: "Architect",
  developer: "Developer", platforms: "Platforms", familycolor: "Language family",
  government_type: "Government", currency: "Currency", infobox: "Infobox",
};

/** Number fields holding years (negative = BC). */
export const YEARS = new Set();
const WIKI_YEARS = ["born", "died", "founded", "released", "first_aired", "date", "opened", "year"];

/** field -> "money" | "stars" | "swatch" (years are in YEARS). */
const FORMATS = {};

/** Number fields picked from fixed ranges instead of a histogram: [min | null, max | null, text]. */
export const PRESETS = {};
const WIKI_PRESETS = {
  population: [
    [null, 999, "Under 1,000"],
    [1000, 9999, "1,000 – 9,999"],
    [10000, 99999, "10,000 – 99,999"],
    [100000, 999999, "100,000 – 999,999"],
    [1000000, null, "1 million or more"],
  ],
};

const STATUS = {
  LC: "Least concern", NT: "Near threatened", VU: "Vulnerable", EN: "Endangered",
  CR: "Critically endangered", EW: "Extinct in the wild", EX: "Extinct", DD: "Data deficient",
};

const fill = (obj, from) => {
  for (const k of Object.keys(obj)) delete obj[k];
  Object.assign(obj, from);
};

/** Take the index's "display" settings (null: the defaults). Safe to call again with the same object. */
export function applyDisplay(d) {
  d = d && typeof d === "object" ? d : {};
  const wiki = !Object.keys(d).length;
  D.layout = d.layout === "cards" ? "cards" : "list";
  D.snippets = typeof d.snippets === "boolean" ? d.snippets : D.layout !== "cards";
  D.noun = Array.isArray(d.noun) && d.noun.length === 2 ? d.noun : ["page", "pages"];
  D.facets = Array.isArray(d.facets) && d.facets.length ? d.facets : ["type", "category"];
  D.card = d.card && typeof d.card === "object" ? d.card : D.layout === "cards" ? {} : null;
  D.currency = typeof d.currency === "string" ? d.currency : "$";
  D.popularity = d.popularity ?? "Most linked";
  D.popularityTag = d.popularityTag ?? "Linked from {n} pages";
  D.examples = Array.isArray(d.examples) ? d.examples : null;
  D.distinct = typeof d.distinct === "string" && d.distinct ? d.distinct : null;
  D.distinctLabel = typeof d.distinctLabel === "string" && d.distinctLabel ? d.distinctLabel : "Collapse variants";
  D.distinctNoun = Array.isArray(d.distinctNoun) && d.distinctNoun.length === 2 ? d.distinctNoun : ["variant", "variants"];
  D.swatches = d.swatches && typeof d.swatches === "object" ? d.swatches : {};
  const hy = d.hierarchy;
  D.hierarchy = hy && Array.isArray(hy.fields) && hy.fields.length > 1
    ? { fields: hy.fields, separator: typeof hy.separator === "string" && hy.separator ? hy.separator : " › " }
    : null;
  // An index with its own settings starts from none of Wikipedia's types and fields.
  fill(TYPE_FACETS, d.typeFacets ?? (wiki ? WIKI_TYPE_FACETS : {}));
  fill(HIT_FIELDS, d.hitFields ?? (wiki ? WIKI_HIT_FIELDS : {}));
  fill(LABELS, { ...(wiki ? WIKI_LABELS : { type: "Type", category: "Category" }), ...d.labels });
  fill(PRESETS, { ...(wiki ? WIKI_PRESETS : {}), ...d.presets });
  const formats = { ...d.formats };
  fill(FORMATS, Object.fromEntries(Object.entries(formats).filter(([, v]) => ["money", "stars", "swatch"].includes(v))));
  YEARS.clear();
  for (const f of wiki ? WIKI_YEARS : Object.keys(formats).filter((f) => formats[f] === "year")) YEARS.add(f);
  PAGE = Math.max(1, Math.min(100, Number(d.pageSize) || 10));
  MAX_PAGES = Math.ceil(100 / PAGE);
}
applyDisplay(null);

/** Every facet a result shows (the server sends only these per hit): type, the tag-line fields, card slots. */
export function hitFacets() {
  const card = D.card ? Object.entries(D.card).filter(([slot]) => slot !== "image").map(([, f]) => f) : [];
  return [...new Set([
    "type",
    ...(D.distinct ? [D.distinct] : []),
    ...card,
    ...Object.values(HIT_FIELDS).flat(),
    ...Object.entries(TYPE_FACETS).filter(([t]) => !HIT_FIELDS[t]).flatMap(([, fs]) => fs.slice(0, 2)),
  ])].join(",");
}

export const label = (f) => LABELS[f] ?? (f.charAt(0).toUpperCase() + f.slice(1)).replaceAll("_", " ");
export const shownValue = (f, v) => (f === "status" && STATUS[v] ? STATUS[v] : v);
export const valueText = (f, v) => (typeof v === "number" ? fmtNum(f, v) : String(shownValue(f, v)));

/** Money as "$13" or "$12.99" (cents only when there are some). */
export const money = (x) =>
  `${D.currency}${x.toLocaleString(undefined, Number.isInteger(x) ? {} : { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;

export function fmtNum(f, x) {
  if (YEARS.has(f)) return x < 0 ? `${-x} BC` : String(x);
  if (FORMATS[f] === "money") return money(x);
  if (FORMATS[f] === "stars") return `${+x.toFixed(1)}★`;
  return Math.abs(x) >= 10000 ? x.toLocaleString() : String(+x.toFixed(2));
}

/** "1800 – 1899", "1800 or later", "500 or less". */
export function rangeText(f, lo, hi) {
  if (lo != null && hi != null) return lo === hi ? fmtNum(f, lo) : `${fmtNum(f, lo)} – ${fmtNum(f, hi)}`;
  if (FORMATS[f] === "stars") return lo != null ? `${fmtNum(f, lo)} & up` : `${fmtNum(f, hi)} or less`;
  if (lo != null) return `${fmtNum(f, lo)} or ${YEARS.has(f) ? "later" : "more"}`;
  return `${fmtNum(f, hi)} or ${YEARS.has(f) ? "earlier" : "less"}`;
}

/** The level of a hierarchy field (0 = top), or -1. */
export const level = (f) => D.hierarchy?.fields.indexOf(f) ?? -1;

/** A hierarchy value's own name: "Pet Supplies › Dogs" -> "Dogs". */
export const lastPart = (v) => (D.hierarchy ? String(v).split(D.hierarchy.separator).at(-1) : String(v));

/** How a field's values are shown: "money", "stars", "swatch", or undefined (plain). */
export const formatOf = (f) => FORMATS[f];
