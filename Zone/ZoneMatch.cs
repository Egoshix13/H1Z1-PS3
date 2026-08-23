using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The gas ring's clock and geometry — <b>one of these exists for the whole server</b>, on
/// <see cref="SharedMatch"/>. Pure state: no session, no packets, no logging, which is what lets
/// <see cref="ZoneMatch.Dump"/> run a whole 16½-minute match through it against a fake clock.
///
/// <para>
/// It is a class of its own rather than fields on <see cref="SharedMatch"/> for exactly that
/// reason: the dump needs an instance it can drive independently of the live one.
/// </para>
/// </summary>
internal sealed class GasRing
{
    /// <summary>The two halves of a gas phase: the ring HOLDS, then it ADVANCES (shrinks) to the
    /// phase's target radius. Verbatim from <c>kotkgasmanager.ts:62</c>
    /// (<c>phaseState: "hold" | "advance"</c>).</summary>
    public enum GasPhaseState
    {
        Hold,
        Advance,
    }

    /// <summary>False until the phase clock has been anchored. See
    /// <see cref="SharedMatch.EnsureStarted"/> — this server's stand-in for the reference's
    /// <c>beginDrop</c> + <c>kotkGasManager.ensureStarted</c> (kotkmatchmanager.ts:482).</summary>
    public bool Started { get; set; }

    /// <summary>Wall clock of the last 1 Hz tick. The reference gets its 1 Hz from
    /// <c>setInterval(..., 1000)</c> (kotkmatchmanager.ts:234, kotkgasmanager.ts:93); this server
    /// gets it from the SOE resend sweep — see <see cref="ZoneMatch.OnSweep"/>.</summary>
    public DateTime LastTick { get; set; }

    /// <summary>Ticks since the phase clock started. Drives the 15 s safe-zone re-broadcast
    /// (kotkgasmanager.ts:197-198).</summary>
    public int TickCount { get; set; }

    public int PhaseIndex { get; set; } = -1;

    public GasPhaseState PhaseState { get; set; } = GasPhaseState.Hold;

    public DateTime PhaseStateStart { get; set; }

    public float CenterX { get; set; }

    public float CenterZ { get; set; }

    public float CurrentRadius { get; set; }

    public float RadiusAtAdvanceStart { get; set; }

    // ---- ROUND 27 (r27-gas-damage): THE RING WALKS ------------------------------------------
    //
    // out\wave20260820\gas_timeline.md section 4, from 149 captured cf0100 packets:
    //
    //     "The ring centre MOVES during the advance. x drifts +0.42 u/s and z drifts -2.57 u/s
    //      while the radius shrinks - the ring is walking toward the next circle's centre, not
    //      shrinking in place. Our C# ring centre is fixed for the whole match."
    //
    // That is PROVEN and this server had never implemented it. A ring that only shrinks in place
    // can never reach a player who happens to have landed near its centre, which is exactly what
    // every logged session shows: six sessions, and the per-minute [GAS] line reads "inside" in
    // every one of them (0 "OUTSIDE" lines across all six).

    /// <summary>Where the centre is walking TO during the current advance. Equal to the centre
    /// while holding.</summary>
    public float TargetCenterX { get; set; }

    public float TargetCenterZ { get; set; }

    /// <summary>Where the centre was when this advance began, so the walk can be interpolated on
    /// the same <c>t</c> the radius uses.</summary>
    public float CenterAtAdvanceStartX { get; set; }

    public float CenterAtAdvanceStartZ { get; set; }

    /// <summary>The match this ring belongs to, so the centre roll is per match rather than one
    /// fixed seed for the life of the process. See <see cref="ZoneMatch.PerMatchRingCentre"/>.
    /// </summary>
    public int MatchNumber { get; set; }

    /// <summary>
    /// <b>ROUND 28 (r28-retail-gas): has the green safe-zone circle been put on the map yet?</b>
    ///
    /// <para>
    /// Retail reveals the first safe zone at <b>2:00</b> after the match-start moment, not at the
    /// drop (<see cref="ZoneGasRetail.RevealSeconds"/>). Until then the map must have NO green
    /// circle on it, which means the server must send no <c>cf 02</c> at all — the client has no
    /// "hide" for that packet, only a value. So this flag gates every <c>cf 02</c> writer, and the
    /// tick that flips it to true is the tick that broadcasts the reveal.
    /// </para>
    /// <para>
    /// With <see cref="ZoneGasRetail.RetailGasTimeline"/> OFF it is set true the moment the ring is
    /// anchored, so every send is exactly where round 27 had it, byte for byte.
    /// </para>
    /// </summary>
    public bool SafeZoneShown { get; set; }

    /// <summary>
    /// <b>ROUND 28 (r28-gas-map-fix): has the gas ever MOVED?</b> False from the drop until the
    /// first advance begins (retail T+4:30); true for the rest of the match.
    ///
    /// <para>
    /// This is the flag the 2026-08-22 click-test asked for: <i>"the gas is already on the map — it
    /// shouldn't be on the map until it starts moving and closing in on the circle."</i> While it
    /// is false, <see cref="ZoneMatch.CurrentRing"/> writes <b>radius 0</b> onto the wire instead
    /// of the phase-0 radius — the client's own "no gas" value, which hides the map's fog mask
    /// (<c>MapWindow.setFog</c>: <c>m_greenness.visible = !(radius == 0)</c>), skips the in-world
    /// gas volume (<c>FUN_14049a110</c>) and runs the HUD ring reset (<c>FUN_1404970c0</c>). See
    /// <see cref="ZoneGasRetail.RetailGasHiddenUntilMove"/> for the full derivation.
    /// </para>
    /// <para>
    /// It is also the server-side half of the same claim: <see cref="ZoneMatch.GasTick"/> will not
    /// charge damage while it is false, so "no gas on the map" and "no gas damage" cannot come
    /// apart. Without that gate they could: <see cref="ZoneMatch.InitialRadius"/> is 4200 but the
    /// Z2 corners are up to ~6,090 units from a non-central ring centre, so a player standing in
    /// one could be "outside" a ring their client is not even drawing.
    /// </para>
    /// <para>
    /// With <see cref="ZoneGasRetail.RetailGasHiddenUntilMove"/> OFF it is set true the moment the
    /// ring is anchored, so every path below reads exactly as it did at 40118d9, byte for byte.
    /// </para>
    /// </summary>
    public bool GasMoving { get; set; }

    public void Reset()
    {
        Started = false;
        LastTick = default;
        TickCount = 0;
        PhaseIndex = -1;
        PhaseState = GasPhaseState.Hold;
        PhaseStateStart = default;
        CenterX = 0;
        CenterZ = 0;
        CurrentRadius = ZoneMatch.InitialRadius;
        RadiusAtAdvanceStart = ZoneMatch.InitialRadius;
        TargetCenterX = 0;
        TargetCenterZ = 0;
        CenterAtAdvanceStartX = 0;
        CenterAtAdvanceStartZ = 0;
        MatchNumber = 0;
        SafeZoneShown = false;
        GasMoving = false;
    }
}

/// <summary>
/// <b>THE match. One phase clock, one ring, for the whole process.</b>
///
/// <para>
/// This used to be per session, and the comment that justified it was honest but wrong in a way
/// that only a second player could reveal: "there is no moment at which the match starts for more
/// than one player at a time, so the honest shape is one clock per session". With two players that
/// gives two rings — each anchored at ITS OWN world entry — and the two clients are shown
/// different circles on the same map, drifting further apart the later the second player joins.
/// The gas that kills one is not the gas the other can see. The reference has exactly one of each
/// (<c>KotkMatchManager</c>, <c>KotkGasManager</c>) and so does this now.
/// </para>
///
/// <para>
/// <b>ANCHOR: the FIRST player's world entry.</b> That is a placeholder and it is worth being
/// precise about what it is standing in for. The reference anchors at the DROP, which is the end
/// of a lobby countdown that every player waits out together — so its clock starts once, for a
/// known roster, at a moment nobody is still loading. This server has no lobby, so the earliest
/// defensible anchor is the first player to reach the playable world. The consequence is that a
/// player joining ten minutes in walks into a ring that has already shrunk five phases, with no
/// warning and no way to catch up. <b>That is correct behaviour for a server with no lobby and a
/// bug for one with a lobby</b>, and it is the line to change when a lobby exists — see
/// <see cref="EnsureStarted"/>.
/// </para>
///
/// <para>
/// <b>THREADING.</b> Touched from the datagram path and from the 250 ms sweep, both of which hold
/// the zone <c>SoeServer</c>'s <c>_gate</c> for their whole duration. Plain mutable statics are the
/// honest representation of that, for the same reason and with the same caveat as
/// <see cref="PlayerRegistry"/>: a second thread with a way in breaks this silently.
/// </para>
/// </summary>
internal static class SharedMatch
{
    /// <summary>The one ring.</summary>
    public static GasRing Ring { get; } = new();

    // ---- THE MATCH STATE MACHINE (wave r21-match-flow) ---------------------------------------
    //
    // Idle -> Lobby(countdown) -> Dropping -> InProgress -> Ended -> Reset -> Lobby.
    // The transitions live in ZoneMatchFlow; the STATE lives here, beside the ring, because a
    // match is one thing and splitting its clock from its phase is how the pre-lobby version of
    // this file ended up anchoring gas at a per-player event.

    /// <summary>Which phase the whole server's match is in.</summary>
    public static MatchPhase Phase { get; set; } = MatchPhase.Idle;

    /// <summary>Wall clock the current phase began — the Dropping cap and the Ended hold read it.</summary>
    public static DateTime PhaseStartedAt { get; set; }

    /// <summary>Wall clock the lobby countdown expires.</summary>
    public static DateTime LobbyDeadline { get; set; }

    /// <summary>Lobby length in seconds. <c>/startmatch &lt;s&gt;</c> makes a new value stick for
    /// the rest of the process; a reset restores the configured default.</summary>
    public static int LobbySeconds { get; set; } = ZoneMatchFlow.ConfiguredLobbySeconds;

    /// <summary>Released players needed before the countdown RUNS. See
    /// <c>ZoneMatchFlow.DefaultMinPlayers</c> for why the default is 1 rather than the brief's 2.</summary>
    public static int MinPlayers { get; set; } = ZoneMatchFlow.ConfiguredMinPlayers;

    /// <summary>True when an admin's <c>/startmatch</c> has bypassed <see cref="MinPlayers"/> for
    /// this lobby.</summary>
    public static bool CountdownForced { get; set; }

    /// <summary>Wall clock <c>BeginDrop</c> ran — bounds the late-drop window.</summary>
    public static DateTime MatchStartedAt { get; set; }

    /// <summary>
    /// The match/UI prelude is sent at <see cref="MatchStartedAt"/>, but the long-distance
    /// teleport is held until this time. That gives the 2017 UI one rendered frame to commit
    /// StartMatch's close-all-windows state before its forced loading screen snapshots the layout.
    /// <c>default</c> means the roster has already been released.
    /// </summary>
    public static DateTime DropReleaseAt { get; set; }

    /// <summary>How many players were dropped. The win condition needs at least two, so a solo
    /// test match does not end on its first tick.</summary>
    public static int RosterAtDrop { get; set; }

    /// <summary>Sequence number for the log, so two matches in one server run are distinguishable.</summary>
    public static int MatchNumber { get; set; } = 1;

    /// <summary>Winner of the match currently in <see cref="MatchPhase.Ended"/>, if any.</summary>
    public static string? WinnerName { get; set; }

    /// <summary>
    /// Starts the phase clock if it is not already running. Idempotent, and called from every
    /// player's world entry — the first one wins and every later one is a no-op.
    ///
    /// <para>
    /// <b>When a lobby exists, this call moves</b>: it belongs at the end of the countdown, driven
    /// by the match manager, not by whoever happens to load first. See the class remarks.
    /// </para>
    /// </summary>
    public static void EnsureStarted(DateTime now, string anchoredBy)
    {
        if (Ring.Started)
        {
            return;
        }

        Ring.Started = true;
        Ring.LastTick = now;
        Ring.TickCount = 0;

        // The FIRST centre, biased toward the middle of Z2 so late rings stay on playable terrain
        // (map extents ~x -4080..4073, z -4998..4043). Verbatim from kotkgasmanager.ts:83-84.
        //
        // ROUND 27: the seed is now the match number, not one process-wide constant. The boot
        // warning had listed this as a known gap in its own words - "(5) The ring CENTRE roll is a
        // fixed seed here, not retail's per-match random" - and its cost is measurable: every one
        // of the six logged click sessions rolled the SAME centre, (-263, -1108), because
        // GasSeed never changes. See ZoneMatch.PerMatchRingCentre.
        Ring.MatchNumber = MatchNumber;

        var random = new Random(
            ZoneMatch.PerMatchRingCentre ? ZoneMatch.GasSeed + MatchNumber : ZoneMatch.GasSeed);

        Ring.CenterX = (float)((random.NextDouble() - 0.5) * 2000);
        Ring.CenterZ = (float)(-400 + ((random.NextDouble() - 0.5) * 2000));

        Ring.PhaseIndex = 0;
        Ring.PhaseState = GasRing.GasPhaseState.Hold;
        Ring.PhaseStateStart = now;
        Ring.CurrentRadius = ZoneMatch.InitialRadius;
        Ring.RadiusAtAdvanceStart = ZoneMatch.InitialRadius;
        Ring.TargetCenterX = Ring.CenterX;
        Ring.TargetCenterZ = Ring.CenterZ;
        Ring.CenterAtAdvanceStartX = Ring.CenterX;
        Ring.CenterAtAdvanceStartZ = Ring.CenterZ;

        // ROUND 28. Retail's first safe zone appears at T+2:00, so with the retail timeline on the
        // circle is WITHHELD until AdvanceRing opens the gate. With it off the circle goes out in
        // the drop burst exactly as round 27 sent it.
        Ring.SafeZoneShown = !ZoneGasRetail.RetailGasTimeline;

        // ROUND 28 (r28-gas-map-fix). Retail puts NO gas on the map until it starts moving at
        // 4:30, so the live ring is masked to radius 0 until then. With the switch off the gas is
        // "moving" from the anchor, which is the 40118d9 wire exactly.
        Ring.GasMoving = !ZoneGasRetail.RetailGasHiddenUntilMove;

        ZoneMatch.LogMatchStarted(anchoredBy);
    }
}

/// <summary>
/// Per-session match state — <b>only what is genuinely per client</b>. Everything about the ring
/// itself now lives on <see cref="SharedMatch"/>.
///
/// <para>
/// What is left here is presentation and per-body state: whether THIS client has had its
/// world-entry HUD burst, when THIS player was last toasted for standing in gas, what count THIS
/// client was last told, and how much health THIS body has. None of those can be shared without
/// one player's toast throttle silencing another's.
/// </para>
/// </summary>
internal sealed class MatchState
{
    /// <summary>False until this client's world-entry HUD burst has gone out. Per session because
    /// a player joining a match in progress still needs the ring and the count sent to them once,
    /// even though the clock they are joining has been running for minutes.</summary>
    public bool EntryBurstSent { get; set; }

    /// <summary>Last time the in-gas toast went out, for the reference's 5 s throttle
    /// (kotkgasmanager.ts:211-215). <c>default</c> means "not warned", which is how the reference's
    /// <c>delete this.lastWarned[...]</c> reads.</summary>
    public DateTime LastWarned { get; set; }

    /// <summary>Last broadcast player count, so the log line fires on CHANGE the way the
    /// reference's <c>lastPlayersRemaining</c> does (kotkmatchmanager.ts:621).</summary>
    public int LastPlayersRemaining { get; set; } = -1;

    /// <summary>True once the game-mode trio has been sent at ClientIsReady. Purely so the
    /// [MATCH] log line for it fires once per session instead of twice.</summary>
    public bool GameModeStateLogged { get; set; }

    /// <summary>Health in the client's units: 10000 = full, matching the resource block
    /// <c>ZoneSendSelf</c> already sends (ZoneSendSelf.cs:989) and the reference's
    /// <c>ResourceIds.HEALTH</c> scale (kotkgasmanager.ts:42 "10000 = full").</summary>
    public int Health { get; set; } = ZoneMatch.FullHealth;

    /// <summary>
    /// True once this player's health has reached zero and <see cref="ZoneCombat"/> has removed
    /// them from every other client's world.
    ///
    /// <para>
    /// It exists for exactly one reason: <see cref="ZoneMatch.PlayersRemainingCount"/> counts
    /// CONNECTED sessions, and a corpse is still connected. Without this flag the "N remaining" HUD
    /// would never move in a match that anybody actually won.
    /// </para>
    /// <para>
    /// The gas does not set it — <see cref="ZoneMatch.Damage"/> takes health to 0 and stops there,
    /// deliberately ("DEAD — server-side only; no death packet this wave"). Wiring gas death to the
    /// same <c>ZoneCombat</c> path is a one-line change and a separate decision, not something a
    /// combat wave should make on the gas's behalf.
    /// </para>
    /// </summary>
    public bool Dead { get; set; }

    /// <summary>
    /// <b>ROUND 28 — the toxicity meter</b>, 0..<see cref="ZoneGasRetail.ToxicityMax"/>. Gains
    /// <see cref="ZoneGasRetail.ToxicityPerSecond"/> for every second this body stands in the gas
    /// and decays at <see cref="ZoneGasRetail.ToxicityDecayPerSecond"/> outside it; at the cap the
    /// per-wave gas damage jumps to <see cref="ZoneGasRetail.ToxicDamagePercentPerSecond"/>.
    ///
    /// <para>
    /// Per session for the same reason <see cref="Health"/> is: it is a property of a BODY. Note
    /// that the client has its own <c>ResourceToxicity</c> meter (Resources.txt id 611, MAX_VALUE
    /// 180000) which this server does not drive — the bar the player sees is not fed by this
    /// number yet, and wiring it needs the same <c>ResourceEvent</c> pass the health bar took.
    /// </para>
    /// </summary>
    public float Toxicity { get; set; }

    /// <summary>
    /// <b>ROUND 28 — why this body died</b>, as the <c>cf 04 DeathInfo</c> cause u32
    /// (<see cref="ZoneGasRetail.DeathCause"/>). The gas sets
    /// <see cref="ZoneGasRetail.DeathCause.Gas"/> = <c>0x42</c> here immediately before it calls
    /// <c>ZoneMatchFlow.MarkDead</c>; <c>r28-retail-endgame</c> owns the writer that reads it. 0 =
    /// not recorded, which is what the client resolves from <c>attackerEntityId</c> instead.
    /// </summary>
    public uint DeathCause { get; set; }

    // ---- match-flow state (wave r21-match-flow) ----------------------------------------------

    /// <summary>True once this player has been enrolled in the current match — set at world entry
    /// (or at a reset), cleared when they are a spectator waiting for the next one.</summary>
    public bool InMatch { get; set; }

    /// <summary>True for a player who arrived after the drop (or after the 150 cap), or who has
    /// died. Spectators are excluded from the roster, the count and the win check.</summary>
    public bool Spectating { get; set; }

    /// <summary>True for a player who got the "Game already started." alert, purely so the log can
    /// tell a late join from a normal one.</summary>
    public bool LateJoined { get; set; }

    /// <summary>True once this player has been teleported to the air spawn this match.</summary>
    public bool Dropped { get; set; }

    /// <summary>True between the drop teleport and the landing — the fall-damage suppression
    /// window.</summary>
    public bool DropActive { get; set; }

    public DateTime DroppedAt { get; set; }

    /// <summary>y at the moment of the drop. The freefall settle check refuses to arm until it has
    /// SEEN descent from here: a frozen y (position stream not parsing) must never read as
    /// "landed".</summary>
    public float DropStartY { get; set; }

    public float DropLastY { get; set; }

    public int DropStableTicks { get; set; }

    /// <summary>Short tail after a landing during which fall damage stays suppressed.</summary>
    public DateTime FallDamageGraceUntil { get; set; }

    /// <summary>True once the elimination presentation has run for this death. The flow tick
    /// watches <see cref="Dead"/> for its rising edge, so a kill by ANY subsystem is picked up
    /// without that subsystem calling into the match.</summary>
    public bool DeathAnnounced { get; set; }

