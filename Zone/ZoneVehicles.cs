using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// AddLightweightVehicle (0xd8) — puts a vehicle in the world.
///
/// <para>
/// The layout is <see cref="ZoneNpcs"/>'s shared lightweight body (195 bytes) plus a 40-byte
/// vehicle tail. Both halves are now capture-backed: the captured reference server sent six of these
/// (2 distinct vehicles × 3 sessions) at exactly 235 bytes, walked field by field in
/// <c>research/wave20260820\entities_layouts.md §1.1</c>.
/// </para>
///
/// <para>
/// ⚠️ <b>THE TAIL'S positionUpdate WAS EMPTY AND IS NOT ANY MORE — the one capture-backed defect
/// this wave fixes in a packet that already ships.</b> Our tail was
/// <c>u64 + u32 + u32 + 7-byte-empty-positionUpdate + 4-byte-empty-string = 27 B</c>; the wire is
/// <b>40 B</b>, and the extra 13 bytes are a POPULATED position block:
/// <c>flags 0x00da | sequenceTime 0 | version 0 | 13 packed bytes</c> carrying position,
/// frontTilt, sideTilt, verticalSpeed and horizontalSpeed. See <see cref="WritePositionUpdate"/>.
/// </para>
///
/// <para>
/// <b>sequenceTime is ZERO on a vehicle.</b> Both captured vehicles, all six packets. That is the
/// third clock domain in this protocol (players stamp their own sequence, the server stamps
/// <c>ZoneHeartbeat.ServerClockMs</c>, vehicles stamp nothing) and it is the field most likely to
/// be "helpfully" filled in by someone porting from the player path.
/// </para>
///
/// <para>
/// Entering, driving and seating live in <see cref="ZoneMount"/>; <see cref="ZoneVehicleRegistry"/>
/// owns the state. This file only makes a vehicle EXIST.
/// </para>
/// </summary>
internal static class ZoneVehicles
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> TRUE writes the capture's 40-byte tail (populated positionUpdate);
    /// FALSE restores the pre-wave 27-byte tail exactly, which is what <c>--dump-world</c>'s
    /// archived baseline holds. This is the one sanctioned dump delta of this wave, so it gets its
    /// own switch rather than sharing <see cref="ZoneMount.Enabled"/>.
    ///
    /// <para>
    /// Default TRUE. If vehicles stop appearing after this wave, flip this FIRST: it is the only
    /// change to a packet that was already rendering.
    /// </para>
    /// </summary>
    internal static readonly bool CaptureVehicleTail = true;

    /// <summary>Reference <c>ModelIds.OFFROADER</c>.</summary>
    private const uint Offroader = 10060;

    /// <summary>Reference <c>ModelIds.PICKUP_TRUCK</c>.</summary>
    private const uint PickupTruck = 9258;

    /// <summary>Distinct high nibble again, so vehicle guids cannot collide with NPC (0x5...)
    /// or item (0x4...) guids.</summary>
    private const ulong GuidBase = 0x6000000000000000UL;

    /// <summary>transientIds continue past the NPC block rather than restarting — the id space
    /// is per zone, not per packet type, and a collision would make two entities the same entity
    /// as far as position and interaction traffic is concerned.</summary>
    private const uint TransientIdBase = 100;

    /// <summary>
    /// <c>VehicleId</c> is the client's vehicle-definition id, and it is NOT the model id. The
    /// reference maps one to the other: model 9258 (pickup) is vehicle 2, and anything it does
    /// not recognise falls back to 1. Sending 0 leaves the client with a car-shaped prop — a
    /// model with no vehicle definition behind it, so no physics, no seats, nothing to collide
    /// with. That is what the first three attempts did.
    /// </summary>
    /// <remarks>
    /// <b>ROUND 24 — these two moved.</b> They stood at the Z2 arrival point, which round 23's drop
    /// now flies the player 2.4 km away from before the match starts, so the only two cars this
    /// server guaranteed anybody were stranded behind them. They are derived once, lazily, from
    /// <see cref="ZoneDropPoint"/> — see <see cref="DeriveSpawns"/> — and on a boot with world data
    /// they are not sent at all, because <see cref="ZoneWorldObjects"/> now places real rows there.
    /// </remarks>
    private static (float X, float Y, float Z, uint Model, uint VehicleId, string Name)[]? spawns;

    private static (float X, float Y, float Z, uint Model, uint VehicleId, string Name)[] Spawns =>
        spawns ??= DeriveSpawns();

    /// <summary>
    /// Where the two fallback cars stand.
    ///
    /// <para>
    /// <b>Round 21-23:</b> the Z2 arrival point, <c>(-32.26, 33.4, 290.21)</c> ± 12 on X. That was
    /// right when the player spawned there and walked; round 23's drop lifts them to 1,500 m and
    /// puts them down 2.4 km away, and the 18:05 session logged the consequence —
    /// <c>spawn-area vehicles: 2 car(s) at the Z2 arrival point</c> at 18:07, then thirty
    /// world-stream sweeps at the landing site reporting <c>vehicles 0</c>.
    /// </para>
    /// <para>
    /// <b>Round 24:</b> the drop anchor when there is one, offset ±12 m ALONG the rail (the line
    /// the roster comes down on), with the ground height measured the way everything else in this
    /// server measures it — the median height of the loot lying around the point. No world data,
    /// no drop point, no change: the Z2 arrival point, exactly as before, which is what every
    /// offline dump and every data-less boot gets.
    /// </para>
    /// </summary>
    private static (float X, float Y, float Z, uint Model, uint VehicleId, string Name)[] DeriveSpawns()
    {
        (float x, float y, float z) = (-32.26f, 33.4f, 290.21f);
        (float ox, float oz) = (1f, 0f);

        if (RelocateToDropPoint && ZoneDropPoint.Available)
        {
            (x, z) = ZoneDropPoint.Anchor;
            y = ZoneDropPoint.GroundNear(x, z, y);
            (ox, oz) = ZoneDropPoint.RailForward;
        }

        return
        [
            (x - (12f * ox), y, z - (12f * oz), Offroader,   1u, "Offroader"),
            (x + (12f * ox), y, z + (12f * oz), PickupTruck, 2u, "Pickup"),
        ];
    }

    /// <summary>
    /// <b>OFF-SWITCH (round 24).</b> FALSE pins the fallback pair back on the Z2 arrival point
    /// unconditionally — the round-21-to-23 position, and the one the archived dumps were taken at.
    /// </summary>
    internal static readonly bool RelocateToDropPoint = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 24).</b> TRUE (default): the fallback pair is NOT sent when
    /// <see cref="ZoneWorldObjects"/> has already placed at least
    /// <see cref="ZoneWorldObjects.VehicleGuaranteeCars"/> real cars within
    /// <see cref="ZoneWorldObjects.VehicleGuaranteeRadius"/> of the same point — which, with the
    /// reference data present, it always has.
    ///
    /// <para>
    /// This matters for fidelity, not for tidiness. Every one of the 403 rows in
    /// <c>Z2_vehicleLocations.json</c> is a position the map itself puts a vehicle prop at; these
    /// two are coordinates this project typed. Dropping them the moment the real data covers the
    /// spot means the server never parks an invented car in somebody's living room, and keeps them
    /// as what they have always really been — the answer to "there is no world data at all".
    /// </para>
    /// <para>FALSE sends them as well as the placed cars, which is the round-23 behaviour.</para>
    /// </summary>
    internal static readonly bool SkipFallbackWhenWorldCovers = true;

    public static List<byte[]> Build()
    {
        var packets = new List<byte[]>(Spawns.Length);

        for (int i = 0; i < Spawns.Length; i++)
        {
            (float x, float y, float z, uint model, uint vehicleId, string name) = Spawns[i];
            packets.Add(Build(GuidBase + (ulong)i + 1, TransientIdBase + (uint)i, model, vehicleId, name, x, y, z));
        }

        return packets;
    }

    /// <summary>
    /// Whether a guid belongs to one of the two hardcoded vehicles this file places. The high
    /// nibble carries the entity kind — items 0x4, NPCs 0x5, vehicles 0x6 — so this needs no
    /// registry, and an InteractRequest naming anything else cannot be mistaken for one of these.
    /// </summary>
    public static bool IsVehicle(ulong guid) =>
        guid > GuidBase && guid <= GuidBase + (ulong)Spawns.Length;

    /// <summary>
    /// The vehicle-definition id for a placed vehicle, or 0 if the guid is not one of ours.
    /// This is the value the mount packets need — the same id the lightweight packet carries,
    /// so the two cannot disagree about what kind of vehicle is being entered.
    /// </summary>
    public static uint VehicleIdOf(ulong guid) =>
        IsVehicle(guid) ? Spawns[(int)(guid - GuidBase - 1)].VehicleId : 0u;

    /// <summary>The transientId this file gave a hardcoded vehicle, so
    /// <see cref="ZoneVehicleRegistry"/> can adopt it without re-deriving the numbering.</summary>
    public static uint TransientIdOf(ulong guid) =>
        IsVehicle(guid) ? TransientIdBase + (uint)(guid - GuidBase - 1) : 0u;

    /// <summary>Where a placed vehicle stands, for range checks.</summary>
    public static bool TryGetPosition(ulong guid, out float x, out float y, out float z)
    {
        if (IsVehicle(guid))
        {
            (x, y, z, _, _, _) = Spawns[(int)(guid - GuidBase - 1)];
            return true;
        }

        (x, y, z) = (0f, 0f, 0f);
        return false;
    }

    /// <summary>
    /// <b>OFF-SWITCH 2.</b> Put the two hardcoded cars at the Z2 spawn even when the world data
    /// IS loaded.
    ///
    /// <para>
    /// ⚠️ <b>This exists because of a measured fact, not a preference.</b> A 2-bot smoke run on
    /// 2026-08-21 streamed <b>373 entities</b> to a player standing at the Z2 spawn and
    /// <b>ZERO of them were vehicles</b> — <c>loot 37, doors 13, vehicles 0</c>, every pass. The
    /// 37 cars <see cref="ZoneWorldObjects"/> places from <c>Z2_vehicleLocations.json</c> are all
    /// further than a vehicle's own 310-unit render distance from where players arrive, so
    /// "vehicles are streamed" has been true and invisible at the same time since they were
    /// added. A player walks in, sees no car, and concludes vehicles do not work.
    /// </para>
    /// <para>
    /// FALSE restores exactly that: the hardcoded pair goes back to being a no-world-data
    /// fallback only. Nothing else changes — these two have always existed, at these coordinates,
    /// in this file.
    /// </para>
    /// <para>
    /// ⚠ <b>ROUND 24 — the measured fact above has been FIXED at its source, and the two cars have
    /// moved.</b> "The placed cars are all beyond a vehicle's render distance from where players
    /// arrive" was true because 40 rows were drawn blind out of 403 across 8x8 km; the placer now
    /// guarantees real rows at the drop point and at every dense place, and the 18:05 landing has
    /// one 9.7 m away. So this pair is a fallback again — see
    /// <see cref="SkipFallbackWhenWorldCovers"/>, which stops sending them entirely when the world
    /// data covers the spot, and <see cref="DeriveSpawns"/> for where they stand when it does not.
    /// </para>
    /// </summary>
    internal static readonly bool SpawnAreaVehicles = true;

    /// <summary>
    /// The two spawn-area cars plus their full forms, registered in the caller's spawned set so
    /// the interaction prompt and the mount fan-out can both find them. Empty when
    /// <see cref="SpawnAreaVehicles"/> is off or the session already has them.
    /// </summary>
    public static List<byte[]> SpawnAreaBurst(ZoneSession session)
    {
        if (!SpawnAreaVehicles) { return []; }

        var packets = new List<byte[]>(Spawns.Length * 2);
        (float ax, float _, float az, _, _, _) = Spawns[0];
        int placedNear = ZoneWorldObjects.Populated
            ? ZoneWorldObjects.CountVehiclesWithin(
                ax, az, ZoneWorldObjects.VehicleGuaranteeRadius)
            : 0;

        // ROUND 24. The pair is a fallback, and with the reference data present it has nothing left
        // to fall back FROM: the placer guarantees real rows at this exact point. The smoke rig is
        // the one caller that still needs them — it mounts GuidBase+1 by name — so it keeps them.
        bool covered = SkipFallbackWhenWorldCovers
            && placedNear >= ZoneWorldObjects.VehicleGuaranteeCars
            && Environment.GetEnvironmentVariable("H1Z1_VEHICLE_SMOKE") is not "1";

        if (covered)
        {
            (WorldEntity? nearest, float distance) = ZoneWorldObjects.NearestVehicle(ax, az);

            Console.WriteLine(
                $"[WORLD] {session.Remote}    spawn-area vehicles: NOT SENT — the world places "
                    + $"{placedNear} real car(s) from Z2_vehicleLocations.json within "
                    + $"{ZoneWorldObjects.VehicleGuaranteeRadius:0} m of the drop point "
                    + $"({ax:0.0}, {az:0.0}), nearest {distance:0.0} m"
                    + (nearest is null ? "" : $" ({nearest.Name})")
                    + ". The two hardcoded cars are a no-world-data fallback and are not needed "
                    + "here (ZoneVehicles.SkipFallbackWhenWorldCovers)");

            return packets;
        }

        for (int i = 0; i < Spawns.Length; i++)
        {
            ulong guid = GuidBase + (ulong)i + 1;
            if (!session.SpawnedEntities.Add(guid)) { continue; }

            (float x, float y, float z, uint model, uint vehicleId, string name) = Spawns[i];
            uint transientId = TransientIdBase + (uint)i;

            packets.Add(Build(guid, transientId, model, vehicleId, name, x, y, z));
            packets.Add(FullVehicle(transientId, guid));
        }

        if (packets.Count > 0)
        {
            Console.WriteLine(
                $"[WORLD] {session.Remote}    spawn-area vehicles: {packets.Count / 2} car(s) at "
                    + $"({ax:0.0}, {az:0.0}) — "
                    + (RelocateToDropPoint && ZoneDropPoint.Available
                        ? "the DROP POINT (round 24: they used to stand at the Z2 arrival point, "
                            + "which the drop now flies the player 2.4 km away from)"
                        : "the Z2 arrival point (no drop point this boot)")
                    + $"; the world places {placedNear} real car(s) within "
                    + $"{ZoneWorldObjects.VehicleGuaranteeRadius:0} m — see "
                    + "ZoneVehicles.SpawnAreaVehicles / SkipFallbackWhenWorldCovers");
        }

        packets.AddRange(SmokeMountCycle(session, GuidBase + 1));

        return packets;
    }

    /// <summary>
    /// <b>Live-socket mount smoke, off unless <c>H1Z1_VEHICLE_SMOKE=1</c>.</b>
    ///
    /// <para>
    /// <c>--selftest-vehicle</c> drives the whole state machine with no socket, and the bot rig
    /// cannot press F (it has no mount option and <c>H1Z1.BotClient</c> belongs to another agent
    /// this round). This closes the gap: with the env var set, the first world-stream release
    /// burst of every session also runs one complete mount cycle for that REAL session — mount,
    /// the client's full-data rebuild, boost on, boost off, exit — so every packet of the round-23
    /// burst is framed by SOE and put on the wire at least once per smoke run, and the resulting
    /// byte count is comparable between branches.
    /// </para>
    /// <para>
    /// It is an env var and not a <c>const bool</c> on purpose: a switch that ships TRUE by
    /// accident would seat every arriving player in a car.
    /// </para>
    /// </summary>
    public static List<byte[]> SmokeMountCycle(ZoneSession session, ulong vehicleGuid)
    {
        if (Environment.GetEnvironmentVariable("H1Z1_VEHICLE_SMOKE") is not "1") { return []; }

        Console.WriteLine(
            $"[MOUNT-SMOKE] {session.Remote} driving one full mount cycle on "
                + $"0x{vehicleGuid:x16} (H1Z1_VEHICLE_SMOKE=1)");

        List<byte[]> packets = [.. ZoneMount.MountRequest(session, vehicleGuid)];
        packets.AddRange(ZoneMount.OnVehicleFullDataRequest(session, vehicleGuid));

        if (ZoneVehicleRegistry.TryGet(vehicleGuid, out VehicleInstance vehicle))
        {
            // ROUND 34 — the boost now runs on 0x9f Effects, which is the opcode the real client
            // sends (the 18:55 click session carried five c2s 0x9f and ZERO c2s 0xa1). Twice, so
            // the wire shows the release echo re-arming it: the whole defect was that press #2
            // never fired.
            for (int press = 1; press <= 2; press++)
            {
                packets.AddRange(ZoneVehicleEffects.OnEffects(
                    session, SmokeAddEffect(ZoneVehicleEffects.EffectTurboOffroader, 100_023)));
                packets.AddRange(ZoneVehicleEffects.OnEffects(
                    session,
                    SmokeRemoveEffect(
                        ZoneVehicleEffects.EffectTurboOffroader, 100_023,
                        session.Character.CharacterId, vehicleGuid)));

                Console.WriteLine(
                    $"[MOUNT-SMOKE] {session.Remote} boost press #{press} — "
                        + $"turboState after release={vehicle.TurboOn}");
            }

            // The legacy 0xa1 path, still wired, still harmless: this client never sends it.
            uint turbo = TurboAbilityFor(vehicle.VehicleId);
            packets.AddRange(ZoneMount.OnAbilities(session, InitAbilityFrame(turbo)));
            packets.AddRange(ZoneMount.OnAbilities(session, UninitAbilityFrame(turbo)));
        }

        packets.AddRange(ZoneMount.OnMount(
            session, [ZoneMount.MountBase, ZoneMount.DismountRequestSub, 0x00]));

        // ROUND 34 — exit -> re-enter, the second half of the click-test defect. First the interact
        // half of the SAME press (must be refused), then, past the one-press window, a fresh press
        // from where the client actually puts the player down (must get in). The sleep is why this
        // whole routine is env-var-gated: it is a diagnostic rig, not a game path.
        bool refusedSamePress =
            ZoneMount.OnVehicleSelect(session, vehicleGuid, "PlayerSelect (smoke, same press)")
                .Count == 0;

        Thread.Sleep(ZoneMount.PostDismountGraceSamePressMs + 100);

        List<byte[]> reEntry =
            ZoneMount.OnVehicleSelect(session, vehicleGuid, "PlayerSelect (smoke, re-entry)");
        packets.AddRange(reEntry);
        bool backIn = session.MountedVehicle == vehicleGuid;
        packets.AddRange(ZoneMount.OnMount(
            session, [ZoneMount.MountBase, ZoneMount.DismountRequestSub, 0x00]));
        ZoneMount.ForgetSelect(session.Character.CharacterId);

        Console.WriteLine(
            $"[MOUNT-SMOKE] {session.Remote} re-entry: same-press refused={refusedSamePress}, "
                + $"fresh press got back in={backIn} (ZoneMount.VehicleReentryFix="
                + $"{ZoneMount.VehicleReentryFix})");

        packets.AddRange(SmokeRound35(session, vehicleGuid));

        Console.WriteLine(
            $"[MOUNT-SMOKE] {session.Remote} cycle complete — {packets.Count} packet(s), "
                + $"{packets.Sum(p => p.Length)} bytes; mounted={session.MountedVehicle != 0}");

        return packets;
    }

    /// <summary>
    /// <b>ROUND 35 smoke — the fence and the fuel, on a real socket.</b> Same env-var gate as the
    /// rest of <see cref="SmokeMountCycle"/>. Three things happen, in the order a player would do
    /// them: the car is put next to the nearest Z2 destructible, the client's own
    /// <c>Collision.Damage</c> frame is fed through the REAL dispatch path
    /// (<see cref="ZonePacketHandler.HandleZonePacketForTest"/>, i.e. the same routing a datagram
    /// takes), and then the engine idles through several 3 s fuel ticks. The bot cannot drive, so
    /// what this proves is framing, routing and state — not the client's reaction.
    /// </summary>
    private static List<byte[]> SmokeRound35(ZoneSession session, ulong vehicleGuid)
    {
        if (!ZoneVehicleRegistry.TryGet(vehicleGuid, out VehicleInstance vehicle)) { return []; }

        List<byte[]> packets = [];

        // --- 1. drive into a fence ------------------------------------------------------------
        (ZoneDestructibles.Prop Prop, float Distance)? near =
            ZoneDestructibles.Nearest(vehicle.X, vehicle.Y, vehicle.Z);

        if (near is { } target)
        {
            Console.WriteLine(
                $"[MOUNT-SMOKE] {session.Remote} nearest destructible is {target.Prop.Model} "
                    + $"#{target.Prop.ObjectId} at ({target.Prop.X:0.0}, {target.Prop.Y:0.0}, "
                    + $"{target.Prop.Z:0.0}), {target.Distance:0.0} m from the car — moving the "
                    + "car onto it and reporting a collision");

            vehicle.X = target.Prop.X;
            vehicle.Y = target.Prop.Y;
            vehicle.Z = target.Prop.Z;
            vehicle.EngineOn = true;

            int before = ZoneDestructibles.DestroyedCount;

            _ = ZonePacketHandler.HandleZonePacketForTest(
                session,
                SmokeCollisionDamage(
                    vehicle.CharacterId, 80_943, target.Prop.X, target.Prop.Y, target.Prop.Z));

            Console.WriteLine(
                $"[MOUNT-SMOKE] {session.Remote} fence run — "
                    + $"{ZoneDestructibles.DestroyedCount - before} prop(s) broken, condition now "
                    + $"{vehicle.Condition}");
        }

        // --- 2. the 0xaa the real client sends while driving ------------------------------------
        uint conditionBefore = vehicle.Condition;
        _ = ZonePacketHandler.HandleZonePacketForTest(
            session, SmokeVehicleCollision(vehicle.TransientId, 146.28f));

        Console.WriteLine(
            $"[MOUNT-SMOKE] {session.Remote} 0xaa VehicleCollision 146.28 — condition "
                + $"{conditionBefore} -> {vehicle.Condition}");

        // --- 3. idle until the fuel visibly drops -----------------------------------------------
        uint fuelBefore = vehicle.Fuel;
        vehicle.EngineOn = true;
        vehicle.EngineRpm = 2_000f;

        for (int tick = 0; tick < 10; tick++)
        {
            ZoneVehicleResources.Tick(vehicle);
        }

        Console.WriteLine(
            $"[MOUNT-SMOKE] {session.Remote} ten 3 s fuel ticks at rpm 2000 — fuel {fuelBefore} "
                + $"-> {vehicle.Fuel} (the gauge moves; before this round it never did)");

        vehicle.EngineRpm = 0f;
        return packets;
    }

    /// <summary>The client's <c>Collision.Damage</c>, 44 bytes, naming the vehicle as both
    /// <c>characterId</c> and <c>objectCharacterId</c> — the shape the 19:53 session sent.</summary>
    private static byte[] SmokeCollisionDamage(
        ulong vehicleGuid, uint damage, float x, float y, float z)
    {
        byte[] packet = new byte[44];
        packet[0] = 0x8f;
        packet[1] = 0x01;
        BitConverter.TryWriteBytes(packet.AsSpan(3), vehicleGuid);
        BitConverter.TryWriteBytes(packet.AsSpan(11), vehicleGuid);
        BitConverter.TryWriteBytes(packet.AsSpan(23), damage);
        BitConverter.TryWriteBytes(packet.AsSpan(27), 2u);
        BitConverter.TryWriteBytes(packet.AsSpan(31), x);
        BitConverter.TryWriteBytes(packet.AsSpan(35), y);
        BitConverter.TryWriteBytes(packet.AsSpan(39), z);
        return packet;
    }

    /// <summary>The client's <c>VehicleCollision</c> (<c>0xaa</c>) — the 19:53 session's own
    /// <c>aa 0b84d717 d5471243</c> shape.</summary>
    private static byte[] SmokeVehicleCollision(uint transientId, float damage)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0xAA);
        w.WriteUInt2b(transientId);
        w.WriteSingle(damage);
        return w.ToArray();
    }

    /// <summary>ROUND 34 — the smoke rig's <c>Effect.AddEffect</c>, head-accurate to the click
    /// session's L8739 (<c>9f 01 | 01000000 | 905f0100 | b7860100</c>). Nothing past byte 14 is
    /// read by the reference or by us.</summary>
    private static byte[] SmokeAddEffect(uint effectId1, uint effectId2)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(ZoneVehicleEffects.EffectsBase);
        w.WriteUInt8(ZoneVehicleEffects.AddEffectSub);
        w.WriteUInt32(1);
        w.WriteUInt32(effectId1);
        w.WriteUInt32(effectId2);
        return w.ToArray();
    }

    /// <summary>ROUND 34 — the smoke rig's <c>Effect.RemoveEffect</c>, all 54 bytes, exactly the
    /// length the click session's L8840 carried.</summary>
    private static byte[] SmokeRemoveEffect(
        uint effectId1, uint effectId2, ulong sourceCharacterId, ulong targetCharacterId)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(ZoneVehicleEffects.EffectsBase);
        w.WriteUInt8(ZoneVehicleEffects.RemoveEffectSub);
        w.WriteUInt32(1);
        w.WriteUInt32(effectId1);
        w.WriteUInt32(effectId2);
        w.WriteUInt64(sourceCharacterId);
        w.WriteUInt64(targetCharacterId);
        w.WriteUInt64(0);
        w.WriteVector4(0f, 0f, 0f, 0f);
        return w.ToArray();
    }

    /// <summary><c>Abilities.InitAbility</c> up to the abilityId, which is everything the handler
    /// reads. The rest of that packet has no source we could honestly synthesise.</summary>
    private static byte[] InitAbilityFrame(uint abilityId)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0xa1);
        w.WriteUInt8(0x01);
        w.WriteUInt32(0);
        w.WriteUInt32(0);
        w.WriteUInt32(abilityId);
        return w.ToArray();
    }

    /// <summary><c>Abilities.UninitAbility</c>, 14 B — the exact shape the capture proves
    /// (<c>a1 03 04000000 75f41000 03000000</c>, 13/13 packets).</summary>
    private static byte[] UninitAbilityFrame(uint abilityId)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(0xa1);
        w.WriteUInt8(0x03);
        w.WriteUInt32(4);
        w.WriteUInt32(abilityId);
        w.WriteUInt32(3);
        return w.ToArray();
    }

    public static List<byte[]> BuildFull()
    {
        var packets = new List<byte[]>(Spawns.Length);

        for (int i = 0; i < Spawns.Length; i++)
        {
            packets.Add(FullVehicle(TransientIdBase + (uint)i, GuidBase + (ulong)i + 1));
        }

        return packets;
    }

    /// <summary>
    /// The same 0xd8 packet, for vehicles that come from <c>Z2_vehicleLocations.json</c> rather
    /// than the two hardcoded ones — see <see cref="ZoneWorldObjects"/>. Identical writer, with
    /// the rotation exposed: the reference passes a Z2 row's <c>rotation</c> array through to
    /// this field verbatim (vehicle.ts:262-265 stores what it is handed; pGetLightweightVehicle
    /// sends it), unlike doors and loot which are euler-converted first.
    /// </summary>
    public static byte[] BuildLightweight(
        ulong characterId, uint transientId, uint actorModelId, uint vehicleId, string name,
        float x, float y, float z,
        (float X, float Y, float Z, float W) rotation, uint useCollision) =>
        Build(characterId, transientId, actorModelId, vehicleId, name, x, y, z,
            rotation, useCollision);

    /// <summary>
    /// The 0xd8 for a live <see cref="VehicleInstance"/> — <c>/spawncar</c> and the match
    /// parachute. Same writer as everything else here; the only difference is that the position
    /// comes from mutable state instead of a table, because a runtime vehicle can have moved
    /// before a new viewer is told about it.
    /// </summary>
    public static byte[] Lightweight(VehicleInstance vehicle) =>
        Build(vehicle.CharacterId, vehicle.TransientId, vehicle.ModelId, vehicle.VehicleId,
            vehicle.Name, vehicle.X, vehicle.Y, vehicle.Z, vehicle.Rotation, useCollision: 1);

    /// <summary>
    /// <b>OFF-SWITCH (round 27), DEFAULT TRUE — the parachute with nobody in the harness.</b>
    /// Ship a vehicle's <c>0xd8</c> body with <c>isLightweight = 0</c> and <c>useCollision = 0</c>,
    /// which is what BOTH oracles carry and what we have never carried.
    ///
    /// <para>
    /// The 21:21 session's frames <c>g157</c>/<c>g180</c> show the canopy, twelve risers and both
    /// harness handles drawing with nothing between them, for the whole 34-second descent, while
    /// <c>AttachmentProcessor.log</c> records not one attachment event — so the body's equipment
    /// is loaded and it is the rider↔seat attachment that never happens. The occupant IS encoded
    /// (<c>rebuild resync — 0xdc 357 B carrying 1 occupant(s)</c>) and the client's own
    /// <c>ClientMountLog.txt</c> resolves the seat pointer (<c>rider state 00000000A4631A20</c>).
    /// </para>
    /// <para>
    /// <b>So the diff was taken one level down, on the packet that CREATES the entity.</b> Parsed
    /// field by field against the layout proven in <c>out\wave20260820\entities_layouts.md</c>
    /// §1.1, three parachute <c>0xd8</c>s line up like this:
    /// </para>
    /// <code>
    /// field           reference implementation capture (6/6)   TS reference (click-proven)   ours (round 26)
    /// petName         ""                       ""                            "Parachute"
    /// isLightweight   0                        0                             1
    /// useCollision    0                        0                             1
    /// (every other body field is identical in all three)
    /// </code>
    /// <para>
    /// <c>isLightweight</c> is the field that tells the client which kind of actor to build. The
    /// client's own possession gate reads a mount controller at <c>actor+0x398</c>
    /// (<c>FUN_141452810</c>, round 23) — machinery a LIGHTWEIGHT actor has no reason to carry. We
    /// have been announcing every vehicle, car and canopy alike, as the lightweight kind since
    /// round 8 while asking it to seat a rider.
    /// </para>
    /// <para>
    /// This is not parachute-only in either source: the reference's <c>Vehicle2016</c> extends
    /// <c>BaseFullCharacter</c> (<c>isLightweight = false</c>,
    /// <c>entities/basefullcharacter.ts:126</c>), so its CARS ship 0 too; and the 1087 schema's own
    /// defaults are <c>isLightweight false</c> / <c>useCollision 0</c>
    /// (<c>ClientProtocol_1087/shared.ts:1336, 1407</c>).
    /// </para>
    /// <para>
    /// ⚠️ <b>If cars become walk-through, this is NOT the switch to blame first.</b> Round 23
    /// proved from the binary that the client's general COLLIDABLE bit is <c>flags2</c> bit 4
    /// (<c>FUN_140515c80</c> → <c>FUN_140534520</c>, the function <c>Character.SetCollidable</c>
    /// calls), and <see cref="VehiclesCollidable"/> still sets it. <c>useCollision</c> is a
    /// different dword that the reference leaves at 0 for every vehicle it has ever built.
    /// </para>
    /// <para>FALSE restores round 26 byte for byte.</para>
    /// </summary>
    internal static readonly bool VehicleBodyMatchesCapture = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 27), DEFAULT TRUE.</b> Write an EMPTY <c>petName</c> on a vehicle's
    /// <c>0xd8</c>, which is what the reference implementation's capture carries on 6/6 parachutes and what the TS
    /// reference carries on its own. Ours wrote <c>"Parachute"</c> / <c>"Offroader"</c> /
    /// <c>"Pickup"</c> — the only reason a vehicle packet of ours is longer than either oracle's.
    ///
    /// <para>
    /// Separate from <see cref="VehicleBodyMatchesCapture"/> because this one changes the packet's
    /// LENGTH, so it is the switch that moves the frozen <c>--dump-world</c> baseline and the one
    /// to flip if a length assertion somewhere else starts failing. The server-side
    /// <c>VehicleInstance.Name</c> is untouched and every <c>[MOUNT]</c> / <c>[VEHENTRY]</c> line
    /// still names the vehicle.
    /// </para>
    /// </summary>
    internal static readonly bool EmptyVehiclePetName = true;

    private static byte[] Build(
        ulong characterId, uint transientId, uint actorModelId, uint vehicleId, string name,
        float x, float y, float z,
        (float X, float Y, float Z, float W)? rotation = null, uint useCollision = 1)
    {
        var w = new PacketWriter(512);
        w.WriteUInt8(0xd8);

        // The SAME body the NPC packet uses, and for a concrete reason: the reference defines
        // both packets against one `lightWeightNpcSchema`, and this body is the only version of
        // it verified to work — five entities built from it render in-world.
        //
        // The first attempt wrote the body out longhand from the 1087 schema's own
        // AddLightweightVehicle entry instead. That entry stops eight fields early, so the
        // packet was short and the client dropped it without a word, twice, at 187/184 and then
        // 194/191 bytes. Two runs spent because a schema entry its own author marked
        // `//missing` was treated as authoritative over a body already proven on the wire.
        // vehicleId and positionUpdateType are the two fields that make this a vehicle rather
        // than a prop wearing a car model. Both were zero for the first three attempts.
        // ROUND 23 — flags2 bit 4 is the client's COLLIDABLE switch, not a projectile-only flag:
        // world-fidelity proved it from the binary (FUN_140515c80 -> FUN_140534520, the same
        // function Character.SetCollidable 0x0f 0x1e calls), and doors sent with flags2 = 0 were
        // walk-through in the round-22 session. A parked CAR sent with flags2 = 0 is the same
        // defect wearing a different model. See VehiclesCollidable for what the sources do and do
        // not say.
        byte flags2 = Flags2For(vehicleId);

        // ROUND 27 — the three body fields both oracles agree on and we did not. See
        // VehicleBodyMatchesCapture (isLightweight / useCollision) and EmptyVehiclePetName.
        ZoneNpcs.WriteLightweightBody(
            w, characterId, transientId, actorModelId,
            EmptyVehiclePetName ? string.Empty : name,
            x, y, z,
            vehicleId: vehicleId, positionUpdateType: 1, rotation: rotation,
            useCollision: VehicleBodyMatchesCapture ? 0u : useCollision, flags2: flags2,
            isLightweight: VehicleBodyMatchesCapture ? (byte)0 : (byte)1,
            unknownDword14: CaptureVehicleUnknownDword14
                ? UnknownDword14For(vehicleId)
                : 0u);

        // --- vehicle-only tail (capture offsets 195..234) ---
        //
        // unknownGuid1: the capture shows this CHANGING between sessions for the same vehicle
        // guid (0011b25f738e870d / eb0bdce01c21015b / c6aa8235892685f1), and the reference fills
        // it with a fresh generateGuid() per send. So it is a per-spawn opaque value, not an
        // identity — reusing the characterId is as defensible as anything and is what already
        // shipped. It is NOT a field to port a captured constant into.
        w.WriteUInt64(characterId);          // unknownGuid1
        w.WriteUInt32(0);                    // unknownDword11 — 0, 6/6 packets
        w.WriteUInt32(0);                    // unknownDword22 — 0, 6/6 packets
        WritePositionUpdate(w, x, y, z, vehicleId);
        w.WriteString(string.Empty);         // unknownString1 — length 0, 6/6 packets

        return w.ToArray();
    }

    /// <summary>
    /// The tail's <c>positionUpdate</c> block, which the 1087 schema does not describe at all —
    /// it has a bare <c>//missing position special pack</c> comment in its place. The capture
    /// describes it completely.
    ///
    /// <para>
    /// <b>Wire shape</b> (<c>packPositionUpdateData</c>,
    /// <c>ClientProtocol_1080/shared.ts:639-760</c>): <c>u16 flags | u32 sequenceTime |
    /// u8 unknown3_int8</c>, then one packed field per set flag in a FIXED order — stance,
    /// position, orientation, frontTilt, sideTilt, angleChange, verticalSpeed, horizontalSpeed,
    /// … The flag word is computed last but lives at offset 0, which is easy to misread as
    /// trailing.
    /// </para>
    ///
    /// <para>
    /// <b>Flags 0x00da is the captured value</b>, 6/6 packets = position (0x2) + verticalSpeed
    /// (0x8) + horizontalSpeed (0x10) + frontTilt (0x40) + sideTilt (0x80). This writes the
    /// AT-REST instance of that shape: the same five fields, all motion zero. A parked car is not
    /// a descending parachute, and inventing the chute's 1.57 m/s descent for a car would be
    /// worse than either.
    /// </para>
    ///
    /// <para>
    /// <b>Cross-proof.</b> Feeding the capture's own numbers through the reference's packer
    /// reproduces the captured bytes exactly:
    /// <code>
    ///   position (3211.21, -32.06, 1475.09), frontTilt 0, sideTilt 0,
    ///   verticalSpeed 1.57, horizontalSpeed 0.2, sequenceTime 0
    ///     -> da00 00000000 00 0c332733 64ac0112 0000 ea04 10
    ///   capture      §1.1 -> da 00 | 00000000 | 00 | 0c 33 27 33 64 ac 01 12 00 00 ea 04 10
    /// </code>
    /// Two independent authorities, byte-identical. See <c>tools/tsoracle/vehicle-oracle.js</c>
    /// labels <c>PositionUpdateCaptured</c> / <c>PositionUpdateAtRest</c>.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — <c>unknownDword14 = 838</c> on a
    /// CAR.</b> False writes the 0 every vehicle carried before this round, so the two runs differ
    /// by one dword in the <c>0xd8</c> body.
    ///
    /// <para>
    /// Evidence: <c>out\ingest-admin-20260822-part1\packets_1119_53544.log:2675</c> (the BR
    /// Offroader, <c>46030000</c> at the unknownDword14 slot = 0x346 = 838) and
    /// <c>packets_1118_62892.log:1726</c> (the LOBBY Offroader, the same 838). The six parachute
    /// <c>0xd8</c>s of <c>out\zonedecode_entities</c> carry 0, which is what this server has
    /// always written and what a parachute keeps.
    /// </para>
    /// <para>
    /// ROUND 42 closes the old "unknown meaning" warning. The 2017 client's
    /// <c>ClientItemDefinitions</c> row 3801 names the value as shader-parameter group 838, and
    /// <c>VehicleSkinMods</c> / <c>VehicleSkinVehicles</c> attach that row to vehicle id 1 only.
    /// It is therefore an OFFROADER skin value, not a generic car value. Sending 838 on the other
    /// three models is what gave the Police Car, Pickup and ATV the same red/rust tint.
    /// </para>
    /// </summary>
    internal static readonly bool CaptureVehicleUnknownDword14 = true;

    /// <summary>
    /// 838 only for an Offroader; 0 for the other vehicles. This is the exact relationship in the
    /// 2017 client data: <c>VehicleSkinMods: 4^1^1^3801</c>,
    /// <c>VehicleSkinVehicles: 1^...</c>, and item 3801's parameter value is 838.
    /// </summary>
    internal static uint UnknownDword14For(uint vehicleId) =>
        vehicleId == ZoneVehicleRegistry.VehicleIdOffroader ? CarUnknownDword14 : 0u;

    /// <summary>0x346, the value both captured Offroaders carry.</summary>
    internal const uint CarUnknownDword14 = 838;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — a PARKED CAR uses the reference implementation's
    /// parked tail shape, <c>flags 0x00e2</c>, not the parachute's <c>0x00da</c>.</b> False
    /// restores round 27 exactly: <c>0x00da</c> for every vehicle.
    ///
    /// <para>
    /// <b>What the admin capture shows.</b> the captured reference server writes the <c>0xd8</c> tail's
    /// positionUpdate with the fields the vehicle actually HAS at that instant, and the flag word
    /// is computed from that — <c>packPositionUpdateData</c>
    /// (<c>ClientProtocol_1080/shared.ts:639-757</c>) ORs one bit per key present:
    /// </para>
    /// <code>
    ///   parked lobby Offroader   packets_1118_62892.log:1726   flags 0x00e2
    ///       = position(0x2) + orientation(0x20, an f32 0.0) + frontTilt(0x40) + sideTilt(0x80)
    ///   rolling BR Offroader     packets_1119_53544.log:2675   flags 0x08da
    ///       = position + verticalSpeed(0x8) + horizontalSpeed(0x10, 12.3) + frontTilt
    ///         + sideTilt + engineRPM(0x800)
    ///   6/6 parachutes           out\zonedecode_entities       flags 0x00da
    ///       = position + verticalSpeed(1.57) + horizontalSpeed + frontTilt + sideTilt
    /// </code>
    /// <para>
    /// <b>So the shape is a description, not a constant</b>, and the honest thing for a server
    /// that has no speed for the vehicle it is announcing is the reference's PARKED word: a car we send a
    /// <c>0xd8</c> for is, as far as this server knows, standing still. The <c>0x08da</c> moving
    /// form is deliberately NOT written — filling it would mean inventing a horizontal speed
    /// and an engine RPM, and this server holds neither at spawn time (the driving client owns
    /// both and streams them on <c>0x79</c> a beat later). That is an open question in the report,
    /// not a silent guess here.
    /// </para>
    /// <para>
    /// A PARACHUTE keeps <c>0x00da</c> — it is the shape 6/6 captured chutes carry and a
    /// chute really does have a descent speed.
    /// </para>
    /// </summary>
    internal static readonly bool CaptureParkedVehicleTail = true;

    private static void WritePositionUpdate(
        PacketWriter w, float x, float y, float z, uint vehicleId = 0)
    {
        if (!CaptureVehicleTail)
        {
            // The pre-wave 7 bytes, kept reachable so the archived --dump-world baseline can be
            // reproduced without a checkout.
            w.WriteUInt16(0);                // flags — no optional fields present
            w.WriteUInt32(0);                // sequenceTime
            w.WriteUInt8(0);                 // unknown3_int8
            return;
        }

        const ushort CapturedFlags = 0x00da;

        // ROUND 33: the reference's PARKED car word. See CaptureParkedVehicleTail.
        const ushort ParkedCarFlags = 0x00e2;

        bool parkedCar = CaptureParkedVehicleTail
            && vehicleId != ZoneVehicleRegistry.VehicleIdParachute;

        w.WriteUInt16(parkedCar ? ParkedCarFlags : CapturedFlags);
        w.WriteUInt32(0);                    // sequenceTime — ZERO on a vehicle, 6/6 packets
        w.WriteUInt8(0);                     // unknown3_int8

        // flag 0x2 — position, three signed 2-bit-length ints in hundredths
        WriteSignedInt2b(w, x * 100f);
        WriteSignedInt2b(w, y * 100f);
        WriteSignedInt2b(w, z * 100f);

        // ⚠️ FIELD ORDER IS THE PACKER'S, NOT THE FLAG WORD'S. packPositionUpdateData
        // emits stance, position, orientation, frontTilt, sideTilt, angleChange, verticalSpeed,
        // horizontalSpeed, ... — so orientation (0x20) is written HERE, between position and
        // frontTilt, and not after the tilts where its bit value would suggest.
        if (parkedCar)
        {
            // flag 0x20 — orientation, the one FIXED-WIDTH field: a raw f32. 0.0 on the
            // captured parked car (packets_1118_62892.log:1726, the four bytes after the packed
            // position).
            w.WriteSingle(0f);
        }

        WriteSignedInt2b(w, 0f);             // flag 0x40 frontTilt
        WriteSignedInt2b(w, 0f);             // flag 0x80 sideTilt

        if (!parkedCar)
        {
            WriteSignedInt2b(w, 0f);         // flag 0x8  verticalSpeed
            WriteSignedInt2b(w, 0f);         // flag 0x10 horizontalSpeed (packer scales by 10)
        }
    }

    /// <summary>
    /// <c>packSignedIntWith2bitLengthValue</c> (<c>ClientProtocol_1080/shared.ts:125-141</c>).
    ///
    /// <para>
    /// Bit 0 is the SIGN and bits 1-2 are the count of extra bytes — note the asymmetry with the
    /// unsigned form, where the low two bits are the length and there is no sign bit. The
    /// magnitude is shifted left by three, the sign and length are OR'd into the bottom, and the
    /// value is written little-endian and truncated to <c>n + 1</c> bytes.
    /// </para>
    /// </summary>
    private static void WriteSignedInt2b(PacketWriter w, float scaled)
    {
        int rounded = (int)MathF.Round(scaled);
        uint sign = rounded < 0 ? 1u : 0u;
        uint magnitude = (uint)Math.Abs((long)rounded);

        uint value = magnitude << 3;
        int n = value switch
        {
            > 0xffffff => 3,
            > 0xffff => 2,
            > 0xff => 1,
            _ => 0,
        };

        value |= (uint)n << 1;
        value |= sign;

        for (int i = 0; i <= n; i++)
        {
            w.WriteUInt8((byte)(value & 0xff));
            value >>= 8;
        }
    }

    // =============================================================================================
    //  ROUND 23 — the possession/boost half of the mount.
    //
    //  Two of the user's round-22 verdicts ("invisible in the parachute", "cars drive but cannot
    //  boost and cannot exit") share one cause, and the two packets that repair it are here:
    //
    //   * LightweightToFullVehicle (0xdc) shipped `passengers count = 0` and `engineState = 0`
    //     UNCONDITIONALLY. That packet is the client's REBUILD of the vehicle — the exact moment
    //     law 1 of ZoneMount says every pre-ready state write is discarded — so the rebuild handed
    //     the client an empty occupant list milliseconds after Occupy had filled it. The reference
    //     fills it: pGetFullVehicle -> `passengers: this.pGetPassengers(server)`,
    //     `engineState: this.engineOn ? 6 : 0` (entities/vehicle.ts:479-503).
    //
    //   * Abilities.SetVehicleActivatableAbilityManager (0xa106) was never sent at all. It is the
    //     THIRD packet of the reference's driver burst (mountVehicle 7890-7892:
    //     takeoverManagedObject -> sendVehicleAbilities -> Vehicle.Owner) and it is also in
    //     resendMountPackets's post-rebuild re-feed, where the HANDOFF's round-9 entry names it as
    //     part of the click-proven invisible-rider fix ("resendMountPackets now re-sends
    //     ManagedObject + ManagedObjectResponseControl + VEHICLE ABILITIES + AutoMount post-ready").
    //     It is also, and not coincidentally, the packet that registers TURBO.
    // =============================================================================================

    /// <summary>
    /// <b>OFF-SWITCH 3.</b> Send <c>Abilities.SetVehicleActivatableAbilityManager</c> (0xa106) to a
    /// driver on mount and on every post-rebuild re-feed. FALSE restores the round-22 server: the
    /// client is never told the vehicle has activatable abilities, so the boost key does nothing
    /// and the reference's driver burst stays one packet short. Default TRUE.
    /// </summary>
    internal static readonly bool VehicleAbilities = true;

    /// <summary>
    /// <b>OFF-SWITCH 4.</b> Answer the client's turbo key: put the vehicle's boost effect tag on
    /// the car and broadcast it to the other players who can see it. FALSE keeps the ability
    /// registered (so the key is not dead) but the server tracks and broadcasts nothing.
    /// Default TRUE.
    /// </summary>
    internal static readonly bool TurboBoost = true;

    /// <summary>
    /// <b>OFF-SWITCH 5.</b> Put the live occupant list and the engine state into
    /// <c>LightweightToFullVehicle</c>. FALSE writes the round-22 form — zero passengers, engine
    /// off — and makes <c>--dump-world</c> reproduce the archived baseline byte for byte.
    /// Default TRUE; this is the single most likely fix for the invisible rider.
    /// </summary>
    internal static readonly bool FullVehicleOccupants = true;

    /// <summary>
    /// <b>OFF-SWITCH 6.</b> Set <c>flags2</c> bit 4 — the client's COLLIDABLE switch — on CARS.
    ///
    /// <para>
    /// <b>Where this comes from, and where it does not.</b> The bit's MEANING is Ghidra-proven by
    /// the world-fidelity agent this round: <c>FUN_140515c80</c> reads <c>pkt+0x1a9</c> and calls
    /// <c>FUN_140534520(entity, flags2 &gt;&gt; 4 &amp; 1)</c>, which is the same function
    /// <c>Character.SetCollidable</c> (<c>0x0f 0x1e</c>) calls — so <c>flags2 = 0</c> is
    /// <c>SetCollidable(false)</c>, and that is why doors were walk-through in the round-22
    /// session. See <see cref="ZoneNpcs.Collidable"/>.
    /// </para>
    /// <para>
    /// ⚠️ <b>Setting it on a VEHICLE is a deliberate divergence from BOTH of this family's
    /// sources, and it is the only such divergence in this branch.</b> The capture's six
    /// <c>AddLightweightVehicle</c> packets all carry <c>flags2 = 0</c> — but all six are
    /// PARACHUTES, and no car was ever spawned in that recording
    /// (<c>entities_layouts.md §1.2</c>). The TS 1087 packer also writes 0, because
    /// <c>BaseLightweightCharacter.flags</c> starts all-zero and <c>Vehicle2016</c> never touches
    /// it — but the reference's own flag names call bit 12 (= flags2 bit 4)
    /// <c>projectileCollision</c>, i.e. it does not know what the Ghidra pass just proved. So:
    /// neither source SAYS a car is collidable, and neither source contains a car.
    /// </para>
    /// <para>
    /// <b>Parachutes are explicitly excluded</b>, which is both physically right (you should not
    /// bump into your own canopy) and what keeps our chute byte-identical to the 6/6 captured
    /// ones. FALSE restores <c>flags2 = 0</c> everywhere and reproduces the archived
    /// <c>--dump-world</c> baseline exactly. Default TRUE — a car you can walk through is the
    /// same visible defect the doors just had.
    /// </para>
    /// </summary>
    internal static readonly bool VehiclesCollidable = true;

    /// <summary>
    /// The <c>flags2</c> byte for a vehicle: <see cref="ZoneNpcs.Collidable"/> for a car,
    /// <b>0 for a parachute</b> (you should not bump into your own canopy, and 0 is what 6/6
    /// captured chutes carry). Exposed so the self-test can assert the rule rather than a byte
    /// offset that moves with the vehicle's name length.
    /// </summary>
    internal static byte Flags2For(uint vehicleId) =>
        VehiclesCollidable && vehicleId != ZoneVehicleRegistry.VehicleIdParachute
            ? ZoneNpcs.Collidable
            : (byte)0;

    // --- ability ids (models/enums.ts AbilityIds) -------------------------------------------------
    private const uint AbilityTurboOffroader = 1111141;
    private const uint AbilityTurboPickup = 1111292;
    private const uint AbilityTurboPoliceCar = 1111294;
    private const uint AbilityTurboAtv = 1111611;
    private const uint AbilityHeadlightsOffroader = 99998;
    private const uint AbilityMotorOffroader = 1111153;
    private const uint AbilityPoliceCar = 1111301;
    private const uint AbilitySiren = 1111295;

    // --- item ids paired with the turbo abilities by ClientItemDefinitions_1087.txt ------------
    //
    // Each ability exists twice in the client catalog: the physical part carried in vehicle
    // loadout slot 17, and a virtual (bulk 9999) item used by the ability-manager row. The old
    // writer changed only the inner ability id and left both item identities as Offroader. The
    // client consequently accepted X for the Offroader and locally discarded it for the other
    // three vehicles before a packet ever reached the server.
    private const uint TurboAbilityItemOffroader = 2195;
    private const uint TurboAbilityItemPickup = 2199;
    private const uint TurboAbilityItemPoliceCar = 2201;
    private const uint TurboAbilityItemAtv = 2729;

    private const uint TurboPartItemOffroader = 90;
    private const uint TurboPartItemPickup = 1729;
    private const uint TurboPartItemPoliceCar = 1731;
    private const uint TurboPartItemAtv = 2727;

    // --- effect ids (models/enums.ts Effects) -----------------------------------------------------
    private const uint EffectBoostOffroader = 5016;
    private const uint EffectBoostPickup = 319;
    private const uint EffectBoostPoliceCar = 279;
    private const uint EffectBoostAtv = 354;

    private const byte AbilitiesBase = 0xa1;
    private const byte SetVehicleActivatableAbilityManagerSub = 0x06;
    private const byte VehicleDeactivateAbilitySub = 0x0f;

    private const byte CharacterBase = 0x0f;
    private const byte AddEffectTagCompositeEffectSub = 0x15;
    private const byte RemoveEffectTagCompositeEffectSub = 0x16;

    /// <summary>
    /// The turbo ABILITY id for a vehicle — what the client is told it may activate.
    /// <c>AbilitiesManager.sendVehicleAbilities</c> (managers/abilitiesmanager.ts:49-81). Anything
    /// that is not one of the four cars (the parachute included) keeps the table's own default,
    /// exactly as the reference does: its <c>switch</c> leaves <c>abilityId</c> undefined and the
    /// row goes out unmodified.
    /// </summary>
    public static uint TurboAbilityFor(uint vehicleId) => vehicleId switch
    {
        ZoneVehicleRegistry.VehicleIdOffroader => AbilityTurboOffroader,
        ZoneVehicleRegistry.VehicleIdPickup => AbilityTurboPickup,
        ZoneVehicleRegistry.VehicleIdPoliceCar => AbilityTurboPoliceCar,
        ZoneVehicleRegistry.VehicleIdAtv => AbilityTurboAtv,
        _ => AbilityTurboOffroader,
    };

    /// <summary>
    /// The virtual item id in the turbo row's <c>unknownDword4</c>. The pairings come directly
    /// from <c>ClientItemDefinitions_1087.txt</c>: 2195/1111141, 2199/1111292,
    /// 2201/1111294 and 2729/1111611.
    /// </summary>
    internal static uint TurboAbilityItemFor(uint vehicleId) => vehicleId switch
    {
        ZoneVehicleRegistry.VehicleIdPickup => TurboAbilityItemPickup,
        ZoneVehicleRegistry.VehicleIdPoliceCar => TurboAbilityItemPoliceCar,
        ZoneVehicleRegistry.VehicleIdAtv => TurboAbilityItemAtv,
        _ => TurboAbilityItemOffroader,
    };

    /// <summary>
    /// The physical turbo component equipped in vehicle loadout slot 17. It must carry the same
    /// ability as <see cref="TurboAbilityItemFor"/> or this client suppresses the boost input.
    /// </summary>
    internal static uint TurboPartItemFor(uint vehicleId) => vehicleId switch
    {
        ZoneVehicleRegistry.VehicleIdPickup => TurboPartItemPickup,
        ZoneVehicleRegistry.VehicleIdPoliceCar => TurboPartItemPoliceCar,
        ZoneVehicleRegistry.VehicleIdAtv => TurboPartItemAtv,
        _ => TurboPartItemOffroader,
    };

    /// <summary>
    /// The turbo EFFECT TAG id for a vehicle — what other players see when the boost fires.
    /// <c>getTurboEffect</c> (entities/vehicle.ts:146-158).
    /// </summary>
    public static uint TurboEffectFor(uint vehicleId) => vehicleId switch
    {
        ZoneVehicleRegistry.VehicleIdPickup => EffectBoostPickup,
        ZoneVehicleRegistry.VehicleIdPoliceCar => EffectBoostPoliceCar,
        ZoneVehicleRegistry.VehicleIdAtv => EffectBoostAtv,
        _ => EffectBoostOffroader,
    };

    /// <summary>True when <paramref name="abilityId"/> is any vehicle's turbo.</summary>
    public static bool IsTurboAbility(uint abilityId) =>
        abilityId is AbilityTurboOffroader or AbilityTurboPickup
            or AbilityTurboPoliceCar or AbilityTurboAtv;

    /// <summary>
    /// <c>Abilities.SetVehicleActivatableAbilityManager</c> (<b>0xa106</b>) — <b>the packet that
    /// makes the boost key exist</b>, and the third step of the reference's driver mount burst.
    ///
    /// <para>
    /// <b>The framing is capture-proven even though this packet is not.</b> the reference implementation's capture
    /// has zero 0xa106 (nobody in it ever mounted anything), but it has <b>97</b> of its sibling
    /// <c>Abilities.SetActivatableAbilityManager</c> <b>0xa105</b>
    /// (<c>out/zonedecode_entities/ops/Abilities__cAbilityPacketIdSetActivatableAbilityManager.txt</c>),
    /// and those bytes settle everything structural about the family:
    /// <code>
    ///   a105 03000000                              &lt;- TWO-byte header, ONE-byte sub, u32 count
    ///        01000000 01000000 01000000 7cf41000 7cf41000 00000000 02000000 53000000 40
    ///        07000000 01000000 02000000 eef41000 … 75f41000 …          02000000 55000000 40
    ///        0a000000 01000000 01000000 00000000 00000000 00000000 02000000 28080000 40
    /// </code>
    /// = three elements of <c>u32 | u32 | u32 count | count × (u32,u32,u32) | u32 | u32 | u8</c>,
    /// 33 + 45 + 33 = 111 bytes after the 6-byte prologue, which is exactly the 117-byte packet.
    /// 0xa106 has the same element shape with <c>abilityId</c>/<c>abilityId2</c> in place of
    /// <c>loadoutSlotId</c>/<c>abilityLineId</c> (ClientProtocol_1087/abilities.ts:112-138).
    /// </para>
    /// <para>
    /// <b>The five rows are the reference's own data file</b>
    /// (<c>data/2016/dataSources/VehicleAbilities.json</c>), verbatim: abilities 10-14, each with
    /// one inner triple, <c>unknownDword3 = 2</c> and <c>unknownByte = 192</c>. Row index 2
    /// (ability 12) is the TURBO row, and <c>sendVehicleAbilities</c> overwrites its inner triple
    /// with the mounted vehicle's own turbo ability id — which is the whole mechanism by which a
    /// pickup boosts as a pickup and not as an offroader. The JSON's extra
    /// <c>opcode</c>/<c>abilitiesLength</c>/<c>unknownDword1</c>/<c>unknownDword2</c>/<c>unkArray1Length</c>
    /// keys are NOT in the 1087 schema, the reference's packer silently ignores them, and they are
    /// not written here either.
    /// </para>
    /// <para>
    /// ⚠️ The reference MUTATES that shared JSON object in place, so its row 2 keeps whatever
    /// vehicle mounted last. This builds the row per call instead — same bytes for one player,
    /// correct bytes for a hundred.
    /// </para>
    /// </summary>
    public static byte[] SetVehicleActivatableAbilityManager(uint vehicleId)
    {
        uint turbo = TurboAbilityFor(vehicleId);
        uint turboItem = TurboAbilityItemFor(vehicleId);

        // (abilityId, inner ability id, unknownDword4) — VehicleAbilities.json rows 0..4 in order.
        (uint Ability, uint Inner, uint Dword4)[] rows =
        [
            (10, AbilityHeadlightsOffroader, 2194),
            (11, AbilityMotorOffroader, 1344),
            (12, turbo, turboItem),          // <- ability and virtual item are a per-car pair
            (13, AbilityPoliceCar, 0),
            (14, AbilitySiren, 0),
        ];

        var w = new PacketWriter(256);
        w.WriteUInt8(AbilitiesBase);
        w.WriteUInt8(SetVehicleActivatableAbilityManagerSub);

        w.WriteUInt32((uint)rows.Length);

        foreach ((uint ability, uint inner, uint dword4) in rows)
        {
            w.WriteUInt32(ability);          // abilityId
            w.WriteUInt32(ability);          // abilityId2
            w.WriteUInt32(1);                // unknownArray1 count
            w.WriteUInt32(inner);            // unknownArray1[0].unknownDword1
            w.WriteUInt32(inner);            // unknownArray1[0].unknownDword2
            w.WriteUInt32(0);                // unknownArray1[0].unknownDword3
            w.WriteUInt32(2);                // unknownDword3
            w.WriteUInt32(dword4);           // unknownDword4
            w.WriteUInt8(192);               // unknownByte
        }

        return w.ToArray();
    }

    /// <summary><c>Abilities.VehicleDeactivateAbility</c> (0xa10f) — the reference's answer to every
    /// <c>UninitAbility</c> (<c>processAbilityUninit</c>, with its hardcoded
    /// <c>unknownDword1: 12</c>). 10 bytes.</summary>
    public static byte[] VehicleDeactivateAbility(uint abilityId)
    {
        var w = new PacketWriter(16);
        w.WriteUInt8(AbilitiesBase);
        w.WriteUInt8(VehicleDeactivateAbilitySub);
        w.WriteUInt32(abilityId);
        w.WriteUInt32(12);                   // unknownDword1 — the reference's literal constant
        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.AddEffectTagCompositeEffect</c> (<b>0x0f15</b>, u8 sub family) — 38 bytes. The
    /// reference's <c>addEffectTag</c> passes the effect id THREE times (<c>effectId</c>,
    /// <c>unknownDword1</c> and <c>unknownDword2</c>) and leaves both guids default; that is what
    /// is written here, in the schema's own field order
    /// (ClientProtocol_1087/character.ts:419-444), which puts <c>unknownDword1</c> BEFORE
    /// <c>effectId</c>.
    /// </summary>
    public static byte[] AddEffectTag(ulong characterId, uint effectId)
    {
        // ROUND 29 (r29-sky-effects), one line: the turbo tag ids (5016 / 319 / 279 / 354) are the
        // only composite effects this server attaches to a character, and an id this build cannot
        // resolve would leave the client holding a tag it can never draw or clear. None of the four
        // is on the missing list, so this is a guard, not a change.
        if (!ZoneEffects.Allowed(effectId, "ZoneVehicles.AddEffectTag (turbo)"))
        {
            return [];
        }

        var w = new PacketWriter(48);
        w.WriteUInt8(CharacterBase);
        w.WriteUInt8(AddEffectTagCompositeEffectSub);
        w.WriteUInt64(characterId);
        w.WriteUInt32(effectId);             // unknownDword1
        w.WriteUInt32(effectId);             // effectId
        w.WriteUInt64(0);                    // unknownGuid
        w.WriteUInt64(0);                    // unknownGuid2
        w.WriteUInt32(effectId);             // unknownDword2
        return w.ToArray();
    }

    /// <summary><c>Character.RemoveEffectTagCompositeEffect</c> (0x0f16) — 18 bytes.</summary>
    public static byte[] RemoveEffectTag(ulong characterId, uint effectId)
    {
        // ROUND 29: mirror of AddEffectTag — never clear a tag that was never sent.
        if (!ZoneEffects.Allowed(effectId, "ZoneVehicles.RemoveEffectTag (turbo)"))
        {
            return [];
        }

        var w = new PacketWriter(24);
        w.WriteUInt8(CharacterBase);
        w.WriteUInt8(RemoveEffectTagCompositeEffectSub);
        w.WriteUInt64(characterId);
        w.WriteUInt32(effectId);
        w.WriteUInt32(0);                    // newEffectId
        return w.ToArray();
    }

    /// <summary>
    /// <b>LightweightToFullVehicle (0xdc) FOR A VEHICLE SOMEBODY IS SITTING IN.</b>
    ///
    /// <para>
    /// ⚠️ <b>This is the round-23 headline fix.</b> <see cref="ZoneFullEntity.FullVehicle"/> writes
    /// <c>passengers count = 0</c> and <c>engineState = 0</c> for every vehicle in the world, which
    /// is right for a parked car and wrong for the one the player just got into — and 0xdc is
    /// precisely the packet the client asks for the instant a mount is pending
    /// (<see cref="ZoneMount.OnVehicleFullDataRequest"/>). The round-22 click test caught the
    /// consequence three ways at once: <c>ClientMountLog.txt</c> "rider state 0000000000000000",
    /// five <c>Vehicle.CurrentMoveMode</c> alarms, and a PhysX "Large Angular Velocity Detected:
    /// 184.122986" from a rider that was never parented to the rig.
    /// </para>
    /// <para>
    /// The reference fills both fields — <c>pGetFullVehicle</c> (entities/vehicle.ts:479-491):
    /// <c>engineState: this.engineOn ? 6 : 0</c>, <c>passengers: this.pGetPassengers(server)</c>,
    /// where each passenger is <c>{ characterId, identity: { characterName }, unknownString1:
    /// name, unknownByte1: 1 }</c> — <b>1</b>, not the seat index. This packet reads that byte the
    /// way <c>Vehicle.Owner</c> does, and vehicle.ts:493-503 is explicit about it.
    /// </para>
    /// <para>
    /// The body is <see cref="ZoneFullEntity.WriteFullNpcBody"/> — the same shared writer the
    /// parked form uses, so the two cannot drift.
    /// </para>
    /// </summary>
    public static byte[] FullVehicle(VehicleInstance vehicle)
    {
        if (!FullVehicleOccupants)
        {
            return ZoneFullEntity.FullVehicle(vehicle.TransientId, vehicle.CharacterId);
        }

        var w = new PacketWriter(1024);
        w.WriteUInt8(0xdc);
        ZoneFullEntity.WriteFullNpcBody(
            w, vehicle.TransientId, vehicle.CharacterId,
            FullVehicleResources && !ZoneChute.SuppressCarBodywork(vehicle.CharacterId)
                ? ResourceRows(vehicle)
                : null);

        // ROUND 33 (r33-vehicles) — engineState. See FullVehicleEngineStateZero: the reference implementation's
        // 0xdc carries 0 while the reference's 891b says the engine is RUNNING, in both captured sessions.
        w.WriteUInt8(FullVehicleEngineStateZero
            ? (byte)0
            : vehicle.EngineOn ? (byte)6 : (byte)0);          // engineState — 6 = running
        w.WriteUInt32(0);                    // unknownDword1
        w.WriteUInt32(0);                    // unknownArray1 count
        w.WriteUInt32(0);                    // unknownArray2 count
        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector1
        w.WriteVector4(0f, 0f, 0f, 0f);      // unknownVector2
        w.WriteUInt8(0);                     // unknownByte3

        // passengers — everybody currently in a seat, in seat order.
        List<(ulong CharacterId, string Name)> aboard = [];
        for (int seat = 0; seat < vehicle.Seats.Length; seat++)
        {
            ulong occupant = vehicle.Seats[seat];
            if (occupant != 0) { aboard.Add((occupant, ZoneMount.NameOf(occupant))); }
        }

        w.WriteUInt32((uint)aboard.Count);
        foreach ((ulong occupant, string name) in aboard)
        {
            ZoneMount.WritePassengerEntry(w, occupant, name, unknownString1: name, seatByte: 1);
        }

        w.WriteUInt32(0);                    // unknownArray3 count
        w.WriteUInt32(0);                    // stats count
        w.WriteUInt32(0);                    // unknownArray4 count

        return w.ToArray();
    }

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — FUEL and CONDITION INSIDE the
    /// <c>0xdc</c>.</b> False restores the empty resources block round 32 wrote, so the two runs
    /// differ by 184 bytes in one packet.
    ///
    /// <para>
    /// <b>This is the concrete candidate for the "This vehicle is missing one of its parts or has
    /// run out of fuel" toast</b>, and the capture rules out the alternative: in 50 s of the
    /// reference implementation session there is exactly ONE <c>1131 TextAlert</c> and it says "Tap Alt + M to
    /// toggle voice chat muting" (<c>packets_1119_53544.log:3029</c>). No server string carries
    /// that banner — the client raises it from state it holds, and the only vehicle state the
    /// server ever gives it is the resources block here, the standalone <c>8e00</c>, and the six
    /// parts of the vehicle's loadout (<see cref="ZoneContainers.VehicleStreamInParts"/>).
    /// </para>
    /// <para>
    /// the reference's numbers: FUEL (id 396, type 50) = 10,000 in BOTH sessions; CONDITION (id 561, type 1)
    /// = 100,000 on the untouched lobby car and 99,089 on the BR one after it had been driven
    /// into things. Ours already stores CONDITION 100,000; FUEL was 7,500
    /// (<see cref="ZoneVehicleRegistry"/>).
    /// </para>
    /// </summary>
    internal static readonly bool FullVehicleResources = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 33, r33-vehicles), DEFAULT TRUE — <c>engineState = 0</c> in the
    /// <c>0xdc</c>, even with the engine running.</b> False restores the reference implementation's
    /// <c>engineOn ? 6 : 0</c> (round 23), so the two runs differ by one byte.
    ///
    /// <para>
    /// the reference implementation's BR Offroader was being DRIVEN when its <c>0xdc</c> went out — a
    /// <c>891b Vehicle.Engine {engineOn: 1}</c> 450 ms before it
    /// (<c>packets_1119_53544.log:2676</c>) and another 16 ms after it (line 2844) — and the
    /// <c>0xdc</c> itself (line 2836) carries <b>0</b> in the engineState byte. the reference's parked lobby
    /// car (<c>packets_1118_62892.log:1728</c>) carries 0 as well.
    /// </para>
    /// <para>
    /// So on the reference build the running/stopped fact travels on <c>891b</c> and nothing else, and the
    /// 6 that <c>entities/vehicle.ts:479-491</c> writes is a divergence between the reference's live server
    /// and the source we ported it from. Capture outranks source (the authority ladder), so 0 it
    /// is — and <see cref="ZoneMount.Engine"/> is now sent at stream-in as well as at mount,
    /// which is what makes 0 safe (see <see cref="ZoneContainers.VehicleStreamInParts"/>).
    /// </para>
    /// </summary>
    internal static readonly bool FullVehicleEngineStateZero = true;

    /// <summary>
    /// The two rows the reference implementation's <c>0xdc</c> carries, in the reference order: FUEL then CONDITION. The
    /// order is not a choice — the reference's rows are built from an object keyed by resource id and 396
    /// sorts before 561 — and both captured packets confirm it.
    /// </summary>
    private static (uint ResourceId, uint ResourceType, uint Value)[] ResourceRows(
        VehicleInstance vehicle) =>
        [
            (ResourceIdFuel, ResourceTypeFuel, vehicle.Fuel),
            (ResourceIdCondition, ResourceTypeCondition, vehicle.Condition),
        ];

    /// <summary>
    /// The occupant-aware 0xdc by guid, for call sites that only hold ids. Falls back to
    /// <see cref="ZoneFullEntity.FullVehicle"/> for anything the registry has never adopted —
    /// which is every parked car nobody has touched, and is byte-identical to what shipped before.
    /// </summary>
    public static byte[] FullVehicle(uint transientId, ulong characterId) =>
        ZoneVehicleRegistry.TryGet(characterId, out VehicleInstance vehicle)
            ? FullVehicle(vehicle)
            : ZoneFullEntity.FullVehicle(transientId, characterId);

    // ---- ROUND 25: the vehicle's fuel and condition ------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH (round 25), DEFAULT TRUE — the "This vehicle is missing one of its parts or
    /// has run out of fuel." banner.</b> Send <c>ResourceEvent</c> (<c>0x8e 0x00</c>,
    /// <c>SetCharacterResources</c>) for the vehicle in the rebuild burst, exactly where the
    /// reference sends it.
    ///
    /// <para>
    /// Our <c>0xdc</c> writes <c>stats count = 0</c> and nothing else ever told the client what a
    /// vehicle's FUEL or CONDITION is, so it had none — and a vehicle with no fuel and no
    /// condition is, to the client, a vehicle missing its parts. The user saw that banner held on
    /// screen for 15 s UNDER THE PARACHUTE in the 19:24 session (visual report §4).
    /// </para>
    /// <para>
    /// The reference session sends exactly ONE <c>0x8e00</c> in eight minutes and it is this one:
    /// line 7206, 207 B, for the parachute, in the post-rebuild burst between the vehicle's
    /// loadout and the possession packets. Its two rows are FUEL = 10,000 and
    /// CONDITION = 100,000. <see cref="ZoneVehicleProbe"/> asserts our bytes against that
    /// captured packet.
    /// </para>
    /// </summary>
    internal static readonly bool SendVehicleResources = true;

    /// <summary><c>ResourceIds.FUEL</c> / <c>ResourceTypes.FUEL</c> (enums.ts:493, 508).</summary>
    private const uint ResourceIdFuel = 396;

    private const uint ResourceTypeFuel = 50;

    /// <summary><c>ResourceIds.CONDITION</c> / <c>ResourceTypes.CONDITION</c> (enums.ts:494,
    /// 509).</summary>
    private const uint ResourceIdCondition = 561;

    private const uint ResourceTypeCondition = 1;

    /// <summary>
    /// <c>ResourceEvent</c> for a vehicle: <c>8e 00 | u32 gameTime | u8 1 | u64 characterId |
    /// u32 count | {u32 resourceType, characterResourceData} …</c> — 207 B for two rows.
    ///
    /// <para>
    /// <c>characterResourceData</c> (<c>ClientProtocol_1087/shared.ts:1782-1832</c>) is
    /// <c>u32 resourceId, u32 resourceType, u32 arrayCount, u32 value, u32 ×8, u64 ×5, u8, u8</c>
    /// = 94 B with the outer type dword, and 19 + 2 × 94 = 207, which is the captured length to
    /// the byte.
    /// </para>
    /// <para>
    /// FUEL comes first because the reference builds the rows from a JS object keyed by resource
    /// id and 396 sorts before 561 — the wire order is not a choice, it is that iteration order,
    /// and the captured packet confirms it.
    /// </para>
    /// </summary>
    public static byte[] Resources(VehicleInstance vehicle) =>
        Resources(vehicle.CharacterId, vehicle.Fuel, vehicle.Condition);

    public static byte[] Resources(ulong characterId, uint fuel, uint condition)
    {
        var w = new PacketWriter(224);
        w.WriteUInt8(0x8e);
        w.WriteUInt8(0x00);
        w.WriteUInt32(0);                    // gameTime — the reference's send site passes none
        w.WriteUInt8(1);                     // eventData variabletype8 = SetCharacterResources
        w.WriteUInt64(characterId);
        w.WriteUInt32(2);                    // characterResources count

        WriteResource(w, ResourceTypeFuel, ResourceIdFuel, fuel);
        WriteResource(w, ResourceTypeCondition, ResourceIdCondition, condition);

        return w.ToArray();
    }

    private static void WriteResource(PacketWriter w, uint type, uint id, uint value)
    {
        w.WriteUInt32(type);                 // the array element's own resourceType
        w.WriteUInt32(id);                   // characterResourceData.resourceId
        w.WriteUInt32(type);                 // characterResourceData.resourceType
        w.WriteUInt32(0);                    // characterResourceData.unknownArray1 count
        w.WriteUInt32(value);                // characterResourceData.value

        for (int i = 0; i < 8; i++) { w.WriteUInt32(0); }   // unknownDword1..8
        for (int i = 0; i < 5; i++) { w.WriteUInt64(0); }   // unknownQword1..5

        w.WriteUInt8(0);                     // unknownByte1
        w.WriteUInt8(0);                     // unknownByte2
    }
}
