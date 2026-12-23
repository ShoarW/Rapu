using System.Collections.Concurrent;

namespace Rapu.Http;

/// <summary>
/// Finished response bodies by request (index generation + query string), bounded in bytes. SearchApi keeps
/// one per index and empties it when the index's <see cref="SearchIndex.Gen"/> moves on. Eviction is
/// SIEVE (Zhang et al., NSDI 2024): a FIFO with one "visited" bit per entry and a hand that walks from the
/// oldest entry towards the newest, sparing (and clearing) visited entries and evicting the first one that
/// wasn't. Entries asked for again stay (the short prefixes everyone types on the way to their query); one-off
/// queries leave first. The old cache dropped everything at 4,096 entries: under load, about once a second.
/// Hits take no lock.
/// </summary>
public sealed class ResponseCache(long maxBytes)
{
    sealed class Node(string key, byte[] value)
    {
        public readonly string Key = key;
        public readonly byte[] Value = value;
        public readonly long Size = value.Length + 2L * key.Length + 96;
        public volatile bool Visited;
        /// <summary>Prev: the next newer entry; Next: the next older one.</summary>
        public Node? Prev, Next;
    }

    readonly ConcurrentDictionary<string, Node> map = new(StringComparer.Ordinal);
    readonly Lock gate = new();
    Node? head, tail, hand;
    long bytes, hits, misses, evictions;

    public int Count => map.Count;
    public long Bytes => Volatile.Read(ref bytes);
    public long MaxBytes => maxBytes;
    public long Hits => Volatile.Read(ref hits);
    public long Misses => Volatile.Read(ref misses);
    public long Evictions => Volatile.Read(ref evictions);

    /// <summary>countMiss false: a first look that is followed by a counted one when it misses (one miss per request).</summary>
    public bool TryGetValue(string key, out byte[] value, bool countMiss = true)
    {
        if (map.TryGetValue(key, out var n))
        {
            if (!n.Visited) n.Visited = true;
            Interlocked.Increment(ref hits);
            value = n.Value;
            return true;
        }
        if (countMiss) Interlocked.Increment(ref misses);
        value = [];
        return false;
    }

    public void Add(string key, byte[] value)
    {
        var n = new Node(key, value);
        if (n.Size > maxBytes / 64) return; // one huge response shouldn't push out dozens of others
        lock (gate)
        {
            if (map.ContainsKey(key)) return;
            while (bytes + n.Size > maxBytes && tail != null) Evict();
            n.Next = head;
            if (head != null) head.Prev = n;
            head = n;
            tail ??= n;
            map[key] = n;
            bytes += n.Size;
        }
    }

    /// <summary>Caller holds the lock.</summary>
    void Evict()
    {
        var o = hand ?? tail!;
        while (o.Visited)
        {
            o.Visited = false;
            o = o.Prev ?? tail!;
        }
        hand = o.Prev;
        if (o.Prev != null) o.Prev.Next = o.Next;
        else head = o.Next;
        if (o.Next != null) o.Next.Prev = o.Prev;
        else tail = o.Prev;
        map.TryRemove(o.Key, out _);
        bytes -= o.Size;
        evictions++;
    }

    public void Clear()
    {
        lock (gate)
        {
            map.Clear();
            head = tail = hand = null;
            bytes = 0;
        }
    }
}
