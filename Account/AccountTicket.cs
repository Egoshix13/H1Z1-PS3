using System.Security.Cryptography;

namespace LoginServer.Account;

/// <summary>
/// <b>Round 31, the one place every account/web switch is read.</b>
///
/// <para>
/// Four environment variables decide whether this server is a development box or a public one, and
/// they were deliberately NOT scattered across the four files that need them: the difference
/// between "any string is an account" and "only a signed ticket is an account" is the single most
/// consequential configuration this project has, and it has to be readable in one screen.
/// </para>
///
/// <list type="table">
/// <listheader><term>variable</term><description>effect</description></listheader>
/// <item><term><c>H1Z1_TICKET_SECRET</c></term><description>base64, decodes to >= 32 bytes. UNSET =
/// today's behaviour exactly: an <c>lp2.*</c> string is an opaque <c>sid:</c> ticket like any
/// other, nothing is verified, nothing is rejected. SET = <c>lp2.*</c> tickets are verified and a
/// bad one is refused.</description></item>
/// <item><term><c>H1Z1_REQUIRE_TICKET</c></term><description><c>1</c>/<c>true</c> = public-server
/// mode: a session id that is not a VALID lp2 ticket is refused, which includes <c>lp1.*</c>,
/// the hardware-fingerprint rung and the remote-IP rung. Implies a secret must be set; without one
/// this server refuses to accept anybody and says so at boot rather than quietly letting everyone
/// in.</description></item>
/// <item><term><c>H1Z1_WEB_API</c></term><description>base URL of <c>H1Z1.Web</c>, e.g.
/// <c>http://127.0.0.1:31280</c>. Unset = no HTTP is attempted at all and every web-backed feature
/// degrades to the local store.</description></item>
/// <item><term><c>H1Z1_SERVER_KEY</c></term><description>the shared secret sent as
/// <c>X-H1Z1-Server-Key</c>. Both this and <c>H1Z1_WEB_API</c> must be set before a single request
/// leaves this process.</description></item>
/// <item><term><c>H1Z1_SERVER_ID</c></term><description>which game server the web DB is being told
/// about. Default <c>local</c>.</description></item>
/// <item><term><c>H1Z1_NAME_CLAIM_OFFLINE</c></term><description><c>allow</c> (default) or
/// <c>refuse</c> — see <see cref="NameClaimOfflinePolicy"/>.</description></item>
/// <item><term><c>H1Z1_TICKET_REJECT_MODE</c></term><description><c>silent</c> (default) or
/// <c>failreply</c> — see <see cref="RejectMode"/>.</description></item>
/// <item><term><c>H1Z1_CLAIM_ON_NAMECHECK</c></term><description><c>1</c> makes the per-keystroke
/// name-validation packet call the web claim endpoint. Default OFF; see
/// <see cref="ClaimOnNameValidation"/> for why.</description></item>
/// </list>
///
/// <para>
/// Everything here is re-readable at runtime through <see cref="Reload"/> — not because production
/// ever changes it, but because the self-test has to walk every combination in one process.
/// </para>
/// </summary>
internal static class AccountTicket
{
    /// <summary>
    /// <b>MASTER OFF-SWITCH for the whole round-31 account spine.</b> False and this server behaves
    /// exactly as it did at <c>main@296fda4</c>: no ticket verification, no name claim, no result
    /// queue, no presence. Everything below still reads its environment so the boot banner can say
    /// what WOULD have happened.
    /// </summary>
    internal const bool Enabled = true;

    /// <summary><see cref="Enabled"/> as a runtime value. A const read in an <c>if</c> is folded
    /// away and CS0162 follows, and this project builds warning-clean - the same dodge, for the
    /// same reason, as <c>AccountStore.OffGate</c>.</summary>
    internal static bool On { get; } = Enabled;

    /// <summary>
    /// What happens when the web API cannot be reached (down, DNS, timeout) at the moment a player
    /// presses "create" on a name.
    ///
    /// <para>
    /// <b>ALLOW (default).</b> The local store's own uniqueness check decides, the character is
    /// created, and the claim is written to the retry queue with an
    /// <c>[ACCOUNT] name claim deferred</c> line. The risk is a genuine race: two players on two
    /// servers take the same name during the outage and the web DB ends up with a duplicate, which
    /// a human resolves later. The alternative costs every player on the server their ability to
    /// start playing because a website is down, and this is a game server.
    /// </para>
    /// <para>
    /// <b>REFUSE.</b> Character creation fails with the client's INVALID status until the web is
    /// back. Correct for a launch where leaderboard identity must never be ambiguous.
    /// </para>
    /// </summary>
    internal enum OfflinePolicy
    {
        Allow = 0,
        Refuse = 1,
    }

