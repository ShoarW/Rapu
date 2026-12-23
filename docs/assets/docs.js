// Rapu docs: the page arrives rendered (DocsSite.cs in samples/Rapu.Http renders docs/*.md). This adds
// what needs a browser: highlighted code with a copy button and tabs, the light / dark switch, the menu on small
// screens, "On this page" following the scroll, and the search dialog, which asks /docs/search (Rapu, over
// an index of these pages).
"use strict";

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const esc = s => s.replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" })[c]);

const SUN = '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="4"/><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/></svg>';
const MOON = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M20 14.5A8 8 0 0 1 9.5 4a8 8 0 1 0 10.5 10.5Z"/></svg>';
const GLASS = '<svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="10.5" cy="10.5" r="6.5"/><path d="m15.5 15.5 5 5"/></svg>';

// ---------------------------------------------------------------- header and sidebar

function chrome() {
  const themeBtn = $(".theme-btn");
  const dark = () => document.documentElement.dataset.theme === "dark";
  const paint = () => (themeBtn.innerHTML = dark() ? SUN : MOON);
  paint();
  themeBtn.onclick = () => {
    const t = dark() ? "light" : "dark";
    document.documentElement.dataset.theme = t;
    try { localStorage.setItem("fsdocs-theme", t); } catch {}
    paint();
  };
  $(".menu-btn").onclick = () => document.body.classList.toggle("nav-open");
  document.addEventListener("click", e => {
    if (document.body.classList.contains("nav-open") && !e.target.closest(".sidebar, .menu-btn")) document.body.classList.remove("nav-open");
  });
  $(".search-btn").onclick = openSearch;
  const nav = $(".sidebar"), cur = $('[aria-current="page"]', nav);
  if (cur && cur.offsetTop > nav.clientHeight - 60) nav.scrollTop = cur.offsetTop - nav.clientHeight / 3;
}

// ---------------------------------------------------------------- "On this page"

function scrollSpy() {
  const links = $$(".toc a");
  if (!links.length) return;
  const hs = links.map(a => document.getElementById(decodeURIComponent(a.hash.slice(1))));
  const spy = () => {
    let on = 0;
    hs.forEach((h, i) => { if (h && h.getBoundingClientRect().top < 120) on = i; });
    if (innerHeight + scrollY >= document.documentElement.scrollHeight - 4) on = hs.length - 1;
    links.forEach((a, i) => a.classList.toggle("on", i === on));
  };
  addEventListener("scroll", spy, { passive: true });
  spy();
}

// ---------------------------------------------------------------- code blocks

const LANGS = {
  csharp: {
    label: "C#",
    re: /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|("""[\s\S]*?"""|\$?@?"(?:[^"\\\n]|\\.|"")*"|'(?:[^'\\\n]|\\.)')|\b(using|var|new|public|private|internal|sealed|static|class|record|struct|interface|return|if|else|foreach|for|in|await|async|true|false|null|void|string|int|long|double|bool|float|nint|readonly|override|get|set|init|this|out|ref|params|throw|try|catch|finally|when|is|not|and|or|namespace|default|required|lock|yield|typeof|nameof)\b|\b(\d[\d_]*(?:\.\d+)?[dfmL]?)\b|\b([A-Z][A-Za-z0-9]*)\b/g,
    cls: ["t-c", "t-s", "t-k", "t-n", "t-t"],
  },
  json: {
    label: "JSON",
    re: /("(?:[^"\\\n]|\\.)*"(?=\s*:))|("(?:[^"\\\n]|\\.)*")|\b(true|false|null)\b|(-?\b\d+(?:\.\d+)?(?:e[+-]?\d+)?\b)|(\/\/[^\n]*)/g,
    cls: ["t-p", "t-s", "t-k", "t-n", "t-c"],
  },
  sh: {
    label: "Shell",
    re: /((?:^|(?<=\s))#[^\n]*)|("(?:[^"\\\n]|\\.)*"|'[^'\n]*')|((?:^|(?<=\s))--?[a-zA-Z][\w-]*)|((?:^|(?<=\n))\s*(?:DocSearch(?:\.exe)?|dotnet\/publish\/DocSearch\.exe|dotnet|curl|cd|cp|git)\b)/g,
    cls: ["t-c", "t-s", "t-p", "t-k"],
  },
  http: { label: "HTTP", re: null },
  text: { label: "", re: null },
};

function highlight(text, lang) {
  const L = LANGS[lang];
  if (!L || !L.re) return esc(text);
  let out = "", last = 0, m;
  L.re.lastIndex = 0;
  while ((m = L.re.exec(text))) {
    if (m[0].length === 0) { L.re.lastIndex++; continue; }
    out += esc(text.slice(last, m.index));
    const g = m.findIndex((v, i) => i > 0 && v !== undefined);
    out += `<span class="${L.cls[g - 1]}">${esc(m[0])}</span>`;
    last = m.index + m[0].length;
  }
  return out + esc(text.slice(last));
}

