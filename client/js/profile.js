// The server's step timings (profile=1, or a click on the speed badge): a timeline of the search on the
// server (each step at its start, the facet thread in its own colour), the round trip, the server's
// memory, a button that times the same search 10 times uncached, and one that copies it all as text.

import { fmtMs, h, put, ui } from "./dom.js";
import { S, writeUrl } from "./state.js";

/** p: { r: the search response (with .profile), roundTripMs, url: the request } or null to hide. */
export function renderProfile(p) {
  if (!p) {
    ui.profile.replaceChildren();
    return;
  }
  const { r, roundTripMs, url } = p;
  const prof = r.profile;
  const total = Math.max(0.001, prof.totalMs, ...prof.steps.map((s) => (s.at ?? 0) + s.ms));
  const hide = h("button.linklike", {
    onclick: () => {
      S.profiling = false;
      writeUrl(false);
      ui.profile.replaceChildren();
    },
  }, "Hide");

  const steps = prof.steps.map((s) => {
    const par = s.step.includes("(overlapped)"); // on another thread, alongside ranking
    const at = s.at ?? 0;
    return h(`li${par ? ".par" : ""}`, { title: `${s.step}: ${fmtMs(s.ms)} ms, from ${fmtMs(at)} ms${s.note ? ` · ${s.note}` : ""}` },
      h("span.profile-ms", fmtMs(s.ms)),
      h("span.profile-lane", h("span.profile-span", { style: { "--at": at / total, "--w": Math.max(s.ms / total, 0.004) } })),
      h("span.profile-step", s.step.replace(" (overlapped)", ""), s.note && h("span.profile-note", s.note)));
  });

  const facts = [
    ["server", `${fmtMs(prof.totalMs)} ms`],
    ["round trip", `${fmtMs(roundTripMs)} ms`],
    ["results", (r.total ?? 0).toLocaleString()],
    ["path", r.path ?? "–"],
  ];
  // Garbage collections stop every thread, so their time lands in whichever step was running.
  if (prof.gcs > 0) facts.push(["GC pause", `${fmtMs(prof.gcPauseMs)} ms`]);
  const mem = h("div.profile-facts.mem", h("span.profile-muted", "server memory …"));
  fetch("/api/stats").then((x) => x.json()).then((st) => {
    const g = st.gc ?? {};
    put(mem, ...[["private", g.privateMB], ["heap", g.heapMB], ["in RAM", g.workingSetMB]]
      .filter(([, v]) => v != null).map(([k, v]) => h("span", h("b", `${Number(v).toLocaleString()} MB`), ` ${k}`)));
  }).catch(() => mem.replaceChildren());

  const runs = h("div.profile-runs");
  const timeRuns = h("button.profile-btn", {
    onclick: async () => {
      timeRuns.disabled = true;
      const u = new URL(url, location.href);
      u.searchParams.set("cache", "0");
      u.searchParams.delete("profile");
      const ms = [];
      for (let i = 0; i < 10; i++) {
        put(runs, h("span.profile-muted", `run ${i + 1} of 10 …`));
        const x = await fetch(u).then((y) => y.json()).catch(() => null);
        if (x?.tookMs != null) ms.push(x.tookMs);
      }
      ms.sort((a, b) => a - b);
      put(runs, ms.length
        ? h("span", `10 runs, cache off: `, h("b", `${fmtMs(ms[Math.floor(ms.length / 2)])} ms`), ` median · ${fmtMs(ms[0])} min · ${fmtMs(ms.at(-1))} max`)
        : h("span.profile-muted", "runs failed"));
      timeRuns.disabled = false;
    },
  }, "Time 10 runs");

  const copy = h("button.profile-btn", {
    onclick: async () => {
      const q = new URL(url, location.href).searchParams;
      const lines = [
        `query: ${q.get("q") || "(none)"}${[...q.getAll("filter"), ...q.getAll("range")].map((f) => `  [${f}]`).join("")}`,
        facts.map(([k, v]) => `${k} ${v}`).join(" · "),
        mem.textContent,
        runs.textContent,
        ...prof.steps.map((s) => `${fmtMs(s.ms).padStart(7)} ms  @${fmtMs(s.at ?? 0).padStart(6)}  ${s.step}${s.note ? `  (${s.note})` : ""}`),
      ].filter(Boolean);
      const ok = await navigator.clipboard.writeText(lines.join("\n")).then(() => true, () => false);
      copy.textContent = ok ? "Copied" : "Copy failed";
      setTimeout(() => (copy.textContent = "Copy"), 1200);
    },
  }, "Copy");

  put(ui.profile,
    h("div.profile-head", h("span.profile-title", `Where ${fmtMs(prof.totalMs)} ms went on the server`), hide),
    h("div.profile-facts", facts.map(([k, v]) => (k === "path" || k === "GC pause" ? h("span", `${k} `, h("b", v)) : h("span", h("b", v), ` ${k}`))), r.cached && h("span.profile-tag", "from cache")),
    mem,
    h("div.profile-axis", h("span"), h("span.profile-axis-lane", h("span", "0"), h("span", `${fmtMs(total)} ms`)), h("span")),
    h("ol.profile-steps", steps),
    h("div.profile-legend", h("span.k.main", "main thread"), h("span.k.par", "facet thread, alongside")),
    h("div.profile-actions", timeRuns, copy),
    runs);
}
