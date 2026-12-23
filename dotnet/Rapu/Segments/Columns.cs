using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// A column: one number per doc, kept beside the index (&lt;name&gt;.col) instead of inside the docs, so it can be
/// replaced on its own: no doc is re-posted, no segment rewritten. Wherever a number field is named (search.json
/// "boost", sort=, range=, a rank layer), a column of that name is read instead of the docs' own facet.
///
/// Values are keyed by a 64-bit hash of the doc id (IdMap.Hash), sorted, so a column costs 16 bytes per entry
/// and holds no strings; it applies to whichever docs carry those ids, now or later. Each segment turns it
/// into one double per doc (NaN: none) the first time a search needs it, and again after a merge.
/// Immutable: a change makes a new Column.
/// </summary>
internal sealed class Column
{
    public readonly string Name;
    readonly ulong[] keys;
    readonly double[] vals;

    Column(string name, ulong[] keys, double[] vals)
    {
        Name = name;
        this.keys = keys;
        this.vals = vals;
    }

    /// <summary>Entries (doc ids with a value).</summary>
    public int Count => keys.Length;

    internal bool TryGet(ulong idHash, out double v)
    {
        int i = Array.BinarySearch(keys, idHash);
        v = i >= 0 ? vals[i] : double.NaN;
        return i >= 0;
    }

    /// <summary>Letters, digits, "_", "-", ".": a column is a file name and a parameter value.</summary>
    public static bool ValidName(string name)
    {
        if (name.Length is 0 or > 64) return false;
        foreach (char c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) return false;
        return name[0] != '.';
    }

    /// <summary>`values` over `from` (null: from nothing). A NaN value removes the id.</summary>
    internal static Column Build(string name, Column? from, IEnumerable<KeyValuePair<string, double>> values)
    {
        var map = new Dictionary<ulong, double>(from?.Count ?? 0);
        if (from != null)
            for (int i = 0; i < from.keys.Length; i++) map[from.keys[i]] = from.vals[i];
        foreach (var (id, v) in values)
        {
            ulong h = IdMap.Hash(id);
            if (double.IsNaN(v)) map.Remove(h);
            else map[h] = v;
        }
        var keys = new ulong[map.Count];
        var vals = new double[map.Count];
        map.Keys.CopyTo(keys, 0);
        map.Values.CopyTo(vals, 0);
        Array.Sort(keys, vals);
        return new Column(name, keys, vals);
    }

    const ulong Magic = 0x314C4F435346UL; // "FSCOL1"
    const uint SumMark = 0x4B435346; // "FSCK"

    /// <summary>Written whole, then put in place (IStorageOutput.Commit): a crash leaves the old file or the new one.</summary>
    internal void Save(IIndexStorage storage, string file)
    {
        using var o = storage.Create(file);
        Span<byte> head = stackalloc byte[16];
        MemoryMarshal.Write(head, Magic);
        MemoryMarshal.Write(head[8..], (long)keys.Length);
        o.Write(head);
        o.Write(MemoryMarshal.AsBytes(keys.AsSpan()));
        o.Write(MemoryMarshal.AsBytes(vals.AsSpan()));
        // A checksum of everything above, and a mark that it is there (files written before had neither).
        Span<byte> sum = stackalloc byte[8];
        MemoryMarshal.Write(sum, Crc.Add(Crc.Add(Crc.Of(head), MemoryMarshal.AsBytes(keys.AsSpan())), MemoryMarshal.AsBytes(vals.AsSpan())));
        MemoryMarshal.Write(sum[4..], SumMark);
        o.Write(sum);
        o.Commit();
    }

    /// <summary>`file`: the column's file name (&lt;column&gt;.col).</summary>
    internal static Column Load(IIndexStorage storage, string file)
    {
        using var f = storage.OpenRead(file);
        Span<byte> head = stackalloc byte[16];
        f.ReadExactly(head, 0, file);
        long n = MemoryMarshal.Read<long>(head[8..]);
        bool summed = f.Length == 16 + n * 16 + 8;
        if (MemoryMarshal.Read<ulong>(head) != Magic || n < 0 || (!summed && f.Length != 16 + n * 16))
            throw new InvalidDataException($"{file}: not a column file");
        var keys = new ulong[n];
        var vals = new double[n];
        f.ReadExactly(MemoryMarshal.AsBytes(keys.AsSpan()), 16, file);
        f.ReadExactly(MemoryMarshal.AsBytes(vals.AsSpan()), 16 + n * 8, file);
        if (summed)
        {
            Span<byte> sum = stackalloc byte[8];
            f.ReadExactly(sum, 16 + n * 16, file);
            uint crc = Crc.Add(Crc.Add(Crc.Of(head), MemoryMarshal.AsBytes(keys.AsSpan())), MemoryMarshal.AsBytes(vals.AsSpan()));
            if (MemoryMarshal.Read<uint>(sum[4..]) != SumMark || MemoryMarshal.Read<uint>(sum) != crc)
                throw new InvalidDataException($"{file}: the checksum does not match (the file is damaged)");
        }
        return new Column(Path.GetFileNameWithoutExtension(file), keys, vals);
    }
}

/// <summary>The index's columns by name: one object shared with every segment, its map replaced whole on a change.</summary>
sealed class ColumnHolder
{
    public volatile Dictionary<string, Column> Map = new(StringComparer.Ordinal);
}

/// <summary>A column as one segment sees it: a value per doc ordinal (NaN: none).</summary>
sealed class ColumnValues(Column source, double[] v)
{
    public readonly Column Source = source;
    public readonly double[] V = v;
    (double[] Nums, int[] Docs)? sorted;

    /// <summary>The values in ascending order with their docs (docs without one left out): ranges by binary search. Built on first use.</summary>
    public (double[] Nums, int[] Docs) Sorted()
    {
        if (sorted is { } s) return s;
        lock (this)
        {
            if (sorted is { } s2) return s2;
            int n = 0;
            foreach (double x in V) if (!double.IsNaN(x)) n++;
            var nums = new double[n];
            var docs = new int[n];
            n = 0;
            for (int d = 0; d < V.Length; d++)
                if (!double.IsNaN(V[d]))
                {
                    nums[n] = V[d];
                    docs[n++] = d;
                }
            Array.Sort(nums, docs);
            sorted = (nums, docs);
            return (nums, docs);
        }
    }
}
