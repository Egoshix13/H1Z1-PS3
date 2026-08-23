using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// AddLightweightNpc (0xd7) — puts an entity in the world.
///
/// <para>
/// The world has been empty this whole time, and not because anything was broken: the server
/// simply never sent an entity-spawn packet. The client names four of them —
/// <c>AddLightweightPc</c> (0xd6), <c>AddLightweightNpc</c> (0xd7),
/// <c>AddLightweightVehicle</c> (0xd8), <c>AddProxiedObject</c> (0xd9) — all anchored in the
/// opcode map, and this server sends none. Nothing populates a world until one of them does.
/// </para>
///
/// <para>
/// <b>Model ids are the one borrowed value here.</b> 9634 and 9469 come from the reference's
/// <c>ModelIds</c> enum, which targets the 2016 client rather than this 2017 KOTK build. Model
/// ids index the same asset packs and are stable across those versions as far as anything here
/// shows, but that is an assumption and it is the first thing to suspect if an entity spawns
/// invisible or as a placeholder. A wrong id should still produce a positioned entity — so
/// "nothing at all appears" and "the wrong thing appears" point at different causes.
/// </para>
/// </summary>
internal static class ZoneNpcs
{
    /// <summary>
    /// <b>OFF-SWITCH (round 22, loot-reachability) — the three shared-body fields the reference implementation's
    /// live capture and the TS-1087 reference BOTH disagree with us about.</b>
    ///
    /// <para>
    /// True (default): write the values below. False: byte-for-byte the round-21 body, which is
    /// what every dump before this branch contains. It is ONE switch on purpose — the loot-system
    /// report's recommendation was "change all of them in one commit, name the dump deltas, and
    /// click-test doors and loot together", because three separate levers on one shared writer is
    /// three ways to half-apply a fix and not know which half is live.
    /// </para>
    ///
    /// <para><b>The three, each proven twice — once on the reference implementation's wire, once in the reference's source.</b></para>
    /// <list type="number">
    /// <item>
    /// <b><c>unknownFloatVector4</c> = (1,1,1,1)</b>, for EVERY lightweight body (0xd7 and the
    /// 0xd8 vehicle that shares it). We wrote (0,0,0,0).
    /// <br/>Capture: <b>61 of 61</b> <c>AddLightweightNpc</c> in <c>game_clean.pcapng</c> carry
    /// (1,1,1,1) — the 47 doors, the 13 null/dummy entities and the reference's own parachute model — plus
    /// <b>6 of 6</b> <c>AddLightweightVehicle</c>
    /// (<c>out/wave20260820-r22/loot-system/analysis/npc.py</c>, re-runnable).
    /// <br/>Source: <c>ClientProtocol_1087/shared.ts:1319</c> gives the field
    /// <c>defaultValue: [1, 1, 1, 1]</c> and NOTHING in the reference server ever overrides it, so
    /// every entity the reference server sends carries the schema default. (0,0,0,0) was ours alone.
    /// </item>
    /// <item>
    /// <b><c>flags2</c> = 16 (0x10) on DOORS</b>, and only doors. We wrote 0.
    /// <br/>Capture: <b>47 of 47</b> live entities — all of them doors — carry
    /// <c>flags2 = 16</c>; the 13 dummies and the parachute carry 0.
    /// <br/>Source: bit 4 of <c>flags2</c> is named <c>projectileCollision</c>
    /// (<c>shared.ts:1365</c>) and <c>doorentity.ts:193</c> sets
    /// <c>this.flags.projectileCollision = 1</c> in the constructor. 1 &lt;&lt; 4 = 16. The two
    /// numbers are the same fact from two directions: <b>bullets stop at a door.</b>
    /// <br/>Ground loot is deliberately NOT given it: the reference's
    /// <c>worldobjectmanager.ts:809</c> sets <c>projectileCollision</c> on a loot object only for
    /// <c>FUEL_ETHANOL</c>/<c>FUEL_BIOFUEL</c> (which also become explosives), and the capture has
    /// no loot entity at all to argue with. A tin of beans does not stop a bullet.
    /// </item>
    /// <item>
    /// <b><c>positionUpdateType</c> = 1 on DOORS</b>, and only doors. We wrote 0.
    /// <br/>Capture: <b>47 of 47</b> doors carry 1.
    /// <br/>Source: <c>doorentity.ts:192</c> — <c>this.positionUpdateType =
    /// PositionUpdateType.MOVABLE</c>. A door's leaf is moved by the server when it swings, which
    /// is exactly what the field means (<c>shared.ts:1334</c>: "determine if npc is moving with
    /// the positionUpdate"). Loot keeps 0 —
    /// <c>ItemObject</c> never overrides <c>BaseLightweightCharacter</c>'s <c>STATIC</c>.
    /// <br/>This is NOT a breach of law 4 ("never spread a live positionUpdate into a decorative
    /// entity"): that law is about SENDING <c>PlayerUpdatePosition</c> for a prop. This is a
    /// declaration in the spawn packet, and it is what the captured reference server declares.
    /// </item>
    /// </list>
    ///
    /// <para>
    /// <b>The fourth deviation, <c>nameId</c>, is NOT changed here and that is deliberate.</b> All
    /// 61 captured samples read 0 — and all 61 are doors, which have no name, so the capture
    /// agrees with us for a reason that says nothing about loot. the reference's
    /// <c>worldobjectmanager.ts:804</c> does set <c>lootObj.nameId = itemDef.NAME_ID</c> for ground
    /// items specifically, but the capture contains <b>no loot entity whatsoever</b> (the reference's recorded
    /// player was in the skydive at y ~ 1500 for all 37 s of in-world capture), so the wire has
    /// nothing to say. <c>nameId</c> is what the client resolves for the floating interaction
    /// label; a wrong id puts a wrong word under the player's crosshair on every item in the world.
    /// Guessing it is worse than leaving it, and it is cosmetic either way. It stays on the
    /// next-capture checklist.
    /// </para>
    /// </summary>
    internal static readonly bool CaptureNpcBodyBytes = true;

