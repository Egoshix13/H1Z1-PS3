using System.Net;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>The developer console, made usable.</b> Everything that stands between "the player presses
/// the console key" and "the server does what they typed", plus the admin command set itself.
///
/// <para>
/// ── WHAT ACTUALLY OPENS THE CONSOLE ON RETAIL 1087 (settled, do not re-derive) ────────────────
/// </para>
/// <para>
/// The console is <b>not</b> opened by any server packet. It is a UI input event
/// (<c>ToggleDebugConsole</c>, bound to <c>Tilde</c>/<c>Kanji</c> in
/// <c>Client\InputProfile_Default.xml</c>) which this client special-cases in its binary so the
/// keypress never reaches the opener. The full trail, with every retraction, is
/// <c>docs\findings.md</c>:
/// </para>
/// <list type="bullet">
/// <item>`findings.md:2682` — "console is GATED, not absent" (retracts the 2026-08-03
///   "Console.swf ships in 0 of 256 packs" verdict; <c>ConsoleWindow.gfx</c> is 36,323 B inside
///   <c>Assets_218.pack</c>, `findings.md:3863`).</item>
/// <item>`findings.md:3879-3891` — the input dispatcher <c>FUN_140433a90</c> calls the opener
///   <c>FUN_140474ad0</c> only when the ToggleDebugConsole action record's <c>+0x1c</c> bit 0 is
///   set, and that bit is never set. The action is manufactured blank by the profile→runtime
///   loader (<c>FUN_14060dd20</c> is called with <c>createIfMissing=1</c>).</item>
/// <item>`findings.md:3149-3167` — <b>the SendSelf permission byte was never the blocker</b>:
///   <c>Console:StartDebugConsole</c> is invoked BEFORE that gate is tested.</item>
/// <item>`findings.md:6542-6548` — the <c>Ui.ExecuteScript</c> route is a MEASURED negative
///   (8 packets, both sub-widths, zero client reaction). See <see cref="ZoneUiExecuteScript"/>.</item>
/// <item>`findings.md:6588-6657` — <b>the answer.</b> <c>FUN_1409d2fd0</c> (RVA 0x9d2fd0) is the
///   toggle; its gate is the <c>JNZ</c> at RVA 0x9d300c. An IN-MEMORY <c>0x75 → 0xEB</c> plus a
///   <c>CreateRemoteThread</c> call of the toggle opens it. On-disk patching is rejected by
///   BattlEye; in-memory is tolerated. <c>tools/ToggleConsole\console-hotkey.cmd</c>
///   is the resident watcher (default key <b>F8</b>). User-confirmed end to end: "F8 opens/closes
///   the console cleanly, typing works, /help lists the server command set, commands execute."</item>
/// </list>
/// <para>
/// So the console-open half is a CLIENT-SIDE tool that already exists and already works. Nothing
/// in this server can open it and nothing here tries to.
/// </para>
///
/// <para>
/// ── WHAT THIS SERVER WAS ACTUALLY MISSING ─────────────────────────────────────────────────────
/// </para>
/// <para>
/// The client will only forward a typed command whose NAME it knows. Names arrive by
/// <c>Command.AddWorldCommand</c> (<c>09 40 00 | u32 len | name</c>); a name it does not know
/// collapses to the built-in HELP branch and the client sends <c>flhash("HELP")=3575372649</c>
/// with <b>empty arguments</b> (`findings.md:6681`). The "2017 client ignores AddWorldCommand"
/// note was RETRACTED the same week — `findings.md:6787`: "<c>/skin</c>, <c>/superman</c>,
/// <c>/desiredweather</c> (h1emu-custom) were typed → forwarded → <c>[CMD] matched=true</c>".
/// </para>
/// <para>
/// Round 21 shipped the reference implementation's 172 names verbatim — <b>the reference's</b> command set. Ten of the names
/// this server actually implements (<c>give</c>, <c>endmatch</c>, <c>lobby</c>, <c>god</c>,
/// <c>speed</c>, <c>where</c>, <c>drop</c>, <c>gas</c>, <c>matchstatus</c>, <c>whoami</c>) were in
/// no AddWorldCommand packet, so typing them produced an empty-argument HELP and nothing else.
/// <b>That is the bug this file fixes</b>: <see cref="WorldCommandNames"/> is now the union of the reference's
/// 172 and every name in <see cref="ZoneCommands"/>'s registry, minus the names the client refuses
/// because they collide with its own built-ins.
/// </para>
/// <para>
/// The collision list is client-proven, not guessed: <c>Client\Logs\AdminCommands.log</c> from the
/// 2026-08-20 19:42 session contains exactly one line —
/// <c>"Server sent __sendworldcommand (respawn) that conflicts with a local command"</c> — and
/// `findings.md:6997` records the same refusal for <c>vehicle</c>. A refused name emits no packet
/// at all when typed, which is why <c>/spawncar</c> exists and <c>/vehicle</c> does not.
/// </para>
///
/// <para>
/// ── WHO IS AN ADMIN ───────────────────────────────────────────────────────────────────────────
/// </para>
/// <para>
/// Three sources, highest first: the <c>H1Z1_ADMINS</c> environment override, the account file's
/// <c>AdminLevel</c>, then <see cref="LocalPlayersAreAdmin"/> — a session whose remote address is
/// loopback or private gets <see cref="PermissionLevel.Dev"/>. That last rule is what makes "the
/// local test account is admin" true out of the box without anybody editing JSON, and it is the
/// one that turns off first when this server faces the internet.
/// </para>
/// </summary>
internal static class ZoneAdmin
{
    // -----------------------------------------------------------------------------------------
    // Switches
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// MASTER OFF-SWITCH. False restores round-21 behaviour exactly: every session is
    /// <see cref="PermissionLevel.Dev"/> (the old <see cref="ZoneSession"/> default), only the
    /// reference implementation 172 names are registered with the client, and no command produces on-screen text.
    /// </summary>
    internal const bool Enabled = true;

    /// <summary>
    /// Append this server's own command names to the <c>AddWorldCommand</c> burst. False = the
    /// reference implementation 172 alone, which is round 21 — and means <c>/give</c>, <c>/god</c>, <c>/lobby</c>,
    /// <c>/where</c>, <c>/speed</c>, <c>/endmatch</c> are un-typeable.
    /// </summary>
    internal const bool RegisterServerCommands = true;

    /// <summary>
    /// Drop the names the client refuses (<see cref="ClientBuiltinNames"/>) from the burst. False
    /// = ship <c>respawn</c> anyway and accept the one refusal line in the client's
    /// <c>AdminCommands.log</c>, which is what round 21 did.
    /// </summary>
    internal const bool SkipClientBuiltinNames = true;

    /// <summary>
    /// A session from 127.0.0.1 / ::1 / 10.x / 172.16-31.x / 192.168.x with no explicit rule gets
    /// <see cref="PermissionLevel.Dev"/>. <b>Turn this off for a public server.</b>
    /// </summary>
    internal const bool LocalPlayersAreAdmin = true;

    /// <summary>
    /// Answer console commands on <c>Chat.ChatText</c> (<c>06 05 00</c>). <b>This is the
    /// reference's only reply channel</b> and, since round 27, ours — see
    /// <see cref="AnswerOnTextAlertToo"/> for the measurement. False falls back to
    /// <c>ClientUpdate.TextAlert</c> alone, so <see cref="Say(string)"/> is never empty.
    /// </summary>
    internal const bool AnswerOnChatToo = true;

    /// <summary>
    /// <b>ROUND 27 — "EVERY console line prints TWICE on screen"</b>
    /// (<c>out\wave20260821-r26\click-visual-report.md</c> §10: <c>Commands (page 1/3 ...)</c>
    /// twice, <c>spawned a Offroader ...</c> twice, <c>150 vehicle(s) placed ...</c> twice).
    ///
    /// <para>
    /// <b>It was us, and it was this switch's older sibling.</b> Round 22 could not tell whether
    /// the console overlay occluded a TextAlert (<c>findings.md:7261</c> is a "possibly"), so it
    /// hedged and sent <i>both</i> channels for every reply. The client draws both into the same
    /// console pane, so one typed command produced two identical lines. The click session's own
    /// server log rules out every other explanation: each command appears exactly once
    /// (<c>a retained server log</c> — one <c>/help args=[2]</c>, one
    /// <c>/help page 2/3 -&gt; 6 line(s)</c>), so the client sent it once and we executed it once.
    /// The duplication was entirely in the reply.
    /// </para>
    /// <para>
    /// <b>The oracle settles which channel to keep.</b> In the reference session
    /// (<c>out\refsessions\20260821-193623\packets.log</c>, 26,083 lines) the one typed command
    /// is answered with <b>seven <c>Chat.ChatText</c> packets and nothing else</b>, and the whole
    /// session contains <b>0 <c>ClientUpdate.TextAlert</c> packets</b> against 9 ChatText — the
    /// other two being its own "World save started." / "World saved!". The reference never uses
    /// TextAlert for text feedback at all.
    /// </para>
    /// <para>
    /// <b>False (the default) = one line per reply, on chat, exactly like the reference.</b> True
    /// restores round 22's second copy. This switch governs the CONSOLE REPLY channel only: the
    /// TextAlert packet is still built and still sent where a banner is the point — the ban and
    /// server-lock refusals, the kick notice, and <c>/alert</c> / <c>/globalalert</c>, which are
    /// TextAlert broadcasts on the reference too.
    /// </para>
    /// </summary>
    internal const bool AnswerOnTextAlertToo = false;

    /// <summary>
    /// ROUND 27: rewrite any <c>ClientUpdate.TextAlert</c> a command handler built into
    /// <c>Chat.ChatText</c>, and drop a line a reply is about to send twice. See
    /// <see cref="OneChannel"/>. False leaves each handler's own channel alone, which puts
    /// <c>/whoami</c>, <c>/rename</c> and <c>/d</c> back on the TextAlert widget.
    /// </summary>
    internal const bool NormaliseRepliesToChat = true;

    /// <summary>
    /// <c>/kick</c> sends <c>CharacterSelectSessionResponse</c> (<c>0xc5</c>) before dropping the
    /// session server-side. UNPROVEN on 1087 — the opcode is in the client's own registration
    /// table (<c>registrations.md:1582</c>) and the layout is the reference packer's
    /// (<c>base.ts:3074</c>, <c>zoneserver.ts:7455 kickPlayer</c>), but no capture contains one.
    /// False = the server-side drop only.
    /// </summary>
    internal const bool SendKickPacket = true;

    /// <summary>Persist an auto-granted admin level into the account file. Default false: 194
    /// account files exist and most are bots, so an auto-grant writes noise. The boot line prints
    /// the account key and the exact edit instead.</summary>
    internal const bool PersistAutoGrant = false;

    // Non-const mirrors. The `const bool` switches above are the knobs; these keep CS0162
    // (unreachable code) out of a zero-warning build when one of them is flipped to false.
    private static readonly bool UseAdmin = Enabled;
    private static readonly bool UseServerCommands = Enabled && RegisterServerCommands;
    private static readonly bool UseCollisionFilter = Enabled && SkipClientBuiltinNames;
    private static readonly bool UseLocalAdmin = Enabled && LocalPlayersAreAdmin;
    private static readonly bool UseChatAnswers = Enabled && AnswerOnChatToo;

    /// <summary>ROUND 27: the TextAlert copy of a console reply. Off unless somebody asks for it
    /// back, or unless the chat channel is switched off and this is the only one left.</summary>
    private static readonly bool UseAlertAnswers =
        !Enabled || AnswerOnTextAlertToo || !AnswerOnChatToo;
    private static readonly bool UseOneChannel =
        Enabled && NormaliseRepliesToChat && AnswerOnChatToo && !AnswerOnTextAlertToo;
    private static readonly bool UseKickPacket = Enabled && SendKickPacket;

    /// <summary>Environment override: <c>H1Z1_ADMINS</c>. Comma or semicolon separated. Each entry
    /// is an account key (<c>hw:...</c>), a character name, a decimal character id, or <c>*</c> for
    /// "everybody is a dev". An entry may carry an explicit level: <c>name=2</c>.</summary>
    internal const string AdminsEnvironmentVariable = "H1Z1_ADMINS";

