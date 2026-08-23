using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Movement speed.
///
/// With nothing sent, this client walks at a measured ~0.40 world-units/second. Reference KOTK
/// run speed is ~5.5-6 u/s and a walk is ~2 u/s, so the character moves roughly FOURTEEN times
/// too slowly and sprint does nothing at all. Two independent numbers agree on the 0.40: the
/// speed derived from consecutive channel-2 positions, and the client's OWN horizontalSpeed
/// field in the same packets. It is not a decode artefact.
///
/// ⚠️ WHAT THIS IS. <see cref="SpeedMultiplier"/> is a COMPENSATING MULTIPLIER over a base speed
/// that is still unexplained. It does not fix the 0.40 — it multiplies over the top of it. The
/// distinction is not pedantic:
///
///   * **No absolute speed measured while this is on is a base speed.** Turn it off (set the
///     multiplier to 1.0) for any run that measures movement, or the measurement is worthless.
///   * The real cause is client-side. Base speed is `float@+0x4050 × a modifier linked list
///     @+0x3FF8` (`FUN_14050fad0`); `+0x4050` is a normalised 0..1 factor clamped at 1.0 that
///     regenerates over time, and reading its actual value needs a debugger attached to the
///     client. Static analysis has been taken as far as it goes.
///
/// WHY THIS LEVER AND NOT A STAT. Every server-side stat route is refuted, and the mechanism is
/// known: all 12 speed-related `StatId.*` entries in the binary are `*Modifier` — there is no
/// base-speed stat, and the string `MaxMovementSpeed` does not exist in the client at all. The
/// stats3 list is ignored end-to-end (proven with a crouch probe at 5.0, which has no second
/// gate and still moved nothing). `Command_RunSpeed`, walk mode, prone and stamina are all
/// refuted in-world. This packet is the only server lever ever measured to move the number.
///
/// SPRINT — CORRECTED 2026-08-20 (round 22, branch r22-movement-feel). The mechanism above is
/// right and the conclusion drawn from it was too strong. `FUN_1409234f0` does need BOTH
/// `StatId.SprintSpeedModifier > 1.0` AND the client's own input byte at `+0x8D0 >= 0x80`, and
/// the second half is fine — the client holds the input and runs the accelerator. What pins
/// sprint at 1.0x is only the stat: the blend at `character + 0x4B90` is clamped into
/// `[1.0f (DAT_1425b4750), SprintSpeedModifier]`, and an unset ceiling of 1.0 makes the whole
/// clamp a no-op. "Unreachable" was a statement about `stats3` inside SendSelf, which really is
/// ignored. It is NOT a statement about `ClientUpdate.UpdateStat` (0x11 0x0005), whose handler —
/// case 5 of `FUN_140404f20` — parses an array of stats and feeds every one of them into a live
/// hash table via `FUN_14063a2e0`. That route had never been sent (`ZoneStatProbe.Enabled` has
/// been false since it was written, and its packet was missing the array header the client reads).
/// See `ZoneMovement.UpdateStat` and `ZoneSpeed.SprintEnabled`. Whether the character's stat
/// GETTER reads that table is still unproven, which is why `ZoneSpeed` measures the result and
/// falls back to a modifier node.
/// </summary>
internal static class ZoneMovement
{
    /// <summary>
    /// Sent once per zone session. 14.0 against the measured ~0.40 base lands at ~5.6 u/s, which
    /// is reference KOTK run speed.
    ///
    /// ⚠️ MODIFIERS ACCUMULATE — this MUST be sent exactly once. Measured 2026-08-04: two sends
    /// of 2.0 in one session compounded to 4x (segment medians 0.40 / 0.78 / 1.60, n=680 and
    /// n=1861), which is what proved the packet feeds the `+0x3FF8` modifier linked list rather
    /// than overwriting a single value. A second send at 14.0 would be 196x and a third 2744x —
    /// enough to fling the character off the map. The send guard in ZonePacketHandler is
    /// load-bearing.
    ///
    /// The sense is NOT inverted (unlike Command_RunSpeed): &gt;1 is faster. Confirmed at three
    /// reference sites — frostbite sends 0.5 to halve then 2 to restore, and
    /// multiplyMovementModifier / divideMovementModifier send `modifier` and `1 / modifier`.
    ///
    /// To re-tune: set this to 1.0, take a run, read the `[SPEED]` median out of the console —
    /// that is the true base — then set this to `target / base`. Do not guess it from feel; the
    /// owner's in-world read of an earlier 25x overshoot was "faster, but not the original
    /// speed", and the numbers agreed.
    ///
    /// <para>
    /// <b>ROUND 24 — this is now the CALIBRATED value, not 14.0.</b> See
    /// <see cref="RetailSpeedCalibration"/>. Setting that switch to <c>false</c> restores 14.0
    /// exactly, which is rounds 21-23 byte for byte.
    /// </para>
    /// </summary>
    public static readonly float SpeedMultiplier =
        RetailSpeedCalibration ? RetailRunMultiplier : LegacyRunMultiplier;

    // -------------------------------------------------------------------------------------
    // ROUND 24 — RETAIL SPEED CALIBRATION
    // -------------------------------------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH for the whole round-24 speed calibration.</b> <c>false</c> restores
    /// <see cref="LegacyRunMultiplier"/> x14.00 and <c>ZoneSpeed.LegacySprintMultiplier</c>
    /// x1.30 — i.e. exactly what the 18:05 click test ran, the one the user called too fast.
    ///
    /// <para>
    /// <b>WHY THE OLD NUMBER WAS WRONG, AND WHY NOBODY CAUGHT IT FOR THREE ROUNDS.</b> x14.00
    /// was never measured against anything. It was picked in round 6 to land the client's ~0.40
    /// u/s base on "~5.6 u/s = reference KOTK run speed", and that 5.6 came from a comment, not
    /// from a packet, a capture or a stopwatch. Round 23 checked the arithmetic
    /// (<c>0.40 x 14.00 = 5.60</c>, and the client's own <c>horizontalSpeed</c> field agrees to
    /// two decimal places), which is why the number kept passing every self-test this project
    /// owns: the self-tests assert that the client is running at the speed we ASKED for, and it
    /// always was. Nothing asserted that the speed we asked for was RETAIL's.
    /// </para>
    /// <para>
    /// <b>The TS-1087 reference server is NOT an oracle for this and must never be quoted as
    /// one.</b> Its <c>movementspeed.ts</c> sends x14.0 once per session and its own header
    /// comment names the source: "BYTE AUTHORITY: <c>ZoneMovement.cs</c>" — i.e. this file. The
    /// two servers agree because one was copied from the other, and a circular citation is not
    /// evidence. That same tree also still carries, in <c>devconsole.ts</c>, a dated finding
    /// from before the copy: <c>"User feedback 2026-08-12: x14 run / x17 sprint read as too fast
    /// — starting one notch down"</c>, with <c>run: 12.0</c>. The complaint is nine days old and
    /// this is the third round it has been raised in.
    /// </para>
    /// </summary>
    internal const bool RetailSpeedCalibration = true;

