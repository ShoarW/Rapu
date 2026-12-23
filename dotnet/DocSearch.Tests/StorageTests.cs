namespace DocSearch.Tests;

/// <summary>Indexes kept somewhere other than a folder: every read and write goes through IIndexStorage / ICatalogStorage.</summary>
public sealed class StorageTests : IDisposable
{
    readonly List<string> dirs = new();

    string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), $"docsearch-test-{Guid.NewGuid():N}");
        dirs.Add(d);
        return d;
    }

    public void Dispose()
    {
        foreach (var d in dirs)
            try { Directory.Delete(d, true); } catch (IOException) { }
    }

    static DocInput Doc(string id, string text)
    {
        var d = new DocInput { Id = id, Title = id };
        d.Chunks.Add((text, null));
        return d;
    }

    static List<string> Ids(RapuEngine e, string q) =>
        e.Read(ix => ix.Search(q, new SearchOptions { Cache = false }).Hits.Select(h => h.Id).ToList());

    [Fact]
    public void AnIndexInMemoryAnswersLikeOneInAFolder()
    {
        var corpus = new Corpus(31);
        var docs = corpus.Docs(4_000, "d");
        var qs = corpus.Queries(docs, 8);
        var mem = new MemoryStorage();
        string dir = NewDir();
        foreach (var (storage, name) in new (IIndexStorage, string)[] { (mem, "memory"), (new FolderStorage(dir), "folder") })
        {
            using var ingest = Ingest.Create(storage, new Ingest.Options { Config = SearchConfig.Parse(IndexFixture.Config), SegmentChunks = 3_000 });
            ingest.Add(docs.Select(d => d.ToInput()));
            ingest.SetColumn("rank", docs.Select((d, i) => new KeyValuePair<string, double>(d.Id, i)));
            ingest.Complete();
        }
        Assert.False(Directory.Exists(Path.Combine(dir, "memory")));
        Assert.Contains("manifest.json", mem.List());
        Assert.True(mem.Bytes > 0);

        using var a = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true });
        using var b = RapuEngine.Open(mem, new RapuEngine.Options { ReadOnly = true });
        Assert.Empty(b.Verify().Problems);
        Assert.Equal(a.Current.Config.Source != null, b.Current.Config.Source != null);
        Assert.True(b.Current.Columns.ContainsKey("rank"));
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in qs)
        {
            SearchOptions O() => new() { Cache = false, Fuzzy = false };
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, a.Current.Search(q, O())), Compare.ResultJson(q, b.Current.Search(q, O())),
                anyPath: false, countsOnly: false, out _, ref delta));
        }
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
        // Stored text comes back from memory too.
        var hit = b.Read(ix => ix.Search(qs[0], new SearchOptions { Cache = false }).Hits.First());
        Assert.Equal(a.Read(ix => ix.Get(hit.Id)!.Value.Chunks.Select(c => c.Text).ToList()), b.Read(ix => ix.Get(hit.Id)!.Value.Chunks.Select(c => c.Text).ToList()));
    }

    [Fact]
    public void WritesSurviveReopeningAMemoryIndex()
    {
        var mem = new MemoryStorage();
        using (var e = RapuEngine.Open(mem))
        {
            Assert.Throws<IOException>(() => RapuEngine.Open(mem)); // one writer
            e.Add([Doc("a", "alpha apples"), Doc("b", "beta bananas")]);
            e.Commit();
            e.Add([Doc("c", "gamma grapes")]); // only in the write-ahead log
            e.Delete("b");
            e.SetColumn("rank", [new("a", 2), new("c", 1)]);
        }
        using (var e = RapuEngine.Open(mem))
        {
            Assert.Equal(["a"], Ids(e, "apples"));
            Assert.Empty(Ids(e, "bananas"));
            Assert.Equal(["c"], Ids(e, "grapes"));
            Assert.True(e.Current.Columns.ContainsKey("rank"));

            // search.json is read again when it changes.
            mem.WriteText("search.json", "{ \"fields\": { \"title\": 9 } }");
            e.CheckConfig(force: true);
            Assert.NotNull(e.Current.Config.Source);
            Assert.Null(e.ConfigError);
            for (int i = 0; i < 20; i++) e.Add([Doc("x" + i, "filler words " + i)]);
            e.Optimize();
        }
        using (var e = RapuEngine.Open(mem, new RapuEngine.Options { ReadOnly = true }))
        {
            Assert.Equal(["c"], Ids(e, "grapes"));
            Assert.Equal(22, e.Read(ix => ix.Stats().Docs)); // a, c and x0-x19
        }
        // Merged-away segments and old logs were removed.
        Assert.DoesNotContain(mem.List(), n => n.StartsWith("wal-1."));
    }

    [Fact]
    public void AStorageWithoutAddressesIsReadByRange()
    {
        var mem = new MemoryStorage();
        using (var ingest = Ingest.Create(mem))
        {
            ingest.Add([Doc("a", "alpha apples"), Doc("b", "beta bananas")]);
            ingest.Complete();
        }
        // Like a storage over HTTP: files are read by range only, and nothing can be written.
        var remote = new RangeOnly(mem);
        using var e = RapuEngine.Open(remote, new RapuEngine.Options { ReadOnly = true });
        Assert.Equal(["b"], Ids(e, "bananas"));
        Assert.Equal("beta bananas", e.Read(ix => ix.Get("b")!.Value.Chunks[0].Text));
        Assert.Empty(e.Verify().Problems);
        Assert.Throws<NotSupportedException>(() => RapuEngine.Open(remote));
    }

    [Fact]
    public void ACatalogInMemory()
    {
        var cs = new MemoryCatalogStorage();
        using (var catalog = RapuCatalog.Open(cs, new RapuCatalog.Options { RetireAfter = TimeSpan.Zero }))
        {
            var v1 = catalog.Create("products", new SearchConfig { TitleWeight = 9 });
            v1.Engine.Add([Doc("a", "red shoes")]);
            v1.Engine.SetColumn("rank", [new("a", 1)]);
            using (var ingest = catalog.Begin("products"))
            {
                ingest.Add([Doc("b", "blue shoes")]);
                ingest.Complete();
            }
            var v2 = catalog["products"];
            Assert.Equal(2, v2.Generation);
            Assert.Equal(["b"], Ids(v2.Engine, "shoes"));
            Assert.True(v2.Storage.Exists("search.json")); // came along from the old copy
            Assert.True(v2.Engine.Current.Columns.ContainsKey("rank"));
            for (int i = 0; i < 100 && cs.Copies("products").Contains(1); i++) Thread.Sleep(20);
            Assert.Equal([2], cs.Copies("products"));

            using (var abandoned = catalog.Begin("later")) abandoned.Add([Doc("z", "zzz")]);
            Assert.DoesNotContain("later", cs.Names());
            catalog.Commit();
        }
        using (var catalog = RapuCatalog.Open(cs))
        {
            Assert.Equal(["b"], Ids(catalog["products"].Engine, "shoes"));
            Assert.True(catalog.Drop("products"));
            Assert.Empty(cs.Names());
        }
    }

    /// <summary>Reads only, by range (Map gives no address); every write is refused.</summary>
    sealed class RangeOnly(IIndexStorage inner) : IIndexStorage
    {
        public string Location => "range:" + inner.Location;
        public IEnumerable<string> List() => inner.List();
        public bool Exists(string name) => inner.Exists(name);
        public long Version(string name) => inner.Version(name);
        public IStorageFile OpenRead(string name) => new File(inner.OpenRead(name));
        public IStorageOutput Create(string name) => throw new NotSupportedException();
        public IStorageLog OpenLog(string name) => throw new NotSupportedException();
        public void Delete(string name) => throw new NotSupportedException();
        public IDisposable LockForWriting() => throw new NotSupportedException();

        sealed class File(IStorageFile f) : IStorageFile
        {
            public long Length => f.Length;
            public int Read(Span<byte> buffer, long offset) => f.Read(buffer, offset);
            public nint Map() => 0;
            public void Dispose() => f.Dispose();
        }
    }
}

static class StorageTestExtensions
{
    public static void WriteText(this IIndexStorage s, string name, string text)
    {
        using var o = s.Create(name);
        o.Write(System.Text.Encoding.UTF8.GetBytes(text));
        o.Commit();
    }
}
