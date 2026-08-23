namespace LoginServer.Zone;

// DeathCause lives in ZoneEndgame.cs (round-28 merge: one table; Gas = 0x42).

/// <summary>
/// <b>Retail Pre-Season 3 gas: the timeline, the wave ladder, the damage ramp and toxicity.</b>
///
/// <para>
/// Everything in this file is a NUMBER. The mechanism — the phase machine, the interpolation, the
/// walking centre, the packet writers — stays in <see cref="ZoneMatch"/> and is untouched by this
/// wave. That split is deliberate and is the same one <see cref="ZoneMatch"/>'s own "tunable block"
/// banner draws: a wave that changes what the gas DOES is a different, riskier wave from one that
/// changes what the gas is SET TO.
/// </para>
///
/// <para>
/// <b>WHAT THE PLAYER SEES with the defaults below.</b> No anti-cheat toast, ever (round 28's bug —
/// see <see cref="GasHeatWarning"/>). The countdown widget top-right reads "Revealing safe zone in
/// 1:59" from the moment they leave the plane; at <b>2:00</b> the green circle appears on the map
/// and the widget flips to "Gas advances in 2:29"; at <b>4:30</b> the gas starts moving and the
/// widget reads "Gas is spreading!". Standing in it costs 0.9 % of max health a second in wave 1
/// and 6 % a second in waves 8-10, and the toxicity meter fills at 1/s until, at 100, every one of
/// those figures jumps (1.3 % → 9 %).
/// </para>
///
/// <para>
/// <b>EVIDENCE GRADE, per number.</b> Only two timings have primary backing and both are INFERRED
/// backwards from a LATER patch note; every radius and every hold is a GUESS this file derives and
/// says so at boot. See <c>docs\retail-ps3\00-SPEC.md</c> §B1 and
/// <c>docs\retail-ps3\01-web-research.md</c> §2.3.
/// </para>
/// </summary>
internal static class ZoneGasRetail
{
    // =============================================================================================
    //  THE THREE SWITCHES (wave r28-retail-gas)
    // =============================================================================================

    /// <summary>
    /// <b>THE BUG. <c>0xf7 PlayerHeatWarning</c> is NOT the gas toast — it is the ANTI-CHEAT
    /// toast</b>, and this server sent one every 5 seconds to every player standing in the gas.
    ///
    /// <para>
    /// PROVEN from the client's own bytecode (<c>03-client-match-flow.md</c> C6, from
    /// <c>out/playerheatwarning_handler.c FUN_14040b840</c> + locale resolution): level 0 resolves
    /// to locale <b>15650</b> <i>"We are detecting unfair play, please change your actions to avoid
    /// penalties."</i>, level 1 to <i>"You are being removed from the game for unfair play."</i>
    /// and level 2 to the account-lock text. There is no gas string anywhere in that handler.
    /// </para>
    /// <para>
    /// The REAL in-gas warning is client-local and needs no packet at all (C5): the client polls
    /// <c>isInGas = radius &gt; 0 &amp;&amp; dist &gt; radius</c> at 1 Hz off the <c>cf 01</c> ring
    /// we already send, draws <c>BR.InToxicGas</c> itself and points the arrow at the safe zone at
    /// 5 Hz. So switching this OFF removes a false accusation and loses nothing.
    /// </para>
    /// <para>
    /// It came from the reference implementation's TS server (<c>kotkgasmanager.ts:214</c>), which is where the whole
    /// belief "0xf7 is the in-gas toast" came from; the reference implementation's LIVE capture contains
    /// <b>zero</b> <c>0xf7</c> packets in 262 s, which was already a hint. <c>true</c> restores the
    /// round-18..27 behaviour exactly.
    /// </para>
    /// </summary>
    internal const bool GasHeatWarning = false;

    /// <summary>
    /// <b>True (default): the retail Pre-Season 3 timeline</b> — reveal at 2:00, first movement at
    /// 4:30, ten waves, whole sequence ~24½ minutes. False: the round-27 reference implementation timeline
    /// (<c>ZoneMatch.CapturePhases</c>, six phases, first movement at 45 s), byte for byte.
    ///
    /// <para>
    /// It also gates the RESERVE half of the reveal: with this on, phase 0's <c>cf 02</c> safe-zone
    /// circle is withheld until T+2:00 (the client draws no green circle before then, which is what
    /// "the first safe zone is revealed at 2:00" MEANS), and the countdown widget counts down to
    /// that moment on label 14153 before flipping to 14151. With it off the circle goes out in the
    /// drop burst exactly as it did in round 27.
    /// </para>
    /// </summary>
    internal const bool RetailGasTimeline = true;

    /// <summary>
    /// <b>True (default): gas damage is a PERCENTAGE of max health per second, by wave, with a
    /// toxicity meter that raises every figure once it fills.</b> False: the flat
    /// <c>damagePerTick</c> column of whichever phase table is in force (100/200/400/700/1000/1500),
    /// which is the reference implementation's TS number and has never had any retail backing.
    ///
    /// <para>
    /// It also turns on the <c>ResourceEvent</c> (<c>0x8e</c>) that moves the health BAR. Round 18's
    /// gas deliberately did not send one because the shape was unproven; <see cref="ZoneCombat"/>
    /// has since shipped and click-proven <see cref="ZoneCombatWire.ResourceEventUpdate"/> for
    /// bullet damage, so the gas now uses the same writer rather than a second guess at it.
    /// </para>
    /// </summary>
    internal const bool RetailGasDamage = true;

