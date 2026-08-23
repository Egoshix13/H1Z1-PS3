using System.Net;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <c>--dump-vehicle</c> and <c>--selftest-vehicle</c> — every mount/vehicle packet this server
/// writes, asserted against the TS 1087 packer's own output, plus the whole mount state machine
/// driven end to end with no socket.
///
/// <para>
/// <b>Why the oracle is a program and not a document.</b> the captured reference server capture contains
/// ZERO <c>0x89</c> packets, so there is no wire evidence for this family at all
/// (<c>out/wave20260820/entities_layouts.md §1.5</c>). The next-best authority is the reference
/// implementation's own packer, and the only honest way to consult it is to RUN it:
/// <c>tools/tsoracle\vehicle-oracle.js</c> loads
/// <c>reference/h1z1-server/out/protocols/h1z1protocol.js</c>, packs the exact objects the
/// reference's <c>mountVehicle</c> passes, and prints hex. The strings below are that output,
/// pasted. Re-run the script after any reference update; a mismatch here is either a defect in
/// this server or a change in the reference, and both are things to know about.
/// </para>
/// <para>
/// A mid-packet desync on 1087 is SILENT (law 10) — the client clamps its cursor, sets a sticky
/// fail flag, and later fields read garbage without a word. "The player did not get in the car" is
/// the only symptom a whole family of layout errors produces. This is where those get caught,
/// offline.
/// </para>
/// </summary>
internal static class ZoneVehicleProbe
{
    // ============================================================================================
    // ROUND 24 — THE ENTRY WATCHDOG. Not a packet: a log line that answers, at the time, the
    // question the 18:05 click test could not be made to answer afterwards.
    // ============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH (round 24), DEFAULT TRUE.</b> Emit the <c>[VEHENTRY]</c> lines: how far the
    /// nearest vehicle ENTITY is from each player, and what happened to every interaction packet
    /// that named a vehicle.
    ///
    /// <para>
    /// <b>Why this is a deliverable and not decoration.</b> In the 2026-08-21 18:05 session the
    /// user stood at the driver's door of an SUV and got a red no-entry marker. Answering "was
    /// there a vehicle there at all?" took reconstructing 30 world-stream sweeps and hand-decoding
    /// the guids out of nine hex payloads. The answer was no — every sweep said <c>vehicles 0</c>
    /// and all nine interaction packets named <c>0xa0…</c> loot guids — but the log itself never
    /// said so. One line would have.
    /// </para>
    /// </summary>
    internal static readonly bool EntryProbe = true;

    /// <summary>How often the watchdog may speak per session when nothing has changed.</summary>
    private const int WatchIntervalMs = 30_000;

    /// <summary>A vehicle's own render distance (<c>ZoneWorldObjects</c> sets 310 on every placed
    /// car, from the reference's <c>vehicle.ts:272</c>). Beyond this the client is not sent the
    /// entity at all, so nothing on screen at that range can be entered.</summary>
    private const float VehicleRenderDistance = 310f;

    private static readonly Dictionary<ulong, (string Verdict, long Tick)> LastWatch = [];

    private static readonly Lock WatchGate = new();

    /// <summary>
    /// Every vehicle in the world with its position, from all three guid spaces this server uses.
    /// Rebuilt on demand rather than cached: <c>/spawncar</c>, the match parachute and a world
    /// reset all change it, and the watchdog runs at most twice a minute per session.
    /// </summary>
    private static List<(ulong Guid, string Name, float X, float Z)> AllVehicles()
    {
        var found = new List<(ulong Guid, string Name, float X, float Z)>();

        foreach (WorldEntity entity in ZoneWorldObjects.VehicleSnapshot())
        {
            found.Add((entity.CharacterId, entity.Name, entity.X, entity.Z));
        }

        // The two hardcoded ZoneVehicles cars. Their count is private to that class, so walk the
        // guid space until it stops claiming them — which is exactly what IsVehicle is for.
        for (ulong guid = 0x6000000000000001UL; ZoneVehicles.IsVehicle(guid); guid++)
        {
            if (ZoneVehicles.TryGetPosition(guid, out float hx, out _, out float hz))
            {
                found.Add((guid, "spawn-area car", hx, hz));
            }
        }

        foreach (VehicleInstance vehicle in ZoneVehicleRegistry.All())
        {
            if (vehicle.IsParachute) { continue; }
            if (found.Any(other => other.Guid == vehicle.CharacterId)) { continue; }
            found.Add((vehicle.CharacterId, vehicle.Name, vehicle.X, vehicle.Z));
        }

        return found;
    }

    /// <summary>
    /// <b>ROUND 24 — the line that would have diagnosed symptom 9 on its own.</b> Called from the
    /// position-update path; throttled, and silent while its verdict is unchanged.
    ///
    /// <para>
    /// It states the one fact a screenshot cannot: whether the cars the player can SEE are server
    /// entities or map props. <c>Z2_vehicleLocations.json</c>'s rows are named after the map's own
    /// abandoned-vehicle props (<c>Common_Props_AbandonedSUV</c>, <c>…AbandonedSedan</c>,
    /// <c>…AbandonedTruck</c>), which the client renders from its own data whether or not this
    /// server ever spawns anything there. A player standing at one of those with no entity
    /// streamed gets no prompt and no mount, and every screenshot of it looks identical to a
    /// server-side refusal.
    /// </para>
    /// </summary>
    public static void WatchNearestVehicle(ZoneSession session)
    {
        if (!EntryProbe || !session.HasPlayerPosition) { return; }

        List<(ulong Guid, string Name, float X, float Z)> vehicles = AllVehicles();
        if (vehicles.Count == 0) { return; }

        ulong nearestGuid = 0;
        string nearestName = "";
        float nearestSq = float.MaxValue;
        int inRender = 0;

        foreach ((ulong guid, string name, float x, float z) in vehicles)
        {
            float dx = x - session.PlayerX;
            float dz = z - session.PlayerZ;
            float distSq = (dx * dx) + (dz * dz);

            if (distSq <= VehicleRenderDistance * VehicleRenderDistance) { inRender++; }

            if (distSq < nearestSq)
            {
                (nearestSq, nearestGuid, nearestName) = (distSq, guid, name);
            }
        }

        double nearest = Math.Sqrt(nearestSq);

        string message = inRender > 0
            ? $"nearest vehicle entity 0x{nearestGuid:x16} \"{nearestName}\" {nearest:0.0} m away, "
                + $"{inRender} within {VehicleRenderDistance:0} m — "
                + $"streamed={(session.SpawnedEntities.Contains(nearestGuid) ? "yes" : "NOT YET")}"
            : $"⚠ NO vehicle entity within {VehicleRenderDistance:0} m — the nearest of "
                + $"{vehicles.Count} is {nearest:0} m away. Any car VISIBLE from here is a static "
                + "map prop (Z2_vehicleLocations rows are named after them: "
                + "Common_Props_AbandonedSUV/Sedan/Truck), not a server entity: it draws, it will "
                + "never prompt, and the interact key on it is a no-op";

        // Throttle on the VERDICT, not on the message: the distance changes by centimetres with
        // every step, so comparing rendered text would print on every position update forever.
        // The verdict is "which vehicle is nearest, is anything in render range, has it been
        // streamed" — the three things that can actually change the player's situation.
        string verdict = $"{nearestGuid:x16}|{inRender > 0}|{session.SpawnedEntities.Contains(nearestGuid)}";

        long now = Environment.TickCount64;
        ulong key = session.Character.CharacterId;

        lock (WatchGate)
        {
            if (LastWatch.TryGetValue(key, out (string Verdict, long Tick) last)
                && last.Verdict == verdict
                && now - last.Tick < WatchIntervalMs)
            {
                return;
            }

            LastWatch[key] = (verdict, now);
        }

        Console.WriteLine($"[VEHENTRY] {session.Remote}    {message}");
    }

    /// <summary>
    /// Logs what became of a <c>Command.InteractionString</c> (<c>0x09 0x002d</c>) that named a
    /// vehicle — the client's "what is this, and may I?" poll, and the packet that must be
    /// answered before the interact key is bound to anything at all.
    ///
    /// <para>Silent for non-vehicles: loot and doors have their own <c>[LOOT]</c> census.</para>
    /// </summary>
    public static void NoteInteractionString(ZoneSession session, ulong guid, bool inRange)
    {
        if (!EntryProbe || !ZoneMount.IsVehicleGuid(guid)) { return; }

        Console.WriteLine(
            inRange
                ? $"[VEHENTRY] {session.Remote}    InteractionString on vehicle 0x{guid:x16} — "
                    + "answering ENTER_VEHICLE (stringId 15); the interact key is now bound"
                : $"[VEHENTRY] {session.Remote}    InteractionString on vehicle 0x{guid:x16} — "
                    + "REFUSED, out of the interaction radius. No prompt is drawn and the interact "
                    + "key stays unbound: from the player's side this is indistinguishable from "
                    + "\"vehicles do not work\"");
    }

    /// <summary>Forgets a session's watchdog state at disconnect.</summary>
    public static void ForgetWatch(ulong characterId)
    {
        lock (WatchGate) { LastWatch.Remove(characterId); }
    }

    // The fixtures the oracle script uses. Distinct values so a swapped field pair cannot pass.
    private const ulong Rider = 0x1122334455667788UL;
    private const ulong Vehicle = 0xc000000000000001UL;
    private const uint VehicleDefinitionId = ZoneVehicleRegistry.VehicleIdOffroader;

    // ---- oracle bytes: `node tools/tsoracle/vehicle-oracle.js --json` -------------------------

    private const string OracleManagedObject =
        "0f3b01000000000000c000000000000000008877665544332211";

    private const string OracleManagedObjectResponseControl =
        "1139000101000000000000c0";

    private const string OracleManagedObjectReleaseControl =
        "1139000001000000000000c0";

    private const string OracleOwner =
        "890101000000000000c088776655443322110000000001000000010000008877665544332211"
        + "0000000000000000000000000000000000000000000000000000000000000000000000000000"
        + "000001";

    private const string OracleOwnerCleared =
        "890101000000000000c00000000000000000000000000000000000000000";

    private const string OracleMountResponseDriver =
        "7102887766554433221101000000000000c00000000001000000010000000000000000000000"
        + "000000000000000000000000000000000000000000000000000000000000000000000000";

    private const string OracleMountResponsePassenger =
        "7102887766554433221101000000000000c00200000001000000000000000000000000000000"
        + "000000000000000000000000000000000000000000000000000000000000000000000000";

    private const string OracleOccupyDriver =
        "890201000000000000c088776655443322110100000000000000010000000000000001010000"
        + "0088776655443322110000000000000000000000000000000000000000000000000000000000"
        + "0000000000000000000000000100000000000000000000000000000000000000";

    private const string OracleOccupyPassenger =
        "890201000000000000c088776655443322110100000000000000010000000200000001010000"
        + "0088776655443322110000000000000000000000000000000000000000000000000000000000"
        + "0000000000000000000000020100000000000000000000000000000000000000";

    private const string OracleOccupyDismount =
        "8902000000000000000088776655443322110000000001000000010000000000000000000000"
        + "00000000000000000000000000";

    private const string OracleEngineOn = "891b000000000000000001000000000000c001";

    private const string OracleEngineOff = "891b000000000000000001000000000000c000";

    private const string OracleAutoMount = "891901000000000000c00100000000";

    private const string OracleDismountResponse =
        "710488776655443322110000000000000000000000000000";

    private const string OracleSeatChangeResponse =
        "710b887766554433221101000000000000c00000000000000000000000000000000000000000"
        + "00000000000000000000000000000000020000000100000000000000";

    private const string OracleAccessType = "891c01000000000000c00200";

    // ---- ROUND 23 oracle bytes ----------------------------------------------------------------
    //
    // Same source, same script: `node tools/tsoracle/vehicle-oracle.js --json`. Everything below
    // is a packet round 22 did not send at all, plus the passenger ENTRY isolated so the identity
    // string can be asserted on its own.

    /// <summary>
    /// One <c>passengerSchema</c> element with the reference's own identity value — the occupant's
    /// character name — and the byte the FULL-VEHICLE rebuild uses (1, not the seat index). Taken
    /// from a packed <c>Vehicle.OwnerPassengerList</c> with its 14-byte prologue stripped, because
    /// that packet is <c>u64 | array</c> and nothing else.
    /// </summary>
    private const string OraclePassengerNamedByte1 =
        "88776655443322110000000000000000000000000000000000000000000000000600000044"
        + "726976657200000000000000000600000044726976657201";

    /// <summary>The same element as <c>mountVehicle</c>'s Occupy sends it: name in the identity,
    /// EMPTY unknownString1, seat index in the byte.</summary>
    private const string OraclePassengerNamedSeat0 =
        "88776655443322110000000000000000000000000000000000000000000000000600000044"
        + "726976657200000000000000000000000000";

    /// <summary>And the anonymous form, so <c>PassengerNames=false</c> has an oracle too.</summary>
    private const string OraclePassengerAnonymousSeat2 =
        "8877665544332211000000000000000000000000000000000000000000000000000000"
        + "0000000000000000000000000002";

    /// <summary>
    /// <c>Abilities.SetVehicleActivatableAbilityManager</c> (0xa106) for an OFFROADER — 171 bytes,
    /// five rows, and row 2's inner triple is <c>1111141</c> (<c>AbilityIds.TURBO_OFFROADER</c>,
    /// little-endian <c>65f41000</c>).
    /// </summary>
    private const string OracleVehicleAbilitiesOffroader =
        "a106050000000a0000000a000000010000009e8601009e860100000000000200000092080000"
        + "c00b0000000b0000000100000071f4100071f41000000000000200000040050000c00c000000"
        + "0c0000000100000065f4100065f41000000000000200000093080000c00d0000000d00000001"
        + "00000005f5100005f51000000000000200000000000000c00e0000000e00000001000000fff4"
        + "1000fff41000000000000200000000000000c0";

    /// <summary>
    /// The same packet for a PICKUP. Its turbo row carries the Pickup ability in both inner
    /// dwords (<c>fcf41000</c> = 1111292) and the paired virtual item
    /// (<c>97080000</c> = 2199). Round 41 changed the ability but accidentally left the virtual
    /// item at Offroader 2195, which made this client discard X before sending a packet.
    /// </summary>
    private const string OracleVehicleAbilitiesPickup =
        "a106050000000a0000000a000000010000009e8601009e860100000000000200000092080000"
        + "c00b0000000b0000000100000071f4100071f41000000000000200000040050000c00c000000"
        + "0c00000001000000fcf41000fcf41000000000000200000097080000c00d0000000d00000001"
        + "00000005f5100005f51000000000000200000000000000c00e0000000e00000001000000fff4"
        + "1000fff41000000000000200000000000000c0";

    /// <summary>
    /// <c>Vehicle.OwnerPassengerList</c> (0x891f) with one anonymous driver — the shape
    /// <see cref="ZoneMount.SendOwnerPassengerList"/> would put on the wire if it were ever
    /// switched on. Asserted even though it is not sent, so the escape hatch is known-good the
    /// day somebody needs it.
    /// </summary>
    private const string OracleOwnerPassengerList =
        "891f01000000000000c0010000008877665544332211000000000000000000000000000000"
        + "0000000000000000000000000000000000000000000000000000";

    private const string OracleVehicleDeactivateAbility = "a10f65f410000c000000";

    /// <summary><c>Character.AddEffectTagCompositeEffect</c> with the offroader's boost effect
    /// (5016 = <c>0x1398</c>), written three times exactly as <c>addEffectTag</c> passes it.</summary>
    private const string OracleAddEffectTagTurbo =
        "0f1501000000000000c098130000981300000000000000000000000000000000000098130000";

    private const string OracleRemoveEffectTagTurbo =
        "0f1601000000000000c09813000000000000";

    /// <summary>
    /// The <c>0xd8</c> tail's positionUpdate for a vehicle AT REST, packed by the reference:
    /// flags 0x00da, sequenceTime 0, position (3211.21, -32.06, 1475.09), all four motion fields
    /// zero. 19 bytes.
    /// </summary>
    private const string OraclePositionUpdateAtRest =
        "da0000000000000c33273364ac011200000000";

    /// <summary>
    /// <b>THE CROSS-PROOF.</b> The same block with the captured parachute's actual motion
    /// (verticalSpeed 1.57, horizontalSpeed 0.2) — and it comes out byte-identical to the 20 bytes
    /// the captured reference server put on the wire, 6/6 packets
    /// (<c>entities_layouts.md §1.1</c> offset 211). Capture and reference packer agree exactly,
    /// which is what licenses writing this block at all.
    /// </summary>
    private const string CapturedPositionUpdate =
        "da0000000000000c33273364ac01120000ea0410";

    /// <summary>The captured parachute's position, to feed the cross-proof.</summary>
    private static readonly (float X, float Y, float Z) CapturePosition = (3211.21f, -32.06f, 1475.09f);

    // ---- entry points -------------------------------------------------------------------------

