using System.Text;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>The sixteen c2s opcodes this server used to drop on the floor.</b>
///
/// <para>
/// Round 22's click-test census (<c>out\wave20260820-r22\click-log-report.md</c>, "UNHANDLED c2s
/// OPCODES") counted <b>16 distinct opcodes / 23 once-per-session lines</b> arriving from the
/// retail 1087 client and going nowhere: <c>0x11</c> ×313, <c>0x48</c> ×227 (17,472 bytes of the
/// client's OWN diagnostic logs, discarded), <c>0x45</c>, <c>0x07</c>, <c>0x34</c>, <c>0x42</c>,
/// <c>0x02</c>, <c>0x72</c>, <c>0x58</c>, <c>0xa3</c>, <c>0xaa</c> and the <c>0x09</c> subs
/// <c>0x0008 / 0x0016 / 0x004c / 0x004d</c>. Every one is named here against the reference packer
/// and answered the way the reference server answers it — which for most of them is "record it and
/// say nothing", and for two of them (<c>0x42/0x0001</c>, <c>0x09/0x0016</c>) is a real reply the
/// client is waiting on.
/// </para>
///
/// <para>
/// <c>0x09</c> sub <c>0x0015</c> (<c>Command.PlayerSelect</c>) is deliberately NOT here — it is the
/// loot-interaction packet and belongs to the inventory-slots agent this round.
/// </para>
///
/// <para>
/// ── SOURCES (law 1 order) ─────────────────────────────────────────────────────────────────────
/// </para>
/// <list type="bullet">
/// <item>Names + field layouts: <c>ClientProtocol_1087\base.ts</c> (<c>ClientFinishedLoading</c>
///   0x02:62, <c>ClientLogout</c> 0x07:1976, <c>SetLocale</c> 0x34:2195, <c>ClientMetrics</c>
///   0x45:2265, <c>ClientLog</c> 0x48:2339, <c>NpcCollision</c> 0x58:2379,
///   <c>ClientInitializationDetails</c> 0x72:2554, <c>Security</c> 0xa3:2822,
///   <c>VehicleCollision</c> 0xaa:2962), <c>clientUpdate.ts:364</c> (MonitorTimeDrift 0x114400)
///   and <c>:408</c> (UpdateBattlEyeRegistration 0x115000), <c>lobbyGameDefinition.ts:16-35</c>
///   (0x420100 request / 0x420200 response), <c>command.ts:50</c> (InteractCancel 0x090800),
///   <c>:147</c> (FreeInteractionNpc 0x091600), <c>:342-343</c> (SetInWater / ClearInWater).</item>
/// <item>Server behaviour: <c>ZoneServer2016\zonepackethandlers.ts</c> —
///   <c>ClientLog</c>:1243, <c>ClientLogout</c>:1648, <c>SetLocale</c>:1580,
///   <c>ClientInitializationDetails</c>:1638, <c>Security</c>:793,
///   <c>LobbyGameDefinitionDefinitionsRequest</c>:1140, <c>CommandFreeInteractionNpc</c>:849,
///   <c>CommandSetInWater</c>:827, <c>CommandClearInWater</c>:841,
///   <c>CommandInteractCancel</c>:1738, <c>VehicleCollision</c>:1017,
///   <c>ClientUpdateMonitorTimeDrift</c>:1200 (body commented out — a true no-op).</item>
/// <item>Opcode authority: <c>out\registrations.md</c> — <c>0x42
///   cPacketIdLobbyGameDefinitionBase</c>:1120, <c>0x45 cPacketIdClientMetrics</c>,
///   <c>0x48 cPacketIdClientLog</c>.</item>
/// </list>
///
/// <para>
/// ── WHY IT MATTERS THAT NOTHING STAYS SILENT ─────────────────────────────────────────────────
/// </para>
/// <para>
/// A dropped c2s packet is indistinguishable, in a log, from a packet we never receive. Round 22
/// spent a whole click-test discovering that the client had been uploading 17 KB of first-party
/// diagnostics per session (<c>ClientStartTime.log</c>, <c>GroupFailure.log</c>,
/// <c>ClientProc.log</c>) into a black hole. <see cref="StoreClientLogs"/> turns that into an
/// oracle on disk.
/// </para>
/// </summary>
internal static class ZoneClientTelemetry
{
    // -----------------------------------------------------------------------------------------
    // Switches (law 10 — one const bool per behaviour change, in the owning file)
    // -----------------------------------------------------------------------------------------

    /// <summary>MASTER OFF-SWITCH. False = round-22 exactly: every opcode below falls through to
    /// <c>LogUnhandledOnce</c> and nothing is written, answered or stored.</summary>
    internal const bool Enabled = true;

    /// <summary>
    /// Write every <c>ClientLog</c> (<c>0x48</c>) upload to
    /// <c>&lt;H1Z1_CLIENTLOG_DIR&gt;\&lt;session&gt;\&lt;file&gt;</c> instead of discarding it.
    /// False = count them in the log line and drop the bodies (round-22 behaviour, minus the
    /// silence).
    /// </summary>
    internal const bool StoreClientLogs = true;

    /// <summary>
    /// Answer <c>LobbyGameDefinition.DefinitionsRequest</c> (<c>0x42 0x0001</c>) with
    /// <c>DefinitionsResponse</c> (<c>0x42 0x0002</c>) carrying an EMPTY definitions blob, which is
    /// exactly what <c>zonepackethandlers.ts:1140-1150</c> sends. <b>UNPROVEN on the wire</b> — the
    /// capture contains no <c>0x42</c> in either direction; the layout is the reference packer's.
    /// False = log it and send nothing (which is what round 22 did).
    /// </summary>
    internal const bool AnswerLobbyGameDefinition = true;

    /// <summary>
    /// Echo <c>Command.FreeInteractionNpc</c> (<c>09 16 00</c>, no body) back at the client, as
    /// <c>zonepackethandlers.ts:849-858</c> does. The capture proves the opcode in BOTH directions
    /// (7 c2s + 7 s2c echoes across the reference implementation's sessions — <c>dev-console-report.md</c> §1.4), so
    /// this one is capture-proven, not just reference-derived.
    /// </summary>
    internal const bool EchoFreeInteractionNpc = true;

    /// <summary>
    /// On <c>ClientLogout</c> (<c>0x07</c>) flush the player's account record immediately
    /// (<c>ZoneAccounts.OnSessionRetired</c>) rather than waiting for the SOE layer's
    /// <c>Forget</c>. The reference deletes the client outright
    /// (<c>zonepackethandlers.ts:1648-1660</c>); we only flush, because removing a session from
    /// <c>PlayerRegistry</c> while its own reply list is still being built is a class of bug this
    /// project does not need. The despawn still happens on <c>Forget</c>.
    /// </summary>
    internal const bool RetireOnClientLogout = true;

    /// <summary>
    /// Apply <c>VehicleCollision</c> (<c>0xaa</c>) damage to the vehicle.
    ///
    /// <para>
    /// <b>ROUND 35 (r35-vehicle): TRUE.</b> Round 34 left this false with the note "it must stay
    /// false this round — ZoneVehicles / ZoneMount belong to the vehicles agent". This round IS
    /// that agent, and the user's verdict is "durability … does not go down". The rule is the
    /// reference's, unchanged — under 100 is ignored, everything else is <c>damage * 4</c>
    /// (<c>zonepackethandlers.ts:1012-1030</c>) — and the 19:53 session proves the client sends
    /// the packet while driving: <c>server.log.utf8.txt</c> L16671, transient 100000002 (the
    /// Offroader), damage 146.28, ten of them. The sink is
    /// <see cref="ZoneVehicleResources.OnVehicleCollisionReport"/>; flipping this back to false
    /// restores rounds 1-34 (decoded, logged, dropped).
    /// </para>
    /// </summary>
    internal const bool ApplyVehicleCollisionDamage = true;

