using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// The <c>ClientUpdate.ItemAdd</c> weapon tail, asserted end to end — round 23, the weapon-tail
/// agent. Called from <see cref="ZoneInventorySelfTest"/> (<c>--selftest-inventory</c>) and, for
/// one check, from <see cref="ZoneWorldSelfTest"/>.
///
/// <para>
/// <b>Why this needs its own file and its own decoder.</b> The capture never adds a weapon — all
/// 16 of its <c>ItemAdd</c>s are 78-byte non-weapons — so there is no recorded wire to replay.
/// The layout is settled instead by the two sources that outrank a guess: the reference packer run
/// under node (<c>tools\tsoracle\inventory\pack.js ItemAdd/weapon-*</c>) and the CLIENT's own
/// deserialiser (<c>FUN_140b416d0</c> → <c>FUN_140b3b3a0</c>, decompiles archived at
/// <c>out\wave20260820-r23\weapon-tail\gh_weapondata_readers.c</c>). <see cref="ReadTail"/> below
/// is a hand-written reader that walks the tail the way the CLIENT walks it — a different piece of
/// code from the writer, so a shared misconception cannot make both agree.
/// </para>
/// </summary>
internal static class ZoneWeaponTailSelfTest
{
    /// <summary>The capture's own characterId, so oracle hex is directly comparable.</summary>
    private const ulong OracleCharacter = 0x6193c0ac0eff7a36UL;

    /// <summary>The guid the oracle cases use for the item (<c>ITEM</c> in pack.js).</summary>
    private const ulong OracleItemGuid = 0x3000000000000001UL;

    /// <summary>Item 68 — the M16A4/AR-15, <c>ITEM_TYPE</c> 26, <c>PARAM1</c> 6. The rifle every
    /// other self-test in this tree grants, and the one the KOTK loot model drops.</summary>
    private const uint RifleItemDefinitionId = 68;

    /// <summary>
    /// <c>node tools\tsoracle\inventory\pack.js ClientUpdate.ItemAdd/weapon-loaded</c> — item 68
    /// equipped in loadout slot 1 while that slot is current (equipment slot 7, RHand), a full
    /// 30-round magazine, fire group 6, both trailing arrays empty. <b>149 bytes.</b>
    /// </summary>
    private const string OracleWeaponLoadedHex =
        "110200367aff0eacc0936186000000440000000000000001000000000000300100000000ffffffff"
        + "ffffffff6500000001000000d0070000d0070000d007000001367aff0eacc0936100000000000100"
        + "00001e00000001060000000200000000000000000000000000000000000000000000000000000701"
        + "0000000000ffff00000000000000000000ffffffff0000000000000000";

    /// <summary>
    /// <c>…/weapon-empty-arrays</c> — the same item with NO ammo slot and NO fire group.
    /// <b>114 bytes</b>, and that number is the whole proof that <c>firegroups</c> is an
    /// <c>array8</c>: 114 = 15 + 62 + <b>37</b>. A u32 count there would make it 117.
    /// </summary>
    private const string OracleWeaponEmptyArraysHex =
        "110200367aff0eacc0936163000000440000000000000001000000000000300100000000ffffffff"
        + "ffffffff6500000001000000d0070000d0070000d007000001367aff0eacc0936100000000000000"
        + "00000007010000000000ffff00000000000000000000ffffffff0000000000000000";

    /// <summary>
    /// <c>…/weapon-slung</c> — loadout slot 3 while slot 1 is current, so the gun is on the back
    /// and <c>getActiveEquipmentSlot</c> answers 0. Same 149 bytes, one byte different.
    /// </summary>
    private const string OracleWeaponSlungHex =
        "110200367aff0eacc0936186000000440000000000000001000000000000300100000000ffffffff"
        + "ffffffff6500000003000000d0070000d0070000d007000001367aff0eacc0936100000000000100"
        + "00001e00000001060000000200000000000000000000000000000000000000000000000000000701"
        + "0000000000ffff00000000000000000000ffffffff0000000000000000";

