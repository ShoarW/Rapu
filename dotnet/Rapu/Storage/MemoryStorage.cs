using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// An index held in this process's memory: nothing touches the disk, and it is gone when the process ends. For tests,
/// short-lived indexes, and as a starting point for storages of your own. Keep the instance to open the index again
/// (Engine.Open after Dispose finds its segments and write-ahead log). Files are pinned arrays, read in place.
/// Each file is under 2 GB.
/// </summary>
public sealed class MemoryStorage : IIndexStorage
{
    /// <summary>A file's bytes: the first Length of Bytes (pinned). Never changed once published; appends publish a new one.</summary>
    sealed record Blob(byte[] Bytes, int Length, long Version);

    readonly ConcurrentDictionary<string, Blob> files = new(StringComparer.Ordinal);
    static long versions;
    static int ids;
    int locked;

    /// <summary>A new, empty storage. <paramref name="name"/> labels it in <see cref="Location"/> (default: a number).</summary>
    public MemoryStorage(string? name = null) => Location = "memory:" + (name ?? Interlocked.Increment(ref ids).ToString());

    /// <inheritdoc/>
    public string Location { get; }

    /// <summary>Bytes held in all files.</summary>
    public long Bytes => files.Values.Sum(b => (long)b.Length);

    /// <inheritdoc/>
    public IEnumerable<string> List() => files.Keys.ToArray();

    /// <inheritdoc/>
    public bool Exists(string name) => files.ContainsKey(name);

    /// <inheritdoc/>
    public long Version(string name) => files.TryGetValue(name, out var b) ? b.Version : 0;

    /// <inheritdoc/>
    public IStorageFile OpenRead(string name) =>
        files.TryGetValue(name, out var b) ? new MemoryFile(b) : throw new FileNotFoundException($"{Location}/{name}: no such file", name);

    /// <inheritdoc/>
    public IStorageOutput Create(string name) => new MemoryOutput(this, name);

    /// <inheritdoc/>
    public IStorageLog OpenLog(string name) => new MemoryLog(this, name, files.GetOrAdd(name, _ => new Blob([], 0, Interlocked.Increment(ref versions))));

    /// <inheritdoc/>
    public void Delete(string name) => files.TryRemove(name, out _);

    /// <inheritdoc/>
    public IDisposable LockForWriting()
    {
        if (Interlocked.Exchange(ref locked, 1) != 0) throw new IOException($"{Location} is already open for writing");
        return new Unlock(this);
    }

    /// <inheritdoc/>
    public override string ToString() => Location;

    void Publish(string name, byte[] bytes, int length) => files[name] = new Blob(bytes, length, Interlocked.Increment(ref versions));