    /// <summary>The rounds 21-23 value. Kept so the revert is one flip and so every log line can
    /// print what changed.</summary>
    public const float LegacyRunMultiplier = 14.0f;

    /// <summary>
    /// <b>The calibrated run multiplier — retail's jog speed, over this client's own 0.40 u/s
    /// base.</b> Derivation and error bars are in
    /// <c>out\wave20260821-r24\speed-calibration-report.md</c>; the short version is that one
    /// world unit is one metre (the Z2 world data spans 8,192 units and retail's Z2 is documented
    /// as 8 km square; the client's own <c>Movement.StepHeight^.3^</c>,
    /// <c>Movement.JumpHeight^1.3^</c> and <c>Movement.SoftLandingThreshold^3^</c> are all
    /// textbook metre values and nonsense at any other scale), and retail's jog measures
    /// <see cref="RetailJogSpeed"/> m/s off the 2017 footage.
    /// </summary>
    public const float RetailRunMultiplier = RetailJogSpeed / MeasuredBaseSpeed;

    /// <summary>
    /// <b>Retail's jog speed in metres per second, MEASURED from the 2017 reference footage.</b>
    /// The one number this whole round turns on, and the first speed figure in this project's
    /// history that came off a stopwatch rather than out of a comment.
    ///
    /// <para>
    /// <b>Measurement: 4.10 m/s, band 3.8-4.4, error bar +/-0.4 (about +/-10%).</b> A
    /// perspective-closure pass on a door approach in the retail clip <c>Slowdoors.mp4</c>, with
    /// the door's real size taken from the CLIENT'S OWN MESH rather than assumed — see
    /// <see cref="RetailDoorLeafWidth"/>. Three readings, all on the proven geometry:
    /// <list type="bullet">
    /// <item>door WIDTH, t=6.7-7.4 s ..... <b>4.13 m/s</b></item>
    /// <item>door WIDTH, t=2.63-3.30 s ... <b>4.35 m/s</b></item>
    /// <item>door HEIGHT, t=2.63-3.30 s .. <b>3.84 m/s</b></item>
    /// </list>
    /// mean 4.11, median 4.13, span 3.84-4.35. A character-height photogrammetry pass on the
    /// locked-camera scene in <c>ZEmu_V2.mp4</c> gives a NET 1.9 m/s over a path that is not
    /// straight — a lower bound, and consistent.
    /// </para>
    /// <para>
    /// <b>Which of the three to believe.</b> The two WIDTH readings sit above the HEIGHT reading,
    /// and that is the expected direction of a known bias: across the measured window the door
    /// goes from oblique to frontal (the on-screen compass turns NNE -&gt; N, i.e. the player
    /// TURNED), and a foreshortened door reads narrower, which inflates the estimated distance
    /// and therefore the speed. Height is invariant to that yaw. Against this, the door's bottom
    /// edge is occluded by a ledge in one frame and by the player in the other, so the height
    /// reading has its own error. Neither is clean enough to discard the other, so the mean is
    /// adopted and the band is quoted honestly. If this is ever re-measured on a straight run,
    /// expect the answer to land at or slightly BELOW 4.10, not above.
    /// </para>
    /// <para>
    /// 4.10 m/s is 14.8 km/h — a run, but a sustainable one. The shipped 5.60 u/s was 20.2 km/h,
    /// i.e. <b>37% too fast</b>, and that is why the character read as "too fast" while playing a
    /// jog animation.
    /// </para>
    /// </summary>
    public const float RetailJogSpeed = 4.10f;

    /// <summary>
    /// <b>PROVEN, not assumed: 1.327 m — the width of a KOTK 2017 door leaf, read out of the
    /// client's own mesh.</b> This is the scale reference the jog measurement rests on, and it is
    /// the reason <see cref="RetailJogSpeed"/> moved from a first-pass 3.40 to 4.10.
    ///
    /// <para>
    /// Bounding boxes parsed straight from the <c>.dme</c> files extracted from the 2017 packs
    /// (<c>out\wave20260820-r23\world-fidelity\doormesh\</c>; DME v4 layout is
    /// <c>"DMOD" | u32 version | u32 dmatLength | DMAT | float3 min | float3 max</c>):
    /// </para>
    /// <list type="table">
    /// <item><c>Doors_Residential_Front</c> / <c>_Interior</c> / <c>Commercial_01</c> — <b>1.327 x 2.260 m</b></item>
    /// <item><c>Doors_Business_Glass</c> — 1.316 x 2.258 m</item>
    /// <item><c>Doors_Office_BathroomStall</c> — 0.919 x 1.602 m (the one narrow outlier)</item>
    /// <item>the invisible <c>Common_DPO_DoorProxy_*</c> walkable opening — 1.300 x 2.260 m</item>
    /// <item>for contrast, the 2016 leaves — 1.019 to 1.037 m, which is why the captured reference server
    /// sends <c>scale = (1.3, 1, 1, 1)</c> to stretch a 2016 door across a 2017 doorway</item>
    /// </list>
    /// <para>
    /// The first footage pass assumed a real-world 0.90-1.00 m residential leaf. KOTK's are
    /// <b>1.33x wider</b> — game doors are oversized so a 0.8 m player capsule fits through them.
    /// Assuming a real-world door was the single largest error in the first measurement, and it
    /// was called out as such in that pass's own "honest limits" before this evidence surfaced.
    /// Leaf (1.327) vs walkable opening (1.300) changes the answer by 2%, well inside the band.
    /// </para>
    /// </summary>
    public const float RetailDoorLeafWidth = 1.327f;