    /// <summary>
    /// <b>ROUND 24 — the <c>cleanUpMatchData</c> latch.</b> True once
    /// <c>GameMode.StartMatch 0xcf1600</c> has been sent to THIS session for THIS match.
    ///
    /// <para>
    /// Every one of those packets fires the client's <c>EVENT_START_MATCH</c> unconditionally —
    /// <c>out/gas_family_subhandlers.c FUN_140495d50</c> parses the u32, writes it into the two
    /// telemetry stat objects and then calls the event dispatcher with no de-duplication of any
    /// kind. <c>UIRoot.handleEventStartMatch</c> (method 1124) answers it by calling
    /// <c>cleanUpMatchData()</c> (method 1126), which opens with
    /// <c>GameUtils.TracePrint("cleanUpMatchData")</c> — the line the user watched scroll down the
    /// developer console — and then wipes <c>UIBindingMatch.ClearMatchData()</c>, tears the match
    /// listeners down and builds them back up. Round 23 sent one per lobby tick: 120 console lines
    /// and 120 UI teardowns per match. See <see cref="ZoneMatchFlow.StartMatchOnce"/>.
    /// </para>
    /// </summary>
    public bool StartMatchSent { get; set; }

    /// <summary>ROUND 33. True once this session has had its one <c>cf 15 01</c>
    /// (<see cref="ZoneMatchFlow.InMatchStateFor"/>). the reference server sends exactly one per match.
    /// </summary>
    public bool InMatchStateSent { get; set; }

    public void Reset()
    {
        EntryBurstSent = false;
        LastWarned = default;
        LastPlayersRemaining = -1;
        GameModeStateLogged = false;
        Health = ZoneMatch.FullHealth;
        Dead = false;
        Toxicity = 0f;
        DeathCause = 0;

        InMatch = false;
        Spectating = false;
        LateJoined = false;
        Dropped = false;
        DropActive = false;
        DroppedAt = default;
        DropStartY = 0;
        DropLastY = 0;
        DropStableTicks = 0;
        FallDamageGraceUntil = default;
        DeathAnnounced = false;
        StartMatchSent = false;
        InMatchStateSent = false;
    }
}

/// <summary>
/// The in-world Battle Royale presentation: the "N remaining" counter, the safe-zone circle on the
/// map, the shrinking toxic-gas ring, and the damage that ring does to a player standing outside
/// it. Port of <c>managers/kotkmatchmanager.ts</c> + <c>managers/kotkgasmanager.ts</c>.
///
/// <para>
/// <b>WIRE AUTHORITY.</b> Everything here rides the unnamed <c>0xcf</c> family, which has NO row in
/// the client's registration table — it was found by dispatch tracing, so every byte below is
/// cited to a decompile rather than to a name:
/// </para>
/// <list type="bullet">
/// <item><b>Header shape.</b> u8 base <c>0xcf</c>, then a <b>u16 LITTLE-ENDIAN</b> sub, then the
/// payload at offset 3 — and every sub-handler ends with an EXACT-CONSUME check. Read straight out
/// of <c>out/gas_family_subhandlers.c</c>: <c>FUN_140493220</c> takes the packet at <c>param_2</c>,
/// steps <c>+1</c> (base), then <c>+2</c> (sub), reads one u32 at <c>+3</c>, and rejects the packet
/// unless <c>end - (cursor + 4) &lt; 1</c>. <c>FUN_1404964f0</c> and <c>FUN_140495b50</c> do the
/// same for their one-byte payloads. That is law 9 / opcode-authority Rule 3's u16-LE row
/// (<c>0xcf</c> gas/match) confirmed from the client's own readers, and it is why a trailing byte
/// is as fatal as a missing one.</item>
/// <item><b>Sub 1, current ring</b> — <c>out/gas_ring_current_deser.c</c> (<c>FUN_14048d8a0</c>):
/// a 4-iteration u32 loop into <c>+0x00..+0x0c</c>, then three more u32 at <c>+0x10/+0x14/+0x18</c>
/// = <b>7 × f32</b>. 28 payload bytes, 31 on the wire.</item>
/// <item><b>Sub 2, safe-zone reveal</b> — <c>out/gas_ring_safezone_deser.c</c>
/// (<c>FUN_14048d970</c>): one u8, one <b>i16</b> sign-extended into an int, then a 4-iteration u32
/// loop and one more u32 = <b>1 + 2 + 5 × f32</b>. 23 payload bytes, 26 on the wire.</item>
/// <item><b>Sub 0x10, the HUD gate</b> — <c>out/gas_family_subhandlers.c</c>
/// (<c>FUN_140494030</c>): three u32 stored at gas-singleton <c>+4 / +8 / +0xc</c>, behind the same
/// exact-consume check, and it sets the valid flag at <c>+0x10</c>. 12 payload bytes, 15 on the
/// wire.</item>
/// <item><b>PlayerHeatWarning <c>0xf7</c></b> — <c>out/playerheatwarning_handler.c</c>
/// (<c>FUN_14040b840</c>): reads ONE byte (that is the <c>0xf7</c> opcode itself), then an i32
/// level mapped to string ids <c>0x3d22/0x3d23/0x3d2f</c>, then exact-consume. 5 bytes total.</item>
/// </list>
///
/// <para>
/// <b>WHAT THE REFERENCE DOES THAT THIS DOES NOT.</b> The reference's manager is a lobby driver
/// first and an in-world HUD feed second. Everything in the first group is deliberately absent
/// here, because this server transfers a client straight into Z2 and has no staging area:
/// </para>
/// <list type="number">
/// <item><b>No lobby.</b> <c>startLobby</c> / <c>tickLobby</c> / the <c>minPlayers</c> hold, the
/// <c>GameMode.StartMatch 0xcf1600</c> countdown re-send, the <c>Unk20 0xcf1400</c>
/// <c>{"BR.MatchStart","BR.Second",N}</c> banners at 60 s and 30 s, and the two countdown labels
/// (13198 "Waiting for players...", 13356 "Starting game ...") are all lobby-phase packets and none
/// of them is sent. <b>Consequence for the phase clock:</b> the reference starts gas at the DROP
/// (<c>kotkmatchmanager.ts:482</c>, "the pregame lobby is a staging area, nobody should be melting
/// in it") — here it starts at the player's WORLD ENTRY, which is the only equivalent moment that
/// exists. The phase table and its timings are otherwise verbatim.</item>
/// <item><b>No drop.</b> <c>beginDrop</c> / <c>dropClient</c> — the +700 teleport, the parachute,
/// the fall-damage suppression watchdog, the late-drop window — are out of scope for this wave and
/// nothing here touches <c>ZoneWorldTransfer</c>'s spawn.</item>
/// <item><b>PlayersRemaining counts CONNECTED clients, not released ones.</b> This said "per
/// SESSION and always 1" until 2026-08-16, when <c>ZonePacketHandler</c>'s private session
/// dictionary became <see cref="PlayerRegistry"/> and a real count became reachable. The remaining
/// difference from the reference is the predicate, not the table: it counts
/// <c>releasedClients(server)</c> — clients past the loading screen — where this counts every
/// client in the zone. That is deliberate, because one of the two call sites here is
/// <see cref="OnClientIsReady"/>, which fires BEFORE world release (it is the cited law-5
/// exception); a released-only count would send 0 there, and "0 remaining" on the HUD of a player
/// who is standing in the world is a worse lie than counting someone still loading. The rest of
/// the match state is still per session — the phase clock, the ring, health — because this server
/// has no lobby and therefore no server-wide match; that is a later wave's job, and this count is
/// the first thing in the class that is genuinely server-wide.</item>
/// <item><b>Health moves server-side only.</b> See <see cref="Damage"/>.</item>
/// </list>
///
/// <para>
/// <b>LAW 5.</b> Nothing here goes out before <see cref="ZoneSession.WorldReleased"/> — with ONE
/// deliberate, cited exception, the game-mode trio at ClientIsReady. See
/// <see cref="OnClientIsReady"/>.
/// </para>
/// </summary>
internal static class ZoneMatch
{
    /// <summary>Full health in client units. Same 10000 the SendSelf resource block carries
    /// (ZoneSendSelf.cs:989) and the same scale the reference's damage figures are in
    /// (kotkgasmanager.ts:42).</summary>
    public const int FullHealth = 10000;

    /// <summary>
    /// The staging compound — where <see cref="ZoneWorldTransfer"/> puts a player, and therefore
    /// where the pregame lobby happens. Mirrored here because the drop needs a fallback for a
    /// player whose position has not been reported yet, and reaching into another file's private
    /// spawn constants would let the two drift.
    ///
    /// <para>
    /// <b>ROUND 21 (r21-retail-data): this IS retail's airfield now.</b> The paragraph that used to
    /// stand here said "we have no coordinates for it: the capture never saw a lobby, and no port
    /// names one". The coordinates were in <c>Z2.objects.json</c>: the BATTLE ROYALE and EQUIPMENT
    /// signs from the reference stills, the grounded helicopter from
    /// <c>lobby_04_countdown60_thirdperson.png</c>, three grounded C-130s, a runway and 886
    /// fence/blockade instances, all in the one region of Z2 that stands at y ~ 506. The full
    /// evidence chain and the 150 derived spawn points are in <see cref="ZoneStagingCompound"/>;
    /// these three mirror its slot 0. Flip <c>ZoneStagingCompound.RetailStagingCompound</c> to
    /// false and they revert to the old Z2 city spawn (-32.26, 33.4, 290.21) exactly.
    /// </para>
    /// </summary>
    internal static readonly float StagingX = ZoneStagingCompound.Centre.X;

    /// <inheritdoc cref="StagingX"/>
    internal static readonly float StagingY = ZoneStagingCompound.Centre.Y;

    /// <inheritdoc cref="StagingX"/>
    internal static readonly float StagingZ = ZoneStagingCompound.Centre.Z;

    // ---- the phase table — VERBATIM from kotkgasmanager.ts:46-56 --------------------------------

    /// <summary>
    /// One gas phase. Field-for-field the reference's <c>interface GasPhase</c>
    /// (kotkgasmanager.ts:35-44).
    /// </summary>
    /// <param name="Radius">Target ring radius when this phase's advance completes.</param>
    /// <param name="HoldMs">Milliseconds the ring HOLDS before advancing to that radius.</param>
    /// <param name="AdvanceMs">Milliseconds the advance (shrink) takes.</param>
    /// <param name="DamagePerTick">Damage per 1 s tick outside the CURRENT ring during and after
    /// this phase, in health units (10000 = full).</param>
    private readonly record struct GasPhase(
        float Radius, int HoldMs, int AdvanceMs, int DamagePerTick);

    // =============================================================================================
    //
    //  ⚠️  TUNABLE BLOCK — EVERY TIMING AND DAMAGE NUMBER IN THIS FILE IS BETWEEN THIS BANNER AND
    //      THE ONE THAT CLOSES IT. Nothing outside it decides how long a phase lasts, how fast the
    //      ring shrinks, or how hard the gas hits.
    //
    //  WHERE THE NUMBERS COME FROM, AND WHICH ONES ARE PROVISIONAL:
    //
    //    Phases[]        CAPTURE-DERIVED as of 2026-08-20 — see CaptureGasTimeline below and
    //                    out/wave20260820/gas_timeline.md. The HOLDS and ADVANCES now come from
    //                    a packet capture of the reference server actually running a match; the
    //                    RADII and the DAMAGE do not, and are still kotkgasmanager.ts's.
    //                    PlaceholderPhases keeps the round-18 table verbatim for the off-switch.
    //    InitialRadius   SOURCED. kotkgasmanager.ts:56. NOT visible in the capture.
    //    TickIntervalMs  SOURCED. Both reference managers run setInterval(..., 1000), and the
    //                    capture confirms 1 Hz — but only while the ring HOLDS. See the const.
    //    SafeZoneResend  SOURCED. kotkgasmanager.ts:198 (tickCount % 15). NOT confirmed: the
    //                    capture contains no 0xcf0200 at all (see gas_timeline.md §5).
    //    HeatWarning...  SOURCED. kotkgasmanager.ts:213. NOT confirmed: no 0xf7 in the capture.
    //
    //    GasSeed         PLACEHOLDER. The reference re-rolls the ring centre per match with
    //                    Math.random() (kotkgasmanager.ts:83-84). Fixed here so two runs place the
    //                    ring in the same spot — otherwise "the circle was not where the log said"
    //                    and "the circle did not render" are indistinguishable across a pair of
    //                    click-tests. A real match wants a per-match roll; that is one line in
    //                    SharedMatch.EnsureStarted.
    //    TimeScale       PLACEHOLDER, off by default. A test accelerator, not a game value.
    //
    //  IF A MORE COMPLETE TS SERVER ARRIVES: the swap is this block and nothing else. Replace the
    //  Phases[] rows with theirs, check the four SOURCED scalars against their equivalents, and
    //  leave every mechanism below untouched — the phase machine, the interpolation and the damage
    //  application are ports of behaviour, not of numbers.
    //
    // =============================================================================================

    /// <summary>
    /// <b>The capture-derived timings, on by default.</b> Set to <c>false</c> and every timing in
    /// this file reverts to the round-18 placeholders, byte for byte —
    /// <c>--dump-match</c> then reproduces the pre-2026-08-20 baseline exactly, which is the
    /// property that makes this a lever rather than a rewrite.
    ///
    /// <para>
    /// What it switches: <see cref="Phases"/> picks <see cref="CapturePhases"/> instead of
    /// <see cref="PlaceholderPhases"/>. Nothing else. The radii and the damage figures are the
    /// SAME in both tables — the capture could see neither — so the only thing that moves is how
    /// long each phase holds and how long its shrink takes.
    /// </para>
    /// <para>
    /// Evidence: <c>research/wave20260820\gas_timeline.md</c>, from
    /// <c>research/captures/game_clean.pcapng</c> (149 <c>0xcf0100</c> packets across three
    /// in-world sessions on the reference server, decoded by <c>tools/ZoneDecode --gas</c>).
    /// </para>
    /// </summary>
    internal const bool CaptureGasTimeline = true;

    /// <summary>
    /// <b>The capture-derived <c>0xcf0100</c> field values, on by default.</b> Independent of
    /// <see cref="CaptureGasTimeline"/> on purpose: one is about WHEN the ring moves, this one is
    /// about what three dwords of the packet contain, and a bisect should be able to blame them
    /// separately. Set to <c>false</c> for the round-18 field values. See
    /// <see cref="CurrentRing"/> for the byte-level diff.
    /// </summary>
    internal const bool CaptureGasWireShape = true;

    /// <summary>
    /// <b>ROUND 28 (r28-gas-map-fix) — BISECT LEVER 3 of 3 for the FLOOR CLOUDS.</b> The value
    /// written into <c>cf 01</c>'s dword 6 while the ring is ADVANCING, in milliseconds.
    /// <c>0</c> (default) means "use <see cref="TickIntervalMs"/>", i.e. the current behaviour and
    /// this server's real cadence. Set it to <c>100</c> to send the capture's advancing value
    /// instead.
    ///
    /// <para>
    /// <b>THE SYMPTOM this exists for.</b> The 2026-08-22 visual analyst proved white-grey ground
    /// fog appearing around the PLAYER at exactly T+270.75 s — the instant the gas is released —
    /// while the server had that player 62 m from the centre of a ring still 4,034 units wide, i.e.
    /// comfortably safe. It is the client's toxic-gas VOLUME
    /// (<c>FUN_14049a110</c> → <c>FUN_141782a20</c>), which is driven entirely by the singleton
    /// fields <c>cf 01</c> writes, so one of those fields is being read differently from how we
    /// write it. <b>We cannot prove which from our own data</b>: the reference implementation's capture has 149
    /// <c>cf 01</c> packets but none through a hold → advance transition with a known player
    /// position, so tonight's admin capture (standing in and out of the gas through one full
    /// advance) is the oracle.
    /// </para>
    /// <para>
    /// <b>The three levers a bisect can pull, all named consts so no rebuild race is needed:</b>
    /// </para>
    /// <list type="number">
    /// <item><see cref="CaptureGasWireShape"/> — the whole advance-form shape (position.w 1.0 +
    /// u32 ms + u32 0) versus the TS schema defaults (w 0.0, float 1000, float 1).</item>
    /// <item><see cref="MovingRingCentre"/> — whether the centre WALKS during a shrink or the
    /// circle shrinks in place. The fog appeared on the tick the walk started.</item>
    /// <item>this const — dword 6, 1000 (our real cadence) versus the capture's 100.</item>
    /// </list>
    /// <para>
    /// <b>The default deliberately does not move.</b> The capture form is what the reference wire carries and
    /// changing it on a guess would trade a proven shape for an unproven one. The boot line
    /// <c>[GAS] floor-fog bisect: …</c> prints all three so the click log always records which form
    /// was live.
    /// </para>
    /// <para>
    /// Not a suspect and not touched: the login weather block (<c>ZoneOnLogin</c>). Its kotk2017
    /// fog fields were flagged as a secondary cause, but it is the byte-frozen login burst and the
    /// reference implementation's z1br weather is MORE foggy than ours — so that waits for the capture too.
    /// </para>
    /// </summary>
    internal const int GasWireAdvanceIntervalMs = 0;

    /// <summary>
    /// <b>The round-18 placeholder table, kept verbatim so the lever has something exact to go
    /// back to.</b> Six phases 2400 → 40, copied value for value from
    /// <c>kotkgasmanager.ts:46-53</c>: 180+120 + 120+90 + 90+75 + 75+60 + 60+45 + 45+30 = 990 s
    /// ≈ 16½ minutes from world entry to the final 40-unit ring.
    ///
    /// <para>
    /// <b>The capture refutes these timings as a description of the live reference server</b>, and
    /// that is worth stating plainly because the provenance line above says "the reference implementation's TS":
    /// the server in <c>game_clean.pcapng</c> IS the reference implementation's, and it was holding rings at radius
    /// 576.900 and 480.375 — neither of which is a row here — and shrinking at 3.86 units/second,
    /// which is not the rate of any row here (this table's rates run 15.0, 11.1, 8.0, 6.7, 5.6,
    /// 3.7 u/s). So the TS file these came from is not the configuration that server runs.
    /// </para>
    /// </summary>
    private static readonly GasPhase[] PlaceholderPhases =
    [
        new(2400f, 180_000, 120_000, 100),
        new(1400f, 120_000, 90_000, 200),
        new(800f, 90_000, 75_000, 400),
        new(400f, 75_000, 60_000, 700),
        new(150f, 60_000, 45_000, 1000),
        new(40f, 45_000, 30_000, 1500),
    ];

    /// <summary>
    /// Ring shrink speed in units per second, <b>measured</b>. The reference emits one
    /// <c>0xcf0100</c> every 100 ms while a phase is advancing, each one carrying a radius exactly
    /// <b>0.38635</b> smaller than the last, over 124 packets of session <c>1119:52748</c> — so
    /// 3.8635 u/s, and the shrink is linear. Confirmed independently: extrapolating that rate and
    /// the ring centre's matching per-tick step from the last advancing sample lands on
    /// <c>(3172.870, 1332.401)</c>, and the centre the next HOLD actually broadcast is
    /// <c>(3172.868, 1332.400)</c>.
    ///
    /// <para>
    /// <b>Measured at radius ~600 only.</b> Applying it to a 4200 → 2400 shrink is an
    /// extrapolation, and the biggest single inference in this table — it is what makes phase 1
    /// take 466 s. See gas_timeline.md §4.
    /// </para>
    /// </summary>
    private const float CaptureShrinkSpeed = 3.8635f;

    /// <summary>
    /// How long a phase holds before it advances, in milliseconds. <b>Bounded, not measured.</b>
    /// The capture proves the ring held radius 576.900 from T+30.3 s (when the shrink into it
    /// finished) to at least T+59.3 s (the last packet before the observer disconnected), so the
    /// hold is <b>at least 29.0 s</b>; and the next ring was already at its target 480.375 by
    /// T+100.5 s, which at <see cref="CaptureShrinkSpeed"/> caps the hold at <b>45.3 s</b>.
    /// 45 s is the top of that window and the only round number in it. See gas_timeline.md §4.
    /// </summary>
    private const int CaptureHoldMs = 45_000;

