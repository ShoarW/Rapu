using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Rapu.Http;

/// <summary>What a host sends back: a status, and the body in two parts to write one after the other (Head may be empty).</summary>
public readonly record struct ApiResponse(int Status, ReadOnlyMemory<byte> Head, ReadOnlyMemory<byte> Body, string ContentType = "application/json")
{
    public int Length => Head.Length + Body.Length;
}

/// <summary>
/// The sample's JSON API for one index, built on the Rapu library's public API: parameters come in as
/// name -&gt; values, answers go out as UTF-8 JSON bytes with a status. RapuHttp maps the routes onto these
/// methods; nothing here knows about HTTP beyond the status numbers.
///
///   using var engine = RapuEngine.Open(dir);
///   var api = new SearchApi(engine);
///   var r = await api.SearchAsync(name =&gt; query[name], rawQueryString, requestAborted);
///
/// Every method takes the index's locks itself and may be called from any thread. It also keeps a cache of
/// finished responses (DOCSEARCH_CACHE_MB, default 128).
/// </summary>
public sealed class SearchApi(RapuEngine engine, string name = "", bool readOnly = false, Embedder? embedder = null, double hybridWeight = 0)
{
    static readonly bool SlowLog = Environment.GetEnvironmentVariable("DOCSEARCH_SLOWLOG") == "1";
    /// <summary>Most prefer= per request. They cost about nothing per result (the library looks them up), so this only bounds a request's size.</summary>
    public const int MaxPreferences = 1000;
    /// <summary>Most pin= per request.</summary>
    public const int MaxPins = 20;
    static readonly long CacheBytes =(long.TryParse(Environment.GetEnvironmentVariable("DOCSEARCH_CACHE_MB"), out long cmb) ? cmb : 128) << 20;

    readonly ResponseCache responses = new(CacheBytes);
    /// <summary>The index generation the cache holds answers for: when the index changes, they are all out of date.</summary>
    long cacheGen;

    public RapuEngine Engine => engine;

    /// <summary>Finished search responses, by index generation and query string.</summary>
    public ResponseCache Responses => responses;

    /// <summary>The response cache, emptied first when the index has changed since it was filled.</summary>
    ResponseCache CacheFor(SearchIndex ix)
    {
        long g = ix.Gen;
        if (g != Volatile.Read(ref cacheGen))
            lock (responses)
                if (g > cacheGen)
                {
                    responses.Clear();
                    Volatile.Write(ref cacheGen, g);
                }
        return responses;
    }

    /// <summary>Runs a first search and builds the facet value maps in the background, so the first visitor doesn't wait for them.</summary>
    public void WarmUp(Action<string>? log = null)
    {
        engine.Read(ix => ix.Search("warm up"));
        _ = Task.Run(() =>
        {
            long tw = Stopwatch.GetTimestamp();
            int n = engine.Current.WarmFacets();
            log?.Invoke($"facet value maps for {n} fields in {Stopwatch.GetElapsedTime(tw).TotalMilliseconds:F0}ms");
        });
    }

    /// <summary>A parameter's value as one string: null when absent, several values joined by commas.</summary>
    static string? One(Func<string, IEnumerable<string?>> query, string key)
    {
        string? first = null;
        List<string?>? more = null;
        foreach (var v in query(key))
        {
            if (first == null && more == null) first = v ?? "";
            else (more ??= [first]).Add(v);
        }
        return more == null ? first : string.Join(',', more);
    }

