// The Filters panel: a section per facet (value checkboxes, preset ranges or a histogram), and "More filters".

import { h, icon, put, stars, ui } from "./dom.js";
import { D, fmtNum, formatOf, label, lastPart, PRESETS, rangeText, SHOW, shownValue } from "./fields.js";
import { filterParams, S, writeUrl } from "./state.js";
import { clearField, search, selectNode, setRange, toggleValue } from "./search.js";

export function renderFacets(r) {
  const fx = r.facets ?? {};
  const tree = D.hierarchy?.fields ?? [];
  let treeShown = false;
  const sections = (r.facetOrder ?? Object.keys(fx)).map((f) => {
    if (!tree.includes(f)) return fx[f] && facetSection(f, fx[f]);
    if (treeShown) return null; // the tree is one section, where its first level is listed
    treeShown = true;
    return treeSection(fx);
  });
  put(ui.facets, h("div.facets-head", h("h2", icon("sliders"), "Filters")), sections, moreFilters());
}

function facetSection(f, c) {
  const isNum = c.numbers && c.numbers.docs >= c.docs;
  const active = S.filters.has(f) || S.ranges.has(f);
  const added = S.extra.includes(f);
  if (!isNum && !c.values.length && !active && !added) return null;
  let action = null;
  if (active) action = h("button.linklike", { onclick: () => clearField(f) }, "Clear");
  else if (added) {
    action = h("button.linklike", {
      onclick: () => {
        S.extra = S.extra.filter((x) => x !== f);
        writeUrl(false);
        search();
      },
    }, "Remove");
  }
  const body = PRESETS[f] ? presetList(f) : isNum ? histogram(f, c.numbers) : formatOf(f) === "swatch" ? swatchList(f, c) : valueList(f, c);
  const picked = (S.filters.get(f)?.size ?? 0) + (S.ranges.has(f) ? 1 : 0);
  return section(f, label(f), action, body, picked);
}

/** Folded sections (by field), kept across searches and visits. */
const FOLD_KEY = "docsearch.folded";
const folded = new Set(JSON.parse(localStorage.getItem(FOLD_KEY) ?? "[]"));

/**
 * A filter section: its title folds and unfolds the body (the chevron turns); folded, it shows how many of
 * its filters are on, so none is hidden by surprise. Clear / Remove stay in reach either way.
 */
function section(key, title, action, body, picked) {
  const shut = folded.has(key);
  const count = h("span.facet-picked", picked ? String(picked) : "");
  const toggle = h("button.facet-toggle", {
    "aria-expanded": String(!shut),
    title: shut ? "Show" : "Hide",
    onclick: () => {
      const now = !sec.classList.toggle("shut");
      if (now) folded.delete(key);
      else folded.add(key);
      localStorage.setItem(FOLD_KEY, JSON.stringify([...folded]));
      toggle.setAttribute("aria-expanded", String(now));
      toggle.title = now ? "Hide" : "Show";
    },
  }, icon("chevron-down", "facet-chevron"), h("span", title), count);
  const sec = h(`section.facet${shut ? ".shut" : ""}`, h("div.facet-head", h("h3", toggle), action), h("div.facet-body", body));
  return sec;
}

/** Checkbox per value with its count; the first few, then "Show more". */
function valueList(f, c) {
  const sel = S.filters.get(f) ?? new Set();
  const all = c.values;
  const open = S.expanded.has(f);
  // Checked values always show, even past the cut.
  const shown = open ? all : all.filter((x, i) => i < SHOW || sel.has(x[0]));
  const top = Math.max(1, ...all.map((x) => x[1]));
  const rows = shown.map(([v, n]) => {
    const on = sel.has(v);
    const cb = h("input", { type: "checkbox", checked: on, onchange: () => toggleValue(f, v, cb.checked) });
    // --p: a faint bar, this value's share of the top one.
    return h("label.value", { class: [n === 0 && !on && "zero", on && "on"].filter(Boolean).join(" "), style: { "--p": n / top } },
      cb, h("span.name", { title: v }, shownValue(f, v)), h("span.count", n.toLocaleString()));
  });
  const hidden = all.length - shown.length;
  const box = h("div.values", !all.length && h("p.none", "No values in these results"), rows);
  if (hidden > 0 || (open && all.length > SHOW)) {
    box.append(h("button.linklike.more", {
      onclick: () => {
        if (open) S.expanded.delete(f);
        else S.expanded.add(f);
        box.replaceWith(valueList(f, c));
      },
    }, open ? "Show fewer" : `Show ${hidden} more`));
  }
  if (open && c.more > 0) box.append(h("p.none", `+ ${c.more.toLocaleString()} rarer values`));
  return box;
}

