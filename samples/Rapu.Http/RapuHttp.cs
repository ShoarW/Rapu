using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Rapu.Http;

/// <summary>
/// Sample host: Rapu behind ASP.NET Core. Api/SearchApi and Api/CatalogApi build the JSON API on the
/// library's public calls; this file maps routes onto them and writes the bytes they return. To put the engine
/// in your own ASP.NET app:
///
///   using var engine = RapuEngine.Open("data/index");
///   app.MapRapu(new SearchApi(engine));
///
/// Another framework can use Api/ the same way with its own routing (hand SearchApi the request's parameters,
/// send back ApiResponse.Status and its two byte ranges), or call Engine.ReadAsync directly.
/// </summary>
public static partial class RapuHttp
{
    static async Task Send(HttpContext ctx, ApiResponse r)
    {
        ctx.Response.StatusCode = r.Status;
        if (r.Length == 0) return;
        ctx.Response.ContentType = r.ContentType;
        ctx.Response.ContentLength = r.Length;
        if (r.Head.Length > 0) await ctx.Response.Body.WriteAsync(r.Head);
        await ctx.Response.Body.WriteAsync(r.Body);
    }

    static async Task<string> Body(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        return await reader.ReadToEndAsync(ctx.RequestAborted);
    }

    /// <summary>The JSON API of one index (docs/demo.md) under /api.</summary>
    public static IEndpointRouteBuilder MapRapu(this IEndpointRouteBuilder app, SearchApi api)
    {
        MapIndex(app, "/api", _ => api, _ => "/api");
        return app;
    }

    /// <summary>
    /// Named indexes (docs/demo.md#catalog-routes-serve-root---catalog): /api/indexes to list, create, drop and rebuild them, and the
    /// whole one-index API again under /api/indexes/{index} (/api/indexes/products/search, .../docs, .../columns).
    /// </summary>
    public static IEndpointRouteBuilder MapRapuCatalog(this IEndpointRouteBuilder app, CatalogApi catalog)
    {
        static string Name(HttpContext ctx) => (string)ctx.Request.RouteValues["index"]!;
        app.MapGet("/api/indexes", (RequestDelegate)(ctx => Send(ctx, catalog.List())));
        app.MapPut("/api/indexes/{index}", (RequestDelegate)(async ctx => await Send(ctx, catalog.Create(Name(ctx), await Body(ctx)))));
        app.MapDelete("/api/indexes/{index}", (RequestDelegate)(ctx => Send(ctx, catalog.Drop(Name(ctx)))));
        // An ingest: begin, send docs in as many requests as it takes, complete. Searches see the result at complete.
        app.MapPost("/api/indexes/{index}/ingest", (RequestDelegate)(async ctx => await Send(ctx, catalog.Begin(Name(ctx), await Body(ctx)))));
        app.MapGet("/api/indexes/{index}/ingest", (RequestDelegate)(ctx => Send(ctx, catalog.Progress(Name(ctx)))));
        app.MapPost("/api/indexes/{index}/ingest/docs", (RequestDelegate)(async ctx => await Send(ctx, catalog.AddDocs(Name(ctx), await Body(ctx)))));
        app.MapPost("/api/indexes/{index}/ingest/complete", (RequestDelegate)(ctx => Send(ctx, catalog.Complete(Name(ctx)))));
        app.MapDelete("/api/indexes/{index}/ingest", (RequestDelegate)(ctx => Send(ctx, catalog.Abort(Name(ctx)))));
        MapIndex(app, "/api/indexes/{index}", ctx => catalog.Api(Name(ctx)), ctx => "/api/indexes/" + Name(ctx),
            ctx => Send(ctx, catalog.NotFound(Name(ctx))));
        return app;
    }