    internal static ApiResponse Error(int status, string message)
    {
        var buf = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteString("error", message);
            w.WriteEndObject();
        }
        return new ApiResponse(status, default, buf.WrittenMemory);
    }

    internal static ApiResponse Pairs(params ReadOnlySpan<(string Key, string Value)> pairs)
    {
        var buf = new ArrayBufferWriter<byte>(128);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            foreach (var (k, v) in pairs) w.WriteString(k, v);
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory);
    }

    ApiResponse Refused => Error(403, "this server is read-only");

    /// <summary>
    /// GET (or POST) /api/search. `query` gives a parameter's values (none when absent); `rawQuery` is the request's
    /// parameters as sent (query string, and for POST the body after it), the response cache's key: null for no
    /// caching. `aborted` stops the search when the caller has gone (it then throws OperationCanceledException).
    /// Parameters: docs/http-api.md.
    /// </summary>
    public async Task<ApiResponse> SearchAsync(Func<string, IEnumerable<string?>> query, string? rawQuery, CancellationToken aborted = default)
    {
        engine.CheckConfig();
        // Paging: offset + limit <= 100. The engine ranks the first offset + limit; we return the tail.
        int offset = Math.Clamp(int.TryParse(One(query, "offset"), out int o) ? o : 0, 0, 99);
        int limit = Math.Clamp(int.TryParse(One(query, "limit"), out int l) ? l : 10, 1, 100 - offset);
        FacetQuery? fq;
        try
        {
            fq = FacetQuery.Parse(k => query(k).Where(s => s != null).Select(s => s!));
        }
        catch (ArgumentException e)
        {
            return Error(400, e.Message);
        }
        // profile=1: where the time went, step by step (skips both caches so the work really happens).
        var prof = One(query, "profile") == "1" ? new SearchProfile() : null;
        // The raw query string is the cache key: without one (null) the answer is not cached.
        bool useCache = rawQuery != null && One(query, "cache") != "0" && prof == null;
        string q = One(query, "q") ?? "";
        var opts = new SearchOptions
        {
            Limit = offset + limit,
            Prefix = One(query, "prefix") != "0",
            // The response cache below holds finished bytes; caching result objects too would only
            // give the GC more to copy.
            Cache = false,
            Cancel = aborted,
            Fuzzy = One(query, "fuzzy") != "0",
            Facets = fq,
            Profile = prof,
            // sort=field[:asc|:desc]: by a number field (docs matching every word, exact order).
            Sort = SortSpec.Parse(One(query, "sort")),
            // distinct=field[&distinctMax=N]: collapse hits sharing a keyword facet value (e.g. style_id, color_id).
            DistinctField = One(query, "distinct") is { Length: > 0 } df ? df : null,
            DistinctMax = int.TryParse(One(query, "distinctMax"), out int dm) ? Math.Clamp(dm, 1, 20) : 1,
            VectorProbes = int.TryParse(One(query, "vectorProbes"), out int vp) ? Math.Clamp(vp, 0, 1024) : 0,
        };
        // prefer=field:value*weight (or _id:doc*weight, or numberField*weight), repeatable: this caller's own signals
        // re-rank the top preferWindow results. Answers differ per caller, so they stay out of the response cache.
        foreach (var p in query("prefer"))
            if (Preference.Parse(p) is { } pref) (opts.Prefer ??= new()).Add(pref);
        if (opts.Prefer != null)
        {
            if (opts.Prefer.Count > MaxPreferences)
                return Error(400, $"prefer: {opts.Prefer.Count} given, at most {MaxPreferences} (send a long profile with POST)");
            useCache = false;
            if (int.TryParse(One(query, "preferWindow"), out int pw)) opts.PreferWindow = pw;
        }
        // pin=id@position, repeatable: put these docs at these positions (a promoted product). The same for every
        // caller who sends the same pins, so the answer may be cached (the pins are part of the query string).
        foreach (var p in query("pin"))
        {
            if (string.IsNullOrEmpty(p)) continue;
            if (Pin.Parse(p) is not { } pin) return Error(400, $"pin: \"{p}\" (expected id@position, position from 1)");
            (opts.Pins ??= new()).Add(pin);
        }
        if (opts.Pins is { Count: > MaxPins }) return Error(400, $"pin: {opts.Pins.Count} given, at most {MaxPins}");
        bool snippets = One(query, "snippets") != "0";
        // hitFacets=f1,f2: only these facets on each hit (absent: all; empty: none).
        HashSet<string>? hitFacets = One(query, "hitFacets") is { } hf
            ? new HashSet<string>(hf.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal)
            : null;
        if (opts.Sort is { } sortBy && !engine.Read(ix => ix.IsNumberField(sortBy.Field)))
            return Error(400, $"sort: \"{sortBy.Field}\" is not a number field");
        var cache = CacheFor(engine.Current);
        long t0 = Stopwatch.GetTimestamp();
        Answer a;
        // Fast path for cached responses: no turn among the running searches (and no embedding HTTP call) needed.
        if (useCache && cache.TryGetValue($"{engine.Current.Gen}?{rawQuery}", out var cachedBody, countMiss: false))
            a = new(cachedBody, Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 0, true);
        else
        {
            double hw = double.TryParse(One(query, "hybrid"), CultureInfo.InvariantCulture, out double hwp) ? Math.Clamp(hwp, 0.0, 1.0) : hybridWeight;
            if (embedder != null && hw > 0 && opts.Sort == null && !string.IsNullOrWhiteSpace(q) && engine.Current.VectorDims > 0)
            {
                opts.Vector = await embedder.EmbedQueryAsync(q, aborted);
                opts.HybridWeight = hw;
                prof?.Mark("embed query", $"{opts.Vector.Length}d");
            }
            a = await engine.ReadAsync(ix => SearchLocked(ix, cache, q, opts, rawQuery, useCache, offset, snippets, hitFacets, t0), aborted);
        }
        var (body, tookMs, snipMs, fromCache) = a;
        double handlerMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (SlowLog && handlerMs > 5)
            Console.WriteLine($"slow handler {handlerMs:F1}ms (search {tookMs:F1}, snippets {snipMs:F1}) \"{q}\" gcs {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} paused total {GC.GetTotalPauseDuration().TotalMilliseconds:F1}ms");
        // Timings first (fresh on every response), then the cached or new rest.
        var head = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
            $"{{\"engine\":\"dotnet\",\"tookMs\":{tookMs:0.####},\"snippetMs\":{snipMs:0.####},\"cached\":{(fromCache ? "true" : "false")},"));
        return new ApiResponse(200, head, body);
    }

    /// <summary>A search's JSON (without its opening "{") and its timings.</summary>
    readonly record struct Answer(byte[] Body, double TookMs, double SnippetMs, bool FromCache);

    /// <summary>The search itself, inside Engine.ReadAsync: its turn taken and the read lock held by this thread.</summary>
    static Answer SearchLocked(SearchIndex ix, ResponseCache cache, string q, SearchOptions opts, string? rawQuery, bool useCache, int offset,
        bool snippets, HashSet<string>? hitFacets, long t0)
    {
        var prof = opts.Profile;
        prof?.Mark("wait for index lock");
        // Collections pause every thread, so they show up in whichever step was running: report them apart.
        var gcPause0 = prof != null ? GC.GetTotalPauseDuration() : default;
        int gcs0 = prof != null ? GC.CollectionCount(0) : 0;
        // Same request, same index state: the same bytes after the timings.
        string key = $"{ix.Gen}?{rawQuery}";
        if (useCache && cache.TryGetValue(key, out var cachedBody))
            return new(cachedBody, Stopwatch.GetElapsedTime(t0).TotalMilliseconds, 0, true);
        var buf = new ArrayBufferWriter<byte>(8192);
        var r = ix.Search(q, opts);
        double tookMs = r.TookMs;
        long s0 = Stopwatch.GetTimestamp();
        var hits = r.Hits.Skip(offset).ToList();
        var snips = snippets ? SearchIndex.MakeSnippets(hits, r) : null;
        double snipMs = Stopwatch.GetElapsedTime(s0).TotalMilliseconds;
        prof?.Mark("snippets", $"{hits.Count} passages");
        using var w = new Utf8JsonWriter(buf);
        w.WriteStartObject();
        w.WriteNumber("total", r.Total);
        w.WriteString("path", r.Path);
        w.WriteNumber("fuzzyMs", r.FuzzyMs);
        w.WriteStartObject("corrections");
        foreach (var (word, fix) in r.Corrections) w.WriteString(word, fix);
        w.WriteEndObject();
        w.WriteNumber("offset", offset);
        if (r.Facets != null) WriteFacets(w, r.Facets);
        w.WriteStartArray("hits");
        for (int i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            w.WriteStartObject();
            w.WriteString("id", h.Id);
            w.WriteString("title", h.Title);
            if (h.MetaJson != null)
            {
                w.WritePropertyName("meta");
                w.WriteRawValue(h.MetaJson, skipInputValidation: true);
            }
            if (hitFacets is not { Count: 0 } && h.FacetsJsonOf(hitFacets) is { } fj)
            {
                w.WritePropertyName("facets");
                w.WriteRawValue(fj, skipInputValidation: true);
            }
            w.WriteNumber("score", (double)h.Score);
            if (h.VectorScore > 0) w.WriteNumber("vectorScore", Math.Round(h.VectorScore, 4));
            if (h.GroupTotal > 0) w.WriteNumber("groupTotal", h.GroupTotal);
            w.WriteNumber("matched", h.Matched);
            if (h.Pinned) w.WriteBoolean("pinned", true);
            if (snips != null)
            {
                w.WriteStartArray("snippet");
                foreach (var (text, match) in snips[i].Parts)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(text);
                    w.WriteBooleanValue(match);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                if (snips[i].LocJson != null)
                {
                    w.WritePropertyName("loc");
                    w.WriteRawValue(snips[i].LocJson!, skipInputValidation: true);
                }
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (prof != null)
        {
            prof.Mark("write JSON");
            w.WriteStartObject("profile");
            w.WriteNumber("totalMs", Math.Round(prof.TotalMs, 4));
            w.WriteNumber("gcPauseMs", Math.Round((GC.GetTotalPauseDuration() - gcPause0).TotalMilliseconds, 3));
            w.WriteNumber("gcs", GC.CollectionCount(0) - gcs0);
            w.WriteStartArray("steps");
            lock (prof.Steps)
                foreach (var (step, ms, note, at) in prof.Steps)
                {
                    w.WriteStartObject();
                    w.WriteString("step", step);
                    w.WriteNumber("ms", Math.Round(ms, 4));
                    w.WriteNumber("at", Math.Round(at, 4));
                    if (note != null) w.WriteString("note", note);
                    w.WriteEndObject();
                }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.Flush();
        byte[] body = buf.WrittenSpan[1..].ToArray(); // the object without its "{"
        if (useCache) cache.Add(key, body);
        return new(body, tookMs, snipMs, false);
    }

    /// <summary>
    /// "facets": {field: {"values": [[value, count], ...], "more": n, "docs": n,
    ///   "numbers": {"docs", "min", "max", "interval", "buckets": [[from, count], ...]}}},
    /// "fields": [[field, docs], ...] when asked for.
    /// </summary>
    public static void WriteFacets(Utf8JsonWriter w, FacetResult fr)
    {
        w.WriteStartObject("facets");
        foreach (var c in fr.Counts)
        {
            w.WriteStartObject(c.Field);
            w.WriteStartArray("values");
            foreach (var (v, n) in c.Values)
            {
                w.WriteStartArray();
                w.WriteStringValue(v);
                w.WriteNumberValue(n);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            if (c.More >= 0) w.WriteNumber("more", c.More); // -1: not counted (top values found without counting the rest)
            w.WriteNumber("docs", c.Docs);
            if (c.NumDocs > 0)
            {
                w.WriteStartObject("numbers");
                w.WriteNumber("docs", c.NumDocs);
                w.WriteNumber("min", c.Min);
                w.WriteNumber("max", c.Max);
                w.WriteNumber("interval", c.Interval);
                w.WriteNumber("low", c.Low);
                w.WriteNumber("high", c.High);
                w.WriteStartArray("buckets");
                foreach (var (from, n) in c.Buckets)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(from);
                    w.WriteNumberValue(n);
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
        if (fr.Fields.Count > 0 || fr.Counts.Count == 0)
        {
            w.WriteStartArray("fields");
            foreach (var (f, n) in fr.Fields.Take(300))
            {
                w.WriteStartArray();
                w.WriteStringValue(f);
                w.WriteNumberValue(n);
                w.WriteEndArray();
            }
            w.WriteEndArray();
        }
    }

    /// <summary>GET /api/fields. Every facet field in the index: docs with it, docs with numbers, distinct keyword values.</summary>
    public ApiResponse Fields()
    {
        var fields = engine.Read(ix => ix.FieldStats());
        var buf = new ArrayBufferWriter<byte>(1 << 16);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteStartArray("fields");
            foreach (var f in fields)
            {
                w.WriteStartObject();
                w.WriteString("name", f.Name);
                w.WriteNumber("docs", f.Docs);
                w.WriteNumber("numberDocs", f.NumberDocs);
                w.WriteNumber("values", f.Values);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory);
    }

    /// <summary>GET /api/doc. One whole doc for reading: {id, title, meta?, facets?, chunks: [{text, loc?}]}, from the stored text; 404 when absent.</summary>
    public ApiResponse Doc(string? id)
    {
        if (string.IsNullOrEmpty(id) || engine.Read(ix => ix.Get(id)) is not { } d) return new ApiResponse(404, default, default);
        var buf = new ArrayBufferWriter<byte>(64 * 1024);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteString("id", d.Doc.Id);
            w.WriteString("title", d.Doc.Title);
            if (d.Doc.MetaJson != null)
            {
                w.WritePropertyName("meta");
                w.WriteRawValue(d.Doc.MetaJson, skipInputValidation: true);
            }
            if (d.FacetsJson != null)
            {
                w.WritePropertyName("facets");
                w.WriteRawValue(d.FacetsJson, skipInputValidation: true);
            }
            w.WriteStartArray("chunks");
            foreach (var c in d.Chunks)
            {
                w.WriteStartObject();
                w.WriteString("text", c.Text);
                if (c.LocJson != null)
                {
                    w.WritePropertyName("loc");
                    w.WriteRawValue(c.LocJson, skipInputValidation: true);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory, "application/json; charset=utf-8");
    }

    /// <summary>
    /// GET /api/config. The ranking settings in effect, where they came from (search.json in the index folder, or the
    /// host's code), and any error or warnings.
    /// </summary>
    public ApiResponse Config()
    {
        engine.CheckConfig(force: true);
        var c = engine.Current.Config;
        var buf = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buf, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            if (engine.ConfigFromCode) w.WriteString("from", "code");
            else
            {
                w.WriteString("from", c.Source != null ? "file" : "defaults");
                w.WriteString("file", engine.ConfigPath);
            }
            if (engine.ConfigError != null) w.WriteString("error", engine.ConfigError);
            w.WriteStartArray("warnings");
            foreach (var s in c.Warnings) w.WriteStringValue(s);
            w.WriteEndArray();
            w.WritePropertyName("settings");
            w.WriteRawValue(c.ToJson(indented: false));
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory, "application/json; charset=utf-8");
    }

    /// <summary>How the web UI shows this index: display.json beside search.json, passed on as written. Null: none, or not an object.</summary>
    JsonElement? Display()
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(engine.ConfigPath) ?? ".", "display.json");
            if (!File.Exists(path)) return null;
            using var d = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>GET /api/stats. Docs, segments, cache counters, GC and memory.</summary>
    public ApiResponse Stats()
    {
        var display = Display();
        var buf = new ArrayBufferWriter<byte>(1024);
        engine.Read(ix =>
        {
            var s = ix.Stats();
            using var w = new Utf8JsonWriter(buf);
            w.WriteStartObject();
            w.WriteString("engine", "dotnet");
            if (name.Length > 0) w.WriteString("name", name);
            // The first boost field the index has as numbers: the UI offers "Most linked" (sort by it).
            if (ix.Config.Boosts.Select(b => b.Field).FirstOrDefault(ix.IsNumberField) is { } bf) w.WriteString("popularity", bf);
            // How the UI should show this index (display.json), passed on as written.
            if (display is { } dj)
            {
                w.WritePropertyName("display");
                dj.WriteTo(w);
            }
            w.WriteNumber("docs", s.Docs);
            w.WriteNumber("chunks", s.Chunks);
            w.WriteNumber("deletedDocs", s.Deleted);
            w.WriteStartArray("segments");
            foreach (var seg in ix.SegmentStats())
            {
                w.WriteStartObject();
                w.WriteString("name", seg.Name);
                w.WriteNumber("docs", seg.Docs);
                w.WriteNumber("chunks", seg.Chunks);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("liveDocs", ix.LiveDocs);
            w.WriteNumber("vectorDims", ix.VectorDims);
            if (embedder != null) w.WriteString("embedder", embedder.Endpoint);
            w.WriteBoolean("merging", engine.Merging);
            w.WriteStartObject("cache");
            w.WriteNumber("entries", responses.Count);
            w.WriteNumber("mb", Math.Round(responses.Bytes / 1048576.0, 1));
            w.WriteNumber("maxMB", responses.MaxBytes >> 20);
            w.WriteNumber("hits", responses.Hits);
            w.WriteNumber("misses", responses.Misses);
            w.WriteNumber("evictions", responses.Evictions);
            w.WriteEndObject();
            w.WriteStartObject("gc");
            w.WriteNumber("gen0", GC.CollectionCount(0));
            w.WriteNumber("gen1", GC.CollectionCount(1));
            w.WriteNumber("gen2", GC.CollectionCount(2));
            w.WriteNumber("pauseMs", GC.GetTotalPauseDuration().TotalMilliseconds);
            w.WriteNumber("heapMB", GC.GetGCMemoryInfo().HeapSizeBytes >> 20);
            using (var me = Process.GetCurrentProcess())
            {
                // Private: the process's own memory (heap, pools, native); working set also counts mapped index pages in RAM.
                w.WriteNumber("privateMB", me.PrivateMemorySize64 >> 20);
                w.WriteNumber("workingSetMB", me.WorkingSet64 >> 20);
            }
            w.WriteBoolean("server", System.Runtime.GCSettings.IsServerGC);
            w.WriteString("latencyMode", System.Runtime.GCSettings.LatencyMode.ToString());
            foreach (var kind in new[] { GCKind.FullBlocking, GCKind.Background, GCKind.Ephemeral })
            {
                var gi = GC.GetGCMemoryInfo(kind);
                w.WriteStartObject(kind.ToString());
                w.WriteNumber("index", gi.Index);
                w.WriteNumber("gen", gi.Generation);
                w.WriteNumber("pauseMs", gi.PauseDurations.Length > 0 ? gi.PauseDurations[0].TotalMilliseconds + (gi.PauseDurations.Length > 1 ? gi.PauseDurations[1].TotalMilliseconds : 0) : 0);
                w.WriteBoolean("compacted", gi.Compacted);
                w.WriteNumber("promotedMB", gi.PromotedBytes >> 20);
                w.WriteNumber("fragmentedMB", gi.FragmentedBytes >> 20);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteNumber("manifestVersion", engine.ManifestVersion);
            w.WriteNumber("walGen", engine.WalGen);
            w.WriteEndObject();
            return true;
        });
        return new ApiResponse(200, default, buf.WrittenMemory);
    }

    /// <summary>POST /api/docs. `body`: one doc, an array of docs, or one doc per line. Searchable when this returns.</summary>
    public ApiResponse AddDocs(string body)
    {
        if (readOnly) return Refused;
        List<DocInput> docs;
        try
        {
            docs = Ingest.ParseDocs(body);
        }
        catch (FormatException e)
        {
            return Error(400, e.Message);
        }
        long a = Stopwatch.GetTimestamp();
        engine.Add(docs);
        return Pairs(("added", docs.Count.ToString()), ("ms", Stopwatch.GetElapsedTime(a).TotalMilliseconds.ToString("F1")));
    }

    /// <summary>DELETE /api/docs/{id}. `id` as the doc has it (the host decodes its own path).</summary>
    public ApiResponse Delete(string id)
    {
        if (readOnly) return Refused;
        return Pairs(("deleted", id.Length > 0 && engine.Delete(id) ? "true" : "false"));
    }

    /// <summary>POST /api/commit. Write the live segment now (hosts also call Engine.Commit when they stop).</summary>
    public ApiResponse Commit()
    {
        if (readOnly) return Refused;
        engine.Commit();
        return Pairs(("segments", engine.Read(ix => ix.SegmentStats().Count).ToString()));
    }

    /// <summary>GET /api/columns. The columns (numbers per doc kept beside the index) and how many ids each holds.</summary>
    public ApiResponse Columns()
    {
        var buf = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteStartObject("columns");
            foreach (var (n, ids) in engine.Read(ix => ix.ColumnStats()).OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteNumber(n, ids);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return new ApiResponse(200, default, buf.WrittenMemory);
    }

    /// <summary>
    /// PUT /api/columns/{name} (merge false: the body is the whole column) or POST (merge true: laid over it).
    /// Body: one JSON object, doc id to number; null removes the id. No doc is re-indexed.
    /// </summary>
    public ApiResponse SetColumn(string name, string body, bool merge)
    {
        if (readOnly) return Refused;
        if (!RapuEngine.IsValidColumnName(name)) return Error(400, "column name: letters, digits, _ - . (at most 64)");
        var values = new List<KeyValuePair<string, double>>();
        try
        {
            var r = new Utf8JsonReader(Encoding.UTF8.GetBytes(body));
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return Error(400, "expected a JSON object of id: number");
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                string id = r.GetString()!;
                r.Read();
                if (r.TokenType == JsonTokenType.Number) values.Add(new(id, r.GetDouble()));
                else if (r.TokenType == JsonTokenType.Null) values.Add(new(id, double.NaN));
                else return Error(400, $"\"{id}\": expected a number or null");
            }
        }
        catch (JsonException e)
        {
            return Error(400, e.Message);
        }
        engine.SetColumn(name, values, merge);
        return Pairs(("column", name), ("ids", engine.Read(ix => ix.ColumnStats()[name]).ToString()));
    }

    /// <summary>DELETE /api/columns/{name}.</summary>
    public ApiResponse DropColumn(string name)
    {
        if (readOnly) return Refused;
        return Pairs(("dropped", engine.DropColumn(name) ? "true" : "false"));
    }
}