    /// <summary>Write the raw <c>ClientMetrics</c> (<c>0x45</c>) bodies next to the client logs.
    /// Default false: 2.4 KB per session of undecoded telemetry with an empty reference schema.
    /// The count and the first bytes are logged either way.</summary>
    internal const bool StoreClientMetrics = false;

    /// <summary>
    /// <b>OFF-SWITCH (2026-09-01, click-tested).</b> True: a <c>Command.InteractCancel</c>
    /// (<c>09 08 00</c>) that arrives while a reload is in flight ENDS that reload, on the theory
    /// that the 1087 client holds its F press behind the reload and only sends the real request
    /// once <c>Weapon.Reload</c> terminates. False (default): the reference's no-op
    /// (<c>CommandInteractCancel</c> is <c>debug("Interaction Canceled")</c>, zonepackethandlers.ts:1158;
    /// Z1Emu names the opcode and handles nothing).
    ///
    /// <para>
    /// <b>Why the default is OFF — measured, 2026-09-01 20:58-21:05 session, server.log L9152-L11841.</b>
    /// The first reload of EVERY gun picked up (M9 L9152, AK47 L9592, AR15 L11392) was killed
    /// two datagrams later by a <c>09 08 00</c> the client emitted because the loot prompt it had
    /// just used went away when the hands went to the magazine. No PlayerSelect/InteractRequest
    /// followed in any of the three. The client then re-requested the reload from zero
    /// (L9276, L9812, L11718), so every first reload cost 2x its time and visibly restarted —
    /// the user's "les rechargements buggent et prennent plus de temps". The premise itself is
    /// falsified at L11582-L11593: the door's InteractRequest arrived and was ACCEPTED while the
    /// reload was still running, BEFORE the cancel. The client holds nothing behind a reload.
    /// Real interruptions (fire / weapon swap) arrive as <c>Weapon.ReloadInterrupt</c>, which
    /// <see cref="ZoneCombat"/> already handles.
    /// </para>
    /// </summary>
    internal const bool InteractCancelInterruptsReload = false;

    /// <summary>
    /// <b>OFF-SWITCH (2026-09-01, click-tested).</b> True (default): the settings menu's
    /// <b>EXIT MATCH</b> button is answered. The 1087 client sends <c>Command.StartLogoutRequest</c>
    /// (<c>09 4e 00</c> + one byte, <c>command.ts:344</c>, right after SetInWater 0x4c / ClearInWater
    /// 0x4d which this file already handles) once the ConfirmationDialogWindow closes, and then
    /// WAITS: nothing happens on screen until the server sends
    /// <c>ClientUpdate.CompleteLogoutProcess</c>. The reference's <c>CommandStartLogoutRequest</c>
    /// (zonepackethandlers.ts:1165) sends that packet — after a 10 s HUD timer for a live Just
    /// Survive character, immediately for a dead one. KOTK's exit is immediate, so this answers
    /// at once. The client then runs its own logout: <c>ClientLogout 0x07</c> (retired by
    /// <see cref="RetireOnClientLogout"/>), disconnect, and a fresh login → lobby, which is the
    /// same path the 2026-09-01 20:58 session took after closing the game with the window button.
    ///
    /// <para>
    /// <b>Wire, 1087:</b> <c>11 30 00</c>, 3 bytes, no fields (<c>clientupdate.ts:296</c> fields:
    /// []). The sub is 0x30 on THIS client, not the 1080 table's 0x2f — Z1Emu corrected the whole
    /// ClientUpdate block from the dispatcher (ZoneOpcodes.cs:125-135, the same correction that
    /// gives NetworkProximityUpdatesComplete its proven <c>11 34</c>).
    /// </para>
    /// <para>
    /// False: the packet is recorded and dropped, which is what "the exit match button does
    /// nothing" was — server.log of the 21:14 session: ConfirmationDialogWindow close, then
    /// <c>UNHANDLED c2s opcode=0x09 Command sub=0x004e 4 bytes 094e0000</c>.
    /// </para>
    /// </summary>
    internal const bool AnswerStartLogoutRequest = true;

    /// <summary>
    /// <b>OFF-SWITCH (2026-09-01, click-tested).</b> The second half of EXIT MATCH, and the reason
    /// the first half alone produced an INFINITE LOADING SCREEN.
    ///
    /// <para>
    /// <b>MEASURED, 21:29:17 session 61913.</b> With only
    /// <see cref="AnswerStartLogoutRequest"/> on, the button fired and the client ran its own
    /// logout: <c>cClientRunStateRunning → cClientRunStateWaitingForReloginSession</c>,
    /// <c>GAMESTATE_INGAME → GAMESTATE_LOADINGSCREEN</c>. It then asked
    /// <c>CharacterSelectSessionRequest (0xc4)</c> — logged <c>UNHANDLED c2s opcode=0xc4</c> — and
    /// waited. Nothing answered, so the loading screen never left, and 60 s later the client gave
    /// up: <c>WaitingForReloginSession → cClientRunStateShuttingDown</c>. The game closed itself.
    /// </para>
    /// <para>
    /// True (default): answer it the way the reference does —
    /// <c>CharacterSelectSessionResponse</c> (<c>0xc5 | u8 status | String8 sessionId</c>) with
    /// <c>status 0</c> and the client's own login session id (<c>CharacterSelectSessionRequest</c>,
    /// zonepackethandlers.ts:1205-1214: <c>{ status: 0, sessionId: client.loginSessionId }</c>).
    /// The id is recovered from the account key, which IS that string with a <c>sid:</c> prefix
    /// (<c>Login\AccountIdentity.cs:123</c>), so the client re-logs into the same account and the
    /// same character.
    /// </para>
    /// <para>
    /// <b>UNPROVEN past this packet.</b> Nobody has yet watched this server's LOGIN side take a
    /// re-login from a client that logged itself out mid-session — the same reservation
    /// <see cref="ZoneEndgame.LeaveMatchOnEnd"/> is switched off for. If the loading screen still
    /// hangs, the retreat is <see cref="AnswerStartLogoutRequest"/> = false, which puts the button
    /// back to doing nothing at all rather than hanging.
    /// </para>
    /// </summary>
    internal const bool AnswerCharacterSelectSession = true;

    /// <summary>Directory override for <see cref="StoreClientLogs"/>.</summary>
    internal const string ClientLogDirectoryVariable = "H1Z1_CLIENTLOG_DIR";

    /// <summary>Second rung of <see cref="ClientLogRoot"/>: the wave-wide output directory, if the
    /// launcher set one. <c>&lt;H1Z1_OUT_DIR&gt;\clientlogs</c>.</summary>
    internal const string OutputDirectoryVariable = "H1Z1_OUT_DIR";

