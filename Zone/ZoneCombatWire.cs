using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Every byte the shooting loop puts on the wire, and every byte it reads off it.
///
/// <para>
/// <b>Separate from <see cref="ZoneCombat"/> on purpose.</b> <see cref="ZoneCombat"/> is policy —
/// who may shoot, how much it hurts, who dies. This file is layout, and layout is the half that
/// has a byte-exact oracle behind it. Keeping them apart means the self-test can assert this file
/// against the oracle without instantiating a single session.
/// </para>
///
/// <para>
/// <b>THE ORACLE, and why this wave has one where round 20 did not.</b> Round 20 mined the reference implementation's
/// capture and found that <b>nobody fired a gun in it</b> — 38 <c>0x83</c> packets, all of them the
/// server announcing a remote's held weapon (<c>0x15 RemoteWeaponBase</c>), zero c2s. So four of
/// the five packets a shooting loop needs had zero captured bytes and round 20 correctly refused to
/// invent them.
/// </para>
/// <para>
/// The capture is not the only byte source law 1 allows. Source (b) is the reference TS 1087
/// packers, and they may be RUN. <c>tools/tsoracle\combat\oracle.js</c> loads
/// <c>out/protocols/h1z1protocol.js</c> with <c>ClientProtocol_1087</c> and packs each of these
/// packets with fixed inputs; every writer below is asserted byte-for-byte against that output in
/// <see cref="ZoneCombat.SelfCheck"/>. The oracle is not taken on trust either — it independently
/// reproduces two things the CAPTURE already proved:
/// </para>
/// <list type="number">
/// <item><c>Character.WeaponStance</c> packs to <c>0f 20 | u64 | u32</c>, 14 bytes — the exact
///   shape of all 26 captured WeaponStance packets.</item>
/// <item>The RemoteWeapon transient packs as <c>06 fe 0e</c> for 245,633 — the exact three bytes
///   the capture's own <c>0x83</c> packets carry for that player.</item>
/// </list>
/// <para>
/// Two independent agreements between a run of the reference packer and the reference implementation's live server's
/// wire bytes is what promotes "the reference's schema" from inherited-guess to oracle for the rest
/// of the family, whose packers sit in the same file and share the same wrapper code.
/// </para>
///
/// <para>
/// <b>What is still UNPROVEN and is marked so at each site:</b> the
/// <c>Weapon.ProjectileHitReport</c> reader (the reference's own comment calls its offsets
/// 2016-derived and field-unverified for 2017 — see <see cref="TryReadProjectileHitReport"/>), and
/// <c>ResourceEvent</c>, whose 27-to-70 field-count flag is discussed in
/// <see cref="ResourceEventUpdate"/>.
/// </para>
/// </summary>
internal static class ZoneCombatWire
{
    // ---- opcodes ---------------------------------------------------------------------------

    /// <summary><c>cPacketIdWeaponBase</c>. The wrapper is literally <c>83 00</c>.</summary>
    internal const byte WeaponBaseOpcode = 0x83;

    /// <summary>Weapon subs, from <c>ClientProtocol_1087/weapon.ts</c>. The names are the
    /// reference's; the numbers agree with <c>registrations.json</c>'s 39 rows for base 0x83.</summary>
    internal const byte SubFireStateUpdate = 0x01;

    internal const byte SubFireStateTargetedUpdate = 0x02;
    internal const byte SubFire = 0x03;
    internal const byte SubFireWithDefinitionMapping = 0x04;
    internal const byte SubFireNoProjectile = 0x05;
    internal const byte SubProjectileHitReport = 0x06;
    internal const byte SubReloadRequest = 0x07;
    internal const byte SubReload = 0x08;
    internal const byte SubReloadInterrupt = 0x09;
    internal const byte SubSwitchFireModeRequest = 0x0c;
    internal const byte SubRemoteWeapon = 0x15;
    internal const byte SubMultiWeapon = 0x1f;
    internal const byte SubWeaponFireHint = 0x20;
    internal const byte SubProjectileContactReport = 0x21;
    internal const byte SubMeleeHitMaterial = 0x22;
    /// <summary><c>Weapon.GuidedExplode</c> (weapon.ts:0x8319) — the client saying WHERE a
    /// projectile it was managing went off. Round 27: the grenade detonation point.</summary>
    internal const byte SubGuidedExplode = 0x19;

    /// <summary><c>Weapon.GrenadeBounceReport</c> (weapon.ts:0x8326) —
    /// <c>u32 | u32 | u64 characterId</c>, ~20 per throw while the grenade is rolling.</summary>
    internal const byte SubGrenadeBounceReport = 0x26;

    internal const byte SubAimBlockedNotify = 0x27;

    /// <summary>RemoteWeapon subs (the second level, after <c>0x15</c>).</summary>
    internal const byte RemoteReset = 0x01;

    internal const byte RemoteAddWeapon = 0x02;
    internal const byte RemoteRemoveWeapon = 0x03;
    internal const byte RemoteUpdate = 0x04;

    /// <summary>RemoteWeapon.Update subs (the third level, after <c>0x04</c>) — the packets a
    /// VIEWER receives so that somebody else's gun animates, flashes and makes noise.</summary>
    internal const byte UpdateFireState = 0x01;

    internal const byte UpdateEmpty = 0x02;
    internal const byte UpdateReload = 0x03;
    internal const byte UpdateReloadLoopEnd = 0x04;
    internal const byte UpdateReloadInterrupt = 0x05;
    internal const byte UpdateSwitchFireMode = 0x06;
    internal const byte UpdateProjectileLaunch = 0x0b;
    internal const byte UpdateChamber = 0x0c;
    internal const byte UpdateAimBlocked = 0x10;

    // ---- s2c writers: the Weapon.Weapon wrapper ---------------------------------------------