/**
 * Fixed ranges to pick one of (population, price bands), then exact bounds to type. A star field's
 * ranges are drawn as stars ("4 stars & up").
 */
function presetList(f) {
  const cur = S.ranges.get(f);
  const starry = formatOf(f) === "stars";
  const rows = PRESETS[f].map(([lo, hi, text]) => h("label.value",
    h("input", { type: "radio", name: `preset-${f}`, checked: !!cur && cur[0] === lo && cur[1] === hi, onchange: () => setRange(f, lo, hi) }),
    starry && lo != null && hi == null
      ? h("span.name.starred", stars(lo, `${lo} stars & up`), h("span", "& up"))
      : h("span.name", text)));
  return h("div.values", rows, !starry && rangeForm(f, cur));
}

/** Exact bounds, typed: From – To, Go. */
function rangeForm(f, cur) {
  const bound = (ph, v) => h("input", { type: "number", placeholder: ph, step: "any", value: v ?? null, "aria-label": `${label(f)} ${ph.toLowerCase()}` });
  const from = bound(formatOf(f) === "money" ? `${D.currency} Min` : "From", cur?.[0]);
  const to = bound(formatOf(f) === "money" ? `${D.currency} Max` : "To", cur?.[1]);
  return h("form.range", {
    onsubmit: (e) => {
      e.preventDefault();
      const num = (i) => (i.value.trim() === "" ? null : +i.value);
      let x = num(from);
      let y = num(to);
      if (x != null && y != null && x > y) [x, y] = [y, x];
      setRange(f, x, y);
    },
  }, from, h("span", "–"), to, h("button", { type: "submit" }, "Go"));
}

function bucketText(f, from, to, ints) {
  if (ints && to === from) return fmtNum(f, from);
  return `${fmtNum(f, from)} – ${fmtNum(f, to)}`;
}

/**
 * Bars for the number buckets inside the server's 1st–99th percentile window (empty buckets
 * included, so the axis is even). Click a bar, or drag across several, to filter to that range.
 */
