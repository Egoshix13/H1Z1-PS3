using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Character.DoorState (<c>0x0f 0x51</c>) — the whole of door interaction on the 2017 client.
///
/// <para>
/// <b>The client swings the door itself.</b> One DoorState and it animates the mesh over the
/// TRANSITION_TIME_MS from its own Doors.txt row and plays that row's open/close effect. No
/// PlayerUpdatePosition faking an orientation, no PlayDialogEffect — both of which the reference
/// still needs on the 2016 client and neither of which belongs here
/// (<c>doorentity.ts:275-306</c>).
/// </para>
///
/// <para>
/// <b>Three preconditions, all silent when they are not met:</b>
/// </para>
/// <list type="number">
/// <item>
/// The door's AddLightweightNpc must have carried <c>useCollision</c> &gt; 0 — that value is the
/// Doors.txt door-DEFINITION id, and the client only builds the door component (entity+0xf70)
/// when it is non-zero. With no component <c>FUN_140514f70</c> returns immediately and DoorState
/// is a SILENT NO-OP. <see cref="ZoneWorldObjects"/> sets it per door model. <b>MET since
/// <c>9df97aa</c></b> — every placed door carries 2 or 12, which is why round 22's leading
/// hypothesis was wrong.
/// </item>
/// <item>
/// <b>ROUND 23, and this is the one that was missing.</b> The door's AddLightweightNpc must have
/// carried <c>flags2</c> bit 4. That bit is not "projectile collision" on this client, it is the
/// entity's COLLIDABLE switch — the spawn consumer feeds it to the very function
/// <c>Character.SetCollidable</c> calls (<see cref="ZoneNpcs.Collidable"/> carries the three-step
/// proof). With the bit clear the door is a hologram: you walk through it, and because the
/// client's interact probe is a physics ray it never registers the door as a target, so no
/// <c>[F] Use Door</c> prompt is ever drawn and no <c>Command.InteractionString</c> is ever sent
/// — which is exactly what the 21:16-21:21 session shows (0 of them in 5 minutes).
/// <see cref="SendSetCollidableWithDoors"/> states it a second time on the wire.
/// </item>
/// <item>
/// The door has to have been streamed to that client at all. The release gate in
/// <see cref="ZoneWorldStream"/> is what makes that true rather than hoped for.
/// </item>
/// </list>
/// </summary>
internal static class ZoneDoors
{
    /// <summary>
    /// StringIds.USE_DOOR (enums.ts:304) — the prompt the client shows when it asks what
    /// interacting with a door says. As with every string id this is an index into the client's
    /// own localised table: a wrong one shows the wrong words but still produces a working
    /// prompt, so a nonsensical caption is cosmetic and not a broken interaction.
    /// </summary>
    public const uint UseDoorStringId = 78;

    /// <summary>
    /// <c>TRANSITION_TIME_MS</c> from the client's own <c>Doors.txt</c> — <b>1000 for every one of
    /// its rows</b>, so it is a constant rather than a per-door lookup. This is how long the 2017
    /// client takes to swing a door after one <see cref="DoorState"/>; a second press inside it
    /// reverses a swing that is still moving.
    /// </summary>
    private const long TransitionMs = 1000;

    /// <summary>
    /// When each door last changed state. Read by <see cref="Toggle"/>'s swing guard
    /// (<see cref="ReferenceDoorToggle"/>) and by its diagnostic line. It lives here rather than
    /// on <c>WorldEntity</c> so that door timing cannot leak into world state that other agents
    /// own.
    /// </summary>
    private static readonly Dictionary<ulong, long> LastToggle = [];

    /// <summary>
    /// <b>ROUND 34 — THE "DOORS DON'T OPEN CORRECTLY AND SMOOTH" FIX. Default ON.</b>
    ///
    /// <para>
    /// <b>What the player sees with this OFF.</b> He taps F, the leaf starts to swing, and 190 ms
    /// later it slams back shut. From the reference's chair that is a door that "doesn't open" and a swing
    /// that "isn't smooth" — one symptom, one cause.
    /// </para>
    /// <para>
    /// <b>The cause is the CLIENT, and it is measurable.</b> One key press is not one interaction
    /// on this client: while F is held it re-fires the whole
    /// <c>PlayerSelect → InteractRequest → InteractCancel</c> sequence about every 165 ms. Every
    /// re-fire is a fresh, valid toggle request naming the same door, and a server with no guard
    /// answers each one — so a press held for a third of a second opens the door and then closes
    /// it again inside its own 1,000 ms swing.
    /// </para>
    /// <para>
    /// <b>The evidence (two independent sessions, 26 toggles).</b> Grouping every
    /// <c>Character.DoorState</c> by door and measuring the gap to the previous one gives a
    /// cleanly BIMODAL distribution with nothing at all in between:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Spurious re-fires — 152, 168, 180, 183, 188, 311, 320, 328, 479 ms</b> (9 of the
    /// 21 gaps in <c>out/refsessions/20260821-193623/packets.log</c>) plus <b>188 and 313 ms</b>
    /// (2 of the 5 in the r33 click-test, <c>out/wave20260822-r34/click-1855/server.log</c>
    /// L5646, L6513). Every single one of them REVERSED the toggle before it: eight doors the
    /// player opened shut themselves in under half a second. The values cluster on multiples of
    /// ~165 ms, which is the client's own re-fire period.</item>
    /// <item><b>Deliberate second presses — 1010, 1031, 1049, 1053, 1061, 1062, 1082, 1094, 1122,
    /// 1171, 1173, 1217, 1338, 1534, 3661 ms.</b> The floor of this cluster is 1,010 ms — the
    /// player waits for the swing to finish, which is Doors.txt's own
    /// <c>TRANSITION_TIME_MS = 1000</c>.</item>
    /// </list>
    /// <para>
    /// <b>The fix.</b> A toggle that arrives while the leaf is still moving is IGNORED — the same
    /// rule the upstream h1emu <c>DoorEntity.OnPlayerSelect</c> has always had
    /// (<c>if (this.moving) return;</c> with a 1,000 ms timer,
    /// <c>plugins/TestPlugin/node_modules/h1z1-server/.../doorentity.ts:281-289</c>). Ignored, not
    /// queued: queuing a re-fire would just close the door a second later, which is the same
    /// defect with a delay.
    /// </para>
    /// <para>
    /// <b>Why round 6 removed it, and why that was wrong.</b> On 2026-08-14 the guard was deleted
    /// from the 1087 path with the note "the 1000 ms swallow ATE presses (6 presses → 4 sends) and
    /// was itself the doors-feel-broken symptom". The two "eaten" presses were re-fires of the
    /// held key — the guard was doing its job and was blamed for it. That deletion was then
    /// mirrored into our local TS reference server
    /// (<c>the upstream h1z1-server checkout</c> is MODIFIED — <c>git diff</c> shows the whole
    /// 1087 branch is ours), which is why the 19:36 "reference" session shows the same slamming
    /// doors: it is our own design played back, not an independent oracle. the reference implementation's admin
    /// capture contains no door interaction at all (0 <c>0f51</c>, 0 <c>0915</c>, 0 <c>0907</c> in
    /// <c>out/ingest-admin-20260822-part1</c>), so upstream h1emu + the client's own Doors.txt are
    /// the highest authority that exists for this behaviour.
    /// </para>
    /// <para>
    /// OFF restores the r33 wire exactly: every request answered, no guard.
    /// </para>
    /// </summary>
    internal static readonly bool ReferenceDoorToggle = true;

