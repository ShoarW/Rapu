# E-commerce example

A complete end-to-end setup for a product store in .NET 11: mapping products with standard e-commerce facets, building the index with zero-downtime rebuilds, serving search and category browse endpoints, and handling live stock and catalog updates.

## 1. Product model and document mapping

Map each product to a single `DocInput`. Put searchable attributes in `Title`/`Chunks`, filterable/sortable attributes in `Facets`, and card-only fields (`image`, `url`) in `Meta`.

```csharp title="Mapping.cs"
using System.Text.Json.Nodes;
using Rapu;

public sealed record Product(
    string Sku,
    string Name,
    string Brand,
    string Department,    // e.g. "Footwear"
    string Category,      // e.g. "Running Shoes"
    string Subcategory,   // e.g. "Trail Running"
    decimal Price,
    double Rating,
    int Reviews,
    string Color,
    string[] Sizes,
    int Stock,
    string[] ModelNumbers,
    string ImageUrl,
    string ProductUrl,
    string[] Highlights,
    string Description);

public static class ProductMapping
{
    public static DocInput ToDocument(Product p)
    {
        // Store each hierarchy level as its full path so child names never collide across branches.
        string dept = p.Department;
        string cat  = $"{dept} › {p.Category}";
        string sub  = $"{cat} › {p.Subcategory}";

        var doc = new DocInput
        {
            Id = p.Sku,
            Title = p.Name,
            Aliases = [p.Sku, ..p.ModelNumbers],
            Meta =
            {
                ["image"] = p.ImageUrl,
                ["url"] = p.ProductUrl,
            },
            Facets =
            {
                ["department"] = dept,
                ["category"] = cat,
                ["subcategory"] = sub,
                ["brand"] = p.Brand,
                ["color"] = p.Color,
                ["size"] = new JsonArray(p.Sizes.Select(s => (JsonNode)s).ToArray()),
                ["price"] = p.Price,
                ["rating"] = p.Rating,
                ["reviews"] = p.Reviews,
            },
        };

        if (p.Highlights.Length > 0)
            doc.AddChunk(string.Join(". ", p.Highlights));
        if (!string.IsNullOrWhiteSpace(p.Description))
            doc.AddChunk(p.Description);

        return doc;
    }
}
```