    /// <summary>
    /// The base ground speed this multiplier is sized against, for the log line only. Measured
    /// with no modifier in play across every baseline capture (0.38-0.40). If <see
    /// cref="MovementSpeedMeter"/> reports a base far from this on a 1.0 run, re-derive
    /// <see cref="SpeedMultiplier"/> rather than assuming the multiplier failed.
    /// </summary>
    public const float MeasuredBaseSpeed = 0.40f;

    /// <summary>
    /// ClientUpdate_ModifyMovementSpeed (0x11 0x0020), 8 bytes.
    ///
    /// The sub-opcode is a u16 LITTLE-endian, so 0x0020 goes on the wire as `20 00` and the whole
    /// packet starts `11 20 00`. Writing it big-endian gives a packet the client drops in silence
    /// — there is no unserialize error for a sub-opcode that resolves to nothing.
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH — the whole of the 2026-08-20 movement-version wave, in one flip.</b>
    ///
    /// <para>
    /// <c>true</c> is the REFERENCE's behaviour, byte-proven from
    /// <c>out/zonedecode_clean/</c> (udp/1119 of <c>captures/game_clean.pcapng</c>):
    /// <see cref="ReferenceMovementVersion"/> everywhere, a proactive <c>0f 56</c> announce after
    /// every remote <c>AddLightweightPc</c>, an ANSWER to the client's <c>0f 57</c>, and every
    /// forwarded <c>0x79</c> re-stamped to the announced version.
    /// </para>
    /// <para>
    /// <c>false</c> restores round 6 / click 7 exactly: <see cref="SpeedFixMovementVersion"/> 1,
    /// <see cref="InitialMovementVersion"/> 0, no <c>0f 56</c> is ever built, the <c>0f 57</c>
    /// request is logged and unanswered, and forwarded position updates carry the mover's own
    /// version byte untouched. One flip, so the two runs differ by exactly this wave.
    /// </para>
    /// </summary>
    internal const bool UseReferenceMovementVersion = true;

    /// <summary>
    /// <b>7 — the movementVersion the reference server announces, and the number this whole wave
    /// is about.</b> Five <c>cCharacterPacketIdMovementVersion</c> packets in the capture, one per
    /// remote player, every one of them <c>0f 56 | u64 characterId LE | 07</c>
    /// (<c>out/zonedecode_clean/movementversion_1119_s2c.txt</c>).
    ///
    /// <para>
    /// <b>⚠️ THE CLIENT DOES NOT STAMP 7 ON ITS OWN PACKETS — IT STAMPS 5, AND THAT IS THE POINT.
    /// </b> The same capture's client-to-server channel-2 stream
    /// (<c>position_1119_c2s.txt</c>) is <c>flags | u32 sequenceTime | 05</c> on every single
    /// sample, at every flags shape (0x1fff, 0x01ff, 0x01fe, 0x0200, 0x0001). The reference's
    /// SERVER-TO-CLIENT forwards of somebody else's movement
    /// (<c>channeldata_1119_s2c.txt</c> seq~1: <c>79 fefd0e | fe01 | b1171500 | 07</c>) carry
    /// <b>07</b>. So the reference does not relay the mover's byte — it OVERWRITES it with the
    /// version it announced, and 7 is a server-side constant that no client ever sends.
    /// </para>
    /// <para>
    /// That is why click 7 failed with all three of this server's writers agreeing on 1: the
    /// agreement was among the things the SERVER writes, while the bytes actually reaching a
    /// viewer were the mover's own <c>05</c>, forwarded verbatim. See
    /// <c>ZoneVisibility.StampMovementVersion</c>.
    /// </para>
    /// </summary>
    internal const byte ReferenceMovementVersion = 7;

    /// <summary>
    /// <b>The movementVersion this packet installs on the receiving client</b>, and therefore the
    /// byte that client stamps on every position update it sends afterwards.
    ///
    /// <para>
    /// Named rather than inline because THREE other writers have to agree with it: the
    /// <c>movementVersion</c> in that player's AddLightweightPc, the <c>0x1fff</c> snapshot that
    /// re-asserts it, and — since 2026-08-20 — the version byte re-stamped onto every forwarded
    /// <c>0x79</c>. Those being different constants in different files is the round-18
    /// remote-player freeze; see <c>ZoneSession.MovementVersion</c>, and
    /// <see cref="ZoneVisibility.SelfCheck"/> for the boot assertion that they still agree.
    /// </para>
    /// </summary>
    internal const byte SpeedFixMovementVersion =
        UseReferenceMovementVersion ? ReferenceMovementVersion : (byte)1;

    /// <summary>
    /// <b>The version a session carries from the moment it exists</b>, before — and whether or not
    /// — it is ever sent a <c>ModifyMovementSpeed</c>.
    ///
    /// <para>
    /// The reference announces <see cref="ReferenceMovementVersion"/> for every character
    /// unconditionally, so there is no version to change LATER and no window in which a viewer
    /// holds a stale one. Seeding the session with the same value collapses the round-6
    /// "announce 0, then re-assert on speed-fix" dance into a constant, which is one fewer moving
    /// part in front of a real client. <c>ZoneVisibility.OnMovementVersionChanged</c> then has
    /// nothing to do and says nothing, which is the correct amount of noise for a value that never
    /// changes.
    /// </para>
    /// <para>
    /// 0 with the off-switch down, which is what <c>ZoneSession</c> seeded before this wave.
    /// </para>
    /// </summary>
    internal const byte InitialMovementVersion =
        UseReferenceMovementVersion ? ReferenceMovementVersion : (byte)0;

