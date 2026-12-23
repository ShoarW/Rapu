using System.Runtime.CompilerServices;

namespace Rapu;

/// <summary>
/// Levenshtein automaton for one word w and edit budget k (Damerau: an adjacent swap is one edit),
/// built lazily while a trie walk asks for transitions.
///
/// A state is the edit-distance DP row R[0..m] for the term prefix read so far, plus T[0..m]: the
/// value column j gets from a transposition if the next character equals w[j-2] (that is, R two rows
/// back + 1, when the previous character equalled w[j-1]). Both are clamped to k+1. Clamping
/// commutes with the recurrence (it only uses min and +0/+1), so the clamped machine is exact, and
/// it has finitely many states. Characters that don't occur in w all behave alike, so a state has
/// |distinct chars of w| + 1 transitions, memoized in a flat table.
/// </summary>
internal sealed class LevDfa
{
    [ThreadStatic] static LevDfa? cached;

    string w = "";
    int m, k, stride;
    byte cap; // k + 1
    char[] alpha = new char[32];
    int alphaLen;
    readonly sbyte[] ascii = new sbyte[128]; // class of an ASCII char, -1 = not in w
    int nCls; // alphaLen + 1; the last class is "any other character"
    // State lookup: packed into 128 bits (2 bits a cell) when it fits, else a string key.
    bool packed;
    Dictionary<UInt128, int>? idsPacked;
    Dictionary<string, int>? ids;
    byte[] scratch = new byte[128];
    byte[] stateBuf = new byte[16 * 64]; // flat [stateId * stride .. +stride)
    int stateCap = 16;
    int[] trans = new int[16 * 16];
    byte[] dist = new byte[16];
    char[]?[] live = new char[16][];
    int count;

    const int Unknown = -2, Dead = -1;

    public int Start { get; private set; }
    public int States => count;

    public LevDfa(string w, int k) => Reset(w, k);

    /// <summary>Acquire a thread-local reusable LevDfa initialized for (w, k); pair with <see cref="Release"/>.</summary>
    public static LevDfa Acquire(string w, int k)
    {
        var dfa = cached;
        if (dfa != null)
        {
            cached = null;
            dfa.Reset(w, k);
            return dfa;
        }
        return new LevDfa(w, k);
    }

    public void Release()
    {
        // Clear cached live-char references from this walk and return to thread-local slot.
        Array.Clear(live, 0, count);
        cached = this;
    }

    void Reset(string w, int k)
    {
        this.w = w;
        m = w.Length;
        this.k = k;
        stride = 2 * (m + 1);
        cap = (byte)(k + 1);
        count = 0;

        // Distinct chars of w, ascending (no LINQ).
        if (alpha.Length < m) alpha = new char[Math.Max(m, alpha.Length * 2)];
        w.AsSpan().CopyTo(alpha);
        alpha.AsSpan(0, m).Sort();
        int u = 0;
        for (int i = 0; i < m; i++)
            if (i == 0 || alpha[i] != alpha[i - 1]) alpha[u++] = alpha[i];
        alphaLen = u;
        nCls = alphaLen + 1;

        Array.Fill(ascii, (sbyte)-1);
        for (int i = 0; i < alphaLen; i++)
            if (alpha[i] < 128) ascii[alpha[i]] = (sbyte)i;

        if (trans.Length < stateCap * nCls) trans = new int[stateCap * nCls];
        if (stateBuf.Length < stateCap * stride) stateBuf = new byte[stateCap * stride];
        if (scratch.Length < stride) scratch = new byte[stride];

        packed = k <= 2 && stride * 2 <= 128;
        if (packed)
        {
            idsPacked ??= new Dictionary<UInt128, int>(64);
            idsPacked.Clear();
        }
        else
        {
            ids ??= new Dictionary<string, int>(64, StringComparer.Ordinal);
            ids.Clear();
        }

        var s0 = scratch;
        for (int j = 0; j <= m; j++)
        {
            s0[j] = (byte)Math.Min(j, cap);
            s0[m + 1 + j] = cap;
        }
        Start = Intern(s0.AsSpan(0, stride));
    }

    int ClassOf(char c)
    {
        if (c < 128) return ascii[c] >= 0 ? ascii[c] : nCls - 1;
        int i = Array.BinarySearch(alpha, 0, alphaLen, c);
        return i >= 0 ? i : nCls - 1;
    }

