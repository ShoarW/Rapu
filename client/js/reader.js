// The reader: a page's stored text shown here as an article, with the search's words marked.

import { add, fold, h, icon, plainClick, put, ui } from "./dom.js";
import { D, label, noun, valueText } from "./fields.js";
import { hasFilters, S, urlFor, writeUrl } from "./state.js";
import { clearResults, go, isLatest, newRequest, search } from "./search.js";
import { hitUrl, siteName } from "./hits.js";

/** Open a page in the reader from the results (Back returns to the same scroll position). */
export function openDoc(id) {
  S.resultsScroll = scrollY;
  S.docId = id;
  writeUrl(true);
  scrollTo(0, 0);
  search();
}

let tocSync = null; // lights up the contents entry of the section being read
let titleObserver = null;

/** Reading progress (0..1) as --read on the reader, for the line under its bar. */
export function updateProgress() {
  if (!S.docId) return;
  const max = document.documentElement.scrollHeight - innerHeight;
  ui.reader.style.setProperty("--read", String(max > 0 ? Math.min(1, scrollY / max) : 1));
  tocSync?.();
}

export async function showDoc(id) {
  const { my, signal } = newRequest();
  clearResults();
  put(ui.reader, h("p.reader-note", "Loading…"));
  let d;
  try {
    const res = await fetch(`/api/doc?id=${encodeURIComponent(id)}`, { signal });
    if (res.status === 404) throw new Error("This page isn't in the index any more.");
    if (!res.ok) throw new Error(`The server answered ${res.status}.`);
    d = await res.json();
  } catch (e) {
    if (e.name === "AbortError" || !isLatest(my)) return;
    put(ui.reader, h("p.reader-note", e.message));
    return;
  }
  if (isLatest(my)) renderDoc(d);
}

/** Words of the search to mark: whole words, and longer ones (3+ letters) as prefixes too. */
export function queryTerms(query) {
  const ws = query.split(/\s+/).map(fold).filter(Boolean);
  return ws.length === 1 ? ws : ws.filter((w) => w.length > 2);
}

/** Text with the terms marked, in a <p> (or the given tag). */
export function highlight(text, terms, tag = "p") {
  const p = h(tag);
  if (!terms.length) {
    p.textContent = text;
    return p;
  }
  let last = 0;
  for (const m of text.matchAll(/[\p{L}\p{N}]+/gu)) {
    const f = fold(m[0]);
    if (!terms.some((t) => f === t || (t.length > 2 && f.startsWith(t)))) continue;
    if (m.index > last) p.append(text.slice(last, m.index));
    p.append(h("mark", m[0]));
    last = m.index + m[0].length;
  }
  if (last < text.length) p.append(text.slice(last));
  return p;
}

function renderDoc(d) {
  const title = d.title || d.id;
  document.title = `${title} – Rapu`;
  const fx = d.facets && typeof d.facets === "object" ? d.facets : {};

  // Body: chunks grouped into their sections, paragraphs split on line breaks.
  const terms = queryTerms(S.q);
  const sections = [];
  for (const c of d.chunks) {
    const name = typeof c.loc?.section === "string" ? c.loc.section : "";
    if (!sections.length || sections.at(-1).name !== name) sections.push({ name, texts: [] });
    sections.at(-1).texts.push(c.text);
  }
  const toc = [];
  const body = h("div.reader-body", sections.map((s) => {
    const heading = s.name && h("h2", s.name);
    if (heading) toc.push([s.name, heading]);
    const paras = s.texts.flatMap((t) => t.split(/\n+/)).filter((p) => p.trim()).map((p) => highlight(p, terms));
    return h("section", heading, paras);
  }));
  add(body, categories(fx));
  body.querySelector("section p")?.classList.add("lead"); // the first paragraph reads as the lead

  // The bar: back on the left, the page's title once its heading has scrolled away, matches on the right.
  const barTitle = h("span.reader-bar-title", { "aria-hidden": "true" }, title);
  const bar = h("div.reader-bar", backLink(), barTitle, matches(body), h("div.reader-progress"));
  const head = header(d, title, fx);
  const side = h("aside.reader-side", picture(d), infobox(title, fx));
  put(ui.reader, bar, h("div.reader-layout", contents(toc), head, body, side));
  titleObserver?.disconnect();
  titleObserver = new IntersectionObserver(([e]) => bar.classList.toggle("past-title", !e.isIntersecting && e.boundingClientRect.top < 0),
    { rootMargin: "-130px 0px 0px 0px" });
  titleObserver.observe(head.querySelector(".reader-title"));
  updateProgress();
}

/** Back to the results (the same entry in history, so their scroll position comes back). */
function backLink() {
  return h("a.reader-back", {
    href: urlFor(S.q, S.page, S.fuzzy),
    onclick: (e) => {
      if (!plainClick(e)) return;
      e.preventDefault();
      if (S.resultsScroll != null) history.back();
      else {
        S.docId = null;
        writeUrl(true);
        search();
      }
    },
  }, icon("arrow-left"), S.q.trim() || hasFilters() ? "Back to results" : "Search");
}

