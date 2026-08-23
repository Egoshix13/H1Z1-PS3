namespace LoginServer.Login;

/// <summary>First byte of a LoginUdp_11 application packet.</summary>
internal enum LoginOpcode : byte
{
    LoginRequest = 0x01,
    LoginReply = 0x02,
    Logout = 0x03,
    ForceDisconnect = 0x04,
    CharacterCreateRequest = 0x05,
    CharacterCreateReply = 0x06,
    CharacterLoginRequest = 0x07,
    CharacterLoginReply = 0x08,
    CharacterDeleteRequest = 0x09,
    CharacterDeleteReply = 0x0A,
    CharacterSelectInfoRequest = 0x0B,
    CharacterSelectInfoReply = 0x0C,
    ServerListRequest = 0x0D,
    ServerListReply = 0x0E,
    ServerUpdate = 0x0F,
    TunnelAppPacketClientToServer = 0x10,
    TunnelAppPacketServerToClient = 0x11,
    CharacterTransferRequest = 0x12,
    CharacterTransferReply = 0x13,
}