    /// <summary>
    /// <c>…/weapon-in-bag</c> — the same rifle in a container (definition 117, slot 1). It still
    /// carries its magazine and fire group; only the equipment slot goes to 0.
    /// </summary>
    private const string OracleWeaponInBagHex =
        "110200367aff0eacc093618600000044000000000000000100000000000030010000000002120000"
        + "000000307500000001000000d0070000d0070000d007000001367aff0eacc0936100000000000100"
        + "00001e00000001060000000200000000000000000000000000000000000000000000000000000001"
        + "0000000000ffff00000000000000000000ffffffff0000000000000000";

    // =========================================================================================
    //
    //  ROUND 29 (r29-guns-reload) — THE ORACLE'S MAGAZINE IS AN INPUT, NOT A VERDICT.
    //
    //  The four oracle strings above were produced by running the reference's OWN packer under
    //  node with a full 30-round magazine as its input (`pack.js ClientUpdate.ItemAdd/...`). The
    //  magazine is the one field in them this server now DECIDES rather than copies: under
    //  Kotk2017Loot.ReferenceLootParity a gun the server has never seen holds 0 rounds, because
    //  the reference's generateItem builds `new Weapon(item)` and that constructor defaults ammoCount to 0
    //  (classes/weapon.ts:38).
    //
    //  So the comparison substitutes the same INPUT into the oracle rather than relaxing the
    //  check: 148 of the 149 bytes must still match the reference packer exactly, and the 149th
    //  must be the number ZoneCombat.DefaultMagazineFor states — 0 under parity, 30 with the
    //  switch off, and the test passes in BOTH positions. The guard below refuses to patch
    //  anything that is not the oracle's own 30, so a change to the tail's layout fails loudly
    //  here instead of silently rewriting the wrong dword.
    //
    // =========================================================================================

    /// <summary>Byte offset of <c>ammoSlots[0]</c> in the ItemAdd packet — the u32 straight after
    /// the ammoSlots array count at byte 78. Verified against all three loaded oracle strings and
    /// against the live inventory dump (<c>walk_loadout_1_0x11.bin</c> differs at exactly this
    /// offset and nowhere else).</summary>
    private const int OracleMagazineOffset = 82;

    /// <summary>The magazine the oracle packer was RUN with. Any other value here means the
    /// oracle hex or the tail layout moved, and patching would be a lie.</summary>
    private const uint OracleMagazineAsPacked = 30;

