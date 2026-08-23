using System.Net;
using System.Text;
using LoginServer.Account;

namespace LoginServer.Login;

internal sealed class LoginPacketHandler(byte[] loginReplyBlob)
{
    /// <summary>
    /// 48 was too short to ever see a LoginRequest: the packet is 967-984 bytes, of which ~941 are
    /// the systemFingerPrint XML, so every historic log line reads "... (+919 more)" and the two
    /// fields that identify the player were never once written down. 160 shows the opcode, the
    /// whole sessionId and the head of the fingerprint.
    /// </summary>
    private const int HexPreviewBytes = 160;

    private const string LoopbackZoneAddress = "127.0.0.1:60000";

    private static readonly string ZoneAddress = ResolveZoneAddress();

    public static string AdvertisedZoneAddress => ZoneAddress;

    private static string ResolveZoneAddress()
    {
        if (Environment.GetEnvironmentVariable("H1Z1_ZONE_ADDRESS") is not { Length: > 0 } configured)
        {
            return LoopbackZoneAddress;
        }

        string trimmed = configured.Trim();
        int colon = trimmed.LastIndexOf(':');
        bool looksRight = colon > 0
            && colon < trimmed.Length - 1
            && ushort.TryParse(trimmed[(colon + 1)..], out ushort port)
            && port > 0;

        if (!looksRight)
        {
            Console.WriteLine(
                $"[login] ⚠ H1Z1_ZONE_ADDRESS=\"{trimmed}\" does not look like host:port. Using it "
                    + "anyway — a client handed a bad address hangs on the character screen with "
                    + "nothing in this log.");
        }

        return trimmed;
    }

    /// <summary>
    /// The zone ticket. DELIBERATELY UNCHANGED this wave. It would be the natural place to smuggle
    /// the account key across to the zone, but it does not need to be: the zone is told the u64
    /// characterId in its gateway LoginRequest, and <see cref="AccountStore"/> indexes characters by
    /// that id, so the zone can find the account without a single byte moving. Keeping this const
    /// keeps CharacterLoginReply byte-for-byte what it has always been.
    /// </summary>
    private const string ZoneTicket = "7y3Bh44sKWZCYZH";

    /// <summary>
    /// Per-connection login state. Keyed on the endpoint because that IS the connection — but the
    /// endpoint is no longer the IDENTITY: <see cref="LoginConnection.AccountKey"/> is, and it comes
    /// off the wire. That distinction is the whole of this wave's identity fix.
    /// </summary>
    private sealed class LoginConnection
    {
        public string AccountKey = string.Empty;

        public string Evidence = string.Empty;

        /// <summary>
        /// ROUND 31. This connection presented a session id this server refuses: an lp2-shaped
        /// ticket whose HMAC did not verify or which has expired, or — under
        /// <c>H1Z1_REQUIRE_TICKET=1</c> — anything that is not an lp2 ticket at all. Every packet
        /// on the connection is dropped from that point on; see
        /// <see cref="AccountTicket.RejectBehaviour"/> for what (if anything) is sent back.
        /// </summary>
        public bool Rejected;

        /// <summary>Only used when <c>AccountStore.Enabled == false</c>.</summary>
        public PlayerCharacter? Legacy;
    }

    private readonly Dictionary<IPEndPoint, LoginConnection> _connections = [];

    private LoginConnection ConnectionFor(IPEndPoint remote)
    {
        if (!_connections.TryGetValue(remote, out LoginConnection? existing))
        {
            existing = new LoginConnection();
            _connections[remote] = existing;
        }

        return existing;
    }

    public void Forget(IPEndPoint remote) => _connections.Remove(remote);

    // ------------------------------------------------------------------ dispatch

    public List<byte[]> Handle(Soe.SoeSession session, ReadOnlySpan<byte> packet)
    {
        IPEndPoint remote = session.Remote;
        var replies = new List<byte[]>();

        if (packet.IsEmpty)
        {
            Console.WriteLine($"[login] {remote} -> empty packet");
            return replies;
        }

        var opcode = (LoginOpcode)packet[0];
        string name = Enum.IsDefined(opcode) ? opcode.ToString() : "Unknown";

        Console.WriteLine($"[login] {remote} -> {name} (0x{packet[0]:x2}) {packet.Length} bytes");
        Console.WriteLine($"[login]      {Hex(packet)}");

        try
        {
            Dispatch(remote, opcode, name, packet, replies);
        }
        catch (Exception e)
        {
            // A malformed request must not take the login server down for the other 149 people.
            Console.WriteLine(
                $"[login] {remote}    ⚠ {name} threw: {e.Message} — dropped, connection kept");
        }

        return replies;
    }

