// One search result: where it's from, its title (opens the reader), snippet, and key facets as filter tags.

import { h, icon, plainClick, stars } from "./dom.js";
import { D, fmtNum, HIT_FIELDS, label, money, shownValue, TYPE_FACETS } from "./fields.js";
import { S, urlFor } from "./state.js";
import { setRange, showVariants, toggleValue } from "./search.js";
import { highlight, openDoc, queryTerms } from "./reader.js";

/** Link for a hit or page: meta.url if it's http(s), else derived from the id's source. */
export function hitUrl(d) {
  const u = d.meta?.url;
  if (typeof u === "string" && /^https?:\/\//i.test(u)) return u;
  // Wikipedia dumps: ids are "<lang>wiki:<page id>" (simplewiki, enwiki, dewiki, ...).
  const m = /^([a-z_]+)wiki:/.exec(d.id);
  if (m && d.title) {
    return `https://${m[1].replaceAll("_", "-")}.wikipedia.org/wiki/` + encodeURIComponent(d.title.replaceAll(" ", "_"));
  }
  return null;
}

const langNames = new Intl.DisplayNames(["en"], { type: "language" });

/** "simple.wikipedia.org" -> "Simple English Wikipedia", "de.wikipedia.org" -> "German Wikipedia", else the host. */
export function siteName(host) {
  const m = /^([a-z-]+)\.wikipedia\.org$/.exec(host);
  if (!m) return host;
  if (m[1] === "simple") return "Simple English Wikipedia";
  let lang = m[1];
  try {
    lang = langNames.of(m[1]) ?? m[1];
  } catch { /* not a language code */ }
  return `${lang} Wikipedia`;
}

export function hitView(hit) {
  if (D.layout === "cards") return cardView(hit);
  const url = hitUrl(hit);
  let site;
  let path;
  if (url) {
    const u = new URL(url);
    const host = u.hostname.replace(/^www\./, "");
    site = siteName(host);
    let p = u.pathname;
    try {
      p = decodeURIComponent(p);
    } catch { /* keep it encoded */ }
    path = [host, ...p.split("/").filter(Boolean)].join(" › ");
  } else {
    site = typeof hit.meta?.source === "string" ? hit.meta.source : "Added page";
    path = hit.id;
  }
  site = site.charAt(0).toUpperCase() + site.slice(1);

  // Site badge: an icon for the kinds we know, else the site's initial.
  const badge = h("span.favicon", /wiki/i.test(site) ? icon("book") : !url ? icon("file") : site.charAt(0));
  const original = url && h("a.orig", { href: url, target: "_blank", rel: "noopener", title: `Open on ${site}` }, "original", icon("external"));
  const src = h("div.src", badge, h("span.src-text", h("span.site", site, hit.pinned && pinnedLabel()), h("span.path", path, original && [" · ", original])));

  // The title opens the page in the reader here (its stored text); "original" goes to the source.
  const title = h("a.title", {
    href: urlFor(S.q, S.page, S.fuzzy, hit.id),
    onclick: (e) => {
      if (!plainClick(e)) return; // new tab etc.
      e.preventDefault();
      openDoc(hit.id);
    },
  }, hit.title || hit.id);

  const section = hit.loc?.section;
  const snippet = h("p.snippet",
    typeof section === "string" && section && h("span.section", `${section} — `),
    (hit.snippet ?? []).map(([t, isMatch]) => (isMatch ? h("mark", t) : t)));

  return h("li.hit", src, title, snippet, hitFacets(hit.facets));
}

/** A line of the hit's key facets (its type, then e.g. born / died / occupation), each a filter link. */
function hitFacets(fx) {
  if (!fx || typeof fx !== "object") return null;
  const first = (v) => (Array.isArray(v) ? v[0] : v);
  const type = first(fx.type);
  const tags = [];
  const tag = (text, title, onclick) => tags.push(h("button.tag", { title, onclick }, text));
  if (typeof type === "string") tag(type, `Only ${type} pages`, () => toggleValue("type", type, true));
  const shownFields = new Set(HIT_FIELDS[type] ?? (TYPE_FACETS[type] ?? []).slice(0, 2));
  for (const f of shownFields) {
    const vals = (Array.isArray(fx[f]) ? fx[f] : fx[f] == null ? [] : [fx[f]]).slice(0, f === "occupation" ? 2 : 1);
    for (const v of vals) {
      if (typeof v === "number") {
        const t = `${label(f)} ${fmtNum(f, v)}`;
        tag(t, `Only pages with ${t.toLowerCase()}`, () => setRange(f, v, v));
      } else if (typeof v === "string" && v.length <= 40) {
        tag(shownValue(f, v), `${label(f)}: ${v}`, () => toggleValue(f, v, true));
      }
    }
  }
  // Sorted by a field the line doesn't show: show it too (the value the order goes by).
  const sortField = S.sort?.split(":")[0];
  if (sortField && sortField !== "type" && !shownFields.has(sortField) && fx[sortField] != null) {
    const vals = (Array.isArray(fx[sortField]) ? fx[sortField] : [fx[sortField]]).filter((v) => typeof v === "number");
    if (vals.length) {
      const v = S.sort.endsWith(":desc") ? Math.max(...vals) : Math.min(...vals);
      const t = sortField === S.popularity ? D.popularityTag.replace("{n}", v.toLocaleString()) : `${label(sortField)} ${fmtNum(sortField, v)}`;
      tags.push(h("span.tag.sort-value", t));
    }
  }
  return tags.length ? h("div.hit-facets", tags) : null;
}

/**
 * A result as a card (display layout "cards"): image, brand, title, rating and price. Which meta key holds
 * the image and which facets hold the rest come from the display settings' "card" slots.
 */
function cardView(hit) {
  const c = D.card ?? {};
  const fx = hit.facets && typeof hit.facets === "object" ? hit.facets : {};
  const first = (f) => (f ? (Array.isArray(fx[f]) ? fx[f][0] : fx[f]) : undefined);
  const open = (e) => {
    if (!plainClick(e)) return;
    e.preventDefault();
    openDoc(hit.id);
  };
  const href = urlFor(S.q, S.page, S.fuzzy, hit.id);

  const imgKey = "image" in c ? c.image : "image";
  let media = null;
  if (imgKey) {
    const src = hit.meta?.[imgKey];
    const img = typeof src === "string" && /^https?:\/\//i.test(src)
      ? h("img", { src, alt: "", loading: "lazy", decoding: "async", onerror: (e) => e.target.replaceWith(icon("file", "card-noimg")) })
      : icon("file", "card-noimg");
    // The image repeats the title link, so it is skipped by keyboard and screen readers.
    const pic = h("a.card-img", { href, onclick: open, tabindex: "-1", "aria-hidden": "true" }, img);
    media = h("div.card-media", pic, hit.pinned && pinnedLabel());
  }

  const brand = first(c.brand);
  const brandEl = typeof brand === "string" && brand && h("button.card-brand", {
    title: `Only ${brand}`,
    onclick: () => toggleValue(c.brand, brand, true),
  }, brand);

  const title = h("a.title", { href, onclick: open }, highlight(hit.title || hit.id, queryTerms(S.q), "span"));

  const rating = first(c.rating);
  const reviews = first(c.reviews);
  const ratingEl = typeof rating === "number" && rating > 0 && h("div.card-rating",
    stars(rating),
    h("span.rating-num", rating.toFixed(1)),
    typeof reviews === "number" && h("span.reviews", `(${reviews.toLocaleString()})`));

  const price = first(c.price);
  const priceEl = typeof price === "number" && h("div.card-price", priceParts(price));

  const more = hit.groupTotal > 1 && D.distinct && first(D.distinct);
  const moreN = hit.groupTotal - 1;
  const moreEl = more && h("button.card-variants", {
    title: `Show all ${hit.groupTotal} ${D.distinctNoun[1]} of this style`,
    onclick: () => showVariants(D.distinct, String(more)),
  }, `+${moreN} ${D.distinctNoun[moreN === 1 ? 0 : 1]}`);

  const url = hitUrl(hit);
  const orig = url && h("a.card-orig", { href: url, target: "_blank", rel: "noopener", title: `Open on ${new URL(url).hostname}` },
    new URL(url).hostname.replace(/^www\./, ""), icon("external"));

  return h("li.hit.card", media, h("div.card-body", !media && hit.pinned && pinnedLabel(), brandEl, title, ratingEl, h("div.card-foot", priceEl, moreEl, orig)));
}

/** "$12.99" with the cents small, as price tags print it. */
function priceParts(x) {
  const [whole, cents] = money(x).split(".");
  return cents ? [whole, h("sup", cents)] : whole;
}

/** A result placed by a pin (search.json "pins", or pin= in the request), not by its rank: say so. */
function pinnedLabel() {
  return h("span.pin-label", "Pinned");
}
