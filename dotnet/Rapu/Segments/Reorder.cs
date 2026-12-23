using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// Doc ordering by recursive graph bisection (Dhulipala et al., KDD 2016; the variant evaluated by
/// Mackenzie et al., ECIR 2019). Docs that share terms end up near each other, so postings gaps get
/// smaller (smaller index) and per-block score maxima vary more (block-max pruning skips more).
///
/// Input: a doc -&gt; terms graph in CSR form (off[d]..off[d+1] in terms). Output: a permutation,
/// order[newPosition] = doc.
///
/// Each level splits a range in two halves and, for a few iterations, swaps the docs whose moves
/// lower the log-gap cost the most: for a term with a docs among n1 on one side and b among n2 on the
/// other, cost = a*log2(n1/(a+1)) + b*log2(n2/(b+1)). Using delta[x] = (x+1)*log2(x+2) - x*log2(x+1),
/// move gains simplify to gL[t] = (ln1-ln2) - delta[a-1] + delta[b] and gR[t] = (ln2-ln1) + delta[a] - delta[b-1].
/// Halves are bisected in parallel, and the gain pass of large ranges is split across cores.
/// </summary>
internal static class Reorder
{
    const int IdxMask = (1 << 24) - 1; // local index space in low 24 bits of packed long sort keys (half ranges < 16M docs)
    const float GainScale = 1024f; // gains are quantized to 1/1024 for sorting only
    const int ParallelRange = 8192;
    static readonly int DefaultIters = int.TryParse(Tuning.Get("DOCSEARCH_BP_ITERS"), out int bi) ? bi : 20;

    sealed class Scratch(int nTerms)
    {
        public readonly int[] DegL = new int[nTerms], DegR = new int[nTerms], Touched = new int[nTerms];
        public readonly float[] GL = new float[nTerms], GR = new float[nTerms];
    }

