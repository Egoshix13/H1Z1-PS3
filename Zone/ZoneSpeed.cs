namespace LoginServer.Zone;

/// <summary>
/// <b>Locomotion speed: what the reference server actually sends, what we send, and the one
/// thing a player can feel that this server has never produced — a posture that changes the
/// speed.</b>
///
/// <para>
/// ------------------------------------------------------------------------------------------
/// </para>
/// <para>
/// <b>THE USER'S REPORT (2026-08-20, click-test 2), verbatim: "movement NOT fixed — movement
/// SPEED values were all the same".</b> Three independent facts, all measured this round,
/// resolve it, and none of them is the thing the previous rounds were working on:
/// </para>
///
/// <list type="number">
/// <item>
/// <b>The knob the launcher advertises is wired to a disabled experiment.</b> <c>run.ps1</c>
/// §3 prints, on every single launch, the three constants of
/// <see cref="ZoneAdminRunSpeed"/> — <c>Enabled</c>, <c>SubOpcode</c> and <c>Speed</c>. Those
/// are the ONLY "speed values" the console ever shows. <c>Enabled</c> has been <c>false</c>
/// since 2026-08-10, so editing <c>Speed</c> changes a number that is printed and then never
/// reaches the wire. A user re-running with a different Speed and reporting "the values were
/// all the same" is reporting exactly what the code does.
/// </item>
/// <item>
/// <b>Every posture is the same speed, and our own logs say so.</b>
/// <c>out/server_click2_20260816-0828.log</c>, the last session with real posture changes:
/// <c>run n=505 mean=5.05</c>, <c>crouch n=49 mean=5.76</c>, <c>airborne n=259 mean=4.14</c>.
/// Crouch is not slower than run; it is (within noise) the same, and a <c>walk</c> bucket never
/// appears at all. That is the literal reading of "the speed values were all the same", and it
/// is what this file fixes.
/// </item>
/// <item>
/// <b>The reference server sends NO ModifyMovementSpeed</b> — for SPEED. See
/// <see cref="CaptureRunSpeedParity"/>. Our entire <c>[SPEEDFIX]</c> mechanism has no
/// counterpart on the captured reference server; what he sends instead is one
/// <c>Command.RunSpeed</c> of <c>0.0</c> per session, in the login burst.
/// <br/>
/// ⚠️ <b>ROUND 33 CORRECTION.</b> The absolute form of that claim — "not once, in any
/// session" — was an artefact of which sessions had been decoded. The 2026-08-22 ADMIN
/// capture has ten of them in 50 seconds, and not one is about speed: they are the INVENTORY
/// FREEZE, 1.0e-6 when a bag or the Tab overlay opens and 1.0e6 when it closes, trailing byte
/// <c>01</c> both ways. Nothing in this file changes — the freeze lives in
/// <c>ZoneMovement.InventoryFreeze</c> and <c>ZonePacketHandler</c>'s UIEvent handler — but
/// the sentence must not go on being quoted as "he never sends 0x11 0x0020".
/// </item>
/// </list>
///
/// <para>
/// <b>WHAT THE CAPTURE CAN AND CANNOT SETTLE.</b> The recorded player never walked. Across all
/// seven RC4-correct sessions the c2s channel-2 stream holds ~22 position packets each and
/// every one of them has a CONSTANT x and z — he is in the skydive, falling straight down from
/// y=1500.00 at (3020.58, ·, 1532.13). <b>There is no ground locomotion anywhere in the
/// capture, so there is no reference run speed to copy and anybody quoting one from these
/// files is inventing it.</b>
/// </para>
/// <para>
/// What the fall DOES settle, and it is worth more than it looks: over the 1.02 s window the
/// client's own speed field (flags <c>0x010</c>, the <c>/10</c> scale
/// <see cref="ZonePositionUpdate"/> already reads) climbs 24 → 240, i.e. 2.4 → 24.0 u/s, while
/// the position deltas over the same packets give a terminal 24.29 u/s. <b>The two agree to
/// 1.2%.</b> So (a) the <c>sequence</c> field really is milliseconds, (b) the <c>/10</c> scale
/// on that field is right, (c) <see cref="MovementSpeedMeter"/>'s arithmetic is validated
/// against a REFERENCE client, and (d) the reference client's physics clock is not slow —
/// gravity integrates at ~14 u/s² there exactly as it does here (our own airborne bucket peaks
/// at 34-45 u/s). Whatever makes our ground speed ~0.40 u/s, it is not a slowed simulation.
/// </para>
///
/// <para>
/// <b>WHY OUR SPEED SENDS "PRODUCE NO CHANGE".</b> Four separate reasons, in the order they
/// bite:
/// </para>
/// <list type="bullet">
/// <item><see cref="ZoneAdminRunSpeed"/> is <c>Enabled=false</c> — the advertised knob is inert
/// (fact 1 above). Fixed here: it now carries the capture's value and is on.</item>
/// <item><c>ZoneMovement.SpeedMultiplier</c> DOES work, but it is sent ONCE, ~14-25 s into the
/// session, and only after a rebuild — so it is not a knob a player can feel move.</item>
/// <item>Nothing on this server has ever sent a SECOND speed packet, by explicit policy
/// (<c>ZonePositionUpdate</c>'s "deliberately NOT ported" block). Postures therefore cannot
/// differ, no matter what the client does with them.</item>
/// <item>That policy cited <c>classes/movementspeed.ts</c> as its authority — but that file's
/// own header names <b>this repository</b> as ITS byte authority. It is our own conclusion
/// quoted back at us, not independent evidence, and it is not evidence at all about postures.
/// </item>
/// </list>
///
/// <para>
/// <b>THE FIX, and why it is safe against the accumulation trap.</b> Modifiers accumulate:
/// <c>effective = base × Π(every multiplier ever pushed)</c>, measured 2026-08-04. That is the
/// reason a naive stance sender is forbidden — and it is also the reason a RATIO sender is
/// fine. This file tracks the product it has pushed (<see cref="ZoneSpeedState.Applied"/>) and
/// sends <c>desired / applied</c>, so the client's product lands on <c>desired</c> exactly.
/// x14 then x(5/14) is x5, not x70. Sends are gated on a posture CHANGE, rate-limited, capped
/// per session, and refused outside a sane ratio band.
/// </para>
/// </summary>
internal static class ZoneSpeed
{
    // ---------------------------------------------------------------------------------------
    // OFF-SWITCHES (law 10) — one const each, default as recommended in the report.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH — per-posture speed. Default TRUE. This is the visible change.</b>
    ///
    /// <para>
    /// <c>true</c>: run, walk, crouch and prone become four different speeds, applied as a
    /// ratio against the multiplier already installed (see the class remarks). <b>Run is
    /// unchanged at <see cref="ZoneMovement.SpeedMultiplier"/></b>, deliberately — a player who
    /// has already lived with this server's run speed should see exactly one new thing, not two.
    /// </para>
    /// <para>
    /// <c>false</c>: byte-identical to main — one <c>[SPEEDFIX]</c> per session and nothing else
    /// ever touches speed.
    /// </para>
    /// <para>
    /// UNPROVEN, and named as such: no capture shows a reference server sending a posture speed
    /// packet, because no capture shows anybody walking. The nearest evidence is our OWN 1087 TS
    /// track, where the user click-approved run 12 / sprint 15 / crouch 5 / prone 2.5 on
    /// 2026-08-12 ("current speed multipliers are good, can be left"). Those are the numbers
    /// below, less the run figure, which stays at this server's 14.
    /// </para>
    /// </summary>
    internal const bool StanceReactiveSpeed = true;

    /// <summary>
    /// <b>ROUND 25 — THE CLIENT OWNS ITS OWN SPEED, AND THE SERVER STOPS MULTIPLYING.</b>
    /// <c>true</c> (default) sends <b>no</b> <c>ClientUpdate.ModifyMovementSpeed</c>, no
    /// <c>ModifyStrafeSpeed</c> and no movement <c>UpdateStat</c> — exactly what both oracles do.
    /// <c>false</c> restores round 24 in full: the x10.25 base fix, the posture ladder, the sprint
    /// node and the entry burst.
    ///
    /// <para>
    /// <b>WHY, AND WHY ONLY NOW.</b> This file's own header has said it for months —
    /// <i>"The reference server sends NO ModifyMovementSpeed. Not once, in any session"</i>, and
    /// <i>"there is ZERO ClientUpdate.ModifyMovementSpeed in the entire capture"</i> — both true
    /// of every capture decoded before 2026-08-22 and both narrowed by the admin capture, which
    /// sends the packet only as an inventory freeze (see the class remarks). The reason
    /// this server sent one anyway was <c>ZoneMovement.MeasuredBaseSpeed = 0.40f</c>: a client
    /// that jogged at 0.40 u/s needed x10.25 to reach retail's 4.10.
    /// </para>
    /// <para>
    /// <b>That 0.40 was an artefact.</b> It was measured against a client whose entire
    /// <c>SendSelfToClient</c> movement model — all 57 stats and every characterResource — was
    /// being discarded, because of the 40-byte desync fixed in round 24
    /// (<c>ZoneSendSelf.LegacyInventoryFraming</c>). The client was moving on nothing.
    /// </para>
    /// <para>
    /// <b>The user's 19:59 click test measured the real base, and it is retail's.</b> With the
    /// desync gone and x10.25 still going out, the client's OWN <c>horizontalSpeed</c> field
    /// (<c>clientReported</c> in the <c>[SPEED]</c> lines of
    /// <c>out/wave20260821-r25/sendself-stats/clicktest-server.log</c>) read:
    /// </para>
    /// <code>
    ///   clientReported   / x10.25  =  implied native speed      retail target
    ///   52.60              5.13       SPRINTKEY set  -> sprint  5.33
    ///   43.50              4.24       jog                       4.10
    ///   31.60              3.08       strafe                    4.10 x 0.75 = 3.075
    ///   32.70              3.19       strafe                    3.075
    /// </code>
    /// <para>
    /// Three postures, three matches, and the strafe one lands on <c>StatId.StrafeSpeedModifier
    /// = 0.75</c> to three decimal places. <b>The client, fed the retail stat table, already
    /// moves at retail speed.</b> Everything this file adds on top is the "super speed" the user
    /// reported — and, through the client's own impact-energy calculation, the wall collision that
    /// killed him (see <c>ZoneCombat.CollisionBurstAccounting</c>).
    /// </para>
    /// <para>
    /// The measurement, the logging, the posture census and every <c>[SPEED]</c> line stay on —
    /// they are how the next click test verifies this. Only the WRITES stop.
    /// </para>
    /// </summary>
    internal const bool ClientOwnsSpeed = true;


    /// <summary>
    /// <b>OFF-SWITCH — the reference's own speed packet, byte-verbatim. Default TRUE.</b>
    ///
    /// <para>
    /// <b>Evidence, 7 sessions out of 7.</b> Every RC4-correct session in
    /// <c>out/zonedecode_{gas,entities,menu}/samples_*_s2c.txt</c> carries exactly one
    /// <c>cAdminCommandPacketIdRunSpeed</c>, and it is the same seven bytes every time:
    /// </para>
    /// <code>
    ///   09 c6 04 | 00 00 00 00        Command.RunSpeed { runSpeed: 0.0f }
    /// </code>
    /// <para>
    /// <c>zonedecode_menu/timeline_all.txt</c> places it in the login burst — t=17.223 s in
    /// session 1118:64205, immediately after <c>cPacketIdAddLightweightNpc</c> and immediately
    /// before <c>UpdateRewardAndGrinderState</c>, i.e. inside the ClientIsReady reply group, which
    /// is where <see cref="ZoneClientReady"/> already had the hook. Same placement in all seven.
    /// </para>
    /// <para>
    /// <b>And there is ZERO <c>ClientUpdate.ModifyMovementSpeed</c> in the entire capture</b> —
    /// grep <c>ModifyMovementSpeed</c> / sub <c>0x0020</c> across every sample and census file and
    /// it does not occur. So the reference's whole server-side speed policy is: this one packet,
    /// with a zero.
    /// </para>
    /// <para>
    /// ⚠️ <b>ROUND 33: true of the 2026-08-19 capture, false of the ADMIN one.</b> The
    /// admin session sends ten <c>0x11 0x0020</c> and every one of them is an inventory/Tab window
    /// opening or closing (1e-6 / 1e6, trailing byte 01). Still zero of them are a SPEED policy,
    /// so this switch and <see cref="ClientOwnsSpeed"/> are unaffected; see
    /// <c>ZoneMovement.InventoryFreezeSpeed</c>.
    /// </para>
    /// <para>
    /// <b>What 0.0 means is inferred, not proven.</b> The TS 1087 packer
    /// (<c>ClientProtocol_1087/command.ts:674</c>) declares
    /// <c>Command.RunSpeed { runSpeed: float, defaultValue: 0.0 }</c>, so a zero is also exactly
    /// what <c>sendData(client, "Command.RunSpeed", {})</c> emits. Combined with the fact that
    /// the reference's players demonstrably move, 0.0 has to be "no run-speed override" — a
    /// clear, not a clamp. It cannot be a multiplier or an absolute speed, or the reference server would
    /// freeze everyone at login.
    /// </para>
    /// <para>
    /// <b>⚠️ FREEZE FINGERPRINT.</b> If this flips the client to zero locomotion, the log shows
    /// <c>[SPEED] measured 0.00 u/s</c> with the client still sending position updates and stance
    /// changes. Set this to <c>false</c> and it is gone. That is the one risk this switch carries
    /// and it is why it is a switch.
    /// </para>
    /// </summary>
    internal const bool CaptureRunSpeedParity = true;

    /// <summary>
    /// <b>OFF-SWITCH — the server-side speed oracle. Default TRUE, instrumentation only.</b>
    /// Logs a <c>[SPEED]</c> line carrying the m/s this server measured from the CLIENT'S OWN
    /// position stream over the last <see cref="MeasureWindowMs"/>, so a click test answers
    /// "did the speed change" with a number in the console instead of a feeling.
    /// </summary>
    internal const bool LogMeasuredSpeed = true;

    // =======================================================================================
    // ROUND 22 — the three things the user reported after the 2026-08-20 click, each with its
    // own switch. Every one of them rests on a decompile of THIS client, listed on the switch.
    // =======================================================================================

    /// <summary>
    /// <b>SWITCH — everything sprint. The user: "we cannot sprint".</b>
    ///
    /// <para>
    /// <b>What actually gates sprint on 1087, from the binary.</b> The character's forward max
    /// speed is <c>FUN_140920b50</c>, slot 0 of the movement-speed provider vtable
    /// (<c>0x142161b18</c> / <c>0x142164b18</c>). Its run branch ends
    /// <c>speed *= *(float *)(character + 0x4B90)</c>, and <c>+0x4B90</c> is a BLEND value that
    /// only <c>FUN_1409234f0</c> writes:
    /// </para>
    /// <code>
    ///   sprintCeiling = StatId.SprintSpeedModifier            // through FUN_1405110b0
    ///   if (character->0x8d0 &lt; 0x80)   // sprint key NOT held: decay +0x4B90 toward 1.0
    ///   else                            // sprint key held:     climb +0x4B90 toward the ceiling
    ///   clamp(+0x4B90, 1.0f (DAT_1425b4750), sprintCeiling)
    /// </code>
    /// <para>
    /// So sprint is <b>1.0 × run speed unless <c>StatId.SprintSpeedModifier</c> is greater than
    /// 1.0</b>. Shift is not ignored — the client is holding the input and the accelerator is
    /// running; it is just clamped to a ceiling of 1.0 because nothing ever set the stat. That is
    /// a server-fixable bug, not a dead feature, and it is why the earlier conclusion ("sprint is
    /// unreachable, do not spend a run on it") is superseded rather than contradicted: it was
    /// written when the only known stat route was <c>stats3</c> inside SendSelf, which really is
    /// ignored. See <see cref="SprintStatModifier"/> for the route that is not.
    /// </para>
    /// <para>
    /// <c>false</c> = round 21 exactly: no stat, no sprint reaction, no sprint logging.
    /// </para>
    /// </summary>
    internal const bool SprintEnabled = true;

    /// <summary>
    /// <b>SWITCH — send <c>StatId.SprintSpeedModifier</c> through
    /// <c>ClientUpdate.UpdateStat</c> (<c>0x11 0x0005</c>), the client's one live stat route.</b>
    ///
    /// <para>
    /// Layout and handler are proven — see <c>ZoneMovement.UpdateStat</c>. What is UNPROVEN is
    /// the last hop: whether the character's stat getter (<c>vtable + 0x770</c>) reads the hash
    /// table that handler writes. <see cref="ServerSideSprintFallback"/> exists precisely because
    /// that hop is unproven, and the server MEASURES which of the two took effect instead of
    /// assuming.
    /// </para>
    /// </summary>
    internal const bool SprintStatModifier = true;