    /// <summary>
    /// <b>ROUND 35 — THE "DOORS STILL AREN'T SMOOTHLY OPENING" FIX. Default ON.</b>
    ///
    /// <para>
    /// <b>What the player saw with this OFF.</b> Round 34 stopped the door slamming shut, and the
    /// user's verdict on the r34 build was still "doors still aren't smoothly opening". The
    /// recording says why, and it is not a timing problem at all: <b>the leaf teleports</b>. In
    /// <c>out\recordings\session_20260822-195354.mkv</c> (10 fps) door
    /// <c>0xb000000000001085</c> is flat shut at t=367.3 s and standing at a full 90° at
    /// t=367.4 s — <b>one frame, no intermediate angle</b> — and door
    /// <c>0xb000000000001084</c> does the same between 371.9 s and 372.0 s. A 1,000 ms swing at
    /// 10 fps would occupy ten frames; ours occupies none. Every door in the session behaves this
    /// way. (Frames: <c>out\wave20260822-r35\doors-evidence\door2_zoom.png</c>,
    /// <c>door2_close.png</c>, <c>door3_zoom.png</c>.)
    /// </para>
    /// <para>
    /// <b>What a smooth door looks like</b> — the reference footage <c>Downloads\Slowdoors.mp4</c>
    /// (emulator session, 30 fps; memory <c>h1z1-reference-footage</c>: client-side animation in
    /// these clips is valid): the same shot swings progressively from t=1.433 s to past 1.833 s,
    /// thirteen distinct intermediate angles. (<c>doors-evidence\slowdoors_zoom_s.png</c>.)
    /// </para>
    /// <para>
    /// <b>THE PROVEN CAUSE — <c>Character.DoorState</c> is the client's TELEPORT, not its swing.
    /// </b> Decompiled this round (<c>doors-evidence\ghidra_swing.txt</c>,
    /// <c>ghidra_tick.txt</c>, <c>ghidra_lerp.txt</c>):
    /// </para>
    /// <list type="number">
    /// <item><c>0f 51</c> DoorState → <c>FUN_140514f70</c> → <c>FUN_140b705c0</c>. That function
    /// stores the closed yaw at <c>comp+0x78</c> and the open yaw at <c>comp+0x74</c>, arms
    /// <c>comp+0x70 = 1</c> and <c>comp+0xd0 = 1</c>, flips entity state bit 48
    /// (<c>FUN_140533290(entity, 0x30)</c>) — <b>and then writes the CURRENT angle
    /// <c>comp+0x7c</c> straight to the target</b> (<c>+0x7c = open ? +0x74 : +0x78</c>).</item>
    /// <item>The component's per-frame tick <c>FUN_140b70320</c> only runs the animation while
    /// <c>+0x70</c> and <c>+0xd0</c> are both set, and it animates by calling
    /// <c>FUN_140b709f0(comp, dt, target)</c>, which steps <c>+0x7c</c> toward the target at
    /// <b>2 rad/s</b> and reports "arrived" the moment the remaining distance is under one step.
    /// After a DoorState, <c>+0x7c</c> ALREADY EQUALS the target, so the very first tick reports
    /// arrived, clears <c>+0xd0</c> and stops. <b>There is no swing to see: the angle was
    /// assigned, not interpolated.</b></item>
    /// <item>The same tick is the ONLY thing that pushes a transform to the door actor
    /// (<c>entity->vtable[+0x198](entity, matrix)</c>), so what the player gets is one frame at
    /// the final angle.</item>
    /// </list>
    /// <para>
    /// <b>THE SMOOTH PATH THE CLIENT ALREADY HAS.</b> The other way into the same component is
    /// <c>FUN_140b70800</c>, which sets <c>+0xd0 = 1</c> and plays the <c>Doors.txt</c>
    /// <c>EFFECT_ON_OPEN</c>/<c>EFFECT_ON_CLOSE</c> row — and <b>does not touch
    /// <c>+0x7c</c></b>, so the tick interpolates from wherever the leaf is to wherever the state
    /// bit says it should be. Its callers are <c>FUN_140520150</c> and <c>FUN_14053d8c0</c>, and
    /// <c>FUN_14053d8c0</c> is the character-state bit applier: it ORs/ANDs the caller's masks
    /// into <c>entity+0x1ad8</c> under the mask <c>0x0201010000000000</c> and, <b>if bit 48
    /// changed</b>, calls <c>FUN_140b70800</c> on the door component. Its only caller is the
    /// per-entity <c>0x0f</c> dispatcher <c>FUN_140511f60</c>, at <b>case 9 =
    /// <c>Character.UpdateCharacterState</c> (sub <c>0x0a</c>)</b> and case <c>0x3e</c> =
    /// <c>Character.UpdateCharacterStateDelta</c> (sub <c>0x3f</c>). Bit 48 is byte 6 bit 0 of the
    /// state qword, and the reference schema's name for byte 6 bit 0 is literally
    /// <c>states7.doorState</c> (<c>ClientProtocol_1087/character.ts:274</c>).
    /// </para>
    /// <para>
    /// <b>So the fix is one packet swap.</b> A press now answers with
    /// <see cref="CharacterState"/> (<c>0f 0a</c>, 22 bytes, <c>states = doorState ? 1&lt;&lt;48 :
    /// 0</c>) instead of <c>0f 51</c>. The client flips the bit, plays the door's own open/close
    /// sound — <b>which our doors have never played, because <c>FUN_140b705c0</c> never calls
    /// <c>FUN_140b70800</c></b>, answering round 34's open question #3 — and swings the leaf over
    /// 785 ms.
    /// </para>
    /// <para>
    /// <b>The one thing DoorState is still needed for</b> is arming: <c>comp+0x70</c> starts at 0
    /// (component ctor <c>FUN_140b6fe30</c> zeroes it) and <c>FUN_140b705c0</c> is the only
    /// function that sets it, and it is also what computes <c>+0x74</c>/<c>+0x78</c> from the
    /// door's base yaw. So every door's spawn burst now ends with ONE
    /// <see cref="DoorState"/> carrying its CURRENT state (<see cref="SpawnArm"/>). For a shut
    /// door — which is almost every door in Z2 — that call takes the <c>param_3 == 0</c> branch,
    /// which does not touch the component's stored matrix at all: it only fills in the two yaws,
    /// arms the tick and parks the leaf where it already is. It is inert on screen and it is what
    /// makes the FIRST press smooth rather than only the second.
    /// </para>
    /// <para>
    /// OFF restores the round-34 wire exactly: <c>0f 51</c> on every toggle, a spawn-time
    /// <c>0f 51</c> only for a door that is already open, and <see cref="SwingGuardMs"/> back at
    /// 1,000.
    /// </para>
    /// </summary>
    internal static readonly bool SmoothDoorReply = true;