    /// <summary>State id of st (copied if new: st may be the scratch buffer).</summary>
    int Intern(ReadOnlySpan<byte> st)
    {
        int id;
        UInt128 pk = 0;
        string? key = null;
        if (packed)
        {
            for (int i = 0; i < st.Length; i++) pk |= (UInt128)st[i] << (2 * i);
            if (idsPacked!.TryGetValue(pk, out id)) return id;
        }
        else
        {
            key = string.Create(st.Length, st, static (span, b) =>
            {
                for (int i = 0; i < b.Length; i++) span[i] = (char)b[i];
            });
            if (ids!.TryGetValue(key, out id)) return id;
        }
        id = count++;
        if (id == stateCap)
        {
            int newCap = stateCap * 2;
            Array.Resize(ref stateBuf, newCap * stride);
            Array.Resize(ref live, newCap);
            Array.Resize(ref dist, newCap);
            Array.Resize(ref trans, newCap * nCls);
            stateCap = newCap;
        }
        st.CopyTo(stateBuf.AsSpan(id * stride, stride));
        live[id] = null;
        dist[id] = st[m];
        trans.AsSpan(id * nCls, nCls).Fill(Unknown);
        if (packed) idsPacked![pk] = id;
        else ids![key!] = id;
        return id;
    }

    /// <summary>Edit distance of the prefix read so far to the whole word (k+1: over budget).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Dist(int s) => dist[s];

    /// <summary>Next state after character c, or -1 if no extension can come within k.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Next(int s, char c)
    {
        int cls = c < 128 && ascii[c] >= 0 ? ascii[c] : ClassOf(c);
        ref int t = ref trans[s * nCls + cls];
        if (t == Unknown) t = Step(s, cls == nCls - 1 ? null : alpha[cls]);
        return t;
    }

    /// <summary>Whether a character not in w can continue from s (if not, only LiveChars can).</summary>
    public bool OtherLive(int s)
    {
        ref int t = ref trans[s * nCls + nCls - 1];
        if (t == Unknown) t = Step(s, null);
        return t >= 0;
    }

    /// <summary>
    /// The characters that lead to a live state, ascending. When "other" characters are dead, every
    /// cell is &gt;= k, so only a match can stay within budget: a diagonal match w[j-1] where
    /// R[j-1] &lt;= k, or a transposition w[j-2] where T[j] &lt;= k.
    /// </summary>
    public char[] LiveChars(int s)
    {
        if (live[s] is { } cachedLive) return cachedLive;
        int off = s * stride;
        var sb = stateBuf;
        Span<char> buf = m <= 64 ? stackalloc char[m * 2] : new char[m * 2];
        int n = 0;
        for (int j = 1; j <= m; j++)
        {
            if (sb[off + j - 1] <= k) buf[n++] = w[j - 1];
            if (j >= 2 && sb[off + m + 1 + j] <= k) buf[n++] = w[j - 2];
        }
        if (n == 0) return live[s] = [];
        buf[..n].Sort();
        int u = 0;
        for (int i = 0; i < n; i++)
        {
            char c = buf[i];
            if (i > 0 && c == buf[i - 1]) continue;
            if (Next(s, c) >= 0) buf[u++] = c;
        }
        var res = u == 0 ? [] : buf[..u].ToArray();
        live[s] = res;
        return res;
    }

    int Step(int s, char? c)
    {
        int off = s * stride;
        var st = stateBuf;
        var nx = scratch;
        int r0 = st[off] + 1;
        nx[0] = (byte)Math.Min(r0, cap);
        int min = nx[0];
        for (int j = 1; j <= m; j++)
        {
            bool eq = c == w[j - 1];
            int v = Math.Min(Math.Min(st[off + j] + 1, nx[j - 1] + 1), st[off + j - 1] + (eq ? 0 : 1));
            if (j >= 2 && c == w[j - 2]) v = Math.Min(v, st[off + m + 1 + j]);
            nx[j] = (byte)Math.Min(v, cap);
            if (nx[j] < min) min = nx[j];
        }
        nx[m + 1] = cap;
        if (m >= 1) nx[m + 2] = cap;
        for (int j = 2; j <= m; j++)
            nx[m + 1 + j] = c == w[j - 1] ? (byte)Math.Min(st[off + j - 2] + 1, cap) : cap;
        return min <= k ? Intern(nx.AsSpan(0, stride)) : Dead;
    }
}