    /// <summary>
    /// The boot line. Every writer in this family re-packed and compared to the TS 1087 oracle,
    /// in about a microsecond and with no world data — so a byte defect in the mount burst is
    /// caught at start-up rather than by a player who cannot get into a car.
    ///
    /// <para>
    /// It prints one line. A ⚠️ on that line means STOP: a mid-packet desync on 1087 is silent,
    /// and the symptom downstream is indistinguishable from "vehicles are not implemented".
    /// </para>
    /// </summary>
    public static void SelfCheck()
    {
        (string Name, byte[] Packet, string Oracle)[] cases =
        [
            ("Character.ManagedObject", ZoneMount.ManagedObject(Rider, Vehicle), OracleManagedObject),
            ("ClientUpdate.ManagedObjectResponseControl",
                ZoneMount.ManagedObjectResponseControl(Vehicle, true), OracleManagedObjectResponseControl),
            ("Vehicle.Owner", ZoneMount.Owner(Rider, Vehicle, VehicleDefinitionId), OracleOwner),
            ("Vehicle.Owner (cleared)", ZoneMount.OwnerCleared(Vehicle), OracleOwnerCleared),
            ("Mount.MountResponse", ZoneMount.MountResponse(Rider, Vehicle, 0, true), OracleMountResponseDriver),
            ("Vehicle.Occupy", ZoneMount.Occupy(Rider, Vehicle, VehicleDefinitionId, 0), OracleOccupyDriver),
            ("Vehicle.Occupy (cleared)", ZoneMount.OccupyCleared(Rider), OracleOccupyDismount),
            ("Vehicle.Engine", ZoneMount.Engine(Vehicle, true), OracleEngineOn),
            ("Vehicle.AutoMount", ZoneMount.AutoMount(Vehicle), OracleAutoMount),
            ("Mount.DismountResponse", ZoneMount.DismountResponse(Rider), OracleDismountResponse),
            ("Mount.SeatChangeResponse", ZoneMount.SeatChangeResponse(Rider, Vehicle, 2), OracleSeatChangeResponse),
            ("Vehicle.AccessType", ZoneMount.AccessType(Vehicle, 2), OracleAccessType),

            // ROUND 23 - the boost registration and the effect tag it drives.
            ("Abilities.SetVehicleActivatableAbilityManager (offroader)",
                ZoneVehicles.SetVehicleActivatableAbilityManager(
                    ZoneVehicleRegistry.VehicleIdOffroader),
                OracleVehicleAbilitiesOffroader),
            ("Abilities.SetVehicleActivatableAbilityManager (pickup)",
                ZoneVehicles.SetVehicleActivatableAbilityManager(
                    ZoneVehicleRegistry.VehicleIdPickup),
                OracleVehicleAbilitiesPickup),
            ("Vehicle.OwnerPassengerList", OwnerPassengerListFixture(), OracleOwnerPassengerList),
            ("Abilities.VehicleDeactivateAbility",
                ZoneVehicles.VehicleDeactivateAbility(1111141), OracleVehicleDeactivateAbility),
            ("Character.AddEffectTagCompositeEffect (turbo)",
                ZoneVehicles.AddEffectTag(Vehicle, ZoneVehicles.TurboEffectFor(
                    ZoneVehicleRegistry.VehicleIdOffroader)),
                OracleAddEffectTagTurbo),
            ("Character.RemoveEffectTagCompositeEffect (turbo)",
                ZoneVehicles.RemoveEffectTag(Vehicle, ZoneVehicles.TurboEffectFor(
                    ZoneVehicleRegistry.VehicleIdOffroader)),
                OracleRemoveEffectTagTurbo),

            // ROUND 23 - the passenger ENTRY, which is what the full-vehicle rebuild now carries.
            ("passengerSchema entry (named, byte 1)",
                PassengerEntry(Rider, "Driver", "Driver", 1), OraclePassengerNamedByte1),
            ("passengerSchema entry (named, seat 0)",
                PassengerEntry(Rider, "Driver", string.Empty, 0), OraclePassengerNamedSeat0),
            ("passengerSchema entry (anonymous, seat 2)",
                PassengerEntry(Rider, string.Empty, string.Empty, 2),
                OraclePassengerAnonymousSeat2),
        ];

        List<string> bad = [];

        foreach ((string name, byte[] packet, string oracle) in cases)
        {
            if (!string.Equals(
                    Convert.ToHexString(packet).ToLowerInvariant(), oracle, StringComparison.Ordinal))
            {
                bad.Add(name);
            }
        }

        Console.WriteLine(
            bad.Count == 0
                ? $"[MOUNT] self-check: {cases.Length}/{cases.Length} mount+vehicle packets "
                    + "byte-identical to the TS 1087 packer (0x89 has ZERO capture bytes, so that "
                    + $"packer IS the oracle). Enabled={ZoneMount.Enabled} "
                    + $"AutoStartEngine={ZoneMount.AutoStartEngine} "
                    + $"RelayVehicleMovement={ZoneMount.RelayVehicleMovement} "
                    + $"CaptureVehicleTail={ZoneVehicles.CaptureVehicleTail} "
                    + $"FullVehicleOccupants={ZoneVehicles.FullVehicleOccupants} "
                    + $"VehicleAbilities={ZoneVehicles.VehicleAbilities} "
                    + $"TurboBoost={ZoneVehicles.TurboBoost} "
                    + $"PassengerNames={ZoneMount.PassengerNames} "
                    + $"VehicleBoostEffectEcho={ZoneVehicleEffects.VehicleBoostEffectEcho} "
                    + $"VehicleReentryFix={ZoneMount.VehicleReentryFix}"
                : $"[MOUNT] ⚠️ self-check FAILED — {string.Join(", ", bad)} disagree with the TS "
                    + "1087 oracle. Do not click-test; re-run tools/tsoracle/vehicle-oracle.js.");

        // ROUND 34 (r34-parachute) — one line at boot so a click-test log says which chute wire
        // it is running before anybody jumps out of anything.
        ZoneChute.BootLine();

        // ROUND 35 (r35-parachute) — one line, beside round 34's, because the two are the same
        // report: the chute's own bodywork was round 34, the character access the drop's HUD
        // rebuild reads is round 35.
        ZoneDropAccess.BootLine();
    }

    /// <summary><c>--dump-vehicle &lt;dir&gt;</c>: every writer, one .bin each, with the oracle
    /// verdict printed next to it.</summary>
    public static void Dump(string directory)
    {
        Directory.CreateDirectory(directory);

        int index = 0;
        int failures = 0;

        void Emit(string name, byte[] packet, string? oracle)
        {
            string hex = Convert.ToHexString(packet).ToLowerInvariant();
            string verdict;

            if (oracle is null)
            {
                verdict = "NO ORACLE";
            }
            else if (string.Equals(hex, oracle, StringComparison.Ordinal))
            {
                verdict = "== TS 1087 oracle";
            }
            else
            {
                verdict = $"⚠️ MISMATCH — oracle {oracle}";
                failures++;
            }

            File.WriteAllBytes(
                Path.Combine(directory, $"vehicle_{index:00}_{name}.bin"), packet);
            Console.WriteLine($"[dump] vehicle_{index:00}_{name}  {packet.Length} B  {verdict}");
            Console.WriteLine($"[dump]   {hex}");
            index++;
        }

        Emit("managedobject_0x0f3b",
            ZoneMount.ManagedObject(Rider, Vehicle), OracleManagedObject);
        Emit("managedcontrol_grant_0x1139",
            ZoneMount.ManagedObjectResponseControl(Vehicle, control: true),
            OracleManagedObjectResponseControl);
        Emit("managedcontrol_release_0x1139",
            ZoneMount.ManagedObjectResponseControl(Vehicle, control: false),
            OracleManagedObjectReleaseControl);
        Emit("owner_0x8901",
            ZoneMount.Owner(Rider, Vehicle, VehicleDefinitionId), OracleOwner);
        Emit("owner_cleared_0x8901",
            ZoneMount.OwnerCleared(Vehicle), OracleOwnerCleared);
        Emit("mountresponse_driver_0x7102",
            ZoneMount.MountResponse(Rider, Vehicle, 0, isDriver: true), OracleMountResponseDriver);
        Emit("mountresponse_passenger_0x7102",
            ZoneMount.MountResponse(Rider, Vehicle, 2, isDriver: false),
            OracleMountResponsePassenger);
        Emit("occupy_driver_0x8902",
            ZoneMount.Occupy(Rider, Vehicle, VehicleDefinitionId, 0), OracleOccupyDriver);
        Emit("occupy_passenger_0x8902",
            ZoneMount.Occupy(Rider, Vehicle, VehicleDefinitionId, 2), OracleOccupyPassenger);
        Emit("occupy_cleared_0x8902",
            ZoneMount.OccupyCleared(Rider), OracleOccupyDismount);
        Emit("engine_on_0x891b", ZoneMount.Engine(Vehicle, on: true), OracleEngineOn);
        Emit("engine_off_0x891b", ZoneMount.Engine(Vehicle, on: false), OracleEngineOff);
        Emit("automount_0x8919", ZoneMount.AutoMount(Vehicle), OracleAutoMount);
        Emit("dismountresponse_0x7104",
            ZoneMount.DismountResponse(Rider), OracleDismountResponse);
        Emit("seatchangeresponse_0x710b",
            ZoneMount.SeatChangeResponse(Rider, Vehicle, 2), OracleSeatChangeResponse);
        Emit("accesstype_0x891c", ZoneMount.AccessType(Vehicle, 2), OracleAccessType);

        // ROUND 25. The oracle here is not the TS packer — it is the REFERENCE SESSION's own
        // 207-byte packet, the only 0x8e00 it sent in eight minutes (line 7206), reproduced with
        // the parachute's guid and its FUEL 10,000 / CONDITION 100,000 rows.
        Emit("vehicleresources_0x8e00",
            ZoneVehicles.Resources(0xf4a6e5790fa0d702UL, 10_000, 100_000),
            ReferenceVehicleResourceEvent);

        // ---- ROUND 23 ----------------------------------------------------------------------
        Emit("abilities_offroader_0xa106",
            ZoneVehicles.SetVehicleActivatableAbilityManager(
                ZoneVehicleRegistry.VehicleIdOffroader),
            OracleVehicleAbilitiesOffroader);
        Emit("abilities_pickup_0xa106",
            ZoneVehicles.SetVehicleActivatableAbilityManager(ZoneVehicleRegistry.VehicleIdPickup),
            OracleVehicleAbilitiesPickup);
        Emit("ownerpassengerlist_0x891f", OwnerPassengerListFixture(), OracleOwnerPassengerList);
        Emit("vehicledeactivateability_0xa10f",
            ZoneVehicles.VehicleDeactivateAbility(1111141), OracleVehicleDeactivateAbility);
        Emit("addeffecttag_turbo_0x0f15",
            ZoneVehicles.AddEffectTag(
                Vehicle, ZoneVehicles.TurboEffectFor(ZoneVehicleRegistry.VehicleIdOffroader)),
            OracleAddEffectTagTurbo);
        Emit("removeeffecttag_turbo_0x0f16",
            ZoneVehicles.RemoveEffectTag(
                Vehicle, ZoneVehicles.TurboEffectFor(ZoneVehicleRegistry.VehicleIdOffroader)),
            OracleRemoveEffectTagTurbo);
        Emit("passenger_entry_named_byte1",
            PassengerEntry(Rider, "Driver", "Driver", 1), OraclePassengerNamedByte1);
        Emit("passenger_entry_named_seat0",
            PassengerEntry(Rider, "Driver", string.Empty, 0), OraclePassengerNamedSeat0);
        Emit("passenger_entry_anonymous_seat2",
            PassengerEntry(Rider, string.Empty, string.Empty, 2), OraclePassengerAnonymousSeat2);

        // The 0xd8 lightweight for a runtime offroader, so the corrected 40-byte tail is visible
        // as bytes and not only as a length.
        ZoneVehicleRegistry.Reset();
        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader,
            CapturePosition.X, CapturePosition.Y, CapturePosition.Z);
        byte[] lightweight = ZoneVehicles.Lightweight(car);
        Emit("addlightweightvehicle_0xd8", lightweight, oracle: null);

        // ROUND 23 - the 0xdc rebuild, empty and occupied, side by side. The DIFFERENCE between
        // these two files is the whole of symptom #7: an empty passengers array is what the
        // client was rebuilding its occupant state from.
        byte[] emptyFull = ZoneFullEntity.FullVehicle(car.TransientId, car.CharacterId);
        Emit("lightweighttofullvehicle_empty_0xdc", emptyFull, oracle: null);
        car.Seats[0] = Rider;
        car.EngineOn = true;
        byte[] occupiedFull = ZoneVehicles.FullVehicle(car);
        car.Seats[0] = 0;
        car.EngineOn = false;
        Emit("lightweighttofullvehicle_occupied_0xdc", occupiedFull, oracle: null);
        Console.WriteLine(
            $"[dump] 0xdc empty {emptyFull.Length} B -> occupied {occupiedFull.Length} B "
                + $"(+{occupiedFull.Length - emptyFull.Length}: engineState 0->6 and one "
                + "passengerSchema entry). Round 22 always sent the empty form.");

        Console.WriteLine(
            $"[dump] 0xd8 is {lightweight.Length} B — the capture's parachute was 235 B "
                + "(195 shared NPC body + 40 tail). A 222 B packet here means "
                + "ZoneVehicles.CaptureVehicleTail is off.");

        failures += TailCrossProof(lightweight);

