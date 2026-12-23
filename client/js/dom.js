// Building the page: element refs, h() for elements, icon() for SVG icons, small formatters.

export const $ = (sel) => document.querySelector(sel);

/** The page's fixed parts (index.html). */
export const ui = {
  q: $("#q"),
  clear: $("#clear"),
  profile: $("main > .profile"),
  info: $("#info"),
  active: $("#active"),
  fix: $("#fix"),
  results: $("#results"),
  pager: $("#pager"),
  facets: $("#facets"),
  reader: $("#reader"),
  stats: $("#stats"),
  tagline: $("#tagline"),
  examples: $("#examples"),
  toast: $("#toast"),
  dialog: $("#add-dialog"),
};

/**
 * An element in one call: h("button.chip", { onclick: remove, title: "…" }, "text", icon("x")).
 *  - spec: tag and classes, as in CSS ("li.hit", "span.name"); the tag defaults to div.
 *  - props (optional): on<event> adds a listener; style sets properties (custom ones too: { "--p": 0.5 });
 *    class adds classes (handy for conditional ones: { class: on && "on" }); anything the element has as a
 *    property (type, href, title, checked, value…) is set as one, the rest as attributes ("aria-label",
 *    "data-i", role). null, undefined and false are skipped.
 *  - children: nodes and text; null / false skipped, arrays flattened.
 * Buttons are type="button" unless props say otherwise (never submit a form by accident).
 */
export function h(spec, props, ...kids) {
  if (props == null || typeof props !== "object" || props instanceof Node || Array.isArray(props)) {
    kids.unshift(props);
    props = null;
  }
  const [tag, ...cls] = spec.split(".");
  const e = document.createElement(tag || "div");
  if (cls.length) e.className = cls.join(" ");
  if (tag === "button") e.type = "button";
  if (props) {
    for (const [k, v] of Object.entries(props)) {
      if (v == null || v === false) continue;
      if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
      else if (k === "style") for (const [p, x] of Object.entries(v)) e.style.setProperty(p, String(x));
      else if (k === "class") e.classList.add(...String(v).split(" ").filter(Boolean));
      else if (k in e) e[k] = v;
      else e.setAttribute(k, v === true ? "" : String(v));
    }
  }
  return add(e, kids);
}

/** Append children (nodes, text, arrays; null, false and "" skipped). Returns e. */
export function add(e, ...kids) {
  for (const k of kids.flat(Infinity)) if (k != null && k !== false && k !== "") e.append(k instanceof Node ? k : String(k));
  return e;
}

/** Replace e's children with these (as add). */
export function put(e, ...kids) {
  e.replaceChildren();
  return add(e, kids);
}

/** Line icons on a 24px grid, drawn with 2px round strokes (filled where noted in CSS). */
const ICONS = {
  bolt: ["M13 3 5 13.5h6L10 21l8-10.5h-6z"],
  x: ["M18 6 6 18", "M6 6l12 12"],
  "chevron-left": ["m15 18-6-6 6-6"],
  "chevron-right": ["m9 18 6-6-6-6"],
  "chevron-up": ["m18 15-6-6-6 6"],
  "chevron-down": ["m6 9 6 6 6-6"],
  "arrow-left": ["M19 12H5", "m12 19-7-7 7-7"],
  external: ["M15 3h6v6", "M10 14 21 3", "M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6"],
  sliders: ["M4 21v-7", "M4 10V3", "M12 21v-9", "M12 8V3", "M20 21v-5", "M20 12V3", "M2 14h4", "M10 8h4", "M18 16h4"],
  plus: ["M12 5v14", "M5 12h14"],
  tag: ["M12.6 2.6A2 2 0 0 0 11.2 2H4a2 2 0 0 0-2 2v7.2a2 2 0 0 0 .6 1.4l8.7 8.7a2.4 2.4 0 0 0 3.4 0l6.6-6.6a2.4 2.4 0 0 0 0-3.4z", "M7.5 7.5h.01"],
  book: ["M2 4h6a4 4 0 0 1 4 4v13a3 3 0 0 0-3-3H2z", "M22 4h-6a4 4 0 0 0-4 4v13a3 3 0 0 1 3-3h7z"],
  file: ["M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z", "M14 2v6h6", "M16 13H8", "M16 17H8", "M10 9H8"],
  search: ["M10.5 17a6.5 6.5 0 1 0 0-13 6.5 6.5 0 0 0 0 13z", "m15.5 15.5 5 5"],
  check: ["M20 6 9 17l-5-5"],
  "list-plus": ["M11 12H3", "M16 6H3", "M16 18H3", "M18 9v6", "M21 12h-6"],
};

/** icon("x"), icon("x", "x"): an SVG icon (class "icon icon-<name>" plus any given). */
export function icon(name, cls = "") {
  const NS = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(NS, "svg");
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.setAttribute("class", `icon icon-${name}${cls ? " " + cls : ""}`);
  for (const d of ICONS[name]) {
    const p = document.createElementNS(NS, "path");
    p.setAttribute("d", d);
    svg.append(p);
  }
  return svg;
}

/** A plain left click (not one that opens a new tab or window). */
export const plainClick = (e) => e.button === 0 && !e.metaKey && !e.ctrlKey && !e.shiftKey && !e.altKey;

export const fmtMs = (ms) => (ms < 1 ? ms.toFixed(2) : ms < 10 ? ms.toFixed(1) : String(Math.round(ms)));

/** Roughly what the tokenizer does to a word, to line typed words up with the server's corrections. */
export const fold = (w) => w.toLowerCase().normalize("NFD").replace(/\p{M}/gu, "").replace(/[^\p{L}\p{N}]/gu, "");

const STAR = "M12 2.6l2.83 5.94 6.52.78-4.8 4.5 1.24 6.45L12 17.1l-5.79 3.17 1.24-6.45-4.8-4.5 6.52-.78z";

/** Five star outlines filled to `rating` (of 5): a grey row with an amber row clipped on top. */
export function stars(rating, label = `${+rating.toFixed(1)} out of 5 stars`) {
  const row = () => {
    const NS = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(NS, "svg");
    svg.setAttribute("viewBox", "0 0 120 24");
    svg.setAttribute("aria-hidden", "true");
    for (let i = 0; i < 5; i++) {
      const p = document.createElementNS(NS, "path");
      p.setAttribute("d", STAR);
      p.setAttribute("transform", `translate(${i * 24} 0)`);
      svg.append(p);
    }
    return svg;
  };
  return h("span.stars", { role: "img", "aria-label": label, style: { "--r": Math.max(0, Math.min(1, rating / 5)) } },
    row(), h("span.stars-fill", row()));
}
