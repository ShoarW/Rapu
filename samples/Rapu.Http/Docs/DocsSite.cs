using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rapu.Http;

/// <summary>
/// The docs (a folder of Markdown pages, docs/ in this repository) as a website at /docs: each page rendered to HTML
/// (Markdown.cs) inside a shared frame (header, sidebar, "On this page", previous / next), and a search over them run
/// by Rapu itself, from an index kept in memory. The sidebar's order and groups come from _sidebar.md:
/// "## Group" lines and "- [Title](page.md)" items. Pages, the sidebar and the search index follow edits to the
/// files (a page is rendered again when its file changes; search notices within two seconds), so the docs can be
/// written with the server running. Map it with app.MapRapuDocs(new DocsSite("docs")).
/// </summary>
public sealed partial class DocsSite : IDisposable
{
    public const string SidebarFile = "_sidebar.md";
    public const string HomePage = "README";

    readonly Lock gate = new();
    readonly Dictionary<string, (long Stamp, Markdown.Result Page)> rendered = new(StringComparer.OrdinalIgnoreCase);
    (long Stamp, List<NavItem> Items)? nav;
    SearchState? search;
    long searchChecked;

    public DocsSite(string dir) => Directory = Path.GetFullPath(dir);

    /// <summary>The folder of .md pages.</summary>
    public string Directory { get; }

    sealed record NavItem(string Slug, string Title, string Group);

    sealed record Place(string Url, string Page, string Heading);

    sealed record SearchState(long Stamp, RapuEngine Engine, Dictionary<string, Place> Places);

    [GeneratedRegex(@"^([A-Za-z0-9_-]+)\.md(#.*)?$")]
    private static partial Regex MdLinkRe();

    [GeneratedRegex(@"^([A-Za-z0-9_-]+)\.html(#.*)?$")]
    private static partial Regex HtmlLinkRe();

    [GeneratedRegex(@"^\s*[-*]\s+\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex NavItemRe();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+$")]
    private static partial Regex SlugRe();

    /// <summary>A page's route: "/docs" for README, "/docs/&lt;name&gt;" for the rest.</summary>
    public static string Url(string slug) => slug.Equals(HomePage, StringComparison.OrdinalIgnoreCase) ? "/docs" : "/docs/" + slug;

    /// <summary>Links as written in the Markdown (page.md#part, so they work on GitHub too) to the site's routes.</summary>
    static string Route(string target)
    {
        if (MdLinkRe().Match(target) is { Success: true } m) return Url(m.Groups[1].Value) + m.Groups[2].Value;
        if (HtmlLinkRe().IsMatch(target)) return "/docs/" + target;
        return target;
    }

    string? PathOf(string slug)
    {
        if (!SlugRe().IsMatch(slug) || slug.StartsWith('_')) return null;
        string f = Path.Combine(Directory, slug + ".md");
        return File.Exists(f) ? f : null;
    }

    Markdown.Result? Load(string slug)
    {
        string? f = PathOf(slug);
        if (f == null) return null;
        long stamp = File.GetLastWriteTimeUtc(f).Ticks;
        lock (gate)
            if (rendered.TryGetValue(slug, out var c) && c.Stamp == stamp)
                return c.Page;
        var page = Markdown.Render(File.ReadAllText(f), Route);
        lock (gate) rendered[slug] = (stamp, page);
        return page;
    }

    List<NavItem> Nav()
    {
        string f = Path.Combine(Directory, SidebarFile);
        long stamp = File.Exists(f) ? File.GetLastWriteTimeUtc(f).Ticks : 0;
        lock (gate)
            if (nav is { } n && n.Stamp == stamp)
                return n.Items;
        var items = new List<NavItem>();
        string group = "";
        if (stamp != 0)
            foreach (string line in File.ReadLines(f))
            {
                if (line.StartsWith("## ")) group = line[3..].Trim();
                else if (NavItemRe().Match(line) is { Success: true } m && MdLinkRe().Match(m.Groups[2].Value) is { Success: true } l)
                    items.Add(new NavItem(l.Groups[1].Value, m.Groups[1].Value.Trim(), group));
            }
        if (items.Count == 0) // no sidebar: every page, README first
            items = System.IO.Directory.GetFiles(Directory, "*.md")
                .Select(p => Path.GetFileNameWithoutExtension(p)).Where(s => !s.StartsWith('_'))
                .OrderBy(s => s.Equals(HomePage, StringComparison.OrdinalIgnoreCase) ? "" : s, StringComparer.OrdinalIgnoreCase)
                .Select(s => new NavItem(s, s, "")).ToList();
        lock (gate) nav = (stamp, items);
        return items;
    }

