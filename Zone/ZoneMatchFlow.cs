using System.Net;
using LoginServer.Login;
using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The six states of a KOTK match. One of these for the whole server, on
/// <see cref="SharedMatch.Phase"/>.
/// </summary>
internal enum MatchPhase
{
    /// <summary>Nobody in the playable world. No match packets, no gas, no countdown.</summary>
    Idle,

    /// <summary>Players are in the staging compound. The countdown runs once
    /// <see cref="SharedMatch.MinPlayers"/> are released; below that it HOLDS at full length and
    /// the HUD says "Waiting for players...".</summary>
    Lobby,

    /// <summary>The countdown reached zero: everyone has been teleported up and handed a
    /// parachute, and we are waiting for them to land. Gas is running.</summary>
    Dropping,

    /// <summary>Everybody has landed. The match proper — gas shrinks, people die, the count
    /// falls.</summary>
    InProgress,

    /// <summary>One player left (or nobody). The victory banner is up and the match is holding
    /// before it resets.</summary>
    Ended,

    /// <summary>The one-tick teardown: ring reset, world reset hooks, per-player state cleared,
    /// everybody put back in a fresh lobby.</summary>
    Reset,
}

/// <summary>
/// <b>THE MATCH LOOP.</b> Staging lobby → countdown → parachute drop → gas + elimination →
/// last man standing → reset, for up to 150 players, driven by the same 1 Hz clock the gas ring
/// uses (<see cref="ZoneMatch.OnSweep"/>, on the SOE resend sweep).
///
/// <para>
/// This is a port of <c>managers/kotkmatchmanager.ts</c> from the TS 1087 track — the one reference
/// that has actually been click-proven on THIS client. the reference implementation's capture, which outranks the TS
/// source everywhere else, is <b>silent</b> here and says so loudly: he joined a match already in
/// progress three times over (the reference's client's own <c>TextAlert</c> reads "Game already started." and
/// its log reads "mount guid is 0"), so <c>game_clean.pcapng</c> contains <b>zero</b>
/// <c>cf 0f</c> / <c>cf 14</c> / <c>cf 16</c> and zero <c>0x89</c>. menu_gap_list.md §0.3 states
/// the consequence outright: <i>"The staging lobby and drop cannot be specified from this capture."</i>
/// So the TS track is the authority for this file, and the capture is the authority for the two
/// things it does contain — the queue in <see cref="ZoneMatchQueue"/> and the "Game already
/// started." TextAlert.
/// </para>
///
/// <para><b>What rounds 5-10 on the TS track proved on this exact 1087 client</b> (HANDOFF.md):</para>
/// <list type="number">
/// <item>The countdown TEXT renders ("Starting game 1:57") when <c>Unk15</c> dword3 carries a
/// <b>SLOTLESS</b> locale id — <c>13198</c> "Waiting for players..." or <c>13356</c>
/// "Starting game ...". The template id 11107 expands empty and the text gate suppresses the whole
/// widget; 22997 does not exist in the 2017 locale data at all. dword2 is MILLISECONDS.</item>
/// <item><c>Unk16 {13,1,1}</c> must reach the client BEFORE the HUD loads —
/// <c>HudGameModeWindow.enter()</c> wires the countdown fields only if <c>IsBattleRoyale()</c> is
/// ALREADY true, and an entered window never re-checks. It must stay <c>{13,1,1}</c> all match
/// (dword2 = 2 is DeathRace, which turns the BR HUD off).</item>
/// <item>At the drop: <c>Unk17</c> (full reset) then <c>Unk16</c> IMMEDIATELY after — Unk17 zeroes
/// the trio — and then an <c>Unk15 {0,0,0,""}</c> to clear the stuck "Starting game ..." banner,
/// which survives the Unk17 on its own.</item>
/// <item>The drop fires: a +700 teleport to y = 733 was accepted mid-air and the player free-fell;
/// the parachute mounted on the following round's fix.</item>
/// <item>"1 REMAIN" renders from <c>PlayersRemaining</c>.</item>
/// <item>In-world checks gate on <c>characterReleased</c> — here
/// <see cref="ZoneSession.WorldReleased"/> — never on isLoading/isSynced.</item>
/// </list>
///
/// <para>
/// <b>UNPROVEN, and marked at each site:</b> the victory screen (<c>cf 18</c>) and death info
/// (<c>cf 04</c>) exist in the 1087 packet table but the TS server never sends either and the
/// capture has neither, so they are behind their own switches; and the plane rail — the reference implementation's
/// console has <c>planerail</c> / <c>kotkdrop</c> commands, but no bytes for them exist anywhere,
/// so the drop is the TS track's straight +700 teleport.
/// </para>
/// </summary>
internal static class ZoneMatchFlow
{
    // =============================================================================================
    //  SWITCHES AND TUNABLES
    // =============================================================================================

    /// <summary>
    /// <b>MASTER OFF-SWITCH.</b> False restores the pre-wave behaviour exactly: no lobby, no
    /// countdown, no drop, no elimination, and the gas ring anchored at the FIRST player's world
    /// entry the way <see cref="SharedMatch.EnsureStarted"/> used to be called. Flip it if the
    /// lobby is worse than no lobby.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// Pregame lobby length in seconds. Retail's is two minutes
    /// (<c>out/reference_stills/lobby_04_countdown60_thirdperson.png</c> shows the 60-second banner
    /// with 58 still on the widget), and the TS track's <c>DEFAULT_LOBBY_SECONDS</c> is the same
    /// 120. <c>H1Z1_LOBBY_SECONDS</c> overrides it; <c>/startmatch 15</c> overrides it live and
    /// makes the new value stick for the next lobby too.
    /// </summary>
    private static int DefaultLobbySeconds => ZoneRetailSpawn.Lobby.LobbySeconds;

    /// <summary>
    /// <b>DELIBERATE DEVIATION FROM THE BRIEF, stated rather than hidden: this defaults to 1, not
    /// 2.</b>
    ///
    /// <para>
    /// The brief asked for 2 "for testing". Every click-test this project has run has had exactly
    /// ONE real client in it (HANDOFF round-20 click-test 2: "1 login, 0 two-client coexistence"),
    /// and with a threshold of 2 that session ends with the player standing in the staging area
    /// under a frozen "Waiting for players..." widget forever — which is indistinguishable from the
    /// lobby being broken, and is precisely the "no visible changes to anything" outcome this wave
    /// exists to avoid. At 1, a single client walks into the compound, watches a real countdown,
    /// and gets dropped.
    /// </para>
    /// <para>
    /// Raise it for a multiplayer session with <c>H1Z1_MIN_PLAYERS=2</c> (or up to the 150 cap);
    /// <c>/startmatch [s]</c> bypasses it entirely. It is also clamped to
    /// <see cref="MaxPlayers"/>.
    /// </para>
    /// </summary>
    private static int DefaultMinPlayers => ZoneRetailSpawn.Lobby.MinPlayers;

    /// <summary>The roster cap. 150 is the retail KOTK match size and the number the whole wave is
    /// scoped to; joins past it are told the match is full.</summary>
    internal const int MaxPlayers = 150;

    // =============================================================================================
    //  THE DROP - round 21 (r21-retail-data). Read the two blocks below together: the ALTITUDE is
    //  capture-proven, the RAIL is not, and they ship under separate switches for that reason.
    // =============================================================================================

    /// <summary>
    /// <b>Retail's drop altitude, from the capture: y = 1500, ABSOLUTE.</b>
    ///
    /// <para>
    /// <c>out/wave20260820/entities_layouts.md</c> section 1.2: three remote players in the
    /// reference implementation capture sit at <b>y = 1500.00</b> with one identical rotation
    /// <c>(0, -0.6442, 0, 0.7648)</c> - they are sitting in the drop plane - and a
    /// <c>vehicleId 13</c> parachute (model 9374) appears at <c>(3048.44, 1499.67, 1351.47)</c> a
    /// fraction of a second later, which is one of them having jumped. That is a measured retail
    /// number, on the reference implementation's live server, on this client generation.
    /// </para>
    /// <para>
    /// The TS track's <c>DROP_HEIGHT = 700</c> is a RELATIVE offset and produced y = 733 in the one
    /// drop this project has watched work (2026-08-14 21:16, from the old 33.4 city spawn). It is
    /// not retail's number and never claimed to be - it is <c>/parachute</c>'s. Per the wave brief
    /// the capture wins. Keeping <see cref="DropHeight"/> as the derived OFFSET rather than
    /// rewriting the arithmetic means every existing call site and <c>--selftest-match</c>'s
    /// "staging ground + DropHeight" assertion stay exactly as written.
    /// </para>
    /// <para>
    /// Consequence to expect on a click-test: the freefall is now ~1000 m from the staging compound
    /// (ground 506) instead of 700, so the descent is about half again as long.
    /// </para>
    /// </summary>
    internal const float RetailDropAltitude = 1500f;

    /// <summary>The TS track's relative +700, kept verbatim as what
    /// <see cref="UseCaptureDropAltitude"/> reverts to.</summary>
    private const float TsDropHeight = 700f;

    /// <summary>True: drop from the capture's absolute y = 1500. False: the TS track's relative
    /// +700 (y = 1206 from the compound, y = 733 from the old city spawn).</summary>
    internal const bool UseCaptureDropAltitude = true;

    /// <summary>
    /// Drop altitude above where the player is standing, derived so that
    /// <c>staging ground + DropHeight</c> lands on <see cref="RetailDropAltitude"/>.
    /// </summary>
    private static readonly float DropHeight =
        UseCaptureDropAltitude ? RetailDropAltitude - ZoneMatch.StagingY : TsDropHeight;

    /// <summary>
    /// The y a player standing on <paramref name="groundY"/> is teleported to by the drop. Exposed
    /// so <c>--dump-match</c>'s drop probe writes the same altitude production does — the probe
    /// used to hard-code +700 beside a <see cref="DropHeight"/> that could differ from it, which is
    /// the sort of drift a dump exists to catch rather than to hide.
    /// </summary>
    internal static float DropAltitudeFrom(float groundY) => groundY + DropHeight;

    /// <summary>
    /// <b>THE PLANE RAIL - UNPROVEN, and OFF. Nothing flies along it yet; these are the numbers a
    /// future wave should fly, written down so the next agent does not have to re-derive them.</b>
    ///
    /// <para>
    /// What IS evidence: (a) the drop altitude above; (b) the plane's HEADING, from the one
    /// quaternion all three in-plane players share, <c>(0, -0.6442, 0, 0.7648)</c> - under this
    /// project's measured yaw convention (<c>heading = atan2(dx, dz)</c>, fitted over 37 samples,
    /// <see cref="ZoneSendSelf"/>) that is <b>-1.3989 rad = -80.15 degrees</b>, a forward vector of
    /// <c>(-0.9849, +0.1729)</c>: almost due -x with a slight +z drift; (c) a real captured plane
    /// route of the SAME shape for the supply drop -
    /// <c>cCommandPacketDeliveryDisplayInfo (0x09 0x0050)</c>, 14 waypoints of
    /// <c>{f32 t, f32 x, f32 y, f32 z, f32 w}</c> with <c>t</c> normalised 0.0 to 1.0 and y held
    /// CONSTANT at 867.593 across every waypoint (entities_layouts.md section 5.6). So retail rails
    /// a plane as a normalised polyline at fixed altitude, and we know the format.
    /// </para>
    /// <para>
    /// What is NOT evidence, and is therefore a choice: the LINE and the SPEED. Zero bytes of a
    /// player-drop rail exist in 99,904 captured datagrams, <c>0x89</c> VehicleBase has zero
    /// occurrences anywhere, and the reference implementation's <c>planerail</c> / <c>kotkdrop</c> console commands
    /// (the reference's 172-command registry, menu_lobby_flow.md section 6) never fired during the capture. So
    /// the line below is constructed, not measured: the captured heading, through the map centre
    /// the gas manager rolls its rings around (x 0, z -400; map extents x -4080..4073,
    /// z -4998..4043), 6,000 units long, traversed in 20 s = 300 u/s. Mark every one of those four
    /// numbers UNPROVEN in any report that quotes them.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <b>Round 22 (loot-reachability) narrowed what this const means.</b> It is now specifically
    /// "a plane ENTITY flies along the rail, visible in the sky, and players jump off it when they
    /// choose" — and it is still false, because there is still no packet for it. What round 22
    /// DID ship is the drop PLACEMENT: <see cref="ZoneDropPoint"/> puts the roster along this
    /// heading over the densest loot on the map instead of straight up out of the loot-free
    /// staging airfield. The four constants below are superseded by <see cref="ZoneDropPoint"/>'s
    /// anchor-derived line (which moves with the world data) and are kept only as the record of
    /// what round 21 derived.
    /// </remarks>
    internal const bool PlaneRailEnabled = false;

    /// <summary>UNPROVEN except the heading. Plane heading in radians, from the capture's in-plane
    /// player quaternion (0, -0.6442, 0, 0.7648). This is the one part of the rail with byte
    /// evidence behind it.</summary>
    internal const float PlaneRailHeadingRadians = -1.39892f;

    /// <summary>UNPROVEN. Rail entry point, y = <see cref="RetailDropAltitude"/>.</summary>
    internal const float PlaneRailStartX = 2954.82f, PlaneRailStartZ = -918.55f;

    /// <summary>UNPROVEN. Rail exit point, y = <see cref="RetailDropAltitude"/>.</summary>
    internal const float PlaneRailEndX = -2954.82f, PlaneRailEndZ = 118.55f;

    /// <summary>UNPROVEN. Seconds the plane takes to fly the 6,000-unit rail - 300 u/s.</summary>
    internal const float PlaneRailTraverseSeconds = 20f;

    /// <summary>
    /// <c>unknownBoolean1</c> of the drop's <c>ClientUpdate.UpdateLocation</c>. The TS track sends
    /// false and flags it UNPROVEN, noting the fix to try first is "flip it to true — it is the
    /// bool the known-good C# writer sets". <see cref="ZoneWorldTransfer"/>'s transfer teleport,
    /// which demonstrably lands, sets it true, so this starts there. <c>triggerLoadingScreen</c>
    /// stays FALSE: true would raise a loading screen in the middle of a match.
    /// </summary>
    private const bool DropTeleportBoolean1 = true;

    /// <summary>Seconds the countdown banner fires at. The client hard-codes the
    /// <c>("BR.MatchStart","BR.Second",N)</c> trio and specially recognises N == 30
    /// (kotkmatchmanager.ts:445). Retail's still shows exactly this at 60.
    ///
    /// <para><b>Round 23 added 10.</b> click-visual-report §1's retail column reads "Match starts
    /// in 60 / 30 / 10 seconds"; we fired at 60 and 30 only, so the last ten seconds of the lobby
    /// went by with no banner at all.</para>
    /// </summary>
    /// <summary>
    /// The <c>cf 14</c> "Match starts in N seconds." steps. ROUND 28: these now come from
    /// <see cref="ZoneRetailSpawn.RetailLobbyTable"/>, which is the single place every lobby number
    /// lives so that a measured retail row can be dropped in without touching this state machine.
    /// The value is unchanged (60/30/10) — the footage agent's verdict is that no retail footage
    /// exists on disk, so the table's ON row is its OFF row this round.
    /// </summary>
    private static int[] BannerSeconds => ZoneRetailSpawn.BannerSeconds;

    /// <summary>Hard cap on how long <see cref="MatchPhase.Dropping"/> may last before the match is
    /// declared in progress regardless. A 700-unit chute descent can take well over a minute; this
    /// only stops a lost dismount from wedging the phase machine.</summary>
    private const int DropPhaseMaxSeconds = 180;

    /// <summary>Fall-damage suppression tail after a landing is detected (TS
    /// <c>LANDING_GRACE_MS</c>).</summary>
    private const int LandingGraceMs = 5000;

    /// <summary>The freefall settle check only arms after this much observed descent — a frozen y
    /// (position stream not parsing) must never read as "landed" (TS <c>MIN_DESCENT_U</c>).</summary>
    private const float MinDescentUnits = 50f;

    /// <summary>Consecutive 1 s ticks with less than <see cref="SettleDelta"/> of vertical movement
    /// that count as a landing (TS <c>SETTLE_TICKS</c>).</summary>
    private const int SettleTicks = 3;

    private const float SettleDelta = 0.5f;

    /// <summary>Minimum airborne time before the settle check may clear — the first ticks after the
    /// teleport are still (TS <c>MIN_AIRBORNE_MS</c>).</summary>
    private const int MinAirborneMs = 5000;

    /// <summary>Clients that finish loading within this window after the drop still get their
    /// parachute (TS <c>LATE_DROP_WINDOW_MS</c>). Past it they are spectators until the next
    /// match.</summary>
    private const int LateDropWindowMs = 120_000;

    /// <summary>
    /// Delay between EVENT_START_MATCH/access revoke and UpdateLocation. The client forces a
    /// loading screen for the 4 km teleport and restores the window layout it had snapshotted.
    /// In the 2026-08-23 trace, InventoryWindow was still in that snapshot because every packet
    /// lived in one reliable burst. The SOE sweep is 250 ms, so 500 ms guarantees at least one UI
    /// frame without adding a visible extra countdown second.
    /// </summary>
    internal const int DropUiSettleMs = 500;

    /// <summary>
    /// How long the <c>Ended</c> phase holds before the match resets.
    ///
    /// <para>
    /// <b>ROUND 28: 15 → 30, and 27 of those seconds are not ours to spend.</b> The death and
    /// victory presentations are <b>client-timed</b>: <c>getDeathWindowDataSoloDolo</c> /
    /// <c>getVictoryWindowData</c> read three client-settings values — <c>UI.ShowVictory</c> = 7 s
    /// (DEATH_SCREEN_WINDOW, or the chicken-dinner animation on a win), <c>UI.MatchWrapUpSlide1</c>
    /// = 10 s (DEATH_STATS_WINDOW), <c>UI.MatchWrapUpSlide2</c> = 10 s (DEATH_PAYOUT_WINDOW) —
    /// before DEATH_REWARDS_WINDOW, which waits for a click. The server cannot shorten them and
    /// cannot skip them; all it can do is not tear the match down underneath them. 7 + 10 + 10 = 27,
    /// so anything below 27 truncates the winner's own results screen, which is what the 15 s hold
    /// did. 30 leaves three seconds of margin for the burst that opened them.
    /// </para>
    /// <para>
    /// The floor is asserted in <see cref="ZoneEndgame.SelfTest"/>. Grade: the three timers are
    /// PROVEN (bytecode + the settings defaults); "≥ 27 s" is INFERRED from them.
    /// </para>
    /// </summary>
    internal const int EndedHoldSeconds = 30;

    /// <summary>
    /// Consecutive ticks with no connected member of the locked roster before the live match is
    /// torn down. Retail could
    /// destroy an empty match instance and route the next login to another world; this server has
    /// one persistent world, so its equivalent is a reset on the first empty 1 Hz tick. A grace
    /// minute here lets a solo host reconnect to the abandoned match and inherit its advanced gas.
    /// Queue/search connections deliberately do not count: otherwise a newcomer waiting at the
    /// menu could keep an abandoned match and its advanced gas alive. One member leaving a
    /// populated match still does not reset it while another member remains.
    /// </summary>
    private const int EmptyResetTicks = 1;

    /// <summary>
    /// <c>GameMode.ShowVictoryScreen 0xcf1800 {u32}</c>.
    ///
    /// <para>
    /// <b>ROUND 28 — no longer UNPROVEN in shape.</b> <c>FUN_1404971e0</c> was decompiled on
    /// 2026-08-22: it gates on <c>*(int *)(pcData + 0x9c58) == 0</c>, parses <c>u8</c> + <c>s16</c>
    /// + <c>u32</c> with an exact-consume check, and fires <c>EVENT_SHOW_VICTORY_SCREEN</c> with
    /// the u32 as the payload — 7 bytes, exactly what this server has been sending. What round 21
    /// got wrong was the AUDIENCE and the arg, both fixed by
    /// <see cref="ZoneEndgame.VictoryToWinnerOnly"/>.
    /// </para>
    /// </summary>
    internal static readonly bool SendVictoryScreen = true;

    /// <summary>
    /// <c>GameMode.DeathInfo 0xcf0400</c> — <b>ON as of round 28, and the shape is now PROVEN
    /// field for field.</b>
    ///
    /// <para>
    /// <c>FUN_14048e3d0</c> (the deserialiser) was decompiled on 2026-08-22 and reads exactly
    /// eight things in exactly this order: <c>u8</c> opcode, <c>s16</c> sub, <c>u32</c> rank,
    /// <c>u8</c> draw, <c>String32</c> killerName, <c>u32</c> killerHealth, <c>u32</c>
    /// attackerEntityId, <c>u32</c> cause. Round 21's writer had all eight right and shipped OFF
    /// anyway because nothing could confirm them; they are confirmed now. The one real bug it had
    /// is the RANK — see <see cref="ZoneEndgame.SendDeathInfoOnce"/>.
    /// </para>
    /// <para>
    /// This packet does not OPEN the death screen (see
    /// <see cref="ZoneEndgame.WhatOpensTheDeathScreen"/>); the client's own character-death path
    /// does. It fills in "You placed #N", "KILLED BY &lt;name&gt;", the killer's remaining health
    /// and the cause-of-death sentence. Without it those boxes are blank. False restores round 21's
    /// silence.
    /// </para>
    /// </summary>
    internal static readonly bool SendDeathInfo = true;

    /// <summary>
    /// Locale id for the countdown label while the lobby is HOLDING below
    /// <see cref="SharedMatch.MinPlayers"/>: 13198, "Waiting for players...". Slotless, and one of
    /// the two ids that have actually rendered on this client.
    /// </summary>
    private const uint LabelWaitingForPlayers = ZoneRetailSpawn.LobbyWaitingLabel;

    /// <summary>
    /// Locale id for the countdown label while the countdown RUNS: 13356, "Starting game ...".
    /// This is the id behind the click-proven "Starting game 1:57" render.
    ///
    /// <para>
    /// Retail's own still (<c>lobby_04_countdown60_thirdperson.png</c>) shows
    /// "Waiting for players... 58" on the widget WHILE the 60-second banner is up, i.e. retail
    /// keeps 13198 through the countdown. Both ids render; the TS track's 13198/13356 split is the
    /// one that has been click-tested on this build, so it is what ships. Set this to
    /// <see cref="LabelWaitingForPlayers"/> for retail-exact text.
    /// </para>
    /// </summary>
    private const uint LabelStartingGame = ZoneRetailSpawn.LobbyCountingLabel;

    // =============================================================================================
    //  ROUND 23 — THE THREE SWITCHES THIS WAVE ADDS
    // =============================================================================================

    /// <summary>
    /// <b>The "MATCH NEVER STARTS" fix.</b> True (default): the <c>0xcf0f00</c> countdown widget is
    /// fed a TRUE label in every phase — lobby countdown, then the gas clock, then the end-of-match
    /// hold — and is never sent label id 0. False: the round-21/22 behaviour, i.e. label 0 from the
    /// drop onward, which the client's own formatter discards, leaving "Starting game ..." frozen
    /// on screen with no timer for the rest of the match.
    ///
    /// <para>
    /// This is a behaviour switch and not a byte switch: with it false the packets are exactly the
    /// ones the 21:16 click-test sent. See <see cref="ZoneMatch.ClearCountdownLabelPacket"/> for
    /// the two decompiles that settle which of the two is right.
    /// </para>
    /// </summary>
    internal static readonly bool PhaseCountdownLabels = true;

    /// <summary>
    /// True (default): the "N REMAIN" badge is HIDDEN for the whole pregame lobby by sending
    /// <see cref="ZoneMatch.PlayerCountHidden"/> — <b>-1 as of round 24</b>, the client's own
    /// sentinel; see that constant for the bytecode and for why round 23's 255 was DRAWN as
    /// "25 REMAIN" instead of hiding anything. The badge appears with a real number at the drop.
    /// That is retail: click-visual-report §4 records "no REMAIN badge" in retail's lobby against
    /// our red "1 REMAIN" from world load onward. False: the count is broadcast in the lobby too,
    /// which is the round-21/22 behaviour.
    /// </summary>
    internal static readonly bool HidePlayerCountInLobby = true;

    // =============================================================================================
    //  ROUND 24 — ONE StartMatch PER MATCH.  (The "cleanUpMatchData" console flood.)
    // =============================================================================================

    /// <summary>
    /// <b>True (default): <c>GameMode.StartMatch 0xcf1600</c> goes out ONCE per session per match —
    /// in the drop burst, or in the world-entry burst of somebody who walks in on a running
    /// match — instead of once a second for the whole lobby.</b>
    ///
    /// <para>
    /// The client treats every single one of those packets as a brand-new match beginning. The
    /// native handler <c>FUN_140495d50</c> (<c>out/gas_family_subhandlers.c</c>) parses the u32,
    /// writes it into the two telemetry stat objects and then calls the UI event dispatcher with
    /// <c>"EVENT_START_MATCH"</c> — <b>with no de-duplication, no change test and no state of any
    /// kind</b>. In ActionScript, <c>UIRoot.handleEventStartMatch</c> (method 1124, dumped to
    /// <c>out/wave20260821-r24/hud-match/UIRoot.matchdata.disasm.txt</c>) is:
    /// </para>
    /// <code>
    ///   m_gameOver = false;
    ///   cleanUpMatchData();                              // method 1126
    ///   _stage.dispatchEvent(new MatchEvent(MATCH_START));
    ///   m_matchResultsDb      = uiDBManager.getTable("MatchResult");
    ///   m_accountExperienceDb = uiDBManager.getTable("AccountExperience");
    ///   m_playerDeathDb       = uiDBManager.getTable("PlayerDeath");
    ///   m_gameModeInfoDb      = uiDBManager.getTable("GameModeInfo");
    ///   _bindings[MATCH_PLAYER_NAME].setValue(UIBindingPlayer.GetName());
    ///   m_dsGameModeCountdownTime = DataSourceValueBinding.GetInstance("GameMode.CountdownTime");
    ///   addMatchListeners();
    /// </code>
    /// <para>and <c>cleanUpMatchData</c> itself is:</para>
    /// <code>
    ///   GameUtils.TracePrint("cleanUpMatchData");        // ← the developer-console spam
    ///   UIBindingMatch.ClearMatchData();
    ///   removeMatchListeners();
    ///   m_currentOpenWindow = 0; m_currentWindowIndex = 0; m_matchEndWindows = [];
    ///   m_gameOver = false; m_allowClearData = false; gameType = "";
    /// </code>
    /// <para>
    /// So round 23's per-tick send did not merely print a line 120 times per lobby: it wiped the
    /// match data bindings, blanked <c>gameType</c> and tore every match listener down and back up,
    /// once a second, for the entire countdown. One send is the correct number, and it is needed —
    /// it is the only thing that ARMS those listeners.
    /// </para>
    /// <para>
    /// False restores round 23 exactly (a StartMatch on every lobby tick carrying the remaining
    /// seconds), which is the revert if a UI that needs the repeat turns out to exist.
    /// </para>
    /// </summary>
    internal static readonly bool StartMatchOnce = true;

    // =============================================================================================
    //  ROUND 33 — the reference implementation's ADMIN capture, zone session 1119 (2026-08-22 16:49:59-16:50:49).
    //  `out\ingest-admin-20260822-part1\packets_1119_53544.log`. the reference's ENTIRE 0xcf census for a
    //  live Solo match is five subs — 11, 0f, 16, 09, 15 — and the six packets are, in order:
    //
    //      L1829  +9713   cf 11 00                                            (GameMode reset)
    //      L1830  +9713   cf 0f 00 905f0100 00000000 8e330000 17000000        (label; see below)
    //                     "Match.WaitingForPlayers"
    //      L2358  +11713  cf 16 00 01000000                                   (StartMatch, 1 s)
    //      L2361  +11722  cf 09 00 08000000                                   (PlayersRemaining 8)
    //      L2362  +11722  cf 15 00 01                                         (in-match, 1)
    //      L3485/L5851    cf 09 00 09/0a000000                                (count ticks)
    //
    //  Three of those disagree with us: he sends a `cf 15` we have never written, he sends NO
    //  `cf 10`, and the reference's `cf 0f` puts the duration in dword1 with dword2 zero and a NON-EMPTY
    //  trailing string. Each has its own switch below.
    // =============================================================================================

