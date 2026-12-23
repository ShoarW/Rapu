namespace Rapu;

/// <summary>
/// Score upper bounds of one postings list, for pruning (block-max), read from the list's skip table
/// (see Postings). Per block of 128 postings: the max over its postings of tf / (tf + K1(1-b) +
/// K1 b len/avgRef), i.e. the BM25 saturation term without the query weight, for the segment's own
/// average length.
///
/// Query time uses another average (global, it drifts as docs are added). With r = avgRef/avg:
/// if r &gt;= 1 every term only gets smaller; if r &lt; 1 the denominator shrinks by at most r, so the
/// term grows by at most 1/r. Hence bound * max(1, avg/avgRef) is always a valid upper bound.
/// </summary>
internal sealed class ListBounds
{
    /// <summary>Max over the whole list.</summary>
    public float Max;
    /// <summary>Per block max, and the block's last chunk id (ascending).</summary>
    public float[] Block = [];
    public uint[] Last = [];
    /// <summary>The block's first chunk id.</summary>
    public uint[] FirstId = [];
    /// <summary>Byte offset (in the segment buffer) of each block.</summary>
    public int[] Off = [];
    public int Df;

    /// <summary>Decode block b into ids/tfs; returns its posting count.</summary>
    public int DecodeBlock(SegBytes buf, int b, uint[] ids, uint[] tfs)
    {
        uint prev = b == 0 ? uint.MaxValue : Last[b - 1];
        int n = Math.Min(Postings.Block, Df - b * Postings.Block);
        return Postings.DecodeBlockAt(buf, Off[b], prev, n, ids, tfs);
    }

    public static ListBounds Read(SegBytes buf, int p, int df)
    {
        int nb = Postings.Blocks(df);
        var res = new ListBounds
        {
            Block = new float[nb], Last = new uint[nb], FirstId = new uint[nb], Off = new int[nb], Df = df,
        };
        if (nb == 1)
        {
            res.Block[0] = BitConverter.ToSingle(buf.AsSpan(p, 4));
            res.Off[0] = p + 4;
            var ids = new uint[Postings.Block];
            var tfs = new uint[Postings.Block];
            Postings.DecodeBlockAt(buf, p + 4, uint.MaxValue, df, ids, tfs);
            res.FirstId[0] = ids[0];
            res.Last[0] = ids[df - 1];
        }
        else
        {
            for (int b = 0; b < nb; b++)
            {
                res.Last[b] = BitConverter.ToUInt32(buf.AsSpan(p + 12 * b, 4));
                res.Off[b] = p + (int)BitConverter.ToUInt32(buf.AsSpan(p + 12 * b + 4, 4));
                res.Block[b] = BitConverter.ToSingle(buf.AsSpan(p + 12 * b + 8, 4));
                res.FirstId[b] = Postings.FirstIdAt(buf, res.Off[b], b == 0 ? uint.MaxValue : res.Last[b - 1]);
            }
        }
        float max = 0;
        foreach (float v in res.Block) max = Math.Max(max, v);
        res.Max = max;
        return res;
    }
}
