// The page's state. All of it that matters lives in the URL, so links, reloads and Back work.

import { ui } from "./dom.js";
import { MAX_PAGES } from "./fields.js";

export const S = {
  q: "",
  page: 0,
  fuzzy: true,
  /** field -> Set of values (OR within a field, AND across fields). */
  filters: new Map(),
  /** field -> [min | null, max | null], inclusive. */
  ranges: new Map(),
  /** Fields the user added with "More filters". */
  extra: [],
  /** sort=field:asc|desc, or null for relevance. */
  sort: null,
  /** Collapse variants by display.distinct when configured (false when distinct=0 in URL). */
  distinct: true,
  /** The index's popularity field (search.json boost), offered as "Most linked"; null if none. */
  popularity: null,
  /** The page open in the reader (doc=<id>), or null for results. */
  docId: null,
  /** profile=1: each search also shows where its time went on the server. */
  profiling: new URLSearchParams(location.search).get("profile") === "1",
  /** Results scroll position to return to when the reader was opened from them (null = none). */
  resultsScroll: null,
  restoreScroll: null,
  /** Keyboard-selected hit (-1: none). */
  sel: -1,
  /** Facet sections showing all their values. */
  expanded: new Set(),
  /** The last search answer shown. */
  last: null,
};

export const hasFilters = () => S.filters.size > 0 || S.ranges.size > 0;

/** The filter part of a query string: filter=field:value, range=field:min..max. */
export function filterParams(p, fl = S.filters, rg = S.ranges) {
  for (const [f, vals] of fl) for (const v of vals) p.append("filter", `${f}:${v}`);
  for (const [f, [lo, hi]] of rg) p.append("range", `${f}:${lo ?? ""}..${hi ?? ""}`);
}

/** The page URL for a search (current filters unless given), or for a page in the reader (doc). */
export function urlFor(query, pg, fz, doc = null) {
  const p = new URLSearchParams();
  if (query.trim()) p.set("q", query);
  filterParams(p);
  if (S.extra.length) p.set("add", S.extra.join(","));
  if (S.sort) p.set("sort", S.sort);
  if (!S.distinct) p.set("distinct", "0");
  if (pg) p.set("page", String(pg + 1));
  if (!fz) p.set("fuzzy", "0");
  if (doc) p.set("doc", doc);
  if (S.profiling) p.set("profile", "1");
  const s = p.toString();
  return s ? `/?${s}` : "/";
}

export function readUrl() {
  const p = new URLSearchParams(location.search);
  S.q = p.get("q") ?? "";
  S.page = Math.min(MAX_PAGES - 1, Math.max(0, (parseInt(p.get("page") ?? "1", 10) || 1) - 1));
  S.fuzzy = p.get("fuzzy") !== "0";
  S.filters = new Map();
  for (const s of p.getAll("filter")) {
    const i = s.indexOf(":");
    if (i <= 0) continue;
    const f = s.slice(0, i);
    if (!S.filters.has(f)) S.filters.set(f, new Set());
    S.filters.get(f).add(s.slice(i + 1));
  }
  S.ranges = new Map();
  for (const s of p.getAll("range")) {
    const m = /^(.+):(-?[\d.]*)\.\.(-?[\d.]*)$/.exec(s);
    if (m) S.ranges.set(m[1], [m[2] === "" ? null : +m[2], m[3] === "" ? null : +m[3]]);
  }
  S.extra = (p.get("add") ?? "").split(",").filter(Boolean);
  S.sort = p.get("sort") || null;
  S.distinct = p.get("distinct") !== "0";
  S.docId = p.get("doc");
  ui.q.value = S.q;
}

/** Put the state in the address bar: a new history entry (push) or in place. */
export function writeUrl(push) {
  const url = urlFor(S.q, S.page, S.fuzzy, S.docId);
  if (url === location.pathname + location.search) return;
  history[push ? "pushState" : "replaceState"](null, "", url);
}
