namespace Rapu;

/// <summary>
/// Every distinct term of the frozen segments (both fields), sorted ordinally, with summed df.
/// Terms are packed into one char buffer (offsets in `off`), so probing a term is one array read
/// instead of chasing a string object.
///
/// Typo-tolerant lookup walks the sorted array as an implicit trie: terms sharing a prefix are a
/// contiguous range, and a node's children are found by galloping on the next character, so the
/// trie costs no memory beyond the sorted array. The walk is driven by a Levenshtein automaton
/// (LevDfa, built lazily per query word): a step is one table lookup, and in states where only a few
/// characters can still match (the edit budget is used up) the walk seeks straight to those
/// children instead of visiting all of them. FuzzyDp is the plain edit-distance walk it replaced
/// (same results, kept as the reference).
/// </summary>
internal sealed class Vocabulary
{
    readonly char[] buf;
    readonly int[] off; // term i = buf[off[i] .. off[i+1])
    readonly int[] dfs;

    public delegate void RangeFound(int lo, int hi, int dist);

    public int Count => dfs.Length;
    /// <summary>Heap bytes: the terms, their dfs and the trie.</summary>
    public long Bytes => buf.Length * 2L + (off.Length + dfs.Length) * 4L + tLabel.Length * 2L + (tFirst.Length + tCount.Length + tLo.Length + tHi.Length) * 4L;
    /// <summary>Distinct terms before the MinDf cut (diagnostics).</summary>
    public int AllTerms { get; private init; }
    public string Term(int i) => new(buf, off[i], off[i + 1] - off[i]);
    public int DfAt(int i) => dfs[i];
    ReadOnlySpan<char> Span(int i) => buf.AsSpan(off[i], off[i + 1] - off[i]);
    int Len(int i) => off[i + 1] - off[i];
    char At(int i, int d) => buf[off[i] + d];

    Vocabulary(char[] buf, int[] off, int[] dfs)
    {
        this.buf = buf;
        this.off = off;
        this.dfs = dfs;
    }

    /// <summary>Terms seen fewer than this many times are left out: they're never typo candidates.</summary>
    public const int MinDf = 2;