function histogram(f, n) {
  const iv = n.interval;
  const ints = Number.isInteger(n.min) && Number.isInteger(n.max) && Number.isInteger(iv);
  const lo = n.low;
  const hi = n.high;
  const byFrom = new Map(n.buckets.map(([from, c]) => [from, c]));
  const bars = [];
  for (let x = lo, i = 0; x <= hi + iv / 2 && i < 200; x = lo + ++i * iv) bars.push([x, byFrom.get(x) ?? 0]);
  const max = Math.max(1, ...bars.map((b) => b[1]));
  const cur = S.ranges.get(f);
  const end = (from) => (ints ? from + iv - 1 : from + iv);
  const inSel = (from) => cur && (cur[0] == null || end(from) >= cur[0]) && (cur[1] == null || from <= cur[1]);
  const pages = (from, to, count) => `${bucketText(f, from, to, ints)} · ${count.toLocaleString()} pages`;

  const barEls = bars.map(([from, c], i) => h("button.bar", {
    class: inSel(from) && "on",
    style: { "--h": c ? Math.max(4, (c / max) * 100) + "%" : "0%" },
    "aria-label": `${bucketText(f, from, end(from), ints)}: ${c.toLocaleString()}`,
    "data-i": i,
  }));
  const plot = h("div.bars", { role: "group", "aria-label": `${label(f)} distribution` }, barEls);

  const readout = h("div.readout");
  const resting = () => {
    readout.textContent = [
      cur ? `Selected ${rangeText(f, cur[0], cur[1])}` : `${fmtNum(f, n.min)} – ${fmtNum(f, n.max)}`,
      `${n.docs.toLocaleString()} pages`,
    ].join(" · ");
  };
  resting();

  // Hover shows a bucket; press and drag selects a span of buckets.
  let anchor = -1;
  const idxAt = (e) => {
    const r = plot.getBoundingClientRect();
    return Math.max(0, Math.min(bars.length - 1, Math.floor(((e.clientX - r.left) / r.width) * bars.length)));
  };
  const preview = (a, b) => {
    const [s, t] = a <= b ? [a, b] : [b, a];
    barEls.forEach((bar, i) => bar.classList.toggle("pick", i >= s && i <= t));
    readout.textContent = pages(bars[s][0], end(bars[t][0]), bars.slice(s, t + 1).reduce((x, y) => x + y[1], 0));
  };
  plot.addEventListener("pointerdown", (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    anchor = idxAt(e);
    plot.setPointerCapture(e.pointerId);
    preview(anchor, anchor);
  });
  plot.addEventListener("pointermove", (e) => {
    const i = idxAt(e);
    if (anchor >= 0) preview(anchor, i);
    else {
      readout.textContent = pages(bars[i][0], end(bars[i][0]), bars[i][1]);
      barEls.forEach((b, j) => b.classList.toggle("hover", j === i));
    }
  });
  plot.addEventListener("pointerup", (e) => {
    if (anchor < 0) return;
    const i = idxAt(e);
    const [s, t] = anchor <= i ? [anchor, i] : [i, anchor];
    anchor = -1;
    setRange(f, bars[s][0], end(bars[t][0]));
  });
  plot.addEventListener("pointercancel", () => {
    anchor = -1;
    barEls.forEach((b) => b.classList.remove("pick"));
    resting();
  });
  plot.addEventListener("pointerleave", () => {
    if (anchor >= 0) return;
    barEls.forEach((b) => b.classList.remove("hover"));
    resting();
  });
  // Keyboard: Enter / Space on a bar selects its bucket.
  plot.addEventListener("click", (e) => {
    if (e.detail !== 0) return; // pointer clicks are handled above
    const b = e.target.closest(".bar");
    if (b) setRange(f, bars[+b.dataset.i][0], end(bars[+b.dataset.i][0]));
  });


  const form = rangeForm(f, cur);

  return h("div.hist",
    plot,
    h("div.axis", h("span", fmtNum(f, bars[0][0])), h("span", fmtNum(f, end(bars.at(-1)[0])))),
    readout,
    form);
}

/** "More filters": any field the results have, with how many of them have it. */
function moreFilters() {
  const body = h("div.more-body");
  const box = h("details.more-filters", h("summary", icon("list-plus"), h("span", "More filters"), icon("chevron-down", "more-chevron")), body);
  box.addEventListener("toggle", async () => {
    if (!box.open || body.childNodes.length) return;
    body.append(h("p.none", "Loading fields…"));
    const params = new URLSearchParams({ q: S.q.trim(), limit: "1", snippets: "0", fields: "1", hitFacets: "" });
    if (!S.fuzzy) params.set("fuzzy", "0");
    filterParams(params);
    let r;
    try {
      r = await (await fetch(`/api/search?${params}`)).json();
    } catch {
      put(body, h("p.none", "Couldn't load the fields."));
      return;
    }
    const shown = new Set(S.last?.facetOrder ?? []);
    const list = (r.fields ?? []).filter(([f]) => !shown.has(f));
    const ul = h("ul.field-list");
    const draw = () => {
      const s = find.value.trim().toLowerCase();
      put(ul, list
        .filter(([f]) => !s || f.toLowerCase().includes(s) || label(f).toLowerCase().includes(s))
        .slice(0, 60)
        .map(([f, n]) => h("li", h("button", {
          title: f,
          onclick: () => {
            if (!S.extra.includes(f)) S.extra.push(f);
            writeUrl(true);
            search();
          },
        }, h("span.name", label(f)), h("span.count", n.toLocaleString())))));
    };
    const find = h("input.find", { type: "search", placeholder: list.length === 1 ? "Find among 1 field" : `Find among ${list.length.toLocaleString()} fields`, oninput: draw });
    draw();
    put(body, find, ul);
    find.focus();
  });
  return box;
}

/**
 * A hierarchy (department › aisle › shelf) as one drill-down list: the path picked so far, then the picked
 * node's children with their counts. Nothing picked: the top level, where a node holding most of the results
 * opens by itself (its children nested under it, and so on), so a search is one click from its shelf.
 * Each level is its own field of full paths, so a node is one filter on its level's field.
 */
