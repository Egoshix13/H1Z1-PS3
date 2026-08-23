using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LoginServer.Account;

/// <summary>
/// The <c>lp2</c> launcher ticket — <b>round 31, shared contract v1</b>.
///
/// <para>
/// <c>lp2.&lt;accountId&gt;.&lt;expUnix&gt;.&lt;sig&gt;</c> where
/// <list type="bullet">
/// <item><description><c>accountId</c> = 32 LOWERCASE hex characters (a GUID formatted "N");</description></item>
/// <item><description><c>expUnix</c> = decimal seconds since the epoch, no sign, no padding;</description></item>
/// <item><description><c>sig</c> = the FIRST 16 hex characters (8 bytes) of
/// <c>HMAC-SHA256(key, "lp2.&lt;accountId&gt;.&lt;expUnix&gt;")</c>, lowercase;</description></item>
/// <item><description><c>key</c> = the base64-DECODED bytes of env <c>H1Z1_TICKET_SECRET</c>
/// (at least 32 bytes). The base64 TEXT is never the key — decoding it is part of the contract.</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Why the whole thing has to stay under 100 characters.</b> It travels as
/// <c>LoginRequest.sessionId</c>, and the reference login server throws away any sessionId longer
/// than 100 chars before it even tries to read it (<c>loginserver.ts:551</c>), which
/// <c>AccountIdentity.Unwrap</c> mirrors. With a 32-hex account id and a 10-digit expiry the
/// ticket is exactly 64 characters, so there are 36 to spare and no version of this format may
/// spend them.
/// </para>
///
/// <para>
/// <b>Verification is stateless.</b> No HTTP call in the login hot path: the game server and the
/// web server share one secret and each computes the same 8 bytes. The comparison is
/// <see cref="CryptographicOperations.FixedTimeEquals"/> over the raw bytes rather than a string
/// compare, because a string compare leaks the length of the matching prefix and a forger can walk
/// a signature out of it one nibble at a time.
/// </para>
///
/// <para>
/// <b>The 300-second skew.</b> Acceptance is <c>now &lt; exp + 300</c>, not <c>now &lt; exp</c>.
/// The web server mints with a 24 h TTL against ITS clock; the game server may be a different box
/// with a different NTP history, and a ticket rejected five seconds after it was minted because
/// two clocks disagree is indistinguishable, from the player's chair, from a broken login. Five
/// minutes of grace on a 24-hour token costs 0.35% of its lifetime.
/// </para>
///
/// <para>
/// This file is written independently of <c>H1Z1.Web</c>'s copy on purpose (agent r31-web owns
/// that one). The two are pinned together by the fixed test vector in <c>AccountSelfTest</c> —
/// same secret, same account id, same expiry, same 64 characters out — so a divergence fails a
/// self-test instead of a player's login.
/// </para>
/// </summary>
internal static class TicketCodec
{
    /// <summary>Every lp2 ticket starts with this, and nothing else this server accepts does.</summary>
    internal const string Prefix = "lp2.";

    /// <summary>Contract v1: 32 hex characters, lowercase, GUID "N".</summary>
    internal const int AccountIdLength = 32;

    /// <summary>Contract v1: the first 8 bytes of the MAC, as 16 lowercase hex characters.</summary>
    internal const int SignatureHexLength = 16;

    /// <summary>Clock skew allowed past <c>exp</c>, in seconds. See the class remarks.</summary>
    internal const long ClockSkewSeconds = 300;

    /// <summary>
    /// The reference's own sessionId ceiling (<c>loginserver.ts:551</c>). A ticket over this is
    /// refused before any crypto runs — it can never have come from a conforming minter.
    /// </summary>
    internal const int MaxTicketLength = 100;

    internal enum Result
    {
        Ok = 0,

        /// <summary>Not an lp2 ticket at all — no prefix, or not four dot-separated parts.</summary>
        NotATicket,

        /// <summary>lp2-shaped but structurally wrong: bad account id, bad expiry, bad signature
        /// length, over the length cap.</summary>
        Malformed,

        /// <summary>Structurally fine, signature does not verify. A forgery, or the wrong secret.</summary>
        BadSignature,

        /// <summary>Signature verified, <c>exp + skew</c> is in the past.</summary>
        Expired,

        /// <summary>No secret configured, so nothing can be verified. Callers decide what that
        /// means (dev = treat as opaque, public = refuse).</summary>
        NoSecret,
    }

    /// <summary>
    /// Cheap shape test used by the identity ladder BEFORE it knows whether a secret exists: does
    /// this string claim to be an lp2 ticket? Deliberately does not look at the signature — a
    /// forged ticket must reach <see cref="Verify"/> and be REJECTED there, not silently demoted
    /// to an opaque <c>sid:</c> key, which would be exactly the hole this wave closes.
    /// </summary>
    internal static bool LooksLikeTicket(string? candidate) =>
        candidate is not null
        && candidate.StartsWith(Prefix, StringComparison.Ordinal)
        && candidate.Length <= MaxTicketLength
        && CountDots(candidate) == 3;

    private static int CountDots(string s)
    {
        int dots = 0;

        foreach (char c in s)
        {
            if (c == '.')
            {
                dots++;
            }
        }

        return dots;
    }