    /// <summary>
    /// One index's routes under `prefix`. `find` gives the index a request is for (null: `missing` answers);
    /// `path` is the prefix as it appears in that request's URL.
    /// </summary>
    static void MapIndex(IEndpointRouteBuilder app, string prefix, Func<HttpContext, SearchApi?> find, Func<HttpContext, string> path,
        RequestDelegate? missing = null)
    {
        RequestDelegate On(Func<HttpContext, SearchApi, Task> run) => ctx =>
            find(ctx) is { } api ? run(ctx, api) : missing!(ctx);

        static async Task Search(HttpContext ctx, SearchApi api, Func<string, IEnumerable<string?>> query, string? raw)
        {
            ApiResponse r;
            try
            {
                r = await api.SearchAsync(query, raw, ctx.RequestAborted);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return; // the client moved on (e.g. typed the next letter)
            }
            await Send(ctx, r);
        }
        app.MapGet(prefix + "/search", On((ctx, api) => Search(ctx, api, name => ctx.Request.Query[name], ctx.Request.QueryString.Value)));
        // POST: the same parameters in the body (name=value&..., as in a query string), added to any in the URL. For
        // requests too long for a URL (a shopper's whole profile in prefer=), and to keep them out of logs.
        app.MapPost(prefix + "/search", On(async (ctx, api) =>
        {
            string body = await Body(ctx);
            var form = QueryHelpers.ParseQuery(body);
            var url = ctx.Request.Query;
            await Search(ctx, api, name => url[name].Concat(form.TryGetValue(name, out var v) ? v : default(StringValues)),
                $"{ctx.Request.QueryString.Value}&{body}");
        }));
        app.MapGet(prefix + "/fields", On((ctx, api) => Send(ctx, api.Fields())));
        app.MapGet(prefix + "/doc", On((ctx, api) => Send(ctx, api.Doc(ctx.Request.Query["id"]))));
        app.MapGet(prefix + "/config", On((ctx, api) => Send(ctx, api.Config())));
        app.MapGet(prefix + "/stats", On((ctx, api) => Send(ctx, api.Stats())));
        // Writes: searchable as soon as the request returns.
        app.MapPost(prefix + "/docs", On(async (ctx, api) => await Send(ctx, api.AddDocs(await Body(ctx)))));
        // The id is decoded once, from the path as sent: the route value arrives already decoded except for "%2F",
        // so decoding that again would turn an id holding a literal "%41" into another id.
        app.MapDelete(prefix + "/docs/{**id}", On((ctx, api) =>
        {
            string raw = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
            int qm = raw.IndexOf('?');
            if (qm >= 0) raw = raw[..qm];
            string pre = path(ctx) + "/docs/";
            int at = raw.IndexOf(pre, StringComparison.OrdinalIgnoreCase);
            return Send(ctx, api.Delete(at >= 0 ? Uri.UnescapeDataString(raw[(at + pre.Length)..]) : ""));
        }));
        app.MapPost(prefix + "/commit", On((ctx, api) => Send(ctx, api.Commit())));

        // Columns: numbers per doc kept beside the index. PUT replaces one, POST lays values over it.
        static string Column(HttpContext ctx) => (string)ctx.Request.RouteValues["name"]!;
        app.MapGet(prefix + "/columns", On((ctx, api) => Send(ctx, api.Columns())));
        app.MapPut(prefix + "/columns/{name}", On(async (ctx, api) => await Send(ctx, api.SetColumn(Column(ctx), await Body(ctx), merge: false))));
        app.MapPost(prefix + "/columns/{name}", On(async (ctx, api) => await Send(ctx, api.SetColumn(Column(ctx), await Body(ctx), merge: true))));
        app.MapDelete(prefix + "/columns/{name}", On((ctx, api) => Send(ctx, api.DropColumn(Column(ctx)))));
    }

    [GeneratedRegex(@"^[a-z0-9-]+\.(?:css|js|svg|woff2)$")]
    private static partial Regex DocsAssetName();