    /// <summary>
    /// <b>True (default): NOTHING gas-shaped is on the map until the gas actually starts
    /// moving.</b> Before <see cref="FirstMoveSeconds"/> the live ring goes out with
    /// <b>radius 0</b> instead of the phase-0 radius; from the first movement onward it carries the
    /// real radius, shrinking, exactly as it did before. False = the 40118d9 behaviour (a live
    /// ring with radius 4200 from the drop).
    ///
    /// <para>
    /// <b>THE CLICK-TEST REPORT (2026-08-22 08:45, build 40118d9).</b> <i>"The gas is already on the
    /// map — it shouldn't be on the map until it starts moving and closing in on the circle."</i>
    /// The decoded server log has <c>[GAS] phase 1/10 hold, radius 4200</c> from T+0, i.e. a live
    /// <c>cf 01</c> with a radius &gt; 0 from the first frame of the descent — and the client
    /// renders that as the map's fog mask (everything outside 4200 shaded) and as the in-world gas
    /// volume. Retail shows no gas at all until 4:30: only the green safe-zone circle from the 2:00
    /// reveal and the "Gas advances in" countdown.
    /// </para>
    ///
    /// <para>
    /// <b>WHY RADIUS 0 AND NOT "SEND NOTHING" — decided from the client, three ways.</b>
    /// </para>
    /// <list type="number">
    /// <item><b>The map.</b> <c>MapWindow.setFog</c> (<c>MapWindow.disasm.txt</c> method 819) opens
    /// with <c>m_greenness.visible = !(radius == 0)</c> — the fog mask is HIDDEN, by name, on
    /// exactly this value. Everything after that line only scales and positions a mask nobody can
    /// see. So a <c>cf 01</c> with radius 0 leaves the map clean, deterministically, rather than
    /// relying on a mask the client happens not to have drawn yet.</item>
    /// <item><b>The world.</b> The per-frame gas volume update
    /// (<c>gamemode_hud_gate_gastick2_20260814.c</c>, <c>FUN_14049a110</c>) opens with
    /// <c>if (*(float *)(param_1 + 0x50) != 0.0)</c> — singleton +0x50 IS the <c>cf 01</c> radius —
    /// and returns without touching the effect otherwise. No radius, no gas cloud.</item>
    /// <item><b>The HUD.</b> The <c>cf 01</c> handler itself (<c>gas_family_subhandlers.c</c>,
    /// <c>FUN_1404970c0</c>) ends with <c>if (radius == 0.0) FUN_1417829c0(DAT_142b06ea0);</c> —
    /// the HUD ring reset (C5). That is the SAME call the client's own loading-screen wipe makes
    /// (<c>FUN_140491fc0</c>: <c>+0x50 = 0; +0x70 = 0; FUN_1417829c0(...); +0x90 = 0;</c>), so
    /// radius 0 is not a value we invented for the client — it is the client's own idea of "no gas
    /// yet", and it is idempotent.</item>
    /// </list>
    /// <para>
    /// The <b>countdown widget is untouched</b> by any of this: it is <c>cf 0f</c> (C3,
    /// <c>FUN_1404959e0</c>), a separate sub with its own singleton field (+0x38), so "Revealing
    /// safe zone in 1:59" / "Gas advances in 2:29" keep running while the ring says 0. And
    /// <c>isInGas = radius &gt; 0 &amp;&amp; dist &gt; radius</c> (C5) is FALSE for every player at
    /// radius 0, which is the same answer the server now gives itself — see
    /// <c>ZoneMatch.GasTick</c>'s <c>ring.GasMoving</c> damage gate.
    /// </para>
    /// <para>
    /// <b>C14 (re-send after a loading screen) follows the same rule</b> and gets it for free: the
    /// entry burst and the 15 s re-broadcast both build their ring through
    /// <c>ZoneMatch.CurrentRing</c>, which is where the radius is masked. A client that loads in at
    /// T+90 s is re-sent radius 0 — which is exactly the state its own <c>ClientLoading</c> wipe
    /// just put it in, so the re-send is true rather than merely harmless.
    /// </para>
    /// <para>
    /// <b>the reference implementation's capture cannot settle this</b> and is not allowed to: he joined matches
    /// already in progress, so all 149 of the reference's <c>cf 01</c> packets are from a gas that was already
    /// moving (radii 645 → 576, every one &gt; 0) and the reference capture contains <b>no</b> <c>cf 02</c>
    /// at all. What the reference server did in the first 4½ minutes of a match is simply not in the capture.
    /// See the report §2.
    /// </para>
    /// </summary>
    internal const bool RetailGasHiddenUntilMove = true;

    /// <summary>
    /// ROUND 29 (click 09:34 → 12:05, fog-semantics-report.md §5): with RetailGasHiddenUntilMove the
    /// pre-move <c>cf 01</c> carried radius 0 — and the white "follower" (a bloomed streak with a
    /// dark core that shares the toxic-gas volume's Fog_fxh shader) appeared for the first time in
    /// the first session that sent those radius-0 rings (09:34); the 08:45 session, which sent
    /// radius 4200 from the drop, had none. So before the first move the server now sends NO ring
    /// packet at all — the client's own initial state is "no gas" without being told. The cf 02
    /// green circle at 2:00 is unaffected. OFF = r28's radius-0 rings.
    /// </summary>
    internal const bool NoRingBeforeMove = true;

    /// <summary>
    /// <b>True (default): the green <c>cf 02</c> circle is drawn where the gas is closing TO, not
    /// where it started from.</b> False = the 40118d9 bytes.
    ///
    /// <para>
    /// <b>THE BUG.</b> <c>ZoneMatch.SafeZone</c> wrote <c>match.CenterX/CenterZ</c> — the ring's
    /// CURRENT centre — beside <c>Phases[index].Radius</c>, the TARGET radius. Those two numbers
    /// are from different moments. Since round 27 the ring's centre WALKS during a shrink
    /// (<see cref="ZoneMatch.MovingRingCentre"/>), and the live N=2 bot run for this wave logged
    /// wave 1 walking <b>1,176 m</b> — so the circle the player was told to run to was concentric
    /// with where the gas started, and the gas then closed somewhere else entirely. C13 is explicit
    /// that <c>cf 02</c> is <i>the green TARGET circle</i>; a target that is not the destination is
    /// simply the wrong number.
    /// </para>
    /// <para>
    /// <b>THE FIX, and why it also moves WHEN the destination is chosen.</b> The destination of a
    /// shrink used to be rolled at the instant the shrink BEGAN (<c>NextCentre</c>, called on the
    /// Hold → Advance transition), which is two and a half minutes AFTER the circle is revealed —
    /// so at reveal time there was no destination to draw. It is now rolled when the phase's HOLD
    /// begins, which is the same tick that reveals the circle: the 2:00 reveal for wave 1, and the
    /// completion of the previous advance for waves 2-10. The roll itself is unchanged in value —
    /// <c>NextCentre</c> is seeded on <c>(GasSeed, matchNumber, phaseIndex)</c> and reads only
    /// <c>CurrentRadius</c>, which a hold never changes — so <b>the gas walks exactly where it
    /// walked before</b>; only the moment the number is known, and the centre inside <c>cf 02</c>,
    /// change. The <c>cf 01</c> ring is untouched at both lever positions.
    /// </para>
    /// <para>
    /// <b>Evidence standing.</b> the reference implementation's capture cannot check this: it contains <b>zero</b>
    /// <c>cf 02</c> packets in 262 s (<c>out\zonedecode_gas\gas_cf_timeline.txt</c>) because he
    /// joined mid-advance and no phase transition happened while it was running. The claim rests on
    /// C13 (PROVEN: <c>cf 02</c> is the target circle, <c>cf 01</c> the fog mask) plus the fact that
    /// our own walking centre made the two disagree. Containment still holds — <c>NextCentre</c>
    /// draws the destination from the disc that keeps the new circle wholly inside the old one — so
    /// a player already inside the green circle is never stranded by it moving.
    /// </para>
    /// </summary>
    internal const bool RetailSafeZoneAtDestination = true;