        Console.WriteLine(
            failures == 0
                ? "[dump] every packet with a TS 1087 oracle is byte-identical to it."
                : $"[dump] ⚠️ {failures} packet(s) DISAGREE with the oracle — see the lines above.");
    }

    /// <summary>
    /// The <c>0xd8</c> tail's positionUpdate, cross-checked two ways: the AT-REST block this
    /// server writes against the reference packer's, and the CAPTURED block against the bytes the
    /// captured reference server actually sent.
    /// </summary>
    private static int TailCrossProof(byte[] lightweight)
    {
        if (!ZoneVehicles.CaptureVehicleTail)
        {
            Console.WriteLine(
                "[dump] CaptureVehicleTail is OFF — the 7-byte empty tail is being written; "
                    + "skipping the cross-proof.");
            return 0;
        }

        // The block sits 4 bytes (the trailing empty string) from the end of the packet, and is
        // 19 bytes long for an at-rest vehicle. Locating it by search rather than by offset keeps
        // this honest if the body ever changes length.
        byte[] expected = Convert.FromHexString(OraclePositionUpdateAtRest);
        bool found = lightweight.AsSpan().IndexOf(expected.AsSpan()) >= 0;

        Console.WriteLine(
            found
                ? "[dump] 0xd8 tail positionUpdate == the TS packer's at-rest block "
                    + OraclePositionUpdateAtRest
                : "[dump] ⚠️ 0xd8 tail positionUpdate NOT FOUND — expected "
                    + OraclePositionUpdateAtRest);

        Console.WriteLine(
            "[dump] capture cross-proof: feeding the recorded chute's own motion through the "
                + "reference packer yields " + CapturedPositionUpdate
                + ", which is byte-for-byte the wire block at offset 211 of all six captured "
                + "0xd8 packets. Capture and reference agree; that is why this block is written.");

        return found ? 0 : 1;
    }

    /// <summary>
    /// <c>--selftest-vehicle</c>: the mount state machine, driven end to end against two synthetic
    /// sessions and no socket. Spawn a car, F to enter as driver, a second player takes a
    /// passenger seat, the driver's client rebuilds the vehicle (the state-wipe law), a managed
    /// position update is relayed, both dismount. Every packet is printed in order with its hex.
    /// </summary>
    public static void SelfTest()
    {
        Console.WriteLine(
            "[MOUNT] self-test: two synthetic sessions, no socket, real dispatch path. "
                + $"Enabled={ZoneMount.Enabled} AutoStartEngine={ZoneMount.AutoStartEngine} "
                + $"RelayVehicleMovement={ZoneMount.RelayVehicleMovement} "
                + $"CaptureVehicleTail={ZoneVehicles.CaptureVehicleTail} "
                + $"FullVehicleOccupants={ZoneVehicles.FullVehicleOccupants} "
                + $"VehicleAbilities={ZoneVehicles.VehicleAbilities} "
                + $"TurboBoost={ZoneVehicles.TurboBoost} "
                + $"PassengerNames={ZoneMount.PassengerNames}");

        ZoneVehicleRegistry.Reset();

        ZoneSession driver = FakeSession(41001, 0xAAAA_0000_0000_0001, "Driver");
        ZoneSession passenger = FakeSession(41002, 0xBBBB_0000_0000_0002, "Passenger");
        int failures = 0;

        try
        {
            PlayerRegistry.Add(driver);
            PlayerRegistry.Add(passenger);

            VehicleInstance car = ZoneVehicleRegistry.Spawn(
                ZoneVehicleRegistry.VehicleIdOffroader, 100f, 30f, 200f);
            driver.SpawnedEntities.Add(car.CharacterId);
            passenger.SpawnedEntities.Add(car.CharacterId);

            Console.WriteLine(
                $"[MOUNT] step 0 — spawned {car.Name} 0x{car.CharacterId:x16} transient="
                    + $"{car.TransientId} with {car.SeatCount} seats");
            byte[] carLightweight = ZoneVehicles.Lightweight(car);
            Walk("AddLightweightVehicle", [carLightweight]);

            // ROUND 23 - flags2 bit 4 is the client's COLLIDABLE switch (world-fidelity's Ghidra
            // pass; the same function Character.SetCollidable calls). A car sent with 0 is a car
            // you walk through, exactly as the round-22 doors were.
            failures += Expect(
                ZoneVehicles.Flags2For(car.VehicleId)
                    == (ZoneVehicles.VehiclesCollidable ? ZoneNpcs.Collidable : (byte)0),
                $"a CAR carries flags2 = {ZoneVehicles.Flags2For(car.VehicleId)} "
                    + "(bit 4 = collidable)");
            failures += Expect(
                ZoneVehicles.Flags2For(ZoneVehicleRegistry.VehicleIdParachute) == 0,
                "a PARACHUTE carries flags2 = 0 - you should not bump into your own canopy, and "
                    + "0 is what 6/6 captured chutes carry");

            // --- 1. driver presses F ---------------------------------------------------------
            List<byte[]> mount = ZoneMount.MountRequest(driver, car.CharacterId);
            Walk("driver mounts (F)", mount);

            failures += Expect(car.Seats[0] == driver.Character.CharacterId,
                "driver holds seat 0");
            failures += Expect(driver.MountedVehicle == car.CharacterId,
                "session records the mounted vehicle");
            failures += Expect(car.ManagedBy == driver.Character.CharacterId,
                "driver manages the vehicle object");
            failures += Expect(car.EngineOn == ZoneMount.AutoStartEngine,
                $"engine matches AutoStartEngine ({ZoneMount.AutoStartEngine})");
            failures += Expect(
                Starts(mount, [0x0f, 0x3b]) && Starts(mount, [0x11, 0x39, 0x00])
                    && Starts(mount, [0x89, 0x01]) && Starts(mount, [0x71, 0x02])
                    && Starts(mount, [0x89, 0x02]),
                "burst carries ManagedObject / control / Owner / MountResponse / Occupy");

            // ROUND 23 - #13 "cannot boost". The client cannot activate an ability it was never
            // told about; round 22 sent zero 0xa1 packets in either direction, all session.
            failures += Expect(
                !ZoneVehicles.VehicleAbilities || Starts(mount, [0xa1, 0x06]),
                "burst registers the vehicle's activatable abilities (0xa106) - THE BOOST KEY");
            failures += Expect(
                !ZoneVehicles.VehicleAbilities
                    || Find(mount, [0xa1, 0x06]) is { } abil
                        && Contains(abil, ZoneVehicles.TurboAbilityFor(car.VehicleId)),
                $"the abilities packet carries this vehicle's own turbo id "
                    + $"({ZoneVehicles.TurboAbilityFor(car.VehicleId)})");

            // ROUND 23 - #7/#13 "the occupant list". Occupy must name the rider WITH the seat
            // byte; an empty passengers array is what starves the client's possession gate.
            byte[] occupy = Find(mount, [0x89, 0x02])!;
            failures += Expect(occupy.Length == 108 + NameCost(driver),
                $"Vehicle.Occupy is {occupy.Length} B - 108 plus the identity name, never the "
                    + "51 B empty-passenger form");
            failures += Expect(Contains(occupy, driver.Character.CharacterId),
                "Vehicle.Occupy carries the rider's characterId in the passengers array");
            failures += Expect(
                !ZoneMount.PassengerNames || ContainsText(occupy, "Driver"),
                "Vehicle.Occupy names the occupant (identity.characterName), as the reference does");

            // --- 2. passenger presses F on the same car --------------------------------------
            List<byte[]> ride = ZoneMount.MountRequest(passenger, car.CharacterId);
            Walk("passenger mounts (F)", ride);

            failures += Expect(car.Seats[1] == passenger.Character.CharacterId,
                "passenger took seat 1, not the driver's");
            failures += Expect(!Starts(ride, [0x89, 0x01]),
                "a passenger gets NO Vehicle.Owner (driver-only, per mountVehicle)");
            failures += Expect(!Starts(ride, [0x0f, 0x3b]),
                "a passenger does NOT take over the managed object");

            // --- 3. the client rebuilds the vehicle: the state-wipe law ----------------------
            List<byte[]> rebuild =
                ZoneMount.OnVehicleFullDataRequest(driver, car.CharacterId);
            Walk("driver's lightweight->full rebuild", rebuild);

            failures += Expect(Starts(rebuild, [0xdc]),
                "the rebuild is answered with LightweightToFullVehicle");
            failures += Expect(Starts(rebuild, [0x89, 0x19]),
                "the re-feed re-arms Vehicle.AutoMount (includeAutoMount: true)");
            failures += Expect(Starts(rebuild, [0x89, 0x02]),
                "the re-feed repeats Vehicle.Occupy — the wiped possession state");
            failures += Expect(
                !ZoneVehicles.VehicleAbilities || Starts(rebuild, [0xa1, 0x06]),
                "the re-feed repeats the abilities registration (round-9 HANDOFF: this packet is "
                    + "part of the click-proven invisible-rider fix)");

            // ⚠️ ROUND 23 HEADLINE. The 0xdc rebuild is what the client asks for the instant a
            // mount is pending, and round 22 answered it with `passengers count = 0`. That is the
            // empty occupant list behind "rider state 0000000000000000", the five
            // Vehicle.CurrentMoveMode alarms and the 184 rad/s PhysX free body.
            byte[] full = Find(rebuild, [0xdc])!;
            failures += Expect(
                !ZoneVehicles.FullVehicleOccupants
                    || Contains(full, driver.Character.CharacterId),
                "LightweightToFullVehicle carries the DRIVER in its passengers array");
            failures += Expect(
                !ZoneVehicles.FullVehicleOccupants
                    || Contains(full, passenger.Character.CharacterId),
                "LightweightToFullVehicle carries the PASSENGER too");
            failures += Expect(
                !ZoneVehicles.FullVehicleOccupants
                    || full.Length > ZoneFullEntity.FullVehicle(
                        car.TransientId, car.CharacterId).Length,
                "the occupied 0xdc is longer than the empty one it replaced "
                    + $"({full.Length} B vs "
                    + $"{ZoneFullEntity.FullVehicle(car.TransientId, car.CharacterId).Length} B)");

            // --- 3b. BOOST ------------------------------------------------------------------
            List<byte[]> boostOn = ZoneMount.OnAbilities(
                driver, InitAbility(ZoneVehicles.TurboAbilityFor(car.VehicleId)));
            Walk("driver presses BOOST (Abilities.InitAbility)", boostOn);

            failures += Expect(!ZoneVehicles.TurboBoost || car.TurboOn,
                "the vehicle now carries its turbo effect tag "
                    + $"({ZoneVehicles.TurboEffectFor(car.VehicleId)})");
            failures += Expect(
                !ZoneVehicles.TurboBoost || ReceivedContains(
                    passenger, ZoneVehicles.AddEffectTag(
                        car.CharacterId, ZoneVehicles.TurboEffectFor(car.VehicleId))),
                "the other player was told about the boost (Character.AddEffectTagCompositeEffect)");

            List<byte[]> boostOff = ZoneMount.OnAbilities(
                driver, UninitAbility(ZoneVehicles.TurboAbilityFor(car.VehicleId)));
            Walk("driver releases BOOST (Abilities.UninitAbility)", boostOff);

            failures += Expect(!car.TurboOn, "the turbo tag is gone again");
            failures += Expect(
                !ZoneVehicles.TurboBoost || Starts(boostOff, [0xa1, 0x0f]),
                "release is answered with Abilities.VehicleDeactivateAbility, as the reference does");

            List<byte[]> boostByRider = ZoneMount.OnAbilities(
                passenger, InitAbility(ZoneVehicles.TurboAbilityFor(car.VehicleId)));
            failures += Expect(boostByRider.Count == 0 && !car.TurboOn,
                "a PASSENGER cannot boost - only the driver's abilities are processed");

            // --- 4. the AutoMount ECHO: answer WITHOUT another AutoMount ---------------------
            byte[] echo = AutoMountEcho(car.CharacterId);
            List<byte[]> answer = ZoneMount.OnAutoMount(driver, echo);
            Walk("client's AutoMount echo (mount-completion request)", answer);

            failures += Expect(answer.Count > 0,
                "the echo is ANSWERED — silence starves the client (round-10 law)");
            failures += Expect(!Starts(answer, [0x89, 0x19]),
                "the answer carries NO AutoMount — a second one would echo-loop");

            // --- 5. driving: managed position in, 0x79 out -----------------------------------
            byte[] managed = ManagedPosition(car.TransientId, 111f, 31f, 222f);
            _ = ZoneMount.OnManagedPosition(driver, managed);

            failures += Expect(
                MathF.Abs(car.X - 111f) < 0.02f && MathF.Abs(car.Z - 222f) < 0.02f,
                $"the server tracked the vehicle to ({car.X:0.00}, {car.Y:0.00}, {car.Z:0.00})");
            failures += Expect(
                MathF.Abs(passenger.PlayerX - 111f) < 0.02f,
                "the passenger's position rode along with the car");

            byte[] relayed = managed.ToArray();
            relayed[0] = 0x79;
            failures += Expect(
                !ZoneMount.RelayVehicleMovement || ReceivedContains(passenger, relayed),
                "the passenger received the update relayed as 0x79, body byte-identical");

            // --- 6. everybody out ------------------------------------------------------------
            Walk("passenger dismounts", ZoneMount.Dismount(passenger));
            List<byte[]> out0 = ZoneMount.Dismount(driver);
            Walk("driver dismounts", out0);

            failures += Expect(car.OccupiedSeats() == 0, "the car is empty");
            failures += Expect(!car.EngineOn, "the last one out stopped the engine");
            failures += Expect(driver.MountedVehicle == 0, "the session forgot the vehicle");
            failures += Expect(Starts(out0, [0x71, 0x04]),
                "dismount sends Mount.DismountResponse (the capture-proven 24 B packet)");
            failures += Expect(Starts(out0, [0x89, 0x02]),
                "dismount sends the cleared Vehicle.Occupy");
            failures += Expect(Find(out0, [0x89, 0x02])!.Length == 51,
                "the cleared Occupy is the 51 B empty-passenger form - the ONE place an empty "
                    + "passengers array is correct");
            failures += Expect(Starts(out0, [0x11, 0x39, 0x00]) && Starts(out0, [0x89, 0x01]),
                "dismount releases managed control and clears Vehicle.Owner");

            // The exit key: the client only emits 0x71 0x03 once its own exit-point search
            // passes (Ghidra FUN_1406d3b60 -> FUN_140922380). This is the server half - the
            // handler that answers it - driven through the real dispatch path.
            List<byte[]> reMount = ZoneMount.MountRequest(driver, car.CharacterId);
            failures += Expect(reMount.Count > 0, "the driver can get back in after exiting");
            List<byte[]> viaRequest = ZoneMount.OnMount(driver, DismountRequest());
            Walk("client presses the exit key (Mount.DismountRequest 0x71 0x03)", viaRequest);
            failures += Expect(
                Starts(viaRequest, [0x71, 0x04]) && driver.MountedVehicle == 0,
                "0x71 0x03 is answered with DismountResponse and the seat is released");

            // And the second exit route the client uses, Vehicle.Dismiss.
            _ = ZoneMount.MountRequest(driver, car.CharacterId);
            List<byte[]> viaDismiss = ZoneMount.OnVehicle(driver, Dismiss());
            failures += Expect(
                Starts(viaDismiss, [0x71, 0x04]) && driver.MountedVehicle == 0,
                "Vehicle.Dismiss (0x89 0x18) also gets the player out");

            // ====================================================================================
            // ROUND 25 — THE REFERENCE SESSION, REPLAYED: enter -> drive -> EXIT.
            // ====================================================================================
            failures += ReferenceEnterDriveExit(driver);

            // ====================================================================================
            // ROUND 27 — the exit that is instantly undone, and the vehicle body both oracles
            // agree on.
            // ====================================================================================
            failures += PostExitGraceAndBody(driver);

            // ====================================================================================
            // ROUND 34 — the boost that worked once, and the re-entry that was refused.
            // ====================================================================================
            failures += Round34BoostAndReentry(driver);

            // ====================================================================================
            // ROUND 35 — the fence that would not break and the fuel that would not burn.
            // ====================================================================================
            failures += Round35DestructiblesAndResources(driver);

            // --- 7. the parachute path -------------------------------------------------------
            List<byte[]> drop = ZoneMount.DeployParachute(driver, 3048.44f, 1499.67f, 1351.47f);
            Walk("DeployParachute (the match drop API)", drop);

            failures += Expect(drop.Count == 3 && drop[0][0] == 0xd8 && drop[^1][0] == 0x89
                    && drop[^1][1] == 0x19,
                "the drop burst is AddLightweightVehicle, full vehicle, then Vehicle.AutoMount");
            failures += Expect(driver.ParachuteGuid != 0,
                "the session records its chute for the match manager");

            VehicleInstance? chute = ZoneVehicleRegistry.GetOrAdopt(driver.ParachuteGuid);
            failures += Expect(chute is { SeatCount: 1 }, "a parachute has exactly one seat");
            failures += Expect(chute is { Fuel: 10_000 },
                "a parachute spawns at 10,000 fuel — 7,500 renders a 75% bar and a "
                    + "'missing parts / out of fuel' banner");

            byte[] chuteEcho = AutoMountEcho(driver.ParachuteGuid);
            List<byte[]> chuteMount = ZoneMount.OnAutoMount(driver, chuteEcho);
            Walk("client answers the chute AutoMount", chuteMount);

            failures += Expect(chute!.SeatOf(driver.Character.CharacterId) == 0,
                "the player is now hanging from the chute in seat 0");
            failures += Expect(!chute.EngineOn,
                "a parachute NEVER starts an engine, AutoStartEngine or not");

            // ⚠️ #7 "invisible in the parachute", asserted directly: the chute's own rebuild must
            // hand the client an occupant list with the rider in it.
            List<byte[]> chuteRebuild =
                ZoneMount.OnVehicleFullDataRequest(driver, driver.ParachuteGuid);
            Walk("the chute's lightweight->full rebuild", chuteRebuild);
            byte[] chuteFull = Find(chuteRebuild, [0xdc])!;
            failures += Expect(
                !ZoneVehicles.FullVehicleOccupants
                    || Contains(chuteFull, driver.Character.CharacterId),
                "the chute's LightweightToFullVehicle carries the RIDER - this is the byte-level "
                    + "difference between a body in the harness and a grey box under the risers");

            // Landing: the chute dismount must actually get them out and despawn the chute.
            ulong chuteGuid = driver.ParachuteGuid;
            bool chuteWasSpawned = driver.SpawnedEntities.Contains(chuteGuid);

            List<byte[]> landing = ZoneMount.OnMount(driver, DismountRequest());
            Walk("landing (DismountRequest under the canopy)", landing);
            failures += Expect(Starts(landing, [0x71, 0x04]) && driver.MountedVehicle == 0,
                "the chute is dismounted on landing");
            failures += Expect(ZoneMount.DismountedFromParachute(driver),
                "the match manager's landing signal reads true");

            // ROUND 24, composite-effect. The landing burst must TELL THE CLIENT the chute is
            // gone. Round 23 dropped it from the server registry and said nothing, and the client
            // held the entity for the rest of the session: from the dismount line onward,
            // 49,190 of the 68,164 lines in that session's GameMessages.log are
            // `Failed to QueueCompositeEffectAtLocation … missing effect definition for Id #0!`,
            // at frame rate, with nothing else in between.
            byte[]? chuteRemoval = null;

            foreach (byte[] packet in landing)
            {
                if (packet.Length >= 10 && packet[0] == 0x0f && packet[1] == 0x01
                    && BitConverter.ToUInt64(packet, 2) == chuteGuid)
                {
                    chuteRemoval = packet;
                }
            }

            failures += Expect(
                !ZoneMount.DespawnLandedParachute || chuteRemoval is not null,
                "the landing burst carries Character.RemovePlayer (0x0f01) FOR THE CHUTE'S OWN "
                    + "GUID — without it the client keeps a riderless mounted entity forever "
                    + "(ZoneMount.DespawnLandedParachute)");

            failures += Expect(
                !ZoneMount.DespawnLandedParachute
                    || !chuteWasSpawned
                    || !driver.SpawnedEntities.Contains(chuteGuid),
                "the chute is dropped from the rider's spawned set, so the world streamer cannot "
                    + "resurrect it");

            failures += Expect(
                driver.ParachuteGuid == chuteGuid,
                "ParachuteGuid SURVIVES the despawn — it is the match manager's landing signal, "
                    + "and clearing it would silently cancel the fall-damage re-arm, the phase "
                    + "advance and the equipment re-assert");

            List<byte[]> drop2 = ZoneMount.DeployParachute(driver, 0f, 1499.67f, 0f);
            _ = ZoneMount.OnAutoMount(driver, AutoMountEcho(driver.ParachuteGuid));
            _ = drop2;

            _ = ZoneMount.Dismount(driver);
            failures += Expect(!ZoneVehicleRegistry.TryGet(driver.ParachuteGuid, out _),
                "the landed chute is despawned — ghost chutes haunt later sessions");

            // ====================================================================================
            // ROUND 24 — THE ENTRY/EXIT SELECT. One key press, one decision; and the press is a
            // second exit route the client's own VehicleCannotExit predicate cannot veto.
            // ====================================================================================

            Console.WriteLine(
                "[VEHENTRY] self-test: interact-select — "
                    + $"VehicleSelectRoute={ZoneMount.VehicleSelectRoute} "
                    + $"VehicleSelectDedupe={ZoneMount.VehicleSelectDedupe} "
                    + $"({ZoneMount.VehicleSelectDedupeMs} ms) "
                    + $"NeverInteractOutOfParachute={ZoneMount.NeverInteractOutOfParachute} "
                    + $"EntryProbe={EntryProbe}");

            VehicleInstance entryCar = ZoneVehicleRegistry.Spawn(
                ZoneVehicleRegistry.VehicleIdPickup, 300f, 30f, 400f);
            driver.SpawnedEntities.Add(entryCar.CharacterId);
            ulong driverId = driver.Character.CharacterId;

            // A vehicle is recognised in every guid space; a loot guid is not one.
            failures += Expect(ZoneMount.IsVehicleGuid(entryCar.CharacterId),
                "IsVehicleGuid claims a runtime vehicle");
            failures += Expect(!ZoneMount.IsVehicleGuid(0xa000000000002d64UL),
                "IsVehicleGuid does NOT claim a loot guid — 0xa000000000002d64 is the exact guid "
                    + "every interaction packet in the 18:05 session actually named");
            failures += Expect(
                !ZoneMount.TryVehicleSelect(driver, 0xa000000000002d64UL, "selftest", out _),
                "TryVehicleSelect declines a loot guid so the loot path still gets it");

            // Press 1 — get in.
            ZoneMount.ForgetSelect(driverId);
            List<byte[]> press1 = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");
            Walk("interact press 1 (empty car)", press1);
            failures += Expect(driver.MountedVehicle == entryCar.CharacterId,
                "interact on a parked car SEATS the player");
            failures += Expect(Starts(press1, [ZoneMount.MountBase, 0x02]) || press1.Count > 0,
                "the mount burst is emitted");

            // The SAME press arriving again as the other sub — PlayerSelect then InteractRequest,
            // which is what the real client did at 18:05 (0915000…642d… then 090700642d…).
            List<byte[]> samePress = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");
            failures += Expect(
                !ZoneMount.VehicleSelectDedupe || samePress.Count == 0,
                "the SECOND packet of one key press is ignored — otherwise PlayerSelect seats you "
                    + "and InteractRequest immediately throws you back out");
            failures += Expect(driver.MountedVehicle == entryCar.CharacterId,
                "…and the player is still in the car after that echo");

            // Press 2 — get out. This is the exit that does not ask the client's permission.
            ZoneMount.ForgetSelect(driverId);
            List<byte[]> press2 = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");
            Walk("interact press 2 (seated)", press2);
            failures += Expect(
                !ZoneMount.VehicleSelectRoute || driver.MountedVehicle == 0,
                "interact while SEATED dismounts — the exit route that bypasses the client's own "
                    + "FUN_140922380 predicate, which refused ten times in the round-22 session");
            failures += Expect(
                !ZoneMount.VehicleSelectRoute
                    || Find(press2, [ZoneMount.MountBase, 0x04]) is not null,
                "…and it emits Mount.DismountResponse (0x71 0x04), the capture-proven 24-byte form");

            // Press 3 — get back in. The round trip must be repeatable, not one-shot.
            ZoneMount.ForgetSelect(driverId);
            _ = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");
            failures += Expect(driver.MountedVehicle == entryCar.CharacterId,
                "interact seats the player again — the select is a toggle, not a one-shot");

            ZoneMount.ForgetSelect(driverId);
            _ = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");

            // ---- Mount.MountRequest 0x71 0x01, the client's OWN entry packet ------------------
            // Round 23 logged it "no handler, ignored". The reference is no help — its table has
            // ["Mount.MountRequest", 0x7101, {}], an empty schema it never parses — so the layout
            // comes from the client's own writer FUN_140467c10.
            _ = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");   // get out
            ZoneMount.ForgetSelect(driverId);
            failures += Expect(driver.MountedVehicle == 0, "…and out again before the 0x71 test");

            List<byte[]> byPacket = ZoneMount.OnMount(driver, ClientMountRequest(entryCar.CharacterId, 0));
            Walk("c2s Mount.MountRequest 0x71 0x01", byPacket);
            failures += Expect(
                !ZoneMount.HandleClientMountRequest
                    || driver.MountedVehicle == entryCar.CharacterId,
                "the client's OWN Mount.MountRequest (0x71 0x01) seats the player — this is the "
                    + "mouse-CLICK and automount entry route (FUN_1403d2040 / FUN_14051e910 -> "
                    + "FUN_140467c10), and round 23 dropped it on the floor");

            ZoneMount.ForgetSelect(driverId);
            _ = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");   // get out
            ZoneMount.ForgetSelect(driverId);

            failures += Expect(
                ZoneMount.OnMount(driver, ClientMountRequest(0xa000000000002d64UL, 0)).Count == 0
                    && driver.MountedVehicle == 0,
                "a Mount.MountRequest naming a LOOT guid is ignored, not mounted");

            failures += Expect(
                ZoneMount.OnMount(driver, [ZoneMount.MountBase, ZoneMount.MountRequestSub, 0x00]).Count == 0,
                "a truncated Mount.MountRequest is ignored rather than read past its end");

            ZoneMount.ForgetSelect(driverId);

            // The parachute guard: interact must NEVER cut a descending player loose.
            _ = ZoneMount.DeployParachute(driver, 0f, 1499.67f, 0f);
            _ = ZoneMount.OnAutoMount(driver, AutoMountEcho(driver.ParachuteGuid));
            ZoneMount.ForgetSelect(driverId);
            List<byte[]> midAir = ZoneMount.OnVehicleSelect(driver, entryCar.CharacterId, "selftest");
            failures += Expect(
                !ZoneMount.NeverInteractOutOfParachute
                    || (midAir.Count == 0 && driver.MountedVehicle == driver.ParachuteGuid),
                "interact under the canopy is REFUSED — the chute is released by landing, not by "
                    + "the interact key");

            _ = ZoneMount.OnMount(driver, DismountRequest());
            ZoneMount.ForgetSelect(driverId);
        }
        finally
        {
            PlayerRegistry.Remove(driver.Remote);
            PlayerRegistry.Remove(passenger.Remote);
            ZoneVehicleRegistry.Reset();
        }

        failures += PlacementChecks();
        failures += EntryPredicateChecks();
        failures += Round33CaptureChecks();
        failures += ZoneChute.SelfTestChecks(
            () => FakeSession(41003, 0xCCCC_0000_0000_0003, "Pilot"),
            AutoMountEcho,
            Expect);

        Console.WriteLine(
            failures == 0
                ? "[MOUNT] self-test OK — mount, passengers, rebuild re-feed, AutoMount echo, "
                    + "movement relay, dismount, the interact-select toggle, the parachute and "
                    + "the round-24 placement guarantee all behave."
                : $"[MOUNT] ⚠️ self-test FAILED on {failures} assertion(s).");
    }

    /// <summary>
    /// <b>ROUND 33 (r33-vehicles) — every claim this round takes from the 2026-08-22 ADMIN
    /// capture, asserted against the bytes we now write.</b>
    ///
    /// <para>
    /// The capture is the OBSERVER view of a remote driver and a remote passenger
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>, plus the parked lobby car
    /// in <c>packets_1118_62892.log</c>) — the two-player vehicle visibility this project has
    /// never had a recording of. Every assertion below names the line it comes from.
    /// </para>
    /// </summary>
    private static int Round33CaptureChecks()
    {
        Console.WriteLine(
            "[R33] capture checks — "
                + $"SpawnMountState={ZoneVisibility.SpawnMountState} "
                + $"MovementVersionBroadcast={ZoneVisibility.MovementVersionBroadcast} "
                + $"VehicleStreamInParts={ZoneContainers.VehicleStreamInParts} "
                + $"VehicleStreamInFullGroup={ZoneMount.VehicleStreamInFullGroup} "
                + $"VehicleStreamInIsLightweightOnly={ZoneWorldStream.VehicleStreamInIsLightweightOnly} "
                + $"FullVehicleResources={ZoneVehicles.FullVehicleResources} "
                + $"FullVehicleEngineStateZero={ZoneVehicles.FullVehicleEngineStateZero} "
                + $"CaptureFullTank={ZoneVehicleRegistry.CaptureFullTank} "
                + $"CaptureVehicleUnknownDword14={ZoneVehicles.CaptureVehicleUnknownDword14} "
                + $"CaptureParkedVehicleTail={ZoneVehicles.CaptureParkedVehicleTail} "
                + $"ReferenceDismountViewerOrder={ZoneMount.ReferenceDismountViewerOrder} "
                + $"SeatedRidersOwnPosition={ZoneMount.SeatedRidersOwnPosition} "
                + $"ReadPosAndRotPosition={ZonePositionUpdate.ReadPosAndRotPosition} "
                + $"InventoryFreezeSpeed={ZoneMovement.InventoryFreezeSpeed}");

        int failures = 0;

        failures += Round33FreezeBytes();
        failures += Round33PosAndRot();
        failures += Round33VehicleBytes();
        failures += Round42VehicleCatalog();
        failures += Round33SpawnAndExit();

        Console.WriteLine(
            failures == 0
                ? "[R33] every round-33 capture claim holds on our wire."
                : $"[R33] ⚠️ {failures} round-33 assertion(s) FAILED.");

        return failures;
    }

    /// <summary>
    /// The inventory freeze, byte for byte. the reference's ten <c>1120</c> packets are only two distinct
    /// values (<c>packets_1119_53544.log</c> lines 4958, 5762, 5853, 5909, 6456, 6836, 7067, 7511,
    /// 8164, 8451).
    /// </summary>
    private static int Round33FreezeBytes()
    {
        const string CapturedFreeze = "112000bd37863501";   // 1.0e-6, window OPEN
        const string CapturedThaw = "11200000247449" + "01";  // 1.0e6, window CLOSE

        string freeze = Convert.ToHexString(ZoneMovement.InventoryFreeze(true)).ToLowerInvariant();
        string thaw = Convert.ToHexString(ZoneMovement.InventoryFreeze(false)).ToLowerInvariant();

        Console.WriteLine($"[R33]   1120 open  ours {freeze}  capture {CapturedFreeze}");
        Console.WriteLine($"[R33]   1120 close ours {thaw}  capture {CapturedThaw}");

        int failures = 0;

        failures += Expect(
            freeze == CapturedFreeze,
            "ClientUpdate.ModifyMovementSpeed 1.0e-6 on an inventory/Tab window OPEN is the reference's eight "
                + "bytes exactly — trailing 01, an ADD, not a movement version");
        failures += Expect(
            thaw == CapturedThaw,
            "...and 1.0e6 on CLOSE, trailing 01 again: he un-roots by multiplying the reciprocal "
                + "in, never by removing the node he pushed");

        return failures;
    }

    /// <summary>
    /// The seated rider's position. The hex is line 2675 of the capture verbatim — the DRIVER's
    /// own <c>0x79</c> while he was behind the wheel, flags <c>0x1201</c>, no <c>0x2</c> position
    /// block anywhere in it.
    /// </summary>
    private static int Round33PosAndRot()
    {
        const string DriverSeated =
            "798dca01120d03db03070611048b04d10000f73e0e01ee336e02c7d34d1784380145c5015b5285ab0700";

        byte[] packet = Convert.FromHexString(DriverSeated);

        // Skip the opcode and the 2-bit-length transientId; what follows is the channel-2 body
        // this parser reads.
        int at = 1 + (packet[1] & 3) + 1;
        ZonePositionUpdate.Update? parsed = ZonePositionUpdate.Parse(packet.AsSpan(at));

        int failures = 0;

        if (parsed is not { } update)
        {
            return Expect(false, "the captured seated-driver 0x79 parses at all");
        }

        Console.WriteLine(
            $"[R33]   seated driver 0x79: flags=0x{update.Flags:x4} stance={update.Stance} "
                + $"pos=({update.X:0.00}, {update.Y:0.00}, {update.Z:0.00})");

        failures += Expect(update.Flags == 0x1201,
            "the reference's seated stream is flags 0x1201 — stance + rotationRaw + PosAndRot, and NO 0x2 "
                + "position block (1,898 of 1,898 packets for the driver, 92 of 94 for the "
                + "passenger)");
        failures += Expect(
            !ZonePositionUpdate.ReadPosAndRotPosition || update.X is not null,
            "and we now get a POSITION out of it — until round 33 the eight PosAndRot varints "
                + "were read and discarded, so a seated player's position froze where they got in");
        failures += Expect(
            !ZonePositionUpdate.ReadPosAndRotPosition
                || (update.X is { } px && MathF.Abs(px - -221.3854f) < 0.01f),
            "PosAndRot[0] decodes to -221.39 at the packer's /10000 scale — the driver aboard "
                + "an Offroader whose own 0x79 that second reports x = -229.09 (at /100 it would "
                + "be -22,138: 400 km outside a 4 km map)");
        failures += Expect(
            !ZonePositionUpdate.ReadPosAndRotPosition
                || (update.Y is { } py && MathF.Abs(py - 509.7085f) < 0.01f
                    && update.Z is { } pz && MathF.Abs(pz - -4887.2056f) < 0.01f),
            "...and y = 509.71, z = -4887.21, both inside the staging compound the capture ran in");

        return failures;
    }

    /// <summary>
    /// The <c>0xd8</c> body/tail deltas and the <c>0xdc</c> resources block, against the two
    /// captured Offroaders.
    /// </summary>
    private static int Round33VehicleBytes()
    {
        int failures = 0;

        ZoneVehicleRegistry.Reset();

        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, -225.75f, 506.81f, -4879.89f);
        VehicleInstance chute = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdParachute, 3048.44f, 1499.67f, 1351.47f);

        byte[] carBody = ZoneVehicles.Lightweight(car);
        byte[] chuteBody = ZoneVehicles.Lightweight(chute);

        // unknownDword14 is the LAST dword of the shared npc body; ParseVehicleBody walks to the
        // end of that body, so the dword sits four bytes back from there.
        (_, _, _, int carEnd) = ParseVehicleBody(carBody);
        (_, _, _, int chuteEnd) = ParseVehicleBody(chuteBody);
        uint carDword14 = BitConverter.ToUInt32(carBody, carEnd - 8);
        uint chuteDword14 = BitConverter.ToUInt32(chuteBody, chuteEnd - 8);

        // The tail: unknownGuid1 (8) + two dwords (8), then the positionUpdate's flags word.
        ushort carFlags = BitConverter.ToUInt16(carBody, carEnd + 16);
        ushort chuteFlags = BitConverter.ToUInt16(chuteBody, chuteEnd + 16);

        Console.WriteLine(
            $"[R33]   0xd8 car: {carBody.Length} B, unknownDword14={carDword14}, tail "
                + $"flags=0x{carFlags:x4}  |  capture 838 / 0x00e2 parked (0x08da rolling)");
        Console.WriteLine(
            $"[R33]   0xd8 chute: {chuteBody.Length} B, unknownDword14={chuteDword14}, tail "
                + $"flags=0x{chuteFlags:x4}  |  capture 0 / 0x00da");

        failures += Expect(
            !ZoneVehicles.CaptureVehicleUnknownDword14 || carDword14 == 838,
            "a CAR's 0xd8 carries unknownDword14 = 838 — both captured Offroaders do "
                + "(packets_1119_53544.log:2675 and packets_1118_62892.log:1726)");
        failures += Expect(
            chuteDword14 == 0,
            "a PARACHUTE still carries 0 there, as 6/6 captured chutes do");
        failures += Expect(
            !ZoneVehicles.CaptureParkedVehicleTail || carFlags == 0x00e2,
            "a parked CAR's tail positionUpdate is the reference's parked word 0x00e2 = position + "
                + "orientation(f32) + frontTilt + sideTilt — not the chute's 0x00da, which "
                + "claims a vertical and a horizontal speed a parked car does not have");
        failures += Expect(
            chuteFlags == 0x00da,
            "a PARACHUTE keeps 0x00da, the shape 6/6 captured chutes carry");

        // ---- the 0xdc --------------------------------------------------------------------------
        car.EngineOn = true;
        byte[] full = ZoneVehicles.FullVehicle(car);

        // FUEL: resourceId 396 (8c010000), type 50, value 10,000 (10270000); CONDITION: 561
        // (31020000), type 1, value 100,000 (a0860100). Both rows verbatim from the capture.
        byte[] fuelRow = Convert.FromHexString("8c010000320000000000000010270000");
        byte[] conditionRow = Convert.FromHexString("31020000010000000000000" + "0a0860100");

        Console.WriteLine($"[R33]   0xdc occupied-with-resources: {full.Length} B");

        failures += Expect(
            !ZoneVehicles.FullVehicleResources || ContainsBytes(full, fuelRow),
            "the 0xdc carries FUEL 396/type 50 = 10,000 INLINE — the block the reference's 0xdc has and "
                + "ours wrote as an empty array (packets_1119_53544.log:2836 byte 182+)");
        failures += Expect(
            !ZoneVehicles.FullVehicleResources || ContainsBytes(full, conditionRow),
            "...and CONDITION 561/type 1 = 100,000, which is the untouched lobby car's value "
                + "(packets_1118_62892.log:1728); the BR one reads 99,089 after being driven into "
                + "things");
        failures += Expect(
            !ZoneVehicleRegistry.CaptureFullTank || car.Fuel == ZoneVehicleRegistry.CaptureFuel,
            "a car SPAWNS with FUEL 10,000, not the reference implementation's 7,500 — both captured "
                + "vehicles report 10,000");

        // engineState is the byte immediately after the shared full-npc body. Rather than
        // re-walking that body, assert the difference the switch makes: with the engine ON the
        // packet must contain no 6-valued engineState, which is only checkable by rebuilding the
        // OFF form and diffing.
        byte[] engineOff;
        {
            car.EngineOn = false;
            engineOff = ZoneVehicles.FullVehicle(car);
            car.EngineOn = true;
        }

        failures += Expect(
            !ZoneVehicles.FullVehicleEngineStateZero || full.AsSpan().SequenceEqual(engineOff),
            "the 0xdc is engineState 0 whether the engine runs or not — the reference's BR Offroader was "
                + "being DRIVEN (891b engineOn=1 at lines 2676 and 2844) and its 0xdc still reads "
                + "0. The running/stopped fact travels on 891b alone");

        // ---- the parts -------------------------------------------------------------------------
        List<byte[]> parts = ZoneContainers.VehiclePartItemAdds(car.CharacterId);
        byte[] loadout = ZoneContainers.VehicleSetLoadoutSlots(car.CharacterId);

        Console.WriteLine(
            $"[R33]   vehicle parts: {parts.Count} x 1102 ({(parts.Count > 0 ? parts[0].Length : 0)} B "
                + $"each), vehicle 8704 {loadout.Length} B");

        failures += Expect(
            !ZoneContainers.VehicleStreamInParts || parts.Count == 6,
            "six 1102 ItemAdd for a car's engine parts — motor 1344, turbo 90, 3162, hotwire "
                + "3458, battery 1885, sparkplugs 1701, in the reference's allocation order");
        failures += Expect(
            parts.TrueForAll(p => p.Length == 78),
            "each one is the reference's 78 bytes (3 header + 8 characterId + 4 length + the 62-byte element "
                + "+ one zero weaponData byte)");
        failures += Expect(
            !ZoneContainers.VehicleStreamInParts || loadout.Length == 283,
            "the vehicle 8704 is still 283 bytes — nine slots, six of them now filled, which is "
                + "the reference's length to the byte");

        foreach (uint definitionId in (uint[])[1344, 90, 3162, 3458, 1885, 1701])
        {
            failures += Expect(
                !ZoneContainers.VehicleStreamInParts || Contains(loadout, definitionId),
                $"the vehicle loadout names part definition {definitionId}");
        }

        ZoneVehicleRegistry.Reset();
        return failures;
    }

    /// <summary>
    /// ROUND 42 — the per-model vehicle values read directly from this build's 2017 client data.
    /// These are deliberately asserted as independent literals so a helper changed to return the
    /// same wrong value for every car cannot make its own test pass.
    /// </summary>
    private static int Round42VehicleCatalog()
    {
        Console.WriteLine(
            "[R42] per-vehicle catalog — turbo ability + virtual item + physical slot-17 part; "
                + "Offroader-only shader group 838");

        (uint VehicleId, uint AbilityId, uint AbilityItem, uint PartItem, uint ShaderGroup)[] rows =
        [
            (ZoneVehicleRegistry.VehicleIdOffroader, 1_111_141, 2_195, 90, 838),
            (ZoneVehicleRegistry.VehicleIdPickup, 1_111_292, 2_199, 1_729, 0),
            (ZoneVehicleRegistry.VehicleIdPoliceCar, 1_111_294, 2_201, 1_731, 0),
            (ZoneVehicleRegistry.VehicleIdAtv, 1_111_611, 2_729, 2_727, 0),
        ];

        int failures = 0;

        foreach ((uint vehicleId, uint abilityId, uint abilityItem, uint partItem, uint shaderGroup)
            in rows)
        {
            byte[] manager = ZoneVehicles.SetVehicleActivatableAbilityManager(vehicleId);

            // Header = 6 bytes, each row = 33 bytes. Turbo is row index 2; its inner ability
            // begins at +12 and its outer/virtual item at +28.
            uint managerAbility = BitConverter.ToUInt32(manager, 6 + (2 * 33) + 12);
            uint managerItem = BitConverter.ToUInt32(manager, 6 + (2 * 33) + 28);

            ulong characterId = 0xc042_0000_0000_0000UL | vehicleId;
            List<byte[]> parts = ZoneContainers.VehiclePartItemAdds(characterId, vehicleId);
            uint streamedTurboPart = parts.Count > 1
                ? BitConverter.ToUInt32(parts[1], 15)
                : 0;
            byte[] loadout = ZoneContainers.VehicleSetLoadoutSlots(characterId, vehicleId);

            Console.WriteLine(
                $"[R42]   vehicle {vehicleId}: ability {managerAbility}, virtual {managerItem}, "
                    + $"slot17 {streamedTurboPart}, shader {ZoneVehicles.UnknownDword14For(vehicleId)}");

            failures += Expect(
                manager.Length == 171 && managerAbility == abilityId && managerItem == abilityItem,
                $"vehicle {vehicleId}'s 0xa106 turbo row is the 2017 client pair "
                    + $"ability {abilityId} / virtual item {abilityItem}");
            failures += Expect(
                !ZoneContainers.VehicleStreamInParts
                    || (parts.Count == 6
                        && streamedTurboPart == partItem
                        && Contains(loadout, partItem)),
                $"vehicle {vehicleId}'s physical loadout slot 17 carries turbo part {partItem}, "
                    + "the component paired with that same ability in ClientItemDefinitions");
            failures += Expect(
                ZoneVehicles.UnknownDword14For(vehicleId) == shaderGroup,
                $"vehicle {vehicleId}'s shader group is {shaderGroup} — 838 belongs only to "
                    + "VehicleSkinVehicles id 1 and cannot tint every model red/rust");
        }

        return failures;
    }

    /// <summary>
    /// The two-player facts: the spawn burst's mount state, the <c>0f57</c> roster answer, and the
    /// order of the exit burst a VIEWER receives.
    /// </summary>
    private static int Round33SpawnAndExit()
    {
        int failures = 0;

        ZoneVehicleRegistry.Reset();

        ZoneSession viewer = FakeSession(41011, 0xCCCC_0000_0000_0001, "Viewer");
        ZoneSession subject = FakeSession(41012, 0xDDDD_0000_0000_0002, "Subject");

        try
        {
            PlayerRegistry.Add(viewer);
            PlayerRegistry.Add(subject);

            foreach (ZoneSession session in (ZoneSession[])[viewer, subject])
            {
                session.ClientIsReadyCount = 2;
                session.WorldReleased = true;
                session.HasPlayerPosition = true;
                session.PlayerX = 100f;
                session.PlayerY = 30f;
                session.PlayerZ = 200f;
                session.Match.Reset();
            }

            VehicleInstance car = ZoneVehicleRegistry.Spawn(
                ZoneVehicleRegistry.VehicleIdOffroader, 100f, 30f, 200f);

            // The viewer can SEE the car, which is what puts the cleared 8901 in their burst: it
            // is addressed to the vehicle and goes over the vehicle dictionary, exactly as the
            // reference sends it.
            viewer.SpawnedEntities.Add(car.CharacterId);
            subject.SpawnedEntities.Add(car.CharacterId);

            // ---- 1. ON FOOT: the burst must END with a 7104 -----------------------------------
            List<byte[]> onFoot = ZoneVisibility.OnPositionUpdate(viewer, IdlePositionBody(), 0);
            Walk("[R33] spawn burst, subject ON FOOT", onFoot);

            failures += Expect(
                !ZoneVisibility.SpawnMountState
                    || (onFoot.Count > 0 && onFoot[^1] is [0x71, 0x04, ..]),
                "a spawn burst for a player who is NOT in a vehicle ENDS with 7104 "
                    + "DismountResponse — nine of the capture's ten spawns do, and none of them "
                    + "is a real dismount (packets_1119_53544.log:2682 and 8 more)");
            failures += Expect(
                !ZoneVisibility.SpawnMountState
                    || (Find(onFoot, [0x71, 0x04]) is { } clear && clear.Length == 24
                        && Contains(clear, subject.Character.CharacterId)),
                "...24 bytes, naming the spawned player and then twelve zeros, which is the reference's "
                    + "packet exactly");

            // ---- 2. SEATED: a 7102 BEFORE the 0xda -------------------------------------------
            ZoneVisibility.Forget(viewer);
            viewer.SpawnedPlayers.Clear();
            viewer.SpawnedEntities.Clear();
            viewer.SpawnedEntities.Add(car.CharacterId);

            _ = ZoneMount.MountRequest(subject, car.CharacterId);
            DrainOutput(viewer);
            DrainOutput(subject);

            List<byte[]> seated = ZoneVisibility.OnPositionUpdate(viewer, IdlePositionBody(), 0);
            Walk("[R33] spawn burst, subject SEATED", seated);

            int mountAt = IndexOfPrefix(seated, [0x71, 0x02]);
            int fullAt = IndexOfPrefix(seated, [0xda]);

            failures += Expect(
                !ZoneVisibility.SpawnMountState || mountAt >= 0,
                "a spawn burst for a player who IS in a vehicle carries 7102 MountResponse — "
                    + "without it a viewer draws a remote driver standing on the road while the reference's "
                    + "car drives away (this is the two-player fact the project never had)");
            failures += Expect(
                !ZoneVisibility.SpawnMountState || mountAt < 0 || fullAt < 0 || mountAt < fullAt,
                "...and it goes BEFORE that player's 0xda promotion, which is where the reference implementation's "
                    + "puts it (line 2703 -> 2708)");

            // ---- 3. the 0f57 roster answer ---------------------------------------------------
            List<byte[]> versions = ZoneVisibility.OnRequestMovementVersion(
                viewer, subject.Character.CharacterId);

            failures += Expect(
                !ZoneVisibility.MovementVersionBroadcast
                    || versions.Exists(v => Contains(v, viewer.Character.CharacterId)),
                "a 0f57 is answered with a 0f56 for the ASKER'S OWN guid as well — all 16 of "
                    + "the reference's answers carry one (packets_1119_53544.log:3818), and the client flips "
                    + "its own outgoing version 00 -> 07 seventeen milliseconds later");
            failures += Expect(
                versions.Exists(v => Contains(v, subject.Character.CharacterId)),
                "...and the guid that was actually asked about is still in there");
            failures += Expect(
                versions.TrueForAll(v => v.Length == 11),
                "every one is the reference's 11-byte 0f56 | u64 characterId | 07");

            // ---- 4. the EXIT burst, in the reference order ---------------------------------------------
            DrainOutput(viewer);
            _ = ZoneMount.Dismount(subject);

            byte[] wire = DrainOutput(viewer);
            int ownerAt = IndexOfRun(wire, [0x89, 0x01, .. BitConverter.GetBytes(car.CharacterId)]);
            int dismountAt = IndexOfRun(
                wire, [0x71, 0x04, .. BitConverter.GetBytes(subject.Character.CharacterId)]);
            int loadoutAt = IndexOfRun(
                wire, [0x87, 0x04, .. BitConverter.GetBytes(subject.Character.CharacterId)]);
            int unsetAt = IndexOfRun(wire, [0x95, 0x03]);
            int stanceAt = IndexOfRun(
                wire, [0x0f, 0x20, .. BitConverter.GetBytes(subject.Character.CharacterId)]);

            Console.WriteLine(
                $"[R33]   exit burst offsets in the viewer's wire: 8901={ownerAt} 7104="
                    + $"{dismountAt} 8704={loadoutAt} 9503={unsetAt} 0f20={stanceAt} "
                    + $"({wire.Length} B queued)");

            failures += Expect(
                !ZoneMount.ReferenceDismountViewerOrder
                    || (ownerAt >= 0 && dismountAt >= 0 && ownerAt < dismountAt),
                "a VIEWER is told the cleared Vehicle.Owner 8901 BEFORE the 7104 — the reference order, "
                    + "same millisecond, and he sends the cleared owner even though the driver is "
                    + "still aboard (packets_1119_53544.log:8763 -> 8764)");
            failures += Expect(
                !ZoneMount.ReferenceDismountViewerOrder
                    || (loadoutAt > dismountAt && unsetAt > loadoutAt && stanceAt > unsetAt),
                "...then 8704 SetLoadoutSlots, then the slot-7 unset, then 0f20 WeaponStance — "
                    + "the re-dress this server used to send to the RIDER ONLY (lines 8767-8836)");
        }
        finally
        {
            PlayerRegistry.Remove(viewer.Remote);
            PlayerRegistry.Remove(subject.Remote);
            ZoneVehicleRegistry.Reset();
        }

        return failures;
    }

    /// <summary>A channel-2 payload with no optional blocks: flags 0, sequence 0, ubyte 0. Enough
    /// to drive <c>ZoneVisibility.OnPositionUpdate</c> without asserting a position.</summary>
    private static byte[] IdlePositionBody() => new byte[7];

    /// <summary>Everything the session has queued, concatenated — the ORDER on the wire.</summary>
    private static byte[] DrainOutput(ZoneSession session)
    {
        List<byte> wire = [];

        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            wire.AddRange(datagram);
        }

        return [.. wire];
    }

    private static int IndexOfPrefix(List<byte[]> packets, byte[] prefix)
    {
        for (int i = 0; i < packets.Count; i++)
        {
            if (packets[i].Length >= prefix.Length
                && packets[i].AsSpan(0, prefix.Length).SequenceEqual(prefix))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfRun(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle.AsSpan());

    /// <summary>
    /// <b>ROUND 24 — the client's ENTER-VEHICLE predicate, asserted against every car the world
    /// actually placed.</b>
    ///
    /// <para>
    /// The predicate is named in the binary (round-24 Ghidra pass, <c>ghidra_probe_*.txt</c>):
    /// the hover path <c>FUN_1403e9c20</c> calls <c>FUN_140519c90</c>, which walks
    /// <c>entity vtable+0x58</c> to the actor, requires <c>actor+0x398</c> (the mount controller)
    /// to be non-NULL, and requires <c>controller+0x940</c> (the seat count) to be greater than
    /// zero. It reads NOTHING else — not the occupant arrays <c>+0x1b8</c>/<c>+0x1c0</c> (those
    /// are the EXIT gate, <c>FUN_141452840</c>), not the flags at <c>+0x489</c>/<c>+0x48c</c>
    /// (<c>FUN_141452810</c>), not the engine state, not a reach threshold. The click and automount
    /// paths (<c>FUN_1403d2040</c> → <c>FUN_14071fd50</c>, <c>FUN_1404a5f50</c>/<c>FUN_1404a6120</c>
    /// → <c>FUN_14071fa80</c>) all resolve their target BY GUID out of the networked registry, so a
    /// zone-placed <c>Common_Props_AbandonedSUV</c> — which has no guid and no controller — fails
    /// the very first branch. That is the whole of the 18:05 red-marker symptom.
    /// </para>
    /// <para>
    /// The controller only exists if the client built the entity through its VEHICLE constructor,
    /// and the two wire fields that select it are the ones <see cref="ZoneVehicles"/>'s own
    /// comment has named since round 8: <c>vehicleId</c> (non-zero, and resolvable to a vehicle
    /// definition, which is where <c>controller+0x940</c>'s seat count comes from) and
    /// <c>positionUpdateType = 1</c>. "Both were zero for the first three attempts", and those
    /// three attempts produced exactly a car-shaped prop.
    /// </para>
    /// <para>
    /// So this walks every car <c>ZoneWorldObjects.Build()</c> placed, writes the <c>0xd8</c> the
    /// stream would send for it, and asserts the ctor signature is present in the bytes. A
    /// placement change can no longer silently ship cars the client will treat as scenery.
    /// </para>
    /// </summary>
    private static int EntryPredicateChecks()
    {
        Console.WriteLine();
        Console.WriteLine(
            "--- round 24: the client's enter-vehicle predicate (actor+0x398 mount controller, "
                + "controller+0x940 seat count) ---");

        List<WorldEntity> cars = ZoneWorldObjects.VehicleSnapshot();
        if (cars.Count == 0)
        {
            Console.WriteLine(
                "[VEHENTRY] no world vehicles placed — nothing to check (the world was not built "
                    + "in this run)");
            return 0;
        }

        int failures = 0;

        // The reference's VehicleIds (models/enums.ts:409-416) that this server maps to a model
        // and a seat count. Anything outside this set reaches the client as a vehicleId it cannot
        // resolve, which is a prop wearing a car model.
        uint[] known =
        [
            ZoneVehicleRegistry.VehicleIdOffroader,
            ZoneVehicleRegistry.VehicleIdPickup,
            ZoneVehicleRegistry.VehicleIdPoliceCar,
            ZoneVehicleRegistry.VehicleIdAtv,
        ];

        int propShaped = 0;
        int unknownId = 0;
        int noSeats = 0;
        var census = new Dictionary<uint, int>();

        foreach (WorldEntity car in cars)
        {
            census[car.VehicleId] = census.GetValueOrDefault(car.VehicleId) + 1;

            if (car.VehicleId == 0 || !known.Contains(car.VehicleId)) { unknownId++; }
            if (ZoneVehicleRegistry.SeatCountFor(car.VehicleId) == 0) { noSeats++; }

            byte[] lightweight = ZoneVehicles.BuildLightweight(
                car.CharacterId, car.TransientId, car.ModelId, car.VehicleId, car.Name,
                car.X, car.Y, car.Z, car.Rotation, car.UseCollision);

            if (!ContainsBytes(lightweight, VehicleCtorSignature(car.VehicleId, car.VehicleId)))
            {
                propShaped++;
            }
        }

        Console.WriteLine(
            $"[VEHENTRY] {cars.Count} placed car(s), vehicleId census: "
                + string.Join(", ", census.OrderBy(e => e.Key)
                    .Select(e => $"{e.Key}x{e.Value}")));

        failures += Expect(unknownId == 0,
            $"every placed car carries a vehicleId the client can resolve ({unknownId} could not) "
                + "— vehicleId is what selects the client's VEHICLE constructor, and a car built "
                + "through any other ctor has no actor+0x398 mount controller, so the enter "
                + "predicate FUN_140519c90 refuses it before it looks at anything else");

        failures += Expect(noSeats == 0,
            $"every placed car has a non-zero seat count ({noSeats} had none) — the predicate's "
                + "second branch is controller+0x940 > 0");

        failures += Expect(propShaped == 0,
            $"every placed car's 0xd8 carries the vehicle-ctor signature ({propShaped} did not): "
                + "three empty strings, then vehicleId, then positionUpdateType = 1 and "
                + $"isLightweight = {(ZoneVehicles.VehicleBodyMatchesCapture ? 0 : 1)}. This is "
                + "the byte-level difference between a vehicle and a prop wearing a car model");

        return failures;
    }

    /// <summary>
    /// The fixed 31-byte run of an <c>AddLightweightVehicle</c> body that the client's vehicle
    /// constructor keys on: <c>headActor</c>, <c>unknownString3</c> and <c>unknownString4</c> are
    /// three empty strings (12 zero bytes), then <c>vehicleId</c>, <c>unknownDword5 = 0</c>,
    /// <c>npcDefinitionId = 0</c>, <c>positionUpdateType = 1</c>, <c>profileId = 0</c>,
    /// <c>isLightweight = 1</c>, <c>flags1 = 0</c>, <c>flags2</c>
    /// (<see cref="ZoneNpcs.WriteLightweightBody"/>). Long enough that it cannot match by accident.
    /// </summary>
    /// <summary>Whether <paramref name="packet"/> contains <paramref name="run"/> verbatim.
    /// The existing <c>Contains</c> overloads take a scalar and search for its little-endian
    /// bytes; this one takes a run, which is what a layout signature needs.</summary>
    /// <summary>
    /// ROUND 27, part 1 — <b>the exit that is instantly undone</b>. One F press in the 21:21
    /// session produced <c>Mount.DismountRequest</c> AND the interact pair aimed at the car the
    /// player was now standing in, and we re-mounted: three exits, three instant re-entries.
    ///
    /// <para>
    /// Part 2 — <b>the vehicle 0xd8 body</b>, read back at the offsets proven in
    /// <c>out\wave20260820\entities_layouts.md</c> section 1.1 and checked against the two
    /// sources that disagreed with us: the reference implementation's capture (6/6 parachutes) and the click-proven
    /// TS reference's own parachute.
    /// </para>
    /// </summary>
    private static int PostExitGraceAndBody(ZoneSession driver)
    {
        Console.WriteLine(
            "[VEHENTRY] --- round 27: post-dismount grace and the vehicle body "
                + $"(PostDismountGrace={ZoneMount.PostDismountGrace}, "
                + $"floor {ZoneMount.PostDismountGraceMs} ms, "
                + $"radius {ZoneMount.PostDismountGraceRadius:0.0} m, "
                + $"cap {ZoneMount.PostDismountGraceMaxMs} ms; "
                + $"VehicleBodyMatchesCapture={ZoneVehicles.VehicleBodyMatchesCapture}, "
                + $"EmptyVehiclePetName={ZoneVehicles.EmptyVehiclePetName}) ---");

        int failures = 0;

        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, 900f, 30f, 900f);
        VehicleInstance other = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdPickup, 906f, 30f, 900f);
        driver.SpawnedEntities.Add(car.CharacterId);
        driver.SpawnedEntities.Add(other.CharacterId);

        // The player stands where the car is — which is where the client puts them when they get
        // out: FUN_140922380 picks the exit point, and on this map it is inside the car's own
        // interact radius, so the very next InteractionString is answered ENTER_VEHICLE.
        driver.HasPlayerPosition = true;
        driver.PlayerX = car.X;
        driver.PlayerY = car.Y;
        driver.PlayerZ = car.Z;

        ZoneMount.ForgetSelect(driver.Character.CharacterId);
        _ = ZoneMount.MountRequest(driver, car.CharacterId);
        failures += Expect(driver.MountedVehicle == car.CharacterId, "in the car");

        List<byte[]> exit = ZoneMount.OnMount(driver, DismountRequest());
        failures += Expect(Starts(exit, [0x71, 0x04]) && driver.MountedVehicle == 0,
            "the exit key gets them out");

        List<byte[]> reEntry =
            ZoneMount.OnVehicleSelect(driver, car.CharacterId, "PlayerSelect (same press)");
        failures += Expect(
            !ZoneMount.PostDismountGrace || (reEntry.Count == 0 && driver.MountedVehicle == 0),
            "the interact half of the SAME key press does NOT put them straight back in — this is "
                + "the 21:21 bug measured three times out of three (RemoveRider 21:31:47 -> Mount "
                + "21:31:48, 1.66 s)");

        List<byte[]> neighbour =
            ZoneMount.OnVehicleSelect(driver, other.CharacterId, "PlayerSelect (other car)");
        failures += Expect(
            neighbour.Count > 0 && driver.MountedVehicle == other.CharacterId,
            "the car parked next to it is unaffected — the grace names ONE guid");
        _ = ZoneMount.OnMount(driver, DismountRequest());

        // Past the floor, still standing in it -> still refused. The 21:21 second re-entry was
        // about four seconds after the exit, so a plain timer could never have been the whole rule.
        ZoneMount.ForgetSelect(driver.Character.CharacterId);
        _ = ZoneMount.MountRequest(driver, car.CharacterId);
        _ = ZoneMount.OnMount(driver, DismountRequest());
        Thread.Sleep(ZoneMount.PostDismountGraceMs + 150);

        driver.PlayerX = car.X;
        driver.PlayerZ = car.Z;
        List<byte[]> stillInside =
            ZoneMount.OnVehicleSelect(driver, car.CharacterId, "PlayerSelect (still in the door)");

        if (ZoneMount.VehicleReentryFix)
        {
            // ROUND 34 — the assertion FLIPS, and this is the whole click-test defect: the 18:55
            // session's player stood 1.4-3.0 m from the car they had just left and pressed F seven
            // times over 4.6 s (server.log.utf8.txt L9617-L9890), and round 27 refused every one of
            // them because 1.4 m is inside the 4 m step-away radius.
            failures += Expect(
                stillInside.Count > 0 && driver.MountedVehicle == car.CharacterId,
                $"past the {ZoneMount.PostDismountGraceSamePressMs} ms one-press window and STILL "
                    + "standing in the door, F gets back in — round 27's 'step 4 m away first' "
                    + "rule is what the 18:55 click session felt as 'I got out and couldn't get "
                    + "in again' (ZoneMount.VehicleReentryFix)");
            _ = ZoneMount.OnMount(driver, DismountRequest());
            Thread.Sleep(ZoneMount.PostDismountGraceSamePressMs + 100);
        }
        else
        {
            failures += Expect(
                !ZoneMount.PostDismountGrace
                    || (stillInside.Count == 0 && driver.MountedVehicle == 0),
                $"past the {ZoneMount.PostDismountGraceMs} ms floor and still standing in the car, "
                    + "F is STILL refused — the round-27 rule is geometric, not a timer");
        }

        driver.PlayerX = car.X + (ZoneMount.PostDismountGraceRadius * 2f);
        List<byte[]> steppedAway =
            ZoneMount.OnVehicleSelect(driver, car.CharacterId, "PlayerSelect (stepped away)");
        failures += Expect(
            steppedAway.Count > 0 && driver.MountedVehicle == car.CharacterId,
            $"step {ZoneMount.PostDismountGraceRadius * 2f:0.0} m away and F gets back in — the "
                + "grace must never become 'you cannot use this car again'");
        _ = ZoneMount.OnMount(driver, DismountRequest());

        ZoneMount.ForgetSelect(driver.Character.CharacterId);
        driver.HasPlayerPosition = false;

        // ---- part 2: the 0xd8 body -------------------------------------------------------------
        VehicleInstance chute = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdParachute, 3048.44f, 1499.67f, 1351.47f);
        byte[] body = ZoneVehicles.Lightweight(chute);
        (string petName, byte isLightweight, uint useCollision, int bodyEnd) =
            ParseVehicleBody(body);

        Console.WriteLine(
            $"[VEHENTRY]   our parachute 0xd8: {body.Length} B, petName=\"{petName}\", "
                + $"isLightweight={isLightweight}, useCollision={useCollision}, body ends at "
                + $"{bodyEnd}  |  capture 6/6 AND TS reference: petName=\"\", isLightweight=0, "
                + "useCollision=0, body ends at 195");

        failures += Expect(
            !ZoneVehicles.VehicleBodyMatchesCapture || isLightweight == 0,
            "a vehicle's 0xd8 carries isLightweight = 0 — the reference implementation's capture carries it on 6/6 "
                + "parachutes, the click-proven TS reference carries it on its own, and the 1087 "
                + "schema's default is false. Round 26 sent 1: we told the client to build the "
                + "LIGHTWEIGHT kind of actor and then asked it to seat a rider in it");
        failures += Expect(
            !ZoneVehicles.VehicleBodyMatchesCapture || useCollision == 0,
            "a vehicle's 0xd8 carries useCollision = 0, as both oracles do. This is NOT the "
                + "collidable bit — that is flags2 bit 4 (ZoneVehicles.VehiclesCollidable), which "
                + "this round does not touch");
        failures += Expect(
            !ZoneVehicles.EmptyVehiclePetName || petName.Length == 0,
            "a vehicle's 0xd8 carries an EMPTY petName, as both oracles do (ours said "
                + "\"Parachute\" / \"Offroader\", the only reason our vehicle packets were longer "
                + "than either oracle's)");
        failures += Expect(
            bodyEnd == 195 + (petName.Length == 0 ? 0 : petName.Length)
                + (body[9] & 3) - 2,
            $"the body ends at {bodyEnd} — 195 in both oracles, plus this instance's wider "
                + "transientId varint. Every field between the opcode and the vehicle tail is "
                + "accounted for");
        failures += Expect(
            ZoneVehicles.Flags2For(ZoneVehicleRegistry.VehicleIdOffroader) == ZoneNpcs.Collidable,
            "a CAR still carries flags2 bit 4 — round 23's collidable proof survives this round");

        // ---- part 3: the empty harness ---------------------------------------------------------
        ZoneMount.ForgetSelect(driver.Character.CharacterId);
        ZoneCharacterEquipment.ForgetLastSent(driver);
        List<byte[]> dressed = ZoneMount.MountRequest(driver, car.CharacterId);
        List<byte[]> redress = dressed.Where(p => p is [0x95, 0x02, ..]).ToList();
        bool hasFullRedress = dressed.Any(p => p is [0x95, 0x01, ..]);

        failures += Expect(
            !ZoneMount.ReassertEquipmentOnMount || (redress.Count > 0 && !hasFullRedress),
            "the MOUNT burst restores the rider with per-slot 0x9502 packets and NO full 0x9501 "
                + "attachment-group teardown (ZoneMount.ReassertEquipmentOnMount)");
        failures += Expect(
            redress.Count == 0 || ReferenceEquals(dressed[^1], redress[^1]),
            "and the final per-slot repair goes LAST — law 3, the visual writer after possession");
        _ = ZoneMount.OnMount(driver, DismountRequest());
        ZoneMount.ForgetSelect(driver.Character.CharacterId);

        return failures;
    }

    /// <summary>
    /// Reads back the four <c>0xd8</c> body fields this round is about, at the offsets proven in
    /// <c>entities_layouts.md</c> section 1.1. Walks the variable-width fields rather than
    /// indexing, so a four-byte transientId or a non-empty name cannot silently move the answer.
    /// </summary>
    private static (string PetName, byte IsLightweight, uint UseCollision, int BodyEnd)
        ParseVehicleBody(byte[] p)
    {
        int i = 1 + sizeof(ulong);                      // opcode + characterId
        i += (p[i] & 3) + 1;                            // transientId, uint2b
        int nameLength = BitConverter.ToInt32(p, i);
        string petName = System.Text.Encoding.UTF8.GetString(p, i + 4, nameLength);
        i += 4 + nameLength;                            // petName
        i += 4 + 1 + 4 + 16;                            // nameId, unknownByte1, actorModelId, scale
        i += 4 + 4;                                     // texture, unknownString2 (both empty)
        i += 4 + 12 + 16 + 16;                          // dword1, position, rotation, floatVector4
        i += 4 + 4;                                     // unknownDword2, unknownDword3
        i += 4 + 4 + 4;                                 // headActor, unknownString3, unknownString4
        i += 4 + 4 + 4;                                 // vehicleId, unknownDword5, npcDefinitionId
        i += 1 + 4;                                     // positionUpdateType, profileId
        byte isLightweight = p[i];
        i += 1 + 1 + 1 + 1;                             // isLightweight, flags1, flags2, flags3
        i += 1 + 4 + 8 + 8;                             // byte3, dword8, qword1, targetObjectId
        i += 4 + 4 + 8 + 4;                             // dword9, dword10, qword2, dword11
        uint useCollision = BitConverter.ToUInt32(p, i);
        i += 4 + 4 + 4 + 4;                             // useCollision, dword13, dword14, dword15
        return (petName, isLightweight, useCollision, i);
    }

    private static bool ContainsBytes(byte[] packet, byte[] run)
    {
        for (int start = 0; start + run.Length <= packet.Length; start++)
        {
            if (packet.AsSpan(start, run.Length).SequenceEqual(run)) { return true; }
        }

        return false;
    }

    private static byte[] VehicleCtorSignature(uint vehicleId, uint flagsSource)
    {
        var w = new LoginWriter(48);
        for (int i = 0; i < 12; i++) { w.WriteUInt8(0); }   // three empty strings
        w.WriteUInt32(vehicleId);
        w.WriteUInt32(0);                                   // unknownDword5
        w.WriteUInt32(0);                                   // npcDefinitionId
        w.WriteUInt8(1);                                    // positionUpdateType — server-driven
        w.WriteUInt32(0);                                   // profileId

        // ROUND 27. This was 1, and 1 was an ASSUMPTION — the round-24 Ghidra proof is about
        // vehicleId selecting the client's ctor and positionUpdateType being server-driven; it
        // never said anything about this byte. Both oracles say 0 for a vehicle (reference implementation capture
        // 6/6 parachutes, TS reference's own parachute, and Vehicle2016 extends BaseFullCharacter
        // whose isLightweight is false). See ZoneVehicles.VehicleBodyMatchesCapture.
        w.WriteUInt8(ZoneVehicles.VehicleBodyMatchesCapture ? (byte)0 : (byte)1);  // isLightweight
        w.WriteUInt8(0);                                    // flags1
        w.WriteUInt8(ZoneVehicles.Flags2For(flagsSource));  // flags2
        return w.ToArray();
    }

    /// <summary>
    /// The 18:05 landing coordinate, from <c>a retained server log</c> L10931
    /// (<c>[MOUNT] Vehicle.Dismiss — landed ≈ (-1502.8, 72.6, -2536.5)</c>) — where the player
    /// actually stood after the canopy drift, and where thirty consecutive world-stream sweeps
    /// reported <c>vehicles 0</c>.
    /// </summary>
    private static readonly (float X, float Y, float Z) Landing1805 = (-1502.8f, 72.6f, -2536.5f);

    /// <summary>
    /// <b>ROUND 24 — the placement guarantee, asserted, and the 18:05 landing replayed through it.</b>
    ///
    /// <para>
    /// These read the world <c>ZoneWorldObjects.Build()</c> actually built, so they are a
    /// measurement of the shipped placement and not of a fixture. Every assertion is stated against
    /// the data ceiling as well as against N: <c>Z2_vehicleLocations.json</c> genuinely does not
    /// hold three rows within 150 m of most of the rail, and an assertion that ignored that would
    /// be asserting the map, not the placer.
    /// </para>
    /// </summary>
    /// <summary>
    /// ROUND 34 — <b>the boost that worked exactly once, and the car you could not get back into.</b>
    ///
    /// <para>
    /// Both defects come out of the same click session (18:55-19:01 on r33 @ 957326c, evidence in
    /// <c>out\wave20260822-r34\click-1855\</c>). The user's words were "the offroader let me boost
    /// but then it stopped working and when I got out I couldn't get in again".
    /// </para>
    /// <para>
    /// <b>Boost.</b> The client's own log is the proof:
    /// <c>client-logs\ClientEffectsError.log</c> holds five lines and only five,
    /// <c>ClientEffectManager::InitAndAddClientEffect, failed to add busy effectId=90000</c> at
    /// 18:59:39-18:59:42 — presses #2-#6. Press #1 (server log L8739, <c>9f01</c>) worked; the
    /// release (L8840, <c>9f03</c>) was never answered, and <c>ClientEffects.txt</c>'s row for 90000
    /// has <c>EXPIRE_MSEC 0</c> and <c>FLAG_CAN_STACK 0</c>, so the effect could never come off on
    /// its own. See <see cref="ZoneVehicleEffects"/>.
    /// </para>
    /// <para>
    /// <b>Re-entry.</b> Seven refusals in <c>server.log.utf8.txt</c> L9617-L9890, every one of them
    /// round 27's own grace, while the recording at 18:59:45 shows the <c>[F] Enter Vehicle</c>
    /// prompt lit. See <see cref="ZoneMount.VehicleReentryFix"/>.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 35 (r35-vehicle).</b> The user's two vehicle complaints from the 19:53 click test,
    /// each as an assertion: <i>"cars cannot go through destructible objects such as fences"</i>
    /// and <i>"durability and fuel do not go down"</i>. Everything below is driven through
    /// <see cref="ZonePacketHandler.HandleZonePacketForTest"/> where a client packet exists, so the
    /// ROUTING is proven and not just the handler — the round-34 lesson (the boost was wired to an
    /// opcode this client never sends).
    /// </summary>
    private static int Round35DestructiblesAndResources(ZoneSession driver)
    {
        Console.WriteLine(
            "[R35] destructibles + fuel/condition — "
                + $"VehicleDestructibles={ZoneDestructibles.VehicleDestructibles} "
                + $"VehicleFuelAndCondition={ZoneVehicleResources.VehicleFuelAndCondition} "
                + $"ReferenceCollisionWindowOnly={ZoneVehicleResources.ReferenceCollisionWindowOnly} "
                + $"ApplyVehicleCollisionDamage={ZoneClientTelemetry.ApplyVehicleCollisionDamage}");

        int failures = 0;
        ulong driverId = driver.Character.CharacterId;

        ZoneDestructibles.Reset();
        ZoneVehicleResources.ResetCensus();

        // A break is pushed only to clients that are already in the world; anyone still loading
        // gets it on the catch-up pass instead, so the same DtoStateChange is never sent twice.
        bool wasReleased = driver.WorldReleased;
        driver.WorldReleased = true;

        // ---- 1. the index ---------------------------------------------------------------------
        IReadOnlyList<ZoneDestructibles.Prop> index = ZoneDestructibles.Props;
        Console.WriteLine($"[R35] destructible index: {ZoneDestructibles.Note}");

        failures += Expect(index.Count > 60_000,
            "the shipped Z2 destructible index holds 65,362 props — the reference's own "
                + "Z1_destroyables.json names 22 model families with ZERO instances on Z2, so its "
                + "list could not be ported verbatim");

        ZoneDestructibles.Prop fence = default;
        bool foundFence = false;

        foreach (ZoneDestructibles.Prop prop in index)
        {
            if (prop.Model == "Residential_Props_Fence_Tall01_Side01.adr")
            {
                fence = prop;
                foundFence = true;
                break;
            }
        }

        failures += Expect(foundFence && fence.EffectId == 5296,
            "Z2's commonest fence (Residential_Props_Fence_Tall01_Side01, 17,595 instances) "
                + "carries PFX_Damage_Fence_ResidTall01 = 5296 — the id the CLIENT's own "
                + "ActorCompositeEffectDefinitions.xml gives that name");

        // ---- 2. the packet --------------------------------------------------------------------
        byte[] change = ZoneDestructibles.StateChange(
            fence.ObjectId, ZoneDestructibles.EmptyModel, fence.EffectId);
        Walk("DtoStateChange for one fence", [change]);

        failures += Expect(change.Length == 44 && change[0] == 0xbb && change[1] == 0x02
                && change[2] == 0x00,
            "DtoStateChange is bb 02 00 + u32 objectId + string + u32 effectId + f32 + bool + "
                + "u32 + 4 bools = 44 B (dto.ts:23-40; 0xbb subs are u16 LE, law 2)");
        failures += Expect(BitConverter.ToUInt32(change, 3) == fence.ObjectId,
            "it names the fence's own Z2 TERRAIN OBJECT id, which is what the client's "
                + "DestructibleTerrainObjectProcessor::OverrideRuntimeModel keys on");
        failures += Expect(ContainsText(change, ZoneDestructibles.EmptyModel),
            $"the replacement model is {ZoneDestructibles.EmptyModel} — the reference's own "
                + "'this terrain object is now nothing' model, and model 9084 in this client's "
                + "2017 Models.txt");
        failures += Expect(Contains(change, fence.EffectId),
            "and the break effect is that family's own PFX_Damage_* id");

        // ---- 3. driving into it ---------------------------------------------------------------
        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, fence.X, fence.Y, fence.Z);
        driver.SpawnedEntities.Add(car.CharacterId);
        driver.HasPlayerPosition = true;
        driver.PlayerX = car.X;
        driver.PlayerY = car.Y;
        driver.PlayerZ = car.Z;

        ZoneMount.ForgetSelect(driverId);
        _ = ZoneMount.MountRequest(driver, car.CharacterId);
        failures += Expect(car.EngineOn,
            "the engine is running — the reference smashes destructibles only for a vehicle whose "
                + "engine is on (zonepackethandlers.ts:915)");

        _ = DrainOutput(driver);

        // The 19:53 session's own shape: characterId == objectCharacterId == the VEHICLE guid,
        // which is also the shape of the seven captured menu reports (both ids the player).
        byte[] report = CollisionDamage(
            car.CharacterId, car.CharacterId, 80_943, 2, fence.X, fence.Y, fence.Z);
        failures += Expect(report.Length == 44,
            "the client's Collision.Damage is 44 bytes (collision.ts, and seven captured packets)");

        _ = ZonePacketHandler.HandleZonePacketForTest(driver, report);
        byte[] afterSmash = DrainOutput(driver);

        failures += Expect(ZoneDestructibles.DestroyedCount > 0,
            "driving a running car into a fence BREAKS IT — the defect, in one assertion "
                + "(zonepackethandlers.ts:912-943, 4.5 m, at most 5 props)");
        failures += Expect(ZoneDestructibles.DestroyedCount <= ZoneDestructibles.MaxPerReport,
            $"one collision report never costs more than {ZoneDestructibles.MaxPerReport} props");
        failures += Expect(ContainsBytes(afterSmash, [0xbb, 0x02, 0x00]),
            "and the driver's own wire carries the DtoStateChange that makes it vanish");

        int firstBreak = ZoneDestructibles.DestroyedCount;
        _ = ZonePacketHandler.HandleZonePacketForTest(driver, report);
        failures += Expect(ZoneDestructibles.DestroyedCount == firstBreak,
            "a second report at the same point breaks nothing — a prop is destroyed once");

        // ---- 4. condition, from the same report ------------------------------------------------
        failures += Expect(car.Condition < 100_000,
            "the same report took CONDITION off the car — raw/50 above the "
                + $"{ZoneVehicleResources.CollisionDamageFloor} floor. The reference's literal "
                + "5000-5500 band caught 1 of the 12 vehicle-named reports in the 19:53 session "
                + "(ReferenceCollisionWindowOnly is the flip back to it)");

        uint conditionAfterCollision = car.Condition;
        long now = ZoneHeartbeat.ServerClockMs;
        _ = ZoneVehicleResources.OnSelfReportedCollision(driver, car, 80_943, now);
        failures += Expect(car.Condition == conditionAfterCollision,
            "a repeat of the SAME peak inside the 500 ms burst window costs nothing — one impact "
                + "costs its peak once, the round-25 correction applied to the car");

        // ---- 5. the 0xaa report the client actually sent at 19:53 ------------------------------
        car.Condition = 100_000;
        car.DamageStage = 0;
        _ = DrainOutput(driver);

        // server.log.utf8.txt L16671 verbatim: transient 100000002, damage 146.28. Only the
        // transient id is rewritten, to this test's car.
        byte[] vehicleCollision = VehicleCollisionReport(car.TransientId, 146.28f);
        _ = ZonePacketHandler.HandleZonePacketForTest(driver, vehicleCollision);

        failures += Expect(car.Condition == 100_000 - 585,
            "0xaa VehicleCollision 146.28 costs 585 condition — the reference's damage * 4, "
                + "unchanged (zonepackethandlers.ts:1029). Ten of these went out in the 19:53 "
                + "session and every one was dropped");
        failures += Expect(ContainsBytes(DrainOutput(driver), [0x8e, 0x00]),
            "and the driver is sent the ResourceEvent that moves the durability bar");

        car.Condition = 100_000;
        _ = ZonePacketHandler.HandleZonePacketForTest(
            driver, VehicleCollisionReport(car.TransientId, 14.92f));
        failures += Expect(car.Condition == 100_000,
            $"a report at or under {ZoneVehicleResources.VehicleCollisionFloor:0} is ignored — "
                + "the parachute's own 14.92 at L2769 must not scratch anything");

        // ---- 6. the damage-effect ladder -------------------------------------------------------
        failures += Expect(
            ZoneVehicleResources.DamageEffectFor(ZoneVehicleRegistry.VehicleIdOffroader, 1) == 182
                && ZoneVehicleResources.DamageEffectFor(ZoneVehicleRegistry.VehicleIdOffroader, 4)
                    == 5227,
            "the Offroader's damage stages are effects 182/181/180/5227 — the reference's names, "
                + "each id re-verified against the CLIENT's ActorCompositeEffectDefinitions.xml");

        car.Condition = 60_000;
        car.DamageStage = 0;
        _ = DrainOutput(driver);
        _ = ZoneVehicleResources.OnVehicleCollisionReport(driver, car, 4_000f);
        byte[] stageWire = DrainOutput(driver);

        failures += Expect(car.Condition == 44_000 && car.DamageStage == 1,
            "crossing 50,000 puts the car in damage stage 1");
        failures += Expect(ContainsBytes(stageWire, [0x09, 0x1d, 0x00]),
            "and fires exactly one Command.PlayDialogEffect for that stage");

        _ = DrainOutput(driver);
        _ = ZoneVehicleResources.OnVehicleCollisionReport(driver, car, 200f);
        failures += Expect(!ContainsBytes(DrainOutput(driver), [0x09, 0x1d, 0x00]),
            "a second hit inside the same stage fires no second effect (the reference's "
                + "destroyedState guard)");

        // ---- 7. fuel ---------------------------------------------------------------------------
        car.Fuel = 10_000;
        car.EngineOn = true;
        car.EngineRpm = 0f;
        _ = DrainOutput(driver);

        ZoneVehicleResources.Tick(car);
        failures += Expect(car.Fuel == 10_000,
            "an idling engine at rpm 0 burns nothing — `if (this.engineRPM)` "
                + "(entities/vehicle.ts:1128)");
        failures += Expect(ContainsBytes(DrainOutput(driver), [0x8e, 0x00]),
            "but the FUEL ResourceEvent still goes out every tick, burning or not "
                + "(entities/vehicle.ts:1143-1149) — this server sent ONE 8e00 per car per mount "
                + "and never another, which is 'fuel does not go down' on the wire");

        car.EngineRpm = 2_000f;
        ZoneVehicleResources.Tick(car);
        failures += Expect(car.Fuel == 10_000 - 6,
            "rpm 2000 costs 6 fuel per 3 s tick — engineRPM * 0.003 exactly "
                + "(entities/vehicle.ts:1129-1131)");

        // The rpm itself comes off the wire, not from anywhere else: flag 0x800 of the driving
        // client's own position update, parsed and discarded by this server since round 1.
        ZonePositionUpdate.Update? rpmParse = ZonePositionUpdate.Parse(EngineRpmBody(2_000f));
        failures += Expect(rpmParse is { EngineRpm: { } read } && MathF.Abs(read - 2_000f) < 1f,
            "engineRPM is READ from the position update's 0x800 block at the reference's /10 "
                + "scale (h1z1protocol.ts:762-766) — the input the fuel formula needs and this "
                + "server threw away for eleven rounds");

        car.EffectTags.Add(ZoneVehicles.TurboEffectFor(car.VehicleId));
        uint beforeBoost = car.Fuel;
        ZoneVehicleResources.Tick(car);
        failures += Expect(beforeBoost - car.Fuel == 24,
            "and four times that while the boost is held (x4, same line)");
        car.EffectTags.Remove(ZoneVehicles.TurboEffectFor(car.VehicleId));

        // ---- 8. the tank runs dry --------------------------------------------------------------
        car.Fuel = 5;
        car.EngineRpm = 2_000f;
        _ = DrainOutput(driver);
        ZoneVehicleResources.Tick(car);
        byte[] dryWire = DrainOutput(driver);

        failures += Expect(car.Fuel == 0 && !car.EngineOn,
            "at zero fuel the ENGINE STOPS (entities/vehicle.ts:1135-1141)");
        failures += Expect(ContainsBytes(dryWire, [0x89, 0x1b]),
            "the driver is sent Vehicle.Engine engineOn=0");
        failures += Expect(ContainsText(dryWire, "will not run without fuel"),
            "and the reference's own no-fuel alert string");

        (long ticks, long fuelPackets, long conditionPackets, long dry) =
            ZoneVehicleResources.Census();
        Console.WriteLine(
            $"[R35] census — {ticks} fuel tick(s), {fuelPackets} FUEL 8e00, {conditionPackets} "
                + $"CONDITION 8e00, {dry} engine(s) stopped dry, "
                + $"{ZoneDestructibles.DestroyedCount} prop(s) broken");

        _ = ZoneMount.Dismount(driver);
        ZoneDestructibles.Reset();
        driver.WorldReleased = wasReleased;
        return failures;
    }

    /// <summary>
    /// <c>Collision.Damage</c> as the client sends it — <c>8f 01 00 | u64 characterId |
    /// u64 objectCharacterId | u32 | u32 damage | u32 cause | f32 x y z | u8</c>, 44 bytes.
    /// </summary>
    private static byte[] CollisionDamage(
        ulong characterId, ulong objectCharacterId, uint damage, uint cause,
        float x, float y, float z)
    {
        byte[] packet = new byte[44];
        packet[0] = 0x8f;
        packet[1] = 0x01;
        BitConverter.TryWriteBytes(packet.AsSpan(3), characterId);
        BitConverter.TryWriteBytes(packet.AsSpan(11), objectCharacterId);
        BitConverter.TryWriteBytes(packet.AsSpan(23), damage);
        BitConverter.TryWriteBytes(packet.AsSpan(27), cause);
        BitConverter.TryWriteBytes(packet.AsSpan(31), x);
        BitConverter.TryWriteBytes(packet.AsSpan(35), y);
        BitConverter.TryWriteBytes(packet.AsSpan(39), z);
        return packet;
    }

    /// <summary>
    /// <c>VehicleCollision</c> (<c>0xaa</c>) as the client sends it — the 19:53 session's own
    /// <c>aa 0b84d717 d5471243</c> is transient 100000002 and damage 146.28, and this rebuilds
    /// that shape for an arbitrary transient id.
    /// </summary>
    private static byte[] VehicleCollisionReport(uint transientId, float damage)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0xAA);
        w.WriteUInt2b(transientId);
        w.WriteSingle(damage);
        return w.ToArray();
    }

    /// <summary>A channel-2 payload carrying nothing but the <c>0x800</c> engineRPM block, at the
    /// parser's hundredths scale.</summary>
    private static byte[] EngineRpmBody(float rpm)
    {
        var w = new PacketWriter(16);
        w.WriteUInt16(0x0800);
        w.WriteUInt32(0);
        w.WriteUInt8(0);
        WriteRpmInt2b(w, (int)MathF.Round(rpm * 10f));
        return w.ToArray();
    }

    /// <summary>The signed 2-bit-length varint the client's position updates are made of, matching
    /// <c>ZonePositionUpdate</c>'s reader.</summary>
    private static void WriteRpmInt2b(PacketWriter w, int value)
    {
        // bit 0 is the sign, bits 1-2 are the extra-byte count and the magnitude is shifted left
        // by three — the exact inverse of ZonePositionUpdate.TryReadInt2b.
        uint magnitude = (uint)Math.Abs(value) << 3;
        uint extra = magnitude switch
        {
            > 0xffffff => 3u,
            > 0xffff => 2u,
            > 0xff => 1u,
            _ => 0u,
        };

        uint word = magnitude | (extra << 1) | (value < 0 ? 1u : 0u);

        for (int i = 0; i <= extra; i++)
        {
            w.WriteUInt8((byte)(word >> (i * 8)));
        }
    }

    private static int Round34BoostAndReentry(ZoneSession driver)
    {
        Console.WriteLine(
            "[R34] boost + re-entry — "
                + $"VehicleBoostEffectEcho={ZoneVehicleEffects.VehicleBoostEffectEcho} "
                + $"MotorEffectStopsEngine={ZoneVehicleEffects.MotorEffectStopsEngine} "
                + $"VehicleReentryFix={ZoneMount.VehicleReentryFix} "
                + $"(one-press window {ZoneMount.PostDismountGraceSamePressMs} ms) "
                + $"TurboBoost={ZoneVehicles.TurboBoost}");

        int failures = 0;
        ulong driverId = driver.Character.CharacterId;

        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, 1200f, 20f, 1200f);
        driver.SpawnedEntities.Add(car.CharacterId);
        driver.HasPlayerPosition = true;
        driver.PlayerX = car.X;
        driver.PlayerY = car.Y;
        driver.PlayerZ = car.Z;

        ZoneMount.ForgetSelect(driverId);
        _ = ZoneMount.MountRequest(driver, car.CharacterId);
        failures += Expect(driver.MountedVehicle == car.CharacterId, "driving, for the boost test");

        uint tag = ZoneVehicles.TurboEffectFor(car.VehicleId);
        failures += Expect(tag == 5016,
            "the offroader's composite effect TAG is 5016 — ClientEffects.txt row 90000, column "
                + "ACTIVE_COMP_EFFECT_ID");

        // ---- press #1 -------------------------------------------------------------------------
        // The head is the click session's L8739 verbatim: 9f 01 | 01000000 | 905f0100 (90000) |
        // b7860100 (100023). The server log truncates the hex at 24 of 71 bytes and nothing past
        // byte 14 is read by either the reference or us, so the tail is zeroed here and said so.
        List<byte[]> on = ZonePacketHandler.HandleZonePacketForTest(
            driver, AddEffect(ZoneVehicleEffects.EffectTurboOffroader, 100023, 71));

        failures += Expect(car.TurboOn,
            "9f 01 Effect.AddEffect 90000/100023 turns the turbo ON — this is the opcode the "
                + "client actually sends; rounds 23-33 listened on 0xa1 InitAbility, of which "
                + "this session carried ZERO");
        failures += Expect(on.Count == 0,
            "the boost going ON is answered with nothing to the driver (the reference's "
                + "setTurboState only broadcasts the tag to OTHERS)");

        // ---- release --------------------------------------------------------------------------
        byte[] release = RemoveEffect(
            ZoneVehicleEffects.EffectTurboOffroader, 100023, driverId, car.CharacterId);
        failures += Expect(release.Length == 54,
            "the client's Effect.RemoveEffect is 54 bytes — 2 + 12 + 8 + 8 + 8 + 16, and L8840 of "
                + "the click session is 54 bytes");

        List<byte[]> off = ZonePacketHandler.HandleZonePacketForTest(driver, release);
        Walk("client releases the boost key (Effect.RemoveEffect 0x9f 0x03)", off);

        failures += Expect(!car.TurboOn, "the turbo tag comes off again");
        failures += Expect(
            !ZoneVehicleEffects.VehicleBoostEffectEcho
                || (off.Count == 1 && off[0].Length == 54 && off[0][0] == 0x9f && off[0][1] == 0x03),
            "the release is answered with ONE 54-byte Effect.RemoveEffect echo — the packet that "
                + "frees the client's ClientEffectManager slot");

        if (ZoneVehicleEffects.VehicleBoostEffectEcho && off.Count == 1 && off[0].Length == 54)
        {
            byte[] echo = off[0];

            failures += Expect(BitConverter.ToUInt32(echo, 2) == 4,
                "the echo's unknownDword1 is 4 — sendRemoveEffectPacket's literal "
                    + "(abilitiesmanager.ts:470)");
            failures += Expect(
                BitConverter.ToUInt32(echo, 6) == ZoneVehicleEffects.EffectTurboOffroader
                    && BitConverter.ToUInt32(echo, 10) == 100023,
                "both effect ids come back unchanged (90000 / 100023)");
            failures += Expect(
                BitConverter.ToUInt64(echo, 14) == car.CharacterId
                    && BitConverter.ToUInt64(echo, 22) == driverId,
                "the two character ids are SWAPPED against the inbound packet — the car goes in "
                    + "targetCharacterData.characterId and the player in targetCharacterId, which "
                    + "is sendRemoveEffectPacket's own crossing");
            failures += Expect(BitConverter.ToUInt64(echo, 30) == 0, "guid2 is zero");
            failures += Expect(
                echo.AsSpan(38, 16).ToArray().All(b => b == 0), "unknownVector1 is [0,0,0,0]");
        }

        // ---- press #2: THE regression this round exists for -------------------------------------
        _ = ZonePacketHandler.HandleZonePacketForTest(
            driver, AddEffect(ZoneVehicleEffects.EffectTurboOffroader, 100023, 71));
        failures += Expect(car.TurboOn,
            "the SECOND boost press works — the whole defect in one assertion (the 18:55 session "
                + "got five 'failed to add busy effectId=90000' errors here)");
        _ = ZonePacketHandler.HandleZonePacketForTest(driver, release);

        // ---- the motor pair is recognised and, by default, not acted on -------------------------
        bool engineWas = car.EngineOn;
        _ = ZonePacketHandler.HandleZonePacketForTest(
            driver, AddEffect(ZoneVehicleEffects.EffectMotorRunOffroader1,
                ZoneVehicleEffects.EffectMotorRunOffroader2, 71));
        failures += Expect(car.EngineOn == engineWas,
            "Effect.AddEffect for the MotorRun pair (90001/100042 — the other two 0x9f packets in "
                + "the session, L4128 and L5321) leaves the engine exactly as it was");

        _ = ZonePacketHandler.HandleZonePacketForTest(
            driver, RemoveEffect(ZoneVehicleEffects.EffectMotorRunOffroader1,
                ZoneVehicleEffects.EffectMotorRunOffroader2, driverId, car.CharacterId));
        failures += Expect(
            car.EngineOn == (engineWas && !ZoneVehicleEffects.MotorEffectStopsEngine),
            "Effect.RemoveEffect for the MotorRun pair stops the engine only under "
                + "ZoneVehicleEffects.MotorEffectStopsEngine (default false — no capture has ever "
                + "carried that packet)");
        car.EngineOn = engineWas;

        // ---- re-entry, end to end ---------------------------------------------------------------
        _ = ZoneMount.OnMount(driver, DismountRequest());
        ZoneMount.ForgetSelect(driverId);
        _ = ZoneMount.MountRequest(driver, car.CharacterId);
        _ = ZoneMount.OnMount(driver, DismountRequest());

        Thread.Sleep(ZoneMount.PostDismountGraceSamePressMs + 100);
        driver.PlayerX = car.X + 2.0f;      // the click session's measured 1.4-3.0 m
        driver.PlayerZ = car.Z;

        List<byte[]> back =
            ZoneMount.OnVehicleSelect(driver, car.CharacterId, "PlayerSelect (r34 re-entry)");
        failures += Expect(
            !ZoneMount.VehicleReentryFix
                || (back.Count > 0 && driver.MountedVehicle == car.CharacterId),
            "get out, wait out the one-press window, press F standing 2.0 m from the door — you "
                + "get back in. Round 27 refused this at 1.4-3.0 m for up to 15 s "
                + "(server.log.utf8.txt L9648/L9694/L9757/L9829/L9887)");

        List<byte[]> outAgain = ZoneMount.OnMount(driver, DismountRequest());
        failures += Expect(Starts(outAgain, [0x71, 0x04]), "and back out again");

        List<byte[]> undone =
            ZoneMount.OnVehicleSelect(driver, car.CharacterId, "PlayerSelect (same press)");
        failures += Expect(
            !ZoneMount.PostDismountGrace || (undone.Count == 0 && driver.MountedVehicle == 0),
            "while the ONE-PRESS window is still open the interact half of the exit press is "
                + "still swallowed — the round-26 bug stays fixed");

        ZoneMount.ForgetSelect(driverId);
        driver.HasPlayerPosition = false;

        Console.WriteLine(
            failures == 0
                ? "[R34] boost fires every press and the car can be re-entered."
                : $"[R34] ⚠️ {failures} round-34 assertion(s) FAILED.");

        return failures;
    }

    /// <summary>The client's <c>Effect.AddEffect</c> (<c>0x9f01</c>). Head verbatim from the click
    /// session; the tail past byte 14 is padding neither side reads.</summary>
    private static byte[] AddEffect(uint effectId1, uint effectId2, int length)
    {
        byte[] packet = new byte[length];
        packet[0] = ZoneVehicleEffects.EffectsBase;
        packet[1] = ZoneVehicleEffects.AddEffectSub;
        BitConverter.TryWriteBytes(packet.AsSpan(2), 1u);
        BitConverter.TryWriteBytes(packet.AsSpan(6), effectId1);
        BitConverter.TryWriteBytes(packet.AsSpan(10), effectId2);
        return packet;
    }

    /// <summary>The client's <c>Effect.RemoveEffect</c> (<c>0x9f03</c>), all 54 bytes. The first 24
    /// are the click session's L8840 verbatim
    /// (<c>9f0301000000905f0100b786010005000000000000710200…</c>); the rest is the schema's own
    /// shape — <c>targetCharacterId</c>, <c>guid2 = 0</c>, <c>unknownVector1 = [0,0,0,0]</c> — which
    /// the 54-byte length confirms.</summary>
    private static byte[] RemoveEffect(
        uint effectId1, uint effectId2, ulong sourceCharacterId, ulong targetCharacterId)
    {
        byte[] packet = new byte[54];
        packet[0] = ZoneVehicleEffects.EffectsBase;
        packet[1] = ZoneVehicleEffects.RemoveEffectSub;
        BitConverter.TryWriteBytes(packet.AsSpan(2), 1u);
        BitConverter.TryWriteBytes(packet.AsSpan(6), effectId1);
        BitConverter.TryWriteBytes(packet.AsSpan(10), effectId2);
        BitConverter.TryWriteBytes(packet.AsSpan(14), sourceCharacterId);
        BitConverter.TryWriteBytes(packet.AsSpan(22), targetCharacterId);
        return packet;
    }

    private static int PlacementChecks()
    {
        Console.WriteLine();
        Console.WriteLine(
            "--- round 24: distance-aware placement "
                + $"(DistanceAwareVehicles={ZoneWorldObjects.DistanceAwareVehicles}, "
                + $"N={ZoneWorldObjects.VehicleGuaranteeCars}, "
                + $"radius={ZoneWorldObjects.VehicleGuaranteeRadius:0}, "
                + $"fallback={ZoneWorldObjects.VehicleGuaranteeFallbackRadius:0}, "
                + $"budget={ZoneWorldObjects.VehicleBudget}, "
                + $"RelocateToDropPoint={ZoneVehicles.RelocateToDropPoint}, "
                + $"SkipFallbackWhenWorldCovers={ZoneVehicles.SkipFallbackWhenWorldCovers}) ---");

        if (!ZoneWorldObjects.Populated || ZoneWorldObjects.VehicleSnapshot().Count == 0)
        {
            Console.WriteLine(
                "[MOUNT]   SKIP no world data on this machine — the placement guarantee has "
                    + "nothing to place. Expected only on a tree with no reference checkout.");
            return 0;
        }

        if (!ZoneWorldObjects.DistanceAwareVehicles)
        {
            Console.WriteLine(
                "[MOUNT]   SKIP DistanceAwareVehicles is OFF — the round-23 blind draw is a "
                    + "supported revert position, so this section measures nothing.");
            return 0;
        }

        int failures = 0;
        List<WorldEntity> cars = ZoneWorldObjects.VehicleSnapshot();

        failures += Expect(
            cars.Count >= Math.Min(ZoneWorldObjects.VehicleBudget, 403),
            $"the budget is REACHED, not attempted — {cars.Count} car(s) placed against a budget "
                + $"of {ZoneWorldObjects.VehicleBudget} (round 23 made 40 attempts and kept "
                + "whatever survived them)");

        // 1. Every guarantee target: N within 150 m where the data can supply it, N within the
        //    fallback radius otherwise, and never fewer than the data holds.
        int shortAt150 = 0;
        int shortAtFallback = 0;

        foreach (ZoneWorldObjects.VehicleCoverage target in ZoneWorldObjects.VehicleCoverages)
        {
            int achievable = Math.Min(
                ZoneWorldObjects.VehicleGuaranteeCars, target.CandidatesWithin);

            if (target.Within < achievable) { shortAt150++; }

            if (target.WithinFallback < ZoneWorldObjects.VehicleGuaranteeCars) { shortAtFallback++; }
        }

        failures += Expect(
            shortAt150 == 0,
            $"every one of {ZoneWorldObjects.VehicleCoverages.Count} guarantee target(s) holds "
                + $"min(N, rows that exist) car(s) within {ZoneWorldObjects.VehicleGuaranteeRadius:0} m "
                + $"— {shortAt150} short");

        failures += Expect(
            shortAtFallback == 0,
            $"every guarantee target holds {ZoneWorldObjects.VehicleGuaranteeCars} car(s) within "
                + $"{ZoneWorldObjects.VehicleGuaranteeFallbackRadius:0} m — {shortAtFallback} short");

        // 2. The whole rail, not just the thinned targets: a sweep must never be able to report
        //    `vehicles 0` from a landing point.
        int roster = ZoneMatchFlow.MaxPlayers;
        int blind = 0;
        float worst = 0f;

        for (int index = 0; index < roster; index++)
        {
            (float x, float z) = ZoneDropPoint.RailPoint(index, roster);
            (_, float distance) = ZoneWorldObjects.NearestVehicle(x, z);

            if (distance > 310f) { blind++; }

            worst = MathF.Max(worst, distance);
        }

        failures += Expect(
            blind == 0,
            $"all {roster} landing points of a full roster have a car inside a vehicle's own "
                + $"310-unit render distance, so no world-stream sweep can report `vehicles 0` "
                + $"— {blind} blind, worst nearest car {worst:0} m");

        // 3. THE 18:05 REPLAY. Not a fixture: the coordinate the client's own server log recorded
        //    the player standing at, run through the shipped selection.
        Console.WriteLine(
            "[MOUNT]   18:05 replay — what a stream sweep at the logged landing "
                + $"({Landing1805.X:0.0}, {Landing1805.Y:0.0}, {Landing1805.Z:0.0}) would send:");

        List<(WorldEntity Car, float Distance)> streamed =
            [.. cars
                .Select(car => (Car: car, Distance: MathF.Sqrt(
                    ((car.X - Landing1805.X) * (car.X - Landing1805.X))
                        + ((car.Z - Landing1805.Z) * (car.Z - Landing1805.Z)))))
                .Where(static row => row.Distance <= 310f)
                .OrderBy(static row => row.Distance)];

        foreach ((WorldEntity car, float distance) in streamed)
        {
            Console.WriteLine(
                $"[MOUNT]     {distance,7:0.0} m  {car.Name,-10} model {car.ModelId} "
                    + $"guid 0x{car.CharacterId:x16} at ({car.X:0.0}, {car.Y:0.0}, {car.Z:0.0})");
        }

        failures += Expect(
            streamed.Count > 0,
            $"the 18:05 landing streams {streamed.Count} car(s) — the session that produced this "
                + "coordinate streamed ZERO, thirty sweeps running");

        failures += Expect(
            streamed.Count > 0 && streamed[0].Distance <= ZoneWorldObjects.VehicleGuaranteeRadius,
            "the nearest car to the 18:05 landing is inside the guarantee radius "
                + (streamed.Count > 0 ? $"({streamed[0].Distance:0.0} m)" : "(none placed)")
                + " — Z2_vehicleLocations.json has a row 9.7 m from that point and round 23's "
                + "blind draw did not take it");

        failures += Expect(
            streamed.Count >= ZoneWorldObjects.VehicleGuaranteeCars,
            $"at least N={ZoneWorldObjects.VehicleGuaranteeCars} car(s) are inside the sweep "
                + $"radius of the 18:05 landing — {streamed.Count}");

        return failures;
    }

    // ---- helpers ------------------------------------------------------------------------------

    /// <summary>A one-driver <c>Vehicle.OwnerPassengerList</c> built from a throwaway registry
    /// entry, so the escape-hatch writer has an oracle even while its switch is FALSE.</summary>
    private static byte[] OwnerPassengerListFixture()
    {
        ZoneVehicleRegistry.Reset();
        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, 0f, 0f, 0f);
        car.Seats[0] = Rider;
        byte[] packet = ZoneMount.OwnerPassengerList(Vehicle, car);
        ZoneVehicleRegistry.Reset();
        return packet;
    }

    /// <summary>One <c>passengerSchema</c> element on its own, so the identity string and the
    /// trailing byte can be asserted without a whole packet around them.</summary>
    private static byte[] PassengerEntry(
        ulong characterId, string name, string unknownString1, byte seatByte)
    {
        var w = new LoginWriter(96);
        ZoneMount.WritePassengerEntry(w, characterId, name, unknownString1, seatByte);
        return w.ToArray();
    }

    // ================================================================================================
    // ROUND 25 — the reference session's own enter / drive / exit, replayed against our handlers.
    // ================================================================================================

    /// <summary>
    /// The mount burst the reference sent, as opcode tags, in order
    /// (<c>out\refsessions\20260821-193623\packets.log</c> 7156-7172, 19:39:16.441-.442). The
    /// container packets it interleaves (<c>f101 / c902 / 1102 / 8704</c> — the vehicle's own
    /// inventory, <c>mountContainer</c>) are not in this list because this server has no vehicle
    /// container yet; that is the one declared residual.
    /// </summary>
    private const string ReferenceMountBurst =
        "0f3b 1139 a106 8901 7102 8902";

    /// <summary>
    /// What followed it (7207-7212 and 7218-7223): the <b>rebuild</b> and then the SAME burst,
    /// twice more. The client's own mount log flips from <c>rider state 0000000000000000</c> to a
    /// real pointer across exactly this boundary, and the exit key reads that pointer.
    /// </summary>
    private const string ReferenceResync =
        "dc 8e00 " + ReferenceMountBurst + " " + ReferenceMountBurst;

    /// <summary>
    /// The dismount burst (17647-17649, 19:40:28.399-.401): DismountResponse, cleared Occupy,
    /// cleared Owner. <c>891b</c> is ours — the reference's chute had no engine to stop, but
    /// <c>dismountVehicle</c> stops one in exactly this slot, before the Occupy.
    /// </summary>
    private const string ReferenceDismountBurst = "7104 891b 8902 8901";

    /// <summary>
    /// Literal c2s bytes lifted from the reference session, guid and all. Retargeted onto our own
    /// vehicle before they are fed in, so what is replayed is the reference's packet SHAPE with
    /// our state.
    /// </summary>
    private const string RefCurrentMoveMode5 = "892702d7a00f79e5a6f405";

    private const string RefCurrentMoveMode1 = "892702d7a00f79e5a6f401";

    private const string RefAutoMountEcho = "891902d7a00f79e5a6f40000000000";

    private const string RefVehicleDismiss = "89180000000000000000";

    /// <summary>The 3-byte exit-key packet, verbatim from the USER's 19:24 session (z1log4.txt
    /// L15896, <c>tunnelled ch=0 opcode=0x71 3 bytes 710301</c>) — the only <c>0x71 0x03</c> that
    /// session ever produced, and it came at shutdown, after the HUD windows closed.</summary>
    private const string UserExitKeyPacket = "710301";

    /// <summary>
    /// The ONLY <c>ResourceEvent</c> the reference session sent in eight minutes, verbatim
    /// (<c>packets.log</c> line 7206, 19:39:16.636, 207 B, s2c): the parachute's FUEL = 10,000
    /// and CONDITION = 100,000, in the post-rebuild burst. <c>0x8e</c> has no capture bytes, so
    /// this line IS the oracle for the vehicle form of the packet.
    /// </summary>
    private const string ReferenceVehicleResourceEvent =
        "8e00000000000102d7a00f79e5a6f402000000320000008c010000320000000000000010270000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000001000000310200000100000000000000a08601000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000";

    private static int ReferenceEnterDriveExit(ZoneSession driver)
    {
        Console.WriteLine(
            "[MOUNT] --- round 25: the reference session's enter -> drive -> EXIT, replayed "
                + $"(MountRebuildResync={ZoneMount.MountRebuildResync}, "
                + $"{ZoneMount.MountResyncBursts} resync burst(s), "
                + $"ReferenceDismountOrder={ZoneMount.ReferenceDismountOrder}) ---");

        int failures = 0;

        VehicleInstance car = ZoneVehicleRegistry.Spawn(
            ZoneVehicleRegistry.VehicleIdOffroader, 700f, 30f, 800f);
        driver.SpawnedEntities.Add(car.CharacterId);

        // --- ENTER ------------------------------------------------------------------------------
        List<byte[]> mount = ZoneMount.MountRequest(driver, car.CharacterId);
        Walk("round 25: enter (the reference's mountVehicle burst + its post-rebuild re-feed)",
            mount);

        string got = Tags(mount);
        string want = ZoneMount.MountRebuildResync
            ? Normalise(ReferenceMountBurst + " 891b " + ReferenceResync)
            : Normalise(ReferenceMountBurst + " 891b");

        failures += Expect(got == want,
            "the mount sequence matches the reference's, packet for packet and in order"
                + $"\n[MOUNT]        reference + ours : {want}"
                + $"\n[MOUNT]        ours             : {got}");

        // ⚠️ THE ROUND-25 HEADLINE. One burst is what round 24 sent and the client answered it
        // with `rider state 0000000000000000` and 13 x VehicleCannotExit, never emitting 0x71 0x03.
        byte[]? rebuilt = Find(mount, [0xdc]);
        failures += Expect(
            !ZoneMount.MountRebuildResync || rebuilt is not null,
            "the mount PUSHES LightweightToFullVehicle — our world streamer already sent the full "
                + "vehicle at spawn time, so the client never asks for the rebuild the reference's "
                + "client asks for, and without it the possession burst lands on an entity with no "
                + "seat manager and an empty occupant array");
        failures += Expect(
            !ZoneMount.MountRebuildResync || !ZoneVehicles.FullVehicleOccupants
                || (rebuilt is not null && Contains(rebuilt, driver.Character.CharacterId)),
            "the pushed rebuild carries the rider — FUN_141452840 needs a non-null entry in the "
                + "occupant array at +0x1b8, and that is the array this packet writes");

        // ⚠️ THE FUEL BANNER. Byte-for-byte against the reference's own 207-byte packet, with the
        // parachute's guid and its 10,000 / 100,000 rows — the one 0x8e00 in its whole session.
        string ourChute = Convert.ToHexString(
            ZoneVehicles.Resources(0xf4a6e5790fa0d702UL, 10_000, 100_000)).ToLowerInvariant();

        failures += Expect(
            !ZoneVehicles.SendVehicleResources || ourChute == ReferenceVehicleResourceEvent,
            "ResourceEvent for a vehicle is BYTE-IDENTICAL to the reference session's own "
                + $"(line 7206, 207 B, FUEL 10000 + CONDITION 100000) — {ourChute.Length / 2} B"
                + (ourChute == ReferenceVehicleResourceEvent
                    ? string.Empty
                    : $"\n[MOUNT]        reference : {ReferenceVehicleResourceEvent}"
                        + $"\n[MOUNT]        ours      : {ourChute}"));

        byte[]? resources = Find(mount, [0x8e, 0x00]);
        failures += Expect(
            !ZoneMount.MountRebuildResync || !ZoneVehicles.SendVehicleResources
                || resources is { Length: 207 },
            "the mount burst carries the vehicle's FUEL and CONDITION — our 0xdc writes "
                + "`stats count = 0`, so before round 25 the client held NO resources for any "
                + "vehicle, which is what 'This vehicle is missing one of its parts or has run "
                + "out of fuel.' means (visual report §4, held on screen for 15 s under the chute)");
        failures += Expect(
            !ZoneVehicles.SendVehicleResources || resources is null
                || Contains(resources, 100_000u),
            "CONDITION is 100,000 — the reference's spawn value for every vehicle "
                + "(entities/vehicle.ts:254)");

        int occupies = Count(mount, [0x89, 0x02]);
        failures += Expect(
            occupies == (ZoneMount.MountRebuildResync ? 1 + ZoneMount.MountResyncBursts : 1),
            $"Vehicle.Occupy is sent {occupies} time(s) — the reference sent it THREE times for "
                + "one mount, and the client's mount log only reported a non-null rider state "
                + "from the second onward");

        // --- DRIVE ------------------------------------------------------------------------------
        // The reference session carries 6,458 of these, all c2s, exactly two payloads alternating
        // 05 / 01 at ~90/s. Round 23 read a fast 5<->1 flap as the starved-possession
        // fingerprint; the reference proves it is ALSO what a healthy ride looks like, so the
        // cadence alarm stays a hint, not a verdict.
        long before = driver.MoveModeReports;

        for (int i = 0; i < 8; i++)
        {
            _ = ZoneMount.OnVehicle(driver, Retarget(RefCurrentMoveMode5, car.CharacterId));
            _ = ZoneMount.OnVehicle(driver, Retarget(RefCurrentMoveMode1, car.CharacterId));
        }

        failures += Expect(driver.MoveModeReports - before == 16,
            "16 replayed Vehicle.CurrentMoveMode packets are counted and answered with silence, "
                + "as the reference answers all 6,458 of its own");
        failures += Expect(driver.MountedVehicle == car.CharacterId,
            "the driver is still aboard after the move-mode stream — CurrentMoveMode mutates "
                + "nothing, in the reference or here");

        List<byte[]> echo =
            ZoneMount.OnAutoMount(driver, Retarget(RefAutoMountEcho, car.CharacterId));
        failures += Expect(echo.Count > 0 && !Starts(echo, [0x89, 0x19]),
            "the reference's own AutoMount echo bytes are answered with a possession burst and no "
                + "second AutoMount");

        // --- EXIT -------------------------------------------------------------------------------
        List<byte[]> exit = ZoneMount.OnMount(driver, Hex(UserExitKeyPacket));
        Walk("round 25: the exit key (71 03 01 — the user's own 19:24 bytes)", exit);

        failures += Expect(driver.MountedVehicle == 0,
            "the 3-byte exit-key packet the user's client actually sent gets them out — it is "
                + "shorter than a guid, so nothing may be read past its end");

        string exitTags = Tags(exit);
        string wantExit = Normalise(
            ReferenceDismountTail(ZoneMount.ReferenceDismountOrder));

        failures += Expect(exitTags == wantExit,
            "the dismount sequence matches the reference's"
                + $"\n[MOUNT]        reference + ours : {wantExit}"
                + $"\n[MOUNT]        ours             : {exitTags}");

        byte[]? clearedOccupy = Find(exit, [0x89, 0x02]);
        failures += Expect(clearedOccupy is { Length: 51 },
            "the cleared Vehicle.Occupy is the reference's 51 B zero-guid form "
                + "(session line 17648: 8902 0000000000000000 <rider> …)");
        failures += Expect(Find(exit, [0x89, 0x01]) is { Length: 30 },
            "the cleared Vehicle.Owner is the reference's 30 B form (line 17649)");
        failures += Expect(Find(exit, [0x71, 0x04]) is { Length: 24 },
            "Mount.DismountResponse is the reference's 24 B form (line 17647)");

        // The reference's client sent Vehicle.Dismiss AFTER the server's dismount burst, with a
        // ZERO guid — an acknowledgement, not a request. It must not fault or re-dismount.
        List<byte[]> dismissAck = ZoneMount.OnVehicle(driver, Hex(RefVehicleDismiss));
        failures += Expect(dismissAck.Count == 0 && driver.MountedVehicle == 0,
            "the reference's post-exit Vehicle.Dismiss (zero guid, line 17659) is a no-op — the "
                + "player is already out and there is nothing left to answer");

        return failures;
    }

    /// <summary>The dismount tags we expect, with our two additions to the reference's three
    /// packets called out where they land.</summary>
    private static string ReferenceDismountTail(bool referenceOrder) => referenceOrder
        ? ReferenceDismountBurst + " 1139"                // 7104 891b 8902 8901 | ours
        : "7104 8902 1139 891b 8901";                     // round 24's order

    /// <summary>Opcode tags of a packet list, vehicle/mount families only, in order. Anything
    /// another agent appends to the burst (0x95 equipment, 0xd7 world) is filtered out so this
    /// assertion belongs to this file alone.</summary>
    private static string Tags(List<byte[]> packets)
    {
        var tags = new List<string>();

        foreach (byte[] packet in packets)
        {
            if (packet.Length < 2) { continue; }

            string tag = (packet[0], packet[1]) switch
            {
                (0xdc, _) => "dc",
                (0xd8, _) => "d8",
                (0x0f, 0x3b) or (0x0f, 0x01) or (0x11, 0x39) or (0x71, _) or (0x89, _)
                    or (0xa1, _) or (0x8e, 0x00) => $"{packet[0]:x2}{packet[1]:x2}",
                _ => string.Empty,
            };

            if (tag.Length > 0) { tags.Add(tag); }
        }

        return string.Join(' ', tags);
    }

    private static string Normalise(string tags) =>
        string.Join(' ', tags.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static int Count(List<byte[]> packets, byte[] prefix)
    {
        int n = 0;

        foreach (byte[] packet in packets)
        {
            if (packet.Length >= prefix.Length
                && packet.AsSpan(0, prefix.Length).SequenceEqual(prefix))
            {
                n++;
            }
        }

        return n;
    }

    private static byte[] Hex(string hex) => Convert.FromHexString(hex);

    /// <summary>A literal reference packet with its guid (bytes 2..10) swapped for ours.</summary>
    private static byte[] Retarget(string hex, ulong guid)
    {
        byte[] packet = Convert.FromHexString(hex);
        BitConverter.TryWriteBytes(packet.AsSpan(2, sizeof(ulong)), guid);
        return packet;
    }

    private static int Expect(bool condition, string what)
    {
        Console.WriteLine($"[MOUNT]   {(condition ? "ok  " : "⚠️ FAIL")} {what}");
        return condition ? 0 : 1;
    }

    private static void Walk(string label, List<byte[]> packets)
    {
        Console.WriteLine($"[MOUNT] {label} — {packets.Count} packet(s)");

        foreach (byte[] packet in packets)
        {
            Console.WriteLine(
                $"[MOUNT]   {Name(packet)}  {packet.Length} B  "
                    + Convert.ToHexString(packet).ToLowerInvariant());
        }
    }

    /// <summary>Names a packet from its opcode bytes, so the sequence reads as a protocol trace
    /// rather than as hex.</summary>
    private static string Name(byte[] packet) => packet.Length < 2
        ? "(empty)"
        : (packet[0], packet[1]) switch
        {
            (0x0f, 0x3b) => "Character.ManagedObject      ",
            (0x11, 0x39) => "ClientUpdate.ManagedControl  ",
            (0x71, 0x02) => "Mount.MountResponse          ",
            (0x71, 0x04) => "Mount.DismountResponse       ",
            (0x71, 0x0b) => "Mount.SeatChangeResponse     ",
            (0x89, 0x01) => "Vehicle.Owner                ",
            (0x89, 0x02) => "Vehicle.Occupy               ",
            (0x89, 0x19) => "Vehicle.AutoMount            ",
            (0x89, 0x1b) => "Vehicle.Engine               ",
            (0x89, 0x1c) => "Vehicle.AccessType           ",
            (0x89, 0x18) => "Vehicle.Dismiss              ",
            (0x71, 0x03) => "Mount.DismountRequest        ",
            (0xa1, 0x06) => "Abilities.SetVehicleAbilities",
            (0xa1, 0x0f) => "Abilities.VehicleDeactivate  ",
            (0x0f, 0x15) => "Character.AddEffectTag       ",
            (0x0f, 0x16) => "Character.RemoveEffectTag    ",
            (0xd8, _) => "AddLightweightVehicle        ",
            (0xdc, _) => "LightweightToFullVehicle     ",
            (0x79, _) => "PlayerUpdatePosition (relay) ",
            _ => $"0x{packet[0]:x2} 0x{packet[1]:x2}                    ",
        };

    /// <summary>The first packet in the list beginning with the given opcode bytes, or null.</summary>
    private static byte[]? Find(List<byte[]> packets, byte[] prefix)
    {
        foreach (byte[] packet in packets)
        {
            if (packet.Length >= prefix.Length
                && packet.AsSpan(0, prefix.Length).SequenceEqual(prefix))
            {
                return packet;
            }
        }

        return null;
    }

    /// <summary>Whether a packet contains a little-endian u64 anywhere - "is this character in the
    /// passengers array?" without re-parsing the whole schema.</summary>
    private static bool Contains(byte[] packet, ulong value) =>
        packet.AsSpan().IndexOf(BitConverter.GetBytes(value).AsSpan()) >= 0;

    /// <summary>Whether a packet contains a little-endian u32 anywhere.</summary>
    private static bool Contains(byte[] packet, uint value) =>
        packet.AsSpan().IndexOf(BitConverter.GetBytes(value).AsSpan()) >= 0;

    /// <summary>Whether a packet contains an ASCII string anywhere (identity.characterName).</summary>
    private static bool ContainsText(byte[] packet, string text) =>
        packet.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(text).AsSpan()) >= 0;

    /// <summary>The extra bytes a named identity adds to a packet that embeds ONE passenger:
    /// zero when names are off, otherwise the UTF-8 length of the session's own name.</summary>
    private static int NameCost(ZoneSession session) =>
        ZoneMount.PassengerNames ? System.Text.Encoding.UTF8.GetByteCount(session.Character.Name ?? string.Empty) : 0;

    /// <summary><c>Mount.DismountRequest</c> (0x71 0x03) as the client sends it when the exit key
    /// passes its own local exit-point search. Three bytes on the wire in the round-22 log.</summary>
    /// <summary>A c2s <c>Mount.MountRequest</c> as the client's own writer lays it out
    /// (<c>FUN_140467c10</c>): <c>71 01 | u64 targetGuid | u32 seatId | u8 0 | u8 flag</c>.</summary>
    private static byte[] ClientMountRequest(ulong vehicleGuid, uint seatId)
    {
        var w = new LoginWriter(16);
        w.WriteUInt8(ZoneMount.MountBase);
        w.WriteUInt8(ZoneMount.MountRequestSub);
        w.WriteUInt64(vehicleGuid);
        w.WriteUInt32(seatId);
        w.WriteUInt8(0);
        w.WriteUInt8(1);
        return w.ToArray();
    }

    private static byte[] DismountRequest() => [ZoneMount.MountBase, ZoneMount.DismountRequestSub, 0x00];

    /// <summary><c>Vehicle.Dismiss</c> (0x89 0x18) - the client's other way out.</summary>
    private static byte[] Dismiss() => [ZoneMount.VehicleBase, ZoneMount.VehicleDismissSub];

    /// <summary>
    /// <c>Abilities.InitAbility</c> (0xa101) as the client sends it on the boost key going DOWN:
    /// two dwords then the abilityId. Only the prefix up to abilityId is built - the handler reads
    /// nothing past it, and inventing the rest would be inventing a layout.
    /// </summary>
    private static byte[] InitAbility(uint abilityId)
    {
        var w = new LoginWriter(32);
        w.WriteUInt8(0xa1);
        w.WriteUInt8(0x01);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteUInt32(abilityId);
        return w.ToArray();
    }

    /// <summary><c>Abilities.UninitAbility</c> (0xa103), 14 B, the shape the capture proves:
    /// <c>a1 03 | u32 | u32 abilityId | u32</c>.</summary>
    private static byte[] UninitAbility(uint abilityId)
    {
        var w = new LoginWriter(16);
        w.WriteUInt8(0xa1);
        w.WriteUInt8(0x03);
        w.WriteUInt32(4);
        w.WriteUInt32(abilityId);
        w.WriteUInt32(3);
        return w.ToArray();
    }

    /// <summary>Whether any packet in the list begins with the given opcode bytes.</summary>
    private static bool Starts(List<byte[]> packets, byte[] prefix)
    {
        foreach (byte[] packet in packets)
        {
            if (packet.Length >= prefix.Length && packet.AsSpan(0, prefix.Length).SequenceEqual(prefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The client's inbound AutoMount: <c>89 19 | u64 guid | u8 false | u32 0</c>.
    /// <c>unknownBoolean1 = false</c> is what makes it a mount REQUEST rather than an echo of
    /// ours.</summary>
    private static byte[] AutoMountEcho(ulong guid)
    {
        var w = new LoginWriter(16);
        w.WriteUInt8(ZoneMount.VehicleBase);
        w.WriteUInt8(ZoneMount.VehicleAutoMountSub);
        w.WriteUInt64(guid);
        w.WriteBool(false);
        w.WriteUInt32(0);
        return w.ToArray();
    }

    /// <summary>
    /// A <c>PlayerUpdateManagedPosition</c> (0x91) as the driving client sends it: the opcode, the
    /// vehicle's transientId as a 2-bit-length varint, then a positionUpdate carrying only a
    /// position. Built with the same packers <see cref="ZoneVehicles"/> uses so the relay is
    /// exercised against a real packet rather than a hand-typed one.
    /// </summary>
    private static byte[] ManagedPosition(uint transientId, float x, float y, float z)
    {
        var w = new LoginWriter(48);
        w.WriteUInt8(0x91);
        w.WriteUInt2b(transientId);
        w.WriteUInt16(0x0002);               // flags — position only
        w.WriteUInt32(0);                    // sequenceTime
        w.WriteUInt8(0);                     // unknown3_int8
        WriteSignedInt2b(w, x * 100f);
        WriteSignedInt2b(w, y * 100f);
        WriteSignedInt2b(w, z * 100f);
        return w.ToArray();
    }

    /// <summary>A local copy of <c>packSignedIntWith2bitLengthValue</c> for the probe's own test
    /// packet — deliberately NOT shared with <see cref="ZoneVehicles"/>, so a bug in the writer
    /// cannot cancel itself out against a bug in the test.</summary>
    private static void WriteSignedInt2b(LoginWriter w, float scaled)
    {
        int rounded = (int)MathF.Round(scaled);
        uint value = ((uint)Math.Abs((long)rounded)) << 3;
        int n = value > 0xffffff ? 3 : value > 0xffff ? 2 : value > 0xff ? 1 : 0;
        value |= (uint)n << 1;
        if (rounded < 0) { value |= 1; }

        for (int i = 0; i <= n; i++)
        {
            w.WriteUInt8((byte)(value & 0xff));
            value >>= 8;
        }
    }

    private static ZoneSession FakeSession(int port, ulong characterId, string name)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new PlayerCharacter { CharacterId = characterId, Name = name });
        session.Match.Reset();
        return session;
    }

    /// <summary>True if the zone packet appears inside any datagram the session has queued — a
    /// search, not an equality test, because the datagram carries SOE framing around it.</summary>
    private static bool ReceivedContains(ZoneSession session, byte[] zonePacket)
    {
        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            if (datagram.AsSpan().IndexOf(zonePacket.AsSpan()) >= 0) { return true; }
        }

        return false;
    }
}