    /// <summary>
    /// <b>ROUND 36 — "doors need to open 90° one way and 90° the other way to close — currently
    /// doing a 360° turn". Default ON.</b>
    ///
    /// <para>
    /// <b>What the player saw (click-3, 21:01 session, the build WITHOUT round 35's door change —
    /// the old per-press <c>0f 51</c> wire).</b> He presses F: nothing happens, so he presses
    /// again (the guard logs the 157 / 454 ms re-fires). A second later he presses once more —
    /// the server's "close" — and the leaf jumps a quarter turn. From then on every press pair
    /// turns it another quarter the SAME way; after four pairs it has been round the clock. Three
    /// doors filmed (<c>0x…10c7</c>, <c>0x…10ca</c>, <c>0x…16b0</c>;
    /// <c>out\wave20260822-r36\doors-evidence\click3_door*_zoom*.png</c>) show the identical
    /// pattern on one clock: press 1 moves nothing, press 2 swings.
    /// </para>
    /// <para>
    /// <b>Why — the client's <c>0f 51</c> handler folds −π/2 into the door's base transform on
    /// every OPEN.</b> <c>FUN_140b705c0</c> at <c>0x140b705fd</c> loads
    /// <c>XMM1 = [0x1420d801c]</c> = <c>0xbfc90fdb</c> = <b>−1.5707964</b>, builds the axis-angle
    /// matrix for it (<c>FUN_1403deca0</c>) and multiplies it INTO <c>comp+0x90..0xcc</c>; the
    /// tick then draws <c>R(cur − closed) · Base</c>. So open#1 draws <c>R(+π/2)·R(−π/2)·Base</c>
    /// = no change, close#1 draws <c>R(−π/2)·Base</c>, open#2 folds again and draws −90° again,
    /// close#2 draws −180°, and so on. (<see cref="ZoneDoorClientModel"/> carries the four
    /// functions with addresses; <c>doors-evidence\ghidra_r36_disasm.utf8.txt</c> the bytes.)
    /// </para>
    /// <para>
    /// <b>Round 35's wire already avoids that for a door spawned shut</b> — its arming
    /// <c>0f 51</c> takes the <c>open == 0</c> branch, which never folds, and presses go through
    /// <c>0f 0a</c>, which only flips the state bit. <b>It did not for a door streamed in while
    /// OPEN:</b> <c>SpawnArm</c> sent <c>0f 51 open=1</c>, which folds −π/2 once — the leaf is
    /// drawn SHUT while the state says open, the next press swings it the wrong way to −90° and
    /// the door is inverted for the rest of the component's life. This switch makes the arming
    /// packet ALWAYS the closed form and restates an open door with the <c>0f 0a</c> bit instead,
    /// so the only <c>0f 51</c> a component ever sees is the one that cannot fold. The client then
    /// swings such a door open over 785 ms as it streams in, which is the one visible cost.
    /// </para>
    /// <para>
    /// <b>The yaw pair, corrected.</b> The DoorState u32 at offset 10 is NOT "parsed and never
    /// consumed": the dispatcher's case 0x50 loads it into XMM1 (<c>0x140513b19</c>,
    /// <c>MOVSS XMM1,[RBP+0x978]</c>) and it becomes <c>comp+0x78</c>, the CLOSED yaw, with
    /// <c>comp+0x74 = closed + 1.5707964</c> the OPEN yaw — radians, a relative offset that
    /// cancels out of the tick's <c>cur − closed</c>. We send <c>0f</c> (0.0): closed = 0,
    /// open = +π/2, which <c>--selftest-world</c> now asserts from the bytes through the model.
    /// </para>
    /// <para>
    /// OFF restores round 35's <c>SpawnArm</c> exactly (<c>0f 51</c> carrying the door's current
    /// state). Presses are unaffected by this switch.
    /// </para>
    /// </summary>
    internal static readonly bool DoorSwingNinety = true;

    /// <summary>
    /// How long after a toggle further toggles of the SAME door are ignored, when
    /// <see cref="ReferenceDoorToggle"/> is on. <b>ROUND 35: 800 ms
    /// (<see cref="ClientSwingMs"/>), down from round 34's 1,000.</b>
    ///
    /// <para>
    /// Round 34 set it to <see cref="TransitionMs"/> on the belief that <c>Doors.txt</c>'s
    /// <c>TRANSITION_TIME_MS</c> is how long the leaf moves for. It is not: the client's animator
    /// never reads that column (<see cref="ClientSwingMs"/> has the decompile), it steps at a
    /// fixed 2 rad/s and finishes 90° in 785 ms. 800 is that number rounded up.
    /// </para>
    /// <para>
    /// It is still inside the empty band between the two measured press clusters — the largest
    /// spurious re-fire of a held F key is 640 ms (r35 click-2 door <c>0x…16a1</c>; 479 ms was the
    /// largest in round 34's two-session histogram) and the smallest deliberate second press
    /// anywhere is 1,010 ms — and it retires round 34's open question #1, whose complaint was that
    /// 1,000 left only a 10 ms margin over the deliberate cluster. Lower it further only on
    /// evidence of a lost press; do not raise it past 1,000, where it would start eating real ones.
    /// </para>
    /// </summary>
    internal static readonly long SwingGuardMs = SmoothDoorReply ? ClientSwingMs : TransitionMs;

    /// <summary>
    /// <b>How long the 2017 client's own door component actually takes to swing 90°, MEASURED
    /// FROM ITS CODE — 785 ms, not the 1,000 ms of <c>Doors.txt</c>.</b>
    ///
    /// <para>
    /// The stepper is <c>FUN_140b709f0(component, deltaSeconds, targetAngle)</c>
    /// (<c>out\wave20260822-r35\doors-evidence\ghidra_lerp.txt</c>):
    /// <code>
    /// step = (dt + dt) * (target &lt; current ? -1 : +1)   // ± 2 rad per second
    /// current += step;  if (|current-target| &lt;= |step|) current = target
    /// </code>
    /// A fixed <b>2 rad/s</b>, and <c>TRANSITION_TIME_MS</c> is <b>never read on this path</b> —
    /// the Doors.txt row is consulted only for <c>EFFECT_ON_OPEN</c>/<c>EFFECT_ON_CLOSE</c>
    /// (<c>FUN_140b702f0</c> returns row+4, <c>FUN_140b702c0</c> returns row+8, both called from
    /// <c>FUN_140b70800</c>). 90° = 1.5707964 rad ÷ 2 rad/s = <b>0.785 s</b>, which is also what
    /// the reference footage measures: <c>Downloads\Slowdoors.mp4</c> at 30 fps swings a door
    /// progressively from t=1.433 s to past t=1.833 s — 13+ distinct intermediate angles, no jump.
    /// </para>
    /// <para>
    /// Rounded UP to 800 ms so the guard can never expire while the leaf is still moving, and it
    /// still sits inside the empty band between the two measured press clusters (largest spurious
    /// re-fire 640 ms in the r35 click-test / 479 ms in the r34 histogram; smallest deliberate
    /// second press 1,010 ms). It replaces round 34's 1,000 ms, whose 10 ms margin over that
    /// cluster was the report's own open question #1.
    /// </para>
    /// </summary>
    private const long ClientSwingMs = 800;

    /// <summary>
    /// Forgets every door's swing deadline. For the self-tests, which drive several presses in a
    /// few microseconds of wall clock and must be able to ask for the guarded and the unguarded
    /// behaviour in turn, and for <see cref="ResetAll"/>, after which no door is mid-swing.
    /// </summary>
    internal static void ClearSwingGuard() => LastToggle.Clear();