    static ApiResponse Text(int status, string text, string type) => new(status, default, Encoding.UTF8.GetBytes(text), type);

    /// <summary>GET /docs/{slug}: the page in the site's frame, or a 404 page.</summary>
    public ApiResponse Page(string slug)
    {
        var items = Nav();
        var page = Load(slug);
        if (page == null)
            return Text(404, Frame("Not found", items, null,
                "<h1>Page not found</h1><p>There is no page here. Try the search, or start from the <a href=\"/docs\">introduction</a>.</p>", [], ""),
                "text/html; charset=utf-8");
        int at = items.FindIndex(n => n.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
        var html = new StringBuilder(page.Html.Length + 1024);
        if (at >= 0 && items[at].Group.Length > 0) html.Append($"<p class=\"crumb\">{Esc(items[at].Group)}</p>\n");
        html.Append(page.Html);
        if (at >= 0)
        {
            html.Append("<nav class=\"pager\" aria-label=\"Previous and next page\">");
            if (at > 0) html.Append($"<a class=\"prev\" href=\"{Url(items[at - 1].Slug)}\"><small>Previous</small><b>{Esc(items[at - 1].Title)}</b></a>");
            if (at + 1 < items.Count) html.Append($"<a class=\"next\" href=\"{Url(items[at + 1].Slug)}\"><small>Next</small><b>{Esc(items[at + 1].Title)}</b></a>");
            html.Append("</nav>\n");
        }
        html.Append($"<p class=\"foot\"><a href=\"/docs/{Esc(slug)}.md\">View this page as Markdown</a></p>\n");
        string description = page.Sections.FirstOrDefault(s => s.Id.Length == 0)?.Text ?? "";
        if (description.Length > 200) description = description[..description.LastIndexOf(' ', 200)] + "…";
        return Text(200, Frame(page.Title, items, at >= 0 ? items[at].Slug : null, html.ToString(), page.Headings, description), "text/html; charset=utf-8");
    }

    /// <summary>GET /docs/{slug}.md: the page's Markdown as written.</summary>
    public ApiResponse Source(string slug) =>
        PathOf(slug) is { } f ? Text(200, File.ReadAllText(f), "text/markdown; charset=utf-8") : Text(404, "not found\n", "text/plain; charset=utf-8");

    static string Esc(string s) => System.Net.WebUtility.HtmlEncode(s);

    const string LogoSvg = "<svg viewBox=\"3.4 5.4 23.2 21.2\" aria-hidden=\"true\"><path d=\"M5.5 7.5 14 16l-8.5 8.5M16 7.5 24.5 16 16 24.5\"/></svg>";
    const string SearchSvg = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><circle cx=\"10.5\" cy=\"10.5\" r=\"6.5\"/><path d=\"m15.5 15.5 5 5\"/></svg>";
    const string MenuSvg = "<svg viewBox=\"0 0 24 24\" aria-hidden=\"true\"><path d=\"M4 7h16M4 12h16M4 17h16\"/></svg>";

    static string Frame(string title, List<NavItem> items, string? current, string body, List<Markdown.Heading> headings, string description)
    {
        var side = new StringBuilder();
        string? group = null;
        foreach (var n in items)
        {
            if (n.Group != group)
            {
                if (group != null) side.Append("</ul>");
                if (n.Group.Length > 0) side.Append($"<h4>{Esc(n.Group)}</h4>");
                side.Append("<ul>");
                group = n.Group;
            }
            bool on = n.Slug.Equals(current, StringComparison.OrdinalIgnoreCase);
            side.Append($"<li><a href=\"{Url(n.Slug)}\"{(on ? " aria-current=\"page\"" : "")}>{Esc(n.Title)}</a></li>");
        }
        if (group != null) side.Append("</ul>");
        var toc = new StringBuilder();
        if (headings.Count >= 2)
        {
            toc.Append("<h5>On this page</h5><ul>");
            foreach (var h in headings)
                toc.Append($"<li><a href=\"#{Esc(h.Id)}\"{(h.Level == 3 ? " class=\"sub\"" : "")}>{Esc(h.Text)}</a></li>");
            toc.Append("</ul>");
        }
        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{Esc(title)}} · Rapu docs</title>
            <meta name="description" content="{{Esc(description)}}">
            <link rel="icon" href="/docs/assets/favicon.svg">
            <link rel="preload" href="/docs/assets/asap-latin.woff2" as="font" type="font/woff2" crossorigin>
            <link rel="stylesheet" href="/docs/assets/docs.css">
            <script>try{document.documentElement.dataset.theme=localStorage.getItem("fsdocs-theme")||(matchMedia("(prefers-color-scheme: dark)").matches?"dark":"light")}catch{}</script>
            </head>
            <body>
            <header class="top">
            <button class="icon-btn menu-btn" aria-label="Menu">{{MenuSvg}}</button>
            <a class="logo" href="/docs">{{LogoSvg}}<span><b>rapu</b></span><span class="tag">docs</span></a>
            <div class="grow"></div>
            <nav class="top-links"><a href="/docs/hosting">Hosting</a><a href="/docs/search">Search</a><a href="/docs/ranking">Ranking</a><a href="/docs/library-api">API</a></nav>
            <button class="search-btn" aria-label="Search the docs">{{SearchSvg}}<span>Search</span><kbd>Ctrl K</kbd></button>
            <button class="icon-btn theme-btn" aria-label="Switch between light and dark"></button>
            </header>
            <div class="layout">
            <nav class="sidebar" aria-label="Documentation">{{side}}</nav>
            <main class="doc">
            {{body}}
            </main>
            <aside class="toc">{{toc}}</aside>
            </div>
            <script src="/docs/assets/docs.js"></script>
            </body>
            </html>
            """;
    }

    // ------------------------------------------------------------------------------------------------- search

    /// <summary>
    /// The docs as a Rapu index in memory: one doc per section (a page's text under each #, ## and ###
    /// heading), titled with its heading, its text in chunks of about 120 words. Built again when a page changes.
    /// </summary>
    SearchState Index()
    {
        long now = Environment.TickCount64;
        lock (gate)
        {
            if (search != null && now - searchChecked < 2000) return search;
            searchChecked = now;
            long stamp = 17;
            foreach (string f in System.IO.Directory.GetFiles(Directory, "*.md"))
                stamp = stamp * 31 + File.GetLastWriteTimeUtc(f).Ticks + f.Length;
            if (search != null && search.Stamp == stamp) return search;

            var places = new Dictionary<string, Place>();
            var storage = new MemoryStorage("docs");
            using (var ingest = Ingest.Create(storage, new Ingest.Options { Reorder = false }))
            {
                foreach (var n in Nav())
                {
                    if (Load(n.Slug) is not { } page) continue;
                    foreach (var s in page.Sections)
                    {
                        string id = s.Id.Length == 0 ? n.Slug : n.Slug + "#" + s.Id;
                        if (!places.TryAdd(id, new Place(Url(n.Slug) + (s.Id.Length == 0 ? "" : "#" + s.Id), page.Title, s.Heading))) continue;
                        var doc = new DocInput { Id = id, Title = s.Id.Length == 0 ? page.Title : s.Heading };
                        var words = (s.Text.Length > 0 ? s.Text : s.Heading).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        for (int k = 0; k < words.Length; k += 120) doc.Chunks.Add((string.Join(' ', words.Skip(k).Take(120)), null));
                        ingest.Add(doc);
                    }
                }
                ingest.Complete();
            }
            var old = search;
            search = new SearchState(stamp, RapuEngine.Open(storage, new RapuEngine.Options { ReadOnly = true }), places);
            // Searches still running on the old index finish first.
            if (old != null) _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => old.Engine.Dispose());
            return search;
        }
    }

    /// <summary>GET /docs/search?q=: {"ms", "hits": [{"url", "page", "heading", "snippet": [[text, isMatch], ...]}]}.</summary>
    public async Task<ApiResponse> SearchAsync(string? query, CancellationToken cancel)
    {
        string q = (query ?? "").Trim();
        if (q.Length > 200) q = q[..200];
        var state = Index();
        long t0 = Stopwatch.GetTimestamp();
        var hits = q.Length == 0 ? [] : await state.Engine.ReadAsync(ix =>
        {
            var r = ix.Search(q, new SearchOptions { Limit = 12, Cancel = cancel });
            var snippets = SearchIndex.MakeSnippets(r.Hits, r, 28);
            return r.Hits.Select((h, i) => (h.Id, snippets[i].Parts)).ToList();
        }, cancel);
        double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        var buf = new ArrayBufferWriter<byte>(4096);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteNumber("ms", Math.Round(ms, 3));
            w.WriteStartArray("hits");
            foreach (var (id, parts) in hits)
            {
                if (!state.Places.TryGetValue(id, out var p)) continue;
                w.WriteStartObject();
                w.WriteString("url", p.Url);
                w.WriteString("page", p.Page);
                w.WriteString("heading", p.Heading);
                w.WriteStartArray("snippet");
                foreach (var (text, match) in parts)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(text);
                    w.WriteBooleanValue(match);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory);
    }

    // ------------------------------------------------------------------------------------------------- checks

    /// <summary>
    /// What is wrong with the docs: sidebar entries without a page, pages missing from the sidebar, and links to a
    /// page or a heading (page.md#id, #id) that doesn't exist. Empty when all is well.
    /// </summary>
    public List<string> Problems()
    {
        var problems = new List<string>();
        var items = Nav();
        var files = System.IO.Directory.GetFiles(Directory, "*.md").Select(p => Path.GetFileNameWithoutExtension(p)!)
            .Where(s => !s.StartsWith('_')).ToList();
        foreach (var n in items)
            if (PathOf(n.Slug) == null) problems.Add($"{SidebarFile}: {n.Slug}.md does not exist");
        foreach (string f in files)
            if (!items.Any(n => n.Slug.Equals(f, StringComparison.OrdinalIgnoreCase))) problems.Add($"{f}.md is not in {SidebarFile}");
        foreach (string f in files)
        {
            var page = Load(f)!;
            foreach (string target in page.Links)
            {
                string file = f, anchor;
                if (target.StartsWith('#')) anchor = target[1..];
                else if (MdLinkRe().Match(target) is { Success: true } m)
                {
                    file = m.Groups[1].Value;
                    anchor = m.Groups[2].Success ? m.Groups[2].Value[1..] : "";
                }
                else if (HtmlLinkRe().Match(target) is { Success: true } h)
                {
                    if (!File.Exists(Path.Combine(Directory, target.Split('#')[0]))) problems.Add($"{f}.md: {target}: no such file");
                    continue;
                }
                else
                {
                    if (!target.Contains("://") && !target.StartsWith('/') && !target.StartsWith("mailto:")) problems.Add($"{f}.md: {target}: not a page link");
                    continue;
                }
                var to = Load(file);
                if (to == null) problems.Add($"{f}.md: {target}: no page {file}.md");
                else if (anchor.Length > 0 && !to.Ids.Contains(anchor)) problems.Add($"{f}.md: {target}: no heading #{anchor} in {file}.md");
            }
        }
        return problems;
    }

    public void Dispose()
    {
        lock (gate)
        {
            search?.Engine.Dispose();
            search = null;
        }
    }
}