Facet choices:
- **Hierarchy (`department`, `category`, `subcategory`):** Full paths allow drill-down filtering and power `categoryMatch`.
- **Multi-select keywords (`brand`, `color`, `size`):** Normalize color names to a small controlled set (e.g. `"Black"`, `"Navy"`). `size` is a `JsonArray` so a shoe matches any available size.
- **Numbers (`price`, `rating`, `reviews`):** Stored as JSON numbers for ranges, price histograms, sorting, and popularity boosts.
- **Inventory (`stock`):** Stored in a sidecar [column](indexing.md#columns) below rather than in document facets so stock changes do not re-index documents.

## 2. Ranking configuration and initial build

Use `RapuCatalog` + `Ingest` to build the store index so future full refreshes can swap in atomically while serving traffic:

```csharp title="StoreIndexing.cs"
using Rapu;

public static class StoreIndexing
{
    public const string IndexName = "store";

    public static SearchConfig CreateConfig() => new()
    {
        TitleWeight = 2.5,
        BodyWeight = 1.0,
        Boosts =
        [
            new Boost("reviews", weight: 1.5, BoostScale.Log),
            new Boost("rating", weight: 0.5, BoostScale.Linear),
        ],
        CategoryFields = ["category", "subcategory"],
        CategoryWeight = 1000,
        CategorySeparator = " › ",
        Synonyms =
        [
            "sneakers, trainers, running shoes",
            "hoodie, sweatshirt",
            "sofa, couch",
        ],
    };

    public static async Task RebuildAsync(
        RapuCatalog catalog,
        IAsyncEnumerable<IReadOnlyList<Product>> productBatches,
        CancellationToken ct = default)
    {
        var stock = new List<KeyValuePair<string, double>>();
        var options = new Ingest.Options
        {
            SegmentChunks = 250_000,
            Config = CreateConfig(),
        };

        using var ingest = catalog.Begin(IndexName, options, keepColumns: false);
        await foreach (var batch in productBatches.WithCancellation(ct))
        {
            ingest.Add(batch.Select(ProductMapping.ToDocument));
            foreach (var p in batch)
                stock.Add(new(p.Sku, p.Stock));
        }

        ingest.SetColumn("stock", stock);
        ingest.Complete(); // opens new generation, warms it, swaps live
    }
}
```

- `Boost` on `reviews` (`Log`) plus `rating` (`Linear`) breaks relevance ties toward well-reviewed items.
- `CategoryFields` + `CategoryWeight = 1000` ensures queries like `"running shoes"` rank actual shoes above shoe insoles or laces.

## 3. ASP.NET Core search and browse endpoints

Register `RapuCatalog` as a singleton, resolve `catalog["store"].Engine` per request (so requests follow rebuild swaps), and expose typed search and category browse endpoints.

```csharp title="Program.cs"
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Rapu;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(_ => RapuCatalog.Open(builder.Configuration["Search:Root"] ?? "data/catalog"));

var app = builder.Build();
app.Lifetime.ApplicationStopping.Register(() =>
    app.Services.GetRequiredService<RapuCatalog>().Commit());

const int PageSize = 24, MaxPages = 4;
HashSet<string> cardFields = ["brand", "color", "price", "rating", "reviews"];

// GET /api/search?q=trail+shoes&brand=Salomon&brand=Hoka&color=Black&size=10&minPrice=80&maxPrice=200&minRating=4&inStock=true&sort=popular&page=1
app.MapGet("/api/search", async (
    RapuCatalog catalog,
    string? q,
    [FromQuery] string[] brand,
    [FromQuery] string[] color,
    [FromQuery] string[] size,
    string? department,
    string? category,
    double? minPrice,
    double? maxPrice,
    double? minRating,
    bool inStock = false,
    string sort = "relevance",
    int page = 1,
    CancellationToken ct = default) =>
{
    if (string.IsNullOrWhiteSpace(q)) return Results.BadRequest("q is required.");
    if (page is < 1 or > MaxPages) return Results.BadRequest($"page must be 1..{MaxPages}.");
    if (!TryParseSort(sort, out var sortSpec)) return Results.BadRequest("Invalid sort.");

    var facets = new FacetQuery();
    if (brand.Length > 0) facets.Filter("brand").Values.AddRange(brand);
    if (color.Length > 0) facets.Filter("color").Values.AddRange(color);
    if (size.Length > 0)  facets.Filter("size").Values.AddRange(size);
    if (!string.IsNullOrEmpty(department)) facets.Filter("department").Values.Add(department);
    if (!string.IsNullOrEmpty(category))   facets.Filter("category").Values.Add(category);

    if (minPrice.HasValue || maxPrice.HasValue)
    {
        var f = facets.Filter("price");
        f.HasRange = true;
        if (minPrice.HasValue) f.Min = minPrice.Value;
        if (maxPrice.HasValue) f.Max = maxPrice.Value;
    }

    if (minRating.HasValue)
    {
        var f = facets.Filter("rating");
        f.HasRange = true;
        f.Min = minRating.Value;
    }

    if (inStock)
    {
        var f = facets.Filter("stock"); // filters against the live sidecar column
        f.HasRange = true;
        f.Min = 1;
    }

    // Sidebar counts (multi-select: each field ignores its own filter)
    facets.Requests.Add(new FacetRequest { Field = "department", Size = 20 });
    facets.Requests.Add(new FacetRequest { Field = "brand", Size = 25 });
    facets.Requests.Add(new FacetRequest { Field = "color", Size = 20 });
    facets.Requests.Add(new FacetRequest { Field = "size", Size = 20 });
    facets.Requests.Add(new FacetRequest { Field = "price" }); // returns min/max + histogram buckets

    var result = await RunQueryAsync(catalog, q, facets, sortSpec, page, cardFields, ct);
    return Results.Ok(result);
});

// GET /api/browse?category=Footwear+%E2%80%BA+Running+Shoes&sort=popular&page=1
app.MapGet("/api/browse", async (
    RapuCatalog catalog,
    string category,
    string sort = "popular",
    int page = 1,
    CancellationToken ct = default) =>
{
    if (page is < 1 or > MaxPages) return Results.BadRequest($"page must be 1..{MaxPages}.");
    if (!TryParseSort(sort, out var sortSpec)) return Results.BadRequest("Invalid sort.");

    var facets = new FacetQuery();
    facets.Filter("category").Values.Add(category);
    facets.Requests.Add(new FacetRequest { Field = "subcategory", Size = 30 });
    facets.Requests.Add(new FacetRequest { Field = "brand", Size = 25 });
    facets.Requests.Add(new FacetRequest { Field = "price" });

    // Empty query with filters + sort browses the category
    var result = await RunQueryAsync(catalog, "", facets, sortSpec, page, cardFields, ct);
    return Results.Ok(result);
});

app.Run();

static bool TryParseSort(string sort, out SortSpec? spec)
{
    spec = sort switch
    {
        "relevance"  => null,
        "popular"    => new SortSpec("reviews", Desc: true),
        "price-asc"  => new SortSpec("price", Desc: false),
        "price-desc" => new SortSpec("price", Desc: true),
        "rating"     => new SortSpec("rating", Desc: true),
        _            => null,
    };
    return sort == "relevance" || spec is not null;
}

static async Task<StoreResponse> RunQueryAsync(
    RapuCatalog catalog, string q, FacetQuery facets, SortSpec? sort,
    int page, HashSet<string> cardFields, CancellationToken ct)
{
    var engine = catalog[StoreIndexing.IndexName].Engine;
    var options = new SearchOptions
    {
        Limit = page * PageSize,
        Facets = facets,
        Sort = sort,
        Cancel = ct,
    };

    return await engine.ReadAsync(ix =>
    {
        var r = ix.Search(q, options);
        var slice = r.Hits.Skip((page - 1) * PageSize);

        // Product cards do not render text excerpts, so skip MakeSnippets.
        var items = slice.Select(h => new ProductHit(
            h.Id,
            h.Title,
            h.Pinned,
            h.MetaJson is string m ? JsonElement.Parse(m) : null,
            h.FacetsJsonOf(cardFields) is string f ? JsonElement.Parse(f) : null)).ToList();

        var keywordFacets = r.Facets!.Counts
            .Where(c => c.Values.Count > 0)
            .ToDictionary(
                c => c.Field,
                c => c.Values.Select(v => new FacetBucket(v.Value, v.Count)).ToList());

        var priceCount = r.Facets.Counts.FirstOrDefault(c => c.Field == "price");
        PriceRange? price = priceCount is { NumDocs: > 0 }
            ? new PriceRange(priceCount.Min, priceCount.Max, priceCount.Interval,
                priceCount.Buckets.Select(b => new HistogramBin(b.From, b.Count)).ToList())
            : null;

        return new StoreResponse(
            r.Total,
            r.Corrections.Count > 0 ? r.Corrections : null,
            items,
            keywordFacets,
            price);
    }, ct);
}

public sealed record ProductHit(string Sku, string Title, bool Pinned, JsonElement? Meta, JsonElement? Facets);
public sealed record FacetBucket(string Value, int Count);
public sealed record HistogramBin(double From, int Count);
public sealed record PriceRange(double Min, double Max, double Interval, List<HistogramBin> Buckets);
public sealed record StoreResponse(
    int Total,
    Dictionary<string, string>? DidYouMean,
    List<ProductHit> Products,
    Dictionary<string, List<FacetBucket>> Facets,
    PriceRange? Price);
```

Note the 8-field filter limit (`FacetQuery.MaxFilterFields`): the endpoint above can filter up to 8 fields at once (`brand`, `color`, `size`, `department`, `category`, `price`, `rating`, `stock`).

## 4. Live updates, stock, promotions, and personalization

### Product and inventory updates

```csharp
var engine = catalog[StoreIndexing.IndexName].Engine;

// Catalog changes: batch upserts and deletes (searchable immediately on return)
engine.Add(updatedProducts.Select(ProductMapping.ToDocument).ToList());
engine.Delete("sku-discontinued-01");

// Inventory feed: merge only changed SKUs without re-indexing any documents
engine.SetColumn("stock", new Dictionary<string, double>
{
    ["sku-1042"] = 0,   // now excluded by inStock=true
    ["sku-2210"] = 18,
}, merge: true);
```

If you prefer demoting out-of-stock products instead of hiding them, register an `IRankLayer` on startup that adds a bonus when `c.Number(hit, "stock") > 0` (see [Custom rank layers](ranking.md#custom-rank-layers-iranklayer)).

### Sponsored slots and shopper affinity

Pass ad placements via `SearchOptions.Pins` and shopper history via `SearchOptions.Prefer`:

```csharp
options.Pins = [new Pin("sku-1042", position: 1)]; // check Hit.Pinned to render a "Sponsored" badge

options.Prefer =
[
    new Preference("brand", "Hoka", weight: 4),
    new Preference(Preference.IdField, "sku-2210", weight: 6),
];
```

Do not cache responses containing `Prefer` under a shared cache key.

### Product variants (colourways and sizes)

If your catalogue indexes **one document per SKU or colourway** (instead of rolling colours/sizes into arrays on a parent doc), store a shared parent facet (e.g. `style_id` and/or `color_id`) and collapse at query time with [`DistinctField`](search.md#collapsing-variants-distinctfield):

```csharp
// One card per style: "red polo" automatically surfaces each style's Red photo and collapses sizes/shades
options.DistinctField = "style_id";
options.DistinctMax = 1; // pass null to show every SKU, or "color_id" for one card per colourway
```

`SearchResult.Total` and `FacetCount` counts deduplicate by group, and `Hit.GroupTotal` reports how many matching variants collapsed into each card (e.g. `"+4 colours"`).

## 5. Inspecting with the demo UI

To test a store dataset locally before building a frontend, `examples/amazon-products/` and `examples/amazon-reviews-2023/` include sample converters, `search.json`, and `display.json` for the demo card grid:

```sh
dotnet run examples/amazon-products/convert.cs -- products.jsonl data/products.jsonl
dotnet/publish/DocSearch.exe build data/products.jsonl data/index_store --segment-chunks 250000
cp examples/amazon-products/search.json data/index_store/
cp examples/amazon-products/display.json data/index_store/
dotnet/publish/DocSearch.exe serve data/index_store --port 8769 --name "Store"
```
