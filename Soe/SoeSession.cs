using System.Net;

namespace LoginServer.Soe;

internal delegate void SessionPacketHandler(SoeSession session, ReadOnlySpan<byte> packet);

/// <summary>One client connection, keyed by remote endpoint.</summary>
internal sealed class SoeSession
{
    public SoeSession(
        IPEndPoint remote,
        uint sessionId,
        string protocolName,
        SessionParameters parameters,
        bool useEncryption)
    {
        Remote = remote;
        SessionId = sessionId;
        ProtocolName = protocolName;
        Parameters = parameters;
        UseEncryption = useEncryption;

        Output = new ReliableOutputStream(UseEncryption);
        Input = new ReliableInputStream(UseEncryption, packet => Handler?.Invoke(this, packet));
    }

    public IPEndPoint Remote { get; }

    /// <summary>Chosen by the client and echoed back verbatim. Never generated here.</summary>
    public uint SessionId { get; }

    public string ProtocolName { get; }

    public SessionParameters Parameters { get; }

    /// <summary>
    /// RC4 on the reliable channel. Enabled by protocol name at SessionRequest for
    /// "LoginUdp_11", and separately by <see cref="EnableEncryption"/> once the zone's gateway
    /// LoginRequest has been handled — the zone announces "ExternalGatewayApi_3" and so starts
    /// in the clear, then turns RC4 on mid-session.
    /// </summary>
    public bool UseEncryption { get; private set; }

    /// <summary>
    /// Turns RC4 on for both directions from this point forward. Idempotent, and deliberately
    /// one-way: there is no path in the protocol that turns encryption back off.
    /// </summary>
    public void EnableEncryption()
    {
        if (UseEncryption)
        {
            return;
        }

        UseEncryption = true;
        Input.UseEncryption = true;
        Output.UseEncryption = true;
    }

    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> at the last datagram received from this endpoint, of
    /// any kind. Read by <c>SoeServer</c>'s sweep to retire sessions that have gone silent.
    ///
    /// <para>
    /// ⚠️ Updated for EVERY inbound opcode, Ping included. A client sitting at a menu sends
    /// nothing but pings for minutes at a time, and a liveness check that only counted reliable
    /// data would reap it mid-session.
    /// </para>
    /// <para>
    /// TickCount64 rather than DateTimeOffset deliberately: this is compared four times a second
    /// against a monotonic clock, and it must not be movable by an NTP correction or a daylight
    /// saving change. <see cref="CreatedAt"/> is a wall-clock timestamp because it is only ever
    /// read by a human.
    /// </para>
    /// </summary>
    public long LastInboundAt { get; private set; } = Environment.TickCount64;

    /// <summary>Records that something arrived from this endpoint just now.</summary>
    public void Touch() => LastInboundAt = Environment.TickCount64;

    public ReliableInputStream Input { get; }

    public ReliableOutputStream Output { get; }

    /// <summary>Set by the server after construction, so the stream can call back into it.</summary>
    public SessionPacketHandler? Handler { get; set; }
}