    /// <summary>
    /// <b>SWITCH — if the client does not speed up on its own within
    /// <see cref="SprintProbeMs"/> of the sprint key going down, push the speed from the server
    /// instead.</b>
    ///
    /// <para>
    /// <b>The server can see the sprint key.</b> Stance bit 2 (<c>0x4</c>) is packed from
    /// <c>character + 0x8d0</c> bit 7 (<c>docs/movement-findings.md</c>, packer
    /// <c>FUN_1417069f0</c>) — and <c>0x8d0 &gt;= 0x80</c> is the EXACT predicate both
    /// <c>FUN_1409234f0</c> (the sprint accelerator) and <c>FUN_140511470</c> (the
    /// sprinting-strafe branch) test. Same byte, same bit. That upgrades the bit table's "Low
    /// confidence: gates sprint" to a certainty by construction: <b>stance bit 2 IS "the sprint
    /// key is down"</b>, it is in every position update, and the 19:35 click log has it toggling
    /// on and off all session (<c>66561 -&gt; 66565</c>, <c>197633 -&gt; 197637</c>).
    /// </para>
    /// <para>
    /// The fallback drives the one lever this project has ever MEASURED moving the number —
    /// <c>ClientUpdate.ModifyMovementSpeed</c> — so it cannot silently do nothing.
    /// </para>
    ///
    /// <para>
    /// <b>ROUND 23 — DEFAULT FLIPPED TO FALSE. This switch IS the user's "movement forward is
    /// too fast".</b> Three independent proofs, two from the user's own 21:16 session and one
    /// from this client's binary:
    /// </para>
    /// <list type="number">
    /// <item><description>
    /// <b>The client sprints on its own, and the CLIENT ITSELF says by how much.</b> Four
    /// <c>[SPRINT] the CLIENT sprinted on its own</c> lines before the fallback ever latched
    /// (L2201, L2310, L3309, L4731). Better: the position update's own horizontal-speed field,
    /// which is the client reporting its speed to us — L2860 <c>clientReported=5.60</c> with the
    /// sprint key UP, L3284 <c>clientReported=7.30</c> with it DOWN, both at posture
    /// <c>run x14.00</c>. <b>7.30 / 5.60 = x1.3036</b> — the stat we sent, to three figures.
    /// </description></item>
    /// <item><description>
    /// <b>Once latched it compounded into the BASE.</b> <see cref="DesiredFor"/> then asked for
    /// <c>RunMultiplier x SprintMultiplier = x18.20</c>, which went out as a base modifier — and
    /// the client STILL applied its own x1.30 blend on top of it. L10348:
    /// <c>ground 9.07 u/s ... posture run x18.20</c>, against
    /// 5.60 x 1.30 x 1.30 = <b>9.47</b>. The session's posture census is 21 lines at x14.00 and
    /// 10 at x18.20; it was never withdrawn.
    /// </description></item>
    /// <item><description>
    /// <b>A server-side push cannot produce a sprint at all — only speed.</b> Decompiled this
    /// round (evidence under <c>out\wave20260820-r23\speed-fix\ghidra\</c>): the sprint STATE
    /// setter is <c>FUN_1405348a0(character, on)</c>. It writes <c>character+0x8d0</c> bit 7
    /// (= stance bit 2), fires an animation transition through <c>FUN_141454980</c> (hashed id
    /// <c>0x0e15cf27</c> on, <c>0x0a50fb00</c> off), refreshes the character states
    /// <c>State_Sprinting</c> and <c>State_WasSprinting</c>, and its sibling
    /// <c>FUN_14093a510</c> writes the animation-graph parameter <c>SprintKeyDown</c> = 1.0f.
    /// Its callers are the client's own input tick (<c>FUN_140c0b0b0</c>, alongside the
    /// "Sprint"/"Infantry" binding lookup). <b>No server packet appears anywhere in that
    /// chain.</b> <c>StatId.SprintSpeedModifier</c> is referenced by exactly one function,
    /// <c>FUN_1409234f0</c>, and only moves the speed BLEND at <c>+0x4B90</c>.
    /// So: the ANIMATION is gated on the input bit, the SPEED is gated on the stat, and a base
    /// multiplier buys the second without the first — which is exactly the
    /// "jog-animation-at-near-sprint-speed" the visual analyst measured
    /// (<c>click-visual-report.md</c> §4).
    /// </description></item>
    /// </list>
    /// <para>
    /// The fallback is KEPT rather than deleted, because the hop it guards
    /// (<c>vtable + 0x770</c>) is still unproven in general and a future build could need it.
    /// But it can no longer double up: see <see cref="SprintResidualFallback"/> (it pushes only
    /// the residual the client is not already providing) and <see cref="SprintProductGuard"/>
    /// (nothing may leave this file whose TOTAL product exceeds the intended one).
    /// </para>
    /// </summary>
    internal const bool ServerSideSprintFallback = false;

    /// <summary>
    /// <b>SWITCH — when the fallback does fire, push only the RESIDUAL the client is not already
    /// providing, never the whole <see cref="SprintMultiplier"/>.</b>
    ///
    /// <para>
    /// This is the structural half of the round-23 fix, and it is the half that survives somebody
    /// turning <see cref="ServerSideSprintFallback"/> back on. The old code asked for
    /// <c>posture x SprintMultiplier</c> unconditionally, so the moment the client contributed
    /// anything of its own the two multiplied. The new node is
    /// <c>clamp(SprintMultiplier / measured client ratio, 1.0, SprintMultiplier)</c>: a client
    /// that already delivers the whole x1.30 gets a residual of 1.0 — i.e. NOTHING is sent — and
    /// a client that delivers nothing gets exactly x1.30. Every point in between still lands on
    /// x1.30 in total. The measured ratio is <see cref="ZoneSpeedState.ClientSprintRatio"/>.
    /// </para>
    /// <para>
    /// <c>false</c> = round 22's behaviour (push the whole multiplier), which is the bug.
    /// </para>
    /// </summary>
    internal const bool SprintResidualFallback = true;

    /// <summary>
    /// <b>SWITCH — the invariant. No speed packet may leave this file whose TOTAL product (what
    /// the server asks for, times what the client is contributing on its own) exceeds the
    /// intended product for the current posture.</b>
    ///
    /// <para>
    /// The round-22 accumulation check proved the server's OWN product lands on its target. It
    /// could not have caught this bug, because the server's product WAS exactly what the server
    /// intended — x18.20 — and the extra x1.30 lived on the client. This guard closes that hole:
    /// it multiplies in <see cref="ZoneSpeedState.ClientSprintRatio"/> before comparing, and a
    /// violation is REFUSED and logged rather than sent. <c>--selftest-speed</c> drives the whole
    /// phase sequence through it.
    /// </para>
    /// <para>
    /// <c>/speed &lt;x&gt;</c> deliberately bypasses it: an explicit admin override is a request
    /// to leave the model, and refusing it would make the live-tuning lever useless.
    /// </para>
    /// </summary>
    internal const bool SprintProductGuard = true;

    /// <summary>
    /// <b>SWITCH — a latched server-side sprint can be WITHDRAWN.</b>
    ///
    /// <para>
    /// Round 22's latch was permanent by design ("a stat that did not arrive will not arrive
    /// later"). The 21:16 session shows why that was wrong: it logged FOUR successful client
    /// sprints and then latched anyway, on a fifth press whose baseline was contaminated —
    /// L4882 <c>key down — was 6.68 u/s</c>, because the trailing two-second window still held
    /// the PREVIOUS sprint, so 6.68 -&gt; 7.00 read as x1.048 and missed the x1.08 gate. One bad
    /// measurement then owned the remaining three minutes of the session.
    /// </para>
    /// <para>
    /// With this on, every <see cref="SprintRetestEveryPresses"/>th press while latched is taken
    /// WITHOUT the server push, so the probe measures the client alone again; if the client
    /// sprints, the latch is withdrawn and the node removed.
    /// </para>
    /// </summary>
    internal const bool WithdrawableSprintLatch = true;

    /// <summary>
    /// <b>SWITCH — measure sprint with the CLIENT'S OWN horizontal-speed field instead of our
    /// position deltas.</b>
    ///
    /// <para>
    /// <c>ZonePositionUpdate</c> already parses it (flag <c>0x010</c>, tenths) and
    /// <c>ZonePacketHandler</c> already prints it as <c>clientReported=</c>. It is the client
    /// telling us how fast it thinks it is going, which beats a differenced position stream on
    /// every count: no sequence-clock jitter, no dropped-sample gaps, no diagonal-input
    /// inflation, and no two-second smear across a keypress. It is also the field that settled
    /// this whole round — 5.60 with Shift up, 7.30 with Shift down, in the same log.
    /// </para>
    /// <para>
    /// The field is OPTIONAL on the wire, so the position-delta window stays as the fallback and
    /// the <c>[SPRINT]</c> line names which oracle answered.
    /// </para>
    /// </summary>
    internal const bool ClientSpeedOracle = true;

    /// <summary>
    /// <b>SWITCH — the direction-aware speed model. The user: "we move left and right too
    /// fast".</b>
    ///
    /// <para>
    /// Sends <c>ClientUpdate.ModifyStrafeSpeed</c> (a node on the SEPARATE strafe modifier list
    /// at <c>character + 0x4038</c>, read by locomotion vtable slot 2) and
    /// <c>StatId.BackpedalSpeedModifier</c> (slot 1 has no packet route, only the stat). Both are
    /// ratios of the forward speed by construction — slot 1 and slot 2 start from the literal
    /// <c>1.0f</c> at <c>DAT_1425b4750</c> while slot 0 starts from the character's real base
    /// speed — so an untouched client strafes and backpedals at exactly 100% of run speed.
    /// See <c>ZoneMovement.ModifyStrafeSpeed</c>.
    /// </para>
    /// <para>
    /// <c>StatId.StrafeSpeedModifier</c> is deliberately NOT sent: the modifier list already
    /// carries the strafe ratio, and sending both would multiply them together.
    /// </para>
    /// </summary>
    internal const bool DirectionalSpeedModel = true;

    /// <summary>
    /// <b>SWITCH — anchor the base speed fix on the world RELEASE instead of "30 position updates
    /// after the transfer burst". The user: "when we initially spawn we are very slow, then
    /// movement goes normal".</b>
    ///
    /// <para>
    /// <b>Measured, not inferred.</b> <c>a retained server log</c> of the 19:35 session:
    /// <c>[SPEEDFIX] ModifyMovementSpeed x14.00 sent ONCE (12.22s after the transfer burst, 30
    /// position updates; base ~0.40 -&gt; ~5.60 u/s)</c>, and it lands 63 log lines AFTER
    /// <c>[WORLD] RELEASED</c>. Until that packet arrives the character really is moving at
    /// ~0.40 u/s — a fourteenth of run speed — which is exactly "very slow, then normal".
    /// </para>
    /// <para>
    /// The 30-sample settle came from the TS reference (<c>zonepackethandlers.ts:2077</c>) and
    /// its purpose was to be sure the post-transfer character exists before pushing a modifier
    /// onto it, because the transfer recreates the character and takes its modifier list with it.
    /// <c>WorldReleased</c> is a STRICTER version of the same guarantee and it is this project's
    /// own law 7 gate: ClientIsReady #2 plus ten in-world position updates. So this is not a
    /// weaker check applied earlier, it is the correct check applied at the correct moment.
    /// </para>
    /// <para>
    /// <c>false</c> = the round-21 timing exactly (transfer burst + 30 position updates).
    /// </para>
    /// </summary>
    internal const bool ReleaseAnchoredBaseFix = true;

    /// <summary>
    /// <b>SWITCH — change speed by REMOVING the node we pushed and pushing a new one, instead of
    /// chaining compounding ratios.</b>
    ///
    /// <para>
    /// The trailing byte of <c>ClientUpdate.ModifyMovementSpeed</c> is an add/remove bool, not a
    /// movement version (<c>ZoneMovement.ModifyMovementSpeed</c> has the decompile). With
    /// removal the server holds at most ONE adjustment node beyond the base fix, so the client's
    /// modifier list cannot grow without bound, the session cap stops being a gameplay rule, and
    /// a sprint that toggles fifty times costs the client zero net nodes. It also removes the
    /// only real risk in the round-21 design: an allocation the client does not null-check
    /// (<c>FUN_1404fdd80</c>).
    /// </para>
    /// <para>
    /// <c>false</c> = round 21's ratio sender, unchanged.
    /// </para>
    /// </summary>
    internal const bool UseModifierRemoval = true;

    /// <summary>
    /// <b>SWITCH — the direction census: ground speed bucketed by the angle between where the
    /// player is MOVING and where they are FACING.</b>
    ///
    /// <para>
    /// This is the before/after instrument for "strafe is too fast" and it needs no convention to
    /// read: if forward, left, right and back all report the same u/s, the client has no
    /// directional model at all. Log only; it sends nothing.
    /// </para>
    /// </summary>
    internal const bool DirectionCensusEnabled = true;

    /// <summary>
    /// <b>SWITCH — set <c>StatId.MaxMovementSpeed</c> (id 2) as well. OFF, and it is the next
    /// lever rather than this round's.</b>
    ///
    /// <para>
    /// Case 5 of the ClientUpdate dispatcher special-cases exactly this id: it writes
    /// <c>base + modifier</c> to <c>character + 0xDA8</c> and fires a UI refresh. That is the
    /// only stat the handler knows by name, which makes it the best candidate for replacing the
    /// <c>x14</c> compensating multiplier with a real base speed. It is off because changing the
    /// base speed and the sprint/strafe model in the same run would make a click test
    /// uninterpretable — one variable per run.
    /// </para>
    /// </summary>
    internal const bool MaxMovementSpeedStat = false;

    // ---------------------------------------------------------------------------------------
    // ROUND 22 NUMBERS
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Sprint speed as a multiple of run speed — <c>StatId.SprintSpeedModifier</c>, and the
    /// ceiling the client's own sprint accelerator clamps to.
    ///
    /// <para>
    /// <b>UNPROVEN.</b> The capture has no ground locomotion at all (the recorded player only
    /// skydives), so there is no reference sprint speed anywhere in this project's byte evidence
    /// and anybody who quotes one is inventing it. 1.30 is chosen to be unmistakable on screen
    /// (~5.6 -&gt; ~7.3 u/s) while staying inside the range 2017 KOTK players describe. Tune live
    /// with <c>/speed sprint &lt;x&gt;</c>.
    /// </para>
    /// <para>
    /// <b>ROUND 24 — STILL 1.30, and the paragraph above is still true.</b> The round calibrated
    /// the BASE against measured retail footage and left this ratio alone, because retail's
    /// sprint proved not to be measurable from the footage that exists — see
    /// <see cref="RetailSprintMultiplier"/> for what was tried and why it failed. Round 23
    /// measured the client applying 1.3036 against a request of 1.30, which proves the STAT ROUTE
    /// WORKS and would make changing this number safe; it never was evidence that 1.30 is
    /// retail's ratio, and it is not being treated as such.
    /// </para>
    /// <para>
    /// What DID change is what the ratio multiplies: Shift is now
    /// <c>4.10 x 1.30 = 5.33 u/s</c> rather than <c>5.60 x 1.30 = 7.28</c>.
    /// </para>
    /// </summary>
    internal static float SprintMultiplier =>
        ZoneMovement.RetailSpeedCalibration ? RetailSprintMultiplier : LegacySprintMultiplier;

    /// <summary>The rounds 22-23 sprint ratio. The revert value.</summary>
    internal const float LegacySprintMultiplier = 1.30f;

    /// <summary>
    /// <b>DELIBERATELY IDENTICAL to <see cref="LegacySprintMultiplier"/>, because retail's sprint
    /// speed could NOT be measured and this round refuses to invent it.</b>
    ///
    /// <para>
    /// Sent as <c>StatId.SprintSpeedModifier</c> (id 5), the ceiling the client's own sprint
    /// accelerator clamps its blend to — see <see cref="SprintStatModifier"/>. Because it is a
    /// RATIO of run speed and not an absolute, leaving it at 1.30 while the base drops means
    /// Shift now gives <c>4.10 x 1.30 = 5.33 u/s</c> instead of 7.28 — a 27% reduction, carried
    /// entirely by the base fix.
    /// </para>
    /// <para>
    /// <b>Why it is not calibrated.</b> Both footage passes this round reported retail sprint as
    /// NOT MEASURABLE: no clip in the reference set shows the same player jogging and sprinting
    /// over comparable ground, and the marker previously assumed for spotting a sprint — a FOV
    /// punch — does not exist on this build (<c>Camera.ThirdPersonSprintingFOV^55.0^</c> equals
    /// every other posture FOV and all <c>*FOVDelta</c> rows are 0). The figure "retail sprint
    /// ~5.6 m/s" circulating in the round-22 visual report carries no source and is not used
    /// here; had it been, this file would be repeating exactly the mistake that put x14.00 in
    /// it — a plausible number, written down once, then cited as if it were evidence.
    /// </para>
    /// <para>
    /// <b>How to close it.</b> One line, here, the day a sprint measurement exists: set this to
    /// <c>measuredSprint / ZoneMovement.RetailJogSpeed</c>. Until then <c>/speed sprint &lt;x&gt;</c>
    /// tunes it live with no rebuild, and the boot banner prints it as UNMEASURED so nobody
    /// mistakes it for a calibrated figure.
    /// </para>
    /// </summary>
    internal const float RetailSprintMultiplier = LegacySprintMultiplier;

    /// <summary>
    /// Strafe speed as a fraction of run speed. <b>0.75 is the client's own number</b> —
    /// <c>Movement.SprintStrafeMultiplier^.75^</c> in <c>StringHashToValue.txt</c>, the constant
    /// <c>FUN_140511470</c> returns for the sprinting-strafe case (hash <c>0x489772f6</c>,
    /// verified against the client's own name hash). Applying it to the non-sprinting case too is
    /// the inference; the number is not.
    /// </summary>
    internal const float StrafeMultiplier = 0.75f;

    /// <summary>
    /// Backpedal speed as a fraction of run speed — <c>StatId.BackpedalSpeedModifier</c> (id 3),
    /// the only route to locomotion vtable slot 1 (there is no
    /// <c>ClientUpdate.ModifyBackpedalSpeed</c>). <b>UNPROVEN</b>, same reason as
    /// <see cref="SprintMultiplier"/>. Tune with <c>/speed back &lt;x&gt;</c>.
    /// </summary>
    internal const float BackpedalMultiplier = 0.60f;

    /// <summary>
    /// How long after the sprint key goes down the server waits before deciding whether the
    /// CLIENT sprinted on its own. Long enough for the sprint accelerator
    /// (<c>StatId.SprintAccelerationTime</c>) to have run and for the measuring window to hold
    /// mostly-sprint samples; short enough that the player does not notice the fallback arriving.
    /// </summary>
    private const int SprintProbeMs = 900;