    /// <summary>
    /// <b>ROUND 22, FROM THE CLIENT'S OWN DISPATCHER: the trailing byte of this packet is NOT a
    /// movement version. It is an ADD/REMOVE boolean, and it is the reason a modifier can finally
    /// be taken back off.</b>
    ///
    /// <para>
    /// <c>FUN_140404f20</c> (the <c>0x11</c> ClientUpdate dispatcher) case <c>0x20</c>:
    /// </para>
    /// <code>
    ///   parsed = FUN_14038f9d0(&amp;obj, body, len, 0);      // u8 base, u16 sub, f32 speed, u8 flag
    ///   if (parsed) {
    ///     character = FUN_14071f4b0(...);                 //  the LOCAL player
    ///     if (flag == 0) FUN_14052f520(character, speed); //  REMOVE the node whose value == speed
    ///     else           FUN_1404fdd80(character, speed); //  ADD a node with that value
    ///   }
    /// </code>
    /// <para>
    /// <c>FUN_14038f9d0 -&gt; FUN_14036ea00</c> is a generated field walk and reads the last field
    /// as <c>*(bool *)(obj + 0x1c) = *cursor != 0</c> — a BOOL, not a number.
    /// <c>FUN_1404fdd80</c> allocates a node, writes the float into it and appends it to the
    /// linked list at <c>character + 0x3FF8</c>; <c>FUN_14052f520</c> walks that same list for a
    /// node whose float is bit-exactly equal and unlinks it, returning it to the pool.
    /// <c>FUN_14050fad0</c> — the character's base movement speed — is
    /// <c>float@+0x4050 × Π(that list)</c>.
    /// </para>
    /// <para>
    /// Three consequences, all load-bearing:
    /// </para>
    /// <list type="number">
    /// <item>Every value this project has ever sent here (1 in rounds 6-19,
    /// <see cref="ReferenceMovementVersion"/> = 7 since round 20) is non-zero, so every one of
    /// them meant ADD. <b>Behaviour is unchanged by this discovery and this commit does not change
    /// a byte of the base fix</b> — but the field's NAME in
    /// <c>ClientProtocol_1087/clientUpdate.ts</c> ("movementVersion", copied from the 2016 table)
    /// is wrong, and anybody who "fixes" it to 0 would silently turn the speed fix into a no-op.
    /// </item>
    /// <item>A speed change no longer has to be a compounding ratio. Remove the node you pushed,
    /// push the new one: the product lands exactly, nothing accumulates, and nothing leaks. See
    /// <c>ZoneSpeed.UseModifierRemoval</c>.</item>
    /// <item><b>The node allocator can fail, and the client does not check.</b>
    /// <c>FUN_1404fdd80</c> writes through the pointer the allocator returned without testing it
    /// for null, so exhausting that pool is a client crash. Removing what we add is not tidiness,
    /// it is the thing that keeps the pool bounded.</item>
    /// </list>
    /// </summary>
    /// <param name="multiplier">The modifier value. &gt;1 is faster; the sense is not inverted.</param>
    /// <param name="add">
    /// <c>true</c> pushes a node (the historical behaviour, byte-identical to every previous
    /// round). <c>false</c> unlinks the node holding exactly this float — so the caller must pass
    /// back the SAME float it pushed, which is why <c>ZoneSpeed</c> stores the value it wrote
    /// rather than recomputing it.
    /// </param>
    public static byte[] ModifyMovementSpeed(float multiplier, bool add = true)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0x11);
        w.WriteUInt8((byte)(0x0020 & 0xff));
        w.WriteUInt8((byte)(0x0020 >> 8));

        w.WriteSingle(multiplier);                                 // speed
        w.WriteUInt8(add ? SpeedFixMovementVersion : (byte)0x00);  // add/remove (see remarks)

        return w.ToArray();
    }

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — THE INVENTORY FREEZE.</b> Root the
    /// player while an inventory/Tab window is open, and un-root them when it closes, using the
    /// reference implementation's two packets. False sends neither, which is this server's behaviour since
    /// round 25 (<c>ZoneSpeed.ClientOwnsSpeed</c>).
    ///
    /// <para>
    /// <b>This file and <c>ZoneSpeed</c> have both said, for months, that "the reference server
    /// sends NO ModifyMovementSpeed. Not once, in any session." The admin capture refutes it —
    /// the reference server sends ten of them in 50 seconds, and every one is an inventory window opening or
    /// closing</b> (<c>packets_1119_53544.log</c>, and the c2s <c>9b 05</c> WallOfData UIEvent
    /// 7-42 ms in front of each):
    /// </para>
    /// <code>
    ///   4958  +22733  1120 00 bd378635 01   1.0e-6   after "TabNavigationWindow open"  +22692
    ///   5762  +25815  1120 00 00247449 01   1.0e6    after "InventoryWindow close"     +25773
    ///   5853  +26250  1e-6                           after "InventoryWindow open"      +26240
    ///   5909  +26475  1e6                            after "InventoryWindow close"     +26441
    ///   6456  +28386  1e-6 / 6836 +29818 1e6 / 7067 +30612 1e-6 / 7511 +32525 1e6
    ///   8164  +35381  1e-6 / 8451 +36714 1e6
    /// </code>
    /// <para>
    /// <b>So <c>0x11 0x0020</c> on this build is not a speed knob at all, it is a MOVEMENT LOCK.</b>
    /// 1.0e-6 multiplied into the client's modifier chain (<c>FUN_1404fdd80</c>, the linked list at
    /// <c>character + 0x3FF8</c>) makes the base speed a millionth of itself; 1.0e6 multiplied in
    /// afterwards restores the product to 1.0 to within float error. Which is the second finding:
    /// <b>he never REMOVES the node.</b> The trailing byte is <c>01</c> in both directions — an
    /// ADD both times — so the chain grows by two nodes per window and the product returns to
    /// where it started rather than the node being unlinked. That is why this writer exists beside
    /// <see cref="ModifyMovementSpeed"/> instead of reusing its <c>add</c> parameter: that
    /// parameter writes <see cref="SpeedFixMovementVersion"/> (7) for an add and 0 for a remove,
    /// and neither is <c>01</c>.
    /// </para>
    /// <para>
    /// ⚠️ The pool is finite (see <see cref="ModifyMovementSpeed"/>'s remarks: the client's
    /// node allocator is not null-checked), so "never remove" is the reference's behaviour and is bounded by
    /// how many times a player can open a bag in one life. It is copied because the capture is the
    /// authority on wire shape, and flagged here so that a crash after hundreds of Tab presses has
    /// a first suspect.
    /// </para>
    /// </summary>
    internal static readonly bool InventoryFreezeSpeed = true;

    /// <summary>1.0e-6 — <c>bd378635</c> LE, the exact float the captured reference server sends on
    /// open.</summary>
    internal const float InventoryFreezeMultiplier = 1e-6f;

    /// <summary>1.0e6 — <c>00247449</c> LE, the exact float he sends on close.</summary>
    internal const float InventoryThawMultiplier = 1e6f;

    /// <summary>
    /// the reference implementation's <c>ClientUpdate.ModifyMovementSpeed</c>, 8 bytes, trailing byte <c>01</c> in
    /// BOTH directions. See <see cref="InventoryFreezeSpeed"/> for the ten captured packets.
    /// </summary>
    /// <param name="freeze"><c>true</c> = window opened (1e-6); <c>false</c> = window closed
    /// (1e6).</param>
    public static byte[] InventoryFreeze(bool freeze)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0x11);
        w.WriteUInt8((byte)(0x0020 & 0xff));
        w.WriteUInt8((byte)(0x0020 >> 8));

        w.WriteSingle(freeze ? InventoryFreezeMultiplier : InventoryThawMultiplier);
        w.WriteUInt8(0x01);                  // 01 both ways — an ADD, never a remove

        return w.ToArray();
    }

    /// <summary>
    /// Emits one inventory movement-lock edge, or nothing when the session is already in the
    /// requested state. This is the only live path allowed to send the captured 1e-6/1e6 pair;
    /// <see cref="InventoryFreeze"/> remains public only as the byte writer/self-test oracle.
    /// The client reports both TabNavigationWindow and InventoryWindow for one overlay, so
    /// replying independently to both can inject an unpaired 1e6 into its modifier chain.
    /// </summary>
    internal static List<byte[]> TransitionInventoryFreeze(
        ZoneSession session,
        bool freeze,
        string reason)
    {
        if (!InventoryFreezeSpeed)
        {
            session.ResetInventoryMovementFreezeState();
            return [];
        }

        if (!session.TryTransitionInventoryMovementFreeze(freeze))
        {
            Console.WriteLine(
                $"[zone] {session.Remote}    [FREEZE] {reason} — already "
                    + $"{(freeze ? "rooted" : "released")}; duplicate edge suppressed");
            return [];
        }

        byte[] packet = InventoryFreeze(freeze);

        Console.WriteLine(
            $"[zone] {session.Remote}    [FREEZE] {reason} — ModifyMovementSpeed "
                + $"x{(freeze ? "1e-6 (rooted)" : "1e6 (released)")}, paired transition, "
                + "trailing byte 01");

        return [packet];
    }

    /// <summary>
    /// <b><c>ClientUpdate.ModifyStrafeSpeed</c> (<c>0x11 0x0022</c>), 8 bytes — the server-side
    /// knob for "strafing left and right is as fast as running forward".</b>
    ///
    /// <para>
    /// Same shape as <see cref="ModifyMovementSpeed"/>, byte for byte: the dispatcher's case
    /// <c>0x22</c> parses with <c>FUN_14038fa40 -&gt; FUN_14036eac0</c>, which is
    /// INSTRUCTION-FOR-INSTRUCTION identical to <c>0x20</c>'s <c>FUN_14036ea00</c> (u8 base,
    /// u16 sub LE, f32, u8 bool). It then calls <c>FUN_1404fe180</c> (add) or
    /// <c>FUN_14052fbe0</c> (remove) on a SECOND, separate modifier list at
    /// <c>character + 0x4038</c>.
    /// </para>
    /// <para>
    /// <b>What that list does, from the client's locomotion vtable.</b>
    /// <c>FUN_140921070</c> — slot 2 of the movement-speed provider vtables at
    /// <c>0x142161b18</c> and <c>0x142164b18</c>, whose slots are
    /// {0 = <c>FUN_140920b50</c> forward, 1 = <c>FUN_140920820</c> backpedal,
    /// 2 = <c>FUN_140921070</c> strafe} — computes
    /// </para>
    /// <code>
    ///   strafe = FUN_140511470(character) × StatId.StrafeSpeedModifier
    ///   FUN_140511470 = 1.0f (DAT_1425b4750) × Π(list at character + 0x4038)
    ///                   ... unless the sprint input byte +0x8d0 is &gt;= 0x80, in which case it
    ///                       returns the shipped constant Movement.SprintStrafeMultiplier = 0.75
    /// </code>
    /// <para>
    /// The chain starts at <b>1.0</b> while the forward chain starts at the character's real base
    /// speed, so slots 1 and 2 are RATIOS of slot 0 — which is exactly why an untouched client
    /// strafes at 100% of run speed. We push nothing into <c>+0x4038</c> and we set no stat, so
    /// the product is 1.0 × whatever the unset stat defaults to. That is the user's report.
    /// </para>
    /// <para>
    /// 0.75 is not invented: it is the client's own strafe ratio, shipped in
    /// <c>StringHashToValue.txt</c> as <c>Movement.SprintStrafeMultiplier^.75^</c> and resolved
    /// through the same name hash (verified: <c>hash("Movement.SprintStrafeMultiplier")</c> =
    /// <c>0x489772f6</c>, the literal <c>FUN_140511470</c> compares against, and its bucket
    /// <c>0x489772f6 &amp; 0x7ff</c> = 758 is the const-folded <c>DAT_142b06b20 + 0x1810</c>).
    /// The capture cannot corroborate it — the recorded player only skydives — so the NUMBER is
    /// UNPROVEN even though the MECHANISM is not.
    /// </para>
    /// </summary>
    public static byte[] ModifyStrafeSpeed(float multiplier, bool add = true)
    {
        var w = new PacketWriter(8);
        w.WriteUInt8(0x11);
        w.WriteUInt8((byte)(0x0022 & 0xff));
        w.WriteUInt8((byte)(0x0022 >> 8));

        w.WriteSingle(multiplier);
        w.WriteUInt8(add ? SpeedFixMovementVersion : (byte)0x00);

        return w.ToArray();
    }

    /// <summary>
    /// <b><c>ClientUpdate.UpdateStat</c> (<c>0x11 0x0005</c>) — the ONE live route into the 1087
    /// client's stat table, and the only thing that can turn sprint on.</b>
    ///
    /// <para>
    /// <b>Wire layout, read off the client's own parser</b> <c>FUN_14038c730</c>, which consumes
    /// the opcode header itself before the payload:
    /// </para>
    /// <code>
    ///   11 05 00 | u32 count | count × { u32 statId, u8 type, u32 base, u32 modifier }
    ///                                    type 1 = the two trailing words are FLOATS
    ///                                    type 0 = they are u32s
    ///                                    any other type = neither word is present at all
    /// </code>
    /// <para>
    /// <b>The array header is real and the TypeScript reference does not have it.</b>
    /// <c>ClientProtocol_1087/clientUpdate.ts</c> declares this packet as a bare
    /// <c>statSchema</c> (one stat, no count), inherited from the 2016 table. The client reads a
    /// <c>u32</c> count at body offset 0 and then loops
    /// (<c>iVar3 = *piVar11; ... while (uVar7 &lt; iVar3)</c>), so a single-stat packet built to
    /// the TS shape would be read as a count of <c>statId</c> entries and fail to unserialize. The
    /// per-entry walk is <c>FUN_14036a5f0</c> and it matches <c>statSchema</c> exactly.
    /// </para>
    /// <para>
    /// <b>Why this is not the settled "stats are ignored" question.</b> What was tested — twice,
    /// and correctly — is the <c>stats3</c> array inside <c>SendSelfToClient</c>. This is a
    /// different packet with a different handler: case 5 of <c>FUN_140404f20</c> feeds every
    /// parsed entry to <c>FUN_14063a2e0</c>, which inserts it into a hash table keyed on
    /// <c>statId % 0x85</c> and then copies the value in through <c>FUN_140501950</c>. It also
    /// special-cases exactly one id — <c>hash 0x85c3f4d2</c> = <c>StatId.MaxMovementSpeed</c>
    /// (id 2) — writing <c>base + modifier</c> to <c>character + 0xDA8</c> and firing a UI
    /// refresh, which is a handler that knows what a movement stat is. The sibling route
    /// <c>Character.UpdateStat</c> (<c>0x0f 0x40</c>) is registered by NAME but has no arm in the
    /// Character dispatcher (the switch goes 0x3b to 0x42), so it is a dead end and is not sent.
    /// </para>
    /// <para>
    /// <b>UNPROVEN, and named so:</b> whether the character's stat getter (<c>vtable + 0x770</c>,
    /// reached from <c>FUN_1405110b0</c> after that function hashes the stat's NAME to its id
    /// through the same string table) reads the hash table this packet writes. The layout is
    /// proven; the linkage is not. That is why sprint also has a server-side fallback that does
    /// not depend on it — see <c>ZoneSpeed.ServerSideSprintFallback</c>.
    /// </para>
    /// </summary>
    /// <param name="stats">
    /// (statId, base, modifier) triples. The effective value the client uses is
    /// <c>base + modifier</c> — that is what its own MaxMovementSpeed arm computes — so pass the
    /// whole value as the base and 0 as the modifier.
    /// </param>
    public static byte[] UpdateStat(params (uint Id, float Base, float Modifier)[] stats)
    {
        var w = new PacketWriter(7 + (stats.Length * 13));

        w.WriteUInt8(0x11);
        w.WriteUInt8((byte)(0x0005 & 0xff));
        w.WriteUInt8((byte)(0x0005 >> 8));

        w.WriteUInt32((uint)stats.Length);

        foreach ((uint id, float baseValue, float modifier) in stats)
        {
            w.WriteUInt32(id);
            w.WriteUInt8(1);            // variabletype8: 1 = the pair below is two floats
            w.WriteSingle(baseValue);
            w.WriteSingle(modifier);
        }

        return w.ToArray();
    }

    /// <summary>
    /// <c>cCharacterPacketIdMovementVersion</c> (<c>0f 56</c>), 11 bytes — the reference's answer
    /// to <c>0f 57 RequestMovementVersion</c>, and the packet it also volunteers once per remote
    /// player right after that player's <c>d6 AddLightweightPc</c>.
    ///
    /// <code>
    ///   0f 56 | u64 characterId, little-endian | u8 version
    /// </code>
    /// <para>
    /// <b>Evidence, not analogy.</b> Five of these in <c>udp/1119</c>, all 11 bytes, all ending
    /// <c>07</c>, each carrying one of the five characterIds that also appear in the five
    /// <c>d6</c> spawns — e.g. <c>0f56 e707236ef782079b 07</c> beside
    /// <c>d6 e707236ef782079b 06fe0e…</c> for "Hiisow". There are ZERO <c>0f 57</c> requests in
    /// that capture, which is what identifies this as a proactive announce rather than a reply:
    /// a client that is told never has to ask. Round 6 left this unwritten on purpose because the
    /// layout was unevidenced; it is evidenced now.
    /// </para>
    /// <para>
    /// <b>⚠️ ONE byte of sub-opcode.</b> The <c>0x0f</c> Character family does NOT use the u16 LE
    /// sub-opcode its <c>0x09</c>/<c>0x11</c> neighbours do — settled in round 17 and recorded in
    /// <c>docs/ghidra-knowledge/01-protocol-opcode-authority.md</c>. The capture agrees
    /// arithmetically: 2 + 8 + 1 = 11, and a 2-byte sub would make it 12.
    /// </para>
    /// </summary>
    public static byte[] MovementVersion(ulong characterId, byte version)
    {
        var w = new PacketWriter(11);

        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x56);
        w.WriteUInt64(characterId);
        w.WriteUInt8(version);

        return w.ToArray();
    }
}