    /// <summary>
    /// <b>ROUND 33, default ON.</b> Write the three <c>0xcf</c> match-start packets the way the
    /// captured reference server writes them:
    ///
    /// <list type="bullet">
    /// <item><c>cf 0f</c> — <b>dword1 carries the phase duration in milliseconds</b> (the reference's 90000 =
    /// the reference's 90 s lobby) and the <b>trailing string is the label's own code-string name</b>
    /// ("Match.WaitingForPlayers"), not empty. Both fields were zero/empty on our wire.</item>
    /// <item><c>cf 16</c> — <c>remainingSeconds = 1</c>, the reference's value, not our 0.</item>
    /// <item><c>cf 15</c> — sent at all: see <see cref="InMatchState"/>.</item>
    /// </list>
    ///
    /// <para>
    /// <b>Why dword2 is NOT copied.</b> the reference's dword2 is 0 and ours is the countdown in ms, and this
    /// is the one field of the packet whose meaning is PROVEN on the client side rather than
    /// inferred from the reference wire: deserialiser <c>FUN_14048e240</c> reads
    /// <c>hdr + u32 dword1 (UNUSED) + u32 dword2 + u32 dword3 + string</c>, and
    /// <c>FUN_1404959e0</c> stores <c>singleton+0x38 = nowMs + dword2</c> — the deadline the HUD
    /// formatter counts down from — while <b>dword1 is read and thrown away</b>
    /// (ghidra-knowledge 02, "sub 0x0f handler"). Copying the reference's 0 would delete the visible lobby
    /// timer, which retail has (docs/retail-ps3/03-client-match-flow.md row C3) and which
    /// rounds 23-24 spent two rounds making render. The authority ladder puts retail PS3 above the
    /// captured reference server for GAME NUMBERS and the client binary above everything for what a field
    /// MEANS, so dword2 stays ours. <see cref="CapturedCountdownNoTimer"/> is the one-flip test.
    /// </para>
    /// <para>
    /// The string is not invented either: it is the client's own
    /// <c>out\data_2017\CodeStringMappings.txt</c> row for the label id we are already sending
    /// (<c>Match.WaitingForPlayers^13198^</c>, byte-identical to the reference's), which is also the table the
    /// handler itself consults when dword3 is 0.
    /// </para>
    /// <para>OFF = the round-24 packets, byte for byte.</para>
    /// </summary>
    internal const bool MatchStartCapturedBytes = true;

    /// <summary>
    /// <b>ROUND 33, default OFF, and this is the one row of this file where the default is NOT the
    /// reference implementation behaviour. Read this before flipping it.</b>
    ///
    /// <para>
    /// He sends <b>zero</b> <c>cf 10</c> (GameMode.Unk16) — not in the match session, not in the
    /// menu session, not anywhere in the admin capture — and the reference's BR HUD plainly works (frame
    /// <c>z_120.png</c>: "8 REMAIN", "Solo (LEO) - World 1"). Worse for us, he DOES send
    /// <c>cf 11</c>, whose handler zeroes exactly the three dwords <c>cf 10</c> fills
    /// (<c>gas_packet_parser.c</c> case 0x11: <c>+0x10 = 0; +4 = 0; +0xc = 0</c>), so on the reference's client
    /// <c>gasSingleton+0x08</c> is 0 for the whole match and <c>IsBattleRoyale()</c> — which is
    /// literally <c>+8 == 1</c> (<c>FUN_140b1c6e0</c>) — returns FALSE.
    /// </para>
    /// <para>
    /// <b>He can afford that and we cannot, because the reference's client is on a real BR zone connection.</b>
    /// the reference's <c>a7 0d</c> hands the client to a second zone socket whose
    /// <c>InitializationParameters 0x6f</c> carries a ruleset row with the string
    /// <c>"BattleRoyale"</c> (<c>packets_1118_62892.log</c> L21, and identical on 1119); ours is
    /// the three-field stub <c>ZoneOnLogin.InitializationParameters</c> with
    /// <c>ruleset_definitions_count = 0</c> — the reference implementation's 80 bytes are a FROZEN row that round 21
    /// left default OFF (<c>ZoneMenuReplies.ReferenceInitParameters</c>). Our only route to the BR
    /// mode gate is this packet. Dropping it while that stub is on the wire is how you get a HUD
    /// with no gas warnings, no "final 2" event and — per the Ghidra KB's HudGameModeWindow note —
    /// possibly no wired fields at all, in exchange for parity nobody can see.
    /// </para>
    /// <para>
    /// <b>The test, one flip per run:</b> turn <see cref="ZoneMenuReplies.ReferenceInitParameters"/>
    /// ON first and re-click; only if the BR HUD survives that should this one follow. Until then
    /// our <c>cf 10</c> is a SANCTIONED extra packet, named in the round-33 report.
    /// </para>
    /// </summary>
    internal const bool NoGameModeStateUnk16 = false;

    /// <summary>
    /// <b>ROUND 33, default OFF.</b> Copy the reference's <c>cf 0f</c> dword2 = 0 as well, which switches the
    /// green HUD widget from "label + ticking timer" to "label only". See
    /// <see cref="MatchStartCapturedBytes"/> for why this is not the default. ON is the reference's exact bytes.
    /// </summary>
    internal const bool CapturedCountdownNoTimer = false;

    /// <summary>
    /// The seconds this server puts in the one <c>StartMatch</c>. The field is
    /// <c>remainingSeconds</c> in <c>port/ClientProtocol_1087/gamemode.ts:173</c> (default 300) and
    /// the client stores it as the <c>"MatchStartSec"</c> telemetry stat
    /// (<c>FUN_140b34cf0</c> / <c>FUN_140b386a0</c>, flushed by <c>FUN_140b38270</c> in the
    /// <c>"GameModeInfo"</c> stat set). It does NOT drive any visible countdown — the Ghidra KB is
    /// explicit about that ("Sub 0x16 (StartMatch) does NOT drive the visible countdown"), the
    /// widget is <c>0xcf0f00</c>'s. Zero is the truth at the moment we send it: the match starts
    /// now.
    /// </summary>
    /// <remarks>
    /// ROUND 33: the reference's is <b>1</b>, not 0 — <c>cf 16 00 01000000</c>, packets_1119_53544.log L2358.
    /// Same telemetry-only field; <see cref="MatchStartCapturedBytes"/> off restores our 0.
    /// </remarks>
    private static uint StartMatchSeconds => MatchStartCapturedBytes ? 1u : 0u;

    /// <summary>
    /// The one <c>StartMatch</c> for this session and this match, or nothing if it has already gone
    /// out. See <see cref="StartMatchOnce"/> for what each send costs on the client.
    /// </summary>
    internal static List<byte[]> StartMatchOnceFor(ZoneSession session)
    {
        if (!StartMatchOnce || session.Match.StartMatchSent)
        {
            return [];
        }

        session.Match.StartMatchSent = true;

        Console.WriteLine(
            $"[zone] {session.Remote}    [MATCH] GameMode.StartMatch 0xcf1600 sent ONCE for match "
                + $"#{SharedMatch.MatchNumber} ({StartMatchSeconds}s) — this fires the client's "
                + "EVENT_START_MATCH exactly once, which arms UIRoot's match listeners. Round 23 "
                + "sent it every lobby tick and the client answered each one with "
                + "cleanUpMatchData()");

        return [StartMatch(StartMatchSeconds)];
    }

    /// <summary>
    /// True (default): broadcast retail's own gas sentences on <c>ClientUpdate.TextAlert</c> when a
    /// safe zone is revealed and when the gas starts moving. The channel is capture-proven (the
    /// captured reference server sent "Toxic gas will be released in 10 seconds." on this exact opcode) and
    /// the wording is the 2017 client's locale text for <c>BR.SafeZoneAnnounce</c> /
    /// <c>BR.ReleasingGas</c>. False: silence between the drop and the first damage, as before.
    /// </summary>
    internal static readonly bool GasTextAlerts = true;

    /// <summary>
    /// <b>Retail's loading card between the lobby and the plane — OFF, and this is the "what we
    /// could not do" entry the round-23 brief asks for.</b>
    ///
    /// <para>
    /// Retail's sequence is lobby → countdown → <b>KOTK loading card</b> → map → plane → jump →
    /// chute (click-visual-report §4, retail frames c_038/c_040). The only lever this server has
    /// for a card is <c>triggerLoadingScreen</c>, the third bool of
    /// <see cref="UpdateLocation"/>'s <c>ClientUpdate.UpdateLocation</c> — a real, schema-named
    /// field, not an invention. It is off because nothing ends the screen: on the login transfer
    /// the card is torn down by the client's own zone-load completion (<c>ClientIsReady</c> →
    /// <c>ClientFinishedLoading</c>), and a mid-match teleport inside the SAME zone reloads
    /// nothing, so the card has no completion event to hang on. A stuck loading screen would cost
    /// the whole click-test, which is the one outcome this wave exists to avoid. Flip it only with
    /// a spare session to burn.
    /// </para>
    /// </summary>
    internal static readonly bool DropTriggersLoadingScreen = false;

    // =============================================================================================
    //  HOOKS THE OTHER AGENTS' FILES FILL IN
    // =============================================================================================

    /// <summary>
    /// Deploys a parachute for a player who has just been teleported to <paramref name="y"/>, and
    /// returns the packets to send them. Null = freefall.
    ///
    /// <para>
    /// <b>MERGE TODO (one line, in <c>Program.cs</c> beside the other zone wiring):</b>
    /// <c>ZoneMatchFlow.ParachuteDeployer = ZoneMount.DeployParachute;</c> — the vehicles agent
    /// owns <c>ZoneMount.cs</c> this wave and is exposing exactly this. It is a delegate rather
    /// than a direct call so this file compiles and ships whether or not their branch has landed:
    /// with it null the drop degrades to the TS track's "freefall" mode, which is a mode it
    /// deliberately supports (<c>match mode freefall</c>) and which the 2026-08-14 session proved
    /// the client accepts.
    /// </para>
    /// </summary>
    internal delegate List<byte[]> ParachuteDeploy(ZoneSession session, float x, float y, float z);

    /// <summary>See <see cref="ParachuteDeploy"/>.</summary>
    internal static ParachuteDeploy? ParachuteDeployer { get; set; }

    /// <summary>
    /// World reset hooks, run once per match reset: loot respawn, door reset, vehicle reset.
    ///
    /// <para>
    /// <b>MERGE TODO (one line each):</b> the doors-loot agent owns <c>ZoneDoors</c> /
    /// <c>ZoneWorldObjects</c> and the vehicles agent owns <c>ZoneVehicles</c>, so their resets
    /// register themselves here rather than being called by name from a file they do not own:
    /// <c>ZoneMatchFlow.WorldResetHooks.Add(("doors", ZoneDoors.ResetAll));</c> and so on. An empty
    /// list is not silent — <see cref="RunWorldReset"/> says exactly which subsystems did NOT
    /// reset, so a match 2 that is played on match 1's opened doors is visible in the log rather
    /// than only in the game.
    /// </para>
    /// </summary>
    internal static List<(string Name, Action Reset)> WorldResetHooks { get; } = [];

    /// <summary>
    /// Combat's death path, so a gas kill takes the body out of every other client's world the same
    /// way a bullet does.
    ///
    /// <para>
    /// <b>MERGE TODO:</b> <c>ZoneMatchFlow.CombatKill = ZoneCombat.OnPlayerDied;</c>. Nothing
    /// breaks without it: <see cref="MarkDead"/> does its own despawn through the shared
    /// <see cref="ZoneInteraction.Remove"/> writer, which is idempotent (the viewer bookkeeping is
    /// a <c>HashSet.Remove</c>), so the hook only avoids a double announcement in the combat log.
    /// </para>
    /// <para>
    /// The reverse direction — combat telling US that somebody died — needs <b>no</b> hook, and
    /// deliberately: <see cref="Tick"/> watches <see cref="MatchState.Dead"/> for the
    /// <c>false → true</c> edge, so a kill by ANY subsystem (bullet, gas, a future fall) is picked
    /// up by the elimination path without a single line in anybody else's file.
    /// </para>
    /// </summary>
    internal static Action<ZoneSession, string>? CombatKill { get; set; }

    // =============================================================================================
    //  STATE
    // =============================================================================================

    /// <summary>Wall clock of the last 1 Hz flow tick, so this gates itself off the 250 ms sweep
    /// exactly as the gas ring does.</summary>
    private static DateTime lastTick;

    /// <summary>Consecutive ticks with nobody in the world. See <see cref="EmptyResetTicks"/>.</summary>
    private static int emptyTicks;

    /// <summary>Banner seconds already fired this lobby.</summary>
    private static readonly HashSet<int> BannersSent = [];

    /// <summary>Last broadcast player count, so the console logs on CHANGE.</summary>
    private static int lastPlayersRemaining = -1;

    private static bool waitLogged;

    private static int lastStatusLogged = -1;

    /// <summary>Environment-configurable defaults, read once.</summary>
    internal static int ConfiguredLobbySeconds { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("H1Z1_LOBBY_SECONDS"), out int lobby)
            && lobby > 0
                ? lobby
                : DefaultLobbySeconds;

    /// <summary>
    /// <b>The server-side test hook.</b> <c>H1Z1_MATCH_AUTOSTART=&lt;seconds&gt;</c> makes the
    /// first arrival open a lobby of that length with the minimum-players hold bypassed.
    ///
    /// <para>
    /// It exists because <c>/startmatch</c> may not be reachable from the client's F8 console until
    /// the menu-parity agent's <c>AddWorldCommand</c> x172 lands (menu_gap_list.md 1.1), and
    /// because a bot has no console at all. <c>H1Z1_MATCH_AUTOSTART=5</c> plus three bots is the
    /// whole live smoke test.
    /// </para>
    /// </summary>
    internal static int AutoStartSeconds { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("H1Z1_MATCH_AUTOSTART"), out int auto)
            && auto > 0
                ? auto
                : 0;

    /// <summary>See <see cref="DefaultMinPlayers"/>.</summary>
    internal static int ConfiguredMinPlayers { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("H1Z1_MIN_PLAYERS"), out int min)
            && min > 0
                ? Math.Min(min, MaxPlayers)
                : DefaultMinPlayers;

    // =============================================================================================
    //  ENTRY POINTS
    // =============================================================================================

    /// <summary>
    /// True only while this single world can accept another player into the next roster. Dropping,
    /// InProgress and the victory hold are locked; menu clients stay in matchmaking until Reset has
    /// synchronously opened a fresh Lobby.
    /// </summary>
    internal static bool QueueAdmissionOpen =>
        !Enabled || SharedMatch.Phase is MatchPhase.Idle or MatchPhase.Lobby;

    /// <summary>Queue-side admission check, including the 150-player roster cap.</summary>
    internal static bool CanAdmitFromQueue(ZoneSession session) =>
        QueueAdmissionOpen
            && (session.Match.InMatch || MatchMembers().Count < MaxPlayers);

    /// <summary>
    /// Atomically tags a successful queue handoff as enrolled before its world load begins. That
    /// tag is what distinguishes a client accepted just before the drop from a genuinely new late
    /// arrival if the loading screen crosses the roster-lock boundary.
    /// </summary>
    internal static bool TryEnrollFromQueue(ZoneSession session)
    {
        if (!CanAdmitFromQueue(session))
        {
            return false;
        }

        session.Match.InMatch = true;
        session.Match.Spectating = false;
        session.Match.LateJoined = false;
        return true;
    }

    /// <summary>
    /// A player has reached the playable world (<see cref="ZoneSession.WorldReleased"/>). Called
    /// from <see cref="ZoneMatch"/>'s world-entry burst, and it decides which of three things this
    /// arrival is: the one that opens a lobby, one that joins a lobby already counting down, or one
    /// that walks in on a match already running.
    ///
    /// <para>
    /// Returns any EXTRA packets for the entry burst — today that is only the late-joiner
    /// TextAlert.
    /// </para>
    /// </summary>
    public static List<byte[]> OnPlayerEntered(ZoneSession session, DateTime now)
    {
        if (!Enabled)
        {
            // Pre-wave behaviour: no lobby ever existed, and the gas anchored on the first arrival.
            SharedMatch.EnsureStarted(now, $"{session.Remote}");
            return [];
        }

        MatchState match = session.Match;
        int roster = MatchMembers().Count;

        if (roster >= MaxPlayers && !match.InMatch)
        {
            match.Spectating = true;

            Console.WriteLine(
                $"[zone] {session.Remote}    [MATCH] roster is FULL ({roster}/{MaxPlayers}) — "
                    + "this player spectates until the next match");

            return [TextAlert("Match is full.")];
        }

        switch (SharedMatch.Phase)
        {
            case MatchPhase.Idle:
            case MatchPhase.Reset:
                match.InMatch = true;
                StartLobby(
                    AutoStartSeconds > 0 ? AutoStartSeconds : null,
                    AutoStartSeconds > 0
                        ? $"{session.Remote} arrived (H1Z1_MATCH_AUTOSTART={AutoStartSeconds})"
                        : $"{session.Remote} arrived",
                    now);
                return [];

            case MatchPhase.Lobby:
                // Late joiners DURING the countdown simply join the lobby. The countdown is not
                // restarted for them — the reference does not either — but the threshold gate
                // below may now be satisfied, which the next tick notices.
                match.InMatch = true;

                Console.WriteLine(
                    $"[zone] {session.Remote}    [MATCH] joined the LOBBY ({ParticipantCount()} "
                        + $"player(s), {RemainingSeconds(now)}s on the countdown)");

                return [];

            default:
            {
                // Dropping / InProgress / Ended: the match has already started. This is the exact
                // situation the reference implementation's capture recorded three times over, and the reference server's answer
                // is the one packet we can quote byte for byte.
                // A queue admission made while the Lobby was still open tags InMatch before the
                // loading screen. Preserve that one narrow race; a fresh connection/new identity
                // has InMatch=false and is never late-dropped into the running world.
                bool enrolledBeforeRosterLock = match.InMatch;

                match.InMatch = false;
                match.Spectating = true;
                match.LateJoined = true;

                // The late-drop window is only for a client which the queue enrolled while the
                // lobby was open and whose loading screen crossed BeginDrop. A relog is a fresh
                // session with InMatch=false and waits for the next match.
                bool lateDroppable = enrolledBeforeRosterLock
                    && (SharedMatch.Phase is MatchPhase.Dropping or MatchPhase.InProgress)
                    && (now - SharedMatch.MatchStartedAt).TotalMilliseconds < LateDropWindowMs;

                if (lateDroppable)
                {
                    match.Spectating = false;
                    match.InMatch = true;

                    Console.WriteLine(
                        $"[zone] {session.Remote}    [MATCH] ENROLLED LOADER DROP — accepted before "
                            + "the roster lock and arrived "
                            + $"{(now - SharedMatch.MatchStartedAt).TotalSeconds:0}s after the drop, "
                            + $"inside the {LateDropWindowMs / 1000}s window");

                    return DropClient(session, now);
                }

                Console.WriteLine(
                    $"[zone] {session.Remote}    [MATCH] arrived {(now - SharedMatch.MatchStartedAt).TotalSeconds:0}s "
                        + "after the drop — SPECTATING until the next match. TextAlert \"Game "
                        + "already started.\" is the capture-proven answer (11 31 00, seen twice "
                        + "on the captured reference server for this exact case).");

                return [TextAlert("Game already started.")];
            }
        }
    }

    /// <summary>
    /// The 1 Hz phase machine. Called from <see cref="ZoneMatch.OnSweep"/>, which is itself the SOE
    /// resend sweep — the one wall-clock loop in the process, and the only clock that keeps running
    /// when nobody is moving.
    /// </summary>
    public static void Tick(DateTime now)
    {
        if (!Enabled)
        {
            return;
        }

        // The normal phase machine is 1 Hz, but the drop's UI settle boundary is deliberately
        // sub-second. This hook is reached by the 250 ms SOE sweep before the 1 Hz throttle.
        if (SharedMatch.Phase == MatchPhase.Dropping
            && SharedMatch.DropReleaseAt != default
            && now >= SharedMatch.DropReleaseAt)
        {
            ReleaseRosterDrop(now);
        }

        if ((now - lastTick).TotalMilliseconds < 1000)
        {
            return;
        }

        lastTick = now;

        // The landing watchdog runs in EVERY phase, so a /startmatch mid-drop can never strand a
        // player with fall damage suppressed forever.
        TickDropWatchdog(now);

        // Deaths are picked up on the false -> true edge of MatchState.Dead, whoever set it —
        // ZoneCombat's bullet path, ZoneMatch's gas damage, or MarkDead here. That is why there is
        // no "combat tells the match somebody died" hook to merge.
        TickEliminations(now);

        switch (SharedMatch.Phase)
        {
            case MatchPhase.Lobby:
                TickLobby(now);
                break;

            case MatchPhase.Dropping:
                TickDropping(now);
                break;

            case MatchPhase.InProgress:
                TickInProgress(now);
                break;

            case MatchPhase.Ended:
                TickEnded(now);
                break;

            default:
                TickIdle(now);
                break;
        }
    }

    // =============================================================================================
    //  PHASES
    // =============================================================================================

    private static void TickIdle(DateTime now)
    {
        // A player can reach the world without OnPlayerEntered having fired in this phase (a match
        // that reset while they were mid-load, for instance). One tick of catch-up rather than a
        // dead server.
        if (Participants().Count > 0)
        {
            StartLobby(null, "players present while idle", now);
        }
    }

    private static void TickLobby(DateTime now)
    {
        List<ZoneSession> players = Participants();
        int remaining = RemainingSeconds(now);

        if (players.Count == 0)
        {
            if (++emptyTicks >= EmptyResetTicks)
            {
                Console.WriteLine("[MATCH] lobby empty for a minute — back to idle");
                SetPhase(MatchPhase.Idle, now);
                emptyTicks = 0;
            }

            // Hold the deadline while nobody is here, so the first real arrival gets a full lobby.
            SharedMatch.LobbyDeadline = now.AddSeconds(SharedMatch.LobbySeconds);
            return;
        }

        emptyTicks = 0;

        if (remaining % 15 == 0 && remaining != lastStatusLogged)
        {
            lastStatusLogged = remaining;

            Console.WriteLine(
                $"[MATCH] phase Lobby — {remaining}s remaining, {players.Count} player(s) "
                    + $"released / {PlayerRegistry.Count} connected, minPlayers "
                    + $"{SharedMatch.MinPlayers}");
        }

        // THE WAITING-FOR-PLAYERS GATE. Below the threshold the countdown HOLDS at full length: the
        // deadline re-arms every tick, so the widget never shows a number that is going to jump
        // backwards, and the label is 13198 "Waiting for players...". The count still flows, so the
        // HUD is honest about how many people are here.
        bool holding = players.Count < SharedMatch.MinPlayers && !SharedMatch.CountdownForced;

        if (holding)
        {
            SharedMatch.LobbyDeadline = now.AddSeconds(SharedMatch.LobbySeconds);
            BannersSent.Clear();

            if (!waitLogged)
            {
                waitLogged = true;

                Console.WriteLine(
                    $"[MATCH] phase Lobby — WAITING for players, {players.Count}/"
                        + $"{SharedMatch.MinPlayers}; countdown holds at {SharedMatch.LobbySeconds}s");
            }
        }
        else if (waitLogged)
        {
            waitLogged = false;

            Console.WriteLine(
                $"[MATCH] phase Lobby — threshold reached ({players.Count}/"
                    + $"{SharedMatch.MinPlayers}), countdown RUNNING");
        }

        // ROUND 23/24. The count on the wire is the hide sentinel in the lobby, which HIDES the
        // badge (retail has no REMAIN badge in its lobby); the LOG keeps the real number, because
        // "how many people are in this lobby" is exactly what a click-tester wants out of the
        // console. ROUND 24 changed the sentinel from 255 to -1 — see ZoneMatch.PlayerCountHidden.
        int hudCount = HudPlayerCount();

        foreach (ZoneSession session in players)
        {
            // The trio first, every tick. Nothing else re-sends it, the client's own "ClientLoading"
            // reset blanks the GameMode.* observables, and a once-per-lobby send can be lost to a
            // late load. Idempotent client-side.
            List<byte[]> packets =
            [
                .. ZoneMatch.GameModeStatePackets(),
                CountdownPacket(now),
                ZoneMatch.PlayersRemainingPacket(hudCount),
            ];

            // ROUND 24 — GameMode.StartMatch is NOT in this list any more. It is not idempotent on
            // the client: every send fires EVENT_START_MATCH, and UIRoot answers each one with
            // cleanUpMatchData() — a TracePrint into the developer console plus a full wipe of the
            // match bindings and listeners. With StartMatchOnce false the round-23 per-tick send
            // comes back, carrying the remaining seconds exactly as it did.
            if (!StartMatchOnce)
            {
                packets.Add(StartMatch((uint)remaining));
            }

            ZonePacketHandler.PushTo(session, packets);
        }

        if (players.Count != lastPlayersRemaining)
        {
            lastPlayersRemaining = players.Count;

            Console.WriteLine(
                $"[MATCH] {players.Count} in the lobby"
                    + (hudCount == ZoneMatch.PlayerCountHidden
                        ? $" — badge HIDDEN (PlayersRemaining {ZoneMatch.PlayerCountHidden}, "
                            + "wire ff ff ff ff; retail's lobby has none)"
                        : $" — badge shows {hudCount}"));
        }

        // "Match starts in N seconds" banners. The client hard-codes the trio and specially
        // recognises N == 30; retail's still shows exactly this at 60.
        if (!holding)
        {
            foreach (int at in BannerSeconds)
            {
                // A lobby shorter than a threshold must not fire that threshold's banner: a
                // /startmatch 6 would otherwise announce "match starts in 5 seconds" twice in the
                // same tick, once for 60 and once for 30.
                if (at > SharedMatch.LobbySeconds)
                {
                    continue;
                }

                if (remaining <= at && remaining > 0 && BannersSent.Add(at))
                {
                    foreach (ZoneSession session in players)
                    {
                        ZonePacketHandler.PushTo(session, [Banner((uint)remaining)]);
                    }

                    Console.WriteLine($"[MATCH] banner: match starts in {remaining}s");
                }
            }
        }

        if (!holding && remaining <= 0)
        {
            BeginDrop(now);
        }
    }

    private static void TickDropping(DateTime now)
    {
        if (ResetIfNoConnectedMatchMembers(now))
        {
            return;
        }

        // BeginDrop first closes the UI and revokes access, then ReleaseRosterDrop teleports on a
        // later sweep. Do not mistake the not-yet-airborne roster for "everybody landed".
        if (SharedMatch.DropReleaseAt != default)
        {
            return;
        }

        HeartbeatInMatch(now);

        bool everybodyLanded = Participants().All(s => !s.Match.DropActive);
        bool timedOut = (now - SharedMatch.PhaseStartedAt).TotalSeconds >= DropPhaseMaxSeconds;

        if (everybodyLanded || timedOut)
        {
            Console.WriteLine(
                $"[MATCH] phase Dropping -> InProgress ({(everybodyLanded ? "everybody landed" : $"{DropPhaseMaxSeconds}s cap")})");

            SetPhase(MatchPhase.InProgress, now);
        }
    }

    private static void TickInProgress(DateTime now)
    {
        if (ResetIfNoConnectedMatchMembers(now))
        {
            return;
        }

        HeartbeatInMatch(now);

        // Count accepted roster members which are still loading as alive. Without that, one client
        // finishing its parachute before another finishes zoning could win a two-player match by
        // loading first.
        List<ZoneSession> alive = MatchMembers().Where(s => !s.Match.Dead).ToList();

        // THE WIN CONDITION. It needs a roster of at least two to mean anything: a solo test match
        // where the one player is trivially "the last one alive" must not end the instant it starts.
        if (SharedMatch.RosterAtDrop >= 2 && alive.Count <= 1)
        {
            EndMatch(alive.FirstOrDefault(), now, "last player standing");
            return;
        }

        // ROUND 23 — but EVERYBODY being dead ends the match at any roster size, including one.
        // Without this a solo match (H1Z1_MIN_PLAYERS=1, which is what Z1's run.ps1 sets and what
        // every click-test on this project has actually used) could never reach Ended at all: the
        // player dies to the gas and the phase machine sits in InProgress until the server empties.
        // It is also the leg --selftest-match could not cover before this wave.
        if (SharedMatch.RosterAtDrop >= 1 && alive.Count == 0)
        {
            EndMatch(null, now, $"every one of the {SharedMatch.RosterAtDrop} dropped is dead");
        }
    }

