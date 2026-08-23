namespace LoginServer.Soe;

/// <summary>
/// The connection parameters the server *dictates* in its SessionReply. The client states
/// its own preferences in the SessionRequest (this build asks for crcLength=3) and they are
/// deliberately ignored — these values are what the 0.23.4.161178 client is known to accept.
/// </summary>
internal sealed record SessionParameters
{
    /// <summary>Seed for the CRC trailer. Unused while <see cref="CrcLength"/> is 0.</summary>
    public uint CrcSeed { get; init; }

    /// <summary>
    /// Bytes of CRC appended to each Data/DataFragment packet. Zero: no trailer is written and
    /// none is stripped when reading. Changing this shifts the payload boundary on every
    /// reliable packet in both directions.
    /// </summary>
    public byte CrcLength { get; init; }

    /// <summary>
    /// Zero: no compression flag byte sits between the opcode and the sequence number. The
    /// client's own log line reports "compression=1" for its UDP manager, but that is its
    /// local capability, not the negotiated session setting.
    /// </summary>
    public ushort Compression { get; init; }

    /// <summary>Maximum datagram the client may send us.</summary>
    public uint UdpLength { get; init; } = 512;

    public uint ProtocolVersion { get; init; } = 3;

    public static SessionParameters Default { get; } = new();
}