    /// <summary>
    /// Parallel streaming k-way merge over the frozen segments' already-sorted UTF-8 dictionaries:
    /// zero Dictionary&lt;string, int&gt;, zero per-term string allocations, and terms with df &lt; minDf are
    /// discarded on the fly without allocating anything.
    /// </summary>
    public static Vocabulary Build(IEnumerable<SegmentData> segs, int minDf = MinDf)
    {
        var list = segs.Where(s => s.NumTerms > 0).ToArray();
        if (list.Length == 0) return new Vocabulary([], [0], []) { AllTerms = 0 };

        long totalTerms = 0;
        var biggest = list[0];
        foreach (var s in list)
        {
            totalTerms += s.NumTerms;
            if (s.NumTerms > biggest.NumTerms) biggest = s;
        }

        int nr = totalTerms >= 200_000 && biggest.DictBlockCount >= 4
            ? Math.Min(Math.Min(32, Environment.ProcessorCount), biggest.DictBlockCount / 2)
            : 1;
        var cuts = new byte[nr - 1][];
        for (int i = 1; i < nr; i++)
            cuts[i - 1] = biggest.DictBlockFirstTerm((int)((long)biggest.DictBlockCount * i / nr));

        var rChars = new char[nr][];
        var rLens = new int[nr][];
        var rDfs = new int[nr][];
        var rAll = new int[nr];
        var rSurr = new bool[nr];

        Parallel.For(0, nr, ri =>
        {
            byte[]? loKey = ri > 0 ? cuts[ri - 1] : null;
            byte[]? hiKey = ri + 1 < nr ? cuts[ri] : null;
            int ns = list.Length;
            var streams = new SegmentData.TermStream[ns];
            var heap = new PriorityQueue<int, int>(ns, new StreamComparer(streams));
            for (int si = 0; si < ns; si++)
            {
                int startBlk = loKey != null ? list[si].FindStartBlock(loKey) : 0;
                var st = list[si].OpenTermStream(startBlk);
                bool ok = st.MoveNext();
                if (loKey != null)
                {
                    while (ok && st.TermSpan.SequenceCompareTo(loKey) < 0) ok = st.MoveNext();
                }
                if (ok && (hiKey == null || st.TermSpan.SequenceCompareTo(hiKey) < 0))
                {
                    streams[si] = st;
                    heap.Enqueue(si, si);
                }
            }

            var chars = new List<char>(1 << 16);
            var lens = new List<int>(1 << 14);
            var dfsOut = new List<int>(1 << 14);
            Span<byte> curBytes = stackalloc byte[256];
            Span<char> curChars = stackalloc char[256];
            int all = 0;
            bool hasSurr = false;

            while (heap.Count > 0)
            {
                int first = heap.Dequeue();
                var st0 = streams[first];
                int curLen = st0.Len;
                st0.TermSpan.CopyTo(curBytes);
                int df = st0.Df;
                if (st0.MoveNext() && (hiKey == null || st0.TermSpan.SequenceCompareTo(hiKey) < 0))
                    heap.Enqueue(first, first);

                while (heap.Count > 0)
                {
                    int next = heap.Peek();
                    var stN = streams[next];
                    if (!stN.TermSpan.SequenceEqual(curBytes[..curLen])) break;
                    heap.Dequeue();
                    df += stN.Df;
                    if (stN.MoveNext() && (hiKey == null || stN.TermSpan.SequenceCompareTo(hiKey) < 0))
                        heap.Enqueue(next, next);
                }
                if (df == 0) continue;
                all++;
                if (df < minDf) continue;
                int cn = System.Text.Encoding.UTF8.GetChars(curBytes[..curLen], curChars);
                for (int k = 0; k < cn; k++)
                {
                    char c = curChars[k];
                    if (char.IsSurrogate(c)) hasSurr = true;
                    chars.Add(c);
                }
                lens.Add(cn);
                dfsOut.Add(df);
            }
            rChars[ri] = chars.ToArray();
            rLens[ri] = lens.ToArray();
            rDfs[ri] = dfsOut.ToArray();
            rAll[ri] = all;
            rSurr[ri] = hasSurr;
        });

        int totalKeep = 0, totalAll = 0;
        long totalChars = 0;
        bool anySurr = false;
        for (int ri = 0; ri < nr; ri++)
        {
            totalKeep += rDfs[ri].Length;
            totalAll += rAll[ri];
            totalChars += rChars[ri].Length;
            if (rSurr[ri]) anySurr = true;
        }

        var buf = new char[totalChars];
        var off = new int[totalKeep + 1];
        var dfs = new int[totalKeep];
        int cp = 0, tp = 0;
        for (int ri = 0; ri < nr; ri++)
        {
            rChars[ri].CopyTo(buf, cp);
            var ls = rLens[ri];
            var ds = rDfs[ri];
            for (int i = 0; i < ls.Length; i++)
            {
                off[tp] = cp;
                cp += ls[i];
                dfs[tp++] = ds[i];
            }
            rChars[ri] = null!;
            rLens[ri] = null!;
            rDfs[ri] = null!;
        }
        off[totalKeep] = cp;

        // UTF-8 byte order matches UTF-16 ordinal order for all BMP code points; only re-sort if a supplementary
        // code point (surrogate pair) appeared so LowerBound and BuildTrie stay exact in UTF-16 ordinal order.
        if (anySurr && totalKeep > 1)
        {
            var ord = new int[totalKeep];
            for (int i = 0; i < totalKeep; i++) ord[i] = i;
            Array.Sort(ord, (a, b) =>
                buf.AsSpan(off[a], off[a + 1] - off[a]).SequenceCompareTo(buf.AsSpan(off[b], off[b + 1] - off[b])));
            var sBuf = new char[totalChars];
            var sOff = new int[totalKeep + 1];
            var sDfs = new int[totalKeep];
            int wp = 0;
            for (int i = 0; i < totalKeep; i++)
            {
                int src = ord[i];
                int len = off[src + 1] - off[src];
                sOff[i] = wp;
                buf.AsSpan(off[src], len).CopyTo(sBuf.AsSpan(wp));
                wp += len;
                sDfs[i] = dfs[src];
            }
            sOff[totalKeep] = wp;
            buf = sBuf;
            off = sOff;
            dfs = sDfs;
        }

        var v = new Vocabulary(buf, off, dfs) { AllTerms = totalAll };
        v.BuildTrie();
        return v;
    }

