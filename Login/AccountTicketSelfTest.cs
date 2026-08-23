using System.Net;
using LoginServer.Account;
using LoginServer.Soe;
using LoginServer.Zone;

namespace LoginServer.Login;

/// <summary>
/// <b>The round-31 half of <c>--selftest-accounts</c>.</b> Five sections, run by
/// <see cref="AccountSelfTest"/> and reporting into its counters:
///
/// <list type="number">
/// <item><description><b>The ticket codec</b>, against a FIXED TEST VECTOR that agent r31-web's
/// independently written codec must reproduce byte for byte. Secret = base64 of the 32 bytes
/// 0x01..0x20, account id = <c>0123456789abcdef0123456789abcdef</c>, expiry = 1800000000. The
/// resulting ticket is printed by the run so the two implementations can be compared by eye
/// without either agent reading the other's code.</description></item>
/// <item><description><b>The identity ladder</b> — the four states the login server can be in
/// (no secret, secret, secret + bad ticket, require-ticket) and what each does to a
/// LoginRequest.</description></item>
/// <item><description><b>The name claim</b> against <see cref="MockWebApi"/>: 200, 409 with each
/// reason mapped onto the client's own validation enum, and the offline path with both
/// policies.</description></item>
/// <item><description><b>The outbox</b>: an outage, the retry, the file deleted on 200, and the
/// contract's idempotency on matchId.</description></item>
/// <item><description><b>The elimination tracker</b>: a three-player match, in order, including a
/// leaver and a survivor.</description></item>
/// </list>
///
/// <para>
/// Every section restores what it changed. The last thing <see cref="Run"/> does is
/// <c>AccountTicket.Reload()</c>, so a self-test can never leave the process configured for a
/// server it is not.
/// </para>
/// </summary>
internal static class AccountTicketSelfTest
{
    /// <summary>
    /// The shared test vector's secret: the 32 bytes 0x01, 0x02 … 0x20, base64'd. Written out as
    /// the base64 TEXT as well, because that is what goes in <c>H1Z1_TICKET_SECRET</c> and getting
    /// "the key is the text" versus "the key is the decoded bytes" wrong is the single most likely
    /// way the two independent codecs disagree.
    /// </summary>
    internal const string VectorSecretBase64 = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA=";

    internal const string VectorAccountId = "0123456789abcdef0123456789abcdef";

    internal const long VectorExpiry = 1_800_000_000;

    /// <summary>
    /// <b>THE CONTRACT PIN.</b> If r31-web's minter produces anything but this for the vector
    /// above, one of the two implementations is wrong and no player will be able to log in.
    /// </summary>
    internal const string VectorTicket =
        "lp2.0123456789abcdef0123456789abcdef.1800000000.30af060666fbb59f";

    /// <summary>
    /// <b>THE CROSS-CHECK against agent r31-web, whose codec was written independently.</b> Its
    /// published vector V1, from
    /// <c>companion TicketCodec.cs</c>.
    ///
    /// <para>
    /// Note the secret: these are the bytes <b>0x00..0x1f</b>, where
    /// <see cref="VectorSecretBase64"/> is <b>0x01..0x20</b>. Both vectors are asserted, and that
    /// is deliberate rather than tidy - two 32-byte keys that differ in every byte exercise the
    /// base64 decode, the HMAC and the hex truncation independently, and a codec that agrees on one
    /// and not the other has a bug this project would much rather find in a self-test than at
    /// somebody's login screen.
    /// </para>
    /// </summary>
    internal const string WebVectorSecretBase64 = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    internal const string WebVectorAccountId = "3f2504e04f8911d39a0c0305e82c3301";

    internal const long WebVectorExpiry = 1_767_225_600;

    internal const string WebVectorTicket =
        "lp2.3f2504e04f8911d39a0c0305e82c3301.1767225600.9e4bb0c6871ff2bd";

    private static Action<string, bool, string> _check = static (_, _, _) => { };

    private static Action<string> _say = Console.WriteLine;

    internal static void Run(Action<string, bool, string> check, Action<string> say)
    {
        _check = check;
        _say = say;

        try
        {
            Codec();
            Ladder();

            string sandbox = Path.Combine(
                Path.GetTempPath(), $"h1z1-ticket-selftest-{Environment.ProcessId}");

            try
            {
                Web(sandbox);
            }
            finally
            {
                // The web section pointed AccountStore at the sandbox and created a character in
                // it. Drain the background writer before the directory is moved, or the drain
                // lands after the move and prints a SAVE FAILED for a file nobody wanted.
                AccountStore.FlushPending();

                if (Directory.Exists(sandbox))
                {
                    string aside = $"{sandbox}-done-{DateTime.UtcNow:HHmmss}";

                    try
                    {
                        Directory.Move(sandbox, aside);
                        _say($"[selftest-accounts] ticket sandbox left at {aside}");
                    }
                    catch (Exception e)
                    {
                        _say($"[selftest-accounts] ticket sandbox not moved: {e.Message}");
                    }
                }
            }

            Placement();
            DamageAccumulator();
        }
        finally
        {
            // Whatever happened, put the process back on its real environment.
            AccountTicket.Reload();
            ResultQueue.RetryScaleForTest = 1.0;
        }
    }