    // =============================================================================================
    //  THE ANCHORS — the only two timings with a primary source behind them
    // =============================================================================================

    /// <summary>
    /// <b>2:00 — when the first safe zone is revealed</b>, measured from the match-start moment
    /// (the drop / splash), which is <c>SharedMatch.MatchStartedAt</c> and therefore the gas ring's
    /// own phase-0 <c>PhaseStateStart</c>.
    ///
    /// <para>
    /// <b>INFERRED (PROVEN for the Jun–Nov 2017 window).</b> The 2017-11-15 patch notes say
    /// verbatim <i>"First safe zone is now revealed after 45 seconds, instead of 2 minutes."</i>
    /// [S22] — so 2:00 was the value that patch REPLACED, and it held at least back to the 6/29
    /// gas revamp. Nothing published names Pre-Season 3's value directly; 2:00 is the nearest
    /// primary number and nothing suggests 3/8 differed. <c>00-SPEC.md</c> §B1 row 2.
    /// </para>
    /// </summary>
    internal const int RevealSeconds = 120;

    /// <summary>
    /// <b>4:30 — when the gas first MOVES.</b>
    ///
    /// <para>
    /// <b>INFERRED / SECONDARY.</b> Same sentence pair from 2017-11-15: <i>"Gas begins moving after
    /// 2 minutes and 15 seconds, instead of 4 minutes and 30 seconds."</i> [S22]. The complication
    /// is that a Reddit Q&amp;A on 2017-04-11 — one month AFTER this build — has a dev saying
    /// <i>"We will be speeding up the gas a bit"</i> [S12], so Pre-Season 3 was probably
    /// <b>slower</b> than 4:30, and a Jan-2018 community guide describes a system where the first
    /// wave starts 5 minutes after the reveal (i.e. 7:00) [S42]. 4:30 is the low end of that window
    /// and the only value with a patch note behind it. <c>00-SPEC.md</c> §B1 row 3.
    /// </para>
    /// </summary>
    internal const int FirstMoveSeconds = 270;

    /// <summary>Ten waves. <b>SECONDARY</b>: the Jan-2018 Steam guide [S42] lists ten, and the
    /// population-based phase SKIPPING that could shorten that is a 6/29 feature [S17], so on this
    /// build every match runs all ten.</summary>
    internal const int WaveCount = 10;

    // =============================================================================================
    //  THE LADDER — derived, and every number in it is a GUESS
    // =============================================================================================

    /// <summary>
    /// Ring shrink speed, units per second. <b>PROVEN</b>, and the one measured number the whole
    /// ladder is built on: 124 consecutive <c>cf 01</c> packets from the reference implementation's live server each
    /// carry a radius exactly 0.38635 smaller than the last, 100 ms apart
    /// (<c>out\wave20260820\gas_timeline.md</c> §4). Measured at radius ≈ 600 only — applying it to
    /// a 4200 → 2640 shrink is the biggest extrapolation in this file, and it is what makes wave 1
    /// take nearly seven minutes.
    /// </summary>
    internal const float ShrinkSpeed = 3.8635f;

    /// <summary>
    /// Radius of the last ring. <b>GUESS.</b> Nothing published names it; 40 units is what both the
    /// reference implementation TS table and this server's round-18 placeholders end on, it is small enough to force
    /// the last fight ("just the middle" [S12][S38]), and it keeps the OFF and ON ladders ending in
    /// the same place so a click-test can compare them.
    /// </summary>
    internal const float FinalRadius = 40f;

    /// <summary>
    /// The wall-clock budget the holds are solved for, in seconds from match start. <b>GUESS</b>,
    /// chosen at the top of the 20–25 minute band the research doc gives for a Pre-Season 3 match
    /// (<c>01-web-research.md</c> §2.6: no published number; the Fight-for-the-Crown showcase match
    /// of this era is the only observation).
    ///
    /// <para>
    /// <b>Why the top and not the middle — the arithmetic is forced.</b> At a fixed linear shrink
    /// speed the total time spent shrinking depends ONLY on the total radius drop, not on how the
    /// ladder is shaped: <c>(4200 − 40) / 3.8635 = 1077 s</c>, no matter how the ten waves divide
    /// it. Add the 270 s before the first movement and 1,347 s = 22½ minutes is gone before a
    /// single hold. So the free variable is the holds alone, and they get whatever is left — which
    /// is why they come out SHORT (see <see cref="HoldSeconds"/>) and why this is the one number to
    /// revisit the moment a real Pre-Season 3 match is timed.
    /// </para>
    /// </summary>
    internal const int TargetTotalSeconds = 1490;

    /// <summary>
    /// The ten target radii, geometric from <see cref="ZoneMatch.InitialRadius"/> (4200, "the whole
    /// map is safe") down to <see cref="FinalRadius"/>. <b>GUESS.</b>
    ///
    /// <para>
    /// A constant ratio per wave (0.628 here) is the standard battle-royale ladder and the only
    /// shape with a reason behind it: it makes each wave cost the same FRACTION of the safe area,
    /// so the pressure is even. The map extent is what fixes the top of it — Z2 runs x −4080..4073
    /// and z −4998..4043, so a 4200 circle covers the full width and all of the playable height.
    /// </para>
    /// </summary>
    private static readonly float[] LadderRadii = BuildRadii();

    /// <summary>Milliseconds each wave's shrink takes: its radius drop ÷ <see cref="ShrinkSpeed"/>,
    /// rounded to the reference's own 100 ms advance-tick granularity. <b>INFERRED</b> from one
    /// PROVEN rate.</summary>
    private static readonly int[] LadderAdvanceMs = BuildAdvanceMs();

