using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 34 — the <c>0x9f</c> Effects family, inbound and outbound: the packets the CAR BOOST
/// actually runs on.</b>
///
/// <para>
/// Rounds 23-33 wired the vehicle turbo to <c>0xa1</c> <c>Abilities.InitAbility</c> /
/// <c>UninitAbility</c> (<see cref="ZoneMount.OnAbilities"/>). <b>This client never sends those.</b>
/// In the whole 18:55-19:01 click session (<c>out\wave20260822-r34\click-1855\server.log.utf8.txt</c>,
/// 11,089 lines) there are ZERO c2s <c>0xa1</c> packets and exactly five c2s <c>0x9f</c> packets:
/// </para>
/// <code>
/// L4128  9f01 01000000 915f0100 ca860100 …  (71 B)  MotorRun  90001 / 100042  — also UNHANDLED
/// L5321  9f01 01000000 915f0100 ca860100 …  (71 B)
/// L8739  9f01 01000000 905f0100 b7860100 …  (71 B)  Turbo     90000 / 100023  — BOOST PRESSED
/// L8840  9f03 01000000 905f0100 b7860100 …  (54 B)  Turbo     90000 / 100023  — BOOST RELEASED
/// </code>
/// <para>
/// The whole session produced exactly ONE <c>[OPCODE] UNHANDLED c2s opcode=0x9f</c> line (L4129 —
/// the tracker prints once per opcode), and the boost was consequently answered with nothing at
/// all. The client's own log says what that costs
/// (<c>click-1855\client-logs\ClientEffectsError.log</c>, all five lines of it):
/// </para>
/// <code>
/// 18:59:39  ERROR: ClientEffectManager::InitAndAddClientEffect, failed to add busy effectId=90000
/// 18:59:40  ERROR: … busy effectId=90000
/// 18:59:40  ERROR: … busy effectId=90000
/// 18:59:42  ERROR: … busy effectId=90000
/// 18:59:42  ERROR: … busy effectId=90000
/// </code>
/// <para>
/// Boost press #1 (18:59:35+0.8 s) worked. Presses #2-#6 were refused BY THE CLIENT because effect
/// 90000 was still resident in its own effect manager. The client's datasheet says why it can
/// never age out on its own (<c>out\data_2017\ClientEffects.txt</c>, the row is
/// <c>*ID = 90000</c>):
/// </para>
/// <code>
/// TYPE_NAME  *ID    ABILITY_ID  EXPIRE_MSEC  CLIENT_REQ_SET_ID  FLAG_CAN_STACK  SERVER_EFFECT_ID  ACTIVE_COMP_EFFECT_ID
/// Turbo      90000  1111141     0            2131               0               100023            5016
/// MotorRun   90001  1111153     0            2127               0               100042            0
/// </code>
/// <para>
/// <b><c>EXPIRE_MSEC = 0</c> and <c>FLAG_CAN_STACK = 0</c></b>: the Turbo effect has no duration and
/// may not be added twice. Only an explicit removal ends it, and the only removal on this wire is
/// the SERVER's <c>Effect.RemoveEffect</c>. The client's own c2s <c>9f03</c> is a notification, not
/// a self-clear — it told us it let go of the key and then waited for us to say so, forever.
/// </para>
/// <para>
/// Note how the datasheet lines the ids up with everything this server already had:
/// <c>ABILITY_ID 1111141</c> is <see cref="ZoneVehicles.TurboAbilityFor"/>'s offroader ability,
/// <c>ACTIVE_COMP_EFFECT_ID 5016</c> is <see cref="ZoneVehicles.TurboEffectFor"/>'s effect TAG, and
/// <c>SERVER_EFFECT_ID 100023</c> is the second id in the pair on the wire. Three different id
/// spaces for one boost; the round-23 code held two of them and listened on the wrong opcode for
/// the third.
/// </para>
///
/// <para><b>What the reference does</b> (<c>managers/abilitiesmanager.ts:351-413</c>, dispatched
/// from <c>zonepackethandlers.ts:4366-4382</c>) — ported verbatim below:</para>
/// <code>
/// processAddEffectPacket:    switch (effectData.abilityEffectId1)
///   MOTOR_RUN_OFFROADER_1 (90001) -> vehicle.checkEngineRequirements(server)
///   TURBO_* (90000/90068/90069/90193) -> vehicle.setTurboState(server, client, true)
/// processRemoveEffectPacket: vehicle = _vehicles[packetData.targetCharacterId]
///   MOTOR_RUN_OFFROADER_1 -> vehicle.stopEngine(server)
///   TURBO_* -> this.sendRemoveEffectPacket(...)   // the s2c echo
///              vehicle.setTurboState(server, client, false)
/// </code>
/// <para>
/// <c>VehicleEffects</c> (<c>models/enums.ts:2466-2474</c>) is the id table:
/// <c>MOTOR_RUN_OFFROADER_1 = 90001</c>, <c>MOTOR_RUN_OFFROADER_2 = 100042</c>,
/// <c>TURBO_OFFROADER = 90000</c>, <c>TURBO_PICKUP_TRUCK = 90068</c>,
/// <c>TURBO_POLICE_CAR = 90069</c>, <c>TURBO_ATV = 90193</c> — and every one of those matches the
/// client's own <c>ClientEffects.txt</c> row ids, so this is the one place where the TS reference
/// and the shipped client agree byte for byte.
/// </para>
/// </summary>
internal static class ZoneVehicleEffects
{
    /// <summary>
    /// <b>OFF-SWITCH (round 34), DEFAULT TRUE — the boost that works exactly once.</b>
    ///
    /// <para>
    /// Handle the inbound <c>0x9f</c> Effects family at all, and answer a turbo
    /// <c>Effect.RemoveEffect</c> with the reference's s2c echo so the client's
    /// <c>ClientEffectManager</c> releases effect 90000. Without it the second boost press of any
    /// session is refused by the client with
    /// <c>InitAndAddClientEffect, failed to add busy effectId=90000</c> and the boost is dead for
    /// the rest of the match.
    /// </para>
    /// <para>
    /// FALSE: rounds 23-33 exactly — <c>0x9f</c> falls through to the UNHANDLED tracker and nothing
    /// is sent. Keep this the first lever if a boost-shaped regression appears.
    /// </para>
    /// <para>
    /// The round-34 brief called this <c>BoostResourceFix</c> on the hypothesis that the boost died
    /// on a resource or engine-state value r33 started sending. It did not: fuel, condition and
    /// <c>engineState</c> are all innocent (the vehicle's <c>8e00</c> never changed during the
    /// drive and <c>891b</c> stayed on), so the switch is named after what it really does.
    /// </para>
    /// </summary>
    internal static readonly bool VehicleBoostEffectEcho = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 34), DEFAULT FALSE — UNPROVEN.</b> Let a client's
    /// <c>Effect.RemoveEffect</c> for <c>MOTOR_RUN_OFFROADER_1</c> stop the engine, which is what
    /// <c>processRemoveEffectPacket</c> does (<c>vehicle.stopEngine(server)</c>).
    ///
    /// <para>
    /// OFF because nothing in any capture or session on this project has ever shown that packet:
    /// the click session sent <c>9f01</c> for the motor pair twice and <c>9f03</c> for it never.
    /// Acting on an unobserved packet that can silently switch a driver's engine off is a worse
    /// trade than diverging from the reference on a path the client is not using. The inbound
    /// packet is logged either way, so the first session that produces one turns this into
    /// evidence.
    /// </para>
    /// </summary>
    internal static readonly bool MotorEffectStopsEngine = false;

    /// <summary><c>cPacketIdEffectsBase</c>. One-byte sub family, exactly like <c>0xa1</c>
    /// (<c>registrations.json</c>: <c>baseOpcode 159 = cPacketIdEffectsBase</c>).</summary>
    internal const byte EffectsBase = 0x9F;

    internal const byte AddEffectSub = 0x01;
    internal const byte UpdateEffectSub = 0x02;
    internal const byte RemoveEffectSub = 0x03;

    // --- VehicleEffects (models/enums.ts:2466-2474 == ClientEffects.txt *ID column) --------------
    internal const uint EffectMotorRunOffroader1 = 90001;
    internal const uint EffectMotorRunOffroader2 = 100042;
    internal const uint EffectTurboOffroader = 90000;
    internal const uint EffectTurboPickupTruck = 90068;
    internal const uint EffectTurboPoliceCar = 90069;
    internal const uint EffectTurboAtv = 90193;

    /// <summary>True for any of the four cars' turbo CLIENT-EFFECT ids. Note these are NOT
    /// <see cref="ZoneVehicles.TurboEffectFor"/>'s composite-effect tags (5016/319/279/354) and NOT
    /// <see cref="ZoneVehicles.TurboAbilityFor"/>'s ability ids (1111141/…): three separate id
    /// spaces, related through <c>ClientEffects.txt</c>'s row for effect 90000.</summary>
    internal static bool IsTurboEffect(uint effectId) =>
        effectId is EffectTurboOffroader or EffectTurboPickupTruck
            or EffectTurboPoliceCar or EffectTurboAtv;

    internal static bool IsMotorRunEffect(uint effectId) =>
        effectId is EffectMotorRunOffroader1 or EffectMotorRunOffroader2;

    /// <summary>
    /// The decoded head of an <c>Effect.AddEffect</c> / <c>Effect.RemoveEffect</c>. Both start with
    /// the same 12-byte <c>effectData</c> schema
    /// (<c>ClientProtocol_1087/effects.ts:17-135</c>):
    /// <c>u32 unknownDword1 | u32 abilityEffectId1 | u32 abilityEffectId2</c>.
    /// </summary>
    internal readonly record struct EffectHead(uint Dword1, uint EffectId1, uint EffectId2);

    /// <summary>
    /// <c>Effect.RemoveEffect</c> (<c>0x9f03</c>) in full — 54 bytes, and the click session's L8840
    /// is 54 bytes, which is the layout's proof:
    /// <code>
    /// 9f 03
    /// 01000000 905f0100 b7860100          abilityEffectData {1, 90000, 100023}
    /// 0500000000000071                    targetCharacterData.characterId = 0x7100000000000005 (the PLAYER)
    /// 02000000000000d0                    targetCharacterId              = 0xd000000000000002 (the CAR)
    /// 0000000000000000                    guid2
    /// 00000000 x4                         unknownVector1
    /// </code>
    /// 2 + 12 + 8 + 8 + 8 + 16 = 54. The reference reads the VEHICLE out of
    /// <c>targetCharacterId</c> (<c>_vehicles[packetData.targetCharacterId]</c>) and the PLAYER out
    /// of <c>targetCharacterData.characterId</c>, which is exactly what those bytes hold.
    /// </summary>
    internal readonly record struct RemoveEffect(
        EffectHead Head, ulong SourceCharacterId, ulong TargetCharacterId);

    /// <summary>
    /// <c>0x9f</c> inbound. Returns the packets to send back to the sender.
    /// </summary>
    public static List<byte[]> OnEffects(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!VehicleBoostEffectEcho || inner.Length < 2) { return []; }

        byte sub = inner[1];

        // effectData / abilityEffectData is the FIRST schema in every sub of this family, at a
        // fixed offset, so the head parses without knowing which sub it is.
        if (inner.Length < 14)
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effects sub=0x{sub:x2} ({inner.Length} B) — too short "
                    + "for the 12-byte effectData head, ignored");
            return [];
        }

        EffectHead head = new(
            BitConverter.ToUInt32(inner[2..6]),
            BitConverter.ToUInt32(inner[6..10]),
            BitConverter.ToUInt32(inner[10..14]));

        return sub switch
        {
            AddEffectSub => OnAddEffect(session, head),
            RemoveEffectSub => OnRemoveEffect(session, inner, head),
            _ => Ignore(session, sub, head, inner.Length),
        };
    }

    private static List<byte[]> Ignore(
        ZoneSession session, byte sub, EffectHead head, int length)
    {
        Console.WriteLine(
            $"[VEHFX] {session.Remote} Effects sub=0x{sub:x2} effect {head.EffectId1}/"
                + $"{head.EffectId2} ({length} B) — no handler, ignored");
        return [];
    }

    /// <summary>
    /// <c>processAddEffectPacket</c>'s vehicle half (<c>abilitiesmanager.ts:351-389</c>). Its
    /// animation half — <c>_clientEffectsData[abilityEffectId2].typeName == "RequestAnimation"</c>
    /// then <c>Character.PlayAnimation</c> — is deliberately not ported: this server has no
    /// ClientEffects table loaded, and the melee animation path belongs to combat, not here. Every
    /// non-vehicle effect is logged and dropped, which is what rounds 23-33 did with the whole
    /// opcode.
    /// </summary>
    private static List<byte[]> OnAddEffect(ZoneSession session, EffectHead head)
    {
        if (!IsTurboEffect(head.EffectId1) && !IsMotorRunEffect(head.EffectId1))
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effect.AddEffect {head.EffectId1}/{head.EffectId2} — "
                    + "not a vehicle effect, noted only (the reference resolves these through its "
                    + "ClientEffects table for melee animations; this server has no such table)");
            return [];
        }

        if (!TryDriverVehicle(session, session.MountedVehicle, out VehicleInstance? vehicle,
            "Effect.AddEffect", head))
        {
            return [];
        }

        if (IsMotorRunEffect(head.EffectId1))
        {
            // checkEngineRequirements: the reference's parts/fuel audit. This server has no parts
            // model (see ZoneMount.SetTurbo's note on hasBattery) and the engine is already on
            // from the mount burst, so there is nothing honest to check — record it and move on.
            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effect.AddEffect MotorRun {head.EffectId1}/"
                    + $"{head.EffectId2} on 0x{vehicle!.CharacterId:x16} ({vehicle.Name}) — the "
                    + "engine-run loop started client-side; engine stays "
                    + $"{(vehicle.EngineOn ? "ON" : "off")} (reference checkEngineRequirements has "
                    + "no parts model here)");
            return [];
        }

        SetTurboState(session, vehicle!, on: true);
        return [];
    }

    /// <summary>
    /// <c>processRemoveEffectPacket</c> (<c>abilitiesmanager.ts:391-413</c>) — <b>the packet that
    /// un-sticks the boost</b>.
    /// </summary>
    private static List<byte[]> OnRemoveEffect(
        ZoneSession session, ReadOnlySpan<byte> inner, EffectHead head)
    {
        if (inner.Length < 30)
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effect.RemoveEffect {head.EffectId1} ({inner.Length} B) "
                    + "— too short for the two character ids, ignored");
            return [];
        }

        RemoveEffect packet = new(
            head,
            BitConverter.ToUInt64(inner[14..22]),   // targetCharacterData.characterId — the player
            BitConverter.ToUInt64(inner[22..30]));  // targetCharacterId              — the vehicle

        if (!IsTurboEffect(head.EffectId1) && !IsMotorRunEffect(head.EffectId1))
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effect.RemoveEffect {head.EffectId1}/{head.EffectId2} — "
                    + "not a vehicle effect, noted only");
            return [];
        }

        // The reference keys the vehicle off the PACKET, not off the session's mount — a rider who
        // has already been put out of the car still gets their boost cleaned up.
        if (!TryDriverVehicle(session, packet.TargetCharacterId, out VehicleInstance? vehicle,
            "Effect.RemoveEffect", head))
        {
            return [];
        }

        if (IsMotorRunEffect(head.EffectId1))
        {
            if (!MotorEffectStopsEngine)
            {
                Console.WriteLine(
                    $"[VEHFX] {session.Remote} Effect.RemoveEffect MotorRun {head.EffectId1} on "
                        + $"0x{vehicle!.CharacterId:x16} — the reference would stopEngine() here; "
                        + "NOT DONE (ZoneVehicleEffects.MotorEffectStopsEngine is false — no "
                        + "capture or session has ever carried this packet, so acting on it is "
                        + "unproven). This line is the evidence that it exists");
                return [];
            }

            vehicle!.EngineOn = false;
            byte[] engineOff = ZoneMount.Engine(vehicle.CharacterId, on: false);
            ZoneMount.BroadcastVehicle(session, vehicle.CharacterId, engineOff);

            Console.WriteLine(
                $"[VEHFX] {session.Remote} Effect.RemoveEffect MotorRun on "
                    + $"0x{vehicle.CharacterId:x16} — engine STOPPED "
                    + "(ZoneVehicleEffects.MotorEffectStopsEngine)");

            return [engineOff, RemoveEffectEcho(packet, EffectMotorRunOffroader1,
                EffectMotorRunOffroader2)];
        }

        // ---- THE BOOST -----------------------------------------------------------------------
        // Order is the reference's: the echo first, then the tag comes off.
        byte[] echo = RemoveEffectEcho(packet, head.EffectId1, head.EffectId2);
        ZoneMount.BroadcastVehicle(session, vehicle!.CharacterId, echo);
        SetTurboState(session, vehicle, on: false);

        Console.WriteLine(
            $"[VEHFX] {session.Remote} BOOST RELEASED on 0x{vehicle.CharacterId:x16} "
                + $"({vehicle.Name}) — Effect.RemoveEffect {head.EffectId1}/{head.EffectId2} echoed "
                + $"back ({echo.Length} B). THIS is what frees the client's ClientEffectManager "
                + "slot; without it the next press logs 'failed to add busy effectId="
                + $"{head.EffectId1}' and the boost never fires again "
                + "(ClientEffects.txt: EXPIRE_MSEC 0, FLAG_CAN_STACK 0)");

        return [echo];
    }

    /// <summary>
    /// Resolves the vehicle an effect names and checks the sender is its DRIVER — the reference's
    /// two guards (<c>if (!vehicle) return;</c> in both processors, and <c>isDriver</c> upstream in
    /// <c>processAbilityInit</c>). A passenger's boost key does nothing on the reference server and does
    /// nothing here.
    /// </summary>
    private static bool TryDriverVehicle(
        ZoneSession session, ulong vehicleGuid, out VehicleInstance? vehicle, string what,
        EffectHead head)
    {
        if (vehicleGuid == 0)
        {
            // The click session's L4128 and L5321 are exactly this: a MotorRun AddEffect fired at
            // a car the player was standing NEXT to, not sitting in. The reference drops it the
            // same way (`_vehicles[client.vehicle.mountedVehicle ?? ""]` is undefined).
            Console.WriteLine(
                $"[VEHFX] {session.Remote} {what} {head.EffectId1}/{head.EffectId2} — the sender "
                    + "is not in a vehicle, ignored (reference: `if (!vehicle) return`)");
            vehicle = null;
            return false;
        }

        vehicle = ZoneVehicleRegistry.GetOrAdopt(vehicleGuid);

        if (vehicle is null)
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} {what} {head.EffectId1}/{head.EffectId2} names "
                    + $"0x{vehicleGuid:x16}, which is not a vehicle this server holds — ignored "
                    + "(reference: `if (!vehicle) return`)");
            return false;
        }

        if (vehicle.SeatOf(session.Character.CharacterId) != 0)
        {
            Console.WriteLine(
                $"[VEHFX] {session.Remote} {what} {head.EffectId1}/{head.EffectId2} on "
                    + $"0x{vehicle.CharacterId:x16} — refused, passengers do not drive");
            vehicle = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>Vehicle2016.setTurboState</c> (<c>entities/vehicle.ts:947-978</c>) — the effect TAG half,
    /// unchanged from round 23 except that it is now reached from the opcode the client actually
    /// sends. The tag (5016 for the offroader) is what other players' clients draw; the driver's
    /// own client already knows, having pressed the key.
    /// </summary>
    private static void SetTurboState(ZoneSession session, VehicleInstance vehicle, bool on)
    {
        uint tag = ZoneVehicles.TurboEffectFor(vehicle.VehicleId);

        if (on)
        {
            if (vehicle.EffectTags.Contains(tag)) { return; }

            vehicle.EffectTags.Add(tag);
            ZoneMount.BroadcastVehicle(
                session, vehicle.CharacterId, ZoneVehicles.AddEffectTag(vehicle.CharacterId, tag));

            Console.WriteLine(
                $"[VEHFX] {session.Remote} BOOST ON in 0x{vehicle.CharacterId:x16} "
                    + $"({vehicle.Name}) — client effect {EffectTurboOffroader}-family, composite "
                    + $"tag {tag} broadcast to viewers, turboState={vehicle.TurboOn}");
            return;
        }

        if (vehicle.EffectTags.Remove(tag))
        {
            ZoneMount.BroadcastVehicle(
                session, vehicle.CharacterId,
                ZoneVehicles.RemoveEffectTag(vehicle.CharacterId, tag));
        }
    }

    /// <summary>
    /// <c>sendRemoveEffectPacket</c> (<c>abilitiesmanager.ts:465-483</c>) — the s2c
    /// <c>Effect.RemoveEffect</c>, 54 bytes, built from the client's own packet with
    /// <c>unknownDword1</c> forced to 4 and <b>the two character ids swapped</b>:
    /// <code>
    /// targetCharacterData.characterId := packetData.targetCharacterId          (the VEHICLE)
    /// targetCharacterId              := packetData.targetCharacterData.characterId (the PLAYER)
    /// guid2                          := 0
    /// unknownVector1                 := [0,0,0,0]   (the reference leaves it commented out = default)
    /// </code>
    /// The swap is the reference's, verbatim, and it is not arbitrary: the c2s form names the
    /// player as the effect's owner and the car as its target, and the s2c form names the car as
    /// the thing the effect is being removed FROM.
    /// </summary>
    internal static byte[] RemoveEffectEcho(RemoveEffect packet, uint effectId1, uint effectId2)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(EffectsBase);
        w.WriteUInt8(RemoveEffectSub);

        // abilityEffectData
        w.WriteUInt32(4);                        // unknownDword1 — the reference's literal
        w.WriteUInt32(effectId1);
        w.WriteUInt32(effectId2);

        w.WriteUInt64(packet.TargetCharacterId); // targetCharacterData.characterId  <- swapped
        w.WriteUInt64(packet.SourceCharacterId); // targetCharacterId                <- swapped
        w.WriteUInt64(0);                        // guid2
        w.WriteVector4(0f, 0f, 0f, 0f);          // unknownVector1
        return w.ToArray();
    }
}