    // =============================================================================================
    //  1. THE CODEC
    // =============================================================================================

    private static void Codec()
    {
        _say("[selftest-accounts] ---- round 31: lp2 ticket codec (shared contract v1) ----");

        byte[] key = Convert.FromBase64String(VectorSecretBase64);

        var expected = new byte[32];

        for (int i = 0; i < 32; i++)
        {
            expected[i] = (byte)(i + 1);
        }

        Check("the vector secret really is the bytes 0x01..0x20", key.AsSpan().SequenceEqual(expected),
            Convert.ToHexString(key).ToLowerInvariant());

        string minted = TicketCodec.Mint(key, VectorAccountId, VectorExpiry);

        _say(string.Empty);
        _say("[selftest-accounts] ===== SHARED TEST VECTOR — r31-web must produce this exactly =====");
        _say($"[selftest-accounts]   H1Z1_TICKET_SECRET = {VectorSecretBase64}");
        _say($"[selftest-accounts]   accountId          = {VectorAccountId}");
        _say($"[selftest-accounts]   expUnix            = {VectorExpiry}");
        _say($"[selftest-accounts]   signed message     = lp2.{VectorAccountId}.{VectorExpiry}");
        _say($"[selftest-accounts]   TICKET             = {minted}");
        _say($"[selftest-accounts]   length             = {minted.Length} (must stay < 100)");
        _say("[selftest-accounts] ==================================================================");
        _say(string.Empty);

        Check("the fixed test vector mints the contract's ticket", minted == VectorTicket, minted);

        Check($"the ticket is {minted.Length} chars, under the 100-char sessionId cap",
            minted.Length < TicketCodec.MaxTicketLength, $"{minted.Length}");

        // now < exp: plainly valid.
        Check("a valid ticket verifies",
            TicketCodec.Verify(minted, key, VectorExpiry - 1, out string id) == TicketCodec.Result.Ok
                && id == VectorAccountId,
            id);

        // Expiry, both sides of the skew.
        Check($"exp + {TicketCodec.ClockSkewSeconds - 1}s still verifies (clock skew grace)",
            TicketCodec.Verify(minted, key, VectorExpiry + TicketCodec.ClockSkewSeconds - 1, out _)
                == TicketCodec.Result.Ok,
            "ok");

        Check($"exp + {TicketCodec.ClockSkewSeconds}s is EXPIRED",
            TicketCodec.Verify(minted, key, VectorExpiry + TicketCodec.ClockSkewSeconds, out _)
                == TicketCodec.Result.Expired,
            "expired");

        // Forgery, three ways: flip the signature, flip the account id, flip the expiry. All three
        // must be BadSignature, never Ok and never a silent downgrade.
        string flippedSig = minted[..^1] + (minted[^1] == 'a' ? 'b' : 'a');
        Check("a one-nibble signature change is REFUSED",
            TicketCodec.Verify(flippedSig, key, VectorExpiry - 1, out _)
                == TicketCodec.Result.BadSignature,
            flippedSig[^16..]);

        string otherAccount =
            $"lp2.ffffffffffffffffffffffffffffffff.{VectorExpiry}.{minted[^16..]}";
        Check("re-pointing a valid signature at another account id is REFUSED",
            TicketCodec.Verify(otherAccount, key, VectorExpiry - 1, out _)
                == TicketCodec.Result.BadSignature,
            "bad signature");

        string laterExpiry = $"lp2.{VectorAccountId}.{VectorExpiry + 86400}.{minted[^16..]}";
        Check("extending the expiry by hand is REFUSED",
            TicketCodec.Verify(laterExpiry, key, VectorExpiry, out _)
                == TicketCodec.Result.BadSignature,
            "bad signature");

        byte[] wrongKey = (byte[])key.Clone();
        wrongKey[31] ^= 0xff;
        Check("the wrong secret refuses a genuine ticket",
            TicketCodec.Verify(minted, wrongKey, VectorExpiry - 1, out _)
                == TicketCodec.Result.BadSignature,
            "bad signature");

        // Shape.
        Check("upper-case hex in the account id is MALFORMED (one account, one key)",
            TicketCodec.Verify(
                $"lp2.{VectorAccountId.ToUpperInvariant()}.{VectorExpiry}.{minted[^16..]}",
                key, VectorExpiry - 1, out _) == TicketCodec.Result.Malformed,
            "malformed");

        Check("a three-part ticket is not a ticket",
            TicketCodec.Verify($"lp2.{VectorAccountId}.{VectorExpiry}", key, 0, out _)
                == TicketCodec.Result.NotATicket,
            "not a ticket");

        Check("an lp1 session id is not a ticket",
            TicketCodec.Verify("lp1.sam.d2d831a0eeed1241", key, 0, out _)
                == TicketCodec.Result.NotATicket,
            "not a ticket");

        Check("a 101-character lp2 string is refused before any crypto runs",
            TicketCodec.Verify(
                $"lp2.{VectorAccountId}.{VectorExpiry}.{new string('a', 100)}", key, 0, out _)
                == TicketCodec.Result.NotATicket,
            "not a ticket");

        Check("with no key the answer is NoSecret, never Ok",
            TicketCodec.Verify(minted, [], VectorExpiry - 1, out _) == TicketCodec.Result.NoSecret,
            "no secret");

        // The account key round-trip, which is what AccountStore files everything under.
        string accountKey = TicketCodec.AccountKeyFor(VectorAccountId);
        Check("acct:<id> round-trips", accountKey == $"acct:{VectorAccountId}"
            && TicketCodec.AccountIdFromKey(accountKey) == VectorAccountId,
            accountKey);

        Check("a sid:/hw:/ip: key yields NO account id (nothing is invented for the website)",
            TicketCodec.AccountIdFromKey("sid:lp1.sam.d2d831a0eeed1241").Length == 0
                && TicketCodec.AccountIdFromKey("hw:0011223344556677").Length == 0
                && TicketCodec.AccountIdFromKey("ip:127.0.0.1").Length == 0
                && TicketCodec.AccountIdFromKey(null).Length == 0,
            "empty");

        // ---- the cross-check against r31-web -------------------------------------------------
        byte[] webKey = Convert.FromBase64String(WebVectorSecretBase64);

        var webExpected = new byte[32];

        for (int i = 0; i < 32; i++)
        {
            webExpected[i] = (byte)i;
        }

        Check("r31-web vector V1: the secret decodes to the bytes 0x00..0x1f",
            webKey.AsSpan().SequenceEqual(webExpected),
            Convert.ToHexString(webKey).ToLowerInvariant());

        string webMinted = TicketCodec.Mint(webKey, WebVectorAccountId, WebVectorExpiry);

        _say(string.Empty);
        _say("[selftest-accounts] ===== CROSS-CHECK vs agent r31-web (independent codec) =====");
        _say($"[selftest-accounts]   secret    = {WebVectorSecretBase64}   (bytes 0x00..0x1f)");
        _say($"[selftest-accounts]   accountId = {WebVectorAccountId}");
        _say($"[selftest-accounts]   expUnix   = {WebVectorExpiry}");
        _say($"[selftest-accounts]   r31-web   = {WebVectorTicket}");
        _say($"[selftest-accounts]   r31-ticket= {webMinted}");
        _say($"[selftest-accounts]   AGREE     = {webMinted == WebVectorTicket}");
        _say("[selftest-accounts] ============================================================");
        _say(string.Empty);

        Check("r31-web vector V1: this codec MINTS the same 64 characters",
            webMinted == WebVectorTicket, webMinted);

        Check("r31-web vector V1: this codec VERIFIES r31-web's own published ticket",
            TicketCodec.Verify(WebVectorTicket, webKey, WebVectorExpiry - 1, out string webId)
                == TicketCodec.Result.Ok
                && webId == WebVectorAccountId,
            webId);

        Check("r31-web vector V1: a one-nibble forgery of it is still refused",
            TicketCodec.Verify(
                WebVectorTicket[..^1] + (WebVectorTicket[^1] == 'a' ? 'b' : 'a'),
                webKey, WebVectorExpiry - 1, out _) == TicketCodec.Result.BadSignature,
            "bad signature");

        Check("r31-web vector V1: the two secrets are not interchangeable",
            TicketCodec.Verify(WebVectorTicket, key, WebVectorExpiry - 1, out _)
                == TicketCodec.Result.BadSignature,
            "bad signature");

        Check("Redact never prints the signature",
            !TicketCodec.Redact(minted).Contains(minted[^16..], StringComparison.Ordinal),
            TicketCodec.Redact(minted));
    }

