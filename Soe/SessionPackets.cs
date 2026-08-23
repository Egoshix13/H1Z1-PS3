namespace LoginServer.Soe;

/// <summary>Opening packet from the client, opcode 0x0001.</summary>
internal readonly record struct SessionRequest(
    uint CrcLength,
    uint SessionId,
    uint UdpLength,
    string ProtocolName)
{
    /// <summary>Longest protocol name we will scan for. "LoginUdp_11" is 11 characters.</summary>
    private const int MaxProtocolNameLength = 32;

    /// <summary>Parses the body. The caller has already consumed the opcode.</summary>
    public static SessionRequest Parse(ref SoeReader reader)
    {
        uint crcLength = reader.ReadUInt32();
        uint sessionId = reader.ReadUInt32();
        uint udpLength = reader.ReadUInt32();
        string protocolName = reader.ReadNulTerminatedAscii(MaxProtocolNameLength);

        return new SessionRequest(crcLength, sessionId, udpLength, protocolName);
    }
}

/// <summary>Server's answer, opcode 0x0002. Always exactly <see cref="Length"/> bytes.</summary>
internal readonly record struct SessionReply(uint SessionId, SessionParameters Parameters)
{
    public const int Length = 21;

    public int WriteTo(Span<byte> destination)
    {
        var writer = new SoeWriter(destination);

        writer.WriteUInt16((ushort)SoeOpcode.SessionReply);
        writer.WriteUInt32(SessionId);
        writer.WriteUInt32(Parameters.CrcSeed);
        writer.WriteUInt8(Parameters.CrcLength);

        // Two bytes, despite compression being a single byte everywhere else in the protocol.
        writer.WriteUInt16(Parameters.Compression);

        writer.WriteUInt32(Parameters.UdpLength);
        writer.WriteUInt32(Parameters.ProtocolVersion);

        return writer.Written;
    }
}

/// <summary>
/// Header shared by Data (0x0009) and DataFragment (0x000d). With the negotiated
/// compression=0 there is no flag byte between the opcode and the sequence, and with
/// crcLength=0 there is no trailer to strip — the payload runs to the end of the datagram.
/// </summary>
internal readonly record struct ReliableDataPacket(ushort Sequence, int PayloadOffset)
{
    public static ReliableDataPacket Parse(
        ReadOnlySpan<byte> datagram, SessionParameters parameters, bool isSubPacket)
    {
        var reader = new SoeReader(datagram);
        _ = reader.ReadUInt16();

        if (parameters.Compression != 0 && !isSubPacket)
        {
            _ = reader.ReadUInt8();
        }

        ushort sequence = reader.ReadUInt16();
        return new ReliableDataPacket(sequence, reader.Position);
    }

    /// <summary>Payload span, with any CRC trailer removed.</summary>
    public static ReadOnlySpan<byte> PayloadOf(
        ReadOnlySpan<byte> datagram, int payloadOffset, SessionParameters parameters, bool isSubPacket)
    {
        int end = isSubPacket ? datagram.Length : datagram.Length - parameters.CrcLength;
        if (end < payloadOffset)
        {
            throw new SoeFormatException(
                $"Reliable packet of {datagram.Length} byte(s) is shorter than its header.");
        }

        return datagram[payloadOffset..end];
    }
}

/// <summary>Cumulative acknowledgement, opcode 0x0015. Four bytes.</summary>
internal readonly record struct AckPacket(ushort Sequence)
{
    public const int Length = 4;

    public int WriteTo(Span<byte> destination)
    {
        var writer = new SoeWriter(destination);
        writer.WriteUInt16((ushort)SoeOpcode.Ack);
        writer.WriteUInt16(Sequence);
        return writer.Written;
    }
}