    /// <summary>
    /// The docs site (Docs/DocsSite.cs) at /docs: the Markdown pages of `docs` rendered in a frame, /docs/{page}.md for
    /// a page's source, /docs/search?q= (the docs searched by Rapu), and docs/assets/ (style, script, icon, fonts).
    /// </summary>
    public static IEndpointRouteBuilder MapRapuDocs(this IEndpointRouteBuilder app, DocsSite docs)
    {
        static Task Page(HttpContext ctx, ApiResponse r)
        {
            ctx.Response.Headers.CacheControl = "no-cache";
            return Send(ctx, r);
        }
        app.MapGet("/docs", (RequestDelegate)(ctx => Page(ctx, docs.Page(DocsSite.HomePage)))); // also matches "/docs/"
        app.MapGet("/docs/search", (RequestDelegate)(async ctx =>
        {
            // Without ?q=, render the search.md page instead of the JSON search endpoint.
            if (!ctx.Request.Query.ContainsKey("q"))
            {
                await Page(ctx, docs.Page("search"));
                return;
            }
            try
            {
                await Send(ctx, await docs.SearchAsync(ctx.Request.Query["q"], ctx.RequestAborted));
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
            }
        }));
        string assets = Path.Combine(docs.Directory, "assets");
        app.MapGet("/docs/assets/{name}", (RequestDelegate)(ctx =>
        {
            if (ctx.Request.RouteValues["name"] is not string name || !DocsAssetName().IsMatch(name)) return Results.NotFound().ExecuteAsync(ctx);
            string full = Path.Combine(assets, name);
            if (!File.Exists(full)) return Results.NotFound().ExecuteAsync(ctx);
            string type = name.EndsWith(".css") ? "text/css" : name.EndsWith(".js") ? "text/javascript"
                : name.EndsWith(".woff2") ? "font/woff2" : "image/svg+xml";
            // Fonts never change under one name; the rest is checked on each load.
            ctx.Response.Headers.CacheControl = type == "font/woff2" ? "public, max-age=604800" : "no-cache";
            return Results.File(full, type, lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(full))).ExecuteAsync(ctx);
        }));
        app.MapGet("/docs/{page}", (RequestDelegate)(ctx =>
        {
            string page = (string)ctx.Request.RouteValues["page"]!;
            if (page.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return Page(ctx, docs.Source(page[..^3]));
            // Other pages kept in the folder as HTML (docs/how-rapu-works.html).
            if (page.EndsWith(".html", StringComparison.OrdinalIgnoreCase) && DocsAssetName().IsMatch(page[..^5] + ".js"))
            {
                string full = Path.Combine(docs.Directory, page);
                return File.Exists(full) ? Results.File(full, "text/html; charset=utf-8").ExecuteAsync(ctx) : Results.NotFound().ExecuteAsync(ctx);
            }
            return Page(ctx, docs.Page(page));
        }));
        return app;
    }

    [GeneratedRegex("^[a-z0-9-]+\\.js$")]
    private static partial Regex ModuleName();