    /// <summary>
    /// The oracle's bytes with its magazine replaced by the one this server states for that item.
    /// See the block comment above. Returns the hex unchanged when the two already agree.
    /// </summary>
    private static string OracleWithOurMagazine(string oracleHex, uint itemDefinitionId)
    {
        byte[] bytes = Convert.FromHexString(oracleHex);
        uint packed = BitConverter.ToUInt32(bytes, OracleMagazineOffset);

        if (packed != OracleMagazineAsPacked)
        {
            Console.WriteLine(
                $"[SELFTEST-INV] ⚠️ the oracle's magazine is not at byte {OracleMagazineOffset} "
                    + $"any more (found {packed}, expected {OracleMagazineAsPacked}) — the weapon "
                    + "tail layout has changed and ZoneWeaponTailSelfTest must be re-derived, not "
                    + "patched.");
            return oracleHex;
        }

        uint ours = (uint)Math.Max(
            ZoneCombat.DefaultMagazineFor(
                itemDefinitionId, ZoneCombatWeapons.For(itemDefinitionId)),
            0);

        if (ours == packed)
        {
            return oracleHex;
        }

        BitConverter.TryWriteBytes(bytes.AsSpan(OracleMagazineOffset, 4), ours);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>What the client reads out of the tail. Field names are the reference's.</summary>
    internal readonly record struct WeaponTail(
        bool Ok,
        string Why,
        byte UnknownBoolean1,
        uint[] AmmoSlots,
        (uint FireGroupId, int Entries)[] FireGroups,
        byte EquipmentSlotId,
        byte UnknownByte2,
        sbyte UnknownByte4,
        sbyte UnknownByte5,
        int UnknownDword3,
        uint CharacterStats,
        uint UnknownArray1,
        int Bytes);

    public static int Run(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- WEAPON TAIL (ItemAdd 11 02 00, round 23) ---");

        int failures = 0;

        failures += OracleBytes();
        failures += GrantedRifle(player);
        failures += NoTailWhereThereIsNone(player);

        return failures;
    }

    // ---- 1. the four packer-oracle replays ----------------------------------------------------

    /// <summary>
    /// Our writer, driven at the oracle's own field values, demanded back byte for byte. This is
    /// the same discipline the capture replays use — the difference is only which authority
    /// produced the expected bytes, because for a weapon there is no capture to use.
    /// </summary>
    private static int OracleBytes()
    {
        int failures = 0;

        ZoneSession s = FakeSession(43101, OracleCharacter, "WeaponTailOracle");

        try
        {
            PlayerRegistry.Add(s);

            // slot 1, and slot 1 is current -> the gun is in the hand, equipment slot 7.
            s.CurrentLoadoutSlot = 1;

            var held = new InventoryItem
            {
                ItemDefinitionId = RifleItemDefinitionId,
                Guid = OracleItemGuid,
                ContainerSlotId = 1,
                Count = 1,
            };

            failures += ExpectHex(
                "ItemAdd for a HELD rifle is the reference packer's own 149 bytes",
                ZoneInventory.ItemAddEquipped(s, held),
                OracleWithOurMagazine(OracleWeaponLoadedHex, RifleItemDefinitionId));

            // The same rifle in loadout slot 3 while slot 1 is current. Its equipment slot is
            // still 7, because that is where THIS server attaches every weapon
            // (RenderEquipmentSlotFor's ACTIVE fallback) and the tail's job is to report where the
            // item actually IS attached. The reference would answer 78/79/81 here from
            // EquipSlotItemClasses; that is an equipment change, not a tail change, and it is
            // named as an open risk in the report rather than invented here.
            var otherSlot = new InventoryItem
            {
                ItemDefinitionId = RifleItemDefinitionId,
                Guid = OracleItemGuid,
                ContainerSlotId = 3,
                Count = 1,
            };

            failures += ExpectHex(
                "ItemAdd for a rifle in a NON-current loadout slot differs only in that slot",
                ZoneInventory.ItemAddEquipped(s, otherSlot),
                OracleWithOurMagazine(OracleWeaponSlungHex, RifleItemDefinitionId));

            failures += ExpectHex(
                "ItemAdd for a rifle IN A BAG keeps its magazine and fire group",
                ZoneInventory.ItemAdd(s, new InventoryItem
                {
                    ItemDefinitionId = RifleItemDefinitionId,
                    Guid = OracleItemGuid,
                    ContainerSlotId = 1,
                    Count = 1,
                },
                    0x3000000000001202UL,
                    117),
                OracleWithOurMagazine(OracleWeaponInBagHex, RifleItemDefinitionId));

            // The width proof. A weapon whose profile has no ammo and no fire group produces the
            // empty-array tail; 114 B is only reachable with a ONE-BYTE firegroups count.
            byte[] emptyArrays = BuildEmptyArrayTailPacket(s);

            failures += ExpectHex(
                "the empty-array weapon tail is 37 B (114 B packet) — firegroups is array8, not u32",
                emptyArrays,
                OracleWeaponEmptyArraysHex);
        }
        finally
        {
            PlayerRegistry.Remove(s.Remote);
        }

        return failures;
    }

    /// <summary>
    /// The empty-array case cannot be produced by granting a real weapon — every shipped weapon
    /// has a fire group, and every one this server would grant has a magazine. It is built here
    /// from the packet the writer DID produce, by replacing the two array bodies, so that the
    /// assertion is still about a length the writer's own arithmetic has to agree with. If the
    /// writer's empty-array size constant were wrong, <c>CheckSize</c> would already have
    /// complained on the loaded packet, which shares every byte of the tail's fixed part.
    /// </summary>
    private static byte[] BuildEmptyArrayTailPacket(ZoneSession s)
    {
        byte[] loaded = ZoneInventory.ItemAddEquipped(s, new InventoryItem
        {
            ItemDefinitionId = RifleItemDefinitionId,
            Guid = OracleItemGuid,
            ContainerSlotId = 1,
            Count = 1,
        });

        // 15 header/length + 62 element = where the tail begins. Keep the 1-byte unknownBoolean1,
        // write both array counts empty, then copy the 31-byte fixed remainder (23 scalars + the
        // two trailing u32 counts) from the loaded packet's own tail.
        const int TailAt = 15 + 62;
        int loadedFixedAt = loaded.Length - 31;

        var outp = new byte[TailAt + 1 + 4 + 1 + 31];
        Array.Copy(loaded, 0, outp, 0, TailAt + 1);
        // ammoSlots count = 0 (u32), firegroups count = 0 (u8) — already zero from allocation.
        Array.Copy(loaded, loadedFixedAt, outp, TailAt + 1 + 4 + 1, 31);

        // Patch the byteswithlength prefix at offset 11 to the new body length.
        uint body = (uint)(outp.Length - 15);
        outp[11] = (byte)body;
        outp[12] = (byte)(body >> 8);
        outp[13] = (byte)(body >> 16);
        outp[14] = (byte)(body >> 24);

        return outp;
    }

    // ---- 2. a real granted rifle, decoded independently ---------------------------------------

    /// <summary>
    /// Grant item 68 through the real path and read the tail back with a reader written from the
    /// CLIENT's decompile. Everything the finding asked for is asserted here: ammo slots &gt; 0,
    /// rounds in the magazine &gt; 0, fire groups &gt; 0, and the fire group id is the one the
    /// shipped weapon table holds for this weapon's <c>PARAM1</c>.
    /// </summary>
    private static int GrantedRifle(ZoneSession player)
    {
        int failures = 0;

        ZoneInventory.EnsureStarterLoadout(player);

        bool granted = ZoneInventory.TryGrant(
            player, RifleItemDefinitionId, 1, out List<byte[]> packets);

        InventoryItem? rifle = ZoneInventory.AllItems(player)
            .FirstOrDefault(i => i.ItemDefinitionId == RifleItemDefinitionId);

        failures += Expect(
            $"a granted AR-15 (item {RifleItemDefinitionId}) lands in the inventory",
            granted && rifle is not null,
            $"{packets.Count} packet(s), item {(rifle is null ? "MISSING" : "found")}");

        if (rifle is null)
        {
            return failures + 1;
        }

        byte[]? itemAdd = packets.FirstOrDefault(p => p is [0x11, 0x02, 0x00, ..]);

        failures += Expect(
            "the grant sends a ClientUpdate.ItemAdd for it",
            itemAdd is not null,
            itemAdd is null ? "no 11 02 00 in the burst" : $"{itemAdd.Length} B");

        if (itemAdd is null)
        {
            return failures + 1;
        }

        WeaponTail tail = ReadTail(itemAdd);

        failures += Expect(
            "the independent reader walks the whole tail and lands exactly on the end",
            tail.Ok,
            tail.Why);

        failures += Expect(
            "ammo_slots_count > 0 — the client is told the gun HAS a magazine",
            tail.AmmoSlots.Length > 0,
            $"ammoSlots = [{string.Join(", ", tail.AmmoSlots)}]");

        // ROUND 29. This used to read "the magazine is not empty", which was true only because
        // ZoneCombat.StartWeaponsLoaded handed every unseen gun a full clip. Under
        // ParityGunsSpawnEmpty a gun off the floor holds NOTHING and an empty magazine is the
        // correct answer — the reference session held its looted AK at ammoSlots=[0] and fired
        // and reloaded from there (fire-gate-report §2.1). What must stay true either way is the
        // one thing that would actually break the client: the ammo SLOT still exists (checked
        // above), and the number in it is the number this server's own rule states rather than an
        // accident of whichever code path built the packet.
        uint expectedMagazine = (uint)Math.Max(
            ZoneCombat.DefaultMagazineFor(
                RifleItemDefinitionId, ZoneCombatWeapons.For(RifleItemDefinitionId)),
            0);

        failures += Expect(
            "the magazine on the wire is exactly what DefaultMagazineFor states for this gun",
            tail.AmmoSlots.Length > 0 && tail.AmmoSlots[0] == expectedMagazine,
            tail.AmmoSlots.Length > 0
                ? $"{tail.AmmoSlots[0]} round(s), rule says {expectedMagazine} "
                    + $"(ParityGunsSpawnEmpty={ZoneCombat.ParityGunsSpawnEmpty})"
                : "no ammo slot at all");

        failures += Expect(
            "fire_groups_count > 0 — the client is told the gun HAS a fire group",
            tail.FireGroups.Length > 0,
            $"firegroups = [{string.Join(", ", tail.FireGroups.Select(g => $"{g.FireGroupId}({g.Entries})"))}]");

        uint weaponDefinition = ZoneCombatWeapons.WeaponDefinitionIdFor(RifleItemDefinitionId);
        uint expectedFireGroup =
            ZoneWeaponDefinitions.Rows.TryGetValue(
                weaponDefinition, out ZoneWeaponDefinitions.WeaponTableRow row)
                ? row.FireGroupId
                : 0;

        failures += Expect(
            "the fire group on the wire is the one the SHIPPED weapon table holds for this PARAM1",
            tail.FireGroups.Length > 0 && expectedFireGroup != 0
                && tail.FireGroups[0].FireGroupId == expectedFireGroup,
            $"item {RifleItemDefinitionId} -> weapon definition {weaponDefinition} -> fire group "
                + $"{expectedFireGroup}, wire says "
                + (tail.FireGroups.Length > 0 ? tail.FireGroups[0].FireGroupId.ToString() : "none"));

        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(RifleItemDefinitionId);

        // ROUND 29. The point of this check has never been the NUMBER — it is that the HUD and
        // the trigger cannot disagree. Before this round both sides spelled out
        // "StartWeaponsLoaded ? ClipSize : 0" separately and this check compared the wire against
        // one of the two copies; now there is a single expression and this compares the wire
        // against it, which is the invariant that was actually meant. It holds with the switch on
        // (0 == 0) and with it off (30 == 30).
        failures += Expect(
            "the magazine on the wire is the same number the FIRING side would use",
            tail.AmmoSlots.Length > 0 && tail.AmmoSlots[0] == expectedMagazine,
            $"wire {(tail.AmmoSlots.Length > 0 ? tail.AmmoSlots[0] : 0)}, ZoneCombat would hand "
                + $"this guid {expectedMagazine} (item {RifleItemDefinitionId}, clip "
                + $"{profile.ClipSize}, ammo item {profile.AmmoItemId})");

        failures += Expect(
            "the three signed sentinels the reference writes are -1, not 0",
            tail.UnknownByte4 == -1 && tail.UnknownByte5 == -1 && tail.UnknownDword3 == -1,
            $"unknownByte4 {tail.UnknownByte4}, unknownByte5 {tail.UnknownByte5}, "
                + $"unknownDword3 {tail.UnknownDword3}");

        failures += Expect(
            "unknownByte2 is the reference's 1 and both trailing arrays are empty",
            tail.UnknownByte2 == 1 && tail.CharacterStats == 0 && tail.UnknownArray1 == 0,
            $"unknownByte2 {tail.UnknownByte2}, characterStats {tail.CharacterStats}, "
                + $"unknownArray1 {tail.UnknownArray1}");

        // EQUIP: draw it, and the same tail must now name the RHand.
        uint loadoutSlot = ZoneInventory.LoadoutSlotForPublic(RifleItemDefinitionId);
        byte[] equipped = ZoneInventory.ItemAddEquipped(
            player,
            new InventoryItem
            {
                ItemDefinitionId = RifleItemDefinitionId,
                Guid = rifle.Guid,
                ContainerSlotId = loadoutSlot,
                Count = 1,
            });

        uint before = player.CurrentLoadoutSlot;
        player.CurrentLoadoutSlot = loadoutSlot;

        byte[] held = ZoneInventory.ItemAddEquipped(
            player,
            new InventoryItem
            {
                ItemDefinitionId = RifleItemDefinitionId,
                Guid = rifle.Guid,
                ContainerSlotId = loadoutSlot,
                Count = 1,
            });

        player.CurrentLoadoutSlot = before;

        // The same rifle written as a BAG item: attached to nothing, so equipment slot 0.
        byte[] inBag = ZoneInventory.ItemAddCarried(
            player,
            new InventoryItem
            {
                ItemDefinitionId = RifleItemDefinitionId,
                Guid = rifle.Guid,
                ContainerSlotId = 1,
                Count = 1,
            });

        WeaponTail bagTail = ReadTail(inBag);
        WeaponTail heldTail = ReadTail(held);
        WeaponTail equippedTail = ReadTail(equipped);

        failures += Expect(
            "equipment_slot_id is getActiveEquipmentSlot, not a constant: 7 (RHand) for a rifle in "
                + "a loadout slot, 0 for the same rifle sitting in the bag",
            heldTail.Ok && bagTail.Ok && equippedTail.Ok
                && heldTail.EquipmentSlotId == 7 && bagTail.EquipmentSlotId == 0,
            $"loadout {heldTail.EquipmentSlotId}, bag {bagTail.EquipmentSlotId} "
                + $"(loadout slot {loadoutSlot}, current {before})");

        Console.WriteLine(
            "[SELFTEST-INV]    ℹ️ UNPROVEN/divergent: a weapon in a loadout slot that is NOT the "
                + "current one still names equipment slot 7 here, because that is where this "
                + "server attaches it. The reference's getAvailablePassiveEquipmentSlot would "
                + "answer 78/79/81 for ITEM_CLASS 4096 (EquipSlotItemClasses.json). Changing that "
                + "moves the MODEL, not the tail — see weapon-tail-report.md, open risks.");

        failures += Expect(
            "equipping does not change the magazine or the fire group",
            heldTail.AmmoSlots.Length == tail.AmmoSlots.Length
                && heldTail.FireGroups.Length == tail.FireGroups.Length
                && heldTail.AmmoSlots.SequenceEqual(tail.AmmoSlots),
            $"bag [{string.Join(",", tail.AmmoSlots)}] vs equipped "
                + $"[{string.Join(",", heldTail.AmmoSlots)}]");

        Console.WriteLine(
            $"[SELFTEST-INV]    tail is {tail.Bytes} B, packet {itemAdd.Length} B "
                + $"(ReferenceWeaponTailContents={ZoneInventory.ReferenceWeaponTailContents}, "
                + $"WeaponTailAmmoFromCombatState={ZoneInventory.WeaponTailAmmoFromCombatState})");

        return failures;
    }

    // ---- 3. the packets that must NOT grow a tail ---------------------------------------------

    /// <summary>
    /// <c>ItemUpdate</c> and the container packets carry the bare 62-byte item element — the 1087
    /// <c>clientUpdate.ts</c> gives <c>0x110300</c> a plain <c>schema</c> of <c>itemSchema</c> with
    /// no <c>weaponData</c>, and <c>containerData</c> (shared.ts:2712) does the same. A weapon must
    /// not make either of them longer.
    /// </summary>
    private static int NoTailWhereThereIsNone(ZoneSession player)
    {
        int failures = 0;

        InventoryItem? rifle = ZoneInventory.AllItems(player)
            .FirstOrDefault(i => i.ItemDefinitionId == RifleItemDefinitionId);

        if (rifle is null)
        {
            return Expect("a rifle to test ItemUpdate with", false, "none in the inventory");
        }

        byte[] update = ZoneInventory.ItemUpdate(player, rifle);

        failures += Expect(
            "ClientUpdate.ItemUpdate for a WEAPON is still 73 B — it has no weaponData at all",
            update.Length == 73,
            $"{update.Length} B (3 + 8 + 62)");

        // The container list carries the bare element too (containerData, shared.ts:2712). Proved
        // by measurement: putting a WEAPON in the carried grid must grow the packet by exactly one
        // 66-byte element (4 hash key + the 62-byte element), not by an element plus a tail.
        // The weapon is placed directly because the loadout fork would otherwise take it — a rifle
        // is 1500 bulk against a 200-bulk carrier and can never legitimately be in the bag.
        int before = ZoneInventory.UpdateEquippedContainer(player).Length;

        player.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = RifleItemDefinitionId,
            Guid = ZoneInventory.MintItemGuid(player),
            ContainerSlotId = ZoneInventory.ContainerSlotFor(player.Inventory.Count),
            Count = 1,
        });

