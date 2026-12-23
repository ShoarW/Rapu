// Rapu web UI. Plain JS modules, no build step. Talks to the DocSearch server:
// GET /api/search (with filter= / range= / facets=), GET /api/doc, GET /api/stats, POST /api/docs.
//
//   js/dom.js      h() and icon() for building elements, the page's fixed parts, formatters
//   js/fields.js   which facets each type gets, labels, number formats
//   js/state.js    the state, and the URL that holds it
//   js/search.js   asking the server; the results column (count, chips, corrections, pages)
//   js/hits.js     one result
//   js/facets.js   the Filters panel (values, histograms, More filters)
//   js/reader.js   a page shown as an article
//   js/profile.js  where a search's time went (profile=1)
//   js/footer.js   pages indexed, Add a page, toast
//
// This file wires up the keyboard, the search box and history, then shows the page.

import { $, ui } from "./js/dom.js";
import { readUrl, S, hasFilters, writeUrl } from "./js/state.js";
import { clearFilters, go, search } from "./js/search.js";
import { updateProgress } from "./js/reader.js";
import { refreshStats } from "./js/footer.js";

ui.q.addEventListener("input", () => {
  const wasHome = !S.q.trim() && !hasFilters();
  const wasReading = S.docId != null;
  S.docId = null;
  S.q = ui.q.value;
  S.page = 0;
  S.fuzzy = true;
  writeUrl(wasReading || (wasHome && S.q.trim() !== "")); // one history entry per search, not per keystroke
  search();
});

ui.q.addEventListener("keydown", (e) => {
  if (e.key === "Escape" && ui.q.value && S.sel < 0) {
    e.preventDefault();
    go("");
  }
});

$("#search-form").addEventListener("submit", (e) => {
  e.preventDefault();
  if (matchMedia("(pointer: coarse)").matches) ui.q.blur(); // put the phone keyboard away
});

ui.clear.addEventListener("click", () => {
  go("");
  ui.q.focus();
});

$(".logo").addEventListener("click", (e) => {
  e.preventDefault();
  clearFilters();
  S.extra = [];
  S.sort = null;
  go("");
  ui.q.focus();
});

// Home page examples: a query (data-q, else the button's text), and filters (data-filter="field:value|…",
// data-range="field:min..max|…"). The index's display settings can replace them (footer.js).
ui.examples.addEventListener("click", (e) => {
  const b = e.target.closest("button");
  if (b) {
    if (!b.dataset.filter && !b.dataset.range) return go(b.dataset.q || b.textContent);
    clearFilters();
    for (const s of (b.dataset.filter ?? "").split("|").filter(Boolean)) {
      const i = s.indexOf(":");
      S.filters.set(s.slice(0, i), new Set([s.slice(i + 1)]));
    }
    for (const s of (b.dataset.range ?? "").split("|").filter(Boolean)) {
      const m = /^(.+):(-?\d*)\.\.(-?\d*)$/.exec(s);
      if (m) S.ranges.set(m[1], [m[2] === "" ? null : +m[2], m[3] === "" ? null : +m[3]]);
    }
    go(b.dataset.q ?? "");
  }
});

// Keys: / focuses the search box; up/down walk the results (from the search box too), Enter opens
// the picked one in the reader, Escape lets go of it.
document.addEventListener("keydown", (e) => {
  const t = e.target;
  const typing = t instanceof HTMLInputElement || t instanceof HTMLTextAreaElement;
  const nav = !S.docId && !ui.dialog.open && (t === ui.q || !typing);
  if (nav && (e.key === "ArrowDown" || e.key === "ArrowUp") && ui.results.querySelector(".hit")) {
    e.preventDefault();
    selectHit(S.sel + (e.key === "ArrowDown" ? 1 : -1));
  } else if (nav && e.key === "Enter" && S.sel >= 0) {
    const a = ui.results.querySelectorAll(".hit")[S.sel]?.querySelector("a.title");
    if (a) {
      e.preventDefault();
      a.click();
    }
  } else if (nav && e.key === "Escape" && S.sel >= 0) {
    e.preventDefault();
    selectHit(-1);
  } else if (e.key === "/" && !typing && !ui.dialog.open) {
    e.preventDefault();
    ui.q.focus();
    ui.q.select();
  }
});

function selectHit(i) {
  const items = ui.results.querySelectorAll(".hit");
  S.sel = Math.max(-1, Math.min(items.length - 1, i));
  items.forEach((hit, j) => hit.classList.toggle("sel", j === S.sel));
  if (S.sel >= 0) items[S.sel].scrollIntoView({ block: "nearest" });
  else ui.q.focus();
}

// The header gets a soft shadow once the page scrolls under it; the reader's progress line follows.
addEventListener("scroll", () => {
  document.body.classList.toggle("scrolled", scrollY > 4);
  updateProgress();
}, { passive: true });

addEventListener("popstate", () => {
  const wasReading = S.docId != null;
  readUrl();
  if (wasReading && !S.docId && S.resultsScroll != null) S.restoreScroll = S.resultsScroll;
  search();
});

readUrl();
await refreshStats(); // first: it says whether the index has a popularity field (the Sort menu)
search();
setInterval(refreshStats, 15000);
ui.q.focus();
