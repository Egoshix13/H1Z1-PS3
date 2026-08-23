using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LoginServer.Account;

namespace LoginServer.Login;

/// <summary>
/// Turns a <c>LoginRequest</c> (LoginUdp_11 opcode 0x01) into a stable account key.
///
/// <para>
/// <b>What the 1087 client actually sends.</b> The packet is
/// <c>string sessionId | string systemFingerPrint | u32 Locale | u32 ThirdPartyAuthTicket |
/// u32 ThirdPartyUserId | u32 ThirdPartyId</c>
/// (schema: <c>reference\src\packets\LoginUdp\LoginUdp_11\loginpackets.ts:77</c>). The three
/// third-party fields are literal zeros in every capture — no Steam ticket ever reaches the game
/// socket. The two strings are what identify anybody:
/// </para>
/// <list type="number">
/// <item><description>
/// <b><c>sessionId</c> — the account key.</b> The client fills it from
/// <c>ClientConfig.ini</c>: either the literal <c>SessionId=</c> value, or, when the ini carries a
/// <c>SteamGatewayUrl=</c> instead, whatever token the client gets back from HTTP-POSTing that URL.
/// Evidence: the reference implementation's capture (<c>out\zonedecode_entities\ops\cPacketIdBaseServerPacket.txt</c>,
/// udp/1115 c2s) has three separate login connections, minutes apart, from different source ports,
/// all sending the identical 18-byte string <c>0xc22611ed7754bcc6</c>; a fourth machine with a
/// stock ini sends the literal <c>"0"</c>. Our own node reference parsed the same field off this
/// client as <c>sessionId: '0'</c>
/// (<c>out\h1z1-1087-run_20260815-162029.err.log:49</c>). The reference login server keys its
/// character list on exactly this string (<c>loginserver.ts:540</c> — <c>authKey</c> is
/// <c>sessionId</c>, JSON-unwrapped if it parses).
/// </description></item>
/// <item><description>
/// <b><c>systemFingerPrint</c> — the fallback key.</b> A ~941-byte
/// <c>&lt;SystemFingerprint&gt;</c> XML of base64 SHA-256 hardware digests (video card, five NIC
/// ids, drive serial/model/revision/vendor/size, computer name). Byte-identical across all four
/// captured sessions including the one that sent <c>sessionId="0"</c>. It is per-MACHINE, not
/// per-account, so it is the fallback and never the primary: two accounts on one PC collide under
/// it, and one account on two PCs splits.
/// </description></item>
/// </list>
///
/// <para>
/// <b>The ladder, and why.</b> A stock <c>ClientConfig.ini</c> ships <c>SessionId=0</c>, so if we
/// keyed only on <c>sessionId</c> all 150 players would be one account. If we keyed only on the
/// fingerprint, a real launcher handing out per-player tickets would be ignored. So: a meaningful
/// <c>sessionId</c> wins; otherwise the fingerprint; otherwise the remote IP; and the endpoint
/// (IP:port) is never used, because the port changes on every reconnect — which is precisely why
/// nothing persisted before this wave.
/// </para>
/// </summary>
internal static class AccountIdentity
{
    /// <summary>
    /// Forces one rung of the ladder for a whole run: <c>sid</c>, <c>hw</c>, <c>ip</c> or
    /// <c>endpoint</c>. Unset = the ladder below. Useful for a click-test where you want two
    /// clients on one PC to be two accounts (<c>ip</c> will not do it; run them with different
    /// <c>SessionId=</c> lines and leave this unset).
    /// </summary>
    private static readonly string Mode =
        (Environment.GetEnvironmentVariable("H1Z1_ACCOUNT_KEY_MODE") ?? string.Empty)
            .Trim()
            .ToLowerInvariant();

    /// <summary>
    /// <c>sessionId</c> values that mean "the launcher did not fill this in". The reference caps
    /// the field at 100 chars before trying to JSON-parse it (<c>loginserver.ts:545</c>).
    /// </summary>
    private static readonly HashSet<string> Placeholders =
        new(StringComparer.OrdinalIgnoreCase) { string.Empty, "0", "0x0", "null", "none", "-1" };

    internal readonly record struct Identity(string Key, string Evidence, bool Rejected = false)
    {
        public bool IsFallback => !Evidence.StartsWith("sessionId", StringComparison.Ordinal);

        /// <summary>ROUND 31: an lp2-shaped ticket that did not verify, or any non-ticket login
        /// while <c>H1Z1_REQUIRE_TICKET=1</c>. <see cref="Key"/> is empty and no account is
        /// opened; see <c>LoginPacketHandler.HandleLoginRequest</c> for what the client is
        /// told.</summary>
        public static Identity Refuse(string why) => new(string.Empty, why, Rejected: true);
    }

