using LoginServer.Soe;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Getting into, driving and getting out of a vehicle — the <c>0x71 Mount</c> and
/// <c>0x89 Vehicle</c> families, plus the two managed-object packets that make the client
/// believe it is allowed to steer.
///
/// <para>
/// <b>Where the bytes come from, and where they do not.</b> the captured reference server capture contains
/// <b>ZERO</b> <c>0x89</c> packets across all 15 sessions
/// (<c>out/wave20260820/entities_layouts.md §1.5</c>) — nobody in that recording ever got into
/// anything. So for this family the oracle is the TS 1087 port, RUN, not read: every packet below
/// is asserted byte-for-byte against <c>tools/tsoracle\vehicle-oracle.js</c>, which
/// packs the same object through the reference's own packer. <see cref="ZoneVehicleProbe"/> is
/// where that assertion lives. Two packets DO have capture bytes and they agree with the oracle:
/// <c>Mount.DismountResponse</c> (0x71 0x04, 24 B, 11/11 packets) and the position-update block in
/// the <c>0xd8</c> tail.
/// </para>
/// <para>
/// <b>The three laws this family cost the project to learn</b> (rounds 8-10 on the TS track,
/// click-proven on this exact 1087 client — HANDOFF 2026-08-14/15):
/// </para>
/// <list type="number">
/// <item><b>Any state sent to a 1087 vehicle before its full-data rebuild is WIPED.</b> The client
/// answers a mount by requesting <c>Character.FullCharacterDataRequest</c> for the vehicle and
/// rebuilding it lightweight-&gt;full; the rebuild discards the automount flag and the Occupy-fed
/// occupant state. Possession packets must be re-sent AFTER the rebuild
/// (<see cref="ResendMountPackets"/> from <see cref="OnVehicleFullDataRequest"/>).</item>
/// <item><b>The client's post-ready AutoMount ECHO is its mount-COMPLETION request.</b> Going
/// silent on it starves the client: <c>Vehicle.CurrentMoveMode</c> flapped 5↔1 at ~90/s and the
/// rider stayed invisible and unsteerable for a whole 72 s descent. Answer it with
/// <see cref="ResendMountPackets"/> and <c>includeAutoMount: false</c> — answering with another
/// AutoMount echo-loops.</item>
/// <item><b>Sub-opcodes in both families are ONE byte.</b> <c>71 02</c>, not <c>71 02 00</c>;
/// <c>89 01</c>, not <c>89 01 00</c>. Five mount attempts in 2026-08 failed on a well-formed,
/// correctly-addressed, completely misaligned packet. The capture confirms it directly for 0x71
/// (<c>71 04</c>, 24 B, 11/11) and the TS oracle confirms it for 0x89.</item>
/// </list>
/// </summary>
internal static class ZoneMount
{
    // ---- off-switches ---------------------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH 1 of 3.</b> False makes every entry point here a no-op that returns no
    /// packets, restoring the pre-wave server exactly: F on a car does nothing, the 0x71/0x89/0x91
    /// dispatch cases fall through, and no vehicle state is tracked. Default TRUE — this is the
    /// whole point of the wave.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH 2 of 3.</b> Start the engine when a driver takes seat 0. The reference does
    /// NOT do this unconditionally — <c>mountVehicle</c> has <c>checkEngineRequirements</c>
    /// commented out and only <c>changeSeat</c> starts an engine, gated on
    /// <c>hasRequiredComponents</c> (battery + sparkplugs + fuel, which this server has no
    /// inventory model for). Default TRUE because a car whose engine never starts cannot be
    /// driven and that is indistinguishable from a broken mount; flip it FALSE the moment vehicle
    /// parts exist.
    /// </summary>
    internal static readonly bool AutoStartEngine = true;

    /// <summary>
    /// <b>OFF-SWITCH 3 of 3.</b> Relay <c>PlayerUpdateManagedPosition</c> (0x91) to other viewers
    /// as <c>PlayerUpdatePosition</c> (0x79). False keeps the server's own position tracking but
    /// sends nothing on, so a driven car freezes for everybody else — which is exactly the
    /// pre-wave behaviour. Default TRUE.
    /// </summary>
    internal static readonly bool RelayVehicleMovement = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — a seated rider's OWN position
    /// stream is authoritative; the vehicle's managed position is only a floor for a rider who has
    /// never reported one.</b> False restores round 32, where every managed-position relay
    /// overwrote every occupant's position with the hull's.
    ///
    /// <para>
    /// The premise round 21 wrote here — "their own client sends no position while seated" —
    /// is refuted by the admin capture. Both seated players in it stream <c>0x79</c> flags
    /// <c>0x1201</c> at 45-47 Hz for the whole time they are aboard, and stop the moment they get
    /// out (the passenger's stream reverts to on-foot shapes at line 8893, 0.6 s after the reference's
    /// <c>7104</c>). The 0x1201 stream is the seated-rider fingerprint, not its absence.
    /// </para>
    /// </summary>
    internal static readonly bool SeatedRidersOwnPosition = true;

    /// <summary>
    /// How many of a seated rider's OWN position packets have to arrive before the vehicle
    /// ride-along stops overwriting them. Four — under 100 ms at the captured 45 Hz, and enough
    /// that one stray packet cannot hand a rider's position to their own client for good.
    /// </summary>
    internal const int SeatedOwnPositionThreshold = 4;

    /// <summary>
    /// <b>OFF-SWITCH 4 (round 23).</b> Write the occupant's display name into
    /// <c>identity.characterName</c> of every passenger entry, which is what the reference does at
    /// all four of its send sites. FALSE restores the round-22 all-empty identity and makes
    /// <c>--dump-vehicle</c>'s Owner/Occupy bytes reproduce the r21 oracle strings exactly.
    /// Default TRUE.
    /// </summary>
    internal static readonly bool PassengerNames = true;

    /// <summary>
    /// <b>OFF-SWITCH 5 (round 23), DEFAULT FALSE — the named escape hatch.</b> Also send
    /// <c>Vehicle.OwnerPassengerList</c> (0x891f) after every Occupy. The reference never sends
    /// it and the 1087 decompile note says it feeds the UI lists rather than the possession
    /// gate; the Ghidra KB's car-blocker entry names it alongside Occupy as a populator of the
    /// occupant state the client's exit predicate reads. FALSE unless the 0xdc occupant fix
    /// proves insufficient — see <see cref="OwnerPassengerList"/>.
    /// </summary>
    internal static readonly bool SendOwnerPassengerList = false;

    // ---- ROUND 25 (vehicle-oracle) — THE EXIT FIX ------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH (round 25), DEFAULT TRUE — this is the "cannot exit the car" fix.</b>
    /// Push the reference's post-rebuild re-feed at the END of every mount:
    /// <c>LightweightToFullVehicle</c> (0xdc, now carrying the rider in its passengers array)
    /// followed by <see cref="MountResyncBursts"/> more possession bursts.
    ///
    /// <para>
    /// <b>The reference session settles this by itself</b>
    /// (<c>out\refsessions\20260821-193623\packets.log</c>, 19:39:16). The server sent the mount
    /// burst three times, and the CLIENT's own <c>ClientMountLog.txt</c> — echoed back to the
    /// server as <c>ClientLog</c> packets, so it is in the same capture — says what changed
    /// between them:
    /// </para>
    /// <code>
    /// .442  s2c 0f3b/1139/a106/8901/7102/8902      burst 1
    /// .458  c2s "Mount, rider Hug …, rider state 0000000000000000"   x4   &lt;-- NULL
    /// .635  s2c dc8a LightweightToFullVehicle 1052 B                       &lt;-- the rebuild
    /// .637  s2c 0f3b/1139/a106/8901/7102/8902      burst 2
    /// .656  c2s "Mount, rider Hug …, rider state 00000000B30D22C0"         &lt;-- NON-NULL
    /// .657  s2c 0f3b/1139/a106/8901/7102/8902      burst 3
    /// 19:40:28.406 c2s "Dismount, rider Hug …, rider state B30D22C0"
    /// </code>
    /// <para>
    /// That "rider state" pointer is exactly what the exit key reads. Round 23's Ghidra pass
    /// named the chain: <c>FUN_1406d3b60</c> (the only referent of <c>"VehicleCannotExit"</c>)
    /// emits <c>Mount.DismountRequest 0x71 0x03</c> ONLY when <c>FUN_140922380</c> succeeds, and
    /// that predicate needs <c>FUN_141452810</c> (seat manager <c>+0x398</c> non-null) AND
    /// <c>FUN_141452840</c> (a non-null entry in the occupant array <c>+0x1b8</c>). A possession
    /// burst that lands on a vehicle the client has not (re)built leaves both empty.
    /// </para>
    /// <para>
    /// <b>Why the reference gets this for free and we did not.</b> There the vehicle is still a
    /// LIGHTWEIGHT npc when the mount runs, so the client asks for the rebuild itself
    /// (<c>Character.FullCharacterDataRequest</c> 0x0f45) and
    /// <see cref="OnVehicleFullDataRequest"/>'s equivalent re-feeds on top of it. Our world
    /// streamer sends <c>0xd8</c> AND <c>0xdc</c> together at spawn time, so by the time the
    /// player presses F the client already has the full vehicle, never asks, and the re-feed
    /// never fires. In the user's 19:24 session the last <c>0xdc</c> for that Offroader went out
    /// 65 log lines BEFORE the mount with an empty passenger list, only one burst followed, and
    /// the client raised <c>VehicleCannotExit</c> 13 times without ever sending <c>0x71 0x03</c>
    /// (the one <c>71 03 01</c> in that log is the shutdown teardown, right after the HUD windows
    /// close). So we push what the client would otherwise have asked for.
    /// </para>
    /// <para>
    /// FALSE restores round 24 exactly: one burst, no rebuild, and the exit key refused.
    /// </para>
    /// </summary>
    internal static readonly bool MountRebuildResync = true;

    /// <summary>
    /// How many possession bursts follow the pushed <c>0xdc</c>. The reference sent THREE in
    /// total (one at mount + two after the rebuild), so 2 reproduces its shape. Not a switch —
    /// <see cref="MountRebuildResync"/> is.
    /// </summary>
    internal const int MountResyncBursts = 2;

    /// <summary>
    /// <b>OFF-SWITCH (round 25), DEFAULT TRUE.</b> Emit the dismount burst in the reference's
    /// order — <c>Mount.DismountResponse</c>, <c>Vehicle.Engine</c> off, cleared
    /// <c>Vehicle.Occupy</c>, cleared <c>Vehicle.Owner</c> (<c>zoneserver.ts dismountVehicle</c>
    /// 8121-8224, and 17647-17649 of the reference session). Round 24 emitted
    /// <c>7104 / 8902 / 1139 / 891b / 8901</c>: the engine-off landed AFTER the Occupy that
    /// clears the client's possession state, and the managed-control release sat in the middle.
    /// FALSE restores that order byte for byte.
    /// </summary>
    internal static readonly bool ReferenceDismountOrder = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — the order and the content of what
    /// a VIEWER is told when somebody gets out of a car.</b> False restores round 32: the cleared
    /// <c>8901</c> and the <c>7104</c> go out from wherever in this method they happen to be
    /// built, and no viewer is told anything else at all.
    ///
    /// <para>
    /// <b>the reference implementation's whole exit burst, as an observer received it</b>
    /// (<c>packets_1119_53544.log:8763-8836</c>, the passenger "HI" leaving while the driver
    /// stayed aboard — 306 ms end to end):
    /// </para>
    /// <code>
    ///   8763  +37955  8901  Vehicle.Owner CLEARED     (the driver is STILL in the car)
    ///   8764  +37955  7104  Mount.DismountResponse    HI
    ///   8767  +37964  8704  Loadouts.SetLoadoutSlots  HI, 660 B
    ///   8778  +38005  8300  Weapon 15/04
    ///   8831  +38252  9503  UnsetCharacterEquipmentSlot  HI slot 7
    ///   8832  +38252  8300  Weapon 15/01, 98 B
    ///   8833  +38261  8704  Loadouts.SetLoadoutSlots  HI again, the SAME 660 B
    ///   8834  +38261  9502  SetCharacterEquipmentSlot HI slot 7, item 98
    ///   8835  +38261  8300  Weapon 15/04
    ///   8836  +38261  0f20  WeaponStance HI 1
    /// </code>
    /// <para>
    /// Two facts this settles. <b>(a) The cleared <c>8901</c> comes FIRST</b>, in the same
    /// millisecond as the <c>7104</c> and before it — and it is sent even though the vehicle
    /// still has an occupant, so it is "nobody is CLAIMING this vehicle", not "the vehicle is
    /// empty". <b>(b) A dismount re-dresses the rider TO VIEWERS</b>: the loadout twice, the hand
    /// slot unset and set again, and the stance re-asserted. This server re-asserted equipment to
    /// the RIDER (<c>ZoneCharacterEquipment.Reassert</c>) and told viewers nothing, which is why a
    /// player who got out of a car kept whatever pose and hand the viewer last saw.
    /// </para>
    /// <para>
    /// The three <c>8300</c> Weapon packets are deliberately NOT sent here: <c>0x83</c> /
    /// <c>RemoteWeapon.Reset</c> is r33-items' file this round
    /// (<c>ZoneCombatWeapons.RemoteWeaponReset</c>), and two branches writing the same opcode into
    /// one burst is the merge conflict this wave is meant to avoid. Named in the report as the
    /// one part of the reference's exit burst we still do not send.
    /// </para>
    /// </summary>
    internal static readonly bool ReferenceDismountViewerOrder = true;

    // ---- ROUND 24 (vehicle-entry) ----------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH 6 (round 24), DEFAULT TRUE.</b> Route <c>Command.InteractRequest</c> on a
    /// vehicle through <see cref="OnVehicleSelect"/> — the port of the reference's
    /// <c>Vehicle2016.OnPlayerSelect</c> (<c>entities/vehicle.ts:1209-1224</c>) — instead of
    /// calling <see cref="MountRequest"/> unconditionally.
    ///
    /// <para>
    /// The difference is one branch the reference has and round 23 did not:
    /// <c>if (client.vehicle.mountedVehicle) { server.dismountVehicle(client); return; }</c>.
    /// <b>Pressing the interact key while seated GETS YOU OUT.</b> That matters because round 23
    /// proved from the binary that the exit KEY's own path (<c>FUN_1406d3b60</c>) only emits
    /// <c>Mount.DismountRequest 0x71 0x03</c> after the client-side predicate
    /// <c>FUN_140922380</c> succeeds — and when that predicate refuses, the server never hears
    /// about the attempt at all (the round-22 census: one c2s <c>0x71</c> in a whole session, at
    /// shutdown, and ten <c>VehicleCannotExit</c> strings). <c>InteractRequest</c> is a different
    /// packet on a different code path with no such predicate, so this is a second exit route
    /// that the client's exit gate cannot veto.
    /// </para>
    /// <para>
    /// FALSE restores round 23 exactly: interact always mounts, and a seated player who presses
    /// it gets <see cref="ResendMountPackets"/> back.
    /// </para>
    /// </summary>
    internal static readonly bool VehicleSelectRoute = true;