    /// <summary>
    /// Seconds the ring holds between waves 2..10. <b>GUESS, and a DERIVED one</b> — it is whatever
    /// <see cref="TargetTotalSeconds"/> has left after <see cref="FirstMoveSeconds"/> and the nine
    /// shrinks, split evenly, floored to a whole second and never below 5.
    ///
    /// <para>
    /// It comes out at about <b>15 s</b>, which is SHORTER than anything observed: the capture
    /// bounds the captured reference server's hold to [29.0, 45.3] s. That disagreement is real and is the
    /// honest consequence of pinning the shrink speed at 3.8635 u/s (see
    /// <see cref="TargetTotalSeconds"/>) — a retail match cannot contain both a 1,077-second total
    /// shrink and minute-long holds. One of the two must be wrong for Pre-Season 3, and the next
    /// full-match capture decides which. Uniform rather than per-wave because the capture "gives no
    /// reason to think phases differ from each other" and nine guesses are worse than one.
    /// </para>
    /// </summary>
    internal static readonly int HoldSeconds = SolveHoldSeconds();


    // =============================================================================================
    //  DAMAGE + TOXICITY
    // =============================================================================================

    /// <summary>
    /// Percentage of MAX health lost per second while in the gas, wave 1 → 10. <b>SECONDARY</b> —
    /// the Jan-2018 Steam guide "H1Z1 Toxic Gas" [S42], which is the only published table anywhere
    /// and describes the toxicity-era system this build ran.
    /// </summary>
    internal static readonly float[] DamagePercentPerSecond =
        [0.9f, 1.0f, 1.2f, 1.5f, 2.0f, 2.7f, 4.0f, 6.0f, 6.0f, 6.0f];

    /// <summary>
    /// The same table at <b>100 toxicity</b>. Same source [S42], which calls it "DOUBLE damage" —
    /// its own numbers are not literally double (0.9 → 1.3 is ×1.44, 6.0 → 9.0 is ×1.5), and the
    /// TABLE is what ships: a quoted table beats a quoted adjective.
    /// </summary>
    internal static readonly float[] ToxicDamagePercentPerSecond =
        [1.3f, 1.6f, 1.8f, 2.3f, 3.0f, 4.0f, 6.0f, 9.0f, 9.0f, 9.0f];

    /// <summary>Toxicity gained per second standing in the gas. <b>SECONDARY</b> [S42]: "Every 1
    /// second you're in the gas, you gain 1 Toxicity."</summary>
    internal const float ToxicityPerSecond = 1f;

    /// <summary>The cap, and the threshold at which <see cref="ToxicDamagePercentPerSecond"/> takes
    /// over. <b>SECONDARY</b> [S42]: "At 100 Toxicity your character will begin to take DOUBLE
    /// damage from all gas sources."</summary>
    internal const float ToxicityMax = 100f;

    /// <summary>
    /// Toxicity lost per second OUTSIDE the gas. <b>GUESS</b>, and named as one: no source of any
    /// grade states a decay rate, or even that it decays at all rather than persisting for the
    /// match. 1/s mirrors the gain, which is the least surprising choice and the easiest to reason
    /// about at a click-test ("ten seconds out of the gas undoes ten seconds in it").
    /// </summary>
    internal const float ToxicityDecayPerSecond = 1f;

    /// <summary>Health units lost in one second in the gas, for a given wave and toxicity.</summary>
    /// <param name="wave">0-based wave index; clamped to the table.</param>
    /// <param name="toxicity">The player's current toxicity, 0..<see cref="ToxicityMax"/>.</param>
    /// <param name="fullHealth"><see cref="ZoneMatch.FullHealth"/> — 10000 units = 100 HP, so one
    /// percent of max health is 100 units.</param>
    internal static int DamageUnits(int wave, float toxicity, int fullHealth)
    {
        int index = Math.Clamp(wave, 0, DamagePercentPerSecond.Length - 1);

        float percent = toxicity >= ToxicityMax
            ? ToxicDamagePercentPerSecond[index]
            : DamagePercentPerSecond[index];

        return (int)MathF.Round(percent * fullHealth / 100f);
    }

    /// <summary>
    /// The retail ladder as <see cref="ZoneMatch"/> wants it: radius, hold, advance, and the flat
    /// per-tick damage the OFF damage switch falls back to.
    ///
    /// <para>
    /// The <c>DamagePerTick</c> column is the retail percentage table already converted to health
    /// units, so that a run with <see cref="RetailGasTimeline"/> ON and <see cref="RetailGasDamage"/>
    /// OFF still gets a sane ramp rather than the reference implementation's six-row column read off the end.
    /// </para>
    /// </summary>
    internal static readonly (float Radius, int HoldMs, int AdvanceMs, int DamagePerTick)[] Ladder =
        BuildLadder();

    // NOTE: this field is declared AFTER the damage tables on purpose. Static field initialisers
    // run in TEXTUAL order, and BuildLadder reads DamagePercentPerSecond - declaring it up beside
    // the other ladder fields made it read a null array and threw a
    // TypeInitializationException at boot.

    // =============================================================================================
    //  DERIVATION
    // =============================================================================================

    private static float[] BuildRadii()
    {
        var radii = new float[WaveCount];
        double ratio = Math.Pow(FinalRadius / (double)ZoneMatch.InitialRadius, 1.0 / WaveCount);
        double radius = ZoneMatch.InitialRadius;

        for (int i = 0; i < WaveCount; i++)
        {
            radius *= ratio;

            // Rounded to 5 units so the boot table and the log lines read like a designed ladder
            // rather than a float dump; the last row is pinned so the match always ends on exactly
            // FinalRadius.
            radii[i] = i == WaveCount - 1
                ? FinalRadius
                : (float)(Math.Round(radius / 5.0) * 5.0);
        }

        return radii;
    }

    private static int[] BuildAdvanceMs()
    {
        var advance = new int[WaveCount];
        float from = ZoneMatch.InitialRadius;

        for (int i = 0; i < WaveCount; i++)
        {
            float drop = MathF.Max(0f, from - LadderRadii[i]);

            // 100 ms granularity: the reference emits one cf 01 every 100 ms while advancing, so a
            // finer number could never be observed on the wire.
            advance[i] = Math.Max(100, (int)Math.Round(drop / ShrinkSpeed * 10.0) * 100);
            from = LadderRadii[i];
        }

        return advance;
    }

    private static int SolveHoldSeconds()
    {
        int advanceTotal = 0;

        foreach (int ms in LadderAdvanceMs)
        {
            advanceTotal += ms;
        }

        int left = TargetTotalSeconds - FirstMoveSeconds - (advanceTotal / 1000);
        int holds = Math.Max(1, WaveCount - 1);

        return Math.Max(5, left / holds);
    }