    /// <summary>
    /// Mints a ticket. The GAME server never needs this in production — the web server mints — but
    /// the self-test does, and so does anybody debugging a login with no web server running.
    /// </summary>
    internal static string Mint(ReadOnlySpan<byte> key, string accountId, long expUnix)
    {
        string message = $"{Prefix}{accountId}.{expUnix.ToString(CultureInfo.InvariantCulture)}";
        return $"{message}.{Sign(key, message)}";
    }

    /// <summary>The 16 lowercase hex characters of the contract, for one already-built message.</summary>
    internal static string Sign(ReadOnlySpan<byte> key, string message)
    {
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message), mac);
        return Convert.ToHexString(mac[..(SignatureHexLength / 2)]).ToLowerInvariant();
    }

    /// <summary>
    /// The whole verification. <paramref name="nowUnix"/> is a parameter rather than a call to
    /// <c>DateTimeOffset.UtcNow</c> so the expiry branches are testable without sleeping.
    /// </summary>
    /// <param name="accountId">The 32-hex id, set only when the result is <see cref="Result.Ok"/>.</param>
    internal static Result Verify(
        string? candidate, ReadOnlySpan<byte> key, long nowUnix, out string accountId)
    {
        accountId = string.Empty;

        if (!LooksLikeTicket(candidate))
        {
            return Result.NotATicket;
        }

        if (key.Length == 0)
        {
            return Result.NoSecret;
        }

        string ticket = candidate!;

        // Split by hand rather than String.Split: the parts are wanted as spans of the ORIGINAL
        // string so the signed message can be taken as a prefix of it rather than re-joined. A
        // re-join that normalised anything at all would verify a ticket the minter never produced.
        int firstDot = Prefix.Length - 1;
        int secondDot = ticket.IndexOf('.', firstDot + 1);
        int thirdDot = secondDot < 0 ? -1 : ticket.IndexOf('.', secondDot + 1);

        if (secondDot < 0 || thirdDot < 0)
        {
            return Result.Malformed;
        }

        ReadOnlySpan<char> idPart = ticket.AsSpan(firstDot + 1, secondDot - firstDot - 1);
        ReadOnlySpan<char> expPart = ticket.AsSpan(secondDot + 1, thirdDot - secondDot - 1);
        ReadOnlySpan<char> sigPart = ticket.AsSpan(thirdDot + 1);

        if (idPart.Length != AccountIdLength || !IsLowerHex(idPart))
        {
            return Result.Malformed;
        }

        if (expPart.Length is 0 or > 19
            || !long.TryParse(expPart, NumberStyles.None, CultureInfo.InvariantCulture, out long exp))
        {
            return Result.Malformed;
        }

        if (sigPart.Length != SignatureHexLength || !IsLowerHex(sigPart))
        {
            return Result.Malformed;
        }

        // The signed message is the ticket up to (not including) the third dot — byte-for-byte
        // what the minter hashed.
        string message = ticket[..thirdDot];

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message), mac);

        Span<byte> presented = stackalloc byte[SignatureHexLength / 2];

        if (!TryParseHex(sigPart, presented))
        {
            return Result.Malformed;
        }

        if (!CryptographicOperations.FixedTimeEquals(mac[..presented.Length], presented))
        {
            return Result.BadSignature;
        }

        if (nowUnix >= exp + ClockSkewSeconds)
        {
            return Result.Expired;
        }

        accountId = new string(idPart);
        return Result.Ok;
    }

    /// <summary>
    /// The account key an accepted ticket is filed under: <c>acct:&lt;accountId&gt;</c>, the new
    /// top rung above <c>sid:</c>. Lower-cased so a ticket that somehow arrived with upper-case hex
    /// could never open a second account for the same person.
    /// </summary>
    internal static string AccountKeyFor(string accountId) =>
        $"acct:{accountId.ToLowerInvariant()}";

    /// <summary>
    /// The inverse: the 32-hex account id inside an <c>acct:</c> key, or the empty string for any
    /// other rung. This is the ONLY way the web-facing calls learn an account id — a <c>sid:</c> /
    /// <c>hw:</c> / <c>ip:</c> account has no web identity and must never be reported to the web
    /// API under an invented one.
    /// </summary>
    internal static string AccountIdFromKey(string? accountKey)
    {
        const string keyPrefix = "acct:";

        if (accountKey is null
            || !accountKey.StartsWith(keyPrefix, StringComparison.Ordinal)
            || accountKey.Length != keyPrefix.Length + AccountIdLength)
        {
            return string.Empty;
        }

        ReadOnlySpan<char> id = accountKey.AsSpan(keyPrefix.Length);
        return IsLowerHex(id) ? new string(id) : string.Empty;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (char c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool TryParseHex(ReadOnlySpan<char> hex, Span<byte> into)
    {
        if (hex.Length != into.Length * 2)
        {
            return false;
        }

        for (int i = 0; i < into.Length; i++)
        {
            int hi = HexValue(hex[i * 2]);
            int lo = HexValue(hex[(i * 2) + 1]);

            if (hi < 0 || lo < 0)
            {
                return false;
            }

            into[i] = (byte)((hi << 4) | lo);
        }

        return true;
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };

    /// <summary>
    /// One line for the log. Never prints the signature — a log pasted into a bug report must not
    /// hand the reader a working ticket.
    /// </summary>
    internal static string Redact(string? ticket)
    {
        if (string.IsNullOrEmpty(ticket))
        {
            return "(empty)";
        }

        int lastDot = ticket.LastIndexOf('.');
        return lastDot < 0 ? ticket : $"{ticket[..(lastDot + 1)]}...";
    }
}