    /// <summary>
    /// <b>OFF-SWITCH 7 (round 24), DEFAULT TRUE.</b> Treat the client's <c>Command.PlayerSelect</c>
    /// (<c>0x09 0x0015</c>) and <c>Command.InteractRequest</c> (<c>0x09 0x0007</c>) pair as ONE key
    /// press when they name the same vehicle inside <see cref="VehicleSelectDedupeMs"/>.
    ///
    /// <para>
    /// <b>This is a measured client behaviour, not a guess.</b> In the 18:05 session on 2026-08-21
    /// the real client emitted, for a single press on one ground item, first
    /// <c>0915000100000000000071642d0000000000a0</c> and then, 8 log lines later,
    /// <c>090700642d0000000000a0…</c> — the same guid twice, two different subs. The click-log
    /// report counted the consequence on the loot side: "already claimed by another player" on the
    /// picker's OWN second request, 5 times out of 7. On a vehicle the same pair would mount and
    /// then immediately re-evaluate, and with <see cref="VehicleSelectRoute"/> on it would dismount
    /// you the instant you got in (or get back in the instant you got out).
    /// </para>
    /// <para>FALSE: every packet is acted on separately, which is round 23's behaviour.</para>
    /// </summary>
    internal static readonly bool VehicleSelectDedupe = true;

    /// <summary>How long one key press is allowed to take to arrive twice. The 18:05 pair was
    /// inside one 1 Hz stream sweep; 600 ms is generous and still far below any human double-tap
    /// that means "get in, then get out".</summary>
    internal const int VehicleSelectDedupeMs = 600;

    // ---- ROUND 27 (vehicle-exit) — THE EXIT THAT IS INSTANTLY UNDONE ------------------------

