using System.Text;

namespace Rapu;

/// <summary>Whole-file reads and writes, and copies, over any storage.</summary>
static class StorageIo
{
    /// <summary>Fill `buffer` from `offset`; EndOfStreamException when the file ends first.</summary>
    public static void ReadExactly(this IStorageFile f, Span<byte> buffer, long offset, string what)
    {
        while (buffer.Length > 0)
        {
            int n = f.Read(buffer, offset);
            if (n <= 0) throw new EndOfStreamException($"{what}: short read");
            buffer = buffer[n..];
            offset += n;
        }
    }

    public static byte[] ReadAll(this IIndexStorage s, string name)
    {
        using var f = s.OpenRead(name);
        var a = new byte[checked((int)f.Length)];
        f.ReadExactly(a, 0, name);
        return a;
    }

    /// <summary>UTF-8 text, without a byte order mark (editors on Windows may add one).</summary>
    public static string ReadText(this IIndexStorage s, string name)
    {
        var a = s.ReadAll(name);
        int skip = a.AsSpan().StartsWith("﻿"u8) ? 3 : 0;
        return Encoding.UTF8.GetString(a, skip, a.Length - skip);
    }

    /// <summary>Write a whole file and put it in place.</summary>
    public static void WriteAll(this IIndexStorage s, string name, ReadOnlySpan<byte> data)
    {
        using var o = s.Create(name);
        o.Write(data);
        o.Commit();
    }

    public static void CopyFile(this IIndexStorage from, string name, IIndexStorage to)
    {
        using var f = from.OpenRead(name);
        using var o = to.Create(name);
        var buf = new byte[64 << 10];
        for (long at = 0; at < f.Length;)
        {
            int n = f.Read(buf, at);
            if (n <= 0) throw new EndOfStreamException($"{from.Location}/{name}: short read");
            o.Write(buf.AsSpan(0, n));
            at += n;
        }
        o.Commit();
    }

    /// <summary>A file read from start to end as a Stream (the write-ahead log's replay).</summary>
    public sealed class ReadStream(IStorageFile f) : Stream
    {
        long pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => f.Length;

        public override long Position
        {
            get => pos;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (pos >= f.Length) return 0;
            int n = f.Read(buffer[..(int)Math.Min(buffer.Length, f.Length - pos)], pos);
            pos += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
