namespace DocSearch.Tests;

/// <summary>The id map keys by a hash of the id: colliding ids must still each find their own doc.</summary>
public sealed class IdMapTests
{
    static (LiveSegment Seg, string[] Ids) Docs(int n)
    {
        var seg = new LiveSegment();
        var ids = Enumerable.Range(0, n).Select(i => $"doc-{i}").ToArray();
        foreach (var id in ids) seg.Add(new DocInput { Id = id, Title = id, Chunks = { ("text " + id, null) } });
        return (seg, ids);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // every id has the same hash: all but one go to the spill table
    public void FindsSetsAndRemoves(bool collide)
    {
        var (seg, ids) = Docs(200);
        var map = collide ? new IdMap(_ => 42) : new IdMap();
        for (int i = 0; i < ids.Length; i++) map.Set(ids[i], seg, i);
        Assert.Equal(ids.Length, map.Count);
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.True(map.TryGet(ids[i], out var loc));
            Assert.Same(seg, loc.Seg);
            Assert.Equal(i, loc.Ord);
        }
        Assert.False(map.TryGet("doc-x", out _));
        Assert.False(map.Remove("doc-x", out _));

        // Remove every third (including the one that owns the hash when colliding), move the rest.
        var (seg2, _) = Docs(200);
        for (int i = 0; i < ids.Length; i++)
        {
            if (i % 3 == 0)
            {
                Assert.True(map.Remove(ids[i], out var old));
                Assert.Equal(i, old.Ord);
            }
            else map.Set(ids[i], seg2, i);
        }
        map.Forget(seg);
        for (int i = 0; i < ids.Length; i++)
        {
            bool found = map.TryGet(ids[i], out var loc);
            Assert.Equal(i % 3 != 0, found);
            if (found)
            {
                Assert.Same(seg2, loc.Seg);
                Assert.Equal(i, loc.Ord);
            }
        }
        // Re-adding a removed id works, colliding or not.
        map.Set(ids[0], seg2, 0);
        Assert.True(map.TryGet(ids[0], out var back));
        Assert.Equal(0, back.Ord);
    }
}