    /// <summary>
    /// <b>OFF-SWITCH (round 27), DEFAULT TRUE — "the exit key does nothing".</b> After a player
    /// leaves a vehicle, refuse to put them back into THAT vehicle through the interact/select
    /// routes while they are still standing in it.
    ///
    /// <para>
    /// <b>Measured, 21:21 session.</b> Three exits, three instant re-entries
    /// (<c>out\wave20260821-r26\click-log-report.md</c> §6). The client's own
    /// <c>ClientMountLog.txt</c> and our log, side by side:
    /// </para>
    /// <code>
    /// 21:31:47  c2s 71 03 00            -> [MOUNT] left vehicle 0xd000000000000002   RemoveRider
    ///           c2s 09 2d 00 …          -> [VEHENTRY] InteractionString … ENTER_VEHICLE
    ///           c2s 09 15 00 … 0xd0…02  -> [VEHENTRY] PlayerSelect — mounting
    /// 21:31:48  client: "Mount … OffRoader"                                   back in, 1.66 s later
    /// 21:31:49  RemoveRider  ->  21:31:53  Mount                              again, ~4 s later
    /// </code>
    /// <para>
    /// From the driver's seat that is indistinguishable from "the exit key does nothing".
    /// <see cref="VehicleSelectDedupe"/> cannot catch it: it is stamped only by the select routes,
    /// never by <see cref="Dismount"/>, and 1.66 s is past its 600 ms window anyway.
    /// </para>
    /// <para>
    /// <b>The cause is geometric, not temporal.</b> The client picks its own exit point
    /// (<c>FUN_140922380</c> is literally the exit-point search) and on this map it puts the player
    /// down INSIDE the car's interact radius, so the very next <c>Command.InteractionString</c> is
    /// answered <c>ENTER_VEHICLE</c> and the very next F press re-mounts. A fixed timer therefore
    /// cannot be the whole rule — the second re-entry was four seconds later. So the grace holds
    /// <b>until the player has actually stepped away</b> (<see cref="PostDismountGraceRadius"/>),
    /// with a short unconditional floor for the same-press pair
    /// (<see cref="PostDismountGraceMs"/>) and a hard cap so no state can stick
    /// (<see cref="PostDismountGraceMaxMs"/>).
    /// </para>
    /// <para>
    /// The reference has no equivalent because its player never pressed F while standing in the
    /// door — its whole session is one clean mount/dismount cycle with a single
    /// <c>DismountResponse</c>. What it DOES have is the same bookkeeping under a different name:
    /// <c>character.vehicleExitDate</c> (<c>entities/character.ts:200</c>), stamped in
    /// <c>dismountVehicle</c> (<c>zoneserver.ts:8141</c>) and read as
    /// <c>vehicleExitDate + 3000 &gt; now</c> to suppress collision damage
    /// (<c>zonepackethandlers.ts:978</c>). Same field, same 3 s order of magnitude, different
    /// consumer — that gate is combat's, and is named in the report as not-ours.
    /// </para>
    /// <para>FALSE: round 26 exactly — every post-exit select re-mounts.</para>
    /// </summary>
    internal static readonly bool PostDismountGrace = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 27), DEFAULT TRUE — the empty parachute harness.</b> Re-assert the
    /// rider's equipment at the END of a mount burst, exactly as <see cref="Dismount"/> has done
    /// since round 23.
    ///
    /// <para>
    /// The parachute body rendered in the 20:55 session and was absent from 21:01 onward. Both
    /// server logs survive and the descent windows differ by one thing: the good one carried two
    /// full <c>0x9501 SetCharacterEquipment</c> re-dresses between the mount and the landing, the
    /// broken one carried none. They were not deliberate — an unrelated <c>SetLoadoutSlots</c>
    /// re-assert happened to be forced, and round 26 correctly stopped forcing it. What that
    /// accident had been covering up is that <b>this client drops the character's attachments
    /// when it reparents them into a vehicle seat, and nothing on the mount side ever put them
    /// back.</b> The dismount side has had that packet since round 23 ("THE 17 SECONDS WITH NO
    /// BODY"); the mount side never did.
    /// </para>
    /// <para>
    /// Sent LAST in the burst, which is law 3 — the visual writer goes after the possession
    /// packets, not before them. Change-checked like every other re-assert, except that
    /// <c>"mount"</c> is in <c>ZoneCharacterEquipment.ForcedReassertReasons</c> for the same
    /// reason <c>"dismount"</c> is: it fires at most once per mount and the outfit legitimately
    /// has not changed, so a change check would send nothing and reproduce the bug.
    /// </para>
    /// <para>FALSE: round 26 exactly — a rider with no mesh under the canopy.</para>
    /// </summary>
    internal static readonly bool ReassertEquipmentOnMount = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 34), DEFAULT TRUE — "I got out and couldn't get in again."</b>
    ///
    /// <para>
    /// Round 27's post-dismount grace holds until the player has stepped
    /// <see cref="PostDismountGraceRadius"/> = 4 m away from the car, with a 1,500 ms floor and a
    /// 15 s cap. <b>The 18:55 click session proves that rule locks the player out of their own
    /// car</b>: the client's exit point puts them 1.4-3.0 m from the door and they have no reason
    /// to walk away, so every press is refused. Seven presses over 4.6 s, all refused, all logged
    /// (<c>click-1855\server.log.utf8.txt</c> L9617-L9890) — while the recording at 18:59:45 shows
    /// the <c>[F] Enter Vehicle</c> prompt lit on screen the whole time:
    /// </para>
    /// <code>
    /// L9617  PlayerSelect REFUSED — they left this vehicle 1031 ms ago (floor 1500 ms)
    /// L9648  PlayerSelect REFUSED — … 1531 ms ago and are still 2.5 m from it (radius 4.0 m)
    /// L9694  … 2187 ms ago and are still 1.4 m from it
    /// L9757  … 3296 ms ago and are still 2.4 m from it
    /// L9829  … 4468 ms ago and are still 3.0 m from it
    /// L9887  … 5609 ms ago and are still 1.8 m from it        (the player gives up)
    /// </code>
    /// <para>
    /// The geometric half was always the invention: the reference has no re-entry gate at all
    /// (<c>Vehicle2016.OnPlayerSelect</c> mounts unconditionally; <c>vehicleExitDate</c> is read
    /// only by collision damage), and the ONE thing the grace has to stop — the single F press
    /// that emits <c>71 03 DismountRequest</c> and the <c>09 2d</c>/<c>09 15</c> interact pair
    /// together — is a same-millisecond event. This session measured that pair at <b>0 ms</b>
    /// apart at the mount (L8628/L8663: "the SAME key press as 0 ms ago"), and its exit press
    /// emitted <c>71 03</c> alone with the next select a full second later.
    /// </para>
    /// <para>
    /// TRUE: the grace is the unconditional floor and nothing else, and the floor is
    /// <see cref="PostDismountGraceSamePressMs"/> = the measured one-press window, not 1,500 ms.
    /// Standing distance stops mattering, so getting straight back in works. The round-26 bug it
    /// was written for is still covered twice over — by this floor and by
    /// <see cref="VehicleSelectDedupe"/>, which <see cref="StampExit"/> already stamps with the
    /// exit press.
    /// </para>
    /// <para>FALSE: round 27-33 exactly — 1,500 ms floor, 4 m step-away, 15 s cap.</para>
    /// </summary>
    internal static readonly bool VehicleReentryFix = true;

    /// <summary>ROUND 34 — the whole grace under <see cref="VehicleReentryFix"/>: long enough to
    /// swallow the one-press <c>DismountRequest</c> + <c>InteractionString</c> + <c>PlayerSelect</c>
    /// burst (measured 0 ms apart), short enough that a deliberate second press gets in. Same value
    /// as <see cref="VehicleSelectDedupeMs"/>, which is the same measurement.</summary>
    internal const int PostDismountGraceSamePressMs = 600;

    /// <summary>The unconditional floor: for this long after a dismount the same vehicle cannot be
    /// re-entered by select at all, wherever the player is standing. Covers the one-press
    /// <c>DismountRequest</c> + <c>InteractionString</c> + <c>PlayerSelect</c> burst even if a
    /// position update has not arrived yet.
    /// <para>ROUND 34: superseded by <see cref="PostDismountGraceSamePressMs"/> while
    /// <see cref="VehicleReentryFix"/> is on — see that switch for why 1,500 ms was too long.</para>
    /// </summary>
    internal const int PostDismountGraceMs = 1_500;

    /// <summary>How far the player must get from the vehicle they just left before F on it means
    /// "get in" again. 4 m is just outside the vehicle interact reach the prompt is answered on,
    /// so stepping out of the door clears it and standing in it does not.</summary>
    internal const float PostDismountGraceRadius = 4.0f;

    /// <summary>Hard cap, so a session whose position stops updating cannot be locked out of a car
    /// forever. Fifteen seconds is far longer than any measured re-entry (1.66 s, ~4 s) and far
    /// shorter than a player walking back to a car they parked.</summary>
    internal const int PostDismountGraceMaxMs = 15_000;

    /// <summary>
    /// <b>OFF-SWITCH 8 (round 24), DEFAULT TRUE.</b> Refuse to dismount a player from a PARACHUTE
    /// through the interact key.
    ///
    /// <para>
    /// A deliberate divergence from the reference, which has no such guard because a chute is not
    /// an interactable entity there. Here it is a registry vehicle like any other, and
    /// <see cref="OnVehicleSelect"/>'s dismount branch keys on "mounted in anything" — so without
    /// this a player who pressed interact at 1,400 m would be cut loose from the canopy.
    /// </para>
    /// </summary>
    internal static readonly bool NeverInteractOutOfParachute = true;

    /// <summary>
    /// <b>OFF-SWITCH 9 (round 24), DEFAULT TRUE.</b> Answer the client's own
    /// <c>Mount.MountRequest</c> (<c>0x71 0x01</c>) instead of logging it as unhandled.
    ///
    /// <para>
    /// <b>The reference cannot help here and says so:</b> its packet table has
    /// <c>["Mount.MountRequest", 0x7101, {}]</c> — registered with an EMPTY schema, never parsed,
    /// never handled. Its whole entry path is <c>Command.InteractRequest</c>. So round 21's F-key
    /// mount worked and this packet was never missed.
    /// </para>
    /// <para>
    /// The 1087 client emits it anyway, on two paths the round-24 Ghidra pass named: the
    /// mouse-CLICK decider (<c>FUN_1403d2040</c> → <c>FUN_1404a6120</c> → the deferred request
    /// object at <c>client+0x96980</c>, <c>FUN_1404a5f50</c>) and the spawn-ready automount
    /// (<c>FUN_14051e910</c>). Both end in the writer <c>FUN_140467c10</c>, which lays out
    /// <c>{0x71, 0x01, u64 targetGuid, u32 seat, u8 0, u8 flag}</c> and sends it through
    /// <c>FUN_140361880</c> — the structural twin of the <c>0x71 0x03</c> dismount that
    /// <c>FUN_1406d3b60</c> writes. That matters because the 18:05 recording shows a MOUSE CURSOR
    /// in the world, and the click route is the one a player with a cursor will take.
    /// </para>
    /// <para>
    /// FALSE restores round 23: <c>[MOUNT] … Mount sub=0x01 — no handler, ignored</c>.
    /// </para>
    /// </summary>
    internal static readonly bool HandleClientMountRequest = true;

    /// <summary><c>MountBasePacket::cMountRequest</c> — sub verified twice, in
    /// <c>registrations.json</c> and in the writer <c>FUN_140467c10</c>.</summary>
    internal const byte MountRequestSub = 0x01;

    /// <summary>Fires once per process with the first real <c>0x71 0x01</c>'s hex. The wire layout
    /// below is read off the client's REQUEST-OBJECT field order, which is strong evidence for the
    /// order and weaker evidence for the widths; one logged packet from a real session settles
    /// it, and until one exists this disclosure is the honest form of the claim.</summary>
    private static readonly OneTimeNotice MountRequestNotice =
        new("first c2s Mount.MountRequest (0x71 0x01)");

    // ---- opcodes ---------------------------------------------------------------------------

    /// <summary><c>cPacketIdMountBase</c>, confirmed in the client's registration table.</summary>
    internal const byte MountBase = 0x71;

    private const byte MountResponseSub = 0x02;
    internal const byte DismountRequestSub = 0x03;
    private const byte DismountResponseSub = 0x04;
    internal const byte SeatChangeRequestSub = 0x0a;
    private const byte SeatChangeResponseSub = 0x0b;

    /// <summary><c>cPacketIdVehicleBase</c>. ZERO packets in the capture — see the class remarks.</summary>
    internal const byte VehicleBase = 0x89;

    private const byte VehicleOwnerSub = 0x01;
    private const byte VehicleOccupySub = 0x02;
    internal const byte VehicleStateDataSub = 0x03;
    internal const byte VehicleDismissSub = 0x18;
    internal const byte VehicleAutoMountSub = 0x19;
    private const byte VehicleOwnerPassengerListSub = 0x1f;
    private const byte VehicleEngineSub = 0x1b;
    internal const byte VehicleAccessTypeSub = 0x1c;
    internal const byte VehicleCurrentMoveModeSub = 0x27;

    private const byte CharacterBase = 0x0f;

    /// <summary>
    /// <c>Character.ManagedObject</c> is <c>0x0f3b</c> — and <c>0x0f</c> is a <b>u8</b> sub-opcode
    /// family (law 2), so the header is TWO bytes.
    ///
    /// <para>
    /// ⚠️ This is a fix, not a restatement. The previous writer emitted <c>0f 3b 00</c> and every
    /// field after it landed one byte late — the same class of defect that broke MountResponse in
    /// 2026-08 and Character.RemovePlayer before that. Two independent authorities agree on 26
    /// bytes: the capture's own <c>0x0f</c> traffic (<c>0f 45 &lt;u64&gt;</c> arrives as TEN bytes,
    /// <c>0f 56 | u64 | u8</c> as ELEVEN) and the TS 1087 packer, which emits
    /// <c>0f3b</c> + three u64s = 26 B (<c>tools/tsoracle/vehicle-oracle.js</c>, label
    /// <c>ManagedObject</c>).
    /// </para>
    /// </summary>
    private const byte CharacterManagedObjectSub = 0x3b;

    private const byte ClientUpdateBase = 0x11;

    /// <summary>
    /// <c>ClientUpdate.ManagedObjectResponseControl</c>. THREE-byte header (<c>0x11</c> takes u16
    /// LE subs, law 2), and 0x0039 is the value from the client's own registration table.
    ///
    /// <para>
    /// The old ⚠️ note here said the reference was one high at 0x3a. It no longer is: the TS 1087
    /// port declares <c>0x113900</c> and <c>ManagedObjectReleaseControl</c> at <c>0x113a00</c>
    /// (<c>ClientProtocol_1087/clientUpdate.ts:323-334</c>), matching the registration table. Both
    /// authorities now agree, and the oracle packs <c>1139 00</c> + bool + u64 = 12 B.
    /// </para>
    /// </summary>
    private const ushort ManagedObjectResponseControlSub = 0x0039;

    // ---- public API used by the rest of the server ------------------------------------------

    /// <summary>
    /// <b>THE MATCH-FLOW ENTRY POINT.</b> Spawns a parachute under the player and starts the
    /// mount handshake that ends with them hanging from it.
    ///
    /// <para>
    /// Port of <c>zoneserver.ts deployParachute</c> (12624-12722). Returns the packets to send the
    /// dropping client, in order: <c>AddLightweightVehicle</c> for the chute, then
    /// <c>Vehicle.AutoMount</c>. The AutoMount is <b>not</b> a command — it is the provocation. The
    /// client answers with its OWN AutoMount naming the chute guid, which arrives at
    /// <see cref="OnAutoMount"/> and runs the real mount.
    /// </para>
    /// <para>
    /// The reference delays the AutoMount by 500 ms after the lightweight so the entity exists
    /// client-side first. This server has no per-session timer service in the packet path, so
    /// both go out in one burst on the SAME reliable stream — ordering is guaranteed by the
    /// transport, which is what the 500 ms was actually buying. If the click test shows the chute
    /// spawning but never mounting, re-introducing a real delay is the first thing to try.
    /// </para>
    /// <para>
    /// <b>Usage from ZoneMatch:</b>
    /// <code>
    /// List&lt;byte[]&gt; drop = ZoneMount.DeployParachute(session, x, y, z);
    /// // ... append to whatever the drop burst already sends
    /// </code>
    /// Call it once per player at drop time. <see cref="DismountedFromParachute"/> tells the match
    /// manager when they have landed.
    /// </para>
    /// </summary>
    /// <param name="session">The dropping player.</param>
    /// <param name="x">Drop position; pass the player's own position.</param>
    /// <param name="y">Height. The capture's airborne chute sat at y = 1499.67, one frame under
    /// the drop plane at 1500.</param>
    /// <param name="z">Drop position.</param>
    /// <returns>The packets to send that client, or empty when <see cref="Enabled"/> is false.</returns>
    public static List<byte[]> DeployParachute(ZoneSession session, float x, float y, float z)
    {
        if (!Enabled) { return []; }

        VehicleInstance chute = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdParachute, x, y, z);

        session.ParachuteGuid = chute.CharacterId;

        Console.WriteLine(
            $"[MOUNT] {session.Remote} parachute deployed 0x{chute.CharacterId:x16} "
                + $"transient={chute.TransientId} model={chute.ModelId} at ({x:0.00}, {y:0.00}, {z:0.00})");

        return
        [
            ZoneVehicles.Lightweight(chute),
            ZoneVehicles.FullVehicle(chute),
            AutoMount(chute.CharacterId),
        ];
    }

    /// <summary>
    /// True once this session's parachute has been dismounted — the landing signal the match
    /// manager needs. Also false for a session that never had one.
    /// </summary>
    /// <summary>
    /// ROUND 24 off-switch. <c>true</c> = a landed parachute is removed from every client that
    /// has it, not just from the server's registry.
    ///
    /// <para>
    /// <c>false</c> restores the round-23 behaviour exactly: the chute is forgotten server-side
    /// and left standing on the client forever. See the dismount branch in
    /// <see cref="DismountRequest"/> for the client log lines that date the
    /// <c>QueueCompositeEffectAtLocation … Id #0</c> flood to that leak.
    /// </para>
    /// </summary>
    internal const bool DespawnLandedParachute = true;

    public static bool DismountedFromParachute(ZoneSession session) =>
        session.ParachuteGuid != 0 && session.MountedVehicle == 0;

    // ============================================================================================
    // ROUND 24 — THE ENTRY/EXIT SELECT. One key press, one decision.
    // ============================================================================================

    /// <summary>Last vehicle each character selected, and when, for <see cref="VehicleSelectDedupe"/>.
    /// Keyed by characterId; <c>Environment.TickCount64</c> is monotonic, so this cannot become a
    /// midnight-UTC time bomb the way a wall clock did in the round-23 queue self-test.</summary>
    private static readonly Dictionary<ulong, (ulong Guid, long Tick)> LastSelect = [];

    private static readonly Lock SelectGate = new();

    /// <summary>ROUND 27 — the vehicle each character last got OUT of, and when. The reference's
    /// <c>character.vehicleExitDate</c> (<c>entities/character.ts:200</c>), with the guid kept
    /// too so leaving one car cannot lock a player out of the one parked next to it. Shares
    /// <see cref="SelectGate"/>; <c>Environment.TickCount64</c> is monotonic, so this cannot
    /// become the midnight-UTC time bomb a wall clock was in round 23.</summary>
    private static readonly Dictionary<ulong, (ulong Guid, long Tick)> LastExit = [];

    /// <summary>Every guid space a vehicle can live in on this server: the two hardcoded
    /// <see cref="ZoneVehicles"/> cars (0x6…), anything already in the runtime registry
    /// (<c>/spawncar</c> 0xd…, adopted world cars), and world-placed cars that have never been
    /// touched (0xc…, still only a <see cref="WorldEntity"/>).</summary>
    public static bool IsVehicleGuid(ulong guid) =>
        ZoneVehicles.IsVehicle(guid)
        || ZoneVehicleRegistry.TryGet(guid, out _)
        || (ZoneWorldObjects.TryGet(guid, out WorldEntity world)
            && world.Kind == WorldEntityKind.Vehicle);

    /// <summary>
    /// The dispatcher hook: if <paramref name="guid"/> names a vehicle, decide what this press
    /// means and answer it; otherwise say so and let the caller carry on. One call, so the
    /// interaction sites in other agents' files stay one line each.
    /// </summary>
    public static bool TryVehicleSelect(
        ZoneSession session, ulong guid, string source, out List<byte[]> packets)
    {
        if (!Enabled || !IsVehicleGuid(guid))
        {
            packets = [];
            return false;
        }

        packets = OnVehicleSelect(session, guid, source);
        return true;
    }

    /// <summary>
    /// <b>The interact key on a vehicle.</b> Port of the reference's
    /// <c>Vehicle2016.OnPlayerSelect</c> (<c>entities/vehicle.ts:1209-1224</c>), which its
    /// <c>CommandInteractRequest</c> handler calls (<c>zonepackethandlers.ts:1736</c>) — the name
    /// is misleading: the reference's <c>Command.PlayerSelect</c> handler is a bare
    /// <c>debug()</c> and does nothing at all.
    ///
    /// <code>
    /// OnPlayerSelect(server, client) {
    ///   if (client.vehicle.mountedVehicle) { server.dismountVehicle(client); return; }
    ///   if (this.isFlipped()) { this.flipVehicle(server); return; }
    ///   server.mountVehicle(client, this.characterId);
    /// }
    /// </code>
    ///
    /// <para>
    /// Round 23 shipped only the third line. The first is the one that matters here: it is an
    /// EXIT that does not go through the client's own exit predicate. <c>FUN_1406d3b60</c> (the
    /// exit key) only ever emits <c>0x71 0x03</c> after <c>FUN_140922380</c> returns true, so a
    /// client whose occupant state is wrong refuses locally and the server never learns the player
    /// tried — the round-22 session had exactly one c2s <c>0x71</c>, at shutdown, alongside ten
    /// <c>VehicleCannotExit</c> strings. <c>InteractRequest</c> reaches us unconditionally.
    /// </para>
    /// <para>
    /// <c>isFlipped</c>/<c>flipVehicle</c> are NOT ported: this server has no vehicle orientation
    /// model, so there is nothing honest to test. A flipped car will simply be mounted, which is
    /// what round 23 did with every car.
    /// </para>
    /// </summary>
    public static List<byte[]> OnVehicleSelect(ZoneSession session, ulong guid, string source)
    {
        if (!Enabled) { return []; }

        if (!VehicleSelectRoute)
        {
            // Round-23 behaviour, exactly: interact always means "get in".
            return MountRequest(session, guid);
        }

        ulong rider = session.Character.CharacterId;

        // ROUND 27 — the exit that is instantly undone. Checked BEFORE the dedupe stamp so a
        // refused press does not also become "the same press" for the next one. Only the mount
        // direction is gated: a player who is somehow still seated must always be able to get out.
        if (session.MountedVehicle == 0
            && InPostDismountGrace(session, guid, out string graceReason))
        {
            Console.WriteLine(
                $"[VEHENTRY] {session.Remote} {source} on 0x{guid:x16} REFUSED — {graceReason}. "
                    + "One F press emits DismountRequest AND the interact pair, and the client "
                    + "puts the player down inside the car's own interact radius, so without this "
                    + "the exit is undone by its own key press (ZoneMount.PostDismountGrace)");
            return [];
        }

        // One press, two packets. See VehicleSelectDedupe — this is a measured client behaviour.
        if (VehicleSelectDedupe)
        {
            long now = Environment.TickCount64;
            lock (SelectGate)
            {
                if (LastSelect.TryGetValue(rider, out (ulong Guid, long Tick) last)
                    && last.Guid == guid
                    && now - last.Tick < VehicleSelectDedupeMs)
                {
                    Console.WriteLine(
                        $"[VEHENTRY] {session.Remote} {source} on 0x{guid:x16} is the SAME key "
                            + $"press as {now - last.Tick} ms ago — one press, one action; ignored");
                    return [];
                }

                LastSelect[rider] = (guid, now);
            }
        }

        // Branch 1 of the reference's three: already aboard something -> get out.
        if (session.MountedVehicle != 0)
        {
            bool parachute = ZoneVehicleRegistry.TryGet(session.MountedVehicle, out VehicleInstance held)
                && held.IsParachute;

            if (parachute && NeverInteractOutOfParachute)
            {
                Console.WriteLine(
                    $"[VEHENTRY] {session.Remote} {source} on 0x{guid:x16} while under the "
                        + "PARACHUTE — refused (ZoneMount.NeverInteractOutOfParachute); the chute "
                        + "is released by landing, not by the interact key");
                return [];
            }

            Console.WriteLine(
                $"[VEHENTRY] {session.Remote} {source} on 0x{guid:x16} while seated in "
                    + $"0x{session.MountedVehicle:x16} — DISMOUNTING (reference "
                    + "Vehicle2016.OnPlayerSelect branch 1; this exit does not go through the "
                    + "client's own VehicleCannotExit predicate)");

            return Dismount(session);
        }

        Console.WriteLine(
            $"[VEHENTRY] {session.Remote} {source} on 0x{guid:x16} — mounting");

        return MountRequest(session, guid);
    }

    /// <summary>
    /// ROUND 27 — is this session still standing in the vehicle it just got out of?
    ///
    /// <para>
    /// TRUE while EITHER the unconditional floor has not elapsed
    /// (<see cref="PostDismountGraceMs"/>, which collapses the one-press
    /// <c>DismountRequest</c> + <c>InteractionString</c> + <c>PlayerSelect</c> burst even before a
    /// position update arrives) OR the player is still inside
    /// <see cref="PostDismountGraceRadius"/> of that vehicle and the hard cap
    /// (<see cref="PostDismountGraceMaxMs"/>) has not run out.
    /// </para>
    /// <para>
    /// Only ever true for the ONE guid the player last left, so a car parked next to it is
    /// unaffected, and the entry is dropped the moment it stops being relevant so the dictionary
    /// cannot grow.
    /// </para>
    /// </summary>
    private static bool InPostDismountGrace(ZoneSession session, ulong guid, out string reason)
    {
        reason = string.Empty;

        if (!PostDismountGrace) { return false; }

        ulong rider = session.Character.CharacterId;
        long now = Environment.TickCount64;
        long age;

        lock (SelectGate)
        {
            if (!LastExit.TryGetValue(rider, out (ulong Guid, long Tick) exit)) { return false; }

            age = now - exit.Tick;

            if (age >= PostDismountGraceMaxMs)
            {
                LastExit.Remove(rider);
                return false;
            }

            if (exit.Guid != guid) { return false; }
        }

        // ROUND 34 (VehicleReentryFix): floor only, and a short one. Everything below this block
        // is the round-27 "step 4 m away first" rule that the 18:55 click session proved is a
        // lockout — see the switch.
        if (VehicleReentryFix)
        {
            if (age < PostDismountGraceSamePressMs)
            {
                reason = $"they left this vehicle {age} ms ago — that is the same F press "
                    + $"(one-press window {PostDismountGraceSamePressMs} ms, "
                    + "ZoneMount.VehicleReentryFix)";
                return true;
            }

            lock (SelectGate) { LastExit.Remove(rider); }
            return false;
        }

        if (age < PostDismountGraceMs)
        {
            reason = $"they left this vehicle {age} ms ago (floor {PostDismountGraceMs} ms)";
            return true;
        }

        // Past the floor: the grace now depends only on whether they have stepped away.
        if (!session.HasPlayerPosition) { return false; }

        float distance = DistanceTo(session, guid);

        if (distance < 0f) { return false; }

        if (distance <= PostDismountGraceRadius)
        {
            reason = $"they left this vehicle {age} ms ago and are still {distance:0.0} m from it "
                + $"(radius {PostDismountGraceRadius:0.0} m) — step away first";
            return true;
        }

        lock (SelectGate) { LastExit.Remove(rider); }
        return false;
    }

    /// <summary>Metres from the session's last reported position to a vehicle, in the XZ plane, or
    /// -1 when the vehicle's position is not knowable. Horizontal only: standing on a car's roof
    /// is standing in it as far as the interact prompt is concerned.</summary>
    private static float DistanceTo(ZoneSession session, ulong guid)
    {
        float vx;
        float vz;

        if (ZoneVehicleRegistry.TryGet(guid, out VehicleInstance vehicle))
        {
            vx = vehicle.X;
            vz = vehicle.Z;
        }
        else if (ZoneWorldObjects.TryGet(guid, out WorldEntity world)
            && world.Kind == WorldEntityKind.Vehicle)
        {
            vx = world.X;
            vz = world.Z;
        }
        else
        {
            return -1f;
        }

        float dx = session.PlayerX - vx;
        float dz = session.PlayerZ - vz;
        return MathF.Sqrt((dx * dx) + (dz * dz));
    }

    /// <summary>ROUND 27 — stamped by <see cref="Dismount"/>: the reference's
    /// <c>vehicleExitDate</c> (<c>entities/character.ts:200</c>, stamped at
    /// <c>zoneserver.ts:8141</c>) with the guid kept alongside it.</summary>
    private static void StampExit(ulong characterId, ulong vehicleGuid)
    {
        if (!PostDismountGrace) { return; }

        long now = Environment.TickCount64;

        lock (SelectGate)
        {
            LastExit[characterId] = (vehicleGuid, now);

            // The press that got them out must not also count as "the same press" that gets them
            // back in — stamp the select clock too, so both gates agree about this key press.
            LastSelect[characterId] = (vehicleGuid, now);
        }
    }

    /// <summary>Forgets a session's last selection. Called when a session ends so a reconnecting
    /// character cannot inherit a 600 ms suppression from the previous one.</summary>
    public static void ForgetSelect(ulong characterId)
    {
        lock (SelectGate)
        {
            LastSelect.Remove(characterId);
            LastExit.Remove(characterId);
        }
    }

    /// <summary>
    /// <b>F on a car.</b> Seats the player in <paramref name="vehicleGuid"/>, choosing the first
    /// free seat — driver if it is free, otherwise a passenger seat. Port of
    /// <c>zoneserver.ts mountVehicle</c> (7849-7970).
    ///
    /// <para>
    /// The burst, in the reference's exact order, and every step load-bearing:
    /// </para>
    /// <list type="number">
    /// <item><c>Character.ManagedObject</c> + <c>ClientUpdate.ManagedObjectResponseControl</c> —
    /// hand the entity's simulation to this client. <b>Driver only.</b> A client that does not
    /// manage the object has no reason to act on being seated in it, and this is the step three
    /// earlier attempts were missing while Owner/MountResponse/Occupy all went out correctly.</item>
    /// <item><c>Vehicle.Owner</c> — driver only; names the owner and lists the driver as a
    /// passenger with <c>unknownByte1 = 1</c>.</item>
    /// <item><c>Mount.MountResponse</c> — the seating itself, broadcast to every viewer of the
    /// vehicle so other players see somebody get in.</item>
    /// <item><c>Vehicle.Occupy</c> — feeds the client's possession GATE. Ghidra-proven
    /// (<c>out/occupy_0x8902_parser_consumer.c</c>): needs the rider in <c>passengers</c> WITH the
    /// seat byte, and <c>unknownArray1</c> carrying <c>{seatIndex, occupied: true}</c>.</item>
    /// <item><c>Vehicle.Engine</c> — driver only, and only for a real vehicle. A parachute has no
    /// engine.</item>
    /// </list>
    /// </summary>
    public static List<byte[]> MountRequest(ZoneSession session, ulong vehicleGuid)
    {
        if (!Enabled) { return []; }

        VehicleInstance? vehicle = ZoneVehicleRegistry.GetOrAdopt(vehicleGuid);
        if (vehicle is null)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} mount refused — 0x{vehicleGuid:x16} is not a vehicle");
            return [];
        }

        ulong rider = session.Character.CharacterId;

        // Already aboard? Do not re-run the state mutation — the reference's re-entry guard, and
        // the reason an AutoMount echo cannot re-register a seat.
        int held = vehicle.SeatOf(rider);
        if (held >= 0)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} already in 0x{vehicleGuid:x16} seat {held} — "
                    + "answering with the possession burst instead of re-mounting");
            return ResendMountPackets(session, vehicle, includeAutoMount: false);
        }

        // Leave whatever they were in first; the reference does the same via mountedVehicle.
        List<byte[]> packets = [];
        if (session.MountedVehicle != 0 && session.MountedVehicle != vehicleGuid)
        {
            packets.AddRange(Dismount(session));
        }

        int seatId = vehicle.NextFreeSeat();
        if (seatId < 0)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} mount refused — 0x{vehicleGuid:x16} "
                    + $"({vehicle.Name}) has no free seat, {vehicle.OccupiedSeats()}/{vehicle.SeatCount} taken");
            return packets;
        }

        vehicle.Seats[seatId] = rider;
        session.MountedVehicle = vehicleGuid;
        session.MountedSeat = seatId;

        bool isDriver = seatId == 0;

        if (isDriver)
        {
            vehicle.ManagedBy = rider;
            packets.Add(ManagedObject(rider, vehicle.CharacterId));
            packets.Add(ManagedObjectResponseControl(vehicle.CharacterId, control: true));

            // ROUND 23 — the missing third step of the reference's driver burst
            // (mountVehicle 7890-7892: takeoverManagedObject -> sendVehicleAbilities ->
            // Vehicle.Owner). Without it the client is never told this vehicle HAS activatable
            // abilities, so the boost key is inert; the round-22 log census found zero 0xa1
            // packets in either direction for the whole session, which is what "cannot boost"
            // looks like from the server side.
            if (ZoneVehicles.VehicleAbilities)
            {
                packets.Add(ZoneVehicles.SetVehicleActivatableAbilityManager(vehicle.VehicleId));
            }

            packets.Add(Owner(rider, vehicle.CharacterId, vehicle.VehicleId));

            // ROUND 25 — ONE LINE, DECLARED (inventory-oracle, from vehicle-oracle's residual).
            // The reference sends the driver a container/loadout burst for THE VEHICLE right
            // here, between Vehicle.Owner and Mount.MountResponse (ref 19:39:16.441-442):
            // f1 01 access on the car, c9 02 its container, its parts, 87 04 its loadout. The
            // client switches its loadout datasources to the vehicle's character on possession,
            // and a datasource switched to a character the server never described draws nothing —
            // which is the "no hotbar while seated" the 19:24 visual pass recorded.
            // See ZoneContainers.VehicleAccess.
            packets.AddRange(ZoneContainers.VehicleAccess(
                vehicle.CharacterId, rider, vehicle.VehicleId));
        }

        byte[] mountResponse = MountResponse(rider, vehicle.CharacterId, (uint)seatId, isDriver);
        packets.Add(mountResponse);
        packets.Add(Occupy(rider, vehicle.CharacterId, vehicle.VehicleId, seatId));

        if (SendOwnerPassengerList)
        {
            packets.Add(OwnerPassengerList(vehicle.CharacterId, vehicle));
        }

        if (isDriver && AutoStartEngine && !vehicle.IsParachute && !vehicle.EngineOn)
        {
            vehicle.EngineOn = true;
            packets.Add(Engine(vehicle.CharacterId, on: true));
        }

        // The reference broadcasts MountResponse with sendDataToAllWithSpawnedEntity — everybody
        // who can see the vehicle is told somebody got in, or the car drives itself as far as
        // they are concerned.
        Broadcast(session, vehicle.CharacterId, mountResponse);

        int burstCount = packets.Count;

        // ROUND 25 — THE EXIT FIX. Everything above is the reference's burst 1, and burst 1 alone
        // leaves the client's rider-state pointer NULL, which is what the exit key's predicate
        // reads. See MountRebuildResync for the reference session's own proof.
        packets.AddRange(RebuildResync(session, vehicle));

        // ROUND 27 — the empty harness. The client drops the rider's attachments when it seats
        // them, and until now only the DISMOUNT put them back. LAST in the burst: law 3, the
        // visual writer goes after the possession packets. Off-switch: ReassertEquipmentOnMount.
        if (ReassertEquipmentOnMount)
        {
            packets.AddRange(ZoneCharacterEquipment.ReassertPerSlot(session, "mount"));
        }

        Console.WriteLine(
            $"[MOUNT] {session.Remote} char=0x{rider:x16} -> vehicle=0x{vehicle.CharacterId:x16} "
                + $"({vehicle.Name} id={vehicle.VehicleId}) seat={seatId} driver={isDriver} "
                + $"engine={vehicle.EngineOn} — {packets.Count} packet(s) "
                + $"({burstCount} mount burst + {packets.Count - burstCount} rebuild resync)");

        return packets;
    }

    /// <summary>
    /// ROUND 25 — the reference's post-rebuild re-feed, pushed instead of waited for.
    /// <c>LightweightToFullVehicle</c> for the vehicle the rider is NOW seated in, then
    /// <see cref="MountResyncBursts"/> repeats of the possession burst.
    ///
    /// <para>
    /// This is the same pair of steps <see cref="OnVehicleFullDataRequest"/> runs when the client
    /// asks for the rebuild itself; the only difference is who starts it. Both paths stay: a
    /// client that DOES ask still gets answered, and the burst is idempotent by construction
    /// (<see cref="ResendMountPackets"/> registers no state and the reference's own comment calls
    /// it safe to repeat), so the two cannot fight.
    /// </para>
    /// <para>
    /// ⚠️ The <c>0xdc</c> here is the whole point: it is the packet that rebuilds the client's
    /// vehicle entity WITH its seat manager and occupant array, and (since round 23's
    /// <c>FullVehicleOccupants</c>) with the rider inside it. Sending the possession burst on top
    /// of a stale, empty-occupant entity is what round 24 did, and the client answered it with
    /// <c>rider state 0000000000000000</c> and 13 × <c>VehicleCannotExit</c>.
    /// </para>
    /// </summary>
    private static List<byte[]> RebuildResync(ZoneSession session, VehicleInstance vehicle)
    {
        if (!MountRebuildResync || MountResyncBursts <= 0) { return []; }

        byte[] full = ZoneVehicles.FullVehicle(vehicle);
        List<byte[]> packets = [full];

        // ROUND 25 — the reference's own slot for this packet: after the rebuild and the
        // vehicle's loadout, before the possession burst (session line 7206). Without it the
        // client holds no FUEL and no CONDITION for the vehicle, which is what
        // "This vehicle is missing one of its parts or has run out of fuel." means.
        //
        // 2026-09-01: NOT for the parachute. ZoneChute strips the FUEL/CONDITION rows out of the
        // chute's 0xdc, but this separate 0x8e ResourceEvent (207 B) still followed it (22:19:22
        // in server-run3.log) and it is what put the CAR HUD - fuel gauge and all - on the
        // player's screen for the whole descent. Same gate as the access burst.
        if (ZoneVehicles.SendVehicleResources
            && !(ZoneChute.ChuteIsNotAVehicle && vehicle.IsParachute))
        {
            packets.Add(ZoneVehicles.Resources(vehicle));
        }

        for (int burst = 0; burst < MountResyncBursts; burst++)
        {
            // includeAutoMount FALSE on every repeat: the client echoes an AutoMount back and a
            // second one would echo-loop (round-10 law). The reference's post-rebuild burst
            // carries AutoMount only on the parachute path, where OnAutoMount answers the echo.
            packets.AddRange(ResendMountPackets(session, vehicle, includeAutoMount: false));
        }

        Console.WriteLine(
            $"[MOUNT] {session.Remote} rebuild resync — 0xdc {full.Length} B carrying "
                + $"{vehicle.OccupiedSeats()} occupant(s), then {MountResyncBursts} possession "
                + "burst(s). THIS is what turns the client's 'rider state 0000000000000000' into "
                + "a real pointer, and the exit key reads exactly that pointer "
                + "(FUN_1406d3b60 -> FUN_140922380 -> FUN_141452810 && FUN_141452840). "
                + "Off-switch: ZoneMount.MountRebuildResync");

        return packets;
    }

    /// <summary>
    /// Getting out. Port of <c>zoneserver.ts dismountVehicle</c> (8121-8224).
    ///
    /// <para>
    /// Three things go out and all three matter: <c>Mount.DismountResponse</c> broadcast to every
    /// viewer of the PLAYER (this is the packet the capture proves, 24 B, 11/11), a
    /// <c>Vehicle.Occupy</c> with a zero guid and <c>clearLoadout = 1</c> to clear the client's
    /// possession state, and a cleared <c>Vehicle.Owner</c> to every viewer of the vehicle. Skip
    /// the cleared Occupy and the client keeps thinking it owns a vehicle it is standing next to.
    /// </para>
    /// </summary>
    public static List<byte[]> Dismount(ZoneSession session)
    {
        if (!Enabled || session.MountedVehicle == 0) { return []; }

        ulong rider = session.Character.CharacterId;
        ulong vehicleGuid = session.MountedVehicle;

        session.MountedVehicle = 0;
        session.MountedSeat = -1;

        // ROUND 27 — the reference's character.vehicleExitDate (entities/character.ts:200,
        // stamped in dismountVehicle at zoneserver.ts:8141). Ours also keeps WHICH vehicle, and
        // it is what stops the same F press putting the player straight back in. Stamped here,
        // before any packet, so it is set even on the paths that return early below.
        StampExit(rider, vehicleGuid);

        List<byte[]> packets = [];
        byte[] dismountResponse = DismountResponse(rider);
        packets.Add(dismountResponse);

        // ROUND 25 — the reference's order is DismountResponse, stopEngine, Occupy, Owner
        // (zoneserver.ts dismountVehicle 8121-8224; reference session 17647-17649). Round 24 put
        // the cleared Occupy second and the engine-off fourth, i.e. the engine stopped AFTER the
        // packet that clears the client's possession state. Off-switch: ReferenceDismountOrder.
        if (!ReferenceDismountOrder) { packets.Add(OccupyCleared(rider)); }

        VehicleInstance? vehicle = ZoneVehicleRegistry.GetOrAdopt(vehicleGuid);
        bool managedReleased = false;
        byte[]? viewerOwnerCleared = null;

        if (vehicle is not null)
        {
            int seatId = vehicle.SeatOf(rider);
            if (seatId >= 0) { vehicle.Seats[seatId] = 0; }

            if (vehicle.ManagedBy == rider)
            {
                vehicle.ManagedBy = 0;
                managedReleased = true;

                // Round 24 emitted this here, between the Occupy and the Owner. The reference
                // does not send it on dismount at all — it releases managed control at despawn
                // (its own session's only 1139 with control = 0 is at 19:45:29, five minutes
                // after the dismount). Kept, because a client that keeps managed control of a car
                // it is standing next to keeps streaming its physics; moved to the END of the
                // burst so the reference-shared prefix 7104 / 891b / 8902 / 8901 is contiguous.
                if (!ReferenceDismountOrder)
                {
                    packets.Add(ManagedObjectResponseControl(vehicle.CharacterId, control: false));
                    managedReleased = false;
                }
            }

            // ROUND 23, and a DELIBERATE DIVERGENCE from the reference: it never clears the turbo
            // effect tag, so a driver who bails out mid-boost leaves a parked car permanently
            // glowing and roaring to every other player. Clearing it costs one broadcast and the
            // state is ours, not the wire's.
            if (ZoneVehicles.TurboBoost && seatId == 0 && vehicle.TurboOn)
            {
                uint effect = ZoneVehicles.TurboEffectFor(vehicle.VehicleId);
                vehicle.EffectTags.Remove(effect);
                Broadcast(session, vehicle.CharacterId,
                    ZoneVehicles.RemoveEffectTag(vehicle.CharacterId, effect));
                Console.WriteLine(
                    $"[MOUNT] {session.Remote} turbo cleared on dismount (effect tag {effect})");
            }

            // Last one out kills the engine — the reference's own rule
            // (dismountVehicle: `if (vehicle.getPassengerList().length === 0) stopEngine`).
            if (vehicle.OccupiedSeats() == 0 && vehicle.EngineOn)
            {
                vehicle.EngineOn = false;
                packets.Add(Engine(vehicle.CharacterId, on: false));
            }

            // ROUND 25 — reference order: the cleared Occupy comes AFTER the engine stops and
            // BEFORE the cleared Owner.
            if (ReferenceDismountOrder) { packets.Add(OccupyCleared(rider)); }

            byte[] ownerCleared = OwnerCleared(vehicle.CharacterId);
            packets.Add(ownerCleared);

            // ROUND 33 — the VIEWER copy is no longer pushed from here. It is the FIRST packet
            // of the viewer burst assembled at the end of this method, because that is where the
            // reference implementation puts it (8901 cleared, then 7104). See ReferenceDismountViewerOrder.
            if (ReferenceDismountViewerOrder)
            {
                viewerOwnerCleared = ownerCleared;
            }
            else
            {
                Broadcast(session, vehicle.CharacterId, ownerCleared);
            }

            // Our one addition to the reference's dismount burst, isolated at its tail.
            if (managedReleased)
            {
                packets.Add(ManagedObjectResponseControl(vehicle.CharacterId, control: false));
            }

            Console.WriteLine(
                $"[MOUNT] {session.Remote} char=0x{rider:x16} left vehicle=0x{vehicleGuid:x16} "
                    + $"({vehicle.Name}) seat={seatId} — {vehicle.OccupiedSeats()} still aboard, "
                    + $"engine={vehicle.EngineOn}");

            if (vehicle.IsParachute && vehicle.Dynamic)
            {
                // A landed chute that is never despawned haunts later sessions with unanswerable
                // "Mountable npc ready" (HANDOFF 2026-08-15 round 10). Drop it from the registry
                // now.
                ZoneVehicleRegistry.Remove(vehicle.CharacterId);
                Console.WriteLine(
                    $"[MOUNT] {session.Remote} despawning landed parachute 0x{vehicle.CharacterId:x16}");

                // ROUND 24 composite-effect hook. "; the entity itself is removed by whoever owns
                // the drop sequence" is what this comment used to end with, and NOBODY OWNED IT.
                // The chute was dropped from the server registry and left standing on every
                // client that had it spawned - the 18:05 session sent Character.RemovePlayer
                // exactly ZERO times while abandoning a mounted vehicle.
                //
                // The client's own log dates the consequence to this instruction. In
                // out\wave20260820-r23\click-log\client-snapshot\GameMessages.log the three
                // lines before the FIRST `Failed to QueueCompositeEffectAtLocation due to missing
                // effect definition for Id #0!` (line 18157) are this very dismount:
                //
                //   PacketDismountResponse: rider God (8142508126285856769)
                //   Dismount, rider God (8142508126285856769), rider state E6299600
                //   RemoveRider, rider God (8142508126285856769)                        x3
                //
                // and from there the message repeats at frame rate to the end of the session -
                // 49,190 of that file's 68,164 lines, every one of them Id #0, with essentially
                // nothing else logged in between. The client had acknowledged the entity at line
                // 16433 (`Mountable npc ready, automount 0, guid 14987979559889010689` =
                // 0xd000000000000001, the guid this server's own [MOUNT] line printed when it
                // deployed the chute), and nothing ever told it to let go.
                //
                // AND THE CLIENT'S OWN CODE AND DATA SAY WHY, which settles that the Id 0 is
                // not something anybody put on a wire:
                //
                //   * the message is emitted by FUN_14176C7B0 / FUN_14176CAF0 (format string at
                //     .rdata 0x1424E7EE0, the only two rip-relative xrefs). It prints
                //     [request+0x00], the effect DEFINITION id;
                //   * that id is filled in by FUN_14168B310, a DATASHEET COLUMN GETTER, and its
                //     missing-row branch at 0x14168B34A is literally `mov DWORD PTR [rbx],0x0`.
                //     Id 0 is this client's way of saying "that row does not exist" - it is never
                //     a value the server sent;
                //   * the caller builds the world matrix from the ENTITY'S OWN transform and
                //     queues unconditionally, i.e. it is driven by the entity's per-frame update,
                //     not by a packet;
                //   * and in the client's own shipped data, out\data_pack\Vehicles.txt column 79
                //     EFFECT_PACKAGE_ID gives vehicle 13 - the PARACHUTE - package **0**, while
                //     out\data_pack\VehicleEffectPackageEntries.txt only defines packages 7..20.
                //     Of the five vehicle ids this server ever spawns (1, 2, 3, 5, 13 in
                //     ZoneVehicleRegistry) the parachute is the ONLY one whose effect-package row
                //     is missing.
                //
                // So a live parachute entity queues a composite effect for a definition that
                // cannot exist, once per frame, for as long as the client believes the entity is
                // there. Which - until this branch - was forever.
                //
                // So: tell it. Character.RemovePlayer for the rider and for every viewer that
                // holds the chute, and drop it out of their spawned sets so the world streamer
                // does not resurrect it. Off-switch: DespawnLandedParachute.
                if (DespawnLandedParachute)
                {
                    packets.Add(ZoneInteraction.Remove(vehicle.CharacterId));
                    session.SpawnedEntities.Remove(vehicle.CharacterId);

                    int told = 0;

                    foreach (ZoneSession viewer in PlayerRegistry.Sessions)
                    {
                        if (ReferenceEquals(viewer, session)
                            || !viewer.SpawnedEntities.Remove(vehicle.CharacterId))
                        {
                            continue;
                        }

                        ZonePacketHandler.PushTo(
                            viewer, [ZoneInteraction.Remove(vehicle.CharacterId)]);
                        told++;
                    }

                    // ParachuteGuid is deliberately NOT cleared. It is the match manager's
                    // landing signal - DismountedFromParachute reads
                    // `ParachuteGuid != 0 && MountedVehicle == 0` - so zeroing it here would
                    // silently turn the landing into a non-event and take the fall-damage re-arm,
                    // the phase advance and the round-24 equipment re-assert with it.
                    Console.WriteLine(
                        $"[MOUNT] {session.Remote} parachute 0x{vehicle.CharacterId:x16} REMOVED "
                            + $"from the rider's client and {told} viewer(s) - "
                            + "Character.RemovePlayer 0x0f01. Before round 24 this entity was "
                            + "dropped from the server registry and left standing on the client, "
                            + "which is where the frame-rate "
                            + "'QueueCompositeEffectAtLocation ... Id #0' flood began");
                }
            }
        }

        if (ReferenceDismountOrder && vehicle is null)
        {
            // "exited non existing vehicle" — the reference answers with DismountResponse alone,
            // but the client's possession state still has to be cleared or it thinks it owns a
            // vehicle that no longer exists.
            packets.Add(OccupyCleared(rider));
        }

        // The reference broadcasts DismountResponse over the CHARACTER dictionary, not the vehicle
        // one — viewers who can see the player but not the car still need to be told.
        if (ReferenceDismountViewerOrder)
        {
            BroadcastExitBurst(session, vehicleGuid, viewerOwnerCleared, dismountResponse);
        }
        else
        {
            BroadcastToAll(session, dismountResponse);
        }

        // ROUND-21 INTEGRATION: the landing signal. Inert unless this session is mid-drop — the
        // match flow checks its own MatchState.DropActive — so it costs a dismount from a car
        // nothing. Without it the drop's fall-damage suppression is cleared a beat later by the
        // freefall settle watchdog instead, which is a fallback, not the design.
        ZoneMatchFlow.OnParachuteDismount(session);

        // ROUND 23 character-render hook (one line + this comment). THE 17 SECONDS WITH NO BODY.
        // At 21:19:55 this dismount burst went out as 0x71 / 0x89 02 / 0x11 39 / 0x89 01 and NOT
        // ONE 0x95 - and there was no 0x95 of any kind for the rest of the session, while the
        // camera drew no player model until 21:20:12 (frames ld_016..ld_030). The client has just
        // been handed possession back from the mount; re-assert what the character is wearing,
        // LAST in the burst, which is law 3. Off-switch: ZoneCharacterEquipment.ReassertAfterStrip.
        packets.AddRange(ZoneCharacterEquipment.ReassertPerSlot(session, "dismount"));

        return packets;
    }

    /// <summary>
    /// Re-sends the possession packets for a rider that is ALREADY seated. Registers no state and
    /// touches no managed-object bookkeeping — <see cref="MountRequest"/> owns all that.
    /// Port of <c>zoneserver.ts resendMountPackets</c> (8010-8117).
    ///
    /// <para>
    /// This exists because of law 1 in the class remarks: the client's lightweight-&gt;full rebuild
    /// of the vehicle DISCARDS the automount flag and the Occupy-fed occupant state, and then
    /// retries Mount ~20x/sec against empty state until it crashes. Re-feeding the same burst
    /// after the rebuild is what makes the parachute rider visible and steerable.
    /// </para>
    /// </summary>
    /// <param name="includeAutoMount">
    /// TRUE from the ready callback: the rebuild cleared the client's automount flag and the
    /// re-sent AutoMount is what provokes its mount-completion echo. FALSE when answering that
    /// echo — a second AutoMount would echo-loop.
    /// </param>
    public static List<byte[]> ResendMountPackets(
        ZoneSession session, VehicleInstance vehicle, bool includeAutoMount)
    {
        if (!Enabled) { return []; }

        ulong rider = session.Character.CharacterId;
        int seatId = vehicle.SeatOf(rider);

        if (seatId < 0)
        {
            // Logged rather than silent: 2026-08-15 forensics burned an hour proving "zero [MOUNT]
            // lines" meant "never called".
            Console.WriteLine(
                $"[MOUNT] possession burst skipped — char=0x{rider:x16} holds no seat in "
                    + $"vehicle=0x{vehicle.CharacterId:x16}");
            return [];
        }

        Console.WriteLine(
            $"[MOUNT] possession burst char=0x{rider:x16} vehicle=0x{vehicle.CharacterId:x16} "
                + $"seat={seatId} autoMount={includeAutoMount}");

        List<byte[]> packets = [];

        if (seatId == 0)
        {
            packets.Add(ManagedObject(rider, vehicle.CharacterId));
            packets.Add(ManagedObjectResponseControl(vehicle.CharacterId, control: true));
            vehicle.ManagedBy = rider;

            // ROUND 23 — the reference re-feeds the abilities here too, and the HANDOFF's round-9
            // entry names exactly this ("resendMountPackets now re-sends ManagedObject +
            // ManagedObjectResponseControl + vehicle abilities + AutoMount post-ready") as part of
            // the click-proven invisible-rider fix. Pure send, no state: safe to repeat.
            if (ZoneVehicles.VehicleAbilities)
            {
                packets.Add(ZoneVehicles.SetVehicleActivatableAbilityManager(vehicle.VehicleId));
            }

            packets.Add(Owner(rider, vehicle.CharacterId, vehicle.VehicleId));
        }

        byte[] mountResponse =
            MountResponse(rider, vehicle.CharacterId, (uint)seatId, seatId == 0);
        packets.Add(mountResponse);
        packets.Add(Occupy(rider, vehicle.CharacterId, vehicle.VehicleId, seatId));

        if (SendOwnerPassengerList)
        {
            packets.Add(OwnerPassengerList(vehicle.CharacterId, vehicle));
        }

        if (includeAutoMount)
        {
            packets.Add(AutoMount(vehicle.CharacterId));
        }

        Broadcast(session, vehicle.CharacterId, mountResponse);

        return packets;
    }

    // ---- inbound handlers --------------------------------------------------------------------

    /// <summary>
    /// <c>0x89</c> — the whole vehicle family, inbound. Dispatches on the ONE-byte sub.
    /// </summary>
    public static List<byte[]> OnVehicle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled || inner.Length < 2) { return []; }

        byte sub = inner[1];

        switch (sub)
        {
            case VehicleAutoMountSub:
                return OnAutoMount(session, inner);

            case VehicleStateDataSub:
                return OnStateData(session, inner);

            case VehicleDismissSub:
                Console.WriteLine($"[MOUNT] {session.Remote} Vehicle.Dismiss — dismounting");
                return Dismount(session);

            case VehicleAccessTypeSub:
                // The reference toggles a lock flag; there is nothing to lock yet, and the
                // parachute is explicitly exempt (VehicleAccessType handler:2635). Logged so a
                // click test can see the client asking.
                Console.WriteLine(
                    $"[MOUNT] {session.Remote} Vehicle.AccessType ({inner.Length} B) — "
                        + "no lock model yet, ignored");
                return [];

            case VehicleCurrentMoveModeSub:
            {
                // ⚠️ THE STARVED-RIDER FINGERPRINT. The reference only debug-logs this, but its
                // CADENCE is the single best diagnostic this family has: in run_20260815-092200 it
                // flapped 5↔1 at ~90/s from the exact millisecond the AutoMount echo went
                // unanswered. A burst of these in a click log means the possession state is empty.
                byte mode = inner.Length >= 11 ? inner[10] : (byte)0;
                session.MoveModeReports++;
                if (session.MoveModeReports <= 5 || session.MoveModeReports % 100 == 0)
                {
                    Console.WriteLine(
                        $"[MOUNT] {session.Remote} Vehicle.CurrentMoveMode mode={mode} "
                            + $"(#{session.MoveModeReports} — a fast 5↔1 flap here means the "
                            + "client's occupant state is empty; see ResendMountPackets)");
                }

                return [];
            }

            default:
                Console.WriteLine(
                    $"[MOUNT] {session.Remote} Vehicle sub=0x{sub:x2} — no handler, ignored "
                        + $"({inner.Length} bytes)");
                return [];
        }
    }

    /// <summary>
    /// <c>Vehicle.AutoMount</c> (0x89 0x19) inbound — <b>the client's mount request</b>, not an
    /// acknowledgement. Port of <c>zonepackethandlers.ts vehicleAutoMount</c> (5480-5514).
    ///
    /// <para>
    /// Layout (<c>ClientProtocol_1087/vehicle.ts:0x8919</c>): <c>89 19 | u64 guid | u8
    /// unknownBoolean1 | u32 unknownDword1</c>, 15 bytes. The reference acts only when
    /// <c>unknownBoolean1</c> is FALSE — true is the server's own outbound value, so the flag is
    /// what distinguishes our provocation from the client's answer.
    /// </para>
    /// </summary>
    public static List<byte[]> OnAutoMount(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        const int MinimumLength = 2 + sizeof(ulong) + 1;

        if (inner.Length < MinimumLength)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} AutoMount too short — {inner.Length} bytes");
            return [];
        }

        ulong guid = BitConverter.ToUInt64(inner[2..10]);
        bool flag = inner[10] != 0;

        if (flag || guid == 0)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} AutoMount flag={flag} guid=0x{guid:x16} — not a mount "
                    + "request, ignored");
            return [];
        }

        VehicleInstance? vehicle = ZoneVehicleRegistry.GetOrAdopt(guid);

        if (vehicle is not null && vehicle.SeatOf(session.Character.CharacterId) >= 0)
        {
            // ⚠️ THE ROUND-10 FIX, CLICK-PROVEN. The echo IS the mount-completion request. Going
            // silent starves it; answering with another AutoMount echo-loops. Answer with the
            // idempotent possession burst and nothing else.
            Console.WriteLine(
                $"[MOUNT] AutoMount echo from already-seated rider "
                    + $"char=0x{session.Character.CharacterId:x16} vehicle=0x{guid:x16} — "
                    + "answering with possession burst");
            return ResendMountPackets(session, vehicle, includeAutoMount: false);
        }

        // ROUND 27 — the same post-dismount grace as the select routes. A parachute is a fresh
        // guid on every drop, so this can only ever fire for a car the player just stepped out of.
        if (InPostDismountGrace(session, guid, out string autoGrace))
        {
            Console.WriteLine(
                $"[MOUNT] AutoMount mount request char=0x{session.Character.CharacterId:x16} "
                    + $"guid=0x{guid:x16} REFUSED — {autoGrace} "
                    + "(ZoneMount.PostDismountGrace)");
            return [];
        }

        Console.WriteLine(
            $"[MOUNT] AutoMount mount request char=0x{session.Character.CharacterId:x16} "
                + $"guid=0x{guid:x16} vehicleKnown={vehicle is not null} — running mount");

        return MountRequest(session, guid);
    }

    /// <summary>
    /// <c>Vehicle.StateData</c> (0x89 0x03) inbound — the driving client telling everybody about
    /// the vehicle's per-part state. The reference relays it verbatim to every OTHER viewer
    /// (<c>zonepackethandlers.ts VehicleStateData</c>:2037-2051) and parses nothing beyond the
    /// guid, so this does the same: no field of it is invented.
    /// </summary>
    private static List<byte[]> OnStateData(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 10) { return []; }

        ulong guid = BitConverter.ToUInt64(inner[2..10]);
        Broadcast(session, guid, inner.ToArray());
        return [];
    }

    // ---- BOOST (round 23) ----------------------------------------------------------------------

    private const byte AbilitiesBase = 0xa1;
    private const byte InitAbilitySub = 0x01;
    private const byte UpdateAbilitySub = 0x02;
    private const byte UninitAbilitySub = 0x03;

    /// <summary>
    /// <c>0xa1</c> Abilities, inbound — <b>the boost key</b>, and the only reason this family
    /// exists on this server.
    ///
    /// <para>
    /// <b>Framing is capture-proven</b>: <c>a1 05 &lt;u32 count&gt; …</c> in 97 captured
    /// <c>Abilities.SetActivatableAbilityManager</c> packets and <c>a1 03 &lt;u32&gt;&lt;u32&gt;&lt;u32&gt;</c>
    /// (14 B) in 13 captured <c>UninitAbility</c> packets — two-byte header, ONE-byte sub, u32
    /// fields (<c>out/zonedecode_entities/ops/Abilities__*.txt</c>).
    /// </para>
    /// <para>
    /// <b>What the reference does with it</b> (managers/abilitiesmanager.ts:82-190): InitAbility is
    /// the key going DOWN and UninitAbility the key coming UP; only the DRIVER's abilities are
    /// acted on; <c>VEHICLE_TURBO</c> itself is a deliberate <c>break;</c> in the reference's
    /// switch because the client applies the speed multiplier locally
    /// (<c>engineRPM * 0.003 * (getTurboState() ? 4 : 1)</c>) — the server's job is to hold the
    /// effect TAG and show it to everybody else. Uninit is always answered with
    /// <c>Abilities.VehicleDeactivateAbility</c>.
    /// </para>
    /// <para>
    /// Anything that is not a vehicle ability is logged and dropped: melee and emotes run through
    /// the same opcode and the reference marks its own handling of them unfinished
    /// (zonepackethandlers.ts:330, "for melees / emotes / vehicle boost / etc (needs more work)"),
    /// so there is nothing to port.
    /// </para>
    /// </summary>
    public static List<byte[]> OnAbilities(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled || inner.Length < 2) { return []; }

        byte sub = inner[1];

        // InitAbility: u32 unknownDword1 | u32 unknownDword2 | u32 abilityId | …  (abilityId @ 10)
        // UninitAbility: u32 unknownDword1 | u32 abilityId | u32 unknownDword2   (abilityId @ 6)
        int abilityAt = sub switch
        {
            InitAbilitySub or UpdateAbilitySub => 10,
            UninitAbilitySub => 6,
            _ => -1,
        };

        if (abilityAt < 0 || inner.Length < abilityAt + 4)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} Abilities sub=0x{sub:x2} ({inner.Length} B) — "
                    + "no handler, ignored");
            return [];
        }

        uint abilityId = BitConverter.ToUInt32(inner[abilityAt..(abilityAt + 4)]);

        if (!ZoneVehicles.IsTurboAbility(abilityId))
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} Abilities sub=0x{sub:x2} abilityId={abilityId} — "
                    + "not a vehicle turbo, ignored (melee/emote abilities are unimplemented in "
                    + "the reference too)");
            return sub == UninitAbilitySub && ZoneVehicles.TurboBoost
                ? [ZoneVehicles.VehicleDeactivateAbility(abilityId)]
                : [];
        }

        if (sub == UpdateAbilitySub) { return []; }

        return SetTurbo(session, on: sub == InitAbilitySub, abilityId);
    }

    /// <summary>
    /// <c>Vehicle2016.setTurboState</c> (entities/vehicle.ts:947-978) minus the battery check —
    /// this server has no vehicle-parts model, so <c>hasBattery()</c> has nothing to answer with
    /// and the reference's "Parts may be required" alert would be a lie.
    ///
    /// <para>
    /// Only the DRIVER may boost (<c>processAbilityInit</c>: <c>isDriver = vehicle.getDriver() ==
    /// client.character</c>, and a non-driver falls out before <c>processVehicleAbilityInit</c>).
    /// The effect tag is broadcast to every OTHER viewer of the vehicle — the driver's own client
    /// already knows, having just pressed the key.
    /// </para>
    /// </summary>
    private static List<byte[]> SetTurbo(ZoneSession session, bool on, uint abilityId)
    {
        if (!ZoneVehicles.TurboBoost)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} turbo {(on ? "on" : "off")} — "
                    + "ZoneVehicles.TurboBoost is FALSE, ignored");
            return on ? [] : [ZoneVehicles.VehicleDeactivateAbility(abilityId)];
        }

        if (session.MountedVehicle == 0
            || ZoneVehicleRegistry.GetOrAdopt(session.MountedVehicle) is not { } vehicle)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} turbo refused — not in a vehicle");
            return [];
        }

        if (vehicle.SeatOf(session.Character.CharacterId) != 0)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} turbo refused — passengers do not drive");
            return [];
        }

        uint effect = ZoneVehicles.TurboEffectFor(vehicle.VehicleId);
        List<byte[]> packets = [];

        if (on)
        {
            if (!vehicle.EffectTags.Contains(effect))
            {
                vehicle.EffectTags.Add(effect);
                Broadcast(session, vehicle.CharacterId,
                    ZoneVehicles.AddEffectTag(vehicle.CharacterId, effect));
            }
        }
        else
        {
            if (vehicle.EffectTags.Remove(effect))
            {
                Broadcast(session, vehicle.CharacterId,
                    ZoneVehicles.RemoveEffectTag(vehicle.CharacterId, effect));
            }

            packets.Add(ZoneVehicles.VehicleDeactivateAbility(abilityId));
        }

        Console.WriteLine(
            $"[MOUNT] {session.Remote} TURBO {(on ? "ON" : "off")} in "
                + $"0x{vehicle.CharacterId:x16} ({vehicle.Name}) — ability {abilityId}, "
                + $"effect tag {effect}, turboState={vehicle.TurboOn}");

        return packets;
    }

    /// <summary>
    /// <c>0x71</c> Mount, inbound. Two subs are real: DismountRequest (the client pressing exit)
    /// and SeatChangeRequest.
    /// </summary>
    public static List<byte[]> OnMount(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled || inner.Length < 2) { return []; }

        switch (inner[1])
        {
            // ROUND 24 — the client's OWN request to get in. See HandleClientMountRequest for why
            // the reference is no authority on this one and where the layout comes from.
            case MountRequestSub when HandleClientMountRequest:
                return OnClientMountRequest(session, inner);

            case DismountRequestSub:
                Console.WriteLine($"[MOUNT] {session.Remote} DismountRequest");
                return Dismount(session);

            case SeatChangeRequestSub:
                return OnSeatChangeRequest(session, inner);

            default:
                Console.WriteLine(
                    $"[MOUNT] {session.Remote} Mount sub=0x{inner[1]:x2} — no handler, ignored "
                        + $"({inner.Length} bytes)");
                return [];
        }
    }

    /// <summary>
    /// <c>Mount.MountRequest</c> (<c>0x71 0x01</c>) — the client asking to get into a specific
    /// vehicle by guid, from the mouse-click or automount path.
    ///
    /// <para>
    /// Layout: <c>71 01 | u64 targetGuid | u32 seatId | u8 | u8</c>, 16 bytes, from the client's
    /// own request-object field order (<c>FUN_140467c10</c>). The guid is the load-bearing field
    /// and it is first, so a width error later in the packet cannot make us mount the wrong thing;
    /// the seat is read only when the packet is long enough to hold it, and is treated as a
    /// PREFERENCE, not a command — <see cref="MountRequest"/> still picks the first free seat, as
    /// the reference's <c>mountVehicle</c> does, because a client-chosen seat that is already
    /// taken would otherwise seat two people in one place.
    /// </para>
    /// <para>
    /// It goes through <see cref="OnVehicleSelect"/> like every other entry route, so the
    /// one-press dedupe and the parachute guard apply to it too. A click and an interact press
    /// arriving together cannot mount and immediately dismount.
    /// </para>
    /// </summary>
    private static List<byte[]> OnClientMountRequest(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        MountRequestNotice.Fire(
            $"{inner.Length} bytes  {Convert.ToHexString(inner).ToLowerInvariant()} — the layout "
                + "is read off the client's request object, not off a capture; if the guid below "
                + "is not a vehicle this server knows, THAT is the field to doubt first");

        if (inner.Length < 2 + sizeof(ulong))
        {
            Console.WriteLine(
                $"[VEHENTRY] {session.Remote} Mount.MountRequest is {inner.Length} bytes, too "
                    + "short to carry a guid — ignored");
            return [];
        }

        ulong target = BitConverter.ToUInt64(inner[2..10]);
        string seat = inner.Length >= 2 + sizeof(ulong) + sizeof(uint)
            ? $", seat preference {BitConverter.ToUInt32(inner[10..14])}"
            : "";

        if (!IsVehicleGuid(target))
        {
            Console.WriteLine(
                $"[VEHENTRY] {session.Remote} Mount.MountRequest names 0x{target:x16}{seat}, which "
                    + "is not a vehicle this server placed — ignored. If a car IS standing there, "
                    + "the 16-byte layout in OnClientMountRequest is the first thing to doubt");
            return [];
        }

        Console.WriteLine(
            $"[VEHENTRY] {session.Remote} Mount.MountRequest (0x71 0x01) on 0x{target:x16}{seat} "
                + "— the client's OWN entry packet, which round 23 logged as unhandled");

        return OnVehicleSelect(session, target, "Mount.MountRequest");
    }

    /// <summary>
    /// <c>Mount.SeatChangeRequest</c> (0x71 0x0a): <c>u32 seatId | u8</c>. Port of
    /// <c>zoneserver.ts changeSeat</c> (8226-8278), minus the dead-passenger eviction.
    /// </summary>
    private static List<byte[]> OnSeatChangeRequest(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 2 + sizeof(uint) || session.MountedVehicle == 0) { return []; }

        VehicleInstance? vehicle = ZoneVehicleRegistry.GetOrAdopt(session.MountedVehicle);
        if (vehicle is null) { return []; }

        uint requested = BitConverter.ToUInt32(inner[2..6]);
        ulong rider = session.Character.CharacterId;
        int oldSeat = vehicle.SeatOf(rider);

        if (oldSeat < 0 || requested >= vehicle.SeatCount || vehicle.Seats[requested] != 0)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} seat change to {requested} refused "
                    + $"(from seat {oldSeat}, {vehicle.SeatCount} seats)");
            return [];
        }

        // The reference's pickup-bed pairing: seat 2 is unavailable while 5 is taken, 3 while 6 is.
        if ((requested == 2 && vehicle.SeatCount > 5 && vehicle.Seats[5] != 0)
            || (requested == 3 && vehicle.SeatCount > 6 && vehicle.Seats[6] != 0))
        {
            return [];
        }

        vehicle.Seats[oldSeat] = 0;
        vehicle.Seats[requested] = rider;
        session.MountedSeat = (int)requested;

        List<byte[]> packets = [];
        byte[] response = SeatChangeResponse(rider, vehicle.CharacterId, requested);
        packets.Add(response);
        Broadcast(session, vehicle.CharacterId, response);

        // Leaving the driver's seat stops the engine; taking it hands over control and, with
        // AutoStartEngine, starts it again.
        if (oldSeat == 0 && vehicle.EngineOn)
        {
            vehicle.EngineOn = false;
            packets.Add(Engine(vehicle.CharacterId, on: false));
        }

        if (requested == 0)
        {
            vehicle.ManagedBy = rider;
            packets.Add(ManagedObject(rider, vehicle.CharacterId));
            packets.Add(ManagedObjectResponseControl(vehicle.CharacterId, control: true));

            if (AutoStartEngine && !vehicle.IsParachute && !vehicle.EngineOn)
            {
                vehicle.EngineOn = true;
                packets.Add(Engine(vehicle.CharacterId, on: true));
            }
        }

        Console.WriteLine(
            $"[MOUNT] {session.Remote} seat change {oldSeat} -> {requested} in "
                + $"0x{vehicle.CharacterId:x16}");

        return packets;
    }

    /// <summary>
    /// The client asking for a VEHICLE's full data — the rebuild that wipes possession state
    /// (law 1). Called from the existing <c>Character.FullCharacterDataRequest</c> path; returns
    /// empty for anything that is not a vehicle so the player path is untouched.
    ///
    /// <para>
    /// The reference parks this on <c>vehicle.onReadyCallback</c> and re-arms it every rebuild
    /// (the 2026-08-15 fix: <c>OnFullCharacterDataRequest</c> CONSUMES the callback, so only the
    /// first rebuild was ever re-fed). Answering the request directly is the same thing without a
    /// callback to lose.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — answer a VIEWER's
    /// <c>0f45</c> for a car with the reference implementation's whole group, not just the <c>0xdc</c>.</b> False
    /// restores round 32: <c>0xdc</c> + <c>8e00</c> + the possession re-feed, and only for a
    /// vehicle the registry had already adopted.
    ///
    /// <para>
    /// Two defects, both visible in one place in the capture
    /// (<c>packets_1119_53544.log:2825-2845</c>, and again in the lobby at
    /// <c>packets_1118_62892.log:1727-1735</c>):
    /// </para>
    /// <list type="number">
    /// <item><b>We answered nothing at all for a car nobody had touched.</b>
    ///   <c>ZoneVehicleRegistry.TryGet</c> only knows vehicles that have been adopted, so a
    ///   streamed-in world car returned <c>[]</c> here and fell through to
    ///   <c>ZoneVisibility.OnFullCharacterDataRequest</c>, which ignores anything that is not a
    ///   player. <c>GetOrAdopt</c> is the same lookup the mount path already uses.</item>
    /// <item><b>The six parts and the vehicle loadout were missing.</b> See
    ///   <see cref="ZoneContainers.VehicleStreamInParts"/> — he sends them to an OBSERVER,
    ///   31 ms after the request.</item>
    /// </list>
    /// <para>
    /// the reference order, and therefore this one: <c>dc</c> → six <c>1102</c> → <c>8704</c>
    /// → <c>891b</c> (only when the engine is running) → <c>8e00</c>. The two
    /// <c>1102</c>s that precede the <c>dc</c> in the BR session share its millisecond and its
    /// datagram; the LOBBY session, which has the same six, sends every one of them after the
    /// <c>dc</c>, so that is the order taken as canonical. The lobby session sends no
    /// <c>8704</c> for its car and the BR one does — an open question in the report; the
    /// richer form is sent because a BR zone is what this server runs.
    /// </para>
    /// </summary>
    internal static readonly bool VehicleStreamInFullGroup = true;

    public static List<byte[]> OnVehicleFullDataRequest(ZoneSession session, ulong characterId)
    {
        if (!Enabled) { return []; }

        VehicleInstance? adopted = VehicleStreamInFullGroup
            ? ZoneVehicleRegistry.GetOrAdopt(characterId)
            : (ZoneVehicleRegistry.TryGet(characterId, out VehicleInstance known) ? known : null);

        if (adopted is not { } vehicle) { return []; }

        session.VehicleReadyFeeds++;
        Console.WriteLine(
            $"[MOUNT] vehicle ready feed #{session.VehicleReadyFeeds} "
                + $"char=0x{session.Character.CharacterId:x16} vehicle=0x{characterId:x16}");

        List<byte[]> packets = [ZoneVehicles.FullVehicle(vehicle)];

        // ROUND 33 — the six engine parts and the loadout that places them, to WHOEVER asked:
        // the reference implementation's sends this group to an observer who is not in the car. See
        // VehicleStreamInFullGroup and ZoneContainers.VehicleStreamInParts.
        // ROUND 34 (r34-parachute) — the r33 group is CAR bodywork: six engine parts, the
        // loadout that places them and the engine packet. A parachute gets the round-32 answer
        // (0xdc + 8e00 + the possession re-feed). See ZoneChute.
        if (VehicleStreamInFullGroup && ZoneContainers.VehicleStreamInParts
            && !ZoneChute.SuppressCarBodywork(vehicle.CharacterId))
        {
            packets.AddRange(ZoneContainers.VehiclePartItemAdds(
                vehicle.CharacterId, vehicle.VehicleId));
            packets.Add(ZoneContainers.VehicleSetLoadoutSlots(
                vehicle.CharacterId, vehicle.VehicleId));

            // the reference's 891b after the dc, and only when the engine is actually running — the lobby
            // car (engine off) gets none at all, the BR one gets it twice.
            if (vehicle.EngineOn)
            {
                packets.Add(Engine(vehicle.CharacterId, on: true));
            }
        }

        // ROUND 25 — the reference answers a vehicle's own FullCharacterDataRequest with its
        // resources (entities/vehicle.ts:1299, inside the ready callback). Same slot as
        // RebuildResync's, because it is the same burst seen from the other trigger. the reference implementation's
        // puts it LAST in the group, which is where it already sat.
        // 2026-09-01: not for the parachute - see RebuildResync's twin of this block.
        if (ZoneVehicles.SendVehicleResources
            && !(ZoneChute.ChuteIsNotAVehicle && vehicle.IsParachute))
        {
            packets.Add(ZoneVehicles.Resources(vehicle));
        }

        // includeAutoMount TRUE: the rebuild cleared the client's automount flag, and the re-sent
        // AutoMount is what provokes the mount-completion echo. That echo is answered by
        // OnAutoMount with includeAutoMount FALSE, so the chain terminates. Inert for a viewer:
        // ResendMountPackets writes nothing for a session that is not in this vehicle.
        packets.AddRange(ResendMountPackets(session, vehicle, includeAutoMount: true));

        return packets;
    }

    /// <summary>
    /// <c>PlayerUpdateManagedPosition</c> (0x91) — the driving client's authoritative vehicle
    /// physics. Port of <c>zonepackethandlers.ts PlayerUpdateManagedPosition</c> (1863-2036).
    ///
    /// <para>
    /// <b>The relay is an opcode swap and nothing else.</b> The reference reads the packet, keeps
    /// <c>raw = data.slice(1)</c> — everything after the 0x91 — and rebroadcasts
    /// <c>createManagedPositionBroadcast2016(raw)</c>, which is literally <c>0x79</c> followed by
    /// that same slice (<c>h1z1protocol.ts:118-125</c>). Inbound <c>91 | transientId | positionUpdate</c>
    /// becomes outbound <c>79 | transientId | positionUpdate</c>, byte for byte. Nothing is
    /// re-encoded, so nothing can be encoded wrongly.
    /// </para>
    /// <para>
    /// ⚠️ Unlike a PLAYER's 0x79 this is NOT movement-version stamped. The version byte lives in
    /// the player's own movement packet, not in a vehicle's; <see cref="ZoneVisibility"/>'s
    /// re-stamp deliberately does not run here.
    /// </para>
    /// </summary>
    public static List<byte[]> OnManagedPosition(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled || inner.Length < 2) { return []; }

        // transientId is a 2-bit-length varint straight after the opcode.
        (uint transientId, int length) = ReadUInt2b(inner[1..]);

        if (!ZoneVehicleRegistry.TryGetByTransientId(transientId, out VehicleInstance vehicle))
        {
            // Not one of ours — a projectile or a spectator camera in the reference. Silent by
            // design: this arrives at 10-30 Hz and a log line per packet would bury the console.
            return [];
        }

        // Only the client that MANAGES the vehicle may move it — the reference's anti-cheat gate
        // ("Block cheaters spawning cars on top of people's heads").
        if (vehicle.ManagedBy != session.Character.CharacterId) { return []; }

        int updateAt = 1 + length;
        if (inner.Length >= updateAt + 7)
        {
            ZonePositionUpdate.Update? parsed = ZonePositionUpdate.Parse(inner[updateAt..]);

            // ROUND 35 (r35-vehicle) — THE FUEL GAUGE'S ONLY INPUT.
            //
            // The reference burns fuel as `engineRPM * 0.003 * (turbo ? 4 : 1)` every 3 s
            // (entities/vehicle.ts:1128-1131) and engineRPM is a field of THIS packet, flag
            // 0x800. ZonePositionUpdate consumed it and threw it away since it was written, so
            // there was no rpm on the server and therefore no fuel burn to port — which is the
            // user's "fuel does not go down" in one line. Taken here, on the managed-position
            // relay, because this is the only packet that carries it and the only client
            // entitled to send it is already gated above. ZoneVehicleResources does the rest.
            if (parsed is { EngineRpm: { } rpm })
            {
                vehicle.EngineRpm = MathF.Abs(rpm);
            }

            if (parsed is { } update && update.X is { } x && update.Y is { } y && update.Z is { } z)
            {
                vehicle.X = x;
                vehicle.Y = y;
                vehicle.Z = z;

                // Passengers ride with the car.
                //
                // ⚠️ ROUND 33 CORRECTION. This block used to be justified with "their own client
                // sends no position while seated", and that was FALSE. the reference implementation's admin capture
                // shows a seated player streaming their OWN character at 45 Hz for as long as
                // they are aboard — 1,898 of 1,898 packets for the driver and 92 of 94 for the
                // passenger, all flags 0x1201, the position riding in the PosAndRot block
                // (packets_1119_53544.log; see ZonePositionUpdate.ReadPosAndRotPosition, which is
                // the parser change that makes those packets carry a position for us at all).
                //
                // The block STAYS, as a floor and not as the source: a rider whose own stream is
                // stale for a moment must not be range-checked against where they got in, and
                // this costs one assignment per occupant per relay. What changed is that it is no
                // longer the only writer — SeatedRidersOwnPosition names the switch and the
                // report the evidence.
                foreach (ZoneSession rider in PlayerRegistry.Sessions)
                {
                    if (vehicle.SeatOf(rider.Character.CharacterId) < 0) { continue; }

                    if (SeatedRidersOwnPosition
                        && rider.SeatedPositionUpdates > SeatedOwnPositionThreshold)
                    {
                        // Their own client is talking, and has been for at least a few packets:
                        // do not overwrite a fresher fact with the hull's origin. A rider whose
                        // own stream never arrives keeps the ride-along, so nothing that used to
                        // work stops working.
                        continue;
                    }

                    rider.PlayerX = x;
                    rider.PlayerY = y;
                    rider.PlayerZ = z;
                    rider.HasPlayerPosition = true;
                }
            }
        }

        session.VehiclePositionRelays++;

        if (RelayVehicleMovement)
        {
            // 0x91 -> 0x79, one byte, no length change. See the method remarks.
            byte[] forward = inner.ToArray();
            forward[0] = 0x79;
            Broadcast(session, vehicle.CharacterId, forward);
        }

        // ROUND 27 — the counter is per SESSION and this line fired at 1, 201, 401... which made
        // the 21:21 session read as if the first car had never sent a position at all: the
        // parachute had already consumed the "1", so the car's next 19 relays were all silently
        // inside the same 200-wide bucket and printed nothing. The visual report then recorded
        // "the Offroader never moves" with no server line either way to check it against. First
        // relay PER VEHICLE now always prints, so "is the client driving this car?" is one grep.
        bool firstForThisVehicle = session.LastRelayedVehicle != vehicle.CharacterId;
        session.LastRelayedVehicle = vehicle.CharacterId;

        if (firstForThisVehicle || session.VehiclePositionRelays % 200 == 1)
        {
            Console.WriteLine(
                $"[MOUNT] {session.Remote} vehicle 0x{vehicle.CharacterId:x16} at "
                    + $"({vehicle.X:0.00}, {vehicle.Y:0.00}, {vehicle.Z:0.00}) — "
                    + $"{session.VehiclePositionRelays} managed-position update(s) relayed as 0x79"
                    + (firstForThisVehicle ? " (FIRST for this vehicle — the client IS driving it)"
                        : string.Empty));
        }

        return [];
    }

    /// <summary>
    /// <c>readUnsignedIntWith2bitLengthValue</c> (<c>ClientProtocol_1080/shared.ts:66-81</c>): the
    /// low two bits of the first byte are the count of EXTRA bytes, and the value is the whole
    /// little-endian word shifted right by two.
    /// </summary>
    internal static (uint Value, int Length) ReadUInt2b(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) { return (0, 0); }

        uint value = data[0];
        int extra = (int)(value & 3);

        for (int i = 0; i < extra && i + 1 < data.Length; i++)
        {
            value += (uint)data[i + 1] << ((i + 1) * 8);
        }

        return (value >> 2, extra + 1);
    }

    // ---- packet writers ----------------------------------------------------------------------

    /// <summary>
    /// <c>Mount.MountResponse</c> (0x71 0x02) — seats a character in a vehicle. 74 bytes.
    ///
    /// <para>
    /// <c>unknownDword2</c> is 1 on the reference's own note that the client does not enter the
    /// vehicle otherwise; it is the one field here whose value is load-bearing and non-obvious.
    /// <c>isDriver</c> is independent of the seat — you can be in seat 3 and still have control —
    /// but the reference always derives it as <c>seatId == 0</c>.
    /// </para>
    /// <para>Oracle: <c>vehicle-oracle.js</c> label <c>MountResponseDriver</c>.</para>
    /// </summary>
    public static byte[] MountResponse(
        ulong characterId, ulong vehicleGuid, uint seatId, bool isDriver)
    {
        var w = new PacketWriter(96);

        w.WriteUInt8(MountBase);
        w.WriteUInt8(MountResponseSub);

        w.WriteUInt64(characterId);
        w.WriteUInt64(vehicleGuid);
        w.WriteUInt32(seatId);
        w.WriteUInt32(1);                        // unknownDword2 — must be 1, see remarks
        w.WriteUInt32(isDriver ? 1u : 0u);
        w.WriteUInt32(0);                        // debugStuff — draws coloured lines on screen

        WriteIdentity(w);
        w.WriteString(string.Empty);             // tagString

        return w.ToArray();
    }

    /// <summary>
    /// <c>Mount.DismountResponse</c> (0x71 0x04) — 24 bytes, and the ONE packet in this file the
    /// reference implementation capture proves outright: 11 of them, all identical in shape, all with a ONE-byte
    /// sub and 14 trailing zero bytes (<c>entities_layouts.md §1.3</c>).
    ///
    /// <para>
    /// The capture also proves an emission RULE this server does not yet follow: one
    /// DismountResponse per <c>AddLightweightPc</c>, same guid, in the same spawn burst — a
    /// spawn-time state clear, not a dismount event. That belongs to whoever owns remote-player
    /// spawning; it is listed in the report rather than done here.
    /// </para>
    /// </summary>
    public static byte[] DismountResponse(ulong characterId)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(MountBase);
        w.WriteUInt8(DismountResponseSub);

        w.WriteUInt64(characterId);
        w.WriteUInt64(0);                        // vehicleGuid
        w.WriteUInt32(0);                        // debugStuff
        w.WriteBool(false);                      // removePlayerControl
        w.WriteUInt8(0);                         // unknownByte1

        return w.ToArray();
    }

    /// <summary>
    /// <c>Mount.SeatChangeResponse</c> (0x71 0x0b) — 66 bytes. Both trailing dwords carry the
    /// reference's own comments: <c>unknownDword1</c> "needs to be 1", and <c>unknownDword2</c>
    /// grants drive access when 1, which is why it is <c>seatId == 0</c> here exactly as
    /// <c>changeSeat</c> writes it.
    /// </summary>
    public static byte[] SeatChangeResponse(ulong characterId, ulong vehicleGuid, uint seatId)
    {
        var w = new PacketWriter(80);

        w.WriteUInt8(MountBase);
        w.WriteUInt8(SeatChangeResponseSub);

        w.WriteUInt64(characterId);
        w.WriteUInt64(vehicleGuid);
        WriteIdentity(w);
        w.WriteUInt32(seatId);
        w.WriteUInt32(1);                        // unknownDword1 — "needs to be 1"
        w.WriteUInt32(seatId == 0 ? 1u : 0u);    // unknownDword2 — 1 grants drive access

        return w.ToArray();
    }

    /// <summary>
    /// <c>Vehicle.Owner</c> (0x89 0x01) — 79 bytes. Unlike the full-vehicle packet the
    /// <c>passengers</c> array here is NOT empty: it carries the driver, with
    /// <c>unknownByte1 = 1</c> (the reference's own call-site value; in Occupy the same byte is
    /// the SEAT INDEX instead, which is not a contradiction — the two packets read it differently).
    /// </summary>
    public static byte[] Owner(ulong characterId, ulong vehicleGuid, uint vehicleId)
    {
        var w = new PacketWriter(96);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleOwnerSub);

        w.WriteUInt64(vehicleGuid);
        w.WriteUInt64(characterId);
        w.WriteUInt32(0);                        // unknownDword1
        w.WriteUInt32(vehicleId);

        w.WriteUInt32(1);                        // passengers count
        WritePassenger(w, characterId, seatByte: 1);

        return w.ToArray();
    }

    /// <summary>The cleared form the reference broadcasts on dismount: no owner, no vehicleId, no
    /// passengers. 30 bytes.</summary>
    public static byte[] OwnerCleared(ulong vehicleGuid)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleOwnerSub);

        w.WriteUInt64(vehicleGuid);
        w.WriteUInt64(0);                        // characterId — nobody
        w.WriteUInt32(0);                        // unknownDword1
        w.WriteUInt32(0);                        // vehicleId
        w.WriteUInt32(0);                        // passengers count

        return w.ToArray();
    }

    /// <summary>
    /// <c>Vehicle.Occupy</c> (0x89 0x02) — 108 bytes, and <b>the packet that feeds the client's
    /// possession gate</b>. Ghidra-proven against this exact 1087 binary
    /// (<c>out/occupy_0x8902_parser_consumer.c</c>, dispatch FUN_14054c2f0 case 2 -&gt; parser
    /// FUN_140545010 -&gt; consumer FUN_14054fe90).
    ///
    /// <para>
    /// ⚠️ TWO FIELDS WERE WRONG HERE BEFORE THIS WAVE, and both are exactly the pair the reference
    /// fixed on 2026-08-13 after the same symptom ("rider state 0000000000000000"):
    /// </para>
    /// <list type="bullet">
    /// <item><c>unknownArray1[0].unknownBoolean1</c> was <c>false</c>. It is the SEAT-OCCUPIED
    /// flag and must be <c>true</c>; with false the client's occupant state stays empty and the
    /// player mounts without control.</item>
    /// <item>the passenger's <c>unknownByte1</c> was hardcoded <c>1</c>. In THIS packet it is the
    /// SEAT INDEX (0 = driver), not the flag Owner uses.</item>
    /// </list>
    /// <para>
    /// <c>unknownArray1[0].unknownDword1</c> is likewise the seat index, not a constant 0.
    /// The two <c>byteswithlength</c> blocks are loadout blobs (parser FUN_140372230) and are sent
    /// as length 0 — the consumer explicitly skips length 0, and a half-right loadout would
    /// desynchronise everything after it.
    /// </para>
    /// </summary>
    public static byte[] Occupy(ulong characterId, ulong vehicleGuid, uint vehicleId, int seatId)
    {
        var w = new PacketWriter(128);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleOccupySub);

        w.WriteUInt64(vehicleGuid);
        w.WriteUInt64(characterId);
        w.WriteUInt32(vehicleId);
        w.WriteUInt32(0);                        // clearLoadout — read as SIGNED, must be >= 0

        w.WriteUInt32(1);                        // unknownArray1 count
        w.WriteUInt32((uint)seatId);             // seat index
        w.WriteBool(true);                       // seat OCCUPIED — see remarks

        w.WriteUInt32(1);                        // passengers count
        WritePassenger(w, characterId, seatByte: (byte)seatId);

        w.WriteUInt32(1);                        // unknownArray2 count
        w.WriteUInt64(0);                        // unknownArray2[0].unknownQword1

        w.WriteUInt32(0);                        // unknownBytes1 — zero-length loadout blob
        w.WriteUInt32(0);                        // unknownBytes2 — zero-length loadout blob

        return w.ToArray();
    }

    /// <summary>
    /// <c>Vehicle.OwnerPassengerList</c> (<b>0x891f</b>) — the occupant list as its own packet.
    ///
    /// <para>
    /// <b>OFF BY DEFAULT (<see cref="SendOwnerPassengerList"/>), and here as a named escape hatch
    /// rather than as a fix.</b> The reference never sends it, and the 1087 schema's own
    /// decompile note says it "populates the owner/passenger UI lists (manager +0xa0 and +0x120
    /// regions), NOT the possession gate — Vehicle.Occupy feeds the gate". But the Ghidra
    /// knowledge base's entry for the car blocker names BOTH packets as the things that populate
    /// the occupant state the exit predicate reads
    /// (<c>docs/ghidra-knowledge/04-server-implementation-status.md</c>: "populated only by
    /// VehicleBase 0x89 occupancy packets (Occupy 0x8902 / OwnerPassengerList 0x891f)"), so if
    /// exit is STILL refused after the 0xdc occupant fix, this is the next thing to try and it
    /// costs one flag.
    /// </para>
    /// <para>
    /// The consumer drops the packet unless <c>characterId</c> is the VEHICLE's guid and a
    /// <c>Vehicle.Occupy</c> for the same guid has already been applied
    /// (<c>FUN_1405504a0</c>), so it is only ever meaningful straight after the Occupy.
    /// </para>
    /// </summary>
    public static byte[] OwnerPassengerList(ulong vehicleGuid, VehicleInstance vehicle)
    {
        var w = new PacketWriter(256);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleOwnerPassengerListSub);
        w.WriteUInt64(vehicleGuid);

        List<(ulong Id, byte Seat)> aboard = [];
        for (int seat = 0; seat < vehicle.Seats.Length; seat++)
        {
            if (vehicle.Seats[seat] != 0) { aboard.Add((vehicle.Seats[seat], (byte)seat)); }
        }

        w.WriteUInt32((uint)aboard.Count);
        foreach ((ulong id, byte seat) in aboard)
        {
            WritePassenger(w, id, seatByte: seat);
        }

        return w.ToArray();
    }

    /// <summary>
    /// The dismount form: zero guid, <c>clearLoadout = 1</c>, no passengers, no unknownArray2.
    /// 51 bytes. This is what clears the client's belief that it possesses a vehicle.
    /// </summary>
    public static byte[] OccupyCleared(ulong characterId)
    {
        var w = new PacketWriter(64);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleOccupySub);

        w.WriteUInt64(0);                        // guid — nothing
        w.WriteUInt64(characterId);
        w.WriteUInt32(0);                        // vehicleId
        w.WriteUInt32(1);                        // clearLoadout

        w.WriteUInt32(1);                        // unknownArray1 count
        w.WriteUInt32(0);                        // seat 0
        w.WriteBool(false);                      // not occupied

        w.WriteUInt32(0);                        // passengers count
        w.WriteUInt32(0);                        // unknownArray2 count
        w.WriteUInt32(0);                        // unknownBytes1
        w.WriteUInt32(0);                        // unknownBytes2

        return w.ToArray();
    }

    /// <summary>
    /// <c>Vehicle.Engine</c> (0x89 0x1b) — 19 bytes. Two guids, and the reference's own call site
    /// only ever sets the second; <c>guid1</c> is left zero rather than duplicated, because
    /// inventing a value would make a later mismatch harder to spot than an obvious zero.
    /// </summary>
    public static byte[] Engine(ulong vehicleGuid, bool on)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleEngineSub);

        w.WriteUInt64(0);                        // guid1
        w.WriteUInt64(vehicleGuid);              // vehicleCharacterId
        w.WriteBool(on);                         // engineOn

        return w.ToArray();
    }

    /// <summary>
    /// <c>Vehicle.AutoMount</c> (0x89 0x19) — 15 bytes. <b>Outbound this is a provocation, not a
    /// command</b>: the client answers with its own AutoMount naming the same guid and
    /// <c>unknownBoolean1 = false</c>, and THAT is the mount request. See
    /// <see cref="OnAutoMount"/>.
    /// </summary>
    public static byte[] AutoMount(ulong vehicleGuid)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleAutoMountSub);

        w.WriteUInt64(vehicleGuid);
        w.WriteBool(true);                       // unknownBoolean1 — server side is always true
        w.WriteUInt32(0);                        // unknownDword1

        return w.ToArray();
    }

    /// <summary><c>Vehicle.AccessType</c> (0x89 0x1c) — 12 bytes; <c>accessType</c> is a
    /// <b>u16</b>, not the u32 every neighbouring field uses.</summary>
    public static byte[] AccessType(ulong vehicleGuid, ushort accessType)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(VehicleBase);
        w.WriteUInt8(VehicleAccessTypeSub);

        w.WriteUInt64(vehicleGuid);
        w.WriteUInt16(accessType);

        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.ManagedObject</c> (0x0f 0x3b) — 26 bytes, TWO-byte header. Three u64s, not the
    /// two the reference's call site names: it sets <c>objectCharacterId</c> and
    /// <c>characterId</c> and lets <c>guid2</c> default, but the field is in the schema between
    /// them and has to be on the wire. See <see cref="CharacterManagedObjectSub"/> for why the
    /// header shrank by a byte in this wave.
    /// </summary>
    public static byte[] ManagedObject(ulong characterId, ulong objectCharacterId)
    {
        var w = new PacketWriter(32);

        w.WriteUInt8(CharacterBase);
        w.WriteUInt8(CharacterManagedObjectSub);

        w.WriteUInt64(objectCharacterId);        // the vehicle
        w.WriteUInt64(0);                        // guid2
        w.WriteUInt64(characterId);              // the new manager

        return w.ToArray();
    }

    /// <summary><c>ClientUpdate.ManagedObjectResponseControl</c> (0x11 0x0039) — 12 bytes. TRUE
    /// grants simulation control of the entity, FALSE takes it back.</summary>
    public static byte[] ManagedObjectResponseControl(ulong objectCharacterId, bool control)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(ClientUpdateBase);
        w.WriteUInt8((byte)(ManagedObjectResponseControlSub & 0xff));
        w.WriteUInt8((byte)(ManagedObjectResponseControlSub >> 8));

        w.WriteBool(control);
        w.WriteUInt64(objectCharacterId);

        return w.ToArray();
    }

    /// <summary>
    /// One entry of <c>passengerSchema</c>: characterId, an inline identity, a string and a byte.
    /// The byte means different things in different packets — 1 in Owner and in the full-vehicle
    /// rebuild, the SEAT INDEX in Occupy and OwnerPassengerList — so it is a parameter rather than
    /// a constant.
    /// </summary>
    private static void WritePassenger(PacketWriter w, ulong characterId, byte seatByte) =>
        WritePassengerEntry(
            w, characterId, PassengerNames ? NameOf(characterId) : string.Empty,
            unknownString1: string.Empty, seatByte: seatByte);

    /// <summary>
    /// The same entry with both strings supplied — <see cref="ZoneVehicles.FullVehicle"/> needs it,
    /// because <c>pGetPassengers</c> puts the occupant's name in BOTH <c>identity.characterName</c>
    /// and <c>unknownString1</c> (entities/vehicle.ts:493-503) while <c>mountVehicle</c>'s Owner and
    /// Occupy sends leave <c>unknownString1</c> empty.
    /// </summary>
    internal static void WritePassengerEntry(
        PacketWriter w, ulong characterId, string characterName, string unknownString1, byte seatByte)
    {
        w.WriteUInt64(characterId);
        WriteIdentity(w, characterName);
        w.WriteString(unknownString1);
        w.WriteUInt8(seatByte);
    }

    /// <summary>
    /// The display name of a character that is currently connected, or the empty string. Only used
    /// to fill <c>identity.characterName</c>; nothing behaves differently when it is empty.
    /// </summary>
    internal static string NameOf(ulong characterId)
    {
        foreach (ZoneSession s in PlayerRegistry.Sessions)
        {
            if (s.Character.CharacterId == characterId) { return s.Character.Name ?? string.Empty; }
        }

        return string.Empty;
    }

    /// <summary>
    /// <c>identitySchema</c>, inline: three dwords, four strings and a qword.
    ///
    /// <para>
    /// ROUND 23: the reference names the occupant here —
    /// <c>identity: { characterName: client.character.name }</c> at every passenger send site in
    /// <c>mountVehicle</c>, <c>resendMountPackets</c> and <c>pGetPassengers</c>. We shipped four
    /// empty strings. The name does not gate possession (the seat byte and the array counts do),
    /// but it is what the client's occupant node carries into the vehicle UI, and writing the
    /// reference's own value costs one string. Behind <see cref="PassengerNames"/>.
    /// </para>
    /// </summary>
    private static void WriteIdentity(PacketWriter w, string characterName = "")
    {
        w.WriteUInt32(0);                        // unknownDword1
        w.WriteUInt32(0);                        // unknownDword2
        w.WriteUInt32(0);                        // unknownDword3
        w.WriteString(string.Empty);             // characterFirstName
        w.WriteString(string.Empty);             // characterLastName
        w.WriteString(string.Empty);             // steamId
        w.WriteString(characterName);            // characterName
        w.WriteUInt64(0);                        // unknownQword1
    }

    // ---- fan-out -----------------------------------------------------------------------------

    /// <summary>
    /// Sends one packet to every OTHER session that has <paramref name="entityId"/> spawned — the
    /// reference's <c>sendDataToAllOthersWithSpawnedEntity</c>. Structurally free with one client
    /// connected: the loop has nobody to visit.
    /// </summary>
    /// <summary>ROUND 34 — <see cref="Broadcast"/> for callers outside this file
    /// (<see cref="ZoneVehicleEffects"/>): every viewer that has <paramref name="entityId"/>
    /// spawned EXCEPT <paramref name="actor"/>, which is the reference's
    /// <c>sendDataToAllOthersWithSpawnedEntity</c>.</summary>
    public static void BroadcastVehicle(ZoneSession actor, ulong entityId, byte[] packet) =>
        Broadcast(actor, entityId, packet);

    private static void Broadcast(ZoneSession actor, ulong entityId, byte[] packet)
    {
        // ROUND 29 (r29-sky-effects), one line: a writer that refused to build (today only
        // ZoneVehicles.AddEffectTag/RemoveEffectTag, when ZoneEffects suppresses the id) returns an
        // empty array, and an empty array must never reach the wire as a zero-length send.
        if (packet.Length == 0)
        {
            return;
        }

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, actor) && viewer.SpawnedEntities.Contains(entityId))
            {
                ZonePacketHandler.PushTo(viewer, [packet]);
            }
        }
    }

    /// <summary>
    /// <b>ROUND 33 — the reference implementation's whole dismount burst, in the reference order, to every viewer.</b> See
    /// <see cref="ReferenceDismountViewerOrder"/> for the ten captured packets and what each one
    /// is for.
    ///
    /// <para>
    /// The cleared <c>8901</c> is addressed to the VEHICLE and only goes to viewers that have the
    /// vehicle spawned; everything after it is addressed to the PLAYER and goes to everyone who
    /// can see the player, which is the two dictionaries the reference itself uses. One
    /// <c>PushTo</c> per viewer, so the order cannot be re-interleaved by the transport.
    /// </para>
    /// </summary>
    private static void BroadcastExitBurst(
        ZoneSession rider, ulong vehicleGuid, byte[]? ownerCleared, byte[] dismountResponse)
    {
        ulong riderId = rider.Character.CharacterId;

        // Built once for all viewers: every packet is addressed to the rider or the vehicle, not
        // to the viewer, so one array serves everybody (the same reasoning as ZoneVisibility).
        byte[] loadout = ZoneLoadout.SetLoadoutSlots(rider);
        byte[] stance = ZoneFullEntity.WeaponStance(riderId, 1);

        int hand = rider.Outfit.FindIndex(a => a.Slot == ZoneCharacterEquipment.SlotRHand);
        byte[] unsetHand = ZoneInventoryActions.UnsetCharacterEquipmentSlot(
            rider, ZoneCharacterEquipment.SlotRHand);
        byte[]? setHand = hand >= 0
            ? ZoneCharacterEquipment.SetSlot(
                riderId, rider.Outfit[hand].ItemGuid, rider.Outfit[hand],
                rider.Character.ModelGender)
            : null;

        int told = 0;

        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (ReferenceEquals(viewer, rider)) { continue; }

            List<byte[]> burst = [];

            if (ownerCleared is not null && viewer.SpawnedEntities.Contains(vehicleGuid))
            {
                burst.Add(ownerCleared);
            }

            burst.Add(dismountResponse);
            burst.Add(loadout);

            // 9503 then 9502 for the HAND, exactly as lines 8831/8834 do it — the client drops
            // the attachment and is handed it back, which is what makes the model let go of the
            // seat pose. A rider with an empty hand gets the unset alone, which is the reference shape for
            // a slot that ends up empty.
            burst.Add(unsetHand);
            if (setHand is not null) { burst.Add(loadout); burst.Add(setHand); }

            burst.Add(stance);

            ZonePacketHandler.PushTo(viewer, burst);
            told++;
        }

        if (told > 0)
        {
            Console.WriteLine(
                $"[MOUNT] exit burst to {told} viewer(s) for 0x{riderId:x16} — "
                    + (ownerCleared is null ? "no 8901, " : "8901 cleared, ")
                    + "7104, 8704"
                    + (setHand is null ? string.Empty : " x2")
                    + ", 9503 slot 7"
                    + (setHand is null ? string.Empty : ", 9502 slot 7")
                    + ", 0f20 — the reference implementation's order (packets_1119_53544.log:8763-8836)");
        }
    }

    /// <summary>Every other session, spawned-set or not — for packets about the PLAYER rather than
    /// the vehicle, which is the dictionary the reference broadcasts DismountResponse over.</summary>
    private static void BroadcastToAll(ZoneSession actor, byte[] packet)
    {
        foreach (ZoneSession viewer in PlayerRegistry.Sessions)
        {
            if (!ReferenceEquals(viewer, actor))
            {
                ZonePacketHandler.PushTo(viewer, [packet]);
            }
        }
    }
}
