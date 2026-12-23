// The footer's parts: the pages-indexed count (also the home tagline), "Add a page", and the toast.

import { $, fmtMs, h, put, ui } from "./dom.js";
import { applyDisplay, D, noun } from "./fields.js";
import { clearFilters, go } from "./search.js";
import { S } from "./state.js";

let displayJson = null;

/** Counts and names from /api/stats; the index's display settings the first time (and when they change). */
export async function refreshStats() {
  try {
    const s = await (await fetch("/api/stats")).json();
    const json = JSON.stringify(s.display ?? null);
    if (json !== displayJson) {
      displayJson = json;
      applyDisplay(s.display ?? null);
      document.body.classList.toggle("cards", D.layout === "cards");
      if (D.examples) renderExamples(D.examples);
      const addText = `Add a ${noun(1)}`;
      $("#open-add").lastChild.textContent = addText;
      $("#add-title").textContent = addText;
    }
    const n = s.docs.toLocaleString();
    ui.stats.textContent = `${n} ${noun(s.docs)} indexed`;
    S.popularity = s.popularity ?? null;
    // "286,647 Simple English Wikipedia pages", but "41,271 products" when the noun says what they are.
    const what = s.name && D.noun[1] === "pages" ? `${s.name} pages` : noun(s.docs);
    ui.tagline.textContent = `${n} ${what}, searched in milliseconds.`;
    ui.q.placeholder = s.name ? `Search ${s.name}` : "Search";
  } catch { /* server restarting */ }
}

/**
 * The home page's examples: a query ("dog food"), or { label, q?, filter?, range? } with filter
 * "field:value|…" and range "field:min..max|…" (app.js runs them).
 */
function renderExamples(list) {
  put(ui.examples, h("span", "Try:"), list.map((x) => (typeof x === "string"
    ? h("button", x)
    : h("button", { "data-q": x.q ?? "", "data-filter": x.filter ?? null, "data-range": x.range ?? null }, x.label ?? x.q ?? ""))));
}

let toastTimer = 0;
export function toast(text) {
  ui.toast.textContent = text;
  ui.toast.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (ui.toast.hidden = true), 5000);
}

// ---------- Add a page: searchable as soon as the server answers ----------

const form = $("#add-form");
const status = $("#add-status");

$("#open-add").addEventListener("click", () => {
  status.textContent = "";
  ui.dialog.showModal();
});
$("#add-cancel").addEventListener("click", () => ui.dialog.close());

form.addEventListener("submit", async (e) => {
  e.preventDefault();
  const fd = new FormData(form);
  const title = String(fd.get("title") ?? "").trim();
  const text = String(fd.get("text") ?? "").trim();
  const link = String(fd.get("url") ?? "").trim();
  const chunks = text.split(/\n\s*\n/).map((t) => ({ text: t.trim() })).filter((c) => c.text);
  if (!title || !chunks.length) {
    status.textContent = "A title and some text are needed.";
    return;
  }
  const doc = { id: `user:${Date.now().toString(36)}`, title, meta: { source: "Added page" }, chunks };
  if (link) doc.meta.url = link;
  const t0 = performance.now();
  let res;
  let r = {};
  try {
    res = await fetch("/api/docs", { method: "POST", body: JSON.stringify(doc) });
    r = await res.json().catch(() => ({}));
  } catch (err) {
    status.textContent = `Couldn't reach the server: ${err.message}`;
    return;
  }
  if (!res.ok) {
    status.textContent = r.error ?? `The server answered ${res.status}.`;
    return;
  }
  ui.dialog.close();
  form.reset();
  clearFilters();
  await go(title);
  toast(`Added “${title}”. It was searchable ${fmtMs(performance.now() - t0)} ms after you clicked Add.`);
  refreshStats();
});