    private static (float Radius, int HoldMs, int AdvanceMs, int DamagePerTick)[] BuildLadder()
    {
        var ladder = new (float, int, int, int)[WaveCount];

        for (int i = 0; i < WaveCount; i++)
        {
            // Wave 1 holds until the FIRST MOVEMENT anchor (4:30); every later wave holds for the
            // derived, uniform gap. ZoneMatch's phase machine reads HoldMs as "time spent at the
            // PREVIOUS radius before this wave's shrink starts", which is exactly this.
            int holdMs = i == 0 ? FirstMoveSeconds * 1000 : HoldSeconds * 1000;

            ladder[i] = (
                LadderRadii[i],
                holdMs,
                LadderAdvanceMs[i],
                DamageUnits(i, 0f, ZoneMatch.FullHealth));
        }

        return ladder;
    }

    // =============================================================================================
    //  BOOT
    // =============================================================================================

    /// <summary>
    /// Prints the derived ladder at boot with a grade against every row, so nobody can mistake it
    /// for a sourced table. Called from <see cref="ZoneMatch.GasEvidenceSelfCheck"/>.
    /// </summary>
    internal static void BootLadder()
    {
        Console.WriteLine(
            $"[GAS] r28 switches: RetailGasTimeline={RetailGasTimeline} "
                + $"RetailGasDamage={RetailGasDamage} GasHeatWarning={GasHeatWarning}"
                + (GasHeatWarning
                    ? "  *** 0xf7 IS THE ANTI-CHEAT TOAST (locale 15650 \"We are detecting unfair "
                        + "play\") — this is round 28's BUG, switch it back off ***"
                    : "  (0xf7 PlayerHeatWarning is NEVER sent in the gas: it is the anti-cheat "
                        + "\"unfair play\" toast, locale 15650/15651/15663 — PROVEN, "
                        + "03-client-match-flow.md C6. The in-gas warning is client-local off "
                        + "cf 01, C5.)"));

        // Suppressed at BOTH lever positions - see the note under the next #pragma.
#pragma warning disable CS0162
        Console.WriteLine(
            RetailGasHiddenUntilMove
                ? "[GAS] RetailGasHiddenUntilMove ON — NO gas is on the map until it moves at T+"
                    + $"{FirstMoveSeconds}s: every cf 01 before that carries radius 0, which is the "
                    + "client's own \"no gas\" value (MapWindow.setFog hides the fog mask on "
                    + "radius==0; FUN_14049a110 skips the world volume; FUN_1404970c0 calls the HUD "
                    + "reset). The cf 02 green circle still appears at the T+"
                    + $"{RevealSeconds}s reveal, and the countdown widget (cf 0f) is unaffected."
                : "[GAS] RetailGasHiddenUntilMove OFF — the live ring goes out from the drop with "
                    + "radius " + $"{ZoneMatch.InitialRadius:0}, so the map is fogged outside it "
                    + "from T+0 (the 40118d9 behaviour the 2026-08-22 click-test rejected).");

        Console.WriteLine(
            RetailSafeZoneAtDestination
                ? "[GAS] RetailSafeZoneAtDestination ON — the green cf 02 circle is drawn at the "
                    + "DESTINATION of the coming shrink (target centre + target radius). It used "
                    + "to carry the target radius around the ring's CURRENT centre, and since the "
                    + "centre walks (MovingRingCentre) those are different places — wave 1 walks "
                    + "~1 km. C13: cf 02 is the green TARGET circle."
                : "[GAS] RetailSafeZoneAtDestination OFF — the green circle is drawn around the "
                    + "ring's current centre with the coming shrink's radius (the 40118d9 bytes).");

        // ROUND 28 (r28-gas-map-fix), floor clouds. One line so every click log records which
        // cf 01 form was live; the analyst's three levers, none of them moved on a guess.
        Console.WriteLine(
            "[GAS] floor-fog bisect: shape="
                + (ZoneMatch.CaptureGasWireShape ? "capture (w=1.0, u32 ms, u32 0)" : "ts-default "
                    + "(w=0.0, f32 1000, f32 1)")
                + ", centre=" + (ZoneMatch.MovingRingCentre ? "walk" : "fixed")
                + ", d6=" + (ZoneMatch.GasWireAdvanceIntervalMs > 0
                    ? $"{ZoneMatch.GasWireAdvanceIntervalMs} while advancing"
                    : "1000 (TickIntervalMs)")
                + " — UNSETTLED: the white-grey ground fog the 2026-08-22 visual analyst saw at "
                + "T+270.75s appeared around a player the server had 62 m from the centre of a "
                + "4034-unit ring, i.e. SAFE. It is the client's gas VOLUME (FUN_14049a110), fed "
                + "only by cf 01, so one of these three is read differently from how we write it. "
                + "Nothing in our data can say which — tonight's admin capture through one full "
                + "advance is the oracle. Defaults unchanged on purpose.");
#pragma warning restore CS0162

        // Suppressed at BOTH lever positions, the way ZoneMatch's own const levers are: this
        // project builds warning-clean and a bisect that flips a const must not have to decide
        // whether a fresh warning means anything.
#pragma warning disable CS0162
        if (!RetailGasTimeline)
        {
            Console.WriteLine(
                "[GAS] RetailGasTimeline OFF — the round-27 reference implementation timeline is in force "
                    + "(6 phases, first movement 45 s after the drop). The retail ladder below is "
                    + "NOT running.");
        }
#pragma warning restore CS0162

        Console.WriteLine(
            "[GAS] retail PS3 timeline — ANCHORS: safe zone revealed T+"
                + $"{RevealSeconds}s (2:00, INFERRED; PROVEN for Jun-Nov 2017, S22 \"instead of 2 "
                + $"minutes\"), first gas movement T+{FirstMoveSeconds}s (4:30, "
                + "INFERRED/SECONDARY, S22 \"instead of 4 minutes and 30 seconds\"; the Apr-2017 "
                + $"dev line S12 suggests PS3 was SLOWER), {WaveCount} waves (SECONDARY, S42).");

        int clock = FirstMoveSeconds;
        float from = ZoneMatch.InitialRadius;

        Console.WriteLine(
            "[GAS] ⚠ DERIVED LADDER — every radius and every hold below is a GUESS (the wave "
                + "radii and the hold/shrink split were never published; 00-SPEC.md §B1 last row). "
                + $"Solved from: shrink {ShrinkSpeed} u/s (PROVEN, 124 capture packets), initial "
                + $"radius {ZoneMatch.InitialRadius:0} = the Z2 map extent, final radius "
                + $"{FinalRadius:0} (GUESS), whole match ~{TargetTotalSeconds}s (GUESS, the 20-25 "
                + "min band).");

        for (int i = 0; i < WaveCount; i++)
        {
            (float radius, int holdMs, int advanceMs, int flat) = Ladder[i];
            int shrinkStart = clock;
            int shrinkEnd = shrinkStart + (advanceMs / 1000);

            Console.WriteLine(
                $"[GAS]   wave {i + 1,2}/{WaveCount}: hold {from,6:0} until T+{shrinkStart,4}s "
                    + $"({shrinkStart / 60}:{shrinkStart % 60:00}), shrink to {radius,6:0} by T+"
                    + $"{shrinkEnd,4}s ({shrinkEnd / 60}:{shrinkEnd % 60:00}) — "
                    + $"{DamagePercentPerSecond[i]:0.0} %/s in the gas "
                    + $"({flat} units), {ToxicDamagePercentPerSecond[i]:0.0} %/s at 100 toxicity");

            from = radius;
            clock = shrinkEnd + (i == WaveCount - 1 ? 0 : HoldSeconds);
        }

        Console.WriteLine(
            $"[GAS] ladder total: last ring ({FinalRadius:0}) reached at T+{clock}s = "
                + $"{clock / 60}m{clock % 60:00}s. Holds between waves are {HoldSeconds}s — "
                + "DERIVED, and SHORTER than the [29.0, 45.3] s the capture bounds the reference implementation's "
                + "hold to. That is forced arithmetic, not a preference: at a fixed "
                + $"{ShrinkSpeed} u/s the shrinking alone costs "
                + $"{(ZoneMatch.InitialRadius - FinalRadius) / ShrinkSpeed:0}s, so a 20-25 minute "
                + "match has ~150s left for all nine holds. If a real PS3 match is ever timed with "
                + "minute-long holds, the SHRINK SPEED is what is wrong, not the holds.");

        Console.WriteLine(
            RetailGasDamage
                ? "[GAS] retail damage ON: % of MAX health per second by wave "
                    + $"{string.Join("/", DamagePercentPerSecond.Select(p => p.ToString("0.0")))} "
                    + "(SECONDARY, S42) = units "
                    + $"{string.Join("/", Ladder.Select(l => l.DamagePerTick))} of "
                    + $"{ZoneMatch.FullHealth}. Toxicity +{ToxicityPerSecond:0}/s in the gas to "
                    + $"{ToxicityMax:0} (SECONDARY), where the table becomes "
                    + $"{string.Join("/", ToxicDamagePercentPerSecond.Select(p => p.ToString("0.0")))}"
                    + $" %/s; decay {ToxicityDecayPerSecond:0}/s outside is a GUESS (no source "
                    + "states one). Health moves through ZoneCombatWire.ResourceEventUpdate + "
                    + "ClientUpdate.DamageInfo, and a gas death sets DeathCause 0x"
                    + $"{(uint)DeathCause.Gas:x2}."
                : "[GAS] retail damage OFF — the flat damage/tick column is in force.");
    }