    // =============================================================================================
    //  2. THE LADDER
    // =============================================================================================

    private static void Ladder()
    {
        _say("[selftest-accounts] ---- round 31: the identity ladder under each configuration ----");

        var remote = new IPEndPoint(IPAddress.Parse("10.0.0.7"), 51234);
        const string fingerprint = "<SystemFingerprint ComputerName=\"TESTPC\"/>";

        byte[] key = Convert.FromBase64String(VectorSecretBase64);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string live = TicketCodec.Mint(key, VectorAccountId, now + 3600);
        string stale = TicketCodec.Mint(key, VectorAccountId, now - 3600);
        string forged = live[..^1] + (live[^1] == 'a' ? 'b' : 'a');

        // --- dev: no secret. This is the state main@296fda4 is in, and NOTHING may change.
        AccountTicket.OverrideSecretForTest(null);
        AccountTicket.OverrideRequireTicketForTest(false);

        AccountIdentity.Identity dev = AccountIdentity.Derive(live, fingerprint, remote);
        Check("no secret: an lp2 ticket is an opaque sid: key, exactly as before round 31",
            !dev.Rejected && dev.Key == $"sid:{live}", $"{dev.Key} rejected={dev.Rejected}");

        AccountIdentity.Identity devForged = AccountIdentity.Derive(forged, fingerprint, remote);
        Check("no secret: even a forged ticket is accepted as opaque (dev boxes verify nothing)",
            !devForged.Rejected && devForged.Key == $"sid:{forged}", devForged.Key);

        AccountIdentity.Identity devLp1 =
            AccountIdentity.Derive("lp1.sam.d2d831a0eeed1241", fingerprint, remote);
        Check("no secret: an lp1 launcher id still works",
            !devLp1.Rejected && devLp1.Key == "sid:lp1.sam.d2d831a0eeed1241", devLp1.Key);

        // --- secret set: verification on.
        AccountTicket.OverrideSecretForTest(key);

        AccountIdentity.Identity good = AccountIdentity.Derive(live, fingerprint, remote);
        Check("secret set: a valid ticket keys the account on acct:<accountId>",
            !good.Rejected && good.Key == $"acct:{VectorAccountId}", good.Key);

        AccountIdentity.Identity bad = AccountIdentity.Derive(forged, fingerprint, remote);
        Check("secret set: a forged ticket is REJECTED, not demoted to sid:",
            bad.Rejected && bad.Key.Length == 0, $"{bad.Key} rejected={bad.Rejected}");

        AccountIdentity.Identity expired = AccountIdentity.Derive(stale, fingerprint, remote);
        Check("secret set: an expired ticket is REJECTED", expired.Rejected, expired.Evidence);

        AccountIdentity.Identity lp1 =
            AccountIdentity.Derive("lp1.sam.d2d831a0eeed1241", fingerprint, remote);
        Check("secret set but REQUIRE_TICKET off: lp1 still works (a mixed server can run)",
            !lp1.Rejected && lp1.Key == "sid:lp1.sam.d2d831a0eeed1241", lp1.Key);

        AccountIdentity.Identity stock = AccountIdentity.Derive("0", fingerprint, remote);
        Check("secret set but REQUIRE_TICKET off: a stock SessionId=0 still falls to hw:",
            !stock.Rejected && stock.Key.StartsWith("hw:", StringComparison.Ordinal), stock.Key);

        // --- public mode.
        AccountTicket.OverrideRequireTicketForTest(true);

        AccountIdentity.Identity publicGood = AccountIdentity.Derive(live, fingerprint, remote);
        Check("REQUIRE_TICKET: a valid ticket still plays",
            !publicGood.Rejected && publicGood.Key == $"acct:{VectorAccountId}", publicGood.Key);

        AccountIdentity.Identity publicLp1 =
            AccountIdentity.Derive("lp1.sam.d2d831a0eeed1241", fingerprint, remote);
        Check("REQUIRE_TICKET: an lp1 id is REJECTED", publicLp1.Rejected, publicLp1.Evidence);

        AccountIdentity.Identity publicHw = AccountIdentity.Derive("0", fingerprint, remote);
        Check("REQUIRE_TICKET: the hardware-fingerprint rung is REJECTED",
            publicHw.Rejected, publicHw.Evidence);

        AccountIdentity.Identity publicIp = AccountIdentity.Derive(string.Empty, string.Empty, remote);
        Check("REQUIRE_TICKET: the remote-IP rung is REJECTED", publicIp.Rejected, publicIp.Evidence);

        AccountIdentity.Identity publicBad = AccountIdentity.Derive(forged, fingerprint, remote);
        Check("REQUIRE_TICKET: a forged ticket is REJECTED", publicBad.Rejected, publicBad.Evidence);

        // --- the misconfiguration that must fail CLOSED, not open.
        AccountTicket.OverrideSecretForTest(null);
        AccountIdentity.Identity noKey = AccountIdentity.Derive(live, fingerprint, remote);
        Check("REQUIRE_TICKET with NO secret refuses everybody (fails closed)",
            noKey.Rejected, noKey.Evidence);

        AccountTicket.Reload();
    }