/// <summary>
/// Measured ground speed, grouped by the posture the client reported while it was moving.
///
/// <para>
/// <b>Why this exists.</b> A 2026-08-15 click-test reported that in-world movement "isn't how it
/// used to be on TS", and the session log could not settle it: the one number in it — the
/// aggregate <c>[SPEED]</c> median — read 5.26-5.55 u/s the whole run, which is the target. A
/// diff against the reference's live movement code (<c>classes/movementspeed.ts</c> and its
/// single 1087 send site, <c>zonepackethandlers.ts:2075</c>) then found the two servers doing
/// the SAME thing: one x14.0 packet, movementVersion 1, per zone session, after a 30-sample
/// settle, with every stance-reactive sender retired on 1087.
/// </para>
/// <para>
/// So the next report needs to distinguish a difference in FACT from a difference in FEEL, and
/// the aggregate median cannot: it blends run, walk, crouch and prone into one figure, and it is
/// posture that a player feels. If crouch and run come back as the same number, the postures are
/// genuinely inert on this client (which is what the reference expects — the posture path is
/// client-side, behind <c>StatId.SprintSpeedModifier</c> and the client's own input byte at
/// +0x8D0, and no ModifyMovementSpeed can reach it). If they differ here but not on TS, there is
/// a real defect to chase.
/// </para>
/// <para>
/// <b>VERDICT, 2026-08-15 — and it is why this instrument is now the whole of the movement
/// work.</b> All six of today's TS run logs were mined for a comparable figure. There is none:
/// <b>the reference server has never measured its own movement speed.</b> It has no meter, the
/// position packet's <c>horizontalSpeed</c> is decoded and never logged, and the "~5.6 u/s"
/// that appears in its output is a STATIC STRING in a <c>console.log</c> — byte-identical across
/// four runs on four different code states — not a reading. Its fair-play speed check computes a
/// number but only prints it when it kicks somebody, and nothing was kicked today.
/// </para>
/// <para>
/// What the logs DO settle is the wire, exactly: from run 141712 onward the TS server sends
/// <c>[MOVE] ModifyMovementSpeed #1 … speed=14 movementVersion=1 reason=base-fix
/// accumulatedClientMult=14</c> — one packet, and one suppressed <c>modifier-multiply</c> — which
/// is this server's behaviour field for field. (Earlier runs sent 80 and 8 packets in a session,
/// before the choke point existed; any speed anyone remembers from those is meaningless, because
/// the modifiers compound.) So the two servers do the same thing, and this census is the only
/// side of the comparison that has ever produced a number.
/// </para>
/// <para>
/// Instrumentation only. Nothing reads these numbers to make a decision, and adding a second
/// ModifyMovementSpeed in response to them is what law 6 forbids.
/// </para>
/// </summary>
internal sealed class PostureSpeedCensus
{
    private readonly Dictionary<string, (int Count, double Total, float Max)> _byPosture = [];