    // =============================================================================================
    //  SELF-TEST  (--selftest-match)
    // =============================================================================================

    /// <summary>
    /// Asserts the four things this wave claims, offline: <b>no <c>0xf7</c> in the gas</b>, the
    /// 2:00 / 4:30 anchors, the wave count, and the damage ramp including the toxicity doubling.
    /// Returns the number of FAILURES so <c>--selftest-match</c> can add it to its own count.
    /// </summary>
    internal static int SelfTest()
    {
        Console.WriteLine(
            "[MATCH] --- RETAIL GAS (round 28): no anti-cheat toast, 2:00 reveal, 4:30 first "
                + "movement, 10 waves, % damage ramp + toxicity");

        int failures = 0;

        failures += Expect(
            !GasHeatWarning,
            "GasHeatWarning is OFF - 0xf7 PlayerHeatWarning is the ANTI-CHEAT toast (locale "
                + "15650 \"We are detecting unfair play...\"), NOT the gas toast (PROVEN, "
                + "03-client-match-flow.md C6). Round 18-27 sent one every 5 s to every player "
                + "standing in the gas");

        failures += Expect(
            RevealSeconds == 120,
            $"the safe zone is first revealed at T+{RevealSeconds}s = 2:00 (S22, INFERRED)");

        failures += Expect(
            FirstMoveSeconds == 270,
            $"the gas first MOVES at T+{FirstMoveSeconds}s = 4:30 (S22, INFERRED/SECONDARY)");

        failures += Expect(
            RevealSeconds < FirstMoveSeconds,
            "...and the reveal comes BEFORE the first movement, so a player is shown where to run "
                + $"{FirstMoveSeconds - RevealSeconds}s before the gas starts");

        failures += Expect(
            Ladder.Length == WaveCount && WaveCount == 10,
            $"the ladder has {Ladder.Length} waves (retail: up to 10, S42)");

        failures += Expect(
            Ladder[0].HoldMs == FirstMoveSeconds * 1000,
            $"wave 1 holds the whole {FirstMoveSeconds}s before it shrinks, so the FIRST MOVEMENT "
                + "anchor is the phase table's own number and not a second clock");

        // --- the ladder is monotonic, ends small, and lands in the 20-25 minute band -------------
        bool monotonic = true;
        float previous = ZoneMatch.InitialRadius;
        int total = FirstMoveSeconds;

        for (int i = 0; i < Ladder.Length; i++)
        {
            monotonic &= Ladder[i].Radius < previous;
            previous = Ladder[i].Radius;
            total += Ladder[i].AdvanceMs / 1000;

            if (i < Ladder.Length - 1)
            {
                total += HoldSeconds;
            }
        }

        failures += Expect(
            monotonic,
            $"every wave's ring is strictly smaller than the last ({ZoneMatch.InitialRadius:0} -> "
                + $"{string.Join(" -> ", Ladder.Select(l => l.Radius.ToString("0")))})");

        failures += Expect(
            Math.Abs(Ladder[^1].Radius - FinalRadius) < 0.01f,
            $"the last ring is {Ladder[^1].Radius:0} units - small, and in the map-centre region "
                + "(the ring centre generator is biased to the middle of Z2; \"anywhere on the "
                + "map\" is the 6/29 change and is NOT this build, S38)");

        failures += Expect(
            total is >= 1200 and <= 1500,
            $"the whole sequence lands at T+{total}s = {total / 60}m{total % 60:00}s, inside the "
                + "20-25 minute band a PS3 match is believed to run");

        failures += Expect(
            HoldSeconds >= 5,
            $"there IS a hold between shrinks ({HoldSeconds}s, DERIVED) - a ladder with no holds "
                + "would never let the widget say \"Gas advances in\"");

        // --- the damage ramp ---------------------------------------------------------------------
        int[] expected = [90, 100, 120, 150, 200, 270, 400, 600, 600, 600];
        int[] expectedToxic = [130, 160, 180, 230, 300, 400, 600, 900, 900, 900];
        bool ramp = true;
        bool toxicRamp = true;

        for (int i = 0; i < WaveCount; i++)
        {
            ramp &= DamageUnits(i, 0f, ZoneMatch.FullHealth) == expected[i];
            toxicRamp &= DamageUnits(i, ToxicityMax, ZoneMatch.FullHealth) == expectedToxic[i];
        }

        failures += Expect(
            ramp,
            "the damage ramp is the retail % table in health units: "
                + $"{string.Join("/", expected)} of {ZoneMatch.FullHealth} "
                + $"(= {string.Join("/", DamagePercentPerSecond.Select(p => p.ToString("0.0")))} "
                + "%/s of max HP, SECONDARY S42)");

        failures += Expect(
            toxicRamp,
            $"at {ToxicityMax:0} toxicity every figure jumps: {string.Join("/", expectedToxic)} "
                + "(S42 calls it \"DOUBLE damage\"; its own table is x1.4-x1.5 and the table is "
                + "what ships)");

        failures += Expect(
            DamageUnits(0, ToxicityMax - 1f, ZoneMatch.FullHealth) == expected[0]
                && DamageUnits(0, ToxicityMax, ZoneMatch.FullHealth) == expectedToxic[0],
            $"the jump happens AT {ToxicityMax:0} and not before "
                + $"({ToxicityMax - 1:0} toxicity still costs {expected[0]}, "
                + $"{ToxicityMax:0} costs {expectedToxic[0]})");

        failures += Expect(
            (uint)DeathCause.Gas == 0x42,
            "a gas death carries cause 0x42 (PROVEN cause code, 03-client-match-flow.md C8) in "
                + "MatchState.DeathCause, for r28-retail-endgame's cf 04 writer to read");

        failures += SelfTestLiveClock();

        return failures;
    }