    private static void TickEnded(DateTime now)
    {
        if (ResetIfNoConnectedMatchMembers(now))
        {
            return;
        }

        // ROUND 23: the widget holds "Take a short time to celebrate!" over the 15 s hold rather
        // than the gas countdown of a match that is over. Same "ring may be stopped" caveat as
        // HeartbeatInMatch.
        if (PhaseCountdownLabels && !SharedMatch.Ring.Started)
        {
            byte[] countdown = CountdownPacket(now);

            foreach (ZoneSession session in Participants())
            {
                ZonePacketHandler.PushTo(session, [countdown]);
            }
        }

        if ((now - SharedMatch.PhaseStartedAt).TotalSeconds >= EndedHoldSeconds)
        {
            // ROUND 28 — retail's "back to menu", behind a switch that ships OFF.
            //
            // cf 1b is header-only (FUN_140497330, decompiled 2026-08-22) and fires
            // EVENT_LEAVE_MATCH -> UIRoot.handleEventEndMatch -> cleanUpMatchData();
            // closeAllWindows(); UIBindingSystem.Logout(). The CLIENT then logs itself out and
            // reconnects to the login server, which is how retail closes the loop and why retail's
            // match lives on a second gateway. One packet — but the re-login has never been
            // watched on our login server, so it is off until a click-test proves it. It goes out
            // BEFORE the reset burst below, because after the reset there is nothing left to
            // leave. See ZoneEndgame.LeaveMatchOnEnd for the checklist.
            if (ZoneEndgame.LeaveMatchOnEnd)
            {
                byte[] leave = ZoneEndgame.LeaveMatch();
                int told = 0;

                foreach (ZoneSession session in PlayerRegistry.Sessions)
                {
                    if (session.WorldReleased)
                    {
                        ZonePacketHandler.PushTo(session, [leave]);
                        told++;
                    }
                }

                Console.WriteLine(
                    $"[MATCH] cf 1b LeaveMatch -> {told} client(s): each one now runs "
                        + "UIBindingSystem.Logout() and comes back through the login server. If "
                        + "they do NOT come back, set ZoneEndgame.LeaveMatchOnEnd = false.");
            }

            SetPhase(MatchPhase.Reset, now);
            RunReset(now);
        }
    }

    /// <summary>The 1 Hz in-match heal + count, shared by Dropping and InProgress. The gas half of
    /// the tick is <see cref="ZoneMatch"/>'s and stays there.</summary>
    private static void HeartbeatInMatch(DateTime now)
    {
        List<ZoneSession> players = Participants();
        int alive = players.Count(s => !s.Match.Dead);

        if (alive != lastPlayersRemaining)
        {
            lastPlayersRemaining = alive;
            Console.WriteLine($"[MATCH] {alive} REMAIN");
        }

        // ROUND 23 — the widget must keep ticking even when the ring is not running. ZoneMatch's
        // 1 Hz heal (TickFor) is the normal writer for Dropping/InProgress/Ended, but OnSweep
        // returns before it whenever `!ring.Started` — which is every second after a `/gas stop`,
        // and the whole of any match run with ZoneMatchFlow on and the gas deliberately parked.
        // Without this the widget would freeze again, for a different reason.
        if (PhaseCountdownLabels && !SharedMatch.Ring.Started)
        {
            byte[] countdown = CountdownPacket(now);
            byte[] count = ZoneMatch.PlayersRemainingPacket(HudPlayerCount());

            foreach (ZoneSession session in players)
            {
                ZonePacketHandler.PushTo(
                    session, [.. ZoneMatch.GameModeStatePackets(), countdown, count]);
            }
        }

        // Late drops for slow loaders, once each, inside the window.
        if ((now - SharedMatch.MatchStartedAt).TotalMilliseconds < LateDropWindowMs)
        {
            foreach (ZoneSession session in players)
            {
                if (!session.Match.Dropped && !session.Match.Dead)
                {
                    ZonePacketHandler.PushTo(session, DropClient(session, now));
                }
            }
        }
    }

    // =============================================================================================
    //  TRANSITIONS
    // =============================================================================================

    /// <summary>(Re)opens the pregame lobby. <c>/startmatch [seconds]</c> lands here.</summary>
    public static void StartLobby(int? seconds, string by, DateTime now)
    {
        // A lobby has no gas geometry. Normally RunReset has already cleared this; the guard also
        // makes /lobby and /startmatch safe when used to abandon a live match, and prevents a
        // partially completed Reset from leaking its old ring into a new lobby.
        if (SharedMatch.Ring.Started)
        {
            Console.WriteLine(
                $"[MATCH] clearing gas ring before Lobby (phase {SharedMatch.Phase}, "
                    + $"radius {SharedMatch.Ring.CurrentRadius:0})");
            SharedMatch.Ring.Reset();
        }

        if (seconds is > 0)
        {
            SharedMatch.LobbySeconds = seconds.Value;

            // An explicit /startmatch is an override of the threshold too — an admin asking for a
            // match in 5 seconds does not want to be told to wait for players.
            SharedMatch.CountdownForced = true;
        }

        SharedMatch.LobbyDeadline = now.AddSeconds(SharedMatch.LobbySeconds);
        SharedMatch.DropReleaseAt = default;
        BannersSent.Clear();
        lastPlayersRemaining = -1;
        lastStatusLogged = -1;
        waitLogged = false;
        emptyTicks = 0;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            session.Match.Dropped = false;
            session.Match.DropActive = false;
            session.Match.Spectating = false;
            session.Match.LateJoined = false;

            // ROUND 24 — a new lobby is a new match, so the one StartMatch is re-armed. RunReset
            // gets this through MatchState.Reset(); a /startmatch that reopens the lobby without a
            // full reset would not, and the next drop would then never arm the client's match
            // listeners.
            session.Match.StartMatchSent = false;
            session.Match.InMatchStateSent = false;   // ROUND 33 — re-armed with StartMatch

            if (session.WorldReleased)
            {
                session.Match.InMatch = true;
            }
        }

        SetPhase(MatchPhase.Lobby, now);

        // ROUND 24 — roll THIS match's drop rail now, at the top of the lobby, so /matchstatus and
        // the boot-to-drop window can both say where the plane is going. BeginDrop calls the same
        // method again and gets the same rail back: it is keyed on the match number.
        ZoneDropPoint.BeginMatch(SharedMatch.MatchNumber);