    /// <summary>
    /// The capture-derived table. <b>Radii and damage are unchanged from
    /// <see cref="PlaceholderPhases"/></b> — the capture caught a match already in progress, so it
    /// never saw the radius ladder start, and nobody in it ever stood in gas (START-HERE §5), so
    /// it carries no damage figure at all. What IS capture-derived is the pair of timings:
    ///
    /// <list type="bullet">
    /// <item><b>hold</b> = <see cref="CaptureHoldMs"/> for every phase. The capture shows one hold
    /// bounded to [29.0, 45.3] s and gives no reason to think phases differ from each other.</item>
    /// <item><b>advance</b> = the phase's radius drop ÷ <see cref="CaptureShrinkSpeed"/>, rounded
    /// to 100 ms (the reference's own advance-tick granularity):
    /// 1800/3.8635 = 465.9 s, 1000 → 258.8 s, 600 → 155.3 s, 400 → 103.5 s, 250 → 64.7 s,
    /// 110 → 28.5 s.</item>
    /// </list>
    ///
    /// <para>
    /// A full run is 6 × 45 s of holding + 1,076.7 s of shrinking = <b>1,346.7 s ≈ 22½ minutes</b>,
    /// against the placeholder table's 990 s. The whole increase is in the shrinks, and it follows
    /// from one measured number applied to radii the capture never saw — which is exactly the part
    /// the NEXT capture should check (gas_timeline.md §6).
    /// </para>
    /// </summary>
    private static readonly GasPhase[] CapturePhases =
    [
        new(2400f, CaptureHoldMs, 465_900, 100),
        new(1400f, CaptureHoldMs, 258_800, 200),
        new(800f, CaptureHoldMs, 155_300, 400),
        new(400f, CaptureHoldMs, 103_500, 700),
        new(150f, CaptureHoldMs, 64_700, 1000),
        new(40f, CaptureHoldMs, 28_500, 1500),
    ];

    /// <summary>
    /// <b>ROUND 28 — the retail Pre-Season 3 ladder</b>, ten waves, built by
    /// <see cref="ZoneGasRetail"/> from the two dated anchors (2:00 reveal, 4:30 first movement),
    /// the capture's PROVEN shrink speed and a GUESSED final radius / match length. Every number in
    /// it is printed at boot with its grade — see <see cref="ZoneGasRetail.BootLadder"/>.
    ///
    /// <para>
    /// It is built here rather than declared here so that the ladder has exactly one home, and so
    /// that the two reference implementation tables above stay verbatim for the off-switch.
    /// </para>
    /// </summary>
    private static readonly GasPhase[] RetailPhases =
    [
        .. ZoneGasRetail.Ladder.Select(
            row => new GasPhase(row.Radius, row.HoldMs, row.AdvanceMs, row.DamagePerTick)),
    ];

    /// <summary>The table in force. See <see cref="ZoneGasRetail.RetailGasTimeline"/> first, then
    /// <see cref="CaptureGasTimeline"/>.</summary>
    private static readonly GasPhase[] Phases =
        ZoneGasRetail.RetailGasTimeline
            ? RetailPhases
            : CaptureGasTimeline ? CapturePhases : PlaceholderPhases;

    /// <summary>Ring state before phase 0 completes its hold: "the whole map is safe".
    /// <c>kotkgasmanager.ts:56</c>.</summary>
    public const float InitialRadius = 4200f;

    /// <summary>
    /// Base seed for the ring centre. The reference re-rolls it per match with
    /// <c>Math.random()</c> (kotkgasmanager.ts:83-84). A live server draws a fresh boot seed and
    /// then derives each match/phase from it; <c>H1Z1_GAS_SEED=&lt;n&gt;</c> replays the sequence.
    /// Offline dumps and self-tests retain the old fixed seed.
    /// </summary>
    internal static readonly int GasSeed =
        ZoneRuntime.ReplayableSeed("H1Z1_GAS_SEED", 20260815);

    // =============================================================================================
    //  ROUND 27 (r27-gas-damage) - WHY THE GAS HAS NEVER HURT ANYBODY.
    //
    //  The 21:01 session (click-visual-report, unlisted defect 12): "From t = 857 to the end
    //  (~57 s) the screen is a solid green-to-blue fill with zero visibility ... health stays at
    //  100 the entire time."
    //
    //  The damage GATE is not broken. GasTick's test is
    //  `if (outside && match.Health > 0 && !ZoneAdmin.IsInvulnerable(session))`, it runs once a
    //  second for every released session, and it is reached: the per-minute [GAS] line beside it
    //  prints in every session. What it prints is the finding:
    //
    //     21:21  [GAS] player 1415 from centre - inside radius 2918, health 10000/10000
    //     21:01  [GAS] player 1990 from centre - inside radius 4135, health 10000/10000
    //     20:44  [GAS] player 2133 from centre - inside radius 4135, health 10000/10000
    //
    //  Across ALL SIX logged sessions there are ZERO "OUTSIDE" lines. The server has never once
    //  judged a player to be in the gas, and it was right every time: the player really was
    //  1,400-2,200 units from the centre of a ring that was still 2,900-4,200 units wide.
    //
    //  Two reasons, and neither is the gate:
    //
    //   1. THE RING NEVER MOVES. The centre is rolled once and the circle shrinks in place. A
    //      player who lands anywhere near that centre is safe for the whole match by construction.
    //      The capture disproves this directly (gas_timeline.md section 4, 149 packets: "the ring
    //      is walking toward the next circle's centre, not shrinking in place", x +0.42 u/s,
    //      z -2.57 u/s). See MovingRingCentre.
    //
    //   2. THE SAME CENTRE EVERY MATCH. GasSeed is a process-wide constant, so every match of
    //      every boot rolls (-263, -1108) - which is what makes (1) reproducible rather than
    //      unlucky. See PerMatchRingCentre.
    //
    //  What is NOT the cause, checked and ruled out this round:
    //   * the ladder. the reference implementation's TS server, run locally (out\refsessions\20260821-193623,
    //     364 cf0100 + 42 cf0200 in 527 s), broadcasts current radius 4200 and safe zone 2400 -
    //     the same ladder rows this server uses.
    //   * the packet shape. Ours is 31 B / 7 f32 with the capture's w=1.0 + u32 ms + u32 0; the reference's TS
    //     server sends the schema defaults (w=0.0, float 1000, float 1) which the 149-packet
    //     capture disproves. Round 20 settled this and it stands.
    //   * DamageModel gates. There are none on this path; ZoneAdmin.IsInvulnerable (/god) is the
    //     only extra clause and it is off by default.
    // =============================================================================================

    /// <summary>
    /// <b>True (default): the ring's centre WALKS toward the next circle while it shrinks</b>,
    /// interpolated on the same <c>t</c> as the radius. False: the round-18..26 behaviour - the
    /// centre is rolled once and every circle is concentric with the first.
    ///
    /// <para>
    /// Capture-proven: <c>out\wave20260820\gas_timeline.md</c> section 4 measures the centre
    /// drifting +0.42 u/s in x and -2.57 u/s in z across 149 <c>cf0100</c> packets while the radius
    /// shrank, and its extrapolation of that drift lands on the next observed hold centre
    /// <b>to three decimal places in both axes</b>. What is OURS rather than measured is where the
    /// next centre is chosen: uniformly inside the annulus that keeps the new circle wholly inside
    /// the old one, which is the standard battle-royale construction and the only one that cannot
    /// strand a player outside a circle they were inside a moment ago.
    /// </para>
    /// </summary>
    internal const bool MovingRingCentre = true;

    /// <summary>
    /// True (default): the ring centre is re-rolled per match (<c>GasSeed + matchNumber</c>).
    /// False: <see cref="GasSeed"/> alone, which is what put the centre at (-263, -1108) in every
    /// one of the six logged click sessions. The boot warning has listed this as a known gap since
    /// round 18 - "(5) The ring CENTRE roll is a fixed seed here, not retail's per-match random".
    /// </summary>
    internal const bool PerMatchRingCentre = true;

    /// <summary>
    /// Tick period. The reference's two managers both run <c>setInterval(..., 1000)</c>
    /// (kotkmatchmanager.ts:234, kotkgasmanager.ts:93).
    ///
    /// <para>
    /// <b>The capture agrees — for a HOLDING ring only.</b> Both holding sessions in
    /// <c>game_clean.pcapng</c> get one <c>0xcf0100</c> a second (measured 0.994-1.017 s apart);
    /// the ADVANCING session gets one every 100 ms. This server ticks the ring from the SOE resend
    /// sweep, which runs at 250 ms, so 10 Hz is not reachable without changing the sweep and is
    /// deliberately not attempted here — see gas_timeline.md §6. The consequence is a shrink the
    /// client sees in 1-second steps instead of 100 ms ones; the ring geometry is identical at
    /// every second boundary either way, because the interpolation is linear in wall time.
    /// </para>
    /// <para>
    /// It is also the value written into <see cref="CurrentRing"/>'s dword 6 when
    /// <see cref="CaptureGasWireShape"/> is on: the capture shows that field carrying exactly the
    /// interval until the next update, in milliseconds.
    /// </para>
    /// </summary>
    private const int TickIntervalMs = 1000;

    /// <summary>
    /// Divides every hold and advance in <see cref="Phases"/>. <b>1.0 by default — the shipped
    /// behaviour is the reference's timings, unscaled.</b>
    ///
    /// <para>
    /// This exists because of an arithmetic fact about the port, not as a tuning knob. The Z2
    /// spawn is 1,417 units from the seeded ring centre and the reference's own centre generator
    /// (kotkgasmanager.ts:83-84) can never place it further than ~1,980 — so a player who stands
    /// still is inside the ring until it shrinks past that, which is <b>T+8½ minutes</b> on the
    /// verbatim table. Verifying "does gas actually hurt" would cost a 9-minute click-test every
    /// time. <c>H1Z1_GAS_SPEED=10</c> makes the same run take under a minute, with the phase
    /// sequence, the interpolation and the damage figures all untouched.
    /// </para>
    /// <para>
    /// It is read once, at first use, and logged at every match start when it is not 1 — a run
    /// whose gas timings are scaled must never be mistaken for a run that is not.
    /// </para>
    /// </summary>
    private static readonly double TimeScale =
        double.TryParse(Environment.GetEnvironmentVariable("H1Z1_GAS_SPEED"), out double scale)
            && scale > 0
                ? scale
                : 1.0;

    /// <summary>Ticks between safe-zone re-broadcasts. <c>kotkgasmanager.ts:198</c>
    /// (<c>tickCount % 15 === 0</c>) — there is no client-side request for the reveal, so a client
    /// that was still loading when a phase was announced only syncs up on this.</summary>
    private const int SafeZoneResendTicks = 15;

    /// <summary>Milliseconds between in-gas toasts for one player. <c>kotkgasmanager.ts:213</c>.</summary>
    private const int HeatWarningThrottleMs = 5000;

    // =============================================================================================
    //  END OF THE TUNABLE BLOCK. Everything below is mechanism.
    // =============================================================================================

    /// <summary>
    /// The GameModeDefinitions trio, <c>{13, 1, 1}</c>, sent as <c>GameMode.Unk16 0xcf1000</c>.
    ///
    /// <para>
    /// <b>These three numbers are the gate the entire BR HUD hangs on</b>, and every one of them is
    /// load-bearing (out/gas_family_subhandlers.c FUN_140494030 + out/gas_singleton_readers.c, as
    /// summarised in the reference's own comment at kotkmatchmanager.ts:350-355):
    /// </para>
    /// <list type="bullet">
    /// <item><c>13</c> → singleton <c>+4</c>: the GameModeDefinitions row id, <c>BR.Z2</c> solo in
    /// the 2017 data.</item>
    /// <item><c>1</c> → <c>+8</c>: GAME_MODE_TYPE_ID, and 1 is BattleRoyale. Every HUD visibility
    /// predicate reads this field — <c>state != 0</c> is the master "in a match" gate
    /// (<c>FUN_140428340</c>), and <c>IsBattleRoyale()</c> tests it for 1. <b>2 is
    /// DeathRace/Ignition</b>, so the old "flip to phase 2 at the drop" idea was refuted: it would
    /// turn the HUD off mid-match.</item>
    /// <item><c>1</c> → <c>+0xc</c>: team size, read as "&gt; 1" together with state == 1.</item>
    /// </list>
    /// </summary>
    private const uint GameModeId = 13, GameModeTypeBattleRoyale = 1, GameModeTeamSize = 1;

    // ---- entry points ---------------------------------------------------------------------------

    /// <summary>
    /// The game-mode trio, sent at ClientIsReady.
    ///
    /// <para>
    /// <b>This is the one thing in this file that does NOT wait for the world-release gate, and the
    /// exception is deliberate and evidenced.</b> HANDOFF.md's round-3 finding (2026-08-14, read
    /// out of the client's own AVM2 bytecode with <c>tools/AbcDump</c>):
    /// <c>HudGameModeWindow.enter()</c> wires the countdown and gas text fields ONLY if
    /// <c>IsBattleRoyale()</c> — i.e. gas singleton <c>+8 == 1</c> — is ALREADY true at the moment
    /// the window loads at INGAME, and <b>an entered window never re-checks</b>. The reference
    /// answers that by putting Unk16 in the TRANSFER BURST itself, before any HUD window loads,
    /// and re-sending at ClientIsReady and on its 1 Hz heal.
    /// </para>
    /// <para>
    /// This server cannot use the transfer burst — <c>ZoneWorldTransfer</c> is another agent's file
    /// this wave — so ClientIsReady is the earliest reachable point, and it is still ahead of the
    /// release gate by the ~10 position updates <see cref="ZoneWorldStream"/> waits out. Law 5 is
    /// about ENTITIES: an entity sent into the loading screen is discarded AND marked spawned, so
    /// it is lost forever. Unk16 is an idempotent three-dword STORE with a 1 Hz heal behind it, so
    /// the worst case of sending it early is that this copy is dropped and the next one lands.
    /// The worst case of sending it late is that the HUD never wires at all — which is the failure
    /// that cost the reference three sessions.
    /// </para>
    /// <para>
    /// Nothing else — no player count, no ring, no toast — goes out before release.
    /// </para>
    /// </summary>
    public static List<byte[]> OnClientIsReady(ZoneSession session)
    {
        byte[] state = GameModeState();

        // ROUND 33: one switch, every send site. See ZoneMatchFlow.NoGameModeStateUnk16.
        List<byte[]> packets = GameModeStatePackets();

        if (!session.Match.GameModeStateLogged)
        {
            session.Match.GameModeStateLogged = true;

            Console.WriteLine(
                $"[zone] {session.Remote}    [MATCH] GameMode.Unk16 {{{GameModeId}, "
                    + $"{GameModeTypeBattleRoyale}, {GameModeTeamSize}}} at ClientIsReady "
                    + $"#{session.ClientIsReadyCount} ({state.Length} bytes, "
                    + $"{(packets.Count == 0 ? "SUPPRESSED — NoGameModeStateUnk16" : "sent")}) "
                    + "— the BR HUD gate. "
                    + "Sent BEFORE the world-release gate on purpose: HudGameModeWindow.enter() "
                    + "only wires its fields if IsBattleRoyale() is already true, and it never "
                    + "re-checks (HANDOFF round 3, 2026-08-14).");
        }

        return packets;
    }

    /// <summary>
    /// This client's world-entry HUD burst, sent once. Called from the top of
    /// <c>ZonePacketHandler.Handle</c> for every inbound gateway packet, and a no-op on all but the
    /// first one past the world-release gate.
    ///
    /// <para>
    /// <b>Still on the inbound path, deliberately.</b> The recurring 1 Hz work moved to
    /// <see cref="OnSweep"/>, but the ENTRY burst did not: it is a per-session event whose trigger
    /// is "this client reached the world", and keeping it here means it fires at exactly the same
    /// moment in exactly the same reply it always did. That is what keeps a solo session's opening
    /// sequence unchanged.
    /// </para>
    /// </summary>
    public static List<byte[]> OnWorldEntry(ZoneSession session)
    {
        // LAW 5. Nothing in here is a state store the client can safely be told about early: the
        // ring, the reveal and the count are all HUD renders, and the reference itself only feeds
        // them to clients that have passed its own release test (releasedClients, which filters on
        // characterReleased for exactly this reason — kotkmatchmanager.ts:269-278).
        if (!session.WorldReleased || session.Match.EntryBurstSent)
        {
            return [];
        }

        return Start(session, DateTime.UtcNow);
    }

    /// <summary>
    /// <b>The real 1 Hz match/gas tick, on a wall clock that does not need anybody to be typing.</b>
    /// Called from <c>SoeServer</c>'s 250 ms resend sweep via its <c>OnSweep</c> hook.
    ///
    /// <para>
    /// <b>Why this had to move off the inbound path.</b> The tick used to ride the client's own
    /// traffic, on the argument that this server has no push channel and a timer's packets would
    /// sit in the output queue until the client next spoke anyway. That argument was true when it
    /// was written and is now false in one important case: the queue is ALSO drained by the resend
    /// sweep, so a packet queued from the sweep goes out on the sweep. The old shape had a real
    /// consequence — a match whose clock only advanced while somebody was moving. Two players, one
    /// idle at a menu, and the idle one's gas simply stopped; every player would experience a
    /// different match length. A match clock that can be paused by not playing is not a match
    /// clock.
    /// </para>
    /// <para>
    /// The sweep is 250 ms and this gates itself to 1 s, so three sweeps in four do nothing beyond
    /// a subtraction.
    /// </para>
    /// </summary>
    public static void OnSweep()
    {
        DateTime now = DateTime.UtcNow;

        // WAVE r21-match-flow. Two clocks ride this sweep before the gas does, and BOTH have to run
        // when the ring is not started — that is the whole point of a lobby.
        //
        //   1. the menu queue (0xa7 heartbeat + the "joining in 10 seconds" offer), which happens
        //      while the player is still in the LoginZone menu with no ring at all;
        //   2. the match phase machine (Idle -> Lobby -> Dropping -> InProgress -> Ended -> Reset),
        //      which is what STARTS the ring, at the drop, instead of at a player's world entry.
        //
        // The old early-return on !ring.Started sat above both of them and would have made a lobby
        // impossible.
        ZoneMatchQueue.OnSweep(now);
        ZoneMatchFlow.Tick(now);

        // ROUND 39 (r39-npc), one line: practice targets — discard what the world sends a dummy
        // that has no socket, and clear a dead one off the ground after its ragdoll has been seen.
        ZonePracticeTarget.OnSweep(now);

        GasRing ring = SharedMatch.Ring;

        if (!ring.Started)
        {
            return;
        }

        if ((now - ring.LastTick).TotalMilliseconds < TickIntervalMs)
        {
            return;
        }

        ring.LastTick = now;
        ring.TickCount++;

        // The ring advances ONCE for the whole server — that is the entire point of this refactor
        // — and then every released client is told about the same ring.
        (bool advancing, bool revealed) = AdvanceRing(ring, now);
        bool parked = ring.PhaseIndex >= Phases.Length;

        if (advancing)
        {
            Console.WriteLine(
                $"[GAS] phase {ring.PhaseIndex + 1}: gas advancing to radius "
                    + $"{Phases[ring.PhaseIndex].Radius:0} over "
                    + $"{Phases[ring.PhaseIndex].AdvanceMs / 1000 / TimeScale:0}s");
        }

        if (revealed)
        {
            Console.WriteLine(
                $"[GAS] safe zone revealed: phase {ring.PhaseIndex + 1}, radius "
                    + $"{Phases[ring.PhaseIndex].Radius:0}");
        }

        // ROUND 23 — the missing in-match banners. Retail's lobby-to-gas HUD is a banner as well as
        // a widget ("Toxic gas will be released in 60 seconds", click-visual-report §4), and this
        // server sent nothing at all between the drop and the first damage. The CHANNEL is
        // capture-proven twice over — the captured reference server sent this exact opcode carrying this
        // exact sentence ("Toxic gas will be released in 10 seconds.", menu_lobby_flow.md) — and
        // the WORDING is the 2017 client's own locale text for BR.SafeZoneAnnounce (11102) and
        // BR.ReleasingGas (11120), resolved on this machine. See ZoneMatchFlow.GasTextAlerts.
        if (ZoneMatchFlow.GasTextAlerts && (revealed || advancing))
        {
            string alert = advancing
                ? "Releasing the toxic gas."
                : "The safe zone has been marked on your map. Toxic gas will be released in "
                    + $"{SecondsToNextAdvance()} seconds.";

            byte[] packet = ZoneMatchFlow.TextAlert(alert);

            foreach (ZoneSession target in (ZoneSession[])[.. PlayerRegistry.Sessions])
            {
                if (target.WorldReleased && target.Match.EntryBurstSent)
                {
                    ZonePacketHandler.PushTo(target, [packet]);
                }
            }

            Console.WriteLine($"[GAS] alert to all: \"{alert}\"");
        }

        // One status line a minute, for the SERVER rather than per player. The ring moves too
        // slowly for a per-second line to be anything but noise.
        if (ring.TickCount % 60 == 0 && !parked)
        {
            Console.WriteLine(
                $"[GAS] phase {Math.Min(ring.PhaseIndex + 1, Phases.Length)}/{Phases.Length} "
                    + $"{ring.PhaseState.ToString().ToLowerInvariant()}, radius "
                    + $"{ring.CurrentRadius:0}, centre ({ring.CenterX:0}, {ring.CenterZ:0}), "
                    + $"{PlayerRegistry.Count} player(s)"
                    // ROUND 28: this line is the one the 2026-08-22 click-test was read off
                    // ("[GAS] phase 1/10 hold, radius 4200" at the drop), so it now says what is
                    // actually on the WIRE, not just what the ring is holding internally.
                    + (ring.GasMoving
                        ? string.Empty
                        : " — NOT on the map yet: cf 01 carries radius 0 until the gas moves"));
        }

        // Snapshot: a send cannot retire a session today, but the registry must not be mutated
        // underneath the walk if one ever can.
        foreach (ZoneSession session in (ZoneSession[])[.. PlayerRegistry.Sessions])
        {
            if (!session.WorldReleased || !session.Match.EntryBurstSent)
            {
                continue;
            }

            List<byte[]> packets = TickFor(session, ring, now, revealed, parked);

            if (packets.Count > 0)
            {
                ZonePacketHandler.PushTo(session, packets);
            }
        }
    }