    /// <summary><c>unknownFloatVector4</c> when <see cref="CaptureNpcBodyBytes"/> is on: the 1087
    /// schema's own default and 61/61 + 6/6 of the capture.</summary>
    private const float CaptureUnknownFloatVector4 = 1f;

    /// <summary>
    /// <b><c>flags2</c> bit 4 IS THE CLIENT'S GENERAL "COLLIDABLE" SWITCH ON 1087 — not merely
    /// projectile collision. This is the round-23 finding, and it is why the player ran through
    /// closed doors.</b>
    ///
    /// <para>
    /// Ghidra, read-only, 2026-08-20 (dumps under
    /// <c>out/wave20260820-r23/world-fidelity/analysis/</c>):
    /// </para>
    /// <list type="number">
    /// <item>
    /// The <c>AddLightweightNpc</c> apply <c>FUN_140515c80</c> keeps the three flag bytes at
    /// <c>pkt+0x1a8</c> / <c>+0x1a9</c> / <c>+0x1aa</c> (flags1/flags2/flags3) and, for bit 4 of
    /// flags2, calls <c>FUN_140534520(entity, *(byte*)(pkt+0x1a9) &gt;&gt; 4 &amp; 1)</c>
    /// (<c>FUN_140515c80.txt</c>).
    /// </item>
    /// <item>
    /// <c>FUN_140534520(entity, bool)</c> writes <c>entity+0x8ce</c> bit 3, then fetches the
    /// entity's actor through vtable <c>+0x60</c> and calls <c>FUN_14145a640(actor, bool)</c> and
    /// <c>FUN_140533310(sub, bool)</c>, and finally the enable/disable vtable pair
    /// <c>+0xc0</c>/<c>+0xb8</c> on the embedded object at <c>entity+0x1f8</c>
    /// (<c>FUN_140534520.txt</c>). It is a collision enable, not a bullet filter.
    /// </item>
    /// <item>
    /// The decisive one: <c>FUN_140534520</c> has four callers, and one of them is the per-entity
    /// Character sub-dispatcher <c>FUN_140511f60</c> at <b><c>case 0x1d</c></b> — which builds a
    /// descriptor with <c>base = 0x0f, sub = 0x1e</c> and hands the packet's bool straight to it.
    /// <c>0x1e000f00</c> is registered as <b><c>cCharacterPacketIdSetCollidable</c></b>
    /// (<c>out/door_packet_handler.c</c>). <b>flags2 bit 4 at spawn and
    /// <c>Character.SetCollidable</c> on the wire are the SAME function.</b>
    /// (<c>callers_140534520.txt</c>.)
    /// </item>
    /// </list>
    ///
    /// <para>
    /// h1emu's schema name for the bit is <c>projectileCollision</c> (<c>shared.ts:1365</c>) and
    /// <c>doorentity.ts:193</c> sets it — so the reference implementation's 47/47 captured doors carry 16 for a
    /// reason he did not have to know. On the 2017 client that same bit is what makes a door
    /// stop a PLAYER. Before round 22 this server wrote <c>flags2 = 0</c> on every door, which is
    /// <c>SetCollidable(false)</c>: the door rendered, and the player walked through it, and the
    /// client's interaction ray — which is a physics ray — never hit it, so there was no
    /// <c>[F] Use Door</c> prompt and not one <c>Command.InteractionString</c> in the entire
    /// 21:16-21:21 session. One bit, both symptoms.
    /// </para>
    /// </summary>
    internal const byte Collidable = 1 << 4;