    /// <summary>
    /// True when this door's leaf is still swinging, i.e. a toggle now would reverse an animation
    /// in progress. Always false when <see cref="ReferenceDoorToggle"/> is off.
    /// </summary>
    public static bool IsMidSwing(WorldEntity door) =>
        ReferenceDoorToggle
            && LastToggle.TryGetValue(door.CharacterId, out long previous)
            && Environment.TickCount64 - previous < SwingGuardMs;

    /// <summary>
    /// <b>⚠️ ROUND 27 — DEFAULT FLIPPED TO <c>false</c>. <c>Character.SetCollidable</c>
    /// (<c>0x0f 0x1e</c>) is the ONLY packet in our door stream that the click-proven reference
    /// server does not send, and it is now the prime suspect for three door RENDERING faults.</b>
    ///
    /// <para>
    /// <b>What round 23 argued.</b> That the spawn packet's <c>flags2</c> bit 4 might not take
    /// effect, because in the spawn consumer <c>FUN_140515c80</c> the flags block runs
    /// <i>before</i> <c>FUN_140516290</c> finishes building the entity, and the collision setter
    /// it calls fetches the entity's actor through vtable <c>+0x60</c> and no-ops if that is still
    /// null. So: state it a second time on a separate packet, where the entity is complete. It was
    /// belt and braces, and it was never checked against a server that works.
    /// </para>
    /// <para>
    /// <b>What the oracle says.</b> The 2026-08-21 19:36 reference session — the TS-1087 server
    /// this client demonstrably renders doors on — spawns 1,350 entities and sends
    /// <b>ZERO</b> <c>Character.SetCollidable</c>. Not one, in 527 seconds
    /// (<c>refdecode/opcode_census.txt</c>: the whole Character family is RemovePlayer 570,
    /// DoorState 40, PlayWorldCompositeEffect 31, WeaponStance 27, UpdateCharacterState 11,
    /// NoSpaceNotification 8, ManagedObject 3, FullCharacterDataRequest 3, DroppedItemNotification
    /// 2, UpdateCharacterStateDelta 2, Destroyed 1). Its doors carry the same
    /// <c>flags2 = 16</c> we send, and they are solid and openable on that flag alone. Our 21:21
    /// session sent <b>142</b> of these — one per streamed door, on the very next line after each
    /// door's <c>AddLightweightNpc</c> (e.g. door 0x…1765: <c>d7</c> at L6310,
    /// <c>0f1e</c> at L6311).
    /// </para>
    /// <para>
    /// <b>Why it is the suspect.</b> Round 23's own argument is the reason: it fires while the
    /// entity is still being built. It arrives in the SAME datagram train as the spawn, so the
    /// actor it reaches for through vtable <c>+0x60</c> is at best half-constructed and, for a
    /// DPO-substituted door whose model is still loading, not there at all. Poking an actor setter
    /// at that moment is exactly the shape of the three faults the round-26 visual analyst filmed
    /// (<c>click-visual-report.md §8</c>): the leaf is <b>not drawn</b> until the player is on top
    /// of it, then <b>pops in through the camera</b>, then <b>teleports between angles</b> and ends
    /// up detached from its frame — with a cyan emissive halo on it. And the server timing is
    /// exonerated: that same door was streamed at L6310, while the player was still under the
    /// parachute ~145 m away and ~144 m up, and was not drawn until L8505 when he stood in the
    /// doorway. We sent it in good time; the client did not render what it had.
    /// </para>
    /// <para>
    /// <b>OFF is now exact reference parity</b> — a door's spawn burst is
    /// <c>AddLightweightNpc</c> + its two <c>Replication.CreateComponent</c> packets and nothing
    /// else, which is byte-for-byte the set the reference sends. Flip it back to <c>true</c> if a
    /// click test shows doors are walk-through again; that would acquit this packet and put the
    /// collidable bit itself back under suspicion.
    /// </para>
    /// </summary>
    internal static readonly bool SendSetCollidableWithDoors = false;

    /// <summary>
    /// <b>EXPERIMENT SWITCH — ROUND 27, default <c>false</c> (= reference parity), for the
    /// "the swing TELEPORTS between angles" fault.</b>
    ///
    /// <para>
    /// A door is spawned with <c>positionUpdateType = 1</c> (MOVABLE) by both this server and the
    /// reference, which tells the client the SERVER drives that entity's transform. Neither server
    /// then sends a single position update for a door — the 2017 client is supposed to animate the
    /// swing itself from the Doors.txt row that <c>useCollision</c> selects. If the client is
    /// instead snapping a "server-driven" entity's transform to its last known value each tick,
    /// that fight is what a swing collapsing from 3-6 frames into 1 looks like.
    /// </para>
    /// <para>
    /// <c>true</c> sends <c>positionUpdateType = 0</c> (static) for doors — one field, one
    /// experiment. It is DEFAULT OFF because 1 is what the reference sends and nobody has yet
    /// filmed the reference's doors: the snap may be a client behaviour both servers share rather
    /// than a divergence. Turn it on for one click test if removing
    /// <see cref="SendSetCollidableWithDoors"/> leaves the angle snap behind.
    /// </para>
    /// </summary>
    internal static readonly bool StaticDoorPositionUpdateType = false;

    /// <summary>
    /// <b>ROUND 37 (r37-doors), default ON — "doors work but it's not smooth like retail, it opens
    /// kinda choppy" (21:39 click-test on c94c346).</b> Every door's spawn burst now ends with one
    /// <c>0xdb LightweightToFullNpc</c> (<see cref="ZoneFullEntity.FullNpc"/>), the client's own
    /// "this entity now has its full data" packet, so the client takes the door OFF its
    /// low-rate entity update throttle and ticks the swing every rendered frame.
    ///
    /// <para>
    /// <b>The mechanism, from the client (read-only Ghidra, <c>out\wave20260822-r37\doors-evidence\</c>).</b>
    /// The door leaf is moved by the door component's tick <c>FUN_140b70320(comp, dt)</c> — the
    /// 2 rad/s stepper round 35 decompiled — and that tick is the LAST thing the NPC entity's
    /// per-frame update <c>FUN_140525cd0</c> does, with <c>dt = entity+0x6e0 × 0.001</c>, where
    /// <c>+0x6e0</c> is a millisecond BANK the update adds every frame's delta to and zeroes only
    /// when it actually reaches the tick. Before the tick the update asks the entity's
    /// vtable <c>+0x6d0</c> = <c>FUN_140502d20(entity, dtMs, maxIntervalMs, ctx)</c> whether to
    /// SKIP this frame, and that function is an update-rate throttle:
    /// </para>
    /// <code>
    ///   if (entity+0x8d4 &amp; 0x60) {                       // "no full data yet" (0x40) or 0x20
    ///       if (bank + dt &lt; maxIntervalMs) { bank += dt; return SKIP; }
    ///   }
    ///   … then a distance / screen-size LOD interval for everything else …
    /// </code>
    /// <para>
    /// Bit <c>0x40</c> of <c>entity+0x8d4</c> is set by the entity CONSTRUCTOR
    /// (<c>FUN_1404f4510 @ 0x1404f53d0: OR byte [rdi+0x8d4], 0x42</c>) and cleared in exactly four
    /// places, all of them the handlers that deliver an entity's FULL data (<c>0xda</c>
    /// LightweightToFullPc is <c>FUN_140409750</c>, which clears it at <c>0x14040a030</c>; the
    /// others are <c>FUN_1403de050</c>, <c>FUN_140409670</c>, <c>FUN_14040a110</c>). Nothing in
    /// a door's burst clears it: <c>AddLightweightNpc</c>'s applier <c>FUN_140515c80</c> copies
    /// <c>isLightweight</c> (packet +0x124, we send 1 like the reference) into bit <c>0x10</c>,
    /// and <c>FUN_140530890</c> sends the client's own <c>0f 45 FullCharacterDataRequest</c>
    /// only when <c>0x10</c> is CLEAR and <c>0x40</c> set — so a lightweight door never asks and
    /// is never promoted. It lives its whole life with <c>0x40</c> set, on the hard throttle:
    /// the swing is advanced only every <c>maxIntervalMs</c>, by the banked delta, which is a
    /// staircase of a few big steps instead of one step per rendered frame. At 10 fps the
    /// recording cannot see that staircase (both filmed swings, t=207.3-207.8 s and 212.4-213.0 s
    /// of session_20260822-213925.mkv, are monotonic with 5-7 intermediate angles); at the
    /// user's refresh rate it is the choppiness he reported.
    /// </para>
    /// <para>
    /// <b>Why 0xdb and not a flag in the d7.</b> The reference's door set (d7 + 2 × eb 04) is
    /// byte-frozen capture parity (<see cref="ZoneNpcs.CaptureNpcBodyBytes"/>); sending
    /// <c>isLightweight = 0</c> would make the client request full data for every one of the
    /// 6,572 doors instead, one <c>0f 45</c> round trip each. The promotion packet is what the
    /// reference itself answers those requests with (the reference capture: <c>0f 45</c> → <c>db</c> in
    /// 30 ms, <c>ops\cPacketIdLightweightToFullNpc.txt</c>), and this server already sends the
    /// same body for loot (<see cref="ZoneRequestObject"/>). It rides LAST, after the
    /// <c>0f 51</c> arm, so the dump's existing door file indices do not move.
    /// </para>
    /// <para>
    /// OFF restores the round-36 burst byte for byte (d7 + eb + eb + 0f 51).
    /// </para>
    /// </summary>
    internal static readonly bool SmoothDoorTick = true;

