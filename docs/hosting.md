# ASP.NET Core & hosting

Rapu has no built-in web server or HTTP contract. Embed `RapuEngine` (or `RapuCatalog`) in your application and expose endpoints with your own routes, DTOs, validation, and authorization.

> [!NOTE]
> `samples/Rapu.Http` is a reference demo for inspecting indexes and tuning `search.json`. Do not reference it in production or couple a frontend to its routes.

## Lifetime and DI registration

Register one `RapuEngine` singleton per index and flush its in-memory segment on graceful shutdown:

```csharp title="Program.cs"
using Rapu;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddSingleton(_ =>
    RapuEngine.Open(builder.Configuration["Search:Index"] ?? "data/products"));

var app = builder.Build();
app.UseAuthorization();
app.MapControllers();
app.Lifetime.ApplicationStopping.Register(() =>
    app.Services.GetRequiredService<RapuEngine>().Commit());
app.Run();
```

`Commit()` is optional for durability (all acknowledged writes are already in the WAL) but avoids WAL replay on the next startup. The DI container disposes the engine on shutdown.

## Search and browse endpoints

Validate request parameters at the boundary, construct `SearchOptions`, run the query inside `engine.ReadAsync`, and copy out plain DTOs before the delegate returns. `Hit` instances reference segment memory that merges can retire after the read completes.

```csharp title="ProductSearchController.cs"
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Rapu;

public sealed record ProductCard(string Id, string Title, bool Pinned, string? Snippet, JsonElement? Facets);
public sealed record FacetValue(string Value, int Count);
public sealed record ProductPage(
    int Total,
    IReadOnlyList<ProductCard> Products,
    IReadOnlyDictionary<string, IReadOnlyList<FacetValue>> Filters);

[ApiController]
[Route("api/products")]
public sealed class ProductSearchController(RapuEngine engine) : ControllerBase
{
    const int PageSize = 24, MaxPages = 4;
    static readonly HashSet<string> CardFields = ["brand", "price", "rating"];

    [HttpGet("search")]
    public async Task<ActionResult<ProductPage>> Search(
        string? q, [FromQuery] string[] brand, double? maxPrice,
        int page = 1, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(q)) return BadRequest("Query is required.");
        if (page is < 1 or > MaxPages) return BadRequest($"page must be between 1 and {MaxPages}.");

        var facets = new FacetQuery();
        if (brand.Length > 0) facets.Filter("brand").Values.AddRange(brand);
        if (maxPrice is double max)
        {
            var price = facets.Filter("price");
            price.HasRange = true;
            price.Max = max;
        }
        facets.Requests.Add(new FacetRequest { Field = "brand", Size = 20 });
        facets.Requests.Add(new FacetRequest { Field = "department" });

        return await Run(q, facets, sort: null, page, ct);
    }

    [HttpGet("browse/{category}")]
    public async Task<ActionResult<ProductPage>> Browse(
        string category, string sort = "popular", int page = 1, CancellationToken ct = default)
    {
        SortSpec? order = sort switch
        {
            "popular" => new SortSpec("reviews", Desc: true),
            "price-low" => new SortSpec("price", Desc: false),
            "price-high" => new SortSpec("price", Desc: true),
            _ => null,
        };
        if (order is null) return BadRequest("Invalid sort.");
        if (page is < 1 or > MaxPages) return BadRequest($"page must be between 1 and {MaxPages}.");

        var facets = new FacetQuery();
        facets.Filter("department").Values.Add(category);
        facets.Requests.Add(new FacetRequest { Field = "aisle", Size = 30 });
        facets.Requests.Add(new FacetRequest { Field = "brand", Size = 20 });

        return await Run("", facets, order, page, ct);
    }

    async Task<ProductPage> Run(string q, FacetQuery facets, SortSpec? sort, int page, CancellationToken ct)
    {
        var options = new SearchOptions { Limit = page * PageSize, Facets = facets, Sort = sort, Cancel = ct };
        return await engine.ReadAsync(ix =>
        {
            var r = ix.Search(q, options);
            var hits = r.Hits.Skip((page - 1) * PageSize).ToList();
            var snippets = q.Length > 0 ? SearchIndex.MakeSnippets(hits, r) : null;
            var cards = hits.Select((h, i) => new ProductCard(
                h.Id, h.Title, h.Pinned,
                snippets is null ? null : string.Concat(snippets[i].Parts.Select(p => p.Text)),
                h.FacetsJsonOf(CardFields) is string json ? JsonElement.Parse(json) : null)).ToList();
            var filters = r.Facets!.Counts.ToDictionary(
                c => c.Field,
                c => (IReadOnlyList<FacetValue>)c.Values.Select(v => new FacetValue(v.Value, v.Count)).ToList());
            return new ProductPage(r.Total, cards, filters);
        }, ct);
    }
}
```