    /// <summary>
    /// The name this bit had before round 23 proved what it does. Kept as an alias so the r22
    /// reasoning above still reads, and so nothing silently changes meaning under a reader who
    /// knows the old name. Same bit, same 16.
    /// </summary>
    internal const byte ProjectileCollision = Collidable;

    /// <summary>
    /// <b>Doors are solid.</b> Independent of <see cref="CaptureNpcBodyBytes"/> on purpose:
    /// that switch is capture-PARITY, a thing somebody may reasonably flip to reproduce a dump,
    /// and it must not be able to take the collision off a door as a side effect. Whoever turns
    /// doors soft has to say so here.
    ///
    /// <para>
    /// OFF restores <c>flags2 = 0</c> on doors — i.e. the pre-round-22 wire and the walk-through
    /// behaviour. Both this and <see cref="CaptureNpcBodyBytes"/> must be off to get the
    /// round-21 door bytes back byte for byte.
    /// </para>
    /// </summary>
    internal static readonly bool DoorsCollidable = true;

    /// <summary>Reference <c>ModelIds.ZOMBIE_MALE_WALKER</c>.</summary>
    private const uint ZombieMaleWalker = 9634;

    /// <summary>Reference <c>ModelIds.SURVIVOR_MALE_HEAD_01</c>.</summary>
    private const uint SurvivorMaleHead01 = 9469;

    /// <summary>
    /// Reference <c>ModelIds.LOOT_BAG_CLEAN</c>. Ground loot is not a separate packet — it is an
    /// NPC wearing a bag model. That is why entity spawning was the blocker for items on the
    /// ground as well as for characters.
    /// </summary>
    private const uint LootBagClean = 9391;

    /// <summary>
    /// Guid high nibble kept distinct from the item guids in <see cref="ZoneAccountItems"/> and
    /// <see cref="ZoneCharacterEquipment"/> (0x4...), so an entity id can never collide with an
    /// item id. They share a namespace as far as the client is concerned.
    /// </summary>
    private const ulong GuidBase = 0x5000000000000000UL;

    /// <summary>
    /// Placed relative to the Z2 spawn in <see cref="ZoneWorldTransfer"/>. Close enough to be in
    /// view on arrival without standing inside the player — an entity spawned at the player's
    /// own position is easy to miss entirely.
    /// </summary>
    private static readonly (float X, float Y, float Z, uint Model, string Name)[] Spawns =
    [
        (-32.26f - 4f,  33.4f, 290.21f + 6f,  SurvivorMaleHead01, "Survivor"),
        (-32.26f + 4f,  33.4f, 290.21f + 6f,  ZombieMaleWalker,   "Walker"),
        (-32.26f,       33.4f, 290.21f + 10f, ZombieMaleWalker,   "Walker"),

        // Ground loot, close in so it is unmistakable. These are not pickable yet — the
        // interaction packets are a separate system — but they establish that item entities
        // place and render, which is what the loot system will be built on.
        (-32.26f - 2f,  33.4f, 290.21f + 3f,  LootBagClean,       "Loot"),
        (-32.26f + 2f,  33.4f, 290.21f + 3f,  LootBagClean,       "Loot"),
    ];