    private void Dispatch(
        IPEndPoint remote,
        LoginOpcode opcode,
        string name,
        ReadOnlySpan<byte> packet,
        List<byte[]> replies)
    {
        LoginConnection connection = ConnectionFor(remote);

        // ROUND 31. A refused connection stays refused. Without this a client whose ticket was
        // rejected could simply send CharacterSelectInfoRequest next and be handed a roster off
        // the IP-fallback rung — the refusal has to cover the whole connection, not one packet.
        if (connection.Rejected)
        {
            Console.WriteLine(
                $"[login] {remote}    {name} IGNORED — this connection was refused at LoginRequest "
                    + $"({connection.Evidence})");
            return;
        }

        switch (opcode)
        {
            case LoginOpcode.LoginRequest:
                HandleLoginRequest(remote, connection, packet);

                if (connection.Rejected)
                {
                    if (AccountTicket.RejectMode == AccountTicket.RejectBehaviour.FailReply)
                    {
                        Console.WriteLine(
                            $"[login] {remote} <- LoginReply loggedIn=0 (H1Z1_TICKET_REJECT_MODE="
                                + "failreply — UNPROVEN: no capture of a refused login exists, and "
                                + "the reference login server has no failure path. What the client "
                                + "draws for this is a click-test question.)");
                        replies.Add(RefusalReply());
                    }
                    else
                    {
                        Console.WriteLine(
                            $"[login] {remote} <- (nothing) — refused logins get NO reply by "
                                + "default. The client sits on its connect screen and times out. "
                                + "Set H1Z1_TICKET_REJECT_MODE=failreply to try a loggedIn=0 "
                                + "LoginReply instead.");
                    }

                    break;
                }

                Console.WriteLine(
                    $"[login] {remote} <- LoginReply ({loginReplyBlob.Length} bytes, captured)");
                replies.Add(loginReplyBlob);
                break;

            case LoginOpcode.ServerListRequest:
                Console.WriteLine($"[login] {remote} <- ServerListReply");
                replies.Add(LoginReplies.ServerList(1, ZoneAddress));
                break;

            case LoginOpcode.CharacterSelectInfoRequest:
                replies.Add(BuildRoster(remote, connection));
                break;

            case LoginOpcode.CharacterCreateRequest:
                replies.Add(HandleCharacterCreate(remote, connection, packet));
                break;

            case LoginOpcode.CharacterDeleteRequest:
                replies.Add(HandleCharacterDelete(remote, connection, packet));
                break;

            case LoginOpcode.TunnelAppPacketClientToServer:
                HandleTunnel(remote, connection, packet, replies);
                break;

            case LoginOpcode.CharacterLoginRequest:
                replies.Add(HandleCharacterLogin(remote, connection, packet));
                break;

            case LoginOpcode.Logout:
                Console.WriteLine($"[login] {remote}    Logout — forgetting connection state");
                Forget(remote);
                break;

            default:
                Console.WriteLine($"[login] {remote}    no reply implemented for {name}");
                break;
        }
    }

    // ------------------------------------------------------------------ 0x01 LoginRequest

    /// <summary>
    /// <c>string sessionId | string systemFingerPrint | u32 Locale | u32 ThirdPartyAuthTicket |
    /// u32 ThirdPartyUserId | u32 ThirdPartyId</c>. Until round 21 this method did not exist and
    /// the packet was never parsed at all — the reply is a captured blob, so nothing forced us to
    /// look, and the one field that says who the player is went in the bin 967 bytes at a time.
    /// See <see cref="AccountIdentity"/> for what each field is worth as an account key.
    /// </summary>
    private void HandleLoginRequest(
        IPEndPoint remote, LoginConnection connection, ReadOnlySpan<byte> packet)
    {
        string sessionId = string.Empty;
        string fingerprint = string.Empty;

        try
        {
            var reader = new LoginReader(packet[1..]);
            sessionId = reader.ReadString();
            fingerprint = reader.ReadString();
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[login] {remote}    ⚠ LoginRequest strings did not decode ({e.Message}) — "
                    + "falling back to the remote IP as the account key.");
        }

