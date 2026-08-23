using System.Buffers.Binary;
using System.Text;

namespace LoginServer.Login;

/// <summary>
/// Growable little-endian writer for login application packets. Everything above the SOE
/// layer is little-endian; strings are a u32 length followed by raw bytes; arrays are a u32
/// count followed by elements.
/// </summary>
internal sealed class LoginWriter(int capacity = 256)
{
    private byte[] _buffer = new byte[capacity];
    private int _position;

    public int Position => _position;

    public void WriteUInt8(byte value)
    {
        Ensure(1);
        _buffer[_position++] = value;
    }

    public void WriteBool(bool value) => WriteUInt8(value ? (byte)1 : (byte)0);

    public void WriteInt8(sbyte value) => WriteUInt8(unchecked((byte)value));

    public void WriteUInt16(ushort value)
    {
        Ensure(sizeof(ushort));
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position), value);
        _position += sizeof(ushort);
    }

    public void WriteUInt32(uint value)
    {
        Ensure(sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position), value);
        _position += sizeof(uint);
    }

    public void WriteInt32(int value) => WriteUInt32(unchecked((uint)value));

    public void WriteSingle(float value)
    {
        Ensure(sizeof(float));
        BinaryPrimitives.WriteSingleLittleEndian(_buffer.AsSpan(_position), value);
        _position += sizeof(float);
    }

    public void WriteUInt64(ulong value)
    {
        Ensure(sizeof(ulong));
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position), value);
        _position += sizeof(ulong);
    }

    /// <summary>A vec4 is four consecutive little-endian floats — no length, no padding.</summary>
    public void WriteVector3(float x, float y, float z)
    {
        WriteSingle(x);
        WriteSingle(y);
        WriteSingle(z);
    }

    public void WriteVector4(float x, float y, float z, float w)
    {
        WriteSingle(x);
        WriteSingle(y);
        WriteSingle(z);
        WriteSingle(w);
    }

    /// <summary>
    /// The zone protocol's `uint2b` varint: the value is shifted left two bits and the low two
    /// bits carry (byteCount - 1), so the reader knows how far to advance from the first byte
    /// alone. 1..4 bytes, little-endian.
    ///
    /// Note this is a DIFFERENT encoding from <see cref="Soe.SoeVariableLength"/>, which is the
    /// SOE core's length prefix. Confusing the two produces a packet that parses for a while and
    /// then desynchronises, so keep them apart.
    /// </summary>
    public void WriteUInt2b(uint value)
    {
        uint shifted = unchecked(value << 2);
        uint extraBytes = shifted switch
        {
            > 0xffffff => 3,
            > 0xffff => 2,
            > 0xff => 1,
            _ => 0,
        };

        shifted |= extraBytes;

        for (int i = 0; i <= extraBytes; i++)
        {
            WriteUInt8((byte)(shifted >> (i * 8)));
        }
    }

    public void WriteString(string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        WriteUInt32((uint)byteCount);
        Ensure(byteCount);
        Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_position));
        _position += byteCount;
    }

    /// <summary>Writes raw bytes with a u32 length prefix. The encryption key is a String8 on
    /// the wire but is binary, so it must not go through UTF-8 encoding — that would mangle
    /// every byte above 0x7f.</summary>
    public void WriteBytesAsString(ReadOnlySpan<byte> value)
    {
        WriteUInt32((uint)value.Length);
        Ensure(value.Length);
        value.CopyTo(_buffer.AsSpan(_position));
        _position += value.Length;
    }

    /// <summary>Writes raw bytes with no length prefix, for payloads whose length is already
    /// carried by a field of their own.</summary>
    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_buffer.AsSpan(_position));
        _position += value.Length;
    }

    /// <summary>Reserves a u32 to be filled in later; returns its offset.</summary>
    public int ReserveUInt32()
    {
        int at = _position;
        WriteUInt32(0);
        return at;
    }

    public void PatchUInt32(int at, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(at), value);

    public byte[] ToArray() => _buffer.AsSpan(0, _position).ToArray();

    private void Ensure(int count)
    {
        if (_buffer.Length - _position >= count)
        {
            return;
        }

        Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _position + count));
    }
}
