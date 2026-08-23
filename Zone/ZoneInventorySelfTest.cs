using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <c>--selftest-inventory</c> — the WHOLE 1087 inventory loop, offline, in-process, with every
/// packet asserted.
///
/// <para>
/// <b>Why it exists.</b> The wave brief: "so inventory can be regression-tested WITHOUT a
/// click-test". Every inventory failure on this protocol is silent — a drag that produces nothing,
/// an item that never appears, a stack that quietly becomes two. Nothing errors, on either side.
/// This drives the same code the real client drives (the REAL inbound dispatch for
/// <c>Container.MoveItem</c>, <c>Items.RequestUseItem</c> and <c>Loadout.SelectSlot</c>), and
/// asserts on sizes and contents that are known in advance.
/// </para>
/// <para>
/// It is not a click-test and it is not a bot run. It proves the SERVER produces the right bytes
/// at the right moment for a given request. <c>--inventory-walk</c> in
/// <c>H1Z1.BotClient</c> is the companion that proves those bytes survive the wire.
/// </para>
/// <para>
/// Run: <c>dotnet run -- --selftest-inventory</c>
/// </para>
/// </summary>
internal static class ZoneInventorySelfTest
{
    /// <summary>The capture's own characterId, so hex is directly comparable to the invdump.</summary>
    private const ulong CaptureCharacter = 0x6193c0ac0eff7a36UL;

    /// <summary>
    /// <c>node tools/tsoracle/inventory/pack.js Container.InitEquippedContainers/kotk-zero-durability</c>
    /// — the capture's own in-world container with the durability triple zeroed, which is what
    /// this server writes for a non-weapon. 135 B.
    ///
    /// <para>
    /// The capture's own bytes differ in exactly 12: it carries <c>2000 / 5400 / 2000</c> for item
    /// 2423 and no branch of the reference's <c>getItemBaseDurability</c> produces that for an
    /// <c>ITEM_TYPE 1</c>, non-convey item (it answers 0). The per-item durability table the
    /// captured reference server uses is therefore <b>UNPROVEN</b> and is not guessed at here — see the
    /// round-22 report.
    /// </para>
    /// </summary>
    private const string OracleInitEquippedContainersHex =
        "c90200367aff0eacc09361367aff0eacc09361010000002b0000000212000000000030750000"
        + "00367aff0eacc093610f27000001000000770900007709000000000000031200000000003004"
        + "000000000212000000000030750000000100000000000000000000000000000001367aff0eac"
        + "c093610000000001c80000001c0000000400000001";

    public static void Run()
    {
        Console.WriteLine(
            "[SELFTEST-INV] the 1087 inventory loop, offline, through the real inbound handlers.");

        // The writers' own boot checks. A failure here makes everything after it meaningless.
        ZoneLoadout.SelfCheck();
        ZoneContainers.SelfCheck();
        ZoneItemUse.SelfCheck();

        int failures = 0;

        failures += CaptureBytes();
        failures += ZoneCrafting.SelfCheck();

        ZoneSession player = FakeSession(43001, 0xAAAA_0000_0000_0011, "InvTester");

        try
        {
            PlayerRegistry.Add(player);
            player.ClientIsReadyCount = 2;
            player.WorldReleased = true;
            player.HasPlayerPosition = true;
            player.Match.Reset();

            failures += StarterLoadout(player);
            failures += PickupAndStacks(player);
            failures += DragSplitMerge(player);
            failures += EquipAndHotbar(player);
            failures += Consumables(player);
            failures += Wearables(player);
            failures += Backpack(player);
            failures += Refusals(player);
            failures += DropToFloor(player);
            failures += PanelPickup(player);          // ROUND 23
            failures += LoadoutGrid(player);          // ROUND 23
            failures += SendSelfLoadoutGate(player);  // ROUND 24 (sendself-profile agent)
            failures += ZoneWeaponTailSelfTest.Run(player);   // ROUND 23 (weapon-tail agent)
            failures += ReferenceSession(player);    // ROUND 25 (inventory-oracle)

            // ROUND 26 (item-actions) runs LAST on purpose: it shreds, salvages, unloads and
            // un-equips, so every one of its checks changes state that an earlier check reads.
            failures += ItemActions(player);

            // ROUND 27 (r27-quick-slots) runs on a FRESH session: it asserts which loadout slot a
            // pickup lands in, and every check above has been filling and emptying this one's
            // slots for two thousand lines.
            failures += QuickSlots();

            // ROUND 35 (r35-hotbar) — USER RULINGS (c) and (a). Same reason as QuickSlots for
            // running on a fresh session: it asserts what the STARTER loadout holds, and the
            // sections above have equipped, dropped and shredded their way through the shared
            // one for two thousand lines.
            failures += Hotbar2017();
        }
        finally
        {
            PlayerRegistry.Remove(player.Remote);
        }

        Console.WriteLine(
            failures == 0
                ? "[SELFTEST-INV] ✅ all checks passed."
                : $"[SELFTEST-INV] ⚠️ {failures} CHECK(S) FAILED — read the ⚠️ lines above.");
    }

    // ---- 1. the two capture-proven packets ----------------------------------------------------

    /// <summary>
    /// The two packets the capture settles, replayed with the capture's own field values and
    /// demanded back byte for byte: <c>Loadout.SetLoadoutSlots</c> (660 B) and
    /// <c>Container.InitEquippedContainers</c> (135 B).
    /// </summary>
    private static int CaptureBytes()
    {
        Console.WriteLine("[SELFTEST-INV] --- CAPTURE REPLAY ---");

        int failures = 0;

        ZoneSession replay = FakeSession(43002, CaptureCharacter, "Capture");

        ZoneInventory.EnsureStarterLoadout(replay);

        // Overwrite the seeded carrier and bag with the capture's own guids so the hex lines up.
        replay.Loadout[ZoneInventory.ContainerLoadoutSlotId] = new InventoryItem
        {
            ItemDefinitionId = 3156,
            Guid = 0x3000000000001202UL,
            ContainerSlotId = ZoneInventory.ContainerLoadoutSlotId,
            Count = 1,
        };

        replay.Inventory.Clear();
        replay.Inventory.Add(new InventoryItem
        {
            ItemDefinitionId = 2423,
            Guid = 0x3000000000001203UL,
            ContainerSlotId = 1,
            Count = 4,
        });

        // ⚠ THE CAPTURE'S CHARACTER WORE ONE CONTAINER, AND THE REPLAY HAS TO WEAR ONE TOO.
        // The oracle hex below is the capture's own `c9 02`, and its containers_count is 1
        // (`invdump/inventory_1118_s2c.txt` [8]: `... 01000000 2b000000 8706... 75000000 ...`).
        // EnsureStarterLoadout seeds THIS server's KOTK kit, which wears a belt pouch at loadout
        // slot 25 as well as the carrier at 43 — so once round 24 started declaring every
        // container-holding slot (ZoneInventory.DeclareAllLoadoutContainers, proven against the
        // local reference's own three-container packet) the replay stopped being a replay of the
        // capture and became a replay of our starter kit. Strip the extras: a byte-exact oracle
        // test is only meaningful when the INPUT is the oracle's input too.
        //
        // The pouch is not discarded, it is moved to the second assertion below, where the
        // multi-container shape is checked on purpose instead of by accident.
        var extraContainers = new List<(uint Slot, InventoryItem Item)>();

        foreach ((uint slot, InventoryItem item) in ZoneInventory.LoadoutContainers(replay))
        {
            if (slot != ZoneInventory.ContainerLoadoutSlotId)
            {
                extraContainers.Add((slot, item));
                replay.Loadout.Remove(slot);
            }
        }

        byte[] init = ZoneInventory.InitEquippedContainers(replay);
        string initHex = Convert.ToHexString(init).ToLowerInvariant();

        failures += Expect(
            "Container.InitEquippedContainers replays the capture's KOTK container (135 B, "
                + "loadout slot 43, definition 117, maxBulk 200, unknownDword1 28) — ONE "
                + "container, because the capture's own character wore one",
            initHex == OracleInitEquippedContainersHex,
            initHex == OracleInitEquippedContainersHex
                ? $"{init.Length} B, byte-identical to the packer oracle, containers_count=1 "
                    + $"({extraContainers.Count} non-carrier container(s) removed from the seeded "
                    + "KOTK kit so the input matches the capture's)"
                : $"ours {initHex}\n                       want {OracleInitEquippedContainersHex}");

        // ---- and now the OTHER case, explicitly -------------------------------------------------
        //
        // A KOTK character wearing the carrier AND the belt pouch must declare BOTH, which is the
        // shape the local TS-1087 reference sends: `containers_count = 3`, keyed by LOADOUT SLOT,
        // each with its own guid and definition, and the inactive ones EMPTY
        // (out/refsessions/20260821-185613-r24final/packets.log, slots 10/14/25, defs 21/29/49).
        // The carrier element must be UNCHANGED by the pouch's presence — that is what makes the
        // two assertions independent rather than one assertion written twice.
        foreach ((uint slot, InventoryItem item) in extraContainers)
        {
            replay.Loadout[slot] = item;
        }

        byte[] both = ZoneInventory.InitEquippedContainers(replay);

        List<(uint Slot, InventoryItem Item)> declared = ZoneInventory.LoadoutContainers(replay);

        // containers_count sits at offset 19: 3 header + 8 characterId + 8 characterId.
        uint declaredCount = both.Length > 23 ? BitConverter.ToUInt32(both, 19) : 0;

        // The carrier element must be untouched: everything before the count and everything from
        // the count's end to the one-container packet's end has to survive verbatim.
        bool carrierIntact = both.Length >= init.Length
            && both.AsSpan(0, 19).SequenceEqual(init.AsSpan(0, 19))
            && both.AsSpan(23, init.Length - 23).SequenceEqual(init.AsSpan(23, init.Length - 23));

        failures += Expect(
            "...and with the belt pouch worn as well, the SAME session declares TWO containers "
                + "— one per loadout slot that holds a container item, the reference's own "
                + "shape — with the carrier's element byte-identical to the one-container "
                + "packet and the pouch APPENDED, not merged into it",
            ZoneInventory.DeclareAllLoadoutContainers
                && declared.Count == 2
                && declaredCount == 2
                && carrierIntact
                && both.Length == init.Length + 46,
            $"{both.Length} B (one-container {init.Length} B + 46 for one empty element), "
                + $"containers_count={declaredCount}, slots "
                + $"[{string.Join(", ", declared.Select(c => c.Slot))}], carrier element intact="
                + $"{carrierIntact}, DeclareAllLoadoutContainers="
                + $"{ZoneInventory.DeclareAllLoadoutContainers}");

        // The appended element must be the POUCH: loadout slot 25, container definition 49, and
        // EMPTY — this server's inventory model is one flat list per session, so only the active
        // bag carries items. That deviation from the reference (whose slot-25 pouch holds two) is
        // deliberate and is recorded in ZoneInventory.DeclareAllLoadoutContainers.
        //
        // Element layout from the writer: u32 loadoutSlotId, u64 guid, u32 definitionId,
        // u64 associatedCharacterId, u32 slots, u32 itemsCount, ...
        uint pouchSlot = 0;
        uint pouchDefinition = 0;
        uint pouchItems = uint.MaxValue;

        if (both.Length >= init.Length + 46)
        {
            int at = init.Length;
            pouchSlot = BitConverter.ToUInt32(both, at);
            pouchDefinition = BitConverter.ToUInt32(both, at + 12);
            pouchItems = BitConverter.ToUInt32(both, at + 28);
        }

        failures += Expect(
            "the appended element IS the belt pouch and it is EMPTY — loadout slot 25, "
                + "container definition 49, items_count 0. A loadout slot that holds a container "
                + "item and has NO declared instance is the one case the client's "
                + "LoadoutSlotContainerDataSource getter FUN_140b77230 cannot resolve",
            pouchSlot == 25 && pouchDefinition == 49 && pouchItems == 0,
            $"slot {pouchSlot}, definition {pouchDefinition}, items {pouchItems}; element "
                + Convert.ToHexString(both, init.Length, both.Length - init.Length)
                    .ToLowerInvariant());

        return failures;
    }

    // ---- 2. the starter loadout ---------------------------------------------------------------