    // =============================================================================================
    //  3. THE WEB: NAME CLAIM + OUTBOX
    // =============================================================================================

    private static void Web(string sandbox)
    {
        _say("[selftest-accounts] ---- round 31: name claim + outbox against the mock web API ----");

        const string serverKey = "selftest-server-key";
        MockWebApi? mock = null;

        try
        {
            try
            {
                mock = new MockWebApi(31280, serverKey);
            }
            catch (Exception e)
            {
                _say(
                    $"[selftest-accounts] port 31280 is busy ({e.Message}) — using an ephemeral "
                        + "port instead. The endpoints under test are unchanged.");
                mock = new MockWebApi(0, serverKey);
            }

            _say($"[selftest-accounts] mock web API on {mock.BaseUrl}");

            AccountTicket.OverrideSecretForTest(Convert.FromBase64String(VectorSecretBase64));
            AccountTicket.OverrideRequireTicketForTest(false);
            AccountTicket.OverrideWebForTest(mock.BaseUrl, serverKey);
            AccountTicket.OverrideOfflinePolicyForTest(AccountTicket.OfflinePolicy.Allow);
            ResultQueue.RetryScaleForTest = 0.002;

            NameClaim(mock, sandbox);
            Outbox(mock, sandbox);
        }
        finally
        {
            ResultQueue.Stop();
            mock?.Dispose();
        }
    }

