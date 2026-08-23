namespace LoginServer.Soe;

/// <summary>Core SOE protocol opcodes, big-endian u16 at the head of every datagram.</summary>
internal enum SoeOpcode : ushort
{
    SessionRequest = 0x0001,
    SessionReply = 0x0002,
    MultiPacket = 0x0003,
    Disconnect = 0x0005,
    Ping = 0x0006,
    NetStatusRequest = 0x0007,
    NetStatusReply = 0x0008,
    Data = 0x0009,
    DataFragment = 0x000D,
    OutOfOrder = 0x0011,
    Ack = 0x0015,
    FatalError = 0x001D,
    FatalErrorReply = 0x001E,
}