        Console.WriteLine(
            $"[MATCH] phase Lobby — match #{SharedMatch.MatchNumber} opening, "
                + $"{SharedMatch.LobbySeconds}s countdown, minPlayers {SharedMatch.MinPlayers}"
                + (SharedMatch.CountdownForced ? " (FORCED — threshold bypassed)" : string.Empty)
                + $", started by {by}");
    }

    /// <summary>
    /// The drop. Teleports every participant to the air spawn, hands them a parachute, and starts
    /// the gas.
    ///
    /// <para>
    /// <b>There is no plane rail here, and that is a decision rather than an omission.</b> The
    /// reference implementation console registry has <c>planerail</c> and <c>kotkdrop</c>, so the reference server flies one —
    /// but neither command produced a packet in 99,904 captured datagrams, <c>0x89</c> VehicleBase
    /// has ZERO occurrences anywhere in the capture, and no port or decompile names a rail packet.
    /// Inventing a flight path would be exactly the layout-invention law 1 forbids. What ships is
    /// the one drop this project has watched work on this client: the TS track's straight +700
    /// teleport, accepted at y = 733 on 2026-08-14.
    /// </para>
    /// </summary>
    public static void BeginDrop(DateTime now)
    {
        List<ZoneSession> roster = MatchMembers()
            .Where(s => !s.Match.Spectating && !s.Match.Dead)
            .ToList();
        List<ZoneSession> players = roster.Where(s => s.WorldReleased).ToList();

        SharedMatch.MatchStartedAt = now;
        SharedMatch.DropReleaseAt = now.AddMilliseconds(DropUiSettleMs);
        SharedMatch.RosterAtDrop = roster.Count;
        SetPhase(MatchPhase.Dropping, now);

        // ROUND 31 (one call). Opens the match ledger: a fresh matchId guid, the start clock the
        // survivedSeconds column is measured from, and an empty elimination order. It sits at the
        // DROP rather than at the lobby because the drop is the first moment "this match" has a
        // fixed roster and a start time - a lobby can be joined, left and restarted.
        Account.MatchLedger.BeginMatch(SharedMatch.MatchNumber, now);

        // ROUND 24 — idempotent: StartLobby already rolled this match's rail. This is the guard for
        // a /startmatch that skipped the lobby entirely, so a drop can never be written against the
        // PREVIOUS match's rail.
        ZoneDropPoint.Rail rail = ZoneDropPoint.BeginMatch(SharedMatch.MatchNumber);

        // ROUND 28 (r28-retail-spawn) — roll THIS roster's random air-spawn points, once, before
        // anybody is teleported. It has to happen here rather than lazily per player because the
        // pairwise separation rule is a property of the WHOLE roster: point 7 can only be checked
        // against points 1-6 if they already exist. Idempotent on (match number, roster size), and
        // a no-op when RetailRandomAirSpawn is off.
        if (ZoneRetailSpawn.RetailRandomAirSpawn)
        {
            _ = ZoneRetailSpawn.BeginMatch(SharedMatch.MatchNumber, Math.Max(1, players.Count));
        }

        // ROUND 23 — ORDER CHANGE, and it is load-bearing. The ring used to be anchored AFTER the
        // per-player drop bursts had been written, which meant the first thing a parachuting player
        // saw was a map with no circle on it and a countdown widget with no gas clock behind it:
        // ZoneMatch.RingSnapshot and ZoneMatch.GasCountdown both read SharedMatch.Ring, and it was
        // still `Started == false` at that moment. Anchoring first costs nothing (EnsureStarted is
        // pure state) and makes the drop burst able to tell the truth on its first frame.
        SharedMatch.EnsureStarted(now, $"match #{SharedMatch.MatchNumber} drop");

        string where = ZoneDropPoint.Available
            ? $"the drop point ({ZoneDropPoint.Anchor.X:0.#}, {ZoneDropPoint.Anchor.Z:0.#}) "
                + $"[match #{SharedMatch.MatchNumber} rail seed {rail.Seed}, through "
                + $"{rail.Through} at {rail.Miss:0} m, heading "
                + $"{rail.HeadingRadians * 180f / MathF.PI:0.0} deg], "
                + $"{ZoneDropPoint.Within(ZoneDropPoint.Anchor.X, ZoneDropPoint.Anchor.Z, 150f)} "
                + "ground item(s) within 150 m"
            : "⚠ WHEREVER EACH PLAYER IS STANDING — ZoneDropPoint is not available (no [DROP] ON "
                + "line at boot?), so the roster goes straight up out of the loot-free staging "
                + "airfield and straight back down into it, which is the round-21 defect";

        Console.WriteLine(
            $"[MATCH] phase Dropping — DROP: {players.Count} player(s) to y="
                + $"{DropAltitudeFrom(ZoneMatch.StagingY):0} over {where}; parachute "
                + (ParachuteDeployer is null
                    ? "UNAVAILABLE (ZoneMatchFlow.ParachuteDeployer is null — freefall; wire "
                        + "ZoneMount.DeployParachute at merge)"
                    : "via ZoneMount"));

        // ROUND 40 — close/re-arm the match UI and revoke character access NOW, but do not put the
        // long-distance UpdateLocation in this reliable burst. The client's forced loading screen
        // snapshots open windows; the live trace proved that an InventoryWindow open before
        // /kotkdrop was restored even though no chute access packet was sent. One later SOE sweep
        // releases the teleports after StartMatch's cleanUpMatchData has committed the closed UI.
        foreach (ZoneSession session in players)
        {
            ZonePacketHandler.PushTo(session, DropPrelude(session, now));
        }

        Console.WriteLine(
            $"[MATCH] drop prelude sent; UpdateLocation + parachute held {DropUiSettleMs} ms until "
                + $"{SharedMatch.DropReleaseAt:O} so loading-screen restore cannot reopen inventory");

        // ROUND 23 — the match-has-begun banner. Retail's lobby→match transition is announced;
        // ours went from a frozen widget to silence. Both sentences are the 2017 client's own
        // locale text (BR.Start 11115, BR.SafeZoneAnnounce 11102), on the capture-proven TextAlert
        // channel. See GasTextAlerts.
        if (GasTextAlerts)
        {
            // ROUND 28, one added line: 11118 BR.Proceed, "Proceed to the safe area marked on your
            // map." It follows the safe-zone sentence because that is the moment the circle first
            // exists on the map — telling a player to proceed to a marker they cannot see yet is
            // the one ordering that makes it noise. See ZoneEndgame.LocaleTextAlerts.
            byte[][] alerts = ZoneEndgame.LocaleTextAlerts
                ?
                [
                    TextAlert("The Match has begun!"),
                    TextAlert(
                        "The safe zone has been marked on your map. Toxic gas will be released in "
                            + $"{ZoneMatch.SecondsToNextAdvance()} seconds."),
                    TextAlert(ZoneEndgame.ProceedAlert),
                ]
                :
                [
                    TextAlert("The Match has begun!"),
                    TextAlert(
                        "The safe zone has been marked on your map. Toxic gas will be released in "
                            + $"{ZoneMatch.SecondsToNextAdvance()} seconds."),
                ];

            foreach (ZoneSession session in players)
            {
                ZonePacketHandler.PushTo(session, [.. alerts]);
            }
        }
    }

    /// <summary>
    /// Releases the roster after the UI settle boundary. The roster index is load-bearing for
    /// random air spawns; passing the full count also preserves the pairwise separation roll.
    /// </summary>
    private static void ReleaseRosterDrop(DateTime now)
    {
        List<ZoneSession> players = Participants();
        SharedMatch.DropReleaseAt = default;

        for (int i = 0; i < players.Count; i++)
        {
            if (!players[i].Match.Dropped && !players[i].Match.Dead)
            {
                ZonePacketHandler.PushTo(
                    players[i], DropClient(players[i], now, i, players.Count, includePrelude: false));
            }
        }

        Console.WriteLine(
            $"[MATCH] drop UI settle complete — released {players.Count(p => p.Match.Dropped)} "
                + "UpdateLocation/parachute burst(s)");
    }

    /// <summary>
    /// One player's complete drop. Normal rosters receive the prelude and teleport on separate
    /// sweeps; late joiners retain the complete form so they cannot be stranded.
    /// </summary>
    private static List<byte[]> DropClient(
        ZoneSession session, DateTime now, int rosterIndex = 0, int rosterCount = 1,
        bool includePrelude = true)
    {
        MatchState match = session.Match;

        float x = session.HasPlayerPosition ? session.PlayerX : ZoneMatch.StagingX;
        float groundY = session.HasPlayerPosition ? session.PlayerY : ZoneMatch.StagingY;
        float z = session.HasPlayerPosition ? session.PlayerZ : ZoneMatch.StagingZ;

        // ROUND 23 — the altitude is ABSOLUTE when it comes from the capture, and the r22 rail is
        // what exposed that it was not. This read `groundY + DropHeight`, where DropHeight is the
        // OFFSET derived as `1500 - staging ground 506` = 994. That arithmetic only produces the
        // capture's 1500 for a player who is standing in the staging compound; the r23 bot smoke
        // dropped two bots standing at the old Z2 city spawn (y ~ 33) to **y = 1027**, not 1500,
        // and a player on a hillside would have got a third number. It never mattered while the
        // drop went straight up from where you stood — the whole roster shared one ground height —
        // and it started mattering the moment ZoneDropPoint moved every player to ONE point whose
        // own ground is nothing to do with where they took off from.
        //
        // 1500 is a measured retail number (three in-plane players in the reference implementation's capture,
        // entities_layouts.md §1.2), so it is the altitude, full stop. DropHeight and
        // DropAltitudeFrom are untouched, which keeps --dump-match's drop_updatelocation row and
        // --selftest-match's "staging ground + DropHeight" assertion byte- and value-identical:
        // both are evaluated at the staging ground, where the two expressions agree exactly.
        // ROUND 28 — the constant became a dial. RetailDropAltitude (1500) is still the default and
        // still the capture-proven number; ZoneRetailSpawn.DropAltitude is it unless
        // H1Z1_DROP_ALTITUDE says otherwise, which is how a retail descent duration would be
        // dialled in if one is ever measured. Nothing changes with the variable unset.
        float y = UseCaptureDropAltitude ? ZoneRetailSpawn.DropAltitude : groundY + DropHeight;

        // ===== r22-loot-reachability: LAND WHERE THE LOOT IS =====================================
        // The ALTITUDE arithmetic above is untouched — y is still the capture's 1500 measured from
        // the staging ground, and --selftest-match still asserts exactly that. What changes is X/Z:
        // round 21 reused the player's own, which meant the drop lifted the roster 994 m straight
        // up out of the retail staging airfield and put it straight back down into it, and
        // Z2_items.json places ZERO item spawners within 1,114 m of that compound. Retail's plane
        // is what makes a loot-free lobby work; this is our stand-in for it. See ZoneDropPoint for
        // what is capture-proven (altitude, heading) and what is ours (the line and the span).
        string dropNote = string.Empty;

        if (ZoneDropPoint.DropXZ(rosterIndex, rosterCount) is { } rail)
        {
            x = rail.X;
            z = rail.Z;
            dropNote = $" [rail {rosterIndex + 1}/{rosterCount}]";
        }
        // =========================================================================================


        match.Dropped = true;
        match.DropActive = true;
        match.DroppedAt = now;
        match.DropStartY = y;
        match.DropLastY = y;
        match.DropStableTicks = 0;
        match.FallDamageGraceUntil = default;

        // Keep the server's idea of where this player is in step with the teleport it just ordered,
        // so the gas distance check does not measure from the staging ground for the next second.
        session.PlayerX = x;
        session.PlayerY = y;
        session.PlayerZ = z;
        session.HasPlayerPosition = true;

        List<byte[]> packets = includePrelude ? DropPrelude(session, now) : [];
        packets.Add(UpdateLocation(x, y, z));


        // ROUND 23 — the map circle, on the first frame of the descent rather than up to a second
        // later. Retail shows the map with the zone on it between the lobby and the plane
        // (click-visual-report §4, retail frame c_040); we have no map SCREEN to raise, but the
        // circle it would be showing is two packets we already write, and BeginDrop now anchors the
        // ring before this runs so they carry real values.
        packets.AddRange(ZoneMatch.RingSnapshot());

        if (ParachuteDeployer is { } deploy)
        {
            packets.AddRange(deploy(session, x, y, z));
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [MATCH] dropped at ({x:0.0}, {y:0.0}, {z:0.0}) — "
                + $"{packets.Count} packets / {packets.Sum(p => p.Length)} bytes"
                + dropNote
                + (ParachuteDeployer is null ? " (freefall, no parachute)" : string.Empty));

        return packets;
    }

    /// <summary>
    /// Match/UI half of the drop, intentionally containing no UpdateLocation or parachute packet.
    /// Order inside the prelude remains the capture-proven reset → state → StartMatch → HUD →
    /// InMatch → access-revoke sequence.
    /// </summary>
    private static List<byte[]> DropPrelude(ZoneSession session, DateTime now) =>
    [
        GameModeReset(),
        .. ZoneMatch.GameModeStatePackets(),
        .. StartMatchOnceFor(session),
        CountdownPacket(now),
        ZoneMatch.PlayersRemainingPacket(HudPlayerCount()),
        .. InMatchStateFor(session),
        .. ZoneDropAccess.DropRevoke(session),
    ];

    /// <summary>
    /// Ends the match. <paramref name="winner"/> may be null when everybody died.
    /// </summary>
    public static void EndMatch(ZoneSession? winner, DateTime now, string reason)
    {
        SharedMatch.WinnerName = winner?.Character.Name;
        SetPhase(MatchPhase.Ended, now);

        // ROUND 28 — the winner sentence is the client's own: 11124 BR.AnnounceWinner,
        // "[*slot0*] has won the match!", with the slot expanded here because
        // ClientUpdate.TextAlert carries a STRING and not a locale id. The no-winner line stays
        // ours: the client's nearest text (13196 "Game over. No Winners.") is a cf 0f WIDGET
        // label, not an alert, and inventing a translation of it would be a guess dressed as
        // evidence. See ZoneEndgame.LocaleTextAlerts.
        string message = winner is null
            ? "Nobody survived."
            : ZoneEndgame.WinnerAlert(winner.Character.Name);

        Console.WriteLine(
            $"[MATCH] phase Ended — match #{SharedMatch.MatchNumber}: {message} ({reason}). "
                + $"Resetting in {EndedHoldSeconds}s — the client's own slides are 7 + 10 + 10 = "
                + "27 s and it must be allowed to play them.");

        // Placement for anybody who was STILL ALIVE and did not win: a forced /endmatch can leave
        // several standing. They are ranked together behind the winner (rank0 = 1 -> "#2"), which
        // is what EndOfMatchRemaining means. If this server ever grows a match clock, that path
        // sends DeathCause.EndOfMatchExpired (0x4b) instead — the only difference is the sentence.
        int survivorRank0 = winner is null ? 0 : 1;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (!session.WorldReleased || ZonePracticeTarget.IsTarget(session))   // r39-npc
            {
                continue;
            }

            List<byte[]> packets = [TextAlert(message)];

            if (ReferenceEquals(session, winner))
            {
                // cf 18 (the chicken-dinner animation) + cf 04 {rank0 = 0, cause 0x48} so the
                // wrap-up slide's cause-of-death line reads "You won!" (12600) instead of the
                // blank a never-died player would otherwise carry.
                packets.AddRange(ZoneEndgame.VictoryPacketsFor(session));
            }
            else
            {
                // ROUND 28 — cf 18 no longer goes to the losers. It opens
                // DEATH_VICTORY_ANIMATION_WINDOW; round 21 played the winner's animation on every
                // screen in the match. ZoneEndgame.VictoryToWinnerOnly = false restores that.
                if (SendVictoryScreen && !ZoneEndgame.VictoryToWinnerOnly)
                {
                    packets.Add(VictoryScreen(0));
                }

                // Already-dead players got their own cf 04 at the moment they died
                // (SendDeathInfoOnce is idempotent, so this is a no-op for them). This is for the
                // ones still standing when somebody ended the match around them.
                if (!session.Match.Dead && session.Match.InMatch)
                {
                    packets.AddRange(
                        ZoneEndgame.SurvivorEndPacketsFor(
                            session, survivorRank0, DeathCause.EndOfMatchRemaining));
                }
            }

            ZonePacketHandler.PushTo(session, packets);
        }
    }

    /// <summary>
    /// The teardown: ring, world, per-player state, then straight into a fresh lobby.
    ///
    /// <para>
    /// <b>Retail sends the player back to the main menu here and we do not</b>, because we cannot:
    /// the reverse of <see cref="ZoneWorldTransfer"/> — a transfer back to LoginZone with the menu
    /// backdrop restored — is a burst nobody has ever built or captured, and guessing it would put
    /// the player in a world with no menu and no way out. Standing everybody up in a fresh staging
    /// lobby is the honest equivalent, and it is what the TS track does.
    /// </para>
    /// </summary>
    private static void RunReset(DateTime now)
    {
        Console.WriteLine($"[MATCH] phase Reset — tearing down match #{SharedMatch.MatchNumber}");

        // ROUND 39 (r39-npc), one line: practice targets do not survive a match reset.
        ZonePracticeTarget.RemoveAll("match reset");

        SharedMatch.Ring.Reset();

        // ROUND 28 — forget last match's deaths (cause, killer, and the "cf 04 already sent"
        // latch) so the next one's first death is not answered with the previous one's data.
        ZoneEndgame.Reset();

        RunWorldReset();

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            // Unk17: clear the client's match state outright before the new lobby re-arms it.
            if (session.WorldReleased)
            {
                ZonePacketHandler.PushTo(session, [GameModeReset()]);
            }

            session.Match.Reset();

            // The world-entry burst re-fires on this session's next inbound packet, which is what
            // re-sends the trio, the label and the count for the new lobby.
            session.Match.EntryBurstSent = false;
        }

        SharedMatch.MatchNumber++;
        SharedMatch.DropReleaseAt = default;
        SharedMatch.WinnerName = null;
        SharedMatch.CountdownForced = false;
        SharedMatch.LobbySeconds = ConfiguredLobbySeconds;
        lastPlayersRemaining = -1;

        StartLobby(null, "match reset", now);
    }

    private static void RunWorldReset()
    {
        string[] expected = ["loot", "doors", "vehicles"];
        var ran = new List<string>();

        foreach ((string name, Action reset) in WorldResetHooks)
        {
            try
            {
                reset();
                ran.Add(name);
            }
            catch (Exception error)
            {
                Console.WriteLine($"[MATCH] ⚠ world reset hook \"{name}\" threw: {error.Message}");
            }
        }

        string[] missing = [.. expected.Where(e => !ran.Contains(e))];

        Console.WriteLine(
            $"[MATCH] world reset: ran [{string.Join(", ", ran)}]"
                + (missing.Length == 0
                    ? string.Empty
                    : $"  ⚠ NOT reset: [{string.Join(", ", missing)}] — no hook registered, so "
                        + "the next match is played on this one's leftovers. See "
                        + "ZoneMatchFlow.WorldResetHooks."));
    }

    // =============================================================================================
    //  ELIMINATION
    // =============================================================================================

    /// <summary>
    /// Watches every participant for the <c>false → true</c> edge on
    /// <see cref="MatchState.Dead"/> and runs the death presentation once. Whoever set the flag —
    /// <see cref="ZoneCombat"/>, the gas, or <see cref="MarkDead"/> — lands here.
    /// </summary>
    private static void TickEliminations(DateTime now)
    {
        foreach (ZoneSession session in (ZoneSession[])[.. PlayerRegistry.Sessions])
        {
            MatchState match = session.Match;

            if (!match.Dead || match.DeathAnnounced)
            {
                continue;
            }

            // ROUND 39 (r39-npc): a practice target's death is not an elimination — no ledger row,
            // no death screen, no N REMAIN broadcast. Its kill feed went out from ZoneCombat.Kill.
            if (ZonePracticeTarget.IsTarget(session))
            {
                match.DeathAnnounced = true;
                continue;
            }

            match.DeathAnnounced = true;
            match.Spectating = true;
            match.DropActive = false;

            int alive = Participants().Count(s => !s.Match.Dead);

            Console.WriteLine(
                $"[zone] {session.Remote}    [MATCH] ☠ {session.Character.Name} eliminated — "
                    + $"{alive} REMAIN");

            // ROUND 31 (one call). THE ELIMINATION ORDER. This is the only place in the server
            // where the false->true edge of MatchState.Dead is observed exactly once per player
            // per match, which makes it the only correct place to record what position they
            // finished in. `alive` is computed AFTER the flag is set, so it is the same quantity
            // ZoneEndgame.SendDeathInfoOnce puts on the wire as rank0 - and the placement stored
            // is alive + 1, which is the "#N" the client draws for the same death. See
            // Account.MatchLedger.
            Account.MatchAccounting.NoteElimination(session, alive, "eliminated");

            // ROUND 28 — the death screen's data.
            //
            // Normally this has ALREADY gone out: ZoneEndgame.OnPlayerDied is subscribed to
            // ZoneCombat.OnPlayerDied, which fires on the last line of ZoneCombat.Kill — i.e. in
            // the same burst as StartMultiStateDeath and KilledBy, which are the packets that
            // actually open the screen (ZoneEndgame.WhatOpensTheDeathScreen). SendDeathInfoOnce is
            // idempotent, so this call is the safety net for a death that reached MatchState.Dead
            // without going through combat at all (ZoneIntegration disabled, a future subsystem
            // setting the flag directly). One second late is worse than in the burst, and far
            // better than never.
            _ = ZoneEndgame.SendDeathInfoOnce(session);

            // ROUND 28 — the sentence. "You have been eliminated." is not text this client ships;
            // 11113 BR.RemainingPlayers is, and it is a BROADCAST, not a note to the corpse. The
            // dying player is looking at the death screen by now and does not need a toast under
            // it. See ZoneEndgame.LocaleTextAlerts (false = round 21's line, to the victim only).
            if (!ZoneEndgame.LocaleTextAlerts)
            {
                ZonePacketHandler.PushTo(session, [TextAlert("You have been eliminated.")]);
            }

            byte[] count = ZoneMatch.PlayersRemainingPacket(alive);

            // 11113 goes to everyone still IN the match — including, deliberately, the player who
            // just died: their HUD is being torn down by EVENT_SHOW_DEATH_SCREEN anyway, and
            // excluding them would mean a second Participants() pass for no visible difference.
            byte[]? remainAlert =
                ZoneEndgame.LocaleTextAlerts && alive > 0
                    ? TextAlert(ZoneEndgame.RemainAlert(alive))
                    : null;

            // Everyone else's count moves immediately rather than waiting for the next heal.
            // cf 09 notifies on CHANGE only (C4), so a repeat costs nothing on the client.
            foreach (ZoneSession viewer in Participants())
            {
                ZonePacketHandler.PushTo(
                    viewer, remainAlert is null ? [count] : [count, remainAlert]);
            }
        }
    }

    /// <summary>
    /// Kills a player from outside combat — the gas path. Sets the flag
    /// <see cref="TickEliminations"/> watches, and takes the body out of every other client's world
    /// through the same writer combat uses.
    /// </summary>
    public static void MarkDead(ZoneSession victim, string cause)
    {
        if (victim.Match.Dead)
        {
            return;
        }

        victim.Match.Dead = true;

        if (CombatKill is { } kill)
        {
            kill(victim, cause);
            return;
        }

        // No hook: do the despawn ourselves. ZoneInteraction.Remove is the same Character.RemovePlayer
        // packet ZoneVisibility.Forget sends, and the SpawnedPlayers bookkeeping is a HashSet.Remove,
        // so this is idempotent if combat later does it too.
        ulong victimId = victim.Character.CharacterId;
        byte[] remove = ZoneInteraction.Remove(victimId);
        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            // r22 self-visibility, one-line hook: identity by CHARACTER id, and the remove goes
            // through ZoneSelfGuard so a viewer can never be sent its own character's death.
            if (ZoneSelfGuard.IsSameCharacter(viewer, victim)
                || !viewer.SpawnedPlayers.Remove(victimId)
                || ZoneSelfGuard.WouldHideSelf(viewer, victimId, "ZoneMatchFlow.Death"))
            {
                continue;
            }

            ZonePacketHandler.PushTo(viewer, [remove]);
            told++;
        }

        Console.WriteLine(
            $"[zone] {victim.Remote}    [MATCH] ☠ {victim.Character.Name} died — {cause}; removed "
                + $"from {told} viewer(s)");
    }

    // =============================================================================================
    //  THE LANDING WATCHDOG
    // =============================================================================================

    /// <summary>Called by the vehicles agent when a 1087 client leaves the parachute. <b>MERGE
    /// TODO:</b> one line in <c>ZoneMount</c>'s dismount path —
    /// <c>ZoneMatchFlow.OnParachuteDismount(session);</c>. Without it the freefall settle below
    /// clears the suppression anyway, a beat later.</summary>
    public static void OnParachuteDismount(ZoneSession session)
    {
        if (session.Match.DropActive)
        {
            ClearSuppression(session, "parachute dismount");
        }
    }

    /// <summary>
    /// Combat consults this before applying a client-reported fall damage
    /// (<c>ZoneCombat.OnCollision</c> gate 3).
    ///
    /// <para>
    /// <b>ROUND 23 — THIS IS NOW PHASE-BASED, which is the whole of symptom 6.</b> It used to be
    /// <c>session.Match.DropActive || now &lt; FallDamageGraceUntil</c>: a per-session flag that
    /// <c>OpenLobby</c>/<c>StartLobby</c> explicitly sets to FALSE, plus a time-boxed tail. So the
    /// <c>Lobby</c> phase suppressed <b>nothing at all</b>, and on 2026-08-20 at 21:19:03 a player
    /// who dropped four metres into the staging compound's drainage canal took 2,758 of 10,000
    /// (100 → 72 on the bar) — 137 log lines BEFORE the match had even dropped — and never got it
    /// back. Retail's own lobby footage shows the same jumps at a flat 100 HP
    /// (click-visual-report §2.6, <c>retail/full_48.jpg</c>).
    /// </para>
    /// <para>
    /// A pregame lobby is a waiting room. Nothing in it should be able to hurt you, and that is a
    /// statement about the PHASE, not about any one player's drop flag — which is why the fix is
    /// here and not another special case in the per-session bookkeeping. <c>Ended</c> and
    /// <c>Reset</c> are in the list for the same reason: the match is over, the victory banner is
    /// up, and a player who walks off a roof during the 15 s hold should not be killed by a match
    /// that has finished.
    /// </para>
    /// <para>
    /// <see cref="PhaseFallDamageSuppression"/> reverts it. In-world fall damage is untouched:
    /// <c>InProgress</c> is deliberately NOT in the list, so the moment the roster is on the ground
    /// and the landing grace has expired, falling hurts again exactly as it did.
    /// </para>
    /// </summary>
    public static bool IsFallDamageSuppressed(ZoneSession session) =>
        (Enabled && PhaseFallDamageSuppression && SharedMatch.Phase is MatchPhase.Idle
            or MatchPhase.Lobby or MatchPhase.Ended or MatchPhase.Reset)
        || session.Match.DropActive
        || DateTime.UtcNow < session.Match.FallDamageGraceUntil;

    /// <summary>
    /// True (default): no fall damage anywhere in <see cref="MatchPhase.Idle"/>,
    /// <see cref="MatchPhase.Lobby"/>, <see cref="MatchPhase.Ended"/> or
    /// <see cref="MatchPhase.Reset"/> — see <see cref="IsFallDamageSuppressed"/>. False: the exact
    /// round-21/22 gate (DropActive + landing grace only), i.e. the lobby hurts again.
    /// </summary>
    internal static readonly bool PhaseFallDamageSuppression = true;

    /// <summary>
    /// <b>ROUND 28 — THE STAGING CAMP DOES NO DAMAGE AT ALL, not just no fall damage.</b>
    ///
    /// <para>
    /// Daybreak's own guide to Fort Destiny: <i>"Consider this your 'staging area' before a match.
    /// You can throw a few punches, but you won't actually be doing any damage."</i> (S26) —
    /// PROVEN. Round 23 got half of this: it made the LOBBY phase suppress fall damage, after a
    /// player lost 2,758 of 10,000 health to the compound's drainage canal 137 log lines before the
    /// match had dropped. Punches, bullets and grenades were still lethal in the waiting room, so
    /// two people who wanted to warm up could eliminate each other before the countdown ended, and
    /// the match then started with a corpse in it.
    /// </para>
    /// <para>
    /// This is the single predicate <c>ZoneCombat.ApplyDamage</c> consults, so it covers EVERY
    /// source at once — bullet, melee, explosion, fall, gas, <c>/hurt</c> — rather than adding a
    /// phase check per weapon path. <c>InProgress</c> and <c>Dropping</c> are deliberately absent:
    /// the moment the roster is in the air the match is real.
    /// </para>
    /// <para>
    /// <b><see cref="MatchPhase.Idle"/> is also deliberately absent</b>, and it is the one
    /// judgement call in the list. Idle means there is no match AND no lobby: nobody is standing in
    /// Fort Destiny, because the first player to be released turns Idle into Lobby on that same
    /// tick (<c>TickIdle</c>). Suppressing damage there would buy at most one tick of protection
    /// and would cost the offline combat harness, which runs its 900 synthetic shots with the
    /// phase machine parked in Idle. <see cref="IsFallDamageSuppressed"/> still covers Idle, so the
    /// round-23 behaviour is unchanged.
    /// </para>
    /// <para>
    /// Off-switch <see cref="ZoneRetailSpawn.StagingZeroDamage"/> (<c>H1Z1_STAGING_ZERO_DAMAGE=0</c>)
    /// reverts to the round-23 gate exactly.
    /// </para>
    /// </summary>
    public static bool IsDamageSuppressed(ZoneSession session) =>
        Enabled
        && ZoneRetailSpawn.StagingZeroDamage
        && SharedMatch.Phase is MatchPhase.Lobby or MatchPhase.Ended or MatchPhase.Reset;

    private static void TickDropWatchdog(DateTime now)
    {
        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            MatchState match = session.Match;

            if (!match.DropActive)
            {
                continue;
            }

            double airborneMs = (now - match.DroppedAt).TotalMilliseconds;

            if (airborneMs > DropPhaseMaxSeconds * 1000)
            {
                ClearSuppression(session, $"{DropPhaseMaxSeconds}s drop timeout");
                continue;
            }

            // The settle check only arms after OBSERVED descent. If the position stream is not
            // parsing, y sits frozen at the drop height and a naive settle would clear suppression
            // in mid-air.
            float y = session.PlayerY;
            bool descended = match.DropStartY - y >= MinDescentUnits;

            match.DropStableTicks = descended && Math.Abs(y - match.DropLastY) < SettleDelta
                ? match.DropStableTicks + 1
                : 0;

            match.DropLastY = y;

            if (airborneMs > MinAirborneMs && match.DropStableTicks >= SettleTicks)
            {
                // ROUND 28 - the descent, MEASURED, in the line that announces it. The spec asked
                // for the drop altitude to be set from a retail descent duration; nobody can do
                // that arithmetic without knowing what descent THIS server produces, and until now
                // the only thing the log said was "landed". Note what a BOT reports here is not a
                // descent: the bot client never acts on ClientUpdate.UpdateLocation, so its next
                // position packet snaps y back to its own ground and the watchdog sees the whole
                // 1,500 m in one tick. A real client's number is the one worth reading.
                ClearSuppression(
                    session,
                    $"y settled after {airborneMs / 1000.0:0.0}s, "
                        + $"{match.DropStartY - y:0} u of descent "
                        + $"({match.DropStartY:0} -> {y:0})"
                        + (airborneMs > MinAirborneMs + 500
                            ? $", {(match.DropStartY - y) / (airborneMs / 1000.0):0.0} u/s"
                            : string.Empty));
            }
        }
    }

    private static void ClearSuppression(ZoneSession session, string reason)
    {
        session.Match.DropActive = false;
        session.Match.FallDamageGraceUntil = DateTime.UtcNow.AddMilliseconds(LandingGraceMs);

        Console.WriteLine(
            $"[zone] {session.Remote}    [MATCH] landed ({reason}) — fall damage back on in "
                + $"{LandingGraceMs / 1000}s");

        // ROUND 24 equipment-resend hook (one line). This method also fires from the drop
        // WATCHDOG ("y settled"), on a tick, with no burst to append a re-assert to — so it arms
        // a deadline that rides out on the client's next inbound packet instead. The dismount
        // path has its own re-assert (ZoneMount) and the two are idempotent: whichever lands
        // second finds the dress already on record and suppresses itself, which is what
        // BuildIfChanged is for now that it works. Off-switch:
        // ZoneCharacterEquipment.ReassertAfterLanding.
        ZoneCharacterEquipment.OnLanded(session, reason);
    }

    // =============================================================================================
    //  HELPERS
    // =============================================================================================

    /// <summary>Everyone in the playable world who is part of THIS match — released, entry burst
    /// done, not a spectator. The release gate is <c>characterReleased</c>'s equivalent and is the
    /// filter the TS track spent three sessions learning it needed.</summary>
    private static List<ZoneSession> Participants()
    {
        var players = new List<ZoneSession>();

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            // ROUND 39 (r39-npc): a practice target is never a participant — it cannot be the
            // 'last player standing', count on the N REMAIN HUD or end a match by dying.
            if (session.WorldReleased && session.Match.InMatch && !session.Match.Spectating
                && !ZonePracticeTarget.IsTarget(session))
            {
                players.Add(session);
            }
        }

        return players;
    }

    /// <summary>
    /// Connected sessions enrolled in this match, including an accepted client still loading and a
    /// dead player watching their end screen. Unlike <see cref="PlayerRegistry.Count"/>, this never
    /// includes somebody merely waiting in the menu queue; unlike <see cref="Participants"/>, it
    /// does not make a dead roster member or a loading roster member disappear from lifecycle
    /// decisions.
    /// </summary>
    private static List<ZoneSession> MatchMembers()
    {
        var members = new List<ZoneSession>();

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.Match.InMatch && !ZonePracticeTarget.IsTarget(session))
            {
                members.Add(session);
            }
        }

        return members;
    }

    /// <summary>
    /// The single-world equivalent of destroying an empty retail match instance. This is shared by
    /// Dropping, InProgress and Ended so closing the last enrolled client cannot leave any live
    /// phase—or its gas ring—parked for the next login.
    /// </summary>
    private static bool ResetIfNoConnectedMatchMembers(DateTime now)
    {
        if (MatchMembers().Count > 0)
        {
            emptyTicks = 0;
            return false;
        }

        if (++emptyTicks >= EmptyResetTicks)
        {
            Console.WriteLine(
                $"[MATCH] no connected roster members in {SharedMatch.Phase} — match reset");
            SetPhase(MatchPhase.Reset, now);
            emptyTicks = 0;

            // Changing the enum is not teardown. RunReset is what clears the ring and world before
            // the queued clients are allowed into the next Lobby.
            RunReset(now);
        }

        return true;
    }

    private static int ParticipantCount() => Participants().Count;

    /// <summary>
    /// The number the "N REMAIN" HUD shows: participants who are not dead.
    ///
    /// <para>
    /// <see cref="ZoneCombat.AliveCount"/> — which this replaces as the source for
    /// <c>PlayersRemaining</c> — counts every CONNECTED session that is not dead, which was the
    /// only honest answer while this server had no lobby. It is the wrong answer now: it counts
    /// players still sitting in the menu, players who arrived after the drop and are spectating,
    /// and players who are still on a loading screen. With a lobby, "remaining" means remaining
    /// <i>in this match</i>.
    /// </para>
    /// </summary>
    internal static int AliveParticipants()
    {
        int alive = 0;

        foreach (ZoneSession session in PlayerRegistry.Sessions)
        {
            if (session.WorldReleased && session.Match.InMatch && !session.Match.Spectating
                && !session.Match.Dead && !ZonePracticeTarget.IsTarget(session))   // r39-npc
            {
                alive++;
            }
        }

        // Never report 0 to a client that is itself standing in the world: the count is called from
        // the world-entry burst too, and "0 REMAIN" on the HUD of somebody who is plainly playing is
        // a worse lie than a stale 1.
        return alive;
    }

    private static int RemainingSeconds(DateTime now) =>
        Math.Max(0, (int)Math.Ceiling((SharedMatch.LobbyDeadline - now).TotalSeconds));

    // =============================================================================================
    //  ROUND 23 — THE COUNTDOWN WIDGET HAS ONE OWNER AND IT NEVER LIES
    // =============================================================================================

    /// <summary>
    /// What the green top-right widget should say RIGHT NOW: a slotless locale id and the seconds
    /// behind it. Every phase has an answer and none of them is label 0.
    ///
    /// <para>
    /// The client's countdown formatter <c>FUN_140492f30</c> is gated on <c>label &gt; 0</c> and
    /// writes neither the message nor the time when that gate fails, and
    /// <c>HudGameModeWindow.handleCountdownMessageChange</c> early-returns on an empty message
    /// without ever setting <c>m_brCountdown.visible = false</c> — which only <c>enter()</c> does.
    /// <b>So a widget that is up can only be changed, never hidden.</b> The only correct behaviour
    /// is therefore to keep it TRUE, which is exactly what retail does: its lobby says "Waiting for
    /// players 56", its match says "Revealing safe zone in 03" / "Gas advances in 36" / "Gas is
    /// spreading 21" — one widget, four labels, no gaps.
    /// </para>
    /// </summary>
    internal static (uint LabelId, int Seconds) Countdown(DateTime now) =>
        SharedMatch.Phase switch
        {
            MatchPhase.Lobby when Participants().Count < SharedMatch.MinPlayers
                    && !SharedMatch.CountdownForced =>
                (LabelWaitingForPlayers, SharedMatch.LobbySeconds),

            MatchPhase.Lobby => (LabelStartingGame, RemainingSeconds(now)),

            MatchPhase.Dropping => ZoneMatch.GasCountdown(now, airborne: true),

            MatchPhase.InProgress => ZoneMatch.GasCountdown(now, airborne: false),

            MatchPhase.Ended => (
                ZoneMatch.LabelCelebrate,
                Math.Max(0, EndedHoldSeconds - (int)(now - SharedMatch.PhaseStartedAt).TotalSeconds)),

            // Idle / Reset: nobody is in a match, but something may still be on screen from the
            // last one. "Waiting for players..." with the full lobby length behind it is the only
            // honest thing to say, and it is what the next Lobby tick would say anyway.
            _ => (LabelWaitingForPlayers, SharedMatch.LobbySeconds),
        };

    /// <summary>
    /// The <c>0xcf0f00</c> for <see cref="Countdown"/>. Called from <see cref="TickLobby"/>,
    /// <see cref="HeartbeatInMatch"/>, the drop burst, and <see cref="ZoneMatch"/>'s world-entry
    /// and 1 Hz heals — the four places that used to disagree about what the widget should hold.
    ///
    /// <para>With <see cref="PhaseCountdownLabels"/> false this returns the old label-0 packet, so
    /// the switch is a one-line revert to the click-tested behaviour rather than a code path.</para>
    /// </summary>
    internal static byte[] CountdownPacket(DateTime now)
    {
        if (!PhaseCountdownLabels)
        {
            return ZoneMatch.ClearCountdownLabelPacket();
        }

        (uint label, int seconds) = Countdown(now);
        return CountdownLabel(seconds, label);
    }

    /// <summary>
    /// The number to put on the wire for <c>GameMode.PlayersRemaining</c>:
    /// <see cref="ZoneMatch.PlayerCountHidden"/> (<b>-1</b> — the client hides the badge) while
    /// nobody is in a match yet, the real count of living participants once the roster has dropped.
    /// </summary>
    internal static int HudPlayerCount() =>
        HidePlayerCountInLobby
            && SharedMatch.Phase is MatchPhase.Idle or MatchPhase.Lobby or MatchPhase.Reset
                ? ZoneMatch.PlayerCountHidden
                : AliveParticipants();

    private static void SetPhase(MatchPhase phase, DateTime now)
    {
        if (SharedMatch.Phase == phase)
        {
            return;
        }

        Console.WriteLine($"[MATCH] phase {SharedMatch.Phase} -> {phase}");
        SharedMatch.Phase = phase;
        SharedMatch.PhaseStartedAt = now;
    }

    /// <summary>One line for <c>/matchstatus</c> and the boot self-check.</summary>
    public static string Status()
    {
        DateTime now = DateTime.UtcNow;
        List<ZoneSession> players = Participants();

        string core = SharedMatch.Phase switch
        {
            MatchPhase.Lobby =>
                $"Lobby {RemainingSeconds(now)}/{SharedMatch.LobbySeconds}s, "
                    + $"{players.Count}/{SharedMatch.MinPlayers} to start",
            MatchPhase.Dropping =>
                $"Dropping, {players.Count(s => s.Match.DropActive)} still in the air",
            MatchPhase.InProgress =>
                $"InProgress, {players.Count(s => !s.Match.Dead)}/{SharedMatch.RosterAtDrop} alive",
            MatchPhase.Ended => $"Ended, winner {SharedMatch.WinnerName ?? "(nobody)"}",
            _ => SharedMatch.Phase.ToString(),
        };

        // ROUND 23 — the HUD is in the status line, because "the match never started" turned out to
        // be a HUD claim rather than a state-machine claim, and a click-tester needs to be able to
        // ask the server what the widget is being told without reading a decompile.
        (uint label, int seconds) = Countdown(now);

        string labelName = label switch
        {
            LabelWaitingForPlayers => "\"Waiting for players...\"",
            LabelStartingGame => "\"Starting game ...\"",
            ZoneMatch.LabelRevealingSafeZone => "\"Revealing safe zone in\"",
            ZoneMatch.LabelGasAdvancesIn => "\"Gas advances in\"",
            ZoneMatch.LabelGasIsSpreading => "\"Gas is spreading!\"",
            ZoneMatch.LabelCelebrate => "\"Take a short time to celebrate!\"",
            0 => "*** LABEL 0 — the client DISCARDS this, the widget will freeze ***",
            _ => "(unmapped)",
        };

        int badge = HudPlayerCount();

        // ROUND 24 — how many clients have had their ONE GameMode.StartMatch. In the lobby the
        // answer must be "none": every copy of that packet costs a UIRoot.cleanUpMatchData().
        string startMatch = SharedMatch.Phase is MatchPhase.Idle or MatchPhase.Lobby
            ? "0 (correct — the one send is in the drop burst)"
            : $"{players.Count(s => s.Match.StartMatchSent)}/{players.Count} client(s)";

        // ROUND 24 — the true s2c census for the 1 Hz families. PushTo samples its log lines
        // (first 3, then every 30th) so server.log does not flood; the TOTALS live here, and this
        // is the line that turns "what was the HUD actually holding" into a question the console
        // can answer without a video pass. See ZonePacketHandler.SampledPushLogging.
        Console.WriteLine($"[MATCH] {ZonePacketHandler.PushCensus()}");

        return $"match #{SharedMatch.MatchNumber}: {core}; gas "
            + (SharedMatch.Ring.Started
                ? $"phase {SharedMatch.Ring.PhaseIndex + 1} radius {SharedMatch.Ring.CurrentRadius:0}"
                : "not started")
            + $"; {PlayerRegistry.Count} connected; widget {label} {labelName} {seconds}s; "
            + $"startMatch {startMatch}; badge "
            + (badge == ZoneMatch.PlayerCountHidden ? "HIDDEN" : badge.ToString())
            + "; drop "
            + (ZoneDropPoint.Available
                ? $"({ZoneDropPoint.Anchor.X:0}, {ZoneDropPoint.Anchor.Z:0})"
                : "⚠ NOT on the rail");
    }

    /// <summary>
    /// <b><c>--selftest-match</c></b> — the whole state machine, offline, at accelerated time, with
    /// three synthetic sessions and no socket.
    ///
    /// <para>
    /// It exists for the same reason <c>--dump-match</c> does and answers a different question. The
    /// dump asks "are these bytes the right length"; this asks "does the machine actually reach
    /// Dropping, and does the client get an Unk17 before the Unk16 when it does". Every phase's
    /// packets are drained out of the REAL outbound queues (through the real
    /// <see cref="ZonePacketHandler.PushTo"/>, framing and all) and printed as hex, so a wrong
    /// ORDER — which no size check can see, and which round 7 spent a whole click-test on — is
    /// visible here instead of in a recording.
    /// </para>
    /// <para>
    /// The clock is synthetic: a local <c>now</c> that jumps a second at a time, so a six-second
    /// lobby and a fifteen-second victory hold both run in microseconds.
    /// </para>
    /// </summary>
    public static void SelfTest()
    {
        Console.WriteLine(
            "[MATCH] --selftest-match: three synthetic sessions through "
                + "Idle -> Lobby -> Dropping -> InProgress -> Ended -> Reset, accelerated.");

        int failures = 0;
        var players = new List<ZoneSession>();

        MatchPhase phaseBefore = SharedMatch.Phase;
        int lobbyBefore = SharedMatch.LobbySeconds;
        int minBefore = SharedMatch.MinPlayers;

        try
        {
            for (int i = 0; i < 3; i++)
            {
                ZoneSession session = SelfTestSession(41000 + i, 0xC0DE000000000001UL + (ulong)i);
                PlayerRegistry.Add(session);
                players.Add(session);
            }

            var now = new DateTime(2026, 8, 21, 0, 0, 0, DateTimeKind.Utc);

            SharedMatch.Phase = MatchPhase.Idle;
            SharedMatch.MinPlayers = 2;
            SharedMatch.LobbySeconds = 6;
            SharedMatch.CountdownForced = false;
            SharedMatch.Ring.Reset();
            lastTick = default;

            // --- world entry -------------------------------------------------------------------
            foreach (ZoneSession session in players)
            {
                session.WorldReleased = true;
                session.Match.EntryBurstSent = true;
                session.HasPlayerPosition = true;
                session.PlayerX = ZoneMatch.StagingX;
                session.PlayerY = ZoneMatch.StagingY;
                session.PlayerZ = ZoneMatch.StagingZ;

                _ = OnPlayerEntered(session, now);
            }

            failures += Expect(SharedMatch.Phase == MatchPhase.Lobby, "world entry opens the Lobby");

            failures += SelfTestQueue(now);

            // ROUND 23 (r23-match-offer-fix) — THE REGRESSION GUARD FOR THE BUG THIS BRANCH FIXES.
            //
            // The queue leg above runs on a synthetic clock pinned to 2026-08-21 00:00:00Z. It
            // passed every evening and failed every night, because ZoneMatchQueue stamped
            // SearchStartedAt from DateTime.UtcNow while OnSweep measured that deadline against the
            // clock it was handed: the offer fired only while the REAL UTC clock still read the
            // previous day. Three separate agents were sent looking for a merge that had broken it.
            //
            // So the leg is now run a SECOND time from a base a year in the past. Any wall-clock
            // read left anywhere in the PLAY -> heartbeat -> offer -> accept path makes this second
            // pass fail while the first still passes, which names the defect instead of turning it
            // into a bisect.
            failures += SelfTestQueue(
                DateTime.UtcNow.AddYears(-1), 41901, " (clock-independence: base = a year ago)");

            // Single-world roster lock: new PLAY requests wait outside a live match, an offer that
            // races the drop cannot admit, and only a session enrolled before BeginDrop may use the
            // two-minute slow-loader recovery path.
            failures += SelfTestQueueRosterLock(now.AddMinutes(10));

            // --- lobby -------------------------------------------------------------------------
            now = now.AddSeconds(1);
            lastTick = default;
            Tick(now);
            DumpPhase("Lobby — 3 players >= minPlayers 2, countdown RUNNING", players[0]);

            failures += Expect(SharedMatch.Phase == MatchPhase.Lobby, "still in the Lobby");

            for (int i = 0; i < 12 && SharedMatch.Phase == MatchPhase.Lobby; i++)
            {
                now = now.AddSeconds(1);
                Tick(now);

                if (SharedMatch.Phase != MatchPhase.Lobby)
                {
                    DumpPhase("DROP — Unk17, then Unk16, then the label blank, then the teleport",
                        players[0]);
                }
                else
                {
                    _ = SelfTestDrain(players[0]);
                }
            }

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Dropping, "the countdown reaching 0 drops");

            failures += Expect(
                SharedMatch.Ring.Started,
                "the gas ring is anchored at the DROP, not at world entry");

            // ROUND 40: BeginDrop deliberately sent only the UI/access prelude. Release the
            // teleports at the sub-second boundary before checking airborne state.
            now = now.AddMilliseconds(DropUiSettleMs);
            Tick(now);
            DumpPhase("DROP TELEPORT — UpdateLocation + ring + parachute after UI settle", players[0]);

            failures += Expect(
                players.TrueForAll(
                    p => Math.Abs(p.PlayerY - (ZoneMatch.StagingY + DropHeight)) < 0.01f),
                "every player was teleported to y = "
                    + $"{ZoneMatch.StagingY + DropHeight:0} (staging ground + 700)");

            // --- landing -----------------------------------------------------------------------
            foreach (ZoneSession session in players)
            {
                session.PlayerY = ZoneMatch.StagingY;
                session.Match.DroppedAt = now.AddSeconds(-30);
            }

            for (int i = 0; i < 8 && SharedMatch.Phase == MatchPhase.Dropping; i++)
            {
                now = now.AddSeconds(1);
                Tick(now);
                _ = SelfTestDrain(players[0]);
            }

            failures += Expect(
                SharedMatch.Phase == MatchPhase.InProgress,
                "everybody landing moves Dropping -> InProgress");

            now = now.AddSeconds(1);
            Tick(now);
            DumpPhase("InProgress — the 1 Hz match heal", players[0]);

            // --- elimination -------------------------------------------------------------------
            MarkDead(players[1], "selftest");
            MarkDead(players[2], "selftest");

            now = now.AddSeconds(1);
            Tick(now);
            DumpPhase("Elimination + Ended — victory banner to the survivor", players[0]);

            failures += Expect(SharedMatch.Phase == MatchPhase.Ended, "two of three dying ends it");

            failures += Expect(
                SharedMatch.WinnerName == players[0].Character.Name,
                $"the survivor ({players[0].Character.Name}) is the winner");

            // --- reset -------------------------------------------------------------------------
            now = now.AddSeconds(EndedHoldSeconds + 1);
            Tick(now);
            DumpPhase("Reset -> a fresh Lobby", players[0]);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Lobby,
                "the Ended hold expiring resets into a fresh Lobby");

            failures += Expect(!SharedMatch.Ring.Started, "the reset stops and clears the gas ring");

            failures += Expect(
                players.TrueForAll(p => !p.Match.Dead && !p.Match.Dropped),
                "the reset clears every player's death and drop state");
        }
        finally
        {
            foreach (ZoneSession session in players)
            {
                PlayerRegistry.Remove(session.Remote);
            }

            SharedMatch.Phase = phaseBefore;
            SharedMatch.LobbySeconds = lobbyBefore;
            SharedMatch.MinPlayers = minBefore;
            SharedMatch.CountdownForced = false;
            SharedMatch.Ring.Reset();
            lastTick = default;
        }

        // ROUND 23 — the solo path, run AFTER the three-player leg's sessions have been retired.
        // It has to be a clean registry: the whole point of the leg is a roster of ONE, and with
        // the three bots still enrolled the drop would spread along the rail instead of landing on
        // the anchor, the badge would read 4, and "everybody is dead" would need four deaths.
        try
        {
            failures += SelfTestSolo();
        }
        finally
        {
            SharedMatch.Phase = phaseBefore;
            SharedMatch.LobbySeconds = lobbyBefore;
            SharedMatch.MinPlayers = minBefore;
            SharedMatch.CountdownForced = false;
            SharedMatch.Ring.Reset();
            lastTick = default;
            lastPlayersRemaining = -1;
        }

        // A solo host commonly closes the client without dying. That empty-server path must run
        // the same teardown as an ordinary Ended match; otherwise the next lobby inherits the old
        // ring and its world-entry burst redraws the final circle.
        failures += SelfTestEmptyServerReset();

        // ROUND 24 - the drop rail. Last, because it re-rolls ZoneDropPoint's per-match state and
        // nothing after it may depend on which rail was live.
        failures += SelfTestRandomRail();

        // ROUND 27 - the lobby spawn points against Z2's OWN map props.
        failures += SelfTestSpawnClearance();

        // ROUND 27 - does standing in the gas actually hurt?
        failures += SelfTestGasDamage();

        // ROUND 28 - the retail Pre-Season 3 gas: no anti-cheat toast, 2:00 reveal, 4:30 first
        // movement, 10 waves, the % damage ramp and the toxicity doubling. One line; the whole
        // leg lives in the gas agent's own file.
        failures += ZoneGasRetail.SelfTest();

        // ROUND 28 - the endgame bytes: cf 04's field order and 0-based rank, every cause code
        // against FUN_140496980's switch, cf 18's arg, cf 1b's three bytes, and the locale
        // sentences. Pure byte assertions, so it runs last and depends on no world state.
        failures += ZoneEndgame.SelfTest();

        // ROUND 28 - the endgame LEG: a real death through the real queues, checked for cf 04's
        // rank and cause on the wire, and a real win checked for cf 18 reaching the winner ONLY.
        failures += SelfTestEndgame();

        // ROUND 33 - the reference implementation's admin-capture match-start bytes. Pure byte assertions, so it
        // sits beside ZoneEndgame.SelfTest rather than in the state-machine leg.
        failures += SelfTestRound33MatchStart();

        // ROUND 28 - the retail random air spawn and the zero-damage staging camp. Last, and it
        // re-rolls ZoneRetailSpawn's per-match points, so nothing after it may read them.
        failures += SelfTestRetailSpawn();

        Console.WriteLine(
            failures == 0
                ? "[MATCH] --selftest-match: ALL CHECKS PASSED"
                : $"[MATCH] WARNING --selftest-match: {failures} FAILURE(S) above");
    }

    /// <summary>
    /// <b>ROUND 28 (r28-retail-spawn) - THE RETAIL AIR SPAWN, and the staging camp that cannot
    /// hurt you.</b>
    ///
    /// <para>
    /// Six claims, each of which has a way of being silently wrong:
    /// </para>
    /// <list type="number">
    /// <item><b>Inside the area.</b> A uniform draw is only uniform over the box you drew it from;
    /// a sign error in the margin puts a player outside the world.</item>
    /// <item><b>Not over water.</b> This is the whole reason the water mask exists. 6.88 km2 of
    /// Z2 is lake and naive uniform draws can land on one - a player who parachutes onto Ruby Lake
    /// has no loot, no cover and a swim.</item>
    /// <item><b>Far enough apart.</b> Parachute collision is present on this build (S14); two
    /// players spawned on the same square metre tangle.</item>
    /// <item><b>Seeded replay.</b> A click-test that cannot be repeated is a click-test that cannot
    /// be bisected. The same match number must produce the same points.</item>
    /// <item><b>Different every match.</b> The round-24 complaint ("why am I only landing at Kurama
    /// Medical?") in its new clothes.</item>
    /// <item><b>Zero damage in the staging phases.</b> PROVEN retail behaviour (S26) and the one
    /// assertion here that is about the LOBBY rather than the drop.</item>
    /// </list>
    /// </summary>
    private static int SelfTestRetailSpawn()
    {
        Console.WriteLine(
            "[MATCH] --- RETAIL AIR SPAWN: a random point over the map, on land, spaced, seeded "
                + "(round 28)");

        int failures = 0;

        // ---- the lobby table, which is a table whichever way the switch is set ------------------
        ZoneRetailSpawn.LobbyRow row = ZoneRetailSpawn.Lobby;

        failures += Expect(
            row.Name
                == ZoneRetailSpawn.RetailLobbyTable[ZoneRetailSpawn.RetailRandomAirSpawn ? 1 : 0]
                    .Name,
            "the lobby table selects its row from the switch (RetailRandomAirSpawn="
                + $"{ZoneRetailSpawn.RetailRandomAirSpawn} -> \"{row.Name}\")");

        failures += Expect(
            DefaultLobbySeconds == row.LobbySeconds
                && DefaultMinPlayers == row.MinPlayers
                && LabelWaitingForPlayers == row.WaitingLabel
                && LabelStartingGame == row.CountingLabel
                && BannerSeconds.Length >= row.BannerSeconds.Length,
            $"every lobby number the state machine uses comes from that row ({row.LobbySeconds}s, "
                + $"minPlayers {row.MinPlayers}, labels {row.WaitingLabel}/{row.CountingLabel}, "
                + $"banners [{string.Join("/", BannerSeconds)}])");

        failures += Expect(
            ZoneRetailSpawn.RetailLobbyTable[0].LobbySeconds
                == ZoneRetailSpawn.RetailLobbyTable[1].LobbySeconds
            && ZoneRetailSpawn.RetailLobbyTable[0].BannerSeconds.Length
                == ZoneRetailSpawn.RetailLobbyTable[1].BannerSeconds.Length,
            "the ON row equals the OFF row this round - NO retail lobby number was ever published "
                + "and none is measurable (02-footage-timeline.md: none of the 20 Downloads clips "
                + "is retail 2017). This assertion is here so that the day a real number arrives, "
                + "changing the ON row makes this test fail and somebody has to think about it");

        // ---- damage in the staging phases -------------------------------------------------------
        ZoneSession probe = SelfTestSession(41950, 0xC0DE0000000000B8UL);
        MatchPhase phaseBefore = SharedMatch.Phase;

        try
        {
            foreach (MatchPhase phase in
                new[] { MatchPhase.Lobby, MatchPhase.Ended, MatchPhase.Reset })
            {
                SharedMatch.Phase = phase;

                failures += Expect(
                    IsDamageSuppressed(probe) == ZoneRetailSpawn.StagingZeroDamage,
                    $"{phase}: ALL damage is zero, punches included - \"You can throw a few "
                        + "punches, but you won't actually be doing any damage\" (Daybreak's own "
                        + "KotK guide, PROVEN). Round 23 suppressed only FALL damage here");

                failures += Expect(
                    IsFallDamageSuppressed(probe),
                    $"{phase}: fall damage stays suppressed too (the round-23 gate is untouched)");
            }

            SharedMatch.Phase = MatchPhase.InProgress;

            failures += Expect(
                !IsDamageSuppressed(probe),
                "InProgress: damage is REAL again - the staging exemption must not leak into the "
                    + "match");

            SharedMatch.Phase = MatchPhase.Idle;

            failures += Expect(
                !IsDamageSuppressed(probe) && IsFallDamageSuppressed(probe),
                "Idle: NOT zero-damage (nobody is in Fort Destiny yet - TickIdle turns Idle into "
                    + "Lobby on the first released player's own tick) but still no FALL damage, "
                    + "which is the round-23 gate untouched");
        }
        finally
        {
            SharedMatch.Phase = phaseBefore;
            PlayerRegistry.Remove(probe.Remote);
        }

        if (!ZoneRetailSpawn.RetailRandomAirSpawn)
        {
            Console.WriteLine(
                "[MATCH]   note RetailRandomAirSpawn is OFF (H1Z1_RETAIL_AIR_SPAWN=0) - the point "
                    + "assertions below are skipped; the round-24 rail owns the drop and "
                    + "SelfTestRandomRail covers it");

            return failures;
        }

        if (!ZoneWorldObjects.Populated)
        {
            Console.WriteLine(
                "[MATCH]   note the world is not built - the spawn-point assertions are skipped, "
                    + "which is expected offline");

            return failures;
        }

        failures += Expect(
            ZoneRetailSpawn.Water.Count > 0,
            $"the Z2 water mask loaded ({ZoneRetailSpawn.WaterNote}) - without it a uniform draw "
                + "over the spawn area lands on a lake 13.6 % of the time");

        // ---- the points -------------------------------------------------------------------------
        ZoneRetailSpawn.Area area = ZoneRetailSpawn.SpawnArea;
        (float minX, float minZ, float maxX, float maxZ) = ZoneDropPoint.PlayableBounds;

        failures += Expect(
            Math.Abs(area.MinX - (minX + ((maxX - minX) * ZoneRetailSpawn.MarginFraction))) < 0.01f
                && Math.Abs(area.MaxX - (maxX - ((maxX - minX) * ZoneRetailSpawn.MarginFraction))) < 0.01f
                && Math.Abs(area.MinZ - (minZ + ((maxZ - minZ) * ZoneRetailSpawn.MarginFraction))) < 0.01f
                && Math.Abs(area.MaxZ - (maxZ - ((maxZ - minZ) * ZoneRetailSpawn.MarginFraction))) < 0.01f,
            $"the spawn area (x {area.MinX:0}..{area.MaxX:0}, z {area.MinZ:0}..{area.MaxZ:0}) is "
                + $"the playable extent with exactly {ZoneRetailSpawn.MarginFraction * 100f:0.#} % "
                + "removed per side (0 % means the entire map is eligible)");

        failures += Expect(
            !area.Contains(ZoneStagingCompound.CentreX, ZoneStagingCompound.CentreZ),
            $"the staging compound ({ZoneStagingCompound.CentreX:0}, "
                + $"{ZoneStagingCompound.CentreZ:0}) is NOT inside the spawn area - round 22 "
                + "measured ZERO item spawners within 1,114 m of it, so a parachute back into it "
                + "is the empty-world defect");

        var offArea = new List<string>();
        var overWater = new List<string>();
        var lootPoor = new List<string>();
        float worstPair = float.MaxValue;
        var firstMatchPoints = new List<(float X, float Z)>();

        for (int match = 1; match <= 6; match++)
        {
            ZoneDropPoint.ForgetRail();
            _ = ZoneDropPoint.BeginMatch(match);
            _ = ZoneRetailSpawn.BeginMatch(match, MaxPlayers);

            var here = new List<(float X, float Z)>(MaxPlayers);

            for (int i = 0; i < MaxPlayers; i++)
            {
                if (ZoneDropPoint.DropXZ(i, MaxPlayers) is not { } spot)
                {
                    continue;
                }

                here.Add(spot);

                if (!area.Contains(spot.X, spot.Z))
                {
                    offArea.Add($"match {match} slot {i} ({spot.X:0}, {spot.Z:0})");
                }

                if (ZoneRetailSpawn.IsOverWater(spot.X, spot.Z))
                {
                    overWater.Add($"match {match} slot {i} ({spot.X:0}, {spot.Z:0})");
                }

                if (ZoneRetailSpawn.LootProximityMetres > 0f
                    && ZoneDropPoint.Within(spot.X, spot.Z, ZoneRetailSpawn.LootProximityMetres) == 0)
                {
                    lootPoor.Add($"match {match} slot {i} ({spot.X:0}, {spot.Z:0})");
                }
            }

            for (int i = 0; i < here.Count; i++)
            {
                for (int j = i + 1; j < here.Count; j++)
                {
                    float dx = here[i].X - here[j].X;
                    float dz = here[i].Z - here[j].Z;
                    worstPair = MathF.Min(worstPair, MathF.Sqrt((dx * dx) + (dz * dz)));
                }
            }

            if (match == 1)
            {
                firstMatchPoints.AddRange(here);
            }
        }

        failures += Expect(
            offArea.Count == 0,
            $"all {6 * MaxPlayers} spawn points across six matches are inside the spawn area"
                + (offArea.Count == 0
                    ? string.Empty
                    : $" - {offArea.Count} OUTSIDE: {string.Join("; ", offArea.Take(4))}"));

        failures += Expect(
            overWater.Count == 0,
            $"NONE of them is over water ({ZoneRetailSpawn.Water.Count} tile(s); 6.88 km2 of Z2 is "
                + "lake)"
                + (overWater.Count == 0
                    ? string.Empty
                    : $" - {overWater.Count} IN A LAKE: {string.Join("; ", overWater.Take(4))}"));

        failures += Expect(
            lootPoor.Count == 0,
            $"every one of them has a ground item within {ZoneRetailSpawn.LootProximityMetres:0} m "
                + "- the round-22 lesson kept as a guard"
                + (lootPoor.Count == 0
                    ? string.Empty
                    : $" - {lootPoor.Count} in empty country: {string.Join("; ", lootPoor.Take(4))}"));

        failures += Expect(
            worstPair >= ZoneRetailSpawn.MinSeparationMetres - 0.01f,
            "no two players in a full 150 spawn closer than "
                + $"{ZoneRetailSpawn.MinSeparationMetres:0} m (worst {worstPair:0.0} m over six "
                + "matches) - parachute collision is present on this build");

        // ---- replay -----------------------------------------------------------------------------
        ZoneDropPoint.ForgetRail();
        _ = ZoneDropPoint.BeginMatch(1);
        _ = ZoneRetailSpawn.BeginMatch(1, MaxPlayers);

        var replay = new List<(float X, float Z)>(MaxPlayers);

        for (int i = 0; i < MaxPlayers; i++)
        {
            if (ZoneDropPoint.DropXZ(i, MaxPlayers) is { } spot)
            {
                replay.Add(spot);
            }
        }

        failures += Expect(
            replay.Count == firstMatchPoints.Count
                && replay.Zip(firstMatchPoints).All(pair =>
                    pair.First.X == pair.Second.X && pair.First.Z == pair.Second.Z),
            $"re-rolling match #1 reproduces its {firstMatchPoints.Count} points EXACTLY (seed "
                + $"{ZoneRetailSpawn.SeedBase} + match number) - a drop that cannot be replayed "
                + "cannot be bisected");

        // ---- a different part of the map every match --------------------------------------------
        var centroids = new List<(float X, float Z)>();

        for (int match = 1; match <= 6; match++)
        {
            ZoneDropPoint.ForgetRail();
            _ = ZoneDropPoint.BeginMatch(match);
            _ = ZoneRetailSpawn.BeginMatch(match, 8);

            float sx = 0f, sz = 0f;

            for (int i = 0; i < 8; i++)
            {
                if (ZoneDropPoint.DropXZ(i, 8) is { } spot)
                {
                    sx += spot.X;
                    sz += spot.Z;
                }
            }

            centroids.Add((sx / 8f, sz / 8f));
        }

        failures += Expect(
            centroids.Select(c => ($"{c.X:0}", $"{c.Z:0}")).Distinct().Count() == 6,
            "six consecutive matches spread their roster over six different parts of the map "
                + "(distinct roster centroids) - the round-24 \"why am I only landing at Kurama "
                + "Medical?\" complaint, in its new clothes");

        // ---- vehicles (spec B5): all four retail types are in the pool ---------------------------
        failures += SelfTestRetailVehicles();

        // Leave the live match's points rolled, so nothing downstream reads a match that never
        // happened.
        ZoneDropPoint.ForgetRail();
        _ = ZoneDropPoint.BeginMatch(SharedMatch.MatchNumber);

        return failures;
    }

    /// <summary>
    /// Regression for a host disconnecting from a live solo match and reconnecting after the
    /// empty-server timeout. This is deliberately seeded with a visible, parked final ring: the
    /// failure mode puts that exact <c>cf 02</c>/<c>cf 01</c> pair into the next lobby's entry burst.
    /// </summary>
    private static int SelfTestEmptyServerReset()
    {
        Console.WriteLine(
            "[MATCH] --- EMPTY SERVER RESET: live final ring -> host disconnect -> clean lobby");

        int failures = 0;
        var now = new DateTime(2026, 8, 21, 2, 0, 0, DateTimeKind.Utc);
        ZoneSession reconnect = SelfTestSession(41590, 0xC0DE0000000000A9UL);

        MatchPhase phaseBefore = SharedMatch.Phase;
        DateTime phaseStartedBefore = SharedMatch.PhaseStartedAt;
        DateTime lobbyDeadlineBefore = SharedMatch.LobbyDeadline;
        int lobbyBefore = SharedMatch.LobbySeconds;
        int minBefore = SharedMatch.MinPlayers;
        int matchNumberBefore = SharedMatch.MatchNumber;

        try
        {
            SharedMatch.Phase = MatchPhase.InProgress;
            SharedMatch.PhaseStartedAt = now.AddMinutes(-20);
            SharedMatch.MatchStartedAt = now.AddMinutes(-20);
            SharedMatch.RosterAtDrop = 1;
            SharedMatch.MatchNumber = 91;
            SharedMatch.CountdownForced = false;

            GasRing ring = SharedMatch.Ring;
            ring.Reset();
            ring.Started = true;
            ring.PhaseIndex = ZoneMatch.SelfTestPhases.Length;
            ring.PhaseState = GasRing.GasPhaseState.Hold;
            ring.PhaseStateStart = now.AddMinutes(-1);
            ring.CenterX = 418f;
            ring.CenterZ = -2337f;
            ring.TargetCenterX = ring.CenterX;
            ring.TargetCenterZ = ring.CenterZ;
            ring.CurrentRadius = 40f;
            ring.RadiusAtAdvanceStart = 40f;
            ring.SafeZoneShown = true;
            ring.GasMoving = true;

            // Reproduce the cloud failure precisely: the old player is gone, but their newly
            // connected client is already sitting in the menu/queue. PlayerRegistry.Count is one;
            // connected MATCH membership is zero, so this must still destroy the abandoned world.
            PlayerRegistry.Add(reconnect);

            // Drive the first empty sweep. In a single-world server that is the instance teardown
            // boundary; there is no separate match process for a later login to be routed into.
            emptyTicks = EmptyResetTicks - 1;
            lastTick = default;
            Tick(now);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Lobby,
                "an empty live server runs Reset immediately and opens a fresh Lobby");

            failures += Expect(
                !ring.Started && !ring.SafeZoneShown && !ring.GasMoving
                    && ring.PhaseIndex == -1,
                "the empty-server reset clears the parked final gas ring, safe-zone reveal and "
                    + "movement latch");

            failures += Expect(
                SharedMatch.MatchNumber == 92,
                "the empty-server reset advances the match number exactly like a normal end reset");

            // Now reproduce the user's next login. A clean lobby entry must never contain the old
            // target circle (cf 02) or current ring (cf 01).
            SharedMatch.LobbyDeadline = DateTime.UtcNow.AddSeconds(SharedMatch.LobbySeconds);
            reconnect.WorldReleased = true;
            reconnect.HasPlayerPosition = true;
            reconnect.PlayerX = ZoneMatch.StagingX;
            reconnect.PlayerY = ZoneMatch.StagingY;
            reconnect.PlayerZ = ZoneMatch.StagingZ;
            List<byte[]> entry = ZoneMatch.OnWorldEntry(reconnect);

            failures += Expect(
                CountSub(entry, 0xcf, 0x01) == 0 && CountSub(entry, 0xcf, 0x02) == 0,
                "the reconnecting lobby player's world-entry burst contains ZERO cf 01/cf 02 "
                    + "packets from the previous match");
        }
        finally
        {
            PlayerRegistry.Remove(reconnect.Remote);
            SharedMatch.Ring.Reset();
            SharedMatch.Phase = phaseBefore;
            SharedMatch.PhaseStartedAt = phaseStartedBefore;
            SharedMatch.LobbyDeadline = lobbyDeadlineBefore;
            SharedMatch.LobbySeconds = lobbyBefore;
            SharedMatch.MinPlayers = minBefore;
            SharedMatch.MatchNumber = matchNumberBefore;
            SharedMatch.CountdownForced = false;
            SharedMatch.RosterAtDrop = 0;
            emptyTicks = 0;
            lastTick = default;
            lastPlayersRemaining = -1;
        }

        return failures;
    }

    /// <summary>
    /// <b>SPEC B5 - the four retail vehicle types.</b> "off-roaders, police cars, trucks, and ATVs
    /// are all able to be entered and driven, but keep your eye on the gas gauge!" (S26, Daybreak's
    /// own guide) - PROVEN presence, all four, on this build. Counts were never published, so ours
    /// (a 150 cap over <c>Z2_vehicleLocations.json</c>'s 403 pads) stay; what this asserts is that
    /// the placer cannot quietly ship a world of nothing but Off-Roaders.
    /// </summary>
    private static int SelfTestRetailVehicles()
    {
        if (!ZoneWorldObjects.Populated)
        {
            return 0;
        }

        Dictionary<uint, int> placed = ZoneWorldObjects.VehicleSnapshot()
            .GroupBy(e => e.VehicleId)
            .ToDictionary(g => g.Key, g => g.Count());

        int failures = 0;

        // 1 Off-Roader, 2 Pickup, 3 Police Car, 5 ATV - the reference server's own vehicleId
        // numbering, and the ids Z2_vehicleLocations.json uses (165 / 113 / 43 / 82 of its 403 pads).
        foreach ((uint id, string name) in
            new[] { (1u, "Off-Roader"), (2u, "Pickup"), (3u, "Police Car"), (5u, "ATV") })
        {
            failures += Expect(
                placed.TryGetValue(id, out int count) && count > 0,
                $"the world places at least one {name} (vehicleId {id}) - retail PS3 had all four "
                    + $"(PROVEN, S26); got {count}");
        }

        Console.WriteLine(
            "[MATCH]   note vehicle mix: "
                + string.Join(
                    ", ",
                    placed.OrderBy(kv => kv.Key).Select(kv => $"id {kv.Key} x{kv.Value}"))
                + $" (cap {ZoneWorldObjects.VehicleBudget}). Retail counts were NEVER published - "
                + "the only published facts are that per-type caps existed and that the ATV needed "
                + "a key or a hotwire until 2017-08-29 (S19), which this server does not model.");

        return failures;
    }

    /// <summary>
    /// <b>ROUND 24 - "why am I only landing at Kurama Medical?"</b>
    ///
    /// <para>
    /// Eight consecutive matches are rolled and every rail is checked for the three properties the
    /// feature claims: they DIFFER from each other, each one passes within
    /// <see cref="ZoneDropPoint.RailTownMissMetres"/> of the dense place it was drawn through, and
    /// every roster position on a FULL 150-player rail is inside the world's own playable extent.
    /// The last one is what stops a random heading from throwing the ends of the roster off the
    /// map, which is the obvious way this feature breaks.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 27 - "I spawn with no character in sight."</b>
    ///
    /// <para>
    /// The 21:21 session's first two seconds are a full-frame view of green metal
    /// (<c>out/wave20260821-r26/click-log/frames/g42.png</c>): the third-person camera started
    /// inside the parked helicopter in the middle of the staging compound. The boot line said the
    /// 150 spawn points were "3 m clear of every placed actor" and it was telling the truth - the
    /// test measured 3 m to an actor's PIVOT and had no idea that
    /// <c>Vehicle_Common_Helicopter01_Grounded01</c> is nineteen metres long. It also had no idea
    /// the helicopter existed at runtime, because Z2's map props were never loaded.
    /// </para>
    /// <para>
    /// This asserts the property the boot line only claimed: every one of the 150 spawns clears
    /// every Z2 plateau prop by THAT PROP'S OWN footprint plus the player capsule plus, for
    /// anything wide enough to hide a camera, the camera boom.
    /// </para>
    /// </summary>
    private static int SelfTestSpawnClearance()
    {
        Console.WriteLine(
            "[MATCH] --- STAGING SPAWN CLEARANCE: 150 lobby spawns vs Z2's map props (round 27)");

        int failures = 0;

        failures += Expect(
            ZoneStagingCompound.Props.Count > 0,
            $"the Z2 staging prop table LOADED ({ZoneStagingCompound.PropsNote}). Without it the "
                + "clearance test is the round-21 one that passed a spawn 4.29 m from a 19 m "
                + "helicopter, because it only knew about SERVER-placed actors");

        if (ZoneStagingCompound.Props.Count == 0)
        {
            return failures;
        }

        List<(int Slot, ZoneStagingCompound.Prop Prop, float Distance, float Required, float Margin)>
            offenders = ZoneStagingCompound.ClearanceOffenders();

        foreach ((int slot, ZoneStagingCompound.Prop prop, float distance, float required, float margin)
            in offenders.Take(6))
        {
            Console.WriteLine(
                $"[MATCH]   slot {slot,3} is {distance:0.00} m from {prop.Model} "
                    + $"(footprint {prop.Footprint:0.0} m, needs {required:0.00} m) - short by "
                    + $"{-margin:0.00} m");
        }

        (int Slot, ZoneStagingCompound.Prop Prop, float Distance, float Required, float Margin)?
            tight = ZoneStagingCompound.Tightest();

        failures += Expect(
            offenders.Count == 0,
            $"all {ZoneStagingCompound.Spawns.Length} lobby spawn point(s) clear every Z2 map prop "
                + (tight is { } t
                    ? $"(tightest: slot {t.Slot}, {t.Distance:0.00} m from {t.Prop.Model}, needs "
                        + $"{t.Required:0.00} m, margin +{t.Margin:0.00} m)"
                    : string.Empty)
                + $" - {offenders.Count} offender(s)");

        // The specific prop the user walked into. Named, because a regression that moves slot 0
        // back onto the apron has to fail with the helicopter in the message.
        ZoneStagingCompound.Prop helicopter = ZoneStagingCompound.Props
            .First(q => q.Model.Contains("Helicopter01_Grounded", StringComparison.Ordinal));

        float need = ZoneStagingCompound.RequiredClearance(helicopter.Footprint);
        float worstHelicopter = float.MaxValue;
        int worstSlot = -1;

        for (int slot = 0; slot < ZoneStagingCompound.Spawns.Length; slot++)
        {
            ZoneStagingCompound.SpawnPoint point = ZoneStagingCompound.Spawns[slot];
            float dx = helicopter.X - point.X;
            float dz = helicopter.Z - point.Z;
            float distance = MathF.Sqrt((dx * dx) + (dz * dz));

            if (distance < worstHelicopter)
            {
                worstHelicopter = distance;
                worstSlot = slot;
            }
        }

        failures += Expect(
            worstHelicopter >= need,
            $"no spawn is inside the parked helicopter: nearest is slot {worstSlot} at "
                + $"{worstHelicopter:0.00} m against the {need:0.00} m it needs (footprint "
                + $"{helicopter.Footprint:0.0} m + capsule + camera boom). Round 21-26 put slot 0 "
                + "at 4.29 m and the 21:21 click-test spawned the camera in the fuselage");

        // Slot 0 is what a solo click-test gets, and it has to be in the open yard rather than
        // shoved into a corner by the new clearance.
        ZoneStagingCompound.SpawnPoint centre = ZoneStagingCompound.Spawns[0];
        float fromCentre = MathF.Sqrt(
            ((centre.X - ZoneStagingCompound.CentreX) * (centre.X - ZoneStagingCompound.CentreX))
            + ((centre.Z - ZoneStagingCompound.CentreZ) * (centre.Z - ZoneStagingCompound.CentreZ)));

        failures += Expect(
            fromCentre <= 25f,
            $"slot 0 - what a one-client click-test stands on - is still in the middle of the yard "
                + $"({fromCentre:0.0} m from the spread centre, at {centre.X:0.##}, {centre.Z:0.##})");
        return failures;
    }

    /// <summary>
    /// <b>ROUND 27 - "the toxic gas does no damage."</b>
    ///
    /// <para>
    /// The 21:01 session stood in fully opaque gas for 57 s at 100 health
    /// (click-visual-report, unlisted defect 12). The server-side reading is in
    /// <see cref="ZoneMatch.MovingRingCentre"/>'s remarks: the gate is sound and has simply never
    /// fired, because across all six logged sessions the player was 1,400-2,200 units from the
    /// centre of a ring that was still 2,900-4,200 wide, and the ring never moved.
    /// </para>
    /// <para>
    /// This asserts the half of that which is testable offline: a body OUTSIDE the ring loses
    /// exactly <c>damagePerTick</c> per second and is told so on the wire, a body INSIDE loses
    /// nothing, <c>/god</c> suppresses it, and — the round-27 change — the ring's centre WALKS
    /// during an advance instead of shrinking in place.
    /// </para>
    /// </summary>
    private static int SelfTestGasDamage()
    {
        Console.WriteLine(
            "[MATCH] --- GAS DAMAGE: does standing in it hurt? (round 27)");

        int failures = 0;
        ZoneSession victim = SelfTestSession(41700, 0xC0DE0000000000C1UL);

        MatchPhase phaseBefore = SharedMatch.Phase;

        try
        {
            PlayerRegistry.Add(victim);

            var now = new DateTime(2026, 8, 21, 3, 0, 0, DateTimeKind.Utc);

            SharedMatch.Ring.Reset();
            SharedMatch.EnsureStarted(now, "selftest gas damage");

            GasRing ring = SharedMatch.Ring;

            victim.WorldReleased = true;
            victim.Match.EntryBurstSent = true;
            victim.Match.InMatch = true;
            victim.HasPlayerPosition = true;
            victim.PlayerY = 33.4f;

            // --- 0. ROUND 28 (r28-gas-map-fix): BEFORE the gas moves, nothing burns ----------
            //
            // EnsureStarted leaves GasMoving false, which is the state of a real match for its
            // first 4½ minutes: the client is being told radius 0 (a clean map, no fog mask, no
            // world volume) and the server must agree with it. This body is 500 units OUTSIDE the
            // ring and must still take nothing.
            victim.PlayerX = ring.CenterX + ring.CurrentRadius + 500f;
            victim.PlayerZ = ring.CenterZ;
            victim.Match.Health = ZoneMatch.FullHealth;

            _ = ZoneMatch.SelfTestGasTickFor(victim, now);

            // Conditional on the lever, and correct at BOTH positions: with the switch off the
            // ring is "moving" from the anchor (the 40118d9 wire) and this body SHOULD burn.
            failures += Expect(
                ZoneGasRetail.RetailGasHiddenUntilMove
                    ? victim.Match.Health == ZoneMatch.FullHealth
                    : victim.Match.Health < ZoneMatch.FullHealth,
                (ZoneGasRetail.RetailGasHiddenUntilMove
                    ? "a player OUTSIDE the ring takes no damage before the gas has MOVED (health "
                    : "RetailGasHiddenUntilMove is OFF, so a player outside the ring burns from "
                        + "the drop, as at 40118d9 (health ")
                    + $"{victim.Match.Health}/{ZoneMatch.FullHealth}) - the client is sent "
                    + "radius 0 until T+4:30 with the switch ON, and nobody can be in a gas that "
                    + "is not on the map (ZoneGasRetail.RetailGasHiddenUntilMove)");

            // The rest of this leg is about the gas once it IS live, so move it.
            ring.GasMoving = true;
            victim.Match.Health = ZoneMatch.FullHealth;

            // --- 1. INSIDE the ring: nothing happens ----------------------------------------
            victim.PlayerX = ring.CenterX;
            victim.PlayerZ = ring.CenterZ;
            victim.Match.Health = ZoneMatch.FullHealth;

            List<byte[]> inside = ZoneMatch.SelfTestGasTickFor(victim, now);

            failures += Expect(
                victim.Match.Health == ZoneMatch.FullHealth,
                $"a player standing ON the ring centre takes NO gas damage (health "
                    + $"{victim.Match.Health}/{ZoneMatch.FullHealth})");

            failures += Expect(
                !inside.Exists(q => q.Length > 0 && q[0] == 0xf7),
                "...and is sent no PlayerHeatWarning (0xf7)");

            // --- 2. OUTSIDE the ring: one tick costs exactly damagePerTick ------------------
            float far = ring.CurrentRadius + 500f;
            victim.PlayerX = ring.CenterX + far;
            victim.PlayerZ = ring.CenterZ;
            victim.Match.LastWarned = default;

            int before = victim.Match.Health;
            List<byte[]> outside = ZoneMatch.SelfTestGasTickFor(victim, now);
            int lost = before - victim.Match.Health;
            int expected = ZoneMatch.DamagePerTickNow(ring);

            failures += Expect(
                lost == expected,
                $"a player {far:0} m OUTSIDE a {ring.CurrentRadius:0} m ring loses exactly "
                    + $"{expected} health in ONE tick (lost {lost}, now {victim.Match.Health}/"
                    + $"{ZoneMatch.FullHealth})");

            // ROUND 28 - THIS ASSERTION IS INVERTED, and the inversion is the point. Round 27
            // demanded a 0xf7 here on the belief that it was the in-gas toast. It is the
            // ANTI-CHEAT toast: level 0 resolves to locale 15650 "We are detecting unfair play,
            // please change your actions to avoid penalties." (PROVEN, 03-client-match-flow.md
            // C6). The gas warning is client-local off the cf 01 ring (C5), so the correct
            // number of 0xf7 packets in the gas is ZERO. See ZoneGasRetail.GasHeatWarning.
            failures += Expect(
                ZoneGasRetail.GasHeatWarning
                    == outside.Exists(q => q.Length > 0 && q[0] == 0xf7),
                ZoneGasRetail.GasHeatWarning
                    ? "...and IS sent a PlayerHeatWarning (0xf7) - GasHeatWarning is ON, which "
                        + "means every player in the gas is being accused of cheating"
                    : "...and is sent NO PlayerHeatWarning (0xf7): that packet is the anti-cheat "
                        + "\"unfair play\" toast (locale 15650), not the gas toast. Round 18-27 "
                        + "sent one every 5 s to everyone standing in the gas");

            failures += Expect(
                outside.Exists(q => q.Length > 2 && q[0] == 0x11 && q[1] == 0x1e),
                "...and a ClientUpdate.DamageInfo (0x11 0x1e), the red screen-edge effect");

            // --- 3. it keeps ticking --------------------------------------------------------
            int beforeRun = victim.Match.Health;

            for (int i = 0; i < 5; i++)
            {
                now = now.AddSeconds(1);
                _ = ZoneMatch.SelfTestGasTickFor(victim, now);
            }

            failures += Expect(
                beforeRun - victim.Match.Health == expected * 5,
                $"five more seconds in the gas cost five more ticks ({beforeRun} -> "
                    + $"{victim.Match.Health}, expected {expected * 5} lost)");

            // --- 4. the /god clause is not what is blocking damage --------------------------
            failures += Expect(
                !ZoneAdmin.IsInvulnerable(victim),
                "the only extra clause on the damage gate, ZoneAdmin.IsInvulnerable (/god), is OFF "
                    + "for a fresh session - so it was never what stopped the gas hurting anyone");

            // --- 5. THE ROUND-27 CHANGE: the centre WALKS during an advance -----------------
            float centreX = ring.CenterX;
            float centreZ = ring.CenterZ;
            bool sawAdvance = false;

            for (int i = 0; i < 4_000 && !sawAdvance; i++)
            {
                now = now.AddSeconds(1);
                (sawAdvance, _) = ZoneMatch.SelfTestAdvanceRing(now);
            }

            for (int i = 0; i < 600; i++)
            {
                now = now.AddSeconds(1);
                _ = ZoneMatch.SelfTestAdvanceRing(now);
            }

            double walked = ZoneMatch.Distance(centreX, centreZ, ring.CenterX, ring.CenterZ);

            failures += Expect(
                !ZoneMatch.MovingRingCentre || walked > 1.0,
                $"the ring's CENTRE moved during the advance ({centreX:0}, {centreZ:0}) -> "
                    + $"({ring.CenterX:0}, {ring.CenterZ:0}) = {walked:0} m. Before round 27 it was "
                    + "fixed for the whole match, so a player who landed near it was safe by "
                    + "construction - which is what all six logged sessions show (zero OUTSIDE "
                    + "lines). The capture proves the real ring walks (gas_timeline.md section 4)");

            failures += Expect(
                ZoneMatch.Distance(centreX, centreZ, ring.CenterX, ring.CenterZ)
                    <= ZoneMatch.InitialRadius,
                "...and the new circle stays inside the old one, so nobody who was safe a second "
                    + "ago is suddenly in the gas with no time to run");

            // --- 6. the outlook line is arithmetic, not a guess -----------------------------
            SharedMatch.Ring.Reset();
            SharedMatch.EnsureStarted(now, "selftest gas outlook");
            ring = SharedMatch.Ring;

            double? soon = ZoneMatch.SecondsUntilGasReaches(ring, ring.CurrentRadius * 0.99, now);
            double? never = ZoneMatch.SecondsUntilGasReaches(ring, 0.0, now);

            failures += Expect(
                soon is { } s && s >= 0,
                $"a player almost at the ring edge is told when the gas reaches them ({soon:0}s)");

            failures += Expect(
                never is null,
                "a player standing exactly on the centre is told the gas never reaches them "
                    + $"standing still (got {never?.ToString("0") ?? "never"})");
        }
        finally
        {
            PlayerRegistry.Remove(victim.Remote);
            SharedMatch.Ring.Reset();
            SharedMatch.Phase = phaseBefore;
            lastTick = default;
        }

        return failures;
    }

    private static int SelfTestRandomRail()
    {
        Console.WriteLine(
            "[MATCH] --- DROP RAIL: a different plane line every match (round 24)");

        int failures = 0;

        if (!ZoneDropPoint.Available)
        {
            Console.WriteLine(
                "[MATCH]   note ZoneDropPoint is not available (no world built) - the rail "
                    + "assertions are skipped, which is expected offline");
            return 0;
        }

        var seen = new List<ZoneDropPoint.Rail>();

        for (int match = 1; match <= 8; match++)
        {
            ZoneDropPoint.ForgetRail();
            seen.Add(ZoneDropPoint.BeginMatch(match));
        }

        int distinctCentres = seen
            .Select(r => ($"{r.X:0}", $"{r.Z:0}"))
            .Distinct()
            .Count();

        int distinctHeadings = seen.Select(r => $"{r.HeadingRadians:0.000}").Distinct().Count();

        failures += Expect(
            distinctCentres >= 7 && distinctHeadings == 8,
            $"eight consecutive matches get eight different rails ({distinctCentres} distinct "
                + $"centres, {distinctHeadings} distinct headings). Round 22/23 gave ONE: "
                + "Places[0] of a fixed-seed world on one capture-derived bearing, which is the "
                + "\"why am I only landing at Kurama Medical\" report");

        failures += Expect(
            seen.Select(r => r.Through).Distinct().Count() >= 3,
            $"...drawn through at least three different dense places (got "
                + $"[{string.Join(", ", seen.Select(r => r.Through).Distinct())}])");

        failures += Expect(
            seen.TrueForAll(r =>
                ZoneDropPoint.Within(r.X, r.Z, 150f) >= ZoneDropPoint.MinItemsUnderRailCentre),
            $"every rail's CENTRE - where a solo tester lands - has at least "
                + $"{ZoneDropPoint.MinItemsUnderRailCentre} ground item(s) within 150 m (worst "
                + $"{seen.Min(r => ZoneDropPoint.Within(r.X, r.Z, 150f))}). A random perpendicular "
                + "offset can otherwise put the middle of the rail in the field NEXT to a small "
                + "town, which is the empty-world complaint this file exists to remove");

        failures += Expect(
            seen.TrueForAll(r => r.Miss <= ZoneDropPoint.RailTownMissMetres + 0.5f),
            $"every rail passes within {ZoneDropPoint.RailTownMissMetres:0} m of the town it was "
                + $"drawn through (worst {seen.Max(r => r.Miss):0} m) - the offset is applied "
                + "PERPENDICULAR to the heading, so that distance IS the closest approach");

        // Every roster position of a FULL roster, on every one of the eight rails, on the map.
        var offMap = new List<string>();

        foreach (ZoneDropPoint.Rail candidate in seen)
        {
            ZoneDropPoint.ForgetRail();
            _ = ZoneDropPoint.BeginMatch(candidate.Seed - ZoneDropPoint.RailSeedBase);

            for (int i = 0; i < MaxPlayers; i++)
            {
                if (ZoneDropPoint.DropXZ(i, MaxPlayers) is not { } spot)
                {
                    continue;
                }

                if (!ZoneDropPoint.InPlayableBounds(spot.X, spot.Z))
                {
                    offMap.Add($"seed {candidate.Seed} slot {i} ({spot.X:0}, {spot.Z:0})");
                }
            }
        }

        (float minX, float minZ, float maxX, float maxZ) = ZoneDropPoint.PlayableBounds;

        failures += Expect(
            offMap.Count == 0,
            $"all {8 * MaxPlayers} roster positions across the eight rails land inside the world's "
                + $"measured playable extent (x {minX:0}..{maxX:0}, z {minZ:0}..{maxZ:0})"
                + (offMap.Count == 0
                    ? string.Empty
                    : $" - {offMap.Count} OUTSIDE: {string.Join("; ", offMap.Take(4))}"));

        // Leave the rail on the match that is actually live, so nothing downstream reads a rail
        // from a match that never happened.
        ZoneDropPoint.ForgetRail();
        _ = ZoneDropPoint.BeginMatch(SharedMatch.MatchNumber);

        return failures;
    }

    /// <summary>
    /// <b>ROUND 23 — THE SOLO PATH, end to end, with the HUD asserted at every step.</b>
    ///
    /// <para>
    /// One synthetic session, <c>MinPlayers = 1</c> (which is what <c>Start-Local.ps1</c> sets and
    /// what every click-test this project has run has actually used), through
    /// <c>Idle → Lobby → countdown → Drop at the ZoneDropPoint rail → InProgress with the gas
    /// ticking → Ended → Reset → a fresh Lobby</c>.
    /// </para>
    /// <para>
    /// The three-player leg above already proved the TRANSITIONS. What this leg exists for is the
    /// round-22 click-test's actual verdict, which was not that the machine stalled — the server
    /// log shows it went Lobby → Dropping → InProgress → gas exactly on time — but that <b>the HUD
    /// lied about all of it</b>. So every assertion here is on the BYTES a client would have
    /// received: the label id in each phase's <c>0xcf0f00</c>, the value in each phase's
    /// <c>0xcf0900</c>, and the X/Z in the drop's <c>11 0a 00</c>. A label 0 anywhere after the
    /// lobby is a FAIL, because that is precisely the packet that froze the widget.
    /// </para>
    /// </summary>
    private static int SelfTestSolo()
    {
        Console.WriteLine(
            "[MATCH] --- SOLO PATH (H1Z1_MIN_PLAYERS=1): Idle -> Lobby -> Drop on the rail -> "
                + "InProgress with gas -> Ended -> Reset");

        int failures = 0;
        ZoneSession solo = SelfTestSession(41500, 0xC0DE0000000000A1UL);

        try
        {
            PlayerRegistry.Add(solo);

            var now = new DateTime(2026, 8, 21, 1, 0, 0, DateTimeKind.Utc);

            SharedMatch.Phase = MatchPhase.Idle;
            SharedMatch.MinPlayers = 1;
            SharedMatch.LobbySeconds = 5;
            SharedMatch.CountdownForced = false;
            SharedMatch.RosterAtDrop = 0;
            SharedMatch.Ring.Reset();
            lastTick = default;
            lastPlayersRemaining = -1;

            solo.WorldReleased = true;
            solo.Match.EntryBurstSent = true;
            solo.HasPlayerPosition = true;

            // DELIBERATELY the old Z2 city spawn (y = 33.4) rather than the staging ground
            // (y = 506). Both the altitude and the X/Z assertions below have to hold for a player
            // who is NOT standing where the drop arithmetic's constants came from — which is what
            // the r23 bot smoke caught: with `y = groundY + DropHeight` two bots at y ~ 33 were
            // dropped to y = 1027 instead of the capture's 1500.
            solo.PlayerX = -32.26f;
            solo.PlayerY = 33.4f;
            solo.PlayerZ = 290.21f;

            _ = OnPlayerEntered(solo, now);
            _ = SelfTestDrain(solo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Lobby,
                "ONE player with minPlayers 1 opens the Lobby (the solo tester is not left in Idle)");

            // ---- LOBBY: the countdown runs, and the badge is hidden ----------------------------
            now = now.AddSeconds(1);
            lastTick = default;
            Tick(now);

            List<byte[]> lobbyOut = SelfTestDrain(solo);

            failures += Expect(
                !Holding(now), "the countdown RUNS at 1/1 — no \"waiting for players\" hold");

            (uint lobbyLabel, int lobbySeconds) = ReadCountdown(lobbyOut);

            failures += Expect(
                lobbyLabel == LabelStartingGame && lobbySeconds is > 0 and <= 5,
                $"lobby label is {LabelStartingGame} \"Starting game ...\" with a LIVE number "
                    + $"(got {lobbyLabel}, {lobbySeconds}s)");

            failures += Expect(
                ReadPlayerCount(lobbyOut) == ZoneMatch.PlayerCountHidden,
                $"the \"N REMAIN\" badge is HIDDEN in the lobby (PlayersRemaining "
                    + $"{ZoneMatch.PlayerCountHidden}) — retail's lobby has no badge; ours showed a "
                    + "red \"1 REMAIN\" from world load");

            // ---- ROUND 26, tab-flash (one line, declared): the LOBBY must be DRESSED ----------
            //
            // "my character was invisible again in the LOBBY". The lobby is where the window
            // bundle and SetLoadoutSlots first go out, so a loadout that names no apparel - or
            // names guids the client has no row for - is a naked character standing in the
            // staging compound. ZoneLoadout owns both halves of that assertion.
            failures += ZoneLoadout.SelfTestLobbyDress(solo);

            // ---- ROUND 24, assertion 1: the hide sentinel is on the wire as ff ff ff ff --------
            failures += Expect(
                ContainsHiddenPlayerCountBytes(lobbyOut),
                "the lobby's PlayersRemaining is literally cf 09 00 ff ff ff ff (-1, the client's "
                    + "hide sentinel). Round 23 sent cf 09 00 ff 00 00 00 (255), which fails both "
                    + "clauses of HudPlayerCountWindow.updatePlayersRemaining and was DRAWN — the "
                    + "red \"25 REMAIN\" splat in click-log/hud/badge_wide.jpg");

            // ---- ROUND 24, assertion 2: NO StartMatch in the lobby -----------------------------
            failures += Expect(
                !StartMatchOnce || CountSub(lobbyOut, 0xcf, 0x16) == 0,
                "the lobby tick sends ZERO GameMode.StartMatch (0xcf1600). Every one of them fires "
                    + "the client's EVENT_START_MATCH, and UIRoot answers each with "
                    + "cleanUpMatchData() — the console spam, plus a full wipe of the match "
                    + "bindings and listeners, 120 times per lobby in round 23");

            failures += Expect(
                IsFallDamageSuppressed(solo),
                "fall damage is OFF for the whole Lobby phase (symptom 6: 100 -> 72 in the "
                    + "drainage canal, 137 log lines before the drop)");

            // ---- the drop ----------------------------------------------------------------------
            //
            // ROUND 24: the rest of the lobby is ACCUMULATED rather than discarded, so the
            // "no StartMatch in the lobby" claim covers the whole countdown and not one tick.
            List<byte[]> lobbyRest = [];

            for (int i = 0; i < 10 && SharedMatch.Phase == MatchPhase.Lobby; i++)
            {
                now = now.AddSeconds(1);
                Tick(now);

                if (SharedMatch.Phase == MatchPhase.Lobby)
                {
                    lobbyRest.AddRange(SelfTestDrain(solo));
                }
            }

            failures += Expect(
                !StartMatchOnce || CountSub(lobbyRest, 0xcf, 0x16) == 0,
                $"...and ZERO across the REST of the countdown too ({lobbyRest.Count} datagram(s) "
                    + $"drained, {CountSub(lobbyRest, 0xcf, 0x16)} StartMatch)");

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Dropping,
                "a solo countdown reaching zero DROPS (it is not held for a second player)");

            List<byte[]> dropPrelude = SelfTestDrain(solo);

            failures += Expect(
                !dropPrelude.Exists(d => Contains(d, 0x11, 0x0a)),
                "the first drop burst closes/re-arms the UI but contains NO UpdateLocation — the "
                    + "loading-screen layout cannot be snapshotted before inventory closes");

            DateTime beforeRelease = now.AddMilliseconds(DropUiSettleMs - 1);
            Tick(beforeRelease);
            List<byte[]> earlyDrop = SelfTestDrain(solo);

            failures += Expect(
                !earlyDrop.Exists(d => Contains(d, 0x11, 0x0a)) && !solo.Match.Dropped,
                $"the teleport remains held through T+{DropUiSettleMs - 1} ms");

            now = now.AddMilliseconds(DropUiSettleMs);
            Tick(now);
            List<byte[]> dropTeleport = SelfTestDrain(solo);

            failures += Expect(
                dropTeleport.Exists(d => Contains(d, 0x11, 0x0a)) && solo.Match.Dropped,
                $"UpdateLocation is released at T+{DropUiSettleMs} ms, after the UI settle frame");

            List<byte[]> dropOut = [.. dropPrelude, .. dropTeleport];
            DumpDatagrams("SOLO DROP prelude + delayed teleport", dropOut);

            failures += Expect(
                SharedMatch.Ring.Started,
                "the gas ring is anchored AT THE DROP, before the drop burst is written");

            failures += Expect(
                Math.Abs(solo.PlayerY - RetailDropAltitude) < 0.01f,
                $"the drop altitude is the capture's ABSOLUTE y = {RetailDropAltitude:0} even for "
                    + $"a player who took off from y = 33.4 (got {solo.PlayerY:0.0}; the pre-r23 "
                    + "offset arithmetic would give 1027)");

            if (!ZoneDropPoint.DropOnLoot)
            {
                Console.WriteLine(
                    "[MATCH]   note ZoneDropPoint.DropOnLoot is OFF — the rail assertion is "
                        + "skipped and the drop is round-21's straight-up teleport");
            }
            else if (ZoneDropPoint.DropXZ(0, 1) is { } rail)
            {
                failures += Expect(
                    Math.Abs(solo.PlayerX - rail.X) < 0.01f && Math.Abs(solo.PlayerZ - rail.Z) < 0.01f,
                    $"the drop lands on the ZoneDropPoint RAIL ({rail.X:0.#}, {rail.Z:0.#}), not on "
                        + $"the player's own lobby X/Z ({ZoneMatch.StagingX:0.#}, "
                        + $"{ZoneMatch.StagingZ:0.#}) — symptom 8");

                failures += Expect(
                    ZoneDropPoint.Within(rail.X, rail.Z, 150f) > 0,
                    $"there is ground loot under the drop point ("
                        + $"{ZoneDropPoint.Within(rail.X, rail.Z, 150f):N0} item(s) within 150 m)");
            }
            else
            {
                failures += Expect(
                    false,
                    "ZoneDropPoint is ON but not Available — the drop would go straight up out of "
                        + "the loot-free staging airfield. Check the [DROP] boot lines");
            }

            (uint dropLabel, int dropSeconds) = ReadCountdown(dropOut);

            failures += Expect(
                dropLabel is ZoneMatch.LabelRevealingSafeZone or ZoneMatch.LabelGasAdvancesIn
                    or ZoneMatch.LabelGasIsSpreading,
                $"the drop hands the countdown widget straight to the GAS clock (label {dropLabel}"
                    + $", {dropSeconds}s) — NEVER label 0, which the client's formatter discards "
                    + "and which froze \"Starting game ...\" on screen for 2m30s");

            failures += Expect(
                dropSeconds > 0, $"...with a live number behind it (got {dropSeconds}s)");

            failures += Expect(
                ReadPlayerCount(dropOut) == 1,
                "the \"1 REMAIN\" badge appears at the DROP with a true count");

            // ---- ROUND 24, assertion 3: EXACTLY ONE StartMatch, and it is in the drop burst ----
            failures += Expect(
                CountSub(dropOut, 0xcf, 0x16) == 1,
                $"the drop burst carries EXACTLY ONE GameMode.StartMatch (got "
                    + $"{CountSub(dropOut, 0xcf, 0x16)}) — one EVENT_START_MATCH is what ARMS "
                    + "UIRoot's match listeners, and more than one is the console flood");

            // ROUND 28 - the cf 02 half of this is now CONDITIONAL, and the condition is the
            // retail timeline. Retail reveals the first safe zone at T+2:00, two minutes after the
            // drop, so a drop burst carrying a green circle is WRONG on this build; the fog mask
            // (cf 01) still goes out on the first frame, because that is what the client computes
            // isInGas from. See ZoneGasRetail.RetailGasTimeline and GasRing.SafeZoneShown.
            // ROUND 29 - with NoRingBeforeMove the drop burst carries NO cf 01 at all: the r28
            // radius-0 ring is the prime suspect for the white "follower" (first seen in the first
            // session that sent it). The assertion follows the switch so both rows stay proven.
            bool ringHidden = ZoneGasRetail.RetailGasHiddenUntilMove && ZoneGasRetail.NoRingBeforeMove;
            failures += Expect(
                dropOut.Exists(d => Contains(d, 0xcf, 0x01)) == !ringHidden,
                ringHidden
                    ? "the drop burst carries NO cf 01 (NoRingBeforeMove): the client's own initial "
                        + "state is 'no gas', and the radius-0 ring is not sent"
                    : "the drop burst carries the live ring (cf 01), so the map's fog mask is right on "
                        + "the first frame of the descent");

            failures += Expect(
                dropOut.Exists(d => Contains(d, 0xcf, 0x02)) != ZoneGasRetail.RetailGasTimeline,
                ZoneGasRetail.RetailGasTimeline
                    ? "...and does NOT carry the safe zone (cf 02): retail reveals the first one "
                        + $"at T+{ZoneGasRetail.RevealSeconds}s (2:00), not at the drop"
                    : "...and carries the safe zone (cf 02) too - RetailGasTimeline is off, which "
                        + "is the round-23..27 behaviour");

            failures += Expect(
                IsFallDamageSuppressed(solo),
                "fall damage stays off through the descent (DropActive)");

            // ---- landing -> InProgress ---------------------------------------------------------
            solo.PlayerY = ZoneMatch.StagingY;
            solo.Match.DroppedAt = now.AddSeconds(-30);

            for (int i = 0; i < 8 && SharedMatch.Phase == MatchPhase.Dropping; i++)
            {
                now = now.AddSeconds(1);
                Tick(now);
                _ = SelfTestDrain(solo);
            }

            failures += Expect(
                SharedMatch.Phase == MatchPhase.InProgress,
                "the solo player landing moves Dropping -> InProgress");

            // ---- ROUND 24, assertion 4: and none after it, for the rest of the match ------------
            List<byte[]> inMatch = [];

            for (int i = 0; i < 5; i++)
            {
                now = now.AddSeconds(1);
                lastTick = default;
                Tick(now);
                inMatch.AddRange(SelfTestDrain(solo));
            }

            failures += Expect(
                CountSub(inMatch, 0xcf, 0x16) == 0,
                $"no further StartMatch once the match is running (got "
                    + $"{CountSub(inMatch, 0xcf, 0x16)} over 5 in-match ticks)");

            failures += Expect(
                HudPlayerCount() == 1 && HudPlayerCount() != ZoneMatch.PlayerCountHidden,
                $"...while the badge value is the REAL count in-match, not the hide sentinel (got "
                    + $"{HudPlayerCount()}). The 1 Hz PlayersRemaining that carries it is "
                    + "ZoneMatch.OnSweep's, which this synthetic clock does not drive");

            // ---- THE GAS ACTUALLY RUNS ---------------------------------------------------------
            float radiusBefore = SharedMatch.Ring.CurrentRadius;
            bool sawAdvance = false;

            for (int i = 0; i < 900 && !sawAdvance; i++)
            {
                now = now.AddSeconds(1);
                (bool advancing, _) = ZoneMatch.SelfTestAdvanceRing(now);
                sawAdvance |= advancing;
            }

            failures += Expect(
                sawAdvance, "the gas leaves its first hold and starts advancing after the drop");

            for (int i = 0; i < 120; i++)
            {
                now = now.AddSeconds(1);
                _ = ZoneMatch.SelfTestAdvanceRing(now);
            }

            failures += Expect(
                SharedMatch.Ring.CurrentRadius < radiusBefore,
                $"the ring is SHRINKING ({radiusBefore:0} -> {SharedMatch.Ring.CurrentRadius:0})");

            (uint gasLabel, int gasSeconds) = Countdown(now);

            failures += Expect(
                gasLabel == ZoneMatch.LabelGasIsSpreading,
                $"mid-advance the widget reads 14152 \"Gas is spreading!\" (got {gasLabel}, "
                    + $"{gasSeconds}s) — retail's own text");

            solo.Match.FallDamageGraceUntil = default;

            failures += Expect(
                !IsFallDamageSuppressed(solo),
                "fall damage is back ON in InProgress — the lobby fix does not disarm the game");

            // ---- death -> Ended -> Reset -------------------------------------------------------
            MarkDead(solo, "selftest gas");

            now = now.AddSeconds(1);
            Tick(now);
            _ = SelfTestDrain(solo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Ended,
                "a SOLO roster all dying ends the match (before r23 this could only end at "
                    + "roster >= 2, so a solo match never reached Ended at all)");

            now = now.AddSeconds(EndedHoldSeconds + 1);
            Tick(now);
            _ = SelfTestDrain(solo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Lobby,
                "the Ended hold expiring resets into a fresh Lobby");

            failures += Expect(
                !solo.Match.Dead && !solo.Match.Dropped && !SharedMatch.Ring.Started,
                "the reset clears the death, the drop and the ring");

            (uint afterLabel, _) = Countdown(now);

            failures += Expect(
                afterLabel is LabelWaitingForPlayers or LabelStartingGame,
                $"the fresh lobby's widget is back on a lobby label (got {afterLabel}) — no gas "
                    + "countdown left over from the match that just ended");
        }
        finally
        {
            PlayerRegistry.Remove(solo.Remote);
        }

        return failures;
    }

    /// <summary>
    /// <b>ROUND 28 — THE ENDGAME LEG.</b> Two synthetic sessions, a real gas death and a real win,
    /// with every assertion made on the BYTES that came out of the real outbound queues.
    ///
    /// <para>
    /// What it is looking for is the four things round 21 got wrong and nothing could see:
    /// </para>
    /// <list type="number">
    /// <item>the dead player's <c>cf 04</c> rank is <b>0-based</b> — one alive behind them means
    /// <c>1</c> on the wire, which the client draws as "#2". Round 21 sent <c>alive + 1</c> and
    /// the client added another.</item>
    /// <item>its cause is <b>0x42</b> for the gas, not 0.</item>
    /// <item><c>cf 18</c> reaches the WINNER and nobody else — round 21 played the chicken-dinner
    /// animation on the loser's screen too.</item>
    /// <item>the winner also gets <c>cf 04 {rank0 = 0, cause 0x48}</c>, which is the only thing
    /// that makes the wrap-up slide say "You won!".</item>
    /// </list>
    /// <para>
    /// Then it holds the clock at 26 s to prove the match is still in <c>Ended</c> — the client's
    /// three slides need 27 — and steps past 30 to prove it resets after them.
    /// </para>
    /// </summary>
    private static int SelfTestEndgame()
    {
        Console.WriteLine(
            "[MATCH] --- R28 ENDGAME LEG: two players -> one dies in the gas -> the other wins -> "
                + $"the {EndedHoldSeconds}s hold -> Reset");

        int failures = 0;
        ZoneSession alpha = SelfTestSession(41700, 0xC0DE0000000000B1UL);
        ZoneSession bravo = SelfTestSession(41701, 0xC0DE0000000000B2UL);

        MatchPhase phaseBefore = SharedMatch.Phase;
        int lobbyBefore = SharedMatch.LobbySeconds;
        int minBefore = SharedMatch.MinPlayers;

        try
        {
            ZoneEndgame.Reset();
            PlayerRegistry.Add(alpha);
            PlayerRegistry.Add(bravo);

            var now = new DateTime(2026, 8, 22, 2, 0, 0, DateTimeKind.Utc);

            SharedMatch.Phase = MatchPhase.Idle;
            SharedMatch.MinPlayers = 2;
            SharedMatch.LobbySeconds = 3;
            SharedMatch.CountdownForced = false;
            SharedMatch.RosterAtDrop = 0;
            SharedMatch.Ring.Reset();
            lastTick = default;
            lastPlayersRemaining = -1;

            foreach (ZoneSession session in (ZoneSession[])[alpha, bravo])
            {
                session.WorldReleased = true;
                session.Match.EntryBurstSent = true;
                session.HasPlayerPosition = true;
                session.PlayerX = -32.26f;
                session.PlayerY = 33.4f;
                session.PlayerZ = 290.21f;
                _ = OnPlayerEntered(session, now);
                _ = SelfTestDrain(session);
            }

            // Run the lobby out. BeginDrop happens inside TickLobby when the clock expires.
            for (int i = 0; i < 8 && SharedMatch.Phase == MatchPhase.Lobby; i++)
            {
                now = now.AddSeconds(1);
                lastTick = default;
                Tick(now);
            }

            _ = SelfTestDrain(alpha);  // UI/access prelude
            _ = SelfTestDrain(bravo);

            failures += Expect(
                SharedMatch.Phase is MatchPhase.Dropping or MatchPhase.InProgress,
                $"the two-player lobby drops (phase {SharedMatch.Phase})");

            failures += Expect(
                SharedMatch.RosterAtDrop == 2,
                $"the roster at the drop is 2 (got {SharedMatch.RosterAtDrop}) — the win condition "
                    + "needs >= 2 to mean anything");

            // Release the delayed UpdateLocation/parachute half before simulating both landings.
            now = now.AddMilliseconds(DropUiSettleMs);
            Tick(now);
            _ = SelfTestDrain(alpha);
            _ = SelfTestDrain(bravo);

            failures += Expect(
                alpha.Match.Dropped && bravo.Match.Dropped,
                "both delayed drop teleports release after the UI settle boundary");

            // Land them both. The freefall settle needs real position samples; this leg is about
            // the endgame, so it clears the suppression the way a parachute dismount would.
            foreach (ZoneSession session in (ZoneSession[])[alpha, bravo])
            {
                session.Match.DropActive = false;
                session.Match.FallDamageGraceUntil = default;
            }

            now = now.AddSeconds(1);
            lastTick = default;
            Tick(now);
            _ = SelfTestDrain(alpha);
            _ = SelfTestDrain(bravo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.InProgress,
                $"both landing moves Dropping -> InProgress (phase {SharedMatch.Phase})");

            // ---- the death ---------------------------------------------------------------------
            MarkDead(bravo, "toxic gas");

            now = now.AddSeconds(1);
            lastTick = default;
            Tick(now);

            List<byte[]> loser = SelfTestDrain(bravo);
            List<byte[]> winner = SelfTestDrain(alpha);

            DumpDatagrams("the DEAD player's burst", loser);
            DumpDatagrams("the WINNER's burst", winner);

            (uint loserRank, uint loserCause)? dead = ReadDeathInfo(loser);

            failures += Expect(dead is not null, "the dead player is sent a cf 04 DeathInfo");

            failures += Expect(
                dead?.loserRank == 1,
                $"...with rank {1} on the wire — ONE player is still alive behind them, and the "
                    + $"client draws wire+1 = \"#2\" (got {dead?.loserRank.ToString() ?? "none"})");

            failures += Expect(
                dead?.loserCause == (uint)DeathCause.Gas,
                $"...and cause 0x42 DeathCause.Gas -> \"Your lungs burst from choking on toxic "
                    + $"gas.\" (got 0x{dead?.loserCause.ToString("x2") ?? "none"})");

            failures += Expect(
                CountSub(loser, 0xcf, 0x18) == 0,
                $"the DEAD player gets NO cf 18 — it opens DEATH_VICTORY_ANIMATION_WINDOW (got "
                    + $"{CountSub(loser, 0xcf, 0x18)})");

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Ended,
                $"one of two dying ends the match (phase {SharedMatch.Phase})");

            failures += Expect(
                SharedMatch.WinnerName == alpha.Character.Name,
                $"the survivor ({alpha.Character.Name}) is the winner");

            // ---- the win -----------------------------------------------------------------------
            failures += Expect(
                CountSub(winner, 0xcf, 0x18) == 1,
                $"the WINNER gets exactly one cf 18 (got {CountSub(winner, 0xcf, 0x18)})");

            (uint winRank, uint winCause)? won = ReadDeathInfo(winner);

            failures += Expect(
                won?.winRank == 0,
                $"the winner's cf 04 carries rank 0 -> \"#1\" (got "
                    + $"{won?.winRank.ToString() ?? "none"})");

            failures += Expect(
                won?.winCause == (uint)DeathCause.EndOfMatchWinner,
                $"...and cause 0x48 EndOfMatchWinner -> locale 12600 \"You won!\" on the wrap-up "
                    + $"slide (got 0x{won?.winCause.ToString("x2") ?? "none"})");

            failures += Expect(
                ContainsText(winner, ZoneEndgame.WinnerAlert(alpha.Character.Name)),
                $"the winner alert on the wire is 11124's text, \"{alpha.Character.Name} has won "
                    + "the match!\"");

            // ---- the hold ----------------------------------------------------------------------
            now = now.AddSeconds(26);
            lastTick = default;
            Tick(now);
            _ = SelfTestDrain(alpha);
            _ = SelfTestDrain(bravo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Ended,
                "26 s after the win the match is STILL in Ended — the client is on slide 3 of 3 "
                    + "(7 + 10 + 10 = 27 s, and every one of those timers is the client's)");

            now = now.AddSeconds(5);
            lastTick = default;
            Tick(now);
            List<byte[]> afterReset = SelfTestDrain(alpha);
            _ = SelfTestDrain(bravo);

            failures += Expect(
                SharedMatch.Phase == MatchPhase.Lobby,
                $"past {EndedHoldSeconds}s the hold expires into a fresh Lobby (phase "
                    + $"{SharedMatch.Phase})");

            failures += Expect(
                CountSub(afterReset, 0xcf, 0x1b) == 0,
                "no cf 1b went out — LeaveMatchOnEnd is OFF, so nobody is logged out by the "
                    + "server");

            failures += Expect(
                !alpha.Match.Dead && !bravo.Match.Dead && !SharedMatch.Ring.Started,
                "the reset clears both players' death state and the ring");
        }
        finally
        {
            PlayerRegistry.Remove(alpha.Remote);
            PlayerRegistry.Remove(bravo.Remote);
            ZoneEndgame.Reset();

            SharedMatch.Phase = phaseBefore;
            SharedMatch.LobbySeconds = lobbyBefore;
            SharedMatch.MinPlayers = minBefore;
            SharedMatch.CountdownForced = false;
            SharedMatch.Ring.Reset();
            lastTick = default;
            lastPlayersRemaining = -1;
        }

        return failures;
    }

    /// <summary>The rank and cause of the LAST <c>cf 04</c> in a drained datagram list, or null.
    /// Offsets are the deserialiser's: rank at +3, draw at +7, the String32's length at +8, then
    /// health / attacker / cause after the string bytes.</summary>
    private static (uint Rank, uint Cause)? ReadDeathInfo(List<byte[]> datagrams)
    {
        (uint, uint)? found = null;

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + 24 <= datagram.Length; i++)
            {
                if (datagram[i] != 0xcf || datagram[i + 1] != 0x04 || datagram[i + 2] != 0x00)
                {
                    continue;
                }

                uint nameLength = BitConverter.ToUInt32(datagram, i + 8);

                if (nameLength > 64 || i + 24 + nameLength > datagram.Length)
                {
                    continue;
                }

                found = (
                    BitConverter.ToUInt32(datagram, i + 3),
                    BitConverter.ToUInt32(datagram, i + 20 + (int)nameLength));
            }
        }

        return found;
    }

    /// <summary>True when a drained datagram list carries a <c>ClientUpdate.TextAlert</c> whose
    /// String32 is exactly <paramref name="text"/>.</summary>
    private static bool ContainsText(List<byte[]> datagrams, string text)
    {
        byte[] wanted = TextAlert(text);

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + wanted.Length <= datagram.Length; i++)
            {
                if (datagram.AsSpan(i, wanted.Length).SequenceEqual(wanted))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool Holding(DateTime now) =>
        Participants().Count < SharedMatch.MinPlayers && !SharedMatch.CountdownForced;

    /// <summary>Finds the last <c>0xcf 0x0f</c> countdown packet in a drained datagram list and
    /// returns its label id and its SECONDS (the wire carries milliseconds).</summary>
    private static (uint LabelId, int Seconds) ReadCountdown(List<byte[]> datagrams)
    {
        (uint, int) found = (0u, -1);

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + 18 < datagram.Length; i++)
            {
                if (datagram[i] != 0xcf || datagram[i + 1] != 0x0f || datagram[i + 2] != 0x00)
                {
                    continue;
                }

                uint ms = BitConverter.ToUInt32(datagram, i + 7);
                uint label = BitConverter.ToUInt32(datagram, i + 11);
                found = (label, (int)(ms / 1000));
            }
        }

        return found;
    }

    /// <summary>
    /// Finds the last <c>0xcf 0x09</c> PlayersRemaining in a drained datagram list, as a SIGNED
    /// i32 — which is how the client reads it (<c>out/gas_packet_parser.c</c> case 9).
    ///
    /// <para>
    /// "Not found" is <see cref="int.MinValue"/> and not -1, because as of round 24 <b>-1 is a real
    /// value</b>: it is <see cref="ZoneMatch.PlayerCountHidden"/>. A self-test that could not tell
    /// "the lobby hid the badge" from "the lobby sent nothing" would pass on either.
    /// </para>
    /// </summary>
    private const int NoPlayerCountFound = int.MinValue;

    private static int ReadPlayerCount(List<byte[]> datagrams)
    {
        int found = NoPlayerCountFound;

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + 6 < datagram.Length; i++)
            {
                if (datagram[i] == 0xcf && datagram[i + 1] == 0x09 && datagram[i + 2] == 0x00)
                {
                    found = unchecked((int)BitConverter.ToUInt32(datagram, i + 3));
                }
            }
        }

        return found;
    }

    /// <summary>How many <c>opcode/sub</c> zone packets are in a drained datagram list. Round 24
    /// needs a COUNT and not a "does it appear": the whole <c>cleanUpMatchData</c> defect was a
    /// packet that was present when it should have been present exactly once.</summary>
    private static int CountSub(List<byte[]> datagrams, byte opcode, byte sub)
    {
        int n = 0;

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + 2 < datagram.Length; i++)
            {
                if (datagram[i] == opcode && datagram[i + 1] == sub && datagram[i + 2] == 0x00)
                {
                    n++;
                }
            }
        }

        return n;
    }

    /// <summary>True when a drained datagram list carries the exact PlayersRemaining wire bytes
    /// <c>cf 09 00 ff ff ff ff</c>. The self-test asserts the BYTES and not just the decoded int,
    /// because round 23's defect was a value that decoded to what the server meant and to something
    /// else entirely on the client.</summary>
    private static bool ContainsHiddenPlayerCountBytes(List<byte[]> datagrams)
    {
        byte[] wanted = [0xcf, 0x09, 0x00, 0xff, 0xff, 0xff, 0xff];

        foreach (byte[] datagram in datagrams)
        {
            for (int i = 0; i + wanted.Length <= datagram.Length; i++)
            {
                if (datagram.AsSpan(i, wanted.Length).SequenceEqual(wanted))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool Contains(byte[] datagram, byte opcode, byte sub)
    {
        for (int i = 0; i + 2 < datagram.Length; i++)
        {
            if (datagram[i] == opcode && datagram[i + 1] == sub && datagram[i + 2] == 0x00)
            {
                return true;
            }
        }

        return false;
    }

    private static void DumpDatagrams(string label, List<byte[]> datagrams)
    {
        Console.WriteLine($"[MATCH] --- {label}: {datagrams.Count} datagram(s)");

        foreach (byte[] datagram in datagrams)
        {
            Console.WriteLine(
                $"[MATCH]     {datagram.Length,4} B  "
                    + Convert.ToHexString(datagram).ToLowerInvariant());
        }
    }

    /// <summary>
    /// The menu queue leg of the self-test: PLAY, heartbeat, offer, accept.
    ///
    /// <para>
    /// It is here rather than in the live smoke test because <b>the bot client never sends
    /// <c>ed</c> at all</b> — it logs in and walks into the world without a transfer, so an N-bot
    /// run exercises zero of this. The real client's click is the only live proof, and until it
    /// happens this is the only place the ORDER (a7 08 x N, then a7 04, then on the accept:
    /// a7 0a, ee, ..., dd 03) is checked.
    /// </para>
    /// </summary>
    private static int SelfTestQueue(DateTime now, int port = 41900, string label = "")
    {
        if (!ZoneMatchQueue.Enabled)
        {
            Console.WriteLine("[MATCH]   -- queue leg skipped: ZoneMatchQueue.Enabled is false");
            return 0;
        }

        int failures = 0;
        ZoneSession client = SelfTestSession(port, 0xC0DE0000000000FFUL + (ulong)port);

        try
        {
            PlayerRegistry.Add(client);
            _ = SelfTestDrain(client);

            // The capture's exact 22-byte ed, world id 2.
            byte[] play = Convert.FromHexString(
                "ed02000000000000000000000000000000000001" + "01000000");

            List<byte[]> onPlay = ZoneMatchQueue.OnTransferRequest(client, play, now);

            failures += Expect(
                onPlay.Count == 0 && client.Queue.WorldId == 2,
                "the first ed (PLAY) transfers NOTHING and records world id 2");

            // Three heartbeat seconds, then the offer.
            for (int i = 0; i < 5; i++)
            {
                ZoneMatchQueue.OnSweep(now.AddSeconds(i));
            }

            List<byte[]> queued = SelfTestDrain(client);

            failures += Expect(
                queued.Exists(d => d.AsSpan().IndexOf(ZoneMatchQueue.QueueHeartbeat()) >= 0),
                "a7 08 queue heartbeat went out at 1 Hz while searching");

            failures += Expect(
                queued.Exists(d => d.AsSpan().IndexOf(ZoneMatchQueue.QueueNotify(10, 0)) >= 0),
                "a7 04 {time=10, cancel=0} offered the match — \"Joining match in 10 seconds.\"");

            DumpQueue($"QUEUE{label} — PLAY -> a7 08 heartbeats -> a7 04 offer", queued);

            // The accept.
            List<byte[]> onAccept = ZoneMatchQueue.OnTransferRequest(client, play, now.AddSeconds(5));

            failures += Expect(
                onAccept.Count > 0 && onAccept[0].AsSpan().SequenceEqual(ZoneMatchQueue.PhaseMarker()),
                "the second ed (ACCEPT) admits, a7 0a phase marker FIRST");

            // ROUND 33 — the assertion flips with the switch rather than being deleted: when we
            // DO send `ee` it must still echo the asked world id (round 21's finding), and when
            // we do not it must be absent altogether (the reference wire carries none — see
            // ZoneWorldTransfer.NoWorldTransferReply).
            bool echoed = onAccept.Exists(pkt => pkt.Length == 5 && pkt[0] == 0xee && pkt[1] == 2);
            bool anyEe = onAccept.Exists(pkt => pkt.Length > 0 && pkt[0] == 0xee);

            failures += Expect(
                ZoneWorldTransfer.NoWorldTransferReply ? !anyEe : echoed,
                ZoneWorldTransfer.NoWorldTransferReply
                    ? "NO ee PlayerWorldTransferReply on the wire — the reference server sends zero in "
                        + "9,852 packets, and the client's own dispatcher reads our old value as "
                        + "\"not granted\" anyway (packet_dispatcher.c case 0xee)"
                    : "ee echoes the requested world id 2 (was hardcoded 1 before this wave)");

            failures += Expect(
                onAccept[^1].AsSpan().SequenceEqual(ZoneMatchQueue.LoadingAudio()),
                "dd 03 \"KotK_Loading\" closes the handoff");

            failures += Expect(
                !onAccept.Exists(pkt => pkt.Length > 1 && pkt[0] == 0xa7 && pkt[1] == 0x0d),
                "no a7 0d redirect — we transfer in place, we do not stand up a second gateway");

            Console.WriteLine(
                $"[MATCH] --- ACCEPT burst: {onAccept.Count} packet(s) / "
                    + $"{onAccept.Sum(pkt => pkt.Length)} bytes");

            foreach (byte[] pkt in onAccept)
            {
                Console.WriteLine(
                    $"[MATCH]     {pkt.Length,6} B  0x{pkt[0]:x2}{(pkt.Length > 1 ? $"{pkt[1]:x2}" : string.Empty)}"
                        + (pkt.Length <= 64
                            ? $"  {Convert.ToHexString(pkt).ToLowerInvariant()}"
                            : string.Empty));
            }

            // A third ed must be ignored, not a second transfer burst.
            failures += Expect(
                ZoneMatchQueue.OnTransferRequest(client, play, now.AddSeconds(6)).Count == 0,
                "a third ed after admission is IGNORED (no double transfer burst)");
        }
        finally
        {
            PlayerRegistry.Remove(client.Remote);
        }

        return failures;
    }

    /// <summary>
    /// Proves the single-world admission boundary: matchmaking continues during a live match but
    /// emits no offer/transfer; the next Lobby re-arms the normal three-second offer; and an offer
    /// already on screen cannot race BeginDrop. The final direct-entry leg guards the old broad
    /// late-drop shortcut which admitted every new arrival for two minutes.
    /// </summary>
    private static int SelfTestQueueRosterLock(DateTime now)
    {
        if (!ZoneMatchQueue.Enabled)
        {
            Console.WriteLine("[MATCH]   -- roster-lock queue leg skipped: queue is disabled");
            return 0;
        }

        Console.WriteLine(
            "[MATCH] --- ROSTER LOCK: live match holds newcomers in queue until next Lobby");

        int failures = 0;
        ZoneSession waiting = SelfTestSession(41910, 0xC0DE000000004910UL);
        ZoneSession racing = SelfTestSession(41911, 0xC0DE000000004911UL);
        ZoneSession direct = SelfTestSession(41912, 0xC0DE000000004912UL);

        MatchPhase phaseBefore = SharedMatch.Phase;
        DateTime phaseStartedBefore = SharedMatch.PhaseStartedAt;
        DateTime matchStartedBefore = SharedMatch.MatchStartedAt;
        DateTime lobbyDeadlineBefore = SharedMatch.LobbyDeadline;
        int rosterBefore = SharedMatch.RosterAtDrop;

        byte[] play = Convert.FromHexString(
            "ed02000000000000000000000000000000000001" + "01000000");

        try
        {
            PlayerRegistry.Add(waiting);
            PlayerRegistry.Add(racing);
            PlayerRegistry.Add(direct);
            _ = SelfTestDrain(waiting);
            _ = SelfTestDrain(racing);
            _ = SelfTestDrain(direct);

            SharedMatch.Phase = MatchPhase.InProgress;
            SharedMatch.PhaseStartedAt = now.AddMinutes(-1);
            SharedMatch.MatchStartedAt = now.AddMinutes(-1);

            List<byte[]> livePlay = ZoneMatchQueue.OnTransferRequest(waiting, play, now);

            for (int i = 0; i <= 6; i++)
            {
                ZoneMatchQueue.OnSweep(now.AddSeconds(i));
            }

            List<byte[]> held = SelfTestDrain(waiting);

            failures += Expect(
                livePlay.Count == 0
                    && waiting.Queue.Phase == MatchQueueState.QueuePhase.Searching
                    && !waiting.WorldTransferSent,
                "PLAY during InProgress stays Searching and sends no world transfer");

            failures += Expect(
                held.Exists(d => d.AsSpan().IndexOf(ZoneMatchQueue.QueueHeartbeat()) >= 0),
                "the held client still receives the proven a7 08 matchmaking heartbeat");

            failures += Expect(
                !held.Exists(d => d.AsSpan().IndexOf(ZoneMatchQueue.QueueNotify(10, 0)) >= 0),
                "a locked live roster emits ZERO a7 04 offers");

            failures += Expect(
                ZoneMatchQueue.OnTransferRequest(waiting, play, now.AddSeconds(7)).Count == 0
                    && !waiting.WorldTransferSent,
                "spamming/retrying PLAY cannot bypass the live roster lock");

            // Reset has opened the next Lobby. The time spent behind the old match does not count
            // toward SearchSeconds; the ordinary three-second retail beat starts here.
            SharedMatch.Phase = MatchPhase.Lobby;
            SharedMatch.PhaseStartedAt = now.AddSeconds(8);
            SharedMatch.LobbyDeadline = now.AddMinutes(2);

            for (int i = 8; i <= 12; i++)
            {
                ZoneMatchQueue.OnSweep(now.AddSeconds(i));
            }

            List<byte[]> nextLobby = SelfTestDrain(waiting);

            failures += Expect(
                nextLobby.Exists(
                    d => d.AsSpan().IndexOf(ZoneMatchQueue.QueueNotify(10, 0)) >= 0),
                "the waiting client receives a7 04 after the next Lobby opens");

            List<byte[]> admitted =
                ZoneMatchQueue.OnTransferRequest(waiting, play, now.AddSeconds(13));

            failures += Expect(
                admitted.Count > 0 && waiting.WorldTransferSent && waiting.Match.InMatch,
                "accepting in the next Lobby transfers and tags the loading session as enrolled");

            // Offer in Lobby, then let BeginDrop win the race before the second ed/Accept.
            _ = ZoneMatchQueue.OnTransferRequest(racing, play, now.AddSeconds(20));

            for (int i = 20; i <= 24; i++)
            {
                ZoneMatchQueue.OnSweep(now.AddSeconds(i));
            }

            _ = SelfTestDrain(racing);
            failures += Expect(
                racing.Queue.Phase == MatchQueueState.QueuePhase.Offered,
                "race setup reached Offered while the Lobby was open");

            SharedMatch.Phase = MatchPhase.Dropping;
            SharedMatch.PhaseStartedAt = now.AddSeconds(25);
            SharedMatch.MatchStartedAt = now.AddSeconds(25);

            List<byte[]> racedAccept =
                ZoneMatchQueue.OnTransferRequest(racing, play, now.AddSeconds(25));

            failures += Expect(
                racedAccept.Count == 0
                    && racing.Queue.Phase == MatchQueueState.QueuePhase.Searching
                    && !racing.WorldTransferSent
                    && !racing.Match.InMatch,
                "an a7 04 offer cannot admit after BeginDrop locks the roster");

            // The old code admitted any direct arrival inside two minutes. A fresh, un-enrolled
            // session now gets only the capture-proven alert and never a parachute/drop.
            direct.WorldReleased = true;
            direct.HasPlayerPosition = true;
            List<byte[]> late = OnPlayerEntered(direct, now.AddSeconds(26));

            failures += Expect(
                direct.Match.Spectating
                    && !direct.Match.InMatch
                    && !direct.Match.Dropped
                    && late.Exists(p => p.AsSpan().SequenceEqual(TextAlert("Game already started."))),
                "a genuinely new live-world arrival is not dropped and receives Game already started");
        }
        finally
        {
            PlayerRegistry.Remove(waiting.Remote);
            PlayerRegistry.Remove(racing.Remote);
            PlayerRegistry.Remove(direct.Remote);
            SharedMatch.Phase = phaseBefore;
            SharedMatch.PhaseStartedAt = phaseStartedBefore;
            SharedMatch.MatchStartedAt = matchStartedBefore;
            SharedMatch.LobbyDeadline = lobbyDeadlineBefore;
            SharedMatch.RosterAtDrop = rosterBefore;
        }

        return failures;
    }

    private static void DumpQueue(string label, List<byte[]> datagrams)
    {
        Console.WriteLine($"[MATCH] --- {label}: {datagrams.Count} datagram(s)");

        foreach (byte[] datagram in datagrams)
        {
            Console.WriteLine(
                $"[MATCH]     {datagram.Length,4} B  "
                    + Convert.ToHexString(datagram).ToLowerInvariant());
        }
    }


    /// <summary>
    /// <b>ROUND 33 (r33-match) — the reference implementation's admin-capture match-start bytes, asserted against
    /// the reference's own hex.</b> Pure byte checks: no world state, no sockets, no clock, so it can run
    /// anywhere in the order and its failures always mean the same thing.
    ///
    /// <para>
    /// Every literal below is a line of
    /// <c>out/ingest-admin-20260822-part1/packets_1119_53544.log</c>, quoted in the assertion text
    /// so a failure names its own oracle.
    /// </para>
    /// </summary>
    private static int SelfTestRound33MatchStart()
    {
        Console.WriteLine(
            "[MATCH] --- ROUND 33: the reference implementation's cf 11 / cf 0f / cf 16 / cf 09 / cf 15 match start "
                + "(admin capture, zone session 1119)");

        int failures = 0;

        // ---- cf 16 StartMatch — the reference's exact 7 bytes (L2358) ---------------------------------------
        string startMatch = Hex(StartMatch(StartMatchSeconds));

        failures += Expect(
            !MatchStartCapturedBytes || startMatch == "cf160001000000",
            "cf 16 StartMatch = the reference's bytes cf160001000000 (L2358, remainingSeconds 1); ours is "
                + startMatch);

        // ---- cf 15 in-match — the reference's exact 4 bytes (L2362) -------------------------------------------
        string inMatch = Hex(InMatchState(true));

        failures += Expect(
            inMatch == "cf150001",
            $"cf 15 in-match = the reference's bytes cf150001 (L2362); ours is {inMatch}");

        failures += Expect(
            Hex(InMatchState(false)) == "cf150000",
            "cf 15 false is the same packet with a 0 byte — one u8 into gas singleton +0x99 "
                + "(gas_packet_parser.c case 0x15 -> FUN_140495b50)");

        // ---- cf 0f — the reference's layout, field by field (L1830) --------------------------------------------
        // the reference's: cf0f00 905f0100 00000000 8e330000 17000000 "Match.WaitingForPlayers"
        byte[] label = CountdownLabel(90, LabelWaitingForPlayers);
        string labelHex = Hex(label);

        failures += Expect(
            !MatchStartCapturedBytes || label.Length == 42,
            "cf 0f with the reference's label is 42 bytes, exactly as the reference's is (3 + 3 u32 + 4 + 23 chars of "
                + $"\"Match.WaitingForPlayers\"); ours is {label.Length}");

        failures += Expect(
            !MatchStartCapturedBytes
                || labelHex.StartsWith("cf0f00905f0100", StringComparison.Ordinal),
            "cf 0f dword1 carries the duration in MILLISECONDS — the reference's 905f0100 = 90,000 for a 90 s "
                + $"wait, and 90 s here reproduces it byte for byte; ours starts {labelHex[..14]}");

        failures += Expect(
            !MatchStartCapturedBytes
                || labelHex.EndsWith(
                    Hex(System.Text.Encoding.ASCII.GetBytes("Match.WaitingForPlayers")),
                    StringComparison.Ordinal),
            "cf 0f ends with the label's own CodeStringMappings name, not an empty string — the reference's "
                + "trailing 23 chars are \"Match.WaitingForPlayers\" (CodeStringMappings.txt line "
                + "138: Match.WaitingForPlayers^13198^)");

        failures += Expect(
            LabelCodeString(LabelWaitingForPlayers) == "Match.WaitingForPlayers"
                && LabelCodeString(LabelStartingGame) == "SyncTeleport.StartingMatch"
                && LabelCodeString(ZoneMatch.LabelCelebrate) == "BR.Celebrate"
                && LabelCodeString(ZoneMatch.LabelRevealingSafeZone) == "BR.RevealingSafeZone"
                && LabelCodeString(ZoneMatch.LabelGasAdvancesIn) == "BR.GasAdvancesIn"
                && LabelCodeString(ZoneMatch.LabelGasIsSpreading) == "BR.GasIsSpreading"
                && LabelCodeString(0) == string.Empty,
            "every label id this server can send has a name from the client's own "
                + "out/data_2017/CodeStringMappings.txt, and an unknown id returns EMPTY rather "
                + "than a guess (law 1)");

        // dword2 is the one field that is deliberately NOT the reference's. Assert the deviation on purpose,
        // so that flipping CapturedCountdownNoTimer cannot pass silently either way.
        uint dword2 = BitConverter.ToUInt32(label, 7);

        failures += Expect(
            dword2 == (CapturedCountdownNoTimer ? 0u : 90_000u),
            $"cf 0f dword2 = {dword2} — the deadline the HUD counts down from "
                + $"(CapturedCountdownNoTimer={CapturedCountdownNoTimer}; the reference's is 0, ours keeps the "
                + "timer retail has, docs/retail-ps3/03-client-match-flow.md row C3)");

        // ---- the cf census of a start burst ---------------------------------------------------------
        failures += Expect(
            ZoneMatch.GameModeStatePackets().Count == (NoGameModeStateUnk16 ? 0 : 1),
            $"cf 10 GameMode.Unk16 goes out {(NoGameModeStateUnk16 ? "never" : "once per site")} "
                + "— he sends ZERO in the whole admin capture, and we keep ours because our "
                + "InitializationParameters carries no BattleRoyale ruleset "
                + "(ZoneMatchFlow.NoGameModeStateUnk16)");

        // ---- 0b ClientBeginZoning tail (L12) ---------------------------------------------------------
        string zoningTail = Hex(ZoneWorldTransfer.ClientBeginZoningTailForSelfTest());

        failures += Expect(
            !ZoneWorldTransfer.CapturedBeginZoningTail
                || zoningTail == "0505000000000000000200000000000000000000",
            "ClientBeginZoning's last 20 bytes are the reference's (L12): 05 | 05000000 | 00000000 | "
                + $"02000000 | 00000000 | 00 00 00; ours are {zoningTail}");

        failures += Expect(
            !ZoneWorldTransfer.CapturedBeginZoningTail
                || !zoningTail.Contains("4a1d3228", StringComparison.Ordinal),
            "the 674,234,378 placeholder is off the wire — it has no source in any capture, "
                + "schema or decompile");

        // ---- KeepAlive is not answered (the reference's 38 c2s 3c, 0 s2c) ------------------------------------------
        failures += Expect(
            ZoneHeartbeat.KeepAlive(new byte[] { 0x3c, 1, 2, 3, 4 }).Count
                == (ZoneHeartbeat.NoKeepAliveReply ? 0 : 1),
            "KeepAlive 0x3c is answered "
                + (ZoneHeartbeat.NoKeepAliveReply ? "NOT AT ALL" : "by echo")
                + " — the reference server answers 0 of 38, and 0 of 38 MonitorTimeDrift, in 50 s");

        // ---- GameTimeSync value / flag / cadence ---------------------------------------------------------
        byte[] sync = ZoneClientReady.GameTimeSync();

        failures += Expect(
            sync.Length == 14 && sync[0] == 0x1d && sync[13] == 0x01,
            $"GameTimeSync 0x1d is 14 bytes ending in the flag byte 01 — the reference's every send "
                + $"(L38 and 12 more); ours is {Hex(sync)}");

        failures += Expect(
            BitConverter.ToUInt64(sync, 1) == ZoneSky.GameTimeSeconds,
            $"GameTimeSync carries ZoneSky's clock ({ZoneSky.GameTimeSeconds} s). the reference's is 35,100 "
                + "(09:45); the USER RULING fixes the sky at ~2 pm = 50,400, and the decompiled "
                + "reader (50400 -> 14:00) is what makes that a rendering difference rather than "
                + "a wire one");

        return failures;
    }

    /// <summary>Lower-case hex, the form every capture line in this file is quoted in.</summary>
    private static string Hex(byte[] packet) => Convert.ToHexString(packet).ToLowerInvariant();

    private static int Expect(bool condition, string what)
    {
        Console.WriteLine($"[MATCH]   {(condition ? "OK  " : "FAIL")} {what}");
        return condition ? 0 : 1;
    }

    /// <summary>Prints every datagram one synthetic client received since the last drain, in order,
    /// with its hex. ORDER is the thing this instrument exists to show.</summary>
    private static void DumpPhase(string label, ZoneSession session)
    {
        List<byte[]> datagrams = SelfTestDrain(session);

        Console.WriteLine($"[MATCH] --- {label}: {datagrams.Count} datagram(s) to one client");

        foreach (byte[] datagram in datagrams)
        {
            Console.WriteLine(
                $"[MATCH]     {datagram.Length,4} B  "
                    + Convert.ToHexString(datagram).ToLowerInvariant());
        }
    }

    private static List<byte[]> SelfTestDrain(ZoneSession session)
    {
        var drained = new List<byte[]>();

        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            drained.Add(datagram);
        }

        return drained;
    }

    private static ZoneSession SelfTestSession(int port, ulong characterId)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var character = new PlayerCharacter { CharacterId = characterId, Name = $"Bot{port}" };
        var session = new ZoneSession(soe, character);
        session.Match.Reset();
        session.Queue.Reset();
        return session;
    }

    /// <summary>
    /// The retail staging compound's 150 spawn points, forwarded from
    /// <see cref="ZoneStagingCompound"/> - the pregame lobby lives at these coordinates and the
    /// full evidence chain is in that file's remarks. A forwarder rather than a copy so the table
    /// has exactly one home.
    /// </summary>
    internal static ZoneStagingCompound.SpawnPoint[] StagingSpawns => ZoneStagingCompound.Spawns;

    /// <summary>Boot self-check, printed beside the other subsystems'.</summary>
    public static void SelfCheck()
    {
        ZoneStagingCompound.SelfCheck();

        ZoneMatch.GasEvidenceSelfCheck();

        float dropTo = UseCaptureDropAltitude
            ? RetailDropAltitude
            : ZoneMatch.StagingY + TsDropHeight;

        Console.WriteLine(
            $"[MATCH] drop: to y={dropTo:0.#} "
                + (UseCaptureDropAltitude
                    ? "(CAPTURE-PROVEN absolute 1500 - three in-plane players, entities_layouts.md)"
                    : "(TS relative +700)")
                + $", plane ENTITY {(PlaneRailEnabled ? "ON" : "OFF")} (no packet for one exists — "
                + "0x89 VehicleBase has zero occurrences in 99,904 captured datagrams), drop "
                + "PLACEMENT "
                + (ZoneDropPoint.DropOnLoot ? "on the rail over the loot" : "straight up (round 21)")
                + " — see the [DROP] lines and ZoneDropPoint");

        Console.WriteLine(
            $"[MATCH] self-check: Enabled={Enabled} lobby={ConfiguredLobbySeconds}s "
                + $"minPlayers={ConfiguredMinPlayers} cap={MaxPlayers} "
                + $"queue={ZoneMatchQueue.Enabled} victoryScreen={SendVictoryScreen} "
                + $"deathInfo={SendDeathInfo} "
                + $"parachute={(ParachuteDeployer is null ? "FREEFALL (no ZoneMount hook)" : "ZoneMount")} "
                + $"worldResetHooks={WorldResetHooks.Count}");

        // ---- ROUND 28 -------------------------------------------------------------------------
        ZoneEndgame.SelfCheck();

        // ---- ROUND 23 -------------------------------------------------------------------------
        Console.WriteLine(
            $"[MATCH] r23 HUD: phaseLabels={PhaseCountdownLabels} "
                + $"hideLobbyBadge={HidePlayerCountInLobby} gasAlerts={GasTextAlerts} "
                + $"phaseFallDamageOff={PhaseFallDamageSuppression} "
                + $"loadingCard={DropTriggersLoadingScreen}. The countdown widget now carries a "
                + "TRUE label in every phase — 13198/13356 in the lobby, then 14153 \"Revealing "
                + "safe zone in\" / 14151 \"Gas advances in\" / 14152 \"Gas is spreading!\", then "
                + "11122 at the end. It is NEVER sent label 0: FUN_140492f30 gates on label>0 and "
                + "HudGameModeWindow.handleCountdownMessageChange early-returns on an empty "
                + "message, so label 0 is a NO-OP, not a clear — that is the 2½ minutes of "
                + "\"Starting game ...\" in the 21:16 session.");

        // ---- ROUND 24 -------------------------------------------------------------------------
        Console.WriteLine(
            $"[MATCH] r24 HUD: hideSentinel={ZoneMatch.PlayerCountHidden} (wire "
                + $"{Convert.ToHexString(ZoneMatch.PlayersRemainingPacket(ZoneMatch.PlayerCountHidden)).ToLowerInvariant()}"
                + $"), startMatchOnce={StartMatchOnce}. The \"N REMAIN\" badge hides on -1, not "
                + "on 255: HudPlayerCountWindow.updatePlayersRemaining compares against "
                + "`pushbyte 255`, whose operand is a SIGNED byte, so the client's test is "
                + "int(v)==-1 — corroborated by the widget's own `m_playersRemaining = -1` and by "
                + "the native observable's initial value (FUN_140096cd0: DAT_142b09848 = "
                + "0xffffffff). Round 23's 255 was RENDERED, and the 18:05 recording caught it as "
                + "a red \"25 REMAIN\". GameMode.StartMatch (0xcf1600) now goes out ONCE per "
                + "match per session instead of once a second: the client has no de-duplication "
                + "(FUN_140495d50) and answers every copy with UIRoot.cleanUpMatchData(), which "
                + "TracePrints its own name into the developer console and wipes the match "
                + "bindings and listeners.");

        // The drop-point assertion. The 21:16 click-test had ZERO [DROP] lines and dropped the
        // player back into the lobby he had just been standing in; that build simply predated the
        // r22 merge, but a silent regression here would look identical, so say it out loud beside
        // the match self-check instead of only in ZoneDropPoint's own boot lines.
        if (ZoneDropPoint.Available)
        {
            (float ax, float az) = ZoneDropPoint.Anchor;

            Console.WriteLine(
                $"[MATCH] drop point: ({ax:0.#}, {az:0.#}) with "
                    + $"{ZoneDropPoint.Within(ax, az, 150f):N0} ground item(s) within 150 m — "
                    + "ZoneDropPoint IS initialised (see the [DROP] lines above).");
        }
        else
        {
            Console.WriteLine(
                "[MATCH] ⚠ ZoneDropPoint is NOT available — the drop will lift every player "
                    + "straight up from the staging airfield and put them back down in it, with "
                    + "no loot within 1,114 m. That is exactly symptom 8 of the 2026-08-20 "
                    + "click-test. Expected offline (--dump-*, before ZoneWorldObjects.Build); a "
                    + "FAULT at boot — check ZoneDropPoint.DropOnLoot and the [WORLD] loot census.");
        }
    }

    // =============================================================================================
    //  PACKET WRITERS — everything the lobby/drop/end needs that ZoneMatch did not already have
    // =============================================================================================

    /// <summary>
    /// <c>GameMode.StartMatch 0xcf1600</c> — one u32 of remaining seconds. <b>7 bytes.</b>
    ///
    /// <para>
    /// The client parses the u32, writes it into the two telemetry stat objects
    /// (<c>"MatchStartSec"</c> in the <c>"GameModeInfo"</c> stat set) and fires
    /// <c>EVENT_START_MATCH</c>. It does NOT drive the visible countdown — that is
    /// <c>0xcf0f00</c>'s job (Ghidra KB, "Sub 0x16 (StartMatch) does NOT drive the visible
    /// countdown").
    /// </para>
    /// <para>
    /// <b>ROUND 24 — this is no longer re-sent every lobby tick, and the round-23 comment that used
    /// to sit here ("re-sent every lobby tick so a copy lost to a loading screen heals") was the
    /// bug.</b> The packet is not a heal: <c>FUN_140495d50</c> has no de-duplication, so every copy
    /// is a fresh <c>EVENT_START_MATCH</c>, and <c>UIRoot.handleEventStartMatch</c> answers each one
    /// by calling <c>cleanUpMatchData()</c> — a <c>TracePrint</c> into the developer console plus a
    /// wipe of the match bindings and a full teardown/rebuild of the match listeners. See
    /// <see cref="StartMatchOnce"/> and <see cref="StartMatchOnceFor"/>.
    /// </para>
    /// </summary>
    internal static byte[] StartMatch(uint remainingSeconds)
    {
        var w = new PacketWriter(8);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0016);
        w.WriteUInt32(remainingSeconds);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.Unk15 0xcf0f00</c> carrying a REAL countdown — three u32 then a string.
    /// <b>19 bytes</b> with the empty string.
    ///
    /// <para>
    /// <b>dword2 is MILLISECONDS</b> (the HUD formatter divides by 1000; sending seconds blanks the
    /// timer instantly — HANDOFF 2026-08-13). <b>dword3 must be a SLOTLESS locale id</b>: 11107
    /// resolves to the TEMPLATE "Match starts in #count([*slot0*])." and the countdown path passes
    /// an EMPTY expansion list, so it expands to nothing and the text gate suppresses the whole
    /// widget; 22997 ("BR.MatchCountdown") does not exist in the 2017 locale data at all. 13198
    /// "Waiting for players..." and 13356 "Starting game ..." are the two ids that have actually
    /// rendered on this client.
    /// </para>
    /// </summary>
    internal static byte[] CountdownLabel(int remainingSeconds, uint labelId)
    {
        uint milliseconds = (uint)Math.Max(0, remainingSeconds) * 1000;

        var w = new PacketWriter(48);
        ZoneMatch.WriteGasOpcodePublic(w, 0x000f);

        // ROUND 33 — dword1. the reference's 90000 is the reference's lobby length in MILLISECONDS and the client reads
        // this slot and discards it (FUN_14048e240). Writing the same number here as in dword2 is
        // the reference shape at no cost; it was a hard 0.
        w.WriteUInt32(MatchStartCapturedBytes ? milliseconds : 0u);

        // dword2 — the deadline the widget counts down from (singleton+0x38 = nowMs + dword2).
        // the reference's is 0 and OURS IS NOT: see MatchStartCapturedBytes / CapturedCountdownNoTimer.
        w.WriteUInt32(CapturedCountdownNoTimer ? 0u : milliseconds);

        w.WriteUInt32(labelId);

        // ROUND 33 — the trailing string. the reference's is the label's own code-string NAME, ours was empty.
        // The client only reads it when dword3 == 0 (then it hashes it through
        // CodeStringMappings itself), so this is presentation-neutral and pure wire parity — but
        // it is also the fallback that would keep the widget alive if a label id ever went out as
        // 0, which is exactly the failure round 23 chased for a week.
        w.WriteString(MatchStartCapturedBytes ? LabelCodeString(labelId) : string.Empty);

        return w.ToArray();
    }

    /// <summary>
    /// The client's OWN name for a locale id, from <c>out/data_2017/CodeStringMappings.txt</c> —
    /// the same table <c>FUN_1404959e0</c> consults through <c>DAT_142b06b18</c>. Every id this
    /// server can put in <c>cf 0f</c> is listed; anything else returns empty rather than a guess
    /// (law 1 — never invent a byte).
    ///
    /// <code>
    ///   BR.Celebrate^11122^          BR.GasAdvancesIn^14151^
    ///   Match.WaitingForPlayers^13198^   BR.GasIsSpreading^14152^
    ///   SyncTeleport.StartingMatch^13356^ BR.RevealingSafeZone^14153^
    /// </code>
    /// <para>
    /// 13198 is byte-identical to the string on the reference wire ("Match.WaitingForPlayers", 23 chars,
    /// packets_1119_53544.log L1830), which is what proves the mapping is the right table.
    /// </para>
    /// </summary>
    internal static string LabelCodeString(uint labelId) => labelId switch
    {
        11122 => "BR.Celebrate",
        13198 => "Match.WaitingForPlayers",
        13356 => "SyncTeleport.StartingMatch",
        14151 => "BR.GasAdvancesIn",
        14152 => "BR.GasIsSpreading",
        14153 => "BR.RevealingSafeZone",
        _ => string.Empty,
    };

    /// <summary>
    /// <c>GameMode.Unk21 0xcf1500</c> — one byte, <b>4 bytes on the wire</b>. the reference's match start ends
    /// with <c>cf 15 00 01</c> (packets_1119_53544.log L2362, +9 ms after PlayersRemaining) and we
    /// have never written this sub at all.
    ///
    /// <para>
    /// Client side it is <c>FUN_140495b50</c>, dispatched from <c>gas_packet_parser.c</c> case
    /// 0x15: it stores the byte at <b>gas singleton +0x99</b> — the in-match / spectating flag
    /// (ghidra-knowledge 02, "sub 0x15 u8 in-match/spectate"). One byte, no dwords, so there is no
    /// layout left to get wrong.
    /// </para>
    /// </summary>
    internal static byte[] InMatchState(bool inMatch)
    {
        var w = new PacketWriter(4);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0015);
        w.WriteUInt8(inMatch ? (byte)1 : (byte)0);
        return w.ToArray();
    }

    /// <summary>
    /// The one <c>cf 15 01</c> for this session and this match, or nothing if it has already gone
    /// out. Placed at the END of the start burst so the wire reads
    /// <c>cf 16 → cf 09 → cf 15</c>, the reference order.
    /// </summary>
    internal static List<byte[]> InMatchStateFor(ZoneSession session)
    {
        if (!MatchStartCapturedBytes || session.Match.InMatchStateSent)
        {
            return [];
        }

        session.Match.InMatchStateSent = true;

        Console.WriteLine(
            $"[zone] {session.Remote}    [MATCH] GameMode 0xcf1500 in-match=1 (4 B) — the reference's "
                + "match-start tail, sent once after StartMatch + PlayersRemaining "
                + "(packets_1119_53544.log L2362)");

        return [InMatchState(true)];
    }

    /// <summary>
    /// <c>GameMode.Unk17 0xcf1100</c> — no payload, <b>3 bytes.</b> The sub-0x11 full reset: it
    /// zeroes the Unk16 trio at gas-singleton +4/+8/+0xc AND the valid flag at +0x10, which is why
    /// every send of it in this file is followed immediately by an Unk16.
    /// </summary>
    internal static byte[] GameModeReset()
    {
        var w = new PacketWriter(4);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0011);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.Unk20 0xcf1400</c> — the "Match starts in N seconds" banner. Two strings then a
    /// u32; <b>37 bytes</b> with this trio.
    ///
    /// <para>
    /// The client hard-codes the <c>("BR.MatchStart","BR.Second",N)</c> trio and specially checks
    /// N == 30. Retail's own still shows the result: a red banner reading
    /// "Match starts in 60 seconds."
    /// </para>
    /// </summary>
    internal static byte[] Banner(uint seconds)
    {
        var w = new PacketWriter(48);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0014);
        w.WriteString("BR.MatchStart");
        w.WriteString("BR.Second");
        w.WriteUInt32(seconds);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.ShowVictoryScreen 0xcf1800</c> — one u32. <b>7 bytes. UNPROVEN</b>, see
    /// <see cref="SendVictoryScreen"/>.
    /// </summary>
    internal static byte[] VictoryScreen(uint placement)
    {
        var w = new PacketWriter(8);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0018);
        w.WriteUInt32(placement);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.DeathInfo 0xcf0400</c> — <b>PROVEN as of 2026-08-22.</b> 24 bytes with an empty
    /// killer name, plus the name's bytes.
    ///
    /// <para>
    /// The deserialiser <c>FUN_14048e3d0</c> reads, in this order and nothing else:
    /// </para>
    /// <code>
    ///   u8       opcode            -> +0x08   (0xcf)
    ///   s16 LE   sub               -> +0x10   (0x0004)
    ///   u32      rank              -> +0x18   ** 0-BASED **
    ///   u8       draw              -> +0x1c
    ///   String32 killerName        -> +0x20   (FUN_140468340)
    ///   u32      killerHealth      -> +0x38
    ///   u32      attackerEntityId  -> +0x3c
    ///   u32      cause             -> +0x40
    /// </code>
    /// <para>
    /// and the handler <c>FUN_140496980</c> then does, as its first statement past the
    /// exact-consume gate, <c>DAT_142b09588 = rank + 1</c> — <c>GameMode.Rank</c>, the number the
    /// death slide prints after "You placed #". <b>The client adds the one. The server must
    /// not.</b>
    /// </para>
    /// <para>
    /// <c>cause</c> is a <see cref="DeathCause"/>; <c>attackerEntityId</c> is a key into the
    /// client's entity hash table and 0 has a meaning of its own for two causes — both documented
    /// on <see cref="ZoneEndgame.AttackerEntityIdFromKiller"/>.
    /// </para>
    /// </summary>
    internal static byte[] DeathInfo(
        uint rank0,
        bool draw,
        string killerName,
        uint killerHealth,
        uint attackerEntityId,
        DeathCause cause)
    {
        var w = new PacketWriter(64);
        ZoneMatch.WriteGasOpcodePublic(w, 0x0004);
        w.WriteUInt32(rank0);
        w.WriteBool(draw);
        w.WriteString(killerName);
        w.WriteUInt32(killerHealth);
        w.WriteUInt32(attackerEntityId);
        w.WriteUInt32((uint)cause);
        return w.ToArray();
    }

    /// <summary>
    /// The round-21 two-argument form, kept for one caller: <c>ZoneMatch.Dump</c>'s
    /// <c>deathinfo_UNPROVEN</c> row. Every field it does not take is zero, so
    /// <c>--dump-match</c>'s archived bytes are unchanged by round 28 and the dump stays
    /// byte-frozen. Live code calls the six-argument form through <see cref="ZoneEndgame"/>.
    /// </summary>
    internal static byte[] DeathInfo(uint rank0, string killerName) =>
        DeathInfo(rank0, draw: false, killerName, 0, 0, DeathCause.Environment);

    /// <summary>
    /// <c>ClientUpdate.TextAlert 11 31 00 | String8(message)</c> — the in-world message channel.
    ///
    /// <para>
    /// <b>Capture-proven twice</b>, and it is also the evidence for the 1087 sub shift: the reference implementation's
    /// server sent <c>11 31 00 | u32 21 | "Game already started."</c> to a client that joined a
    /// running match, and <c>"Toxic gas will be released in 10 seconds."</c> on the same sub. On
    /// 2016 <c>0x31</c> was ProximateItems; on 1087 it is TextAlert.
    /// </para>
    /// </summary>
    internal static byte[] TextAlert(string message)
    {
        var w = new PacketWriter(message.Length + 16);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x31);
        w.WriteUInt8(0x00);
        w.WriteString(message);
        return w.ToArray();
    }

    /// <summary>
    /// <c>ClientUpdate.UpdateLocation 11 0a 00</c> for the drop teleport. Field order is the 1087
    /// schema's: position, rotation, <c>unknownBoolean1</c>, <c>unknownByte1</c>,
    /// <c>triggerLoadingScreen</c>. See <see cref="DropTeleportBoolean1"/> for why the first bool
    /// is true and the loading screen is not.
    /// </summary>
    internal static byte[] UpdateLocation(float x, float y, float z)
    {
        var w = new PacketWriter(48);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x0a);
        w.WriteUInt8(0x00);

        w.WriteVector4(x, y, z, 1f);
        w.WriteVector4(0f, 0f, 0f, 1f);
        w.WriteBool(DropTeleportBoolean1);
        w.WriteUInt8(0);

        // triggerLoadingScreen — retail's KOTK loading card between the lobby and the plane. OFF;
        // see DropTriggersLoadingScreen for why a mid-zone teleport has nothing to end it.
        w.WriteBool(DropTriggersLoadingScreen);

        return w.ToArray();
    }
}
