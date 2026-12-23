using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// A segment file's bytes, read in place by address: the file's own memory when its storage gives one
/// (IStorageFile.Map: FolderStorage maps the file, MemoryStorage holds it pinned), otherwise a pinned copy
/// read in at open. Also wraps in-memory arrays (live segments' facets). Under 2 GB per segment.
///
/// Releasing is explicit (Dispose): callers must be done reading first. Segments are disposed only after
/// merges replace them, past a grace period (see Engine).
/// </summary>
internal sealed unsafe class SegBytes : IDisposable
{
    readonly byte* ptr;
    public readonly int Length;
    /// <summary>The file this is the memory of, when it owns it (disposed with this).</summary>
    IStorageFile? file;
    readonly byte[]? array;

    /// <summary>The bytes are a storage's (mapped: pages may need reading from disk, so prefetching them helps), not a copy of our own.</summary>
    public bool IsMapped { get; }

    internal nint Addr(int offset)
    {
        if ((uint)offset > (uint)Length) throw new ArgumentOutOfRangeException(nameof(offset));
        return (nint)(ptr + offset);
    }

    SegBytes(byte[] a)
    {
        array = a;
        ptr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(a));
        Length = a.Length;
    }

    SegBytes(IStorageFile? owned, nint addr, int length)
    {
        file = owned;
        ptr = (byte*)addr;
        Length = length;
        IsMapped = true;
    }

    /// <summary>Wraps an array (pinned: it's addressed by pointer).</summary>
    public static SegBytes Of(byte[] a)
    {
        var pinned = GC.AllocateUninitializedArray<byte>(a.Length, pinned: true);
        a.CopyTo(pinned, 0);
        return new SegBytes(pinned);
    }

    /// <summary>A whole file, which this then owns: its own memory when the storage gives an address, else read into pinned memory (and the file closed).</summary>
    internal static SegBytes Open(IStorageFile f, string what)
    {
        try
        {
            int len = checked((int)f.Length);
            nint at = f.Map();
            if (at != 0) return new SegBytes(f, at, len);
            var a = GC.AllocateUninitializedArray<byte>(len, pinned: true);
            f.ReadExactly(a, 0, what);
            f.Dispose();
            return new SegBytes(a);
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    /// <summary>A file's memory, borrowed: the file stays the caller's to dispose, after this is done with.</summary>
    internal static SegBytes View(nint addr, int length) => new(null, addr, length);

    public ReadOnlySpan<byte> Span => new(ptr, Length);

    public ReadOnlySpan<byte> AsSpan(int start, int length)
    {
        if ((uint)start > (uint)Length || (uint)length > (uint)(Length - start)) throw new ArgumentOutOfRangeException(nameof(start));
        return new ReadOnlySpan<byte>(ptr + start, length);
    }

    public ReadOnlySpan<byte> AsSpan(int start) => AsSpan(start, Length - start);

    /// <summary>The first byte, for the decoders' unchecked reads (they stay within the lists the dictionary points to).</summary>
    public ref byte Ref => ref *ptr;

    public byte this[int i] => (uint)i < (uint)Length ? ptr[i] : throw new IndexOutOfRangeException();

    public void Dispose() => Interlocked.Exchange(ref file, null)?.Dispose();
}

/// <summary>Batch-prefetch memory-mapped page ranges into RAM in one kernel call (Windows PrefetchVirtualMemory).</summary>
static unsafe class MemPrefetch
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Range
    {
        public nint Addr;
        public nuint Len;
    }

    public static void Touch(ReadOnlySpan<Range> ranges)
    {
        if (ranges.Length == 0 || !OperatingSystem.IsWindows()) return;
        fixed (Range* p = ranges)
            PrefetchVirtualMemory(GetCurrentProcess(), (nuint)ranges.Length, p, 0);
    }

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PrefetchVirtualMemory(nint process, nuint count, Range* entries, uint flags);
}