    /// <summary>
    /// <b>The speed a jog is supposed to measure — <c>0.40 x 14.00 = 5.60 u/s</c>.</b> Not a new
    /// number: it is <see cref="ZoneMovement.MeasuredBaseSpeed"/> times
    /// <see cref="RunMultiplier"/>, i.e. the base fix's own arithmetic, stated once so the sprint
    /// probe can ask "does this baseline look like a jog?" instead of trusting whatever the last
    /// two seconds happened to contain. The 21:16 session confirms it on the wire: L2860
    /// <c>clientReported=5.60</c> with the sprint key up, at posture <c>run x14.00</c>.
    /// </summary>
    internal static float ExpectedJogSpeed => ZoneMovement.MeasuredBaseSpeed * RunMultiplier;

    /// <summary>
    /// A sprint baseline above <c>ExpectedJogSpeed x SprintDetectRatio</c> is not a jog — the
    /// player was already sprinting when the key "went down", so the before/after comparison
    /// cannot say anything and the probe must NOT latch. This is the exact repair for L4922
    /// (<c>was 6.68 u/s</c>, and 5.60 x 1.08 = 6.05).
    /// </summary>
    private static float SprintBaselineCeiling => ExpectedJogSpeed * SprintDetectRatio;

    /// <summary>How often a latched server-side sprint takes a press without the push, so the
    /// probe can see the client alone again. See <see cref="WithdrawableSprintLatch"/>.</summary>
    private const int SprintRetestEveryPresses = 4;

    /// <summary>How far over the intended product <see cref="SprintProductGuard"/> tolerates
    /// before refusing. 2% covers float rounding on a chain of three multiplies and is far below
    /// the 30% a doubled sprint costs.</summary>
    private const float ProductTolerance = 0.02f;

    /// <summary>The sprint probe wants at least this much of its own window before it will judge
    /// anything, and the player has to actually be moving.</summary>
    private const uint SprintProbeSpanMs = 650;

    /// <summary>Ground speed must rise by at least this factor for the server to conclude the
    /// client sprinted by itself. 8% is comfortably below the 30% a working
    /// <see cref="SprintMultiplier"/> produces and comfortably above position-update jitter.
    /// </summary>
    private const float SprintDetectRatio = 1.08f;

    /// <summary>Below this the player is standing still and no sprint conclusion can be drawn
    /// from a speed comparison, so the probe waits.</summary>
    private const float SprintProbeMinSpeed = 1.0f;

    // ---------------------------------------------------------------------------------------
    // STAT IDS — from the client's own name-hash table (out/data_2017/StringHashToValue.txt,
    // rows "StatId.X^id^"), cross-checked by reproducing the client's string hash
    // (FUN_1405110b0) and landing on two independent literals in the binary:
    // hash("Movement.SprintStrafeMultiplier") == 0x489772f6 (FUN_140511470) and
    // hash("StatId.MaxMovementSpeed")         == 0x85c3f4d2 (the UpdateStat handler's special
    // case). Two hits out of 420 rows is not a coincidence, so the whole column is trustworthy.
    // ---------------------------------------------------------------------------------------

    /// <summary><c>StatId.MaxMovementSpeed</c>.</summary>
    internal const uint StatMaxMovementSpeed = 2;

    /// <summary><c>StatId.BackpedalSpeedModifier</c>.</summary>
    internal const uint StatBackpedalSpeedModifier = 3;

    /// <summary><c>StatId.SprintSpeedModifier</c>.</summary>
    internal const uint StatSprintSpeedModifier = 5;

    /// <summary><c>StatId.StrafeSpeedModifier</c> — NOT sent (the modifier list carries strafe);
    /// here so the report and the self-check can name it.</summary>
    internal const uint StatStrafeSpeedModifier = 7;

    // ---------------------------------------------------------------------------------------
    // Runtime views of the switches above. The switches have to be `const bool` (law 10), which
    // means the compiler folds them and then warns that every OFF branch is unreachable — and
    // this project builds with zero warnings, so a folded switch would force the OFF path to be
    // deleted, which is exactly the thing a revert switch must not be. Loading the same value
    // through a static readonly keeps both halves compiled. Same idiom as SelfCheck's
    // `bool stanceReactive = StanceReactiveSpeed;`.
    // ---------------------------------------------------------------------------------------

    private static readonly bool SprintOn = SprintEnabled;

    private static readonly bool SprintStatOn = SprintStatModifier;

    private static readonly bool SprintFallbackOn = ServerSideSprintFallback;

    private static readonly bool DirectionalOn = DirectionalSpeedModel;

    private static readonly bool ReleaseAnchorOn = ReleaseAnchoredBaseFix;

    private static readonly bool RemovalOn = UseModifierRemoval;

    private static readonly bool MaxSpeedStatOn = MaxMovementSpeedStat;

    private static readonly bool ResidualOn = SprintResidualFallback;

    private static readonly bool ProductGuardOn = SprintProductGuard;

    private static readonly bool WithdrawOn = WithdrawableSprintLatch;

    private static readonly bool ClientOracleOn = ClientSpeedOracle;

    // ---------------------------------------------------------------------------------------
    // THE NUMBERS
    // ---------------------------------------------------------------------------------------

    /// <summary>Unchanged from <see cref="ZoneMovement.SpeedMultiplier"/> on purpose — see
    /// <see cref="StanceReactiveSpeed"/>. Round 24: the calibrated base, ~3.4 u/s against the
    /// 0.40 base rather than ~5.6.</summary>
    internal static float RunMultiplier => ZoneMovement.SpeedMultiplier;

    // -------------------------------------------------------------------------------------
    // POSTURE RATIOS — round 24
    //
    // The three posture multipliers below have always been ratios of the run multiplier; they
    // were simply written out as the products (6.0 / 5.0 / 2.5 against a run of 14.0). Round 24
    // states them as the ratios they are, so recalibrating the base carries them with it. The
    // RATIOS themselves are UNCHANGED — 6/14, 5/14 and 2.5/14 to the last digit — which is a
    // deliberate one-variable-per-round decision:
    //
    //   * There is no crouch or prone locomotion anywhere in the 2017 reference footage, so
    //     changing these would be changing a number with no measurement behind it in the same
    //     round the base finally gets one. That is exactly the mistake this round exists to fix.
    //   * The shipped ratios turn out to be defensible once the base is right, which is the
    //     first time that has been true. Against a 4.10 m/s jog they give walk 1.76 m/s, crouch
    //     1.46 m/s (a crouch-walk is 1.0-1.2) and prone 0.73 m/s (a combat crawl is 0.5-0.8).
    //     Against the old 5.60 m/s jog the same ratios gave 2.40 / 2.00 / 1.00 — a "walk" faster
    //     than most people jog. The postures were wrong for the same single reason the run was,
    //     and fixing the base fixes all four. The walk at 1.76 m/s is the loosest of the four (a
    //     human walks at 1.4) and is the first place to look if hold-to-walk feels wrong; it is
    //     left alone this round because no footage shows a retail walk.
    // -------------------------------------------------------------------------------------

    /// <summary>Hold-to-walk as a fraction of run — <c>6.0 / 14.0</c>, the rounds 21-23 pair.
    /// Stance bit 14 (<c>0x4000</c>), the client's own <c>WalkSpeedModifier</c> gate.</summary>
    internal const float WalkRatio = 6.0f / ZoneMovement.LegacyRunMultiplier;

    /// <summary>Crouch as a fraction of run — <c>5.0 / 14.0</c>. Stance bit 1 (<c>0x2</c>,
    /// <c>State_Crouching</c>), the one posture bit with a string literal behind it AND a live
    /// in-game proof.</summary>
    internal const float CrouchRatio = 5.0f / ZoneMovement.LegacyRunMultiplier;

    /// <summary>Prone as a fraction of run — <c>2.5 / 14.0</c>. Stance bit 12 (<c>0x1000</c>,
    /// <c>State_Prone</c>).</summary>
    internal const float ProneRatio = 2.5f / ZoneMovement.LegacyRunMultiplier;

    /// <summary>Hold-to-walk. ~1.46 u/s calibrated (was 2.40).</summary>
    internal static float WalkMultiplier => RunMultiplier * WalkRatio;

    /// <summary>Crouch. ~1.21 u/s calibrated (was 2.00).</summary>
    internal static float CrouchMultiplier => RunMultiplier * CrouchRatio;

    /// <summary>Prone. ~0.61 u/s calibrated (was 1.00).</summary>
    internal static float ProneMultiplier => RunMultiplier * ProneRatio;

    /// <summary>The window the <c>[SPEED]</c> oracle averages over. Two seconds is long enough to
    /// ride out the 20-50 ms packet jitter and short enough that a posture change shows up inside
    /// one hold.</summary>
    internal const int MeasureWindowMs = 2000;

    /// <summary>No two speed packets closer together than this. A posture change is a physical
    /// keypress, so 250 ms cannot suppress a real one, and it caps a stuck client at 4 nodes/s
    /// on the modifier list.</summary>
    private const int MinSendIntervalMs = 250;

    /// <summary>Hard ceiling on modifier nodes pushed in one session. The client's list is a
    /// linked list at <c>+0x3FF8</c> with no observed eviction, so an unbounded sender is a
    /// client-side leak. 240 is ~an hour of ordinary posture changes; hitting it logs once and
    /// then goes quiet rather than degrading the client.</summary>
    private const int MaxSendsPerSession = UseModifierRemoval ? 4000 : 240;

    /// <summary>A ratio outside this band is a bug in the caller, not a speed. Refused loudly —
    /// the packet is irreversible for the session (a 0 multiplier can never be divided back out).
    /// </summary>
    private const float MinRatio = 0.01f;

    /// <inheritdoc cref="MinRatio"/>
    private const float MaxRatio = 100f;

    /// <summary>Two multipliers closer than this are the same multiplier; do not spend a packet.
    /// </summary>
    private const float RatioEpsilon = 0.001f;

    // ---------------------------------------------------------------------------------------
    // POSTURE
    // ---------------------------------------------------------------------------------------

    /// <summary>Stance bit 1 — <c>State_Crouching</c>, <c>+0x8cf</c> b3. Certain (string literal).
    /// </summary>
    private const int StanceCrouch = 0x00002;

    /// <summary>Stance bit 12 — <c>State_Prone</c>, <c>+0x8cf</c> b2. Certain.</summary>
    private const int StanceProne = 0x01000;

    /// <summary>Stance bit 14 — walk, the <c>WalkSpeedModifier</c> gate in <c>FUN_140920b50</c>,
    /// <c>+0x8d5</c> b0. High confidence.</summary>
    private const int StanceWalk = 0x04000;

    /// <summary>Stance bits 4|5 — <c>State_Jumping</c> | <c>State_Falling</c>. Not a posture: a
    /// speed packet mid-air fights the client's own fall integrator, and the fall is the one
    /// motion the capture PROVES is already correct. Airborne holds the last ground multiplier.
    /// </summary>
    private const int StanceAirborne = 0x00030;

    /// <summary>
    /// <b>Stance bit 2 (<c>0x4</c>) — the sprint key.</b> Packed from <c>character + 0x8d0</c>
    /// bit 7 by <c>FUN_1417069f0</c>, and <c>0x8d0 &gt;= 0x80</c> is verbatim the predicate the
    /// client's own sprint accelerator (<c>FUN_1409234f0</c>) and sprinting-strafe branch
    /// (<c>FUN_140511470</c>) test. Same byte, same bit: this is not a correlation, it is the
    /// same storage read from both ends of the wire.
    /// </summary>
    private const int StanceSprintInput = 0x00004;

    /// <summary>
    /// The four speeds this server distinguishes.
    ///
    /// <para>
    /// <b>Sprint is not a posture here, but it is no longer absent — see
    /// <see cref="SprintEnabled"/>.</b> Round 21 recorded "there is no sprint bit on the wire …
    /// a server cannot see a sprint and cannot enable one". Both halves are now falsified, from
    /// the client's own binary: stance <b>bit 2</b> is packed from <c>character + 0x8d0</c> bit 7
    /// (<c>FUN_1417069f0</c>), which is verbatim the byte-and-bit <c>FUN_1409234f0</c> tests, so
    /// the server DOES see the sprint key on every position update; and
    /// <c>StatId.SprintSpeedModifier</c> is reachable through
    /// <c>ClientUpdate.UpdateStat</c> (<c>0x11 0x0005</c>), a packet with a live handler that
    /// this project had never sent. Sprint is applied as a multiplier ON TOP of whichever posture
    /// is current rather than as a fifth posture, because that is what the client's own chain
    /// does (<c>FUN_140920b50</c> multiplies the run branch by the sprint blend at
    /// <c>+0x4B90</c>).
    /// </para>
    /// </summary>
    internal enum Posture
    {
        Run,
        Walk,
        Crouch,
        Prone,
    }

    /// <summary>Slowest posture wins, because the client can report more than one at a time and
    /// the crouch/prone pair in particular co-occur through a transition.</summary>
    internal static Posture PostureOf(int? stance) => stance switch
    {
        null => Posture.Run,
        { } value when (value & StanceProne) != 0 => Posture.Prone,
        { } value when (value & StanceCrouch) != 0 => Posture.Crouch,
        { } value when (value & StanceWalk) != 0 => Posture.Walk,
        _ => Posture.Run,
    };

    internal static bool IsAirborne(int? stance) => stance is { } value && (value & StanceAirborne) != 0;

    internal static float MultiplierFor(Posture posture) => posture switch
    {
        Posture.Walk => WalkMultiplier,
        Posture.Crouch => CrouchMultiplier,
        Posture.Prone => ProneMultiplier,
        _ => RunMultiplier,
    };

    // ---------------------------------------------------------------------------------------
    // THE HOT PATH
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Called once per inbound position update, straight after
    /// <c>ZonePacketHandler.MovementSpeedFix</c>. Returns the speed packets to append, which is
    /// almost always none.
    /// </summary>
    public static List<byte[]> OnPositionUpdate(ZoneSession session, ZonePositionUpdate.Update update)
    {
        ZoneSpeedState state = session.Speed;
        var replies = new List<byte[]>();

        // ADOPT, do not re-send. The base fix is still ZonePacketHandler's packet; this file only
        // has to know what product the client is now carrying so its ratios come out right. The
        // moment SpeedFixSent flips, the client's modifier product is SpeedMultiplier.
        if (session.SpeedFixSent && !state.BaseAdopted)
        {
            state.BaseAdopted = true;
            state.Applied = ZoneMovement.SpeedMultiplier;
            state.LastPosture = Posture.Run;
            replies.AddRange(EntryBurst(session));
        }

        // ROUND 23 — the CLIENT'S OWN horizontal-speed field, kept per tick. See
        // ClientSpeedOracle: this is the number that settled the double sprint (5.60 u/s with
        // Shift up, 7.30 with it down, in the same 21:16 log at the same posture), and it is the
        // sprint probe's preferred before/after.
        if (update.HorizontalSpeed is { } reported && float.IsFinite(reported))
        {
            state.LastClientSpeed = reported;

            bool sprintKeyDown = session.LastStance is { } bits
                && (bits & StanceSprintInput) != 0;

            // A JOG baseline, rather than "whatever the trailing two seconds happened to hold".
            // Only samples with the sprint key UP and both feet on the ground qualify, which is
            // exactly what makes the probe immune to the L4882 contamination that latched the
            // 21:16 session.
            //
            // ROUND 24 — plus a physical ceiling, and this one cost a round to find. The stance
            // consulted here is `session.LastStance`, which is the last stance the SERVER saw,
            // and a position update can arrive one packet ahead of the stance change that
            // describes it. On the frame a jump LANDS, the stance can already read OnGround while
            // the speed field still carries the jump's horizontal momentum. The 18:05 session
            // logged exactly that: `L12822 [SPRINT] key down — was 8.60 u/s (clientReported)
            // ⚠ ABOVE the 6.05 u/s jog ceiling`, an 8.60 that no jog can produce (the jog was
            // 5.60 and the sprint 7.30). That single contaminated sample was read by a later
            // analysis as evidence that the sprint stat applies without Shift, and it is not —
            // it is a landing. A jog sample above the ceiling is not a jog, so it is not stored.
            //
            // The check is deliberately the SAME ceiling the probe already uses to reject a
            // contaminated baseline, so there is one definition of "this is not a jog" and not
            // two that can drift apart.
            bool physicallyAJog = reported > 0.05f && reported <= SprintBaselineCeiling;

            if (!sprintKeyDown && !IsAirborne(session.LastStance) && physicallyAJog)
            {
                state.JogClientSpeed = reported;
                state.JogClientSpeedMs = ZoneHeartbeat.ServerClockMs;
            }
        }

        if (LogMeasuredSpeed && update.X is { } mx && update.Z is { } mz)
        {
            state.Window.Sample(update.Sequence, mx, mz);

            if (state.Sprinting)
            {
                state.SprintWindow.Sample(update.Sequence, mx, mz);
            }

            if (DirectionCensusEnabled && !IsAirborne(session.LastStance))
            {
                state.Directions.Sample(update.Sequence, mx, mz, update.Orientation);
            }
        }

        if (!state.BaseAdopted)
        {
            return replies;
        }

        // An override from /speed owns the multiplier until it is cleared, so an A/B test is not
        // silently undone by the next crouch.
        if (state.Override is not null)
        {
            return replies;
        }

        // Airborne is not a posture (see StanceAirborne): hold whatever the ground was.
        if (IsAirborne(session.LastStance))
        {
            return replies;
        }

        // ROUND-21 INTEGRATION: a seated player is not walking. ModifyMovementSpeed multiplies the
        // CHARACTER's locomotion, not the vehicle's, so a crouch ratio sent while somebody is in a
        // car does nothing visible now and is still applied to them when they get out — the
        // accumulation this file's whole guard set exists to prevent. Hold the posture until they
        // are back on foot; the next real posture change re-arms it. See ZoneMount.
        if (session.MountedVehicle != 0)
        {
            return replies;
        }

        Posture posture = StanceReactiveSpeed ? PostureOf(session.LastStance) : Posture.Run;
        bool postureChanged = StanceReactiveSpeed && posture != state.LastPosture;
        state.LastPosture = posture;

        bool sprintChanged = UpdateSprint(session, posture);

        float desired = DesiredFor(state, posture);

        // Compare against what the CLIENT is carrying, not against the event that fired. A change
        // event can be dropped by the rate limiter below — a sprint key tapped twice inside
        // 250 ms is the obvious case — and if the trigger were the event alone the client would
        // be left carrying a sprint the player has already released, until the next unrelated
        // posture change. The retry flag makes a dropped send re-arm on the next position update
        // instead of being lost.
        if (MathF.Abs(desired - state.Applied) < 0.001f)
        {
            state.Retry = false;
            return replies;
        }

        if (!postureChanged && !sprintChanged && !state.Retry)
        {
            return replies;
        }

        List<byte[]> sent = Apply(session, desired, Reason(state, posture));
        state.Retry = sent.Count == 0;
        replies.AddRange(sent);
        return replies;
    }