        AccountIdentity.Identity identity =
            AccountIdentity.Derive(sessionId, fingerprint, remote);

        connection.AccountKey = identity.Key;
        connection.Evidence = identity.Evidence;
        connection.Rejected = identity.Rejected;

        Console.WriteLine(
            $"[login] {remote}    sessionId=\"{Trim(sessionId, 64)}\" "
                + $"systemFingerPrint={AccountIdentity.Summarise(fingerprint)}");

        if (identity.Rejected)
        {
            // ROUND 31. Loud on purpose: this is the one line that separates "the player's
            // launcher is out of date" from "somebody is forging tickets at us".
            Console.WriteLine($"[LOGIN] ⛔ REFUSED {remote} — {identity.Evidence}");
            return;
        }

        Console.WriteLine(
            $"[LOGIN] account {identity.Key}  ({identity.Evidence})");

        if (identity.IsFallback && sessionId is "0")
        {
            Console.WriteLine(
                "[ACCOUNTS] ⚠ this client's ClientConfig.ini still has SessionId=0, so its account "
                    + "key is its MACHINE fingerprint. Two people sharing one PC share one account; "
                    + "one person on two PCs gets two. Give each player their own SessionId= line "
                    + "(or a SteamGatewayUrl shim) to key on the person instead.");
        }

