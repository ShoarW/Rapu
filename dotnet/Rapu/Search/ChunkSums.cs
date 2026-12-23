namespace Rapu;

/// <summary>
/// Per-chunk sums for one term at a time (SeedFromBestBlocks), enumerated in insertion order. Reset is
/// O(1): slots carry the generation that filled them, so nothing is cleared between terms (a reused
/// Dictionary zeroed its whole bucket array on every Clear, once per term, segment and search).
/// </summary>
sealed class ChunkSums
{
    int[] table = new int[8192], gens = new int[8192];
    int[] keys = new int[4096];
    double[] vals = new double[4096];
    int gen = 1, mask = 8191, shift = 19;
    public int Count { get; private set; }

    public void Reset()
    {
        Count = 0;
        if (++gen == int.MaxValue)
        {
            Array.Clear(gens);
            gen = 1;
        }
    }

    public (int Chunk, double Sum) At(int i) => (keys[i], vals[i]);

    public void Add(int chunk, double v)
    {
        int h = (int)((uint)chunk * 0x9E3779B1u >> shift);
        while (gens[h] == gen)
        {
            int e = table[h];
            if (keys[e] == chunk)
            {
                vals[e] += v;
                return;
            }
            h = (h + 1) & mask;
        }
        if (Count == keys.Length)
        {
            Grow();
            Add(chunk, v);
            return;
        }
        gens[h] = gen;
        table[h] = Count;
        keys[Count] = chunk;
        vals[Count++] = v;
    }

    void Grow()
    {
        int n = Count;
        Array.Resize(ref keys, n * 2);
        Array.Resize(ref vals, n * 2);
        table = new int[n * 4];
        gens = new int[n * 4];
        mask = n * 4 - 1;
        shift = 32 - System.Numerics.BitOperations.Log2((uint)(n * 4));
        gen = 1;
        for (int e = 0; e < n; e++)
        {
            int h = (int)((uint)keys[e] * 0x9E3779B1u >> shift);
            while (gens[h] == gen) h = (h + 1) & mask;
            gens[h] = gen;
            table[h] = e;
        }
    }
}
