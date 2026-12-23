# Rapu.Http: the demo server

The demo that `DocSearch serve` runs: a JSON API, the web UI in `client/`, and the docs site at `/docs`. Use it to
look at an index, try queries and tune its `search.json`.

It is a sample to read, not a package to use. Don't reference this project from your app or build a front end
against its routes: they are shaped for the demo UI and change with it. Your app calls the library
(`dotnet/Rapu`) from its own endpoints, with its own parameters, response shapes and authorization. The docs
show how: `docs/hosting.md` ("ASP.NET Core & hosting") builds search and browse endpoints for ASP.NET Core.

It uses the library's public API only, so every call it makes is one your app can make:

```
RapuHttp.cs      routes, the web UI's files, the docs routes, `serve` and `serve --catalog`
Api/SearchApi.cs       one index: query string in, JSON bytes out. Every search option in use, snippets,
                       profiles, writing JSON straight to bytes
Api/CatalogApi.cs      named indexes, and rebuilds sent in parts
Api/ResponseCache.cs   finished responses keyed by index generation, bounded in bytes (SIEVE eviction)
Docs/DocsSite.cs       /docs: docs/*.md as pages, with search on Rapu over an in-memory index of the docs
Docs/Markdown.cs       GitHub-flavoured Markdown to HTML
```

Its routes and parameters are listed in `docs/demo.md` ("Demo server & web UI").