        int after = ZoneInventory.UpdateEquippedContainer(player).Length;

        player.Inventory.RemoveAt(player.Inventory.Count - 1);
        ZoneInventory.Renumber(player);

        failures += Expect(
            "Container.UpdateEquippedContainer grows by ONE bare 66-byte element for a weapon — "
                + "the weapon tail rides ItemAdd and nothing else",
            after - before == 4 + 62,
            $"{before} B -> {after} B, delta {after - before} (expected 66)");

        return failures;
    }

    // ---- the independent reader ----------------------------------------------------------------

    /// <summary>
    /// Walk an <c>ItemAdd</c>'s weapon tail the way the CLIENT walks it. Every width here comes
    /// from the decompiled reader, not from the writer above:
    /// <c>FUN_1404a7a70</c> u8 · <c>FUN_140b3b8e0</c> i32 count then count × u32 ·
    /// a ONE-BYTE firegroups count then count × (<c>FUN_140b3b650</c>: u32 id, u8 count,
    /// count × 13 B) · eleven scalars totalling 23 B · two i32 counts.
    /// </summary>
    internal static WeaponTail ReadTail(byte[] packet)
    {
        var empty = Array.Empty<uint>();
        var noGroups = Array.Empty<(uint, int)>();

        if (packet.Length < 15 + 62 + 1)
        {
            return new WeaponTail(false, $"packet is only {packet.Length} B", 0, empty, noGroups,
                0, 0, 0, 0, 0, 0, 0, 0);
        }

        int bodyLength = BitConverter.ToInt32(packet, 11);
        int end = 15 + bodyLength;

        if (end != packet.Length)
        {
            return new WeaponTail(false,
                $"byteswithlength says {bodyLength} B of body but the packet holds "
                    + $"{packet.Length - 15} B", 0, empty, noGroups, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        int at = 15 + 62;
        int start = at;

        byte unknownBoolean1 = packet[at++];

        int ammoCount = BitConverter.ToInt32(packet, at);
        at += 4;

        if (ammoCount < 0 || at + (ammoCount * 4) > end)
        {
            return new WeaponTail(false, $"ammoSlots count {ammoCount} overruns the body",
                unknownBoolean1, empty, noGroups, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        var ammo = new uint[ammoCount];

        for (int i = 0; i < ammoCount; i++, at += 4)
        {
            ammo[i] = BitConverter.ToUInt32(packet, at);
        }

        // THE WIDTH THAT MATTERED: one byte, not four.
        int groupCount = packet[at++];
        var groups = new (uint, int)[groupCount];

        for (int i = 0; i < groupCount; i++)
        {
            if (at + 5 > end)
            {
                return new WeaponTail(false, $"firegroup {i} overruns the body",
                    unknownBoolean1, ammo, noGroups, 0, 0, 0, 0, 0, 0, 0, 0);
            }

            uint id = BitConverter.ToUInt32(packet, at);
            at += 4;
            int entries = packet[at++];
            at += entries * 13;
            groups[i] = (id, entries);
        }

        if (at + 23 + 8 > end)
        {
            return new WeaponTail(false,
                $"only {end - at} B left where the 23-byte scalar block plus two counts must be",
                unknownBoolean1, ammo, groups, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        byte equipmentSlotId = packet[at];
        byte unknownByte2 = packet[at + 1];
        // 0 equipmentSlotId | 1 unknownByte2 | 2..5 unknownDword1 | 6 unknownByte3
        // 7 unknownByte4 | 8 unknownByte5 | 9..12 unknownFloat1 | 13 unknownByte6
        // 14..17 unknownDword2 | 18 unknownByte7 | 19..22 unknownDword3
        sbyte unknownByte4 = (sbyte)packet[at + 7];
        sbyte unknownByte5 = (sbyte)packet[at + 8];
        int unknownDword3 = BitConverter.ToInt32(packet, at + 19);
        at += 23;

        uint characterStats = BitConverter.ToUInt32(packet, at);
        uint unknownArray1 = BitConverter.ToUInt32(packet, at + 4);
        at += 8;

        bool ok = at == end;

        return new WeaponTail(
            ok,
            ok
                ? $"{at - start} B of tail, ending exactly on the body's last byte"
                : $"ended at {at} but the body ends at {end} — {end - at} B adrift",
            unknownBoolean1, ammo, groups, equipmentSlotId, unknownByte2, unknownByte4,
            unknownByte5, unknownDword3, characterStats, unknownArray1, at - start);
    }

    /// <summary>
    /// The one check <see cref="ZoneWorldSelfTest"/> borrows: an <c>ItemAdd</c> for a weapon
    /// carries a magazine and a fire group, and parses clean.
    /// </summary>
    internal static bool ItemAddCarriesWeaponTail(byte[] itemAdd, out string detail)
    {
        WeaponTail tail = ReadTail(itemAdd);

        detail = tail.Ok
            ? $"tail {tail.Bytes} B, ammoSlots [{string.Join(",", tail.AmmoSlots)}], firegroups "
                + $"[{string.Join(",", tail.FireGroups.Select(g => g.FireGroupId))}], equipment slot "
                + $"{tail.EquipmentSlotId}"
            : tail.Why;

        return tail.Ok && tail.AmmoSlots.Length > 0 && tail.AmmoSlots[0] > 0
            && tail.FireGroups.Length > 0;
    }

    // ---- plumbing --------------------------------------------------------------------------------

    private static int ExpectHex(string what, byte[] got, string expectedHex)
    {
        string expected = expectedHex.Replace("\n", string.Empty).Replace(" ", string.Empty);
        string actual = Convert.ToHexString(got).ToLowerInvariant();

        if (actual == expected)
        {
            return Expect(what, true, $"{got.Length} B, byte-identical to the packer oracle");
        }

        int at = 0;

        while (at < actual.Length && at < expected.Length && actual[at] == expected[at])
        {
            at++;
        }

        return Expect(
            what,
            false,
            $"{got.Length} B vs the oracle's {expected.Length / 2} B; first difference at byte "
                + $"{at / 2}\n                       ours     {actual}\n"
                + $"                       oracle   {expected}");
    }

    private static int Expect(string what, bool ok, string detail)
    {
        Console.WriteLine(
            ok
                ? $"[SELFTEST-INV] ✅ {what}\n                       {detail}"
                : $"[SELFTEST-INV] ⚠️ {what}\n                       {detail}");

        return ok ? 0 : 1;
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
}