    /// <summary>
    /// One second of match and gas, as ONE client sees it. Everything shared has already been
    /// advanced by <see cref="OnSweep"/>; what is left is this client's HUD heal and this player's
    /// own relationship to the ring.
    /// </summary>
    private static List<byte[]> TickFor(
        ZoneSession session, GasRing ring, DateTime now, bool revealed, bool parked)
    {
        MatchState match = session.Match;
        var packets = new List<byte[]>();

        // --- match HUD heal (kotkmatchmanager.ts tickLive:576-588) --------------------------------
        //
        // The trio, every second. Nothing else re-sends it during a live match, and the client's
        // own "ClientLoading" reset (FUN_140491fc0) blanks the GameMode.* observables — so a
        // one-shot send can be lost to any late load. Idempotent client-side.
        packets.AddRange(GameModeStatePackets());

        // ROUND 23. This used to be `packets.Add(ClearCountdownLabel())` — the label-0 "clear" —
        // and it is the single line that froze the green widget on "Starting game ..." for the
        // whole of the 2026-08-20 21:16 session. The client's formatter gates on `label > 0` and
        // its ActionScript handler early-returns on an empty message, so once a second we were
        // sending the one packet that CANNOT change what the widget says. See
        // ClearCountdownLabelPacket's remarks for the two decompiles.
        //
        // What goes out instead is the truth about this phase, which after the drop is the gas
        // clock — exactly what retail puts in the same widget ("Revealing safe zone in 03",
        // "Gas advances in 36", "Gas is spreading 21"). ZoneMatchFlow owns the whole widget now,
        // in every phase, so there is one writer rather than two disagreeing ones.
        packets.Add(ZoneMatchFlow.CountdownPacket(now));

        // --- the player count (kotkmatchmanager.ts:384 lobby cadence) ------------------------------
        //
        // CADENCE DEVIATION, and it is the lobby's fault. The reference's LIVE tick sends this on
        // CHANGE only (kotkmatchmanager.ts:621) — it can afford to, because by the time a player is
        // in-world the LOBBY has already fed them one PlayersRemaining per second for the whole
        // countdown. With no lobby there is no such feed, so the lobby's per-tick send is the thing
        // to keep: it is the cadence the client has actually been tested against, it is idempotent
        // (a count store), and it heals a HUD window that entered late. The log line still fires on
        // change only, so the console does not fill with "1 remaining" once a second.
        int players = PlayersRemainingCount();
        packets.Add(PlayersRemaining(players));

        if (players != match.LastPlayersRemaining)
        {
            match.LastPlayersRemaining = players;
            Console.WriteLine($"[zone] {session.Remote}    [MATCH] {players} remaining");
        }

        packets.AddRange(GasTick(session, match, ring, now, revealed, parked));

        return packets;
    }

    /// <summary>
    /// The world-entry burst: the reference's <c>beginDrop</c> + <c>kotkGasManager.start</c>,
    /// minus everything that belongs to the drop itself.
    /// </summary>
    private static List<byte[]> Start(ZoneSession session, DateTime now)
    {
        MatchState match = session.Match;

        // WAVE r21-match-flow. The ring is NO LONGER anchored here. This used to call
        // SharedMatch.EnsureStarted, and the class remarks beside it said exactly what to do when a
        // lobby existed: "when a lobby exists, this call MOVES — it belongs at the end of the
        // countdown, driven by the match manager, not by whoever happens to load first." It has
        // moved, to ZoneMatchFlow.BeginDrop. What happens here now is enrolment: this arrival opens
        // a lobby, joins one, or walks in on a running match and is told so.
        List<byte[]> flowPackets = ZoneMatchFlow.OnPlayerEntered(session, now);

        GasRing ring = SharedMatch.Ring;

        match.EntryBurstSent = true;
        match.LastWarned = default;
        match.Health = FullHealth;

        // LastPlayersRemaining is deliberately left at -1: the first 1 Hz tick then logs the
        // "[MATCH] N remaining" line, which is the grep target for "did the counter reach the
        // client" and is worth having on a line of its own rather than only inside this burst.
        int players = PlayersRemainingCount();

        List<byte[]> packets =
        [
            // Re-affirmed at the start of the match for a client whose ClientIsReady copy landed
            // mid-load — the reference does the same at its drop (kotkmatchmanager.ts:466-472).
            .. GameModeStatePackets(),

            // ROUND 23: was ClearCountdownLabel(). A player walking into the world gets the label
            // for whatever phase the server is actually in, never the label-0 no-op.
            ZoneMatchFlow.CountdownPacket(now),

            PlayersRemaining(players),
        ];

        // ROUND 24 — a player who walks in on a match that has ALREADY dropped never passes through
        // ZoneMatchFlow.DropClient, so this is the only place their client can be told the match
        // has begun. One packet, once, and only when it is true: in Idle/Lobby the match has not
        // started and sending it would make the UI tear its match bindings down mid-lobby (see
        // ZoneMatchFlow.StartMatchOnce for what one EVENT_START_MATCH costs).
        if (SharedMatch.Phase is MatchPhase.Dropping or MatchPhase.InProgress)
        {
            packets.AddRange(ZoneMatchFlow.StartMatchOnceFor(session));

            // ROUND 33 — the reference's match-start tail. StartMatch and PlayersRemaining are already in this
            // list above, so appending here reproduces the reference's cf 16 -> cf 09 -> cf 15 order.
            packets.AddRange(ZoneMatchFlow.InMatchStateFor(session));
        }

        // The ring only exists once the match has DROPPED. Sending a safe zone and a current ring
        // to a player standing in the pregame staging compound would draw a circle on the map for a
        // gas cloud that has not been rolled yet — and, worse, the ring packets carry the phase-0
        // radius, which is the whole map, so it would look like a bug that fixed itself at the drop.
        if (ring.Started
            && SharedMatch.Phase is MatchPhase.Dropping or MatchPhase.InProgress or MatchPhase.Ended)
        {
            // ROUND 28: no green circle before retail's 2:00 reveal - see GasRing.SafeZoneShown.
            // The ring (the fog mask) still goes out from the first frame; it is the map's TARGET
            // circle that retail withholds.
            if (ring.SafeZoneShown)
            {
                packets.Add(SafeZone(ring));
            }

            packets.AddRange(RingIfVisible(ring));
        }

        packets.AddRange(flowPackets);

        // Byte counts on the line, per law 10: a mid-packet desync on 1087 is SILENT, so the
        // sizes are the only thing a wire capture can be checked against afterwards. Expected:
        // Unk16 15, Unk15 19, PlayersRemaining 7, safe zone 26, current ring 31 = 98 bytes,
        // plus StartMatch 7 for a late arrival into a live match (round 24).
        // ROUND 24 — say "badge HIDDEN" rather than printing the sentinel as if it were a count.
        // Round 23's version of this line read "match live, 255 remaining" and is quoted verbatim
        // in the click-log report as evidence for a bug that was really in the VALUE, not the count.
        string remaining = players == PlayerCountHidden
            ? $"badge HIDDEN ({PlayerCountHidden} on the wire, ff ff ff ff)"
            : $"{players} remaining";

        Console.WriteLine(
            $"[zone] {session.Remote}    [MATCH] world entry — match live, {remaining}. "
                + $"{packets.Count} packets / {packets.Sum(p => p.Length)} bytes "
                + $"({string.Join(", ", packets.Select(p => $"0x{p[0]:x2}{p[2]:x2}{p[1]:x2}={p.Length}B"))})");

        return packets;
    }

    /// <summary>The one-off line announcing that the shared phase clock has been anchored. On
    /// <see cref="ZoneMatch"/> rather than <see cref="SharedMatch"/> because every constant it
    /// quotes lives here.</summary>
    internal static void LogMatchStarted(string anchoredBy)
    {
        GasRing ring = SharedMatch.Ring;

        Console.WriteLine(
            $"[GAS] started: centre ({ring.CenterX:0}, {ring.CenterZ:0}), {Phases.Length} phases, "
                + $"radius {InitialRadius:0} -> {Phases[^1].Radius:0}, first advance in "
                + $"{Phases[0].HoldMs / 1000 / TimeScale:0}s. ONE CLOCK FOR THE WHOLE SERVER, "
                + $"anchored at {anchoredBy} — the DROP, the way the reference does it "
                + "(kotkmatchmanager.ts:482, \"the pregame lobby is a staging area, nobody should "
                + "be melting in it\"). Before wave r21-match-flow this anchored at the first "
                + "player's world entry, because there was no lobby to anchor to. "
                + $"Ring seed {GasSeed + (PerMatchRingCentre ? ring.MatchNumber : 0)} "
                + $"(base {GasSeed}; H1Z1_GAS_SEED={GasSeed} replays this sequence)."
                + (TimeScale == 1.0
                    ? ""
                    : $"  ⚠ H1Z1_GAS_SPEED={TimeScale} — every hold and advance is divided by "
                        + "that; these timings are NOT the reference's."));
    }

    // ---- gas ------------------------------------------------------------------------------------

    /// <summary>
    /// Moves the ring clock on by one tick, and nothing else. Pure state arithmetic — no session,
    /// no packets, no logging — so <see cref="Dump"/> can run a whole 16-minute match through it
    /// against a fake clock in a few milliseconds. Port of the phase machine in
    /// <c>KotkGasManager.tick</c> (kotkgasmanager.ts:163-190).
    /// </summary>
    /// <returns><c>Advancing</c> = this tick started a phase's shrink; <c>Revealed</c> = this tick
    /// completed one and moved into the NEXT phase's hold, which is when the reference announces
    /// the new safe zone.</returns>
    /// <summary>Plain 2D distance, for the gas lines that have to quote one.</summary>
    internal static double Distance(float ax, float az, float bx, float bz)
    {
        double dx = ax - bx;
        double dz = az - bz;
        return Math.Sqrt((dx * dx) + (dz * dz));
    }

    /// <summary>
    /// Where the ring is walking to for <paramref name="phase"/>: a point drawn uniformly from the
    /// disc of radius <c>(currentRadius - phase.Radius)</c> around the CURRENT centre, so the new
    /// circle is wholly inside the old one.
    ///
    /// <para>
    /// Containment is the one property that matters and it is not decoration: without it the walk
    /// could put a player who was safely inside the old circle outside the new one INSTANTLY,
    /// rather than giving them the advance to run. Every battle royale builds the next circle this
    /// way; the capture is consistent with it (the observed walk of 96.5 units of radius came with
    /// a centre move of about 41 units, well inside the bound) but does not prove it, and this
    /// remark is the disclosure.
    /// </para>
    /// <para>
    /// Seeded from the match number, the phase index and <see cref="GasSeed"/>, so a session is
    /// reproducible from its log and two servers on the same seed roll the same match.
    /// </para>
    /// </summary>
    private static (float X, float Z) NextCentre(GasRing match, GasPhase phase)
    {
        // Both positions of the lever leave one branch dead. Suppressed at both, the way
        // ZoneItemDefinitions and ZoneStagingCompound do it: this project builds warning-clean and
        // a bisect that flips a const must not have to decide whether a new warning means anything.
#pragma warning disable CS0162
        if (!MovingRingCentre)
        {
            return (match.CenterX, match.CenterZ);
        }
#pragma warning restore CS0162

        float slack = MathF.Max(0f, match.CurrentRadius - phase.Radius);

        var random = new Random(
            GasSeed + (match.MatchNumber * 1_000) + match.PhaseIndex
                + (PerMatchRingCentre ? 0 : -match.MatchNumber * 1_000));

        double angle = random.NextDouble() * 2.0 * Math.PI;

        // sqrt for a uniform draw over the AREA of the disc rather than over its radius, which
        // would bunch every centre near the old one and make the walk cosmetic.
        double reach = Math.Sqrt(random.NextDouble()) * slack;

        return (
            match.CenterX + (float)(Math.Cos(angle) * reach),
            match.CenterZ + (float)(Math.Sin(angle) * reach));
    }

    /// <summary>
    /// <b>ROUND 28 (r28-gas-map-fix): chooses where THIS phase's shrink is walking to, at the
    /// moment its hold begins</b> — which is the moment its circle is revealed, and therefore the
    /// earliest moment <see cref="SafeZone"/> can draw the circle in the right place.
    ///
    /// <para>
    /// The value is identical to what the old Hold → Advance roll produced:
    /// <see cref="NextCentre"/> is seeded on <c>(GasSeed, matchNumber, phaseIndex)</c> and its only
    /// live input is <c>CurrentRadius</c>, which a hold never changes. So this moves WHEN the
    /// destination is known, not WHERE it is. See
    /// <see cref="ZoneGasRetail.RetailSafeZoneAtDestination"/>.
    /// </para>
    /// </summary>
    private static void PickDestination(GasRing match)
    {
        if (match.PhaseIndex < 0 || match.PhaseIndex >= Phases.Length)
        {
            return;
        }

        (match.TargetCenterX, match.TargetCenterZ) = NextCentre(match, Phases[match.PhaseIndex]);
    }

    private static (bool Advancing, bool Revealed) AdvanceRing(GasRing match, DateTime now)
    {
        // ROUND 28 (found by r28-retail-endgame): the park path sets PhaseIndex = Phases.Length,
        // and the very next sweep used to index Phases[] with it. The IndexOutOfRangeException
        // escaped SweepResendsAsync and silently killed the 250 ms sweep for the whole process.
        if (match.PhaseIndex >= Phases.Length) { return (false, false); }

        GasPhase phase = Phases[match.PhaseIndex];
        double elapsed = (now - match.PhaseStateStart).TotalMilliseconds;

        if (match.PhaseState == GasRing.GasPhaseState.Hold)
        {
            // ---- ROUND 28: THE 2:00 REVEAL ------------------------------------------------
            //
            // Retail's first safe zone is revealed 2:00 after the match starts, two and a half
            // minutes BEFORE the gas first moves at 4:30. Those are two separate events on one
            // hold, and the phase machine only had a name for the second — so this is the first:
            // the tick that opens the gate reports Revealed, which is what makes GasTick broadcast
            // the cf 02 and OnSweep raise the "safe zone has been marked" alert.
            //
            // Only phase 0 can be un-shown, and only with the retail timeline on: every later
            // phase's circle IS its reveal, and with the timeline off EnsureStarted sets the flag
            // true at the anchor so nothing on this path can fire.
            if (!match.SafeZoneShown)
            {
                if (elapsed < ZoneGasRetail.RevealSeconds * 1000.0 / TimeScale)
                {
                    return (false, false);
                }

                match.SafeZoneShown = true;

                // ROUND 28 (r28-gas-map-fix). The circle being revealed is the one the gas is
                // going to close to, so its destination has to exist BEFORE it is drawn.
#pragma warning disable CS0162
                if (ZoneGasRetail.RetailSafeZoneAtDestination)
                {
                    PickDestination(match);
                }
#pragma warning restore CS0162

                Console.WriteLine(
                    $"[GAS] safe zone REVEALED at T+{elapsed / 1000:0}s (retail 2:00): radius "
                        + $"{phase.Radius:0} at ({match.TargetCenterX:0}, "
                        + $"{match.TargetCenterZ:0})"
                        // ROUND 28 (r28-gas-map-fix): this used to print the ring's CURRENT centre,
                        // which is where the gas IS, not where the circle is - the same confusion
                        // the cf 02 packet itself had.
                        + (ZoneGasRetail.RetailSafeZoneAtDestination
                            ? $" - the DESTINATION of the coming shrink; the gas is at "
                                + $"({match.CenterX:0}, {match.CenterZ:0}) and will walk "
                                + $"{Distance(match.CenterX, match.CenterZ, match.TargetCenterX, match.TargetCenterZ):0} m to it"
                            : " (RetailSafeZoneAtDestination OFF - drawn at the ring's current "
                                + "centre)")
                        + $". The gas itself does not move until T+"
                        + $"{phase.HoldMs / 1000 / TimeScale:0}s (retail 4:30).");

                return (false, true);
            }

            if (elapsed < phase.HoldMs / TimeScale)
            {
                return (false, false);
            }

            match.PhaseState = GasRing.GasPhaseState.Advance;
            match.PhaseStateStart = now;
            match.RadiusAtAdvanceStart = match.CurrentRadius;

            // ---- ROUND 28 (r28-gas-map-fix): THE MOMENT THE GAS GOES ON THE MAP ---------------
            //
            // This line is the whole of the 2026-08-22 click-test fix. Every earlier tick has been
            // sending a cf 01 with radius 0 (a clean map, no fog mask, no world volume, no damage);
            // from this tick on CurrentRing writes the real radius and the gas is visible, shrinking
            // and lethal. On phases 2..10 it is already true and this is a no-op.
            bool firstMovement = !match.GasMoving;
            match.GasMoving = true;

            if (firstMovement)
            {
                Console.WriteLine(
                    $"[GAS] the gas STARTS MOVING at T+{elapsed / 1000:0}s (retail 4:30) — this is "
                        + $"the first frame it is on the map: radius {match.CurrentRadius:0} "
                        + $"closing to {phase.Radius:0}. Every cf 01 before now carried radius 0 "
                        + "(RetailGasHiddenUntilMove).");
            }

            // ROUND 27 - choose where this advance is walking TO. See MovingRingCentre.
            // ROUND 28 (r28-gas-map-fix): with RetailSafeZoneAtDestination on, that choice was
            // already made when this phase's hold began, and the green circle has been showing it
            // ever since - so re-rolling here would move the gas away from the circle the player
            // has spent the hold running to. The roll is deterministic, so the two produce the
            // same point; this branch exists so the OFF position is the 40118d9 code path exactly.
            match.CenterAtAdvanceStartX = match.CenterX;
            match.CenterAtAdvanceStartZ = match.CenterZ;

#pragma warning disable CS0162
            if (!ZoneGasRetail.RetailSafeZoneAtDestination)
            {
                (match.TargetCenterX, match.TargetCenterZ) = NextCentre(match, phase);
            }
#pragma warning restore CS0162

            Console.WriteLine(
                $"[GAS] phase {match.PhaseIndex + 1} centre walks ({match.CenterX:0}, "
                    + $"{match.CenterZ:0}) -> ({match.TargetCenterX:0}, {match.TargetCenterZ:0}) "
                    + $"({Distance(match.CenterX, match.CenterZ, match.TargetCenterX, match.TargetCenterZ):0} m) "
                    + $"while the radius goes {match.RadiusAtAdvanceStart:0} -> {phase.Radius:0}"
                    + (MovingRingCentre ? string.Empty : "  (MovingRingCentre OFF - it will not)"));

            return (true, false);
        }

        float t = (float)Math.Min(elapsed / (phase.AdvanceMs / TimeScale), 1.0);
        match.CurrentRadius =
            match.RadiusAtAdvanceStart + ((phase.Radius - match.RadiusAtAdvanceStart) * t);

        // The walk, on the SAME t as the radius - which is what the capture's extrapolation
        // assumes when it predicts the next hold centre from the drift rate and lands on it to
        // three decimals (gas_timeline.md section 4.1).
#pragma warning disable CS0162
        if (MovingRingCentre)
        {
            match.CenterX = match.CenterAtAdvanceStartX
                + ((match.TargetCenterX - match.CenterAtAdvanceStartX) * t);
            match.CenterZ = match.CenterAtAdvanceStartZ
                + ((match.TargetCenterZ - match.CenterAtAdvanceStartZ) * t);
        }
#pragma warning restore CS0162

        if (t < 1f)
        {
            return (false, false);
        }

        match.PhaseState = GasRing.GasPhaseState.Hold;
        match.PhaseStateStart = now;

        if (match.PhaseIndex < Phases.Length - 1)
        {
            match.PhaseIndex++;

            // A completed advance IS the next circle's reveal - there is no delay between waves,
            // only before the first one.
            match.SafeZoneShown = true;

            // ROUND 28 (r28-gas-map-fix): and the circle that is revealed is the DESTINATION of
            // the shrink that is about to be held for, so it is chosen here rather than when the
            // shrink starts. See PickDestination.
#pragma warning disable CS0162
            if (ZoneGasRetail.RetailSafeZoneAtDestination)
            {
                PickDestination(match);
            }
#pragma warning restore CS0162

            return (false, true);
        }

        // Parked. See the guard at the top of GasTick.
        match.PhaseIndex = Phases.Length;
        return (false, false);
    }