    sealed class StreamComparer(SegmentData.TermStream[] streams) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            int c = streams[a].TermSpan.SequenceCompareTo(streams[b].TermSpan);
            return c != 0 ? c : a.CompareTo(b);
        }
    }

    /// <summary>First index whose term is &gt;= t.</summary>
    int LowerBound(ReadOnlySpan<char> t)
    {
        int lo = 0, hi = dfs.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (Span(mid).SequenceCompareTo(t) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public int IndexOf(string t)
    {
        int i = LowerBound(t);
        return i < dfs.Length && Span(i).SequenceEqual(t) ? i : -1;
    }

    public int Df(string t)
    {
        int i = IndexOf(t);
        return i >= 0 ? dfs[i] : 0;
    }

    /// <summary>[lo, hi) of the terms starting with p.</summary>
    public (int Lo, int Hi) PrefixRange(string p)
    {
        int lo = LowerBound(p), hi = dfs.Length, a = lo;
        while (a < hi)
        {
            int mid = (a + hi) >>> 1;
            if (Span(mid).StartsWith(p)) a = mid + 1;
            else hi = mid;
        }
        return (lo, a);
    }

    /// <summary>End of the run of terms in [i, hi) whose char at depth d is c (terms[i][d] == c). Gallops.</summary>
    int RunEnd(int i, int hi, int d, char c)
    {
        if (At(hi - 1, d) == c) return hi; // the only (remaining) child
        int step = 1, lo = i + 1;
        while (lo + step < hi && At(lo + step - 1, d) == c)
        {
            lo += step;
            step <<= 1;
        }
        int end = Math.Min(hi, lo + step);
        while (lo < end)
        {
            int mid = (lo + end) >>> 1;
            if (At(mid, d) == c) lo = mid + 1;
            else end = mid;
        }
        return lo;
    }

    /// <summary>
    /// Terms within `k` edits (Damerau: adjacent swaps count once) of `w`, first character fixed.
    /// Whole-word mode: reports (i, i+1, dist) for each term within k. Prefix mode (typo-tolerant
    /// search-as-you-type): reports ranges [lo, hi) of terms sharing a prefix within k edits of w,
    /// at the smallest distance found along each path.
    /// </summary>
    public void Fuzzy(string w, int k, bool prefix, RangeFound found)
    {
        if (w.Length == 0 || dfs.Length == 0) return;
        // The root's child for the first character (fixed).
        int c = Array.BinarySearch(tLabel, tFirst[0], tCount[0], w[0]);
        if (c < 0) return;
        var dfa = LevDfa.Acquire(w, k);
        try
        {
            int s = dfa.Next(dfa.Start, w[0]);
            if (s < 0) return;
            new TrieWalker(this, dfa, w.Length, k, prefix, found).Walk(c, 1, s, int.MaxValue);
        }
        finally { dfa.Release(); }
    }

    /// <summary>The same walk over the sorted array as an implicit trie (reference for the explicit trie).</summary>
    public void FuzzyImplicit(string w, int k, bool prefix, RangeFound found)
    {
        if (w.Length == 0 || dfs.Length == 0) return;
        var (lo, hi) = PrefixRange(w[..1]);
        if (lo >= hi) return;
        var dfa = LevDfa.Acquire(w, k);
        try
        {
            int s = dfa.Next(dfa.Start, w[0]); // first character fixed
            if (s < 0) return;
            new DfaWalker(this, dfa, w.Length, k, prefix, found).Walk(1, lo, hi, s, int.MaxValue);
        }
        finally { dfa.Release(); }
    }

    sealed class DfaWalker(Vocabulary v, LevDfa dfa, int m, int k, bool prefix, RangeFound found)
    {
        public void Walk(int d, int lo, int hi, int s, int collected)
        {
            int dist = dfa.Dist(s);
            if (!prefix)
            {
                if (v.Len(lo) == d && dist <= k) found(lo, lo + 1, dist);
            }
            else if (dist <= k && dist < collected)
            {
                found(lo, hi, dist);
                collected = dist;
                if (dist == 0) return; // descendants can't do better
            }
            if (d >= m + k) return;
            int i = lo;
            if (v.Len(i) == d) i++;
            if (i >= hi) return;
            if (dfa.OtherLive(s))
            {
                // Any character can continue: visit every child.
                while (i < hi)
                {
                    char c = v.At(i, d);
                    int j = v.RunEnd(i, hi, d, c);
                    int t = dfa.Next(s, c);
                    if (t >= 0) Walk(d + 1, i, j, t, collected);
                    i = j;
                }
                return;
            }
            // Only some of the word's characters can continue: seek to those children (ascending).
            var live = dfa.LiveChars(s);
            for (int x = 0; x < live.Length && i < hi; x++)
            {
                char c = live[x];
                i = v.SeekChar(i, hi, d, c);
                if (i >= hi) break;
                if (v.At(i, d) != c) continue;
                int j = v.RunEnd(i, hi, d, c);
                Walk(d + 1, i, j, dfa.Next(s, c), collected);
                i = j;
            }
        }
    }

    // --- explicit trie ------------------------------------------------------------------------
    // Node n spans the terms [tLo[n], tHi[n]) sharing its prefix; its children are nodes
    // tFirst[n] .. tFirst[n] + tCount[n] (BFS order, so contiguous), labels ascending. Built once per
    // vocabulary; the walk then reads children directly instead of galloping over the term array.
    char[] tLabel = [];
    int[] tFirst = [], tCount = [], tLo = [], tHi = [];
    public int TrieNodes { get; private set; }

    void BuildTrie()
    {
        int est = Math.Max(16, dfs.Length * 2);
        var label = new List<char>(est) { '\0' };
        var lo = new List<int>(est) { 0 };
        var hi = new List<int>(est) { dfs.Length };
        var depth = new List<int>(est) { 0 };
        var first = new List<int>(est);
        var count = new List<int>(est);
        for (int n = 0; n < lo.Count; n++)
        {
            int d = depth[n], i = lo[n], h = hi[n];
            if (i < h && Len(i) == d) i++; // the term equal to this prefix (sorted first)
            first.Add(lo.Count);
            int c0 = lo.Count;
            while (i < h)
            {
                char c = At(i, d);
                int j = RunEnd(i, h, d, c);
                label.Add(c);
                lo.Add(i);
                hi.Add(j);
                depth.Add(d + 1);
                i = j;
            }
            count.Add(lo.Count - c0);
        }
        tLabel = label.ToArray();
        tFirst = first.ToArray();
        tCount = count.ToArray();
        tLo = lo.ToArray();
        tHi = hi.ToArray();
        TrieNodes = tLabel.Length;
    }

    sealed class TrieWalker(Vocabulary v, LevDfa dfa, int m, int k, bool prefix, RangeFound found)
    {
        public void Walk(int node, int d, int s, int collected)
        {
            int lo = v.tLo[node];
            int dist = dfa.Dist(s);
            if (!prefix)
            {
                if (v.Len(lo) == d && dist <= k) found(lo, lo + 1, dist);
            }
            else if (dist <= k && dist < collected)
            {
                found(lo, v.tHi[node], dist);
                collected = dist;
                if (dist == 0) return; // descendants can't do better
            }
            if (d >= m + k) return;
            int c = v.tFirst[node], e = c + v.tCount[node];
            if (c == e) return;
            var labels = v.tLabel;
            if (dfa.OtherLive(s))
            {
                // Any character can continue: visit every child.
                for (; c < e; c++)
                {
                    int t = dfa.Next(s, labels[c]);
                    if (t >= 0) Walk(c, d + 1, t, collected);
                }
                return;
            }
            // Only some of the word's characters can continue: merge them with the children (both ascending).
            var live = dfa.LiveChars(s);
            for (int x = 0; x < live.Length && c < e;)
            {
                char lc = live[x], cc = labels[c];
                if (cc < lc) c++;
                else if (cc > lc) x++;
                else
                {
                    Walk(c, d + 1, dfa.Next(s, cc), collected);
                    c++;
                    x++;
                }
            }
        }
    }

    /// <summary>First index in [i, hi) whose char at depth d is &gt;= c (all have length &gt; d). Gallops.</summary>
    int SeekChar(int i, int hi, int d, char c)
    {
        if (At(i, d) >= c) return i;
        int step = 1, lo = i; // At(lo, d) < c
        while (lo + step < hi && At(lo + step, d) < c)
        {
            lo += step;
            step <<= 1;
        }
        int end = Math.Min(hi, lo + step);
        lo++;
        while (lo < end)
        {
            int mid = (lo + end) >>> 1;
            if (At(mid, d) < c) lo = mid + 1;
            else end = mid;
        }
        return lo;
    }

    /// <summary>Reference implementation: the edit-distance walk (one banded DP row per trie step).</summary>
    public void FuzzyDp(string w, int k, bool prefix, RangeFound found)
    {
        int m = w.Length;
        if (m == 0 || dfs.Length == 0) return;
        var (lo, hi) = PrefixRange(w[..1]);
        if (lo >= hi) return;
        var walker = new Walker(this, w, k, prefix, found);
        walker.Rows[0] = 0;
        for (int j = 0; j <= m; j++) walker.Rows[j] = j; // depth 0: empty prefix
        walker.Step(0, w[0], '\0');
        walker.Walk(1, lo, hi, int.MaxValue);
    }

    sealed class Walker(Vocabulary v, string w, int k, bool prefix, RangeFound found)
    {
        public readonly int[] Rows = new int[(w.Length + k + 2) * (w.Length + 1)];
        readonly int m = w.Length;

        /// <summary>Row d+1 from rows d (and d-1, for swaps), for term char c after prevC; returns the row's min.</summary>
        public int Step(int d, char c, char prevC)
        {
            int w1 = m + 1, prev = d * w1, cur = prev + w1, prev2 = prev - w1;
            int[] r = Rows;
            // Only cells within k of the diagonal can be <= k (Ukkonen): compute that band, and
            // store k+1 just right of it, the one outside cell the next row reads.
            int jLo = Math.Max(1, d + 1 - k), jHi = Math.Min(m, d + 1 + k);
            int left = jLo == 1 ? d + 1 : k + 1, min = jLo == 1 ? left : int.MaxValue;
            r[cur + jLo - 1] = left;
            if (jHi < m) r[cur + jHi + 1] = k + 1;
            for (int j = jLo; j <= jHi; j++)
            {
                char wj = w[j - 1];
                int diag = r[prev + j - 1] + (wj == c ? 0 : 1);
                int up = r[prev + j] + 1;
                int v = Math.Min(Math.Min(up, left + 1), diag);
                if (d >= 1 && j >= 2 && c == w[j - 2] && prevC == wj) v = Math.Min(v, r[prev2 + j - 2] + 1);
                r[cur + j] = v;
                left = v;
                if (v < min) min = v;
            }
            return min;
        }

        public void Walk(int d, int lo, int hi, int collected)
        {
            // Column m is only computed (banded) when |d - m| <= k; otherwise it's beyond k anyway.
            int dist = Math.Abs(d - m) <= k ? Rows[d * (m + 1) + m] : k + 1;
            if (!prefix)
            {
                if (v.Len(lo) == d && dist <= k) found(lo, lo + 1, dist);
            }
            else if (dist <= k && dist < collected)
            {
                found(lo, hi, dist);
                collected = dist;
                if (dist == 0) return; // descendants can't do better
            }
            if (d >= m + k) return;
            int i = lo;
            if (v.Len(i) == d) i++;
            if (i >= hi) return;
            char prevC = v.At(i, d - 1);
            while (i < hi)
            {
                char c = v.At(i, d);
                int j = v.RunEnd(i, hi, d, c);
                if (Step(d, c, prevC) <= k) Walk(d + 1, i, j, collected);
                i = j;
            }
        }
    }

    /// <summary>Edit distance (Damerau, adjacent swaps) between a and b, or k+1 if above k. Prefix: best prefix of b.</summary>
    public static int Distance(string a, string b, int k, bool prefix)
    {
        int m = a.Length, n = b.Length;
        if (!prefix && Math.Abs(m - n) > k) return k + 1;
        Span<int> r0 = stackalloc int[m + 1], r1 = stackalloc int[m + 1], r2 = stackalloc int[m + 1];
        for (int j = 0; j <= m; j++) r1[j] = j;
        int bestPrefix = r1[m];
        for (int i = 1; i <= n; i++)
        {
            Span<int> cur = r0; // reuse the oldest row
            cur[0] = i;
            int rowMin = cur[0];
            for (int j = 1; j <= m; j++)
            {
                int cost = a[j - 1] == b[i - 1] ? 0 : 1;
                int v = Math.Min(Math.Min(r1[j] + 1, cur[j - 1] + 1), r1[j - 1] + cost);
                if (i >= 2 && j >= 2 && b[i - 1] == a[j - 2] && b[i - 2] == a[j - 1]) v = Math.Min(v, r2[j - 2] + 1);
                cur[j] = v;
                rowMin = Math.Min(rowMin, v);
            }
            bestPrefix = Math.Min(bestPrefix, cur[m]);
            if (rowMin > k) return prefix ? (bestPrefix <= k ? bestPrefix : k + 1) : k + 1;
            r0 = r2;
            r2 = r1;
            r1 = cur;
        }
        int d = prefix ? bestPrefix : r1[m];
        return d <= k ? d : k + 1;
    }
}
