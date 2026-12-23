namespace DocSearch.Tests;

/// <summary>Stored text comes back exactly as written, whatever the store's layout (zstd records here).</summary>
[Collection("index")]
public sealed class StoreTests(IndexFixture fx)
{
    [Fact]
    public void EveryChunkReadsBackAsWritten()
    {
        var ix = fx.Ix;
        Assert.NotEmpty(ix.Frozen);
        Assert.All(ix.Frozen, s => Assert.True(s.Data.StoreCompressed, $"{s.Name}: store not compressed"));
        ix.Lock.EnterReadLock();
        try
        {
            foreach (var (id, d) in fx.Docs)
            {
                var got = ix.Get(id);
                Assert.NotNull(got);
                Assert.Equal(d.Chunks, got.Value.Chunks.Select(c => c.Text));
            }
        }
        finally
        {
            ix.Lock.ExitReadLock();
        }
    }
}