function treeSection(fx) {
  const { fields, separator } = D.hierarchy;
  // The picked node: the deepest level filtered on.
  let at = -1;
  let picked = null;
  fields.forEach((f, i) => {
    const vals = S.filters.get(f);
    if (vals?.size) {
      at = i;
      picked = [...vals][0];
    }
  });
  const children = (i, parent) => (fx[fields[i]]?.values ?? [])
    .filter(([v, n]) => n > 0 && (parent == null || v.startsWith(parent + separator)));
  const node = (i, v, n, depth) => h("button.node", { style: { "--d": depth }, title: v, onclick: () => selectNode(i, v) },
    h("span.name", lastPart(v)), h("span.count", n.toLocaleString()));
  // A long child list shows its first few, then "Show more" (the same switch as a facet's).
  const capped = (list, rows, depth) => {
    const open = S.expanded.has(fields[0]);
    const cut = open ? list.length : SHOW * 2;
    for (const [v, n] of list.slice(0, cut)) rows.push(node(fields.indexOf(fieldOf(v)), v, n, depth));
    if (list.length > SHOW * 2) {
      rows.push(h("button.linklike.more", {
        style: { "--d": depth },
        onclick: () => {
          if (open) S.expanded.delete(fields[0]);
          else S.expanded.add(fields[0]);
          renderFacets(S.last);
        },
      }, open ? "Show fewer" : `Show ${list.length - cut} more`));
    }
  };
  // Level of a value: how many separators it has (a full path's depth).
  const fieldOf = (v) => fields[Math.min(fields.length - 1, v.split(separator).length - 1)];

  const rows = [];
  if (at >= 0) {
    rows.push(h("button.node.up", { onclick: () => selectNode(0, null) }, icon("chevron-left"), `Any ${label(fields[0]).toLowerCase()}`));
    const parts = picked.split(separator);
    parts.forEach((p, i) => {
      const v = parts.slice(0, i + 1).join(separator);
      rows.push(i === parts.length - 1
        ? h("div.node.here", { style: { "--d": i }, title: v }, h("span.name", p))
        : h("button.node.path", { style: { "--d": i }, title: v, onclick: () => selectNode(i, v) }, h("span.name", p)));
    });
    if (at + 1 < fields.length) capped(children(at + 1, picked), rows, parts.length);
  } else {
    const top = children(0, null);
    // Under a top-level node holding half the results or more: the chain of nodes that keep holding half
    // of their parent's (Pet Supplies › Dogs › Collars), not their siblings: those are one click away.
    const total = fx[fields[0]]?.docs ?? 0;
    for (const [v, n] of top) {
      rows.push(node(0, v, n, 0));
      if (v !== top[0][0] || n < total * 0.5) continue;
      let parent = v;
      let count = n;
      for (let i = 1; i < fields.length; i++) {
        const [c, cn] = children(i, parent)[0] ?? [];
        if (c == null || cn < count * 0.5) break;
        rows.push(node(i, c, cn, i));
        parent = c;
        count = cn;
      }
    }
  }
  if (rows.length === 0) return null;
  const action = at >= 0 && h("button.linklike", { onclick: () => selectNode(0, null) }, "Clear");
  return section(fields[0], label(fields[0]), action, h("div.tree", rows), at >= 0 ? 1 : 0);
}

/**
 * A "swatch" field (color): a grid of circles to tick, several at once, each with its name and count. The
 * circle is the display's swatches[value] (any CSS background), else the value itself as a CSS color.
 */
function swatchList(f, c) {
  const sel = S.filters.get(f) ?? new Set();
  const cells = c.values.map(([v, n]) => {
    const on = sel.has(v);
    const bg = D.swatches[v] ?? String(v).toLowerCase().replaceAll(" ", "");
    return h("button.swatch", {
      type: "button",
      class: [on && "on", n === 0 && !on && "zero"].filter(Boolean).join(" "),
      "aria-pressed": String(on),
      title: `${v} (${n.toLocaleString()})`,
      onclick: () => toggleValue(f, v, !on),
    }, h("span.chip", { style: { background: bg } }), h("span.name", shownValue(f, v)), h("span.count", n.toLocaleString()));
  });
  return h("div.swatches", !cells.length && h("p.none", "No values in these results"), cells);
}
