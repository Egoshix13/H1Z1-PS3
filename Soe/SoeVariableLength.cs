using System.Buffers.Binary;

namespace LoginServer.Soe;

/// <summary>The SOE variable-length integer used for chunk sizes inside a multi-packet.</summary>
internal static class SoeVariableLength
{
    /// <summary>
    /// Reads a length and advances <paramref name="offset"/>.
    ///
    /// Encoding:
    ///   b0 &lt; 0xff                      -> b0                (1 byte)
    ///   b0 == 0xff, b1 == b2 == 0xff    -> u32BE at [3]      (7 bytes)
    ///   b0 == 0xff, otherwise           -> u16BE at [1]      (3 bytes)
    ///
    /// NOTE: this differs from H1Z1-C-Server's inputStream.c, which consumes 4 bytes in the
    /// last case and reads the u16 at [2]. The 3-byte form matches the h1z1-server reference
    /// and the standard SOE encoding. Chunks of 255..511 bytes do occur inside a reassembled
    /// message, so the two are not interchangeable — if a multi-chunk container misparses,
    /// this is the first place to look.
    /// </summary>
    public static int Read(ReadOnlySpan<byte> buffer, ref int offset)
    {
        Demand(buffer, offset, 1);
        byte first = buffer[offset];

        if (first < 0xFF)
        {
            offset += 1;
            return first;
        }

        Demand(buffer, offset, 3);
        if (buffer[offset + 1] == 0xFF && buffer[offset + 2] == 0xFF)
        {
            Demand(buffer, offset, 7);
            uint wide = BinaryPrimitives.ReadUInt32BigEndian(buffer[(offset + 3)..]);
            if (wide > int.MaxValue)
            {
                throw new SoeFormatException($"Chunk length {wide} out of range.");
            }

            offset += 7;
            return (int)wide;
        }

        ushort narrow = BinaryPrimitives.ReadUInt16BigEndian(buffer[(offset + 1)..]);
        offset += 3;
        return narrow;
    }

    private static void Demand(ReadOnlySpan<byte> buffer, int offset, int count)
    {
        if (offset < 0 || buffer.Length - offset < count)
        {
            throw new SoeFormatException(
                $"Truncated chunk length: need {count} byte(s) at offset {offset}, "
                    + $"{Math.Max(0, buffer.Length - offset)} remain.");
        }
    }
}
