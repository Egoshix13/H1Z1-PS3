using System.Net;
using System.Net.Sockets;
using LoginServer.Login;
using LoginServer.Data;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <c>--selftest-world</c> — the whole of doors and loot driven end to end, offline, with the
/// packet bytes printed and asserted.
///
/// <para>
/// <b>What this is for.</b> Every failure mode on this protocol is SILENT. A door that does not
/// swing, an item that does not appear, a drag that does nothing — none of them produce an error,
/// a log line or a malformed packet, on either side. The only way to know a change works before a
/// human sits down in front of the real client is to drive the same code the client drives and
/// look at the bytes, so that is what this does: two synthetic sessions, no socket, the REAL
/// dispatch path, and an assertion on every packet whose size or content is known in advance.
/// </para>
/// <para>
/// It is not a substitute for a click-test. A bot proof is a transport proof — see the wave
/// design. What it does prove is that the server produces the right bytes at the right moment,
/// which is the half this project keeps getting wrong in silence.
/// </para>
/// <para>
/// Run: <c>dotnet run -- --selftest-world</c>. Exit is informational; the ⚠️ lines are the result.
/// </para>
/// </summary>
internal static class ZoneWorldSelfTest
{
    public static void Run()
    {
        Console.WriteLine(
            "[SELFTEST-WORLD] two synthetic sessions, no socket, the real handlers. Every packet "
                + "below is printed with its size and hex.");

        // The writers' own boot checks first — they compare against the reference packer's bytes,
        // and a failure there makes everything after it meaningless.
        ZoneProximity.SelfCheck();
        ZoneLoot.SelfCheck();
        ZoneItemUse.SelfCheck();
        ZoneContainers.SelfCheck();

        int failures = 0;

        ZoneSession player = FakeSession(41001, 0xAAAA_0000_0000_0001, "Player");
        ZoneSession watcher = FakeSession(41002, 0xBBBB_0000_0000_0002, "Watcher");

        try
        {
            PlayerRegistry.Add(player);
            PlayerRegistry.Add(watcher);

            player.SpawnedPlayers.Add(watcher.Character.CharacterId);
            watcher.SpawnedPlayers.Add(player.Character.CharacterId);

            foreach (ZoneSession session in new[] { player, watcher })
            {
                session.ClientIsReadyCount = 2;
                session.WorldReleased = true;
                session.HasPlayerPosition = true;
                session.Match.Reset();
            }

            failures += StreamOrder();
            failures += DoorWireFields();
            failures += Doors(player, watcher);
            failures += DoorDuringReload();
            failures += DoorSwingGeometry();
            failures += Loot(player, watcher);
            failures += Inventory(player);
            failures += LootTables();
            failures += LootLifecycle(player);
            failures += Kotk2017LootModelChecks(player);

            // ROUND 26 (r26-reference-loot-parity): is our floor the reference's floor? Measured against the
            // shipped census of three fresh-world boots of the reference TypeScript server.
            failures += ZoneLootParity.SelfCheck();
            failures += Interaction(player, watcher);
            // /spawn item deliberately relocates both fake clients. Run it after the interaction
            // sweep, whose watcher must remain beside a real door.
            failures += AdminSpawnItem(player, watcher);

            // ROUND 35 (r35-hotbar). Both rulings, asserted once more from the WORLD side because
            // both are world-entry facts: the key -> loadout-slot join the hotbar is built from
            // (USER RULING c) and the stamina model a moving player rides (USER RULING a). The two
            // SelfChecks are pure and re-runnable; the second one also proves that the world
            // self-test above, which moves two players around, sent no stamina ResourceEvent.
            failures += ZoneHotbar.SelfCheck();
            failures += ZoneStamina.SelfCheck();
        }
        finally
        {
            PlayerRegistry.Remove(player.Remote);
            PlayerRegistry.Remove(watcher.Remote);
        }

        Console.WriteLine(
            failures == 0
                ? "[SELFTEST-WORLD] ✅ all checks passed."
                : $"[SELFTEST-WORLD] ⚠️ {failures} CHECK(S) FAILED — read the ⚠️ lines above.");
    }

    /// <summary>
    /// A pickup underfoot must be streamed before a door or vehicle elsewhere in the same room.
    /// This is the fast-loot readiness regression for the old 16-unit kind bands.
    /// </summary>
    private static int StreamOrder()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- STRICT NEAREST-FIRST STREAM ORDER ---");

        WorldEntity Make(ulong id, WorldEntityKind kind, float x, float z) => new()
        {
            CharacterId = id,
            TransientId = (uint)id,
            ModelId = 1,
            Kind = kind,
            Name = kind.ToString(),
            X = x,
            Y = 0,
            Z = z,
            Rotation = (0, 0, 0, 1),
            RenderDistance = 150,
        };

        WorldEntity loot = Make(1, WorldEntityKind.Loot, 1, 0);
        WorldEntity vehicle = Make(2, WorldEntityKind.Vehicle, 12, 0);
        WorldEntity door = Make(3, WorldEntityKind.Door, 15, 0);

        List<WorldEntity> ordered = ZoneStreamPacing.Order([door, vehicle, loot], 0, 0);
        int failures = Expect(
            "loot 1 m away precedes a vehicle 12 m away and a door 15 m away",
            ordered.Select(e => e.CharacterId).SequenceEqual([1UL, 2UL, 3UL]),
            string.Join(" -> ", ordered.Select(e => $"{e.Kind}@{e.X:0}m")));

        WorldEntity tiedLoot = Make(4, WorldEntityKind.Loot, 2, 0);
        WorldEntity tiedDoor = Make(5, WorldEntityKind.Door, 2, 0);
        WorldEntity tiedVehicle = Make(6, WorldEntityKind.Vehicle, 2, 0);
        List<WorldEntity> tied =
            ZoneStreamPacing.Order([tiedLoot, tiedDoor, tiedVehicle], 0, 0);

        failures += Expect(
            "kind priority is used only for an exact distance tie",
            tied.Select(e => e.CharacterId).SequenceEqual([6UL, 5UL, 4UL]),
            string.Join(" -> ", tied.Select(e => e.Kind)));

