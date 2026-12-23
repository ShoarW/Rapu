namespace DocSearch.Tests;

/// <summary>Checksums (damage is found, not searched), the writer lock (one writer per folder) and the file size limits (a part too big is split).</summary>
public sealed class DurabilityTests : IDisposable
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

    static readonly RapuEngine.Options ReadOnly = new() { ReadOnly = true };

    /// <summary>An index of two segments, one doc deleted and a column, closed.</summary>
    string Build(out List<TDoc> docs)
    {
        string dir = NewDir();
        docs = new Corpus(31).Docs(1_200, "d");
        using (var ingest = Ingest.Create(dir, new Ingest.Options { SegmentChunks = 2_000 }))
        {
            ingest.Add(docs.Select(d => d.ToInput()));
            ingest.Complete();
            Assert.True(ingest.Segments.Count >= 2);
        }
        using (var e = RapuEngine.Open(dir))
        {
            Assert.True(e.Delete(docs[5].Id));
            e.SetColumn("rank", [new(docs[0].Id, 3)]);
            e.Commit();
        }
        return dir;
    }

    static void Flip(string path, long fromEnd)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        fs.Position = fs.Length - fromEnd;
        int b = fs.ReadByte();
        fs.Position = fs.Length - fromEnd;
        fs.WriteByte((byte)(b ^ 0x40));
    }

    /// <summary>How long the footer and tail are: the bytes before them are the body.</summary>
    static int FooterAndTail(string seg)
    {
        var all = File.ReadAllBytes(seg);
        return (int)BitConverter.ToUInt32(all.AsSpan(all.Length - 8)) + 8;
    }

    [Fact]
    public void DamageIsFound()
    {
        string dir = Build(out _);
        string seg = Directory.GetFiles(dir, "*.seg").Order().First(), store = Path.ChangeExtension(seg, ".store");
        using (var e = RapuEngine.Open(dir, ReadOnly))
        {
            var ok = e.Verify();
            Assert.True(ok.Segments >= 2);
            Assert.Equal(0, ok.WithoutChecksums);
            Assert.Empty(ok.Problems);
        }

        // One bit in the body of a segment (a length code: nothing the open reads): it opens, and Verify names the file.
        Flip(seg, FooterAndTail(seg) + 3);
        using (var e = RapuEngine.Open(dir, ReadOnly))
            Assert.Contains(Path.GetFileName(seg), Assert.Single(e.Verify().Problems));
        Assert.Throws<InvalidDataException>(() => RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true, VerifyOnOpen = true }));
        Flip(seg, FooterAndTail(seg) + 3);

        // One bit in the stored text.
        Flip(store, 10);
        using (var e = RapuEngine.Open(dir, ReadOnly))
            Assert.Contains(Path.GetFileName(store), Assert.Single(e.Verify().Problems));
        Flip(store, 10);
        using (var e = RapuEngine.Open(dir, ReadOnly)) Assert.Empty(e.Verify().Problems);

        // The footer holds the offsets everything is read by: a damaged one stops the open.
        Flip(seg, 20);
        Assert.Throws<InvalidDataException>(() => RapuEngine.Open(dir, ReadOnly));
        Flip(seg, 20);

        // Stored text cut short.
        var whole = File.ReadAllBytes(store);
        File.WriteAllBytes(store, whole[..^100]);
        Assert.Throws<InvalidDataException>(() => RapuEngine.Open(dir, ReadOnly));
        File.WriteAllBytes(store, whole);

        // Deletions: read on open, checked on open.
        string del = Assert.Single(Directory.GetFiles(dir, "*.del"));
        Flip(del, 1);
        Assert.Throws<InvalidDataException>(() => RapuEngine.Open(dir, ReadOnly));
        Flip(del, 1);

        // A damaged column is left out (and logged), the index still opens.
        var log = new List<string>();
        Flip(Path.Combine(dir, "rank.col"), 12);
        using (var e = RapuEngine.Open(dir, new RapuEngine.Options { ReadOnly = true, Log = log.Add }))
            Assert.Empty(e.Current.Columns);
        Assert.Contains(log, m => m.Contains("rank.col"));
        Flip(Path.Combine(dir, "rank.col"), 12);

        // Everything put back: as before, and writable.
        using (var e = RapuEngine.Open(dir))
        {
            Assert.Empty(e.Verify().Problems);
            Assert.Single(e.Current.Columns);
        }
    }

    [Fact]
    public void OneWriterPerFolder()
    {
        string dir = Build(out var docs);
        using (var writer = RapuEngine.Open(dir))
        {
            Assert.Throws<IOException>(() => RapuEngine.Open(dir));
            using (var reader = RapuEngine.Open(dir, ReadOnly)) // searching it meanwhile is fine
                Assert.Equal(docs.Count - 1, reader.Read(ix => ix.Stats().Docs));
            Assert.Throws<IOException>(() => RapuEngine.Open(dir));
        }
        using (RapuEngine.Open(dir)) { } // released with the engine

        string fresh = NewDir();
        using (var ingest = Ingest.Create(fresh))
        {
            Assert.Throws<IOException>(() => Ingest.Create(fresh));
            Assert.Throws<IOException>(() => RapuEngine.Open(fresh));
            ingest.Complete();
            using (RapuEngine.Open(fresh)) { } // a completed ingest has let go
        }

        string root = NewDir();
        using (var catalog = RapuCatalog.Open(root))
        {
            Assert.Throws<IOException>(() => RapuCatalog.Open(root));
            using var reading = RapuCatalog.Open(root, new RapuCatalog.Options { ReadOnly = true });
            Assert.Empty(reading.Names);
        }
        using (RapuCatalog.Open(root)) { }
    }

    [Fact]
    public void APartTooBigForOneFileIsSplit()
    {
        var corpus = new Corpus(37);
        var docs = corpus.Docs(2_500, "d");
        var qs = corpus.Queries(docs, 6);
        var inputs = docs.Select(d => d.ToInput()).ToList();

        string one = NewDir(), bySeg = NewDir(), byStore = NewDir();
        foreach (string d in new[] { one, bySeg, byStore }) Directory.CreateDirectory(d);
        int n = 0;
        string Name() => $"s{Interlocked.Increment(ref n):x4}";
        var whole = SegmentWriter.Write(new FolderStorage(one), Name, inputs, reorder: false, int.MaxValue);
        Assert.Single(whole);
        long segBytes = new FileInfo(Path.Combine(one, whole[0].Name + ".seg")).Length;
        long storeBytes = new FileInfo(Path.Combine(one, whole[0].Name + ".store")).Length;

        var log = new List<string>();
        var parts = SegmentWriter.Write(new FolderStorage(bySeg), Name, inputs, reorder: false, int.MaxValue, log.Add, maxSegBytes: segBytes / 3);
        Assert.True(parts.Count >= 3, $"{parts.Count} parts");
        Assert.Contains(log, m => m.Contains("as two segments"));
        Assert.Equal(docs.Count, parts.Sum(p => p.Docs));
        Assert.All(parts, p => Assert.True(new FileInfo(Path.Combine(bySeg, p.Name + ".seg")).Length <= segBytes / 3));
        // Nothing of the parts that were too big is left behind.
        Assert.Equal(parts.Select(p => p.Name + ".seg").Order(), Directory.GetFiles(bySeg, "*").Select(Path.GetFileName).Where(f => f!.EndsWith(".seg")).Order());

        var parts2 = SegmentWriter.Write(new FolderStorage(byStore), Name, inputs, reorder: false, int.MaxValue, maxStoreBytes: storeBytes / 2);
        Assert.True(parts2.Count >= 2);
        Assert.All(parts2, p => Assert.True(new FileInfo(Path.Combine(byStore, p.Name + ".store")).Length <= storeBytes / 2));

        // One doc cannot be split: the error says what did not fit.
        var ex = Assert.ThrowsAny<IOException>(() => SegmentWriter.Write(new FolderStorage(NewDirMade()), Name, inputs.Take(1).ToList(), false, int.MaxValue, maxSegBytes: 16));
        Assert.Contains("limit", ex.Message);

        Builder.WriteManifest(new FolderStorage(one), whole);
        Builder.WriteManifest(new FolderStorage(bySeg), parts);
        using var a = RapuEngine.Open(one, ReadOnly);
        using var b = RapuEngine.Open(bySeg, ReadOnly);
        Assert.Empty(b.Verify().Problems);
        var bad = new List<string>();
        double delta = 0;
        foreach (var q in qs.Append(""))
        {
            SearchOptions O() => new() { Cache = false, Fuzzy = false };
            bad.AddRange(Compare.Diff(Compare.ResultJson(q, a.Current.Search(q, O())), Compare.ResultJson(q, b.Current.Search(q, O())),
                anyPath: true, countsOnly: false, out _, ref delta));
        }
        Assert.True(bad.Count == 0, $"{bad.Count} differ:\n{string.Join("\n", bad.Take(5))}");
    }

    string NewDirMade()
    {
        string d = NewDir();
        Directory.CreateDirectory(d);
        return d;
    }
}
