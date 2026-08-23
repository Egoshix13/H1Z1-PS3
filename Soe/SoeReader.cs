using System.Buffers.Binary;
using System.Text;

namespace LoginServer.Soe;

/// <summary>
/// Big-endian cursor over a received datagram. Every read is bounds-checked *before* it
/// happens, so a truncated or hostile packet throws <see cref="SoeFormatException"/>
/// rather than over-reading or sizing an allocation from an unvalidated wire value.
/// </summary>
internal ref struct SoeReader
{
    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;

    public SoeReader(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
    }

    public readonly int Position => _position;

    public readonly int Remaining => _buffer.Length - _position;

    public byte ReadUInt8()
    {
        Demand(sizeof(byte));
        return _buffer[_position++];
    }

    public ushort ReadUInt16()
    {
        Demand(sizeof(ushort));
        ushort value = BinaryPrimitives.ReadUInt16BigEndian(_buffer[_position..]);
        _position += sizeof(ushort);
        return value;
    }

    public uint ReadUInt32()
    {
        Demand(sizeof(uint));
        uint value = BinaryPrimitives.ReadUInt32BigEndian(_buffer[_position..]);
        _position += sizeof(uint);
        return value;
    }

    public ReadOnlySpan<byte> ReadBytes(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Demand(count);

        ReadOnlySpan<byte> slice = _buffer.Slice(_position, count);
        _position += count;
        return slice;
    }

    /// <summary>
    /// Reads a NUL-terminated ASCII string, scanning no further than <paramref name="maxLength"/>
    /// bytes. An unterminated string is a format error, never a read to the end of the buffer.
    /// </summary>
    public string ReadNulTerminatedAscii(int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);

        int limit = Math.Min(maxLength, Remaining);
        ReadOnlySpan<byte> window = _buffer.Slice(_position, limit);

        int terminator = window.IndexOf((byte)0);
        if (terminator < 0)
        {
            throw new SoeFormatException(
                $"Unterminated string at offset {_position}: no NUL within {limit} byte(s).");
        }

        string value = Encoding.ASCII.GetString(window[..terminator]);
        _position += terminator + 1;
        return value;
    }

    private readonly void Demand(int count)
    {
        if (Remaining < count)
        {
            throw new SoeFormatException(
                $"Truncated packet: need {count} byte(s) at offset {_position}, {Remaining} remain.");
        }
    }
}