    // Non-const mirrors, so flipping one const above cannot produce CS0162 in a zero-warning build.
    private static readonly bool UseTelemetry = Enabled;
    private static readonly bool UseInteractCancelReloadInterrupt = Enabled && InteractCancelInterruptsReload;
    private static readonly bool UseStartLogoutAnswer = Enabled && AnswerStartLogoutRequest;
    private static readonly bool UseCharacterSelectSessionAnswer = Enabled && AnswerCharacterSelectSession;
    private static readonly bool UseClientLogStore = Enabled && StoreClientLogs;
    private static readonly bool UseLobbyDefinitions = Enabled && AnswerLobbyGameDefinition;
    private static readonly bool UseFreeInteractionEcho = Enabled && EchoFreeInteractionNpc;
    private static readonly bool UseLogoutRetire = Enabled && RetireOnClientLogout;
    private static readonly bool UseVehicleCollisionDamage = Enabled && ApplyVehicleCollisionDamage;
    private static readonly bool UseMetricStore = Enabled && StoreClientMetrics;

    // -----------------------------------------------------------------------------------------
    // Opcodes
    // -----------------------------------------------------------------------------------------

    internal const byte ClientFinishedLoading = 0x02;
    internal const byte ClientLogout = 0x07;
    internal const byte ClientUpdateBase = 0x11;
    internal const byte SetLocale = 0x34;
    internal const byte LobbyGameDefinitionBase = 0x42;
    internal const byte ClientMetrics = 0x45;
    internal const byte ClientLog = 0x48;
    internal const byte NpcCollision = 0x58;
    internal const byte ClientInitializationDetails = 0x72;
    internal const byte Security = 0xA3;
    internal const byte VehicleCollision = 0xAA;

    /// <summary><c>ClientUpdate</c> subs are u16 LE (law 2). <c>0x0044</c> MonitorTimeDrift is the
    /// client's clock-drift heartbeat (310 of 313 <c>0x11</c> packets in the click session).</summary>
    internal const ushort MonitorTimeDriftSub = 0x0044;

    /// <summary><c>ClientUpdate.UpdateBattlEyeRegistration</c> (<c>clientUpdate.ts:408</c>). The
    /// client announces its BattlEye registration state; the reference has no handler.</summary>
    internal const ushort BattlEyeRegistrationSub = 0x0050;

    internal const ushort LobbyDefinitionsRequestSub = 0x0001;
    internal const ushort LobbyDefinitionsResponseSub = 0x0002;

    /// <summary><c>Command.InteractCancel</c> — <c>command.ts:50</c>, no fields.</summary>
    internal const ushort InteractCancelSub = 0x0008;

    /// <summary><c>Command.FreeInteractionNpc</c> — <c>command.ts:147</c>, no fields.</summary>
    internal const ushort FreeInteractionNpcSub = 0x0016;

    /// <summary><c>Command.SetInWater</c> — <c>command.ts:342</c>.</summary>
    internal const ushort SetInWaterSub = 0x004C;

    /// <summary><c>Command.ClearInWater</c> — <c>command.ts:343</c>.</summary>
    internal const ushort ClearInWaterSub = 0x004D;

    /// <summary><c>Command.StartLogoutRequest</c> — <c>command.ts:344</c>. The EXIT MATCH button.
    /// See <see cref="AnswerStartLogoutRequest"/>.</summary>
    internal const ushort StartLogoutRequestSub = 0x004E;

    /// <summary><c>ClientUpdate.CompleteLogoutProcess</c> on the 1087 client — <c>11 30 00</c>,
    /// header only. Z1Emu ZoneOpcodes.cs:125 (dispatcher-corrected; the 1080 table says 0x2f).</summary>
    internal const ushort CompleteLogoutProcessSub = 0x0030;

    /// <summary><c>CharacterSelectSessionRequest</c> — <c>0xc4</c>, a bare opcode byte
    /// (Z1Emu ZoneOpcodes.cs:452). The SECOND half of EXIT MATCH: once the client has run its own
    /// <c>UIBindingSystem.Logout()</c> it enters <c>cClientRunStateWaitingForReloginSession</c> and
    /// asks for the session it should re-login with. See <see cref="AnswerCharacterSelectSession"/>.</summary>
    internal const byte CharacterSelectSessionRequest = 0xC4;

    /// <summary>
    /// The <c>status</c> byte of <c>CharacterSelectSessionResponse</c> that means <b>granted</b>.
    ///
    /// <para>
    /// <b>MEASURED, 21:35:00 session 61149 — status 0 is the REFUSAL.</b> That attempt answered
    /// <c>c5 00 12000000 "0xf17e000000000001"</c>, correct in every field but this byte, and the
    /// client read it, gave up in the same second and closed itself. Its own log names the reason:
    /// <c>"Beginning to shutdown the game client reason <b>ClientNoSession</b>"</c>. Zero is the
    /// value <see cref="ZoneAdmin.CharacterSelectSessionResponse"/> deliberately sends to EJECT a
    /// kicked player ("status = 0 (failure -> back to character select)", ZoneAdmin.cs:1030), so
    /// answering a re-login request with it tells the client its session does not exist.
    /// </para>
    /// <para>
    /// The reference's <c>{ status: 0, … }</c> (zonepackethandlers.ts:1205) is a 2016 Just Survive
    /// server whose client never takes this branch; on THIS 1087 client zero is fatal, which is
    /// law 1 doing its job — the capture and the code disagreed, and the client settled it.
    /// </para>
    /// </summary>
    internal const byte CharacterSelectSessionOk = 1;

    // -----------------------------------------------------------------------------------------
    // State
    // -----------------------------------------------------------------------------------------

    /// <summary>Character ids currently standing in water (<c>0x09/0x004c</c> set,
    /// <c>0x09/0x004d</c> cleared). Held here rather than on <see cref="ZoneSession"/> so this
    /// wave adds no field to a shared file. Read it with <see cref="IsInWater"/>.</summary>
    private static readonly HashSet<ulong> InWater = [];

    /// <summary>Per-session upload directory, minted on the first <c>0x48</c>.</summary>
    private static readonly Dictionary<string, string> LogDirectories = [];

    /// <summary>UTF-8 without a byte-order mark. <c>Encoding.UTF8</c> writes a BOM when
    /// <c>File.AppendAllText</c> creates the file, and these are plain-text client logs that get
    /// grepped — a BOM on line 1 is a trap for the next reader.</summary>
    private static readonly Encoding NoBom = new UTF8Encoding(false);

    /// <summary>Per-(session,opcode) counters, for the "still arriving" milestone lines.</summary>
    private static readonly Dictionary<string, long> Counters = [];

    private static long _clientLogPackets;
    private static long _clientLogBytes;
    private static long _clientLogFiles;
    private static long _answered;
    private static long _recorded;

    internal static long ClientLogPackets => _clientLogPackets;

    internal static long ClientLogBytes => _clientLogBytes;

    internal static long ClientLogFiles => _clientLogFiles;

    /// <summary>Packets that produced a real reply on the wire.</summary>
    internal static long Answered => _answered;

    /// <summary>Packets decoded and logged with no reply — the reference's own behaviour for
    /// most of this family.</summary>
    internal static long Recorded => _recorded;

    internal static bool IsInWater(ZoneSession session) =>
        InWater.Contains(session.Character.CharacterId);