    /// <summary>
    /// The door's promotion to a full NPC — see <see cref="SmoothDoorTick"/>. One
    /// <c>0xdb LightweightToFullNpc</c> with the door's transientId and characterId and every
    /// optional block empty, the same body <see cref="ZoneRequestObject"/> sends for loot.
    /// Empty when the switch is off.
    /// </summary>
    public static IEnumerable<byte[]> SpawnPromote(WorldEntity door)
    {
        if (SmoothDoorTick)
        {
            // Models.txt assigns the shipped door actors material 0. Sending the generic full-NPC
            // default (58) makes the client select a flesh impact and draw blood when the mesh is
            // shot, even though the server correctly identifies it as a non-player world object.
            yield return ZoneFullEntity.FullNpc(
                door.TransientId, door.CharacterId, materialType: 0);
        }
    }

    /// <summary>
    /// <c>Character.SetCollidable</c> — <b>exactly 11 bytes</b>, two header bytes like
    /// <see cref="DoorState"/>.
    ///
    /// <para>
    /// Proven from the reader, not guessed. <c>FUN_1404f0510</c> (decompile in
    /// <c>out/wave20260820-r23/world-fidelity/analysis/FUN_1404f0510_setcollidable_reader.txt</c>)
    /// starts its cursor at buf+0 and reads <c>buf[0]</c> u8 → struct+0x08 (the base opcode
    /// <c>0x0f</c>, re-read), <c>buf[1]</c> s8 → struct+0x10 (the sub <c>0x1e</c>, re-read),
    /// <c>buf[2]</c> u64 → struct+0x18 characterId, <c>buf[10]</c> u8 bool → struct+0x20 — and it
    /// is called with <c>allowTrailing = 0</c>, so the length is EXACT.
    /// </para>
    /// <para>
    /// The call site corroborates the layout independently: <c>FUN_140511f60 case 0x1d</c> seeds
    /// the same struct with <c>+0x08 = 0x0f</c>, <c>+0x10 = 0x1e</c>, <c>+0x18 =</c> the invalid-guid
    /// sentinel, and then passes <c>+0x20</c> — and nothing else — to
    /// <c>FUN_140534520</c>, the collision setter. Two readings of the same four fields.
    /// </para>
    /// </summary>
    public static byte[] SetCollidable(ulong characterId, bool collidable)
    {
        var w = new PacketWriter(12);

        w.WriteUInt8(0x0f);                 // base — re-read by the packet's own reader at buf[0]
        w.WriteUInt8(0x1e);                 // sub  — cCharacterPacketIdSetCollidable

        w.WriteUInt64(characterId);         // characterId — the entity to make solid
        w.WriteBool(collidable);            // the bool handed straight to FUN_140534520

        byte[] packet = w.ToArray();

        if (packet.Length != SetCollidableBytes)
        {
            Console.WriteLine(
                $"[DOOR] ⚠️ SetCollidable is {packet.Length} bytes, not {SetCollidableBytes} — the "
                    + "client requires an EXACT length and will reject this packet without a word");
        }

        return packet;
    }

    /// <summary>2 header + 8 characterId + 1 bool. See <see cref="SetCollidable"/>.</summary>
    private const int SetCollidableBytes = 11;

    /// <summary>
    /// The packets a door's spawn needs beyond its <c>AddLightweightNpc</c>. Called by
    /// <see cref="ZoneWorldStream"/> so the rule lives with the door code rather than in the
    /// streamer's switch statement.
    /// </summary>
    public static IEnumerable<byte[]> SpawnExtras(WorldEntity door)
    {
        // ROUND 27 — say the door's ENTIRE spawn burst out loud, once. The round-26 visual report
        // described a door that renders wrong and the log could not be matched to the wire,
        // because the per-door packet SET was never stated anywhere. It is now, with the
        // reference's set beside it, so the next visual report can be answered in one grep.
        if (!SpawnBurstNoticed)
        {
            SpawnBurstNoticed = true;

            Console.WriteLine(
                "[DOOR] per-door spawn burst: AddLightweightNpc (0xd7, flags2 bit 4 = collidable, "
                    + $"positionUpdateType {(StaticDoorPositionUpdateType ? 0 : 1)}, useCollision = "
                    + "the Doors.txt definition id) + 2 x Replication.CreateComponent (0xeb 0x04: "
                    + "ClientNpcComponent then ClientInteractComponent)"
                    + (SendSetCollidableWithDoors
                        ? " + Character.SetCollidable (0x0f 0x1e) ⚠️ THE REFERENCE SENDS ZERO OF "
                            + "THESE — SendSetCollidableWithDoors=true is a round-23 addition that "
                            + "arrives in the spawn train, while the entity's actor is still being "
                            + "built; it is the round-27 suspect for the door RENDER faults"
                        : ". Byte-for-byte the reference's own door set — no Character.SetCollidable "
                            + "(it sends 0 in 527 s), nothing else")
                    + $" [SendSetCollidableWithDoors={SendSetCollidableWithDoors}, "
                    + $"StaticDoorPositionUpdateType={StaticDoorPositionUpdateType}]");
        }

        if (SendSetCollidableWithDoors)
        {
            yield return SetCollidable(door.CharacterId, collidable: true);
        }
    }

    /// <summary>One-shot guard for the spawn-burst census line in <see cref="SpawnExtras"/>.
    /// A line per door would be 142 of them in a session.</summary>
    private static bool SpawnBurstNoticed;