    /// <summary>
    /// <c>83 00 | u32 LE gameTime | u8 sub | payload</c>.
    ///
    /// <para>
    /// PROVEN by the capture (38 packets, the gameTime field tracking capture wall-clock to 0.04 %)
    /// AND reproduced by the oracle: <c>packWeaponPacket</c> writes <c>gameTime</c> then one
    /// sub-opcode byte then the schema fields, and the protocol prefixes <c>83 00</c>.
    /// </para>
    /// </summary>
    internal static byte[] WeaponWrapper(uint gameTime, byte sub, ReadOnlySpan<byte> payload)
    {
        var w = new PacketWriter(8 + payload.Length);
        w.WriteUInt8(WeaponBaseOpcode);
        w.WriteUInt8(0x00);
        w.WriteUInt32(gameTime);
        w.WriteUInt8(sub);
        w.WriteBytes(payload);
        return w.ToArray();
    }

    /// <summary>
    /// <c>83 00 | u32 gameTime | 15 | 04 | 2b transientId | u8 updateSub | u64 weaponGuid |
    /// payload</c> — one viewer's copy of "that player's gun just did something".
    ///
    /// <para>
    /// This is <c>sendRemoteWeaponUpdateDataToAllOthers</c> (zoneserver.ts:7190) on the wire, and it
    /// is the packet that makes somebody else's muzzle flash, reload animation and fire sound
    /// happen. The weaponGuid is written LITTLE-ENDIAN: <c>packRemoteWeaponUpdatePacket</c> walks
    /// the hex string from its last byte pair to its first (weapon.ts:709-717).
    /// </para>
    /// </summary>
    internal static byte[] RemoteWeaponUpdate(
        uint gameTime,
        uint transientId,
        byte updateSub,
        ulong weaponGuid,
        ReadOnlySpan<byte> payload)
    {
        var w = new PacketWriter(32 + payload.Length);
        w.WriteUInt8(WeaponBaseOpcode);
        w.WriteUInt8(0x00);
        w.WriteUInt32(gameTime);
        w.WriteUInt8(SubRemoteWeapon);
        w.WriteUInt8(RemoteUpdate);
        w.WriteUInt2b(transientId);
        w.WriteUInt8(updateSub);
        w.WriteUInt64(weaponGuid);
        w.WriteBytes(payload);
        return w.ToArray();
    }

    /// <summary>
    /// <c>Update.FireState</c>'s payload. <c>packFirestateUpdate</c> (weapon.ts:659) branches on
    /// <c>firestate AND 2</c>: clear means a packed transientId follows, set means a floatvector4
    /// position. Firestates 0, 1 and 64 — the three the reference ever sends — all take the
    /// transientId branch.
    /// </summary>
    internal static byte[] FireStatePayload(
        byte firestate, uint transientId, float x, float y, float z)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(firestate);

        if ((firestate & 2) == 0)
        {
            w.WriteUInt2b(transientId);
        }
        else
        {
            w.WriteVector4(x, y, z, 1f);
        }