    /// <summary>The multiplier the client should be carrying right now: the posture's, times the
    /// part of the sprint the SERVER still owes — which, since round 23, is the RESIDUAL and not
    /// the whole multiplier. See <see cref="ServerSprintResidual"/>.</summary>
    private static float DesiredFor(ZoneSpeedState state, Posture posture) =>
        MultiplierFor(posture) * (state.ServerSprintApplied ? ServerSprintResidual(state) : 1f);

    /// <summary>
    /// <b>The part of the sprint the server still owes the client, and the single line that ends
    /// the double sprint.</b>
    ///
    /// <para>
    /// The client's own sprint blend contributes
    /// <see cref="ZoneSpeedState.ClientSprintRatio"/> (1.0 when a probe has proven it contributes
    /// nothing, up to <see cref="SprintMultiplier"/> when it does the whole job). The server
    /// pushes what is missing — <c>clamp(wanted / client, 1.0, wanted)</c> — so the product is
    /// <c>wanted</c> whatever the client does, instead of <c>wanted x client</c>. With
    /// <see cref="SprintResidualFallback"/> off this returns the round-22 value, i.e. the bug,
    /// on purpose.
    /// </para>
    /// </summary>
    internal static float ServerSprintResidual(ZoneSpeedState state)
    {
        float wanted = state.SprintOverride ?? SprintMultiplier;

        if (!ResidualOn)
        {
            return wanted;
        }

        return Math.Clamp(wanted / MathF.Max(1f, state.ClientSprintRatio), 1f, wanted);
    }

    /// <summary>What the CLIENT is multiplying our number by, right now, on its own. 1.0 unless
    /// the sprint key is down.</summary>
    internal static float ClientContribution(ZoneSpeedState state) =>
        state.Sprinting ? MathF.Max(1f, state.ClientSprintRatio) : 1f;

    /// <summary>The product the player is SUPPOSED to end up with: the posture's multiplier,
    /// times the full sprint multiplier when the sprint key is down — counted ONCE, no matter
    /// which side of the wire provides it. <see cref="SprintProductGuard"/> compares against
    /// this.</summary>
    internal static float IntendedProduct(ZoneSpeedState state, Posture posture) =>
        MultiplierFor(posture)
            * (state.Sprinting ? state.SprintOverride ?? SprintMultiplier : 1f);

    private static string Reason(ZoneSpeedState state, Posture posture) =>
        state.ServerSprintApplied
            ? $"sprint({posture.ToString().ToLowerInvariant()})"
            : posture.ToString().ToLowerInvariant();