    /// <summary>
    /// What a client that presented an lp2-shaped ticket which did NOT verify is told.
    ///
    /// <para>
    /// <b>SILENT (default).</b> No LoginReply is sent and every later packet on that connection is
    /// ignored. Chosen because <b>there is no evidence anywhere in this project of what a failure
    /// LoginReply looks like</b>: the reference login server sends <c>loggedIn: true</c>
    /// unconditionally (<c>loginserver.ts:574</c> and the 2016 branch below it — there is no
    /// failure path in it at all), our LoginReply is a captured blob rather than a builder, and no
    /// capture of a refused login exists. Inventing one would be inventing a layout, which law 1
    /// forbids. The player sees the launcher's own connection timeout, which is at least a true
    /// statement.
    /// </para>
    /// <para>
    /// <b>FAILREPLY.</b> Sends the captured LoginReply with byte 1 (<c>loggedIn</c>) cleared and
    /// the <c>status</c> u32 zeroed. This is a one-field mutation of real captured bytes rather
    /// than an invented packet, but <b>what the 1087 client draws for it is UNPROVEN</b> — it may
    /// show an error, it may hang identically to SILENT, it may crash. It exists so the user can
    /// settle that with one click-test without a code change.
    /// </para>
    /// </summary>
    internal enum RejectBehaviour
    {
        Silent = 0,
        FailReply = 1,
    }

    /// <summary>How long a synchronous web call in the login path may block before it is treated
    /// as an outage. The login handler runs on the UDP receive thread, so this is also the longest
    /// any other player can be stalled by somebody else pressing "create".</summary>
    internal const int WebTimeoutMs = 2000;

    private static byte[] _secret = [];

    private static bool _requireTicket;

    private static string _webApi = string.Empty;

    private static string _serverKey = string.Empty;

    private static string _serverId = "local";

    private static OfflinePolicy _offline = OfflinePolicy.Allow;

    private static RejectBehaviour _reject = RejectBehaviour.Silent;

    private static bool _claimOnNameValidation;

    private static string _secretComplaint = string.Empty;

    static AccountTicket() => Reload();

    /// <summary>The HMAC key, decoded. Empty when no usable secret is configured.</summary>
    internal static ReadOnlySpan<byte> Secret => _secret;

    /// <summary>True when lp2 tickets are verified rather than treated as opaque strings.</summary>
    internal static bool VerifyTickets => On && _secret.Length > 0;

    /// <summary>Public-server mode: nothing but a valid lp2 ticket may log in.</summary>
    internal static bool RequireTicket => On && _requireTicket;

    /// <summary>Base URL of H1Z1.Web with no trailing slash, or empty when no web is configured.</summary>
    internal static string WebApi => _webApi;

    internal static string ServerKey => _serverKey;

    internal static string ServerId => _serverId;

    /// <summary>True when both the URL and the server key are present — the only state in which
    /// any HTTP request is ever attempted.</summary>
    internal static bool WebConfigured => On && _webApi.Length > 0 && _serverKey.Length > 0;

    internal static OfflinePolicy NameClaimOfflinePolicy => _offline;

    internal static RejectBehaviour RejectMode => _reject;

    /// <summary>
    /// Whether the per-keystroke <c>nameValidationRequest</c> (tunnel 0x10 sub 0x01) calls the web
    /// claim endpoint.
    ///
    /// <para>
    /// <b>Default FALSE, and the reason is the contract's own wording.</b> The claim endpoint is
    /// "one name per account"; the client sends a validation request as the player TYPES, so a
    /// player spelling "Sammy" sends S, Sa, Sam, Samm, Sammy. Claiming on each would burn four
    /// names per account and hand the web DB a name the player never chose. Left off, the tick and
    /// cross under the name box come from the local store exactly as they do today, and the one
    /// authoritative global claim happens at CharacterCreate — which is the moment the name becomes
    /// real anyway.
    /// </para>
    /// <para>
    /// Turn it on (<c>H1Z1_CLAIM_ON_NAMECHECK=1</c>) only against a web build whose claim endpoint
    /// is idempotent per account, or once r31-web adds a read-only name-availability endpoint that
    /// this can be re-pointed at (noted as a follow-up in the round-31 ticket report).
    /// </para>
    /// </summary>
    internal static bool ClaimOnNameValidation => WebConfigured && _claimOnNameValidation;

    /// <summary>Re-reads every variable. Called at boot and by the self-test between cases.</summary>
    internal static void Reload()
    {
        _secretComplaint = string.Empty;
        _secret = ReadSecret(out _secretComplaint);
        _requireTicket = Flag("H1Z1_REQUIRE_TICKET");
        _webApi = (Environment.GetEnvironmentVariable("H1Z1_WEB_API") ?? string.Empty)
            .Trim()
            .TrimEnd('/');
        _serverKey = (Environment.GetEnvironmentVariable("H1Z1_SERVER_KEY") ?? string.Empty).Trim();
        _serverId = (Environment.GetEnvironmentVariable("H1Z1_SERVER_ID") ?? string.Empty).Trim()
            is { Length: > 0 } id
            ? id
            : "local";

        _offline =
            (Environment.GetEnvironmentVariable("H1Z1_NAME_CLAIM_OFFLINE") ?? string.Empty)
                .Trim()
                .ToLowerInvariant()
                is "refuse" or "reject" or "deny"
                ? OfflinePolicy.Refuse
                : OfflinePolicy.Allow;

        _reject =
            (Environment.GetEnvironmentVariable("H1Z1_TICKET_REJECT_MODE") ?? string.Empty)
                .Trim()
                .ToLowerInvariant()
                is "failreply" or "reply" or "fail"
                ? RejectBehaviour.FailReply
                : RejectBehaviour.Silent;

        _claimOnNameValidation = Flag("H1Z1_CLAIM_ON_NAMECHECK");
    }