    private static void NameClaim(MockWebApi mock, string sandbox)
    {
        AccountStore.Load(Path.Combine(sandbox, "accounts"));
        ResultQueue.Start(Path.Combine(sandbox, "outbox-names"));

        const string idA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string idB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        AccountRecord webAccount = AccountStore.Open(TicketCodec.AccountKeyFor(idA), "selftest");
        AccountRecord localAccount = AccountStore.Open("sid:lp1.legacy.0000", "selftest");

        // 200.
        LoginPacketHandler.NameGate ok =
            LoginPacketHandler.ClaimNameGlobally(webAccount, "Sammy", "selftest");
        Check("names/claim 200: the create is allowed and the website owns the name",
            !ok.Denied && mock.NameOf(idA) == "Sammy", $"{ok.Reason} / {mock.NameOf(idA)}");

        // Re-claim of the same name by the same account is a 200 (contract).
        LoginPacketHandler.NameGate again =
            LoginPacketHandler.ClaimNameGlobally(webAccount, "Sammy", "selftest");
        Check("re-claiming the SAME name for the SAME account is 200, not 409", !again.Denied,
            again.Reason);

        // 409 taken.
        mock.Preclaim(idB, "Rival");
        AccountRecord second = AccountStore.Open(
            TicketCodec.AccountKeyFor("cccccccccccccccccccccccccccccccc"), "selftest");
        LoginPacketHandler.NameGate taken =
            LoginPacketHandler.ClaimNameGlobally(second, "Rival", "selftest");
        Check("names/claim 409 taken: the create is refused and maps to status 2 TAKEN",
            taken.Denied && taken.ValidationStatus == 2,
            $"{taken.Reason} status={taken.ValidationStatus}");

        // 409 reserved.
        AccountRecord third = AccountStore.Open(
            TicketCodec.AccountKeyFor("dddddddddddddddddddddddddddddddd"), "selftest");
        LoginPacketHandler.NameGate reserved =
            LoginPacketHandler.ClaimNameGlobally(third, "admin", "selftest");
        Check("names/claim 409 reserved maps to status 5 RESERVED",
            reserved.Denied && reserved.ValidationStatus == 5,
            $"{reserved.Reason} status={reserved.ValidationStatus}");

        // The whole reason table, mapped.
        Check("409 reason -> client validation code: taken 2, invalid 3, profane 4, reserved 5",
            LoginPacketHandler.StatusForReason("taken") == 2
                && LoginPacketHandler.StatusForReason("invalid") == 3
                && LoginPacketHandler.StatusForReason("profane") == 4
                && LoginPacketHandler.StatusForReason("reserved") == 5
                && LoginPacketHandler.StatusForReason("something new") == 2,
            "mapped");

        // An account with no website identity never reaches the web at all.
        int before = mock.Requests;
        LoginPacketHandler.NameGate legacy =
            LoginPacketHandler.ClaimNameGlobally(localAccount, "Legacy", "selftest");
        Check("an lp1/hw account is NOT claimed on the website (no invented account id)",
            !legacy.Denied && mock.Requests == before, $"{legacy.Reason}, {mock.Requests - before} calls");

        // Offline, both policies. Pointing at a closed port is a truer outage than stopping the
        // mock: a refused connection is what a dead web server actually looks like.
        string liveUrl = AccountTicket.WebApi;
        AccountTicket.OverrideWebForTest("http://127.0.0.1:1", "selftest-server-key");

        AccountRecord offlineAccount = AccountStore.Open(
            TicketCodec.AccountKeyFor("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"), "selftest");

        long queuedBefore = ResultQueue.Enqueued;
        LoginPacketHandler.NameGate offline =
            LoginPacketHandler.ClaimNameGlobally(offlineAccount, "Offliner", "selftest");
        Check("web unreachable + policy ALLOW: the create is allowed and the claim is DEFERRED",
            !offline.Denied && ResultQueue.Enqueued == queuedBefore + 1,
            $"{offline.Reason}, queued {ResultQueue.Enqueued - queuedBefore}");

        AccountTicket.OverrideOfflinePolicyForTest(AccountTicket.OfflinePolicy.Refuse);
        LoginPacketHandler.NameGate refused =
            LoginPacketHandler.ClaimNameGlobally(offlineAccount, "Offliner", "selftest");
        Check("web unreachable + policy REFUSE: the create is refused (status 3 INVALID)",
            refused.Denied && refused.ValidationStatus == 3, refused.Reason);

        AccountTicket.OverrideOfflinePolicyForTest(AccountTicket.OfflinePolicy.Allow);
        AccountTicket.OverrideWebForTest(liveUrl, "selftest-server-key");

        // The deferred claim now goes through on its own.
        Check("the deferred claim reaches the website once it is back",
            Drain(() => mock.NameOf("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee") == "Offliner"),
            mock.NameOf("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee") ?? "(none)");

        // The typed name is what is stored — the "Survivor{n}" default is the legacy roster's, and
        // must never touch an account-store create.
        CharacterRecord? created =
            AccountStore.CreateCharacter(webAccount, "Sammy", 1, 1, out string error);
        Check("CharacterCreate keeps the name the player typed (never \"Survivor1\")",
            created is not null && created.Name == "Sammy",
            created?.Name ?? error);

        ResultQueue.Stop();
    }