    /// <summary>
    /// <b><c>--selftest-match</c> only.</b> Drives the ring one tick on a SYNTHETIC clock.
    ///
    /// <para>
    /// The gas clock normally rides <see cref="OnSweep"/>, which reads <c>DateTime.UtcNow</c>, so
    /// an offline self-test that jumps its own <c>now</c> forward a minute at a time could observe
    /// that the ring had been ANCHORED but never that it MOVED. That left "gas runs after the drop"
    /// — a round-23 deliverable and the thing the 21:16 session had no HUD for — provable only by
    /// waiting out a real 45-second hold on a live server. This is the same
    /// <see cref="AdvanceRing"/> the sweep calls, with the clock passed in.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>How long a player standing <paramref name="distance"/> from the ring centre has before
    /// the gas can touch them</b>, in seconds of wall clock, or <c>null</c> if no remaining phase
    /// ever shrinks below that distance.
    ///
    /// <para>
    /// This exists because "the gas does no damage" was reported three rounds running and was
    /// never a defect anyone could check: the server printed the radius and the distance on
    /// separate lines a minute apart and left the arithmetic to the reader. It IS the arithmetic -
    /// walk the remaining phases, add each one's remaining hold and advance, stop at the first
    /// whose target radius is under the player's distance.
    /// </para>
    /// <para>
    /// It assumes the centre stays where it is, so with <see cref="MovingRingCentre"/> on it is an
    /// UPPER bound: a walking centre can only reach a player sooner. Said on the line.
    /// </para>
    /// </summary>
    internal static double? SecondsUntilGasReaches(GasRing ring, double distance, DateTime now)
    {
        if (!ring.Started || ring.PhaseIndex >= Phases.Length)
        {
            return null;
        }

        // ROUND 28 - UNITS BUG, found by putting this line in front of a player.
        //
        // Round 27 wrote `elapsed` and both phase legs in MILLISECONDS and returned the sum as
        // SECONDS, so every answer was 1,000x too big: /gas told a player standing 1,537 m out
        // that they were "safe for 991,328 more seconds" - eleven and a half days. It was only
        // ever printed inside the once-a-minute [GAS] log line, where nobody had reason to check
        // the magnitude; the round-28 /gas line says it to the player's face. Everything below is
        // in seconds now.
        double seconds = 0;
        double elapsed = (now - ring.PhaseStateStart).TotalSeconds;
        double radius = ring.CurrentRadius;

        for (int i = Math.Max(0, ring.PhaseIndex); i < Phases.Length; i++)
        {
            GasPhase phase = Phases[i];
            double hold = phase.HoldMs / TimeScale / 1000.0;
            double advance = phase.AdvanceMs / TimeScale / 1000.0;

            bool advancingNow =
                i == ring.PhaseIndex && ring.PhaseState == GasRing.GasPhaseState.Advance;

            if (!advancingNow)
            {
                seconds += Math.Max(0, hold - (i == ring.PhaseIndex ? elapsed : 0));
            }

            // Inside this advance the radius falls linearly from `radius` to phase.Radius.
            if (phase.Radius < distance)
            {
                double from = radius;
                double span = from - phase.Radius;
                double done = advancingNow ? Math.Min(1.0, elapsed / advance) : 0;
                double already = from - (span * done);

                if (already <= distance)
                {
                    return seconds;
                }

                double fraction = span <= 0 ? 1.0 : (already - distance) / span;
                return seconds + (advance * fraction);
            }

            seconds += advancingNow ? Math.Max(0, advance - elapsed) : advance;
            radius = phase.Radius;
        }

        return null;
    }

    /// <summary>One human sentence about a player's relationship to the ring, for the per-minute
    /// gas line and for <c>/matchstatus</c>.</summary>
    internal static string GasOutlook(GasRing ring, double distance, DateTime now)
    {
        if (distance > ring.CurrentRadius)
        {
            return $"IN THE GAS - taking {DamagePerTickNow(ring)} per second"
                + (ZoneGasRetail.RetailGasDamage
                    ? $" ({ZoneGasRetail.DamagePercentPerSecond[Math.Clamp(ring.PhaseIndex, 0, ZoneGasRetail.DamagePercentPerSecond.Length - 1)]:0.0} "
                        + "%/s of max health, doubling at 100 toxicity)"
                    : string.Empty);
        }

        double? reaches = SecondsUntilGasReaches(ring, distance, now);

        if (reaches is not { } sec)
        {
            return "SAFE FOR THE WHOLE MATCH standing here - no remaining phase shrinks below "
                + $"{distance:0} m"
                + (MovingRingCentre ? ", though the centre walks and this ignores that" : string.Empty);
        }

        return $"safe for {sec:0} more second(s) standing still"
            + (MovingRingCentre ? " (UPPER bound - the centre walks toward you or away)" : string.Empty);
    }

    /// <summary>The damage one tick outside the ring costs right now, at zero toxicity.</summary>
    internal static int DamagePerTickNow(GasRing ring) => DamagePerTickNow(ring, 0f);

    /// <summary>
    /// The damage one tick outside the ring costs right now for a body at
    /// <paramref name="toxicity"/>. <b>ROUND 28</b>: with
    /// <see cref="ZoneGasRetail.RetailGasDamage"/> on this is the retail percentage-of-max-health
    /// table (S42) rather than the reference implementation's flat per-tick column, and it jumps at 100 toxicity.
    /// </summary>
    internal static int DamagePerTickNow(GasRing ring, float toxicity)
    {
        int wave = Math.Min(Math.Max(0, ring.PhaseIndex), Phases.Length - 1);

        return ZoneGasRetail.RetailGasDamage
            ? ZoneGasRetail.DamageUnits(wave, toxicity, FullHealth)
            : Phases[wave].DamagePerTick;
    }

    /// <summary>
    /// <b><c>--selftest-match</c> only.</b> Runs ONE player's gas tick against the live ring on a
    /// synthetic clock and hands back the packets it would have sent.
    ///
    /// <para>
    /// It goes through the real <see cref="GasTick"/> - the same function <see cref="OnSweep"/>
    /// calls - rather than re-implementing the distance test, because the question round 27 has to
    /// answer is "does THAT code hurt somebody standing in the gas", and a test that recomputed the
    /// gate would answer a different one.
    /// </para>
    /// </summary>
    internal static List<byte[]> SelfTestGasTickFor(ZoneSession session, DateTime now) =>
        GasTick(session, session.Match, SharedMatch.Ring, now, revealed: false, parked: false);

    /// <summary><b><c>--selftest-match</c> only.</b> The live ring, so a test can drive it.</summary>
    internal static GasRing SelfTestRing => SharedMatch.Ring;

    /// <summary><b><c>--selftest-match</c> only.</b> The phase table in force, as
    /// (radius, holdMs, advanceMs, damagePerTick) rows - so a test can assert the ANCHORS without
    /// GasPhase leaving this file.</summary>
    internal static (float Radius, int HoldMs, int AdvanceMs, int DamagePerTick)[] SelfTestPhases =>
        [.. Phases.Select(p => (p.Radius, p.HoldMs, p.AdvanceMs, p.DamagePerTick))];

    internal static (bool Advancing, bool Revealed) SelfTestAdvanceRing(DateTime now)
    {
        SharedMatch.Ring.TickCount++;
        return AdvanceRing(SharedMatch.Ring, now);
    }

    /// <summary>
    /// <b><c>--selftest-match</c> only (ROUND 28, r28-gas-map-fix).</b> Would the gas charge a
    /// player standing <paramref name="distance"/> from the ring centre RIGHT NOW? This is the
    /// exact expression <see cref="GasTick"/> computes into its <c>outside</c> local, exported so
    /// a test can assert the half of the fix that is not on the wire: while the client is being
    /// told radius 0 (and therefore computes <c>isInGas == false</c>, C5), the server must not be
    /// able to hurt anybody either.
    /// </summary>
    internal static bool SelfTestGasCouldDamage(double distance) =>
        SharedMatch.Ring.GasMoving && distance > SharedMatch.Ring.CurrentRadius;

    /// <summary>
    /// One second of the gas ring. Port of <c>KotkGasManager.tick</c> (kotkgasmanager.ts:158-220).
    /// </summary>
    /// <param name="revealed">Whether the SHARED tick that has already run started a new phase's
    /// hold. Passed in rather than recomputed: the ring advances once for the server, and a
    /// per-session re-evaluation would announce the reveal to whichever session happened to tick
    /// first and to nobody else.</param>
    /// <param name="parked">Whether the final phase has completed — see the guard below.</param>
    private static List<byte[]> GasTick(
        ZoneSession session,
        MatchState match,
        GasRing ring,
        DateTime now,
        bool revealed,
        bool parked)
    {
        // The reference's own top-of-tick guard (kotkgasmanager.ts:159). Once the final phase's
        // advance completes, phaseIndex is set to PHASES.length ("parked") and THIS LINE stops the
        // whole tick: no more ring sends, and no more damage.
        //
        // ⚠️ The reference's comment one line above that assignment says "parked: damage keeps
        // ticking, ring stays" — its CODE does not do that, and this is a verbatim port of the
        // code, not of the comment. Worth knowing before anyone reports "gas stopped hurting after
        // ~16 minutes" as a port defect: the reference does exactly the same thing.
        if (parked)
        {
            return [];
        }

        var packets = new List<byte[]>();

        // A new phase announces its safe zone the moment it starts holding — that is the circle the
        // player is being asked to run to (kotkgasmanager.ts:183, announceSafeZone).
        if (revealed)
        {
            packets.Add(SafeZone(ring));
        }
        else if (ring.SafeZoneShown && ring.TickCount % SafeZoneResendTicks == 0)
        {
            // The 15 s re-broadcast. There is no client-side request for the reveal, so this is the
            // only thing that heals a copy lost to a loading screen (kotkgasmanager.ts:196-198).
            //
            // ROUND 28: gated on SafeZoneShown, because before retail's 2:00 reveal there is no
            // circle to re-send and a cf 02 would draw one early. With the retail timeline off the
            // flag is true from the anchor, so this reads exactly as it did.
            packets.Add(SafeZone(ring));
        }

        packets.AddRange(RingIfVisible(ring));

        // --- damage ----------------------------------------------------------------------------
        //
        // This half is irreducibly per player: where THIS body is standing relative to the one
        // shared ring, and how much health it has left.
        int wave = Math.Min(Math.Max(0, ring.PhaseIndex), Phases.Length - 1);

        float dx = session.PlayerX - ring.CenterX;
        float dz = session.PlayerZ - ring.CenterZ;
        double distance = Math.Sqrt((dx * dx) + (dz * dz));

        // ROUND 28 (r28-gas-map-fix). `ring.GasMoving` is the SERVER's copy of the client's
        // `isInGas = radius > 0 && dist > radius` (C5): while the wire radius is 0 no client can
        // ever be in the gas, so the server must not be able to hurt anybody either. That is not
        // theoretical — InitialRadius is 4200 while the Z2 corners sit up to ~6,090 units from a
        // non-central ring centre, so without this gate a player in one corner could be burned by
        // a ring their own client is not drawing. With RetailGasHiddenUntilMove OFF the flag is
        // true from the anchor and this reads exactly as 40118d9 did.
        bool outside = ring.GasMoving && distance > ring.CurrentRadius;

        // ROUND-22 DEV-CONSOLE HOOK (one clause + this comment). /god also stops the gas, which is
        // the whole point of it during a match-flow test: you can stand in the ring and watch it
        // shrink without melting.
        if (outside && match.Health > 0 && !ZoneAdmin.IsInvulnerable(session))
        {
            // ROUND 28 - TOXICITY. "Every 1 second you're in the gas, you gain 1 Toxicity. At 100
            // Toxicity your character will begin to take DOUBLE damage from all gas sources."
            // (S42.) Gained BEFORE the tick is charged, so the 100th second in the gas is the
            // first one billed at the doubled rate - "begin to take" reads as inclusive.
            if (ZoneGasRetail.RetailGasDamage)
            {
                match.Toxicity = MathF.Min(
                    ZoneGasRetail.ToxicityMax,
                    match.Toxicity + ZoneGasRetail.ToxicityPerSecond);
            }

            int damage = ZoneGasRetail.RetailGasDamage
                ? ZoneGasRetail.DamageUnits(wave, match.Toxicity, FullHealth)
                : Phases[wave].DamagePerTick;

            packets.AddRange(Damage(session, match, damage, distance, ring.CurrentRadius, now));
        }
        else
        {
            // The reference clears the throttle the moment the player is back inside, so stepping
            // out again toasts immediately (kotkgasmanager.ts:217).
            match.LastWarned = default;

            // ROUND 28 - the decay. GUESS: no source of any grade states a rate, or even that
            // toxicity decays at all. See ZoneGasRetail.ToxicityDecayPerSecond.
            if (ZoneGasRetail.RetailGasDamage && match.Toxicity > 0f)
            {
                match.Toxicity = MathF.Max(
                    0f, match.Toxicity - ZoneGasRetail.ToxicityDecayPerSecond);
            }
        }

        // One line a minute PER PLAYER, about that player's own relationship to the ring. The
        // ring's own state is logged once per minute by OnSweep rather than once per minute per
        // player — at 50 players that difference is 50 lines a minute against 2,500.
        if (ring.TickCount % 60 == 0)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [GAS] player {distance:0} from centre ("
                    + $"{ring.CenterX:0}, {ring.CenterZ:0}) — "
                    + $"{(outside ? "OUTSIDE" : "inside")} radius {ring.CurrentRadius:0}, "
                    + $"health {match.Health}/{FullHealth}, toxicity "
                    + $"{match.Toxicity:0}/{ZoneGasRetail.ToxicityMax:0} — "
                    + GasOutlook(ring, distance, now));
        }

