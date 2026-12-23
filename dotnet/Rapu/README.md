# Rapu

Rapu is rapid search for your own catalogue, inside your own .NET app. It indexes documents, products, pages, links or
records, and you can add and delete them while the index is in full use. There's no database or service to run,
because an index is a folder of files your app opens.

```sh
dotnet add package Rapu
```

```csharp
using Rapu;

using var engine = RapuEngine.Open("data/index");

var doc = new DocInput { Id = "sku-1042", Title = "Electric kettle 1.7 L", Facets = { ["type"] = "Product", ["price"] = 34.99 } }
    .AddChunk("Boils 1.7 litres in under four minutes. Auto shut-off and a removable limescale filter.");
engine.Add([doc]);                                         // searchable straight away

var titles = await engine.ReadAsync(ix =>
    ix.Search("electric kett", new SearchOptions { Limit = 10 })  // the last word is a prefix
      .Hits.Select(h => h.Title).ToList());
```

- Search as you type with typo tolerance, phrases, synonyms and "did you mean".
- Facets and filters with exact counts, ranges, histograms and category trees, plus sorting and paging.
- Add, update and delete while people search, with changes visible straight away and kept through a crash.
- Rebuild and swap in a fresh copy while searches continue.
- Boost by popularity, category, pins, per-user preferences or your own ranking code.
- Update numbers that change often (stock, prices, popularity) without re-indexing.

On a 16-core desktop, a median search takes 0.058 ms on Simple English Wikipedia, and 287,000 documents index in
about 13 s.

Rapu needs .NET 11, works with native AOT, and is MIT licensed.