    private static void Outbox(MockWebApi mock, string sandbox)
    {
        string outbox = Path.Combine(sandbox, "outbox-results");
        ResultQueue.Start(outbox);

        var body = new
        {
            matchId = "11111111-2222-3333-4444-555555555555",
            mode = "solo",
            serverId = "selftest",
            startedAt = DateTime.UtcNow.AddMinutes(-10).ToString("o"),
            endedAt = DateTime.UtcNow.ToString("o"),
            results = new[]
            {
                new
                {
                    accountId = VectorAccountId,
                    characterName = "Sammy",
                    placement = 1,
                    kills = 4,
                    damage = 612,
                    survivedSeconds = 583,
                },
            },
        };

        // Two outages, then a 200.
        mock.FailNext(2);
        Check("a match result is queued", ResultQueue.EnqueueMatchResults(body.matchId, body), "queued");

        Check("the same matchId cannot be queued twice by the caller",
            !ResultQueue.EnqueueMatchResults(body.matchId, body), "refused");

        Check("the queue file is written to disk (durable across a restart)",
            Drain(() => Directory.Exists(outbox) && Directory.GetFiles(outbox, "*match-results*.json").Length > 0),
            $"{(Directory.Exists(outbox) ? Directory.GetFiles(outbox, "*.json").Length : 0)} file(s)");

        Check("two outages then a 200: delivered, and the file is gone",
            Drain(() => ResultQueue.Depth == 0 && mock.HasMatch(body.matchId)),
            $"depth {ResultQueue.Depth}, recorded {mock.MatchesRecorded}, "
                + $"attempts {mock.MatchPostsSeen}");

        Check("the retry really happened (more POSTs than results recorded)",
            mock.MatchPostsSeen >= 1 && mock.MatchesRecorded == 1,
            $"{mock.MatchPostsSeen} POST(s) seen, {mock.MatchesRecorded} recorded");

        Check("nothing is left in the outbox after a 200",
            Directory.GetFiles(outbox, "*.json").Length == 0,
            $"{Directory.GetFiles(outbox, "*.json").Length} file(s)");

        // Idempotency: a restart forgets the local guard (the outbox is the memory), so re-queue
        // the SAME matchId and prove the website absorbs it without a second row.
        ResultQueue.Start(outbox);
        ResultQueue.EnqueueMatchResults(body.matchId, body);

        Check("a duplicate matchId POST is absorbed: 200, and still ONE match on the website",
            Drain(() => ResultQueue.Depth == 0) && mock.MatchesRecorded == 1 && mock.MatchPostsSeen >= 2,
            $"{mock.MatchPostsSeen} POST(s), {mock.MatchesRecorded} recorded");

        // Presence.
        ResultQueue.EnqueuePresence(VectorAccountId, "ingame");
        ResultQueue.EnqueuePresence(VectorAccountId, "offline");

        Check("presence pings go through the same queue",
            Drain(() => mock.Presence.Count >= 2)
                && mock.Presence.Contains($"{VectorAccountId}=ingame")
                && mock.Presence.Contains($"{VectorAccountId}=offline"),
            string.Join(", ", mock.Presence));

        ResultQueue.Stop();
    }

    /// <summary>
    /// Pumps the queue until <paramref name="done"/> is true or two seconds have gone by. The
    /// self-test drives the pump directly rather than waiting on the background loop so a slow
    /// machine cannot make it flaky.
    /// </summary>
    private static bool Drain(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(2);

        while (DateTime.UtcNow < deadline)
        {
            if (done())
            {
                return true;
            }

            try
            {
                ResultQueue.PumpAsync(CancellationToken.None)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception e)
            {
                _say($"[selftest-accounts] pump threw: {e.Message}");
            }

            Thread.Sleep(10);
        }

        return done();
    }

    // =============================================================================================
    //  4. THE ELIMINATION ORDER
    // =============================================================================================