        return packets;
    }

    /// <summary>
    /// Applies one tick of gas damage. Amounts and cadence are the reference's, verbatim: one hit
    /// per 1 s tick at the CURRENT phase's <c>damagePerTick</c> (kotkgasmanager.ts:193-215), and
    /// the in-gas toast throttled to one per 5 s.
    ///
    /// <para>
    /// <b>KNOWN GAP — the health BAR does not move, and that is on purpose.</b> The reference's
    /// <c>character.damage</c> pairs its health decrement with a <c>ResourceEvent</c>
    /// (<c>updateResource</c>, zoneserver.ts:5383) and that packet is NOT ported here, because it
    /// cannot be ported honestly yet:
    /// </para>
    /// <list type="number">
    /// <item>The reference's <c>ResourceEvent</c> definition is <b>byte-identical between its 1080
    /// and its 1087 packet tables</b> (ClientProtocol_1080/base.ts:2595 vs
    /// ClientProtocol_1087/base.ts:2634) — it was inherited, not re-derived for 1087.</item>
    /// <item><c>docs/ghidra-knowledge/01-protocol-opcode-authority.md</c> §4 lists ResourceEvent in
    /// the hand-reconcile work list precisely because the field count moved <b>27 → 70</b> between
    /// the two generations. So the inherited shape is known to be wrong for this client, by name.</item>
    /// <item>There is no decompile of the <c>0x8e</c> handler in <c>out/</c> to walk it against —
    /// <c>packet_dispatcher.c:1534</c> routes <c>case 0x8e:</c> to <c>FUN_140589b80</c> and the
    /// body was never dumped. The caller even passes the payload as <c>(short *)</c>, which is the
    /// same hint that eventually settled <c>0xc9</c> as u16-LE-subbed — the reference writes
    /// <c>8e 00</c>, a u8 sub of ZERO, which is the family's BASE row in registrations.md.</item>
    /// </list>
    /// <para>
    /// Guessing it would be a textbook law-10 violation: a wrong 0x8e is dropped in silence and
    /// "the health bar did not move" would look identical either way. So this wave sends the two
    /// things that ARE evidenced — the in-gas toast on a decompile-proven opcode, and the damage
    /// screen effect on a ClientUpdate sub verified 75/75 against the registration table — tracks
    /// health server-side, and logs it. Porting ResourceEvent needs a Ghidra pass on
    /// <c>FUN_140589b80</c> first; that is the next step, not a missing line.
    /// </para>
    /// </summary>
    private static List<byte[]> Damage(
        ZoneSession session,
        MatchState match,
        int damage,
        double distance,
        float currentRadius,
        DateTime now)
    {
        int before = match.Health;
        match.Health = Math.Max(0, match.Health - damage);

        var packets = new List<byte[]>();

        // ---- ROUND 28: THE HEALTH BAR ACTUALLY MOVES --------------------------------------
        //
        // The long remark above says why round 18 sent no ResourceEvent: the shape was unproven
        // and a wrong 0x8e is dropped in silence. That has been answered since, by a different
        // wave and on a different code path - ZoneCombatWire.ResourceEventUpdate is the writer
        // bullet damage has been using and click-proving ever since, behind
        // ZoneCombat.SendResourceEvents. So the gas stops guessing and calls the same function.
        // The gas is not the place to hold a second opinion about the health packet.
        if (ZoneGasRetail.RetailGasDamage && ZoneCombat.SendResourceEvents)
        {
            packets.Add(
                ZoneCombatWire.ResourceEventUpdate(
                    unchecked((uint)ZoneHeartbeat.ServerClockMs),
                    session.Character.CharacterId,
                    ZoneCombatWire.ResourceHealth,
                    ZoneCombatWire.ResourceHealth,
                    (uint)match.Health));
        }

        // The red damage flash. The reference sends one per damage application
        // (character.ts:1704).
        packets.Add(DamageInfo());

        // ---- ROUND 28: THE BUG. 0xf7 IS THE ANTI-CHEAT TOAST ------------------------------
        //
        // This block used to run unconditionally, and it is the round-28 headline defect. The
        // client's PlayerHeatWarning handler (FUN_14040b840) maps level 0/1/2 onto locale ids
        // 15650 / 15651 / 15663, and 15650 reads "We are detecting unfair play, please change
        // your actions to avoid penalties." So every player who stepped into the gas was accused
        // of cheating, every five seconds, and the belief that this was the gas toast came from
        // one line of the reference implementation's TS (kotkgasmanager.ts:214) rather than from the client.
        //
        // The REAL in-gas warning needs no packet: the client polls isInGas off the cf 01 ring we
        // already send at 1 Hz and draws BR.InToxicGas itself (C5). See
        // ZoneGasRetail.GasHeatWarning, which is false, and 03-client-match-flow.md C6.
        //
        // The throttle still runs so that flipping the switch back reproduces the old cadence
        // exactly: the reference's `const last = lastWarned[id] || 0` makes an absent entry epoch
        // 0, so the first tick outside always warns, which is what DateTime.MinValue does here.
        if ((now - match.LastWarned).TotalMilliseconds > HeatWarningThrottleMs)
        {
            match.LastWarned = now;

#pragma warning disable CS0162
            if (ZoneGasRetail.GasHeatWarning)
            {
                packets.Add(PlayerHeatWarning(0));
            }
#pragma warning restore CS0162
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [GAS] OUTSIDE the ring ({distance:0} > "
                + $"{currentRadius:0}) — {damage} damage"
                + (ZoneGasRetail.RetailGasDamage
                    ? $" ({damage * 100f / FullHealth:0.0} %/s, toxicity {match.Toxicity:0})"
                    : string.Empty)
                + $", health {before} -> {match.Health}"
                + (match.Health == 0 ? "  (DEAD — eliminated by gas)" : ""));

        // WAVE r21-match-flow. Health reaching zero used to stop here, deliberately: "wiring gas
        // death to the same ZoneCombat path is a one-line change and a separate decision, not
        // something a combat wave should make on the gas's behalf." This is the wave that owns that
        // decision, and a battle royale whose ring cannot kill anybody has no last man standing.
        if (match.Health == 0 && !match.Dead)
        {
            // ROUND 28 - the cause code, for r28-retail-endgame's cf 04 DeathInfo writer. 0x42 is
            // PROVEN (03-client-match-flow.md C8, FUN_14048e3d0's cause -> UI.Results.Rank.* map);
            // the CONTRACT between the two agents is this field, not the call signature, so
            // MarkDead keeps taking a human string and nothing else had to change.
            match.DeathCause = (uint)DeathCause.Gas;
            ZoneMatchFlow.MarkDead(session, "toxic gas");
        }

        return packets;
    }

    /// <summary>
    /// The number the "N remaining" HUD shows: every client connected to the zone, from
    /// <see cref="PlayerRegistry"/>. See the class remarks, deviation 3.
    ///
    /// <para>
    /// It cannot be zero where it is called from. Both call sites are reached from the zone's
    /// packet dispatch, which registers the inbound session before it dispatches anything — so
    /// the client being counted for is always in the table, and the floor is 1. There is
    /// deliberately no <c>Math.Max</c> guarding that: a 0 here would mean the registry and the
    /// dispatch path had come apart, and clamping it would hide exactly the thing worth seeing.
    /// </para>
    /// </summary>
    /// <remarks>
    /// COMBAT WAVE: this was <c>PlayerRegistry.Count</c>. It is now the count of connected sessions
    /// that are not <see cref="MatchState.Dead"/> — a corpse is still connected, and before this a
    /// battle royale's player count could only ever go up. <b>The two are identical while nobody has
    /// died</b>, which is every path the <c>--dump-match</c> instrument reaches and every solo
    /// session, so this is byte-neutral until somebody is actually killed.
    /// </remarks>
    private static int PlayersRemainingCount() =>
        ZoneMatchFlow.Enabled ? ZoneMatchFlow.HudPlayerCount() : ZoneCombat.AliveCount();

    // ---- packet writers -------------------------------------------------------------------------

    /// <summary>The unnamed gas/match family. No name in the client's string pool, no row in
    /// registrations.md — found by dispatch tracing (out/gas_0xcf_handler.c FUN_140358640).</summary>
    private const byte GasBase = 0xcf;

    /// <summary>
    /// Writes the <c>0xcf</c> header: u8 base, then the sub as a u16 LITTLE-ENDIAN — three bytes,
    /// payload from offset 3.
    ///
    /// <para>
    /// Sub-opcode width is per FAMILY and must never be extended by analogy (law 9;
    /// opcode-authority Rule 3, whose table has already been wrong in BOTH directions). For
    /// <c>0xcf</c> the width is read directly out of the client's own sub-handlers in
    /// <c>out/gas_family_subhandlers.c</c>: each steps the cursor <c>+1</c> past the base and then
    /// <c>+2</c> past the sub before touching a payload byte.
    /// </para>
    /// </summary>
    internal static void WriteGasOpcodePublic(PacketWriter w, ushort sub) => WriteGasOpcode(w, sub);

    private static void WriteGasOpcode(PacketWriter w, ushort sub)
    {
        w.WriteUInt8(GasBase);
        w.WriteUInt8((byte)(sub & 0xff));
        w.WriteUInt8((byte)(sub >> 8));
    }

    /// <summary>
    /// <c>GameMode.Unk16 0xcf1000</c> — the BR HUD gate. Three u32 into gas-singleton
    /// <c>+4 / +8 / +0xc</c> (out/gas_family_subhandlers.c FUN_140494030). <b>15 bytes.</b>
    ///
    /// <para>
    /// The reference's schema carried only TWO dwords until 2026-08-13 and was four bytes short —
    /// the handler's exact-consume check rejected every copy, silently. Three is the count the
    /// decompile shows.
    /// </para>
    /// </summary>
    /// <summary>
    /// <see cref="GameModeState"/> as a list, honouring
    /// <see cref="ZoneMatchFlow.NoGameModeStateUnk16"/> — the reference implementation's sends this packet ZERO times
    /// and every send site in this server goes through here, so one switch removes all of them.
    /// Default keeps it: read that switch's remarks before changing it.
    /// </summary>
    internal static List<byte[]> GameModeStatePackets() =>
        ZoneMatchFlow.NoGameModeStateUnk16 ? [] : [GameModeState()];

    internal static byte[] GameModeState()
    {
        var w = new PacketWriter(16);
        WriteGasOpcode(w, 0x0010);
        w.WriteUInt32(GameModeId);                  // +4  GAME_MODE_ID   — 13 = BR.Z2 solo
        w.WriteUInt32(GameModeTypeBattleRoyale);    // +8  GAME_MODE_TYPE — 1 = BattleRoyale
        w.WriteUInt32(GameModeTeamSize);            // +0xc team size
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.PlayersRemaining 0xcf0900</c> — the player-count HUD. One u32.
    /// <b>7 bytes.</b>
    ///
    /// <para>
    /// Size-proven from the client side: <c>out/gas_family_subhandlers.c FUN_140493220</c> steps
    /// <c>+1</c>, <c>+2</c>, reads ONE u32 and then requires <c>end - (cursor + 4) &lt; 1</c> —
    /// i.e. exactly four payload bytes, no more.
    /// </para>
    /// </summary>
    internal static byte[] PlayersRemainingPacket(int players) => PlayersRemaining(players);

    /// <remarks>
    /// The u32 is read back by the client as a SIGNED i32 (<c>out/gas_packet_parser.c</c> case 9:
    /// <c>iVar3 = *(int *)pppuVar5</c>), which is what lets
    /// <see cref="PlayerCountHidden"/> (-1) travel as <c>ff ff ff ff</c> and arrive as the hide
    /// sentinel rather than as 4,294,967,295. The cast below is <c>unchecked</c> by language rule
    /// and is the only place a negative count is legal.
    /// </remarks>
    private static byte[] PlayersRemaining(int players)
    {
        var w = new PacketWriter(8);
        WriteGasOpcode(w, 0x0009);
        w.WriteUInt32(unchecked((uint)players));
        return w.ToArray();
    }

    // =============================================================================================
    //  ROUND 23 — THE THREE GAS LABELS, AND THE ONE VALUE THAT HIDES THE "N REMAIN" BADGE.
    //
    //  Every id below was resolved end to end on this machine rather than guessed, by the chain the
    //  Ghidra KB documents (02-decompiled-functions-by-subsystem.md, "the locale .dat key = Bob
    //  Jenkins lookup2 hash (init 0) of Global.Text.<id>"):
    //
    //      research/data_2017\CodeStringMappings.txt   name -> id
    //      lookup2("Global.Text.<id>", 0)                    id   -> .dat key
    //      client/Locale\en_us_data.{dir,dat}          key  -> the English text
    //
    //  Script + full output: out/wave20260820-r23/match-drop/locale.py and locale-br-strings.txt.
    //  All three are SLOTLESS, which is the property FUN_140492f30 requires — a template id such
    //  as BR.MatchStart (11107, "Match starts in #count([*slot0*]).") expands to nothing against
    //  the countdown path's empty parameter list and is suppressed by the same non-empty gate.
    // =============================================================================================

    /// <summary><c>BR.RevealingSafeZone</c> = "Revealing safe zone in". Retail's own HUD shows this
    /// in the countdown widget at the start of a match (click-visual-report §3.1, "Revealing safe
    /// zone in 03").</summary>
    internal const uint LabelRevealingSafeZone = 14153;

    /// <summary><c>BR.GasAdvancesIn</c> = "Gas advances in". Retail: "Gas advances in 36".</summary>
    internal const uint LabelGasAdvancesIn = 14151;

    /// <summary><c>BR.GasIsSpreading</c> = "Gas is spreading!". Retail: "Gas is spreading 21".</summary>
    internal const uint LabelGasIsSpreading = 14152;

    /// <summary><c>BR.Celebrate</c> = "Take a short time to celebrate!" — the Ended hold's label, so
    /// the widget is not left holding a gas countdown for a match that is over. Slotless and
    /// resolves; its PLACEMENT in this widget is ours, not observed.</summary>
    internal const uint LabelCelebrate = 11122;

    /// <summary>
    /// <b>The value that HIDES the "N REMAIN" badge. ROUND 24: it is <c>-1</c>, not 255 — round 23
    /// misread one AVM2 operand and the client rendered the sentinel as a number.</b>
    ///
    /// <para>
    /// <c>HudPlayerCountWindow.updatePlayersRemaining</c> (method 555, dumped with
    /// <c>tools/AbcDump</c> from <c>out/gfx_hud_20260814/HudPlayerCountWindow.body.bin</c> —
    /// full listing in <c>out/wave20260821-r24/hud-match/HudPlayerCountWindow.full.txt</c>) opens
    /// with, in AVM2:
    /// </para>
    /// <code>
    ///   getproperty m_playersRemaining ; int(v) ; equals ; dup ; iftrue -&gt;001c
    ///   pop ; int(v) ; pushbyte 255 ; equals
    ///   iffalse -&gt;0026
    ///   getlocal0 ; pushfalse ; setproperty visible ; returnvoid
    /// </code>
    /// <para>
    /// <b><c>pushbyte</c>'s operand is a SIGNED byte.</b> The AVM2 specification defines it as
    /// <c>s8</c> sign-extended to <c>int</c>, and <c>tools/AbcDump/Program.cs:214</c> decodes it as
    /// <c>u8</c> — so the printed "255" is the disassembler's rendering of the byte <c>0xFF</c>,
    /// and the comparison the player's machine actually runs is <c>int(v) == -1</c>. The whole test
    /// reads
    /// <c>if (int(v) == m_playersRemaining || int(v) == -1) { this.visible = false; return; }</c>.
    /// </para>
    /// <para>
    /// Three independent confirmations that <c>-1</c> — and not 255 — is this build's "no player
    /// count":
    /// </para>
    /// <list type="number">
    /// <item>the widget's own backing field is declared <c>slot m_playersRemaining = -1</c>, so the
    /// first clause of that same test hides the badge until a real count arrives;</item>
    /// <item>the NATIVE observable is initialised to the same value —
    /// <c>out/gamemode_hud_gate_observable_reg_20260814.c FUN_140096cd0</c> registers
    /// <c>"GameMode.PlayersRemaining"</c> and immediately writes
    /// <c>DAT_142b09848 = 0xffffffff</c>, and the client's own reader compares against it
    /// (<c>140492095 FUN_140491fc0 CMP dword ptr [0x142b09848],-0x1</c>);</item>
    /// <item>sub <c>0x0a</c>, which writes the same two counters, defaults its pair to
    /// <c>0xffffffffffffffff</c> before parsing (<c>out/gas_packet_parser.c</c> case 10) — i.e.
    /// <c>-1</c> in both halves.</item>
    /// </list>
    /// <para>
    /// The wire field is a SIGNED i32: <c>out/gas_packet_parser.c</c> case 9 reads it as
    /// <c>iVar3 = *(int *)pppuVar5</c>, so <c>-1</c> travels as <c>ff ff ff ff</c> and arrives as
    /// <c>-1</c>. Round 23's 255 travelled as <c>ff 00 00 00</c>, arrived as the integer 255,
    /// failed both clauses and was DRAWN — the red "25 REMAIN" splat in
    /// <c>out/wave20260820-r23/click-log/hud/badge_wide.jpg</c> is 255 in a two-glyph field
    /// (<c>updatePlayersRemaining</c> even squeezes it: <c>scaleX = 0.8</c> above 99).
    /// </para>
    /// <para>
    /// Retail's pregame lobby has no REMAIN badge (click-visual-report §4); any real count puts it
    /// straight back up, which is what the drop burst sends.
    /// </para>
    /// </summary>
    internal const int PlayerCountHidden = -1;

    /// <summary>
    /// What the countdown widget should say about the GAS right now: a slotless label id and the
    /// seconds behind it. Read by <see cref="ZoneMatchFlow.CountdownPacket"/>; the arithmetic lives
    /// here because <see cref="Phases"/> and <see cref="TimeScale"/> are this file's and nothing
    /// outside the tunable block is allowed to know them.
    /// </summary>
    /// <param name="airborne">True while the roster is still in <see cref="MatchPhase.Dropping"/>.
    /// The map circle is not what a parachuting player is looking at, so the label is the reveal
    /// rather than the advance; both are true statements about the same clock.</param>
    internal static (uint LabelId, int Seconds) GasCountdown(DateTime now, bool airborne)
    {
        GasRing ring = SharedMatch.Ring;

        if (!ring.Started)
        {
            // Between BeginDrop and the ring's first tick, and whenever /gas stop has parked it.
            // ROUND 28: with the retail timeline on the next true event is the 2:00 REVEAL, not
            // the 4:30 first movement, so that is the number the "Revealing safe zone in" label
            // has to carry.
            return (
                LabelRevealingSafeZone,
                ZoneGasRetail.RetailGasTimeline
                    ? (int)(ZoneGasRetail.RevealSeconds / TimeScale)
                    : (int)(Phases[0].HoldMs / TimeScale / 1000));
        }

        if (ring.PhaseIndex >= Phases.Length)
        {
            // Parked: the last phase's advance has completed and GasTick has stopped. The ring is
            // at its final radius and is not going to move again, so the label is true and the
            // number is honestly zero (which renders as no number — see FUN_140492f30).
            return (LabelGasIsSpreading, 0);
        }

        GasPhase phase = Phases[ring.PhaseIndex];
        double elapsed = (now - ring.PhaseStateStart).TotalMilliseconds;

        // ROUND 28. One hold now carries TWO countdowns: "Revealing safe zone in" runs to the
        // 2:00 reveal, then "Gas advances in" runs to the 4:30 first movement. Before this the
        // whole of phase 0 counted down to the movement under the reveal label, which said the
        // wrong thing for the first two minutes AND the wrong number for the last two and a half.
        double remainingMs;

        if (ring.PhaseState == GasRing.GasPhaseState.Advance)
        {
            remainingMs = (phase.AdvanceMs / TimeScale) - elapsed;
        }
        else if (!ring.SafeZoneShown)
        {
            remainingMs = (ZoneGasRetail.RevealSeconds * 1000.0 / TimeScale) - elapsed;
        }
        else
        {
            remainingMs = (phase.HoldMs / TimeScale) - elapsed;
        }

        int seconds = (int)Math.Max(0, Math.Ceiling(remainingMs / 1000));

        uint label = ring.PhaseState == GasRing.GasPhaseState.Advance
            ? LabelGasIsSpreading
            : airborne
                || (ZoneGasRetail.RetailGasTimeline ? !ring.SafeZoneShown : ring.PhaseIndex == 0)
                    ? LabelRevealingSafeZone
                    : LabelGasAdvancesIn;

        return (label, seconds);
    }

    /// <summary>The safe-zone circle and the live ring, for a burst that must not wait a second for
    /// the sweep — the drop, where the map has to be right on the first frame of the descent.
    /// Null when the ring has not been anchored yet.</summary>
    internal static List<byte[]> RingSnapshot()
    {
        GasRing ring = SharedMatch.Ring;

        if (!ring.Started)
        {
            return [];
        }

        // ROUND 28: the drop burst carries the fog mask always and the target circle only once
        // retail has revealed it (T+2:00).
        return ring.SafeZoneShown
            ? [SafeZone(ring), .. RingIfVisible(ring)]
            : [.. RingIfVisible(ring)];
    }

    /// <summary>Seconds the ring will hold before its next advance — the number the "toxic gas will
    /// be released in N seconds." alert quotes. See <see cref="ZoneMatchFlow.GasTextAlerts"/>.
    /// </summary>
    internal static int SecondsToNextAdvance()
    {
        GasRing ring = SharedMatch.Ring;

        if (!ring.Started || ring.PhaseIndex >= Phases.Length)
        {
            return (int)(Phases[0].HoldMs / TimeScale / 1000);
        }

        double remaining = (Phases[ring.PhaseIndex].HoldMs / TimeScale)
            - (DateTime.UtcNow - ring.PhaseStateStart).TotalMilliseconds;

        // ROUND 28: this is quoted by the "toxic gas will be released in N seconds." alert, which
        // now fires at the 2:00 reveal as well as at every later phase change - and at the reveal
        // the honest answer is the time to the 4:30 MOVEMENT, which is exactly what this already
        // computes. Nothing to change; the line is here so the next reader does not "fix" it.
        return (int)Math.Max(0, Math.Round(remaining / 1000));
    }

    /// <summary>
    /// <c>GameMode.Unk15 0xcf0f00</c> with label id <b>0</b>.
    ///
    /// <para>
    /// <b>ROUND 23 — THIS PACKET DOES NOT CLEAR ANYTHING, AND THAT IS THE "MATCH NEVER STARTS"
    /// BUG.</b> It is kept only so <c>--dump-match</c>'s <c>unk15_clear_label</c> row stays
    /// byte-identical and so the disproof has somewhere to live. Nothing sends it any more; see
    /// <see cref="ZoneMatchFlow.CountdownPacket"/>.
    /// </para>
    /// <para>
    /// The belief it encoded — "label id 0 is a POSITIVE render-nothing instruction" — is refuted
    /// by the client's own code, on both sides of the boundary:
    /// </para>
    /// <list type="number">
    /// <item><b>Native.</b> <c>FUN_140492f30</c> (out/gamemode_hud_gate_statetext_20260814.c) opens
    /// with <c>if (0 &lt; (int)*(uint *)(param_1 + 0x30))</c> and writes the message and the time
    /// strings ONLY inside that block. Label id 0 fails the gate, so the formatter writes
    /// <b>nothing at all</b> — it does not write an empty string, it leaves both observables at
    /// their previous values. "Render nothing" is actually "do nothing".</item>
    /// <item><b>ActionScript.</b> <c>HudGameModeWindow.handleCountdownMessageChange</c> (method 470,
    /// out/gamemode_hud_gate_abc_countdown_20260814.txt) is
    /// <c>getlocal2; iftrue -&gt;0008; returnvoid</c> — an empty message RETURNS IMMEDIATELY without
    /// touching <c>m_countdownMessage.text</c> and without touching
    /// <c>m_brCountdown.visible</c>. And <c>visible = false</c> is set in exactly one place in the
    /// whole class, <c>enter()</c>. <b>Once that widget is up, no server packet can take it
    /// down.</b></item>
    /// </list>
    /// <para>
    /// So the 2026-08-20 21:16 click-test froze on "Starting game ..." with no timer for two and a
    /// half minutes for a mechanical reason: the lobby's last tick sent
    /// <c>Unk15 {0, 0 ms, 13356}</c> (remaining had reached 0), which passed the gate, set the
    /// message to "Starting game ..." and — because <c>(deadline - now)/1000 &lt; 1</c> takes the
    /// <c>FUN_1402bb8d0(param_2,"")</c> branch — blanked the TIME. Every packet after that, from
    /// the drop burst and then once a second from <see cref="TickFor"/>, carried label 0 and was
    /// therefore discarded by the gate. The HUD had nothing left that could change it.
    /// </para>
    /// <para>
    /// The fix is the one retail uses: never send an empty label — hand the widget the next true
    /// thing. See <see cref="ZoneMatchFlow.CountdownPacket"/> and the three gas label ids below.
    /// </para>
    /// </summary>
    internal static byte[] ClearCountdownLabelPacket() => ClearCountdownLabel();

    private static byte[] ClearCountdownLabel()
    {
        var w = new PacketWriter(24);
        WriteGasOpcode(w, 0x000f);
        w.WriteUInt32(0);       // unknownDword1
        w.WriteUInt32(0);       // unknownDword2 — deadline offset in MILLISECONDS; 0 = in the past
        w.WriteUInt32(0);       // unknownDword3 — label id 0: the formatter's gate REJECTS this
        w.WriteString("");      // unknownString1 — u32 length prefix, then no bytes
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.UpdateSafeZone 0xcf0200</c> — the target circle drawn on the map.
    /// <b>23 bytes as of round 24</b> (was 26): the three-byte opcode header, then 5 × f32
    /// — a float4 position and the radius.
    ///
    /// <para>
    /// <b>THE ROUND-24 CORRECTION, and it is why the map painted the whole world green.</b> The
    /// deserializer <c>FUN_14048d970</c> (<c>out/gas_ring_safezone_deser.c</c>) does read one u8
    /// and one sign-extended i16 before its four-iteration u32 loop and its trailing u32 — but
    /// those two reads are the PACKET HEADER being re-read, not two extra fields. Its caller
    /// <c>FUN_140497020</c> (<c>out/gas_family_subhandlers.c</c>) hands the reader a cursor at the
    /// packet's FIRST byte (<c>local_68 = param_2</c>) and pre-seeds the message object with
    /// <c>msg+0x08 = 0xcf</c> and <c>msg+0x10 = 2</c> — exactly the two fields the u8 and the
    /// i16 then overwrite. Compare sub 1 (<see cref="CurrentRing"/>), whose caller
    /// <c>FUN_1404970c0</c> reads the same header ITSELF and hands its deserializer a cursor at
    /// <c>param_2 + 3</c>.
    /// </para>
    /// <para>
    /// The commit is gated on an EXACT consume: <c>if ((int)local_60 - (int)local_68 &lt; 1)</c>,
    /// i.e. nothing may be left over. Reading 1 + 2 + 16 + 4 = 23 bytes, that gate means the
    /// packet is 23 bytes long and <b>a 26-byte one is silently thrown away in full</b> — the
    /// three commits to <c>singleton+0x80 / +0x88 / +0x90</c> never run, so Lua's
    /// <c>GetSafeZoneData</c> (<c>FUN_14096b710</c>, which returns exactly those three) keeps
    /// answering with the uninitialised centre and a zero radius. A map whose safe zone has radius
    /// 0 has every pixel outside it, which is the "out-of-zone area is painted OPAQUE GREEN"
    /// symptom the 18:19 session reported. The old 26-byte shape had NO oracle behind it: the
    /// remark below records that the capture contains zero <c>0xcf0200</c> packets.
    /// </para>
    /// <para>
    /// Revert with <see cref="SafeZoneHeaderIsOpcode"/>.
    /// </para>
    /// <para>
    /// y is 0 and position.w is 0: the reference sends <c>[centerX, 0, centerZ, 0]</c>
    /// (kotkgasmanager.ts:237) — the ring is a 2D circle on the map and the client reads only x/z
    /// and the radius out of it.
    /// </para>
    /// <para>
    /// <b>2026-08-20 — NOT validated against the capture, and deliberately left alone.</b>
    /// <c>game_clean.pcapng</c> contains 149 <c>0xcf0100</c> and 14 <c>0xcf0900</c> packets and
    /// <b>zero</b> <c>0xcf0200</c>, across 262 s and three in-world sessions. So the capture says
    /// nothing about this packet — including whether its position.w is the 1.0 that
    /// <see cref="CurrentRing"/>'s turned out to be. Copying that change here by analogy would be
    /// exactly the law-9 mistake: one family's field is not another's evidence. The next capture
    /// needs to sit through a phase TRANSITION to see one at all (gas_timeline.md §6).
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 24 off-switch for the safe-zone packet's length.</b> True (default): 23 bytes, the
    /// opcode header plus 5 f32, which is what <c>FUN_140497020</c>'s exact-consume gate accepts.
    /// False: the round-18..23 shape — 26 bytes with a spurious <c>01</c> byte and a u16 phase
    /// index after the opcode, which the client parses and then discards whole, leaving the map's
    /// safe zone at radius 0.
    /// </summary>
    internal static readonly bool SafeZoneHeaderIsOpcode = true;

    private static byte[] SafeZone(GasRing match)
    {
        int index = Math.Min(match.PhaseIndex, Phases.Length - 1);

        var w = new PacketWriter(32);
        WriteGasOpcode(w, 0x0002);

        if (!SafeZoneHeaderIsOpcode)
        {
            w.WriteUInt8(1);                            // unknownByte1 — the reference's 1
            w.WriteUInt16((ushort)index);               // zoneIndex — read as a SIGNED short
        }

        // ROUND 28 (r28-gas-map-fix). The radius here has ALWAYS been the target radius of the
        // coming shrink; the centre used to be the ring's CURRENT one, which since round 27's
        // walking centre is a different place entirely (wave 1 walked 1,176 m in this wave's own
        // bot run). C13: cf 02 is the green TARGET circle - so both halves of it are the target.
        float centreX = ZoneGasRetail.RetailSafeZoneAtDestination
            ? match.TargetCenterX
            : match.CenterX;
        float centreZ = ZoneGasRetail.RetailSafeZoneAtDestination
            ? match.TargetCenterZ
            : match.CenterZ;

        w.WriteVector4(centreX, 0f, centreZ, 0f);
        w.WriteSingle(Phases[index].Radius);
        return w.ToArray();
    }

    /// <summary>
    /// <c>GameMode.UpdateToxicGas 0xcf0100</c> — the CURRENT gas ring. Seven consecutive f32.
    /// <b>31 bytes.</b>
    ///
    /// <para>
    /// Field count from <c>out/gas_ring_current_deser.c</c> (<c>FUN_14048d8a0</c>): a
    /// four-iteration u32 loop into <c>+0x00..+0x0c</c>, then <c>+0x10</c>, <c>+0x14</c>,
    /// <c>+0x18</c> — 4 + 1 + 1 + 1 = 7 dwords into gasObj <c>+0x40..+0x58</c>, exposed to Lua as
    /// <c>GetBattleRoyaleData</c>.
    /// </para>
    /// <para>
    /// A radius of 0 is a HUD RESET, not a zero-size ring, so this must never be called with an
    /// uninitialised radius.
    /// </para>
    ///
    /// <para>
    /// <b>2026-08-20 — THREE OF THE SEVEN DWORDS WERE WRONG, and the capture says so in bytes.</b>
    /// Every one of the 149 <c>0xcf0100</c> packets the reference server sent in
    /// <c>game_clean.pcapng</c> has this shape (a holding ring; the advancing ones differ only in
    /// the moving x/z/radius):
    /// </para>
    /// <code>
    ///   cf 01 00 | e24d4645 | 00000000 | cd8ca644 | 0000803f | 97391044 | e8030000 | 00000000
    ///              x 3172.87   y 0        z 1332.4   w 1.0      r 576.9    d6 1000    d7 0
    /// </code>
    /// <list type="number">
    /// <item><b>position.w is 1.0, not 0.</b> 149/149 packets. The old 0 came from the reference
    /// TS writing <c>[centerX, 0, centerZ, 0]</c> (kotkgasmanager.ts:237) — which is not what the
    /// server on the wire sends.</item>
    /// <item><b>dword 6 is a u32 of MILLISECONDS, not the float 1000.</b> It is 1000 in both
    /// HOLDING sessions, which get one packet a second, and <b>100</b> in the ADVANCING session,
    /// which gets one every 100 ms — 124/124 and 25/25, and the two values track the two measured
    /// cadences exactly. Reading it as a float gives 1.4e-42 / 1.4e-43, which is why the old
    /// comment called the reference's uint32 typing a bug: the uint32 typing was right and the
    /// float was the bug. (The <i>value</i> here still has to be this server's real interval, not
    /// the capture's — see <see cref="TickIntervalMs"/>.)</item>
    /// <item><b>dword 7 is 0, not the float 1.</b> 149/149.</item>
    /// </list>
    /// <para>
    /// The field COUNT and the packet SIZE are unchanged and stay decompile-backed: seven dwords,
    /// 31 bytes. Only three of the seven values move, and only with
    /// <see cref="CaptureGasWireShape"/> on.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>The radius this ring puts ON THE WIRE</b>, which is not always the radius it HAS.
    ///
    /// <para>
    /// Until the gas first moves, retail shows no gas at all, and the client's own way of saying
    /// that is <b>radius 0</b> — <c>MapWindow.setFog</c> hides the fog mask on exactly that value
    /// (<c>m_greenness.visible = !(radius == 0)</c>), <c>FUN_14049a110</c> skips the in-world gas
    /// volume, <c>FUN_1404970c0</c> runs the HUD ring reset, and <c>isInGas</c> is false for every
    /// player. See <see cref="ZoneGasRetail.RetailGasHiddenUntilMove"/>.
    /// </para>
    /// <para>
    /// It is masked HERE, in the one writer, rather than at each of the four call sites (the drop
    /// burst, the world-entry burst, <see cref="RingSnapshot"/> and the 1 Hz sweep) — so the C14
    /// re-send after a loading screen cannot drift away from the rule, and the cadence, the field
    /// count and the other six dwords are untouched at both lever positions.
    /// </para>
    /// </summary>
    internal static float WireRadius(GasRing match) =>
        match.GasMoving ? match.CurrentRadius : 0f;

    /// <summary>The live ring packet, or nothing while ZoneGasRetail.NoRingBeforeMove hides it
    /// before the first gas movement (see that switch).</summary>
    private static byte[][] RingIfVisible(GasRing match) =>
        ZoneGasRetail.RetailGasHiddenUntilMove && ZoneGasRetail.NoRingBeforeMove && !match.GasMoving
            ? []
            : [CurrentRing(match)];

    private static byte[] CurrentRing(GasRing match)
    {
        var w = new PacketWriter(32);
        WriteGasOpcode(w, 0x0001);

        // ROUND 28 (r28-gas-map-fix): 0 until the gas moves. See WireRadius.
        float radius = WireRadius(match);

        // Whichever way the lever is set one of these branches is unreachable and the compiler
        // says so. Suppressed at BOTH positions deliberately, the same way the item-catalogue
        // lever is (ZoneItemDefinitions.cs): this project builds warning-clean, and a bisect that
        // flips this const should not have to decide whether a fresh warning means anything.
#pragma warning disable CS0162
        if (CaptureGasWireShape)
        {
            // ROUND 28 bisect lever: 0 = TickIntervalMs (our real cadence, the shipped value).
            uint d6 = GasWireAdvanceIntervalMs > 0
                    && match.PhaseState == GasRing.GasPhaseState.Advance
                ? (uint)GasWireAdvanceIntervalMs
                : TickIntervalMs;

            w.WriteVector4(match.CenterX, 0f, match.CenterZ, 1f);   // position — w is 1.0
            w.WriteSingle(radius);                                  // radius (0 = no gas yet)
            w.WriteUInt32(d6);                                      // d6 — ms until the next one
            w.WriteUInt32(0);                                       // d7 — always 0 in the capture
        }
        else
        {
            w.WriteVector4(match.CenterX, 0f, match.CenterZ, 0f);   // position (4 f32)
            w.WriteSingle(radius);                                  // radius (0 = no gas yet)
            w.WriteSingle(1000f);                                   // unknownFloat6 — TS default
            w.WriteSingle(1f);                                      // unknownFloat7 — TS default
        }
#pragma warning restore CS0162

        return w.ToArray();
    }

    /// <summary>
    /// <c>PlayerHeatWarning 0xf7</c> — the in-gas toast. <b>5 bytes.</b>
    ///
    /// <para>
    /// The handler (<c>out/playerheatwarning_handler.c</c>, <c>FUN_14040b840</c>) reads ONE byte
    /// and then a 4-byte level, and the leading byte is the <c>0xf7</c> opcode itself — the
    /// function is handed the whole packet. Level 0/1/2 map to string ids
    /// <c>0x3d22 / 0x3d23 / 0x3d2f</c>, anything else returns without drawing, and the length check
    /// is exact. The reference sends level 0 (kotkgasmanager.ts:214).
    /// </para>
    /// </summary>
    private static byte[] PlayerHeatWarning(uint level)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0xf7);
        w.WriteUInt32(level);
        return w.ToArray();
    }

    /// <summary>
    /// <c>ClientUpdate.DamageInfo 0x11 0x001e</c> — the red damage effect at the screen edge.
    /// <b>30 bytes.</b>
    ///
    /// <para>
    /// Sub-opcode from registrations.md (<c>cClientUpdatePacketDamageInfo</c> <c>0x11 0x001e</c>);
    /// the ClientUpdate family is u16-LE-subbed and was verified 75/75 against the registration
    /// table, so this is one of the safest opcodes in the file. Field list from the reference's
    /// 1087 table (ClientProtocol_1087/clientUpdate.ts:147-167) with the values its
    /// <c>character.damage</c> passes (character.ts:1704-1708) and the schema defaults for the
    /// rest.
    /// </para>
    /// <para>
    /// <c>orientationToSource</c> is <b>-1.4</b> and that is not a magic number: gas has no source
    /// entity, so the reference falls back to the victim's OWN position
    /// (<c>sourceEntity?.state.position || this.state.position</c>) and
    /// <c>calculateOrientation</c> (utils.ts:1342-1347) computes
    /// <c>atan2(0, 0) * -1 - 1.4</c> = -1.4. Porting the formula rather than the constant would be
    /// carrying a whole vector-math path to reach one literal.
    /// </para>
    /// <para>
    /// <c>transientId</c> is the 2-bit-length-prefixed varint the reference calls
    /// <c>packUnsignedIntWith2bitLengthValue</c>; 0 packs to a single 0x00 byte.
    /// </para>
    /// </summary>
    private static byte[] DamageInfo()
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x1e);
        w.WriteUInt8(0x00);
        w.WriteUInt32(100);         // unknownDword1 — schema default
        w.WriteUInt2b(0);           // transientId — 2-bit-length varint, 0 -> one byte
        w.WriteInt32(100);          // unknownDword2 — the value character.damage passes; "cant be 0"
        w.WriteSingle(-1.4f);       // orientationToSource — see remarks
        w.WriteSingle(1f);          // unknownDword4 — schema default
        w.WriteBool(true);          // unknownBoolean2 — schema default
        w.WriteBool(true);          // unknownBoolean3 — schema default
        w.WriteUInt32(0);           // unknownDword5 — schema default
        w.WriteUInt32(66);          // unknownDword6 — schema default
        return w.ToArray();
    }

    // ---- offline verification ---------------------------------------------------------------------

    /// <summary>
    /// Writes one of every packet this file can send, with its byte count, for byte-walking against
    /// the reader decompiles cited above. Offline: no client, no ports, no session.
    ///
    /// <para>
    /// Law 10 is the whole reason this exists. Every packet here goes to a family the client does
    /// not NAME — <c>0xcf</c> has no registration row at all — and every one of its sub-handlers
    /// ends in an exact-consume check, so one byte too many or too few produces silence rather than
    /// an error. The expected sizes are asserted here, at boot, where a mismatch is attributable.
    /// </para>
    /// </summary>
    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        var match = new GasRing();
        match.Reset();
        match.CenterX = 123.5f;
        match.CenterZ = -456.25f;
        match.CurrentRadius = 3200f;
        match.PhaseIndex = 0;

        // ROUND 28 (r28-gas-map-fix). The `current_ring` row below is the LIVE ring — the packet a
        // client gets once the gas is moving — so the dump fixture says so explicitly and its 31
        // bytes stay byte-identical to every earlier round's. The masked, pre-movement form of the
        // same packet gets its own row (`current_ring_prereveal_radius0`) rather than silently
        // replacing this one.
        match.GasMoving = true;

        // ROUND 28 (r28-gas-map-fix). The safezone row's centre now comes from the ring's
        // DESTINATION, so the fixture gives it one: a revealed circle that has not walked anywhere
        // yet, which keeps these 23 bytes identical to every earlier round's.
        match.TargetCenterX = match.CenterX;
        match.TargetCenterZ = match.CenterZ;

        var hidden = new GasRing();
        hidden.Reset();
        hidden.CenterX = 123.5f;
        hidden.CenterZ = -456.25f;
        hidden.CurrentRadius = 3200f;
        hidden.PhaseIndex = 0;
        hidden.GasMoving = false;

        // The centre a real run will use, computed exactly as Start does. Printed because it is the
        // one number that turns "the circle is not on my map" into a checkable claim: the Z2 spawn
        // is (-32.26, 33.4, 290.21), so the distances below say whether the player starts inside
        // each phase's ring or has to run for it.
        var seeded = new Random(GasSeed);
        float centreX = (float)((seeded.NextDouble() - 0.5) * 2000);
        float centreZ = (float)(-400 + ((seeded.NextDouble() - 0.5) * 2000));
        double spawnDistance = Math.Sqrt(
            ((-32.26 - centreX) * (-32.26 - centreX)) + ((290.21 - centreZ) * (290.21 - centreZ)));

        Console.WriteLine(
            $"[dump] gas centre for seed {GasSeed}: ({centreX:0.0}, {centreZ:0.0}); the Z2 spawn is "
                + $"{spawnDistance:0} units away, so the player starts INSIDE every ring down to "
                + $"radius {spawnDistance:0} and outside anything smaller");

        // name, packet, expected size, and the decompile the size comes from
        (string Name, byte[] Packet, int Expected, string Authority)[] samples =
        [
            ("unk16_gamemode_state", GameModeState(), 15,
                "gas_family_subhandlers.c FUN_140494030 — 3 u32, exact-consume"),
            ("playersremaining", PlayersRemaining(1), 7,
                "gas_family_subhandlers.c FUN_140493220 — 1 u32, exact-consume"),
            ("unk15_clear_label", ClearCountdownLabel(), 19,
                "gamemode.ts 0xcf0f00 — 3 u32 + string(u32 len + 0 bytes)"),
            // ---- WAVE r24-hud-match. RENAMED because the SIZE changed: 26 -> 23. The u8+i16 -----
            // the old row carried are the OPCODE HEADER, re-read by FUN_14048d970; sending them
            // twice made the packet 3 bytes long and FUN_140497020's exact-consume gate threw the
            // whole thing away, which is why the map's safe zone stayed at radius 0.
            ("safezone_23b", SafeZone(match), 23,
                "gas_family_subhandlers.c FUN_140497020 — cursor starts at the packet's first "
                    + "byte and the commit is gated on `end - cursor < 1` after 1+2+16+4 = 23 "
                    + "bytes; the u8 and i16 FUN_14048d970 reads are the 0xcf/0x0002 header"),
            ("current_ring", CurrentRing(match), 31,
                "gas_ring_current_deser.c FUN_14048d8a0 — 7 dwords"),

            // ---- WAVE r28-gas-map-fix. ONE new row, and it is an ADDITION: the same writer, the
            // same 31 bytes, with the radius dword masked to 0 because the gas has not moved yet.
            // Radius 0 is the client's own "no gas" value — MapWindow.setFog sets
            // `m_greenness.visible = !(radius == 0)`, FUN_14049a110 skips the world volume and
            // FUN_1404970c0 runs the HUD ring reset — so this is the packet that keeps the map
            // clean from the drop until T+4:30. Diff it against `current_ring`: the radius f32
            // (dword 5, bytes 19..22 — 3 header + 16 position) is `00 00 48 45` (3200) there and
            // `00 00 00 00` here, and nothing else in the 31 bytes moves.
            ("current_ring_prereveal_radius0", CurrentRing(hidden), 31,
                "gas_ring_current_deser.c FUN_14048d8a0 — 7 dwords; radius 0 = HUD reset / no fog "
                    + "mask (MapWindow.setFog, FUN_1404970c0)"),
            ("playerheatwarning", PlayerHeatWarning(0), 5,
                "playerheatwarning_handler.c FUN_14040b840 — u8 opcode + i32 level, exact-consume"),
            ("damageinfo", DamageInfo(), 30,
                "clientUpdate.ts 0x111e00 — u32, varint, i32, 2 f32, 2 bool, 2 u32"),

            // ---- WAVE r21-match-flow. Twelve NEW rows; every existing row above is untouched, ----
            // which is what keeps the round-20 sanctioned cf01 bytes byte-identical. Six are the
            // lobby/drop/end 0xcf subs the TS 1087 track drives; two are ClientUpdate; four are the
            // capture's menu-queue family.
            ("startmatch", ZoneMatchFlow.StartMatch(117), 7,
                "gamemode.ts 0xcf1600 — 1 u32 remainingSeconds"),
            // ROUND 33 — 19 -> 45. The trailing string is no longer empty: it carries the
            // label's own CodeStringMappings name, and dword1 now carries the duration in ms,
            // both copied from the reference's cf 0f (packets_1119_53544.log L1830). See
            // ZoneMatchFlow.MatchStartCapturedBytes. 15 header/dwords + 4 length + 26 chars of
            // "SyncTeleport.StartingMatch" = 45.
            ("unk15_countdown_label", ZoneMatchFlow.CountdownLabel(117, 13356), 45,
                "gamemode.ts 0xcf0f00 — 3 u32 + string; dword2 MILLISECONDS, dword3 a SLOTLESS "
                    + "locale id (13356 \"Starting game ...\"), string = "
                    + "CodeStringMappings SyncTeleport.StartingMatch^13356^"),

            // ---- ROUND 33 (r33-match). Two NEW rows from the reference implementation's ADMIN capture, zone -----
            // session 1119. No existing row's NAME changes; the four cf 0f rows change SIZE and
            // are listed in out\wave20260822-r33\match-report.md's dump ledger.
            ("unk15_waiting_for_players_captured",
                ZoneMatchFlow.CountdownLabel(90, 13198), 42,
                "the captured packet, packets_1119_53544.log L1830: cf 0f 00 | 905f0100 (90000) | 00000000 "
                    + "| 8e330000 (13198) | 17000000 \"Match.WaitingForPlayers\" = 42 B. Ours "
                    + "differs in dword2 ONLY (we keep the countdown deadline there — see "
                    + "ZoneMatchFlow.CapturedCountdownNoTimer)"),
            ("unk21_inmatch_state", ZoneMatchFlow.InMatchState(true), 4,
                "the captured packet, packets_1119_53544.log L2362: cf 15 00 01, byte-identical. "
                    + "gas_packet_parser.c case 0x15 -> FUN_140495b50, one u8 -> singleton+0x99"),
            ("unk17_gamemode_reset", ZoneMatchFlow.GameModeReset(), 3,
                "gamemode.ts 0xcf1100 — no payload; clears the Unk16 trio + the +0x10 valid flag"),
            ("unk20_banner", ZoneMatchFlow.Banner(60), 37,
                "gamemode.ts 0xcf1400 — 2 strings + u32; the client hard-codes "
                    + "(\"BR.MatchStart\",\"BR.Second\",N)"),
            ("victoryscreen_UNPROVEN", ZoneMatchFlow.VictoryScreen(1), 7,
                "gamemode.ts 0xcf1800 — 1 u32. UNPROVEN: no capture, and the TS server never "
                    + "sends it"),
            ("deathinfo_UNPROVEN", ZoneMatchFlow.DeathInfo(2, "Player"), 30,
                "gamemode.ts 0xcf0400 — u32, bool, string, 3 u32. UNPROVEN, same standing"),
            ("textalert", ZoneMatchFlow.TextAlert("Game already started."), 28,
                "capture-proven: 11 31 00 | u32 21 | \"Game already started.\" (menu_lobby_flow.md "
                    + "t 36.668)"),
            ("drop_updatelocation",
                ZoneMatchFlow.UpdateLocation(
                    StagingX, ZoneMatchFlow.DropAltitudeFrom(StagingY), StagingZ),
                38,
                "clientUpdate.ts 0x110a00 — 2 float4 + bool + u8 + bool; the ALTITUDE is the "
                    + "capture's absolute y = 1500 (round 21), not the TS track's relative +700"),
            ("queue_a704_notify", ZoneMatchQueue.QueueNotify(10, 0), 7,
                "capture-proven: a7 04 | u32 10 | u8 0, and the client's own log names both "
                    + "fields (EVENT_SERVER_QUEUE_EXIT time 10 cancel 0)"),
            ("queue_a708_heartbeat", ZoneMatchQueue.QueueHeartbeat(), 59,
                "capture-proven verbatim blob, 3 identical sends at exactly 1 Hz"),
            ("queue_a70a_marker", ZoneMatchQueue.PhaseMarker(), 48,
                "capture-proven bytes, meaning UNKNOWN: 45 zeros + trailing 01"),
            ("queue_dd03_loadingaudio", ZoneMatchQueue.LoadingAudio(), 18,
                "capture-proven: dd 03 | u32 12 | \"KotK_Loading\""),

            // ---- WAVE r23-match-drop. Four NEW rows, no existing row touched. Three gas HUD -----
            // labels for the widget that used to freeze, and the count value that hides the badge.
            ("unk15_gas_revealing_safezone",
                ZoneMatchFlow.CountdownLabel(45, LabelRevealingSafeZone), 39,
                "same 0xcf0f00 shape; label 14153 BR.RevealingSafeZone = \"Revealing safe zone "
                    + "in\" (CodeStringMappings 2017 -> lookup2(Global.Text.14153) -> en_us_data)"),
            ("unk15_gas_advances_in",
                ZoneMatchFlow.CountdownLabel(45, LabelGasAdvancesIn), 35,
                "label 14151 BR.GasAdvancesIn = \"Gas advances in\" — retail's own HUD text"),
            ("unk15_gas_is_spreading",
                ZoneMatchFlow.CountdownLabel(465, LabelGasIsSpreading), 36,
                "label 14152 BR.GasIsSpreading = \"Gas is spreading!\""),
            // ---- WAVE r24-hud-match. The hide sentinel is -1, not 255. The row is RENAMED so ----
            // that the dump-diff cannot quietly absorb a byte change in a file that kept its name:
            // `playersremaining_hidden` (cf 09 00 | ff 00 00 00) DISAPPEARS and
            // `playersremaining_hidden_minus1` (cf 09 00 | ff ff ff ff) is new.
            ("playersremaining_hidden_minus1", PlayersRemaining(PlayerCountHidden), 7,
                "-1 = HudPlayerCountWindow.updatePlayersRemaining's hide sentinel. AbcDump prints "
                    + "`pushbyte 255`, but pushbyte's operand is an s8 -> int(v)==-1; the native "
                    + "observable is initialised to the same value (FUN_140096cd0: "
                    + "DAT_142b09848 = 0xffffffff) and the widget's own field is `= -1`. Round "
                    + "23's ff 00 00 00 was DRAWN as \"25 REMAIN\" (click-log hud/badge_wide.jpg)"),
        ];

        // Which levers this dump was produced under. A --dump-match artifact is only comparable to
        // another one taken at the same lever positions, and "the bytes changed" is not a finding
        // if the lever moved — so say it on the line above the bytes.
        Console.WriteLine(
            $"[dump] gas levers: RetailGasTimeline={ZoneGasRetail.RetailGasTimeline} "
                + $"RetailGasDamage={ZoneGasRetail.RetailGasDamage} "
                + $"GasHeatWarning={ZoneGasRetail.GasHeatWarning} | "
                + $"CaptureGasTimeline={CaptureGasTimeline} "
                + $"CaptureGasWireShape={CaptureGasWireShape} "
                + "(RetailGasTimeline false + the two capture levers true = round 27; all five "
                + "false = the round-18 placeholders, byte for byte). ONLY ONE dump file moves "
                + "with RetailGasTimeline: match_safezone_23b_0xcf.bin, whose radius field is "
                + "wave 1's target - a LADDER number that lives in the packet.");

        bool ok = true;

        foreach ((string name, byte[] packet, int expected, string authority) in samples)
        {
            string path = Path.Combine(directory, $"match_{name}_0x{packet[0]:x2}.bin");
            File.WriteAllBytes(path, packet);

            bool sized = packet.Length == expected;
            ok &= sized;

            Console.WriteLine(
                $"[dump] {path} ({packet.Length} bytes, expected {expected}) "
                    + $"{(sized ? "OK" : "*** SIZE MISMATCH ***")}  "
                    + $"{Convert.ToHexString(packet).ToLowerInvariant()}   [{authority}]");
        }

        // The schedule as seconds from world entry, so a click-tester knows when each shrink is due
        // without waiting out a 16½ minute run to find out. Purely derived from the phase table.
        int clock = 0;
        float radius = InitialRadius;

        foreach ((GasPhase phase, int index) in Phases.Select((p, i) => (p, i)))
        {
            int advanceStart = clock + (int)(phase.HoldMs / 1000 / TimeScale);
            int advanceEnd = advanceStart + (int)(phase.AdvanceMs / 1000 / TimeScale);

            Console.WriteLine(
                $"[dump] gas phase {index + 1}/{Phases.Length}: hold {radius:0} until "
                    + $"T+{advanceStart}s, then shrink to {phase.Radius:0} by T+{advanceEnd}s, "
                    + $"{phase.DamagePerTick} damage/tick outside");

            clock = advanceEnd;
            radius = phase.Radius;
        }

        Console.WriteLine(
            $"[dump] gas phase table: {Phases.Length} phases, radius {InitialRadius:0} -> "
                + $"{string.Join(" -> ", Phases.Select(p => $"{p.Radius:0}"))}, total "
                + $"{clock}s, damage/tick "
                + $"{string.Join("/", Phases.Select(p => p.DamagePerTick))}");

        Console.WriteLine($"[dump] match packet sizes {(ok ? "all match" : "DO NOT MATCH")}");

        SimulateMatch(centreX, centreZ);
    }

    /// <summary>
    /// Runs a whole match through the real phase machine (<see cref="AdvanceRing"/>) against a fake
    /// 1 Hz clock, and reports when the ring reaches the Z2 spawn.
    ///
    /// <para>
    /// This is not a unit test dressed up as a dump: the phase machine is the only non-trivial
    /// arithmetic in the file, its bugs are all of the "off by one phase" or "interpolates from the
    /// wrong radius" kind, and the alternative way to find one is a 16½ minute click-test. It also
    /// answers the question every click-test of this feature starts with — "how long until the gas
    /// can actually reach me if I stand still?" — from the data rather than from a guess.
    /// </para>
    /// </summary>
    private static void SimulateMatch(float centreX, float centreZ)
    {
        // The Z2 transfer spawn (ZoneWorldTransfer SpawnX/SpawnZ). A player who never moves.
        const float SpawnX = -32.26f, SpawnZ = 290.21f;

        double distance = Math.Sqrt(
            ((SpawnX - centreX) * (SpawnX - centreX)) + ((SpawnZ - centreZ) * (SpawnZ - centreZ)));

        var match = new GasRing();
        match.Reset();
        match.PhaseIndex = 0;
        match.CurrentRadius = InitialRadius;
        match.RadiusAtAdvanceStart = InitialRadius;

        var clock = new DateTime(2026, 8, 15, 0, 0, 0, DateTimeKind.Utc);
        match.PhaseStateStart = clock;

        int firstDamageTick = -1;
        int health = FullHealth;
        int deathTick = -1;
        int ticks = 0;

        // Two hours of simulated seconds — comfortably past the 990 s the table needs, so the
        // "parked" end state is exercised too.
        for (; ticks < 7200 && match.PhaseIndex < Phases.Length; ticks++)
        {
            clock = clock.AddSeconds(1);
            AdvanceRing(match, clock);

            if (match.PhaseIndex >= Phases.Length)
            {
                break;
            }

            if (distance > match.CurrentRadius && health > 0)
            {
                if (firstDamageTick < 0)
                {
                    firstDamageTick = ticks;
                }

                health = Math.Max(
                    0, health - Phases[Math.Min(match.PhaseIndex, Phases.Length - 1)].DamagePerTick);

                if (health == 0 && deathTick < 0)
                {
                    deathTick = ticks;
                }
            }
        }

        Console.WriteLine(
            $"[dump] simulated match at {TimeScale}x: ring parked after {ticks} ticks, final radius "
                + $"{match.CurrentRadius:0} (table says {Phases[^1].Radius:0})");

        Console.WriteLine(
            firstDamageTick < 0
                ? $"[dump] a player standing at the Z2 spawn ({distance:0} units out) is NEVER "
                    + "reached by the gas — walk away from the centre to test damage"
                : $"[dump] a player standing at the Z2 spawn ({distance:0} units out) first takes "
                    + $"damage at T+{firstDamageTick}s and dies at T+{deathTick}s. Set "
                    + "H1Z1_GAS_SPEED to divide those.");
    }

    // =============================================================================================
    //  ROUND 21 (r21-retail-data) — THE GAS EVIDENCE LEDGER
    //
    //  The brief asked this wave to find retail's radius ladder, initial radius and gas damage in
    //  the 2017 data or in the client. THEY ARE NOT THERE, and that is a finding rather than a
    //  failure. What was searched, exhaustively:
    //
    //    * research/data_2017\ — 282 client datasheets. No Gas/Toxic/Ring/Shrink/Ruleset
    //      config sheet exists. GameModeDefinitions.txt (12 rows) carries only ID / DESIGN_NAME /
    //      GAME_MODE_TYPE_ID / UI_TAG; GameModePropertyMappingDefinitions.txt (31 rows) carries
    //      only DefaultProfile=270 and a GameModeKeyString per ruleset. No radius, no timer, no
    //      damage figure anywhere. ClientTimerDefinitions.txt is header-only.
    //    * The gas STRINGS are all there and are only strings: CodeStringMappings.txt has
    //      BR.ChokedOnToxicGas 13393, BR.InToxicGas 11125, BR.GasAdvancesIn 14151,
    //      BR.GasIsSpreading 14152, BR.ReleasingGas 11120, BR.RevealingSafeZone 14153,
    //      BR.SafeZoneAnnounce 11102. Resources.txt id 611 "ResourceToxicity" is a CLIENT-side
    //      meter (MAX_VALUE 180000, REGEN_PER_MS 1, tick 1000 ms), not the ring.
    //    * RuntimeData\2017 and the TS reference's 2017/dataSources: 4 item sheets and
    //      dynamicappearance. Nothing. data/2016/dataSources/ServerGameRules.json names the
    //      BattleRoyale ruleset and CONTENT_PACK_ID 114 and carries no numbers.
    //    * the reference implementation's 172-command console registry has `modegas` and `toxicgas` — proving the
    //      values live on the reference server, which we have no source for — and no ring/radius/shrink
    //      command at all.
    //    * ghidra-knowledge 02, section 4: "Damage is entirely server-side: the client only
    //      renders the ring/toast." So no client build of any generation can hold these numbers.
    //
    //  ONE positive datasheet result this wave: GameModeDefinitions.txt row 13 is
    //  `13^BR.Z2^1^SoloDoloZ2^`, which CONFIRMS the GameMode trio this file sends as
    //  Unk16 {13, 1, 1} — 13 = GAME_MODE_ID BR.Z2, 1 = GAME_MODE_TYPE_ID. That trio was marked
    //  INFERRED in the round-20 capture work; it now has a datasheet behind it.
    // =============================================================================================

    /// <summary>
    /// Prints, at every boot, exactly which gas numbers are still guesses and what would pin each
    /// one. It exists because the alternative — a report nobody re-reads — is how a placeholder
    /// becomes folklore. Nothing here changes a byte.
    /// </summary>
    public static void GasEvidenceSelfCheck()
    {
        // ROUND 28 - the retail ladder, its anchors and its grades, first: it is what is actually
        // running, and the reference implementation's-capture ledger below it is now the OFF-switch's provenance.
        ZoneGasRetail.BootLadder();

        Console.WriteLine(
            "[GAS] evidence: PROVEN from the capture (149 cf0100 packets, 262 s) — shrink "
                + "3.8635 u/s at r~600, 100 ms cadence while advancing / 1000 ms while holding, "
                + "the ring CENTRE MOVES during an advance (+0.42 / -2.57 u/s), wire shape "
                + "w=1.0 + u32 ms-to-next + u32 0, observed hold radii 576.900 and 480.375.");

        Console.WriteLine(
            ZoneGasRetail.RetailGasTimeline
                ? $"[GAS] ⚠ STILL GUESSES ({Phases.Length}-wave RETAIL table): (1) the RADIUS "
                    + $"LADDER {string.Join("/", Phases.Select(phase => phase.Radius.ToString("0")))} "
                    + $"and (2) InitialRadius {InitialRadius:0} are DERIVED (see the boot ladder "
                    + "above), not published anywhere; (3) the per-wave DAMAGE is SECONDARY (one "
                    + "2018 community guide) and the toxicity DECAY rate is ours alone; (4) the "
                    + $"{ZoneGasRetail.HoldSeconds}s holds are solved from a GUESSED match length "
                    + "and disagree with the capture's [29.0, 45.3] s bound; (5) the two anchors "
                    + "2:00 / 4:30 are INFERRED backwards from the 2017-11-15 patch note, and an "
                    + "Apr-2017 dev line suggests PS3 was SLOWER than 4:30."
                : $"[GAS] ⚠ STILL GUESSES ({Phases.Length}-phase reference implementation table): (1) the RADIUS "
                    + $"LADDER {string.Join("/", Phases.Select(phase => phase.Radius.ToString("0")))} "
                    + $"and (2) InitialRadius {InitialRadius:0} are kotkgasmanager.ts's, and the "
                    + "capture's two observed radii match NO row in it — that TS file is "
                    + "demonstrably not what the reference implementation's live server runs. (3) DAMAGE/tick "
                    + $"{string.Join("/", Phases.Select(phase => phase.DamagePerTick))} is TS-only: "
                    + "the capture has ZERO 0xf7 heat warnings and zero gas damage in 262 s. "
                    + "(4) HoldMs 45 s is measured but only BOUNDED to [29.0, 45.3]. (5) The ring "
                    + "CENTRE roll is a fixed seed here, not retail's per-match random.");

        Console.WriteLine(
            "[GAS] to pin them, in order of cheapness: (a) one capture of a full KOTK match on the "
                + "captured reference server from lobby to death — the ladder falls straight out of the "
                + "cf0100 radii and the damage out of the health ResourceEvent + 0xf7 pair; "
                + "(b) failing that, the reference's `modegas` / `toxicgas` console commands print or set the "
                + "server-side values (172-command registry, menu_lobby_flow.md section 6); "
                + "(c) a 2018-era GameModePropertySet dump would give the ids but still not the "
                + "values — data_pack's 573 mapping rows carry ids only. Nothing in any client "
                + "datasheet on this machine will ever answer this.");
    }
}