    /// <summary>
    /// Names the posture a sample was taken in, from the stance bitfield. Only the bits recovered
    /// from the client's own binary are used, and the order is a priority: airborne outranks
    /// everything, then PRONE outranks CROUCH outranks WALK, because the client can report more
    /// than one and the slowest wins.
    ///
    /// <para>
    /// <b>Airborne is separated, and that correction matters.</b> The first run of this census
    /// reported <c>run n=390 mean=4.68 max=45.12</c> — but 45 u/s is not running, it is falling,
    /// and every airborne sample was being counted as a run sample. That inflates the max into
    /// nonsense and drags the mean DOWN through the slow moments either side of a jump, so both
    /// halves of the headline figure were untrustworthy at once. Jumping (bit 4) and Falling
    /// (bit 5) now get their own bucket: still measured, still visible, never mixed in.
    /// </para>
    /// </summary>
    private static string PostureOf(int? stance) => stance switch
    {
        null => "unknown",
        { } value when (value & 0x00030) != 0 => "airborne",  // Jumping | Falling
        { } value when (value & 0x01000) != 0 => "prone",
        { } value when (value & 0x00002) != 0 => "crouch",
        { } value when (value & 0x04000) != 0 => "walk",
        _ => "run",
    };

    /// <summary>Feeds one MOVING sample. The speed must already have come out of
    /// <see cref="MovementSpeedMeter.Sample"/> — this deliberately does no measuring of its own,
    /// so the two can never disagree about what the speed was.</summary>
    public void Add(int? stance, float speed)
    {
        string posture = PostureOf(stance);
        _byPosture.TryGetValue(posture, out (int Count, double Total, float Max) current);

        _byPosture[posture] = (
            current.Count + 1,
            current.Total + speed,
            MathF.Max(current.Max, speed));
    }