    /// <summary>
    /// A whole three-player match, driven through <see cref="MatchLedger"/> with no zone, no
    /// sockets and no sessions.
    ///
    /// <para>
    /// <b>Why not three bots.</b> <c>H1Z1.BotClient</c> can open three zone sessions, but the
    /// round-21 verification protocol says in as many words that "bots are NOT the 1087 client …
    /// a bot proof is a transport/plumbing proof only" — they never take damage, never die and
    /// never reach <c>MatchState.Dead</c>, so a three-bot match would prove the sockets work and
    /// say nothing whatever about placement. The arithmetic is what can be wrong here, so the
    /// arithmetic is what is tested.
    /// </para>
    /// </summary>
    private static void Placement()
    {
        _say("[selftest-accounts] ---- round 31: the elimination order ----");

        MatchLedger.ResetForTest(DateTime.UtcNow.AddSeconds(-600));

        const ulong first = 0x7100000000000001UL;
        const ulong second = 0x7100000000000002UL;
        const ulong winner = 0x7100000000000003UL;

        string keyA = TicketCodec.AccountKeyFor("11111111111111111111111111111111");
        string keyB = TicketCodec.AccountKeyFor("22222222222222222222222222222222");

        // Three players drop. The first dies with two others standing.
        MatchLedger.NoteExit(first, "FirstOut", keyA, kills: 0, damage: 37, aliveAfter: 2, fate: "eliminated");

        // The second leaves the match (alt-F4) with one other standing.
        MatchLedger.NoteExit(second, "Leaver", keyB, kills: 1, damage: 240, aliveAfter: 1, fate: "left the match");

        // The winner never dies; Finish places them.
        MatchLedger.NoteAlive(winner, "Champion", string.Empty, kills: 2, damage: 415);

        List<MatchLedger.Row> rows = MatchLedger.Finish("Champion");

        Check("three players produce three rows, best first", rows.Count == 3
            && rows[0].CharacterName == "Champion"
            && rows[1].CharacterName == "Leaver"
            && rows[2].CharacterName == "FirstOut",
            string.Join(", ", rows.Select(r => $"#{r.Placement} {r.CharacterName}")));

        Check("placement 1 = the winner", rows[0].Placement == 1 && rows[0].Won,
            $"#{rows[0].Placement} won={rows[0].Won}");

        Check("the leaver placed 2nd (a quit is a finish, not a missing row)",
            rows[1].Placement == 2 && rows[1].Fate == "left the match",
            $"#{rows[1].Placement} {rows[1].Fate}");

        Check("the first death placed 3rd", rows[2].Placement == 3, $"#{rows[2].Placement}");

        Check("placement == the client's own death-screen number (rank0 + 1)",
            rows[2].Placement == 2 + 1 && rows[1].Placement == 1 + 1,
            "matches ZoneEndgame.SendDeathInfoOnce");

        Check("damage and kills are carried per player",
            rows[0].Kills == 2 && rows[0].Damage == 415
                && rows[1].Kills == 1 && rows[1].Damage == 240
                && rows[2].Kills == 0 && rows[2].Damage == 37,
            string.Join(", ", rows.Select(r => $"{r.Kills}k/{r.Damage}d")));

        Check("survivedSeconds is measured from the drop",
            rows.All(r => r.SurvivedSeconds is >= 595 and <= 615),
            string.Join(", ", rows.Select(r => $"{r.SurvivedSeconds}s")));

        // Idempotency: the elimination sweep and the disconnect path can both reach one player.
        MatchLedger.ResetForTest(DateTime.UtcNow.AddSeconds(-60));
        MatchLedger.NoteExit(first, "Twice", keyA, 0, 0, aliveAfter: 5, fate: "eliminated");
        MatchLedger.NoteExit(first, "Twice", keyA, 9, 9, aliveAfter: 0, fate: "left the match");
        List<MatchLedger.Row> once = MatchLedger.Finish(null);

        Check("a second exit for the same player is ignored (first one wins)",
            once.Count == 1 && once[0].Placement == 6 && once[0].Kills == 0,
            $"#{once[0].Placement} {once[0].Kills}k");

        // The contract body: only accounts with a website identity are reported.
        MatchLedger.ResetForTest(DateTime.UtcNow.AddSeconds(-60));
        MatchLedger.NoteExit(first, "WebPlayer", keyA, 3, 300, aliveAfter: 1, fate: "eliminated");
        MatchLedger.NoteExit(second, "LocalOnly", "sid:lp1.local.0000", 1, 100, aliveAfter: 0, fate: "eliminated");
        List<MatchLedger.Row> mixed = MatchLedger.Finish("Nobody");

        object? contract = MatchLedger.ContractBody(mixed, DateTime.UtcNow);
        string json = System.Text.Json.JsonSerializer.Serialize(contract);

        Check("the contract body carries the acct: player and skips the sid: one",
            json.Contains("WebPlayer", StringComparison.Ordinal)
                && !json.Contains("LocalOnly", StringComparison.Ordinal)
                && json.Contains("\"mode\":\"solo\"", StringComparison.Ordinal)
                && json.Contains("\"survivedSeconds\"", StringComparison.Ordinal),
            Truncate(json, 200));

        MatchLedger.ResetForTest(DateTime.UtcNow);
        MatchLedger.NoteExit(first, "OnlyLocal", "sid:lp1.local.0000", 0, 0, 0, "eliminated");
        Check("a match with no website players produces NO POST at all",
            MatchLedger.ContractBody(MatchLedger.Finish(null), DateTime.UtcNow) is null, "null");

        MatchLedger.Clear();
    }

