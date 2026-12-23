using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Rapu.Http;

/// <summary>
/// The JSON API for a <see cref="RapuCatalog"/>: creating, listing, dropping and rebuilding named indexes, built on
/// the catalog's public methods. Like <see cref="SearchApi"/>, the routes map onto these methods and write the
/// bytes they return. Requests for one index (search, docs, columns, ...) go to that index's SearchApi:
/// <see cref="Api"/>.
///
/// An ingest is a few requests: Begin, any number of AddDocs, then Complete (or Abort). The index keeps
/// answering from its present docs until Complete.
/// </summary>
public sealed class CatalogApi(RapuCatalog catalog)
{
    /// <summary>One SearchApi per open copy of an index: its response cache lives and dies with the copy.</summary>
    readonly ConditionalWeakTable<RapuCatalog.Index, SearchApi> apis = new();

    public RapuCatalog Catalog => catalog;

    /// <summary>The SearchApi of the index in use under `name`, or null. Ask on each request: a rebuild replaces it.</summary>
    public SearchApi? Api(string? name) =>
        catalog.Find(name) is { } ix ? apis.GetValue(ix, i => new SearchApi(i.Engine, i.Name, catalog.ReadOnly)) : null;

    /// <summary>The answer when <see cref="Api"/> gave null.</summary>
    public ApiResponse NotFound(string? name) => SearchApi.Error(404, $"no index named \"{name}\"");

    static ApiResponse Json(int status, Action<Utf8JsonWriter> write)
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            write(w);
            w.WriteEndObject();
        }
        return new ApiResponse(status, default, buf.WrittenMemory);
    }

    /// <summary>What went wrong, as a status: a bad name or body 400, a name in the way 409, a read-only catalog 403.</summary>
    static ApiResponse? Failure(Exception e) => e switch
    {
        ArgumentException or FormatException => SearchApi.Error(400, e.Message),
        InvalidOperationException { Message: "read-only" } => SearchApi.Error(403, "this server is read-only"),
        InvalidOperationException => SearchApi.Error(409, e.Message),
        _ => null,
    };

    /// <summary>A request body's search.json as settings: null when empty, FormatException (a 400) when it doesn't parse.</summary>
    static SearchConfig? Settings(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            return SearchConfig.Parse(body);
        }
        catch (JsonException e)
        {
            throw new FormatException($"search.json: {e.Message}", e);
        }
    }

    static ApiResponse Guard(Func<ApiResponse> run)
    {
        try
        {
            return run();
        }
        catch (Exception e) when (Failure(e) is { } r)
        {
            return r;
        }
    }

    /// <summary>GET /api/indexes. Every index with its size, and whether an ingest is open for it.</summary>
    public ApiResponse List() => Json(200, w =>
    {
        var names = catalog.Names;
        w.WriteStartArray("indexes");
        foreach (string name in names)
        {
            if (catalog.Find(name) is not { } ix) continue;
            var (docs, chunks, segments) = ix.Engine.Read(i => (i.Stats().Docs, i.Stats().Chunks, i.SegmentStats().Count));
            w.WriteStartObject();
            w.WriteString("name", ix.Name);
            w.WriteNumber("docs", docs);
            w.WriteNumber("chunks", chunks);
            w.WriteNumber("segments", segments);
            w.WriteNumber("generation", ix.Generation);
            WriteIngest(w, catalog.Ingesting(name));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    });

    static void WriteIngest(Utf8JsonWriter w, Ingest? ingest)
    {
        if (ingest == null)
        {
            w.WriteNull("ingest");
            return;
        }
        w.WriteStartObject("ingest");
        w.WriteNumber("docs", ingest.Docs);
        w.WriteNumber("chunks", ingest.Chunks);
        w.WriteEndObject();
    }

    /// <summary>PUT /api/indexes/{name}. A new, empty index. `body`: its search.json, or empty for the defaults.</summary>
    public ApiResponse Create(string name, string? body) => Guard(() =>
    {
        var ix = catalog.Create(name, Settings(body));
        return Json(201, w =>
        {
            w.WriteString("index", ix.Name);
            w.WriteNumber("generation", ix.Generation);
        });
    });

    /// <summary>DELETE /api/indexes/{name}. The index and its files; an ingest open for it is abandoned.</summary>
    public ApiResponse Drop(string name) => Guard(() =>
    {
        bool dropped = catalog.Drop(name);
        return dropped ? Json(200, w => w.WriteBoolean("dropped", true)) : NotFound(name);
    });

    /// <summary>
    /// POST /api/indexes/{name}/ingest. Start building the index, new or as a replacement for the one in use.
    /// `body`: a search.json for it, or empty to keep the index's own (the defaults for a new one).
    /// </summary>
    public ApiResponse Begin(string name, string? body) => Guard(() =>
    {
        catalog.Begin(name, new Ingest.Options { Config = Settings(body) });
        return Json(201, w =>
        {
            w.WriteString("index", name);
            w.WriteBoolean("replaces", catalog.Find(name) != null);
        });
    });

    ApiResponse NoIngest(string name) => SearchApi.Error(404, $"no ingest is open for \"{name}\": POST /api/indexes/{name}/ingest starts one");

    /// <summary>POST /api/indexes/{name}/ingest/docs. `body`: one doc, an array of docs, or one doc per line.</summary>
    public ApiResponse AddDocs(string name, string body) => Guard(() =>
    {
        if (catalog.Ingesting(name) is not { } ingest) return NoIngest(name);
        int added = ingest.AddJson(body);
        return Json(200, w =>
        {
            w.WriteNumber("added", added);
            w.WriteNumber("docs", ingest.Docs);
        });
    });

    /// <summary>GET /api/indexes/{name}/ingest. How far the open ingest is.</summary>
    public ApiResponse Progress(string name) =>
        catalog.Ingesting(name) is { } ingest ? Json(200, w => WriteIngest(w, ingest)) : NoIngest(name);

    /// <summary>POST /api/indexes/{name}/ingest/complete. Write the index and put it in use; returns when searches see it.</summary>
    public ApiResponse Complete(string name) => Guard(() =>
    {
        if (catalog.Ingesting(name) is not { } ingest) return NoIngest(name);
        long t0 = Stopwatch.GetTimestamp();
        ingest.Complete();
        var ix = catalog[name];
        return Json(200, w =>
        {
            w.WriteString("index", ix.Name);
            w.WriteNumber("docs", ingest.Docs);
            w.WriteNumber("chunks", ingest.Chunks);
            w.WriteNumber("segments", ingest.Segments.Count);
            w.WriteNumber("generation", ix.Generation);
            w.WriteNumber("ms", Math.Round(Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 1));
        });
    });

    /// <summary>DELETE /api/indexes/{name}/ingest. Abandon the open ingest; the index in use is untouched.</summary>
    public ApiResponse Abort(string name)
    {
        if (catalog.Ingesting(name) is not { } ingest) return NoIngest(name);
        ingest.Dispose();
        return Json(200, w => w.WriteBoolean("aborted", true));
    }
}
