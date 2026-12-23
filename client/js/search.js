// Searching: asking the server, and the results column (count, filter chips, corrections, hits, pages).

import { add, fmtMs, fold, h, icon, put, ui } from "./dom.js";
import { D, hitFacets, label, level, MAX_PAGES, noun, PAGE, rangeText, shownValue, TYPE_FACETS, YEARS } from "./fields.js";
import { filterParams, hasFilters, S, urlFor, writeUrl } from "./state.js";
import { hitView } from "./hits.js";
import { renderFacets } from "./facets.js";
import { renderProfile } from "./profile.js";
import { showDoc } from "./reader.js";

// ---------- Requests: only the latest one's answer is shown ----------

let seq = 0;
let ctrl = null;

/** Start a request, cancelling the one before: { my, signal }; isLatest(my) says if it's still wanted. */
export function newRequest() {
  ctrl?.abort();
  ctrl = new AbortController();
  return { my: ++seq, signal: ctrl.signal };
}
export const isLatest = (my) => my === seq;

/** Empty the results column, facets and profile (home page, reader). */
export function clearResults() {
  for (const e of [ui.info, ui.profile, ui.active, ui.fix, ui.results, ui.pager, ui.facets]) e.replaceChildren();
}

// ---------- Changing the search ----------

export function go(query, pg = 0, fz = true) {
  S.q = query;
  S.page = pg;
  S.fuzzy = fz;
  S.docId = null;
  ui.q.value = S.q;
  writeUrl(true);
  return search();
}

/** Apply a filter change: back to page 1, one history entry. */
export function refilter() {
  S.page = 0;
  writeUrl(true);
  return search();
}

export function toggleValue(f, v, on) {
  const set = S.filters.get(f) ?? new Set();
  if (on) set.add(v);
  else set.delete(v);
  if (set.size) S.filters.set(f, set);
  else S.filters.delete(f);
  refilter();
}

export function setRange(f, lo, hi) {
  if (lo == null && hi == null) S.ranges.delete(f);
  else S.ranges.set(f, [lo, hi]);
  refilter();
}

/** Pick a node of the hierarchy (its level and full-path value; null value: the whole tree). */
export function selectNode(lvl, value) {
  for (const f of D.hierarchy.fields) S.filters.delete(f);
  if (value != null) S.filters.set(D.hierarchy.fields[lvl], new Set([value]));
  refilter();
}

export function clearField(f) {
  S.filters.delete(f);
  S.ranges.delete(f);
  refilter();
}

export function clearFilters() {
  S.filters.clear();
  S.ranges.clear();
}

export function showVariants(field, value) {
  S.distinct = false;
  S.filters.set(field, new Set([value]));
  refilter();
}

// ---------- Which facets to ask for ----------

/** Types the facets follow: the filtered types, else the one most results are (if any). */
function focusTypes(r) {
  const sel = S.filters.get("type");
  if (sel?.size) return [...sel];
  const t = r?.facets?.type;
  if (t?.values?.length && t.docs > 0 && t.values[0][1] >= t.docs * 0.5) return [t.values[0][0]];
  return [];
}

function facetFields(types) {
  const out = [...D.facets];
  for (const t of types) for (const f of TYPE_FACETS[t] ?? []) out.push(f);
  for (const f of [...S.extra, ...S.filters.keys(), ...S.ranges.keys()]) out.push(f);
  // A hierarchy is one tree: all its levels are counted together, where its first one is listed.
  const hy = D.hierarchy?.fields;
  const at = hy ? out.findIndex((f) => hy.includes(f)) : -1;
  if (at >= 0) out.splice(at, 0, ...hy);
  return [...new Set(out)];
}

// A tree level lists every child of the node picked above it (up to 50).
const facetParam = (fields) => fields.map((f) => (level(f) >= 0 ? `${f}:50` : f === "type" ? "type:15" : `${f}:20`)).join(",");

// ---------- Search ----------