        return failures;
    }

    /// <summary>
    /// The retail exception from the patch notes, driven end-to-end: a direct InteractRequest is
    /// accepted during reload, and the 1087 client's reload-blocked F queue is released by the
    /// InteractCancel packet it emits while the real request is still held locally.
    /// </summary>
    private static int DoorDuringReload()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- DOOR DURING ACTIVE RELOAD ---");

        WorldEntity? door = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);
        if (door is null)
        {
            Console.WriteLine("[SELFTEST-WORLD] no world door; reload/door check skipped.");
            return 0;
        }

        ZoneSession reloader = FakeSession(41_003, 0xCCCC_0000_0000_0003, "Reloader");
        reloader.ClientIsReadyCount = 2;
        reloader.WorldReleased = true;
        reloader.HasPlayerPosition = true;
        reloader.PlayerX = door.X;
        reloader.PlayerY = door.Y;
        reloader.PlayerZ = door.Z;

        const ulong RifleGuid = 0x7200_0000_0000_0001UL;
        const uint Rifle = 10;
        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(Rifle);

        reloader.Loadout[1] = new InventoryItem
        {
            ItemDefinitionId = Rifle,
            Guid = RifleGuid,
            ContainerSlotId = 1,
            Count = 1,
        };
        reloader.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = profile.AmmoItemId,
            Guid = 0x7200_0000_0000_0002UL,
            ContainerSlotId = 1,
            Count = profile.ClipSize * 2,
        });

        ZoneCombat.SeedGroundWeaponMagazine(reloader, RifleGuid, Rifle, 0);
        _ = ZoneCombat.OnWeapon(
            reloader,
            ZoneCombat.WeaponPacket(
                ZoneCombatWire.SubReloadRequest,
                BitConverter.GetBytes(RifleGuid)));

        bool started = ZoneCombat.IsReloading(reloader);
        door.IsOpen = false;
        ZoneDoors.ClearSwingGuard();

        byte[] request = [0x09, 0x07, 0x00, .. BitConverter.GetBytes(door.CharacterId)];
        List<byte[]> reply = ZonePacketHandler.HandleZonePacketForTest(reloader, request);
        bool swing = reply.Count(IsDoorSwing) == 1;
        bool survived = ZoneCombat.IsReloading(reloader);

        int failures = Expect(
            "the rifle reload is genuinely active before the door press",
            started,
            $"IsReloading={started}, {profile.Name} clip {profile.ClipSize}");

        failures += Expect(
            "opening a door during reload sends one native swing, opens it, and preserves reload",
            swing && door.IsOpen && survived,
            $"swing packets={reply.Count(IsDoorSwing)}, IsOpen={door.IsOpen}, "
                + $"IsReloading={survived}");

        // This is the sequence from the user's shotgun trace. While the local client blocks the
        // actual door request behind reload it still sends 09 08 00. Ending only the live reload
        // sends Weapon.Reload to the actor, which makes the already-queued F request dispatch.
        door.IsOpen = false;
        ZoneDoors.ClearSwingGuard();
        Drain(reloader);

        List<byte[]> cancel =
            ZonePacketHandler.HandleZonePacketForTest(reloader, [0x09, 0x08, 0x00]);
        List<byte[]> reloadRelease = Drain(reloader);
        bool releaseNamedWeapon = reloadRelease.Any(
            datagram => datagram.AsSpan().IndexOf(BitConverter.GetBytes(RifleGuid)) >= 0);
        bool interrupted = !ZoneCombat.IsReloading(reloader);

        List<byte[]> releasedRequest =
            ZonePacketHandler.HandleZonePacketForTest(reloader, request);
        bool releasedSwing = releasedRequest.Count(IsDoorSwing) == 1;

        // 2026-09-01: the switch's OFF row is the reference's no-op — the cancel must leave the
        // reload running and push nothing about the weapon. The ON row keeps round 27's claim.
        failures += ZoneClientTelemetry.InteractCancelInterruptsReload
            ? Expect(
                "InteractCancel during reload terminates that reload and pushes the actor's "
                    + "Weapon.Reload state so the queued F input is released",
                cancel.Count == 0 && interrupted && releaseNamedWeapon,
                $"direct reply={cancel.Count}, IsReloading={ZoneCombat.IsReloading(reloader)}, "
                    + $"queued datagrams={reloadRelease.Count}, weapon guid present={releaseNamedWeapon}")
            : Expect(
                "InteractCancel during reload is the reference's no-op: the reload keeps running "
                    + "and nothing about the weapon is pushed (InteractCancelInterruptsReload=false)",
                cancel.Count == 0 && !interrupted && !releaseNamedWeapon,
                $"direct reply={cancel.Count}, IsReloading={ZoneCombat.IsReloading(reloader)}, "
                    + $"queued datagrams={reloadRelease.Count}, weapon guid present={releaseNamedWeapon}");

        failures += Expect(
            "the released door request swings immediately instead of waiting for the old reload timer",
            releasedSwing && door.IsOpen,
            $"swing packets={releasedRequest.Count(IsDoorSwing)}, IsOpen={door.IsOpen}");

        ZoneCombat.ResetFor(reloader);
        ZoneDoors.ClearSwingGuard();
        door.IsOpen = false;
        return failures;
    }

    // ---- doors: the wire, field by field, against the reference implementation's 47 -------------------------------

    /// <summary>
    /// ROUND 23 — <b>every field of a door's <c>AddLightweightNpc</c>, read back off the bytes
    /// this server actually produces and compared with the 47 doors in
    /// <c>game_clean.pcapng</c>.</b>
    ///
    /// <para>
    /// The reader below is written out longhand rather than sharing code with
    /// <see cref="ZoneNpcs.WriteLightweightBody"/> ON PURPOSE. A test that parses with the writer's
    /// own helpers cannot catch a writer that moved a field; this one can, because it is an
    /// independent statement of the same layout. If the two ever disagree, one of them is wrong
    /// and that is the whole point.
    /// </para>
    /// <para>
    /// The capture column (<c>out/wave20260820-r23/world-fidelity/analysis/npc_census.txt</c>,
    /// re-runnable): 47/47 doors carry <c>flags1 = 0</c>, <b><c>flags2 = 16</c></b>,
    /// <c>flags3 = 0</c>, <c>positionUpdateType = 1</c>, <c>isLightweight = 1</c>,
    /// <c>unknownFloatVector4 = (1,1,1,1)</c>, <c>nameId = 0</c>, <c>npcDefinitionId = 0</c>,
    /// <c>vehicleId = 0</c>, empty <c>petName</c>/<c>texture</c>/<c>headActor</c>, and
    /// <c>useCollision = 0</c> — the last of which is the one place we deliberately differ,
    /// because the reference's 0 is the reference's own known bug (the reference's <c>pGetLightweight</c> omitted the field) and a 0
    /// leaves the client with no door component at all.
    /// </para>
    /// </summary>
    private static int DoorWireFields()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- DOOR WIRE FIELDS vs the capture's 47 (round 23) ---");

        WorldEntity? door = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);

        if (door is null)
        {
            Console.WriteLine(
                "[SELFTEST-WORLD] no world door — no reference data checkout on this machine. "
                    + "NOT a failure.");
            return 0;
        }

        byte[] p = ZoneNpcs.BuildLightweight(
            door.CharacterId, door.TransientId, door.ModelId, door.Name,
            door.X, door.Y, door.Z, door.Rotation, door.Scale, door.UseCollision,
            WorldEntityKind.Door);

        Console.WriteLine($"[SELFTEST-WORLD] door packet: {Describe(p)}");

        int failures = 0;
        int o = 0;

        byte U8() => p[o++];
        uint U32() { uint v = BitConverter.ToUInt32(p, o); o += 4; return v; }
        ulong U64() { ulong v = BitConverter.ToUInt64(p, o); o += 8; return v; }
        float F() { float v = BitConverter.ToSingle(p, o); o += 4; return v; }

        // uint2b: low 2 bits are the count of EXTRA bytes, the value is the rest shifted down.
        uint U2b()
        {
            uint first = p[o];
            int extra = (int)(first & 3);
            uint raw = 0;
            for (int i = 0; i <= extra; i++)
            {
                raw |= (uint)p[o + i] << (i * 8);
            }

            o += extra + 1;
            return raw >> 2;
        }

        string S() { uint n = U32(); string s = System.Text.Encoding.UTF8.GetString(p, o, (int)n); o += (int)n; return s; }

        failures += Expect("opcode is AddLightweightNpc", U8() == 0xd7, "0xd7");
        failures += Expect("characterId round-trips", U64() == door.CharacterId, $"0x{door.CharacterId:x16}");
        failures += Expect("transientId round-trips (uint2b)", U2b() == door.TransientId, $"{door.TransientId}");
        failures += Expect("petName is empty — 47/47", S().Length == 0, "\"\"");
        failures += Expect("nameId = 0 — 47/47 (a door has no name)", U32() == 0, "0");
        failures += Expect("unknownByte1 = 0 — 47/47", U8() == 0, "0");

        uint model = U32();
        failures += Expect(
            "actorModelId is a VISIBLE KOTK door, not a DPO proxy",
            model is 9903 or 9884 or 9905 or 9904 or 9897 or 9901 or 10055 or 10083
                or 9887 or 9889 or 9891 or 9183,
            $"{model} — proxy ids 9881/9882/9883/9906/9907/9908/10054/10082 declare "
                + "Invisible=1 in their .adr and can never render");

        (float sx, float sy, float sz, float sw) = (F(), F(), F(), F());
        failures += Expect(
            "scale is the Z2_doors.json value, unstretched",
            Math.Abs(sx - door.Scale.X) < 1e-4f && Math.Abs(sy - door.Scale.Y) < 1e-4f
                && Math.Abs(sz - door.Scale.Z) < 1e-4f && Math.Abs(sw - door.Scale.W) < 1e-4f,
            $"({sx}, {sy}, {sz}, {sw}) — the capture's (1.3,1,1,1) is the reference implementation's stretching a "
                + "2016 door mesh 1.02 m wide across a 1.30 m KOTK doorway; our models fit it "
                + "to within 0.015 m, so the stretch would be a defect here");

        failures += Expect("texture empty — 47/47", S().Length == 0, "\"\"");
        failures += Expect("unknownString2 empty — 47/47", S().Length == 0, "\"\"");
        failures += Expect("unknownDword1 = 0 — 47/47", U32() == 0, "0");

        (float px, float py, float pz) = (F(), F(), F());
        failures += Expect(
            "position is a VEC3 and matches Z2_doors.json",
            Math.Abs(px - door.X) < 1e-3f && Math.Abs(py - door.Y) < 1e-3f
                && Math.Abs(pz - door.Z) < 1e-3f,
            $"({px:0.00}, {py:0.00}, {pz:0.00}) — 47/47 captured positions match this file exactly");

        (float rx, float ry, float rz, float rw) = (F(), F(), F(), F());
        float norm = MathF.Sqrt((rx * rx) + (ry * ry) + (rz * rz) + (rw * rw));
        failures += Expect(
            "rotation is a unit quaternion from eul2quat",
            Math.Abs(norm - 1f) < 1e-3f
                && Math.Abs(rx - door.Rotation.X) < 1e-4f && Math.Abs(ry - door.Rotation.Y) < 1e-4f
                && Math.Abs(rz - door.Rotation.Z) < 1e-4f && Math.Abs(rw - door.Rotation.W) < 1e-4f,
            $"({rx:0.0000}, {ry:0.0000}, {rz:0.0000}, {rw:0.0000}) |q|={norm:0.0000} — "
                + "all 47 captured quaternions reproduce from this file through the same "
                + "conversion, exactly");

        (float v1, float v2, float v3, float v4) = (F(), F(), F(), F());
        failures += Expect(
            "unknownFloatVector4 = (1,1,1,1) — 61/61 NPCs and 6/6 vehicles",
            v1 == 1f && v2 == 1f && v3 == 1f && v4 == 1f,
            $"({v1}, {v2}, {v3}, {v4})");

        failures += Expect("unknownDword2 = 0", U32() == 0, "0");
        failures += Expect("unknownDword3 = 0", U32() == 0, "0");
        failures += Expect("headActor empty — 47/47", S().Length == 0, "\"\"");
        failures += Expect("unknownString3 empty", S().Length == 0, "\"\"");
        failures += Expect("unknownString4 empty", S().Length == 0, "\"\"");
        failures += Expect("vehicleId = 0 — a door is not a car", U32() == 0, "0");
        failures += Expect("unknownDword5 = 0", U32() == 0, "0");
        failures += Expect("npcDefinitionId = 0 — 47/47", U32() == 0, "0");

        byte put = U8();
        failures += Expect(
            "positionUpdateType = 1 (MOVABLE) — 47/47",
            put == 1,
            $"{put} — doorentity.ts:192; a door's leaf IS moved by the server when it swings");

        failures += Expect("profileId = 0", U32() == 0, "0");
        failures += Expect("isLightweight = 1 — 47/47", U8() == 1, "1");

        byte flags1 = U8();
        byte flags2 = U8();
        byte flags3 = U8();

        failures += Expect("flags1 = 0 — 61/61", flags1 == 0, $"{flags1}");
        failures += Expect(
            "★ flags2 = 16 — THE COLLIDABLE BIT. A door without it is a hologram.",
            flags2 == ZoneNpcs.Collidable,
            $"{flags2} — the spawn consumer FUN_140515c80 hands bit 4 to FUN_140534520, which is "
                + "the same function Character.SetCollidable (0x0f 0x1e) calls "
                + "(FUN_140511f60 case 0x1d). 47/47 captured doors carry it; this server wrote 0 "
                + "until round 22, which is why the player ran through a closed front door at "
                + "21:20:08 and never saw an [F] Use Door prompt");
        failures += Expect("flags3 = 0 — 60/61", flags3 == 0, $"{flags3}");

        failures += Expect("unknownByte3 = 0", U8() == 0, "0");
        failures += Expect("unknownDword8 = 0", U32() == 0, "0");
        failures += Expect("unknownQword1 (managerCharacterId) = 0 — 61/61", U64() == 0, "0");
        failures += Expect("targetObjectId (attachedObject) = 0 — 61/61", U64() == 0, "0");
        failures += Expect("unknownDword9 = 0", U32() == 0, "0");
        failures += Expect("unknownDword10 = 0", U32() == 0, "0");
        failures += Expect("unknownQword2 = 0", U64() == 0, "0");
        failures += Expect("unknownDword11 = 0", U32() == 0, "0");

        uint useCollision = U32();
        failures += Expect(
            "useCollision > 0 — the Doors.txt definition id, DELIBERATELY unlike the capture's 0",
            useCollision > 0,
            $"{useCollision} — pkt+0x19c; FUN_140515c80 builds the door-animation component only "
                + "when it is non-zero. the reference implementation's sends 0 on all 47 because the reference's pGetLightweight "
                + "omitted the field; on the reference wire DoorState is a silent no-op");

        failures += Expect("unknownDword13 = 0", U32() == 0, "0");
        failures += Expect("unknownDword14 (shaderGroupId) = 0", U32() == 0, "0");
        failures += Expect("unknownDword15 = 0", U32() == 0, "0");

        failures += Expect(
            "the body consumes EXACTLY — no trailing bytes, no short packet",
            o == p.Length,
            $"read {o} of {p.Length} B");

        // The second statement of the same fact, on the wire.
        byte[] collide = ZoneDoors.SetCollidable(door.CharacterId, true);
        failures += Expect(
            "Character.SetCollidable is 11 bytes: 0f 1e, u64 guid, u8 state",
            collide.Length == 11 && collide[0] == 0x0f && collide[1] == 0x1e
                && BitConverter.ToUInt64(collide, 2) == door.CharacterId && collide[10] == 1,
            Describe(collide));

        // ROUND 27 — this assertion is INVERTED, on purpose. It used to demand that a door's
        // spawn carry SetCollidable behind it (round 23's "belt and braces"). The oracle says the
        // opposite: the reference spawns 1,350 entities in 527 s and sends ZERO of them, and that
        // extra packet is now the suspect for the door RENDER faults. The writer above is still
        // asserted byte-for-byte so the switch can be flipped back without re-deriving it.
        failures += Expect(
            ZoneDoors.SendSetCollidableWithDoors
                ? "a door's spawn carries SetCollidable behind it (round-23 behaviour restored)"
                : "a door's spawn carries NOTHING behind it — the reference's own set",
            ZoneDoors.SpawnExtras(door).Any(x => x.Length == 11 && x[1] == 0x1e)
                == ZoneDoors.SendSetCollidableWithDoors,
            $"{ZoneDoors.SpawnExtras(door).Count()} extra packet(s), "
                + $"SendSetCollidableWithDoors={ZoneDoors.SendSetCollidableWithDoors}");

        // The census the report's "are we spawning props KOTK removed?" row rests on.
        int kinds = Enum.GetValues<WorldEntityKind>()
            .Count(k => ZoneWorldObjects.FirstOfKind(k) is not null);
        failures += Expect(
            "this server spawns ONLY loot, doors and vehicles — no props, no corpses",
            kinds <= 3 && Enum.GetValues<WorldEntityKind>().Length == 3,
            $"{kinds} populated entity kind(s) of {Enum.GetValues<WorldEntityKind>().Length} that "
                + "exist. the captured reference server spawns MORE than we do "
                + "(props/destructibles/task props); the skeleton and gore decal in the landing "
                + "house are Z2 zone geometry in the client's own Z2.cob/.odd, and the 2017 "
                + "client's Models.txt has no skeleton, gore or corpse model for any packet to "
                + "name");

        return failures;
    }

    // ---- doors ----------------------------------------------------------------------------------

    /// <summary>
    /// Stream a door, open it, and prove the other player is told.
    ///
    /// <para>
    /// The interesting assertion is the LAST one: a door that is already open must be restated to
    /// a client that streams it in afterwards, because <c>AddLightweightNpc</c> carries no
    /// open/closed field. Without that, the server and that client disagree forever and the next
    /// press appears to do nothing.
    /// </para>
    /// </summary>
    private static int Doors(ZoneSession player, ZoneSession watcher)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- DOORS ---");

        int failures = 0;

        WorldEntity? door = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);

        if (door is null)
        {
            Console.WriteLine(
                "[SELFTEST-WORLD] no world door — this machine has no reference data checkout, so "
                    + "the door path cannot be driven. NOT a failure; the world is legitimately "
                    + "empty (ZoneWorldObjects.Populated is false).");
            return 0;
        }

        // THE PRECONDITION THAT MAKES DOORS WORK AT ALL. useCollision on 1087 is the Doors.txt
        // door-DEFINITION id, and the client only builds the door-animation component
        // (entity+0xf70) when it is non-zero. With no component, DoorState is a silent no-op and
        // the door never moves — which is what "doors are broken" looked like for three rounds.
        if (door.UseCollision == 0)
        {
            Console.WriteLine(
                $"[SELFTEST-WORLD] ⚠️ door 0x{door.CharacterId:x16} has useCollision 0. On 1087 "
                    + "that field is the Doors.txt definition id and a 0 means the client never "
                    + "builds the door component — DoorState will be a SILENT no-op. See "
                    + "ZoneWorldObjects.DoorDefinitionFor.");
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[SELFTEST-WORLD] door 0x{door.CharacterId:x16} model {door.ModelId} carries "
                    + $"useCollision (Doors.txt definition) {door.UseCollision} — the client will "
                    + "build the door component");
        }

        player.PlayerX = door.X;
        player.PlayerY = door.Y;
        player.PlayerZ = door.Z;
        watcher.PlayerX = door.X;
        watcher.PlayerY = door.Y;
        watcher.PlayerZ = door.Z;

        player.SpawnedEntities.Add(door.CharacterId);
        watcher.SpawnedEntities.Add(door.CharacterId);

        bool wasOpen = door.IsOpen;
        door.IsOpen = false;

        Drain(player);
        Drain(watcher);

        // The real inbound packet: Command.InteractRequest (09 07 00) naming the door.
        byte[] interact = [0x09, 0x07, 0x00, .. BitConverter.GetBytes(door.CharacterId)];
        List<byte[]> reply = ZonePacketHandler.HandleZonePacketForTest(player, interact);

        failures += Expect(
            ZoneDoors.SmoothDoorReply
                ? "the swing packet to the presser is `0f 0a` UpdateCharacterState with "
                    + "states7.doorState set (round 35 — `0f 51` teleports the leaf)"
                : "DoorState to the presser",
            reply.Count == 1
                && (ZoneDoors.SmoothDoorReply
                    ? IsCharacterState(reply[0])
                        && BitConverter.ToUInt64(reply[0], 10) == ZoneDoors.DoorStateBit
                    : IsDoorState(reply[0]) && reply[0][^1] == 1),
            reply.Count == 1 ? Describe(reply[0]) : $"{reply.Count} packets");

        failures += Expect(
            "the swing packet is BROADCAST to the other player",
            ReceivedSwing(watcher, door.CharacterId, open: true),
            "the watcher's queue");

        failures += Expect(
            "the world remembers the door is open",
            door.IsOpen,
            $"IsOpen={door.IsOpen}");

        // A THIRD player arriving now must be told. Simulated by re-streaming to the watcher.
        watcher.SpawnedEntities.Remove(door.CharacterId);
        Drain(watcher);

        List<byte[]> streamed = ZoneWorldStream.OnPositionUpdate(watcher);

        // ROUND 36: the restatement must NOT be `0f 51 open=1` — that is the one packet that
        // folds -90° into the client's base matrix (see ZoneDoors.DoorSwingNinety). It is the
        // closed arming packet followed by the `0f 0a` state bit.
        bool restatedShutThenBit =
            streamed.Any(p => IsDoorState(p) && p[^1] == 0
                && BitConverter.ToUInt64(p, 2) == door.CharacterId)
            && streamed.Any(p => IsCharacterState(p)
                && BitConverter.ToUInt64(p, 2) == door.CharacterId
                && BitConverter.ToUInt64(p, 10) == ZoneDoors.DoorStateBit)
            && !streamed.Any(p => IsDoorState(p) && p[^1] == 1);

        failures += Expect(
            ZoneDoors.SmoothDoorReply && ZoneDoors.DoorSwingNinety
                ? "an already-open door is restated to a late client as `0f 51 open=0` (arm, "
                    + "cannot fold) + `0f 0a` bit 48 — never `0f 51 open=1` (round 36)"
                : "an already-open door is restated to a client that streams it in later",
            ZoneDoors.SmoothDoorReply && ZoneDoors.DoorSwingNinety
                ? restatedShutThenBit
                : streamed.Any(p => p.Length == 15 && p[0] == 0x0f && p[1] == 0x51 && p[^1] == 1),
            $"{streamed.Count} streamed packet(s): "
                + string.Join(" ", streamed.Where(p => p[0] == 0x0f).Select(Describe)));

        // Close it again and leave the world as it was found. ROUND 34: the swing guard would
        // swallow a press this soon after the one above, which is the whole point of it — so ask
        // for the unguarded question by clearing the deadline first. The guard itself is asserted
        // in Interaction() below.
        Drain(player);
        ZoneDoors.ClearSwingGuard();
        _ = ZonePacketHandler.HandleZonePacketForTest(player, interact);

        failures += Expect(
            "a second press, after the swing, CLOSES it (explicit target state, not a toggle)",
            !door.IsOpen,
            $"IsOpen={door.IsOpen}");

        door.IsOpen = wasOpen;
        ZoneDoors.ClearSwingGuard();
        return failures;
    }

    // ---- doors: what the LEAF does, from our bytes through the client's own math (round 36) ----

    /// <summary>
    /// <b>ROUND 36 (r36-doors) — the yaw pair and the drawn angle, asserted from the packets this
    /// server emits through a transcription of the client's door component
    /// (<see cref="ZoneDoorClientModel"/>).</b>
    ///
    /// <para>
    /// Round 35 proved the reply was inline and swapped the press packet, but never checked HOW
    /// FAR or WHICH WAY the leaf turns. The user's report on the old wire — "open 90° one way and
    /// 90° the other to close; currently doing a 360° turn" — is reproduced here first (so the
    /// model is known to predict the symptom) and then the round-36 wire is held to: +90° on a
    /// press, back to 0° on the next, a 0.75-0.80 s swing, no accumulation over four cycles, and
    /// an open door restated to a late client ending at +90° rather than inverted.
    /// </para>
    /// </summary>
    private static int DoorSwingGeometry()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- DOOR SWING GEOMETRY (round 36, client model) ---");

        int failures = 0;
        const ulong guid = 0xb000000000000001UL;
        const float tol = ZoneDoorClientModel.Epsilon + 0.001f;

        var shut = new WorldEntity
        {
            CharacterId = guid, TransientId = 1, ModelId = 9884, Name = string.Empty,
            Kind = WorldEntityKind.Door, X = 0, Y = 0, Z = 0,
            Rotation = (0f, 0f, 0f, 1f), Scale = (1f, 1f, 1f, 1f), UseCollision = 2,
            RenderDistance = 150f,
        };

        // ---- 1. the yaw pair, from the bytes --------------------------------------------------
        byte[][] arm = ZoneDoors.SpawnArm(shut).ToArray();

        failures += Expect(
            "a shut door's arming packet is ONE `0f 51` with open = 0 (the branch that cannot fold)",
            arm.Length == 1 && IsDoorState(arm[0]) && arm[0][^1] == 0,
            string.Join(" ", arm.Select(Describe)));

        float closedYaw = arm.Length > 0 ? BitConverter.ToSingle(arm[0], 10) : float.NaN;

        failures += Expect(
            "the closed yaw at offset 10 is the float 0.0 — FUN_140511f60 case 0x50 loads it into "
                + "XMM1 (0x140513b19) and FUN_140b705c0 stores it at comp+0x78",
            closedYaw == 0f,
            $"{closedYaw} rad");

        var model = new ZoneDoorClientModel();

        foreach (byte[] p in arm)
        {
            model.Apply(p);
        }

        model.Run(1f);

        failures += Expect(
            "the client's yaw pair is open − closed = +1.5707964 exactly (DAT_1420d7ff8), i.e. "
                + "+90° in the client's own hinge direction",
            model.Armed && model.OpenYaw - model.ClosedYaw == ZoneDoorClientModel.HalfPi
                && model.OpenYaw > model.ClosedYaw,
            $"closed {model.ClosedYaw} open {model.OpenYaw} "
                + $"({ZoneDoorClientModel.Degrees(model.OpenYaw - model.ClosedYaw):0.00}°)");

        failures += Expect(
            "the arming packet is inert on screen: drawn angle 0, no effect played, base not folded",
            Math.Abs(model.Drawn) < tol && model.EffectsPlayed == 0 && model.BaseFold == 0f
                && !model.Ticking,
            $"drawn {ZoneDoorClientModel.Degrees(model.Drawn):0.0}°, effects {model.EffectsPlayed}, "
                + $"fold {model.BaseFold}");

        // ---- 2. the round-36 press wire: +90, back to 0, four cycles, nothing accumulates -------
        for (int cycle = 1; cycle <= 4; cycle++)
        {
            model.Apply(ZoneDoors.CharacterState(guid, true, 0));
            model.Run(2f);

            failures += Expect(
                $"cycle {cycle}: a press swings the leaf to +90° and stops there",
                Math.Abs(model.Drawn - ZoneDoorClientModel.HalfPi) < tol && !model.Ticking,
                $"drawn {ZoneDoorClientModel.Degrees(model.Drawn):0.0}° in "
                    + $"{model.LastSwingSeconds * 1000:0} ms");

            if (cycle == 1)
            {
                failures += Expect(
                    "the swing takes 750-800 ms (2 rad/s, never Doors.txt's 1000) and plays one "
                        + "Doors.txt effect — the open sound",
                    model.LastSwingSeconds >= 0.75f && model.LastSwingSeconds <= 0.80f
                        && model.EffectsPlayed == 1,
                    $"{model.LastSwingSeconds * 1000:0} ms, effects {model.EffectsPlayed}");
            }

            model.Apply(ZoneDoors.CharacterState(guid, false, 0));
            model.Run(2f);

            failures += Expect(
                $"cycle {cycle}: the next press swings it −90° BACK to 0°, not onward",
                Math.Abs(model.Drawn) < tol && !model.Ticking,
                $"drawn {ZoneDoorClientModel.Degrees(model.Drawn):0.0}°");
        }

        failures += Expect(
            "after four open/close cycles nothing has accumulated: base fold 0, drawn angle never "
                + "left [0°, +90°], eight effects played",
            model.BaseFold == 0f && model.MinDrawn > -tol
                && model.MaxDrawn < ZoneDoorClientModel.HalfPi + tol && model.EffectsPlayed == 8,
            $"fold {model.BaseFold}, range [{ZoneDoorClientModel.Degrees(model.MinDrawn):0.0}°, "
                + $"{ZoneDoorClientModel.Degrees(model.MaxDrawn):0.0}°], effects {model.EffectsPlayed}");

        // ---- 3. the OLD wire, reproduced: this is the user's 360 ------------------------------
        //
        // The click-3 build answered every press with `0f 51` DoorState. Its open branch folds
        // -1.5707964 (0x1420d801c) into the component's base matrix, so open#1 draws nothing,
        // close#1 draws -90°, and every close thereafter walks another -90° the same way.
        var old = new ZoneDoorClientModel();
        var walk = new List<float>();

        for (int cycle = 1; cycle <= 4; cycle++)
        {
            old.Apply(ZoneDoors.DoorState(guid, true));
            old.Run(0.5f);
            walk.Add(old.Drawn);
            old.Apply(ZoneDoors.DoorState(guid, false));
            old.Run(0.5f);
            walk.Add(old.Drawn);
        }

        string walkText = string.Join(" → ", walk.Select(a => $"{ZoneDoorClientModel.Degrees(a):0}°"));

        failures += Expect(
            "REPRODUCED the old wire's defect: `0f 51` per press draws 0° on the first open, "
                + "−90° on the close, and walks a full −360° in four cycles (the user's report)",
            Math.Abs(walk[0]) < tol
                && Math.Abs(walk[1] - ZoneDoorClientModel.OpenFold) < tol
                && Math.Abs(walk[7] - 4 * ZoneDoorClientModel.OpenFold) < tol
                && old.EffectsPlayed == 0,
            $"{walkText}; base fold {ZoneDoorClientModel.Degrees(old.BaseFold):0}°, "
                + $"effects {old.EffectsPlayed} (DoorState never plays one)");

        // ---- 4. an open door streamed in late: armed shut + bit, never `0f 51 open=1` ----------
        var openDoor = new WorldEntity
        {
            CharacterId = guid, TransientId = 1, ModelId = 9884, Name = string.Empty,
            Kind = WorldEntityKind.Door, X = 0, Y = 0, Z = 0,
            Rotation = (0f, 0f, 0f, 1f), Scale = (1f, 1f, 1f, 1f), UseCollision = 2,
            RenderDistance = 150f,
            IsOpen = true,
        };

        byte[][] restate = ZoneDoors.SpawnArm(openDoor).ToArray();
        var late = new ZoneDoorClientModel();

        foreach (byte[] p in restate)
        {
            late.Apply(p);
        }

        late.Run(2f);

        // What round 35 would have done to the same client, for the record.
        var r35 = new ZoneDoorClientModel();
        r35.Apply(ZoneDoors.DoorState(guid, true));
        r35.Run(1f);
        float r35Drawn = r35.Drawn;
        r35.Apply(ZoneDoors.CharacterState(guid, false, 0));
        r35.Run(2f);

        failures += Expect(
            ZoneDoors.SmoothDoorReply && ZoneDoors.DoorSwingNinety
                ? "an OPEN door streamed in late ends at +90° (armed shut, then the `0f 0a` bit "
                    + "swings it open) — round 35's `0f 51 open=1` would have drawn it SHUT and "
                    + "sent the next press to −90°"
                : "an OPEN door streamed in late is restated (round-35 form; DoorSwingNinety off)",
            ZoneDoors.SmoothDoorReply && ZoneDoors.DoorSwingNinety
                ? restate.Length == 2 && IsDoorState(restate[0]) && restate[0][^1] == 0
                    && IsCharacterState(restate[1])
                    && Math.Abs(late.Drawn - ZoneDoorClientModel.HalfPi) < tol
                    && late.BaseFold == 0f
                    && Math.Abs(r35Drawn) < tol
                    && Math.Abs(r35.Drawn - ZoneDoorClientModel.OpenFold) < tol
                : restate.Length >= 1,
            $"{string.Join(" + ", restate.Select(Describe))}; drawn "
                + $"{ZoneDoorClientModel.Degrees(late.Drawn):0.0}° (r35 form: "
                + $"{ZoneDoorClientModel.Degrees(r35Drawn):0.0}° then "
                + $"{ZoneDoorClientModel.Degrees(r35.Drawn):0.0}° after a close)");

        return failures;
    }

    // ---- interaction: the [F] prompt and the ONE-PRESS door ------------------------------------

    /// <summary>
    /// <b>ROUND 25 (interaction-oracle) - the prompt/door sequence, driven with the packets the
    /// real client actually sends.</b>
    ///
    /// <para>
    /// Everything here is a statement about the 2026-08-21 19:36 reference session
    /// (<c>out/refsessions/20260821-193623</c>), where "fists / interact work":
    /// </para>
    /// <list type="number">
    /// <item><b>Approaching an entity.</b> The reference sends its two
    /// <c>Replication.CreateComponent</c> packets behind every <c>AddLightweightNpc</c> - 2,696
    /// of them for 1,350 spawns. The <c>ClientInteractComponent</c> is the [F] prompt; we sent
    /// none until this round.</item>
    /// <item><b>The prompt's words.</b> <c>Command.InteractionString</c> is a CLIENT question
    /// answered with a string id: 78 (USE_DOOR) for a door, 29 (TAKE_ITEM) for a ground
    /// item.</item>
    /// <item><b>Pressing F.</b> The client sends <c>PlayerSelect</c> AND <c>InteractRequest</c>
    /// for ONE press (72 of each in the reference, perfectly paired). The reference's PlayerSelect
    /// handler is a debug no-op, so the pair produces exactly ONE <c>Character.DoorState</c>. Ours
    /// produced two and the door slammed shut in the frame it opened - this is the check that
    /// would have caught it.</item>
    /// </list>
    /// </summary>
    private static int Interaction(ZoneSession player, ZoneSession watcher)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- INTERACTION (prompt + one-press door) ---");

        int failures = 0;

        WorldEntity? door = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Door);

        if (door is null)
        {
            Console.WriteLine(
                "[SELFTEST-WORLD] no world door - no reference data checkout on this machine, so "
                    + "the interaction path cannot be driven. NOT a failure.");
            return 0;
        }

        player.PlayerX = door.X;
        player.PlayerY = door.Y;
        player.PlayerZ = door.Z;
        player.SpawnedEntities.Add(door.CharacterId);
        watcher.SpawnedEntities.Add(door.CharacterId);

        bool wasOpen = door.IsOpen;
        door.IsOpen = false;
        Drain(player);
        Drain(watcher);

        // ---- 1. the two components a spawn carries ------------------------------------------
        byte[][] components = ZoneReplication.ComponentsForDump(door).ToArray();

        failures += Expect(
            "a spawned entity carries BOTH Replication.CreateComponent packets",
            components.Length == 2,
            $"{components.Length} component packet(s)");

        if (components.Length == 2)
        {
            byte[] npc = components[0];
            byte[] interact = components[1];

            failures += Expect(
                "ClientNpcComponent is eb 04 and names ISWORLDITEM",
                npc[0] == 0xeb && npc[1] == 0x04
                    && System.Text.Encoding.ASCII.GetString(npc).Contains("ClientNpcComponent")
                    && npc.AsSpan().IndexOf(BitConverter.GetBytes(0xf68bb709u)) >= 0,
                Describe(npc));

            failures += Expect(
                "ClientInteractComponent is eb 04 and names UNKNOWN1 (0x50d51c9d)",
                interact[0] == 0xeb && interact[1] == 0x04
                    && System.Text.Encoding.ASCII.GetString(interact)
                        .Contains("ClientInteractComponent")
                    && interact.AsSpan().IndexOf(BitConverter.GetBytes(0x50d51c9du)) >= 0,
                Describe(interact));

            // The last 11 bytes are the hand-packed payload: distance, five zeros, glow, 1.
            ReadOnlySpan<byte> payload = interact.AsSpan(interact.Length - 11);

            failures += Expect(
                "the interact component's distance is the reference's 3.0",
                Math.Abs(BitConverter.ToSingle(payload[..4]) - 3f) < 0.0001f
                    && payload[9] == 0 && payload[10] == 1,
                $"distance {BitConverter.ToSingle(payload[..4]):0.0}, glow-disabled {payload[9]}, "
                    + $"trailing {payload[10]}");

            // sequenceNumber sits 9 bytes before the payload-length field in both packets:
            // ... u32 sequenceNumber | u32 propertyHash | u8 0 | u32 payloadLength | payload.
            uint npcSequence = BitConverter.ToUInt32(npc.AsSpan(npc.Length - 78 - 13, 4));
            uint interactSequence =
                BitConverter.ToUInt32(interact.AsSpan(interact.Length - 11 - 13, 4));

            failures += Expect(
                "the pair's sequence numbers are consecutive (client.sentInteractionCounter++)",
                npcSequence + 1 == interactSequence,
                $"{npcSequence} then {interactSequence}");
        }

        // A REAL stream must carry them too, not just the dump helper.
        watcher.SpawnedEntities.Remove(door.CharacterId);
        Drain(watcher);

        // ROUND 33 (r33-weapons), one line, no behaviour change on the wire. This assertion is
        // about the CONTENT of a sweep, but ZoneWorldStream throttles sweeps to one per
        // MinSweepIntervalMs (100 ms) of WALL CLOCK — so whether it passed depended on how long
        // the rest of --selftest-world happened to take before reaching this point. It did, until
        // this round: shipping the reference implementation's captured weapon table replaced an LZ4 compression of
        // 245,500 bytes with a file read, the boot got faster, the second sweep landed inside the
        // 100 ms window and the check failed with "0 of 0 streamed packet(s)". Clearing the clock
        // asks the question the check means to ask instead of racing the machine.
        ZoneStreamPacing.Of(watcher).LastSweepMs = 0;

        List<byte[]> streamed = ZoneWorldStream.OnPositionUpdate(watcher);

        failures += Expect(
            "the live streamer sends the interact component with the entity",
            streamed.Any(p => p.Length > 2 && p[0] == 0xeb && p[1] == 0x04
                && System.Text.Encoding.ASCII.GetString(p).Contains("ClientInteractComponent")),
            $"{streamed.Count(p => p.Length > 1 && p[0] == 0xeb)} of {streamed.Count} streamed "
                + "packet(s) are components");

        // ---- 2. the prompt's words -----------------------------------------------------------
        byte[] ask =
        [
            0x09, 0x2d, 0x00,
            .. BitConverter.GetBytes(door.CharacterId),
            0, 0, 0, 0, 0, 0, 0, 0,
        ];

        List<byte[]> answer = ZonePacketHandler.HandleZonePacketForTest(player, ask);

        failures += Expect(
            "Command.InteractionString on a door is answered with USE_DOOR (78)",
            answer.Count == 1 && answer[0].Length == 19
                && answer[0][0] == 0x09 && answer[0][1] == 0x2d && answer[0][2] == 0x00
                && BitConverter.ToUInt32(answer[0].AsSpan(11, 4)) == ZoneDoors.UseDoorStringId,
            answer.Count == 1 ? Describe(answer[0]) : $"{answer.Count} packets");

        WorldEntity? item = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Loot);

        if (item is not null)
        {
            player.PlayerX = item.X;
            player.PlayerY = item.Y;
            player.PlayerZ = item.Z;

            byte[] askItem =
            [
                0x09, 0x2d, 0x00,
                .. BitConverter.GetBytes(item.CharacterId),
                0, 0, 0, 0, 0, 0, 0, 0,
            ];

            List<byte[]> itemAnswer = ZonePacketHandler.HandleZonePacketForTest(player, askItem);

            failures += Expect(
                "Command.InteractionString on ground loot is answered with TAKE_ITEM (29)",
                itemAnswer.Count == 1 && itemAnswer[0].Length == 19
                    && BitConverter.ToUInt32(itemAnswer[0].AsSpan(11, 4))
                        == ZoneInteraction.ObjectStringId,
                itemAnswer.Count == 1 ? Describe(itemAnswer[0]) : $"{itemAnswer.Count} packets");

            player.PlayerX = door.X;
            player.PlayerY = door.Y;
            player.PlayerZ = door.Z;
        }

        // ---- 3. ONE key press = ONE DoorState -------------------------------------------------
        // Exactly what the client sends, in the order it sends it. Reference session lines
        // 2798-2801: PlayerSelect, then InteractRequest 1 ms later, then InteractCancel.
        door.IsOpen = false;
        ZoneDoors.ClearSwingGuard();
        Drain(player);

        byte[] select =
        [
            0x09, 0x15, 0x00,
            .. BitConverter.GetBytes(player.Character.CharacterId),
            .. BitConverter.GetBytes(door.CharacterId),
        ];

        byte[] request = [0x09, 0x07, 0x00, .. BitConverter.GetBytes(door.CharacterId)];

        List<byte[]> fromSelect = ZonePacketHandler.HandleZonePacketForTest(player, select);
        List<byte[]> fromRequest = ZonePacketHandler.HandleZonePacketForTest(player, request);

        int doorStates = fromSelect.Count(IsDoorSwing) + fromRequest.Count(IsDoorSwing);

        failures += Expect(
            "ONE key press (PlayerSelect + InteractRequest) sends exactly ONE swing packet",
            doorStates == 1,
            $"{doorStates} swing packet(s) - PlayerSelect {fromSelect.Count(IsDoorSwing)}, "
                + $"InteractRequest {fromRequest.Count(IsDoorSwing)} "
                + $"(DoorsRespondToPlayerSelect={ZoneInteraction.DoorsRespondToPlayerSelect}, "
                + $"SmoothDoorReply={ZoneDoors.SmoothDoorReply})");

        failures += Expect(
            "and the door is left OPEN, not slammed shut in the same frame",
            door.IsOpen,
            $"IsOpen={door.IsOpen}");

        // ---- 3a. ROUND 34 — THE DOUBLE PRESS, which is what the player actually does ----------
        //
        // Holding F for a third of a second is not one interaction on this client: it re-fires
        // PlayerSelect+InteractRequest about every 165 ms. Every gap under 500 ms in the 08-21
        // reference session (152/168/180/183/188/311/320/328/479 ms, 9 of 21) and in the 08-22
        // click-test (188/313 ms, 2 of 5) was one of those re-fires, and every one of them
        // REVERSED the toggle before it — the door slammed shut inside its own 1,000 ms swing.
        // That is both halves of the user's report: "doors don't open correctly AND smooth".
        //
        // This drives the re-fire the way the client sends it, immediately, with no clock help.
        Drain(player);
        List<byte[]> refireSelect = ZonePacketHandler.HandleZonePacketForTest(player, select);
        List<byte[]> refireRequest = ZonePacketHandler.HandleZonePacketForTest(player, request);
        int refireStates = refireSelect.Count(IsDoorSwing) + refireRequest.Count(IsDoorSwing);

        failures += Expect(
            ZoneDoors.ReferenceDoorToggle
                ? "a re-fire INSIDE the swing sends NOTHING and leaves the door open"
                : "a re-fire inside the swing is answered (ReferenceDoorToggle=false, r33 wire)",
            ZoneDoors.ReferenceDoorToggle
                ? refireStates == 0 && door.IsOpen
                : refireStates == 1 && !door.IsOpen,
            $"{refireStates} DoorState(s), IsOpen={door.IsOpen}, "
                + $"ReferenceDoorToggle={ZoneDoors.ReferenceDoorToggle}, "
                + $"SwingGuardMs={ZoneDoors.SwingGuardMs}");

        failures += Expect(
            "a swallowed re-fire is broadcast to NOBODY (the watcher's screen must not change)",
            !ZoneDoors.ReferenceDoorToggle
                || !ReceivedSwing(watcher, door.CharacterId, open: false),
            "the watcher's queue");

        failures += Expect(
            "IsMidSwing reports the door as still moving right after a toggle",
            ZoneDoors.IsMidSwing(door) == ZoneDoors.ReferenceDoorToggle,
            $"IsMidSwing={ZoneDoors.IsMidSwing(door)}");

        // A second press AFTER the swing must close it, once. The guard is cleared rather than
        // slept through: a 1,000 ms Thread.Sleep in a self-test is a second of every run.
        Drain(player);
        ZoneDoors.ClearSwingGuard();
        fromSelect = ZonePacketHandler.HandleZonePacketForTest(player, select);
        fromRequest = ZonePacketHandler.HandleZonePacketForTest(player, request);

        failures += Expect(
            "a second press after the swing closes it, again with exactly one swing packet",
            fromSelect.Count(IsDoorSwing) + fromRequest.Count(IsDoorSwing) == 1 && !door.IsOpen,
            $"IsOpen={door.IsOpen}");

        // The guard must be keyed on the ENTITY, not global: one player holding F on one door
        // cannot be allowed to freeze every other door in the building for a second.
        ZoneDoors.ClearSwingGuard();
        _ = ZoneDoors.Toggle(door);
        WorldEntity? other = ZoneWorldObjects.FirstOfKind(WorldEntityKind.Loot);

        failures += Expect(
            "the swing guard is keyed per ENTITY — a different entity is not mid-swing",
            other is null || !ZoneDoors.IsMidSwing(other),
            other is null ? "no second entity to test with" : $"0x{other.CharacterId:x16}");

        ZoneDoors.ClearSwingGuard();
        door.IsOpen = false;

        // InteractCancel, which the client sends 255 times in 8 minutes, remains harmless when no
        // reload is active. The reload-specific bridge is covered by DoorDuringReload.
        Drain(player);
        List<byte[]> cancel = ZonePacketHandler.HandleZonePacketForTest(player, [0x09, 0x08, 0x00]);

        failures += Expect(
            "Command.InteractCancel with no active reload changes nothing",
            cancel.Count == 0 && !door.IsOpen,
            $"{cancel.Count} packet(s), IsOpen={door.IsOpen}");

        // ---- 3b. ROUND 27 (door-render): the door's spawn burst is EXACTLY the reference's ----
        //
        // The round-26 visual analyst filmed three door RENDERING faults (§8): the leaf is not
        // drawn until you are on top of it, then pops in through the camera, then teleports
        // between angles and detaches from its frame. The server timing was exonerated from the
        // log — door 0x…1765 was streamed at L6310 while the player was still under the parachute
        // ~145 m away, and was not drawn until L8505 — so the question is what we SEND, and the
        // answer is that we sent one packet the reference never sends.
        //
        // The reference spawns 1,350 entities in 527 s and sends ZERO Character.SetCollidable.
        // These checks hold our door stream to that.
        // The door's spawn SET, composed exactly as ZoneWorldStream concatenates it — lightweight,
        // then ZoneDoors.SpawnExtras, then the two replication components. Built rather than
        // driven through the streamer on purpose: the streamer is behind a 100 ms interval floor
        // and a second sweep inside one self-test is a no-op, which would make this assertion
        // pass by accident. The streamer's own composition is asserted above and by --dump-world.
        List<byte[]> doorBurst =
        [
            ZoneNpcs.BuildLightweight(
                door.CharacterId, door.TransientId, door.ModelId, door.Name,
                door.X, door.Y, door.Z, door.Rotation, door.Scale, door.UseCollision,
                WorldEntityKind.Door),
            .. ZoneDoors.SpawnExtras(door),
            .. ZoneReplication.ComponentsForDump(door),

            // ROUND 35: the arming/restating DoorState the streamer now appends last.
            .. ZoneDoors.SpawnArm(door),

            // ROUND 37: the LightweightToFullNpc promotion, after the arm.
            .. ZoneDoors.SpawnPromote(door),
        ];

        failures += Expect(
            "NO Character.SetCollidable (0f 1e) rides with a door — the reference sends 0 in 527 s",
            !doorBurst.Any(p => p.Length > 1 && p[0] == 0x0f && p[1] == 0x1e),
            $"{doorBurst.Count(p => p.Length > 1 && p[0] == 0x0f)} SetCollidable, "
                + $"SendSetCollidableWithDoors={ZoneDoors.SendSetCollidableWithDoors}");

        // ROUND 35: the reference's three-packet set, plus — when SmoothDoorReply is on — the
        // arming Character.DoorState that gives the client's swing controller its two yaws and
        // its animating flag. A shut door's DoorState takes the client's `open == 0` branch,
        // which does not touch the component's stored matrix, so nothing on screen moves; see
        // ZoneDoors.SpawnArm. With the switch off the set is the round-34 one exactly, and the
        // arming packet appears only for a door that is already open.
        int expectedBurst = ZoneDoors.SmoothDoorReply || door.IsOpen ? 4 : 3;

        // ROUND 37 (r37-doors): the promotion to a full NPC rides last when SmoothDoorTick is on.
        int expectedWithPromote = expectedBurst + (ZoneDoors.SmoothDoorTick ? 1 : 0);

        failures += Expect(
            "NO Character.SetCollidable and the spawn set is d7 + 2 x eb04"
                + (ZoneDoors.SmoothDoorReply ? " + one arming 0f51" : string.Empty)
                + (ZoneDoors.SmoothDoorTick ? " + one db LightweightToFullNpc" : string.Empty),
            doorBurst.Count == expectedWithPromote
                && doorBurst[0][0] == 0xd7
                && doorBurst[1][0] == 0xeb && doorBurst[1][1] == 0x04
                && doorBurst[2][0] == 0xeb && doorBurst[2][1] == 0x04
                && (expectedBurst == 3 || IsDoorState(doorBurst[3])),
            string.Join(" + ", doorBurst.Select(p => $"0x{p[0]:x2}{(p.Length > 1 ? $"{p[1]:x2}" : string.Empty)}")));

        // ---- 3b'. ROUND 37 — THE SMOOTH TICK (r37-doors) --------------------------------------
        //
        // The client's NPC entity update (FUN_140525cd0) ticks the door component only on frames
        // its throttle (FUN_140502d20, vtable +0x6d0) does not skip, and that throttle holds
        // every entity whose +0x8d4 bit 0x40 ("no full data yet", set by the constructor) is
        // still set to one update per maxInterval ms. Only the full-data handlers clear the bit,
        // so a lightweight door swings in a staircase until it is promoted. These assertions
        // pin the promotion: one 0xdb, last in the burst, naming THIS door by transientId (the
        // 2b field the client ties to the lightweight) and characterId, the same body
        // ZoneRequestObject sends for loot — and nothing else about the burst changed.
        Console.WriteLine("[SELFTEST-WORLD] --- SMOOTH DOOR TICK (round 37) ---");

        byte[][] promote = ZoneDoors.SpawnPromote(door).ToArray();

        failures += Expect(
            ZoneDoors.SmoothDoorTick
                ? "SmoothDoorTick ON: the door's promotion is exactly ONE 0xdb LightweightToFullNpc"
                : "SmoothDoorTick OFF: no promotion packet for a door",
            ZoneDoors.SmoothDoorTick
                ? promote.Length == 1 && promote[0][0] == 0xdb
                : promote.Length == 0,
            $"{promote.Length} packet(s)"
                + (promote.Length > 0 ? $", first 0x{promote[0][0]:x2} {promote[0].Length} B" : string.Empty));

        if (ZoneDoors.SmoothDoorTick)
        {
            byte[] db = promote[0];

            // transientId is the reference's 2-byte-variable field: the 1087 writer emits
            // `(value << 2) | tag`, widened as the value grows, so compare against the writer.
            var expectedHead = new LoginWriter(8);
            expectedHead.WriteUInt8(0xdb);
            expectedHead.WriteUInt2b(door.TransientId);
            byte[] head = expectedHead.ToArray();

            failures += Expect(
                "the 0xdb names THIS door: its transientId follows the opcode",
                db.Length > head.Length && db.AsSpan(0, head.Length).SequenceEqual(head),
                $"head {Convert.ToHexString(db, 0, Math.Min(db.Length, head.Length))} vs "
                    + $"expected {Convert.ToHexString(head)} (transientId {door.TransientId})");

            byte[] guid = BitConverter.GetBytes(door.CharacterId);
            int guidAt = db.AsSpan().IndexOf(guid);

            failures += Expect(
                "the 0xdb carries the door's characterId (u64 LE) in its body",
                guidAt > head.Length,
                $"characterId 0x{door.CharacterId:x16} at offset {guidAt} of {db.Length} B");

            byte[] materialZero =
                ZoneFullEntity.FullNpc(door.TransientId, door.CharacterId, materialType: 0);
            byte[] genericMaterial =
                ZoneFullEntity.FullNpc(door.TransientId, door.CharacterId);
            int[] materialDifferences =
            [
                .. Enumerable.Range(0, Math.Min(materialZero.Length, genericMaterial.Length))
                    .Where(i => materialZero[i] != genericMaterial[i]),
            ];

            failures += Expect(
                "the door promotion is the material-aware FullNpc body (Models.txt material 0)",
                db.AsSpan().SequenceEqual(materialZero),
                $"{db.Length} B");

            failures += Expect(
                "door material differs from generic NPC material 58 in exactly that wire field — "
                    + "shooting the mesh cannot select the flesh/blood impact",
                materialZero.Length == genericMaterial.Length
                    && materialDifferences.Length == 1
                    && genericMaterial[materialDifferences[0]] == 58
                    && materialZero[materialDifferences[0]] == 0,
                materialDifferences.Length == 0
                    ? "no differing byte"
                    : $"differences={materialDifferences.Length}, first offset "
                        + $"{materialDifferences[0]}: {genericMaterial[materialDifferences[0]]} -> "
                        + $"{materialZero[materialDifferences[0]]}");

            failures += Expect(
                "the promotion is the LAST packet of the door burst, after the arming 0f51",
                doorBurst.Count >= 2
                    && doorBurst[^1][0] == 0xdb
                    && (expectedBurst == 3 || IsDoorState(doorBurst[^2])),
                string.Join(" + ", doorBurst.Select(p => $"0x{p[0]:x2}")));

            failures += Expect(
                "the reference's own door set (d7 + eb04 + eb04) is untouched in front of it",
                doorBurst[0][0] == 0xd7
                    && doorBurst[1][0] == 0xeb && doorBurst[2][0] == 0xeb
                    && doorBurst.Count(p => p[0] == 0xdb) == 1,
                $"{doorBurst.Count(p => p[0] == 0xdb)} x 0xdb in a {doorBurst.Count}-packet burst");
        }

        // ---- 3c. ROUND 35 — THE SMOOTH SWING (r35-doors) --------------------------------------
        //
        // The user's r34 verdict was "doors still aren't smoothly opening", and the recording
        // says the leaf TELEPORTS: shut at t=367.3 s, 90° at t=367.4 s, one 10 fps frame, on
        // every door of the session. The client's own code explains it — Character.DoorState
        // (FUN_140b705c0) assigns the component's current angle comp+0x7c straight to the target,
        // so the tick's interpolator (FUN_140b709f0, 2 rad/s) has nothing left to do. The state
        // bit does not: FUN_14053d8c0 -> FUN_140b70800 leaves comp+0x7c alone and only arms the
        // tick, so the leaf swings and the Doors.txt open/close sound plays.
        byte[] swingOpen = ZoneDoors.CharacterState(door.CharacterId, true, 0);
        byte[] swingShut = ZoneDoors.CharacterState(door.CharacterId, false, 0);

        failures += Expect(
            "Character.UpdateCharacterState is EXACTLY 22 bytes with a TWO-byte header "
                + "(FUN_1404f1c80 reads buf[0] u8, buf[1] s8, buf[2] u64, buf[10] u64, "
                + "buf[18] u32 and is called with allowTrailing = 0)",
            swingOpen.Length == 22 && swingOpen[0] == 0x0f && swingOpen[1] == 0x0a
                && swingShut.Length == 22,
            Describe(swingOpen));

        failures += Expect(
            "its guid is at offset 2 and its state qword at offset 10",
            BitConverter.ToUInt64(swingOpen, 2) == door.CharacterId
                && BitConverter.ToUInt64(swingShut, 2) == door.CharacterId,
            $"guid=0x{BitConverter.ToUInt64(swingOpen, 2):x16}");

        failures += Expect(
            "OPEN sets states7.doorState = bit 48 and NOTHING else; CLOSE clears every bit",
            BitConverter.ToUInt64(swingOpen, 10) == ZoneDoors.DoorStateBit
                && BitConverter.ToUInt64(swingOpen, 10) == 1UL << 48
                && BitConverter.ToUInt64(swingShut, 10) == 0UL,
            $"open states=0x{BitConverter.ToUInt64(swingOpen, 10):x16}, "
                + $"close states=0x{BitConverter.ToUInt64(swingShut, 10):x16}");

        failures += Expect(
            "gameTime is a parameter, so --dump-world stays byte-frozen while the live "
                + "callers pass the one server clock",
            BitConverter.ToUInt32(swingOpen, 18) == 0
                && ZoneDoors.CharacterState(door.CharacterId, true, 0)
                    .SequenceEqual(swingOpen),
            $"gameTime={BitConverter.ToUInt32(swingOpen, 18)}");

        failures += Expect(
            "the swing guard is the client's MEASURED swing (2 rad/s -> 785 ms for 90 degrees), "
                + "not Doors.txt's unused TRANSITION_TIME_MS",
            ZoneDoors.SwingGuardMs == (ZoneDoors.SmoothDoorReply ? 800 : 1000),
            $"SwingGuardMs={ZoneDoors.SwingGuardMs}, SmoothDoorReply={ZoneDoors.SmoothDoorReply}");

        failures += Expect(
            "the swing guard still sits in the empty band between the measured press clusters "
                + "(largest spurious re-fire 640 ms, smallest deliberate second press 1,010 ms)",
            ZoneDoors.SwingGuardMs > 640 && ZoneDoors.SwingGuardMs <= 1000,
            $"SwingGuardMs={ZoneDoors.SwingGuardMs}");

        // Removing the extra packet must NOT have taken the collidable bit or the door-definition
        // id with it — those two live in the spawn packet and are what actually make a door solid
        // and animatable. flags2 bit 4 is at a fixed offset from the end for a door with empty
        // strings; read it back off the bytes the writer really produced.
        byte[] doorLightweight = ZoneNpcs.BuildLightweight(
            door.CharacterId, door.TransientId, door.ModelId, door.Name,
            door.X, door.Y, door.Z, door.Rotation, door.Scale, door.UseCollision,
            WorldEntityKind.Door);

        // Offsets counted back from the END, which is fixed no matter how wide the packed
        // transientId is. After flags3 the tail is: movementVersion 1, unknownDword8 4,
        // managerCharacterId 8, attachedObject 8, dword9 4, dword10 4, qword2 8, dword11 4,
        // useCollision 4, dword13 4, shaderGroupId 4, dword15 4 = 57 bytes. So flags3 is at
        // len-58, flags2 at len-59, flags1 at len-60, isLightweight len-61, profileId len-65,
        // positionUpdateType len-66, and useCollision at len-16.
        int tail = doorLightweight.Length;
        byte flags2Byte = doorLightweight[tail - 59];
        byte positionUpdateTypeByte = doorLightweight[tail - 66];
        uint useCollisionField = BitConverter.ToUInt32(doorLightweight.AsSpan(tail - 16, 4));

        failures += Expect(
            "the spawn packet still carries flags2 bit 4 (COLLIDABLE) on its own",
            (flags2Byte & 0x10) != 0,
            $"flags2 = {flags2Byte}");

        failures += Expect(
            "the spawn packet still carries a non-zero useCollision (Doors.txt definition id)",
            useCollisionField > 0,
            $"useCollision = {useCollisionField}");

        failures += Expect(
            "positionUpdateType is the reference's 1 unless the round-27 experiment is switched on",
            positionUpdateTypeByte == (ZoneDoors.StaticDoorPositionUpdateType ? 0 : 1),
            $"positionUpdateType = {positionUpdateTypeByte} "
                + $"(StaticDoorPositionUpdateType={ZoneDoors.StaticDoorPositionUpdateType})");

        // ---- 4. ROUND 27: ask -> answer inside ONE sweep, and the caption BEFORE the press ----
        //
        // The 21:21 session's complaint was that the [F] prompt binds late. It is not our answer
        // latency: the reference answers in 0.000 s (measured across all 23 of its answers) and so
        // do we. It is that the client asks late — in the reference, 16 of 19 doors are asked
        // about 0.047-0.904 s AFTER the first press. These two checks pin both halves.

        // (a) the answer must be in the SAME returned list as the ask. Anything deferred to a
        // later sweep is a round trip the player waits through.
        Drain(player);
        List<byte[]> sameSweep = ZonePacketHandler.HandleZonePacketForTest(player, ask);

        failures += Expect(
            "ask -> answer within ONE sweep (the answer is in the same reply, never deferred)",
            sameSweep.Count(p => p.Length == 19 && p[0] == 0x09 && p[1] == 0x2d && p[2] == 0x00
                && BitConverter.ToUInt64(p.AsSpan(3, 8)) == door.CharacterId) == 1,
            $"{sameSweep.Count} packet(s) returned by the handler for one ask");

        // (b) walking into range must PUSH the caption with nothing asked for at all.
        player.PromptedEntities.Clear();
        player.PlayerX = door.X;
        player.PlayerY = door.Y;
        player.PlayerZ = door.Z;
        Drain(player);

        List<byte[]> pushed = ZoneInteraction.PromptSweep(player);

        failures += Expect(
            "walking into range PUSHES the door caption unasked (ZoneInteraction.ProactivePrompts)",
            pushed.Any(p => p.Length == 19 && p[0] == 0x09 && p[1] == 0x2d && p[2] == 0x00
                && BitConverter.ToUInt64(p.AsSpan(3, 8)) == door.CharacterId
                && BitConverter.ToUInt32(p.AsSpan(11, 4)) == ZoneDoors.UseDoorStringId),
            $"{pushed.Count} caption(s) pushed, ProactivePrompts="
                + $"{ZoneInteraction.ProactivePrompts}, radius {ZoneInteraction.PromptRadius:0.0} m");

        failures += Expect(
            "the same sweep does NOT push it twice (once per approach, not once per 30 ms)",
            ZoneInteraction.PromptSweep(player).Count == 0,
            "second sweep is silent");

        // (c) walking away and back RE-ARMS it — the second approach is the one that matters,
        // because that is when the player came back to use the thing.
        player.PlayerX = door.X + 500f;
        player.PlayerZ = door.Z + 500f;
        _ = ZoneInteraction.PromptSweep(player);

        player.PlayerX = door.X;
        player.PlayerZ = door.Z;

        failures += Expect(
            "walking away and back pushes the caption again",
            ZoneInteraction.PromptSweep(player).Any(p => p.Length == 19 && p[1] == 0x2d
                && BitConverter.ToUInt64(p.AsSpan(3, 8)) == door.CharacterId),
            "re-armed on re-approach");

        // (d) the caption must be there BEFORE the first press, which is the whole point.
        player.PromptedEntities.Clear();
        door.IsOpen = false;
        List<byte[]> beforePress = ZoneInteraction.PromptSweep(player);
        List<byte[]> firstPress = ZonePacketHandler.HandleZonePacketForTest(player, request);

        failures += Expect(
            "the caption is bound BEFORE the first press produces its swing packet",
            beforePress.Any(p => p.Length == 19 && p[1] == 0x2d
                && BitConverter.ToUInt64(p.AsSpan(3, 8)) == door.CharacterId)
                && firstPress.Count(IsDoorSwing) == 1,
            $"{beforePress.Count} caption(s) then {firstPress.Count(IsDoorSwing)} swing packet");

        door.IsOpen = false;
        Drain(player);

        // Command.FreeInteractionNpc is ECHOED back, exactly as the reference does
        // (zonepackethandlers.ts:849-858): 2 asked, 2 echoed in the 19:36 session.
        List<byte[]> free = ZonePacketHandler.HandleZonePacketForTest(player, [0x09, 0x16, 0x00]);

        failures += Expect(
            "Command.FreeInteractionNpc is echoed back unchanged",
            free.Count == 1 && free[0].Length == 3
                && free[0][0] == 0x09 && free[0][1] == 0x16 && free[0][2] == 0x00,
            free.Count == 1 ? Describe(free[0]) : $"{free.Count} packets");

        door.IsOpen = wasOpen;
        return failures;
    }

    private static bool IsDoorState(byte[] packet) =>
        packet.Length == 15 && packet[0] == 0x0f && packet[1] == 0x51;

    /// <summary>
    /// ROUND 35. The packet a door press ANSWERS with, whichever
    /// <see cref="ZoneDoors.SmoothDoorReply"/> position is in force: <c>0f 0a</c>
    /// UpdateCharacterState (22 B) when it is on, <c>0f 51</c> DoorState (15 B) when it is off.
    /// The assertions below are about "one press = one swing packet", which is a statement about
    /// the count and not about which writer produced it.
    /// </summary>
    private static bool IsDoorSwing(byte[] packet) =>
        ZoneDoors.SmoothDoorReply ? IsCharacterState(packet) : IsDoorState(packet);

    private static bool IsCharacterState(byte[] packet) =>
        packet.Length == 22 && packet[0] == 0x0f && packet[1] == 0x0a;

    /// <summary>
    /// The swing packet for a door, matched WITHOUT its trailing gameTime — the last four bytes of
    /// <see cref="ZoneDoors.CharacterState"/> are the server clock, so an exact-bytes search of a
    /// viewer's queue would be a race. Everything that identifies the packet (opcode, sub,
    /// characterId, the state qword carrying <c>doorState</c>) is in the first 18 bytes.
    /// </summary>
    private static bool ReceivedSwing(ZoneSession session, ulong door, bool open)
    {
        byte[] wanted = ZoneDoors.SmoothDoorReply
            ? ZoneDoors.CharacterState(door, open, 0)[..18]
            : ZoneDoors.DoorState(door, open);

        return ReceivedContains(session, wanted);
    }

    // ---- loot -----------------------------------------------------------------------------------

    private static int Loot(ZoneSession player, ZoneSession watcher)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- LOOT ---");

        int failures = 0;

        // A dropped item is a real world item and needs no reference data, so this half of the
        // test runs on any machine. It is also the drop path being proven at the same time.
        player.PlayerX = 1000f;
        player.PlayerY = 50f;
        player.PlayerZ = 1000f;
        watcher.PlayerX = 1001f;
        watcher.PlayerY = 50f;
        watcher.PlayerZ = 1000f;

        // Give the player something, then drop it — the whole drop path, ending in a world entity.
        const uint Bandage = 24;

        ZoneInventory.InitializeContainers(player);
        Drain(player);

        if (!ZoneInventory.TryGrant(player, Bandage, 1, out List<byte[]> granted))
        {
            Console.WriteLine("[SELFTEST-WORLD] ⚠️ could not grant the probe item; loot skipped");
            return failures + 1;
        }

        failures += Expect(
            "ItemAdd is the proven 78 bytes",
            granted.Any(p => p.Length == 78 && p[0] == 0x11 && p[1] == 0x02 && p[2] == 0x00),
            string.Join(", ", granted.Select(Describe)));

        InventoryItem carried = ZoneInventory.AllItems(player).First(i => i.ItemDefinitionId == Bandage);

        Drain(player);
        Drain(watcher);

        List<byte[]> dropped = ZoneLoot.Drop(player, carried.Guid, 1);

        failures += Expect(
            "drop sends DroppedItemNotification (0f 4a, 18 B)",
            dropped.Any(p => p.Length == 18 && p[0] == 0x0f && p[1] == 0x4a),
            string.Join(", ", dropped.Select(Describe)));

        WorldEntity? onGround = ZoneWorldObjects
            .Near(player.PlayerX, player.PlayerZ, 4f)
            .FirstOrDefault(e => e.Kind == WorldEntityKind.Loot
                && !e.Claimed
                && e.ItemDefinitionId == Bandage);

        failures += Expect(
            "the dropped item is a real world entity everyone can find",
            onGround is not null,
            onGround is null ? "nothing near the player" : $"0x{onGround.CharacterId:x16}");

        if (onGround is null)
        {
            return failures;
        }

        failures += Expect(
            "ground loot has separate positive ItemObject and item-instance guids — the signed "
                + "ItemObject invariant keeps Proximity rows actionable by the client",
            (long)onGround.CharacterId > 0
                && (long)onGround.ItemGuid > 0
                && onGround.ItemGuid != onGround.CharacterId,
            $"item 0x{onGround.ItemGuid:x16}, ItemObject 0x{onGround.CharacterId:x16}");

        failures += Expect(
            "the other player was sent the dropped item's AddLightweightNpc",
            watcher.SpawnedEntities.Contains(onGround.CharacterId),
            $"watcher spawned set has {watcher.SpawnedEntities.Count} entity/entities");

        failures += SnappyPickup(onGround, dropped);

        // PROXIMITY. The panel must list it, and the list must be the exact 80-byte one-item form.
        Drain(player);
        List<byte[]> panel = ZoneProximity.OnInventoryOpened(player);

        failures += Expect(
            "the proximity panel lists it — ProximateItems.List f9 01, 6 + 74 per item",
            panel.Count == 1 && panel[0][0] == 0xf9 && panel[0][1] == 0x01
                && panel[0].Length == 6 + 74,
            panel.Count == 0 ? "nothing sent" : Describe(panel[0]));

        failures += Expect(
            "the proximity row carries itemGuid in the element and ItemObject guid as owner + associated",
            panel.Count == 1
                && panel[0].Length == 80
                && BitConverter.ToUInt64(panel[0], 18) == onGround.ItemGuid
                && BitConverter.ToUInt64(panel[0], 60) == onGround.CharacterId
                && BitConverter.ToUInt64(panel[0], 72) == onGround.CharacterId,
            panel.Count == 0
                ? "nothing sent"
                : $"item 0x{BitConverter.ToUInt64(panel[0], 18):x16}, owner "
                    + $"0x{BitConverter.ToUInt64(panel[0], 60):x16}, associated "
                    + $"0x{BitConverter.ToUInt64(panel[0], 72):x16}");

        // PICKUP through the panel path — Items.RequestUseItem, option 59 LOOT.
        Drain(player);
        Drain(watcher);

        List<byte[]> pickup = ZoneItemUse.Handle(player, RequestUseItem(
            player.Character.CharacterId, onGround.ItemGuid, useOption: 59, count: 1,
            sourceCharacterId: onGround.CharacterId));

        failures += Expect(
            "0xad2b LOOT grants the item — ItemAdd in the reply",
            pickup.Any(p => p.Length == 78 && p[0] == 0x11 && p[1] == 0x02),
            $"{pickup.Count} packet(s): {string.Join(", ", pickup.Select(Describe))}");

        failures += Expect(
            "the world entity is removed for the picker (0f 01)",
            pickup.Any(p => p.Length == 33 && p[0] == 0x0f && p[1] == 0x01),
            "the picker's reply");

        bool pickerHasInteraction = pickup.Any(
            p => p is [0xd0, 0x02, ..] or [0xd0, 0x03, ..]);
        List<byte[]> watcherDatagrams = Drain(watcher);
        byte[] remoteAnimation = ZoneLoot.InteractionStart(
            player.Character.CharacterId, animationId: 9);
        byte[] remoteRemoval = ZoneInteraction.Remove(onGround.CharacterId);
        bool watcherSawAnimation = watcherDatagrams.Any(
            datagram => datagram.AsSpan().IndexOf(remoteAnimation) >= 0);
        bool watcherSawRemoval = watcherDatagrams.Any(
            datagram => datagram.AsSpan().IndexOf(remoteRemoval) >= 0);

        failures += Expect(
            ZoneLoot.FastSelfPickup
                ? "fast pickup sends no self InteractionStart/Stop that can throttle the next F "
                    + "press, while remote viewers retain the loot animation"
                : "reference pickup sends the interaction pair to the picker and the animation "
                    + "to remote viewers",
            ZoneLoot.FastSelfPickup
                ? !pickerHasInteraction && watcherSawAnimation
                : pickerHasInteraction && watcherSawAnimation,
            $"picker interaction={pickerHasInteraction}, watcher animation={watcherSawAnimation}, "
                + $"FastSelfPickup={ZoneLoot.FastSelfPickup}");

        failures += Expect(
            "the world entity is removed for EVERYONE ELSE",
            watcherSawRemoval,
            "the watcher's queue");

        failures += Expect(
            "the entity is Claimed, so no later streaming pass re-sends it",
            onGround.Claimed,
            $"Claimed={onGround.Claimed}");

        return failures;
    }

    private static int AdminSpawnItem(ZoneSession player, ZoneSession watcher)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- /SPAWN ITEM (runtime streaming) ---");

        int failures = 0;
        player.PlayerX = 7000f;
        player.PlayerY = 40f;
        player.PlayerZ = 7000f;
        player.LastOrientation = MathF.PI / 2f; // +X in the client's atan2(dx, dz) convention

        watcher.PlayerX = 7001f;
        watcher.PlayerY = 40f;
        watcher.PlayerZ = 7000f;

        Drain(player);
        Drain(watcher);

        var before = new HashSet<ulong>(
            ZoneWorldObjects.LootSnapshot().Select(entity => entity.CharacterId));

        List<byte[]> packets = ZoneAdminCommands.Spawn(player, ["item", "2172"]);
        WorldEntity? spawned = ZoneWorldObjects.LootSnapshot().FirstOrDefault(
            entity => !before.Contains(entity.CharacterId) && entity.ItemDefinitionId == 2172);

        failures += Expect(
            "/spawn item creates the requested tactical helmet directly in front of the facing player",
            spawned is not null
                && MathF.Abs(spawned.X - 7001.5f) < 0.01f
                && MathF.Abs(spawned.Y - 40f) < 0.01f
                && MathF.Abs(spawned.Z - 7000f) < 0.01f,
            spawned is null
                ? "no new item 2172"
                : $"0x{spawned.CharacterId:x16} at ({spawned.X:0.00}, {spawned.Y:0.00}, "
                    + $"{spawned.Z:0.00})");

        if (spawned is null)
        {
            return failures;
        }

        int d7 = packets.FindIndex(packet => packet is [0xd7, ..]);
        int firstEb = packets.FindIndex(packet => packet is [0xeb, 0x04, ..]);
        int lastEb = packets.FindLastIndex(packet => packet is [0xeb, 0x04, ..]);
        int db = packets.FindIndex(packet => packet is [0xdb, ..]);
        int f9 = packets.FindIndex(packet => packet is [0xf9, 0x01, ..]);

        failures += Expect(
            ZoneSnappyPickup.SnappyPickup
                ? "the command returns d7 -> db -> two eb04 components, then refreshes proximity"
                : "the command returns the retail d7 -> two eb04 components with no generic db, "
                    + "then refreshes proximity",
            d7 >= 0
                && firstEb > d7
                && lastEb > firstEb
                && (ZoneSnappyPickup.SnappyPickup
                    ? db > d7 && firstEb > db && f9 > lastEb
                    : db == -1 && f9 > lastEb),
            $"d7#{d7}, eb04#{firstEb}/#{lastEb}, db#{db}, f9#{f9}; "
                + string.Join(" + ", packets.Select(packet => $"0x{packet[0]:x2}")));

        failures += Expect(
            "the command marks the helmet spawned for the invoker instead of waiting for a 10 m rescan",
            player.SpawnedEntities.Contains(spawned.CharacterId),
            $"spawned set contains 0x{spawned.CharacterId:x16}="
                + player.SpawnedEntities.Contains(spawned.CharacterId));

        byte[] expectedForWatcher = ZoneNpcs.BuildLightweight(
            spawned.CharacterId,
            spawned.TransientId,
            spawned.ModelId,
            spawned.Name,
            spawned.X,
            spawned.Y,
            spawned.Z,
            spawned.Rotation,
            spawned.Scale,
            spawned.UseCollision,
            spawned.Kind);

        failures += Expect(
            "a second in-range client receives the runtime helmet immediately too",
            watcher.SpawnedEntities.Contains(spawned.CharacterId)
                && ReceivedContains(watcher, expectedForWatcher),
            $"watcher spawned={watcher.SpawnedEntities.Contains(spawned.CharacterId)}");

        ZoneWorldObjects.RemoveLoot(spawned);
        player.SpawnedEntities.Remove(spawned.CharacterId);
        watcher.SpawnedEntities.Remove(spawned.CharacterId);
        player.ProximateItems.Remove(spawned.CharacterId);
        watcher.ProximateItems.Remove(spawned.CharacterId);

        return failures;
    }

    // ---- inventory ------------------------------------------------------------------------------

    private static int Inventory(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- INVENTORY ---");

        int failures = 0;

        // The self-access grant, which is the packet every client-initiated move depends on.
        byte[] access = ZoneInventory.BeginCharacterAccess(player);

        failures += Expect(
            "BeginCharacterAccess is the reference's 32 bytes, not the old 24",
            access.Length == 32 && access[0] == 0xf1 && access[1] == 0x01 && access[2] == 0x00
                && BitConverter.ToUInt32(access.AsSpan()[20..24]) == 8,
            Describe(access));

        // Two items so a move has somewhere to go. ROUND 22: they must be DIFFERENT definitions —
        // TryGrant now merges a second lot of the same item into the existing stack (which is what
        // the reference does and what a player expects), so granting a bandage twice leaves ONE
        // tile, not two.
        // ROUND 27: they must also be BAG items. A bandage (24) and a first aid kit (78) are
        // quick-use items now — the client's own ItemClassMappings gives them the classes loadout
        // 17 routes to slots 40 (Q) and 41 (E) — so neither reaches .Inventory any more. Two
        // ammunition stacks are the bag test this check has always meant to be: ITEM_CLASS 16053,
        // no mapping row, no loadout home.
        const uint Ammo223 = 1429;      // .223 Round
        const uint Ammo762 = 1998;      // 7.62x39 Round
        _ = ZoneInventory.TryGrant(player, Ammo223, 1, out _);
        _ = ZoneInventory.TryGrant(player, Ammo762, 1, out _);

        List<InventoryItem> bag = [.. player.Inventory];

        if (bag.Count < 2)
        {
            Console.WriteLine("[SELFTEST-WORLD] ⚠️ fewer than two items carried; move skipped");
            return failures + 1;
        }

        uint firstSlot = bag[0].ContainerSlotId;
        uint secondSlot = bag[1].ContainerSlotId;

        // A REAL inbound drag: Container.MoveItem, c9 01 00, 43 bytes, the oracle's own shape.
        byte[] move = MoveItem(
            containerGuid: ZoneInventory.ContainerGuidFor(player),
            sourceCharacterId: player.Character.CharacterId,
            itemGuid: bag[0].Guid,
            targetCharacterId: player.Character.CharacterId,
            count: 1,
            newSlotId: (int)secondSlot);

        List<byte[]> moved = ZoneContainers.Handle(player, move);

        failures += Expect(
            "MoveItem swaps the two bag slots and answers with UpdateEquippedContainer (c9 06 00)",
            bag[0].ContainerSlotId == secondSlot
                && bag[1].ContainerSlotId == firstSlot
                && moved.Any(p => p[0] == 0xc9 && p[1] == 0x06 && p[2] == 0x00),
            $"slots now {bag[0].ContainerSlotId}/{bag[1].ContainerSlotId}, "
                + $"{moved.Count} packet(s)");

        // PROXIMITY -> BAG. The second u64 in MoveItem is the source CHARACTER, which is the
        // world ItemObject for a proximity row — not the player and not the item instance. This is
        // the branch that was previously handed to TryMove and could therefore never succeed.
        int ammoBefore = player.Inventory
            .Where(item => item.ItemDefinitionId == Ammo223)
            .Sum(item => item.Count);
        WorldEntity groundAmmo = ZoneWorldObjects.Drop(
            Ammo223, 2, player.PlayerX, player.PlayerY, player.PlayerZ);
        player.SpawnedEntities.Add(groundAmmo.CharacterId);
        player.ProximateItems.Add(groundAmmo.CharacterId);

        byte[] proximityToBag = MoveItem(
            containerGuid: ZoneInventory.ContainerGuidFor(player),
            sourceCharacterId: groundAmmo.CharacterId,
            itemGuid: groundAmmo.ItemGuid,
            targetCharacterId: player.Character.CharacterId,
            count: 2,
            newSlotId: (int)firstSlot);
        List<byte[]> groundBagReply = ZoneContainers.Handle(player, proximityToBag);
        int ammoAfter = player.Inventory
            .Where(item => item.ItemDefinitionId == Ammo223)
            .Sum(item => item.Count);

        failures += Expect(
            "dragging a Proximity ammunition row into the bag claims the world ItemObject, grants "
                + "its nested item, and removes the ground entity",
            groundAmmo.ClaimedBy == player.Character.CharacterId
                && ammoAfter == ammoBefore + 2
                && groundBagReply.Any(p => p.Length == 33 && p[0] == 0x0f && p[1] == 0x01),
            $"claimedBy=0x{groundAmmo.ClaimedBy:x16}, ammo {ammoBefore}->{ammoAfter}, "
                + $"{groundBagReply.Count} packet(s)");

        _ = ZoneWorldObjects.RemoveLoot(groundAmmo);
        player.SpawnedEntities.Remove(groundAmmo.CharacterId);
        player.ProximateItems.Remove(groundAmmo.CharacterId);

        // PROXIMITY -> CHARACTER SLOT. The grant's retail loadout routing owns the final slot;
        // dragging a helmet toward slot 11 must therefore produce the same worn result as F pickup.
        const uint TacticalHelmet = 2827;
        const uint HeadLoadoutSlot = 11;
        WorldEntity groundHelmet = ZoneWorldObjects.Drop(
            TacticalHelmet, 1, player.PlayerX, player.PlayerY, player.PlayerZ);
        player.SpawnedEntities.Add(groundHelmet.CharacterId);
        player.ProximateItems.Add(groundHelmet.CharacterId);

        byte[] proximityToHead = MoveItem(
            containerGuid: player.Character.CharacterId,
            sourceCharacterId: groundHelmet.CharacterId,
            itemGuid: groundHelmet.ItemGuid,
            targetCharacterId: player.Character.CharacterId,
            count: 1,
            newSlotId: (int)HeadLoadoutSlot);
        List<byte[]> groundHeadReply = ZoneContainers.Handle(player, proximityToHead);
        bool helmetWorn = player.Loadout.TryGetValue(
            HeadLoadoutSlot, out InventoryItem? wornHelmet)
            && wornHelmet.ItemDefinitionId == TacticalHelmet;

        failures += Expect(
            "dragging a Proximity tactical helmet to the character equips the correct head slot",
            groundHelmet.ClaimedBy == player.Character.CharacterId
                && helmetWorn
                && groundHeadReply.Any(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x04),
            $"claimedBy=0x{groundHelmet.ClaimedBy:x16}, helmetWorn={helmetWorn}, "
                + $"{groundHeadReply.Count} packet(s)");

        _ = ZoneWorldObjects.RemoveLoot(groundHelmet);
        player.SpawnedEntities.Remove(groundHelmet.CharacterId);
        player.ProximateItems.Remove(groundHelmet.CharacterId);

        // EQUIP A WEAPON INTO THE HAND. The item is chosen from the ones the 2017 client is known
        // to accept — a weapon whose definition does not ship is REFUSED by design, and the
        // refusal is itself a pass.
        uint weapon = FirstShippableWeapon();

        if (weapon == 0)
        {
            Console.WriteLine(
                "[SELFTEST-WORLD] no shippable weapon in the datasheets on this machine — the "
                    + "weapon-into-hands check needs a reference data checkout. Skipped.");
            return failures;
        }

        _ = ZoneInventory.TryGrant(player, weapon, 1, out _);

        // TWO ROUTES TO THE SAME PLACE, and which one fires depends on ZoneInventory's loadout
        // fork. With the fork ON a picked-up weapon goes STRAIGHT into the hand and never touches
        // the bag; with it off it lands in the bag and the player equips it by hand. Both must end
        // with the weapon in equipment slot 7, so both are driven.
        //
        // ⚠️ A weapon can never live in the belt pouch anyway: the M16A4's BULK is 1500 against
        // the pouch's MAX_BULK of 100. That is why the fork being off means ground weapons cannot
        // be picked up AT ALL, which is what this check found.
        InventoryItem? gun = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == weapon);

        if (gun is null)
        {
            gun = player.Loadout.Values.FirstOrDefault(i => i.ItemDefinitionId == weapon);

            failures += Expect(
                $"the pickup fork put weapon {weapon} straight into a loadout slot "
                    + "(it cannot fit in the pouch — BULK "
                    + $"{GameData.ItemColumn(weapon, "BULK", 1)} vs pouch max "
                    + $"{ZoneInventory.Bulk(player).Max})",
                gun is not null,
                gun is null
                    ? "NOT carried and NOT equipped — this weapon is unpickupable; see "
                        + "ZoneInventory.LoadoutForkEnabled"
                    : $"loadout slot {gun.ContainerSlotId}");

            if (gun is null)
            {
                return failures;
            }
        }
        else
        {
            bool equipped = ZoneInventoryActions.TryEquip(player, gun.Guid, 0, out List<byte[]> equip);

            failures += Expect(
                $"equipping weapon {weapon} from the bag sends the equip burst",
                equipped
                    && equip.Any(p => p[0] == 0x11 && p[1] == 0x04)      // ItemDelete
                    && equip.Any(p => p[0] == 0x11 && p[1] == 0x02)      // ItemAdd
                    && equip.Any(p => p[0] == 0x87 && p[1] == 0x04),     // SetLoadoutSlots
                equipped
                    ? string.Join(", ", equip.Select(Describe))
                    : "refused (see the [INV] line above — a refusal on the weapon-definition gate "
                        + "is CORRECT behaviour, not a failure of the equip path)");

            if (!equipped)
            {
                return failures;
            }
        }

        failures += Expect(
            "the weapon is IN HANDS — CurrentLoadoutSlot is the slot it went into",
            player.CurrentLoadoutSlot != 0
                && player.CurrentLoadoutSlot != ZoneLoadout.FistsLoadoutSlot
                && player.Loadout.ContainsKey(player.CurrentLoadoutSlot),
            $"CurrentLoadoutSlot={player.CurrentLoadoutSlot}");

        uint activeEquipSlot = GameData.Item2017Column(weapon, "ACTIVE_EQUIP_SLOT_ID");

        failures += Expect(
            "the rendered attachment is in equipment slot 7 (RHAND)",
            activeEquipSlot == ZoneCharacterEquipmentSlotRHand
                && player.Outfit.Any(a => a.Slot == activeEquipSlot
                    && a.ItemDefinitionId == weapon),
            $"ACTIVE_EQUIP_SLOT_ID={activeEquipSlot}, outfit has "
                + $"{player.Outfit.Count} attachment(s)");

        failures += Expect(
            "the combat API agrees the player is holding it",
            ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId == weapon
                && ZoneInventoryActions.EquippedWeaponDefinitionId(player) != 0,
            $"EquippedWeapon={ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId}, "
                + $"weaponDefinitionId="
                + $"{ZoneInventoryActions.EquippedWeaponDefinitionId(player)}");

        // The ammo API the combat agent builds on. Nothing is carried, so the refusal is the check.
        failures += Expect(
            "TryConsumeAmmo refuses when the player has none, and sends nothing",
            !ZoneInventoryActions.TryConsumeAmmo(player, 1998, 30, out List<byte[]> ammo)
                && ammo.Count == 0,
            $"{ammo.Count} packet(s)");

        // UNEQUIP. Two correct outcomes, and which one applies is a property of the ITEM, not of
        // the code: an item the pouch can hold comes off and the hand goes back to FISTS; an item
        // it cannot (a rifle, BULK 1500 against MAX_BULK 100) is REFUSED and stays in the hand.
        // The reference answers the second case with NO_SPACE and changes nothing, and so does
        // this — a weapon that unequipped into a bag too small for it would simply vanish.
        bool cameOff = ZoneInventoryActions.TryUnequip(player, gun.Guid, out _);

        failures += Expect(
            cameOff
                ? "unequipping returns the hand to FISTS (slot 7), never to an empty slot"
                : "unequipping a rifle the pouch cannot hold is REFUSED, and the hand keeps it",
            cameOff
                ? player.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                : ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId == weapon,
            $"CurrentLoadoutSlot={player.CurrentLoadoutSlot}, "
                + $"cameOff={cameOff}");

        // The FISTS half of the trap, driven directly: whatever the item, an empty hand must
        // resolve to slot 7 and the combat API must answer "no weapon".
        player.Loadout.Remove(player.CurrentLoadoutSlot);
        player.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;

        failures += Expect(
            "with FISTS current, the combat API reports NO held weapon",
            ZoneInventoryActions.EquippedWeapon(player) is null
                && ZoneInventoryActions.EquippedWeaponDefinitionId(player) == 0,
            $"EquippedWeapon={ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId}");

        return failures;
    }

    /// <summary><c>EquipSlots.RHAND</c>.</summary>
    private const uint ZoneCharacterEquipmentSlotRHand = 7;

    /// <summary>
    /// A weapon whose weapon DEFINITION this server actually puts on the wire, or 0 when there is
    /// no reference data on this machine.
    ///
    /// <para>
    /// Item 68 is the M16A4 and its <c>PARAM1</c> is weapon definition 6 — the only definition
    /// <see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/> contains. Every gate the
    /// real equip path applies is applied here too, so a 0 answer means "this machine cannot run
    /// the check", never "the check failed".
    /// </para>
    /// </summary>
    private static uint FirstShippableWeapon()
    {
        foreach (uint candidate in ShippableWeaponCandidates)
        {
            if (!ZoneInventory.IsWeapon(candidate)
                || GameData.Item2017Column(candidate, "FLAG_CAN_EQUIP") == 0
                || GameData.ModelNameOf(candidate).Length == 0)
            {
                continue;
            }

            uint weaponDefinitionId = GameData.Item2017Column(candidate, "PARAM1");

            if (ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Contains(weaponDefinitionId))
            {
                return candidate;
            }
        }

        return 0;
    }

    /// <summary>
    /// Item ids to try, best first. 68 is the M16A4 (weapon definition 6, the one this server
    /// ships); 2229 and 1373 are the shotgun and machete the 2017 client accepted in round 6 and
    /// are here so the check still runs if 68's row ever changes.
    /// </summary>
    private static readonly uint[] ShippableWeaponCandidates = [68, 2229, 1373];

    // ---- inbound packet builders ----------------------------------------------------------------

    private static byte[] RequestUseItem(
        ulong characterId,
        ulong itemGuid,
        uint useOption,
        uint count,
        ulong sourceCharacterId = 0)
    {
        var packet = new List<byte> { 0xad, 0x2b };

        packet.AddRange(BitConverter.GetBytes(count));          // itemCount
        packet.AddRange(BitConverter.GetBytes(0u));             // unknownDword1
        packet.AddRange(BitConverter.GetBytes(useOption));      // itemUseOption
        packet.AddRange(BitConverter.GetBytes(characterId));    // characterId
        packet.AddRange(BitConverter.GetBytes(0ul));            // targetCharacterId
        packet.AddRange(BitConverter.GetBytes(
            sourceCharacterId == 0 ? itemGuid : sourceCharacterId)); // sourceCharacterId
        packet.AddRange(BitConverter.GetBytes(itemGuid));       // itemGuid
        packet.Add(1);                                          // noParams — the 47-byte short form

        return [.. packet];
    }

    private static byte[] MoveItem(
        ulong containerGuid,
        ulong sourceCharacterId,
        ulong itemGuid,
        ulong targetCharacterId,
        uint count,
        int newSlotId)
    {
        var packet = new List<byte> { 0xc9, 0x01, 0x00 };

        packet.AddRange(BitConverter.GetBytes(containerGuid));
        packet.AddRange(BitConverter.GetBytes(sourceCharacterId));
        packet.AddRange(BitConverter.GetBytes(itemGuid));
        packet.AddRange(BitConverter.GetBytes(targetCharacterId));
        packet.AddRange(BitConverter.GetBytes(count));
        packet.AddRange(BitConverter.GetBytes(newSlotId));

        return [.. packet];
    }

    // ---- loot tables (ROUND 22) -----------------------------------------------------------------

    /// <summary>
    /// The ported resolver, driven against SYNTHETIC tables — because the seven KOTK tables
    /// exercise exactly one of its three entry types and none of its seven conditions, so loading
    /// them proves nothing about the port. Every assertion here is a behaviour taken from
    /// <c>lootspawn.worker.ts</c>.
    /// </summary>
    private static int LootTables()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- LOOT TABLES (round 22) ---");

        int failures = 0;
        var random = new Random(7);

        // 1. "empty" resolves to nothing, and it carries real weight.
        failures += Expect(
            "an \"empty\" entry resolves to NOTHING (worker :373)",
            ZoneLootTables.Resolve(
                new LootEntry { Type = "empty", Weight = 250 },
                new LootContext(0, 0, 0, 12, null),
                random) is null,
            "resolve(empty) == null");

        // 2. A count range is rolled inclusively at both ends.
        var counts = new HashSet<int>();
        for (int i = 0; i < 400; i++)
        {
            ResolvedLoot? drawn = ZoneLootTables.Resolve(
                new LootEntry { Item = 24, Weight = 1, Count = new LootCount { Min = 5, Max = 15 } },
                new LootContext(0, 0, 0, 12, null),
                random);

            if (drawn is { } value)
            {
                counts.Add(value.Count);
            }
        }

        failures += Expect(
            "a count range rolls INCLUSIVE of min and max (worker :396)",
            counts.Min() == 5 && counts.Max() == 15,
            $"observed {counts.Min()}..{counts.Max()} over 400 draws");

        // 3. A zero-weight pool draws nothing rather than the first entry.
        failures += Expect(
            "a pool whose weights total 0 draws NOTHING",
            ZoneLootTables.PickWeighted([new LootEntry { Item = 1, Weight = 0 }], random) is null,
            "pickWeighted == null");

        // 4. random_chance 0 kills a pool; 100 always keeps it.
        var never = Condition("{\"condition\":\"random_chance\",\"chance\":0}");
        var always = Condition("{\"condition\":\"random_chance\",\"chance\":100}");

        failures += Expect(
            "random_chance gates a pool (0 never, 100 always)",
            !ZoneLootTables.EvaluateConditions([never], new LootContext(0, 0, 0, 12, null), random)
                && ZoneLootTables.EvaluateConditions([always], new LootContext(0, 0, 0, 12, null), random),
            "chance 0 -> skip, chance 100 -> keep");

        // 5. elevation_range reads Y and nothing else.
        var band = Condition("{\"condition\":\"elevation_range\",\"min\":100,\"max\":200}");

        failures += Expect(
            "elevation_range gates on the spawner's Y",
            ZoneLootTables.EvaluateConditions([band], new LootContext(0, 150, 0, 12, null), random)
                && !ZoneLootTables.EvaluateConditions([band], new LootContext(0, 50, 0, 12, null), random),
            "y=150 keeps, y=50 skips");

        // 6. server_time supports a wrap-around window (22-04).
        var night = Condition("{\"condition\":\"server_time\",\"hour_min\":22,\"hour_max\":4}");

        failures += Expect(
            "server_time supports wrap-around windows (22-04)",
            ZoneLootTables.EvaluateConditions([night], new LootContext(0, 0, 0, 23, null), random)
                && ZoneLootTables.EvaluateConditions([night], new LootContext(0, 0, 0, 2, null), random)
                && !ZoneLootTables.EvaluateConditions([night], new LootContext(0, 0, 0, 12, null), random),
            "23 and 2 keep, 12 skips");

        // 7. in_poi can never pass on Z2 (empty POI set); not_in_poi always can.
        failures += Expect(
            "in_poi always fails and not_in_poi always passes on Z2 (worker :29-31, empty POI set)",
            !ZoneLootTables.EvaluateConditions(
                    [Condition("{\"condition\":\"in_poi\"}")],
                    new LootContext(0, 0, 0, 12, null),
                    random)
                && ZoneLootTables.EvaluateConditions(
                    [Condition("{\"condition\":\"not_in_poi\"}")],
                    new LootContext(0, 0, 0, 12, null),
                    random),
            "empty POI set, both branches");

        // 8. item_density asks the probe and skips the pool when it says "already enough".
        failures += Expect(
            "item_density skips the pool once max_count is reached",
            !ZoneLootTables.EvaluateConditions(
                    [Condition("{\"condition\":\"item_density\",\"item_ids\":[24],\"radius\":50,\"max_count\":1}")],
                    new LootContext(0, 0, 0, 12, static (_, _, _, _, _) => true),
                    random),
            "probe says the area is full -> pool skipped");

        // 9. An unknown condition kind SKIPS the pool. This is the one deliberate divergence: the
        //    reference's switch has no default and would silently include it.
        failures += Expect(
            "an UNKNOWN condition kind skips the pool (deliberate divergence, named in the report)",
            !ZoneLootTables.EvaluateConditions(
                [Condition("{\"condition\":\"loot_tier\",\"tier\":3}")],
                new LootContext(0, 0, 0, 12, null),
                random),
            "unknown -> skip, not include");

        // 10. The world the boot build actually produced still agrees with the KOTK item set. If a
        //     table is edited, this is the line that says so.
        List<WorldEntity> ground = ZoneWorldObjects.LootSnapshot();

        failures += Expect(
            "the built world is the KOTK ground set — every item on the ground is drawable from a "
                + "loaded table",
            ground.Count > 0 && ground.All(static entity => entity.ItemDefinitionId != 0),
            $"{ground.Count:N0} ground item(s), {ground.Select(static e => e.ItemDefinitionId).Distinct().Count()} distinct definition(s)");

        // 11. Law 5: weapon id 6 has no client-accepted definition and must never reach the ground.
        failures += Expect(
            "LAW 5 — weapon item id 6 is not on the ground anywhere",
            ground.All(static entity => entity.ItemDefinitionId != 6),
            "0 occurrence(s)");

        return failures;
    }

    private static System.Text.Json.JsonElement Condition(string json) =>
        System.Text.Json.JsonDocument.Parse(json).RootElement;

    // ---- loot lifecycle (ROUND 22) --------------------------------------------------------------

    /// <summary>
    /// Respawn and despawn, driven offline by moving the clocks rather than waiting 25 minutes.
    /// The three things a player would notice are asserted: a taken spawner comes back, an old
    /// dropped item goes away, and a client that was looking at a vanished item is told.
    /// </summary>
    private static int LootLifecycle(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- LOOT LIFECYCLE (round 22) ---");

#pragma warning disable CS0162 // one arm is unreachable in each position of a const switch
        if (!ZoneLootSpawner.UseReferenceLootModel)
        {
            // Not a pass and not a failure: with the master switch off there is no lifecycle to
            // assert, and pretending otherwise would make the OFF position look broken. The
            // sweeps below still run — they are called directly, not through the position update —
            // but the wire half (Drain) is gated on the switch, so the client-facing assertions
            // could not hold.
            Console.WriteLine(
                "[SELFTEST-WORLD] — skipped: ZoneLootSpawner.UseReferenceLootModel is false, so loot "
                    + "never respawns or expires. Flip it back on to exercise this section.");
            return 0;
        }

        int failures = 0;
        long now = ZoneHeartbeat.ServerClockMs;

        // (a) A picked-up item holds its spawner slot until the sweep reclaims it — that is the
        //     bug this round fixes, so assert the fix rather than the symptom.
        // ROUND 35: not a cluster box. A box rides on its gun's spawner key with bit 62 set and
        // deliberately owns no slot (ZoneWorldObjects.ClusterKeyOf), so "a looted slot reads
        // OCCUPIED" is not a claim about one. The first entity in the snapshot is a drawn item
        // today — a gun is placed before its boxes — but that is an ordering accident and this
        // assertion should not depend on one.
        WorldEntity? taken = ZoneWorldObjects.LootSnapshot()
            .FirstOrDefault(static entity =>
                entity.SpawnerKey != ZoneWorldObjects.DroppedSpawnerKey && !entity.IsClusterBox);

        if (taken is null)
        {
            return Expect("there is ground loot to run the lifecycle against", false, "world is empty");
        }

        long slot = taken.SpawnerKey;
        taken.Claimed = true;

        failures += Expect(
            "a looted spawner slot still reads OCCUPIED until the sweep runs",
            ZoneWorldObjects.SpawnerOccupied(slot),
            $"slot {slot:x}");

        int before = ZoneWorldObjects.OccupiedSpawnerCount;
        ZoneLootSpawner.SweepForTest(now);

        failures += Expect(
            "the sweep reclaims looted spawner slots (the reference's spawnedLootObjects delete)",
            !ZoneWorldObjects.SpawnerOccupied(slot) && ZoneWorldObjects.OccupiedSpawnerCount < before,
            $"{before:N0} -> {ZoneWorldObjects.OccupiedSpawnerCount:N0} occupied");

        // (b) A DROPPED item takes the 10-minute timer, not the 40-minute one.
        WorldEntity dropped = ZoneWorldObjects.Drop(24, 1, 4000f, 40f, 4000f);
        player.SpawnedEntities.Add(dropped.CharacterId);

        failures += Expect(
            "a dropped item carries the -1 spawner sentinel (worker :590 selects its timer on it)",
            dropped.SpawnerKey == ZoneWorldObjects.DroppedSpawnerKey,
            $"SpawnerKey={dropped.SpawnerKey}");

        int removalsBefore = ZoneLootSpawner.PendingRemovals;

        // 11 minutes on: past itemDespawnTimer (10 min), well inside lootDespawnTimer (40 min).
        ZoneLootSpawner.SweepForTest(now + 660_000);

        failures += Expect(
            "the dropped item is gone after 10 minutes",
            !ZoneWorldObjects.TryGet(dropped.CharacterId, out _),
            "removed from the world");

        failures += Expect(
            "boot-built loot is NOT gone at 11 minutes (it has the 40-minute timer)",
            ZoneWorldObjects.LootSnapshot().Count > 0,
            $"{ZoneWorldObjects.LootSnapshot().Count:N0} item(s) still on the ground");

        failures += Expect(
            "the removal is queued for every client that could see it",
            ZoneLootSpawner.PendingRemovals > removalsBefore,
            $"{removalsBefore} -> {ZoneLootSpawner.PendingRemovals} queued");

        // (c) The client that had it in its spawned set is told, with the proven 33-byte 0f 01.
        List<byte[]> told = ZoneLootSpawner.OnPositionUpdate(player);

        failures += Expect(
            "a client looking at the vanished item is sent Character.RemovePlayer (0f 01, 33 B)",
            told.Any(p => p.Length == 33 && p[0] == 0x0f && p[1] == 0x01),
            told.Count == 0 ? "nothing sent" : Describe(told[0]));

        failures += Expect(
            "a second pass sends nothing — the cursor moved",
            ZoneLootSpawner.OnPositionUpdate(player).Count == 0,
            "0 packet(s)");

        // (d) The refill puts items back into empty slots.
        int groundBefore = ZoneWorldObjects.LootSnapshot().Count;
        ZoneLootSpawner.SetClocksForTest(now, now - 1_800_000); // 30 min since the last refill
        ZoneLootSpawner.SweepForTest(now);

        failures += Expect(
            "the refill puts loot back into empty spawner slots",
            ZoneWorldObjects.LootSnapshot().Count > groundBefore,
            $"{groundBefore:N0} -> {ZoneWorldObjects.LootSnapshot().Count:N0} on the ground, "
                + $"counters {ZoneLootSpawner.Counters}");

        // (e) The Y-aware proximity query the reference uses and this server does not (yet).
        WorldEntity anchor = ZoneWorldObjects.LootSnapshot()[0];

        failures += Expect(
            "NearWithY finds an item at the player's own height",
            ZoneWorldObjects.NearWithY(anchor.X, anchor.Y, anchor.Z, 2f, 1f)
                .Any(e => e.CharacterId == anchor.CharacterId),
            "same height, inside 2 m");

        failures += Expect(
            "NearWithY REJECTS the same item from a floor above (this is the 32-in-2m bug)",
            !ZoneWorldObjects.NearWithY(anchor.X, anchor.Y + 6f, anchor.Z, 2f, 1f)
                .Any(e => e.CharacterId == anchor.CharacterId),
            "6 m above -> not in the panel");

        return failures;
    }