/** Title, and a line: site · type · words · read time · links in. */
function header(d, title, fx) {
  const url = hitUrl(d);
  let words = 0;
  for (const c of d.chunks) words += (c.text.match(/\S+/g) ?? []).length;
  const bits = [];
  if (url) bits.push(siteName(new URL(url).hostname.replace(/^www\./, "")));
  // Where it sits: the deepest level of the hierarchy it has (Pet Supplies › Dogs › Collars), else its type.
  const place = (D.hierarchy?.fields ?? []).map((f) => fx[f]).filter((v) => typeof v === "string").at(-1);
  if (place) bits.push(place);
  else if (typeof fx.type === "string") bits.push(fx.type);
  bits.push(`${words.toLocaleString()} words`, `${Math.max(1, Math.round(words / 230))} min read`);
  if (typeof fx.inlinks === "number" && fx.inlinks > 0) bits.push(`linked from ${fx.inlinks.toLocaleString()} pages`);
  return h("header.reader-head", h("h1.reader-title", title), h("p.reader-src", bits.join(" · ")));
}

/** The search's words in the text: a count, and previous / next. */
function matches(body) {
  const marks = [...body.querySelectorAll("mark")];
  if (!marks.length) return null;
  const total = `${marks.length.toLocaleString()} match${marks.length === 1 ? "" : "es"}`;
  const count = h("span.reader-count", { title: `Matches for “${S.q.trim()}” in this page` }, total);
  let at = -1;
  const step = (dir) => {
    marks[at]?.classList.remove("current");
    at = (at + dir + marks.length) % marks.length;
    marks[at].classList.add("current");
    marks[at].scrollIntoView({ behavior: "smooth", block: "center" });
    count.textContent = `${(at + 1).toLocaleString()} / ${marks.length.toLocaleString()}`;
  };
  return h("div.reader-matches",
    h("button.reader-step", { "aria-label": "Previous match", title: "Previous match", onclick: () => step(-1) }, icon("chevron-up")),
    count,
    h("button.reader-step", { "aria-label": "Next match", title: "Next match", onclick: () => step(1) }, icon("chevron-down")));
}

/** The page's facets as an infobox (type in its head; categories and link counts shown elsewhere). */
function infobox(title, fx) {
  const tree = D.hierarchy?.fields ?? [];
  const rows = Object.entries(fx).filter(([f]) => !["category", "infobox", "type", "inlinks"].includes(f) && !tree.includes(f));
  if (!rows.length) return null;
  return h("div.infobox",
    h("div.infobox-head", h("span.infobox-title", title), typeof fx.type === "string" && h("span.infobox-type", fx.type)),
    h("dl", rows.map(([f, v]) => [h("dt", label(f)), h("dd", (Array.isArray(v) ? v : [v]).map((x) => valueText(f, x)).join(", "))])));
}

/** Contents (3+ sections): the section being read lights up as you scroll. */
function contents(toc) {
  tocSync = null;
  if (toc.length < 3) return null;
  const items = new Map();
  // The section being read: the last heading above a line just under the bar (none above it: the first).
  let on = null;
  tocSync = () => {
    let cur = toc[0][1];
    for (const [, heading] of toc) {
      if (heading.getBoundingClientRect().top > 160) break;
      cur = heading;
    }
    if (cur === on) return;
    items.get(on)?.classList.remove("on");
    items.get(cur)?.classList.add("on");
    on = cur;
    // A long contents list (sticky, scrolling on its own) follows along; never the window.
    const li = items.get(cur), nav = li?.closest(".reader-toc");
    if (nav && nav.scrollHeight > nav.clientHeight) {
      const r = li.getBoundingClientRect(), n = nav.getBoundingClientRect();
      // Off the comfortable middle band: bring it to a third of the way down.
      if (r.top < n.top + 40 || r.bottom > n.bottom - 80) nav.scrollTop += r.top - n.top - n.height / 3;
    }
  };
  const list = toc.map(([name, target]) => {
    // A link, not a button, so long names wrap; no #hash: the URL holds the app's state.
    const li = h("li", h("a", {
      href: "#",
      onclick: (e) => {
        e.preventDefault();
        target.scrollIntoView({ behavior: "smooth", block: "start" });
      },
    }, name));
    items.set(target, li);
    return li;
  });
  return h("nav.reader-toc", h("h2", "Contents"), h("ol", list));
}

/** Categories at the end: each one browses the pages in it. */
function categories(fx) {
  const cats = Array.isArray(fx.category) ? fx.category : typeof fx.category === "string" ? [fx.category] : [];
  if (!cats.length) return null;
  return h("div.reader-cats",
    h("span.reader-cats-label", icon("tag"), "Categories"),
    cats.map((c) => h("button.tag", {
      title: `Browse ${noun()} in ${c}`,
      onclick: () => {
        S.filters = new Map([["category", new Set([c])]]);
        S.ranges = new Map();
        go("");
        scrollTo(0, 0);
      },
    }, c)));
}

/** The doc's image (display "card" image slot: a meta key), for indexes shown as cards. */
function picture(d) {
  const src = D.card && d.meta?.[D.card.image ?? "image"];
  if (typeof src !== "string" || !/^https?:\/\//i.test(src)) return null;
  return h("div.reader-picture", h("img", { src, alt: "", decoding: "async", onerror: (e) => e.target.parentElement.remove() }));
}