    /// <summary>
    /// For the self-test only: forces a secret without going through the environment, so the
    /// verified/unverified branches can both be walked in one process.
    /// </summary>
    internal static void OverrideSecretForTest(byte[]? secret)
    {
        _secret = secret ?? [];
        _secretComplaint = string.Empty;
    }

    /// <summary>For the self-test only.</summary>
    internal static void OverrideRequireTicketForTest(bool require) => _requireTicket = require;

    /// <summary>For the self-test only.</summary>
    internal static void OverrideWebForTest(string baseUrl, string serverKey)
    {
        _webApi = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        _serverKey = (serverKey ?? string.Empty).Trim();
    }

    /// <summary>For the self-test only.</summary>
    internal static void OverrideOfflinePolicyForTest(OfflinePolicy policy) => _offline = policy;

    /// <summary>For the self-test only.</summary>
    internal static void OverrideClaimOnNameValidationForTest(bool on) => _claimOnNameValidation = on;

    private static bool Flag(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? string.Empty).Trim().ToLowerInvariant()
            is "1" or "true" or "yes" or "on";

    private static byte[] ReadSecret(out string complaint)
    {
        complaint = string.Empty;
        string raw = (Environment.GetEnvironmentVariable("H1Z1_TICKET_SECRET") ?? string.Empty).Trim();

        if (raw.Length == 0)
        {
            return [];
        }

        byte[] decoded;

        try
        {
            decoded = Convert.FromBase64String(raw);
        }
        catch (FormatException)
        {
            complaint =
                "H1Z1_TICKET_SECRET is set but is not valid base64 — it is being IGNORED, so this "
                    + "server is accepting unverified tickets. Generate one with: "
                    + "[Convert]::ToBase64String((1..32|%{Get-Random -Max 256}))";
            return [];
        }

        if (decoded.Length < 32)
        {
            complaint =
                $"H1Z1_TICKET_SECRET decodes to {decoded.Length} bytes; the contract requires at "
                    + "least 32. It is being IGNORED — this server is accepting unverified tickets.";
            CryptographicOperations.ZeroMemory(decoded);
            return [];
        }

        return decoded;
    }

    /// <summary>
    /// The boot banner. One block, printed once, saying in plain words which of the two servers
    /// this is — because "the ticket check is on" and "the ticket check silently did nothing" have
    /// looked identical in every log this project has ever written.
    /// </summary>
    internal static void Announce()
    {
        if (!On)
        {
            Console.WriteLine(
                "[ACCOUNT] ⚠ AccountTicket.Enabled is FALSE — the whole round-31 account spine is "
                    + "off: no ticket verification, no name claim, no result queue, no presence.");
            return;
        }

        if (_secretComplaint.Length > 0)
        {
            Console.WriteLine($"[ACCOUNT] ⚠ {_secretComplaint}");
        }

        Console.WriteLine(
            VerifyTickets
                ? $"[ACCOUNT] lp2 ticket verification ON ({_secret.Length}-byte secret) — a bad "
                    + $"signature or an expired ticket is REJECTED ({_reject}); skew "
                    + $"{TicketCodec.ClockSkewSeconds}s"
                : "[ACCOUNT] lp2 ticket verification OFF (no H1Z1_TICKET_SECRET) — an lp2.* "
                    + "sessionId is treated as an opaque sid: ticket, exactly as before round 31. "
                    + "DEVELOPMENT ONLY: any string is an account.");

        if (RequireTicket)
        {
            Console.WriteLine(
                VerifyTickets
                    ? "[ACCOUNT] H1Z1_REQUIRE_TICKET=1 — PUBLIC MODE: lp1.*, hardware-fingerprint "
                        + "and remote-IP logins are all refused. Only a valid lp2 ticket plays."
                    : "[ACCOUNT] ⚠ H1Z1_REQUIRE_TICKET=1 but there is NO usable secret, so NO ONE "
                        + "can log in. Set H1Z1_TICKET_SECRET or clear H1Z1_REQUIRE_TICKET.");
        }

        Console.WriteLine(
            WebConfigured
                ? $"[ACCOUNT] web API {_webApi} (server id \"{_serverId}\", {WebTimeoutMs} ms "
                    + $"timeout, offline name policy {_offline}, claim-on-namecheck "
                    + $"{(_claimOnNameValidation ? "ON" : "off")})"
                : "[ACCOUNT] no web API configured (H1Z1_WEB_API / H1Z1_SERVER_KEY) — names are "
                    + "unique on THIS server only, and match results stay in the local account "
                    + "files.");
    }
}