    public static List<byte[]> Build()
    {
        var packets = new List<byte[]>(Spawns.Length);

        for (int i = 0; i < Spawns.Length; i++)
        {
            (float x, float y, float z, uint model, string name) = Spawns[i];

            // transientId is the short per-zone handle the client uses in position and
            // interaction traffic. It must be non-zero and unique within the zone; 0 reads as
            // "no entity" in the packets that reference one.
            packets.Add(Build(GuidBase + (ulong)i + 1, (uint)(i + 1), model, name, x, y, z));
        }

        return packets;
    }

    /// <summary>
    /// The full form of every entity <see cref="Build"/> placed, in the same order and from the
    /// same table. Ids are derived here rather than passed in for a reason: a full entity is
    /// matched to its lightweight one by transientId, and two lists that could drift apart would
    /// silently promote the wrong entity.
    /// </summary>
    /// <summary>
    /// Whether a guid belongs to an NPC this server placed — bodies and loot bags alike. The
    /// high nibble carries the entity kind (items 0x4, NPCs 0x5, vehicles 0x6), so no registry
    /// is needed and a guid from another family cannot be mistaken for one of these.
    /// </summary>
    public static bool IsNpc(ulong guid) =>
        guid > GuidBase && guid <= GuidBase + (ulong)Spawns.Length;

    /// <summary>
    /// Whether a guid is one of the loot bags rather than a body. Decided by MODEL rather than
    /// by a separate list, so the two can never disagree about which entities are lootable.
    /// </summary>
    public static bool IsLoot(ulong guid) =>
        IsNpc(guid) && Spawns[(int)(guid - GuidBase - 1)].Model == LootBagClean;

    /// <summary>Where a placed entity stands, for range checks.</summary>
    public static bool TryGetPosition(ulong guid, out float x, out float y, out float z)
    {
        if (IsNpc(guid))
        {
            (x, y, z, _, _) = Spawns[(int)(guid - GuidBase - 1)];
            return true;
        }

        (x, y, z) = (0f, 0f, 0f);
        return false;
    }

    public static List<byte[]> BuildFull()
    {
        var packets = new List<byte[]>(Spawns.Length);

        for (int i = 0; i < Spawns.Length; i++)
        {
            packets.Add(ZoneFullEntity.FullNpc((uint)(i + 1), GuidBase + (ulong)i + 1));
        }

        return packets;
    }

    private static byte[] Build(
        ulong characterId, uint transientId, uint actorModelId, string name,
        float x, float y, float z)
    {
        var w = new PacketWriter(512);
        w.WriteUInt8(0xd7);
        WriteLightweightBody(w, characterId, transientId, actorModelId, name, x, y, z);
        return w.ToArray();
    }