### Minimal APIs and Native AOT

MVC controllers are not AOT-compatible. For Native AOT deployments, use Minimal APIs with a source-generated `JsonSerializerContext`:

```csharp
app.MapGet("/api/products/search", async (string? q, RapuEngine engine, CancellationToken ct) =>
{
    var options = new SearchOptions { Limit = 24, Cancel = ct };
    var page = await engine.ReadAsync(ix =>
    {
        var r = ix.Search(q ?? "", options);
        return new ProductPage(
            r.Total,
            r.Hits.Select(h => new ProductCard(h.Id, h.Title, h.Pinned, null, null)).ToList(),
            new Dictionary<string, IReadOnlyList<FacetValue>>());
    }, ct);
    return Results.Ok(page);
});
```

## Syncing writes

Update the index wherever your application persists changes, or consume an outbox/change feed in a `BackgroundService`:

```csharp
public sealed class CatalogueSync(RapuEngine engine, ICatalogueChanges changes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var batch in changes.ReadBatchesAsync(stoppingToken))
        {
            if (batch.Upserts.Count > 0)
                engine.Add(batch.Upserts.Select(ToDocument).ToList());
            foreach (string id in batch.Deletes)
                engine.Delete(id);
        }
    }
}
```

- Run the sync in the same process that serves searches (only one writer may open an index folder).
- Batch `engine.Add` calls where possible rather than adding one document per call.
- Use [columns](indexing.md#columns) for frequently changing numeric fields (stock, price, popularity) so updates do not re-index documents.
- For periodic full refreshes, rebuild via a [RapuCatalog](indexing.md#catalogs-and-zero-downtime-rebuilds) instead of deleting and re-adding every document. Because writes to the old copy during a rebuild do not carry over automatically, replay changes since the export snapshot after `Complete()` or pause the feed during the swap.

## Concurrency and cancellation

`engine.ReadAsync` gates concurrent searches behind an async semaphore (default `MaxConcurrentSearches`: `Math.Clamp(Environment.ProcessorCount / 2, 2, 12)`), preventing bursts from thrashing CPU caches and scratch pools. Use `ReadAsync` in request handlers and `Read` only in CLI tools or background jobs.

Always pass the HTTP request's `CancellationToken` to **both** `ReadAsync(..., ct)` and `SearchOptions.Cancel = ct`. This aborts queued waits and stops in-flight searches between stages with `OperationCanceledException`, which significantly reduces wasted CPU during search-as-you-type bursts.

## Response caching

Rapu maintains an internal cache for prefix expansions and search results, cleared on any index change. Under heavy search-as-you-type traffic, an HTTP response cache further avoids JSON serialization and snippet work:

- Key entries by the normalized request parameters plus `engine.Current.Gen`.
- Do not cache responses personalized with `SearchOptions.Prefer` under a shared key.
- See `samples/Rapu.Http/Api/ResponseCache.cs` for a byte-bounded SIEVE cache implementation.

## Garbage collection

Enable Server GC and disable Dynamic Adaptation to Application Sizes (`DATAS`), which ASP.NET Core enables by default and which causes frequent GC pauses under sustained search throughput:

```xml title="YourApp.csproj"
<PropertyGroup>
  <ServerGarbageCollection>true</ServerGarbageCollection>
  <GarbageCollectionAdaptationMode>0</GarbageCollectionAdaptationMode>
</PropertyGroup>
```

## Endpoint hardening

Because Rapu has no query language parser, request validation is straightforward:

- Whitelist filter fields, facet fields, and sort names. Avoid exposing `FacetQuery.Parse` directly on public endpoints unless callers should be able to filter and aggregate arbitrary fields.
- Cap page depth (`page * PageSize`), query string length, request body size, filter value counts, and the number of preferences or pins per request.
- Return only the facets and snippets the UI renders (`Hit.FacetsJsonOf(fields)`).

## Multiple processes

Only one process can open an index for writing. Additional processes on the same host can open it with `RapuEngine.Options { ReadOnly = true }`, seeing the index as it existed when opened. To scale horizontally across multiple servers, either replicate built index folders / catalog generations to each server, or implement a shared read-only [IIndexStorage](storage.md) and reopen on new versions.

## Reference sample files

`samples/Rapu.Http` uses only the public `Rapu` API:

| File | Demonstrates |
| --- | --- |
| `Api/SearchApi.cs` | Full `SearchOptions` mapping, snippets, profiling, direct `Utf8JsonWriter` serialization |
| `Api/ResponseCache.cs` | Generation-keyed, byte-bounded response cache |
| `Api/CatalogApi.cs` | Multi-part streaming rebuilds over HTTP |
| `Docs/DocsSite.cs` | In-memory index (`MemoryStorage`) rebuilt on file change, one document per section |
| `RapuHttp.cs` | Cancellation, read-only mode, graceful shutdown |
