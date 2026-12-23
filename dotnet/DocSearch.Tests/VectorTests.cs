using System.Text.Json.Nodes;

namespace DocSearch.Tests;

/// <summary>
/// Dense vector storage (mmap'd RPV1 int8), SIMD search, RRF hybrid fusion, facet filtering,
/// live/frozen/merged lifecycle, and backward compatibility with non-vector indexes.
/// </summary>
public sealed class VectorTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), $"docsearch-vec-{Guid.NewGuid():N}");

    public VectorTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); }
        catch { }
    }

    static DocInput MakeDoc(string id, string title, string text, float[]? vec = null, string? cat = null, double? price = null)
    {
        var d = new DocInput { Id = id, Title = title, Vector = vec };
        d.AddChunk(text);
        if (cat != null) d.Facets["category"] = cat;
        if (price.HasValue) d.Facets["price"] = price.Value;
        return d;
    }

    static float[] Unit(params float[] v)
    {
        double s = 0;
        foreach (float x in v) s += (double)x * x;
        float inv = (float)(1.0 / Math.Sqrt(s));
        var r = new float[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = v[i] * inv;
        return r;
    }

    [Fact]
    public void PureVectorSearch_WorksInLiveAndFrozenSegments()
    {
        string d = Path.Combine(dir, "live-frozen");
        using (var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue }))
        {
            e.Add([
                MakeDoc("brie", "Triple Cream Brie", "Soft French style cheese", Unit(1, 0, 0, 0)),
                MakeDoc("quince", "Quince Paste", "Sweet fruit paste for cheese platters", Unit(0.85f, 0.52f, 0, 0)),
                MakeDoc("crackers", "Sea Salt Lavosh Crackers", "Crisp flatbread crackers", Unit(0.70f, 0.71f, 0, 0)),
                MakeDoc("soap", "Lavender Hand Soap", "Gentle botanical cleanser", Unit(0, 0, 0, 1)),
            ]);

            // Live segment (before Commit)
            var liveRes = e.Read(ix =>
            {
                Assert.Equal(4, ix.VectorDims);
                return ix.Search("", new SearchOptions { Vector = Unit(0.99f, 0.14f, 0, 0), Limit = 3 });
            });
            Assert.Equal("vector", liveRes.Path);
            Assert.Equal(["brie", "quince", "crackers"], liveRes.Hits.Select(h => h.Id).ToArray());
            Assert.True(liveRes.Hits[0].VectorScore > liveRes.Hits[1].VectorScore);
            Assert.True(liveRes.Hits[1].VectorScore > liveRes.Hits[2].VectorScore);

            e.Commit();
        }

        // Reopen from disk (frozen mmap'd RPV1 int8)
        using (var e = RapuEngine.Open(d, new RapuEngine.Options { ReadOnly = true }))
        {
            Assert.Empty(e.Verify().Problems);
            var frozenRes = e.Read(ix =>
            {
                Assert.Equal(4, ix.VectorDims);
                return ix.Search("", new SearchOptions { Vector = Unit(0.99f, 0.14f, 0, 0), Limit = 3 });
            });
            Assert.Equal("vector", frozenRes.Path);
            Assert.Equal(["brie", "quince", "crackers"], frozenRes.Hits.Select(h => h.Id).ToArray());
            Assert.InRange(frozenRes.Hits[0].VectorScore, 0.90f, 1.01f);
        }
    }

    [Fact]
    public void Int8Quantization_PreservesTopKOn768DimVectors()
    {
        string d = Path.Combine(dir, "dim768");
        const int dims = 768;
        const int nDocs = 300;
        var rng = new Random(42);
        float[] RandVec()
        {
            var v = new float[dims];
            for (int i = 0; i < dims; i++) v[i] = (float)(rng.NextDouble() * 2 - 1);
            return Unit(v);
        }

        var query = RandVec();
        var docs = new List<DocInput>(nDocs);
        var exact = new List<(string Id, float Cos)>(nDocs);

        for (int i = 0; i < nDocs; i++)
        {
            var v = RandVec();
            // Plant 10 strongly correlated vectors with descending similarity.
            if (i < 10)
            {
                float alpha = 0.95f - i * 0.05f;
                float beta = MathF.Sqrt(1 - alpha * alpha);
                for (int k = 0; k < dims; k++) v[k] = alpha * query[k] + beta * v[k];
                v = Unit(v);
            }
            float cos = 0;
            for (int k = 0; k < dims; k++) cos += query[k] * v[k];
            string id = $"doc-{i}";
            exact.Add((id, cos));
            docs.Add(MakeDoc(id, $"Product {i}", $"Description for product {i}", v));
        }

        using (var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue }))
        {
            e.Add(docs);
            e.Commit();
        }

        var expectedTop10 = exact.OrderByDescending(x => x.Cos).Take(10).ToList();
        using (var e = RapuEngine.Open(d, new RapuEngine.Options { ReadOnly = true }))
        {
            var r = e.Read(ix => ix.Search("", new SearchOptions { Vector = query, Limit = 10 }));
            Assert.Equal("vector", r.Path);
            Assert.Equal(expectedTop10.Select(x => x.Id).ToArray(), r.Hits.Select(h => h.Id).ToArray());
            for (int i = 0; i < 10; i++)
                Assert.True(MathF.Abs(r.Hits[i].VectorScore - expectedTop10[i].Cos) < 0.015f,
                    $"rank {i}: got {r.Hits[i].VectorScore}, expected {expectedTop10[i].Cos}");
        }
    }

    [Fact]
    public void VectorAndHybridSearch_HonorFacetFiltersAndRanges()
    {
        string d = Path.Combine(dir, "facets");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([
            MakeDoc("brie-exp", "Artisan French Brie", "Creamy soft cheese", Unit(1, 0, 0, 0), "Cheese", 24.0),
            MakeDoc("brie-cheap", "Everyday Brie", "Mild soft cheese", Unit(0.95f, 0.31f, 0, 0), "Cheese", 9.5),
            MakeDoc("quince", "Artisan Quince Paste", "Fruit paste for cheese", Unit(0.90f, 0.43f, 0, 0), "Condiments", 8.0),
            MakeDoc("wine", "Central Otago Pinot Noir", "Red wine", Unit(0, 0, 1, 0), "Wine", 32.0),
        ]);
        e.Commit();

        var fq = new FacetQuery
        {
            Filters =
            [
                new FacetFilter { Field = "category", Values = ["Cheese"] },
                new FacetFilter { Field = "price", HasRange = true, Max = 15 },
            ],
            Requests = [new FacetRequest { Field = "category" }],
        };
        var r = e.Read(ix => ix.Search("cheese platter", new SearchOptions
        {
            Vector = Unit(1, 0, 0, 0),
            HybridWeight = 0.5,
            Facets = fq,
            Limit = 10,
        }));
        Assert.Equal("hybrid", r.Path);
        Assert.Single(r.Hits);
        Assert.Equal("brie-cheap", r.Hits[0].Id);
        Assert.NotNull(r.Facets);
    }

    [Fact]
    public void HybridRrf_BalancesExactLexicalAndConceptualVector()
    {
        string d = Path.Combine(dir, "hybrid");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([
            MakeDoc("brie", "Over The Moon Triple Cream Brie", "Soft cow milk brie cheese", Unit(0.98f, 0.20f, 0, 0), "Cheese"),
            MakeDoc("camembert", "Over The Moon Camembert", "Rich white mould soft cheese", Unit(0.96f, 0.28f, 0, 0), "Cheese"),
            MakeDoc("quince", "Rutherford & Meyer Quince Paste", "Sweet fruit paste ideal with soft cheese", Unit(0.60f, 0.80f, 0, 0), "Condiments"),
            MakeDoc("crackers", "Fig & Olive Wafer Crackers", "Crisp crackers for entertaining", Unit(0.50f, 0.86f, 0, 0), "Crackers"),
            MakeDoc("detergent", "Eco Dishwashing Liquid", "Lemon scented dish soap", Unit(0, 0, 0, 1), "Household"),
        ]);
        e.Commit();

        // 1. Exact lexical query ("brie"): doc matching BOTH lexical and vector beats vector-only camembert.
        var exactHybrid = e.Read(ix => ix.Search("brie", new SearchOptions { Vector = Unit(0.97f, 0.24f, 0, 0), HybridWeight = 0.5 }));
        Assert.Equal("hybrid", exactHybrid.Path);
        Assert.Equal("brie", exactHybrid.Hits[0].Id);
        Assert.True(exactHybrid.Hits[0].VectorScore > 0.9f);
        // Semantic neighbor camembert still surfaces behind brie.
        Assert.Contains(exactHybrid.Hits, h => h.Id == "camembert");

        // 2. Conceptual query with zero lexical matches ("cheeseboard accompaniments"): vector hits fill results!
        var conceptual = e.Read(ix => ix.Search("cheeseboard accompaniments", new SearchOptions { Vector = Unit(0.55f, 0.83f, 0, 0), HybridWeight = 0.5, Limit = 3 }));
        Assert.Equal("hybrid", conceptual.Path);
        Assert.Equal(3, conceptual.Hits.Count);
        Assert.True(conceptual.Hits[0].Id is "quince" or "crackers");
        Assert.DoesNotContain(conceptual.Hits, h => h.Id == "detergent");

        // 3. HybridWeight = 0 stays pure lexical (0 hits for "cheeseboard accompaniments").
        var lexOnly = e.Read(ix => ix.Search("cheeseboard accompaniments", new SearchOptions { Vector = Unit(0.55f, 0.83f, 0, 0), HybridWeight = 0 }));
        Assert.Empty(lexOnly.Hits);

        // 4. HybridWeight = 1 runs pure vector even when query text is present.
        var vecOnly = e.Read(ix => ix.Search("detergent", new SearchOptions { Vector = Unit(0.98f, 0.20f, 0, 0), HybridWeight = 1.0, Limit = 2 }));
        Assert.Equal("vector", vecOnly.Path);
        Assert.Equal("brie", vecOnly.Hits[0].Id);
    }

    [Fact]
    public void Vectors_SurviveUpdatesDeletesAndOptimizeMerge()
    {
        string d = Path.Combine(dir, "merge");
        using (var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue }))
        {
            e.Add([
                MakeDoc("a", "Alpha Cheese", "Cheese", Unit(1, 0, 0, 0)),
                MakeDoc("b", "Beta Pasta", "Pasta", Unit(0, 1, 0, 0)),
            ]);
            e.Commit(); // segment 1

            e.Add([
                MakeDoc("b", "Beta Cheese Updated", "Now cheese", Unit(0.99f, 0.14f, 0, 0)),
                MakeDoc("c", "Gamma Wine", "Wine", Unit(0, 0, 1, 0)),
            ]);
            e.Delete("a");
            e.Commit(); // segment 2

            e.Optimize(); // merges segment 1 + 2 via ReadDoc -> must decode & re-encode vectors!
            Assert.Empty(e.Verify().Problems);
        }

        using (var e = RapuEngine.Open(d, new RapuEngine.Options { ReadOnly = true }))
        {
            Assert.Single(e.Read(ix => ix.SegmentStats()));
            var r = e.Read(ix => ix.Search("", new SearchOptions { Vector = Unit(1, 0, 0, 0), Limit = 5 }));
            Assert.DoesNotContain(r.Hits, h => h.Id == "a");
            Assert.Equal("b", r.Hits[0].Id);
            Assert.Equal("Beta Cheese Updated", r.Hits[0].Title);
            Assert.True(r.Hits[0].VectorScore > 0.95f);
        }
    }

    [Fact]
    public void NonVectorIndex_FallsBackToLexicalGracefully()
    {
        string d = Path.Combine(dir, "no-vec");
        using var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue });
        e.Add([MakeDoc("x", "Sourdough Loaf", "Artisan bread")]);
        e.Commit();

        var r = e.Read(ix => ix.Search("sourdough", new SearchOptions { Vector = Unit(1, 0, 0, 0), HybridWeight = 0.5 }));
        Assert.Single(r.Hits);
        Assert.Equal("x", r.Hits[0].Id);
        Assert.Equal(0f, r.Hits[0].VectorScore);
    }

    [Fact]
    public void IvfAnn_HighRecallFilteredFallbackAndMergePersistence()
    {
        string d = Path.Combine(dir, "ivf");
        const int dims = 128;
        const int nClusters = 20;
        const int perCluster = 60; // 1,200 docs
        var rng = new Random(123);

        float[] RandVec()
        {
            var v = new float[dims];
            for (int i = 0; i < dims; i++) v[i] = (float)(rng.NextDouble() * 2 - 1);
            return Unit(v);
        }

        var centers = Enumerable.Range(0, nClusters).Select(_ => RandVec()).ToArray();
        var docs = new List<DocInput>(nClusters * perCluster);
        for (int c = 0; c < nClusters; c++)
        {
            for (int j = 0; j < perCluster; j++)
            {
                var noise = RandVec();
                var v = new float[dims];
                for (int k = 0; k < dims; k++) v[k] = 0.85f * centers[c][k] + 0.15f * noise[k];
                v = Unit(v);
                string id = $"c{c}-{j}";
                // Plant a rare category ("Rare") only in cluster 19 so selective filter testing must probe across clusters.
                string cat = (c == 19 && j < 5) ? "Rare" : $"Cat{c % 4}";
                var doc = MakeDoc(id, $"Item {c}-{j}", $"Cluster {c} item {j}", v, cat, 10 + j);
                doc.Facets["style_id"] = $"style-{c}-{j / 3}";
                docs.Add(doc);
            }
        }

        int prevMin = VectorIndex.IvfMinDocs;
        VectorIndex.IvfMinDocs = 500;
        try
        {
            using (var e = RapuEngine.Open(d, new RapuEngine.Options { FreezeChunks = int.MaxValue }))
            {
                e.Add(docs);
                e.Commit();
                Assert.Empty(e.Verify().Problems);
                Assert.True(e.Current.Frozen[0].Data.Vectors!.IsIvf);

                // 1. Check ANN recall@10 across 10 cluster queries vs Exhaustive (all clusters).
                int matched = 0, total = 0;
                for (int q = 0; q < 10; q++)
                {
                    var qVec = centers[q];
                    var exact = e.Read(ix => ix.Search("", new SearchOptions { Vector = qVec, Limit = 10, Exhaustive = true }));
                    var ann = e.Read(ix => ix.Search("", new SearchOptions { Vector = qVec, Limit = 10, VectorProbes = 4 }));
                    var exactSet = exact.Hits.Select(h => h.Id).ToHashSet();
                    matched += ann.Hits.Count(h => exactSet.Contains(h.Id));
                    total += 10;
                }
                Assert.True((double)matched / total >= 0.95, $"IVF recall@10 too low: {matched}/{total}");

                // 2. Selective facet filter where all matching docs live in distant cluster 19: adaptive probing still finds all 5!
                var fq = new FacetQuery();
                fq.Filter("category").Values.Add("Rare");
                var filtered = e.Read(ix => ix.Search("", new SearchOptions { Vector = centers[0], Facets = fq, Limit = 5, VectorProbes = 2 }));
                Assert.Equal(5, filtered.Hits.Count);
                Assert.All(filtered.Hits, h => Assert.StartsWith("c19-", h.Id));

                // 3. Distinct collapsing works with RPV2 IVF.
                var dist = e.Read(ix => ix.Search("", new SearchOptions { Vector = centers[3], DistinctField = "style_id", Limit = 5 }));
                Assert.Equal(5, dist.Hits.Count);
                var styles = dist.Hits.Select(h => h.GetFacets()["style_id"]!.GetValue<string>()).ToHashSet();
                Assert.Equal(5, styles.Count);

                // 4. Add a 2nd segment and Optimize (merge): RPV2 Decode + re-encode preserves vectors & checksums!
                e.Add([MakeDoc("extra", "Extra Item", "Extra", centers[0], "Cat0", 5)]);
                e.Commit();
                e.Optimize();
                Assert.Empty(e.Verify().Problems);
                Assert.True(e.Current.Frozen[0].Data.Vectors!.IsIvf);
                var afterMerge = e.Read(ix => ix.Search("", new SearchOptions { Vector = centers[0], Limit = 3 }));
                Assert.Equal("extra", afterMerge.Hits[0].Id);
            }
        }
        finally
        {
            VectorIndex.IvfMinDocs = prevMin;
        }
    }
}