    /// <summary>
    /// The same 0xd7 packet, for entities that come from world DATA rather than the table above
    /// — see <see cref="ZoneWorldObjects"/>. It is the identical writer with the rotation, scale
    /// and useCollision fields exposed, because ground loot and doors are placed with real ones:
    /// a door drawn at identity rotation stands across its own doorway, and on 1087 useCollision
    /// carries the door-definition id without which the door cannot animate at all.
    ///
    /// <para>
    /// Deliberately the SAME <see cref="WriteLightweightBody"/> the hardcoded entities use. Five
    /// entities built from it render in-world; a second writer for "world" entities would be a
    /// second chance to get a field wrong, and this protocol does not report field errors.
    /// </para>
    /// </summary>
    /// <param name="kind">
    /// What the entity IS, so the two fields the captured reference server sets per-kind can be set here
    /// instead of at four call sites. <c>null</c> keeps the pre-round-22 values (0/0) and is what
    /// anything that does not come from world data gets. See <see cref="CaptureNpcBodyBytes"/>.
    /// </param>
    public static byte[] BuildLightweight(
        ulong characterId, uint transientId, uint actorModelId, string name,
        float x, float y, float z,
        (float X, float Y, float Z, float W) rotation,
        (float X, float Y, float Z, float W) scale,
        uint useCollision,
        WorldEntityKind? kind = null)
    {
        // A DOOR, and nothing else, carries the collidable bit and MOVABLE — capture 47/47 on
        // both, doorentity.ts:192-193 on both. Loot and vehicles keep 0 (a vehicle's own writer
        // passes positionUpdateType: 1 itself, in ZoneVehicles.Build).
        //
        // ROUND 23: the two are no longer one switch. positionUpdateType is capture parity;
        // flags2 bit 4 is COLLISION (see ZoneNpcs.Collidable) and answers to its own switch, so
        // that reverting a dump-parity experiment cannot quietly make doors walk-through again.
        bool isDoor = kind == WorldEntityKind.Door;

        // ROUND 27 — ONE FIELD, ONE SWITCH (door-render). MOVABLE tells the client the SERVER
        // drives this entity's transform, and neither server ever sends a door a position update:
        // the 2017 client animates the swing itself. ZoneDoors.StaticDoorPositionUpdateType is the
        // experiment for "the swing teleports between angles" and is DEFAULT OFF, because 1 is
        // what the reference sends. See ZoneDoors for the reasoning.
        bool movable = CaptureNpcBodyBytes && isDoor
            && !ZoneDoors.StaticDoorPositionUpdateType;

        bool solid = DoorsCollidable && isDoor;

        var w = new PacketWriter(512);
        w.WriteUInt8(0xd7);
        WriteLightweightBody(
            w, characterId, transientId, actorModelId, name, x, y, z,
            positionUpdateType: movable ? (byte)1 : (byte)0,
            rotation: rotation, scale: scale, useCollision: useCollision,
            flags2: solid ? Collidable : (byte)0);
        return w.ToArray();
    }