        if (AccountStore.Enabled)
        {
            AccountStore.Open(identity.Key, identity.Evidence);
        }
    }

    // ------------------------------------------------------------------ 0x0b roster

    private byte[] BuildRoster(IPEndPoint remote, LoginConnection connection)
    {
        if (!AccountStore.Enabled)
        {
            PlayerCharacter legacy = LegacyCharacterFor(remote, connection);
            Console.WriteLine(
                $"[login] {remote} <- CharacterSelectInfoReply \"{legacy.Name}\" "
                    + $"0x{legacy.CharacterId:x16} (store disabled)");
            return LoginReplies.CharacterSelectInfo(
                legacy.CharacterId, legacy.ServerId, legacy.Name, legacy.Appearance);
        }

        AccountRecord account = AccountForConnection(remote, connection);

        // A brand-new account with no characters gets an EMPTY roster, which is what makes the
        // client show its create screen. H1Z1_AUTO_CHARACTER=1 restores the old behaviour of
        // inventing a "Survivor" so nobody ever has to type a name.
        if (account.Characters.Count == 0 && AccountStore.AutoMintFirstCharacter)
        {
            AccountStore.CreateCharacter(account, "Survivor", 1, 1, out string error);
            if (error.Length > 0)
            {
                Console.WriteLine($"[ACCOUNTS] auto-mint refused: {error}");
            }
        }

        var roster = new List<LoginReplies.RosterEntry>(account.Characters.Count);
        foreach (CharacterRecord character in account.Characters)
        {
            roster.Add(new LoginReplies.RosterEntry(
                character.CharacterId,
                1,
                character.Name,
                CharacterAppearance.For(character.HeadType, character.Gender)));
        }

        Console.WriteLine(
            $"[LOGIN] account {account.Key}  roster {roster.Count} character(s): "
                + (roster.Count == 0
                    ? "(empty — the client will offer character creation)"
                    : string.Join(", ", roster.Select(r => $"\"{r.Name}\" 0x{r.CharacterId:x16}"))));

        return LoginReplies.CharacterSelectInfo(roster);
    }

    // ------------------------------------------------------------------ 0x05 create

    /// <summary>
    /// CharacterCreateRequest (0x05):
    /// <c>u32 serverId | u32 unknown | u32 payloadLength |
    /// { u8 empireId | u32 headType | u32 profileType | u32 gender | string characterName }</c>.
    ///
    /// <para>
    /// <b>This is the black screen.</b> <c>README.md</c> says "creating a new character
    /// black-screens" and HANDOFF says the same; the cause is not a layout bug, it is that this
    /// opcode had no case at all and fell through to "no reply implemented". The client sends 0x05,
    /// gets silence, and sits on a black screen forever. The node reference logs
    /// <c>LoginProtocol CharacterCreateRequest</c> from this exact client, so the client definitely
    /// sends it.
    /// </para>
    ///
    /// <para>
    /// Byte source: reference schema <c>LoginUdp_11\loginpackets.ts</c>, parsed back by the oracle
    /// (<c>tools\tsoracle\login\oracle.js</c> rows <c>createRequest.Sam</c>,
    /// <c>createRequest.Ada.female</c>).
    /// </para>
    /// </summary>
    private byte[] HandleCharacterCreate(
        IPEndPoint remote, LoginConnection connection, ReadOnlySpan<byte> packet)
    {
        var reader = new LoginReader(packet[1..]);
        uint serverId = reader.ReadUInt32();
        uint unknown = reader.ReadUInt32();
        ReadOnlySpan<byte> payload = reader.ReadBytesWithLength();

        if (payload.IsEmpty)
        {
            // byteswithlength with a zero count means the block is absent entirely. The reference
            // dereferences payload.characterName immediately and would throw; we refuse instead.
            Console.WriteLine(
                $"[login] {remote}    ⚠ CharacterCreateRequest has an EMPTY payload — refused");
            return LoginReplies.CharacterCreateReply(0, 0);
        }

        var inner = new LoginReader(payload);
        byte empireId = inner.ReadUInt8();
        uint headType = inner.ReadUInt32();
        uint profileType = inner.ReadUInt32();
        uint gender = inner.ReadUInt32();
        string requestedName = inner.ReadString();

        Console.WriteLine(
            $"[login] {remote}    CharacterCreateRequest serverId={serverId} unknown={unknown} "
                + $"empireId={empireId} headType={headType} profileType={profileType} "
                + $"gender={gender} name=\"{requestedName}\"");

        if (!AccountStore.Enabled)
        {
            Console.WriteLine(
                $"[login] {remote}    ⚠ create refused: AccountStore.Enabled == false, there is "
                    + "nowhere to put a character.");
            return LoginReplies.CharacterCreateReply(0, 0);
        }

        AccountRecord account = AccountForConnection(remote, connection);

        // ROUND 31 - THE GLOBAL NAME CLAIM, and it happens BEFORE the local create. The website is
        // the authority for names (the plan: "Names are unique site-wide, case-insensitive"), and
        // creating locally first would mean a character existing on this server under a name the
        // leaderboard has already given to somebody else. A no-op when there is no web API
        // configured, and a no-op for any account that is not an acct:<id> website account.
        NameGate claim = ClaimNameGlobally(account, requestedName, "CharacterCreate");

        if (claim.Denied)
        {
            Console.WriteLine(
                $"[login] {remote} <- CharacterCreateReply status=0 - the website refused the name "
                    + $"\"{requestedName}\" ({claim.Reason})");
            return LoginReplies.CharacterCreateReply(0, 0);
        }

        CharacterRecord? created =
            AccountStore.CreateCharacter(account, requestedName, headType, gender, out string error);

        if (created is null)
        {
            Console.WriteLine($"[login] {remote} <- CharacterCreateReply status=0 — {error}");
            return LoginReplies.CharacterCreateReply(0, 0);
        }

        Console.WriteLine(
            $"[LOGIN] account {account.Key}  character \"{created.Name}\" "
                + $"0x{created.CharacterId:x16} CREATED");
        Console.WriteLine(
            $"[login] {remote} <- CharacterCreateReply status=1 characterId="
                + $"0x{created.CharacterId:x16}");

        return LoginReplies.CharacterCreateReply(1, created.CharacterId);
    }

    // ------------------------------------------------------------------ 0x09 delete

    /// <summary>CharacterDeleteRequest (0x09): <c>u64 characterId</c>. Nothing else.</summary>
    private byte[] HandleCharacterDelete(
        IPEndPoint remote, LoginConnection connection, ReadOnlySpan<byte> packet)
    {
        var reader = new LoginReader(packet[1..]);
        ulong characterId = reader.ReadUInt64();

        if (!AccountStore.Enabled)
        {
            Console.WriteLine($"[login] {remote}    ⚠ delete refused: store disabled");
            return LoginReplies.CharacterDeleteReply(characterId, 0);
        }

        AccountRecord account = AccountForConnection(remote, connection);
        bool deleted = AccountStore.DeleteCharacter(account, characterId);

        Console.WriteLine(
            $"[login] {remote} <- CharacterDeleteReply 0x{characterId:x16} "
                + $"status={(deleted ? 1 : 0)}");

        return LoginReplies.CharacterDeleteReply(characterId, deleted ? 1u : 0u);
    }

    // ------------------------------------------------------------------ 0x10 tunnel

    /// <summary>
    /// TunnelAppPacketClientToServer (0x10). The envelope is hand-decoded, not schema-driven:
    /// <c>u8 0x10 | u32 serverId | u32 unknown | u32 packetLength | u8 0xa7 | u8 subOpcode |
    /// body</c>. The only sub-packet the client sends is 0x01 nameValidationRequest, as the player
    /// types into the name box on the create screen.
    /// </summary>
    private void HandleTunnel(
        IPEndPoint remote,
        LoginConnection connection,
        ReadOnlySpan<byte> packet,
        List<byte[]> replies)
    {
        if (packet.Length < 16)
        {
            Console.WriteLine($"[login] {remote}    tunnel packet too short ({packet.Length} bytes)");
            return;
        }

        var reader = new LoginReader(packet[1..]);
        uint serverId = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        _ = reader.ReadUInt32();
        byte marker = reader.ReadUInt8();
        byte subOpcode = reader.ReadUInt8();

        if (marker != 0xa7)
        {
            Console.WriteLine(
                $"[login] {remote}    tunnel marker is 0x{marker:x2}, expected 0xa7 — ignored");
            return;
        }

        if (subOpcode != LoginReplies.NameValidationRequestSubOpcode)
        {
            Console.WriteLine(
                $"[login] {remote}    tunnel sub-opcode 0x{subOpcode:x2} — no handler (only 0x01 "
                    + "nameValidationRequest is ever sent by this client)");
            return;
        }

        string requested = reader.ReadString();
        uint status = ValidateName(requested);

        // ROUND 31 - the GLOBAL name check, and it is OFF by default. See
        // AccountTicket.ClaimOnNameValidation: this packet arrives once per keystroke, and the
        // contract endpoint CLAIMS rather than checks, so leaving it on would burn a name per
        // letter typed. When it is on, a 409 from the website overrides the local answer, which is
        // the whole point: the local store only knows about this server's players.
        if (status == 1 && AccountTicket.ClaimOnNameValidation && AccountStore.Enabled)
        {
            NameGate gate = ClaimNameGlobally(
                AccountForConnection(remote, connection), requested, "nameValidation");

            if (gate.Denied)
            {
                status = gate.ValidationStatus;
                Console.WriteLine(
                    $"[login] {remote}    the website refused \"{requested}\" ({gate.Reason}) - "
                        + $"nameValidationReply status {status}");
            }
        }

        Console.WriteLine(
            $"[login] {remote} <- nameValidationReply \"{requested}\" status={status} "
                + $"({NameStatusText(status)})");

        replies.Add(LoginReplies.NameValidationReply(serverId, requested, status));
    }

    /// <summary>1 AVAILABLE, 2 TAKEN, 3 INVALID (4 PROFANE and 5 RESERVED need a blocklist we
    /// do not have — the reference reads one out of mongo and we have no equivalent).</summary>
    private static uint ValidateName(string requested)
    {
        string clean = AccountStore.SanitiseName(requested);

        if (clean.Length == 0 || !string.Equals(clean, requested.Trim(), StringComparison.Ordinal))
        {
            return 3;
        }

        return AccountStore.Enabled && !AccountStore.NameAvailable(clean) ? 2u : 1u;
    }

    private static string NameStatusText(uint status) => status switch
    {
        1 => "AVAILABLE",
        2 => "TAKEN",
        3 => "INVALID",
        4 => "PROFANE",
        5 => "RESERVED",
        _ => "?",
    };

    // ------------------------------------------------------------------ 0x07 character login

    private byte[] HandleCharacterLogin(
        IPEndPoint remote, LoginConnection connection, ReadOnlySpan<byte> packet)
    {
        var reader = new LoginReader(packet[1..]);
        ulong characterId = reader.ReadUInt64();
        uint serverId = reader.ReadUInt32();

        string characterName;

        if (AccountStore.Enabled)
        {
            AccountRecord account = AccountForConnection(remote, connection);
            CharacterRecord? character =
                account.Characters.FirstOrDefault(c => c.CharacterId == characterId);

            if (character is null)
            {
                // Not fatal: log loudly and let the client through with the id it asked for. A
                // refusal here is a hang on the character screen with no error, which is strictly
                // worse to debug than a mislabelled character.
                Console.WriteLine(
                    $"[login] {remote}    ⚠ 0x{characterId:x16} is NOT on account "
                        + $"\"{account.Key}\" ({account.Characters.Count} character(s) there). "
                        + "Letting it through — but this client will be playing a character its "
                        + "account does not own.");
                characterName = AccountStore.FindCharacter(characterId)?.Name ?? "Survivor";
            }
            else
            {
                characterName = character.Name;
                character.LastLoginUtc = DateTime.UtcNow;
                AccountStore.Save(account);

                Console.WriteLine(
                    $"[LOGIN] account {account.Key}  character \"{character.Name}\" "
                        + $"0x{characterId:x16} SELECTED");
            }
        }
        else
        {
            PlayerCharacter legacy = LegacyCharacterFor(remote, connection);
            CharacterRoster.Rekey(legacy, characterId);
            characterName = legacy.Name;
        }

        Console.WriteLine(
            $"[login] {remote} <- CharacterLoginReply characterId=0x{characterId:x16} "
                + $"serverId={serverId} name=\"{characterName}\" zone={ZoneAddress}");

        return LoginReplies.CharacterLogin(
            characterId,
            serverId,
            characterName,
            ZoneAddress,
            ZoneTicket,
            Convert.FromBase64String(Soe.Rc4.LoginUdp11KeyBase64));
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// A client that skipped LoginRequest (or whose strings did not decode) still has to land
    /// somewhere. Keying on the remote IP is the honest fallback: it is stable across the port
    /// change that a reconnect brings, which IP:port never was.
    /// </summary>
    private AccountRecord AccountForConnection(IPEndPoint remote, LoginConnection connection)
    {
        if (connection.AccountKey.Length == 0)
        {
            connection.AccountKey = $"ip:{remote.Address}";
            connection.Evidence = "remote IP — no LoginRequest was seen on this connection";
            Console.WriteLine(
                $"[login] {remote}    ⚠ no LoginRequest on this connection; account key falls back "
                    + $"to {connection.AccountKey}");
        }

        return AccountStore.Open(connection.AccountKey, connection.Evidence);
    }

    private PlayerCharacter LegacyCharacterFor(IPEndPoint remote, LoginConnection connection)
    {
        if (connection.Legacy is not null)
        {
            return connection.Legacy;
        }

        PlayerCharacter minted = CharacterRoster.Mint();
        connection.Legacy = minted;

        Console.WriteLine(
            $"[login] {remote}    playing \"{minted.Name}\" (0x{minted.CharacterId:x16}), "
                + $"{_connections.Count} client(s) at character select");

        return minted;
    }

    // ------------------------------------------------------------------ round 31: name claim

    /// <summary>The outcome of asking the website for a name.</summary>
    /// <param name="Denied">True when the client must be told no.</param>
    /// <param name="ValidationStatus">The nameValidationReply code to send if this was the
    /// validation path: 1 AVAILABLE, 2 TAKEN, 3 INVALID, 4 PROFANE, 5 RESERVED
    /// (<c>reference\src\utils\enums.ts:33</c>).</param>
    internal readonly record struct NameGate(bool Denied, uint ValidationStatus, string Reason);

    /// <summary>
    /// <c>POST /api/internal/names/claim {accountId, name}</c>, and the answer mapped onto the
    /// codes this client already understands.
    ///
    /// <para>
    /// Three ways this is a no-op, and all three are normal: no web API configured (a dev box), an
    /// account that is not an <c>acct:&lt;id&gt;</c> website account (an lp1 ticket, a hardware
    /// key - there is no account id to claim FOR), and a name the local sanitiser has already
    /// rejected.
    /// </para>
    /// <para>
    /// The fourth case is the interesting one: the website is unreachable. See
    /// <see cref="AccountTicket.NameClaimOfflinePolicy"/> - the default ALLOWS the create, keeps
    /// the name the player typed, and queues the claim for retry.
    /// </para>
    /// </summary>
    internal static NameGate ClaimNameGlobally(
        AccountRecord account, string requestedName, string where)
    {
        if (!AccountTicket.WebConfigured)
        {
            return new NameGate(false, 1, "no web API configured");
        }

        string accountId = TicketCodec.AccountIdFromKey(account.Key);

        if (accountId.Length == 0)
        {
            Console.WriteLine(
                $"[ACCOUNT] {where}: account \"{account.Key}\" has no website identity (not an "
                    + "lp2 ticket) - the name is unique on THIS server only.");
            return new NameGate(false, 1, "no website identity");
        }

        string name = AccountStore.SanitiseName(requestedName);

        if (name.Length == 0)
        {
            return new NameGate(true, 3, "local sanitiser rejected it");
        }

        WebApi.ClaimResult result = WebApi.ClaimName(accountId, name);

        switch (result.Outcome)
        {
            case WebApi.ClaimOutcome.Ok:
                return new NameGate(false, 1, "claimed");

            case WebApi.ClaimOutcome.Conflict:
                return new NameGate(true, StatusForReason(result.Reason), result.Reason);

            case WebApi.ClaimOutcome.NotConfigured:
                return new NameGate(false, 1, "no web API configured");

            default:
                if (AccountTicket.NameClaimOfflinePolicy == AccountTicket.OfflinePolicy.Refuse)
                {
                    Console.WriteLine(
                        $"[ACCOUNT] {where}: the website is unreachable and "
                            + "H1Z1_NAME_CLAIM_OFFLINE=refuse - the create is REFUSED rather than "
                            + "risk two players owning one leaderboard name.");
                    return new NameGate(true, 3, "website unreachable, policy = refuse");
                }

                ResultQueue.EnqueueNameClaim(accountId, name);
                return new NameGate(false, 1, "website unreachable, claim deferred");
        }
    }

    /// <summary>
    /// The contract 409 <c>reason</c> mapped onto the client's own validation enum. Anything
    /// unrecognised becomes TAKEN, because "pick another name" is the only action the player can
    /// take and it is true for every reason on the list.
    /// </summary>
    internal static uint StatusForReason(string reason) => reason switch
    {
        "taken" or "duplicate" or "conflict" => 2u,
        "invalid" or "malformed" or "length" => 3u,
        "profane" or "profanity" or "blocked" => 4u,
        "reserved" => 5u,
        _ => 2u,
    };

    /// <summary>
    /// ROUND 31, and <b>UNPROVEN</b> - see <see cref="AccountTicket.RejectBehaviour"/>. The
    /// captured LoginReply with <c>loggedIn</c> (byte 1) cleared and the <c>status</c> u32
    /// (bytes 2-5) zeroed. Those two fields are the first two in the reference LoginReply schema
    /// (<c>LoginUdp_11\loginpackets.ts:94-96</c>: <c>boolean loggedIn</c>, <c>uint32 status</c>),
    /// so this is a two-field edit of real captured bytes rather than an invented packet - but no
    /// capture of a REFUSED login exists anywhere in this project, and the reference login server
    /// has no failure path at all (<c>loginserver.ts:574</c> sends <c>loggedIn: true</c>
    /// unconditionally), so what the 1087 client draws for it is a click-test question. Built once
    /// and cached; the captured blob itself is never mutated.
    /// </summary>
    private byte[] RefusalReply()
    {
        if (_refusalReply is not null)
        {
            return _refusalReply;
        }

        var blob = (byte[])loginReplyBlob.Clone();

        if (blob.Length >= 6)
        {
            blob[1] = 0;
            blob[2] = 0;
            blob[3] = 0;
            blob[4] = 0;
            blob[5] = 0;
        }

        _refusalReply = blob;
        return blob;
    }

    private byte[]? _refusalReply;

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : $"{value[..max]}… (+{value.Length - max})";

    private static string Hex(ReadOnlySpan<byte> data)
    {
        int shown = Math.Min(HexPreviewBytes, data.Length);
        string hex = Convert.ToHexString(data[..shown]).ToLowerInvariant();

        var spaced = new StringBuilder(hex.Length + shown);
        for (int i = 0; i < hex.Length; i += 2)
        {
            if (i > 0)
            {
                spaced.Append(' ');
            }

            spaced.Append(hex[i]).Append(hex[i + 1]);
        }

        return data.Length > shown ? $"{spaced} ... (+{data.Length - shown} more)" : spaced.ToString();
    }
}