    /// <summary>
    /// Names the 1087 client keeps as its own GM-gated built-ins. Registering one gets
    /// <c>"Server sent __sendworldcommand (x) that conflicts with a local command"</c> in the
    /// client's <c>AdminCommands.log</c> and the name emits NO packet when typed.
    ///
    /// <para>
    /// Every entry is CLIENT-PROVEN, one line of that log each:
    /// <c>respawn</c> — <c>client/Logs\AdminCommands.log</c>, 2026-08-20 19:42:32;
    /// <c>vehicle</c> — `findings.md:6997`;
    /// <b><c>god</c></b> — <c>AdminCommands.log</c>, 2026-08-20 <b>21:16:24</b>, the entire file
    /// for the round-22 click session. That session registered 185 names and the client refused
    /// exactly one, which is the strongest collision evidence obtainable: the client tested all
    /// 185 against its own registry and objected to <c>god</c> alone. <c>/god</c> is therefore
    /// renamed <c>/godmode</c> in <see cref="ZoneCommands"/> (see the comment there).
    /// </para>
    /// <para>
    /// Secondary evidence, from the client binary's command-string block
    /// (<c>H1Z1.exe</c>, ASCII run around file offset 35,107,516 — <c>attack, hit, report,
    /// respawn, clienttime, run, goto, servertime, zonetime, fog, shadows, zrange, demomode,
    /// foregroundzoom, afk, profanity, guild, ignore, spectate, observer, abtest, reportlastdeath,
    /// whitelist, foundationaccess, timescene, autotest, location, loc, warp, hour,
    /// settingslowest, settingsnormal, observerold, god, outfit</c>, plus <c>item</c>,
    /// <c>currency</c> and <c>vehicle</c> from their usage strings): of the 185 names this server
    /// registers, only <c>location</c> and <c>god</c> appear in it. <c>location</c> produced NO
    /// refusal line in the 21:16 session, so the block is a superset of the registry and the log
    /// is the authority — which is why <c>location</c> is not listed here.
    /// </para>
    /// </summary>
    internal static readonly string[] ClientBuiltinNames = ["respawn", "vehicle", "god"];

    // -----------------------------------------------------------------------------------------
    // State
    // -----------------------------------------------------------------------------------------

    /// <summary>God-mode character ids. Kept here rather than on <see cref="ZoneSession"/> so this
    /// wave adds no field to a shared file.</summary>
    private static readonly HashSet<ulong> Invulnerable = [];

    /// <summary>Parsed <c>H1Z1_ADMINS</c>, lower-cased key -> level. Built once.</summary>
    private static readonly Dictionary<string, PermissionLevel> EnvironmentAdmins = ParseEnvironment();

    /// <summary>Whether <c>H1Z1_ADMINS</c> contained <c>*</c>.</summary>
    private static readonly bool EnvironmentGrantsEveryone =
        EnvironmentAdmins.ContainsKey("*");

    /// <summary>Every command execution this run, for the boot/status line.</summary>
    private static long _executed;

    /// <summary>Every refusal this run.</summary>
    private static long _refused;

    internal static long Executed => _executed;

    internal static long Refused => _refused;