    /// <summary>The web UI (client/: plain HTML, CSS and JS) at "/".</summary>
    public static IEndpointRouteBuilder MapRapuUi(this IEndpointRouteBuilder app, string clientDir)
    {
        var statics = new Dictionary<string, (string File, string Type)>
        {
            ["/"] = ("index.html", "text/html; charset=utf-8"),
            ["/app.js"] = ("app.js", "text/javascript"),
            ["/style.css"] = ("style.css", "text/css"),
            ["/favicon.svg"] = ("favicon.svg", "image/svg+xml"),
            ["/logo.svg"] = ("logo.svg", "image/svg+xml"),
            ["/fonts/space-grotesk.woff2"] = (Path.Combine("fonts", "space-grotesk.woff2"), "font/woff2"),
        };
        // no-cache: the browser asks again each time (a 304 when unchanged), so it never runs an old module
        // next to a new one after the UI changes.
        static Task ClientFile(HttpContext ctx, string full, string type)
        {
            if (!File.Exists(full)) return Results.NotFound().ExecuteAsync(ctx);
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.File(full, type, lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(full))).ExecuteAsync(ctx);
        }
        foreach (var (route, (file, type)) in statics)
        {
            string full = Path.GetFullPath(Path.Combine(clientDir, file));
            app.MapGet(route, (RequestDelegate)(ctx => ClientFile(ctx, full, type)));
        }
        // The UI's modules (client/js/*.js), imported by app.js. Plain names only: no paths.
        string jsDir = Path.GetFullPath(Path.Combine(clientDir, "js"));
        app.MapGet("/js/{name}", (RequestDelegate)(ctx =>
            ctx.Request.RouteValues["name"] is string name && ModuleName().IsMatch(name)
                ? ClientFile(ctx, Path.Combine(jsDir, name), "text/javascript")
                : Results.NotFound().ExecuteAsync(ctx)));
        return app;
    }

    /// <summary>The docs site at /docs when `docsDir` holds Markdown pages (serve's --docs, default docs/); null otherwise.</summary>
    static DocsSite? MapDocs(WebApplication app, string? docsDir, Action<string> log)
    {
        if (docsDir == null || !Directory.Exists(docsDir) || Directory.GetFiles(docsDir, "*.md").Length == 0) return null;
        var docs = new DocsSite(docsDir);
        app.MapRapuDocs(docs);
        log($"docs from {docs.Directory} at /docs");
        return docs;
    }

    /// <summary>`DocSearch serve --catalog`: open every index under `root` and serve them by name on localhost:port until stopped.</summary>
    public static int RunCatalog(string root, int port, int freeze, Action<string> log, bool readOnly = false, string? docsDir = null)
    {
        using var catalog = RapuCatalog.Open(root, new RapuCatalog.Options
        {
            Log = log,
            ReadOnly = readOnly,
            Engine = _ => new RapuEngine.Options { Log = log, FreezeChunks = freeze },
        });
        log($"opened {catalog.Root}: {catalog.Names.Count} index(es) {string.Join(", ", catalog.Names)}");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://localhost:{port}");
        var app = builder.Build();
        app.MapRapuCatalog(new CatalogApi(catalog));
        using var docsSite = MapDocs(app, docsDir, log);
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            log("shutting down: committing");
            catalog.Commit();
        });
        log($"listening on http://localhost:{port}");
        app.Run();
        return 0;
    }

    /// <summary>`DocSearch serve`: open the index, serve the API and the UI on localhost:port until stopped.</summary>
    public static int Run(string dir, int port, string clientDir, int freeze, Action<string> log, string name = "", bool readOnly = false, string? docsDir = null,
        string? embedderUrl = null, int embedDims = 0, double hybridWeight = 0)
    {
        var t0 = Stopwatch.GetTimestamp();
        // readOnly: serve an index another process owns (experiments next to the live server); write requests get a 403.
        using var engine = RapuEngine.Open(dir, new RapuEngine.Options { Log = log, FreezeChunks = freeze, ReadOnly = readOnly });
        using var embedder = string.IsNullOrWhiteSpace(embedderUrl) ? null : new Embedder(embedderUrl, dims: embedDims);
        var api = new SearchApi(engine, name, readOnly, embedder, hybridWeight);
        api.WarmUp(log);
        var (docs, chunks, segments, vdims) = engine.Read(ix => (ix.Stats().Docs, ix.Stats().Chunks, ix.SegmentStats().Count, ix.VectorDims));
        log($"opened {dir} in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0}ms: {docs} docs, {chunks} chunks, {segments} segments" +
            (vdims > 0 ? $", {vdims}d vectors" : "") + (embedder != null ? $", embedder {embedder.Endpoint} (default hybrid={hybridWeight:0.##})" : ""));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://localhost:{port}");
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            try { await next(ctx); }
            catch (Exception ex) { log($"500 {ctx.Request.Method} {ctx.Request.Path}: {ex}"); throw; }
        });
        app.MapRapu(api);
        app.MapRapuUi(clientDir);
        using var docsSite = MapDocs(app, docsDir, log);
        // Write the live segment on shutdown, so a restart doesn't replay a long WAL.
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            log("shutting down: committing the live segment");
            engine.Commit();
        });
        log($"listening on http://localhost:{port}");
        app.Run();
        return 0;
    }
}