    public static int[] Bp(int n, int[] off, int[] terms, int nTerms, int iterations = -1, int leafSize = 32)
    {
        if (iterations < 0) iterations = DefaultIters;
        leafSize = Math.Max(2, leafSize);
        if (n / 2 >= IdxMask) throw new ArgumentException("too many docs");
        var docs = new int[n];
        for (int i = 0; i < n; i++) docs[i] = i;
        // delta[x] = (x + 1) * log2(x + 2) - x * log2(x + 1), for x = 0..n
        var delta = new float[n + 1];
        double prevF = 0;
        for (int x = 0; x <= n; x++)
        {
            double nextF = (x + 1) * Math.Log2(x + 2);
            delta[x] = (float)(nextF - prevF);
            prevF = nextF;
        }
        var gains = new float[n];
        var keys = new long[n];
        var pool = new ConcurrentBag<Scratch>();

        int Bisect(int lo, int hi)
        {
            if (!pool.TryTake(out var s)) s = new Scratch(nTerms);
            int[] degL = s.DegL, degR = s.DegR, touched = s.Touched;
            float[] gL = s.GL, gR = s.GR;
            int mid = lo + ((hi - lo) >> 1);
            int n1 = mid - lo, n2 = hi - mid;
            int nt = 0;
            ref int tBase = ref MemoryMarshal.GetArrayDataReference(terms);
            ref int dL0 = ref MemoryMarshal.GetArrayDataReference(degL);
            ref int dR0 = ref MemoryMarshal.GetArrayDataReference(degR);
            for (int i = lo; i < hi; i++)
            {
                int d = docs[i];
                bool left = i < mid;
                for (int k = off[d], e = off[d + 1]; k < e; k++)
                {
                    int t = Unsafe.Add(ref tBase, k);
                    ref int dl = ref Unsafe.Add(ref dL0, t);
                    ref int dr = ref Unsafe.Add(ref dR0, t);
                    if (dl == 0 && dr == 0) touched[nt++] = t;
                    if (left) dl++;
                    else dr++;
                }
            }
            float dLn = (float)(Math.Log2(n1) - Math.Log2(n2));
            bool par = hi - lo >= ParallelRange;
            int minSwaps = Math.Max(8, (hi - lo) >> 9); // <0.2% docs moved after warm-up iterations
            for (int it = 0; it < iterations; it++)
            {
                void TermGains(int from, int to)
                {
                    ref float dl0 = ref MemoryMarshal.GetArrayDataReference(delta);
                    ref float gl0 = ref MemoryMarshal.GetArrayDataReference(gL);
                    ref float gr0 = ref MemoryMarshal.GetArrayDataReference(gR);
                    ref int td0 = ref MemoryMarshal.GetArrayDataReference(touched);
                    ref int degL0 = ref MemoryMarshal.GetArrayDataReference(degL);
                    ref int degR0 = ref MemoryMarshal.GetArrayDataReference(degR);
                    for (int k = from; k < to; k++)
                    {
                        int t = Unsafe.Add(ref td0, k);
                        int a = Unsafe.Add(ref degL0, t);
                        int b = Unsafe.Add(ref degR0, t);
                        Unsafe.Add(ref gl0, t) = a > 0 ? dLn - Unsafe.Add(ref dl0, a - 1) + Unsafe.Add(ref dl0, b) : 0f;
                        Unsafe.Add(ref gr0, t) = b > 0 ? -dLn + Unsafe.Add(ref dl0, a) - Unsafe.Add(ref dl0, b - 1) : 0f;
                    }
                }
                void DocGains(int from, int to)
                {
                    ref int tr0 = ref MemoryMarshal.GetArrayDataReference(terms);
                    ref float gl0 = ref MemoryMarshal.GetArrayDataReference(gL);
                    ref float gr0 = ref MemoryMarshal.GetArrayDataReference(gR);
                    for (int i = from; i < to; i++)
                    {
                        int d = docs[i];
                        ref float g0 = ref (i < mid ? ref gl0 : ref gr0);
                        float sum = 0f;
                        for (int k = off[d], e = off[d + 1]; k < e; k++) sum += Unsafe.Add(ref g0, Unsafe.Add(ref tr0, k));
                        gains[i] = sum;
                    }
                }
                if (par)
                {
                    int ntCopy = nt;
                    Parallel.For(0, (ntCopy + 16383) / 16384, c => TermGains(c * 16384, Math.Min(ntCopy, (c + 1) * 16384)));
                    Parallel.For(0, (hi - lo + 1023) / 1024, c => DocGains(lo + c * 1024, Math.Min(hi, lo + (c + 1) * 1024)));
                }
                else
                {
                    TermGains(0, nt);
                    DocGains(lo, hi);
                }
                // Keys: quantized descending gain in high 40 bits, local index in low 24 bits.
                void SortSide(int from, int to)
                {
                    for (int i = from; i < to; i++)
                    {
                        long q = (long)MathF.Round(-gains[i] * GainScale);
                        keys[i] = (q << 24) | (uint)(i - from);
                    }
                    Array.Sort(keys, from, to - from);
                }
                if (par) Parallel.Invoke(() => SortSide(lo, mid), () => SortSide(mid, hi));
                else
                {
                    SortSide(lo, mid);
                    SortSide(mid, hi);
                }
                int swaps = 0;
                for (int j = 0, m = Math.Min(n1, n2); j < m; j++)
                {
                    int li = lo + (int)(keys[lo + j] & IdxMask);
                    int ri = mid + (int)(keys[mid + j] & IdxMask);
                    if (gains[li] + gains[ri] <= 0f) break;
                    int dl = docs[li], dr = docs[ri];
                    for (int k = off[dl], e = off[dl + 1]; k < e; k++)
                    {
                        int t = Unsafe.Add(ref tBase, k);
                        Unsafe.Add(ref dL0, t)--;
                        Unsafe.Add(ref dR0, t)++;
                    }
                    for (int k = off[dr], e = off[dr + 1]; k < e; k++)
                    {
                        int t = Unsafe.Add(ref tBase, k);
                        Unsafe.Add(ref dR0, t)--;
                        Unsafe.Add(ref dL0, t)++;
                    }
                    docs[li] = dr;
                    docs[ri] = dl;
                    swaps++;
                }
                if (swaps == 0 || (it >= 6 && swaps < minSwaps)) break;
            }
            for (int k = 0; k < nt; k++)
            {
                int t = touched[k];
                degL[t] = 0;
                degR[t] = 0;
            }
            pool.Add(s);
            return mid;
        }

        void Recurse(int lo, int hi)
        {
            if (hi - lo <= leafSize) return;
            int mid = Bisect(lo, hi);
            if (hi - lo >= ParallelRange) Parallel.Invoke(() => Recurse(lo, mid), () => Recurse(mid, hi));
            else
            {
                Recurse(lo, mid);
                Recurse(mid, hi);
            }
        }

        Recurse(0, n);
        return docs;
    }
}