    /// <summary>
    /// ⚠️ <b>TWO header bytes, not three</b> — <c>0f 51</c>, and the packet is EXACTLY 15 bytes.
    ///
    /// <para>
    /// This is the one place in this server where the standing family rule is wrong, so it is
    /// worth the paragraph. Law 9 says sub-opcode width is per FAMILY and
    /// <c>docs/ghidra-knowledge/01-protocol-opcode-authority.md §2.3</c> lists Character
    /// <c>0x0f</c> as u16 LE (3-byte wire). That entry rests on a single 2026-08-13 change to
    /// <c>Character.UpdateCharacterState</c> which was reasoned, never measured — and that packet
    /// is separately documented as INERT, so it could never have contradicted itself.
    /// </para>
    /// <para>
    /// The decompile settles it. <c>out/doorstate_native_swing_20260814.c §1</c>: the reader
    /// <c>FUN_1404efb70</c> starts at buf+0 and reads <c>buf[0]</c> u8 = the base opcode
    /// <c>0x0f</c> re-read, <c>buf[1]</c> s8 = the sub <c>0x51</c> re-read, <c>buf[2]</c> u64 =
    /// characterId — and it is called with <c>allowTrailing = 0</c>, so it REQUIRES exactly 15
    /// bytes. A third header byte makes the packet 16 and it is rejected outright. The same
    /// artifact notes the Character master dispatcher <c>FUN_140402e70</c> reads the entity guid
    /// at <c>buf+2</c> for its lookup, which is the same statement made family-wide.
    /// </para>
    /// <para>
    /// It is also click-proven: the reference sends this exact 2-byte form and a 2026-08-15
    /// session logged 8 presses answered by 8 DoorStates with the doors visibly swinging.
    /// </para>
    /// <para>
    /// Its own byte count: 2 header + 8 characterId + 4 unknownDword1 + 1 state = <b>15</b>. The
    /// builder asserts it, because "the client did nothing" is what a 16-byte version looks like.
    /// </para>
    /// </summary>
    private const int DoorStateBytes = 15;

    /// <summary>
    /// Builds one DoorState.
    /// </summary>
    /// <param name="open">
    /// The TARGET state — 1 open, 0 close. <b>Not a toggle.</b> Because the state is explicit,
    /// rapid presses cannot desync the client from the server, which is why there is no debounce
    /// anywhere on this path: the reference had a 1000 ms swallow here and it was itself the
    /// "doors feel broken" symptom, eating 2 of 6 presses in one session (doorentity.ts:283-288).
    /// One press, one packet, every time.
    /// </param>
    public static byte[] DoorState(ulong characterId, bool open)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(0x0f);                 // base — re-read by the packet's own reader at buf[0]
        w.WriteUInt8(0x51);                 // sub  — re-read at buf[1]; u8, see the note above

        w.WriteUInt64(characterId);         // characterId — the door entity's guid
        w.WriteUInt32(0);                   // ROUND 36: NOT an unused dword — it is a FLOAT, the
                                            // CLOSED yaw in radians (FUN_140511f60 case 0x50 at
                                            // 0x140513b19 loads it into XMM1; FUN_140b705c0
                                            // stores it at comp+0x78 and comp+0x74 = it + π/2).
                                            // The tick draws R(cur − closed) so the value cancels;
                                            // 0.0f (= these four zero bytes) is the right offset.
        w.WriteBool(open);                  // unknownBool1 — 1 = open, 0 = close

        byte[] packet = w.ToArray();

        if (packet.Length != DoorStateBytes)
        {
            // Cannot happen from the writes above, and says so loudly if it ever does: the
            // failure mode on the wire is silence, and this is the one check that costs nothing.
            Console.WriteLine(
                $"[DOOR] ⚠️ DoorState is {packet.Length} bytes, not {DoorStateBytes} — the client "
                    + "requires an EXACT length and will reject this packet without a word");
        }