    /// <summary>
    /// <paramref name="sessionId"/> and <paramref name="fingerprint"/> come straight off the wire;
    /// either may be empty when a bot or a malformed client skips them.
    /// </summary>
    public static Identity Derive(string sessionId, string fingerprint, IPEndPoint remote)
    {
        string ticket = Unwrap(sessionId);

        // ROUND 31 — THE NEW TOP RUNG. A launcher ticket that VERIFIES is the strongest identity
        // this server can have: it was minted by the website against a real account, it cannot be
        // typed into an ini by hand, and it expires. It therefore sits above every rung below,
        // including the forced H1Z1_ACCOUNT_KEY_MODE overrides — a forced mode is a debugging
        // convenience and must not be able to downgrade a signed identity into a shared one.
        //
        // Note the shape of the test: LooksLikeTicket is checked BEFORE the secret is consulted,
        // so an lp2-shaped string with a forged signature reaches Verify and is REJECTED. Falling
        // through to the sid: rung instead would mean a forger who guessed the format got a
        // working account under any account id they liked, which is the exact hole this closes.
        if (TicketCodec.LooksLikeTicket(ticket))
        {
            return FromTicket(ticket);
        }

        if (AccountTicket.RequireTicket)
        {
            // Public-server mode. lp1.*, a stock SessionId=0, a hardware fingerprint and a raw IP
            // are all anonymous, and an anonymous player cannot own a leaderboard row.
            return Identity.Refuse(
                $"H1Z1_REQUIRE_TICKET=1 and the sessionId is not an lp2 ticket "
                    + $"(\"{Trim(ticket)}\")");
        }

        return Mode switch
        {
            "sid" => new Identity($"sid:{ticket}", "sessionId (forced by H1Z1_ACCOUNT_KEY_MODE)"),
            "hw" => Hardware(fingerprint, remote, forced: true),
            "ip" => new Identity($"ip:{remote.Address}", "remote IP (forced by H1Z1_ACCOUNT_KEY_MODE)"),
            "endpoint" => new Identity($"ep:{remote}", "IP:port (forced — does NOT persist across reconnects)"),
            _ when ticket.Length > 0 && !Placeholders.Contains(ticket) =>
                new Identity($"sid:{ticket}", "sessionId ticket from ClientConfig.ini/SteamGateway"),
            _ => Hardware(fingerprint, remote, forced: false),
        };
    }

    /// <summary>
    /// ROUND 31. Turns an lp2-shaped sessionId into an identity, or into a refusal.
    ///
    /// <para>
    /// <b>No secret configured is not a rejection.</b> With <c>H1Z1_TICKET_SECRET</c> unset this
    /// server is a development box and an <c>lp2.*</c> string is filed as <c>sid:&lt;ticket&gt;</c>
    /// exactly like an <c>lp1.*</c> one — the pre-round-31 behaviour, byte for byte, so nothing a
    /// developer already has on disk changes identity. The moment a secret exists, the same string
    /// is verified and a bad one is refused.
    /// </para>
    /// </summary>
    private static Identity FromTicket(string ticket)
    {
        TicketCodec.Result result = TicketCodec.Verify(
            ticket,
            AccountTicket.Secret,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            out string accountId);

        switch (result)
        {
            case TicketCodec.Result.Ok:
                return new Identity(
                    TicketCodec.AccountKeyFor(accountId),
                    $"sessionId lp2 ticket, HMAC verified (account {accountId})");

            case TicketCodec.Result.NoSecret when AccountTicket.RequireTicket:
                return Identity.Refuse(
                    "H1Z1_REQUIRE_TICKET=1 but H1Z1_TICKET_SECRET is unset — nothing can be "
                        + "verified, so nothing is accepted");

            case TicketCodec.Result.NoSecret:
                return new Identity(
                    $"sid:{ticket}",
                    "sessionId lp2 ticket, UNVERIFIED (no H1Z1_TICKET_SECRET — dev mode)");

            default:
                return Identity.Refuse(
                    $"lp2 ticket REFUSED: {result} ({TicketCodec.Redact(ticket)})");
        }
    }

    private static string Trim(string value) =>
        value.Length <= 32 ? value : $"{value[..32]}...";

    private static Identity Hardware(string fingerprint, IPEndPoint remote, bool forced)
    {
        if (fingerprint.Length == 0)
        {
            return new Identity(
                $"ip:{remote.Address}",
                "remote IP — no sessionId AND no systemFingerPrint on the wire");
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        string key = Convert.ToHexString(digest.AsSpan(0, 12)).ToLowerInvariant();

        return new Identity(
            $"hw:{key}",
            forced
                ? "systemFingerPrint (forced by H1Z1_ACCOUNT_KEY_MODE)"
                : "systemFingerPrint — ClientConfig.ini has no per-player SessionId=");
    }

    /// <summary>
    /// The reference strips backslashes and then tries to JSON-parse the field, taking
    /// <c>.sessionId</c> out of <c>{"sessionId":"…","gameVersion":n}</c> when it parses and using
    /// the raw string when it does not (<c>loginserver.ts:543-563</c>). Same two branches here.
    /// </summary>
    internal static string Unwrap(string sessionId)
    {
        string raw = (sessionId ?? string.Empty).Replace("\\", string.Empty).Trim();

        if (raw.Length is 0 or > 100 || raw[0] != '{')
        {
            return raw;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("sessionId", out JsonElement inner))
            {
                string? unwrapped = inner.ValueKind == JsonValueKind.String
                    ? inner.GetString()
                    : inner.ToString();

                if (!string.IsNullOrWhiteSpace(unwrapped))
                {
                    return unwrapped.Trim();
                }
            }
        }
        catch (JsonException)
        {
            // "In case of shitty json formatting" — the reference's own comment. Fall through to
            // the raw string, exactly as it does.
        }

        return raw;
    }

    /// <summary>
    /// One line for the log, short enough to read: the fingerprint is ~941 bytes of base64 and
    /// dumping it whole per login makes the log unreadable, but the ComputerName digest alone is
    /// enough to tell two machines apart at a glance.
    /// </summary>
    internal static string Summarise(string fingerprint)
    {
        if (fingerprint.Length == 0)
        {
            return "(none)";
        }

        const string marker = "ComputerName=\"";
        int at = fingerprint.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
        {
            return $"{fingerprint.Length} bytes, no ComputerName";
        }

        int start = at + marker.Length;
        int end = fingerprint.IndexOf('"', start);
        string name = end > start ? fingerprint[start..Math.Min(end, start + 12)] : "?";

        return $"{fingerprint.Length} bytes, ComputerName={name}…";
    }
}
