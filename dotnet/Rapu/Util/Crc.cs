using System.Numerics;
using System.Runtime.InteropServices;

namespace Rapu;

/// <summary>
/// CRC-32C, the checksum of the index's files. It runs on the processor's own CRC instruction where there is one
/// (several GB a second), so checking a file costs about as much as reading it.
/// </summary>
static class Crc
{
    /// <summary>The checksum of `data` carried on from `crc` (0 to start): pieces checksum to the same value as the whole.</summary>
    public static uint Add(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        var words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong w in words) c = BitOperations.Crc32C(c, w);
        foreach (byte b in data[(words.Length * 8)..]) c = BitOperations.Crc32C(c, b);
        return ~c;
    }

    public static uint Of(ReadOnlySpan<byte> data) => Add(0, data);
}

/// <summary>A segment part came out bigger than a segment file can be: the writer splits it and tries again.</summary>
sealed class SegmentTooLargeException(string message) : IOException(message);