    /// <summary>
    /// Drives the REAL ring on a synthetic 1 Hz clock and asserts that the two anchors are where
    /// the wire says they are: the safe zone is not shown before T+2:00, IS shown at T+2:00, and
    /// the radius does not move until T+4:30.
    ///
    /// <para>
    /// It goes through <see cref="ZoneMatch.SelfTestAdvanceRing"/> — the same
    /// <c>AdvanceRing</c> the 250 ms sweep calls — rather than re-reading the table, because the
    /// claim being tested is "the machine reveals at 2:00", not "the table says 120".
    /// </para>
    /// </summary>
    private static int SelfTestLiveClock()
    {
        int failures = 0;
        (float Radius, int HoldMs, int AdvanceMs, int DamagePerTick)[] phases =
            ZoneMatch.SelfTestPhases;

        failures += Expect(
            phases.Length == (RetailGasTimeline ? WaveCount : phases.Length),
            $"the phase table in force has {phases.Length} waves"
                + (RetailGasTimeline ? $" (retail: {WaveCount})" : " (retail timeline OFF)"));

#pragma warning disable CS0162
        if (!RetailGasTimeline)
        {
            Console.WriteLine(
                "[MATCH]   note RetailGasTimeline is OFF - the clock leg below asserts the retail "
                    + "anchors and is skipped");
            return failures;
        }
#pragma warning restore CS0162

        failures += Expect(
            phases[0].HoldMs == FirstMoveSeconds * 1000,
            $"the LIVE phase table's wave-1 hold is {phases[0].HoldMs / 1000}s = the 4:30 anchor "
                + "(not a second clock bolted on beside it)");

        // H1Z1_GAS_SPEED divides every hold and advance; a run using it is a manual accelerator
        // and the second-exact anchors below would be meaningless.
        if (double.TryParse(Environment.GetEnvironmentVariable("H1Z1_GAS_SPEED"), out double scale)
            && scale > 0 && Math.Abs(scale - 1.0) > 0.0001)
        {
            Console.WriteLine(
                $"[MATCH]   note H1Z1_GAS_SPEED={scale} - the second-exact anchor leg is skipped");
            return failures;
        }

        GasRing ring = ZoneMatch.SelfTestRing;
        MatchPhase phaseBefore = SharedMatch.Phase;

        try
        {
            var now = new DateTime(2026, 8, 22, 4, 0, 0, DateTimeKind.Utc);
            ring.Reset();
            SharedMatch.EnsureStarted(now, "selftest retail gas anchors");

            float radiusAtStart = ring.CurrentRadius;
            int revealedAt = -1;
            int movedAt = -1;
            bool shownEarly = false;

            // ---- ROUND 28 (r28-gas-map-fix) ------------------------------------------------
            // The claim under test is about the WIRE, not the ring's internal state, so these
            // read the bytes: `wireRadiusEarly` is the largest radius any cf 01 would have
            // carried before the first movement (must be 0), `snapshotBad` catches the SAME
            // rule breaking on the C14 re-send path (RingSnapshot = the drop burst and the
            // post-loading-screen heal), and `wireRadiusAfter` proves the gas does appear.
            float wireRadiusEarly = 0f;
            int snapshotBad = -1;
            int snapshotCircleEarly = -1;
            float wireRadiusAfter = 0f;
            int couldBurnEarly = -1;
            float circleOffTarget = 0f;
            int circleCount = 0;
            double distToTargetAtMove = -1;
            double distToTargetAtEnd = -1;

            for (int t = 1; t <= FirstMoveSeconds + 60; t++)
            {
                (bool advancing, bool revealed) = ZoneMatch.SelfTestAdvanceRing(now.AddSeconds(t));

                float wire = ZoneMatch.WireRadius(ring);

                if (t < FirstMoveSeconds)
                {
                    wireRadiusEarly = Math.Max(wireRadiusEarly, wire);

                    // A player in the far map corner - further from the centre than InitialRadius,
                    // which the Z2 extent makes possible - must still be untouchable.
                    if (ZoneMatch.SelfTestGasCouldDamage(ZoneMatch.InitialRadius + 2000.0))
                    {
                        couldBurnEarly = t;
                    }
                }
                else
                {
                    wireRadiusAfter = wire;
                }

                // The same second, through the burst path the client gets after a loading screen.
                foreach (byte[] packet in ZoneMatch.RingSnapshot())
                {
                    if (packet.Length == 31 && packet[0] == 0xcf && packet[1] == 0x01)
                    {
                        float snapshotRadius = BitConverter.ToSingle(packet, 19);

                        if (t < FirstMoveSeconds && snapshotRadius != 0f && snapshotBad < 0)
                        {
                            snapshotBad = t;
                        }
                    }

                    if (packet.Length == 23 && packet[0] == 0xcf && packet[1] == 0x02)
                    {
                        if (t < RevealSeconds && snapshotCircleEarly < 0)
                        {
                            snapshotCircleEarly = t;
                        }

                        // ROUND 28 (r28-gas-map-fix): the green circle must sit at the ring's
                        // DESTINATION, not at where the gas happens to be standing.
                        circleCount++;
                        circleOffTarget = Math.Max(
                            circleOffTarget,
                            (float)ZoneMatch.Distance(
                                BitConverter.ToSingle(packet, 3),
                                BitConverter.ToSingle(packet, 11),
                                ring.TargetCenterX,
                                ring.TargetCenterZ));
                    }
                }

                if (t < RevealSeconds && ring.SafeZoneShown)
                {
                    shownEarly = true;
                }

                if (revealed && revealedAt < 0)
                {
                    revealedAt = t;
                }

                if (advancing && movedAt < 0)
                {
                    movedAt = t;
                }

                if (movedAt == t)
                {
                    distToTargetAtMove = ZoneMatch.Distance(
                        ring.CenterX, ring.CenterZ, ring.TargetCenterX, ring.TargetCenterZ);
                }
            }

            failures += Expect(
                !shownEarly,
                $"NO safe-zone circle is on the map before T+{RevealSeconds}s - the server sends no "
                    + "cf 02 at all, because the client has no way to un-draw one");

            failures += Expect(
                revealedAt == RevealSeconds,
                $"the safe zone is revealed at T+{revealedAt}s (retail 2:00 = {RevealSeconds}s) - "
                    + "that tick is what broadcasts the cf 02 and the \"marked on your map\" alert");

            failures += Expect(
                movedAt == FirstMoveSeconds,
                $"the gas first MOVES at T+{movedAt}s (retail 4:30 = {FirstMoveSeconds}s), "
                    + $"{FirstMoveSeconds - RevealSeconds}s after the reveal");

            failures += Expect(
                Math.Abs(ring.CurrentRadius - radiusAtStart) > 1f
                    && ring.CurrentRadius < radiusAtStart,
                $"and the radius really shrinks once it does ({radiusAtStart:0} -> "
                    + $"{ring.CurrentRadius:0} by T+{FirstMoveSeconds + 60}s)");

            // ---- ROUND 28 (r28-gas-map-fix): the map is CLEAN until the gas moves --------------
            failures += Expect(
                !RetailGasHiddenUntilMove || wireRadiusEarly == 0f,
                $"NO cf 01 with a radius > 0 goes out before T+{FirstMoveSeconds}s (largest wire "
                    + $"radius in the first {FirstMoveSeconds}s: {wireRadiusEarly:0}) - radius 0 "
                    + "is the client's own \"no gas\": MapWindow.setFog hides the fog mask on it, "
                    + "FUN_14049a110 skips the world volume, FUN_1404970c0 runs the HUD reset");

            failures += Expect(
                !RetailGasHiddenUntilMove || snapshotBad < 0,
                "the C14 re-send path (RingSnapshot - the drop burst and the heal after a loading "
                    + "screen) obeys the same rule"
                    + (snapshotBad < 0
                        ? string.Empty
                        : $" - it sent a live ring at T+{snapshotBad}s"));

            failures += Expect(
                snapshotCircleEarly < 0,
                $"and it carries no cf 02 green circle before the T+{RevealSeconds}s reveal"
                    + (snapshotCircleEarly < 0
                        ? string.Empty
                        : $" - it sent one at T+{snapshotCircleEarly}s"));

            distToTargetAtEnd = ZoneMatch.Distance(
                ring.CenterX, ring.CenterZ, ring.TargetCenterX, ring.TargetCenterZ);

            failures += Expect(
                circleCount > 0 && (!RetailSafeZoneAtDestination || circleOffTarget < 0.01f),
                $"every one of the {circleCount} cf 02 green circles is drawn AT the destination "
                    + "of the coming shrink, not at the ring's current centre (largest offset "
                    + $"{circleOffTarget:0.###} units) - C13: cf 02 is the TARGET circle, and since "
                    + "round 27 the ring's centre WALKS away from it during the shrink");

            failures += Expect(
                !RetailSafeZoneAtDestination
                    || !ZoneMatch.MovingRingCentre
                    || (distToTargetAtMove > 1.0 && distToTargetAtEnd < distToTargetAtMove),
                "and the gas really is walking TOWARD that circle: the ring centre was "
                    + $"{distToTargetAtMove:0} units from it when the shrink began and "
                    + $"{distToTargetAtEnd:0} a minute later");

            failures += Expect(
                wireRadiusAfter > 0f && wireRadiusAfter <= radiusAtStart,
                $"the LIVE ring is on the wire from T+{FirstMoveSeconds}s onward (radius "
                    + $"{wireRadiusAfter:0} at T+{FirstMoveSeconds + 60}s, shrinking from "
                    + $"{radiusAtStart:0})");

            failures += Expect(
                !RetailGasHiddenUntilMove || couldBurnEarly < 0,
                "and no player can be burned before the gas moves - the damage gate is the same "
                    + "GasMoving flag, so \"nothing on the map\" and \"no damage\" cannot come "
                    + "apart even in a map corner further from the centre than the initial radius"
                    + (couldBurnEarly < 0 ? string.Empty : $" (it could at T+{couldBurnEarly}s)"));

            failures += Expect(
                ZoneMatch.SelfTestGasCouldDamage(ZoneMatch.InitialRadius + 2000.0),
                "while that same corner IS in the gas once it has moved (the gate opens, it does "
                    + "not stay shut)");
        }
        finally
        {
            ring.Reset();
            SharedMatch.Phase = phaseBefore;
        }

        return failures;
    }

    private static int Expect(bool condition, string what)
    {
        Console.WriteLine($"[MATCH]   {(condition ? "OK  " : "FAIL")} {what}");
        return condition ? 0 : 1;
    }
}