    sealed class Unlock(MemoryStorage s) : IDisposable
    {
        int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) Volatile.Write(ref s.locked, 0);
        }
    }

    sealed unsafe class MemoryFile(Blob b) : IStorageFile
    {
        public long Length => b.Length;

        public int Read(Span<byte> buffer, long offset)
        {
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (offset >= b.Length) return 0;
            int n = (int)Math.Min(buffer.Length, b.Length - offset);
            b.Bytes.AsSpan((int)offset, n).CopyTo(buffer);
            return n;
        }

        public nint Map() => b.Length == 0 ? 0 : (nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(b.Bytes));

        public void Dispose()
        {
        }
    }

    /// <summary>A pinned buffer that doubles as it fills.</summary>
    class Growing
    {
        protected byte[] buf;
        protected int len;

        protected Growing(byte[]? start = null, int length = 0)
        {
            buf = start ?? [];
            len = length;
        }

        protected void Add(ReadOnlySpan<byte> data)
        {
            if (data.Length > buf.Length - len)
            {
                long want = Math.Max((long)len + data.Length, Math.Max(4096, (long)buf.Length * 2));
                var next = GC.AllocateUninitializedArray<byte>((int)Math.Min(want, Array.MaxLength), pinned: true);
                if (next.Length - len < data.Length) throw new IOException("a memory file is limited to 2 GB");
                buf.AsSpan(0, len).CopyTo(next);
                buf = next;
            }
            data.CopyTo(buf.AsSpan(len));
            len += data.Length;
        }
    }

    sealed class MemoryOutput(MemoryStorage s, string name) : Growing, IStorageOutput
    {
        bool done;

        public void Write(ReadOnlySpan<byte> data)
        {
            ObjectDisposedException.ThrowIf(done, this);
            Add(data);
        }

        public void Commit()
        {
            ObjectDisposedException.ThrowIf(done, this);
            done = true;
            // Keep no more than an eighth unused.
            if (buf.Length - len > len / 8)
            {
                var exact = GC.AllocateUninitializedArray<byte>(len, pinned: true);
                buf.AsSpan(0, len).CopyTo(exact);
                buf = exact;
            }
            s.Publish(name, buf, len);
        }

        public void Dispose() => done = true;
    }

    /// <summary>Appends go past the published length of the same array (readers see only their own length), or to a bigger copy.</summary>
    sealed class MemoryLog(MemoryStorage s, string name, Blob start) : Growing(start.Bytes, start.Length), IStorageLog
    {
        readonly Lock gate = new();
        int published = start.Length;

        public void Append(ReadOnlySpan<byte> data)
        {
            lock (gate) Add(data);
        }

        public void Flush(bool durable)
        {
            lock (gate)
            {
                if (len == published) return;
                published = len;
                s.Publish(name, buf, len);
            }
        }

        public void Dispose() => Flush(false);
    }
}

/// <summary>Named indexes in this process's memory (see <see cref="MemoryStorage"/>). Keep the instance to open the catalog again.</summary>
public sealed class MemoryCatalogStorage : ICatalogStorage
{
    sealed class Entry
    {
        public readonly ConcurrentDictionary<int, MemoryStorage> Copies = new();
        public int Current;
    }

    readonly ConcurrentDictionary<string, Entry> names = new(StringComparer.OrdinalIgnoreCase);
    int locked;

    /// <summary>A new, empty catalog storage. <paramref name="name"/> labels it in <see cref="Location"/> (default "catalog").</summary>
    public MemoryCatalogStorage(string? name = null) => Location = "memory:" + (name ?? "catalog");

    /// <inheritdoc/>
    public string Location { get; }

    /// <inheritdoc/>
    public IEnumerable<string> Names() => names.Keys.ToArray();

    /// <inheritdoc/>
    public IEnumerable<int> Copies(string name) => names.TryGetValue(name, out var e) ? e.Copies.Keys.ToArray() : [];

    /// <inheritdoc/>
    public IIndexStorage Copy(string name, int copy) =>
        names.GetOrAdd(name, _ => new Entry()).Copies.GetOrAdd(copy, c => new MemoryStorage($"{Location}/{name}/g{c}"));

    /// <inheritdoc/>
    public int Current(string name) => names.TryGetValue(name, out var e) ? Volatile.Read(ref e.Current) : 0;

    /// <inheritdoc/>
    public void SetCurrent(string name, int copy) => Volatile.Write(ref names.GetOrAdd(name, _ => new Entry()).Current, copy);

    /// <inheritdoc/>
    public void Remove(string name, int copy)
    {
        if (names.TryGetValue(name, out var e)) e.Copies.TryRemove(copy, out _);
    }

    /// <inheritdoc/>
    public void Remove(string name) => names.TryRemove(name, out _);

    /// <inheritdoc/>
    public IDisposable LockForWriting()
    {
        if (Interlocked.Exchange(ref locked, 1) != 0) throw new IOException($"{Location} is already open for writing");
        return new Unlock(this);
    }

    sealed class Unlock(MemoryCatalogStorage s) : IDisposable
    {
        int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0) Volatile.Write(ref s.locked, 0);
        }
    }
}