    /// <summary>One line, ordered biggest sample count first so the postures actually used lead.
    /// Mean and max rather than a median: the point is the comparison BETWEEN postures, and a max
    /// is what catches a sprint that briefly worked.</summary>
    public string Summary() =>
        _byPosture.Count == 0
            ? "no moving samples yet"
            : string.Join("  ", _byPosture
                .OrderByDescending(entry => entry.Value.Count)
                .Select(entry =>
                    $"{entry.Key} n={entry.Value.Count} mean={entry.Value.Total / entry.Value.Count:0.00} "
                        + $"max={entry.Value.Max:0.00}"));

    public void Reset() => _byPosture.Clear();
}

/// <summary>
/// Derives world-units-per-second from the client's own position stream, so "movement is slow"
/// is a number rather than a feeling and so the multiplier above can be re-tuned in one run.
///
/// Timing comes from the update's <c>sequence</c> field — the client's own millisecond clock,
/// the reference's `sequenceTime` — NOT from server receive time, so the figure is independent
/// of our frame pacing and of network jitter.
///
/// Speed is measured on the XZ plane only. Y is up in Forgelight, and mixing it in makes falling
/// read as movement: the first second of any session used to show a "speed" of 20-22 u/s that
/// was purely the spawn drop. That drop is fixed now (see ZoneWorldTransfer.SpawnY), but the
/// same trap applies to every jump and every slope.
/// </summary>
internal sealed class MovementSpeedMeter
{
    /// <summary>Below this the character is standing still and the sample says nothing about
    /// top speed. Position is quantised to hundredths on the wire, so a genuinely stationary
    /// character reads as an exact 0.</summary>
    private const float MovingThreshold = 0.05f;

    /// <summary>A longer gap than this means samples were dropped, reordered, or straddle a
    /// world load. Distance over such a gap is meaningless, so the pair is discarded rather than
    /// averaged.</summary>
    private const float MaxSampleGapSeconds = 2f;

    /// <summary>How many moving samples the reported median is taken over. ~50 samples is a few
    /// seconds of walking — long enough to be stable, short enough to react to a change.</summary>
    private const int WindowSize = 50;