    private static int StarterLoadout(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- STARTER LOADOUT ---");

        int failures = 0;

        byte[] loadout = ZoneLoadout.SetLoadoutSlots(player);

        int expectedBytes = 2 + 8 + 4 + 4 + (ZoneLoadout.Slots.Count * 29) + 4;

        failures += Expect(
            $"SetLoadoutSlots declares every slot of loadout {ZoneLoadout.ActiveLoadoutId} "
                + $"({ZoneLoadout.Slots.Count}) — the round-22 zero-c2s fix",
            loadout.Length == expectedBytes
                && loadout[0] == 0x87 && loadout[1] == 0x04
                && BitConverter.ToUInt32(loadout.AsSpan()[10..14]) == ZoneLoadout.ActiveLoadoutId
                && BitConverter.ToUInt32(loadout.AsSpan()[14..18]) == (uint)ZoneLoadout.Slots.Count,
            $"{loadout.Length} B (expected {expectedBytes}), loadout id "
                + $"{BitConverter.ToUInt32(loadout.AsSpan()[10..14])}, "
                + $"{BitConverter.ToUInt32(loadout.AsSpan()[14..18])} slot(s)");

        failures += Expect(
            "currentSlotId is FISTS (7), not 0 — 0 is not a slot of any loadout",
            BitConverter.ToUInt32(loadout.AsSpan()[^4..]) == ZoneLoadout.FistsLoadoutSlot,
            $"currentSlotId={BitConverter.ToUInt32(loadout.AsSpan()[^4..])}");

        failures += Expect(
            "loadout slot 7 holds item 85 (Weapon_Empty.adr) — the fists, as the capture does",
            player.Loadout.TryGetValue(ZoneLoadout.FistsLoadoutSlot, out InventoryItem? fists)
                && fists.ItemDefinitionId == ZoneLoadout.FistsItemDefinitionId,
            player.Loadout.TryGetValue(ZoneLoadout.FistsLoadoutSlot, out InventoryItem? f)
                ? $"item {f.ItemDefinitionId}"
                : "EMPTY");

        failures += Expect(
            "the starter loadout carries Field Bandage 2423 x4 in slot 40 (Q), exactly as the "
                + "captured first in-world loadout",
            player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotQ, out InventoryItem? bandages)
                && bandages.ItemDefinitionId == ZoneInventory.StarterBandageItemDefinitionId
                && bandages.Count == ZoneInventory.StarterBandageCount,
            player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotQ, out InventoryItem? starterBandages)
                ? $"item {starterBandages.ItemDefinitionId} x{starterBandages.Count}"
                : "slot 40 EMPTY");

        failures += Expect(
            "the capture-proven starter shoes project from equipment slot 5 into loadout slot 13",
            player.Outfit.Any(a => a.Slot == 5 && a.ItemDefinitionId == 3711)
                && player.Loadout.TryGetValue(13, out InventoryItem? shoes)
                && shoes.ItemDefinitionId == 3711,
            $"outfit [{string.Join(", ", player.Outfit.Select(a => $"{a.Slot}={a.ItemDefinitionId}"))}], "
                + $"loadout 13={player.Loadout.GetValueOrDefault(13u)?.ItemDefinitionId}");

        failures += Expect(
            $"the carrying container is worn in loadout slot {ZoneInventory.ContainerLoadoutSlotId} "
                + $"and its guid IS the container's guid",
            ZoneInventory.CarryContainerItem(player) is not null
                && ZoneInventory.CarryContainerItem(player)!.Guid
                    == ZoneInventory.ContainerGuidFor(player),
            $"item {ZoneInventory.CarryContainerItem(player)?.ItemDefinitionId}, "
                + $"guid 0x{ZoneInventory.ContainerGuidFor(player):x16}, "
                + $"definition {ZoneInventory.ContainerDefinitionFor(player)}, "
                + $"{ZoneInventory.ContainerMaxBulkFor(player)} bulk");

        byte[] access = ZoneInventory.BeginCharacterAccess(player);

        failures += Expect(
            "the self-access grant is the reference's 32 bytes (the round-9 gate)",
            access.Length == 32 && access[0] == 0xf1 && access[1] == 0x01 && access[2] == 0x00,
            Describe(access));

        // ROUND 27 (one line, declared): the retail starter kit's own assertions - no gun in the
        // hands, no backpack, no armour, the carrier still there and still invisible, and the
        // loadout still 22 slots wide so the gates above keep passing.
        Console.WriteLine("[SELFTEST-INV] --- RETAIL STARTER KIT (round 27) ---");
        failures += ZoneLoadout.SelfTestRetailStarterKit(player);

        return failures;
    }

    // ---- 3. pickup and stacking ---------------------------------------------------------------

    private static int PickupAndStacks(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- PICKUP / STACKS ---");

        int failures = 0;

        // ROUND 27: the fixture is .223 ammunition, not a bandage. Item 24 is no longer a BAG
        // item — the client's own ItemClassMappings gives it the quick-use class its KOTK twin
        // 2423 carries, so it now lands on the Q tile. 1429 has ITEM_CLASS 16053, no mapping
        // row and therefore no loadout home, which is exactly what a bag-stack test needs.
        const uint Bandage = 1429;      // .223 Round — MAX_STACK_SIZE 9999, BULK 1

        bool granted = ZoneInventory.TryGrant(player, Bandage, 3, out List<byte[]> first);

        failures += Expect(
            "a pickup answers with ItemAdd (78 B) + UpdateEquippedContainer",
            granted
                && first.Any(p => p.Length == 78 && p[0] == 0x11 && p[1] == 0x02 && p[2] == 0x00)
                && first.Any(p => p[0] == 0xc9 && p[1] == 0x06 && p[2] == 0x00),
            granted ? string.Join(", ", first.Select(Describe)) : "REFUSED");

        int stacksBefore = player.Inventory.Count;

        _ = ZoneInventory.TryGrant(player, Bandage, 2, out List<byte[]> second);

        failures += Expect(
            "a second lot of the same item MERGES into the stack (ItemUpdate 73 B), it does not "
                + "make a second tile",
            player.Inventory.Count == stacksBefore
                && player.Inventory.Any(i => i.ItemDefinitionId == Bandage && i.Count == 5)
                && second.Any(p => p.Length == 73 && p[0] == 0x11 && p[1] == 0x03 && p[2] == 0x00),
            $"{player.Inventory.Count} stack(s), counts "
                + $"[{string.Join(",", player.Inventory.Select(i => i.Count))}] — "
                + string.Join(", ", second.Select(Describe)));

        return failures;
    }

    // ---- 4. drag, split, merge ----------------------------------------------------------------

    private static int DragSplitMerge(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- DRAG / SPLIT / MERGE ---");

        int failures = 0;

        InventoryItem stack = player.Inventory.First(i => i.ItemDefinitionId == 1429);
        int before = stack.Count;

        // A REAL inbound drag with count 2 onto an EMPTY cell — that is a SPLIT.
        List<byte[]> split = ZoneContainers.Handle(
            player,
            MoveItem(
                ZoneInventory.ContainerGuidFor(player), player.Character.CharacterId,
                stack.Guid, player.Character.CharacterId, count: 2, newSlotId: 9));

        InventoryItem? half = player.Inventory.FirstOrDefault(
            i => i.ItemDefinitionId == 1429 && i.Guid != stack.Guid);

        failures += Expect(
            "MoveItem with count < the stack splits it: a new guid with that many, the source "
                + "corrected by ItemUpdate",
            half is not null && half.Count == 2 && stack.Count == before - 2
                && split.Any(p => p[0] == 0x11 && p[1] == 0x03)
                && split.Any(p => p[0] == 0x11 && p[1] == 0x02),
            half is null
                ? "no second stack appeared"
                : $"source x{stack.Count}, split x{half.Count} at slot {half.ContainerSlotId} — "
                    + string.Join(", ", split.Select(Describe)));

        if (half is not null)
        {
            // ...and dragging it back on top MERGES.
            List<byte[]> merge = ZoneContainers.Handle(
                player,
                MoveItem(
                    ZoneInventory.ContainerGuidFor(player), player.Character.CharacterId,
                    half.Guid, player.Character.CharacterId,
                    count: 2, newSlotId: (int)stack.ContainerSlotId));

            failures += Expect(
                "dragging a stack onto a stack of the same thing merges them and deletes the "
                    + "emptied guid",
                stack.Count == before
                    && !player.Inventory.Contains(half)
                    && merge.Any(p => p[0] == 0x11 && p[1] == 0x04),
                $"x{stack.Count} in one stack, {player.Inventory.Count} stack(s) carried — "
                    + string.Join(", ", merge.Select(Describe)));
        }

        return failures;
    }

    // ---- 5. equip, hotbar, unequip ------------------------------------------------------------

    private static int EquipAndHotbar(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- EQUIP / HOTBAR / UNEQUIP ---");

        int failures = 0;

        uint weapon = FirstShippableWeapon();

        if (weapon == 0)
        {
            Console.WriteLine(
                "[SELFTEST-INV] no shippable weapon in the datasheets on this machine — the "
                    + "weapon path needs a reference data checkout. Skipped.");
            return 0;
        }

        _ = ZoneInventory.TryGrant(player, weapon, 1, out _);

        InventoryItem? gun = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == weapon)
            ?? player.Loadout.Values.FirstOrDefault(i => i.ItemDefinitionId == weapon);

        if (gun is null)
        {
            return failures + Expect(
                $"weapon {weapon} is somewhere after the pickup",
                false,
                "NOT carried and NOT equipped — see the [LOOT] refusal line above");
        }

        if (player.Inventory.Contains(gun))
        {
            _ = ZoneInventoryActions.TryEquip(player, gun.Guid, 0, out _);
        }

        uint weaponSlot = player.CurrentLoadoutSlot;

        failures += Expect(
            "the weapon is in a WEAPON loadout slot (1/2/4 for loadout 17), never in FISTS (7), "
                + "and it is the current slot — which is what renders it in the hand",
            weaponSlot != 0 && weaponSlot != ZoneLoadout.FistsLoadoutSlot
                && player.Loadout.TryGetValue(weaponSlot, out InventoryItem? held)
                && held.ItemDefinitionId == weapon,
            $"CurrentLoadoutSlot={weaponSlot}, loadout={{"
                + string.Join(", ", player.Loadout.Select(kv => $"{kv.Key}:{kv.Value.ItemDefinitionId}"))
                + "}");

        failures += Expect(
            "the rendered attachment is in EQUIPMENT slot 7 (RHand)",
            player.Outfit.Any(a => a.Slot == 7 && a.ItemDefinitionId == weapon),
            string.Join(", ", player.Outfit.Select(a => $"slot {a.Slot}={a.ItemDefinitionId}")));

        failures += Expect(
            "the combat agent's API agrees the weapon is held",
            ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId == weapon
                && ZoneInventoryActions.EquippedWeaponDefinitionId(player)
                    == GameData.Item2017Column(weapon, "PARAM1"),
            $"EquippedWeapon={ZoneInventoryActions.EquippedWeapon(player)?.ItemDefinitionId}, "
                + $"definition={ZoneInventoryActions.EquippedWeaponDefinitionId(player)}");

        // A REAL inbound Loadout.SelectSlot (0x87 0x06, 14 B) — pressing the fists key, then back.
        List<byte[]> toFists = ZonePacketHandler.HandleZonePacketForTest(
            player, SelectSlot(ZoneLoadout.FistsLoadoutSlot));

        failures += Expect(
            "Loadout.SelectSlot (87 06) puts the hand back on the fists and re-sends the loadout",
            player.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                && toFists.Any(p => p[0] == 0x87 && p[1] == 0x04),
            $"CurrentLoadoutSlot={player.CurrentLoadoutSlot} — "
                + string.Join(", ", toFists.Select(Describe)));

        List<byte[]> backToGun = ZonePacketHandler.HandleZonePacketForTest(
            player, SelectSlot(weaponSlot));

        // ---- ROUND 25 — THE REFERENCE'S OWN SWITCH BURST -----------------------------------------
        //
        // refsessions/20260821-193623 @ 19:37:33.530-532, one press of "2", decoded with the
        // reference's own ClientProtocol_1087 schema. Nine of its fifteen packets are ours:
        //
        //   95 03 Unset(76) | 11 04 delete | 11 02 add 149B | 87 04 slots 718B | 95 02 slot 7
        //                   | 11 04 delete | 11 02 add 149B | 87 04 slots 718B | 95 02 slot 76
        //
        // Round 24 sent three packets — 87 04, one 95 02 and the 0x9501 summary — so the client's
        // flat item store (pcData+0xb8c8) kept whatever containerSlotId each gun was FIRST added
        // with. There is no "item moved" packet on this protocol; delete-then-add IS the move.
        int addsBack = backToGun.Count(p => p is [0x11, 0x02, 0x00, ..]);
        int deletesBack = backToGun.Count(p => p is [0x11, 0x04, 0x00, ..]);
        int slotsBack = backToGun.Count(p => p is [0x87, 0x04, ..]);

        failures += Expect(
            "...and drawing the weapon slot again puts it back in the hand, RE-ANNOUNCING both "
                + "guns (the reference's 11 04 + 11 02 per half — the only way this protocol tells "
                + "the client an item's containerSlotId changed) and sending SetLoadoutSlots ONCE "
                + "PER HALF, exactly as ref 19:37:33.530-531 does",
            player.CurrentLoadoutSlot == weaponSlot
                && backToGun.Count > 0
                && backToGun[0] is [0x95, 0x03, ..] or [0x11, 0x04, 0x00, ..]
                && addsBack == 2
                && deletesBack == 2
                && slotsBack == 2
                && backToGun.Any(p => p is [0x95, 0x02, ..]),
            $"{deletesBack} ItemDelete, {addsBack} ItemAdd, {slotsBack} SetLoadoutSlots — "
                + string.Join(", ", backToGun.Select(Describe)));

        failures += Expect(
            "the switch UNSETS the drawn weapon's slung attachment first (95 03, 22 B — "
                + "ref 19:37:33.530 `9503 03000000 <cid> 00000000 4c000000`, slot 76). Without it "
                + "the client draws the gun in the hand AND still on the back",
            backToGun.Any(p => p is [0x95, 0x03, ..] && p.Length == 22)
                || !backToGun.Any(p => p is [0x95, 0x02, ..]),
            string.Join(", ", backToGun.Where(p => p is [0x95, ..]).Select(Describe)));

        // A REAL loadout-to-loadout drag: weapon slot 1 -> weapon slot 2. This is a MoveItem with
        // the LOADOUT container guid, and it is the ONLY way a KOTK player can rearrange guns —
        // see the unequip assertion below for why the bag is never an option.
        uint secondWeaponSlot = ZoneLoadout.Slots.First(
            slot => slot != weaponSlot && slot is 1 or 2 or 4);

        List<byte[]> slotToSlot = ZoneContainers.Handle(
            player,
            MoveItem(
                0xFFFFFFFFFFFFFFFFUL, player.Character.CharacterId, gun.Guid,
                player.Character.CharacterId, 1, (int)secondWeaponSlot));

        failures += Expect(
            $"dragging the weapon from loadout slot {weaponSlot} to loadout slot "
                + $"{secondWeaponSlot} moves it (round 21 answered this with \"not in the bag\")",
            player.Loadout.TryGetValue(secondWeaponSlot, out InventoryItem? moved)
                && moved.ItemDefinitionId == weapon
                && !player.Loadout.ContainsKey(weaponSlot),
            $"loadout={{"
                + string.Join(", ", player.Loadout.Select(kv => $"{kv.Key}:{kv.Value.ItemDefinitionId}"))
                + "} — " + string.Join(", ", slotToSlot.Select(Describe)));

        // Unequip through the real 0xad2b MOVE option. A WEAPON is REFUSED and that is correct:
        // every gun in the 2017 sheet is BULK 1500 against the KOTK carrier's 200. The player
        // drops it or swaps it; it never goes in the grid. This asserts the refusal is clean —
        // the item is still equipped afterwards and nothing was destroyed.
        List<byte[]> unequipped = ZoneItemUse.Handle(
            player, RequestUseItem(61, player.Character.CharacterId, gun.Guid, 1));

        failures += Expect(
            "unequipping a WEAPON is refused for bulk and costs nothing — 1500 bulk cannot fit a "
                + "200-bulk KOTK carrier, which is why weapon loadout slots exist. ROUND 26: the "
                + "refusal is now SAID OUT LOUD (06 05 00 chat + TextAlert) instead of costing "
                + "zero packets, because a menu that closes and does nothing is what the user "
                + "reported as \"unable to move items\"",
            unequipped.All(p => p is [0x06, 0x05, 0x00, ..] or [0x11, 0x31, 0x00, ..])
                && unequipped.Any(p => p is [0x06, 0x05, 0x00, ..])
                && player.Loadout.Values.Any(i => i.Guid == gun.Guid)
                && !player.Inventory.Contains(gun),
            $"{unequipped.Count} packet(s) ({string.Join(", ", unequipped.Select(Describe))}), "
                + $"still equipped={player.Loadout.Values.Any(i => i.Guid == gun.Guid)}");

        // ...and something that DOES fit comes off cleanly.
        _ = ZoneInventory.TryGrant(player, 1429, 1, out _);

        return failures;
    }

    // ---- 6. consumables -----------------------------------------------------------------------

    private static int Consumables(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- CONSUMABLES ---");

        int failures = 0;

        // ROUND 27: a bandage lives on the Q TILE now, not in the bag, so the search is over
        // AllItems — the bag AND the loadout, which is the set the client's own use path sees.
        InventoryItem? bandages =
            ZoneInventory.AllItems(player).FirstOrDefault(i => i.ItemDefinitionId == 24);

        if (bandages is null)
        {
            _ = ZoneInventory.TryGrant(player, 24, 3, out _);
            bandages = ZoneInventory.AllItems(player).First(i => i.ItemDefinitionId == 24);
        }

        int stackBefore = bandages.Count;
        player.Match.Health = 5000;

        List<byte[]> used = ZoneItemUse.Handle(
            player, RequestUseItem(52, player.Character.CharacterId, bandages.Guid, 1));

        // ROUND 28 (one line per consumable check): under RetailMedical a bandage heals over ten
        // one-second ticks after a 3 s apply instead of in one step, so the finished total is only
        // visible once those ticks have run. CompleteHealNow runs them and returns their
        // ResourceEvents; with the switch off it returns an empty list and nothing below changes.
        // ROUND 29 (one line per consumable check, same shape as round 28's): under
        // ZoneMedical.MedicalCastBar the click starts a 3 s bar and the item is spent and the heal
        // begun when it FINISHES, so an offline check has to finish it. Empty list with the switch
        // off, and nothing below changes.
        used.AddRange(ZoneMedical.CompleteCastNow(player));
        used.AddRange(ZoneRetailBalance.CompleteHealNow(player));
        int bandageTotal = 5000 + (ZoneRetailBalance.MedicalFor(24) is { } bandageRow
            ? ZoneRetailBalance.Hp(bandageRow.TotalHp)
            : 900);

        failures += Expect(
            "using a bandage moves the health bar — ResourceEvent (8e 00, 82 B) is sent and the "
                + $"server's health actually changed (to {bandageTotal})",
            player.Match.Health == bandageTotal
                && used.Any(p => p.Length == 82 && p[0] == 0x8e && p[1] == 0x00),
            $"health 5000 -> {player.Match.Health} — " + string.Join(", ", used.Select(Describe)));

        failures += Expect(
            "...and it consumed ONE of the stack, not the whole stack",
            bandages.Count == stackBefore - 1
                && used.Any(p => p.Length == 73 && p[0] == 0x11 && p[1] == 0x03),
            $"stack {stackBefore} -> {bandages.Count}");

        return failures;
    }

    // ---- 6b. helmet and body armour -------------------------------------------------------------

    /// <summary>
    /// Walking over a helmet or a vest must PUT IT ON, not bag it — retail behaviour, and the
    /// reference's <c>FLAG_AUTO_EQUIP</c> rows for loadout slots 11 (head) and 38 (armour).
    ///
    /// <para>
    /// <b>This check exists because round 21's auto-equip could never fire.</b> It resolved the
    /// render slot from <c>ACTIVE_EQUIP_SLOT_ID</c>, which is <b>0 for every wearable in the 2017
    /// sheet</b> (helmet 2827: ACTIVE 0 / PASSIVE 1; kevlar 2604: ACTIVE 0 / PASSIVE 100), so it
    /// bailed on its own zero-check and the item fell into the bag with a log line that reads
    /// exactly like a normal pickup. See <c>ZoneInventory.RenderEquipmentSlotFor</c>.
    /// </para>
    /// </summary>
    private static int Wearables(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- HELMET / ARMOUR ---");

        int failures = 0;

        foreach ((uint item, uint expectedLoadoutSlot, uint expectedEquipmentSlot, string what) in
            new[]
            {
                (2827u, 11u, 1u, "motorcycle helmet"),
                (2604u, 38u, 100u, "kevlar body armour"),
            })
        {
            if (GameData.Item2017Column(item, "ITEM_CLASS") == 0)
            {
                Console.WriteLine(
                    $"[SELFTEST-INV] item {item} is not in the datasheets on this machine — "
                        + $"{what} check skipped.");
                continue;
            }

            _ = ZoneInventory.TryGrant(player, item, 1, out List<byte[]> worn);

            failures += Expect(
                $"walking over a {what} ({item}) WEARS it — loadout slot "
                    + $"{expectedLoadoutSlot}, rendered in equipment slot {expectedEquipmentSlot} "
                    + "(round 21 read ACTIVE_EQUIP_SLOT_ID, which is 0 for every wearable, and "
                    + "silently bagged it instead)",
                player.Loadout.TryGetValue(expectedLoadoutSlot, out InventoryItem? equipped)
                    && equipped.ItemDefinitionId == item
                    && !equipped.Projected
                    && player.Outfit.Any(a =>
                        a.Slot == expectedEquipmentSlot && a.ItemDefinitionId == item)
                    && ZoneInventory.RenderEquipmentSlotFor(item, expectedLoadoutSlot)
                        == expectedEquipmentSlot,
                $"loadout slot {expectedLoadoutSlot} = "
                    + $"{(player.Loadout.TryGetValue(expectedLoadoutSlot, out InventoryItem? e) ? e.ItemDefinitionId : 0)}, "
                    + $"render slot {ZoneInventory.RenderEquipmentSlotFor(item, expectedLoadoutSlot)}, "
                    + string.Join(", ", worn.Select(Describe)));
        }

        return failures;
    }

    // ---- 7. the backpack ----------------------------------------------------------------------

    private static int Backpack(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- BACKPACK / CAPACITY ---");

        int failures = 0;

        uint before = ZoneInventory.ContainerMaxBulkFor(player);

        uint backpack = FirstBiggerContainerItem(before);

        if (backpack == 0)
        {
            Console.WriteLine(
                "[SELFTEST-INV] no container item with a bigger MAX_BULK in the datasheets — "
                    + "capacity check skipped (needs a reference data checkout).");
            return 0;
        }

        _ = ZoneInventory.TryGrant(player, backpack, 1, out _);

        InventoryItem? worn = player.Loadout.Values.FirstOrDefault(
            i => i.ItemDefinitionId == backpack);

        if (worn is null)
        {
            InventoryItem? inBag = player.Inventory.FirstOrDefault(
                i => i.ItemDefinitionId == backpack);

            if (inBag is not null)
            {
                _ = ZoneInventoryActions.TryEquip(player, inBag.Guid, 0, out _);
                worn = player.Loadout.Values.FirstOrDefault(i => i.ItemDefinitionId == backpack);
            }
        }

        uint after = ZoneInventory.ContainerMaxBulkFor(player);

        failures += Expect(
            $"equipping backpack {backpack} makes it the bag and RAISES CAPACITY — loadout slot "
                + $"{ZoneInventory.ContainerLoadoutSlotFor(player)}, definition "
                + $"{ZoneInventory.ContainerDefinitionFor(player)}",
            worn is not null
                && ZoneInventory.ContainerGuidFor(player) == worn.Guid
                && after > before,
            $"maxBulk {before} -> {after}, container guid "
                + $"0x{ZoneInventory.ContainerGuidFor(player):x16}, definition "
                + $"{ZoneInventory.ContainerDefinitionFor(player)}");

        return failures;
    }

    // ---- 8. the refusals that protect the window ----------------------------------------------

    private static int Refusals(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- REFUSALS ---");

        int failures = 0;

        InventoryItem carrier = ZoneInventory.CarryContainerItem(player)!;

        failures += Expect(
            "unequipping the CARRYING CONTAINER is refused — it is what the whole grid hangs off",
            !ZoneInventoryActions.TryUnequip(player, carrier.Guid, out _)
                && ZoneInventory.CarryContainerItem(player) is not null,
            $"carrier still worn: {ZoneInventory.CarryContainerItem(player)?.ItemDefinitionId}");

        InventoryItem fists = player.Loadout[ZoneLoadout.FistsLoadoutSlot];

        failures += Expect(
            "removing the FISTS is refused",
            !ZoneInventory.TryRemove(player, fists.Guid, out _)
                && player.Loadout.ContainsKey(ZoneLoadout.FistsLoadoutSlot),
            $"slot 7 still holds {player.Loadout[ZoneLoadout.FistsLoadoutSlot].ItemDefinitionId}");

        // A MoveItem for a guid nobody has: the client must be answered, or the dragged tile hangs
        // on the cursor forever.
        List<byte[]> ghost = ZoneContainers.Handle(
            player,
            MoveItem(
                ZoneInventory.ContainerGuidFor(player), player.Character.CharacterId,
                itemGuid: 0xDEAD_BEEF_0000_0001UL, player.Character.CharacterId, 1, 0));

        failures += Expect(
            "a MoveItem for an unknown guid is answered with Container.Error (c9 03 00, 15 B), "
                + "never with silence",
            ghost.Any(p => p.Length == 15 && p[0] == 0xc9 && p[1] == 0x03 && p[2] == 0x00),
            string.Join(", ", ghost.Select(Describe)));

        // An ItemUseOption this server cannot serve must be answered ON SCREEN, never with
        // silence. ROUND 26 inverted this check: round 22 demanded ZERO packets for option 87,
        // which from the player's chair is a menu that closes and does nothing. 88 (SkinItem) is
        // the stand-in now — it is offered by the client on every weapon and every piece of
        // armour, this server cannot serve it in a match, and the player is told so.
        InventoryItem any = player.Inventory.FirstOrDefault() ?? carrier;
        List<byte[]> refused = ZoneItemUse.Handle(
            player, RequestUseItem(88, player.Character.CharacterId, any.Guid, 1));

        failures += Expect(
            "an option this server cannot serve (88 SkinItem, offered on every weapon and every "
                + "vest) is answered with a VISIBLE line, not with silence — round 22's check "
                + "demanded zero packets here, which is a menu that closes and does nothing",
            refused.Count > 0 && refused.Any(p => p is [0x06, 0x05, 0x00, ..]),
            $"{refused.Count} packet(s): {string.Join(", ", refused.Select(Describe))}");

        return failures;
    }

    // ---- 8b. ROUND 26: every context-menu option the 1087 client offers ------------------------

    /// <summary>
    /// <b>The round-26 finding, asserted.</b> The 2017 KOTK client builds its context menu from
    /// its own three datasheets, and the option ids in them are NOT the reference server's
    /// <c>ItemUseOptions</c> enum. A bandage's "Use" is option <b>103</b>, not 1 or 52; the BR med
    /// kit's is <b>99</b>; "Shred" is <b>6</b>, not 87; and <b>12 <c>RemoveItem</c></b> — the most
    /// common row in the whole sheet, on 1,284 of 2,130 items — is in no server-side enum
    /// anywhere. Round 25 answered none of those four, which is the user's "unable to do things
    /// such as shred and easily move items" in one sentence.
    /// </summary>
    private static int ItemActions(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- ROUND 26: EVERY CONTEXT-MENU OPTION ---");

        int failures = 0;
        ulong self = player.Character.CharacterId;

        // ---- 103: the bandage's OWN consume option --------------------------------------------
        _ = ZoneInventory.TryGrant(player, 24, 3, out _);

        // ROUND 27: a bandage is a QUICK-SLOT item now (slot 40, Q), so it is not in .Inventory.
        // AllItems is the bag AND the loadout, which is what the client's own use path sees.
        InventoryItem bandage = ZoneInventory.AllItems(player).First(i => i.ItemDefinitionId == 24);
        int stackBefore = bandage.Count;
        player.Match.Health = 5000;

        List<byte[]> used = ZoneItemUse.Handle(player, RequestUseItem(103, self, bandage.Guid, 1));

        used.AddRange(ZoneMedical.CompleteCastNow(player));         // ROUND 29: see Consumables()
        used.AddRange(ZoneRetailBalance.CompleteHealNow(player));   // ROUND 28: see Consumables()
        int option103Total = 5000 + (ZoneRetailBalance.MedicalFor(24) is { } row103
            ? ZoneRetailBalance.Hp(row103.TotalHp)
            : 900);

        failures += Expect(
            "option 103 (the bandage's own ConsumeItem row — ItemUseOptionGroups group 45) heals "
                + "and consumes ONE. Round 25 knew only 1/2/3/52, so this exact click did nothing",
            player.Match.Health == option103Total
                && bandage.Count == stackBefore - 1
                && used.Any(p => p.Length == 82 && p[0] == 0x8e && p[1] == 0x00),
            $"health 5000 -> {player.Match.Health}, stack {stackBefore} -> {bandage.Count}, "
                + string.Join(", ", used.Select(Describe)));

        failures += Expect(
            "...and the InteractionStart carries option 103's OWN animation id (18), not the "
                + "hard-coded 3 that round 25 sent for every consumable — 52 is animation 3 and "
                + "103 is animation 18, and they are different arms",
            used.Any(p => p is [0xd0, 0x02, ..]),
            string.Join(", ", used.Select(Describe)));

        // ---- 95: the exact Field Bandage packet emitted by Q in the latest client log --------
        _ = ZoneInventory.TryGrant(player, 2423, 1, out _);
        InventoryItem fieldBandage =
            ZoneInventory.AllItems(player).First(i => i.ItemDefinitionId == 2423);
        int fieldBandageBefore = fieldBandage.Count;
        player.Match.Health = 4000;

        List<byte[]> pressedQ =
            ZoneItemUse.Handle(player, RequestUseItem(95, self, fieldBandage.Guid, 1));
        pressedQ.AddRange(ZoneMedical.CompleteCastNow(player));
        pressedQ.AddRange(ZoneRetailBalance.CompleteHealNow(player));
        int fieldBandageTotal = Math.Min(
            ZoneMatch.FullHealth,
            4000 + (ZoneRetailBalance.MedicalFor(2423) is { } fieldRow
                ? ZoneRetailBalance.Hp(fieldRow.TotalHp)
                : 1000));

        failures += Expect(
            "Q's exact option 95 on Field Bandage 2423 starts its 3-second cast, consumes one, "
                + "and applies the retail heal",
            player.Match.Health == fieldBandageTotal
                && fieldBandage.Count == fieldBandageBefore - 1
                && pressedQ.Any(p => p is [0xd0, 0x02, ..])
                && pressedQ.Any(p => p.Length == 82 && p[0] == 0x8e),
            $"health 4000->{player.Match.Health}, stack {fieldBandageBefore}->{fieldBandage.Count}, "
                + string.Join(", ", pressedQ.Select(Describe)));

        // ---- 99: the BR med kit ----------------------------------------------------------------
        _ = ZoneInventory.TryGrant(player, 2424, 1, out _);
        // ROUND 27: 2424 is the E-tile item — ItemClassMappings gives it ITEM_CLASS 25009 and
        // loadout 17 gives 25009 to slot 41. It is in the loadout, not the bag.
        InventoryItem kit = ZoneInventory.AllItems(player).First(i => i.ItemDefinitionId == 2424);
        player.Match.Health = 1000;

        List<byte[]> medded = ZoneItemUse.Handle(player, RequestUseItem(99, self, kit.Guid, 1));

        medded.AddRange(ZoneMedical.CompleteCastNow(player));          // ROUND 29
        medded.AddRange(ZoneRetailBalance.CompleteHealNow(player));   // ROUND 28
        int kitTotal = Math.Min(
            ZoneMatch.FullHealth,
            1000 + (ZoneRetailBalance.MedicalFor(2424) is { } kitRow
                ? ZoneRetailBalance.Hp(kitRow.TotalHp)
                : 9900));

        failures += Expect(
            "E's exact option 99 (the BR MED KIT's only consume row — group 66) starts its cast "
                + "and heals its whole amount "
                + $"({kitTotal - 1000} units; retail Pre-Season 3 is 60 HP over a minute, the "
                + "reference's was heal-to-full)",
            player.Match.Health == kitTotal
                && medded.Any(p => p is [0xd0, 0x02, ..])
                && medded.Any(p => p.Length == 82 && p[0] == 0x8e),
            $"health 1000 -> {player.Match.Health}");

        // ---- 6: SHRED --------------------------------------------------------------------------
        _ = ZoneInventory.TryGrant(player, 1602, 1, out _);
        InventoryItem? bag = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1602);

        if (bag is not null)
        {
            int clothBefore = player.Inventory
                .Where(i => i.ItemDefinitionId == 23)
                .Sum(i => i.Count);

            List<byte[]> shredded = ZoneItemUse.Handle(player, RequestUseItem(6, self, bag.Guid, 1));

            // ROUND 37 — THE CAST BAR. The user's 21:39 report: shred "needs to show a timer in
            // the middle of my screen, similar to bandage and first aid kit." the reference implementation's shred
            // answers the request +39 ms later with a CharacterState.InteractionStart (d0 02, 67 B)
            // carrying timeData.duration = BUSY_MSEC — the same packet the bandage sends — and that
            // is what draws the bar. So the REQUEST reply (before the pump completes) must now carry
            // exactly that d0 02 with duration 1,000 for option 6. See ZoneItemUse.ShredShowsCastBar.
            failures += Expect(
                "option 6 SHRED opens with a CharacterState.InteractionStart (d0 02, 67 B) whose "
                    + "timeData.duration is the option's BUSY_MSEC (1,000) — the centre-screen cast "
                    + "bar, identical in shape to the bandage's (ShredShowsCastBar)",
                !ZoneItemUse.ShredShowsCastBar
                    || shredded.Any(p =>
                        p is [0xd0, 0x02, ..] && p.Length == 67
                        && BitConverter.ToUInt32(p, 10) == 1000),
                $"ShredShowsCastBar={ZoneItemUse.ShredShowsCastBar}, "
                    + $"d0 02 present={shredded.Any(p => p is [0xd0, 0x02, ..])}");

            // ROUND 33 — the shred is no longer instant. Option 6's BUSY_MSEC is 1,000 and the
            // reference implementation answers the reference's two shreds at +1,032 / +1,031 ms with NOTHING in between, so the
            // click only starts the client's salvage bar; CompleteShredNow is the offline
            // equivalent of the pump finishing it. See ZoneItemUse.CapturedShredChain.
            shredded.AddRange(ZoneItemUse.CompleteShredNow(player));

            int clothAfter = player.Inventory.Where(i => i.ItemDefinitionId == 23).Sum(i => i.Count);

            failures += Expect(
                "option 6 SHRED consumes a normal backpack and grants four Cloth (23), the "
                    + "contemporaneous KOTK salvage table",
                clothAfter == clothBefore + 4
                    && !player.Inventory.Contains(bag)
                    // ROUND 33: the toast is now conditional. the reference implementation's sends NO
                    // Reward.AddNonRewardItem (1c 02) for a shred — the reference's chain is
                    // 11 04 / 87 04 / a1 05 / 11 02 / 95 03 / 09 1d / c9 06 / d0 03 and nothing
                    // else — so under CapturedShredChain the assertion is that the toast is ABSENT
                    // and the ability manager and PlayDialogEffect are present instead.
                    && (ZoneItemUse.CapturedShredChain
                        ? !shredded.Any(p => p is [0x1c, 0x02, ..])
                            && shredded.Any(p => p is [0xa1, 0x05, ..])
                            && shredded.Any(p => p is [0x09, 0x1d, ..])
                        : shredded.Any(p => p is [0x1c, 0x02, ..])),
                $"cloth {clothBefore} -> {clothAfter}, "
                    + string.Join(", ", shredded.Select(Describe)));
        }
        else
        {
            Console.WriteLine(
                "[SELFTEST-INV] -- SHRED not exercised: no room for a backpack in the bag.");
        }

        // ---- 87: SALVAGE on ammunition ----------------------------------------------------------
        _ = ZoneInventory.TryGrant(player, 1511, 1, out _);
        InventoryItem? shells = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1511);

        if (shells is not null)
        {
            List<byte[]> salvaged = ZoneItemUse.Handle(
                player, RequestUseItem(87, self, shells.Guid, 1));

            bool lead = player.Inventory.Any(i => i.ItemDefinitionId == 3779);
            bool brass = player.Inventory.Any(i => i.ItemDefinitionId == 3780);
            bool powder = player.Inventory.Any(i => i.ItemDefinitionId == 3805);
            bool plastic = player.Inventory.Any(i => i.ItemDefinitionId == 3775);

            failures += Expect(
                "option 87 SALVAGE on 12-gauge (1511) yields the reference's salvageItemPass set "
                    + "— plastic shard, 2 lead, brass shard, refined gunpowder. The reference "
                    + "REFUSES this on a battle-royale ruleset; this server honours it on purpose "
                    + "(ZoneItemUse.SalvageAmmoEnabled) because the client offers the row",
                lead && brass && powder && plastic && salvaged.Count > 0,
                $"lead={lead} brass={brass} powder={powder} plastic={plastic}, "
                    + $"{salvaged.Count} packet(s)");
        }

        // ---- 12: REMOVE — the most common option in the sheet ------------------------------------
        // NOT the fists: loadout slot 7 is refused by design (TryUnequip's guard), and item 85
        // has no context-menu group at all, so the client could never send option 12 for it.
        //
        // ROUND 35 (r35-hotbar), one clause: pick the HEAVIEST weapon rather than the first one
        // the dictionary yields. Loadout slot 5 now holds the binoculars (USER RULING c), and at
        // BULK 50 they fit in the 200-bulk KOTK carrier perfectly well — so "the first weapon in
        // the loadout" stopped being a weapon this assertion is about. The assertion is about a
        // GUN (BULK 1500) having nowhere to go; ordering by the client's own BULK column names
        // that item without hard-coding a definition id.
        InventoryItem? gun = player.Loadout
            .Where(p => p.Key != ZoneLoadout.FistsLoadoutSlot
                && ZoneInventory.IsWeapon(p.Value.ItemDefinitionId) && !p.Value.Projected)
            .Select(p => p.Value)
            .OrderByDescending(i => GameData.Item2017Column(i.ItemDefinitionId, "BULK"))
            .FirstOrDefault();

        if (gun is not null)
        {
            uint slotBefore = player.Loadout.First(p => p.Value.Guid == gun.Guid).Key;

            List<byte[]> removed = ZoneItemUse.Handle(player, RequestUseItem(12, self, gun.Guid, 1));

            failures += Expect(
                $"option 12 RemoveItem on a WEAPON in loadout slot {slotBefore} is refused OUT "
                    + "LOUD and leaves it equipped — a gun is 1500 bulk against a 200-bulk KOTK "
                    + "carrier, so \"take it out\" has nowhere to put it and the player has to be "
                    + "told that rather than watch a menu close",
                removed.Any(p => p is [0x06, 0x05, 0x00, ..])
                    && player.Loadout.ContainsKey(slotBefore)
                    && !player.Inventory.Any(i => i.Guid == gun.Guid),
                $"slot {slotBefore} still held={player.Loadout.ContainsKey(slotBefore)}, "
                    + string.Join(", ", removed.Select(Describe)));
        }

        // ---- 12 and 61 on something that DOES fit ------------------------------------------------
        //
        // A helmet or vest is what the option is really for: it is in a loadout slot, it is small
        // enough to bag, and its menu (group 56) carries both 12 and 61.
        InventoryItem? worn = player.Loadout
            .Where(p => p.Key != ZoneLoadout.FistsLoadoutSlot
                && !p.Value.Projected
                && !ZoneInventory.IsWeapon(p.Value.ItemDefinitionId)
                && !ZoneInventory.IsContainerItem(p.Value.ItemDefinitionId)
                && GameData.Item2017Column(p.Value.ItemDefinitionId, "FLAG_CAN_EQUIP") != 0
                && ZoneInventory.HasBulkSpace(
                    player, (int)GameData.ItemColumn(p.Value.ItemDefinitionId, "BULK", 1)))
            .Select(p => p.Value)
            .FirstOrDefault();

        if (worn is not null)
        {
            uint wornSlot = player.Loadout.First(p => p.Value.Guid == worn.Guid).Key;

            List<byte[]> off = ZoneItemUse.Handle(player, RequestUseItem(12, self, worn.Guid, 1));
            bool carried = player.Inventory.Any(i => i.Guid == worn.Guid);

            failures += Expect(
                $"option 12 RemoveItem takes item {worn.ItemDefinitionId} out of loadout slot "
                    + $"{wornSlot} and puts it in the bag — the option the client offers on 1,284 "
                    + "of 2,130 items, more than DROP, and that NO server, this one or the "
                    + "reference, has ever answered (the reference's enum has no 12 at all)",
                carried && !player.Loadout.ContainsKey(wornSlot)
                    && off.Any(p => p is [0x11, 0x02, 0x00, ..])
                    && off.Any(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x04),
                $"carried={carried}, slot {wornSlot} still held="
                    + $"{player.Loadout.ContainsKey(wornSlot)}, "
                    + string.Join(", ", off.Select(Describe)));

            if (carried)
            {
                List<byte[]> back = ZoneItemUse.Handle(player, RequestUseItem(61, self, worn.Guid, 1));

                failures += Expect(
                    "option 61 MoveItem is RECIPROCAL — the same item, now in the bag, moves back "
                        + "into its loadout slot. That is what makes the context menu a complete "
                        + "substitute for the drag this client will not send",
                    player.Loadout.Any(p => p.Value.Guid == worn.Guid)
                        && back.Any(p => p.Length >= 2 && p[0] == 0x87 && p[1] == 0x04),
                    $"equipped={player.Loadout.Any(p => p.Value.Guid == worn.Guid)}, "
                        + string.Join(", ", back.Select(Describe)));
            }
        }

        // ---- 7: UNLOAD ---------------------------------------------------------------------------
        InventoryItem? loaded = player.Loadout
            .Where(p => p.Key != ZoneLoadout.FistsLoadoutSlot
                && ZoneCombatWeapons.For(p.Value.ItemDefinitionId).AmmoItemId != 0)
            .Select(p => p.Value)
            .FirstOrDefault();

        if (loaded is not null)
        {
            uint ammoId = ZoneCombatWeapons.For(loaded.ItemDefinitionId).AmmoItemId;
            ZoneCombat.SeedGroundWeaponMagazine(player, loaded.Guid, loaded.ItemDefinitionId, 5);

            int ammoBefore = player.Inventory.Where(i => i.ItemDefinitionId == ammoId).Sum(i => i.Count);

            List<byte[]> unloaded = ZoneItemUse.Handle(
                player, RequestUseItem(7, self, loaded.Guid, 1));

            int ammoAfter = player.Inventory.Where(i => i.ItemDefinitionId == ammoId).Sum(i => i.Count);
            int magazine = ZoneCombat.StateOf(player).Weapons[loaded.Guid].AmmoCount;

            failures += Expect(
                $"option 7 UnloadWeapon empties the magazine into the bag — 5 rounds of {ammoId} "
                    + "out of the gun, and the gun's tile is re-announced so the HUD agrees",
                ammoAfter == ammoBefore + 5 && magazine == 0
                    && unloaded.Any(p => p is [0x11, 0x04, 0x00, ..]),
                $"ammo {ammoBefore} -> {ammoAfter}, magazine now {magazine}, "
                    + $"{unloaded.Count} packet(s)");
        }

        // ---- the sheet itself ---------------------------------------------------------------------
        failures += Expect(
            "the FISTS (85) have NO row in ItemIdUseOptionGroupId.txt, so the client offers no "
                + "context menu on them at all — a server that ever receives an option for them "
                + "is looking at a different client",
            ZoneItemUse.MenuFor(85).Length == 0,
            $"{ZoneItemUse.MenuFor(85).Length} option(s)");

        failures += Expect(
            "a WEAPON's menu carries 7 Unload / 4 Drop / 12 Remove / 59 Loot / 60 Equip / 88 Skin "
                + "and — the trap — NO 61 Move: group 3 has no MoveItem row, so \"Move\" is not "
                + "how a gun leaves a loadout slot on this client. 12 is",
            ZoneItemUse.MenuOffers(68, 7) && ZoneItemUse.MenuOffers(68, 12)
                && ZoneItemUse.MenuOffers(68, 60) && !ZoneItemUse.MenuOffers(68, 61),
            string.Join(", ", ZoneItemUse.MenuFor(68)));

        failures += Expect(
            "a BANDAGE's consume option is 103 and NOT 1, 2, 3 or 52 — the four this server used "
                + "to be the only ones it knew",
            ZoneItemUse.MenuOffers(24, 103)
                && !ZoneItemUse.MenuOffers(24, 1) && !ZoneItemUse.MenuOffers(24, 52),
            string.Join(", ", ZoneItemUse.MenuFor(24)));

        // ---- ROUND 27: the HUD timer is always STOPPED ----------------------------------------
        //
        // pcData+0xd388 is the client's HUD interaction-timer duration - proven by its own
        // datasource getter FUN_140b8d550, whose column 4 is literally "0xd388 - 0xd38c" clamped
        // at zero, i.e. time remaining, and whose column 6 is the label's string id at 0xd3a4.
        // Both of the functions that can build a right-click menu check it FIRST and give up if
        // it is non-zero:
        //
        //   FUN_1405bd450 (ItemUseOptionDataSourceUpdate, the native behind
        //                  ItemActionMenu.setItem)  -> clears the whole datasource
        //   FUN_1405b8470 (the per-option visibility predicate) -> hides every option
        //
        // Round 26 sent CharacterState.InteractionStart on every pickup, drop, consume and shred
        // and never once sent InteractionStop. The reference always pairs them - utilizeHudTimer
        // (zoneserver.ts:11300-11328) starts the timer and sends the Stop when it expires.
        _ = ZoneInventory.TryGrant(player, 1429, 4, out _);
        InventoryItem? ammo = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1429);

        if (ammo is not null)
        {
            List<byte[]> dropped = ZoneItemUse.Handle(
                player, RequestUseItem(4, self, ammo.Guid, 1));

            int startAt = dropped.FindIndex(p => p is [0xd0, 0x02, ..]);
            int stopAt = dropped.FindIndex(p => p is [0xd0, 0x03, ..]);

            failures += Expect(
                "a DROP pairs CharacterState.InteractionStart (d0 02, 67 B) with "
                    + "InteractionStop (d0 03, 10 B) - a HUD timer this server starts and never "
                    + "stops makes the client CLEAR its whole item-action datasource, which is "
                    + "\"no right-click menu renders on any row, ever\"",
                startAt >= 0 && stopAt > startAt
                    && dropped[stopAt].Length == 10
                    && BitConverter.ToUInt64(dropped[stopAt].AsSpan(2, 8)) == self,
                $"start#{startAt}, stop#{stopAt} - "
                    + string.Join(", ", dropped.Select(Describe)));
        }

        _ = ZoneInventory.TryGrant(player, 24, 1, out _);
        InventoryItem? patch = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 24);

        if (patch is not null)
        {
            player.Match.Health = 5000;

            List<byte[]> healed = ZoneItemUse.Handle(
                player, RequestUseItem(103, self, patch.Guid, 1));
            healed.AddRange(ZoneMedical.CompleteCastNow(player));
            healed.AddRange(ZoneRetailBalance.CompleteHealNow(player));

            failures += Expect(
                "...and so does a CONSUME - option 103, the bandage's own row, whose BUSY_MSEC is "
                    + "1000 ms in the client's ItemUseOptions.txt, so its timer is the one most "
                    + "likely to be left running",
                healed.Any(p => p is [0xd0, 0x02, ..]) && healed.Any(p => p is [0xd0, 0x03, ..]),
                string.Join(", ", healed.Select(Describe)));
        }

        failures += Expect(
            "CharacterState.InteractionStop is the schema's 10 bytes and carries the character id "
                + "and nothing else (ClientProtocol_1087/characterState.ts:49-55)",
            ZoneLoot.InteractionStop(self) is { Length: 10 } and [0xd0, 0x03, ..],
            $"{ZoneLoot.InteractionStop(self).Length} B: "
                + Convert.ToHexString(ZoneLoot.InteractionStop(self)).ToLowerInvariant());

        failures += Expect(
            "the CARRYING container's definition is the container item's own PARAM1 (117 for the "
                + "KOTK carrier, capture-proven) unless H1Z1_CARRY_CONTAINER_DEF forces it. It is "
                + "NOT an input to the context menu: FUN_1405ba140 reads the item DEFINITION and "
                + "the owner guid, and no container definition anywhere",
            ZoneInventory.ContainerDefinitionFor(player) > 0,
            $"container definition {ZoneInventory.ContainerDefinitionFor(player)}"
                + (ZoneInventory.CarryContainerDefinitionOverride != 0
                    ? $" [H1Z1_CARRY_CONTAINER_DEF override]"
                    : string.Empty));

        // ---- AccessedCharacter.EndCharacterAccess (f1 02 00) ---------------------------------
        //
        // The client's own bytes, as observed on the wire when the inventory window closes:
        //   f1 02 00 | 01 00 00 00 00 00 00 d0     (11 B, characterId 0xd000000000000001)
        // Round 25 logged it UNHANDLED. It is the client saying it has dropped the mutable-access
        // bool that gate condition 1 depends on, and the reference's dismountContainer ends by
        // re-granting exactly that (character.ts:1903-1911, a 1087-specific block).
        byte[] endAccess = [0xf1, 0x02, 0x00, 0x01, 0, 0, 0, 0, 0, 0, 0xd0];

        List<byte[]> closed = ZoneContainers.HandleAccessedCharacter(player, endAccess);

        failures += Expect(
            "AccessedCharacter.EndCharacterAccess (f1 02 00, 11 B — the inventory window closing) "
                + "is answered with a fresh self BeginCharacterAccess, the container list and the "
                + "loadout. Round 25 logged it UNHANDLED and left the client's mutable-access "
                + "bool — gate condition 1, which silently refuses every equip, move and "
                + "context-menu row — false until the next window open",
            closed.Count == 3
                && closed[0] is [0xf1, 0x01, 0x00, ..] && closed[0].Length == 32
                && closed[1] is [0xc9, 0x02, 0x00, ..]
                && closed[2] is [0x87, 0x04, ..],
            $"{closed.Count} packet(s): {string.Join(", ", closed.Select(Describe))}");

        failures += Expect(
            "...and the re-granted access still names the player as BOTH object and mutator, "
                + "which is the only shape that writes TRUE to accessMgr+0x10",
            closed.Count > 0
                && BitConverter.ToUInt64(closed[0].AsSpan(3, 8)) == self
                && BitConverter.ToUInt64(closed[0].AsSpan(11, 8)) == self,
            closed.Count > 0
                ? $"object 0x{BitConverter.ToUInt64(closed[0].AsSpan(3, 8)):x16}, "
                    + $"mutator 0x{BitConverter.ToUInt64(closed[0].AsSpan(11, 8)):x16}"
                : "no packet");

        return failures;
    }

    // ---- 9. drop ------------------------------------------------------------------------------

    private static int DropToFloor(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- DROP ---");

        int failures = 0;

        _ = ZoneInventory.TryGrant(player, 1429, 4, out _);

        InventoryItem stack = player.Inventory.First(i => i.ItemDefinitionId == 1429);
        int before = stack.Count;

        List<byte[]> dropped = ZoneItemUse.Handle(
            player, RequestUseItem(4, player.Character.CharacterId, stack.Guid, 2));

        failures += Expect(
            "DROP of 2 out of the stack leaves the rest on the player (round 21 had to drop all "
                + "of it — there was no ItemUpdate)",
            stack.Count == before - 2,
            $"stack {before} -> {stack.Count}");

        failures += Expect(
            "the drop makes a real world entity (AddLightweightNpc) and tells the dropper",
            dropped.Any(p => p[0] == 0x0f && p[1] == 0x4a)       // DroppedItemNotification
                && dropped.Count >= 3,
            string.Join(", ", dropped.Select(Describe)));

        failures += WholeStackDrop(player);

        return failures;
    }

    // ---- ROUND 38: the whole stack leaves on one Drop -----------------------------------------

    /// <summary>
    /// The user's "if I drag items out of my inventory they should all go out, not 1 bullet at a
    /// time". Drives the REAL reader with the client's own byte shape — <c>itemCount = 1</c>
    /// (a constant in the client's writer) and the tile's count in <c>intParamsA</c> paramId 1 —
    /// which is click-5 server.log L9175 to the byte (<c>option=4 count=1 … stack-at-click 30</c>)
    /// and what rounds 22-37 answered with "took 1 … x29 left".
    /// </summary>
    private static int WholeStackDrop(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- ROUND 38: DROP TAKES THE WHOLE STACK ---");

        int failures = 0;
        ulong self = player.Character.CharacterId;

        failures += Expect(
            "DropWholeStackOnDrag is ON (the user's ruling and retail KOTK: a Drop sheds the stack)",
            ZoneItemUse.DropWholeStackOnDrag,
            $"DropWholeStackOnDrag={ZoneItemUse.DropWholeStackOnDrag}");

        // The resolver, tabled. (itemCount, has paramId 1, paramId-1 value, carried) -> quantity.
        (uint itemCount, bool has, uint stack, int carried, int want, string why)[] table =
        [
            (1, true, 30, 30, 30, "click-5 L9175: right-click Drop on 30 rounds -> 30, not 1"),
            (1, true, 19, 19, 19, "reference session 19:38:25: stack of 19 -> 19"),
            (1, true, 1, 1, 1, "a single item -> 1 (the reference capture's every drop)"),
            (1, true, 30, 29, 29, "client says 30, server holds 29 -> clamp to what is carried"),
            (1, true, 8, 30, 8, "client says 8 on a stack of 30 -> the client's quantity, 8"),
            (5, true, 30, 30, 5, "itemCount 5 (a quantity dialog) beats the tile count"),
            (1, false, 0, 12, 12, "47 B short form, no param block -> everything carried"),
            (0, false, 0, 0, 1, "nothing carried, nothing said -> 1 (Drop refuses it anyway)"),
        ];

        foreach ((uint itemCount, bool has, uint stack, int carried, int want, string why) in table)
        {
            int got = ZoneItemUse.ResolveDropCount(itemCount, has, stack, carried);
            failures += Expect(
                $"ResolveDropCount({itemCount}, {has}, {stack}, {carried}) == {want} — {why}",
                got == want,
                $"got {got}");
        }

        // 1. The click-5 packet: 30 rounds of 9mm (1998), itemCount 1, intParamsA {1, 30}.
        _ = ZoneInventory.TryGrant(player, 1998, 30, out _);
        InventoryItem? nine = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1998);

        if (nine is null)
        {
            return failures + Expect("granting 30 x 1998 for the stack-drop probe", false, "no item");
        }

        ulong guid = nine.Guid;
        int before = nine.Count;
        List<byte[]> burst = ZoneItemUse.Handle(
            player, RequestUseItem(4, self, guid, count: 1, sourceCharacterId: self, stackAtClick: 30));

        bool gone = ZoneInventory.AllItems(player).All(i => i.Guid != guid);
        byte[]? notify = burst.FirstOrDefault(p => p is [0x0f, 0x4a, ..]);
        uint notified = notify is { Length: 18 } ? BitConverter.ToUInt32(notify, 14) : 0;
        bool itemDelete = burst.Any(p => p is [0x11, 0x04, ..]);
        bool itemUpdate = burst.Any(p => p is [0x11, 0x03, ..]);

        failures += Expect(
            "click-5 L9175 replayed (option 4, itemCount 1, stack-at-click 30): the WHOLE stack "
                + "leaves the player — ItemDelete (11 04), not the ItemUpdate (11 03) of a partial",
            before == 30 && gone && itemDelete && !itemUpdate,
            $"before {before}, gone={gone}, ItemDelete={itemDelete}, ItemUpdate={itemUpdate} — "
                + string.Join(", ", burst.Select(Describe)));

        failures += Expect(
            "…and the dropper's DroppedItemNotification (0f 4a, 18 B) says 30, so the toast reads "
                + "\"You dropped 30 9mm Round\"",
            notified == 30,
            $"count field {notified}");

        WorldEntity? ground = ZoneWorldObjects.LootSnapshot().LastOrDefault(e => e.ItemDefinitionId == 1998);
        failures += Expect(
            "…and the ground item is ONE stack of 30, not thirty singles",
            ground is not null && ground.StackCount == 30,
            ground is null ? "no world entity" : $"entity 0x{ground.CharacterId:x16} x{ground.StackCount}");

        // 2. itemCount above 1 is honoured as a partial (no client sends it today; the field is
        //    real and a future quantity dialog would use it).
        _ = ZoneInventory.TryGrant(player, 1998, 30, out _);
        nine = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1998);
        if (nine is not null)
        {
            guid = nine.Guid;
            _ = ZoneItemUse.Handle(
                player, RequestUseItem(4, self, guid, count: 5, sourceCharacterId: self, stackAtClick: 30));
            InventoryItem? rest = player.Inventory.FirstOrDefault(i => i.Guid == guid);
            failures += Expect(
                "itemCount 5 on a stack of 30 drops 5 and leaves 25 (the round-22 partial path is intact)",
                rest is { Count: 25 },
                rest is null ? "stack gone" : $"{rest.Count} left");
            if (rest is not null)
            {
                _ = ZoneInventory.TryRemove(player, guid, out _);
            }
        }

        // 3. The 47 B short form (no param block) drops everything carried under the guid.
        _ = ZoneInventory.TryGrant(player, 1429, 12, out _);
        InventoryItem? ammo = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1429);
        if (ammo is not null)
        {
            guid = ammo.Guid;
            int had = ammo.Count;
            List<byte[]> shortBurst = ZoneItemUse.Handle(player, RequestUseItemShort(4, self, guid));
            bool allGone = ZoneInventory.AllItems(player).All(i => i.Guid != guid);
            byte[]? n2 = shortBurst.FirstOrDefault(p => p is [0x0f, 0x4a, ..]);
            uint said = n2 is { Length: 18 } ? BitConverter.ToUInt32(n2, 14) : 0;
            failures += Expect(
                "47 B short form (noParams=1) on a stack: everything carried under the guid leaves",
                allGone && said == (uint)had,
                $"had {had}, gone={allGone}, notified {said}");
        }

        // 4. A stale client count (the tile says 30, the server holds 29) clamps, never throws.
        _ = ZoneInventory.TryGrant(player, 1998, 29, out _);
        nine = player.Inventory.FirstOrDefault(i => i.ItemDefinitionId == 1998);
        if (nine is not null)
        {
            guid = nine.Guid;
            List<byte[]> stale = ZoneItemUse.Handle(
                player, RequestUseItem(4, self, guid, count: 1, sourceCharacterId: self, stackAtClick: 30));
            byte[]? n3 = stale.FirstOrDefault(p => p is [0x0f, 0x4a, ..]);
            uint said = n3 is { Length: 18 } ? BitConverter.ToUInt32(n3, 14) : 0;
            failures += Expect(
                "tile says 30, server holds 29: drops the 29 it has (clamped), says 29",
                said == 29 && ZoneInventory.AllItems(player).All(i => i.Guid != guid),
                $"notified {said}");
        }

        return failures;
    }

    // ---- ROUND 23: the PROXIMITY-panel pickup -------------------------------------------------

    /// <summary>
    /// <c>Command.PlayerSelect</c> (<c>0x09 / 0x0015</c>) end to end, through the REAL inbound
    /// dispatcher — the packet a click on a proximity tile sends, and the one round 22 dropped
    /// in silence while the AK-47 tile flashed red.
    ///
    /// <para>
    /// Also the home of the 1-based container-slot check, because the two are the same symptom
    /// from the player's side: "loot picked up goes nowhere".
    /// </para>
    /// </summary>
    private static int PanelPickup(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- PROXIMITY-PANEL PICKUP (0x09/0x0015) ---");

        int failures = 0;

        // 1. THE BYTES. The click test's own 19-byte packet must parse to the two guids the
        //    click-log report identified at server.log L9141.
        byte[] captured = Convert.FromHexString("091500010000000000007108000000000000a0");

        failures += Expect(
            "the captured 0x09/0x0015 is 19 bytes and parses to { characterId, guid }",
            captured.Length == ZoneInteraction.PlayerSelectBytes
                && BitConverter.ToUInt16(captured.AsSpan(1, 2)) == ZoneInteraction.PlayerSelectSub
                && BitConverter.ToUInt64(captured.AsSpan(3, 8)) == 0x7100000000000001UL
                && BitConverter.ToUInt64(captured.AsSpan(11, 8)) == 0xa000000000000008UL,
            $"sub 0x{BitConverter.ToUInt16(captured.AsSpan(1, 2)):x4}, "
                + $"character 0x{BitConverter.ToUInt64(captured.AsSpan(3, 8)):x16}, "
                + $"guid 0x{BitConverter.ToUInt64(captured.AsSpan(11, 8)):x16}");

        // 2. A REAL ENTITY, AT THE PLAYER'S FEET, TAKEN THROUGH THE REAL DISPATCH PATH.
        WorldEntity onTheFloor = ZoneWorldObjects.Drop(
            1429, 2, player.PlayerX, player.PlayerY, player.PlayerZ);

        player.SpawnedEntities.Add(onTheFloor.CharacterId);

        int before = player.Inventory.Sum(i => i.Count);

        List<byte[]> panel = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(player.Character.CharacterId, onTheFloor.CharacterId));

        failures += Expect(
            "PlayerSelect on a ground item GRANTS it — ItemAdd or ItemUpdate, plus the world "
                + "removal (0f 01) and a refreshed proximity list",
            (panel.Any(p => p is [0x11, 0x02, 0x00, ..]) || panel.Any(p => p is [0x11, 0x03, 0x00, ..]))
                && panel.Any(p => p is [0x0f, 0x01, ..])
                && player.Inventory.Sum(i => i.Count) > before,
            $"{string.Join(", ", panel.Select(Describe))}; carried {before} -> "
                + $"{player.Inventory.Sum(i => i.Count)}");

        // ROUND 24 — THE OWNER IS RECORDED, AND THE PICKER'S OWN SECOND REQUEST IS A NO-OP.
        // This is the 18:05 defect exactly: the client answers ONE loot input with
        // PlayerSelect AND InteractRequest, and round 23 answered the second half of the pair
        // with "already claimed by ANOTHER PLAYER" plus a Character.RemovePlayer that stripped
        // the entity off the picker's own client (server.log L11288 and four more).
        int duplicatesBefore = ZoneLoot.DuplicatePickups;

        List<byte[]> again = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(player.Character.CharacterId, onTheFloor.CharacterId));

        failures += Expect(
            "the entity records WHO took it, and the picker's own second PlayerSelect is a "
                + "silent no-op — ZERO packets, and NO Character.RemovePlayer (0f 01) that "
                + "would delete their own item off their screen",
            onTheFloor.Claimed
                && onTheFloor.ClaimedBy == player.Character.CharacterId
                && again.Count == 0
                && ZoneLoot.DuplicatePickups == duplicatesBefore + 1,
            $"ClaimedBy=0x{onTheFloor.ClaimedBy:x16} (player 0x{player.Character.CharacterId:x16}), "
                + $"{again.Count} packet(s): {string.Join(", ", again.Select(Describe))}");

        // ...and the SAME entity asked for through the OTHER path — the interact key, which is
        // the packet the client actually pairs PlayerSelect with — must also be a no-op, not a
        // refusal. One action, two packets, one verdict.
        List<byte[]> againInteract = ZonePacketHandler.HandleZonePacketForTest(
            player, InteractRequest(onTheFloor.CharacterId));

        failures += Expect(
            "the SECOND HALF OF THE SAME ACTION (0x09/0x0007 InteractRequest on the entity the "
                + "0x09/0x0015 PlayerSelect just took) is also a silent no-op",
            againInteract.Count == 0,
            $"{againInteract.Count} packet(s): {string.Join(", ", againInteract.Select(Describe))}");

        // A DIFFERENT player is still refused, and still told to drop it off their screen.
        ulong rivalOwner = player.Character.CharacterId ^ 0xFFUL;
        ulong trueOwner = onTheFloor.ClaimedBy;
        onTheFloor.ClaimedBy = rivalOwner;

        List<byte[]> stolen = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(player.Character.CharacterId, onTheFloor.CharacterId));

        failures += Expect(
            "a REAL rival claim is still refused and still removes the entity from this client "
                + "(0f 01) — the idempotency fix must not open the two-players-one-item hole",
            stolen.Any(p => p is [0x0f, 0x01, ..])
                && !stolen.Any(p => p is [0x11, 0x02, 0x00, ..]),
            $"{stolen.Count} packet(s): {string.Join(", ", stolen.Select(Describe))}");

        onTheFloor.ClaimedBy = trueOwner;

        // 3. THE REACH — ONE GATE, ONE NUMBER, ALL THREE PATHS (round 24).
        WorldEntity faraway = ZoneWorldObjects.Drop(
            1429, 1, player.PlayerX + 25f, player.PlayerY, player.PlayerZ);

        player.SpawnedEntities.Add(faraway.CharacterId);

        List<byte[]> refused = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(player.Character.CharacterId, faraway.CharacterId));

        failures += Expect(
            $"a PlayerSelect 25 m away is REFUSED — the shared pickup reach is "
                + $"{ZoneProximity.InteractReach:0.0} m, the same radius that decides whether an "
                + "interaction prompt is offered at all (ZonePacketHandler.InteractionDistance)",
            !faraway.Claimed && refused.Count == 0,
            $"{refused.Count} packet(s), Claimed={faraway.Claimed}");

        List<byte[]> refusedInteract = ZonePacketHandler.HandleZonePacketForTest(
            player, InteractRequest(faraway.CharacterId));

        failures += Expect(
            "and the INTERACT key 25 m away is refused too — round 23 gated only the panel, so "
                + "this path had no reach test at all",
            !faraway.Claimed && refusedInteract.Count == 0,
            $"{refusedInteract.Count} packet(s), Claimed={faraway.Claimed}");

        // THE 18:05 CONTRADICTION, REPRODUCED AND CLOSED. server.log L11714 refused the panel at
        // 2.30 m and L11717 granted the interact three lines later, for one item. Put an item at
        // exactly that distance and demand that BOTH paths now say the same thing.
        WorldEntity atTheGap = ZoneWorldObjects.Drop(
            1429, 1, player.PlayerX + 2.30f, player.PlayerY, player.PlayerZ);

        player.SpawnedEntities.Add(atTheGap.CharacterId);

        List<byte[]> gapPanel = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(player.Character.CharacterId, atTheGap.CharacterId));

        bool panelGranted = gapPanel.Any(p => p is [0x11, 0x02, 0x00, ..] or [0x11, 0x03, 0x00, ..]);

        List<byte[]> gapInteract = ZonePacketHandler.HandleZonePacketForTest(
            player, InteractRequest(atTheGap.CharacterId));

        failures += Expect(
            "AT 2.30 m — the exact distance of the 18:05 contradiction (server.log L11714 panel "
                + "REFUSED / L11717 interact GRANTED) — the panel now GRANTS, and the interact "
                + "half of the same action is absorbed as a duplicate rather than refused",
            panelGranted
                && atTheGap.ClaimedBy == player.Character.CharacterId
                && gapInteract.Count == 0,
            $"panel {gapPanel.Count} packet(s) granted={panelGranted}, "
                + $"interact {gapInteract.Count} packet(s), "
                + $"ClaimedBy=0x{atTheGap.ClaimedBy:x16}");

        // 4. A PlayerSelect naming somebody else is refused rather than served.
        List<byte[]> spoofed = ZonePacketHandler.HandleZonePacketForTest(
            player, PlayerSelect(0xDEAD_0000_0000_0001UL, faraway.CharacterId));

        failures += Expect(
            "a PlayerSelect that names a different character is refused",
            spoofed.Count == 0,
            $"{spoofed.Count} packet(s)");

        return failures;
    }

    // ---- ROUND 23: the EQUIPPED grid ----------------------------------------------------------

    /// <summary>
    /// Everything the server can do about the EQUIPPED panel's slot boxes: name the profile, name
    /// the current loadout, then fill it — and the 1-based container slot that decides whether a
    /// carried item is drawn in a cell at all.
    /// </summary>
    /// <summary>
    /// <b>ROUND 24 — the EQUIPPED grid's two gate dwords, asserted on the BYTES.</b>
    ///
    /// <para>
    /// <c>FUN_140b78310</c>, the client function that builds the EQUIPPED slot boxes, refuses to
    /// build any unless <c>pcData+0x10028 &gt; 0</c> and <c>pcData+0x10050 != 0</c>. Both are
    /// written by <c>SendSelfToClient</c>'s <c>loadoutSlots</c> field and by nothing else — a
    /// whole-binary offset scan found no other writer, and none of the <c>0x87 xx</c> handlers
    /// appear. So the test is: does this packet name the same loadout that
    /// <c>Loadout.SelectLoadout</c> and <c>Loadout.SetLoadoutSlots</c> name, and does it list a
    /// non-zero number of slots of it.
    /// </para>
    /// </summary>
    private static int SendSelfLoadoutGate(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- SENDSELF LOADOUT GATE (pcData+0x10028 / +0x10050) ---");

        int failures = 0;

        byte[] sendSelf = ZoneSendSelf.Build(player.Character, player);
        int at = -1;

        foreach ((string Name, int Offset) section in ZoneSendSelf.LastSections)
        {
            if (section.Name == "loadoutSlots")
            {
                at = section.Offset + 5;   // + opcode byte + u32 payload length
            }
        }

        failures += Expect(
            "SendSelfToClient declares a `loadoutSlots` section",
            at > 0,
            at > 0 ? $"payload offset {at - 5}, packet offset {at}" : "no section mark");

        if (at <= 0)
        {
            return failures;
        }

        uint sentLoadoutId = BitConverter.ToUInt32(sendSelf.AsSpan(at, 4));
        uint sentSlotCount = BitConverter.ToUInt32(sendSelf.AsSpan(at + 4, 4));
        int currentAt = at + 8 + ((int)sentSlotCount * 29);
        uint sentCurrentSlot = currentAt + 4 <= sendSelf.Length
            ? BitConverter.ToUInt32(sendSelf.AsSpan(currentAt, 4))
            : uint.MaxValue;

        List<byte[]> burst = ZoneLoadout.Burst(player);
        byte[]? profilePacket = burst.Find(p => p is [0x09, 0x0f, 0x00, ..]);
        byte[]? selectPacket = burst.Find(p => p is [0x87, 0x02, ..]);
        byte[]? slotsPacket = burst.Find(p => p is [0x87, 0x04, ..]);

        uint selectId = selectPacket is not null
            ? BitConverter.ToUInt32(selectPacket.AsSpan(2, 4)) : uint.MaxValue;
        uint slotsId = slotsPacket is not null
            ? BitConverter.ToUInt32(slotsPacket.AsSpan(10, 4)) : uint.MaxValue;
        uint slotsCount = slotsPacket is not null
            ? BitConverter.ToUInt32(slotsPacket.AsSpan(14, 4)) : uint.MaxValue;
        uint slotsCurrent = slotsPacket is not null
            ? BitConverter.ToUInt32(slotsPacket.AsSpan(slotsPacket.Length - 4, 4)) : uint.MaxValue;
        uint profileId = profilePacket is not null
            ? BitConverter.ToUInt32(profilePacket.AsSpan(3, 4)) : uint.MaxValue;

        failures += Expect(
            "GATE 1 — SendSelf's loadoutId is NON-ZERO (FUN_1416a6ce0: `0 < loadoutId`), so "
                + "pcData+0x10028 passes the validity test",
            ZoneSendSelf.DeclaresLoadoutSlots && sentLoadoutId > 0,
            $"loadoutId = {sentLoadoutId}");

        failures += Expect(
            "GATE 2 — SendSelf lists at least one loadout slot, so pcData+0x10050 (the array's "
                + "element count, FUN_140383d60) is non-zero",
            ZoneSendSelf.DeclaresLoadoutSlots && sentSlotCount > 0,
            $"{sentSlotCount} slot(s)");

        // ROUND 33 — SelectLoadout dropped out of this three-way identity, because the reference's 87 02
        // does not carry a loadout id at all (it carries the current slot, and only once per
        // session). SendSelf and SetLoadoutSlots must still agree, which is what the gate was
        // actually protecting. See ZoneLoadout.CapturedSelectLoadout.
        failures += Expect(
            "SendSelf's loadoutId == Loadout.SetLoadoutSlots' == "
                + $"ZoneLoadout.ActiveLoadoutId ({ZoneLoadout.ActiveLoadoutId}) — one loadout, "
                + "two packets, no drift"
                + (ZoneLoadout.CapturedSelectLoadout
                    ? "  [87 02 excluded: the reference's carries the current slot, not the loadout]"
                    : "; and Loadout.SelectLoadout's too"),
            sentLoadoutId == ZoneLoadout.ActiveLoadoutId
                && slotsId == ZoneLoadout.ActiveLoadoutId
                && (ZoneLoadout.CapturedSelectLoadout || selectId == ZoneLoadout.ActiveLoadoutId),
            $"SendSelf {sentLoadoutId}, SelectLoadout {selectId}, SetLoadoutSlots {slotsId}");

        failures += Expect(
            "SendSelf lists exactly the slots Loadout.SetLoadoutSlots lists — the flat store and "
                + "the 0x8704 packet describe the same loadout",
            sentSlotCount == slotsCount && sentSlotCount == (uint)ZoneLoadout.Slots.Count,
            $"SendSelf {sentSlotCount}, SetLoadoutSlots {slotsCount}, "
                + $"ZoneLoadout.Slots {ZoneLoadout.Slots.Count}");

        failures += Expect(
            "SendSelf's currentSlotId == Loadout.SetLoadoutSlots' (the capture's 7 = FISTS for "
                + "empty hands; the client pre-seeds this field with -1, never 0)",
            sentCurrentSlot == slotsCurrent && sentCurrentSlot != 0,
            $"SendSelf {sentCurrentSlot}, SetLoadoutSlots {slotsCurrent}");

        // Every element, against ZoneLoadout's own slot list and the session's occupants.
        bool elementsAgree = sentSlotCount == (uint)ZoneLoadout.Slots.Count;

        for (int i = 0; elementsAgree && i < ZoneLoadout.Slots.Count; i++)
        {
            int elementAt = at + 8 + (i * 29);
            uint expected = ZoneLoadout.Slots[i];
            player.Loadout.TryGetValue(expected, out InventoryItem? item);

            elementsAgree =
                BitConverter.ToUInt32(sendSelf.AsSpan(elementAt, 4)) == expected           // hotbar
                && BitConverter.ToUInt32(sendSelf.AsSpan(elementAt + 4, 4)) == sentLoadoutId
                && BitConverter.ToUInt32(sendSelf.AsSpan(elementAt + 8, 4)) == expected    // slotId
                && BitConverter.ToUInt32(sendSelf.AsSpan(elementAt + 12, 4)) == (item?.ItemDefinitionId ?? 0)
                && BitConverter.ToUInt64(sendSelf.AsSpan(elementAt + 16, 8)) == (item?.Guid ?? 0)
                && sendSelf[elementAt + 24] == 255
                && BitConverter.ToUInt32(sendSelf.AsSpan(elementAt + 25, 4)) == expected;
        }

        failures += Expect(
            "every 29-byte element is the capture's shape — hotbarSlotId == slotId == "
                + "unknownDword1, unknownByte1 = 255, and the item is the one this session holds "
                + "in that loadout slot",
            elementsAgree,
            $"{sentSlotCount} element(s), "
                + $"{player.Loadout.Count} occupant(s) in the session's loadout");

        failures += Expect(
            "SendSelf's current_profile agrees with what this build intends "
                + $"(ZoneSendSelf.SendSelfProfiles) while Command.SetProfile names {profileId} — "
                + "recorded, not enforced: BOTH packet oracles send current_profile 0 with an "
                + "empty profiles array, so a mismatch here is the retail shape, not a defect",
            ZoneSendSelf.DeclaredCurrentProfile == 0 || ZoneSendSelf.DeclaredCurrentProfile == profileId,
            $"SendSelf current_profile = {ZoneSendSelf.DeclaredCurrentProfile}, "
                + $"Command.SetProfile = {profileId} (retail capture and TS-1087 reference: 0)");

        return failures;
    }

    private static int LoadoutGrid(ZoneSession player)
    {
        Console.WriteLine("[SELFTEST-INV] --- EQUIPPED GRID / 1-BASED SLOTS ---");

        int failures = 0;

        List<byte[]> burst = ZoneLoadout.Burst(player);

        int profileAt = burst.FindIndex(p => p is [0x09, 0x0f, 0x00, ..]);
        int selectAt = burst.FindIndex(p => p is [0x87, 0x02, ..]);
        int slotsAt = burst.FindIndex(p => p is [0x87, 0x04, ..]);

        failures += Expect(
            "the loadout burst is SetProfile -> SelectLoadout -> SetLoadoutSlots, in that order",
            profileAt == 0 && selectAt == 1 && slotsAt == 2
                && burst[profileAt].Length == 11
                && burst[selectAt].Length == 6,
            $"#{profileAt} SetProfile ({burst[Math.Max(profileAt, 0)].Length} B), "
                + $"#{selectAt} SelectLoadout, #{slotsAt} SetLoadoutSlots");

        // ROUND 33 — the expectation moved because the wire finally carried one. the reference's single
        // 87 02 (L3250, +15,736 ms) reads 7, the CURRENT SLOT, in a session whose 52
        // SetLoadoutSlots all declare loadoutId 17. See ZoneLoadout.CapturedSelectLoadout; the
        // OFF row still asserts the round-23 value.
        // The invariant the reference wire states is 87 02's u32 == the SAME burst's 87 04 currentSlotId
        // trailer (both 7 in the reference session), so the check reads the trailer rather than assuming a
        // slot — a probe holding a rifle is legitimately on slot 2, not 7.
        uint expectedSelect = ZoneLoadout.CapturedSelectLoadout
            ? (slotsAt >= 0
                ? BitConverter.ToUInt32(burst[slotsAt].AsSpan(burst[slotsAt].Length - 4, 4))
                : ZoneLoadout.FistsLoadoutSlot)
            : ZoneLoadout.ActiveLoadoutId;

        failures += Expect(
            ZoneLoadout.CapturedSelectLoadout
                ? $"SelectLoadout carries the CURRENT SLOT ({expectedSelect}), which is the reference's 87 02's "
                    + "only captured value"
                : $"SelectLoadout names the loadout SetLoadoutSlots is about to fill "
                    + $"({ZoneLoadout.ActiveLoadoutId})",
            selectAt >= 0
                && BitConverter.ToUInt32(burst[selectAt].AsSpan(2, 4)) == expectedSelect,
            selectAt >= 0
                ? $"value={BitConverter.ToUInt32(burst[selectAt].AsSpan(2, 4))}"
                : "absent");

        failures += Expect(
            $"SetProfile names profile {ZoneLoadout.KotkProfileId} — the client's own Loadouts.txt "
                + $"row \"{ZoneLoadout.KotkLoadoutId} ^ {ZoneLoadout.KotkProfileId}\"",
            profileAt >= 0
                && BitConverter.ToUInt32(burst[profileAt].AsSpan(3, 4)) == ZoneLoadout.KotkProfileId,
            profileAt >= 0
                ? $"profileId={BitConverter.ToUInt32(burst[profileAt].AsSpan(3, 4))}"
                : "absent");

        failures += Expect(
            "the EQUIPPED panel prediction is non-empty — the declared loadout has VISIBLE slots "
                + "for the client to draw boxes from (loadout 17 = 18, matching "
                + "InventoryWindow.gfx's loadoutItem_1..18)",
            ZoneLoadout.VisibleTiles.Count > 0,
            $"{ZoneLoadout.VisibleTiles.Count} visible slot(s): "
                + $"{string.Join(", ", ZoneLoadout.VisibleTiles.Select(t => t.Slot))}");

        // 1-BASED SLOTS. Grant into a clean bag and demand slot 1, not slot 0.
        ZoneSession fresh = FakeSession(43003, 0xAAAA_0000_0000_0033, "SlotTester");

        try
        {
            PlayerRegistry.Add(fresh);
            fresh.ClientIsReadyCount = 2;
            fresh.WorldReleased = true;
            fresh.HasPlayerPosition = true;

            _ = ZoneInventory.TryGrant(fresh, 1429, 1, out _);
            _ = ZoneInventory.TryGrant(fresh, 1353, 1, out _);

            uint[] slots = [.. fresh.Inventory.Select(i => i.ContainerSlotId)];

            failures += Expect(
                "the first two items in an empty bag are container slots 1 and 2, never 0 — "
                    + "basefullcharacter.ts:934/941/1355 are all `+ 1` and slot 0 is not a cell",
                slots.Length >= 2 && slots[0] == 1 && slots[1] == 2,
                $"slots {string.Join("/", slots)}");

            // And the wire agrees: containerSlotId is 33 bytes into the 62-byte element, which
            // starts 15 bytes into ItemAdd.
            byte[] add = ZoneInventory.ItemAddCarried(fresh, fresh.Inventory[0]);

            failures += Expect(
                "ItemAdd puts that 1-based slot on the WIRE at element offset 33",
                add.Length >= 52 && BitConverter.ToUInt32(add.AsSpan(48, 4)) == 1,
                $"containerSlotId={(add.Length >= 52 ? BitConverter.ToUInt32(add.AsSpan(48, 4)) : 0)}");

            // Removal renumbers the rest and must stay 1-based.
            _ = ZoneInventory.TryRemove(fresh, fresh.Inventory[0].Guid, out _);

            failures += Expect(
                "removing the first item renumbers what is left to slot 1, not slot 0",
                fresh.Inventory.Count == 1 && fresh.Inventory[0].ContainerSlotId == 1,
                $"{fresh.Inventory.Count} item(s) left at slot "
                    + $"{(fresh.Inventory.Count > 0 ? fresh.Inventory[0].ContainerSlotId : 0)}");
        }
        finally
        {
            PlayerRegistry.Remove(fresh.Remote);
        }

        return failures;
    }

    /// <summary><c>Command.PlayerSelect</c>, <c>09 15 00</c>, 19 B — the proximity-tile click.
    /// </summary>
    public static byte[] PlayerSelect(ulong characterId, ulong guid)
    {
        var packet = new byte[19];
        packet[0] = 0x09;
        packet[1] = 0x15;
        packet[2] = 0x00;

        BitConverter.TryWriteBytes(packet.AsSpan()[3..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[11..], guid);

        return packet;
    }

    /// <summary>
    /// <c>Command.InteractRequest</c> <c>09 07 00</c> + u64 guid — the OTHER half of the pair the
    /// 2017 client sends for one loot input. 11 bytes; the handler reads the guid from
    /// <c>inner[3..11]</c> exactly as it does for <see cref="PlayerSelect"/>.
    /// </summary>
    public static byte[] InteractRequest(ulong guid)
    {
        var packet = new byte[11];
        packet[0] = 0x09;
        packet[1] = 0x07;
        packet[2] = 0x00;

        BitConverter.TryWriteBytes(packet.AsSpan()[3..], guid);

        return packet;
    }

    // ---- c2s builders (the REAL wire shapes) --------------------------------------------------

    /// <summary><c>Container.MoveItem</c>, <c>c9 01 00</c>, 43 B — the oracle's own shape.</summary>
    public static byte[] MoveItem(
        ulong containerGuid,
        ulong characterId,
        ulong itemGuid,
        ulong targetCharacterId,
        uint count,
        int newSlotId)
    {
        var packet = new byte[43];
        packet[0] = 0xc9;
        packet[1] = 0x01;
        packet[2] = 0x00;

        BitConverter.TryWriteBytes(packet.AsSpan()[3..], containerGuid);
        BitConverter.TryWriteBytes(packet.AsSpan()[11..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[19..], itemGuid);
        BitConverter.TryWriteBytes(packet.AsSpan()[27..], targetCharacterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[35..], count);
        BitConverter.TryWriteBytes(packet.AsSpan()[39..], newSlotId);

        return packet;
    }

    /// <summary><c>Loadout.SelectSlot</c>, <c>87 06</c>, 14 B — the hotbar key.</summary>
    public static byte[] SelectSlot(uint slotId)
    {
        var packet = new byte[14];
        packet[0] = 0x87;
        packet[1] = 0x06;

        BitConverter.TryWriteBytes(packet.AsSpan()[6..], slotId);

        return packet;
    }

    /// <summary>
    /// <c>Items.RequestUseItem</c>, <c>ad 2b</c>, 75 B with the empty typed-parameter block — the
    /// exact buffer the reference's own parser was verified against.
    /// </summary>
    public static byte[] RequestUseItem(
        uint useOption, ulong characterId, ulong itemGuid, uint count, ulong sourceCharacterId = 0,
        uint stackAtClick = 0)
    {
        // ROUND 38: stackAtClick lets a test send what the real client sends — itemCount 1 (a
        // constant in its writer) with the tile's count in intParamsA paramId 1. 0 = mirror count,
        // which is what every older test wrote.
        if (stackAtClick == 0)
        {
            stackAtClick = count;
        }

        var packet = new byte[75];
        packet[0] = 0xad;
        packet[1] = 0x2b;

        BitConverter.TryWriteBytes(packet.AsSpan()[2..], count);        // itemCount
        BitConverter.TryWriteBytes(packet.AsSpan()[6..], 0u);           // unknownDword1
        BitConverter.TryWriteBytes(packet.AsSpan()[10..], useOption);
        BitConverter.TryWriteBytes(packet.AsSpan()[14..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[22..], 0UL);         // targetCharacterId
        BitConverter.TryWriteBytes(packet.AsSpan()[30..], sourceCharacterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[38..], itemGuid);

        packet[46] = 0;                                                 // noParams = 0
        BitConverter.TryWriteBytes(packet.AsSpan()[47..], 1u);          // intParamsA count
        BitConverter.TryWriteBytes(packet.AsSpan()[51..], 1u);          //   paramId 1
        BitConverter.TryWriteBytes(packet.AsSpan()[55..], stackAtClick); //   tile count at click
        // the four remaining counted lists are all zero, which the array already is

        return packet;
    }

    /// <summary>The 47 B short form — <c>noParams = 1</c>, no typed-param block — the shape of
    /// every EQUIP click in click-5 (server.log L2388/L2406/L9109…).</summary>
    public static byte[] RequestUseItemShort(uint useOption, ulong characterId, ulong itemGuid)
    {
        var packet = new byte[47];
        packet[0] = 0xad;
        packet[1] = 0x2b;

        BitConverter.TryWriteBytes(packet.AsSpan()[2..], 1u);           // itemCount (const 1)
        BitConverter.TryWriteBytes(packet.AsSpan()[10..], useOption);
        BitConverter.TryWriteBytes(packet.AsSpan()[14..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[22..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[30..], characterId);
        BitConverter.TryWriteBytes(packet.AsSpan()[38..], itemGuid);
        packet[46] = 1;                                                 // noParams = 1

        return packet;
    }

    // ---- helpers ------------------------------------------------------------------------------

    /// <summary>Item ids to try, best first. 68 is the M16A4 (weapon definition 6, the one this
    /// server ships); 2229 and 1373 are the shotgun and machete the 2017 client accepted in round
    /// 6. Same list as <c>--selftest-world</c>'s, for the same reason.</summary>
    private static readonly uint[] ShippableWeaponCandidates = [68, 2229, 1373];

    private static uint FirstShippableWeapon()
    {
        foreach (uint id in ShippableWeaponCandidates)
        {
            if (!ZoneInventory.IsWeapon(id)
                || GameData.Item2017Column(id, "FLAG_CAN_EQUIP") == 0
                || GameData.ModelNameOf(id).Length == 0)
            {
                continue;
            }

            uint definition = GameData.Item2017Column(id, "PARAM1");

            if (ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Contains(definition))
            {
                return id;
            }
        }

        return 0;
    }

    /// <summary>A container item whose container definition holds more than the current bag.</summary>
    /// <summary>Backpacks, smallest useful first — every one is ITEM_CLASS 25004 and every one
    /// maps to loadout-17 slot 12 (BACK). 144 is container definition 31 (MAX_BULK 300), 2038 is
    /// 22 (1000), 1602 is 28 (2000).</summary>
    private static readonly uint[] BackpackCandidates = [144, 2038, 1602];

    private static uint FirstBiggerContainerItem(uint currentMaxBulk)
    {
        foreach (uint id in BackpackCandidates)
        {
            if (GameData.Item2017Column(id, "FLAG_CAN_EQUIP") == 0)
            {
                continue;
            }

            uint definition = GameData.Item2017Column(id, "PARAM1");

            if (definition == 0
                || !GameData.ContainerDefinitions.TryGetValue(
                    definition, out System.Text.Json.JsonElement row)
                || !row.TryGetProperty("MAX_BULK", out System.Text.Json.JsonElement max)
                || !max.TryGetUInt32(out uint maxBulk)
                || maxBulk <= currentMaxBulk)
            {
                continue;
            }

            return id;
        }

        return 0;
    }

    /// <summary>
    /// <b>ROUND 25 — the reference session as an oracle.</b>
    ///
    /// <para>
    /// Everything asserted here is quoted from
    /// <c>research/refsessions\20260821-193623\packets.log</c>, eight minutes of a human
    /// playing the click-proven TS-1087 reference on THIS client with every packet logged in
    /// plaintext, decoded with the reference's own <c>ClientProtocol_1087</c> schema. Before this
    /// session the window-open order and the switch burst had no oracle at all and this file said
    /// so; they have one now.
    /// </para>
    /// </summary>
    private static int ReferenceSession(ZoneSession player)
    {
        int failures = 0;

        // ---- 1. the window-open bundle ----------------------------------------------------------
        //
        // ref 19:38:24.732-733 (and eight more opens, all identical):
        //     f9 01 ProximateItems.List
        //     c9 02 Container.InitEquippedContainers
        //     87 04 Loadout.SetLoadoutSlots
        //     f1 01 AccessedCharacter.BeginCharacterAccess
        // ROUND 26. The FIRST bundle of a session may carry ClientUpdate.ItemAdd rows ahead of
        // the 87 04 — the loadout's occupants have to exist in the client's flat item store
        // before a slot names their guid, which is the reference's own invariant (all 13 guids of
        // its login 87 04 are inside the SendSelf it sent two seconds earlier, at offsets 326 /
        // 594 / 724 / 787 / 1165 …). It happens once. THEN the bundle is the reference's four.
        List<byte[]> first = ZoneInventory.WindowOpenBundle(player);

        int firstSlots = first.FindIndex(p => p is [0x87, 0x04, ..]);
        List<byte[]> declarations = first.Take(firstSlots < 0 ? 0 : firstSlots)
            .Where(p => p is [0x11, 0x02, 0x00, ..]).ToList();

        failures += Expect(
            "ROUND 26 — every ItemAdd the first window bundle carries comes BEFORE the 87 04 that "
                + "names its guid, and nothing else is added (reference idiom: its Loadout."
                + "SelectSlot burst is ItemDelete -> ItemAdd -> SetLoadoutSlots, 19:37:33.530)",
            firstSlots >= 0
                && !first.Skip(firstSlots).Any(p => p is [0x11, 0x02, 0x00, ..])
                && first.Count == 4 + declarations.Count,
            $"{first.Count} packet(s), {declarations.Count} ItemAdd(s) ahead of 87 04 at index "
                + $"{firstSlots}: " + string.Join(", ", first.Select(Describe)));

        failures += Expect(
            "ROUND 26 — every guid the 87 04 names has an ItemAdd behind it: no loadout occupant "
                + "is left pointing at a row the client's flat item store (pcData+0xb8c8) has "
                + "never been given",
            ZoneLoadout.DeclareItems(player).Count == 0,
            $"{player.Loadout.Count} occupant(s); a second DeclareItems asks for nothing more");

        List<byte[]> bundle = ZoneInventory.WindowOpenBundle(player);

        int prox = bundle.FindIndex(p => p is [0xf9, 0x01, ..]);
        int init = bundle.FindIndex(p => p is [0xc9, 0x02, 0x00, ..]);
        int slots = bundle.FindIndex(p => p is [0x87, 0x04, ..]);
        int access = bundle.FindIndex(p => p is [0xf1, 0x01, 0x00, ..]);

        failures += Expect(
            "the InventoryWindow-open bundle is the reference's FOUR packets in ITS order — "
                + "f9 01 proximity, c9 02 store, 87 04 slots, f1 01 access "
                + "(ref 19:38:24.732-733; nine opens, one shape). ROUND 26: this is the SECOND "
                + "open of the session, i.e. every Tab a player will ever press after the first",
            prox == 0 && init == 1 && slots == 2 && access == 3 && bundle.Count == 4,
            $"{bundle.Count} packet(s): " + string.Join(", ", bundle.Select(Describe)));

        failures += Expect(
            "the open bundle sends NO Command.SetProfile (09 0f), NO Loadout.SelectLoadout (87 02) "
                + "and NO Container.UpdateEquippedContainer (c9 06). The reference sends none of "
                + "the three at window open; the first two it never sends AT ALL — its whole 0x87 "
                + "census over eight minutes is 87 SetLoadoutSlots + 33 SelectSlot",
            !bundle.Any(p => p is [0x09, 0x0f, 0x00, ..])
                && !bundle.Any(p => p is [0x87, 0x02, ..])
                && !bundle.Any(p => p is [0xc9, 0x06, 0x00, ..]),
            string.Join(", ", bundle.Select(Describe)));

        // ---- 1c. ROUND 26: THE TAB FLASH --------------------------------------------------------
        //
        // The reference answers all nine of its InventoryWindow opens with NO 0x95 of any kind.
        // Ours appended a forced full 0x9501, and the client's own AttachmentProcessor.log
        // (20:44:46.904 / :48.730 / :50.487 — the three LOBBY opens of the 20:44 session) answers
        // each one with RemoveAttachmentInternal x9, SetTintAndDecalAlias, ProcessNewAttachment x9
        // — the same nine names off and back on, 75-216 ms apart. That gap IS the flash.
        failures += Expect(
            "ROUND 26 — the window bundle carries NO Equipment packet at all: no full 0x9501 "
                + "(which costs the client a 9-attachment teardown, measured at 75 ms in the "
                + "lobby and 216 ms in the world) and no per-slot 0x9502 either. The reference "
                + "sends none in nine opens",
            !bundle.Any(p => p is [0x95, ..]),
            string.Join(", ", bundle.Select(Describe)));

        // The client's recorded dress, as a live session gets it: ZoneWorldTransfer's
        // BuildAndRecord("world entry"). Without it the very first re-assert of a session is a
        // FIRST dress and must go out - which is correct, and is not what a Tab press is.
        _ = ZoneCharacterEquipment.BuildAndRecord(player, "world entry");

        failures += Expect(
            "ROUND 26 — a re-assert after SetLoadoutSlots on an UNCHANGED outfit emits ZERO "
                + "packets. Round 23-25 called ForgetLastSent first, so it always emitted one; "
                + "87 04 removes no attachment in this client, so there is nothing to repair",
            ZoneCharacterEquipment.Reassert(player, "SetLoadoutSlots").Count == 0,
            "0 packet(s) — the Tab press is now free");

        List<byte[]> dismountRepair = ZoneCharacterEquipment.ReassertPerSlot(player, "dismount");

        failures += Expect(
            "ROUND 39 — the dismount repair is incremental: at least one 0x9502 and no full "
                + "0x9501 attachment-group teardown (the measured naked landing frame)",
            dismountRepair.Count > 0
                && dismountRepair.All(p => p is [0x95, 0x02, ..]),
            $"{dismountRepair.Count} packet(s): " + string.Join(", ", dismountRepair.Select(Describe)));

        failures += Expect(
            "ROUND 26 — an in-world auto-equip sends its per-slot 0x9502 and NOTHING behind it "
                + "(FullRedressAfterAutoEquip=false, the reference's 5-full-vs-60-slot ratio). "
                + "Six of the 20:44 session's twenty teardowns were this packet",
            ZoneCharacterEquipment.SummaryAfterSlot(player, "drew loadout slot 1").Count == 0,
            "0 packet(s) behind the 0x9502");

        // ---- 2. BeginCharacterAccess, field for field -------------------------------------------
        //
        // ref 19:36:57.497, decoded: {objectCharacterId self, mutatorCharacterId self,
        //                             dontOpenInventory TRUE, itemsData {items [], unknownDword1 0}}
        byte[] beginAccess = ZoneInventory.BeginCharacterAccess(player);

        failures += Expect(
            "AccessedCharacter.BeginCharacterAccess is the reference's 32 bytes, self/self, "
                + "dontOpenInventory = TRUE, empty itemsData (ref 19:36:57.497)",
            beginAccess.Length == 32
                && beginAccess[0] == 0xf1 && beginAccess[1] == 0x01 && beginAccess[2] == 0x00
                && BitConverter.ToUInt64(beginAccess, 3) == player.Character.CharacterId
                && BitConverter.ToUInt64(beginAccess, 11) == player.Character.CharacterId
                && beginAccess[19] == 1,
            $"{beginAccess.Length} B, dontOpenInventory={beginAccess[19]}");

        // ---- 3. ReferenceData.ProfileDefinitions ------------------------------------------------
        //
        // ref 19:37:09.886, six bytes on the wire: 17 03 00 00 00 00. The retail SOE capture agrees
        // (sendself-profile-report.md §0: both oracles send profiles = []).
        string profileDefinitions =
            Convert.ToHexString(ZoneLoadout.ProfileDefinitions()).ToLowerInvariant();

        failures += Expect(
            "ReferenceData.ProfileDefinitions is byte-identical to the reference's "
                + "170300000000 — an EMPTY definition array, not a missing packet",
            profileDefinitions == "170300000000",
            $"ours {profileDefinitions}, oracle 170300000000");

        // ---- 4. the container element the reference declares ------------------------------------
        //
        // ref 19:36:57.497 InitEquippedContainers, decoded: three containers, and every one of
        // them carries slots = 9999, unknownDword1 = 28, showBulk = true, hasBulkLimit = true.
        // Those four are constants of the shape and are the fields most likely to rot silently.
        byte[] containers = ZoneInventory.InitEquippedContainers(player);
        bool shapeOk = containers.Length >= 51
            && containers[0] == 0xc9 && containers[1] == 0x02 && containers[2] == 0x00
            && BitConverter.ToUInt32(containers, 47) == 9999;

        failures += Expect(
            "Container.InitEquippedContainers declares slots = 9999 on its first container, as "
                + "every one of the reference's three does (ref 19:36:57.497)",
            shapeOk,
            $"{containers.Length} B, slots="
                + (containers.Length >= 51
                    ? BitConverter.ToUInt32(containers, 47).ToString()
                    : "short"));

        // ---- 5. the VEHICLE access burst --------------------------------------------------------
        //
        // ref 19:39:16.441-442, between Vehicle.Owner and Mount.MountResponse:
        //   f1 01  32 B  BeginCharacterAccess  object = THE CAR, mutator = THE DRIVER
        //   c9 02  69 B  InitEquippedContainers for the car — ONE container, slots 40, maxBulk 0,
        //                                       hasBulkLimit FALSE
        //   11 02  78 B  x8  its parts (no part system here — stated deviation)
        //   87 04 283 B  SetLoadoutSlots for the car: loadoutId 4, 9 slots, currentSlotId 0
        const ulong vehicleCharacterId = 0xa100000000000042UL;

        List<byte[]> vehicleBurst =
            ZoneContainers.VehicleAccess(vehicleCharacterId, player.Character.CharacterId);

        failures += Expect(
            "mounting sends the reference's VEHICLE burst — f1 01 (32 B, object = the CAR, "
                + "mutator = the DRIVER), c9 02 (69 B, one empty container) and 87 04 (283 B, "
                + "loadout 4, nine slots, currentSlotId 0). ref 19:39:16.441-442; without it the "
                + "client's loadout datasources point at a character it was never told about and "
                + "the hotbar draws nothing while seated",
            vehicleBurst.Count == 3
                && vehicleBurst[0] is [0xf1, 0x01, 0x00, ..] && vehicleBurst[0].Length == 32
                && vehicleBurst[1] is [0xc9, 0x02, 0x00, ..] && vehicleBurst[1].Length == 69
                && vehicleBurst[2] is [0x87, 0x04, ..] && vehicleBurst[2].Length == 283
                && BitConverter.ToUInt64(vehicleBurst[0], 3) == vehicleCharacterId
                && BitConverter.ToUInt64(vehicleBurst[0], 11) == player.Character.CharacterId,
            string.Join(", ", vehicleBurst.Select(Describe)));

        return failures;
    }

    // ---- ROUND 27: THE QUICK-USE SLOTS ---------------------------------------------------------

    /// <summary>
    /// <b>ROUND 27 — WHICH KEY REACHES WHICH ITEM.</b> The user's report was
    /// <i>"items are being picked up in the carrying section but not going into their correct
    /// slots... the first aid kit should go to slot E and be usable"</i> and
    /// <i>"grenade threw and made animation but it didn't go off and icon stayed in the bar."</i>
    ///
    /// <para>
    /// Every number below is the client's own: <c>InputProfile_Default.xml</c> binds
    /// <c>ConsumeItem1</c> to <b>Q</b> and <c>ConsumeItem2</c> to <b>E</b>,
    /// <c>LoadoutSlots.txt</c> binds those actions to loadout-17 slots <b>40</b> and <b>41</b>,
    /// <c>LoadoutSlotItemClasses.txt</c> gives 40 ITEM_CLASS 25080 and 41 ITEM_CLASS 25009, and
    /// <c>ItemClassMappings.txt</c> is the sheet that gives a medical item those classes at all.
    /// </para>
    /// <para>
    /// It runs on a FRESH session because it asserts slot OCCUPANCY, and the twelve sections above
    /// it spend two thousand lines filling and emptying the shared one.
    /// </para>
    /// </summary>
    private static int QuickSlots()
    {
        Console.WriteLine("[SELFTEST-INV] --- ROUND 27: QUICK-USE SLOTS (Q / E), THROWABLES ---");

        int failures = 0;

        failures += ZoneQuickSlots.SelfCheck();

        ZoneSession player = FakeSession(43027, 0xAAAA_0000_0000_0027, "QuickTester");

        try
        {
            PlayerRegistry.Add(player);
            player.ClientIsReadyCount = 2;
            player.WorldReleased = true;
            player.HasPlayerPosition = true;
            player.Match.Reset();

            _ = ZoneInventory.InitializeContainers(player);

            // ---- 1. THE HEADLINE: a first aid kit reaches E ------------------------------------
            bool granted = ZoneInventory.TryGrant(player, 78, 1, out List<byte[]> kitBurst);

            bool onE = player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotE, out InventoryItem? kit)
                && kit.ItemDefinitionId == 78;

            failures += Expect(
                "THE USER'S REPORT: picking up a First Aid Kit (78) puts it on the E TILE "
                    + "(loadout slot 41 = ConsumeItem2 = E), not in the carrying section. Round 26 "
                    + "read only the ITEM_CLASS column, which says 16053 for EVERY medical item in "
                    + "the game and which no loadout slot in any loadout accepts",
                granted && onE,
                onE
                    ? $"slot 41 holds item {kit!.ItemDefinitionId} x{kit.Count} — "
                        + string.Join(", ", kitBurst.Select(Describe))
                    : $"slot 41 is {(player.Loadout.ContainsKey(41) ? "another item" : "EMPTY")}; bag "
                        + $"[{string.Join(",", player.Inventory.Select(i => i.ItemDefinitionId))}]");

            // ---- 2. the burst is the reference's own pickup burst ------------------------------
            failures += Expect(
                "...and the burst is the reference's own loadout-fork PICKUP burst — ItemAdd then "
                    + "SetLoadoutSlots, with NO ItemDelete and NO SetCharacterEquipmentSlot "
                    + "(packets.log 19:37:43.168-169, the body-armour pickup: 0f43 effect | 1102 "
                    + "ItemAdd containerSlotId 38 | 8704 SetLoadoutSlots). A quick slot's "
                    + "EQUIP_SLOT_ID is 0 — there is nothing to attach to the character",
                kitBurst.Count(p => p is [0x11, 0x02, 0x00, ..]) == 1
                    && kitBurst.Count(p => p is [0x87, 0x04, ..]) == 1
                    && !kitBurst.Any(p => p is [0x11, 0x04, 0x00, ..])
                    && !kitBurst.Any(p => p is [0x95, 0x02, ..]),
                string.Join(", ", kitBurst.Select(Describe)));

            // ---- 3. the ItemAdd's three loadout fields, read back off the BYTES ----------------
            byte[]? add = kitBurst.FirstOrDefault(p => p is [0x11, 0x02, 0x00, ..]);

            // 0x11 0x02 0x00 | u64 characterId | u32 dataLength | itemDefId u32 | tint u32 |
            // guid u64 | count u32 | hasSubData u8 | containerGuid u64 | containerDefId u32 |
            // containerSlotId u32 ...
            const int ContainerGuidAt = 3 + 8 + 4 + 4 + 4 + 8 + 4 + 1;

            ulong containerGuid = add is null ? 0 : BitConverter.ToUInt64(add, ContainerGuidAt);
            uint containerDef = add is null ? 0 : BitConverter.ToUInt32(add, ContainerGuidAt + 8);
            uint containerSlot = add is null ? 0 : BitConverter.ToUInt32(add, ContainerGuidAt + 12);

            failures += Expect(
                "...and that ItemAdd names the LOADOUT container: containerGuid 0xffffffffffffffff, "
                    + "containerDefinitionId 101, containerSlotId == the loadout slot. All 85 "
                    + "sentinel ItemAdds in the reference session use definition 101 and their "
                    + "containerSlotId equals the SetLoadoutSlots slotId one-to-one, without "
                    + "exception",
                containerGuid == 0xFFFFFFFFFFFFFFFFUL
                    && containerDef == 101
                    && containerSlot == ZoneQuickSlots.QuickSlotE,
                $"containerGuid 0x{containerGuid:x16}, definition {containerDef}, slot {containerSlot}");

            // ---- 4. a bandage is the OTHER key ------------------------------------------------
            _ = ZoneInventory.TryGrant(
                player, ZoneInventory.StarterBandageItemDefinitionId, 2, out _);

            failures += Expect(
                "a Field Bandage (2423) stacks on the starter Q TILE (slot 40 = ConsumeItem1 = "
                    + "Q), not in the bag or on E — the "
                    + "client's own ItemClassMappings splits them: 2423 Field Bandage is class "
                    + "25080 (slot 40) and 2424 Tactical First Aid Kit is class 25009 (slot 41)",
                player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotQ, out InventoryItem? band)
                    && band.ItemDefinitionId == ZoneInventory.StarterBandageItemDefinitionId
                    && band.Count == ZoneInventory.StarterBandageCount + 2,
                player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotQ, out InventoryItem? q)
                    ? $"slot 40 holds item {q.ItemDefinitionId} x{q.Count}"
                    : "slot 40 is EMPTY");

            // ---- 5. a GRENADE is a WEAPON slot, not a quick slot -------------------------------
            failures += Expect(
                "a grenade is NOT a quick-use item: ITEM_CLASS 25078 (THROWABLES) is given slots "
                    + "1, 2 and 4 by loadout 17 — the same three the guns use — so it takes a "
                    + "hotbar key, which is why the user could throw one at all",
                ZoneInventory.LoadoutSlotForPublic(2237) is 1 or 2 or 4
                    && !ZoneQuickSlots.IsUseSlot(ZoneInventory.LoadoutSlotForPublic(2237))
                    && ZoneQuickSlots.IsThrowable(2237),
                $"item 2237 -> {ZoneQuickSlots.Describe(ZoneInventory.LoadoutSlotForPublic(2237))}");

            // ---- 6. E CONSUMES, and the drawn weapon stays in the hand -------------------------
            _ = ZoneInventory.TryGrant(player, 68, 1, out _);   // a rifle, into the hands

            uint handBefore = player.CurrentLoadoutSlot;
            player.Match.Health = 4000;

            bool selected = ZoneInventoryActions.TrySelectSlot(
                player, ZoneQuickSlots.QuickSlotE, out List<byte[]> pressE);

            pressE.AddRange(ZoneMedical.CompleteCastNow(player));          // ROUND 29
            pressE.AddRange(ZoneRetailBalance.CompleteHealNow(player));   // ROUND 28

            failures += Expect(
                "pressing E USES what is on the E tile — health moves and a ResourceEvent goes "
                    + "out. The quick keys are input ACTIONS (ConsumeItem1/ConsumeItem2), not "
                    + "hotbar draws, and the option id comes from the item's OWN menu row",
                selected
                    && player.Match.Health > 4000
                    && pressE.Any(p => p.Length == 82 && p[0] == 0x8e && p[1] == 0x00),
                $"health 4000 -> {player.Match.Health} — " + string.Join(", ", pressE.Select(Describe)));

            failures += Expect(
                "...and E did NOT empty the player's hands. Slot 41's EQUIP_SLOT_ID is 0, so "
                    + "making it currentLoadoutSlot the way a hotbar key does would unslink the "
                    + "drawn rifle and attach nothing in its place",
                player.CurrentLoadoutSlot == handBefore
                    && handBefore != ZoneQuickSlots.QuickSlotE,
                $"currentLoadoutSlot {handBefore} -> {player.CurrentLoadoutSlot}");

            failures += Expect(
                "...and the LAST first aid kit leaving the tile clears the slot: ItemDelete plus "
                    + "SetLoadoutSlots, the reference's removeLoadoutItem (zoneserver.ts:9235). "
                    + "The tile is gone, not stuck showing an item the player no longer has",
                !player.Loadout.ContainsKey(ZoneQuickSlots.QuickSlotE)
                    && pressE.Any(p => p is [0x11, 0x04, 0x00, ..])
                    && pressE.Any(p => p is [0x87, 0x04, ..]),
                $"slot 41 {(player.Loadout.ContainsKey(41) ? "STILL OCCUPIED" : "empty")} — "
                    + string.Join(", ", pressE.Select(Describe)));

            // ---- 7. the second kit stacks on the tile ------------------------------------------
            _ = ZoneInventory.TryGrant(player, 78, 1, out _);
            _ = ZoneInventory.TryGrant(player, 78, 2, out List<byte[]> stacked);

            failures += Expect(
                "a second First Aid Kit STACKS onto the E tile rather than falling to the bag — "
                    + "and the count change is ItemUpdate against container definition 101 "
                    + "(updateLoadoutItem, zoneserver.ts:9671), NOT the bag's ItemUpdate, which "
                    + "would tell the client the stack had moved into the pouch. It does NOT send "
                    + "SetLoadoutSlots: the roster is unchanged, and that packet would rebuild the "
                    + "weapon ability manager for a mere count change",
                player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotE, out InventoryItem? three)
                    && three.ItemDefinitionId == 78 && three.Count == 3
                    && stacked.Any(p => p is [0x11, 0x03, 0x00, ..])
                    && !stacked.Any(p => p is [0x87, 0x04, ..]),
                player.Loadout.TryGetValue(ZoneQuickSlots.QuickSlotE, out InventoryItem? e)
                    ? $"slot 41 holds x{e.Count} — " + string.Join(", ", stacked.Select(Describe))
                    : "slot 41 is EMPTY");

            // ---- 8. PARTIAL Q use does not suspend the gun -------------------------------------
            player.Match.Health = 4000;

            bool selectedQ = ZoneInventoryActions.TrySelectSlot(
                player, ZoneQuickSlots.QuickSlotQ, out List<byte[]> pressQ);

            pressQ.AddRange(ZoneMedical.CompleteCastNow(player));

            failures += Expect(
                "THE BANDAGE-THEN-GUN REGRESSION: consuming one Field Bandage from a Q stack "
                    + "keeps the rifle selected and completes with ItemUpdate + InteractionStop, "
                    + "but NO SetLoadoutSlots. the reference implementation's option-95 capture has the same "
                    + "1103 -> d003 shape; avoiding 8704 also avoids the automatic a105 ability-"
                    + "manager rebuild that left the client unable to emit fire packets until a "
                    + "weapon-slot cycle",
                selectedQ
                    && player.CurrentLoadoutSlot == handBefore
                    && player.Loadout.TryGetValue(
                        ZoneQuickSlots.QuickSlotQ, out InventoryItem? remainingBandages)
                    && remainingBandages.Count == ZoneInventory.StarterBandageCount + 1
                    && pressQ.Any(p => p is [0x11, 0x03, 0x00, ..])
                    && pressQ.Any(p => p is [0xd0, 0x03, ..])
                    && !pressQ.Any(p => p is [0x87, 0x04, ..])
                    && !pressQ.Any(p => p is [0xa1, 0x05, ..]),
                $"currentLoadoutSlot {handBefore} -> {player.CurrentLoadoutSlot}; "
                    + (player.Loadout.TryGetValue(
                        ZoneQuickSlots.QuickSlotQ, out InventoryItem? left)
                        ? $"Q x{left.Count}; "
                        : "Q empty; ")
                    + string.Join(", ", pressQ.Select(Describe)));

            _ = ZoneRetailBalance.CompleteHealNow(player);

            // ---- 9. THE GRENADE: the icon leaves the bar ---------------------------------------
            _ = ZoneInventory.TryGrant(player, 2237, 2, out _);

            uint nadeSlot = 0;
            InventoryItem? nade = null;
            foreach ((uint slot, InventoryItem item) in player.Loadout)
            {
                if (item.ItemDefinitionId == 2237)
                {
                    nadeSlot = slot;
                    nade = item;
                    break;
                }
            }

            failures += Expect(
                "two gas grenades land on ONE hotbar tile as a stack of 2",
                nade is not null && nade.Count == 2,
                nade is null ? "no grenade in the loadout" : $"slot {nadeSlot} x{nade.Count}");

            List<byte[]> firstThrow = nade is null
                ? []
                : ZoneQuickSlots.OnThrown(player, nade.Guid);

            failures += Expect(
                "throwing one of two spends ONE off the tile — ItemUpdate + SetLoadoutSlots, and "
                    + "the tile still shows a grenade. Round 26 spent nothing at all, which is the "
                    + "user's report that the icon stayed in the bar",
                nade is not null && nade.Count == 1
                    && firstThrow.Any(p => p is [0x11, 0x03, 0x00, ..])
                    && firstThrow.Any(p => p is [0x87, 0x04, ..]),
                (nade is null ? "-" : $"x{nade.Count} left — ")
                    + string.Join(", ", firstThrow.Select(Describe)));

            List<byte[]> lastThrow = nade is null
                ? []
                : ZoneQuickSlots.OnThrown(player, nade.Guid);

            failures += Expect(
                "throwing the LAST one clears the slot — ItemDelete + SetLoadoutSlots + "
                    + "UnsetCharacterEquipmentSlot (95 03), which is removeLoadoutItem's own three "
                    + "packets, and the hands go back to FISTS. THE ICON LEAVES THE BAR",
                !player.Loadout.ContainsKey(nadeSlot)
                    && lastThrow.Any(p => p is [0x11, 0x04, 0x00, ..])
                    && lastThrow.Any(p => p is [0x87, 0x04, ..])
                    && lastThrow.Any(p => p is [0x95, 0x03, ..]),
                $"slot {nadeSlot} {(player.Loadout.ContainsKey(nadeSlot) ? "STILL OCCUPIED" : "empty")}, "
                    + $"currentLoadoutSlot {player.CurrentLoadoutSlot} — "
                    + string.Join(", ", lastThrow.Select(Describe)));

            // ---- 10. a FULL quick slot sends the next one to the bag ---------------------------
            int bagBefore = player.Inventory.Count;
            _ = ZoneInventory.TryGrant(player, 2424, 1, out _);

            failures += Expect(
                "with the E tile already holding First Aid Kits, a Tactical First Aid Kit (2424, "
                    + "the same slot's class) goes to the BAG — getAvailableLoadoutSlot returns 0 "
                    + "for an occupied non-weapon slot (basefullcharacter.ts:1126) and lootItem "
                    + "falls through to lootContainerItem",
                player.Inventory.Count == bagBefore + 1
                    && player.Loadout[ZoneQuickSlots.QuickSlotE].ItemDefinitionId == 78,
                $"bag {bagBefore} -> {player.Inventory.Count} stack(s), slot 41 holds "
                    + $"{player.Loadout[ZoneQuickSlots.QuickSlotE].ItemDefinitionId}");
        }
        finally
        {
            PlayerRegistry.Remove(player.Remote);
        }

        return failures;
    }

    // =============================================================================================
    //  ROUND 35 (r35-hotbar) - THE TWO NUMBER KEYS AND THE STAMINA RULING
    // =============================================================================================

    /// <summary>
    /// <b>USER RULING (c): "I need to press 4 FOR FISTS and 5 FOR BINOCULARS", and USER RULING (a):
    /// no stamina, no breathing.</b>
    ///
    /// <para>
    /// The key -&gt; slot half is a DATA join and is asserted in <see cref="ZoneHotbar.SelfCheck"/>;
    /// what can only be asserted here is that a real spawn actually carries the two items, that
    /// the guid the loadout names has been declared to the client, and that a real inbound
    /// <c>Loadout.SelectSlot</c> for the 5 key draws the glasses into the hand and the 4 key takes
    /// them back out. A hotbar tile that names an item the client has no row for renders as an
    /// empty square, which is exactly what "isn't in my hotbar" looks like.
    /// </para>
    /// <para>
    /// The stamina half is asserted by SPRINTING: the same call the channel-2 decode makes, with
    /// the client's own <c>State_Sprinting</c> bit set, forty times over. Under the 2017 ruling it
    /// must produce nothing at all - not one <c>8e00</c>, not one heartbeat - and the counter the
    /// bot-burst proof reads must still be zero afterwards.
    /// </para>
    /// </summary>
    private static int Hotbar2017()
    {
        Console.WriteLine(
            "[SELFTEST-INV] --- ROUND 35: HOTBAR KEYS 4/5 AND THE 2017 STAMINA RULING ---");

        int failures = 0;

        failures += ZoneHotbar.SelfCheck();

        ZoneSession player = FakeSession(43035, 0xAAAA_0000_0000_0035, "HotbarTester");

        try
        {
            PlayerRegistry.Add(player);
            player.ClientIsReadyCount = 2;
            player.WorldReleased = true;
            player.HasPlayerPosition = true;
            player.Match.Reset();

            _ = ZoneInventory.InitializeContainers(player);

            // ---- 1. the spawn loadout -----------------------------------------------------------
            failures += ZoneHotbar.SelfCheckSession(player);

            // ---- 2. the 5 key ------------------------------------------------------------------
            List<byte[]> drawGlasses = ZonePacketHandler.HandleZonePacketForTest(
                player, SelectSlot(ZoneHotbar.BinocularsLoadoutSlot));

            bool inHand = player.Outfit.Any(
                a => a.Slot == ZoneLoadout.FistsEquipmentSlot
                    && a.ItemDefinitionId == ZoneHotbar.BinocularsItemDefinitionId);

            failures += Expect(
                "pressing 5 (action Slot5 -> loadout slot 5) DRAWS the binoculars into equipment "
                    + "slot 7, the item's own ACTIVE_EQUIP_SLOT_ID",
                !ZoneHotbar.KotkHotbarFistsBinoculars
                    || (player.CurrentLoadoutSlot == ZoneHotbar.BinocularsLoadoutSlot
                        && inHand
                        && drawGlasses.Any(q => q[0] == 0x87 && q[1] == 0x04)),
                $"CurrentLoadoutSlot={player.CurrentLoadoutSlot}, hand="
                    + string.Join(", ", player.Outfit.Where(a => a.Slot == ZoneLoadout.FistsEquipmentSlot)
                        .Select(a => $"{a.ItemDefinitionId} \"{a.ModelName}\""))
                    + " - " + string.Join(", ", drawGlasses.Select(Describe)));

            // ---- 3. the 4 key ------------------------------------------------------------------
            List<byte[]> backToFists = ZonePacketHandler.HandleZonePacketForTest(
                player, SelectSlot(ZoneLoadout.FistsLoadoutSlot));

            failures += Expect(
                "pressing 4 (action Slot4 -> loadout slot 7) puts the FISTS back in the hand - the "
                    + "client's LoadoutSlots row 17^7 carries ITEM_ID 85 for exactly this",
                player.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                    && backToFists.Any(q => q[0] == 0x87 && q[1] == 0x04),
                $"CurrentLoadoutSlot={player.CurrentLoadoutSlot} - "
                    + string.Join(", ", backToFists.Select(Describe)));

            // ---- 4. the sprint, and the silence it must produce ---------------------------------
            const int sprintStanceBit = 0x0004;   // the client's State_Sprinting bit (SPRINTKEY)
            int before = ZoneStamina.EventsSent;
            int emitted = 0;

            for (int i = 0; i < 40; i++)
            {
                emitted += ZoneStamina.OnPositionUpdate(player, sprintStanceBit).Count;
            }

            failures += Expect(
                "forty SPRINTING position updates produce ZERO stamina ResourceEvents (USER "
                    + "RULING a) - the bar cannot fall, so the client never crosses "
                    + "LowStaminaPercent 15 and never plays the breathing",
                emitted == 0 && ZoneStamina.EventsSent == before,
                $"{emitted} packet(s) returned, EventsSent {before} -> {ZoneStamina.EventsSent}, "
                    + $"NoStamina2017={ZoneStamina.NoStamina2017}, "
                    + $"StaminaResourceEvents={ZoneStamina.StaminaResourceEvents}");

            failures += Expect(
                "...and the bar the client draws is still the full one SendSelf declared, because "
                    + "nothing on this client can move resource 6 on its own (Resources.txt: "
                    + "BURN_PER_MSEC 0, REGEN_PER_MS 0)",
                ZoneStamina.SendSelfKeepsStaminaRow
                    && ZoneSendSelf.DeclaredStamina >= ZoneStamina.Max,
                $"row kept={ZoneStamina.SendSelfKeepsStaminaRow}, declared="
                    + $"{ZoneSendSelf.DeclaredStamina}, client MAX_VALUE={ZoneStamina.Max}");
        }
        finally
        {
            PlayerRegistry.Remove(player.Remote);
        }

        return failures;
    }

    private static int Expect(string what, bool ok, string detail)
    {
        Console.WriteLine(
            ok
                ? $"[SELFTEST-INV] ✅ {what}\n                       {detail}"
                : $"[SELFTEST-INV] ⚠️ {what}\n                       {detail}");

        return ok ? 0 : 1;
    }

    private static string Describe(byte[] packet)
    {
        string name = packet switch
        {
            [0x11, 0x02, 0x00, ..] => "ItemAdd",
            [0x11, 0x03, 0x00, ..] => "ItemUpdate",
            [0x11, 0x04, 0x00, ..] => "ItemDelete",
            [0x87, 0x04, ..] => "SetLoadoutSlots",
            [0x95, 0x02, ..] => "SetCharacterEquipmentSlot",
            [0x95, 0x01, ..] => "SetCharacterEquipment",
            [0xc9, 0x02, 0x00, ..] => "InitEquippedContainers",
            [0xc9, 0x03, 0x00, ..] => "Container.Error",
            [0xc9, 0x06, 0x00, ..] => "UpdateEquippedContainer",
            [0xf1, 0x01, 0x00, ..] => "BeginCharacterAccess",
            [0xf9, 0x01, ..] => "ProximateItems.List",
            [0x8e, 0x00, ..] => "ResourceEvent",
            [0xd0, 0x02, ..] => "InteractionStart",
            [0x1c, 0x02, ..] => "AddNonRewardItem",
            [0x0f, 0x4a, ..] => "DroppedItemNotification",
            [0x0f, 0x43, ..] => "PlayWorldCompositeEffect",
            _ => $"0x{packet[0]:x2}",
        };

        return $"{name} {packet.Length} B";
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