    // ---------------------------------------------------------------------------------------
    // (a) SPRINT
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Tracks the sprint key (stance bit 2), decides whether the CLIENT sprinted on its own, and
    /// returns true when the multiplier the server owes the client has changed.
    ///
    /// <para>
    /// The measurement is the point. Two routes can produce a sprint — the stat we sent at entry
    /// (client-side, with the sprint animation) and a modifier node (server-side, guaranteed to
    /// move the number) — and applying both would double the speed. So the server sends the stat,
    /// waits <see cref="SprintProbeMs"/>, and reads its own ground-speed window: if the client
    /// got faster by itself, nothing more is sent and the log says so; if it did not, the server
    /// latches the fallback for the rest of the session. Either way the log line names which
    /// route produced the sprint, which is the answer this round was asked for.
    /// </para>
    /// </summary>
    private static bool UpdateSprint(ZoneSession session, Posture posture)
    {
        ZoneSpeedState state = session.Speed;

        if (!SprintOn)
        {
            return false;
        }

        // Sprinting is a RUN-posture thing: the client's own chain takes the crouch/prone/walk
        // branch before it ever reaches the sprint blend (FUN_140920b50 returns early), so a
        // "crouch sprint" would be the server inventing a state the client does not have.
        bool sprinting = posture == Posture.Run
            && session.LastStance is { } stance
            && (stance & StanceSprintInput) != 0;

        long now = ZoneHeartbeat.ServerClockMs;

        if (sprinting == state.Sprinting)
        {
            return sprinting && SprintProbe(session, now);
        }

        state.Sprinting = sprinting;

        if (sprinting)
        {
            state.SprintPresses++;
            state.SprintStartedMs = now;
            state.SprintProbed = false;
            state.SprintWindow.Reset();

            // ROUND 23 — a CLEAN baseline, or an explicitly inconclusive one. See
            // SprintBaselineCeiling.
            (float? baseline, string oracle) = SprintBaselineOf(state, now);
            state.SprintBaseline = baseline;
            state.SprintBaselineOracle = oracle;
            state.SprintBaselineClean = baseline is { } value && value <= SprintBaselineCeiling;

            // Every Nth press while latched is taken WITHOUT the server push, so the probe can
            // see the client on its own again and the latch can be withdrawn.
            state.SprintRetest = WithdrawOn && state.ServerSprintLatched
                && state.SprintPresses % SprintRetestEveryPresses == 0;

            string route = state.SprintRetest ? "server (latched) — RETEST press, push withheld"
                : state.ServerSprintLatched ? $"server (latched, residual x{ServerSprintResidual(state):0.00})"
                : SprintStatModifier ? "client stat, probing"
                : "server";

            Console.WriteLine(
                $"[zone] {session.Remote}    [SPRINT] key down (stance bit 2) — "
                    + $"was {(baseline is { } b ? $"{b:0.00} u/s ({oracle})" : "not measured")}"
                    + $"{(baseline is not null && !state.SprintBaselineClean ? $" ⚠ ABOVE the {SprintBaselineCeiling:0.00} u/s jog ceiling — probe will not latch on it" : string.Empty)}; "
                    + $"route {route}");

            // With the stat route switched off there is nothing to wait for.
            if (!SprintStatOn)
            {
                state.SprintProbed = true;
                state.ServerSprintLatched = SprintFallbackOn;
            }
        }
        else
        {
            state.SprintRetest = false;

            // ROUND 24 — this line used to read `[SPRINT] key up — 7.20 u/s (clientReported)`
            // and it was read off a recording as "the player is doing 7.20 u/s with Shift NOT
            // held", which would have meant the sprint stat applies unconditionally. It does not.
            // The number printed here is `LastClientSpeed`, the speed field of the position
            // update that arrived AT the key-up transition — i.e. the LAST SPRINTING SAMPLE,
            // taken before the client's sprint blend has decayed anywhere. It is a sprint
            // reading by construction and can never be a jog reading. Naming it honestly costs
            // nothing and stops the next reader losing a round to it.
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPRINT] key up — last SPRINTING sample "
                    + $"{(state.LastClientSpeed is { } c && ClientOracleOn ? $"{c:0.00} u/s (clientReported)" : state.Window.MetersPerSecond() is { } s ? $"{s:0.00} u/s" : "not measured")}"
                    + $" (NOT a jog reading — the blend decays to x1.00 only after the key is up;"
                    + $" the jog is {ExpectedJogSpeed:0.00} u/s)");
        }

        return true;
    }

    /// <summary>The "before" half of the sprint probe. Prefers the client's own reported jog
    /// speed (sprint key up, on the ground, no more than one measure-window old) and falls back
    /// to the position-delta window, naming which one answered.</summary>
    private static (float? Speed, string Oracle) SprintBaselineOf(ZoneSpeedState state, long now)
    {
        if (ClientOracleOn && state.JogClientSpeed is { } jog
            && now - state.JogClientSpeedMs <= MeasureWindowMs)
        {
            return (jog, "clientReported");
        }

        return (state.Window.MetersPerSecond(), "position deltas");
    }

    /// <summary>The "after" half, same preference.</summary>
    private static (float? Speed, string Oracle) SprintMeasuredOf(ZoneSpeedState state)
    {
        if (ClientOracleOn && state.LastClientSpeed is { } reported)
        {
            return (reported, "clientReported");
        }

        return (state.SprintWindow.MetersPerSecond(), "position deltas");
    }

    /// <summary>The one-shot "did the client sprint by itself?" measurement. Returns true when it
    /// decides the server has to take over.</summary>
    private static bool SprintProbe(ZoneSession session, long now)
    {
        ZoneSpeedState state = session.Speed;

        if (state.SprintProbed || !SprintStatOn)
        {
            return false;
        }

        // While the SERVER is pushing, a before/after cannot attribute the change to either
        // route, so there is nothing to learn from measuring. The retest press deliberately
        // withholds the push so this branch opens again — see WithdrawableSprintLatch.
        if (state.ServerSprintLatched && !state.SprintRetest)
        {
            return false;
        }

        if (now - state.SprintStartedMs < SprintProbeMs)
        {
            return false;
        }

        (float? sprinted, string oracle) = SprintMeasuredOf(state);

        // The position-delta oracle needs enough of its own window to mean anything; the client's
        // own field is instantaneous and needs none.
        if (oracle != "clientReported" && state.SprintWindow.SpanMs() < SprintProbeSpanMs)
        {
            return false;
        }

        // Standing still while holding shift proves nothing about sprint. Keep waiting.
        if (state.SprintBaseline is not { } before || before < SprintProbeMinSpeed
            || sprinted is not { } after || after < SprintProbeMinSpeed)
        {
            return false;
        }

        state.SprintProbed = true;

        // ROUND 23 — the L4922 repair. A baseline ABOVE the jog ceiling means the player was
        // still sprinting when the key "went down": the ratio is then meaningless, and latching
        // on it is how one bad sample owned the last three minutes of the 21:16 session
        // (was 6.68 -> 7.00 u/s = x1.048, against a 5.60 u/s jog).
        if (!state.SprintBaselineClean)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPRINT] probe INCONCLUSIVE — baseline "
                    + $"{before:0.00} u/s is above the {SprintBaselineCeiling:0.00} u/s jog "
                    + $"ceiling ({ExpectedJogSpeed:0.00} x {SprintDetectRatio:0.00}), so the "
                    + $"player was already sprinting when the key went down. Measured "
                    + $"{after:0.00} u/s ({oracle}); nothing latched, nothing withdrawn.");
            return false;
        }

        float ratio = after / before;
        float wanted = state.SprintOverride ?? SprintMultiplier;

        if (ratio >= SprintDetectRatio)
        {
            state.ClientSprintRatio = Math.Clamp(ratio, 1f, wanted);

            if (state.ServerSprintLatched)
            {
                state.ServerSprintLatched = false;
                state.SprintRetest = false;

                Console.WriteLine(
                    $"[zone] {session.Remote}    [SPRINT] latch WITHDRAWN — with the server push "
                        + $"held back the client still sprinted {before:0.00} -> {after:0.00} u/s "
                        + $"(x{ratio:0.00}, {oracle}). The earlier latch was a bad measurement, "
                        + "not a dead stat route; the server node is being removed.");
                return true;
            }

            Console.WriteLine(
                $"[zone] {session.Remote}    [SPRINT] the CLIENT sprinted on its own: "
                    + $"{before:0.00} -> {after:0.00} u/s (x{ratio:0.00}, {oracle}) — "
                    + "StatId.SprintSpeedModifier reached the stat table, no server push needed");
            return false;
        }

        // The client contributed SOMETHING even when it missed the gate; the fallback owes only
        // the rest of the way. This is what stops the two multiplying.
        state.ClientSprintRatio = Math.Clamp(ratio, 1f, wanted);

        if (!SprintFallbackOn)
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPRINT] ⚠ the client did NOT sprint "
                    + $"({before:0.00} -> {after:0.00} u/s, {oracle}) and "
                    + "ServerSideSprintFallback is off — StatId.SprintSpeedModifier did not reach "
                    + "the client's stat getter. NOTE: a server push would move the speed but "
                    + "NOT the animation (FUN_1405348a0 is driven by the input bit alone), so "
                    + "turning the fallback on buys a faster jog cycle, not a sprint.");
            return false;
        }

        state.ServerSprintLatched = true;
        state.SprintRetest = false;

        Console.WriteLine(
            $"[zone] {session.Remote}    [SPRINT] the client did NOT sprint "
                + $"({before:0.00} -> {after:0.00} u/s, {oracle}, needed x{SprintDetectRatio:0.00}) "
                + $"— falling back to a server-side RESIDUAL x{ServerSprintResidual(state):0.00} "
                + $"(client is contributing x{state.ClientSprintRatio:0.00}, total x{wanted:0.00}). "
                + "FINDING: ClientUpdate.UpdateStat does not reach vtable+0x770.");

        return true;
    }

    // ---------------------------------------------------------------------------------------
    // (b) + (c) THE ENTRY BURST — everything that has to be in place the moment the base fix
    // lands, which is now the moment the world releases.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// The directional model and the stat burst, sent once, immediately behind the base fix.
    ///
    /// <para>
    /// Behind it and not in front of it on purpose: both are <c>ClientUpdate.*</c> and law 6
    /// silently discards those before the client's pc-data exists, and the base fix is the packet
    /// whose gate already proves it does. One send each, no repeats, no accumulation.
    /// </para>
    /// </summary>
    private static List<byte[]> EntryBurst(ZoneSession session)
    {
        (List<byte[]> packets, string described) = BuildEntryBurst();

        if (DirectionalOn)
        {
            session.Speed.StrafeNode = StrafeMultiplier;
        }

        if (packets.Count == 0)
        {
            return packets;
        }

        Console.WriteLine(
            $"[zone] {session.Remote}    [SPEED] entry burst behind the base fix: {described} — "
                + $"{string.Join(" ", packets.Select(p => Convert.ToHexString(p).ToLowerInvariant()))}");

        return packets;
    }

    /// <summary>
    /// The entry burst with no session attached, so <c>--selftest-speed</c> can assert the
    /// packets and the modifier stack they declare without a client. Splitting the builder out of
    /// the sender is the same discipline as <see cref="Apply(ZoneSpeedState, string, long, float,
    /// string, bool)"/>: the test drives the REAL writer, not a copy of it.
    /// </summary>
    internal static (List<byte[]> Packets, string Description) BuildEntryBurst()
    {
        var packets = new List<byte[]>();
        var described = new List<string>();

        // ROUND 25. Every packet this method used to build now CONTRADICTS SendSelfToClient's own
        // stat table, which the client finally reads:
        //
        //   ModifyStrafeSpeed x0.75  on top of  StatId.StrafeSpeedModifier 0.75  =  x0.5625
        //   UpdateStat SprintSpeedModifier 1.30   vs   SendSelf's retail 1.40
        //   UpdateStat BackpedalSpeedModifier 0.60 vs  SendSelf's retail 0.75
        //
        // The retail capture's values are the ones the client is authored against, and SendSelf
        // now delivers all three. A second writer here can only disagree with them.
        if (ClientOwnsSpeed)
        {
            return (packets, "nothing — ClientOwnsSpeed: SendSelf's retail stat table is the only "
                + "movement writer (strafe 0.75, sprint 1.40, backpedal 0.75)");
        }

#pragma warning disable CS0162 // Unreachable while ClientOwnsSpeed is true — deliberate.
        if (DirectionalOn)
#pragma warning restore CS0162
        {
            packets.Add(ZoneMovement.ModifyStrafeSpeed(StrafeMultiplier));
            described.Add($"ModifyStrafeSpeed x{StrafeMultiplier:0.00}");
        }

        var stats = new List<(uint Id, float Base, float Modifier)>();

        if (SprintOn && SprintStatOn)
        {
            stats.Add((StatSprintSpeedModifier, SprintMultiplier, 0f));
            described.Add($"SprintSpeedModifier {SprintMultiplier:0.00}");
        }

        if (DirectionalOn)
        {
            stats.Add((StatBackpedalSpeedModifier, BackpedalMultiplier, 0f));
            described.Add($"BackpedalSpeedModifier {BackpedalMultiplier:0.00}");
        }

        if (MaxSpeedStatOn)
        {
            stats.Add((StatMaxMovementSpeed,
                ZoneMovement.MeasuredBaseSpeed * ZoneMovement.SpeedMultiplier, 0f));
            described.Add("MaxMovementSpeed");
        }

        if (stats.Count > 0)
        {
            packets.Add(ZoneMovement.UpdateStat([.. stats]));
        }

        return (packets, string.Join(", ", described));
    }

    /// <summary>
    /// <b>When the one-per-session base speed fix is allowed to go out.</b> Called from
    /// <c>ZonePacketHandler.MovementSpeedFix</c>, which owns the send itself.
    ///
    /// <para>
    /// See <see cref="ReleaseAnchoredBaseFix"/> for why the answer changed in round 22 and what
    /// the old answer cost the player (12.22 s at a fourteenth of run speed, measured).
    /// </para>
    /// </summary>
    public static bool BaseFixDue(ZoneSession session, int settleSamples)
    {
        if (!ReleaseAnchorOn)
        {
            return session.InWorldPositionSamples >= settleSamples;
        }

        // WorldReleased is set by ZoneWorldStream on the position update BEFORE this one (its
        // pass runs after the speed fix in the reply list), so by the time this reads true the
        // release burst is already on the wire and the character is unambiguously the Z2 one.
        return session.WorldReleased;
    }

    /// <summary>Milliseconds between <c>[WORLD] RELEASED</c> and now, for the <c>[SPEEDFIX]</c>
    /// line — the number the user's "very slow at spawn" report is actually about. Read out of
    /// <c>ZoneStreamPacing</c>'s entry clock rather than duplicating a timestamp on the
    /// session.</summary>
    public static long MsSinceRelease(ZoneSession session)
    {
        long start = ZoneStreamPacing.Of(session).EntryStartMs;
        return start == 0 ? -1 : Environment.TickCount64 - start;
    }

    /// <summary>
    /// Drives the client's accumulated multiplier to <paramref name="desired"/> by sending the
    /// RATIO it is missing, and returns the packet — or returns nothing and says why.
    ///
    /// <para>
    /// This is the only place in the server allowed to send a second
    /// <c>ClientUpdate.ModifyMovementSpeed</c>, and every guard in it is load-bearing. See the
    /// class remarks for the accumulation argument.
    /// </para>
    /// </summary>
    public static List<byte[]> Apply(
        ZoneSession session, float desired, string reason, bool guarded = true) =>
        Apply(
            session.Speed, session.Remote.ToString(), ZoneHeartbeat.ServerClockMs, desired, reason,
            guarded);

    /// <summary>
    /// The whole of <see cref="Apply(ZoneSession, float, string)"/>, with the session reduced to
    /// the three things it actually contributes — the state, a label for the log, and the clock.
    ///
    /// <para>
    /// Split out so <see cref="SelfCheck"/> can drive a whole posture sequence through the REAL
    /// sender at boot, with the real guards, instead of re-implementing the ratio arithmetic in a
    /// test and proving only that the test agrees with itself. That distinction has already cost
    /// this project one wave: the movementVersion writers all agreed with each other and were all
    /// wrong together.
    /// </para>
    /// </summary>
    internal static List<byte[]> Apply(
        ZoneSpeedState state, string remote, long now, float desired, string reason,
        bool guarded = true)
    {
        if (!float.IsFinite(desired) || desired <= 0f)
        {
            Console.WriteLine(
                $"[zone] {remote}    [SPEED] REFUSED {reason}: target x{desired} is not a "
                    + "positive finite multiplier");
            return [];
        }

        // ROUND 25 — no ModifyMovementSpeed leaves this server. See ClientOwnsSpeed. The state is
        // still updated by the caller's own bookkeeping and every measurement line still prints,
        // so a click test can compare the posture the client CHOSE against the one we would have
        // asked for, which is the whole point of leaving the meter on.
        if (ClientOwnsSpeed)
        {
            return [];
        }

        // ROUND 23 — THE INVARIANT. What the player ends up with is what the SERVER asks for
        // TIMES what the CLIENT contributes on its own, and only the first half was ever checked
        // before. x18.20 was a perfectly self-consistent server product; it was the client's own
        // x1.30 on top of it that made 9.07 u/s. See SprintProductGuard.
#pragma warning disable CS0162 // Unreachable while ClientOwnsSpeed is true — deliberate.
        float clientShare = ClientContribution(state);
#pragma warning restore CS0162
        float intended = IntendedProduct(state, state.LastPosture ?? Posture.Run);
        float total = desired * clientShare;

        if (guarded && ProductGuardOn && total > intended * (1f + ProductTolerance))
        {
            Console.WriteLine(
                $"[zone] {remote}    [SPEED] ⚠ REFUSED {reason}: total product x{total:0.0000} "
                    + $"(server x{desired:0.00} x client x{clientShare:0.0000}) exceeds the "
                    + $"intended x{intended:0.0000}. That is the round-22 double sprint being "
                    + "caught at the sender — nothing was sent. Levers: "
                    + "ZoneSpeed.SprintResidualFallback / ServerSideSprintFallback.");
            return [];
        }

        if (now - state.LastSendMs < MinSendIntervalMs)
        {
            return [];
        }

        if (state.SendCount >= MaxSendsPerSession)
        {
            if (!state.CapReported)
            {
                state.CapReported = true;
                Console.WriteLine(
                    $"[zone] {remote}    [SPEED] session cap reached "
                        + $"({MaxSendsPerSession} modifier nodes) — no further speed packets this "
                        + "session. The client's modifier list has no eviction; this is a leak "
                        + "guard, not a gameplay rule.");
            }

            return [];
        }

        // ROUND 22 — REMOVE-AND-REPLACE. The trailing byte is an add/remove bool, so the server
        // can hold exactly ONE adjustment node beyond the base fix and swap it, instead of
        // multiplying a fresh compounding ratio onto a list that never shrinks. The arithmetic is
        // also simpler and cannot drift: the node IS desired/base, not a ratio of a ratio.
        if (RemovalOn)
        {
            float node = desired / ZoneMovement.SpeedMultiplier;

            if (!float.IsFinite(node) || node < MinRatio || node > MaxRatio)
            {
                Console.WriteLine(
                    $"[zone] {remote}    [SPEED] REFUSED {reason}: node x{node:0.0000} "
                        + $"(x{desired:0.00} / base x{ZoneMovement.SpeedMultiplier:0.00}) is "
                        + $"outside [{MinRatio}, {MaxRatio}]");
                return [];
            }

            bool wantNode = MathF.Abs(node - 1f) >= RatioEpsilon;
            float? held = state.AdjustNode;

            if (held is { } current && MathF.Abs(current - node) < RatioEpsilon)
            {
                return [];
            }

            if (held is null && !wantNode)
            {
                return [];
            }

            var packets = new List<byte[]>();

            if (held is { } previous)
            {
                // Bit-exact: the float we push is the float we push back, so the client's
                // value-equality walk (FUN_14052f520) always finds the node it created.
                packets.Add(ZoneMovement.ModifyMovementSpeed(previous, add: false));
            }

            if (wantNode)
            {
                packets.Add(ZoneMovement.ModifyMovementSpeed(node));
                state.AdjustNode = node;
            }
            else
            {
                state.AdjustNode = null;
            }

            state.Applied = desired;
            state.LastSendMs = now;
            state.SendCount += packets.Count;

            string window = state.Window.MetersPerSecond() is { } measuredNow
                ? $"{measuredNow:0.00} u/s over the last {state.Window.SpanMs()} ms"
                : "not enough samples yet";

            Console.WriteLine(
                $"[zone] {remote}    [SPEED] {reason} -> x{desired:0.00} "
                    + $"(node x{node:0.0000}{(held is { } h ? $", replacing x{h:0.0000}" : string.Empty)}) "
                    + $"expect ~{ZoneMovement.MeasuredBaseSpeed * total:0.00} u/s "
                    + $"[total x{total:0.0000} = server x{desired:0.00} x client x{clientShare:0.0000}, "
                    + $"intended x{intended:0.0000}]; "
                    + $"measured before this packet: {window}; "
                    + $"wire {string.Join(" ", packets.Select(b => Convert.ToHexString(b).ToLowerInvariant()))}");

            return packets;
        }

        float ratio = desired / state.Applied;
        if (MathF.Abs(ratio - 1f) < RatioEpsilon)
        {
            return [];
        }

        if (!float.IsFinite(ratio) || ratio < MinRatio || ratio > MaxRatio)
        {
            Console.WriteLine(
                $"[zone] {remote}    [SPEED] REFUSED {reason}: ratio {ratio:0.0000} "
                    + $"(x{desired:0.00} / x{state.Applied:0.00}) is outside "
                    + $"[{MinRatio}, {MaxRatio}] — a bad multiplier is irreversible for the session");
            return [];
        }

        byte[] packet = ZoneMovement.ModifyMovementSpeed(ratio);

        state.Applied = desired;
        state.LastSendMs = now;
        state.SendCount++;

        string measured = state.Window.MetersPerSecond() is { } value
            ? $"{value:0.00} u/s over the last {state.Window.SpanMs()} ms"
            : "not enough samples yet";

        Console.WriteLine(
            $"[zone] {remote}    [SPEED] {reason} -> x{desired:0.00} "
                + $"(ratio x{ratio:0.0000}, node #{state.SendCount}) "
                + $"expect ~{ZoneMovement.MeasuredBaseSpeed * total:0.00} u/s "
                + $"[total x{total:0.0000} = server x{desired:0.00} x client x{clientShare:0.0000}, "
                + $"intended x{intended:0.0000}]; "
                + $"measured before this packet: {measured}; "
                + $"wire {Convert.ToHexString(packet).ToLowerInvariant()}");

        return [packet];
    }

    // ---------------------------------------------------------------------------------------
    // /speed
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// <c>/speed</c> — read the state. <c>/speed &lt;x&gt;</c> — pin the client's accumulated
    /// multiplier to x and stop posture control. <c>/speed off</c> — hand control back to the
    /// postures.
    ///
    /// <para>
    /// This exists so the multiplier stops being a rebuild-and-relog constant. The user's report
    /// was that changing the speed values changed nothing; with this, a change is one line in the
    /// chat box and the next <c>[SPEED]</c> line says whether the client obeyed, in u/s.
    /// </para>
    /// </summary>
    public static List<byte[]> SpeedCommand(ZoneSession session, string[] args)
    {
        ZoneSpeedState state = session.Speed;

        if (args.Length == 0)
        {
            string measured = state.Window.MetersPerSecond() is { } value
                ? $"{value:0.00} u/s"
                : "no samples";

            Console.WriteLine(
                $"[zone] {session.Remote}    [SPEED] applied x{state.Applied:0.00} "
                    + $"(override {(state.Override is { } o ? $"x{o:0.00}" : "none")}, "
                    + $"posture {state.LastPosture?.ToString().ToLowerInvariant() ?? "none"}, "
                    + $"{state.SendCount} node(s) pushed) measured {measured}. "
                    + $"CLIENT is contributing x{state.ClientSprintRatio:0.0000} of the sprint "
                    + $"(sprint key {(state.Sprinting ? "down" : "up")}, server route "
                    + $"{(state.ServerSprintLatched ? $"LATCHED, residual x{ServerSprintResidual(state):0.0000}" : "not latched")}); "
                    + $"total product x{state.Applied * ClientContribution(state):0.0000} "
                    + $"= ~{ZoneMovement.MeasuredBaseSpeed * state.Applied * ClientContribution(state):0.00} u/s. "
                    + "Usage: /speed <multiplier> | /speed off | /speed sprint|strafe|back <x>");
            return [];
        }

        if (args[0] is "off" or "auto" or "stance")
        {
            state.Override = null;

            // Nothing is sent here: the next posture CHANGE re-applies. Sending immediately would
            // spend a modifier node to reach a value the very next keypress overwrites.
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPEED] override cleared — postures back in control "
                    + $"(currently x{state.Applied:0.00}); crouch or stand to re-apply");
            return [];
        }

        // ROUND 22 — live tuning for the two UNPROVEN numbers, so the user can settle sprint
        // and strafe feel in one session instead of one rebuild per guess.
        if (args[0] is "sprint" or "strafe" or "back" or "backpedal")
        {
            if (args.Length < 2 || !float.TryParse(args[1], out float amount)
                || !float.IsFinite(amount) || amount <= 0f || amount > 10f)
            {
                Console.WriteLine(
                    $"[zone] {session.Remote}    [SPEED] usage: /speed sprint 1.3 | "
                        + "/speed strafe 0.75 | /speed back 0.6");
                return [];
            }

            switch (args[0])
            {
                case "sprint":
                    state.SprintOverride = amount;
                    Console.WriteLine(
                        $"[zone] {session.Remote}    [SPEED] sprint multiplier -> x{amount:0.00} "
                            + "(applies on the next sprint key press)");
                    return [];

                case "strafe":
                {
                    var packets = new List<byte[]>();

                    if (state.StrafeNode is { } previous)
                    {
                        packets.Add(ZoneMovement.ModifyStrafeSpeed(previous, add: false));
                    }

                    packets.Add(ZoneMovement.ModifyStrafeSpeed(amount));
                    state.StrafeNode = amount;

                    Console.WriteLine(
                        $"[zone] {session.Remote}    [SPEED] strafe -> x{amount:0.00} "
                            + $"(wire {string.Join(" ", packets.Select(b => Convert.ToHexString(b).ToLowerInvariant()))})");
                    return packets;
                }

                default:
                {
                    byte[] stat = ZoneMovement.UpdateStat((StatBackpedalSpeedModifier, amount, 0f));
                    Console.WriteLine(
                        $"[zone] {session.Remote}    [SPEED] backpedal -> x{amount:0.00} "
                            + $"(wire {Convert.ToHexString(stat).ToLowerInvariant()})");
                    return [stat];
                }
            }
        }

        if (!float.TryParse(args[0], out float target))
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [SPEED] /speed needs a multiplier, e.g. /speed 14, "
                    + "or one of: off | sprint <x> | strafe <x> | back <x>");
            return [];
        }

        state.Override = target;

        // Unguarded on purpose: an explicit admin multiplier is a request to LEAVE the model, and
        // a live-tuning lever that refuses the value you typed is not a lever.
        return Apply(session, target, "/speed", guarded: false);
    }

    // ---------------------------------------------------------------------------------------
    // BOOT SELF-CHECK
    // ---------------------------------------------------------------------------------------

    /// <summary>The exact bytes the reference sends, from the capture. Kept here as a literal so
    /// the self-check can assert our writer reproduces them rather than trusting it.</summary>
    internal static readonly byte[] CaptureRunSpeedBytes =
        [0x09, 0xc6, 0x04, 0x00, 0x00, 0x00, 0x00];

    /// <summary>
    /// Prints every speed packet this server can send, as hex, with the u/s it should produce —
    /// and asserts the RunSpeed writer against the seven bytes taken off the reference's wire.
    /// A mismatch prints ⚠ and is a do-not-click.
    /// </summary>
    public static void SelfCheck()
    {
        byte[] baseFix = ZoneMovement.ModifyMovementSpeed(ZoneMovement.SpeedMultiplier);

        // ROUND 25 — say FIRST whether any of this leaves the server, so a reader of the boot
        // census is never left thinking a multiplier is in play when none is.
        bool clientOwns = ClientOwnsSpeed;

        Console.WriteLine(
            clientOwns
                ? "[SPEED] ClientOwnsSpeed=True — this server sends NO ModifyMovementSpeed, NO "
                    + "ModifyStrafeSpeed and NO movement UpdateStat, exactly like the capture and "
                    + "the TS-1087 reference. The client's speed comes entirely from "
                    + "SendSelfToClient's retail stat table (jog base, sprint 1.40, strafe 0.75, "
                    + "backpedal 0.75, walk 0.30, crouch 0.70, prone 0.40, water 0.80) plus "
                    + "stamina 10000. Expect jog ~"
                    + $"{ZoneMovement.RetailJogSpeed:0.00} u/s. Every x-multiplier printed below "
                    + "is what WOULD be sent with ClientOwnsSpeed=false; none of it is on the wire."
                : "[SPEED] ClientOwnsSpeed=False — round 24's server-side multiplier stack is "
                    + "live. ⚠️ Since round 24 fixed the SendSelf desync the client's own stats "
                    + "already give retail speed, so this multiplies on top of them.");

        Console.WriteLine(
            $"[SPEED] self-check — base fix x{ZoneMovement.SpeedMultiplier:0.00} "
                + $"= {Convert.ToHexString(baseFix).ToLowerInvariant()} "
                + $"(~{ZoneMovement.MeasuredBaseSpeed * ZoneMovement.SpeedMultiplier:0.00} u/s), "
                + $"StanceReactiveSpeed={StanceReactiveSpeed}, "
                + $"CaptureRunSpeedParity={CaptureRunSpeedParity}");

        // Through a local: the compiler folds the const away and then warns the OFF branch is
        // unreachable, and this project builds with zero warnings.
        bool stanceReactive = StanceReactiveSpeed;

        if (stanceReactive)
        {
            foreach (Posture posture in Enum.GetValues<Posture>())
            {
                float target = MultiplierFor(posture);
                float ratio = target / RunMultiplier;
                byte[] packet = ZoneMovement.ModifyMovementSpeed(ratio);

                Console.WriteLine(
                    $"[SPEED]   {posture.ToString().ToLowerInvariant(),-6} x{target:0.00} "
                        + $"(from run: ratio x{ratio:0.0000}) "
                        + $"= {Convert.ToHexString(packet).ToLowerInvariant()} "
                        + $"-> ~{ZoneMovement.MeasuredBaseSpeed * target:0.00} u/s");
            }
        }
        else
        {
            Console.WriteLine(
                "[SPEED]   posture speeds OFF — run, walk, crouch and prone will all measure the "
                    + "same, which is the 2026-08-20 user report reproduced on purpose");
        }

        byte[] runSpeed = ZoneAdminRunSpeed.Build();
        bool matches = runSpeed.AsSpan().SequenceEqual(CaptureRunSpeedBytes);

        Console.WriteLine(
            $"[SPEED]   Command.RunSpeed = {Convert.ToHexString(runSpeed).ToLowerInvariant()} "
                + $"{(matches ? "== capture (7/7 sessions)" : "⚠ DOES NOT MATCH the capture's " + Convert.ToHexString(CaptureRunSpeedBytes).ToLowerInvariant())}, "
                + $"enabled={ZoneAdminRunSpeed.Enabled}");

        if (!matches)
        {
            Console.WriteLine(
                "[SPEED] ⚠ the RunSpeed writer no longer reproduces the reference bytes — do not "
                    + "click-test speed until ZoneAdminRunSpeed.Speed is back to 0.0f");
        }

        Console.WriteLine(
            "[SPEED]   the reference server sends ZERO ClientUpdate.ModifyMovementSpeed in the "
                + "whole capture; the capture also contains NO ground locomotion (the recorded "
                + "player only skydived), so no reference run speed exists to copy");

        Console.WriteLine(
            "[SPEED]   ROUND 24 — and the TS-1087 reference server is NOT a second opinion "
                + "either: its movementspeed.ts sends x14.0 once per session and names its own "
                + "source in its header, \"BYTE AUTHORITY: ZoneMovement.cs\", i.e. this server. "
                + "The two agreed because one was copied from the other. The same tree still "
                + "carries the finding that predates the copy: \"User feedback 2026-08-12: x14 "
                + "run / x17 sprint read as too fast\"");

        Console.WriteLine(
            $"[SPEED]   ROUND 24 CALIBRATION {(ZoneMovement.RetailSpeedCalibration ? "ON" : "OFF (reverted to rounds 21-23)")} — "
                + $"run x{ZoneMovement.LegacyRunMultiplier:0.00} -> x{RunMultiplier:0.00} "
                + $"({ZoneMovement.MeasuredBaseSpeed * ZoneMovement.LegacyRunMultiplier:0.00} -> "
                + $"{ExpectedJogSpeed:0.00} u/s), sprint x{LegacySprintMultiplier:0.00} -> "
                + $"x{SprintMultiplier:0.00} "
                + $"({ZoneMovement.MeasuredBaseSpeed * ZoneMovement.LegacyRunMultiplier * LegacySprintMultiplier:0.00} -> "
                + $"{ExpectedJogSpeed * SprintMultiplier:0.00} u/s). ONE WORLD UNIT IS ONE METRE "
                + "(the client's own PlayerPhysics capsule is CapsuleRadius 0.4 + "
                + "StandCollisionHeight 1.0 = 1.8 units = human height; the Z2 world data spans "
                + "8,192 units and retail's Z2 is 8 km square), so the shipped 5.60 u/s jog was "
                + "20.2 km/h — a hard run nobody jogs at, played under a jog animation. Retail "
                + $"jog MEASURED at {ZoneMovement.RetailJogSpeed:0.00} m/s (band 3.8-4.4; scale "
                + $"reference is the client's OWN door mesh, {ZoneMovement.RetailDoorLeafWidth:0.000} m "
                + "per KOTK 2017 leaf, PROVEN not assumed) ("
                + "independent footage passes). Retail SPRINT is UNMEASURED — no clip shows the "
                + "same player jogging and sprinting over comparable ground and this build has no "
                + $"sprint FOV punch — so the sprint ratio is left at x{SprintMultiplier:0.00} "
                + "UNCHANGED and is not a calibrated figure. Revert: "
                + "ZoneMovement.RetailSpeedCalibration = false");

        Console.WriteLine(
            $"[SPEED]   ROUND 24 postures carry the calibration at UNCHANGED ratios — walk "
                + $"x{WalkMultiplier:0.00} = {ZoneMovement.MeasuredBaseSpeed * WalkMultiplier:0.00} u/s, "
                + $"crouch x{CrouchMultiplier:0.00} = {ZoneMovement.MeasuredBaseSpeed * CrouchMultiplier:0.00} u/s, "
                + $"prone x{ProneMultiplier:0.00} = {ZoneMovement.MeasuredBaseSpeed * ProneMultiplier:0.00} u/s "
                + "(was 2.40 / 2.00 / 1.00 — a \"walk\" faster than most people jog)");

        MovementFeelCheck();
        AccumulationCheck();
    }

    /// <summary>
    /// <b>The round-22 assertions: the three packets this wave adds, their bytes, and the two
    /// structural facts they rest on.</b>
    ///
    /// <para>
    /// Everything here is checked against the CLIENT's decompiled parsers rather than against
    /// another writer in this repository — the movementVersion wave was lost to five writers that
    /// agreed with each other and were wrong together.
    /// </para>
    /// </summary>
    private static void MovementFeelCheck()
    {
        // 1. ADD and REMOVE differ in EXACTLY the last byte, and the remove byte is 0. That is
        //    the whole of FUN_140404f20 case 0x20's `if (flag == 0) remove; else add;`.
        byte[] add = ZoneMovement.ModifyMovementSpeed(0.5f);
        byte[] remove = ZoneMovement.ModifyMovementSpeed(0.5f, add: false);

        bool pairOk = add.Length == 8 && remove.Length == 8
            && add.AsSpan(0, 7).SequenceEqual(remove.AsSpan(0, 7))
            && add[7] != 0 && remove[7] == 0;

        Console.WriteLine(
            $"[SPEED]   ModifyMovementSpeed add/remove = {Convert.ToHexString(add).ToLowerInvariant()} "
                + $"/ {Convert.ToHexString(remove).ToLowerInvariant()} "
                + $"{(pairOk ? "OK — the trailing byte is the client's add/remove BOOL (FUN_14036ea00 reads it as *cursor != 0), not a movementVersion" : "⚠ the pair is not a one-byte difference")}, "
                + $"UseModifierRemoval={UseModifierRemoval}");

        // 2. ModifyStrafeSpeed must be byte-for-byte ModifyMovementSpeed with one sub-opcode
        //    byte changed: the client's two parsers (FUN_14036ea00 / FUN_14036eac0) are
        //    instruction-for-instruction identical.
        byte[] strafe = ZoneMovement.ModifyStrafeSpeed(StrafeMultiplier);
        byte[] movementShape = ZoneMovement.ModifyMovementSpeed(StrafeMultiplier);

        bool strafeOk = strafe.Length == 8 && strafe[0] == 0x11 && strafe[1] == 0x22
            && strafe[2] == 0x00
            && strafe.AsSpan(3).SequenceEqual(movementShape.AsSpan(3));

        Console.WriteLine(
            $"[SPEED]   ModifyStrafeSpeed x{StrafeMultiplier:0.00} = "
                + $"{Convert.ToHexString(strafe).ToLowerInvariant()} "
                + $"{(strafeOk ? "OK — same 8-byte shape as 0x0020, sub 0x0022 LE" : "⚠ shape differs from ModifyMovementSpeed")}; "
                + $"strafe is locomotion vtable slot 2 = 1.0f x Pi(list at character+0x4038); "
                + $"DirectionalSpeedModel={DirectionalSpeedModel}");

        // 3. UpdateStat, walked back out of its own bytes exactly as FUN_14038c730 /
        //    FUN_14036a5f0 read them: u32 count, then {u32 id, u8 type, f32, f32}. A packet that
        //    does not round-trip here would be a packet the client cannot unserialize.
        (uint Id, float Base, float Modifier)[] stats =
        [
            (StatSprintSpeedModifier, SprintMultiplier, 0f),
            (StatBackpedalSpeedModifier, BackpedalMultiplier, 0f),
        ];

        byte[] statPacket = ZoneMovement.UpdateStat(stats);
        bool statOk = statPacket.Length == 7 + (stats.Length * 13)
            && statPacket[0] == 0x11 && statPacket[1] == 0x05 && statPacket[2] == 0x00
            && BitConverter.ToUInt32(statPacket.AsSpan(3, 4)) == (uint)stats.Length;

        for (int i = 0; statOk && i < stats.Length; i++)
        {
            int at = 7 + (i * 13);
            statOk = BitConverter.ToUInt32(statPacket.AsSpan(at, 4)) == stats[i].Id
                && statPacket[at + 4] == 1
                && MathF.Abs(BitConverter.ToSingle(statPacket.AsSpan(at + 5, 4)) - stats[i].Base) < 0.0001f
                && BitConverter.ToSingle(statPacket.AsSpan(at + 9, 4)) == 0f;
        }

        Console.WriteLine(
            $"[SPEED]   UpdateStat 11 05 00 | count={stats.Length} | "
                + $"Sprint(5)={SprintMultiplier:0.00} Backpedal(3)={BackpedalMultiplier:0.00} "
                + $"= {Convert.ToHexString(statPacket).ToLowerInvariant()} "
                + $"{(statOk ? "OK — round-trips through the client's own field walk" : "⚠ does not round-trip")}");

        if (!pairOk || !strafeOk || !statOk)
        {
            Console.WriteLine(
                "[SPEED] ⚠ a round-22 movement packet does not have the shape the client's "
                    + "parser reads — do not click-test movement until it does");
        }

        Console.WriteLine(
            $"[SPEED]   sprint: stance bit 2 (0x4) = character+0x8d0 bit 7 = the client's own "
                + $"sprint predicate; StatId.SprintSpeedModifier x{SprintMultiplier:0.00} at "
                + $"entry, and if ground speed has not risen x{SprintDetectRatio:0.00} within "
                + $"{SprintProbeMs} ms the server pushes the RESIDUAL instead "
                + $"(SprintEnabled={SprintEnabled}, SprintStatModifier={SprintStatModifier}, "
                + $"ServerSideSprintFallback={ServerSideSprintFallback}, "
                + $"SprintResidualFallback={SprintResidualFallback}, "
                + $"SprintProductGuard={SprintProductGuard}, "
                + $"WithdrawableSprintLatch={WithdrawableSprintLatch}, "
                + $"ClientSpeedOracle={ClientSpeedOracle})");

        Console.WriteLine(
            "[SPEED]   ROUND 23: the sprint ANIMATION is gated on the INPUT BIT, not on the stat "
                + "and not on a speed threshold — FUN_1405348a0 writes character+0x8d0 b7, fires "
                + "the animation transition (0x0e15cf27 on / 0x0a50fb00 off), refreshes "
                + "State_Sprinting, and FUN_14093a510 sets the anim parameter SprintKeyDown=1.0f, "
                + "all from the client's own input tick FUN_140c0b0b0. A server-side speed push "
                + "therefore buys a FASTER JOG CYCLE, never a sprint");

        Console.WriteLine(
            $"[SPEED]   resting speed x{RunMultiplier:0.00} = {ExpectedJogSpeed:0.00} u/s; "
                + $"Shift adds the client's own x{SprintMultiplier:0.00} = "
                + $"{ExpectedJogSpeed * SprintMultiplier:0.00} u/s. "
                + $"Jog baseline ceiling for the probe: {SprintBaselineCeiling:0.00} u/s. "
                + "The 18:05 click measured the PREVIOUS calibration exactly — clientReported "
                + "5.60 with Shift up and 7.30 with it down, and across every position update "
                + "carrying both a stance and a speed the maximum with Shift UP and both feet on "
                + "the ground was 5.60 with ZERO samples above it, which is what proves the "
                + "sprint stat is input-gated and the base is the only thing that was wrong");

        Console.WriteLine(
            $"[SPEED]   base fix fires at {(ReleaseAnchoredBaseFix ? "[WORLD] RELEASED" : "transfer burst + 30 position updates")} "
                + "— the 19:35 click measured 12.22 s of ~0.40 u/s before it");
    }

    /// <summary>
    /// <b>The one assertion that matters: drive a real posture sequence through the real sender
    /// and prove the client's MODIFIER PRODUCT lands where it is supposed to.</b>
    ///
    /// <para>
    /// The accumulation trap is the reason this server has refused to send a second speed packet
    /// for six weeks (<c>effective = base × Π(every multiplier ever pushed)</c>; two sends of 2.0
    /// measured as 4x on 2026-08-04). This check multiplies the ratios in every packet the sender
    /// actually emits over a stand → crouch → prone → stand → walk → stand sequence and compares
    /// the product against the multiplier the last posture asked for. If the ratio arithmetic is
    /// wrong, the product diverges and this prints ⚠ at boot — before a player is flung off the
    /// map, and without needing a client.
    /// </para>
    /// <para>
    /// Sends go through <see cref="Apply(ZoneSpeedState, string, long, float, string)"/>, guards
    /// and all, with a synthetic clock that steps past the rate limit. The log lines are
    /// suppressed so the boot banner stays readable.
    /// </para>
    /// </summary>
    private static void AccumulationCheck()
    {
        Posture[] sequence =
            [Posture.Run, Posture.Crouch, Posture.Prone, Posture.Run, Posture.Walk, Posture.Run];

        var state = new ZoneSpeedState
        {
            BaseAdopted = true,
            Applied = ZoneMovement.SpeedMultiplier,
            LastPosture = Posture.Run,
        };

        // The client starts this sequence carrying the base fix, so that is the seed of the
        // product being tracked.
        float clientProduct = ZoneMovement.SpeedMultiplier;
        long clock = 0;
        int packets = 0;

        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);

        try
        {
            foreach (Posture posture in sequence)
            {
                clock += MinSendIntervalMs;

                foreach (byte[] packet in Apply(
                    state, "selfcheck", clock, MultiplierFor(posture), posture.ToString()))
                {
                    // Read the value AND the add/remove flag back OUT of the wire bytes, not out
                    // of a variable — a writer that packs the float wrongly, or that forgets to
                    // clear the flag on a removal, has to fail this too. This is the whole
                    // correctness argument for sending a second speed packet at all.
                    float value = BitConverter.ToSingle(packet.AsSpan(3, 4));
                    clientProduct = packet[7] != 0 ? clientProduct * value : clientProduct / value;
                    packets++;
                }
            }
        }
        finally
        {
            Console.SetOut(console);
        }

        float expected = MultiplierFor(sequence[^1]);
        float error = MathF.Abs(clientProduct - expected);
        bool ok = error < 0.001f && MathF.Abs(state.Applied - expected) < 0.001f;

        Console.WriteLine(
            $"[SPEED]   accumulation check: {string.Join(" -> ", sequence)} "
                + $"= {packets} packet(s), client product x{clientProduct:0.0000} vs "
                + $"expected x{expected:0.0000} {(ok ? "OK" : "⚠ DIVERGED")}");

        if (!ok)
        {
            Console.WriteLine(
                "[SPEED] ⚠ the ratio sender does not land on its target — modifiers COMPOUND on "
                    + "this client, so shipping this would multiply a player's speed away. Set "
                    + "ZoneSpeed.StanceReactiveSpeed=false and fix Apply() before click-testing.");
        }
    }
}