    // -----------------------------------------------------------------------------------------
    // Entry points
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// TOP-LEVEL OPCODES. Called from <c>ZonePacketHandler</c>'s switch for the opcodes listed in
    /// <see cref="Handles"/>. Returns the (usually empty) reply list; never throws on a short or
    /// malformed packet — a truncated telemetry packet is logged and dropped, not fatal.
    /// </summary>
    public static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!UseTelemetry || inner.Length == 0)
        {
            return [];
        }

        return inner[0] switch
        {
            ClientFinishedLoading => OnClientFinishedLoading(session, inner),
            ClientLogout => OnClientLogout(session),
            ClientUpdateBase => OnClientUpdate(session, inner),
            SetLocale => OnSetLocale(session, inner),
            LobbyGameDefinitionBase => OnLobbyGameDefinition(session, inner),
            ClientMetrics => OnClientMetrics(session, inner),
            ClientLog => OnClientLog(session, inner),
            NpcCollision => OnNpcCollision(session, inner),
            ClientInitializationDetails => OnInitializationDetails(session, inner),
            Security => OnSecurity(session, inner),
            VehicleCollision => OnVehicleCollision(session, inner),
            CharacterSelectSessionRequest => OnCharacterSelectSessionRequest(session, inner),
            _ => [],
        };
    }

    /// <summary>
    /// <c>CharacterSelectSessionRequest</c> (<c>0xc4</c>) — the packet the EXIT MATCH loading
    /// screen waits on. See <see cref="AnswerCharacterSelectSession"/> for the measurement that
    /// found it.
    /// </summary>
    private static List<byte[]> OnCharacterSelectSessionRequest(
        ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!UseCharacterSelectSessionAnswer)
        {
            Record(session, "CharacterSelectSessionRequest (0xc4)",
                "the client is waiting for its re-login session - answer switched OFF, the "
                    + "loading screen will hang (AnswerCharacterSelectSession)",
                inner);
            return [];
        }

        // The reference sends client.loginSessionId. Ours is the account key with its "sid:"
        // prefix removed - AccountIdentity files the ClientConfig.ini sessionId as "sid:<ticket>".
        string key = Login.AccountStore.AccountOf(session.Character.CharacterId)?.Key
            ?? string.Empty;
        string sessionId = key.StartsWith("sid:", StringComparison.Ordinal) ? key[4..] : key;

        var w = new PacketWriter(16 + sessionId.Length);
        w.WriteUInt8(0xC5);
        w.WriteUInt8(CharacterSelectSessionOk);
        w.WriteString(sessionId);

        Answer(session, "CharacterSelectSessionRequest (0xc4)",
            $"EXIT MATCH step 2 - answered CharacterSelectSessionResponse 0xc5 status "
                + $"{CharacterSelectSessionOk} sessionId \"{sessionId}\"; the client should now "
                + "leave the loading screen and re-login",
            inner);

        return [w.ToArray()];
    }

    /// <summary>True for the top-level opcodes <see cref="Handle"/> serves. The one line
    /// <c>ZonePacketHandler</c> needs to route by.</summary>
    public static bool Handles(byte opcode) =>
        UseTelemetry
        && opcode is ClientFinishedLoading or ClientLogout or ClientUpdateBase or SetLocale
            or LobbyGameDefinitionBase or ClientMetrics or ClientLog or NpcCollision
            or ClientInitializationDetails or Security or VehicleCollision
            or CharacterSelectSessionRequest;

    /// <summary>
    /// COMMAND SUBS. Called from <c>ZonePacketHandler.HandleCommand</c> just before its
    /// <c>LogUnhandledOnce</c>, for the <c>0x09</c> subs this file owns. Returns false for
    /// everything else — including <c>0x0015 PlayerSelect</c>, which is the inventory agent's.
    /// </summary>
    public static bool TryHandleCommandSub(
        ZoneSession session, ushort sub, ReadOnlySpan<byte> inner, out List<byte[]> reply)
    {
        reply = [];

        if (!UseTelemetry)
        {
            return false;
        }

        switch (sub)
        {
            case InteractCancelSub:
                // The reference's no-op. The ON position of InteractCancelInterruptsReload ends a
                // live reload here on the (disproven, see the switch) theory that the client holds
                // its F press behind the reload; OFF leaves the reload alone, exactly as the
                // reference and Z1Emu do.
                bool releasedReload = UseInteractCancelReloadInterrupt
                    && ZoneCombat.InterruptReloadForInteraction(session);
                Record(session, "Command.InteractCancel (0x09/0x0008)",
                    releasedReload
                        ? "released a reload-blocked interaction"
                        : UseInteractCancelReloadInterrupt || !ZoneCombat.IsReloading(session)
                            ? "the player abandoned an interaction prompt (no active reload)"
                            : "an interaction prompt went away mid-reload; the reload is left running (InteractCancelInterruptsReload=false)",
                    inner);
                return true;

            case FreeInteractionNpcSub:
            {
                // The one 0x09 sub in this file with a capture-proven ANSWER: the reference echoes
                // the empty packet straight back (zonepackethandlers.ts:849-858), and the reference implementation's
                // gateway shows 7 c2s + 7 s2c of it.
                if (!UseFreeInteractionEcho)
                {
                    Record(session, "Command.FreeInteractionNpc (0x09/0x0016)",
                        "echo switched OFF", inner);
                    return true;
                }

                var w = new PacketWriter(4);
                w.WriteUInt8(0x09);
                w.WriteUInt16(FreeInteractionNpcSub);
                reply = [w.ToArray()];
                Answer(session, "Command.FreeInteractionNpc (0x09/0x0016)",
                    "echoed 09 16 00 back (zonepackethandlers.ts:849)", inner);
                return true;
            }

            case SetInWaterSub:
                InWater.Add(session.Character.CharacterId);
                Record(session, "Command.SetInWater (0x09/0x004c)",
                    "character is IN WATER", inner);
                return true;

            case ClearInWaterSub:
                InWater.Remove(session.Character.CharacterId);
                Record(session, "Command.ClearInWater (0x09/0x004d)",
                    "character is OUT of water", inner);
                return true;

            case StartLogoutRequestSub:
            {
                // EXIT MATCH. The client is now waiting for CompleteLogoutProcess and shows
                // nothing until it arrives (zonepackethandlers.ts:1165). It then logs itself out:
                // ClientLogout 0x07 (retired below), disconnect, fresh login, lobby.
                if (!UseStartLogoutAnswer)
                {
                    Record(session, "Command.StartLogoutRequest (0x09/0x004e)",
                        "EXIT MATCH pressed - answer switched OFF, the client keeps waiting", inner);
                    return true;
                }

                var w = new PacketWriter(4);
                w.WriteUInt8(0x11);
                w.WriteUInt16(CompleteLogoutProcessSub);
                reply = [w.ToArray()];
                Answer(session, "Command.StartLogoutRequest (0x09/0x004e)",
                    "EXIT MATCH pressed - answered ClientUpdate.CompleteLogoutProcess 11 30 00 at once "
                        + "(the reference's CommandStartLogoutRequest; expect ClientLogout 0x07 next)",
                    inner);
                Console.WriteLine(
                    $"[MATCH] {session.Remote}    EXIT MATCH - \"{session.Character.Name}\" asked to "
                        + "leave; CompleteLogoutProcess sent, the client logs itself out and comes back "
                        + "through the login server (AnswerStartLogoutRequest)");
                return true;
            }

            default:
                return false;
        }
    }

    // -----------------------------------------------------------------------------------------
    // Handlers
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// <c>ClientFinishedLoading</c> — <c>base.ts:62</c>, one boolean <c>characterReleased</c>
    /// ("first set to false, the second time it is sent it is set to true"). The click session had
    /// three of them, ALL with the byte 0x00, which is worth knowing: this client never told us it
    /// released its character on this path, so nothing may be gated on it (law 7 says gate on
    /// ClientIsReady #2, and this server does).
    /// <b>Log-only on purpose.</b> The reference flushes an awaiting teleport and re-sends weather
    /// here; both belong to files this wave does not own, and the login burst is byte-frozen.
    /// </summary>
    private static List<byte[]> OnClientFinishedLoading(
        ZoneSession session, ReadOnlySpan<byte> inner)
    {
        string released = inner.Length >= 2
            ? (inner[1] != 0 ? "characterReleased=TRUE" : "characterReleased=false")
            : "characterReleased=(absent)";

        Record(session, "ClientFinishedLoading (0x02)",
            $"{released}; this server gates on ClientIsReady #{session.ClientIsReadyCount} instead",
            inner);
        return [];
    }

    /// <summary>
    /// <c>ClientLogout</c> — <c>base.ts:1976</c>, no fields, one byte on the wire. The reference
    /// clears the logout HUD timer and deletes the client
    /// (<c>zonepackethandlers.ts:1648-1660</c>). We flush the account so a player who alt-F4s
    /// after a skin change keeps it; the despawn happens on the SOE layer's <c>Forget</c>, which
    /// runs for all three ways a session can end.
    /// </summary>
    private static List<byte[]> OnClientLogout(ZoneSession session)
    {
        Record(session, "ClientLogout (0x07)",
            UseLogoutRetire
                ? "clean retire — flushing the account record now"
                : "retire switched OFF, waiting for the SOE teardown",
            ReadOnlySpan<byte>.Empty);

        if (UseLogoutRetire)
        {
            ZoneAccounts.OnSessionRetired(session.Remote);
        }

        return [];
    }

    /// <summary>
    /// <c>ClientUpdate</c> inbound (<c>0x11</c>, u16 LE sub). Two subs arrive from this client:
    /// <c>0x0044 MonitorTimeDrift</c> (310 of the 313 packets — the client's clock-drift
    /// heartbeat, <c>clientUpdate.ts:364</c>, one <c>uint32 timeDrift</c>) and <c>0x0050
    /// UpdateBattlEyeRegistration</c> (<c>clientUpdate.ts:408</c>, no fields).
    /// The reference's MonitorTimeDrift handler is entirely commented out — a genuine no-op — so
    /// this records and answers nothing. The drift value is printed because it is free
    /// clock-health telemetry and this project has ONE server clock (law 8).
    /// </summary>
    private static List<byte[]> OnClientUpdate(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 3)
        {
            Record(session, "ClientUpdate (0x11)", "too short to carry a sub", inner);
            return [];
        }

        ushort sub = BitConverter.ToUInt16(inner[1..3]);

        switch (sub)
        {
            case MonitorTimeDriftSub:
            {
                string drift = "(no value)";

                if (inner.Length >= 7)
                {
                    uint raw = BitConverter.ToUInt32(inner[3..7]);
                    float asFloat = BitConverter.Int32BitsToSingle(unchecked((int)raw));
                    drift = $"timeDrift=0x{raw:x8} (u32 {raw}, f32 {asFloat:0.###})";
                }

                Record(session, "ClientUpdate.MonitorTimeDrift (0x11/0x0044)",
                    $"{drift} — the reference's handler is commented out; no reply is correct",
                    inner);
                return [];
            }

            case BattlEyeRegistrationSub:
                Record(session, "ClientUpdate.UpdateBattlEyeRegistration (0x11/0x0050)",
                    "the client announcing its BattlEye registration; the reference has no handler",
                    inner);
                return [];

            default:
                Record(session, $"ClientUpdate (0x11/0x{sub:x4})",
                    "UNIDENTIFIED inbound ClientUpdate sub — no reference handler", inner);
                return [];
        }
    }

    /// <summary>
    /// <c>SetLocale</c> — <c>base.ts:2195</c>, one string. The click session's single packet was
    /// <c>3405000000656e5f5553</c> = <c>en_US</c>. The reference logs it and does nothing
    /// (<c>zonepackethandlers.ts:1580</c>).
    /// </summary>
    private static List<byte[]> OnSetLocale(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        string locale = TryReadString(inner[1..], out string value, out _) ? value : "(unreadable)";
        Record(session, "SetLocale (0x34)", $"locale=\"{locale}\"", inner);
        return [];
    }

    /// <summary>
    /// <c>LobbyGameDefinition.DefinitionsRequest</c> (<c>0x42 0x0001</c>) →
    /// <c>DefinitionsResponse</c> (<c>0x42 0x0002</c>). The reference answers with an EMPTY
    /// definitions blob — <c>{ definitionsData: { data: "" } }</c>,
    /// <c>zonepackethandlers.ts:1140-1150</c>. <c>byteswithlength</c> packs a u32 byte-count and
    /// then the inner schema, and the inner schema here is one string (u32 length + bytes), so an
    /// empty answer is <c>42 02 00 | 04 00 00 00 | 00 00 00 00</c> — eleven bytes.
    /// <b>UNPROVEN:</b> no capture contains a <c>0x42</c>. Switch:
    /// <see cref="AnswerLobbyGameDefinition"/>.
    /// </summary>
    private static List<byte[]> OnLobbyGameDefinition(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        ushort sub = inner.Length >= 3 ? BitConverter.ToUInt16(inner[1..3]) : (ushort)0xffff;

        if (sub != LobbyDefinitionsRequestSub)
        {
            Record(session, $"LobbyGameDefinition (0x42/0x{sub:x4})",
                "not DefinitionsRequest — nothing to answer", inner);
            return [];
        }

        if (!UseLobbyDefinitions)
        {
            Record(session, "LobbyGameDefinition.DefinitionsRequest (0x42/0x0001)",
                "reply switched OFF", inner);
            return [];
        }

        byte[] response = LobbyDefinitionsResponse();
        Answer(session, "LobbyGameDefinition.DefinitionsRequest (0x42/0x0001)",
            $"answered DefinitionsResponse {Convert.ToHexString(response).ToLowerInvariant()} "
                + "(empty definitions, as zonepackethandlers.ts:1145 sends)",
            inner);
        return [response];
    }

    /// <summary>The empty <c>LobbyGameDefinition.DefinitionsResponse</c>. Split out so
    /// <c>--selftest-console</c> can assert its eleven bytes offline.</summary>
    internal static byte[] LobbyDefinitionsResponse()
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(LobbyGameDefinitionBase);
        w.WriteUInt16(LobbyDefinitionsResponseSub);
        w.WriteUInt32(sizeof(uint));   // byteswithlength: the inner schema is 4 bytes long
        w.WriteUInt32(0);              // string data: zero-length
        return w.ToArray();
    }

    /// <summary>
    /// <c>ClientMetrics</c> — <c>base.ts:2265</c>, registered by the client
    /// (<c>registrations.md</c> <c>cPacketIdClientMetrics</c>) but with an EMPTY schema in the
    /// reference and no handler in its dispatch switch. 16 packets / 2,384 bytes in the click
    /// session. Recorded, never answered.
    /// <b>NOT the item-definition request</b> — that is <c>0x09</c> sub <c>0x0045</c>.
    /// </summary>
    private static List<byte[]> OnClientMetrics(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        Record(session, "ClientMetrics (0x45)",
            $"{inner.Length} B of telemetry; the reference schema is empty and it has no handler",
            inner);

        if (UseMetricStore)
        {
            AppendToSessionFile(session, "ClientMetrics.bin.txt",
                Convert.ToHexString(inner).ToLowerInvariant());
        }

        return [];
    }

    /// <summary>
    /// <c>ClientLog</c> — <c>base.ts:2339</c>, <c>{ string file, string message }</c>. <b>The
    /// loudest unhandled opcode by bytes and the most valuable</b>: 227 packets / 17,472 bytes in
    /// the click session, carrying <c>ClientStartTime.log</c>, <c>GroupFailure.log</c> and
    /// <c>ClientProc.log</c> — the client's own diagnostics, thrown away every session until now.
    /// The reference runs a FairPlay scan over the message and debug-prints it
    /// (<c>zonepackethandlers.ts:1243-1295</c>); it does not persist anything, which is the one
    /// place this server deliberately does MORE than the reference.
    /// </summary>
    private static List<byte[]> OnClientLog(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        ReadOnlySpan<byte> body = inner[1..];

        if (!TryReadString(body, out string file, out int consumed))
        {
            Record(session, "ClientLog (0x48)", "unreadable file field", inner);
            return [];
        }

        string message = TryReadString(body[consumed..], out string text, out _)
            ? text
            : string.Empty;

        _clientLogPackets++;
        _clientLogBytes += inner.Length;

        if (UseClientLogStore)
        {
            AppendToSessionFile(session, file, message);
        }

        // Once per (session, file): the census line a click-test is read for. The bodies are on
        // disk; repeating 227 of them into server.log would drown it.
        string key = $"{SessionKey(session)}|clientlog|{file}";
        Counters.TryGetValue(key, out long seen);
        Counters[key] = seen + 1;

        if (seen == 0)
        {
            Console.WriteLine(
                $"[TELEMETRY] {session.Remote}    ClientLog (0x48) \"{file}\" — the client is "
                    + $"uploading its own diagnostics; {(UseClientLogStore
                        ? $"stored under {SessionDirectory(session)}"
                        : "NOT stored (StoreClientLogs=false)")}");
            _clientLogFiles++;
        }

        _recorded++;
        return [];
    }

    /// <summary>
    /// <c>NpcCollision</c> — <c>base.ts:2379</c>, five <c>uint32</c>s (21 bytes with the opcode,
    /// which is exactly what the click session's packets measured). The reference comments that it
    /// fires when the player collides with an NPC or runs into an object, and it has NO handler.
    /// Recorded, never answered.
    /// </summary>
    private static List<byte[]> OnNpcCollision(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        string fields = "(short)";

        if (inner.Length >= 21)
        {
            fields = $"d1={BitConverter.ToUInt32(inner[1..5])} "
                + $"isNpc={BitConverter.ToUInt32(inner[5..9])} "
                + $"d3={BitConverter.ToUInt32(inner[9..13])} "
                + $"d4={BitConverter.ToUInt32(inner[13..17])} "
                + $"d5={BitConverter.ToUInt32(inner[17..21])}";
        }

        Record(session, "NpcCollision (0x58)",
            $"{fields} — the player walked into something; the reference has no handler", inner);
        return [];
    }

    /// <summary>
    /// <c>ClientInitializationDetails</c> — <c>base.ts:2554</c>, one <c>uint32</c>. The click
    /// session's single packet was <c>72100e0000</c> = 3600. The reference debug-prints it when it
    /// is non-zero and does nothing else (<c>zonepackethandlers.ts:1638</c>).
    /// </summary>
    private static List<byte[]> OnInitializationDetails(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        string value = inner.Length >= 5
            ? BitConverter.ToUInt32(inner[1..5]).ToString()
            : "(short)";

        Record(session, "ClientInitializationDetails (0x72)", $"unknownDword1={value}", inner);
        return [];
    }

    /// <summary>
    /// <c>Security</c> — <c>base.ts:2822</c>, one <c>uint32 code</c>. 22 packets in the click
    /// session. The reference has a handler and it is one <c>debug(packet)</c> line
    /// (<c>zonepackethandlers.ts:793-799</c>). Every distinct code is logged once, because a code
    /// changing is the only thing about this packet that would ever matter.
    /// </summary>
    private static List<byte[]> OnSecurity(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        uint code = inner.Length >= 5 ? BitConverter.ToUInt32(inner[1..5]) : 0;
        string key = $"{SessionKey(session)}|security|{code}";
        Counters.TryGetValue(key, out long seen);
        Counters[key] = seen + 1;
        _recorded++;

        if (seen == 0)
        {
            Console.WriteLine(
                $"[TELEMETRY] {session.Remote}    Security (0xa3) code={code} — reference "
                    + "behaviour is debug-only; recorded, not answered");
        }

        return [];
    }

    /// <summary>
    /// <c>VehicleCollision</c> — <c>base.ts:2962</c>, <c>{ transientId (2-bit length varint),
    /// float damage }</c>. The click session's one packet, <c>aa0784d7172be7a443</c>, decodes as a
    /// transient id plus <c>damage ≈ 329.8</c> — the player's vehicle hit something 44 s into the
    /// drop. The reference ignores anything at or under 100 damage and otherwise applies
    /// <c>damage * 4</c> to the vehicle (<c>zonepackethandlers.ts:1017-1030</c>).
    /// <b>Decoded and logged here; the damage itself is behind
    /// <see cref="ApplyVehicleCollisionDamage"/> and OFF, because vehicle health belongs to the
    /// vehicles agent this round.</b>
    /// </summary>
    private static List<byte[]> OnVehicleCollision(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 3)
        {
            Record(session, "VehicleCollision (0xaa)", "too short", inner);
            return [];
        }

        (uint transientId, int length) = ZoneMount.ReadUInt2b(inner[1..]);
        int at = 1 + length;
        float damage = inner.Length >= at + 4
            ? BitConverter.ToSingle(inner[at..(at + 4)])
            : 0f;

        uint charged = 0;
        string outcome;

        if (!UseVehicleCollisionDamage)
        {
            outcome = "NOT applied (ApplyVehicleCollisionDamage=false)";
        }
        else if (!ZoneVehicleRegistry.TryGetByTransientId(transientId, out VehicleInstance vehicle))
        {
            outcome = "no registered vehicle holds that transient id — dropped, as the "
                + "reference does (`if (!vehicle) return`)";
        }
        else
        {
            charged = ZoneVehicleResources.OnVehicleCollisionReport(session, vehicle, damage);
            outcome = charged == 0
                ? $"at or under the reference's {ZoneVehicleResources.VehicleCollisionFloor:0} "
                    + "floor — ignored"
                : $"applied x{ZoneVehicleResources.VehicleCollisionMultiplier:0} = {charged} "
                    + $"condition off {vehicle.Name} 0x{vehicle.CharacterId:x16}";
        }

        Record(session, "VehicleCollision (0xaa)",
            $"transientId={transientId} damage={damage:0.##} — {outcome}",
            inner);
        return [];
    }

    // -----------------------------------------------------------------------------------------
    // Logging + storage
    // -----------------------------------------------------------------------------------------

    /// <summary>A packet we decoded and deliberately did not answer — the reference's own
    /// behaviour for most of this family. First time per (session, packet) at full volume, then
    /// only at powers of ten, the same rule <c>LogUnhandledOnce</c> uses.</summary>
    private static void Record(
        ZoneSession session, string what, string detail, ReadOnlySpan<byte> inner)
    {
        _recorded++;
        Emit(session, "recorded", what, detail, inner);
    }

    /// <summary>A packet we answered on the wire.</summary>
    private static void Answer(
        ZoneSession session, string what, string detail, ReadOnlySpan<byte> inner)
    {
        _answered++;
        Emit(session, "ANSWERED", what, detail, inner);
    }

    private static void Emit(
        ZoneSession session, string verb, string what, string detail, ReadOnlySpan<byte> inner)
    {
        string key = $"{SessionKey(session)}|{what}";
        Counters.TryGetValue(key, out long seen);
        seen++;
        Counters[key] = seen;

        bool milestone = seen == 1;
        for (long p = 10; !milestone && p <= 1_000_000; p *= 10)
        {
            milestone = seen == p;
        }

        if (!milestone)
        {
            return;
        }

        string tail = seen == 1 ? string.Empty : $" (x{seen} now)";
        string hex = inner.Length == 0 ? string.Empty : $"  {Hex(inner)}";
        Console.WriteLine($"[TELEMETRY] {session.Remote}    {verb} {what}{tail} — {detail}{hex}");
    }

    private static string Hex(ReadOnlySpan<byte> data)
    {
        int shown = Math.Min(24, data.Length);
        string hex = Convert.ToHexString(data[..shown]).ToLowerInvariant();
        return data.Length > shown ? $"{hex}... (+{data.Length - shown})" : hex;
    }

    private static string SessionKey(ZoneSession session) =>
        $"{session.Remote}#{session.Character.CharacterId:x16}";

    /// <summary>
    /// <c>&lt;H1Z1_CLIENTLOG_DIR | .\out\clientlogs&gt;\&lt;yyyyMMdd-HHmmss&gt;_&lt;port&gt;\</c>.
    /// One directory per session so two testers, or two runs, never interleave into one file.
    /// Nothing here ever deletes or truncates (law 9): every write is an append.
    /// </summary>
    internal static string SessionDirectory(ZoneSession session)
    {
        string key = SessionKey(session);

        if (LogDirectories.TryGetValue(key, out string? existing))
        {
            return existing;
        }

        string directory = Path.Combine(
            ClientLogRoot,
            $"{DateTime.Now:yyyyMMdd-HHmmss}_{session.Remote.Port}");

        LogDirectories[key] = directory;
        return directory;
    }

    // =============================================================================================
    //  ROUND 24 (r24-hud-match) - WHERE CLIENT LOG UPLOADS GO.  IT IS NEVER THE WORKING DIRECTORY.
    //
    //  18:05 session, server.log L1524:
    //
    //     [TELEMETRY] cannot store client logs under
    //     C:\WINDOWS\system32\out\clientlogs\20260821-180556_60565: Access to the path ... is denied
    //
    //  The old resolution was `Path.Combine(Directory.GetCurrentDirectory(), "out", "clientlogs")`.
    //  Under the legacy launcher the working directory is wherever the shell happened to be -
    //  C:\WINDOWS\system32 for a shortcut, an elevated prompt, or a service. The client uploaded
    //  ClientMountLog.txt three times that session (L7291-7297, 0x48 ClientLog) and every byte was
    //  discarded; had this worked, the destruction of client/Logs\* at 18:15 (click-log
    //  report 0.1: 39 per-run files lost to the client's own start-up wipe) would not have
    //  mattered, because this is the safety net for exactly that.
    //
    //  A working directory is not a location. The ladder below is, at every rung.
    // =============================================================================================

    private static string? clientLogRoot;

    /// <summary>Why <see cref="ClientLogRoot"/> chose what it chose - printed once at boot.
    /// </summary>
    private static string clientLogRootReason = string.Empty;

    /// <summary>
    /// The root every session directory hangs off, resolved ONCE per process and never from the
    /// working directory:
    /// <list type="number">
    /// <item><c>H1Z1_CLIENTLOG_DIR</c> - the explicit override;</item>
    /// <item><c>&lt;H1Z1_OUT_DIR&gt;\clientlogs</c> - the wave-wide output directory;</item>
    /// <item><c>&lt;AppContext.BaseDirectory&gt;\out\clientlogs</c> - next to the binary, which is
    /// always writable by whoever could start it.</item>
    /// </list>
    /// <para>
    /// Each rung is PROBED (a directory create plus one appended probe line) before it is accepted,
    /// so a read-only or non-existent override falls through to the next one instead of losing the
    /// uploads the way round 23 did. The probe file is left in place - law 9, nothing here deletes
    /// anything.
    /// </para>
    /// </summary>
    internal static string ClientLogRoot
    {
        get
        {
            if (clientLogRoot is not null)
            {
                return clientLogRoot;
            }

            foreach ((string candidate, string why) in ClientLogRootCandidates())
            {
                if (IsWritable(candidate))
                {
                    clientLogRoot = candidate;
                    clientLogRootReason = why;
                    return candidate;
                }
            }

            // Unreachable in practice: the last rung is beside the executable. Kept so that the
            // property can never return null and a telemetry write can never take a session down.
            clientLogRoot = Path.Combine(AppContext.BaseDirectory, "out", "clientlogs");
            clientLogRootReason = "last resort beside the binary - every other rung refused a write";
            return clientLogRoot;
        }
    }

    private static IEnumerable<(string Path, string Why)> ClientLogRootCandidates()
    {
        if (Environment.GetEnvironmentVariable(ClientLogDirectoryVariable)
            is { Length: > 0 } explicitDir)
        {
            yield return (explicitDir, $"{ClientLogDirectoryVariable} is set");
        }

        if (Environment.GetEnvironmentVariable(OutputDirectoryVariable) is { Length: > 0 } outDir)
        {
            yield return (
                Path.Combine(outDir, "clientlogs"), $"{OutputDirectoryVariable} is set");
        }

        yield return (
            Path.Combine(AppContext.BaseDirectory, "out", "clientlogs"),
            "beside the binary (AppContext.BaseDirectory) - NOT the working directory");
    }

    /// <summary>Can this process actually create a file here? Answered by doing it, because the
    /// round-23 defect was a path that looked fine and threw on the first write.</summary>
    private static bool IsWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, ".h1z1-clientlog-probe"),
                $"{DateTime.Now:O} probe by pid {Environment.ProcessId}{Environment.NewLine}",
                NoBom);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Append one message to one uploaded file. Failures are reported once and never
    /// throw — a telemetry write must not be able to take a session down.</summary>
    private static void AppendToSessionFile(ZoneSession session, string file, string message)
    {
        string directory = SessionDirectory(session);
        string safe = SafeFileName(file);

        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, safe),
                message + Environment.NewLine,
                NoBom);
        }
        catch (Exception e)
        {
            string key = $"{SessionKey(session)}|clientlog-error";

            if (!Counters.ContainsKey(key))
            {
                Counters[key] = 1;
                Console.WriteLine(
                    $"[TELEMETRY] ⚠️ cannot store client logs under {directory}: {e.Message} "
                        + "— the packets are still decoded, only the bodies are lost");
            }
        }
    }

    /// <summary>
    /// The client names its own upload files (<c>ClientProc.log</c>, <c>GroupFailure.log</c>, …).
    /// That name reaches the filesystem, so it is a client-controlled path: keep the basename,
    /// keep only <c>[A-Za-z0-9._-]</c>, cap it, and never let it be empty or a dot-name.
    /// </summary>
    internal static string SafeFileName(string file)
    {
        string name = file.Replace('\\', '/');
        int slash = name.LastIndexOf('/');

        if (slash >= 0)
        {
            name = name[(slash + 1)..];
        }

        var builder = new StringBuilder(name.Length);

        foreach (char c in name)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        }

        string cleaned = builder.ToString().TrimStart('.');

        if (cleaned.Length == 0)
        {
            cleaned = "unnamed.log";
        }

        return cleaned.Length > 96 ? cleaned[..96] : cleaned;
    }

    /// <summary>
    /// The zone protocol's string: <c>u32 length | UTF-8 bytes</c>. Local copy so this file has no
    /// dependency on <c>ZonePacketHandler</c>'s private reader.
    /// </summary>
    internal static bool TryReadString(ReadOnlySpan<byte> body, out string value, out int consumed)
    {
        value = string.Empty;
        consumed = 0;

        if (body.Length < sizeof(uint))
        {
            return false;
        }

        uint length = BitConverter.ToUInt32(body[..sizeof(uint)]);

        if (length > (uint)(body.Length - sizeof(uint)))
        {
            return false;
        }

        value = Encoding.UTF8.GetString(body.Slice(sizeof(uint), (int)length));
        consumed = sizeof(uint) + (int)length;
        return true;
    }

    // -----------------------------------------------------------------------------------------
    // Live smoke (H1Z1_TELEMETRY_SMOKE)
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// The captured c2s bytes, verbatim from the 2026-08-20 21:16 click session's
    /// <c>[OPCODE] UNHANDLED</c> lines (<c>click-log-report.md</c>). Used by the live smoke and
    /// mirrored by <c>--selftest-console</c>; keeping ONE list means the offline test and the
    /// on-the-wire test cannot drift apart.
    /// </summary>
    internal static readonly (string Hex, string What)[] CapturedPackets =
    [
        ("0200", "ClientFinishedLoading 0x02"),
        ("07", "ClientLogout 0x07"),
        ("115000", "ClientUpdate.UpdateBattlEyeRegistration 0x11/0x0050"),
        ("1144000000c0bf", "ClientUpdate.MonitorTimeDrift 0x11/0x0044"),
        ("3405000000656e5f5553", "SetLocale 0x34 (en_US)"),
        ("420100", "LobbyGameDefinition.DefinitionsRequest 0x42/0x0001"),
        ("450100000000000000224e000000000000", "ClientMetrics 0x45"),
        ("4813000000436c69656e74537461727454696d652e6c6f670a0000006c6976652d736d6f6b65",
            "ClientLog 0x48 (ClientStartTime.log)"),
        ("58dbf8379100000000000000000000000000000000", "NpcCollision 0x58"),
        ("72100e0000", "ClientInitializationDetails 0x72"),
        ("a38d240000", "Security 0xa3"),
        ("aa0784d7172be7a443", "VehicleCollision 0xaa"),
        ("090800", "Command.InteractCancel 0x09/0x0008"),
        ("091600", "Command.FreeInteractionNpc 0x09/0x0016"),
        ("094c00", "Command.SetInWater 0x09/0x004c"),
        ("094d00", "Command.ClearInWater 0x09/0x004d"),
    ];

    private static readonly bool SmokeRequested =
        Environment.GetEnvironmentVariable("H1Z1_TELEMETRY_SMOKE") is { Length: > 0 } v
        && v is not ("0" or "false" or "FALSE");

    private static readonly HashSet<ulong> SmokeDone = [];

    /// <summary>
    /// <c>H1Z1_TELEMETRY_SMOKE=1</c> — replay every captured c2s packet in
    /// <see cref="CapturedPackets"/> through the REAL routing
    /// (<c>ZonePacketHandler.HandleZonePacketForTest</c>, i.e. in at <c>HandleTunnelled</c> on
    /// channel 0) on a live in-world session, and put any replies on the wire.
    ///
    /// <para>
    /// A bot cannot produce these packets — it has no BattlEye, no locale announce, no upload of
    /// its own logs. But the half this server owns (route, decode, record, answer) is exactly the
    /// half a bot session CAN carry, if something hands it the bytes the retail client sent. Fires
    /// ONCE per character, on the first position update after the world releases (law 7). Costs
    /// one boolean test per position update when the variable is unset.
    /// </para>
    /// </summary>
    public static List<byte[]> SmokeOnPositionUpdate(ZoneSession session)
    {
        if (!UseTelemetry || !SmokeRequested || !session.WorldReleased)
        {
            return [];
        }

        if (!SmokeDone.Add(session.Character.CharacterId))
        {
            return [];
        }

        Console.WriteLine(
            $"[TELEMETRY] SMOKE {session.Remote}: replaying {CapturedPackets.Length} captured c2s "
                + "packet(s) through the real routing");

        var replies = new List<byte[]>();
        int answered = 0;

        foreach ((string hex, string what) in CapturedPackets)
        {
            List<byte[]> answer =
                ZonePacketHandler.HandleZonePacketForTest(session, Convert.FromHexString(hex));

            if (answer.Count > 0)
            {
                answered++;
                replies.AddRange(answer);
            }

            Console.WriteLine(
                $"[TELEMETRY] SMOKE -> {what}  wire={hex}  <- {answer.Count} packet(s)"
                    + (answer.Count > 0 ? $" first opcode 0x{answer[0][0]:x2}" : string.Empty));
        }

        Console.WriteLine(
            $"[TELEMETRY] SMOKE {session.Remote}: {CapturedPackets.Length} replayed, {answered} "
                + "answered on the wire, 0 dropped in silence");

        return replies;
    }

    // -----------------------------------------------------------------------------------------
    // Boot self-check
    // -----------------------------------------------------------------------------------------

    /// <summary>One boot line naming every opcode this file now answers, so a click-test log can
    /// be read for it. Called from <c>Program.cs</c> beside the other boot checks.</summary>
    public static void SelfCheck()
    {
        Console.WriteLine(
            $"[TELEMETRY] self-check: enabled={Enabled} storeClientLogs={StoreClientLogs} "
                + $"lobbyDefinitions={AnswerLobbyGameDefinition} "
                + $"freeInteractionEcho={EchoFreeInteractionNpc} logoutRetire={RetireOnClientLogout} "
                + $"vehicleCollisionDamage={ApplyVehicleCollisionDamage} "
                + $"storeMetrics={StoreClientMetrics}");

        Console.WriteLine(
            "[TELEMETRY] c2s opcodes now handled: 0x02 ClientFinishedLoading, 0x07 ClientLogout, "
                + "0x11/0x0044 MonitorTimeDrift, 0x11/0x0050 UpdateBattlEyeRegistration, "
                + "0x34 SetLocale, 0x42/0x0001 LobbyGameDefinition.DefinitionsRequest (ANSWERED), "
                + "0x45 ClientMetrics, 0x48 ClientLog (STORED), 0x58 NpcCollision, "
                + "0x72 ClientInitializationDetails, 0xa3 Security, 0xaa VehicleCollision, "
                + "0x09/0x0008 InteractCancel, 0x09/0x0016 FreeInteractionNpc (ANSWERED), "
                + "0x09/0x004c SetInWater, 0x09/0x004d ClearInWater. "
                + "0x09/0x0015 PlayerSelect is the inventory agent's.");

        // ROUND 24 - resolve it here, at boot, so the path is in the log BEFORE the first upload
        // arrives and a wrong one can be seen without waiting for a warning. The getter probes each
        // rung with a real write, so this line is a proof and not an intention.
        string root = ClientLogRoot;

        Console.WriteLine(
            $"[TELEMETRY] client log uploads (0x48) are stored under {root} "
                + $"({clientLogRootReason}) - set {ClientLogDirectoryVariable} or "
                + $"{OutputDirectoryVariable} to move them. Nothing here is ever deleted.");

        if (root.StartsWith(Directory.GetCurrentDirectory(), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(
                "[TELEMETRY] note: that root is inside the current working directory "
                    + $"({Directory.GetCurrentDirectory()}). It was still chosen by a real write "
                    + "probe, not by Directory.GetCurrentDirectory() - the round-23 defect "
                    + @"(server.log L1524, C:\WINDOWS\system32\out\clientlogs, access denied) was "
                    + "the cwd being USED as the path.");
        }
    }
}