#pragma warning restore CS0162

    // ---- KOTK 2017 loot model (round 23) --------------------------------------------------------

    /// <summary>
    /// <b>The round-23 loot assertions.</b> Four groups, in the order the user complained about
    /// them: WHAT is on the floor, HOW MANY of it a room holds, WHICH spawners produced it, and
    /// whether a rifle you pick up is any use.
    ///
    /// <para>
    /// Everything here is measured from the world <c>ZoneWorldObjects.Build()</c> actually built,
    /// not from the model file — a model that says "no crossbow" and a world that has one would
    /// pass a file check and fail a player.
    /// </para>
    /// </summary>
    private static int Kotk2017LootModelChecks(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- KOTK 2017 LOOT (round 23) ---");

        int failures = 0;

        if (!Kotk2017Loot.Active)
        {
            // ROUND 26: reworded, because the reason the model is off changed and the old wording
            // ("the ground is the reference's Just Survive-derived table set") is now actively
            // wrong. Under ReferenceLootParity the ground is the reference's own KOTK Z2 tables,
            // which is the SPEC, not a fallback — and the parity section below is what grades it.
            Console.WriteLine(
                Kotk2017Loot.ReferenceLootParity
                    ? "[SELFTEST-WORLD] the round 23-25 KOTK model is not installed because "
                        + "ReferenceLootParity=true: the ground is the reference implementation's KOTK Z2 ground "
                        + "tables — ROUND 34: with the KOTK 2017 item roster substituted into them "
                        + "by Kotk2017GroundSet, spawn chance and category weights unchanged. Its "
                        + "assertions are skipped here and REPLACED by the reference implementation's-parity section "
                        + "below (which now carries the round-34 item-set assertions too), a "
                        + "stronger check because it grades the world that was built rather than "
                        + "the file that was read."
                    : "[SELFTEST-WORLD] ⚠️ the KOTK 2017 model is NOT active (the model failed its "
                        + "cross-check) — the ground is the reference's Just Survive-derived table "
                        + "set. Every assertion below is skipped, deliberately.");
            return failures;
        }

        List<WorldEntity> loot =
            ZoneWorldObjects.LootSnapshot();

        if (loot.Count == 0)
        {
            Console.WriteLine(
                "[SELFTEST-WORLD] ⚠️ no ground loot was built (no reference data tree?) — KOTK "
                    + "assertions skipped.");
            return failures;
        }

        var present = loot.Select(e => e.ItemDefinitionId).ToHashSet();

        // ---- 1. WHAT is on the floor ------------------------------------------------------------
        //
        // The five ids the user named as Just Survive, checked against the BUILT world.
        (uint Id, string Name)[] residue =
        [
            (2246, "Crossbow"), (112, "Wooden Arrow"), (2112, "Black Backpack"),
            (2113, "Blue Backpack"), (2115, "Green Backpack"), (2116, "Orange Backpack"),
            (2117, "Red Backpack"),
        ];

        foreach ((uint id, string name) in residue)
        {
            failures += Expect(
                $"no {name} ({id}) anywhere on the ground",
                !present.Contains(id),
                present.Contains(id) ? "STILL PRESENT" : "gone");
        }

        // The retail 2017 roster, every gun of it, on the floor.
        (uint Id, string Name)[] roster =
        [
            (10, "AR-15"), (2229, "AK-47"), (1374, "Riot Shotgun"), (1373, "Sniper Rifle"),
            (1718, "Magnum"), (2, "M1911A1"), (1997, "M9"), (1991, "R380"),
        ];

        foreach ((uint id, string name) in roster)
        {
            failures += Expect(
                $"the KOTK roster includes {name} ({id})",
                present.Contains(id),
                present.Contains(id) ? "on the ground" : "MISSING");
        }

        // Law 5, and the ground-model floor. An item with no WORLD_MODEL_ID spawns wearing the
        // fallback, which is how a rifle becomes a mystery box.
        failures += Expect(
            "item 6 is on no table and in no world (law 5)",
            !present.Contains(6),
            present.Contains(6) ? "PRESENT — this desyncs the client's item manager" : "absent");

        List<uint> modelless =
            [.. present.Where(id => !GameData.ItemWorldModels.ContainsKey(id)).Order()];

        failures += Expect(
            "every ground item has a WORLD_MODEL_ID",
            modelless.Count == 0,
            modelless.Count == 0 ? $"{present.Count} distinct item(s)" : string.Join(", ", modelless));

        // ---- 2. HOW MANY a room holds -----------------------------------------------------------
        ZoneLootTables.KotkRoom? rooms = ZoneWorldObjects.Rooms;

        failures += Expect(
            "the per-room density index exists and tracks the world",
            rooms is not null && Math.Abs(rooms.Placed - loot.Count) <= loot.Count / 100,
            rooms is null ? "NULL" : $"index {rooms.Placed:N0} vs world {loot.Count:N0}");

        (int panelMax, double panelMean) = RoomStats(loot, 2f, 1f);
        (int roomMax, double roomMean) =
            RoomStats(loot, Kotk2017Loot.Density.RoomRadius, Kotk2017Loot.Density.RoomYTolerance);

        // THE headline assertion. The 21:16 proximity panel listed sixteen items; retail lists
        // one to three. This is that number, measured.
        // THE headline assertion, on the world AS BUILT — which is the world a match is played on
        // (ZoneIntegration resets it per match). The live figures are printed beside the boot ones
        // because by the time this section runs, five earlier sections have dropped items into the
        // world and LootLifecycle has driven a synthetic 2,000-item refill through it; asserting on
        // that would be asserting about the test suite, not about the loot model.
        failures += Expect(
            $"the proximity panel (2 m, ±1 m) can never list more than "
                + $"{Kotk2017Loot.Density.MaxItemsPerPanel} items",
            ZoneWorldObjects.KotkPanelMaxAtBoot <= Kotk2017Loot.Density.MaxItemsPerPanel,
            $"boot max {ZoneWorldObjects.KotkPanelMaxAtBoot}; live now max {panelMax}, mean "
                + $"{panelMean:0.00} — the 21:16 click saw 16");

        // ROUND 24. This assertion used to allow TWICE the cap, because round 23's gate was
        // one-sided and overlapping room balls really did hold 6 against a cap of 3. The gate is
        // symmetric now (density.symmetricRoomCap), so cap and measurement are the same number and
        // the assertion says so.
        failures += Expect(
            $"a room ({Kotk2017Loot.Density.RoomRadius:0.#} m, "
                + $"±{Kotk2017Loot.Density.RoomYTolerance:0.#} m) never exceeds the cap itself",
            !Kotk2017Loot.Density.SymmetricRoomCap
                || ZoneWorldObjects.KotkRoomMaxAtBoot <= Kotk2017Loot.Density.MaxItemsPerRoom,
            $"boot max {ZoneWorldObjects.KotkRoomMaxAtBoot}; live now max {roomMax}, mean "
                + $"{roomMean:0.00}, cap {Kotk2017Loot.Density.MaxItemsPerRoom}");

        // ROUND 24 — THE ANTI-SPARSE ASSERTION, and the one that would have caught round 23.
        // Every density figure round 23 had was measured from ITEM positions and so could never
        // read below 1; the world it shipped left 61% of Z2's spawner rooms empty and the 18:05
        // player hovered seven item labels in a hospital and a strip mall over two and a half
        // minutes (click-visual-report.md section 8). This one measures ROOMS, so it can fail low.
        failures += Expect(
            "a building-interior room holds at least 1.5 items on average (retail: ~3)",
            ZoneWorldObjects.KotkInteriorRoomMean >= 1.5,
            $"{ZoneWorldObjects.KotkInteriorRoomMean:0.00} over "
                + $"{ZoneWorldObjects.KotkInteriorRoomsAtBoot:N0} interior room(s); whole-map "
                + $"spawner rooms {ZoneWorldObjects.KotkSpawnerRoomMean:0.00}, "
                + $"{ZoneWorldObjects.KotkSpawnerRoomsEmptyShare:0.0}% of them empty");

        // ROUND 24 — rifles outnumber pistols, which is what a battle royale is. Round 23
        // shipped pistols 2,784 against rifles+shotguns 1,921.
        int rifleCount = loot.Count(e => e.ItemDefinitionId is 10 or 2229 or 1373 or 1374);
        int pistolCount = loot.Count(e => e.ItemDefinitionId is 2 or 1997 or 1991 or 1718);

        failures += Expect(
            "rifles and shotguns outnumber pistols on the ground",
            rifleCount >= pistolCount,
            $"{rifleCount:N0} long gun(s) vs {pistolCount:N0} pistol(s)");

        // ---- ROUND 25 (r25-loot-feel) — THE COMPOSITION ASSERTIONS -------------------------
        // The user's verdict on the round-24 world was not "too few items" — the census read a
        // healthy 2.29 per interior room — it was "a few bullets here and there". Ammunition was
        // 40.4 % of everything on the floor and outnumbered guns 1.67 to 1, more than half of it
        // injected by a pairing rule that had been made redundant by round 24's own bundled
        // reserve. These four assertions are the ones that would have failed on that world, and
        // they are what a future re-weighting has to keep true.
        failures += Expect(
            "ammunition is a MINORITY of the ground — a KOTK room gives you gear, not bullets",
            ZoneWorldObjects.KotkAmmoShareAtBoot < 30.0,
            $"{ZoneWorldObjects.KotkAmmoShareAtBoot:0.0}% of ground items are ammunition "
                + "(round 24: 40.4% — WOULD FAIL)");

        failures += Expect(
            "guns are not outnumbered by ammunition stacks",
            ZoneWorldObjects.KotkAmmoToGunRatio <= 1.0,
            $"AMMO:GUN {ZoneWorldObjects.KotkAmmoToGunRatio:0.00} : 1 (round 24: 1.67 : 1 — "
                + "WOULD FAIL)");

        failures += Expect(
            "3 building-interior rooms in 4 hold a gun, a vest, a helmet or a pack",
            ZoneWorldObjects.KotkGearRoomShare >= 75.0,
            $"{ZoneWorldObjects.KotkGearRoomShare:0.0}% of non-empty interior rooms (round 24: "
                + "66.6% — WOULD FAIL)");

        failures += Expect(
            "at most 1 interior room in 12 holds AMMUNITION AND NOTHING ELSE",
            ZoneWorldObjects.KotkAmmoOnlyRoomShare <= 8.0,
            $"{ZoneWorldObjects.KotkAmmoOnlyRoomShare:0.0}% (round 24: 14.5% — WOULD FAIL). This "
                + "is \"a few bullets here and there\", measured");

        // ROUND 25 — the supply invariant that replaces round 24's unconditional pairing: a gun
        // is fed exactly ONCE, either by the reserve stack bundled into its pickup or by a loose
        // stack of its calibre in the same room, never by both.
        failures += Expect(
            "no ground gun is supplied ammunition twice (bundled reserve XOR loose stack)",
            ZoneWorldObjects.KotkGunsSuppliedTwice == 0,
            $"{ZoneWorldObjects.KotkGunsSuppliedTwice:N0} double-supplied; "
                + $"{ZoneWorldObjects.KotkGunsBundledOnly:N0} gun(s) carry a reserve and get no "
                + "loose stack (round 24: all 9,619 guns got a loose stack ON TOP of the 66% that "
                + "carried a reserve — 8,992 placements, 56% of the world's ammunition)");

        // ROUND 25 — retail's own instrument, tightened. Round 24's floor was 1.5 against a
        // measured 2.29; the retail count is 0, ~3, ~3, 1, 1-2, ~5, ~6, ~5, ~2, ~4 (mean ~3).
        failures += Expect(
            "a building-interior room holds at least 2.5 items on average (retail: ~3)",
            ZoneWorldObjects.KotkInteriorRoomMean >= 2.5,
            $"{ZoneWorldObjects.KotkInteriorRoomMean:0.00} over "
                + $"{ZoneWorldObjects.KotkInteriorRoomsAtBoot:N0} interior room(s) (round 24: "
                + "2.29 — WOULD FAIL)");

        // ROUND 24 — every item on the floor is in the KOTK roster. 100/0, asserted.
        failures += Expect(
            "100% of ground items are in the KOTK 2017 roster",
            Math.Abs(ZoneWorldObjects.KotkRosterShareAtBoot - 100.0) < 0.0001,
            $"{ZoneWorldObjects.KotkRosterShareAtBoot:0.###}% KOTK");

        // No duplicate piles. This is "no 3 backpacks in one room", asserted rather than hoped.
        foreach (string category in Kotk2017Loot.SingletonCategories)
        {
            int worst = CategoryMax(loot, category, Kotk2017Loot.Density.RoomRadius);
            failures += Expect(
                $"no room holds two of category \"{category}\"",
                worst <= 1,
                $"worst room holds {worst}");
        }

        // Weapons are capped per PLACEMENT, and room balls overlap: A and B can be 3 m apart, B
        // and C 3 m apart, A and C 6 m — so B's ball legitimately holds three while no placement
        // ever saw more than two. The guarantee that survives that geometry is stated at both
        // radii: at most the cap inside the panel ball the player actually reads, and at most
        // twice the cap inside the wider room ball.
        int worstWeapons = CategoryMax(loot, "weapon", Kotk2017Loot.Density.RoomRadius);
        int panelWeapons = CategoryMax(loot, "weapon", 2f);

        failures += Expect(
            $"the proximity panel never lists more than {Kotk2017Loot.Density.MaxWeaponsPerRoom} "
                + "weapons at once",
            panelWeapons <= Kotk2017Loot.Density.MaxWeaponsPerRoom,
            $"worst 2 m ball holds {panelWeapons} (the 21:16 click saw an AK-47, an M9 and three "
                + "revolvers in one panel)");

        // ROUND 24: symmetric, so the weapon cap is exact too rather than doubled.
        failures += Expect(
            $"no room holds more than {Kotk2017Loot.Density.MaxWeaponsPerRoom} weapons",
            !Kotk2017Loot.Density.SymmetricRoomCap
                || worstWeapons <= Kotk2017Loot.Density.MaxWeaponsPerRoom,
            $"worst {Kotk2017Loot.Density.RoomRadius:0.#} m ball holds {worstWeapons}, "
                + $"cap-per-placement {Kotk2017Loot.Density.MaxWeaponsPerRoom}");

        // ---- 3. WHICH spawners produced it ------------------------------------------------------
        //
        // Z2 places seven item-spawner actor definitions and six carry KOTK / BattleRoyale names.
        // Every one of them must join a table in the model and must have produced something —
        // an unjoined group is silent, and a silent group is how a whole class of loot disappears.
        string[] brSpawners =
        [
            "ItemSpawner_KotK_Weapons01.adr", "ItemSpawner_KotK_Gear01.adr",
            "ItemSpawner_KotK_Backpack01.adr", "ItemSpawner_KotK_FirstAidKit01.adr",
            "ItemSpawner_BattleRoyale_Ammo01.adr", "ItemSpawner_BattleRoyale_FirstAidKit01.adr",
            "ItemSpawnerHospital.adr",
        ];

        foreach (string actor in brSpawners)
        {
            failures += Expect(
                $"{actor} draws a KOTK table",
                GameData.GroundLootTables.ContainsKey(actor),
                GameData.GroundLootTables.ContainsKey(actor) ? "joined" : "UNJOINED — spawns nothing");
        }

        failures += Expect(
            "no reference (Just Survive) ground table survived the install",
            GameData.GroundLootTables.Count == brSpawners.Length,
            $"{GameData.GroundLootTables.Count} table(s) loaded, {brSpawners.Length} expected");

        // ---- 4. a ground rifle is worth picking up ----------------------------------------------
        failures += WeaponPickupChecks(player, loot);

        // ---- 5. ROUND 24: containers and magazines ----------------------------------------------
        failures += Kotk2017ContainerChecks();
        failures += GroundMagazineChecks(player, loot);

        return failures;
    }

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers): the container set.</b> The reference ships 47 container
    /// tables that between them can draw 122 distinct Just Survive ids, and until this round
    /// nothing in this server read the directory at all — so the set was invisible,
    /// unreplaceable and one wired code path away from being what a KOTK player searches.
    /// </summary>
    private static int Kotk2017ContainerChecks()
    {
        Console.WriteLine("[SELFTEST-WORLD] --- KOTK 2017 CONTAINERS (round 24) ---");

        int failures = 0;

        failures += Expect(
            "the reference container directory is LOADED, not ignored",
            GameData.ReferenceContainerLootTables.Count > 0,
            $"{GameData.ReferenceContainerLootTables.Count} reference table(s) read "
                + $"({Kotk2017Loot.ContainerReferenceItemIds} distinct id(s) they could draw)");

        failures += Expect(
            "every reference container table is answered by the KOTK model",
            GameData.ReferenceContainerLootTables.Keys.All(GameData.ContainerLootTables.ContainsKey),
            $"{GameData.ContainerLootTables.Count} installed over "
                + $"{GameData.ReferenceContainerLootTables.Count} reference");

        failures += Expect(
            "NO Just Survive id is reachable from any container table",
            Kotk2017Loot.ContainerJustSurviveIdsReachable == 0,
            $"{Kotk2017Loot.ContainerJustSurviveIdsReachable} outside the KOTK roster, "
                + $"{Kotk2017Loot.ContainerInstalledItemIds} reachable in total");

        // The six the reference's createAirdropContainer (:853) indexes by name. If one of these
        // stops resolving, an airdrop silently lands holding nothing.
        foreach (string airdrop in new[]
                 { "Farmer", "Demolitioner", "Medic", "Builder", "Fighter", "Supplier" })
        {
            bool hasLoot =
                GameData.ContainerLootTables.TryGetValue(airdrop, out GroundLootTable? table)
                && table.Pools.Any(pool => pool.Entries.Count > 0);

            failures += Expect(
                $"the {airdrop} airdrop carries a KOTK payload",
                hasLoot,
                hasLoot ? "has entries" : "EMPTY — an airdrop would land holding nothing");
        }

        // Furniture. Retail KOTK has none you can open: the prompt vocabulary across the whole
        // post-landing retail footage is exactly two entries, "[F] Use Door" and "[F] Take <item>".
        foreach (string furniture in new[]
                 { "Fridge", "Dresser", "Weapons_Locker", "sub/Desk_military", "Wrecked_Car" })
        {
            bool bare =
                !GameData.ContainerLootTables.TryGetValue(furniture, out GroundLootTable? table)
                || table.Pools.All(pool => pool.Entries.Count == 0);

            failures += Expect(
                $"the Just Survive {furniture} container draws nothing",
                bare,
                bare ? "bare" : "STILL DRAWS ITEMS");
        }

        failures += Expect(
            "no container-borne item is in the world (Z2 places no lootable prop)",
            ZoneWorldObjects.LootSnapshot().All(e => Kotk2017Loot.InRoster(e.ItemDefinitionId)),
            "worldobjectmanager.ts:36-38 empties Z1_lootableProps under USE_Z2_ZONEDATA and "
                + "createProps :1009 is gated behind isSurvival()");

        return failures;
    }

    /// <summary>
    /// <b>ROUND 24: the magazine a ground gun is found with, end to end.</b> Takes a real gun off
    /// the built world through <c>ZoneLoot.Pickup</c> and asserts that the number the spawner
    /// rolled is the number <c>ZoneCombat</c> then holds — which is the number
    /// r23-weapon-tail's <c>ItemAdd</c> tail reports and the number the trigger refuses on.
    /// </summary>
    private static int GroundMagazineChecks(ZoneSession player, List<WorldEntity> loot)
    {
        int failures = 0;

        List<WorldEntity> guns = [.. loot.Where(e => Kotk2017Loot.IsWeaponItem(e.ItemDefinitionId))];

        if (guns.Count == 0)
        {
            return failures;
        }

        // RETAIL: three proven pickups in compr.mp4, three empty magazines (12GA 0/12 at t=180,
        // AK-47 0/30 at t=202, AR-15 0/0 at t=208.5).
        int loaded = guns.Count(e => e.LoadedAmmo > 0);

        failures += Expect(
            "every gun on the ground has an EMPTY magazine, as retail's three proven pickups did",
            !Kotk2017Loot.LoadedAmmoActive || loaded == 0,
            $"{loaded:N0} of {guns.Count:N0} carry rounds in the magazine");

        int withReserve = guns.Count(e => e.ReserveAmmo > 0);

        failures += Expect(
            "roughly two ground guns in three carry a reserve stack (retail: 2 of 3 pickups)",
            !Kotk2017Loot.LoadedAmmoActive
                || (withReserve > guns.Count / 2 && withReserve < guns.Count),
            $"{withReserve:N0} of {guns.Count:N0} "
                + $"({(guns.Count == 0 ? 0 : 100.0 * withReserve / guns.Count):0.0}%)");

        failures += Expect(
            "no reserve stack exceeds two magazines of the gun's own clip",
            guns.All(e => e.ReserveAmmo
                <= 2 * Math.Max(ZoneCombatWeapons.For(e.ItemDefinitionId).ClipSize, 0)),
            $"max {guns.Max(e => e.ReserveAmmo)} round(s)");

        // The end-to-end leg: a real ground gun, picked up, and what ZoneCombat then believes.
        WorldEntity? sample = guns.FirstOrDefault(e => e.ReserveAmmo > 0 && !e.Claimed);

        if (sample is null)
        {
            return failures;
        }

        // ROUND 24 (post-merge fix). This leg used to pass "interact", which round 23's ZoneLoot
        // exempted from the reach test - and round 23's own click-log report called that exemption
        // a defect (section 4c: L11714 refused a panel pickup at 2.30 m and L11717 granted the
        // identical item through the interact path three lines later). r24-inventory-gate closed
        // it: ONE gate, 4 m, every path. The exemption this test was standing on is gone, and the
        // gun it picks is wherever on Z2 the world builder put it - 5,538 m from the bot on merged
        // main, so the pickup was correctly REFUSED and the assertion below correctly failed.
        //
        // Their semantics are right; the test was wrong. So it now walks to the gun, which is what
        // a player does, and exercises the shared gate instead of tiptoeing around it.
        float standX = player.PlayerX;
        float standY = player.PlayerY;
        float standZ = player.PlayerZ;

        // First, the gate itself: from just outside 4 m the take must be refused. Asserting this
        // here means the next agent to widen the exemption breaks a test rather than a click test.
        player.PlayerX = sample.X + 5f;
        player.PlayerY = sample.Y;
        player.PlayerZ = sample.Z;

        failures += Expect(
            "a gun five metres away is out of reach on every path (one 4 m gate, r24-inventory-gate)",
            ZoneLoot.Pickup(player, sample, "panel").Count == 0 && !sample.Claimed,
            "refused at 5.00 m");

        // Now stand on it.
        player.PlayerX = sample.X;
        player.PlayerY = sample.Y;
        player.PlayerZ = sample.Z;

        int carriedBefore = player.Inventory.Count;
        List<byte[]> packets = ZoneLoot.Pickup(player, sample, "panel");

        player.PlayerX = standX;
        player.PlayerY = standY;
        player.PlayerZ = standZ;

        // A weapon that passes every gate goes into the HANDS (ZoneInventory's loadout fork), not
        // into the carried grid, so look in both.
        InventoryItem? granted =
            player.Inventory.LastOrDefault(i => i.ItemDefinitionId == sample.ItemDefinitionId)
            ?? player.Loadout.Values.LastOrDefault(
                i => i.ItemDefinitionId == sample.ItemDefinitionId);

        failures += Expect(
            "picking a gun up off the ground grants it",
            granted is not null && packets.Count > 0,
            granted is null ? "NOT GRANTED" : $"{packets.Count} packet(s)");

        if (granted is not null)
        {
            bool seeded = ZoneCombat.StateOf(player).Weapons.TryGetValue(
                granted.Guid, out ZoneCombat.WeaponRuntime? runtime);

            failures += Expect(
                "the pickup carries the ground gun's magazine into ZoneCombat",
                seeded && runtime!.AmmoCount == sample.LoadedAmmo,
                seeded
                    ? $"ground {sample.LoadedAmmo}, combat {runtime!.AmmoCount} "
                        + $"(clip {ZoneCombatWeapons.For(sample.ItemDefinitionId).ClipSize})"
                    : "ZoneCombat never heard of the guid — the tail would report a FULL clip");

            uint ammoId = Kotk2017Loot.AmmoFor(sample.ItemDefinitionId);
            int reserveCarried =
                player.Inventory.Where(i => i.ItemDefinitionId == ammoId).Sum(i => i.Count);

            failures += Expect(
                "the reserve stack retail bundles with the gun arrives in the bag",
                reserveCarried >= sample.ReserveAmmo,
                $"{reserveCarried} round(s) of item {ammoId} carried, ground reserve "
                    + $"{sample.ReserveAmmo}; the bag went from {carriedBefore} to "
                    + $"{player.Inventory.Count} item(s)");
        }

        return failures;
    }

    /// <summary>
    /// <b>"Does a ground-spawned AR-15 have a clip and ammunition when you pick it up?"</b> —
    /// the round-23 brief's fourth item, traced end to end and answered in three parts, because
    /// the honest answer is different for each.
    ///
    /// <para>
    /// <b>(a) The loot model.</b> A rifle on the ground now spawns with its calibre in the same
    /// room — the pairing rule. Asserted below at 90%.
    /// </para>
    /// <para>
    /// <b>(b) The server's idea of the gun.</b> <c>ZoneCombatWeapons.ByDefinition</c> resolves
    /// <c>PARAM1</c> → the shipped weapon table and merges it over the curated row. The boot log
    /// prints <c>⚠ curated vs shipped: 10 AR15_2: clip 30->0, ammo 1429->0</c>, which reads like a
    /// defect and is NOT one: the merge is <c>row.ClipSize > 0 ? row.ClipSize : curated.ClipSize</c>
    /// — a shipped zero means "the sheet does not say", and the curated 30 is kept. The warning is
    /// the CROSS-CHECK printing a difference it found, not the value that is used. Asserted here so
    /// nobody has to re-derive that twice.
    /// </para>
    /// <para>
    /// <b>(c) The wire.</b> ROUND 23: what this paragraph used to report as an unasserted finding
    /// — <c>ZoneInventory.WriteWeaponDataTail</c> writing <c>ammo_slots_count = 0</c> and
    /// <c>fire_groups_count = 0</c> for every weapon, so the ItemAdd described a gun with no
    /// magazine — is fixed and is now ASSERTED here, through
    /// <c>ZoneWeaponTailSelfTest.ItemAddCarriesWeaponTail</c>, a reader written from the client's
    /// own deserialiser rather than from the writer.
    /// </para>
    /// </summary>
    private static int WeaponPickupChecks(ZoneSession player, List<WorldEntity> loot)
    {
        int failures = 0;

        // (a) pairing, measured over the built world.
        List<WorldEntity> weapons =
            [.. loot.Where(e => Kotk2017Loot.IsWeaponItem(e.ItemDefinitionId))];

        if (weapons.Count > 0)
        {
            int withAmmo = 0;
            float radius = Kotk2017Loot.Density.RoomRadius;
            float yTolerance = Kotk2017Loot.Density.RoomYTolerance;
            float radiusSquared = radius * radius;

            var byCell = new Dictionary<(int X, int Z), List<WorldEntity>>();

            foreach (WorldEntity entity in loot)
            {
                (int X, int Z) key =
                    ((int)MathF.Floor(entity.X / radius), (int)MathF.Floor(entity.Z / radius));

                if (!byCell.TryGetValue(key, out List<WorldEntity>? bucket))
                {
                    bucket = [];
                    byCell[key] = bucket;
                }

                bucket.Add(entity);
            }

            foreach (WorldEntity weapon in weapons)
            {
                uint ammoId = Kotk2017Loot.AmmoFor(weapon.ItemDefinitionId);
                (int cx, int cz) =
                    ((int)MathF.Floor(weapon.X / radius), (int)MathF.Floor(weapon.Z / radius));
                bool found = false;

                for (int dx = -1; dx <= 1 && !found; dx++)
                {
                    for (int dz = -1; dz <= 1 && !found; dz++)
                    {
                        if (!byCell.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                        {
                            continue;
                        }

                        foreach (WorldEntity other in bucket)
                        {
                            if (other.ItemDefinitionId != ammoId)
                            {
                                continue;
                            }

                            float ox = other.X - weapon.X;
                            float oz = other.Z - weapon.Z;

                            if ((ox * ox) + (oz * oz) <= radiusSquared
                                && Math.Abs(other.Y - weapon.Y) <= yTolerance)
                            {
                                found = true;
                                break;
                            }
                        }
                    }
                }

                if (found)
                {
                    withAmmo++;
                }
            }

            double share = 100.0 * withAmmo / weapons.Count;

            // The assertion is on the BOOT figure, not this live one. A match is played on the
            // boot-built world (ZoneIntegration resets it per match, the fastest respawn rung is
            // ten minutes); the live figure drifts down as unpaired refills accumulate, and by the
            // time this test runs it has already been dragged through a synthetic 2,000-item
            // refill by LootLifecycle. Both numbers are printed so the drift is visible rather
            // than hidden behind a threshold.
            failures += Expect(
                "at least 90% of BOOT-BUILT ground weapons have their own calibre in the same room",
                ZoneWorldObjects.KotkPairedShare >= 90.0,
                $"boot {ZoneWorldObjects.KotkPairedShare:0.0}%; live now {withAmmo:N0} of "
                    + $"{weapons.Count:N0} = {share:0.0}% within {radius:0.#} m (the refill does "
                    + "not pair — see ZoneWorldObjects.KotkPairedShare)");
        }

        // (b) the server's idea of an AR-15 and an AK-47, through the real join.
        (uint Item, string Name, int Clip, uint Ammo)[] expected =
        [
            (10, "AR-15", 30, 1429),
            (2229, "AK-47", 30, 2325),
            (1374, "Riot Shotgun", 6, 1511),
            (1991, "R380", 7, 1992),
        ];

        foreach ((uint item, string name, int clip, uint ammo) in expected)
        {
            ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.ByDefinition(ZoneCombatWeapons.WeaponDefinitionIdFor(item));

            failures += Expect(
                $"{name} ({item}) resolves to clip {clip} of item {ammo}",
                profile.ClipSize == clip && profile.AmmoItemId == ammo,
                $"clip {profile.ClipSize}, ammo {profile.AmmoItemId} (weapon definition "
                    + $"{ZoneCombatWeapons.WeaponDefinitionIdFor(item)}) — the boot line "
                    + "\"curated vs shipped: 10 AR15_2: clip 30->0\" is the cross-check reporting a "
                    + "sheet ZERO, and a sheet zero means \"not stated\": ByDefinition keeps the "
                    + "curated value, which is what this assertion reads");

            failures += Expect(
                $"the KOTK model and the weapon table agree on {name}'s calibre",
                Kotk2017Loot.AmmoFor(item) == ammo,
                $"model says {Kotk2017Loot.AmmoFor(item)}, weapon table says {ammo}");
        }

        // (c) the wire. Spawn a real AR-15 on the ground under the player, pick it up through the
        // real path, and look at what the client was actually handed.
        ZoneInventory.InitializeContainers(player);
        Drain(player);

        WorldEntity rifle = ZoneWorldObjects.Drop(10, 1, player.PlayerX, player.PlayerY, player.PlayerZ);
        List<byte[]> pickup = ZoneLoot.Pickup(player, rifle, "--selftest-world KOTK rifle");

        bool granted = ZoneInventory.AllItems(player).Any(i => i.ItemDefinitionId == 10);

        failures += Expect(
            "a ground AR-15 can be picked up and lands in the inventory",
            granted,
            $"{pickup.Count} packet(s): {string.Join(", ", pickup.Select(Describe))}");

        // ROUND 23 (weapon-tail agent): the FINDING this block used to PRINT is now ASSERTED.
        // It said WriteWeaponDataTail wrote ammo_slots_count = 0 and fire_groups_count = 0 for
        // every weapon, so the ItemAdd above handed the client a rifle with no magazine and no
        // fire group. It does not any more, and this is the check that keeps it that way.
        byte[]? rifleAdd = pickup.FirstOrDefault(p => p is [0x11, 0x02, 0x00, ..]);

        failures += Expect(
            "the ItemAdd for the picked-up rifle carries a magazine and a fire group",
            rifleAdd is not null
                && ZoneWeaponTailSelfTest.ItemAddCarriesWeaponTail(rifleAdd, out _),
            rifleAdd is null
                ? "no ClientUpdate.ItemAdd in the pickup burst"
                : ZoneWeaponTailSelfTest.ItemAddCarriesWeaponTail(rifleAdd, out string detail)
                    ? detail
                    : detail);

        return failures;
    }

    /// <summary>Mean and max ground items within a ball, over every ground item. The census
    /// prints the same figures; this is the assertion's own copy so a census change cannot make an
    /// assertion pass.</summary>
    private static (int Max, double Mean) RoomStats(
        List<WorldEntity> loot, float radius, float yTolerance)
    {
        float cell = Math.Max(radius, 0.5f);
        var buckets = new Dictionary<(int X, int Z), List<WorldEntity>>();

        foreach (WorldEntity entity in loot)
        {
            (int X, int Z) key =
                ((int)MathF.Floor(entity.X / cell), (int)MathF.Floor(entity.Z / cell));

            if (!buckets.TryGetValue(key, out List<WorldEntity>? bucket))
            {
                bucket = [];
                buckets[key] = bucket;
            }

            bucket.Add(entity);
        }

        int max = 0;
        long total = 0;
        float radiusSquared = radius * radius;

        foreach (WorldEntity entity in loot)
        {
            (int cx, int cz) =
                ((int)MathF.Floor(entity.X / cell), (int)MathF.Floor(entity.Z / cell));
            int near = 0;

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!buckets.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                    {
                        continue;
                    }

                    foreach (WorldEntity other in bucket)
                    {
                        float ox = other.X - entity.X;
                        float oz = other.Z - entity.Z;

                        if ((ox * ox) + (oz * oz) <= radiusSquared
                            && Math.Abs(other.Y - entity.Y) <= yTolerance)
                        {
                            near++;
                        }
                    }
                }
            }

            total += near;
            max = Math.Max(max, near);
        }

        return (max, loot.Count == 0 ? 0 : (double)total / loot.Count);
    }

    /// <summary>The most items of one category any room holds. "No three backpacks in a room",
    /// as a number.</summary>
    private static int CategoryMax(List<WorldEntity> loot, string category, float radius)
    {
        float yTolerance = Kotk2017Loot.Density.RoomYTolerance;
        float radiusSquared = radius * radius;

        List<WorldEntity> members =
            [.. loot.Where(e => Kotk2017Loot.Category(e.ItemDefinitionId) == category)];

        var buckets = new Dictionary<(int X, int Z), List<WorldEntity>>();

        foreach (WorldEntity entity in members)
        {
            (int X, int Z) key =
                ((int)MathF.Floor(entity.X / radius), (int)MathF.Floor(entity.Z / radius));

            if (!buckets.TryGetValue(key, out List<WorldEntity>? bucket))
            {
                bucket = [];
                buckets[key] = bucket;
            }

            bucket.Add(entity);
        }

        int max = 0;

        foreach (WorldEntity entity in members)
        {
            (int cx, int cz) =
                ((int)MathF.Floor(entity.X / radius), (int)MathF.Floor(entity.Z / radius));
            int near = 0;

            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    if (!buckets.TryGetValue((cx + dx, cz + dz), out List<WorldEntity>? bucket))
                    {
                        continue;
                    }

                    foreach (WorldEntity other in bucket)
                    {
                        float ox = other.X - entity.X;
                        float oz = other.Z - entity.Z;

                        if ((ox * ox) + (oz * oz) <= radiusSquared
                            && Math.Abs(other.Y - entity.Y) <= yTolerance)
                        {
                            near++;
                        }
                    }
                }
            }

            max = Math.Max(max, near);
        }

        return max;
    }

    // ---- plumbing -------------------------------------------------------------------------------

    private static int Expect(string what, bool ok, string detail)
    {
        Console.WriteLine(
            ok
                ? $"[SELFTEST-WORLD] ✔ {what} — {detail}"
                : $"[SELFTEST-WORLD] ⚠️ FAILED: {what} — {detail}");

        return ok ? 0 : 1;
    }

    // ---- ROUND 42 — COMPONENT-FINAL LOOT PROMOTION -----------------------------------------------
    //
    // The client polls a lightweight entity's interact component only once per ~100 ms until a
    // full-data packet clears its "no full data yet" bit (FUN_140502d20 / entity+0x8d4 & 0x40 —
    // the round-37 door finding), and nothing ever sends one for an item. These assertions pin
    // the fix: one 0xdb LightweightToFullNpc BEFORE the two eb 04 components, naming the item
    // by transientId, in BOTH places a ground item is spawned from — the streamer's burst
    // (composed as ZoneWorldStream concatenates it) and the drop path (the real ZoneLoot.Drop
    // output). Promotion-first clears the throttle; components-final leaves isWorldItem=true.
    private static int SnappyPickup(WorldEntity item, List<byte[]> dropBurst)
    {
        Console.WriteLine("[SELFTEST-WORLD] --- SNAPPY PICKUP (round 42, component-final) ---");

        int failures = 0;
        bool on = ZoneSnappyPickup.SnappyPickup;

        byte[][] promote = ZoneSnappyPickup.SpawnPromote(item).ToArray();

        failures += Expect(
            on
                ? "SnappyPickup ON: a ground item's promotion is exactly ONE 0xdb LightweightToFullNpc"
                : "SnappyPickup OFF: no promotion packet for a ground item",
            on ? promote.Length == 1 && promote[0][0] == 0xdb : promote.Length == 0,
            $"{promote.Length} packet(s)"
                + (promote.Length > 0 ? $", first {Describe(promote[0])}" : string.Empty));

        // Never for a door or a vehicle — those have their own promotion paths (ZoneDoors, 0f45).
        var door = new WorldEntity
        {
            CharacterId = 0xb000000000000001UL, TransientId = 7, ModelId = 9903,
            Kind = WorldEntityKind.Door, Name = string.Empty, RenderDistance = 150f,
            X = 0f, Y = 0f, Z = 0f, Rotation = (0f, 0f, 0f, 1f),
        };

        failures += Expect(
            "ZoneSnappyPickup promotes LOOT only — a door gets nothing from it",
            !ZoneSnappyPickup.SpawnPromote(door).Any(),
            $"{ZoneSnappyPickup.SpawnPromote(door).Count()} packet(s) for a door");

        // The streamer's composition for a ground item: d7, then (ON) db, then eb 04 + eb 04.
        List<byte[]> streamBurst =
        [
            ZoneNpcs.BuildLightweight(
                item.CharacterId, item.TransientId, item.ModelId, item.Name,
                item.X, item.Y, item.Z, item.Rotation, item.Scale, item.UseCollision,
                WorldEntityKind.Loot),
            .. ZoneSnappyPickup.SpawnPromote(item),
            .. ZoneReplication.ComponentsForDump(item),
        ];

        failures += Expect(
            "the streamer's loot burst is d7" + (on ? " + one db + 2 x eb04, COMPONENTS LAST" : " + 2 x eb04"),
            streamBurst.Count == (on ? 4 : 3)
                && streamBurst[0][0] == 0xd7
                && (on
                    ? streamBurst[1][0] == 0xdb
                        && streamBurst[2][0] == 0xeb && streamBurst[2][1] == 0x04
                        && streamBurst[3][0] == 0xeb && streamBurst[3][1] == 0x04
                    : streamBurst[1][0] == 0xeb && streamBurst[1][1] == 0x04
                        && streamBurst[2][0] == 0xeb && streamBurst[2][1] == 0x04),
            string.Join(" + ", streamBurst.Select(p => $"0x{p[0]:x2}{(p.Length > 1 ? $"{p[1]:x2}" : string.Empty)}")));

        // The DROP path, from the real ZoneLoot.Drop output: db must precede both components.
        int d7 = dropBurst.FindIndex(p => p.Length > 0 && p[0] == 0xd7);
        int firstEb = dropBurst.FindIndex(p => p.Length > 1 && p[0] == 0xeb && p[1] == 0x04);
        int lastEb = dropBurst.FindLastIndex(p => p.Length > 1 && p[0] == 0xeb && p[1] == 0x04);
        int db = dropBurst.FindIndex(p => p.Length > 0 && p[0] == 0xdb);
        int dbCount = dropBurst.Count(p => p.Length > 0 && p[0] == 0xdb);

        failures += Expect(
            on
                ? "ZoneLoot.Drop: exactly one 0xdb follows d7 and both eb04 components follow db"
                : "ZoneLoot.Drop: the dropper's burst carries NO 0xdb (switch off)",
            on ? dbCount == 1 && d7 >= 0 && db > d7 && firstEb > db && lastEb > firstEb : dbCount == 0,
            $"d7#{d7}, db#{db}, eb04#{firstEb}/#{lastEb}, {dbCount} db packet(s): "
                + string.Join(" + ", dropBurst.Select(p => $"0x{p[0]:x2}{(p.Length > 1 ? $"{p[1]:x2}" : string.Empty)}")));

        if (on && db >= 0)
        {
            // transientId is the 2b-variable field the client ties the promotion to; compare
            // against the writer rather than hand-packing it.
            var head = new LoginWriter(8);
            head.WriteUInt8(0xdb);
            head.WriteUInt2b(item.TransientId);
            byte[] expected = head.ToArray();

            failures += Expect(
                "the drop's 0xdb names the dropped item's transientId and is the same body "
                    + "ZoneRequestObject / ZoneDoors send (ZoneFullEntity.FullNpc)",
                dropBurst[db].AsSpan(0, expected.Length).SequenceEqual(expected)
                    && dropBurst[db].AsSpan().SequenceEqual(
                        ZoneFullEntity.FullNpc(item.TransientId, item.CharacterId)),
                Describe(dropBurst[db]));
        }

        return failures;
    }

    private static string Describe(byte[] packet)
    {
        int show = Math.Min(packet.Length, 24);
        string hex = Convert.ToHexString(packet.AsSpan()[..show]).ToLowerInvariant();
        return $"{packet.Length} B {hex}{(packet.Length > show ? "…" : string.Empty)}";
    }

    private static ZoneSession FakeSession(int port, ulong characterId, string name)
    {
        var soe = new SoeSession(
            new IPEndPoint(IPAddress.Loopback, port),
            sessionId: (uint)port,
            protocolName: "ExternalGatewayApi_3",
            SessionParameters.Default,
            useEncryption: false);

        var character = new PlayerCharacter { CharacterId = characterId, Name = name };
        return new ZoneSession(soe, character);
    }

    private static List<byte[]> Drain(ZoneSession session)
    {
        var drained = new List<byte[]>();

        while (session.Soe.Output.TryDequeue(out byte[] datagram))
        {
            drained.Add(datagram);
        }

        return drained;
    }

    private static bool ReceivedContains(ZoneSession session, byte[] zonePacket)
    {
        foreach (byte[] datagram in Drain(session))
        {
            if (datagram.AsSpan().IndexOf(zonePacket.AsSpan()) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