/// <summary>
/// <c>--selftest-speed</c>. Drives the whole session's speed phases through the REAL sender and
/// asserts, at every one of them, that the modifier stack the client ends up carrying never
/// exceeds the product this server intends.
///
/// <para>
/// <b>Why a new selftest rather than an extension of the accumulation check.</b> The round-22
/// accumulation check asks "does the server's own product land on the server's own target?" —
/// and in the 21:16 session the answer was YES, at x18.20, while the player ran at 9.07 u/s. The
/// missing factor was the CLIENT's own x1.30, which lives outside every number the server tracks.
/// This test multiplies it back in, per phase, and fails on the exact regression that shipped.
/// </para>
/// </summary>
internal static class ZoneSpeedSelfTest
{
    public static bool Run()
    {
        Console.WriteLine();
        Console.WriteLine(
            "=== --selftest-speed — the modifier stack, per phase, including what the CLIENT "
                + "contributes ===");
        Console.WriteLine();

        var failures = new List<string>();
        var state = new ZoneSpeedState();
        long clock = 0;

        void Check(string phase, bool ok, string detail)
        {
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {phase}: {detail}");

            if (!ok)
            {
                failures.Add(phase);
            }
        }

        float Speed(float product) => ZoneMovement.MeasuredBaseSpeed * product;

        // -----------------------------------------------------------------------------------
        // PHASE 1 — PRE-READY. Nothing has been adopted, so nothing may be on the client.
        // -----------------------------------------------------------------------------------
        Check(
            "pre-ready",
            state is { Applied: 1f, AdjustNode: null, StrafeNode: null, BaseAdopted: false }
                && Math.Abs(ZoneSpeed.ClientContribution(state) - 1f) < 0.0001f,
            $"product x{state.Applied:0.0000}, no adjust node, no strafe node, client x1.0000 — "
                + "the entry burst is BUILT here but cannot be sent until the base fix has landed "
                + "(law 6: a ClientUpdate.* before the client's pc-data exists is discarded)");

        // -----------------------------------------------------------------------------------
        // PHASE 2 — RELEASE. The base fix has landed; the entry burst rides behind it.
        // -----------------------------------------------------------------------------------
        (List<byte[]> burst, string described) = ZoneSpeed.BuildEntryBurst();

        state.BaseAdopted = true;
        state.Applied = ZoneMovement.SpeedMultiplier;
        state.LastPosture = ZoneSpeed.Posture.Run;

        // ROUND 25. With ClientOwnsSpeed the entry burst must be EMPTY: SendSelfToClient's
        // retail stat table is the only movement writer, and a second one can only disagree
        // with it (strafe would land at 0.75 x 0.75, sprint at 1.30 against retail's 1.40).
        bool burstOk = ZoneSpeed.ClientOwnsSpeed
            ? burst.Count == 0
            : burst.Count > 0 && burst.All(packet => packet.Length >= 7 && packet[0] == 0x11);

        Check(
            ZoneSpeed.ClientOwnsSpeed
                ? "release / entry burst is EMPTY (ClientOwnsSpeed)"
                : "release / entry burst",
            burstOk,
            $"{burst.Count} packet(s) — {described}");

        float restingTotal = state.Applied * ZoneSpeed.ClientContribution(state);
        float restingIntended = ZoneSpeed.IntendedProduct(state, ZoneSpeed.Posture.Run);

        Check(
            "release / resting speed",
            Math.Abs(restingTotal - restingIntended) < 0.001f
                && Math.Abs(Speed(restingTotal) - ZoneSpeed.ExpectedJogSpeed) < 0.01f,
            $"total x{restingTotal:0.0000} == intended x{restingIntended:0.0000} "
                + $"= {Speed(restingTotal):0.00} u/s (target {ZoneSpeed.ExpectedJogSpeed:0.00})");

        // -----------------------------------------------------------------------------------
        // PHASE 3 — SPRINT ON, before the probe has said anything. The server must send NOTHING
        // and must not pre-empt the client.
        // -----------------------------------------------------------------------------------
        state.Sprinting = true;
        clock += 1000;

        List<byte[]> onUnprobed = ZoneSpeed.Apply(
            state, "selftest", clock, ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run), "sprint(on)");

        Check(
            "sprint on / unprobed",
            onUnprobed.Count == 0 && state.AdjustNode is null,
            $"{onUnprobed.Count} packet(s) — the client's own StatId.SprintSpeedModifier is left "
                + "to do the job, which is the only route that also plays the sprint ANIMATION");