/** Show what the state says: the reader, the home page, or results (asking the server). */
export async function search() {
  document.body.classList.toggle("reading", !!S.docId);
  if (S.docId) {
    document.body.classList.remove("home");
    ui.clear.hidden = !ui.q.value;
    return showDoc(S.docId);
  }
  const query = S.q.trim();
  const browsing = !query && hasFilters();
  document.body.classList.toggle("home", !query && !browsing);
  ui.clear.hidden = !ui.q.value;
  document.title = query ? `${query} – Rapu` : browsing ? "Browse – Rapu" : "Rapu";
  const { my, signal } = newRequest();
  if (!query && !browsing) {
    document.body.classList.remove("loading");
    clearResults();
    S.last = null;
    return;
  }
  // Facets for the filtered types; for a type most results turn out to be, the server adds that
  // type's fields in the same request (then= rules, one per type).
  const fields = facetFields(focusTypes(null));
  const params = new URLSearchParams({ q: query, limit: String(PAGE), offset: String(S.page * PAGE) });
  if (!S.fuzzy) params.set("fuzzy", "0");
  if (S.profiling) params.set("profile", "1");
  if (!D.snippets) params.set("snippets", "0");
  filterParams(params);
  params.set("facets", facetParam(fields));
  const sortField = S.sort?.split(":")[0];
  if (S.sort) params.set("sort", S.sort);
  if (D.distinct && S.distinct && !S.filters.has(D.distinct)) params.set("distinct", D.distinct);
  params.set("hitFacets", sortField ? `${hitFacets()},${sortField}` : hitFacets());
  if (!S.filters.get("type")?.size) {
    for (const [t, fs] of Object.entries(TYPE_FACETS)) params.append("then", `type:${t}=>${facetParam(fs.filter((f) => !fields.includes(f)))}`);
  }
  // Slow answers (cold cache, huge queries) dim the old results under a thin progress bar instead of flickering.
  const slow = setTimeout(() => { if (isLatest(my)) document.body.classList.add("loading"); }, 120);
  const t0 = performance.now();
  let r;
  let url = "";
  try {
    url = `/api/search?${params}`;
    const res = await fetch(url, { signal });
    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).error ?? `server answered ${res.status}`);
    r = await res.json();
  } catch (e) {
    if (e.name === "AbortError" || !isLatest(my)) return;
    ui.info.replaceChildren(h("span.error", `Search failed: ${e.message}`));
    return;
  } finally {
    clearTimeout(slow);
    if (isLatest(my)) document.body.classList.remove("loading");
  }
  if (!isLatest(my)) return;
  r.facetOrder = [...fields, ...facetFields(focusTypes(r)).filter((f) => !fields.includes(f) && r.facets?.[f])];
  S.last = r;
  render(query, r, performance.now() - t0, url);
  if (S.restoreScroll != null) {
    scrollTo(0, S.restoreScroll);
    S.restoreScroll = null;
  }
}

function render(query, r, roundTripMs, url) {
  const hits = r.hits ?? [];
  put(ui.info, countLine(query, r, hits.length), speedBadge(r, roundTripMs), distinctToggle(), sortMenu(r));
  renderProfile(S.profiling && r.profile ? { r, roundTripMs, url } : null);
  renderActive();
  put(ui.fix, corrections(query, r.corrections ?? {}));
  S.sel = -1;
  ui.results.classList.toggle("cards", D.layout === "cards");
  ui.results.replaceChildren(...(hits.length ? hits.map(hitView) : [noResults(query)]));
  renderPager(query, r, hits.length);
  renderFacets(r);
}

/** "10,052 results", "Page 2 of 10,052 results". Close matches after the full ones count too. */
function countLine(query, r, nHits) {
  if (!nHits) return [];
  const shownTo = S.page * PAGE + nHits;
  const n = Math.max(r.total, shownTo);
  let text = `${n.toLocaleString()} ${query ? (n === 1 ? "result" : "results") : noun(n)}`;
  if (S.page) text = `Page ${S.page + 1} of ${text.charAt(0).toLowerCase()}${text.slice(1)}`;
  return [h("span", text)];
}

/** The whole round trip as the browser saw it (server, snippets, network, JSON); a click turns the breakdown on or off. */
function speedBadge(r, roundTripMs) {
  const title = `Round trip ${fmtMs(roundTripMs)} ms · search${r.facets ? " and facet counts" : ""} ${fmtMs(r.tookMs)} ms` +
    (D.snippets ? ` · snippets ${fmtMs(r.snippetMs)} ms` : " · no snippets") + (r.cached ? " · from cache" : "") +
    (S.profiling ? " · click to hide the breakdown" : " · click for a breakdown");
  const onclick = () => {
    S.profiling = !S.profiling;
    writeUrl(false);
    search();
  };
  return h("span.speed", { title, onclick }, icon("bolt"), `${fmtMs(roundTripMs)} ms`);
}

/**
 * Sort: relevance, most linked (the index's popularity field), or a number field the results have
 * (those in the Filters panel), either way round. Sorted results are every page matching all the words,
 * in exact order.
 */