    private readonly List<float> _window = new(WindowSize);
    private bool _hasPrevious;
    private uint _lastSequence;
    private float _lastX;
    private float _lastZ;

    /// <summary>Moving samples seen since the last <see cref="Reset"/>. The median is not worth
    /// reading below a few dozen.</summary>
    public int MovingSamples { get; private set; }

    /// <summary>Called at the start of each zone session and across a world transfer — the
    /// client's sequence clock and the character both restart there.</summary>
    public void Reset()
    {
        _window.Clear();
        _hasPrevious = false;
        MovingSamples = 0;
    }

    /// <summary>
    /// Feeds one position sample. Returns the ground speed in u/s for this sample, or null when
    /// there is nothing to compare against, the character is stationary, or the pair is not
    /// usable.
    /// </summary>
    public float? Sample(uint sequence, float x, float z)
    {
        if (!_hasPrevious)
        {
            _hasPrevious = true;
            _lastSequence = sequence;
            _lastX = x;
            _lastZ = z;
            return null;
        }

        // Not monotonic means the clock restarted (a world load) — re-anchor, do not measure
        // across it. Unsigned subtraction would otherwise turn a restart into an enormous dt.
        if (sequence <= _lastSequence)
        {
            _lastSequence = sequence;
            _lastX = x;
            _lastZ = z;
            return null;
        }

        float seconds = (sequence - _lastSequence) / 1000f;

        _lastSequence = sequence;
        float dx = x - _lastX;
        float dz = z - _lastZ;
        _lastX = x;
        _lastZ = z;

        if (seconds <= 0f || seconds > MaxSampleGapSeconds)
        {
            return null;
        }

        float speed = MathF.Sqrt((dx * dx) + (dz * dz)) / seconds;
        if (speed < MovingThreshold)
        {
            return null;
        }

        MovingSamples++;
        _window.Add(speed);
        if (_window.Count > WindowSize)
        {
            _window.RemoveAt(0);
        }

        return speed;
    }

    /// <summary>
    /// Median ground speed over the recent window, or null before there is anything to report.
    ///
    /// The median, not the mean: the distribution is bimodal (walking and whatever the client
    /// does on slopes and stairs) and has a long tail from terrain snapping, so a mean drifts
    /// high on exactly the samples that are least representative.
    /// </summary>
    public float? Median()
    {
        if (_window.Count == 0)
        {
            return null;
        }

        float[] sorted = [.. _window];
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }
}

/// <summary>
/// <b>What SHAPE of movement packet a client actually sends</b> — a histogram of the 0x79 flags
/// word, and of which optional blocks were present, over a whole session.
///
/// <para>
/// <b>Why this exists.</b> Two questions about remote players could not be answered from any log
/// this server wrote, and both are about fields rather than delivery:
/// </para>
/// <list type="number">
/// <item><b>The restamp finding.</b> The two-client capture's forward lines read
///   <c>197 rotation restamp(s) — this sender is shipping zero quaternions</c> against 201 relayed
///   packets, for a REAL 1087 client. The handoff said a restamp on a real client's line is a
///   finding to report. It says nothing about WHY, because the count alone cannot distinguish
///   "the client sends an explicit (0,0,0,0)" from "the client simply does not set flag 0x200 on a
///   walking packet" — which are different facts with different fixes. The
///   <c>rot</c> column below separates them.</item>
/// <item><b>The gliding report.</b> A remote player translates but does not animate. Whether the
///   client is even being TOLD a speed is the first question, and <c>hSpeed</c> answers it: if the
///   walking packets carry no 0x010 block, the client has to derive motion from position deltas,
///   and then delivery TIMING is what drives the animation rather than any field.</item>
/// </list>
/// <para>
/// Instrumentation only, and bounded: a client emits a handful of distinct flag words for a whole
/// session, so the dictionary stays tiny. Nothing reads it to make a decision.
/// </para>
/// </summary>
internal sealed class MovementShapeCensus
{
    private readonly Dictionary<ushort, int> _byFlags = [];
    private int _samples;
    private int _withRotation;
    private int _withZeroRotation;
    private int _withHorizontalSpeed;

    /// <summary>The flag bits this census names, from the decoder's own field order
    /// (<c>FUN_140373bb0</c>) — see <c>ZoneVisibility.WriteFullState</c>.</summary>
    private const ushort FlagHorizontalSpeed = 0x010;
    private const ushort FlagRotation = 0x200;

    /// <summary>
    /// Feeds one inbound movement packet.
    /// </summary>
    /// <param name="flags">The packet's flags word.</param>
    /// <param name="rotationPresent">Whether a 0x200 block was actually decoded.</param>
    /// <param name="rotationZero">Whether that block was an all-zero quaternion.</param>
    public void Add(ushort flags, bool rotationPresent, bool rotationZero)
    {
        _samples++;
        _byFlags.TryGetValue(flags, out int count);
        _byFlags[flags] = count + 1;

        if ((flags & FlagHorizontalSpeed) != 0) { _withHorizontalSpeed++; }

        if (rotationPresent)
        {
            _withRotation++;
            if (rotationZero) { _withZeroRotation++; }
        }
    }

    /// <summary>
    /// One line: the three most common flag words with their share, then the block tallies that the
    /// two open questions turn on. Ordered by frequency so the shape a client SPENDS its session in
    /// leads, rather than the one-off 0x1fff it opens with.
    /// </summary>
    public string Summary()
    {
        if (_samples == 0)
        {
            return "no movement samples yet";
        }

        string shapes = string.Join(", ", _byFlags
            .OrderByDescending(entry => entry.Value)
            .Take(3)
            .Select(entry => $"0x{entry.Key:x3}×{entry.Value}"));

        return $"{_samples} sample(s), shapes [{shapes}]"
            + $"{(_byFlags.Count > 3 ? $" +{_byFlags.Count - 3} more" : "")}; "
            + $"rot present {_withRotation} (of which zero {_withZeroRotation}), "
            + $"absent {_samples - _withRotation}; hSpeed present {_withHorizontalSpeed}";
    }

    public void Reset()
    {
        _byFlags.Clear();
        _samples = 0;
        _withRotation = 0;
        _withZeroRotation = 0;
        _withHorizontalSpeed = 0;
    }
}