        return w.ToArray();
    }

    /// <summary><c>Weapon.Reload</c> (sub 0x08) — the SHOOTER's own ammo HUD.
    /// <c>sendWeaponReload</c>, zoneserver.ts:9566.</summary>
    internal static byte[] WeaponReload(
        uint gameTime,
        ulong weaponGuid,
        uint weaponProjectileCount,
        uint ammoCount,
        uint inventoryAmmoCount,
        ulong currentReloadCount)
    {
        var w = new PacketWriter(32);
        w.WriteUInt64(weaponGuid);
        w.WriteUInt32(weaponProjectileCount);
        w.WriteUInt32(ammoCount);
        w.WriteUInt32(inventoryAmmoCount);
        WriteReloadCountAsReference(w, currentReloadCount);
        return WeaponWrapper(gameTime, SubReload, w.ToArray());
    }

    /// <summary>
    /// CLICK-PROVEN 2026-08-22 12:05 + decompile (fire-after-reload-report.md): the client's reload
    /// applier (FUN_140b3e880) only writes the new magazine when this u64 is >= its own reload
    /// counter (+0x188) — a smaller value is silently DROPPED, which left the magazine at the 0 that
    /// ParityGunsSpawnEmpty ships until a hotbar drag re-sent the item ("reloads but won't shoot
    /// until I switch weapons"). The reference always wins that comparison by accident:
    /// sendWeaponReload passes toHex(++n) = "0x1" and h1z1-dataschema's uint64string writer takes
    /// substr(2+(7-j)*2, 2) per byte, so a short hex string lands in the LAST byte — the wire is
    /// 00 00 00 00 00 00 00 01 (every one of the 8 reloads in the 19:36 reference session), which
    /// the client reads as 0x0100000000000000. Reproduce that writer byte for byte; OFF = the
    /// little-endian u64 rounds 20-29 sent.
    /// </summary>
    // Keep the documented off-switch compile-checked. A const true makes that branch unreachable
    // and turns a clean CI build into CS0162 even though the branch is intentionally retained.
    internal static readonly bool ReloadCountAsReferenceWire = true;

    private static void WriteReloadCountAsReference(PacketWriter w, ulong count)
    {
        if (!ReloadCountAsReferenceWire)
        {
            w.WriteUInt64(count);
            return;
        }

        string hex = "0x" + count.ToString("x");
        for (int j = 0; j < 8; j++)
        {
            int start = 2 + (7 - j) * 2;
            string pair = start < hex.Length ? hex.Substring(start, Math.Min(2, hex.Length - start)) : "";
            w.WriteUInt8(pair.Length == 0 ? (byte)0 : Convert.ToByte(pair, 16));
        }
    }

    /// <summary><c>RemoteWeapon.RemoveWeapon</c> — a viewer stops seeing a gun in those hands.</summary>
    internal static byte[] RemoteWeaponRemove(uint gameTime, uint transientId, ulong weaponGuid)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(WeaponBaseOpcode);
        w.WriteUInt8(0x00);
        w.WriteUInt32(gameTime);
        w.WriteUInt8(SubRemoteWeapon);
        w.WriteUInt8(RemoteRemoveWeapon);
        w.WriteUInt2b(transientId);
        w.WriteUInt64(weaponGuid);
        return w.ToArray();
    }

    // ---- s2c writers: health, death, feedback ------------------------------------------------

    /// <summary><c>ResourceIds.HEALTH</c> / <c>ResourceTypes.HEALTH</c> (enums.ts:485/500).</summary>
    internal const uint ResourceHealth = 1;

    /// <summary>
    /// <c>ResourceEvent</c> <c>eventData.type = 3 UpdateCharacterResource</c> — <b>the packet that
    /// moves the health bar</b>. 82 bytes.
    ///
    /// <code>
    ///   8e 00 | u32 gameTime | u8 3
    ///         | u64 characterId | u32 resourceId | u32 resourceType | u32 initialValue
    ///         | u32 | f32 f32 f32 | u32 u32 u32 | u8 u8 | u64 u64 u64 | u8
    /// </code>
    ///
    /// <para>
    /// <b>ROUND 20 REFUSED TO SEND THIS, and the refusal has now been re-examined and overturned —
    /// here is the whole argument, because it is the one new risk this wave takes.</b>
    /// <c>ZoneMatch.Damage</c>'s remarks give three reasons not to port it. Two of them still stand
    /// and one was a misreading:
    /// </para>
    /// <list type="number">
    /// <item>"The definition is byte-identical between the reference's 1080 and 1087 tables —
    ///   inherited, not re-derived." TRUE, and on its own it is not evidence of wrongness; the
    ///   reference inherits every packet 1087 did not change.</item>
    /// <item>"The opcode authority lists ResourceEvent in the hand-reconcile work list because the
    ///   field count moved 27 to 70." TRUE, and this is the one that was misread. The same
    ///   document's own <b>field-count caveat</b> (01-protocol-opcode-authority.md, section 4
    ///   closing note) says the 1080 side UNDER-counts wherever a shared schema is referenced by
    ///   name, because it expands inline on the 1087 side. <c>ResourceEvent</c> references
    ///   <c>characterResourceData</c> — a 19-field schema with a 4-field nested array — twice, in
    ///   its type-1 and type-2 arms. 27 + 2x(19+4) is about 70. <b>The flag is entirely explained
    ///   by that artifact</b>, so it is not evidence of a layout change.</item>
    /// <item>"No decompile of the 0x8e handler exists." TRUE, and still true.</item>
    /// </list>
    /// <para>
    /// <b>And there is positive evidence the round-20 note did not consider.</b>
    /// <c>ZoneSendSelf.WriteCharacterResources</c> writes <c>characterResourceData</c> — from a
    /// decompile of the C server, not from the reference — inside <c>SendSelfToClient</c>, a packet
    /// this client has accepted on every login for months. Its element is
    /// <c>u32 wrapperResourceType | u32 resourceId | u32 resourceType | u32 arrayCount | u32 value |
    /// 8x u32 | 5x u64 | 2x u8</c>, which is EXACTLY the reference's
    /// <c>{resourceType, resourceData: characterResourceData}</c> pair. Two independent derivations
    /// of the same schema agreeing, one of them click-proven, is the strongest evidence this
    /// project has for any resource layout.
    /// </para>
    /// <para>
    /// The type-3 arm used here is flat rather than schema-bearing, so it does not ride that proof
    /// directly — it is the reference's, run through the oracle. It stays behind
    /// <c>ZoneCombat.SendResourceEvents</c> and is called out as the wave's headline risk: if the
    /// health bar does not move, that switch is the first thing to flip, and the failure is inert
    /// (a mis-shaped 0x8e is dropped in silence, exactly as it is today when we send none).
    /// </para>
    /// </summary>
    internal static byte[] ResourceEventUpdate(
        uint gameTime, ulong characterId, uint resourceId, uint resourceType, uint value)
    {
        var w = new PacketWriter(96);
        w.WriteUInt8(0x8e);
        w.WriteUInt8(0x00);
        w.WriteUInt32(gameTime);
        w.WriteUInt8(3);                 // eventData variabletype8 = UpdateCharacterResource
        w.WriteUInt64(characterId);
        w.WriteUInt32(resourceId);
        w.WriteUInt32(resourceType);
        w.WriteUInt32(value);            // initialValue
        w.WriteUInt32(0);                // unknownDword4
        w.WriteSingle(0f);               // unknownFloat5
        w.WriteSingle(0f);               // unknownFloat6
        w.WriteSingle(0f);               // unknownFloat7
        w.WriteUInt32(0);                // unknownDword8
        w.WriteUInt32(0);                // unknownDword9
        w.WriteUInt32(0);                // unknownDword10
        w.WriteUInt8(0);                 // unknownByte1
        w.WriteUInt8(0);                 // unknownByte2
        w.WriteUInt64(0);                // unknownGuid3
        w.WriteUInt64(0);                // unknownGuid4
        w.WriteUInt64(0);                // unknownGuid5

        // ROUND 33 — THE TRAILING BOOL IS TRUE ON the reference wire, 122 packets out of 122.
        // Every 82-byte 8e00 in the reference implementation's ADMIN capture (out\ingest-admin-20260822-part1\
        // packets_1119_53544.log — stamina, health and the bleed clear alike) ends in `01`, and
        // this server has always written `00`. One byte, and it is the only byte of an otherwise
        // byte-identical 82-byte packet that differed. See ResourceEventTrailingBool.
        w.WriteBool(ResourceEventTrailingBool);  // unknownBoolean
        return w.ToArray();
    }

    /// <summary>
    /// <b>OFF-SWITCH (default = the reference implementation's byte).</b> True: the trailing <c>unknownBoolean</c>
    /// of <c>ResourceEvent</c> goes out as <c>01</c>, which is what 122/122 of the reference's 82-byte
    /// <c>8e00</c> packets carry. False: <c>00</c>, i.e. every round up to and including 32.
    ///
    /// <para>
    /// It is a SANCTIONED DUMP DELTA: it changes the two health <c>ResourceEvent</c> bytes in
    /// <c>--dump-inventory</c> / the combat dumps by exactly one byte each. Nothing reads it on
    /// our side; the client's own reader is the only consumer and it has been accepting <c>00</c>
    /// happily, so this is parity rather than a fix — but the captured reference server is the wire
    /// authority and there is no reason to keep a byte we know is wrong.
    /// </para>
    /// </summary>
    internal const bool ResourceEventTrailingBool = true;

    // ---- s2c writers: RemoteWeapon.Reset (0x15 / 0x01) ------------------------------------------

    /// <summary>
    /// <c>Weapon.Weapon{RemoteWeapon.Reset}</c> — <b>the packet that registers a player's guns
    /// with every viewer</b>, and the one this server defined a constant for
    /// (<see cref="RemoteReset"/>) and then never wrote.
    ///
    /// <para>
    /// <b>Decoded byte-for-byte from the reference implementation's capture</b>, 19 packets, all 164 B, all
    /// consumed exactly (<c>packets_1119_53544.log</c> L3156 and 18 more; the decode is in the
    /// report's evidence table). The wire:
    /// </para>
    /// <code>
    ///   83 00 | u32 gameTime | 15 | 01 | 2b transientId | u32 dataLength
    ///     u32 remoteWeapons count
    ///       u64 remoteWeaponGuid | u32 weaponDefinitionId | u8 equipmentSlotId
    ///       u8  firegroupCount { u32 firegroupId | u8 n { u32 index, u32 fireModeId } }
    ///       u32 weaponStats count (0 on every captured packet)
    ///       u32 unknownArray2 count (0 on every captured packet)
    ///     u32 remoteWeaponsExtra count
    ///       u64 guid | i8 0 | i8 0 | i8 -1 | i8 -1 | u8 1 | u32 0 | u8 0 | u32 0
    ///       u32 count = 1 { u32 0 | bool false | bool false }
    /// </code>
    /// <para>
    /// <b>The firegroup payload is not a guess.</b> the reference's binoculars (weapon definition 1384) carry
    /// firegroup 20 with entries <c>{0,160},{1,29}</c> and the reference's fists (definition 12) carry
    /// firegroup 12 with <c>{0,15}</c> — and our own shipped <c>Data\weaponDefinitions.json</c>
    /// says <c>FIRE_GROUP_DEFINITIONS[20].FIRE_MODES = [160, 29]</c> and
    /// <c>[12].FIRE_MODES = [15]</c>. Two independent sources, identical numbers: the array is
    /// <c>{index, FIRE_MODE_ID}</c> straight out of the datasheet.
    /// </para>
    /// <para>
    /// <b>Ordering matters to the client.</b> A viewer that has never seen a Reset for a weapon
    /// has no weapon object to apply a later <c>Update.FireState</c> / <c>Update.Chamber</c> to,
    /// so those land on nothing — which is the most plausible root of "weapons are not correct"
    /// as seen by other players. The Reset therefore goes out BEFORE the
    /// <c>Update.SwitchFireMode</c> draw pair; see <c>ZoneAbilities</c>.
    /// </para>
    /// </summary>
    /// <param name="weapons">Every weapon this character owns, in the order the reference implementation's lists
    /// them: the one entering the hand first. <c>EquipmentSlotId</c> is 7 for the drawn weapon
    /// and 0 for the stowed ones — that is the only field that changes between the reference's two distinct
    /// Reset payloads.</param>
    internal static byte[] RemoteWeaponReset(
        uint gameTime,
        uint transientId,
        IReadOnlyList<(ulong Guid, uint WeaponDefinitionId, byte EquipmentSlotId,
            uint FireGroupId, IReadOnlyList<uint> FireModeIds)> weapons)
    {
        var data = new PacketWriter(256);

        data.WriteUInt32((uint)weapons.Count);

        foreach ((ulong guid, uint definitionId, byte equipmentSlot, uint fireGroupId,
                     IReadOnlyList<uint> fireModes) in weapons)
        {
            data.WriteUInt64(guid);
            data.WriteUInt32(definitionId);
            data.WriteUInt8(equipmentSlot);

            // firegroups: array8 — a ONE-byte count, the same width ItemAdd's weapon tail uses
            // and the same width shared.ts:1837 declares.
            data.WriteUInt8(fireGroupId == 0 ? (byte)0 : (byte)1);

            if (fireGroupId != 0)
            {
                data.WriteUInt32(fireGroupId);
                data.WriteUInt8((byte)fireModes.Count);

                for (int i = 0; i < fireModes.Count; i++)
                {
                    data.WriteUInt32((uint)i);
                    data.WriteUInt32(fireModes[i]);
                }
            }

            data.WriteUInt32(0);   // weaponStats  — empty on 19/19 captured packets
            data.WriteUInt32(0);   // unknownArray2 — empty on 19/19 captured packets
        }

        data.WriteUInt32((uint)weapons.Count);

        foreach ((ulong guid, uint _, byte _, uint _, IReadOnlyList<uint> _) in weapons)
        {
            data.WriteUInt64(guid);
            data.WriteUInt8(0);            // unknownByte1  int8  0
            data.WriteUInt8(0);            // unknownByte2  int8  0
            data.WriteUInt8(0xff);         // unknownByte3  int8 -1
            data.WriteUInt8(0xff);         // unknownByte4  int8 -1
            data.WriteUInt8(1);            // unknownByte5
            data.WriteUInt32(0);           // unknownDword1
            data.WriteUInt8(0);            // unknownByte6
            data.WriteUInt32(0);           // unknownDword2
            data.WriteUInt32(1);           // unknownArray1 count — 1 on every captured packet
            data.WriteUInt32(0);           // ...unknownDword1
            data.WriteBool(false);         // ...unknownBoolean1
            data.WriteBool(false);         // ...unknownBoolean2
        }

        byte[] body = data.ToArray();

        var w = new PacketWriter(16 + body.Length);
        w.WriteUInt8(WeaponBaseOpcode);
        w.WriteUInt8(0x00);
        w.WriteUInt32(gameTime);
        w.WriteUInt8(SubRemoteWeapon);
        w.WriteUInt8(RemoteReset);
        w.WriteUInt2b(transientId);
        w.WriteUInt32((uint)body.Length);   // byteswithlength
        w.WriteBytes(body);
        return w.ToArray();
    }

    /// <summary>
    /// <c>Character.StartMultiStateDeath</c> (<c>0f 4f</c>) — <b>the ragdoll</b>. 21 bytes with a
    /// non-zero flag, 13 without.
    ///
    /// <code>
    ///   0f 4f | u64 characterId | u8 unknown4 | u8 unknown5 | u8 flag | u64 managerCharacterId
    /// </code>
    ///
    /// <para>
    /// <c>packMultiStateDeathData</c> (ClientProtocol_1080/shared.ts:767): the manager id is written
    /// only when <c>flag</c> is greater than 0. <c>killCharacter</c> sends <c>flag: 128</c> with the
    /// victim's own id as manager to the victim, and each VIEWER's own id as manager in the
    /// viewer's copy (zoneserver.ts:4944-4972) — not a typo in the reference: the manager is the
    /// client that owns the ragdoll simulation.
    /// </para>
    /// </summary>
    internal static byte[] StartMultiStateDeath(
        ulong characterId, byte flag, ulong managerCharacterId)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x4f);
        w.WriteUInt64(characterId);
        w.WriteUInt8(0);                 // unknown4
        w.WriteUInt8(0);                 // unknown5
        w.WriteUInt8(flag);

        if (flag > 0)
        {
            w.WriteUInt64(managerCharacterId);
        }

        return w.ToArray();
    }

    /// <summary><c>Character.KilledBy</c> (<c>0f 48</c>) — <b>the kill feed / "killed by X"
    /// line</b>. <c>0f 48 | u64 killer | u64 killed | u8 isCheater</c>, 19 bytes.</summary>
    internal static byte[] KilledBy(ulong killer, ulong killed, bool isCheater)
    {
        var w = new PacketWriter(24);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x48);
        w.WriteUInt64(killer);
        w.WriteUInt64(killed);
        w.WriteBool(isCheater);
        return w.ToArray();
    }

    /// <summary>
    /// <c>Ui.ConfirmHit</c> (<c>1a 1c</c>) — <b>the hitmarker</b>, one byte of bitflags:
    /// bit0 isAlly, bit1 isHeadshot, bit2 damagedArmor, bit3 crackedArmor (ui.ts:238).
    /// </summary>
    internal static byte[] ConfirmHit(
        bool isAlly, bool isHeadshot, bool damagedArmor, bool crackedArmor)
    {
        byte flags = 0;

        if (isAlly)
        {
            flags |= 1 << 0;
        }

        if (isHeadshot)
        {
            flags |= 1 << 1;
        }

        if (damagedArmor)
        {
            flags |= 1 << 2;
        }

        if (crackedArmor)
        {
            flags |= 1 << 3;
        }

        var w = new PacketWriter(4);
        w.WriteUInt8(0x1a);
        w.WriteUInt8(0x1c);
        w.WriteUInt8(flags);
        return w.ToArray();
    }

    /// <summary>
    /// <c>ClientUpdate.DamageInfo</c> (<c>11 1e 00</c>) — <b>the red directional damage flash</b>.
    /// 30 bytes. Note <c>unknownDword2</c> "cant be 0" per the reference's own comment, and that
    /// <c>character.damage</c> passes 100 there (entities/character.ts:1697).
    /// </summary>
    internal static byte[] DamageInfo(uint transientId, float orientationToSource)
    {
        var w = new PacketWriter(40);
        w.WriteUInt8(0x11);
        w.WriteUInt8(0x1e);
        w.WriteUInt8(0x00);
        w.WriteUInt32(100);                    // unknownDword1
        w.WriteUInt2b(transientId);
        w.WriteUInt32(100);                    // unknownDword2 — "cant be 0"
        w.WriteSingle(orientationToSource);
        w.WriteSingle(1f);                     // unknownDword4
        w.WriteBool(true);                     // unknownBoolean2
        w.WriteBool(true);                     // unknownBoolean3
        w.WriteUInt32(0);                      // unknownDword5
        w.WriteUInt32(66);                     // unknownDword6
        return w.ToArray();
    }

    // ---- c2s readers -------------------------------------------------------------------------

    /// <summary><c>Weapon.FireStateUpdate</c> 0x8301: <c>u64 guid | u8 firestate | u8</c>.</summary>
    internal readonly record struct FireStateUpdate(ulong Guid, byte FireState, byte UnknownByte2);

    internal static bool TryReadFireStateUpdate(
        ReadOnlySpan<byte> payload, out FireStateUpdate value)
    {
        value = default;

        if (payload.Length < 10)
        {
            return false;
        }

        value = new FireStateUpdate(BitConverter.ToUInt64(payload[..8]), payload[8], payload[9]);
        return true;
    }

    /// <summary>
    /// <c>Weapon.Fire</c> 0x8303 — <b>re-derived from the 1087 client's own writer</b>
    /// (<c>FUN_1406ac340</c>, reached from the fire builder <c>FUN_1406be2c0</c> where the packet
    /// object is stamped <c>base 0x83 / sub 3 / vtable PTR_FUN_1421017d8</c>):
    ///
    /// <code>
    ///   83 00 | u32 gameTime | u8 03      FUN_14063dac0 writes u16 base then u32 gameTime
    ///   u64 weaponGuid                    this+0x18
    ///   f32 x, f32 y, f32 z               this+0x20, FUN_14037bb10 = 3 x 4 bytes
    ///   u32 projectileCount               the ARRAY at this+0x30, FUN_1406ac9c0
    ///     per entry, 8 bytes: u32 projectileId | u32 unknown
    /// </code>
    ///
    /// <para>
    /// <b>The reference's three trailing u32s are the array header plus its first entry.</b>
    /// <c>weapon.ts</c> declares <c>weaponProjectileCount | sessionProjectileCount | unkDword1</c>,
    /// which is byte-identical to <c>count | entry[0].projectileId | entry[0].unknown</c> whenever
    /// the count is at least one — so the 2016 reading was right by construction for a single
    /// projectile and silently truncating for a shotgun, whose array carries one entry per pellet.
    /// The builder fills each entry from <c>*(u32 *)(weapon + 0x380)</c>, the same
    /// session-projectile counter the hit report quotes, which is what lets a hit be matched to
    /// its shot.
    /// </para>
    /// </summary>
    internal readonly record struct WeaponFire(
        ulong Guid,
        float X,
        float Y,
        float Z,
        uint WeaponProjectileCount,
        uint SessionProjectileCount,
        uint ProjectileUniqueId)
    {
        /// <summary>Every projectile id in the array — one per pellet. Under the 2016 arm it holds
        /// the single id the old reader could see.</summary>
        internal uint[] ProjectileIds { get; init; } = [];
    }

    internal static bool TryReadFire(ReadOnlySpan<byte> payload, out WeaponFire value)
    {
        value = default;

        if (payload.Length < 32)
        {
            return false;
        }

        ulong guid = BitConverter.ToUInt64(payload[..8]);
        float x = BitConverter.ToSingle(payload[8..12]);
        float y = BitConverter.ToSingle(payload[12..16]);
        float z = BitConverter.ToSingle(payload[16..20]);
        uint count = BitConverter.ToUInt32(payload[20..24]);
        uint first = BitConverter.ToUInt32(payload[24..28]);
        uint firstUnknown = BitConverter.ToUInt32(payload[28..32]);

        uint[] ids = [first];

        if (ProjectileHitReport1087Layout && count > 1 && count <= MaxProjectilesPerShot)
        {
            // The array is the whole tail; read every entry so a shotgun's pellets each get a
            // fire hint instead of only the first.
            int needed = 24 + ((int)count * 8);

            if (payload.Length >= needed)
            {
                ids = new uint[count];

                for (int i = 0; i < count; i++)
                {
                    ids[i] = BitConverter.ToUInt32(payload[(24 + (i * 8))..(28 + (i * 8))]);
                }
            }
            else
            {
                Console.WriteLine(
                    $"[COMBAT] ⚠️ Weapon.Fire declares {count} projectile(s) but carries "
                        + $"{payload.Length} payload bytes, not {needed} — reading the first only.");
            }
        }

        value = new WeaponFire(guid, x, y, z, count, first, firstUnknown) { ProjectileIds = ids };
        return true;
    }

    /// <summary>A sanity ceiling on the Fire array: the widest spread this game has is the
    /// 12-pellet shotgun, so anything past this is a misread, not a weapon.</summary>
    private const uint MaxProjectilesPerShot = 64;

    /// <summary>
    /// <b>OFF-SWITCH for this wave's weapon-family layout work.</b> True (default):
    /// <see cref="TryReadProjectileHitReport"/> and <see cref="TryReadFire"/> follow the 1087
    /// client's own serialisers, recovered from the binary (addresses below). False: the
    /// 2016-derived reading round 21 inherited, byte-for-byte as it was.
    ///
    /// <para>
    /// Flip to false if hits start being refused for a reason the log cannot explain. The two arms
    /// are told apart in one line: the new one prints the hit-location HEADER and the trailing
    /// entry count, and the old one cannot see either.
    /// </para>
    /// </summary>
    internal const bool ProjectileHitReport1087Layout = true;

    /// <summary>
    /// <c>Weapon.ProjectileHitReport</c> 0x8306 — <b>no longer UNPROVEN.</b> Recovered from the
    /// 1087 client's own writer, which is the authority the reference never had.
    ///
    /// <para><b>Where it came from.</b> <c>FUN_140702a50</c> is the packet's constructor: it stamps
    /// <c>base 0x83</c> at <c>+0x08</c>, the gameTime at <c>+0x0c</c>, <c>sub 6</c> at <c>+0x10</c>
    /// and the vtable <c>PTR_FUN_14210b860</c>, and it is called from the weapon-hit sender
    /// <c>FUN_140705800</c> (which also builds an identical object inline). The serialiser is
    /// <c>FUN_140701e20</c>, and its writes, in order, ARE the wire.</para>
    ///
    /// <code>
    ///   83 00 | u32 gameTime      FUN_14063dac0: u16 base then u32 gameTime
    ///   u8  06                    low byte of this+0x10
    ///   u32 sessionProjectileCount  this+0x18  (weapon + 0x380, the shot counter)
    ///   u64 characterId             this+0x20  (the entity that was hit)
    ///   f32 x, f32 y, f32 z         this+0x28  FUN_14037bb10
    ///   u16 hitLocation header      this+0x34  FUN_140355330, a SoeUtil::IString
    ///       0x8000 set   -> the low 15 bits ARE a string-table id; NO text follows
    ///       0x8000 clear -> the low byte is strlen and strlen+1 text bytes follow (NUL included)
    ///       0x4000 set   -> one extra u32 follows the text (FUN_140355640)
    ///       0x2000 set   -> the id had its top bit set; carries no extra bytes
    ///   [text]                      strlen + 1 bytes, literal form only
    ///   [u32]                       only when 0x4000
    ///   u32 unknownDword1           this+0x3c
    ///   u32 hitEntryCount           the ARRAY at this+0x48, FUN_140702480
    ///     per entry, 20 bytes: u64 guid | u32 | u32 | u32   (FUN_140701cc0)
    ///   u8  totalShotCount          this+0x40
    ///   u8  flags                   this+0x42, bit 0x80 set by the sender
    /// </code>
    ///
    /// <para><b>What the 2016 reading got right, and exactly where it breaks.</b> The first 26
    /// bytes are identical — <c>sessionProjectileCount</c>, <c>characterId</c>, the vector, and a
    /// 2-byte string header that the reference splits into <c>hitLocationLen</c> +
    /// <c>unknownFlag1</c>, which is precisely the low byte and the flag byte of this u16. Its
    /// constant "8 or 9 unknown bytes" is <c>unknownDword1</c> plus the array's u32 count, correct
    /// only while the array is EMPTY; and its <c>hitLocationLen</c> read is meaningless in the
    /// dictionary form, where the low byte is part of a string id and no text follows at all. So
    /// the old reader is right for a plain single hit with a literal bone name, and wrong — by
    /// <c>20 x hitEntryCount</c> bytes, or by an entirely mis-framed string — for anything else.
    /// That is why it was never safe to apply damage from it.</para>
    /// </summary>
    internal readonly record struct ProjectileHitReport(
        uint SessionProjectileCount,
        ulong CharacterId,
        float X,
        float Y,
        float Z,
        string HitLocation,
        byte TotalShotCount)
    {
        /// <summary>The raw u16 the client wrote for the hit location. 0 under the 2016 arm.</summary>
        internal ushort HitLocationHeader { get; init; }

        /// <summary>True when the client sent a string-table id instead of text — the case the
        /// 2016 reader cannot see, and the one where <see cref="HitLocation"/> is empty.</summary>
        internal bool HitLocationIsDictionaryId => (HitLocationHeader & 0x8000) != 0;

        /// <summary>The string-table id, when <see cref="HitLocationIsDictionaryId"/> is true.</summary>
        internal int HitLocationId => HitLocationHeader & 0x7fff;

        /// <summary><c>this+0x3c</c>. The sender fills it from <c>FUN_14144f2d0(hit)</c>; its
        /// meaning is not established, so it is carried and logged, never acted on.</summary>
        internal uint UnknownDword1 { get; init; }

        /// <summary>Entries in the trailing hit array (<c>u64 guid | u32 | u32 | u32</c> each).</summary>
        internal int HitEntryCount { get; init; }

        /// <summary><c>this+0x42</c>; bit 0x80 is set by the sender's last argument.</summary>
        internal byte Flags { get; init; }
    }

    internal static bool TryReadProjectileHitReport(
        ReadOnlySpan<byte> payload, out ProjectileHitReport value)
    {
        return ProjectileHitReport1087Layout
            ? TryReadProjectileHitReport1087(payload, out value)
            : TryReadProjectileHitReport2016(payload, out value);
    }

    /// <summary>The client's own layout — see <see cref="ProjectileHitReport"/>.</summary>
    private static bool TryReadProjectileHitReport1087(
        ReadOnlySpan<byte> payload, out ProjectileHitReport value)
    {
        value = default;

        // 26 fixed + u32 unknownDword1 + u32 count + u8 + u8 is the shortest legal report, and it
        // is only legal at all in the dictionary form, where no text follows the header.
        if (payload.Length < 36)
        {
            return false;
        }

        uint session = BitConverter.ToUInt32(payload[..4]);
        ulong characterId = BitConverter.ToUInt64(payload[4..12]);
        float x = BitConverter.ToSingle(payload[12..16]);
        float y = BitConverter.ToSingle(payload[16..20]);
        float z = BitConverter.ToSingle(payload[20..24]);
        ushort header = BitConverter.ToUInt16(payload[24..26]);
        int offset = 26;
        string hitLocation = string.Empty;

        if ((header & 0x8000) == 0)
        {
            // Literal form. The client writes strlen + 1 bytes (FUN_140355330 copies the NUL too),
            // including for the empty string — that trailing NUL is the byte the reference's
            // "8 or 9" constant was quietly absorbing.
            int length = header & 0xff;

            if (offset + length + 1 > payload.Length)
            {
                return false;
            }

            hitLocation = length == 0
                ? string.Empty
                : System.Text.Encoding.ASCII.GetString(payload.Slice(offset, length));

            offset += length + 1;
        }

        if ((header & 0x4000) != 0)
        {
            offset += 4;
        }

        if (offset + 8 > payload.Length)
        {
            return false;
        }

        uint unknownDword1 = BitConverter.ToUInt32(payload[offset..(offset + 4)]);
        offset += 4;

        uint entries = BitConverter.ToUInt32(payload[offset..(offset + 4)]);
        offset += 4;

        if (entries > MaxHitEntries)
        {
            return false;
        }

        offset += (int)entries * HitEntryBytes;

        if (offset + 2 > payload.Length)
        {
            return false;
        }

        value = new ProjectileHitReport(
            session, characterId, x, y, z, hitLocation, payload[offset])
        {
            HitLocationHeader = header,
            UnknownDword1 = unknownDword1,
            HitEntryCount = (int)entries,
            Flags = payload[offset + 1],
        };

        return true;
    }

    /// <summary>20 bytes: <c>u64 guid | u32 | u32 | u32</c> (<c>FUN_140701cc0</c>).</summary>
    private const int HitEntryBytes = 20;

    /// <summary>A misread count would otherwise walk off the end of the datagram. The client
    /// appends one entry per contact in a single report, so a real one is small.</summary>
    private const uint MaxHitEntries = 64;

    /// <summary>
    /// The 2016 (<c>ClientProtocol_1080</c>) reading, kept behind
    /// <see cref="ProjectileHitReport1087Layout"/> so the change is one const to undo. Verbatim
    /// what this file did before the client's writer was decompiled.
    /// </summary>
    private static bool TryReadProjectileHitReport2016(
        ReadOnlySpan<byte> payload, out ProjectileHitReport value)
    {
        value = default;

        if (payload.Length < 26)
        {
            return false;
        }

        uint session = BitConverter.ToUInt32(payload[..4]);
        ulong characterId = BitConverter.ToUInt64(payload[4..12]);
        float x = BitConverter.ToSingle(payload[12..16]);
        float y = BitConverter.ToSingle(payload[16..20]);
        float z = BitConverter.ToSingle(payload[20..24]);
        int hitLocationLen = payload[24];
        int offset = 26;

        if (payload.Length < offset + hitLocationLen)
        {
            return false;
        }

        string hitLocation = hitLocationLen == 0
            ? string.Empty
            : System.Text.Encoding.ASCII
                .GetString(payload.Slice(offset, hitLocationLen))
                .Trim('\0');

        offset += hitLocationLen;
        offset += hitLocationLen != 0 ? 9 : 8;

        byte totalShotCount = offset < payload.Length ? payload[offset] : (byte)0;

        value = new ProjectileHitReport(session, characterId, x, y, z, hitLocation, totalShotCount);
        return true;
    }

    /// <summary>True when a hit report's hitLocation is a name rather than binary noise. Under the
    /// 1087 arm this is a formality — the string is framed by its own length and the dictionary
    /// form carries no text at all — but it stays as the last guard against a layout surprise.</summary>
    internal static bool PlausibleHitLocation(string hitLocation)
    {
        if (hitLocation.Length == 0)
        {
            return true;   // an empty location is legitimate: the reference defaults it to "".
        }

        foreach (char c in hitLocation)
        {
            if (c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>Weapon.SwitchFireModeRequest</c> 0x830c.</summary>
    internal static bool TryReadSwitchFireMode(
        ReadOnlySpan<byte> payload, out ulong guid, out byte firegroupIndex, out byte firemodeIndex)
    {
        guid = 0;
        firegroupIndex = 0;
        firemodeIndex = 0;

        if (payload.Length < 10)
        {
            return false;
        }

        guid = BitConverter.ToUInt64(payload[..8]);
        firegroupIndex = payload[8];
        firemodeIndex = payload[9];
        return true;
    }

    /// <summary><c>Weapon.AimBlockedNotify</c> 0x8327: <c>u64 guid | bool aimBlocked</c>.</summary>
    internal static bool TryReadAimBlocked(
        ReadOnlySpan<byte> payload, out ulong guid, out bool aimBlocked)
    {
        guid = 0;
        aimBlocked = false;

        if (payload.Length < 9)
        {
            return false;
        }

        guid = BitConverter.ToUInt64(payload[..8]);
        aimBlocked = payload[8] != 0;
        return true;
    }

    /// <summary>
    /// <c>Collision.Damage</c> <c>8f 01</c> — <b>the layout round 20 half-read</b>.
    ///
    /// <code>
    ///   8f 01 | u8 unknownByte1 | u64 characterId | u64 objectCharacterId
    ///         | u32 unknownDword1 | u32 damage | u32 causeOfDamage
    ///         | f32 x y z | u8 unknownByte2                                    = 44 bytes
    /// </code>
    ///
    /// <para>
    /// Round 20 matched a three-byte literal prefix <c>8f 01 00</c> because the capture could not
    /// say whether the third byte was a u16 sub or a payload byte. <c>collision.ts</c> settles it:
    /// the sub is ONE byte and the <c>00</c> is <c>unknownByte1</c>, the first payload field. The
    /// total is unchanged at 44, so every round-20 offset from <c>characterId</c> onward was right
    /// — and the field round 20 could only call "the u32 that is always 2" is
    /// <c>causeOfDamage</c>, whose values are 0 WeaponDamage, 1 VehicleCollision, 2 ToxicGas,
    /// 3 ExplosiveDamage, 4 FallDamage (zonepackethandlers.ts:904-911).
    /// </para>
    /// </summary>
    internal readonly record struct CollisionDamage(
        ulong CharacterId,
        ulong ObjectCharacterId,
        uint Damage,
        uint CauseOfDamage,
        float X,
        float Y,
        float Z);

    internal const int CollisionDamageLength = 44;

    internal static bool TryReadCollisionDamage(ReadOnlySpan<byte> inner, out CollisionDamage value)
    {
        value = default;

        if (inner.Length < CollisionDamageLength || inner[0] != 0x8f || inner[1] != 0x01)
        {
            return false;
        }

        value = new CollisionDamage(
            BitConverter.ToUInt64(inner[3..11]),
            BitConverter.ToUInt64(inner[11..19]),
            BitConverter.ToUInt32(inner[23..27]),
            BitConverter.ToUInt32(inner[27..31]),
            BitConverter.ToSingle(inner[31..35]),
            BitConverter.ToSingle(inner[35..39]),
            BitConverter.ToSingle(inner[39..43]));
        return true;
    }

    /// <summary>Damage-cause names, indexed by <c>causeOfDamage</c>.</summary>
    internal static string CauseName(uint cause) => cause switch
    {
        0 => "WeaponDamage",
        1 => "VehicleCollision",
        2 => "ToxicGas",
        3 => "ExplosiveDamage",
        4 => "FallDamage",
        _ => $"Cause{cause}",
    };
}