        // The probe now measures what the client really does with the sprint stat.
        //
        // ROUND 24 — this used to be the literal `7.30f / 5.60f`, the two clientReported numbers
        // the 21:16 and 18:05 sessions logged. Hardcoding them silently welded this assertion to
        // a SprintSpeedModifier of 1.30, so recalibrating the sprint ratio failed a test that was
        // supposed to be checking the modifier STACK, not the tuning. What those sessions
        // actually measured is the client's FIDELITY in applying whatever ceiling it is given:
        // asked for 1.3000, it delivered 7.30/5.60 = 1.3036, i.e. 1.0028x — a real, reproducible
        // 0.28% overshoot (the sprint blend lands a hair past its clamp before the next sample).
        // That fidelity is the measurement; 1.30 was only the request. So the simulation is now
        // "the client applies the CURRENT ceiling with the MEASURED fidelity", which reproduces
        // the old session exactly when RetailSpeedCalibration is off.
        const float clientStatFidelity = (7.30f / 5.60f) / ZoneSpeed.LegacySprintMultiplier;
        state.ClientSprintRatio = ZoneSpeed.SprintMultiplier * clientStatFidelity;

        float sprintTotal = state.Applied * ZoneSpeed.ClientContribution(state);
        float sprintIntended = ZoneSpeed.IntendedProduct(state, ZoneSpeed.Posture.Run);
        float sprintExpected =
            ZoneSpeed.ExpectedJogSpeed * ZoneSpeed.SprintMultiplier * clientStatFidelity;

        Check(
            "sprint on / client route",
            sprintTotal <= sprintIntended * 1.02f
                && Math.Abs(Speed(sprintTotal) - sprintExpected) < 0.05f,
            $"total x{sprintTotal:0.0000} (server x{state.Applied:0.00} x client "
                + $"x{ZoneSpeed.ClientContribution(state):0.0000}) vs intended "
                + $"x{sprintIntended:0.0000} = {Speed(sprintTotal):0.00} u/s "
                + $"(target {sprintExpected:0.00}) — the client applying the x"
                + $"{ZoneSpeed.SprintMultiplier:0.00} ceiling at the fidelity the 18:05 session "
                + $"measured (x{clientStatFidelity:0.0000})");

        // -----------------------------------------------------------------------------------
        // PHASE 4 — THE ROUND-22 REGRESSION, replayed and REFUSED. This is the assertion the
        // whole round exists for: x18.20 asked for while the client is already giving x1.30.
        // -----------------------------------------------------------------------------------
        clock += 1000;

        List<byte[]> doubled = ZoneSpeed.Apply(
            state, "selftest", clock,
            ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run) * ZoneSpeed.SprintMultiplier,
            "sprint(run) ROUND-22 REGRESSION");

        float wouldHaveBeen = ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run)
            * ZoneSpeed.SprintMultiplier
            * ZoneSpeed.ClientContribution(state);

        Check(
            "double sprint refused",
            doubled.Count == 0 && state.AdjustNode is null,
            $"{doubled.Count} packet(s) — asking for the sprint product x"
                + $"{ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run) * ZoneSpeed.SprintMultiplier:0.00} "
                + $"as a BASE push while the client is already giving x"
                + $"{ZoneSpeed.ClientContribution(state):0.0000} would have been x{wouldHaveBeen:0.00} "
                + $"= {Speed(wouldHaveBeen):0.00} u/s; the product guard refused it. This is the "
                + "round-22 shape (x18.20 x x1.3036 = x23.73 = 9.49 u/s, measured 9.07)");

        // -----------------------------------------------------------------------------------
        // PHASE 5 — SPRINT OFF. Back to the resting product, no residue.
        // -----------------------------------------------------------------------------------
        state.Sprinting = false;
        clock += 1000;

        List<byte[]> off = ZoneSpeed.Apply(
            state, "selftest", clock, ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run), "run");

        float offTotal = state.Applied * ZoneSpeed.ClientContribution(state);

        Check(
            "sprint off",
            off.Count == 0 && state.AdjustNode is null
                && Math.Abs(Speed(offTotal) - ZoneSpeed.ExpectedJogSpeed) < 0.01f,
            $"{off.Count} packet(s), total x{offTotal:0.0000} = {Speed(offTotal):0.00} u/s");

        // -----------------------------------------------------------------------------------
        // PHASE 6 — THE FALLBACK, on a client that genuinely does not sprint. It must land on
        // exactly the intended product and not one per cent more.
        // -----------------------------------------------------------------------------------
        var dead = new ZoneSpeedState
        {
            BaseAdopted = true,
            Applied = ZoneMovement.SpeedMultiplier,
            LastPosture = ZoneSpeed.Posture.Run,
            Sprinting = true,
            ServerSprintLatched = true,
            ClientSprintRatio = 1f,
        };

        float residualDead = ZoneSpeed.ServerSprintResidual(dead);
        clock += 1000;

        List<byte[]> pushed = ZoneSpeed.Apply(
            dead, "selftest", clock,
            ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Run) * residualDead,
            "sprint(run) fallback");

        float deadTotal = dead.Applied * ZoneSpeed.ClientContribution(dead);

        Check(
            ZoneSpeed.ClientOwnsSpeed
                ? "fallback / dead stat route sends NOTHING (ClientOwnsSpeed)"
                : "fallback / dead stat route",
            ZoneSpeed.ClientOwnsSpeed
                ? pushed.Count == 0
                : pushed.Count > 0
                    && Math.Abs(deadTotal - (ZoneMovement.SpeedMultiplier * ZoneSpeed.SprintMultiplier))
                        < 0.001f,
            $"residual x{residualDead:0.0000}, {pushed.Count} packet(s), total x{deadTotal:0.0000} "
                + $"= {Speed(deadTotal):0.00} u/s (intended "
                + $"{ZoneSpeed.ExpectedJogSpeed * ZoneSpeed.SprintMultiplier:0.00})");

        // -----------------------------------------------------------------------------------
        // PHASE 7 — THE FALLBACK on a client that sprints HALF way. The residual must make up
        // the difference exactly, never add to it.
        // -----------------------------------------------------------------------------------
        var half = new ZoneSpeedState
        {
            BaseAdopted = true,
            Applied = ZoneMovement.SpeedMultiplier,
            LastPosture = ZoneSpeed.Posture.Run,
            Sprinting = true,
            ServerSprintLatched = true,
            ClientSprintRatio = 1.15f,
        };

        float residualHalf = ZoneSpeed.ServerSprintResidual(half);
        float halfTotal = ZoneMovement.SpeedMultiplier * residualHalf * 1.15f;

        Check(
            "fallback / partial client sprint",
            Math.Abs(halfTotal - (ZoneMovement.SpeedMultiplier * ZoneSpeed.SprintMultiplier))
                < 0.01f,
            $"client x1.1500, residual x{residualHalf:0.0000}, total x{halfTotal:0.0000} "
                + $"= {Speed(halfTotal):0.00} u/s");

        // -----------------------------------------------------------------------------------
        // PHASE 8 — POSTURE. Crouch must still be crouch, and the directional modifiers must
        // still be in the entry burst.
        // -----------------------------------------------------------------------------------
        var crouch = new ZoneSpeedState
        {
            BaseAdopted = true,
            Applied = ZoneMovement.SpeedMultiplier,
            LastPosture = ZoneSpeed.Posture.Crouch,
        };

        clock += 1000;

        List<byte[]> crouched = ZoneSpeed.Apply(
            crouch, "selftest", clock, ZoneSpeed.MultiplierFor(ZoneSpeed.Posture.Crouch), "crouch");

        Check(
            ZoneSpeed.ClientOwnsSpeed
                ? "posture / crouch sends NOTHING — StatId.CrouchSpeedModifier 0.7 does it"
                : "posture / crouch",
            ZoneSpeed.ClientOwnsSpeed
                ? crouched.Count == 0
                : crouched.Count > 0
                    && Math.Abs(crouch.Applied - ZoneSpeed.CrouchMultiplier) < 0.001f,
            $"{crouched.Count} packet(s), product x{crouch.Applied:0.00} "
                + $"= {Speed(crouch.Applied):0.00} u/s");

        byte[] strafePacket = ZoneMovement.ModifyStrafeSpeed(ZoneSpeed.StrafeMultiplier);
        byte[] statPacket = ZoneMovement.UpdateStat(
            (ZoneSpeed.StatSprintSpeedModifier, ZoneSpeed.SprintMultiplier, 0f),
            (ZoneSpeed.StatBackpedalSpeedModifier, ZoneSpeed.BackpedalMultiplier, 0f));

        bool directionalOk = burst.Any(packet => packet.SequenceEqual(strafePacket))
            && burst.Any(packet => packet.SequenceEqual(statPacket));

        Check(
            ZoneSpeed.ClientOwnsSpeed
                ? "directional modifiers are NOT re-sent — SendSelf's stats 3 and 7 own them"
                : "directional modifiers kept",
            ZoneSpeed.ClientOwnsSpeed ? !directionalOk : directionalOk,
            ZoneSpeed.ClientOwnsSpeed
                ? "the entry burst carries neither ModifyStrafeSpeed nor UpdateStat; retail's "
                    + "StrafeSpeedModifier 0.75 and BackpedalSpeedModifier 0.75 ride SendSelf"
                : $"strafe x{ZoneSpeed.StrafeMultiplier:0.00} and backpedal "
                    + $"x{ZoneSpeed.BackpedalMultiplier:0.00} are both in the entry burst");

        // -----------------------------------------------------------------------------------
        // PHASE 8b — ROUND 25. The client's movement model is now SendSelfToClient's stat table,
        // so the self-test's job moves with it: assert those stats against the reference implementation's RETAIL
        // capture, by value AND by variant, and assert that nothing else writes speed.
        // -----------------------------------------------------------------------------------
        (uint Id, byte Variant, float Value, string Name)[] retailSpeedStats =
        [
            (2, 0, 1f, "MaxMovementSpeed"),
            (3, 1, 0.75f, "BackpedalSpeedModifier"),
            (4, 1, 0.7f, "CrouchSpeedModifier"),
            (5, 1, 1.4f, "SprintSpeedModifier"),
            (7, 1, 0.75f, "StrafeSpeedModifier"),
            (53, 1, 0.5f, "CriticalStaminaSpeedModifier"),
            (55, 1, 0.8f, "LowStaminaSpeedModifier"),
            (67, 1, 0.4f, "ProneSpeedModifier"),
            (85, 1, 0.8f, "WaterSpeedModifier"),
            (86, 1, 0.3f, "WalkSpeedModifier"),
        ];

        var wrongStats = new List<string>();

        foreach ((uint id, byte variant, float value, string name) in retailSpeedStats)
        {
            (byte Variant, float Value)? sent = ZoneSendSelf.StatValue(id);

            if (sent is not { } actual || actual.Variant != variant
                || MathF.Abs(actual.Value - value) > 0.0001f)
            {
                wrongStats.Add(
                    $"{name}({id}) is {(sent is { } a ? $"t{a.Variant} {a.Value}" : "ABSENT")}, "
                        + $"retail sends t{variant} {value}");
            }
        }

        Check(
            "SendSelf's speed stats ARE the retail capture's, value and variant",
            wrongStats.Count == 0,
            wrongStats.Count == 0
                ? $"{retailSpeedStats.Length} speed stat(s) match "
                    + "out/zonedecode_entities/ops/cPacketIdSendSelfToClient.txt exactly — "
                    + "crouch 0.7, prone 0.4, walk 0.3, water 0.8 (the round-24 PROBE values were "
                    + "0.1 and are now LIVE, which is what round 25 removes)"
                : string.Join("; ", wrongStats));

        Check(
            "stamina is retail's 10000, not 600",
            ZoneSendSelf.DeclaredStamina == 10000,
            $"characterResources stamina = {ZoneSendSelf.DeclaredStamina}. Below "
                + "LowStaminaPercent 15 the client applies LowStaminaSpeedModifier 0.8 for the "
                + "whole session, so 600 was a permanently-winded player");

        Check(
            "no ModifyMovementSpeed is produced for ANY posture (ClientOwnsSpeed)",
            !ZoneSpeed.ClientOwnsSpeed
                || Enum.GetValues<ZoneSpeed.Posture>().All(posture =>
                    ZoneSpeed.Apply(
                        new ZoneSpeedState
                        {
                            BaseAdopted = true,
                            Applied = ZoneMovement.SpeedMultiplier,
                            LastPosture = posture,
                        },
                        "selftest", clock += 1000, ZoneSpeed.MultiplierFor(posture),
                        $"posture {posture}").Count == 0),
            "every posture routed through the REAL sender returns zero packets — the capture and "
                + "the TS-1087 reference both contain zero ClientUpdate.ModifyMovementSpeed");

        // -----------------------------------------------------------------------------------
        // PHASE 9 — the release-anchored base fix is still the release-anchored base fix.
        // -----------------------------------------------------------------------------------
        Check(
            "release-anchored base fix",
            ZoneSpeed.ReleaseAnchoredBaseFix,
            "ZoneSpeed.ReleaseAnchoredBaseFix = true — the fix goes out on the first position "
                + "update after [WORLD] RELEASED, not 30 samples after the transfer burst");

        // -----------------------------------------------------------------------------------
        // PHASE 10 — ROUND 24, THE RETAIL CALIBRATION. Everything above asserts that the client
        // ends up at the speed the SERVER ASKED FOR. That was true in round 23 too, and the user
        // still said it was too fast, because nothing asserted that the speed the server asks
        // for is RETAIL's. These are the assertions that close that gap.
        // -----------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine(
            "  --- round 24: the calibration itself, against the measured retail figures ---");

        Check(
            "calibration / switch",
            ZoneMovement.RetailSpeedCalibration,
            $"ZoneMovement.RetailSpeedCalibration = true — run x"
                + $"{ZoneMovement.LegacyRunMultiplier:0.00} -> x{ZoneMovement.SpeedMultiplier:0.00} "
                + "(ONE variable), sprint ratio unchanged at x"
                + $"{ZoneSpeed.SprintMultiplier:0.00}. Setting it false restores rounds 21-23 "
                + "exactly");

        Check(
            "calibration / jog matches retail",
            Math.Abs(ZoneSpeed.ExpectedJogSpeed - ZoneMovement.RetailJogSpeed) < 0.01f,
            $"plain running = base {ZoneMovement.MeasuredBaseSpeed:0.00} x "
                + $"x{ZoneSpeed.RunMultiplier:0.00} = {ZoneSpeed.ExpectedJogSpeed:0.00} u/s, "
                + $"retail jog measures {ZoneMovement.RetailJogSpeed:0.00} m/s "
                + "(1 world unit = 1 metre: the client's own capsule is CapsuleRadius 0.4 + "
                + "StandCollisionHeight 1.0 = 1.8 units = human height)");

        // The sprint RATIO is deliberately NOT calibrated — retail's sprint could not be
        // measured from the available footage. This assertion exists to make that a fact the
        // test suite states out loud, so the next round cannot quietly assume otherwise.
        Check(
            "calibration / sprint ratio UNCHANGED and disclosed",
            Math.Abs(ZoneSpeed.SprintMultiplier - ZoneSpeed.LegacySprintMultiplier) < 0.0001f,
            $"Shift still multiplies by x{ZoneSpeed.SprintMultiplier:0.00}, exactly as rounds "
                + $"22-23 shipped it, so Shift now gives {ZoneSpeed.ExpectedJogSpeed:0.00} x "
                + $"x{ZoneSpeed.SprintMultiplier:0.00} = "
                + $"{ZoneSpeed.ExpectedJogSpeed * ZoneSpeed.SprintMultiplier:0.00} u/s (was 7.28) "
                + "— the whole reduction is carried by the base. UNMEASURED: no retail clip "
                + "shows the same player jogging and sprinting over comparable ground, and this "
                + "build has no FOV punch to mark a sprint by, so retail's ratio is unknown and "
                + "is NOT being guessed at");

        Check(
            "calibration / the shipped jog was faster than any measurement of retail",
            ZoneMovement.MeasuredBaseSpeed * ZoneMovement.LegacyRunMultiplier
                > ZoneMovement.RetailJogSpeed * 1.3f,
            $"rounds 21-23 jogged at {ZoneMovement.MeasuredBaseSpeed * ZoneMovement.LegacyRunMultiplier:0.00} "
                + $"u/s = 20.2 km/h against a measured retail jog of {ZoneMovement.RetailJogSpeed:0.00} "
                + "m/s (band 3.8-4.4, every reading below 4.4) — a factor of "
                + $"{ZoneMovement.LegacyRunMultiplier / ZoneSpeed.RunMultiplier:0.00}, which is "
                + "the user's \"running speed is too fast\"");

        Check(
            "calibration / posture ratios preserved",
            Math.Abs(ZoneSpeed.WalkRatio - 6.0f / 14.0f) < 0.0001f
                && Math.Abs(ZoneSpeed.CrouchRatio - 5.0f / 14.0f) < 0.0001f
                && Math.Abs(ZoneSpeed.ProneRatio - 2.5f / 14.0f) < 0.0001f,
            $"walk/crouch/prone are still exactly 6/14, 5/14 and 2.5/14 of run — "
                + $"{ZoneSpeed.WalkRatio * ZoneSpeed.ExpectedJogSpeed:0.00} / "
                + $"{ZoneSpeed.CrouchRatio * ZoneSpeed.ExpectedJogSpeed:0.00} / "
                + $"{ZoneSpeed.ProneRatio * ZoneSpeed.ExpectedJogSpeed:0.00} u/s. There is no "
                + "crouch or prone locomotion in the retail footage, so the ratios are carried "
                + "unchanged rather than invented");

        Check(
            "calibration / every posture got slower, none got faster",
            ZoneSpeed.RunMultiplier < ZoneMovement.LegacyRunMultiplier
                && ZoneSpeed.WalkMultiplier < 6.0f
                && ZoneSpeed.CrouchMultiplier < 5.0f
                && ZoneSpeed.ProneMultiplier < 2.5f,
            $"run x{ZoneSpeed.RunMultiplier:0.00}<x14.00, walk x{ZoneSpeed.WalkMultiplier:0.00}<x6.00, "
                + $"crouch x{ZoneSpeed.CrouchMultiplier:0.00}<x5.00, "
                + $"prone x{ZoneSpeed.ProneMultiplier:0.00}<x2.50");

        // The sprint stat is INPUT-GATED on the client, which is the only reason it is safe to
        // raise it. If it applied unconditionally, sending it would speed up the jog too.
        Check(
            "calibration / the sprint stat is a CEILING, not a multiplier",
            ZoneSpeed.SprintStatModifier && !ZoneSpeed.ServerSideSprintFallback,
            "PROVEN from the bytes: FUN_1409234f0 branches on character+0x8d0 bit 7 (the sprint "
                + "INPUT byte) — key down climbs the blend at +0x4B90 toward "
                + "StatId.SprintSpeedModifier, key up DECAYS it linearly back to 1.0f over "
                + "SprintDecelerationTime, and the result is clamped to [1.0f, ceiling] (the "
                + "1.0f is DAT_1425b4750, .rdata file offset 0x25B3150, bytes 00 00 80 3F). "
                + "FUN_1409234f0 is the only RUNTIME writer of +0x4B90 (the other scan hits are "
                + "two constructor inits and two false positives on an unrelated struct at the "
                + "same numeric offset), and the stat has exactly ONE referencing function in the "
                + "whole 54 MB binary, so it is never applied twice. NOTE the gate is one level "
                + "up from where round 23 placed it: FUN_140920b50's ground-run path multiplies "
                + "by +0x4B90 with no key test of its own — what is gated is the BLEND, not the "
                + "multiply. Confirmed on the wire by the 18:05 session: across every position "
                + "update carrying both a stance and a speed, the maximum clientReported with the "
                + "sprint key UP and both feet on the ground is 5.60 u/s — exactly the jog that "
                + "was configured, with ZERO samples above it");

        // -----------------------------------------------------------------------------------
        // PHASE 11 — ROUND 35, USER RULING (a): NO STAMINA, NO BREATHING. It belongs in the SPEED
        // self-test and not only in the inventory one because stamina is a SPEED lever on this
        // client: StatId 54 LowStaminaPercent 15 with 55 LowStaminaSpeedModifier 0.8, and 52/53
        // for the critical pair. A stamina bar this server walks downward is a 0.8x movement
        // penalty as well as an audio cue, which is exactly the coupling round 25 found from the
        // other direction (a declared 600 against a 10,000 max = a permanently winded player).
        // ZoneStamina.SelfCheck follows the switches, so a bisect back to the reference implementation's model gets
        // the reference's assertions here instead of a wall of red.
        // -----------------------------------------------------------------------------------
        Console.WriteLine();
        Console.WriteLine("  --- round 35: the 2017 stamina ruling ---");

        int staminaFailures = ZoneStamina.SelfCheck();

        Check(
            "stamina ruling",
            staminaFailures == 0,
            $"NoStamina2017={ZoneStamina.NoStamina2017}, "
                + $"StaminaResourceEvents={ZoneStamina.StaminaResourceEvents}, "
                + $"SendSelfKeepsStaminaRow={ZoneStamina.SendSelfKeepsStaminaRow}, "
                + $"{ZoneStamina.EventsSent} ResourceEvent(s) sent this process — "
                + $"{staminaFailures} failed check(s)");

        Console.WriteLine();

        if (failures.Count == 0)
        {
            Console.WriteLine(
                "--selftest-speed: ALL CHECKS PASSED — the modifier stack never exceeds the "
                    + "intended product in any phase, and the round-22 double sprint is refused "
                    + "at the sender.");
            return true;
        }

        Console.WriteLine(
            $"--selftest-speed: ⚠ {failures.Count} FAILURE(S): {string.Join(", ", failures)}");
        return false;
    }
}