    /// <summary>
    /// The lightweight entity body, shared by <c>AddLightweightNpc</c> (0xd7) and
    /// <c>AddLightweightVehicle</c> (0xd8).
    ///
    /// <para>
    /// Sharing it is not a tidiness choice — the reference defines both packets against the same
    /// <c>lightWeightNpcSchema</c>, so they are the same structure by construction and a vehicle
    /// is that body plus a tail. An earlier version of this file argued the opposite and wrote
    /// the vehicle body out longhand from the 1087 schema's own vehicle entry. That entry is
    /// missing this body's last eight fields, so the vehicle packet was short and the client
    /// dropped it in silence while the identical NPC body rendered.
    /// </para>
    /// <para>
    /// This body is <b>empirically verified</b>: five entities built from it render in-world.
    /// That makes it a far better foundation for the vehicle packet than a schema entry whose
    /// author left a <c>//missing</c> comment in it.
    /// </para>
    /// </summary>
    /// <param name="vehicleId">
    /// Which vehicle definition the client should instantiate. <b>0 for anything that is not a
    /// vehicle</b> — it is what tells the client this entity is a car rather than a prop wearing
    /// a car model, and a vehicle sent with 0 gets no physics and no seats.
    /// </param>
    /// <param name="positionUpdateType">
    /// 0 for a static entity, 1 for one whose position the server drives. The reference sets 1
    /// on every vehicle and base entity it spawns.
    /// </param>
    /// <param name="rotation">
    /// Quaternion for anything placed from world data (doors and loot are euler-converted, see
    /// ZoneWorldObjects.EulerToQuaternion); the file's raw four floats for vehicles, which is
    /// what the reference sends for those. Defaults to identity, which is what every caller sent
    /// before world data existed — so the hardcoded entities' bytes are unchanged.
    /// </param>
    /// <param name="scale">
    /// Doors carry a real scale in Z2_doors.json. Defaults to unit scale.
    /// </param>
    /// <param name="useCollision">
    /// ⚠️ NOT collision on 1087 for a door. The AddLightweightNpc consumer (FUN_140515c80) reads
    /// this slot as the Doors.txt door-DEFINITION id and only creates the client-side door
    /// animation component when it is &gt; 0 — without it Character.DoorState is a silent no-op
    /// (out/doorstate_native_swing_20260814.c §3, quoted at doorentity.ts:236-243).
    ///
    /// <para>
    /// The default stays 1, because that is the value the five hardcoded entities rendered with
    /// and this parameter must not change their bytes. The reference's schema default is 0
    /// (ClientProtocol_1087/shared.ts:1407) and world loot is sent 0 for that reason — a
    /// non-zero id on a tin of beans would build a door component on it.
    /// </para>
    /// <para>
    /// ⚠️ <b>ROUND 23 CORRECTION.</b> Earlier versions of this comment said the default 1 made
    /// the hardcoded entities "solid rather than something to walk through". <b>That was wrong
    /// and it sent the round-22 door hunt down the wrong road.</b> This slot does nothing but
    /// gate the door component; collision is <c>flags2</c> bit 4
    /// (<see cref="Collidable"/>). The five static-view NPCs are sent <c>flags2 = 0</c> and are
    /// therefore NOT solid — which nobody has ever needed them to be, but say it out loud rather
    /// than let the next reader inherit the same mistake. The click session proves the negative
    /// directly: doors carried <c>useCollision = 12</c> (<c>DoorDefinitionFor</c> has been in the
    /// tree since <c>9df97aa</c>) and the player still walked through them.
    /// </para>
    /// </param>
    internal static void WriteLightweightBody(
        PacketWriter w,
        ulong characterId, uint transientId, uint actorModelId, string name,
        float x, float y, float z,
        uint vehicleId = 0, byte positionUpdateType = 0,
        (float X, float Y, float Z, float W)? rotation = null,
        (float X, float Y, float Z, float W)? scale = null,
        uint useCollision = 1,
        byte flags2 = 0,
        byte isLightweight = 1,
        uint unknownDword14 = 0)
    {
        (float sx, float sy, float sz, float sw) = scale ?? (1f, 1f, 1f, 1f);
        (float rx, float ry, float rz, float rw) = rotation ?? (0f, 0f, 0f, 1f);

        w.WriteUInt64(characterId);          // characterId
        w.WriteUInt2b(transientId);          // transientId
        w.WriteString(name);                 // petName
        w.WriteUInt32(0);                    // nameId
        w.WriteUInt8(0);                     // unknownByte1
        w.WriteUInt32(actorModelId);         // actorModelId
        w.WriteVector4(sx, sy, sz, sw);      // scale
        w.WriteString(string.Empty);         // texture
        w.WriteString(string.Empty);         // unknownString2
        w.WriteUInt32(0);                    // unknownDword1
        w.WriteVector3(x, y, z);             // position — a vec3 here, NOT the vec4 that most
                                             // other packets use. Writing four floats shifts
                                             // every field after it by one.
        w.WriteVector4(rx, ry, rz, rw);      // rotation
        // unknownFloatVector4 — (1,1,1,1) is the 1087 schema default (shared.ts:1319), it is
        // what 61/61 captured AddLightweightNpc and 6/6 AddLightweightVehicle carry, and no
        // reference code path ever overrides it. See CaptureNpcBodyBytes.
        //
        // ROUND 33 — RE-CONFIRMED, AND A REPORTED DIFF WITHDRAWN. The r33 brief carried
        // "the reference's d7 unknownFloatVector4 = 0 for dropped items / world props, (1,1,1,1) only for the
        // paperdoll mannequin (16 B of CaptureNpcBodyBytes drift)". Decoding all ten d7 packets in
        // out\ingest-admin-20260822-part1\packets_1119_53544.log field-by-field against
        // lightWeightNpcSchema says the opposite: unknownFloatVector4 is (1,1,1,1) on ALL TEN —
        // the two guid-1 paperdolls (L2022, L2306), the five doors and the prop (L2663-2670) and
        // both dropped items (L5285, L5555). Our bytes already match the reference's; there is no drift here.
        //
        // What the original analysis saw was the field one slot earlier: `scale`. the reference's paperdoll
        // carries scale (0.001, 0.001, 0.001, 0.001) — the `6f12833a` pattern — where everything
        // else carries (1,1,1,1). That is a MANNEQUIN property, and this server does not send a
        // guid-1 paperdoll at all; see the report's open questions.
        float ufv = CaptureNpcBodyBytes ? CaptureUnknownFloatVector4 : 0f;
        w.WriteVector4(ufv, ufv, ufv, ufv); // unknownFloatVector4

        w.WriteUInt32(0);                    // unknownDword2
        w.WriteUInt32(0);                    // unknownDword3
        w.WriteString(string.Empty);         // headActor
        w.WriteString(string.Empty);         // unknownString3
        w.WriteString(string.Empty);         // unknownString4
        w.WriteUInt32(vehicleId);            // vehicleId — 0 for anything that is not a vehicle
        w.WriteUInt32(0);                    // unknownDword5
        w.WriteUInt32(0);                    // npcDefinitionId
        w.WriteUInt8(positionUpdateType);    // positionUpdateType — 0 static, 1 server-driven
        w.WriteUInt32(0);                    // profileId
        // isLightweight — ROUND 27. The default 1 is what every caller before this round wrote and
        // what every caller except a VEHICLE still writes, so nothing here changes for an npc, a
        // door or a loot item. A VEHICLE now passes 0, because BOTH oracles say 0: the reference implementation's
        // capture carries it on 6/6 parachutes, and the click-proven TS reference carries it on
        // its own parachute too (`BaseFullCharacter.isLightweight = false`,
        // entities/basefullcharacter.ts:126 — a Vehicle2016 is a FULL character, only plain props
        // extend BaseLightweightCharacter). See ZoneVehicles.VehicleBodyMatchesCapture.
        w.WriteUInt8(isLightweight);         // isLightweight
        w.WriteUInt8(0);                     // flags1
        w.WriteUInt8(flags2);                // flags2 — bit 4 is the client's COLLIDABLE switch
                                             // (FUN_140515c80 -> FUN_140534520, the same function
                                             // Character.SetCollidable 0x0f 0x1e calls). 16 on
                                             // 47/47 captured doors; 0 for everything else.
                                             // See ZoneNpcs.Collidable.
        w.WriteUInt8(0);                     // flags3

        w.WriteUInt8(0);                     // unknownByte3
        w.WriteUInt32(0);                    // unknownDword8
        w.WriteUInt64(0);                    // unknownQword1

        w.WriteUInt64(0);                    // targetObjectId

        w.WriteUInt32(0);                    // unknownDword9
        w.WriteUInt32(0);                    // unknownDword10
        w.WriteUInt64(0);                    // unknownQword2
        w.WriteUInt32(0);                    // unknownDword11
        w.WriteUInt32(useCollision);         // useCollision — 1 for the hardcoded entities, so it
                                             // is solid rather than something to walk through,
                                             // which also makes it obvious whether it really
                                             // exists. On 1087 a DOOR puts its Doors.txt
                                             // definition id here instead; see the parameter doc.
        w.WriteUInt32(0);                    // unknownDword13

        // ROUND 33 (r33-vehicles, admin capture 16:50). This dword is NOT always 0: both
        // Offroaders in the reference implementation's PART-1 capture carry 838 (0x346) — the BR one at
        // packets_1119_53544.log:2675 and the lobby one at packets_1118_62892.log:1726 — while
        // 6/6 parachutes in out\zonedecode_entities carry 0. It is not a Vehicles.txt column
        // value for vehicle id 1 and its meaning is UNPROVEN; it is copied because the two
        // vehicles that carry it are the two vehicles we can see. Everything that is not a
        // vehicle keeps the 0 it has always written (the parameter defaults to 0 and only
        // ZoneVehicles passes it). See ZoneVehicles.VehicleUnknownDword14.
        w.WriteUInt32(unknownDword14);       // unknownDword14
        w.WriteUInt32(0);                    // unknownDword15
    }
}