    // -----------------------------------------------------------------------------------------
    // Permission resolution
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// LOGIN HOOK — one line in <c>ZonePacketHandler</c>, immediately after
    /// <c>ZoneAccounts.RestoreOnLogin</c> (which is what makes the account record reachable).
    /// Decides this session's <see cref="ZoneSession.PermissionLevel"/> and says why.
    /// </summary>
    public static void ResolveOnLogin(ZoneSession session)
    {
        if (!UseAdmin)
        {
            // Round-21 behaviour: the ZoneSession default (Dev) stands, untouched.
            return;
        }

        (PermissionLevel level, string reason) = Resolve(session);
        session.PermissionLevel = level;

        Console.WriteLine(
            $"[ADMIN] {session.Remote} \"{session.Character.Name}\" 0x"
                + $"{session.Character.CharacterId:x16} -> {level} ({reason})");

        // ROUND 25 — /ban and /serverlock are enforced HERE, which is the only place this server
        // sees a login. Both are process-lifetime, like every other piece of session state; a ban
        // that must survive a restart belongs in the account file and is not this round's scope.
        if (ZoneAdminCommands.BanReasonFor(session) is { } banned)
        {
            Console.WriteLine(
                $"[ADMIN] {session.Remote} \"{session.Character.Name}\" is BANNED: {banned} "
                    + "— dropping the session");

            ZonePacketHandler.PushTo(
                session,
                [
                    TextAlert($"You are banned from this server. Reason: {banned}"),
                    CharacterSelectSessionResponse(),
                ]);

            PlayerRegistry.Remove(session.Remote);
            return;
        }

        if (ZoneAdminCommands.ServerLocked && level < PermissionLevel.Admin)
        {
            Console.WriteLine(
                $"[ADMIN] {session.Remote} refused — /serverlock is on and this session is {level}");

            ZonePacketHandler.PushTo(
                session,
                [
                    TextAlert("The server is locked. Try again later."),
                    CharacterSelectSessionResponse(),
                ]);

            PlayerRegistry.Remove(session.Remote);
            return;
        }

        if (level >= PermissionLevel.Admin || !UseLocalAdmin)
        {
            return;
        }

        AccountRecord? account = AccountStore.Enabled
            ? AccountStore.AccountOf(session.Character.CharacterId)
            : null;

        Console.WriteLine(
            "[ADMIN] this session is NOT an admin. To make it one, either set "
                + $"{AdminsEnvironmentVariable}=\"{session.Character.Name}\" before boot, or put "
                + $"\"AdminLevel\": 3 in {(account is null
                    ? "that character's account file"
                    : AccountStore.FileNameFor(account.Key))}.");
    }

    /// <summary>The three sources, highest first. Public so the self-test can drive it.</summary>
    internal static (PermissionLevel Level, string Reason) Resolve(ZoneSession session)
    {
        ulong characterId = session.Character.CharacterId;
        AccountRecord? account = AccountStore.Enabled
            ? AccountStore.AccountOf(characterId)
            : null;

        // 1. H1Z1_ADMINS. Matches an account key, a character name, or a character id.
        if (EnvironmentGrantsEveryone)
        {
            return (EnvironmentAdmins["*"], $"{AdminsEnvironmentVariable} contains *");
        }

        foreach (string candidate in Identities(session, account))
        {
            if (EnvironmentAdmins.TryGetValue(candidate, out PermissionLevel envLevel))
            {
                return (envLevel, $"{AdminsEnvironmentVariable} matched \"{candidate}\"");
            }
        }

        // 2. The account file's AdminLevel (0 = not an admin, which is the default for every
        //    existing file because the property is new and JSON omits it).
        if (account is { AdminLevel: > 0 })
        {
            PermissionLevel stored = Clamp(account.AdminLevel);
            return (stored, $"account {account.Key} has AdminLevel {account.AdminLevel}");
        }

        // 3. Locality. The default that makes the local test account an admin with no setup.
        if (UseLocalAdmin && IsLocal(session.Remote))
        {
            if (PersistAutoGrant && account is not null)
            {
                account.AdminLevel = (byte)PermissionLevel.Dev;
                AccountStore.Save(account);
            }

            return (PermissionLevel.Dev, $"local address {session.Remote.Address} (LocalPlayersAreAdmin)");
        }

        return (PermissionLevel.Default, "no rule matched");
    }

    private static IEnumerable<string> Identities(ZoneSession session, AccountRecord? account)
    {
        if (account is not null)
        {
            yield return account.Key.ToLowerInvariant();
        }

        if (!string.IsNullOrEmpty(session.Character.Name))
        {
            yield return session.Character.Name.ToLowerInvariant();
        }

        yield return session.Character.CharacterId.ToString();
        yield return $"0x{session.Character.CharacterId:x16}";
    }

    private static PermissionLevel Clamp(byte level) =>
        level >= (byte)PermissionLevel.Dev ? PermissionLevel.Dev : (PermissionLevel)level;

    /// <summary>Loopback, link-local, or RFC1918. Anything else is "the internet" for this
    /// purpose.</summary>
    internal static bool IsLocal(IPEndPoint remote)
    {
        System.Net.IPAddress address = remote.Address;

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            // ::1 is caught by IsLoopback; fc00::/7 unique-local is the v6 analogue of RFC1918.
            byte[] v6 = address.GetAddressBytes();
            return v6.Length == 16 && (v6[0] & 0xfe) == 0xfc;
        }

        byte[] octets = address.GetAddressBytes();
        return octets[0] switch
        {
            10 => true,
            127 => true,
            172 => octets[1] is >= 16 and <= 31,
            192 => octets[1] == 168,
            169 => octets[1] == 254,
            _ => false,
        };
    }

    private static Dictionary<string, PermissionLevel> ParseEnvironment()
    {
        var parsed = new Dictionary<string, PermissionLevel>(StringComparer.OrdinalIgnoreCase);
        string? raw = Environment.GetEnvironmentVariable(AdminsEnvironmentVariable);

        if (string.IsNullOrWhiteSpace(raw))
        {
            return parsed;
        }

        foreach (string entry in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = entry.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            PermissionLevel level = PermissionLevel.Dev;
            int equals = trimmed.LastIndexOf('=');

            if (equals > 0 && byte.TryParse(trimmed[(equals + 1)..], out byte explicitLevel))
            {
                level = Clamp(explicitLevel);
                trimmed = trimmed[..equals].Trim();
            }

            parsed[trimmed.ToLowerInvariant()] = level;
        }

        return parsed;
    }

    // -----------------------------------------------------------------------------------------
    // AddWorldCommand name set
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The names actually pushed to the client, in order: the reference's 172 first (so the reference wire
    /// order survives byte-for-byte at the head of the burst), then every command this server
    /// implements that is not already in the reference's list, with the client's built-ins removed.
    ///
    /// <para>
    /// ONE-LINE HOOK in <c>ZoneMenuReplies.OnClientIsReady</c>: the send loop iterates this
    /// instead of the raw array. The file's own <c>SelfCheck</c> md5 still hashes the reference's 172 alone,
    /// so the reference-parity assertion is untouched.
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> WorldCommandNames(IReadOnlyList<string> referenceNames)
    {
        if (!UseAdmin)
        {
            return referenceNames;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(referenceNames.Count + 24);

        // ROUND 27 — the curated King of the Kill set. The burst is what fills the client's `/`
        // autocomplete, so a name in it that this server does not answer is a tile that lies.
        // With ZoneAdminCommands.CuratedKotkSet on, the reference implementation's list contributes only the names
        // this server actually dispatches — the reference's ~90 internal test names (carrytest, dummyfacing,
        // proxfake, navrecord, nina, z, 1, unk03 …) stay off the wire. the reference order is still the
        // head of the burst, so round 21's wire ordering survives for every name that remains.
        var answered = new HashSet<string>(
            ZoneCommands.RegisteredNames, StringComparer.OrdinalIgnoreCase);

        foreach (string name in referenceNames)
        {
            if (UseCollisionFilter && IsClientBuiltin(name))
            {
                continue;
            }

            if (ZoneAdminCommands.UseCuratedSet && !answered.Contains(name))
            {
                continue;
            }

            if (ZoneAdminCommands.IsPruned(name))
            {
                continue;
            }

            if (seen.Add(name))
            {
                ordered.Add(name);
            }
        }

        if (!UseServerCommands)
        {
            return ordered;
        }

        foreach (string name in ZoneCommands.RegisteredNames)
        {
            if (UseCollisionFilter && IsClientBuiltin(name))
            {
                continue;
            }

            if (ZoneAdminCommands.IsPruned(name))
            {
                continue;
            }

            if (seen.Add(name))
            {
                ordered.Add(name);
            }
        }

        // ROUND 25 — the reference's own 124, last. Everything this server IMPLEMENTS is already
        // above (the registry covers the reference's set), so in practice this tail only carries
        // names the reference had that we deliberately do not implement AND do not stub — today
        // that is nothing, and the loop is here so the burst can never fall behind the oracle if
        // a future round drops a stub. See ZoneAdminCommands.ExtraWorldCommandNames.
        foreach (string name in ZoneAdminCommands.ExtraWorldCommandNames())
        {
            if (UseCollisionFilter && IsClientBuiltin(name))
            {
                continue;
            }

            // ROUND 27: with the curated set on, the burst is exactly what the registry answers,
            // so a reference name we do not dispatch never reaches the client. (The tail is empty
            // in that configuration; it is kept so the burst cannot fall behind the oracle if
            // CuratedKotkSet is ever switched off.)
            if (ZoneAdminCommands.UseCuratedSet && !answered.Contains(name))
            {
                continue;
            }

            if (seen.Add(name))
            {
                ordered.Add(name);
            }
        }

        return ordered;
    }

    internal static bool IsClientBuiltin(string name) =>
        ClientBuiltinNames.Contains(name, StringComparer.OrdinalIgnoreCase);

    // -----------------------------------------------------------------------------------------
    // Player feedback
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>ClientUpdate.TextAlert</c> = <c>11 31 00 | String8</c>. CAPTURE-PROVEN: seven of these
    /// in the reference implementation's game gateway (<c>ops\cClientUpdatePacketIdTextAlert.txt</c>), e.g.
    /// <c>1131001500000047616d6520616c726561647920737461727465642e</c> = "Game already started.".
    /// 1087 shifted ClientUpdate subs above 0x31 down one — wave law 2.
    /// </summary>
    public static byte[] TextAlert(string message)
    {
        var w = new PacketWriter(message.Length + 16);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x31);
        w.WriteUInt8(0x00);
        w.WriteString(message);
        return w.ToArray();
    }

    /// <summary>
    /// <c>Chat.ChatText</c> = <c>06 05 00 | String8 message | u32 | bytes[4] color | u32 | bool |
    /// bool</c>. CAPTURE-PROVEN AND PACKER-PROVEN, independently:
    ///
    /// <code>
    ///   0605002100000053756e...5a3a2030   00000000 ffffff00 00000000 00 00      (54 B)
    ///   "Sun axis set to X: 45, Y: 0, Z: 0"
    /// </code>
    ///
    /// <para>
    /// That packet is in the reference implementation's login burst on all seven captured sessions
    /// (<c>ops\cPacketIdChatBase.txt</c>, t 10.052 f65 on 1118:64205), and its 14 trailing bytes
    /// split exactly along <c>ClientProtocol_1087\chat.ts:77-88</c>'s field list. the reference's colour is
    /// <c>ff ff ff 00</c> — white — and that is what this writer sends.
    /// </para>
    /// <para>
    /// This is the channel a console user is actually looking at: the console overlay draws over
    /// the TextAlert band, so a command answered only on <c>11 31 00</c> can look like it did
    /// nothing (`findings.md:7261`).
    /// </para>
    /// </summary>
    public static byte[] ChatText(string message)
    {
        var w = new PacketWriter(message.Length + 24);
        w.WriteUInt8(0x06);
        w.WriteUInt8(0x05);
        w.WriteUInt8(0x00);
        w.WriteString(message);
        w.WriteUInt32(0);                 // unknownDword1 — the reference's 00000000
        w.WriteUInt8(0xff);               // color[0]  \
        w.WriteUInt8(0xff);               // color[1]   } the reference's ff ff ff 00 (white)
        w.WriteUInt8(0xff);               // color[2]  /
        w.WriteUInt8(0x00);               // color[3]
        w.WriteUInt32(0);                 // unknownDword2 — the reference's 00000000
        w.WriteBool(false);               // unknownBoolean1
        w.WriteBool(false);               // unknownBoolean2
        return w.ToArray();
    }

    /// <summary>
    /// <b>ONE line of feedback, on ONE channel.</b> Every console command answers through here, so
    /// "the console said nothing" is always a server bug — and, since round 27, so is "the
    /// console said it twice". The channel is <c>Chat.ChatText</c>, which is what the reference
    /// answers a typed command on and the only text channel it uses at all (see
    /// <see cref="AnswerOnTextAlertToo"/>).
    /// </summary>
    public static List<byte[]> Say(string message)
    {
        var packets = new List<byte[]>(2);

        if (UseAlertAnswers)
        {
            packets.Add(TextAlert(message));
        }

        if (UseChatAnswers)
        {
            packets.Add(ChatText(message));
        }

        return packets;
    }

    /// <summary>
    /// Several lines (a <c>/help</c> or <c>/players</c> listing): a headline then one packet per
    /// line, all on <c>Chat.ChatText</c>. That is the shape of the reference's own <c>/help</c>
    /// reply on the wire — seven ChatText packets, one headline plus six name lines, and no
    /// TextAlert (<c>out\refsessions\20260821-193623\packets.log:17829-17835</c>).
    /// </summary>
    public static List<byte[]> Say(string headline, IEnumerable<string> lines)
    {
        var packets = new List<byte[]>(8);

        if (UseAlertAnswers)
        {
            packets.Add(TextAlert(headline));
        }

        if (!UseChatAnswers)
        {
            return packets;
        }

        packets.Add(ChatText(headline));

        foreach (string line in lines)
        {
            packets.Add(ChatText(line));
        }

        return packets;
    }

    /// <summary>
    /// <b>ROUND 27 - the single point that makes "say it once" true for EVERY command, including
    /// the ones whose bodies live in files this round does not own.</b>
    ///
    /// <para>
    /// Most replies are built by <see cref="Say(string)"/>, which now emits one Chat.ChatText
    /// packet. A handful are not: <c>ZoneAccounts</c> keeps its own TextAlert writer and answers
    /// <c>/whoami</c> and <c>/rename</c> with it, and <c>/d</c> raises one directly. Those lines
    /// are console replies too, so they belong on the console's channel; left on TextAlert they
    /// are drawn by a different widget, which is the same class of bug as drawing them twice.
    /// </para>
    /// <para>
    /// This walks a finished reply and rewrites any <c>ClientUpdate.TextAlert</c>
    /// (<c>11 31 00 | String8</c>) into the identical text on <c>Chat.ChatText</c>
    /// (<c>06 05 00 | String8 | ...</c>), then drops a line that is now a byte-for-byte duplicate
    /// of one already in the same reply. It touches nothing but a console reply: the ban and
    /// server-lock refusals, the kick notice and the <c>/alert</c> broadcast never pass through
    /// here. <see cref="NormaliseRepliesToChat"/> switches it off.
    /// </para>
    /// </summary>
    public static List<byte[]> OneChannel(List<byte[]> packets)
    {
        if (!UseOneChannel || packets.Count == 0)
        {
            return packets;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<byte[]>(packets.Count);

        foreach (byte[] packet in packets)
        {
            byte[] outgoing = packet;

            // 11 31 00 | u32 length | utf-8 - the shape TextAlert() writes.
            if (packet.Length >= 7 && packet[0] == 0x11 && packet[1] == 0x31 && packet[2] == 0x00)
            {
                uint length = BitConverter.ToUInt32(packet, 3);

                if (7L + length == packet.Length)
                {
                    outgoing = ChatText(
                        System.Text.Encoding.UTF8.GetString(packet, 7, (int)length));
                }
            }

            // A reply must not contain the same line twice whichever file built it.
            if (!seen.Add(Convert.ToHexString(outgoing)))
            {
                continue;
            }

            result.Add(outgoing);
        }

        return result;
    }

    /// <summary>The refusal a non-admin gets. Word-for-word the reference's
    /// (<c>commandhandler.ts:38</c>).</summary>
    public static List<byte[]> Deny(ZoneSession session, string command, PermissionLevel needed)
    {
        Interlocked.Increment(ref _refused);

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /{command} DENIED — needs {needed}, session has "
                + $"{session.PermissionLevel}");

        return Say($"You don't have access to that. (/{command} needs {needed})");
    }

    internal static void CountExecution() => Interlocked.Increment(ref _executed);

    // -----------------------------------------------------------------------------------------
    // Commands
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>/help [name]</c> (DEFAULT). <b>Also the catch-all.</b> The client collapses any command
    /// name it does not know to <c>flhash("HELP")</c> with empty arguments
    /// (`findings.md:6681`), so this is what a typo, or a command we implement but never
    /// registered, actually reaches. Listing the real command set here is the difference between
    /// "the console is broken" and "I typed it wrong".
    /// </summary>
    public static List<byte[]> Help(ZoneSession session, string[] args)
    {
        if (args.Length >= 1 && ZoneCommands.Describe(args[0]) is { } single)
        {
            return Say(single);
        }

        // ROUND 25 — PAGINATED, exactly as the reference does it, because the registry is now
        // ~150 commands and one line each floods the chat pane off the screen. The oracle session
        // (out\refsessions\20260821-193623\packets.log, 19:40:39) shows the reference answering
        //   "Commands (page 1/3, 126 total — /help <page>"
        // then SIX Chat.ChatText lines of EIGHT "/name" tokens each. Those constants —
        // perLine 8, linesPerPage 6 — are commandhandler.ts:115-117 and are reproduced here so a
        // player who has used the reference reads the same reply.
        const int PerLine = 8;
        const int LinesPerPage = 6;
        const int PerPage = PerLine * LinesPerPage;

        string[] names = ZoneCommands.NamesFor(session.PermissionLevel);
        int pageCount = Math.Max(1, (names.Length + PerPage - 1) / PerPage);

        int requested = args.Length >= 1 && int.TryParse(args[0], out int parsed) ? parsed : 1;
        int page = Math.Clamp(requested, 1, pageCount);

        var lines = new List<string>();

        for (int i = (page - 1) * PerPage; i < Math.Min(page * PerPage, names.Length); i += PerLine)
        {
            lines.Add(
                string.Join("  ", names.Skip(i).Take(PerLine).Select(name => $"/{name}")));
        }

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /help page {page}/{pageCount} -> {lines.Count} line(s), "
                + $"{names.Length} command(s) at {session.PermissionLevel}");

        return Say(
            $"Commands (page {page}/{pageCount}, {names.Length} total — /help <page>):", lines);
    }

    /// <summary><c>/heal [amount]</c> (ADMIN) — restores health and tells the client, using the
    /// same <c>ResourceEvent</c> the damage path uses so the bar actually moves.</summary>
    public static List<byte[]> Heal(ZoneSession session, string[] args)
    {
        MatchState match = session.Match;
        int before = match.Health;

        int target = args.Length >= 1 && int.TryParse(args[0], out int amount)
            ? Math.Clamp(amount, 1, ZoneMatch.FullHealth)
            : ZoneMatch.FullHealth;

        match.Health = target;
        match.Dead = false;

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /heal {before} -> {match.Health}/{ZoneMatch.FullHealth}");

        var packets = new List<byte[]>
        {
            ZoneCombatWire.ResourceEventUpdate(
                unchecked((uint)ZoneHeartbeat.ServerClockMs),
                session.Character.CharacterId,
                ZoneCombatWire.ResourceHealth,
                ZoneCombatWire.ResourceHealth,
                (uint)match.Health),
        };

        packets.AddRange(
            Say($"healed: {before} -> {match.Health} / {ZoneMatch.FullHealth}"));

        return packets;
    }

    /// <summary>
    /// <c>/god [on|off]</c> (ADMIN) — invulnerability. Enforced by two one-line guards, one in
    /// <c>ZoneCombat.ApplyDamage</c> and one in the gas branch of <c>ZoneMatch.Tick</c>, so it
    /// covers every source of damage this server has.
    /// </summary>
    public static List<byte[]> God(ZoneSession session, string[] args)
    {
        ulong id = session.Character.CharacterId;
        bool wanted = args.Length == 0
            ? !Invulnerable.Contains(id)
            : args[0] is "1" or "on" or "true" or "yes";

        if (wanted)
        {
            Invulnerable.Add(id);
        }
        else
        {
            Invulnerable.Remove(id);
        }

        Console.WriteLine($"[ADMIN] {session.Remote} /god {(wanted ? "ON" : "OFF")}");

        return Say(wanted ? "god mode ON — nothing can hurt you" : "god mode OFF");
    }

    /// <summary>The guard both damage paths call. False for everybody when the wave is off.</summary>
    public static bool IsInvulnerable(ZoneSession session) =>
        UseAdmin && Invulnerable.Count > 0 && Invulnerable.Contains(session.Character.CharacterId);

    /// <summary><c>/slay [name]</c> (ADMIN) — kills yourself, or the named player. Goes through
    /// the match's own death path so the ragdoll, kill feed and REMAIN counter all happen.</summary>
    public static List<byte[]> Slay(ZoneSession session, string[] args)
    {
        ZoneSession? victim = args.Length >= 1 ? Find(args[0]) : session;

        if (victim is null)
        {
            return Say($"no player matching \"{args[0]}\"");
        }

        if (IsInvulnerable(victim))
        {
            Invulnerable.Remove(victim.Character.CharacterId);
            Console.WriteLine("[ADMIN] /slay cleared the victim's god mode first");
        }

        victim.Match.Health = 0;
        Console.WriteLine($"[ADMIN] {session.Remote} /slay {victim.Character.Name}");
        ZoneMatchFlow.MarkDead(victim, $"/slay by {session.Character.Name}");

        return Say($"slew {victim.Character.Name}");
    }

    /// <summary><c>/time</c> (DEFAULT) — the ONE server clock, the in-game clock, and how long the
    /// process has been up. Three numbers a click-test needs and cannot otherwise read.</summary>
    public static List<byte[]> Time(ZoneSession session, string[] args)
    {
        _ = args;

        long clock = ZoneHeartbeat.ServerClockMs;
        TimeSpan up = TimeSpan.FromMilliseconds(clock);

        string line =
            $"server clock {clock} ms (up {up:hh\\:mm\\:ss}), in-game "
                + $"{TimeSpan.FromSeconds(ZoneSky.GameTimeSeconds):hh\\:mm}, "
                + $"{PlayerRegistry.Count} connected, match {SharedMatch.Phase}";

        Console.WriteLine($"[ADMIN] {session.Remote} /time: {line}");
        return Say(line);
    }

    /// <summary><c>/players</c> (MODERATOR) — the roster, one chat line each: name, address,
    /// permission, health, position, and whether the world has released them.</summary>
    public static List<byte[]> Players(ZoneSession session, string[] args)
    {
        _ = args;

        var lines = new List<string>();
        int index = 0;

        foreach (ZoneSession other in PlayerRegistry.Sessions)
        {
            lines.Add(
                $"[{index++}] {other.Character.Name} {other.Remote} {other.PermissionLevel} "
                    + $"hp {other.Match.Health}/{ZoneMatch.FullHealth}"
                    + (other.Match.Dead ? " DEAD" : string.Empty)
                    + (IsInvulnerable(other) ? " GOD" : string.Empty)
                    + $" at ({other.PlayerX:0}, {other.PlayerY:0}, {other.PlayerZ:0})"
                    + (other.WorldReleased ? " in-world" : " loading/menu"));
        }

        Console.WriteLine($"[ADMIN] {session.Remote} /players -> {lines.Count}");
        return Say($"{lines.Count} player(s) connected — see chat", lines);
    }

    /// <summary><c>/where</c> (DEFAULT) — your own position, ready to paste back into <c>/tp</c>.
    /// the reference implementation's name for this is <c>location</c>, which is registered as an alias.</summary>
    public static List<byte[]> Where(ZoneSession session, string[] args)
    {
        _ = args;

        string line = session.HasPlayerPosition
            ? $"/tp {session.PlayerX:0.##} {session.PlayerY:0.##} {session.PlayerZ:0.##}"
                + $"   (stance {session.LastStance?.ToString() ?? "?"}, "
                + $"{(session.WorldReleased ? "in-world" : "menu")})"
            : "no position yet — the client has not sent a movement update";

        Console.WriteLine($"[ADMIN] {session.Remote} /where: {line}");
        return Say(line);
    }

    /// <summary>
    /// <c>/kick &lt;name|index&gt; [reason]</c> (MODERATOR) — drops a player.
    ///
    /// <para>
    /// Two halves. The server half always runs: the victim leaves <see cref="PlayerRegistry"/>,
    /// their entities are removed from every other view, and the match forgets them. The client
    /// half is <c>CharacterSelectSessionResponse</c> (<c>0xc5 | u8 status | String8 sessionId</c>),
    /// which is what the reference's <c>kickPlayer</c> sends (<c>zoneserver.ts:7455</c>) — that
    /// opcode is in the client's registration table but appears in NO capture, so it is
    /// UNPROVEN and switched (<see cref="SendKickPacket"/>).
    /// </para>
    /// <para>
    /// Refuses to kick an admin, exactly as the reference does (<c>if (!client || client.isAdmin)
    /// return;</c>).
    /// </para>
    /// </summary>
    public static List<byte[]> Kick(ZoneSession session, string[] args)
    {
        if (args.Length < 1)
        {
            return Say("usage: /kick <name|index> [reason]   (see /players for the index)");
        }

        ZoneSession? victim = Find(args[0]);

        if (victim is null)
        {
            return Say($"no player matching \"{args[0]}\"");
        }

        if (ReferenceEquals(victim, session))
        {
            return Say("you cannot kick yourself");
        }

        if (victim.PermissionLevel >= PermissionLevel.Admin)
        {
            return Say($"{victim.Character.Name} is an admin — refused (reference parity)");
        }

        string reason = args.Length >= 2 ? string.Join(' ', args[1..]) : "kicked by an admin";

        var toVictim = new List<byte[]>
        {
            TextAlert($"You are being kicked from the server. Reason: {reason}"),
        };

        if (UseKickPacket)
        {
            toVictim.Add(CharacterSelectSessionResponse());
        }

        ZonePacketHandler.PushTo(victim, toVictim);

        Console.WriteLine(
            $"[ADMIN] {session.Remote} /kick {victim.Character.Name} ({victim.Remote}): {reason}"
                + $" — kickPacket={UseKickPacket}");

        // Server-side removal. Everything that knows about this player forgets it: the match
        // roster, every other client's view, and the session table itself. Deliberately the SAME
        // path a real disconnect takes (ZonePacketHandler.Forget off SoeServer.SessionRetired),
        // so a kick cannot leave state a disconnect would have cleaned.
        ZoneMatchFlow.MarkDead(victim, $"kicked: {reason}");
        ZoneAccounts.OnSessionRetired(victim.Remote);
        PlayerRegistry.Remove(victim.Remote);

        return Say($"kicked {victim.Character.Name}: {reason}");
    }

    /// <summary><c>CharacterSelectSessionResponse</c> — <c>0xc5</c>, no sub-opcode
    /// (<c>registrations.md:1582</c> lists sub <c>0x0000</c> with a <c>-</c> family, i.e. a bare
    /// opcode byte). Fields from <c>ClientProtocol_1087\base.ts:3074</c>: <c>uint8 status</c>,
    /// <c>string sessionId</c>. The reference sends status 0 with the client's login session id;
    /// this server has no login session string on the zone session, so it sends the reference's
    /// own default, the empty string.</summary>
    internal static byte[] CharacterSelectSessionResponse()
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0xc5);
        w.WriteUInt8(0);          // status = 0 (failure -> back to character select)
        w.WriteString(string.Empty);
        return w.ToArray();
    }

    /// <summary>Name (case-insensitive, prefix match) or a <c>/players</c> index.</summary>
    internal static ZoneSession? Find(string token)
    {
        var all = new List<ZoneSession>(PlayerRegistry.Sessions);

        if (int.TryParse(token, out int index) && index >= 0 && index < all.Count)
        {
            return all[index];
        }

        foreach (ZoneSession candidate in all)
        {
            if (string.Equals(candidate.Character.Name, token, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        foreach (ZoneSession candidate in all)
        {
            if (candidate.Character.Name.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    // -----------------------------------------------------------------------------------------
    // Live smoke: H1Z1_CONSOLE_SMOKE
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>H1Z1_CONSOLE_SMOKE="where;give 2088;startmatch 20;players"</c> — semicolon separated.
    ///
    /// <para>
    /// <b>Why this exists.</b> A bot is not the 1087 client: it has no console, so it can never
    /// type. But the half this server owns — parse the <c>09 42 00</c> body, look up the flhash,
    /// check the permission, run the command, put the answer on the wire — is exactly the half a
    /// bot CAN exercise, if something hands it the bytes the client would have sent. This does
    /// that: it builds the real inbound payload with <see cref="ExecuteCommandBytes"/> and feeds
    /// it to the real <see cref="ZoneCommands.ExecuteCommand"/>, on a live session, over a live
    /// socket. What it does NOT prove is the client's own encoder, and no bot ever will.
    /// </para>
    /// <para>
    /// Fires ONCE per session, on the first position update after the world releases — the same
    /// gate every in-world check uses (law 7).
    /// </para>
    /// </summary>
    private static readonly string[] SmokeCommands =
        (Environment.GetEnvironmentVariable("H1Z1_CONSOLE_SMOKE") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static readonly HashSet<ulong> SmokeDone = [];

    public static List<byte[]> SmokeOnPositionUpdate(ZoneSession session)
    {
        // ROUND 23: the same trick, for the sixteen c2s telemetry opcodes. A bot cannot send them
        // either, so the smoke feeds the CAPTURED bytes through the real routing on a live socket.
        // Costs nothing unless H1Z1_TELEMETRY_SMOKE is set. See ZoneClientTelemetry.
        var replies = new List<byte[]>(ZoneClientTelemetry.SmokeOnPositionUpdate(session));

        // ROUND 35 (r35-parachute): the same trick, for the two UIEvents a bot cannot send —
        // InventoryWindow open then close — so the grant/revoke ledger the drop depends on can be
        // read off a live wire. FIRST, so the kotkdrop below lands on a session that has already
        // opened and closed the panel, which is exactly the 19:53 click-test. Costs nothing unless
        // H1Z1_ACCESS_SMOKE is set. See ZoneDropAccess.SmokeOnPositionUpdate.
        replies.AddRange(ZoneDropAccess.SmokeOnPositionUpdate(session));

        // ROUND 34 (r34-parachute): the same trick again, for the one packet a bot can never
        // send — the client's 89 19 AutoMount echo that boards a deployed canopy. Costs nothing
        // unless H1Z1_CHUTE_SMOKE is set. See ZoneChute.SmokeOnPositionUpdate.
        replies.AddRange(ZoneChute.SmokeOnPositionUpdate(session));

        if (SmokeCommands.Length == 0 || !session.WorldReleased)
        {
            return replies;
        }

        if (!SmokeDone.Add(session.Character.CharacterId))
        {
            return replies;
        }


        Console.WriteLine(
            $"[ADMIN] SMOKE {session.Remote}: replaying {SmokeCommands.Length} typed command(s) "
                + $"through the real ExecuteCommand path at {session.PermissionLevel}");

        foreach (string line in SmokeCommands)
        {
            int space = line.IndexOf(' ');
            string name = (space < 0 ? line : line[..space]).ToUpperInvariant();
            string arguments = space < 0 ? string.Empty : line[(space + 1)..];

            byte[] payload = ExecuteCommandBytes(name, arguments);

            Console.WriteLine(
                $"[ADMIN] SMOKE -> \"{line}\"  wire={Convert.ToHexString(payload)}");

            List<byte[]> answer = ZoneCommands.ExecuteCommand(session, payload);

            Console.WriteLine(
                $"[ADMIN] SMOKE <- {answer.Count} packet(s)"
                    + (answer.Count == 0
                        ? "  ⚠️ NOTHING — this command answers the player with silence"
                        : $"  first opcode 0x{answer[0][0]:x2}"));

            replies.AddRange(answer);
        }

        return replies;
    }

    // -----------------------------------------------------------------------------------------
    // Boot self-check
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The lines a click-test log is read for. Called once from <c>Program.cs</c>.
    /// </summary>
    public static void SelfCheck()
    {
        IReadOnlyList<string> names = WorldCommandNames(ZoneMenuReplies.WorldCommands);
        var unregistered = new List<string>();
        int alreadyReference = 0;

        foreach (string command in ZoneCommands.RegisteredNames)
        {
            if (!names.Contains(command, StringComparer.OrdinalIgnoreCase))
            {
                unregistered.Add(command);
            }

            if (ZoneMenuReplies.WorldCommands.Contains(command, StringComparer.OrdinalIgnoreCase))
            {
                alreadyReference++;
            }
        }

        int wireKept = 0;

        foreach (string name in ZoneMenuReplies.WorldCommands)
        {
            if (!UseCollisionFilter || !IsClientBuiltin(name))
            {
                wireKept++;
            }
        }

        Console.WriteLine(
            $"[ADMIN] self-check: enabled={Enabled} serverCommands={RegisterServerCommands} "
                + $"collisionFilter={SkipClientBuiltinNames} localAdmin={LocalPlayersAreAdmin} "
                + $"chatAnswers={AnswerOnChatToo} kickPacket={SendKickPacket}");

        Console.WriteLine(
            "[ADMIN] console replies go out on "
                + (UseAlertAnswers && UseChatAnswers
                    ? "BOTH Chat.ChatText (06 05 00) AND ClientUpdate.TextAlert (11 31 00) - "
                        + "the client draws both into the console pane, so EVERY LINE WILL PRINT "
                        + "TWICE. Set AnswerOnTextAlertToo=false."
                    : UseChatAnswers
                        ? "Chat.ChatText (06 05 00) ONLY - one line per reply, which is the "
                            + "channel and the count the reference session shows (7 ChatText for "
                            + "its /help, 0 TextAlert in 26,083 lines)."
                        : "ClientUpdate.TextAlert (11 31 00) only."));

        int referenceKept = 0;

        foreach (string name in ZoneMenuReplies.WorldCommands)
        {
            if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                referenceKept++;
            }
        }

        Console.WriteLine(
            $"[ADMIN] AddWorldCommand set: {names.Count} name(s) — the CURATED King of the Kill "
                + $"set (round 27). {referenceKept} of the reference implementation's "
                + $"{ZoneMenuReplies.WorldCommands.Length} KOTK names + "
                + $"{names.Count - referenceKept} of this server's own. "
                + $"Client built-ins [{string.Join(", ", ClientBuiltinNames)}] "
                + $"{(SkipClientBuiltinNames
                    ? "REMOVED — expect ZERO refusal lines in the client's AdminCommands.log"
                    : "KEPT — expect one AdminCommands.log refusal per name it owns")}");

        Console.WriteLine(
            $"[ADMIN] every one of those {names.Count} dispatches to a handler: burst == registry "
                + $"== /help ({ZoneCommands.CommandCount} registered, "
                + $"{referenceKept - wireKept} of the reference's un-answered test names and "
                + $"{ZoneCommands.PrunedNames.Count} Just Survive names left off). "
                + $"Switches: curatedSet={ZoneAdminCommands.CuratedKotkSet} "
                + $"justSurvive={ZoneAdminCommands.RegisterJustSurviveCommands}");

        Console.WriteLine(
            $"[ADMIN] {ZoneCommands.CommandCount} command(s) registered: "
                + string.Join(", ", ZoneCommands.RegisteredNames));

        if (ZoneCommands.PrunedNames.Count > 0)
        {
            Console.WriteLine(
                $"[ADMIN] {ZoneCommands.PrunedNames.Count} Just Survive command(s) NOT registered "
                    + "(bodies kept in ZoneAdminCommands.cs, "
                    + "RegisterJustSurviveCommands=true restores them, except the "
                    + $"{ZoneAdminCommands.WeatherToyNames.Length} weather toys which also need "
                    + "PruneWeatherToys=false): "
                    + string.Join(", ", ZoneCommands.PrunedNames));

            Console.WriteLine(
                $"[SKY] PruneWeatherToys={ZoneAdminCommands.PruneWeatherToys} — "
                    + $"{ZoneAdminCommands.WeatherToyNames.Length} survival weather command(s) off "
                    + "the registry, the AddWorldCommand burst and /help ("
                    + string.Join(", ", ZoneAdminCommands.WeatherToyNames)
                    + "). Bodies still compiled and still self-tested; the sky is set once at "
                    + "login by ZoneSky and nothing on the console can move it.");
        }

        ZoneAdminCommands.SelfCheck(names);

        if (unregistered.Count > 0)
        {
            Console.WriteLine(
                $"[ADMIN] ⚠️ {unregistered.Count} command(s) the client will NOT be able to type "
                    + $"(no AddWorldCommand): {string.Join(", ", unregistered)}");
        }

        // flhash("HELP") is the value the client sends for ANY name it does not know. If our
        // registry does not answer it, an unknown command is silence.
        uint helpHash = ZoneCommands.Flhash("HELP");
        Console.WriteLine(
            $"[ADMIN] flhash(\"HELP\")={helpHash} (reference: 3575372649) — "
                + $"{(helpHash == 3575372649 ? "MATCH" : "⚠️ MISMATCH, the hash port has drifted")}"
                + $"; /help handler present={ZoneCommands.Handles(helpHash)}");

        Console.WriteLine(
            $"[ADMIN] admins: {AdminsEnvironmentVariable}="
                + $"{(EnvironmentAdmins.Count == 0 ? "(unset)" : string.Join(",", EnvironmentAdmins.Keys))}"
                + $", account AdminLevel rows honoured, local addresses "
                + $"{(LocalPlayersAreAdmin ? "GRANTED Dev" : "granted nothing")}");

        Console.WriteLine(
            "[ADMIN] the console itself is opened CLIENT-SIDE by the F8 in-memory patch watcher. "
                + "deploy\\start-z1.ps1 starts it for you; if you launched the server another way, "
                + "run Start-Console.ps1 and leave it open, then "
                + "press F8 in game. No server packet can open it (findings.md:6588-6657).");

        ReportClientCommandConflicts();
    }

    /// <summary>Where the client writes its own logs, for
    /// <see cref="ReportClientCommandConflicts"/>. <c>deploy\start-z1.ps1</c> sets it to
    /// <c>client/Logs</c>.</summary>
    internal const string ClientLogsDirectoryVariable = "H1Z1_CLIENT_LOGS";

    /// <summary>
    /// <b>The collision oracle, read straight from the client.</b> The 1087 client writes one line
    /// of <c>AdminCommands.log</c> for every <c>AddWorldCommand</c> name that collides with one of
    /// its own built-ins ("Server sent __sendworldcommand (x) that conflicts with a local
    /// command"), and that name then emits NO packet when typed. So the file IS the answer to
    /// "which of our 185 names can the player actually use", and it costs one read to say so at
    /// boot instead of after the next click-test.
    ///
    /// <para>
    /// Strictly read-only, best effort, and never fatal: the file belongs to the client, it is
    /// written by a different process, and on a server that is not on the player's machine it will
    /// not exist at all. Lines seen here are from the PREVIOUS client run — the client truncates
    /// it when it starts — which is exactly the point: they tell you what the last session
    /// refused, before you spend another one.
    /// </para>
    /// </summary>
    internal static void ReportClientCommandConflicts()
    {
        if (!UseAdmin)
        {
            return;
        }

        string? directory = Environment.GetEnvironmentVariable(ClientLogsDirectoryVariable);

        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        string path = Path.Combine(directory, "AdminCommands.log");

        try
        {
            if (!File.Exists(path))
            {
                Console.WriteLine(
                    $"[ADMIN] client AdminCommands.log not found at {path} — no collision history "
                        + "to read (fine if the client has not run yet).");
                return;
            }

            string[] lines = File.ReadAllLines(path);
            var conflicts = new List<string>();

            foreach (string line in lines)
            {
                int open = line.IndexOf("__sendworldcommand (", StringComparison.OrdinalIgnoreCase);

                if (open < 0)
                {
                    continue;
                }

                int start = open + "__sendworldcommand (".Length;
                int close = line.IndexOf(')', start);

                if (close > start)
                {
                    conflicts.Add(line[start..close]);
                }
            }

            if (conflicts.Count == 0)
            {
                Console.WriteLine(
                    $"[ADMIN] client AdminCommands.log ({lines.Length} line(s)) records NO command "
                        + "collisions from the previous client run — every registered name was "
                        + "accepted.");
                return;
            }

            var stillRegistered = new List<string>();

            foreach (string name in conflicts)
            {
                if (ZoneCommands.RegisteredNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                    || ZoneMenuReplies.WorldCommands.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsClientBuiltin(name))
                    {
                        stillRegistered.Add(name);
                    }
                }
            }

            Console.WriteLine(
                $"[ADMIN] client AdminCommands.log: the PREVIOUS client run refused "
                    + $"{conflicts.Count} name(s) as colliding with its own built-ins — "
                    + $"{string.Join(", ", conflicts)}.");

            if (stillRegistered.Count > 0)
            {
                Console.WriteLine(
                    $"[ADMIN] ⚠️ {stillRegistered.Count} of those are STILL in this boot's "
                        + $"AddWorldCommand set and will be un-typeable: "
                        + $"{string.Join(", ", stillRegistered)} — rename them or add them to "
                        + "ZoneAdmin.ClientBuiltinNames.");
            }
        }
        catch (Exception e)
        {
            Console.WriteLine($"[ADMIN] could not read {path}: {e.Message}");
        }
    }

    // -----------------------------------------------------------------------------------------
    // --selftest-console
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Offline, in-process proof of the whole console path: the hash the client sends, the
    /// dispatcher, the permission gate, the reply channels' bytes, and the AddWorldCommand set.
    /// </summary>
    public static bool SelfTest()
    {
        int checks = 0;
        int failures = 0;

        void Check(bool condition, string what)
        {
            checks++;
            if (condition)
            {
                Console.WriteLine($"[selftest-console] ok   {what}");
            }
            else
            {
                failures++;
                Console.WriteLine($"[selftest-console] FAIL {what}");
            }
        }

        // ---- 1. flhash, against the one value measured off the real client -------------------
        Check(ZoneCommands.Flhash("HELP") == 3575372649,
            $"flhash(\"HELP\") == 3575372649 (got {ZoneCommands.Flhash("HELP")}) — the only "
                + "client-measured hash we have (findings.md:6681)");

        Check(ZoneCommands.Flhash("STARTMATCH") == ZoneCommands.Flhash("startmatch".ToUpperInvariant()),
            "the registry hashes upper-cased names, as commandhandler.ts:48 does");

        // ---- 2. every registered command is typeable -----------------------------------------
        IReadOnlyList<string> world = WorldCommandNames(ZoneMenuReplies.WorldCommands);

        foreach (string command in ZoneCommands.RegisteredNames)
        {
            Check(world.Contains(command, StringComparer.OrdinalIgnoreCase),
                $"\"{command}\" is in the AddWorldCommand set (else the client sends HELP instead)");
        }

        Check(!world.Contains("respawn", StringComparer.OrdinalIgnoreCase),
            "\"respawn\" is NOT registered — the client refuses it (AdminCommands.log 19:42:32)");
        Check(!world.Contains("vehicle", StringComparer.OrdinalIgnoreCase),
            "\"vehicle\" is NOT registered — the client refuses it (findings.md:6997)");

        // ROUND 23 — the rename. `god` is the third client built-in, proven by the ENTIRE
        // AdminCommands.log of the 2026-08-20 21:16 click session.
        Check(!world.Contains("god", StringComparer.OrdinalIgnoreCase),
            "\"god\" is NOT registered — the client refuses it (AdminCommands.log 21:16:24)");
        Check(ZoneCommands.RegisteredNames.Contains("godmode", StringComparer.OrdinalIgnoreCase),
            "\"godmode\" replaced it and IS registered");
        Check(world.Contains("godmode", StringComparer.OrdinalIgnoreCase),
            "\"godmode\" is in the AddWorldCommand set, so the player can type it");
        Check(!ZoneCommands.RegisteredNames.Contains("god", StringComparer.OrdinalIgnoreCase),
            "nothing registers the bare name \"god\" any more");

        foreach (string builtin in ClientBuiltinNames)
        {
            Check(!world.Contains(builtin, StringComparer.OrdinalIgnoreCase),
                $"client built-in \"{builtin}\" is filtered out of the burst");
        }
        // ROUND 27 — THE CURATED KING OF THE KILL SET. Two properties, and they are the whole
        // deliverable: the burst is EXACTLY the registry (no name the client is told about is a
        // dead tile), and no Just Survive name appears anywhere the player can see.
        var curated = new HashSet<string>(
            ZoneCommands.RegisteredNames, StringComparer.OrdinalIgnoreCase);
        var burst = new HashSet<string>(world, StringComparer.OrdinalIgnoreCase);

        Check(burst.Count == world.Count,
            $"the AddWorldCommand burst has no duplicate name ({world.Count} sent, "
                + $"{burst.Count} distinct)");

        List<string> pushedButDead = [.. burst.Where(name => !curated.Contains(name))];
        Check(pushedButDead.Count == 0,
            $"every name in the burst dispatches — nothing is pushed that has no handler "
                + $"({(pushedButDead.Count == 0 ? "none" : string.Join(", ", pushedButDead))})");

        List<string> answeredButHidden =
            [.. curated.Where(name => !burst.Contains(name) && !IsClientBuiltin(name))];
        Check(answeredButHidden.Count == 0,
            $"every registered command is in the burst — nothing this server answers is hidden "
                + $"({(answeredButHidden.Count == 0
                    ? "none"
                    : string.Join(", ", answeredButHidden))})");

        Check(burst.Count == curated.Count,
            $"burst == curated set, both directions ({burst.Count} vs {curated.Count})");

        // No Just Survive name reaches the wire, the registry, or any /help page.
        foreach ((string name, string group, _) in ZoneAdminCommands.JustSurviveNames)
        {
            Check(!burst.Contains(name),
                $"Just Survive name \"{name}\" ({group}) is NOT in the AddWorldCommand burst");
            Check(!curated.Contains(name),
                $"Just Survive name \"{name}\" is NOT registered");
        }

        foreach (PermissionLevel level in
            new[] { PermissionLevel.Default, PermissionLevel.Moderator, PermissionLevel.Admin,
                PermissionLevel.Dev })
        {
            string[] listed = ZoneCommands.NamesFor(level);
            Check(!listed.Any(ZoneAdminCommands.IsJustSurvive),
                $"/help at {level} lists no Just Survive command ({listed.Length} names)");
            Check(listed.All(name => burst.Contains(name)),
                $"every name /help offers a {level} session is typeable (in the burst)");
        }

        Check(world.Count < 234,
            $"the burst is smaller than round 25's 234 names (now {world.Count}) — the user's "
                + "\"too many commands\"");

        // the reference implementation's KOTK server is the naming spec: the names of the reference's that this server answers
        // must all still be there.
        //
        // ROUND 33 (r33-console, item 1) — THE WIRE-ORDER ASSERTION IS GONE, deliberately.
        // Round 21 asserted "the reference implementation's wire ORDER still leads the burst". The 2026-08-22
        // ADMIN capture decodes BOTH of the reference's gateway sessions and they carry the SAME 178 names in
        // DIFFERENT permutations (1118:62892 opens `help clothingtest savevehicles weapondef …`,
        // 1119:53544 opens `clothingtest savevehicles weapondef help …` —
        // ops\cCommandPacketIdAddWorldCommand.txt, 178+178 rows). He is iterating a hash table
        // whose bucket order differs per process, so the reference order is not a property of the reference server and
        // an assertion that reproduces it proves nothing — it only froze OUR burst against a coin
        // flip, and would have failed the moment the list was refreshed to the reference's 178. What DOES
        // matter (the client only forwards a name it has been told) is asserted above and below.
        List<string> referenceAnswered =
            [.. ZoneMenuReplies.WorldCommands
                .Where(name => curated.Contains(name) && !IsClientBuiltin(name))];
        Check(referenceAnswered.Count > 60,
            $"{referenceAnswered.Count} of the reference implementation's {ZoneMenuReplies.WorldCommands.Length} KOTK "
                + "names survive the prune");
        Check(referenceAnswered.All(burst.Contains),
            "every reference implementation name this server answers is still pushed");

        // ROUND 33 — the oracle itself. The list we measure parity against must BE the reference's current
        // capture set: 178 distinct names, the six 08-22 additions present, nothing dropped.
        Check(ZoneMenuReplies.WorldCommands178.Length == 178,
            $"the reference implementation's 2026-08-22 AddWorldCommand oracle is 178 names "
                + $"(got {ZoneMenuReplies.WorldCommands178.Length})");
        Check(ZoneMenuReplies.WorldCommands178.Distinct(StringComparer.Ordinal).Count() == 178,
            "all 178 oracle names are distinct, as they are on the reference wire");
        Check(ZoneMenuReplies.WorldCommands172.Length == 172,
            "the 2026-08-21 row is still 172 names (the OFF row of CapturedCommandList178)");

        string[] added2260822 =
            ["clothingtest", "emotelist", "e", "emoteplay", "emote", "fists"];

        foreach (string name in added2260822)
        {
            Check(ZoneMenuReplies.WorldCommands178.Contains(name, StringComparer.Ordinal),
                $"08-22 addition \"{name}\" is in the 178-name oracle");
        }

        Check(ZoneMenuReplies.WorldCommands172.All(
                name => ZoneMenuReplies.WorldCommands178.Contains(name, StringComparer.Ordinal)),
            "the 178 is a superset of the 172 — he dropped nothing between the two captures");
        Check(ZoneMenuReplies.WorldCommands178
                .Except(ZoneMenuReplies.WorldCommands172, StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .SequenceEqual(
                    added2260822.OrderBy(n => n, StringComparer.Ordinal), StringComparer.Ordinal),
            "the 178 - 172 difference is EXACTLY those six names, nothing else");
        Check(ReferenceEquals(
                ZoneMenuReplies.WorldCommands,
                ZoneMenuReplies.CapturedCommandList178
                    ? ZoneMenuReplies.WorldCommands178
                    : ZoneMenuReplies.WorldCommands172),
            $"the burst is built from the {ZoneMenuReplies.WorldCommands.Length}-name row "
                + $"(CapturedCommandList178={ZoneMenuReplies.CapturedCommandList178})");

        // ---- 3. the two reply channels, byte for byte ----------------------------------------
        byte[] alert = TextAlert("Game already started.");
        Check(Convert.ToHexString(alert).Equals(
                "1131001500000047616D6520616C726561647920737461727465642E",
                StringComparison.OrdinalIgnoreCase),
            "TextAlert(\"Game already started.\") reproduces the reference implementation's 28 captured bytes");

        byte[] chat = ChatText("Sun axis set to X: 45, Y: 0, Z: 0");
        Check(Convert.ToHexString(chat).Equals(
                "0605002100000053756E20617869732073657420746F20583A2034352C20593A20302C205A3A20"
                    + "3000000000FFFFFF00000000000000",
                StringComparison.OrdinalIgnoreCase),
            "ChatText(sun axis) reproduces the reference implementation's 54 captured bytes exactly");

        // ROUND 33 (r33-console) — the four packets the 2026-08-22 ADMIN capture proved the reference's
        // server sends and ours did not, each rebuilt and compared against the captured hex.
        // See ZoneConsoleParity.Verify.
        foreach ((bool ok, string what) in ZoneConsoleParity.Verify())
        {
            Check(ok, what);
        }

        byte[] kick = CharacterSelectSessionResponse();
        Check(kick.Length == 6 && kick[0] == 0xc5 && kick[1] == 0,
            $"CharacterSelectSessionResponse is 6 B, 0xc5 status=0 (got {kick.Length} B)");

        // ---- 4. the dispatcher, driven with the bytes the client sends ------------------------
        ZoneSession session = ZoneCommands.SelfTestSession(PermissionLevel.Dev);

        List<byte[]> reply = ZoneCommands.ExecuteCommand(session, ExecuteCommandBytes("WHERE", ""));
        Check(reply.Count >= 1 && reply[0][0] == 0x06 && reply[0][1] == 0x05,
            "a well-formed ExecuteCommand for /where is answered on Chat.ChatText");

        List<byte[]> helpReply =
            ZoneCommands.ExecuteCommand(session, ExecuteCommandBytes("HELP", ""));
        Check(helpReply.Count > 2,
            $"/help answers with the command list ({helpReply.Count} packets)");

        // ---- 5. the permission gate -----------------------------------------------------------
        ZoneSession plain = ZoneCommands.SelfTestSession(PermissionLevel.Default);
        long refusedBefore = _refused;
        List<byte[]> denied =
            ZoneCommands.ExecuteCommand(plain, ExecuteCommandBytes("STARTMATCH", ""));

        Check(_refused == refusedBefore + 1, "a Default session is refused /startmatch");
        Check(denied.Count == 1 && denied[0][0] == 0x06 && denied[0][1] == 0x05,
            "the refusal is ONE line of TEXT the player can read, not silence and not twice");
        Check(SharedMatch.Phase == MatchPhase.Idle,
            "the refused /startmatch did NOT touch the match state machine");

        // ---- 6. locality -----------------------------------------------------------------------
        Check(IsLocal(new IPEndPoint(IPAddress.Loopback, 1)), "127.0.0.1 is local");
        Check(IsLocal(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 1)), "192.168.1.50 is local");
        Check(IsLocal(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 1)), "10.0.0.7 is local");
        Check(!IsLocal(new IPEndPoint(IPAddress.Parse("203.0.113.42"), 1)),
            "203.0.113.42 (TEST-NET public address) is NOT local");

        // ---- 7. god mode ------------------------------------------------------------------------
        Check(!IsInvulnerable(session), "god mode starts off");
        God(session, ["on"]);
        Check(IsInvulnerable(session), "/god on makes the session invulnerable");
        God(session, ["off"]);
        Check(!IsInvulnerable(session), "/god off clears it");

        // ---- 8. heal ----------------------------------------------------------------------------
        session.Match.Health = 100;
        session.Match.Dead = true;
        Heal(session, []);
        Check(session.Match.Health == ZoneMatch.FullHealth && !session.Match.Dead,
            "/heal restores full health and clears the dead flag");

        // ---- 9. ROUND 23: the sixteen c2s opcodes, driven through the REAL routing --------------
        // HandleZonePacketForTest goes in at HandleTunnelled on channel 0, exactly where a real
        // tunnelled packet arrives, so this proves the registration lines in ZonePacketHandler and
        // not just the handlers. Every packet below is the hex the retail client actually sent in
        // the 2026-08-20 21:16 session (click-log-report.md, "UNHANDLED c2s OPCODES").
        ZoneSession telemetry = ZoneCommands.SelfTestSession(PermissionLevel.Dev);

        // Point the ClientLog store at a scratch directory before the first 0x48 — the real one is
        // research/clientlogs and a self-test has no business writing into a player's evidence.
        string logRoot = Path.Combine(
            Path.GetTempPath(), "h1z1-selftest-clientlogs", DateTime.Now.ToString("HHmmssfff"));
        Environment.SetEnvironmentVariable(
            ZoneClientTelemetry.ClientLogDirectoryVariable, logRoot);

        // ONE list, shared with the live smoke (ZoneClientTelemetry.CapturedPackets), so the
        // offline test and the on-the-wire replay can never drift apart. Two of the sixteen carry
        // a real reply: 0x42/0x0001 (DefinitionsResponse) and 0x09/0x0016 (the echo).
        long recordedBefore = ZoneClientTelemetry.Recorded + ZoneClientTelemetry.Answered;

        foreach ((string hex, string what) in ZoneClientTelemetry.CapturedPackets)
        {
            bool expectReply = hex.StartsWith("4201", StringComparison.OrdinalIgnoreCase)
                || hex.StartsWith("0916", StringComparison.OrdinalIgnoreCase);

            List<byte[]> answer =
                ZonePacketHandler.HandleZonePacketForTest(telemetry, Convert.FromHexString(hex));

            Check(expectReply ? answer.Count == 1 : answer.Count == 0,
                $"{what} routes to ZoneClientTelemetry and "
                    + (expectReply ? "is ANSWERED" : "is recorded with no reply")
                    + $" (got {answer.Count} packet(s))");
        }

        Check(ZoneClientTelemetry.Recorded + ZoneClientTelemetry.Answered
                >= recordedBefore + ZoneClientTelemetry.CapturedPackets.Length,
            $"all {ZoneClientTelemetry.CapturedPackets.Length} captured packets were accounted "
                + "for, none silently dropped");

        // The smoke list's ClientLog packet must actually round-trip its BODY. A wrong u32 length
        // in that hex parses as "unreadable message" and stores an EMPTY file — which is exactly
        // what the first live smoke produced, and it looked like success in the log line.
        string smoked = Path.Combine(
            ZoneClientTelemetry.SessionDirectory(telemetry), "ClientStartTime.log");
        Check(File.Exists(smoked) && File.ReadAllText(smoked).Contains("live-smoke"),
            "the smoke list's ClientLog body round-trips (a bad length would store an empty file)");

        // ROUND 33 (r33-console, items 3+4) — the two new c2s opcodes, through the SAME real
        // routing, with the reference implementation's captured hex.
        //
        //   82 09 00                 Voice, packets_1119_53544 frame 33693 (16:50:11.657)
        //   94 00 00 <u64 charid>    ProfileStats.GetPlayerProfileStats, 5x per session
        //
        // The voice one asserts the reply BYTES arrive out of the live dispatcher, not just out of
        // the builder; the 0x94 one asserts that silence is still silence AND that it no longer
        // lands in the session's UnhandledC2s ledger, which is what printed the false alarm.
        List<byte[]> voiceRouted =
            ZonePacketHandler.HandleZonePacketForTest(telemetry, Convert.FromHexString("820900"));

        Check(voiceRouted.Count == 1
                && voiceRouted[0].Length == 28
                && voiceRouted[0][0] == 0x82
                && voiceRouted[0][1] == 0x0b,
            $"c2s 82 09 00 routes through the real dispatcher to one 28-byte 82 0b reply "
                + $"(got {voiceRouted.Count} packet(s), "
                + $"{(voiceRouted.Count > 0 ? voiceRouted[0].Length : 0)} B)");

        Check(voiceRouted.Count == 1
                && Convert.ToHexString(voiceRouted[0]).Equals(
                    "820B" + Convert.ToHexString(
                        BitConverter.GetBytes(telemetry.Character.CharacterId))
                        + "0500000068656C6C6F0500000068656C6C6F",
                    StringComparison.OrdinalIgnoreCase),
            "the routed voice reply carries THIS session's guid and the reference's two \"hello\" strings");

        Check(!telemetry.UnhandledC2s.ContainsKey("opcode=0x82"),
            "0x82 Voice is no longer logged UNHANDLED (it is answered)");

        List<byte[]> profileStats = ZonePacketHandler.HandleZonePacketForTest(
            telemetry, Convert.FromHexString("9400004c0d4b23321b488f"));

        Check(profileStats.Count == 0,
            $"c2s 94 00 00 ProfileStats is still answered with SILENCE, as the reference server does "
                + $"(got {profileStats.Count} packet(s))");

        Check(!telemetry.UnhandledC2s.ContainsKey("opcode=0x94"),
            "0x94 ProfileStats no longer lands in the UNHANDLED ledger — the wire is unchanged, "
                + "the false alarm in every click-test log is gone");

        // 0x09/0x0015 PlayerSelect is the inventory agent's this round — this file must NOT eat it.
        Check(!ZoneClientTelemetry.TryHandleCommandSub(
                telemetry, 0x0015, Convert.FromHexString("091500"), out _),
            "0x09/0x0015 PlayerSelect is left for the inventory-slots agent");

        // The two real replies, byte for byte.
        byte[] definitions = ZoneClientTelemetry.LobbyDefinitionsResponse();
        Check(Convert.ToHexString(definitions).Equals(
                "4202000400000000000000", StringComparison.OrdinalIgnoreCase),
            "LobbyGameDefinition.DefinitionsResponse is 42 02 00 | len 4 | empty string "
                + $"(got {Convert.ToHexString(definitions).ToLowerInvariant()})");

        List<byte[]> echo = [];
        ZoneClientTelemetry.TryHandleCommandSub(
            telemetry, 0x0016, Convert.FromHexString("091600"), out echo);
        Check(echo.Count == 1 && Convert.ToHexString(echo[0]).Equals(
                "091600", StringComparison.OrdinalIgnoreCase),
            "FreeInteractionNpc is echoed back as 09 16 00, as zonepackethandlers.ts:849 does");

        // Water state, because it is the only telemetry sub that keeps state.
        ZoneClientTelemetry.TryHandleCommandSub(
            telemetry, 0x004c, Convert.FromHexString("094c00"), out _);
        Check(ZoneClientTelemetry.IsInWater(telemetry), "SetInWater marks the character in water");
        ZoneClientTelemetry.TryHandleCommandSub(
            telemetry, 0x004d, Convert.FromHexString("094d00"), out _);
        Check(!ZoneClientTelemetry.IsInWater(telemetry), "ClearInWater clears it");

        // ClientLog (0x48) — the 17 KB/session of first-party diagnostics round 22 discarded. This
        // is the ONE opcode in the family where this server deliberately does more than the
        // reference: it persists the body instead of debug-printing it.
        var clientLog = new PacketWriter(64);
        clientLog.WriteUInt8(0x48);
        clientLog.WriteString("ClientStartTime.log");
        clientLog.WriteString("selftest upload line");
        List<byte[]> logAnswer =
            ZonePacketHandler.HandleZonePacketForTest(telemetry, clientLog.ToArray());

        Check(logAnswer.Count == 0, "0x48 ClientLog is stored, not answered");

        string stored = Path.Combine(
            ZoneClientTelemetry.SessionDirectory(telemetry), "ClientStartTime.log");
        Check(File.Exists(stored) && File.ReadAllText(stored).Contains("selftest upload line"),
            $"the uploaded body landed on disk at {stored} instead of being discarded");

        // ---- 10. ROUND 25: THE ORACLE. Every name the reference registered is typeable here, and
        //          every one of them is DISPATCHED through the real 09 42 00 parse path.
        ZoneAdminCommands.ResetForTest();

        Check(ZoneAdminCommands.ReferenceWorldCommands.Length == 124,
            "the oracle's AddWorldCommand set is 124 names "
                + $"(got {ZoneAdminCommands.ReferenceWorldCommands.Length}) — "
                + "out\\refsessions\\20260821-193623\\packets.log");

        Check(ZoneAdminCommands.ReferenceWorldCommands.Distinct(StringComparer.Ordinal).Count()
                == ZoneAdminCommands.ReferenceWorldCommands.Length,
            "the reference sent no name twice");

        Check(ZoneAdminCommands.ReferenceWorldCommands[0] == "help",
            "the reference pushes \"help\" FIRST (zonepackethandlers.ts:701)");

        foreach (string builtin in new[] { "vehicle", "respawn", "!!h1custom!!" })
        {
            Check(!ZoneAdminCommands.ReferenceWorldCommands.Contains(builtin, StringComparer.Ordinal),
                $"the reference itself skips \"{builtin}\" on 1087 — so must we");
        }

        (int answered, int pushedCount, int missing, List<string> missingNames) =
            ZoneAdminCommands.ReferenceDiff(world);

        // ROUND 27. Round 25's rule was "every reference name is typeable here". That is no
        // longer the goal — the reference is h1emu, which serves Just Survive too, and the user
        // asked for a King of the Kill console. The rule now: every reference name we withhold is
        // withheld ON PURPOSE, and the purpose is written down in
        // ZoneAdminCommands.JustSurviveNames (or it is the plugin-only `testPlugin`, which is in
        // no reference implementation file at all).
        List<string> unexplained =
            [.. missingNames.Where(n => n != "testPlugin" && !ZoneAdminCommands.IsJustSurvive(n))];

        Check(unexplained.Count == 0,
            $"every reference name this server withholds is named in JustSurviveNames or is the "
                + $"plugin-only \"testPlugin\" — nothing is missing by accident (unexplained: "
                + $"{(unexplained.Count == 0 ? "none" : string.Join(", ", unexplained))})");
        Check(missing > 1 && missingNames.Contains("testPlugin"),
            $"the reference's Just Survive half is withheld ({missing} of "
                + $"{ZoneAdminCommands.ReferenceWorldCommands.Length}, testPlugin among them)");
        Check(answered >= 80,
            $"this server still ANSWERS {answered} of the reference's 124 names "
                + $"({pushedCount} pushed)");

        // Round 25's real behaviour is not collateral damage: the KOTK half of the reference's
        // registry is untouched by the prune.
        foreach (string kept in new[]
        {
            "suicide", "stats", "combatlog", "emote", "emotelist", "changemodel", "getinventory",
            "findloot", "respawnloot", "spawn", "sv", "testkit", "listinfo", "listpermissions",
            "reloadconfig", "globalalert", "enablesave", "respawnvehicles",
        })
        {
            Check(burst.Contains(kept),
                $"round 25's KOTK command \"{kept}\" survives the round-27 prune");
        }

        // Drive every single one through the dispatcher with the bytes the client sends. This is
        // the regression that matters: a registered name whose handler throws is worse than a
        // missing one, because it kills the datagram that carried it.
        ZoneSession oracle = ZoneCommands.SelfTestSession(PermissionLevel.Dev);
        oracle.PlayerX = 1000f;
        oracle.PlayerY = 50f;
        oracle.PlayerZ = 1000f;
        oracle.HasPlayerPosition = true;

        int silent = 0;
        int dispatched = 0;
        var threw = new List<string>();
        var noHandler = new List<string>();

        // ROUND 27 — drive EVERY name in the curated burst, not just the reference's. This is the
        // deliverable's own assertion: the client is told about these names and only these, so
        // each one must reach a handler through the real 09 42 00 parse path, answer the player,
        // and not throw (a registered name whose handler throws is worse than a missing one — it
        // kills the datagram that carried it).
        foreach (string name in world)
        {
            if (name is "reboot" or "d" or "rebootcancel")
            {
                // Side effects a self-test must not fire. Exercised by name elsewhere.
                continue;
            }

            try
            {
                dispatched++;
                List<byte[]> answer = ZoneCommands.ExecuteCommand(
                    oracle, ExecuteCommandBytes(name.ToUpperInvariant(), string.Empty));

                if (answer.Count == 0)
                {
                    silent++;
                    Console.WriteLine($"[selftest-console] ⚠️ /{name} answered with SILENCE");
                }
                else if (answer.Any(packet => System.Text.Encoding.UTF8.GetString(packet).Contains(
                    "not implemented on this server", StringComparison.Ordinal)))
                {
                    noHandler.Add(name);
                }
            }
            catch (Exception e)
            {
                threw.Add($"{name}: {e.GetType().Name} {e.Message}");
            }
        }

        Check(threw.Count == 0,
            $"all {dispatched} curated commands dispatch without throwing "
                + $"({string.Join(" | ", threw.Take(3))})");
        Check(silent == 0,
            $"none of them answers the player with silence ({silent} did)");
        Check(noHandler.Count == 0,
            $"none of them answers \"not implemented on this server\" — the reply the user asked "
                + $"to stop seeing ({(noHandler.Count == 0
                    ? "none"
                    : string.Join(", ", noHandler.Take(8)))})");

        // …and a name that is NOT in the burst still gets the honest catch-all rather than
        // silence, because the client can still send a hash we do not know.
        List<byte[]> unknown = ZoneCommands.ExecuteCommand(
            oracle, ExecuteCommandBytes("NOSUCHCOMMANDHERE", string.Empty));
        Check(unknown.Count > 0,
            "an unknown command hash is still answered on screen, not with silence");

        // NOTHING IS LOST: every pruned body is still compiled and still works when called. This
        // is the proof behind "kept in code behind RegisterJustSurviveCommands=false".
        Check(ZoneCommands.PrunedNames.Count > 0,
            $"{ZoneCommands.PrunedNames.Count} Just Survive command(s) were pruned from the "
                + "registry, not deleted from the tree");
        Check(ZoneAdminCommands.Unimplemented.Length == 30,
            $"the reason table is still intact ({ZoneAdminCommands.Unimplemented.Length} rows) — "
                + "flipping RegisterJustSurviveCommands brings every one back");

        List<byte[]> reason = ZoneAdminCommands.NotImplemented(
            oracle, "addBuilding", ZoneAdminCommands.Unimplemented[0].Why);
        Check(reason.Count > 0, "the pruned reason replies still build (NotImplemented works)");

        ZoneAdminCommands.ResetForTest();
        byte[] frozenSky = ZoneAdminCommands.WeatherPacket();
        List<byte[]> rained = ZoneAdminCommands.Weather(oracle, ["rain"]);
        Check(rained.Count > 0
                && !ZoneAdminCommands.WeatherPacket().AsSpan().SequenceEqual(frozenSky),
            "the pruned /weather body still changes the sky when called directly");
        ZoneAdminCommands.Weather(oracle, ["clear"]);
        Check(ZoneAdminCommands.WeatherPacket().AsSpan().SequenceEqual(frozenSky),
            "…and /weather clear still restores the frozen block exactly");
        ZoneAdminCommands.ResetForTest();

        // ---- 11. the new packet builders, field by field ---------------------------------------
        byte[] scale = ZoneAdminCommands.UpdateScale(0x1122334455667788ul, 20f, 5f, 20f);
        Check(scale.Length == 2 + 8 + 16 && scale[0] == 0x0f && scale[1] == 0x05,
            $"Character.UpdateScale is 0f 05 + u64 + vec4 = 26 B (got {scale.Length})");

        byte[] model = ZoneAdminCommands.ReplaceBaseModel(0x1122334455667788ul, 9002);
        Check(model.Length == 2 + 8 + 4 + 4 && model[0] == 0x0f && model[1] == 0x1d,
            $"Character.ReplaceBaseModel is 0f 1d + u64 + u32 + u32 = 18 B (got {model.Length})");

        byte[] animation = ZoneAdminCommands.AnimationPlay(0x1122334455667788ul, 11);
        Check(animation.Length == 2 + 8 + 4 && animation[0] == 0xf8 && animation[1] == 0x02,
            $"Animation.Play is f8 02 + u64 + u32 = 14 B (got {animation.Length})");

        // The oracle loop above ran /randomweather, which is supposed to change the sky — clear
        // its overrides before asserting the no-override identity below.
        ZoneAdminCommands.ResetForTest();

        // THE ANTI-DRIFT ASSERTION. This file keeps a second copy of the weather block so
        // /weather can change a field; if the frozen login block is ever edited and this copy is
        // not, the login burst and the console disagree about the sky. Fail here, not in a click.
        Check(
            ZoneAdminCommands.WeatherPacket().AsSpan()
                .SequenceEqual(ZoneOnLogin.UpdateWeatherData()),
            "ZoneAdminCommands.WeatherPacket() with no overrides is byte-identical to "
                + "ZoneOnLogin.UpdateWeatherData() — the frozen login block is untouched");

        byte[] sync = ZoneAdminCommands.GameTimeSync(
            ZoneSky.GameTimeSeconds, ZoneMenuReplies.ReferenceCycleSpeed);
        Check(sync.AsSpan().SequenceEqual(ZoneMenuReplies.GameTimeSync()),
            "GameTimeSync(reference values) reproduces ZoneMenuReplies.GameTimeSync byte-for-byte");

        // ---- 12. behaviour of the ones with state ------------------------------------------------
        ZoneAdminCommands.ResetForTest();

        Check(!ZoneAdminCommands.IsHidden(oracle), "/vanish starts off");
        ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("VANISH", string.Empty));
        Check(ZoneAdminCommands.IsHidden(oracle), "/vanish hides the character");
        ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("VANISH", string.Empty));
        Check(!ZoneAdminCommands.IsHidden(oracle), "/vanish again un-hides it");

        Check(!ZoneAdminCommands.ServerLocked, "/serverlock starts off");
        ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("SERVERLOCK", string.Empty));
        Check(ZoneAdminCommands.ServerLocked, "/serverlock locks the server");
        ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("SERVERLOCK", string.Empty));
        Check(!ZoneAdminCommands.ServerLocked, "/serverlock again unlocks it");

        Check(ZoneAdminCommands.BanReasonFor(oracle) is null, "nobody starts banned");
        ZoneCommands.ExecuteCommand(
            oracle, ExecuteCommandBytes("BANID", $"{oracle.Character.CharacterId} 0 cheating"));
        Check(ZoneAdminCommands.BanReasonFor(oracle) is not null,
            "/banid <characterId> blocks that character at login");
        ZoneCommands.ExecuteCommand(
            oracle, ExecuteCommandBytes("UNBANID", oracle.Character.CharacterId.ToString()));
        Check(ZoneAdminCommands.BanReasonFor(oracle) is null, "/unbanid clears it");

        // ROUND 27: /weather is one of the pruned Just Survive names, so it is no longer reachable
        // through the dispatcher — the body is exercised directly in section 10 instead, which is
        // what proves the prune removed a registration and not an implementation. What is still
        // asserted here is that the console can no longer touch the frozen sky at all.
        byte[] frozen = ZoneAdminCommands.WeatherPacket();
        List<byte[]> weatherTyped =
            ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("WEATHER", "rain"));
        Check(ZoneAdminCommands.WeatherPacket().AsSpan().SequenceEqual(frozen),
            "typing /weather rain no longer changes the sky — the name is pruned "
                + $"({weatherTyped.Count} packet(s) of explanation instead)");
        // ROUND 29: the weather toys have their own switch now, so the registration rule is
        // "registered only if BOTH the round-27 Just Survive gate and the round-29 weather gate
        // allow it". With PruneWeatherToys on, no combination of the other switches brings them back.
        bool weatherAllowed =
            ZoneAdminCommands.RegisterJustSurviveCommands && !ZoneAdminCommands.PruneWeatherToys;
        Check(weatherAllowed
                == ZoneCommands.RegisteredNames.Contains("weather", StringComparer.OrdinalIgnoreCase),
            "the weather toolbox is registered if and only if RegisterJustSurviveCommands is on "
                + "AND PruneWeatherToys is off");

        foreach (string toy in ZoneAdminCommands.WeatherToyNames)
        {
            Check(!ZoneCommands.RegisteredNames.Contains(toy, StringComparer.OrdinalIgnoreCase),
                $"/{toy} is not registered — PruneWeatherToys keeps the sky editor off a "
                    + "King of the Kill console");
        }

        Check(ZoneAdminCommands.WeatherToyNames.Length == 6,
            $"all {ZoneAdminCommands.WeatherToyNames.Length} weather-toy bodies are still compiled "
                + "and still reachable from this self-test (nothing was deleted)");

        // keepCase: the six commands that carry human text must not be lower-cased.
        List<byte[]> alerted = ZoneCommands.ExecuteCommand(
            oracle, ExecuteCommandBytes("ALERT", "Server Restarting In Five"));
        Check(
            alerted.Any(p => System.Text.Encoding.UTF8.GetString(p)
                .Contains("Server Restarting In Five", StringComparison.Ordinal)),
            "keepCase: /alert preserves the message's capitals (commandhandler.ts:79)");

        // /help now paginates, exactly like the reference's reply in the oracle session.
        List<byte[]> page1 = ZoneCommands.ExecuteCommand(
            oracle, ExecuteCommandBytes("HELP", string.Empty));
        string headline = System.Text.Encoding.UTF8.GetString(page1[0]);
        Check(headline.Contains("page 1/", StringComparison.Ordinal)
                && headline.Contains("total", StringComparison.Ordinal),
            $"/help answers \"Commands (page 1/N, M total …\" like the reference (got: "
                + $"{headline[4..Math.Min(headline.Length, 60)].Trim()})");
        Check(page1.Count <= 2 + 1 + 6,
            $"/help sends at most 6 name lines per page, not one line per command "
                + $"(got {page1.Count} packets)");

        List<byte[]> page2 = ZoneCommands.ExecuteCommand(oracle, ExecuteCommandBytes("HELP", "2"));
        Check(!System.Text.Encoding.UTF8.GetString(page2[0])
                .Equals(headline, StringComparison.Ordinal),
            "/help 2 is a different page");

        // A Default session sees FEWER commands than a Dev one — the permission filter is on the
        // list, not only on execution.
        Check(ZoneCommands.NamesFor(PermissionLevel.Default).Length
                < ZoneCommands.NamesFor(PermissionLevel.Dev).Length,
            "the /help listing is filtered by permission level, as commandhandler.ts:110 does");

        ZoneAdminCommands.ResetForTest();

        // The client names the files it uploads, so that name reaches the filesystem.
        Check(ZoneClientTelemetry.SafeFileName("ClientProc.log") == "ClientProc.log",
            "a normal upload name survives unchanged");
        Check(!ZoneClientTelemetry.SafeFileName(@"..\..\Windows\System32\evil.dll").Contains("..")
                && !ZoneClientTelemetry.SafeFileName(@"..\..\Windows\System32\evil.dll")
                    .Contains('\\'),
            "a traversal in the client-supplied file name is neutralised");
        Check(ZoneClientTelemetry.SafeFileName("") == "unnamed.log",
            "an empty upload name still lands somewhere");

        // ---- 13. ROUND 27: SAY IT ONCE ---------------------------------------------------------
        // "EVERY console line prints TWICE on screen" (click-visual-report.md 10). The client
        // draws Chat.ChatText and ClientUpdate.TextAlert into the same console pane, and round 22
        // sent both for every reply. The reference sends ChatText and only ChatText: its answer to
        // the one typed command in out\refsessions\20260821-193623\packets.log is SEVEN 0605
        // packets (headline + six name lines), and the whole 26,083-line session contains ZERO
        // 1131. These checks make a second copy a build failure rather than a screenshot.
        static bool IsChat(byte[] p) => p.Length > 2 && p[0] == 0x06 && p[1] == 0x05 && p[2] == 0x00;
        static bool IsAlert(byte[] p) => p.Length > 2 && p[0] == 0x11 && p[1] == 0x31 && p[2] == 0x00;

        List<byte[]> oneLine = Say("a single line of feedback");
        Check(oneLine.Count == 1,
            $"Say(one line) emits exactly ONE packet (got {oneLine.Count}) - this is the whole "
                + "of \"every console line prints twice\"");
        Check(oneLine.Count == 1 && IsChat(oneLine[0]),
            "...and that packet is Chat.ChatText 06 05 00, the reference's only text channel");
        Check(!oneLine.Any(IsAlert),
            "no ClientUpdate.TextAlert copy rides along with a console reply");

        List<byte[]> listing = Say("headline", ["line one", "line two", "line three"]);
        Check(listing.Count == 4,
            $"Say(headline, 3 lines) emits 1 + 3 = 4 packets (got {listing.Count}) - one per line, "
                + "no duplicated headline");
        Check(listing.All(IsChat), "every packet of a multi-line reply is Chat.ChatText");

        // The reference's own /help shape, reproduced: headline + at most six name lines, all
        // chat, and no packet repeated.
        ZoneSession sayOnce = ZoneCommands.SelfTestSession(PermissionLevel.Dev);
        List<byte[]> helpOnce =
            ZoneCommands.ExecuteCommand(sayOnce, ExecuteCommandBytes("HELP", string.Empty));

        Check(helpOnce.All(IsChat) && !helpOnce.Any(IsAlert),
            $"/help answers entirely on Chat.ChatText ({helpOnce.Count} packets), exactly as the "
                + "reference does (packets.log:17829-17835, seven 0605 and no 1131)");
        Check(helpOnce.Count <= 1 + 6,
            $"/help sends a headline plus at most six name lines ({helpOnce.Count})");
        Check(helpOnce.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Count()
                == helpOnce.Count,
            "no packet of the /help reply is sent twice");

        // Now the whole console, command by command: nothing this server can be asked to say
        // comes back with a TextAlert copy or with the same bytes twice.
        ZoneSession once = ZoneCommands.SelfTestSession(PermissionLevel.Dev);
        once.PlayerX = 1000f;
        once.PlayerY = 50f;
        once.PlayerZ = 1000f;
        once.HasPlayerPosition = true;

        var doubled = new List<string>();
        var alerted2 = new List<string>();
        int replies = 0;

        foreach (string name in WorldCommandNames(ZoneMenuReplies.WorldCommands))
        {
            if (name is "reboot" or "d" or "rebootcancel")
            {
                continue;
            }

            List<byte[]> answer =
                ZoneCommands.ExecuteCommand(once, ExecuteCommandBytes(name.ToUpperInvariant(), ""));

            replies++;

            if (answer.Any(IsAlert))
            {
                alerted2.Add(name);
            }

            List<byte[]> text = [.. answer.Where(p => IsChat(p) || IsAlert(p))];

            if (text.Select(Convert.ToHexString).Distinct(StringComparer.Ordinal).Count()
                != text.Count)
            {
                doubled.Add(name);
            }
        }

        Check(alerted2.Count == 0,
            $"none of the {replies} console commands answers with a TextAlert copy "
                + $"({(alerted2.Count == 0 ? "none" : string.Join(", ", alerted2.Take(8)))})");
        Check(doubled.Count == 0,
            $"no console command sends the same line twice "
                + $"({(doubled.Count == 0 ? "none" : string.Join(", ", doubled.Take(8)))})");

        // The refusal and the unknown-name catch-all go through Say too, so they are covered by
        // the same rule - both were doubled on screen before this round.
        ZoneSession refused = ZoneCommands.SelfTestSession(PermissionLevel.Default);
        List<byte[]> denial =
            ZoneCommands.ExecuteCommand(refused, ExecuteCommandBytes("STARTMATCH", ""));
        Check(denial.Count == 1 && IsChat(denial[0]),
            $"a permission refusal is ONE Chat.ChatText line (got {denial.Count})");

        List<byte[]> unknownOnce =
            ZoneCommands.ExecuteCommand(once, ExecuteCommandBytes("NOSUCHCOMMANDATALL", ""));
        Check(unknownOnce.Count == 1 && IsChat(unknownOnce[0]),
            $"the unknown-command catch-all is ONE Chat.ChatText line (got {unknownOnce.Count})");

        // TextAlert itself is NOT dead: the ban/lock refusals, the kick notice and /alert still
        // use it, and its bytes are still asserted above against the reference implementation's capture.
        Check(TextAlert("Game already started.").Length == 28,
            "ClientUpdate.TextAlert is still built for the banners that want one "
                + "(ban, server lock, kick, /alert)");

        Console.WriteLine(
            failures == 0
                ? $"[selftest-console] PASS — {checks} checks"
                : $"[selftest-console] FAILED — {failures} of {checks} checks");

        return failures == 0;
    }

    /// <summary>Builds the exact inbound payload the 1087 client sends for a typed command:
    /// <c>09 42 00 | u32 flhash(NAME) | u32 len | args</c>.</summary>
    internal static byte[] ExecuteCommandBytes(string upperName, string arguments)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(arguments);
        var w = new PacketWriter(16 + utf8.Length);
        w.WriteUInt8(0x09);
        w.WriteUInt8(0x42);
        w.WriteUInt8(0x00);
        w.WriteUInt32(ZoneCommands.Flhash(upperName));
        w.WriteUInt32((uint)utf8.Length);
        w.WriteBytes(utf8);
        return w.ToArray();
    }
}