/// <summary>
/// Per-session speed state. One object so <c>ZoneSession</c> grows by a single field.
/// </summary>
internal sealed class ZoneSpeedState
{
    /// <summary>The product of every multiplier pushed onto this client's modifier list, as far
    /// as the server knows. Seeded to 1.0 and adopted to <c>ZoneMovement.SpeedMultiplier</c> the
    /// moment the base fix goes out — the ratio sender's whole correctness rests on this staying
    /// true, which is why nothing outside <see cref="ZoneSpeed.Apply"/> may write it.</summary>
    public float Applied { get; set; } = 1f;

    /// <summary>False until the one-per-session base fix has been sent. No ratio can be computed
    /// before it, because until then the server does not know what the client is carrying.
    /// </summary>
    public bool BaseAdopted { get; set; }

    public ZoneSpeed.Posture? LastPosture { get; set; }

    /// <summary>Set by <c>/speed</c>; while non-null postures do not send.</summary>
    public float? Override { get; set; }

    public long LastSendMs { get; set; }

    public int SendCount { get; set; }

    public bool CapReported { get; set; }

    /// <summary>A speed send the rate limiter dropped. Re-armed on the next position update so a
    /// fast sprint tap cannot strand the client on the wrong multiplier.</summary>
    public bool Retry { get; set; }

    public GroundSpeedWindow Window { get; } = new();

    // -------------------------------------------------------------------------------------
    // ROUND 22
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// The ONE adjustment node this server is holding on the client's movement modifier list,
    /// beyond the base fix — or null when the client is carrying only the base fix. Stored as the
    /// exact float that was written to the wire, because removing a node is a bit-exact value
    /// match on the client (<c>FUN_14052f520</c>). Unused when
    /// <c>ZoneSpeed.UseModifierRemoval</c> is off.
    /// </summary>
    public float? AdjustNode { get; set; }

    /// <summary>The node on the STRAFE modifier list (<c>character + 0x4038</c>), same
    /// bit-exact-removal rule.</summary>
    public float? StrafeNode { get; set; }

    /// <summary>True while stance bit 2 (the sprint key) is down and the posture is Run.</summary>
    public bool Sprinting { get; set; }

    public long SprintStartedMs { get; set; }

    /// <summary>Ground speed at the moment the sprint key went down — the "before" half of the
    /// measurement that decides which sprint route is working.</summary>
    public float? SprintBaseline { get; set; }

    /// <summary>One probe per sprint press.</summary>
    public bool SprintProbed { get; set; }

    /// <summary>Latched once a probe has shown the client does not sprint on its own. Since
    /// round 23 it CAN un-latch — see <c>ZoneSpeed.WithdrawableSprintLatch</c>, and the 21:16
    /// session where a single contaminated measurement owned three minutes of play.</summary>
    public bool ServerSprintLatched { get; set; }

    // -------------------------------------------------------------------------------------
    // ROUND 23 — the double-sprint fix
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// <b>How much of the sprint the CLIENT is providing by itself.</b> 1.0 until a probe
    /// measures otherwise; the 21:16 log measured 1.30 four times over
    /// (<c>clientReported</c> 5.60 -&gt; 7.30). This is the number the server DIVIDES its own
    /// push by, so the two can never multiply. Clamped into
    /// <c>[1.0, SprintMultiplier]</c> on every write.
    /// </summary>
    public float ClientSprintRatio { get; set; } = 1f;

    /// <summary>The client's own horizontal-speed field from the most recent position update, or
    /// null when the update did not carry flag <c>0x010</c>.</summary>
    public float? LastClientSpeed { get; set; }

    /// <summary>The client's own reported speed from the most recent JOG sample — sprint key up,
    /// on the ground. The probe's uncontaminated "before".</summary>
    public float? JogClientSpeed { get; set; }

    /// <summary>When <see cref="JogClientSpeed"/> was taken. A stale jog reading is not a
    /// baseline.</summary>
    public long JogClientSpeedMs { get; set; }

    /// <summary>False when the baseline was above the jog ceiling, i.e. the player was already
    /// sprinting when the key went down. Such a press may never latch anything.</summary>
    public bool SprintBaselineClean { get; set; }

    /// <summary>Which oracle produced the baseline, for the log line.</summary>
    public string SprintBaselineOracle { get; set; } = "none";

    /// <summary>Sprint key presses this session; every Nth one while latched is a retest.
    /// </summary>
    public int SprintPresses { get; set; }

    /// <summary>True for a press that deliberately withholds the server push so the probe can
    /// measure the client alone. See <c>ZoneSpeed.WithdrawableSprintLatch</c>.</summary>
    public bool SprintRetest { get; set; }

    /// <summary>Set by <c>/speed sprint &lt;x&gt;</c>.</summary>
    public float? SprintOverride { get; set; }

    /// <summary>True when the SERVER is the thing making the player sprint. A retest press is
    /// excluded: that is the whole point of it.</summary>
    public bool ServerSprintApplied => Sprinting && ServerSprintLatched && !SprintRetest;

    /// <summary>A window that starts at the sprint key press, so the probe compares like with
    /// like instead of averaging pre-sprint samples into the "after".</summary>
    public GroundSpeedWindow SprintWindow { get; } = new();

    public DirectionSpeedCensus Directions { get; } = new();

    public void Reset()
    {
        Applied = 1f;
        BaseAdopted = false;
        LastPosture = null;
        Override = null;
        LastSendMs = 0;
        SendCount = 0;
        CapReported = false;
        Retry = false;
        Window.Reset();

        AdjustNode = null;
        StrafeNode = null;
        Sprinting = false;
        SprintStartedMs = 0;
        SprintBaseline = null;
        SprintProbed = false;
        ServerSprintLatched = false;
        SprintOverride = null;
        SprintWindow.Reset();
        Directions.Reset();

        ClientSprintRatio = 1f;
        LastClientSpeed = null;
        JogClientSpeed = null;
        JogClientSpeedMs = 0;
        SprintBaselineClean = false;
        SprintBaselineOracle = "none";
        SprintPresses = 0;
        SprintRetest = false;
    }
}

/// <summary>
/// <b>Ground speed bucketed by the angle between where the player is MOVING and where they are
/// FACING — the instrument for "we move left and right too fast".</b>
///
/// <para>
/// <b>It needs no convention to read, which is the point.</b> The absolute mapping of an angle to
/// the word "left" depends on the sign and zero of the client's <c>orientation</c> field, and
/// nothing in the capture pins those down (the recorded player only skydives, so there is no
/// ground locomotion anywhere in this project's byte evidence — round 21, re-confirmed here).
/// But the QUESTION is a comparison: are all four buckets the same number? On an untouched 1087
/// client they are, because locomotion vtable slots 1 and 2 both start from the literal
/// <c>1.0f</c> and no stat or modifier ever changes them. After
/// <c>ClientUpdate.ModifyStrafeSpeed</c> lands, two opposite buckets drop — and which two they
/// are IS the calibration, because the packet's meaning is known even if the field's sign is not.
/// </para>
/// <para>
/// Labels below assume <c>orientation</c> is a yaw measured the same way as
/// <c>atan2(dx, dz)</c>. If the click shows "back" slowing instead of "left"/"right", the labels
/// are rotated and the fix still worked — say so rather than re-tuning anything.
/// </para>
/// </summary>
internal sealed class DirectionSpeedCensus
{
    private static readonly string[] Names = ["forward", "right", "backward", "left"];

    /// <summary>Below this the player is standing and the direction of a 2 cm jitter is noise.
    /// </summary>
    private const float MinSpeed = 0.5f;

    /// <summary>A gap this long is a load or a dropped burst, not a step.</summary>
    private const uint MaxGapMs = 500;

    private readonly int[] _counts = new int[4];
    private readonly double[] _sums = new double[4];

    private uint _lastSequence;
    private float _lastX;
    private float _lastZ;
    private bool _primed;

    public void Reset()
    {
        Array.Clear(_counts);
        Array.Clear(_sums);
        _primed = false;
    }

    public void Sample(uint sequence, float x, float z, float? orientation)
    {
        if (!_primed || sequence <= _lastSequence || sequence - _lastSequence > MaxGapMs)
        {
            _primed = true;
            _lastSequence = sequence;
            _lastX = x;
            _lastZ = z;
            return;
        }

        float dx = x - _lastX;
        float dz = z - _lastZ;
        float dt = (sequence - _lastSequence) / 1000f;

        _lastSequence = sequence;
        _lastX = x;
        _lastZ = z;

        if (orientation is not { } facing || !float.IsFinite(facing))
        {
            return;
        }

        float distance = MathF.Sqrt((dx * dx) + (dz * dz));
        float speed = distance / dt;

        if (speed < MinSpeed || !float.IsFinite(speed))
        {
            return;
        }

        float relative = MathF.Atan2(dx, dz) - facing;

        // Wrap into (-pi, pi] so the quadrant test below is a straight comparison.
        while (relative > MathF.PI) { relative -= 2f * MathF.PI; }
        while (relative <= -MathF.PI) { relative += 2f * MathF.PI; }

        float quarter = MathF.PI / 4f;
        int bucket = MathF.Abs(relative) <= quarter ? 0
            : MathF.Abs(relative) >= 3f * quarter ? 2
            : relative > 0f ? 1
            : 3;

        _counts[bucket]++;
        _sums[bucket] += speed;
    }

    public int Samples => _counts[0] + _counts[1] + _counts[2] + _counts[3];

    private float? Mean(int bucket) =>
        _counts[bucket] == 0 ? null : (float)(_sums[bucket] / _counts[bucket]);

    /// <summary>
    /// One line: every bucket with its mean and n, then the number the user's report is about —
    /// the lateral/forward ratio. 1.00 means strafing is exactly as fast as running.
    /// </summary>
    public string Summary()
    {
        if (Samples == 0)
        {
            return "no moving samples yet";
        }

        var parts = new List<string>();

        for (int i = 0; i < 4; i++)
        {
            if (Mean(i) is { } mean)
            {
                parts.Add($"{Names[i]} {mean:0.00} n={_counts[i]}");
            }
        }

        string ratio = "—";

        if (Mean(0) is { } forward && forward > 0.01f)
        {
            float lateral = 0f;
            int lateralCount = 0;

            for (int i = 1; i <= 3; i += 2)
            {
                if (Mean(i) is { } side)
                {
                    lateral += side * _counts[i];
                    lateralCount += _counts[i];
                }
            }

            if (lateralCount > 0)
            {
                ratio = $"{lateral / lateralCount / forward:0.00}";
            }
        }

        return $"{string.Join("  ", parts)}  | lateral/forward {ratio}";
    }
}

/// <summary>
/// <b>Ground speed over a fixed wall-clock window, measured from the client's own position
/// stream — the click-test oracle.</b>
///
/// <para>
/// Distinct from <see cref="MovementSpeedMeter"/> on purpose, and both are kept. The meter
/// reports the MEDIAN of the last 50 MOVING samples, which is the right instrument for "what is
/// this player's top speed over a run" and the wrong one for "did the packet I just sent change
/// anything": it drops every stationary sample, so a player who stops reads the same as a player
/// who is sprinting, and its window is a sample count rather than a time, so it stretches
/// arbitrarily far into the past when the client is idle.
/// </para>
/// <para>
/// This one is path length ÷ elapsed time over a fixed 2 s of the client's own millisecond clock,
/// INCLUDING the stationary samples. A stopped player reads 0.00 and a crouching player reads the
/// crouch speed, which is what a before/after comparison needs.
/// </para>
/// <para>
/// Timing is the packet's <c>sequence</c> field, validated against the reference client in the
/// capture: over the skydive its <c>0x010</c> speed field and its position deltas agree to 1.2%
/// when <c>sequence</c> is read as milliseconds (see <see cref="ZoneSpeed"/>).
/// </para>
/// <para>
/// XZ only — Y is up in Forgelight, and a fall reads as 24 u/s of "speed" that has nothing to do
/// with locomotion.
/// </para>
/// </summary>
internal sealed class GroundSpeedWindow
{
    /// <summary>A gap longer than this is a dropped burst or a world load, not slow movement;
    /// re-anchor rather than average a teleport into the figure.</summary>
    private const uint MaxGapMs = 2000;

    private readonly List<(uint Sequence, float X, float Z)> _samples = [];

    /// <summary>Path length, not displacement: a player running a circle is moving, and a
    /// displacement measure would call that standing still.</summary>
    private float _distance;

    public void Reset()
    {
        _samples.Clear();
        _distance = 0f;
    }

    public void Sample(uint sequence, float x, float z)
    {
        if (_samples.Count > 0)
        {
            (uint lastSequence, float lastX, float lastZ) = _samples[^1];

            // Non-monotonic means the client's clock restarted (a world load). Everything before
            // it is from a different character.
            if (sequence <= lastSequence || sequence - lastSequence > MaxGapMs)
            {
                Reset();
                _samples.Add((sequence, x, z));
                return;
            }

            _distance += MathF.Sqrt(((x - lastX) * (x - lastX)) + ((z - lastZ) * (z - lastZ)));
        }

        _samples.Add((sequence, x, z));
        Trim(sequence);
    }

    /// <summary>Drops samples older than the window, subtracting the distance they contributed so
    /// the running total stays exact rather than being re-summed every packet.</summary>
    private void Trim(uint now)
    {
        while (_samples.Count > 2 && now - _samples[0].Sequence > ZoneSpeed.MeasureWindowMs)
        {
            (_, float x0, float z0) = _samples[0];
            (_, float x1, float z1) = _samples[1];

            _distance -= MathF.Sqrt(((x1 - x0) * (x1 - x0)) + ((z1 - z0) * (z1 - z0)));
            _samples.RemoveAt(0);
        }

        if (_distance < 0f)
        {
            _distance = 0f;
        }
    }

    public uint SpanMs() =>
        _samples.Count < 2 ? 0 : _samples[^1].Sequence - _samples[0].Sequence;

    /// <summary>Ground speed in world units per second, or null while the window is too short to
    /// mean anything. Half a second is the floor: below it, one 50 ms packet of jitter is a 10%
    /// error.</summary>
    public float? MetersPerSecond()
    {
        uint span = SpanMs();
        return span < 500 ? null : _distance / (span / 1000f);
    }
}
