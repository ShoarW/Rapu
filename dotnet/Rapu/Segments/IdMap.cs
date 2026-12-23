using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// Doc id -&gt; where the doc lives (segment, ordinal), without holding the ids: keyed by a 64-bit hash
/// of the id, with the segment as a small number, so an entry is ~24 bytes instead of a string
/// (~56 bytes for "amz:B00XJG2SLG") plus a string-keyed entry. A hit is confirmed by reading the id
/// back from its segment, so a hash collision can't return the wrong doc: the second id of a
/// colliding pair goes to `spill`, keyed by the id itself (expected never at these sizes).
///
/// Not thread-safe: callers hold the index's write lock to change it, its read lock to look up.
/// </summary>
sealed class IdMap
{
    readonly Dictionary<ulong, long> byHash = new();
    readonly Dictionary<string, (Segment Seg, int Ord)> spill = new(StringComparer.Ordinal);
    /// <summary>Segment number -&gt; segment; null once its docs have all moved (merged away, frozen).</summary>
    readonly List<Segment?> segs = [];
    readonly Dictionary<Segment, int> segNo = new(ReferenceEqualityComparer.Instance);
    /// <summary>Tests: a hash with collisions on purpose.</summary>
    readonly Func<string, ulong> hash;

    public IdMap(Func<string, ulong>? hash = null) => this.hash = hash ?? Hash;

    public int Count => byHash.Count + spill.Count;

    /// <summary>Room for n more ids without rehashing as they are added.</summary>
    public void Reserve(int n) => byHash.EnsureCapacity(byHash.Count + n);

    public bool TryGet(string id, out (Segment Seg, int Ord) loc)
    {
        if (spill.Count > 0 && spill.TryGetValue(id, out loc)) return true;
        if (byHash.TryGetValue(hash(id), out long v))
        {
            loc = Unpack(v);
            if (IdOf(loc) == id) return true;
        }
        loc = default;
        return false;
    }

    public bool Contains(string id) => TryGet(id, out _);

    public void Set(string id, Segment seg, int ord)
    {
        if (spill.Count > 0 && spill.ContainsKey(id))
        {
            spill[id] = (seg, ord);
            return;
        }
        ulong h = hash(id);
        ref long slot = ref CollectionsMarshal.GetValueRefOrAddDefault(byHash, h, out bool had);
        if (had && IdOf(Unpack(slot)) != id)
        {
            spill[id] = (seg, ord); // another id has this hash: keep it, put this one aside
            return;
        }
        slot = Pack(seg, ord);
    }

    public bool Remove(string id, out (Segment Seg, int Ord) loc)
    {
        if (spill.Count > 0 && spill.Remove(id, out loc)) return true;
        ulong h = hash(id);
        if (byHash.TryGetValue(h, out long v) && IdOf(loc = Unpack(v)) == id)
        {
            byHash.Remove(h);
            return true;
        }
        loc = default;
        return false;
    }

    /// <summary>`seg` no longer holds any mapped doc (merged away, or the live segment once frozen): let it go.</summary>
    public void Forget(Segment seg)
    {
        if (segNo.Remove(seg, out int n)) segs[n] = null;
    }

    static string IdOf((Segment Seg, int Ord) loc) => loc.Seg is FrozenSegment f ? f.Data.DocId(loc.Ord) : loc.Seg.Doc(loc.Ord).Id;

    long Pack(Segment seg, int ord)
    {
        if (!segNo.TryGetValue(seg, out int n))
        {
            n = segs.IndexOf(null);
            if (n < 0)
            {
                n = segs.Count;
                segs.Add(seg);
            }
            else segs[n] = seg;
            segNo[seg] = n;
        }
        return ((long)n << 32) | (uint)ord;
    }

    (Segment Seg, int Ord) Unpack(long v) => (segs[(int)(v >> 32)]!, (int)(uint)v);

    /// <summary>64-bit hash of the id's UTF-16 code units (wyhash-style mixing; not randomized, so lookups are repeatable).</summary>
    internal static ulong Hash(string s)
    {
        ulong h = 0x9E3779B97F4A7C15UL ^ (ulong)s.Length;
        ref char c0 = ref MemoryMarshal.GetReference(s.AsSpan());
        int i = 0;
        for (; i + 4 <= s.Length; i += 4) h = Mix(h ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<char, byte>(ref Unsafe.Add(ref c0, i))));
        for (; i < s.Length; i++) h = Mix(h ^ Unsafe.Add(ref c0, i));
        return Mix(h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Mix(ulong x)
    {
        UInt128 m = (UInt128)x * 0xA0761D6478BD642FUL;
        return (ulong)m ^ (ulong)(m >> 64) ^ 0xE7037ED1A0B428DBUL;
    }
}