function sortMenu(r) {
  const opts = [["", "Relevance"]];
  if (S.popularity) opts.push([`${S.popularity}:desc`, D.popularity]);
  const fields = (r.facetOrder ?? []).filter((f) => r.facets?.[f]?.numbers?.docs > 0);
  const cur = S.sort?.split(":")[0];
  if (cur && cur !== S.popularity && !fields.includes(cur)) fields.push(cur);
  for (const f of fields) {
    if (f === S.popularity) continue;
    const [down, up] = YEARS.has(f) ? ["newest first", "oldest first"] : ["highest first", "lowest first"];
    opts.push([`${f}:desc`, `${label(f)}: ${down}`], [`${f}:asc`, `${label(f)}: ${up}`]);
  }
  if (S.sort && !opts.some(([v]) => v === S.sort)) opts.push([S.sort, S.sort]);
  const select = h("select", {
    "aria-label": "Sort results",
    onchange: () => {
      S.sort = select.value || null;
      refilter();
    },
  }, opts.map(([v, text]) => h("option", { value: v, selected: v === (S.sort ?? "") }, text)));
  return h("label.sort", h("span", "Sort"), select);
}

function distinctToggle() {
  if (!D.distinct) return null;
  const cb = h("input", {
    type: "checkbox",
    checked: S.distinct,
    onchange: () => {
      S.distinct = cb.checked;
      if (S.distinct) S.filters.delete(D.distinct);
      refilter();
    },
  });
  return h("label.distinct-toggle", cb, h("span", D.distinctLabel));
}

/** "Including results for …" when typo tolerance changed the query, with a way to search as typed. */
function corrections(query, fixes) {
  if (!S.fuzzy || !Object.keys(fixes).length) return [];
  const corrected = h("span.corrected");
  let replaced = false;
  query.split(/\s+/).forEach((w, i) => {
    if (i) corrected.append(" ");
    const fix = fixes[fold(w)];
    if (fix) {
      corrected.append(h("b", fix));
      replaced = true;
    } else corrected.append(w);
  });
  if (!replaced) corrected.textContent = Object.entries(fixes).map(([w, f]) => `${w} → ${f}`).join(", ");
  const asTyped = h("a", {
    href: urlFor(query, 0, false),
    onclick: (e) => {
      e.preventDefault();
      go(query, 0, false);
    },
  }, query);
  return [h("p", "Including results for ", corrected), h("p.small", "Search only for ", asTyped)];
}

function noResults(query) {
  if (S.page) return h("div.empty", h("p.big", "No more results."));
  return h("div.empty",
    icon("search", "empty-icon"),
    h("p.big", query ? `No results for “${query}”` : `No ${noun()} match these filters`),
    h("p", hasFilters() ? "Try removing a filter, or different words." : "Check the spelling, or try different or fewer words."));
}

/** The active filters as removable chips, above the results (and the Filters button on narrow screens). */
function renderActive() {
  const chips = [];
  for (const [f, vals] of S.filters) {
    // A tree level's chip is named after the tree (Department: Pet Supplies › Dogs).
    const name = level(f) >= 0 ? label(D.hierarchy.fields[0]) : label(f);
    for (const v of vals) chips.push([`${name}: ${shownValue(f, v)}`, () => toggleValue(f, v, false)]);
  }
  for (const [f, [lo, hi]] of S.ranges) chips.push([`${label(f)}: ${rangeText(f, lo, hi)}`, () => setRange(f, null, null)]);
  const toggle = h("button.filters-toggle", {
    "aria-expanded": String(document.body.classList.contains("show-facets")),
    onclick: () => toggle.setAttribute("aria-expanded", String(document.body.classList.toggle("show-facets"))),
  }, icon("sliders"), "Filters", chips.length > 0 && h("span.badge", String(chips.length)));
  put(ui.active,
    toggle,
    ...chips.map(([text, remove]) => h("button.chip", { "aria-label": `Remove filter ${text}`, onclick: remove }, h("span", text), icon("x", "x"))),
    chips.length > 1 && h("button.linklike.clear-all", {
      onclick: () => {
        clearFilters();
        refilter();
      },
    }, "Clear all"),
  );
}

function renderPager(query, r, nHits) {
  ui.pager.replaceChildren();
  const page = S.page;
  const more = nHits === PAGE && (page + 1) < MAX_PAGES;
  const last = Math.min(MAX_PAGES, Math.max(Math.ceil(r.total / PAGE), more ? page + 2 : page + 1)) - 1;
  if (last <= 0 && page === 0) return;
  const link = (pg, cls, ...kids) => h(`a${cls}`, {
    href: urlFor(query, pg, S.fuzzy),
    "aria-current": pg === page && !cls ? "page" : null,
    onclick: (e) => {
      e.preventDefault();
      go(query, pg, S.fuzzy).then(() => window.scrollTo({ top: 0 }));
    },
  }, ...kids);
  const pages = [];
  for (let n = 0; n <= Math.max(last, page); n++) pages.push(link(n, "", String(n + 1)));
  add(ui.pager,
    page > 0 && link(page - 1, ".step", icon("chevron-left"), "Previous"),
    ...pages,
    page < last && link(page + 1, ".step", "Next", icon("chevron-right")),
  );
}