        return packet;
    }

    /// <summary>
    /// Bit 48 of <c>Character.UpdateCharacterState</c>'s state qword — byte 6, bit 0, which the
    /// reference schema names <c>states7.doorState</c>
    /// (<c>ClientProtocol_1087/character.ts:274</c>) and which the client's state applier
    /// <c>FUN_14053d8c0</c> both masks in (<c>0x0201010000000000</c>) and tests
    /// (<c>entity+0x1ade &amp; 1</c>) before it swings the door. Two independent namings of the
    /// same bit.
    /// </summary>
    internal const ulong DoorStateBit = 1UL << 48;

    /// <summary>2 header + 8 characterId + 8 states + 4 gameTime. See
    /// <see cref="CharacterState"/> — the client's reader requires this EXACTLY.</summary>
    private const int CharacterStateBytes = 22;

    /// <summary>
    /// <c>Character.UpdateCharacterState</c> (<c>0f 0a</c>) carrying just this door's
    /// <c>states7.doorState</c> bit — <b>the packet that makes the leaf SWING</b>. See
    /// <see cref="SmoothDoorReply"/> for the whole chain.
    ///
    /// <para>
    /// ⚠️ <b>TWO header bytes and EXACTLY 22 on the wire</b>, the same shape as
    /// <see cref="DoorState"/> and for the same reason. Proven from the reader
    /// <c>FUN_1404f1c80</c> (<c>doors-evidence\ghidra_ucs_reader.txt</c>), which starts its cursor
    /// at <c>buf+0</c> and reads <c>buf[0]</c> u8 → struct+0x08 (the base opcode <c>0x0f</c>,
    /// re-read), <c>buf[1]</c> s8 → struct+0x10 (the sub <c>0x0a</c>, re-read), <c>buf[2]</c> u64
    /// → struct+0x18 characterId, <c>buf[10]</c> u64 → struct+0x20 <b>states</b>, <c>buf[18]</c>
    /// u32 → struct+0x28 gameTime — and is called with <c>allowTrailing = 0</c>, so 23 bytes is
    /// rejected outright and silently.
    /// </para>
    /// <para>
    /// The reference schema writes the state qword as seven <c>bitflags</c> bytes plus a
    /// <c>placeholder</c> u8; that is the same eight bytes, little-endian, so one
    /// <see cref="PacketWriter.WriteUInt64"/> is the identical wire.
    /// </para>
    /// <para>
    /// <b>The state is ABSOLUTE, not a delta.</b> The dispatcher's case 9 passes
    /// <c>states</c> as the SET mask and <c>~states</c> as the CLEAR mask, so every bit not named
    /// is cleared. That is safe here because <c>FUN_14053d8c0</c> only ever applies bits 40, 48
    /// and 57 (its <c>0x0201010000000000</c> mask) and a world door carries none of the other two.
    /// The delta form (<c>Character.UpdateCharacterStateDelta</c>, sub <c>0x3f</c>, case 0x3e)
    /// reaches the very same applier and would work as well; the absolute form is used because it
    /// cannot leave a door's bit stale if a packet is ever lost.
    /// </para>
    /// </summary>
    /// <param name="doorOpen">The TARGET state, exactly as for <see cref="DoorState"/>.</param>
    /// <param name="gameTime">
    /// The client only consumes this for its OWN character — <c>FUN_14053d8c0</c> rewrites it
    /// from the local clock when the packet's guid is the local player's and otherwise just files
    /// it with the queued state record. It is a parameter rather than a read of
    /// <see cref="ZoneHeartbeat.ServerClockMs"/> inside the writer so that <c>--dump-world</c> can
    /// ask for a deterministic 0 and keep the dump byte-frozen; every live caller passes the one
    /// server clock (law 8).
    /// </param>
    public static byte[] CharacterState(ulong characterId, bool doorOpen, uint gameTime)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(0x0f);                 // base — re-read by the packet's own reader at buf[0]
        w.WriteUInt8(0x0a);                 // sub  — re-read at buf[1]; u8, see the note above

        w.WriteUInt64(characterId);         // characterId — the door entity's guid
        w.WriteUInt64(doorOpen ? DoorStateBit : 0UL);   // states1..7 + placeholder, LE
        w.WriteUInt32(gameTime);            // gameTime

        byte[] packet = w.ToArray();

        if (packet.Length != CharacterStateBytes)
        {
            Console.WriteLine(
                $"[DOOR] ⚠️ UpdateCharacterState is {packet.Length} bytes, not "
                    + $"{CharacterStateBytes} — the client requires an EXACT length and will "
                    + "reject this packet without a word");
        }

        return packet;
    }

    /// <summary>The live form: one server clock, law 8. See the three-argument overload.</summary>
    public static byte[] CharacterState(ulong characterId, bool doorOpen) =>
        CharacterState(characterId, doorOpen, unchecked((uint)ZoneHeartbeat.ServerClockMs));

    /// <summary>
    /// The last packet of a door's spawn burst: ONE <see cref="DoorState"/> carrying the door's
    /// CURRENT state.
    ///
    /// <para>
    /// Two jobs in one packet, and the second one is new in round 35.
    /// </para>
    /// <list type="number">
    /// <item><b>A door somebody else opened.</b> <see cref="WorldEntity.IsOpen"/> is shared world
    /// state and the toggle broadcast reaches everyone who has the door SPAWNED — but a client
    /// that streams it in afterwards was not there to hear it, and AddLightweightNpc carries no
    /// open/closed field. Without this the door is drawn shut, the server believes it is open, and
    /// the next press sends "close" for a door that looks closed: one press does nothing at all.
    /// This half is unchanged from round 33.</item>
    /// <item><b>Arming the client's swing controller</b> — see <see cref="SmoothDoorReply"/>. The
    /// component's animating flag <c>+0x70</c> is zeroed by its constructor and set by nothing
    /// except <c>FUN_140b705c0</c>, i.e. by a <c>DoorState</c>; the same call is what computes the
    /// closed and open yaws at <c>+0x78</c>/<c>+0x74</c>. Until it has run once, an
    /// <see cref="CharacterState"/> would flip the bit and play the sound but the tick would not
    /// animate. Sent per client per stream-in, which is exactly the lifetime of the client-side
    /// component (it is rebuilt by each AddLightweightNpc).</item>
    /// </list>
    /// <para>
    /// <b>Why this is safe for a shut door, which is nearly all of them:</b> the <c>open = false</c>
    /// branch of <c>FUN_140b705c0</c> skips the matrix multiply entirely — it writes the two yaws,
    /// clears state bit 48, parks the current angle at the closed yaw and sets the two flags.
    /// Nothing on screen moves.
    /// </para>
    /// <para>
    /// With <see cref="SmoothDoorReply"/> off this degrades to exactly the round-34 wire: a
    /// spawn-time <c>DoorState</c> only for a door that is already open.
    /// </para>
    /// </summary>
    public static IEnumerable<byte[]> SpawnArm(WorldEntity door)
    {
        // ROUND 36 — the arming packet is ALWAYS the closed form. `0f 51 open=1` is the one call
        // that folds −π/2 into the component's base matrix (FUN_140b705c0, 0x140b705fd), and a
        // component that has been folded once draws every later swing a quarter turn off. A door
        // that is open when a client streams it in is armed shut and then told "open" through
        // the state bit, which the client swings open over 785 ms. See DoorSwingNinety.
        if (SmoothDoorReply && DoorSwingNinety)
        {
            yield return DoorState(door.CharacterId, open: false);

            if (door.IsOpen)
            {
                yield return CharacterState(door.CharacterId, doorOpen: true);
            }

            yield break;
        }

        if (SmoothDoorReply || door.IsOpen)
        {
            yield return DoorState(door.CharacterId, door.IsOpen);
        }
    }

    /// <summary>
    /// Answers one InteractRequest on a door: flips the world's record of the door and sends the
    /// new state.
    ///
    /// <para>
    /// The state lives on the shared <see cref="WorldEntity"/>, not on the session — a door left
    /// open by one player is open for the next one to walk up to it. That is also why the target
    /// state is computed here rather than by the caller.
    /// </para>
    /// </summary>
    /// <returns>
    /// The <see cref="DoorState"/> to send, or <see langword="null"/> when the request arrived
    /// while the leaf was still swinging and <see cref="ReferenceDoorToggle"/> swallowed it. A
    /// null return means SEND NOTHING and BROADCAST NOTHING: the world state is unchanged and
    /// every client already has the state we last told them, so there is nothing to correct.
    /// </returns>
    public static byte[]? Toggle(WorldEntity door)
    {
        long now = Environment.TickCount64;
        long since = LastToggle.TryGetValue(door.CharacterId, out long previous)
            ? now - previous
            : -1;

        // ROUND 34 — THE SWING GUARD. See ReferenceDoorToggle for the 26-toggle histogram this
        // rests on: every gap under 500 ms in two sessions was the client re-firing a HELD F key
        // and reversed the toggle before it, and the smallest deliberate second press was
        // 1,010 ms. Swallowing cannot desync anything — DoorState carries an explicit target
        // state and we are declining to change the state we last sent.
        if (ReferenceDoorToggle && since >= 0 && since < SwingGuardMs)
        {
            // NOT LastToggle[..] = now. The window is measured from the toggle that started the
            // swing, not from the last request, or a held key would extend the guard forever and
            // a genuine press right after the swing would be eaten.
            Console.WriteLine(
                $"[DOOR] IGNORED a toggle of 0x{door.CharacterId:x16} — {since} ms after the last "
                    + $"one, INSIDE the {SwingGuardMs} ms swing. The client re-fires "
                    + "PlayerSelect+InteractRequest about every 165 ms while F is HELD; answering "
                    + "a re-fire is what slammed the door shut in the frame it opened. The door "
                    + $"stays open={door.IsOpen} [ReferenceDoorToggle=True]");

            return null;
        }

        bool target = !door.IsOpen;
        door.IsOpen = target;
        LastToggle[door.CharacterId] = now;

        Console.WriteLine(
            $"[DOOR] DoorState guid=0x{door.CharacterId:x16} model={door.ModelId} "
                + $"definition={door.UseCollision} open={target} "
                + $"pos=({door.X:0.00}, {door.Y:0.00}, {door.Z:0.00})"
                + (since < 0
                    ? " — first toggle this run"
                    : since < TransitionMs
                        ? $" — {since} ms after the last one, INSIDE the {TransitionMs} ms swing: "
                            + "the client reverses mid-animation "
                            + "[⚠️ ReferenceDoorToggle=False — this is the r33 defect]"
                        : $" — {since} ms after the last one, swing had finished"));

        // ROUND 35 — THE SMOOTH SWING. `0f 0a` UpdateCharacterState flips the client's own
        // states7.doorState bit, which is what makes its door component INTERPOLATE the leaf
        // (2 rad/s, 785 ms for 90°) and play the Doors.txt open/close sound. `0f 51` DoorState
        // assigns the final angle instead of interpolating to it — that is the teleport the
        // recording filmed. See SmoothDoorReply for the decompiled chain.
        return SmoothDoorReply
            ? CharacterState(door.CharacterId, target)
            : DoorState(door.CharacterId, target);
    }

    /// <summary>
    /// Says the door-toggle rule out loud at boot, once, beside the spawn-burst line — the two
    /// halves of "why doesn't this door work" in one grep.
    /// </summary>
    public static void SelfCheck()
    {
        Console.WriteLine(
            SmoothDoorReply
                ? "[DOOR] SmoothDoorReply ON — a press answers with `0f 0a` "
                    + "Character.UpdateCharacterState (22 B, states7.doorState = bit 48), NOT "
                    + "`0f 51` DoorState. DoorState assigns the client's door angle straight to "
                    + "the target (FUN_140b705c0 writes comp+0x7c = comp+0x74) so the leaf "
                    + "TELEPORTS — filmed in session_20260822-195354.mkv, shut at t=367.3 s and "
                    + "90° at t=367.4 s, one 10 fps frame. The state bit goes through "
                    + "FUN_14053d8c0 -> FUN_140b70800, which leaves comp+0x7c alone, so the "
                    + "component's tick interpolates it at 2 rad/s (785 ms per 90°) and plays the "
                    + "Doors.txt open/close effect. Every door's spawn burst now ends with one "
                    + "`0f 51` carrying its CURRENT state, which arms comp+0x70 (inert on screen "
                    + "for a shut door) and restates a door somebody else opened"
                : "[DOOR] ⚠️ SmoothDoorReply OFF — presses answer with `0f 51` DoorState, the "
                    + "round-34 wire: the leaf jumps to the final angle in one frame and no "
                    + "Doors.txt open/close sound is played");

        Console.WriteLine(
            DoorSwingNinety
                ? "[DOOR] DoorSwingNinety ON — every door is armed with `0f 51 open=0` (closed yaw "
                    + "0.0f, open yaw = +1.5707964 = +90 degrees, the client's own constant at "
                    + "0x1420d7ff8) and an already-open door is restated with the `0f 0a` bit, "
                    + "never with `0f 51 open=1`: that call folds -1.5707964 (0x1420d801c) into "
                    + "the component's base matrix (FUN_140b705c0 @ 0x140b705fd) and is why the "
                    + "old per-press DoorState wire turned the leaf a quarter turn the same way "
                    + "on every close — the user's 360. A press swings +90 and the next press "
                    + "swings -90 back, relative to the spawn pose, and nothing accumulates"
                : "[DOOR] ⚠️ DoorSwingNinety OFF — an already-open door is restated with `0f 51 "
                    + "open=1`, which folds -90 degrees into the client's base matrix: it is drawn "
                    + "shut and every later swing is a quarter turn off");

        Console.WriteLine(
            ReferenceDoorToggle
                ? "[DOOR] ReferenceDoorToggle ON — ONE press = ONE toggle: a second toggle of the "
                    + $"same door inside {SwingGuardMs} ms is IGNORED, not queued. ROUND 35 lowered "
                    + "that from 1,000 to 800: the client's swing is NOT Doors.txt's "
                    + "TRANSITION_TIME_MS, which its animator never reads — FUN_140b709f0 steps the "
                    + "leaf at a fixed 2 rad/s, so 90 degrees takes 1.5707964 / 2 = 785 ms. It still "
                    + "sits in the empty band between the measured press clusters: the largest "
                    + "spurious re-fire of a HELD F key is 640 ms (r35 click-2, and 479 ms across "
                    + "the r34 histogram) and the smallest deliberate second press is 1,010 ms"
                : "[DOOR] ⚠️ ReferenceDoorToggle OFF — every toggle request is answered, including "
                    + "the client's ~165 ms re-fires of a held F key. This is the r33 wire, where "
                    + "2 of 5 doors slammed shut 188/313 ms after opening");

        Console.WriteLine(
            SmoothDoorTick
                ? "[DOOR] SmoothDoorTick ON — every door's spawn burst ends with one `db` "
                    + "LightweightToFullNpc (after the `0f 51` arm). The client's NPC update "
                    + "FUN_140525cd0 ticks the door component LAST, with a banked dt, and first asks "
                    + "the throttle FUN_140502d20 (vtable +0x6d0) whether to skip the frame: while "
                    + "entity+0x8d4 bit 0x40 (\"no full data yet\", set by the constructor at "
                    + "0x1404f53d0, cleared only by the full-data handlers) is set, the entity is "
                    + "updated only every maxInterval ms and the leaf moves in a staircase. A "
                    + "lightweight door (isLightweight=1 -> bit 0x10 -> the client never sends "
                    + "0f 45) is never promoted by anything else, so the promotion rides the burst"
                : "[DOOR] ⚠️ SmoothDoorTick OFF — no LightweightToFullNpc for doors: the client "
                    + "keeps every door on its low-rate entity update throttle (entity+0x8d4 bit "
                    + "0x40 never clears) and the swing steps instead of sweeping — the r37 choppy "
                    + "door");
    }

    /// <summary>
    /// ROUND-21 INTEGRATION — the <c>"doors"</c> hook on
    /// <c>ZoneMatchFlow.WorldResetHooks</c>, registered by <see cref="ZoneIntegration"/>.
    ///
    /// <para>
    /// Match 2 was played on match 1's opened doors: <see cref="WorldEntity.IsOpen"/> is shared
    /// world state and nothing ever put it back. This closes every open door and tells every client
    /// that can see one, using the same <see cref="DoorState"/> writer an interaction uses — the
    /// client animates it shut exactly as if somebody had walked up and closed it.
    /// </para>
    /// <para>
    /// A client that has never been sent the door is skipped: <c>DoorState</c> for an entity the
    /// client does not have is a silent discard, and the world streamer will send the door in its
    /// (now closed) state when the player walks back into range.
    /// </para>
    /// </summary>
    public static void ResetAll()
    {
        List<WorldEntity> closed = ZoneWorldObjects.CloseAllDoors();
        int sends = 0;

        // ROUND 34. Nothing is mid-swing across a match reset, and a stale deadline here would
        // make the FIRST press of match 2 vanish — the one press a player is most sure he made.
        ClearSwingGuard();

        foreach (WorldEntity door in closed)
        {
            // ROUND 35: the same packet a press sends, so a match reset cannot take a door
            // down a code path play never uses. Under SmoothDoorReply that is the state bit,
            // which swings the leaf shut over 785 ms exactly as if somebody had closed it.
            byte[] packet = SmoothDoorReply
                ? CharacterState(door.CharacterId, doorOpen: false)
                : DoorState(door.CharacterId, open: false);

            foreach (ZoneSession viewer in PlayerRegistry.Sessions)
            {
                if (viewer.SpawnedEntities.Contains(door.CharacterId))
                {
                    ZonePacketHandler.PushTo(viewer, [packet]);
                    sends++;
                }
            }
        }

        Console.WriteLine(
            $"[DOOR] match reset: {closed.Count} door(s) swung shut, {sends} DoorState packet(s) "
                + "sent to clients that can see one");
    }
}