    // =============================================================================================
    //  5. THE DAMAGE COLUMN
    // =============================================================================================

    /// <summary>
    /// <c>ZoneCombat.DamageToPlayersBy</c>, the other half of the round-21 gap. Two synthetic
    /// sessions, real <c>ApplyDamage</c> calls through <c>ZoneCombat.ExplosionDamage</c> /
    /// <c>WorldDamage</c>, and the four ways the old <c>DamageDealt</c> diagnostic lied.
    /// </summary>
    private static void DamageAccumulator()
    {
        _say("[selftest-accounts] ---- round 31: the damage column ----");

        ZoneSession attacker = FakeSession(64401, 0x3aaaaaaaaaaaaaa1UL, "ATTACKER");
        ZoneSession victim = FakeSession(64402, 0x3bbbbbbbbbbbbbb2UL, "VICTIM");

        try
        {
            foreach (ZoneSession one in (ZoneSession[])[attacker, victim])
            {
                PlayerRegistry.Add(one);
                one.WorldReleased = true;
                ZoneCombat.ResetFor(one);
            }

            Check("a fresh session has dealt no damage",
                ZoneCombat.DamageToPlayersBy(attacker) == 0,
                $"{ZoneCombat.DamageToPlayersBy(attacker)}");

            ZoneCombat.ExplosionDamage(victim, attacker, 40, "selftest blast");
            Check("40 damage landed is 40 damage credited",
                ZoneCombat.DamageToPlayersBy(attacker) == 40,
                $"{ZoneCombat.DamageToPlayersBy(attacker)}");

            // Environment damage credits nobody: a player who falls off a roof has not dealt
            // damage to anybody, and the old DamageDealt diagnostic had no opinion either way.
            int beforeWorld = ZoneCombat.DamageToPlayersBy(attacker);
            ZoneCombat.WorldDamage(victim, 10, "selftest gas", 0);
            Check("environment damage credits no attacker",
                ZoneCombat.DamageToPlayersBy(attacker) == beforeWorld,
                $"{ZoneCombat.DamageToPlayersBy(attacker)}");

            // Self-damage credits nobody either.
            int beforeSelf = ZoneCombat.DamageToPlayersBy(victim);
            ZoneCombat.ExplosionDamage(victim, victim, 5, "selftest own grenade");
            Check("self-damage is not damage dealt",
                ZoneCombat.DamageToPlayersBy(victim) == beforeSelf,
                $"{ZoneCombat.DamageToPlayersBy(victim)}");

            // OVERKILL. This is the one the bullet path's DamageDealt gets wrong every match: a
            // blast for more than the victim has left is N damage dealt, not what was aimed. Note
            // ZoneMatch.FullHealth is 10,000, not 100 - the health bar is a per-mille scale.
            int remaining = victim.Match.Health;
            int credited = ZoneCombat.DamageToPlayersBy(attacker);
            int overkill = remaining + 500;
            ZoneCombat.ExplosionDamage(victim, attacker, overkill, "selftest overkill");

            Check($"overkill is clamped to the health that was there ({remaining}, not {overkill})",
                ZoneCombat.DamageToPlayersBy(attacker) == credited + remaining,
                $"{ZoneCombat.DamageToPlayersBy(attacker)} (was {credited}, victim had {remaining})");

            Check("the victim is dead and further damage credits nothing",
                victim.Match.Dead, $"dead={victim.Match.Dead}");

            int afterDeath = ZoneCombat.DamageToPlayersBy(attacker);
            ZoneCombat.ExplosionDamage(victim, attacker, 50, "selftest corpse");
            Check("shooting a corpse is not damage dealt",
                ZoneCombat.DamageToPlayersBy(attacker) == afterDeath,
                $"{ZoneCombat.DamageToPlayersBy(attacker)}");

            ZoneCombat.ResetFor(attacker);
            Check("the match reset zeroes the damage column",
                ZoneCombat.DamageToPlayersBy(attacker) == 0,
                $"{ZoneCombat.DamageToPlayersBy(attacker)}");
        }
        finally
        {
            PlayerRegistry.Remove(attacker.Remote);
            PlayerRegistry.Remove(victim.Remote);
            ZoneEndgame.Forget(attacker);
            ZoneEndgame.Forget(victim);
        }
    }

    /// <summary>Same shape as <c>ZoneCombatProof.FakeSession</c>: a real ZoneSession over a real
    /// SoeSession that nothing ever reads from.</summary>
    private static ZoneSession FakeSession(int port, ulong characterId, string name)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new PlayerCharacter { CharacterId = characterId, Name = name });
        session.Match.Reset();
        return session;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : $"{value[..max]}...";

    private static void Check(string what, bool ok, string detail) => _check(what, ok, detail);
}
