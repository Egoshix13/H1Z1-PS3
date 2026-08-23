using System.Buffers.Binary;

namespace LoginServer.Login;

/// <summary>Little-endian reader for login application packets. Bounds-checked like SoeReader.</summary>
internal ref struct LoginReader(ReadOnlySpan<byte> buffer)
{
    private readonly ReadOnlySpan<byte> _buffer = buffer;
    private int _position;

    public readonly int Remaining => _buffer.Length - _position;

    public byte ReadUInt8()
    {
        Demand(1);
        return _buffer[_position++];
    }

    public uint ReadUInt32()
    {
        Demand(sizeof(uint));
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(_buffer[_position..]);
        _position += sizeof(uint);
        return value;
    }

    public ulong ReadUInt64()
    {
        Demand(sizeof(ulong));
        ulong value = BinaryPrimitives.ReadUInt64LittleEndian(_buffer[_position..]);
        _position += sizeof(ulong);
        return value;
    }

    /// <summary>
    /// The <c>string</c> type of the reference's dataschema: <b>u32 LE byte length, then that many
    /// raw UTF-8 bytes, with no NUL terminator</b>
    /// (<c>node_modules\h1z1-dataschema\src\dataschema.ts</c>). Until this wave the reader had no
    /// string method at all, which is why <c>LoginRequest</c> was never parsed and the ~941-byte
    /// <c>systemFingerPrint</c> only ever showed up in the log as "(+919 more)".
    /// </summary>
    public string ReadString()
    {
        uint length = ReadUInt32();

        // A length field is attacker-controlled: the client that sent it may be a bot, a fuzzer or
        // simply out of sync. Bound it before it becomes an allocation.
        if (length > (uint)Remaining)
        {
            throw new InvalidOperationException(
                $"String claims {length} bytes at offset {_position} but only {Remaining} remain.");
        }

        string value = System.Text.Encoding.UTF8.GetString(_buffer.Slice(_position, (int)length));
        _position += (int)length;
        return value;
    }

    /// <summary>
    /// <c>byteswithlength</c>: u32 LE byte count then that many bytes, which the caller parses with
    /// a nested reader. A count of zero means the whole sub-block is absent — the reference's
    /// parser skips it and leaves the key undefined, so an empty span here means exactly that.
    /// </summary>
    public ReadOnlySpan<byte> ReadBytesWithLength()
    {
        uint length = ReadUInt32();

        if (length > (uint)Remaining)
        {
            throw new InvalidOperationException(
                $"Sub-payload claims {length} bytes at offset {_position} but only {Remaining} "
                    + "remain.");
        }

        ReadOnlySpan<byte> value = _buffer.Slice(_position, (int)length);
        _position += (int)length;
        return value;
    }

    private readonly void Demand(int count)
    {
        if (Remaining < count)
        {
            throw new InvalidOperationException(
                $"Truncated login packet: need {count} at offset {_position}, {Remaining} remain.");
        }
    }
}