function codeBlock(pres) {
  const box = document.createElement("div");
  box.className = "code";
  const bar = document.createElement("div");
  bar.className = "bar";
  pres[0].before(box);
  box.append(bar, ...pres);
  for (const pre of pres) pre.innerHTML = `<code>${highlight(pre.textContent, pre.dataset.lang || "text")}</code>`;
  const copy = document.createElement("button");
  copy.textContent = "Copy";
  copy.onclick = () => {
    const shown = pres.find(p => !p.hidden);
    navigator.clipboard?.writeText(shown.textContent).then(() => {
      copy.textContent = "Copied";
      setTimeout(() => (copy.textContent = "Copy"), 1400);
    });
  };
  if (pres.length > 1) {
    const tabs = document.createElement("div");
    tabs.className = "tabs";
    tabs.setAttribute("role", "tablist");
    const pick = name => {
      pres.forEach(p => (p.hidden = p.dataset.tab !== name));
      $$(".tab", tabs).forEach(b => b.setAttribute("aria-selected", b.textContent === name));
    };
    for (const p of pres) {
      const b = document.createElement("button");
      b.className = "tab";
      b.setAttribute("role", "tab");
      b.textContent = p.dataset.tab;
      // One choice for the whole site: picking "HTTP" here shows HTTP wherever a block offers it.
      b.onclick = () => {
        try { localStorage.setItem("fsdocs-tab", b.textContent); } catch {}
        $$(".code").forEach(c => c._pick?.(b.textContent));
      };
      tabs.append(b);
    }
    box._pick = name => { if (pres.some(p => p.dataset.tab === name)) pick(name); };
    let saved = null;
    try { saved = localStorage.getItem("fsdocs-tab"); } catch {}
    pick(pres.some(p => p.dataset.tab === saved) ? saved : pres[0].dataset.tab);
    bar.append(tabs);
  } else {
    const label = document.createElement("span");
    label.className = "label";
    label.textContent = pres[0].dataset.title || LANGS[pres[0].dataset.lang || "text"]?.label || "";
    bar.append(label);
  }
  bar.append(copy);
}

function code() {
  for (const group of $$(".doc .tabbed")) {
    codeBlock($$(":scope > pre", group));
    group.replaceWith(...group.childNodes);
  }
  for (const pre of $$(".doc pre")) if (!pre.closest(".code")) codeBlock([pre]);
}

// ---------------------------------------------------------------- search

let dlg = null;

function openSearch() {
  if (!dlg) {
    dlg = document.createElement("dialog");
    dlg.className = "search-dlg";
    dlg.innerHTML = `<form method="dialog">${GLASS}<input type="search" placeholder="Search the docs" aria-label="Search the docs" autocomplete="off" spellcheck="false"><kbd>Esc</kbd></form><ul class="results" role="listbox"></ul><p class="took"></p>`;
    document.body.append(dlg);
    const input = $("input", dlg), list = $(".results", dlg), took = $(".took", dlg);
    let sel = 0, pending = null, seq = 0;
    const select = i => {
      const items = $$("li[data-href]", list);
      if (!items.length) return;
      sel = (i + items.length) % items.length;
      items.forEach((li, j) => li.setAttribute("aria-selected", j === sel));
      items[sel].scrollIntoView({ block: "nearest" });
    };
    const show = (q, res) => {
      const hits = res?.hits ?? [];
      list.innerHTML = !q ? `<li class="empty">Pages, sections, options and parameters</li>`
        : !res ? `<li class="empty">Search isn't available</li>`
        : !hits.length ? `<li class="empty">Nothing found for “${esc(q)}”</li>`
        : hits.map(h => `<li data-href="${esc(h.url)}"><a href="${esc(h.url)}"><span class="pg">${esc(h.page)}</span><span class="hd">${esc(h.heading)}</span><span class="tx">${h.snippet.map(([t, m]) => m ? `<mark>${esc(t)}</mark>` : esc(t)).join("")}</span></a></li>`).join("");
      took.textContent = res && q ? `${hits.length} result${hits.length === 1 ? "" : "s"} in ${res.ms} ms, searched by Rapu` : "";
      select(0);
    };
    input.oninput = () => {
      const q = input.value.trim(), my = ++seq;
      pending?.abort();
      if (!q) return show("", null);
      pending = new AbortController();
      fetch(`/docs/search?q=${encodeURIComponent(q)}`, { signal: pending.signal })
        .then(r => r.json())
        .then(res => { if (my === seq) show(q, res); })
        .catch(e => { if (e.name !== "AbortError" && my === seq) show(q, null); });
    };
    input.onkeydown = e => {
      if (e.key === "ArrowDown") { e.preventDefault(); select(sel + 1); }
      else if (e.key === "ArrowUp") { e.preventDefault(); select(sel - 1); }
      else if (e.key === "Enter") {
        e.preventDefault();
        const li = $$("li[data-href]", list)[sel];
        if (li) go(li.dataset.href);
      }
    };
    list.onclick = e => {
      const li = e.target.closest("li[data-href]");
      if (li) { e.preventDefault(); go(li.dataset.href); }
    };
    dlg.onclick = e => { if (e.target === dlg) dlg.close(); };
  }
  dlg.showModal();
  const input = $("input", dlg);
  input.select();
  input.oninput();
}

function go(href) {
  dlg.close();
  const url = new URL(href, location.href);
  if (url.pathname === location.pathname && url.hash) {
    history.pushState(null, "", url.hash);
    document.getElementById(decodeURIComponent(url.hash.slice(1)))?.scrollIntoView();
  } else location.href = href;
}

document.addEventListener("keydown", e => {
  if ((e.key === "k" && (e.ctrlKey || e.metaKey)) || (e.key === "/" && !/INPUT|TEXTAREA/.test(document.activeElement?.tagName))) {
    e.preventDefault();
    openSearch();
  }
});

chrome();
code();
scrollSpy();
