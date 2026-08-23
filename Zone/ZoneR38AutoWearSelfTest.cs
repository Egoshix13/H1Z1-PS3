using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 38 (r38-autowear) — "if I have no shirt or trousers on and I pick one up off the floor
/// I should automatically wear it", asserted on the packets.</b>
///
/// <para>
/// The 22:31 session (click-5 server.log L2131-2278) drops a bandana and a shirt and picks both
/// straight back up; both land in the bag (<c>granted ... slot=1 bulk=10</c>, <c>slot=2
/// bulk=50</c>) because <c>AutoEquipItemClasses</c> stopped at helmet / vest / pack / pouch. The
/// reference's <c>lootItem</c> equips ANY item with a free loadout slot (basefullcharacter.ts
/// 481-509), and the reference wire for a garment going on is <c>11 02 | 87 04 | a1 05 | 95 02</c>
/// (packets_1119_53544.log L426-440). These checks drive the REAL <see cref="ZoneLoot.Drop"/>,
/// <see cref="ZoneLoot.Pickup"/> and <see cref="ZoneInventory.TryGrant"/> against a world-entered
/// session wearing the starter outfit — the same objects the F key reaches.
/// </para>
/// </summary>
internal static class ZoneR38AutoWearSelfTest
{
    private static int _checks;
    private static int _failures;

    /// <summary>Trousers (ITEM_CLASS 25003 → loadout slot 14) and a shirt (25002 → slot 10): the
    /// two garments the reference implementation's dropped on the reference server (capture L5270, L5534).</summary>
    private const uint CapturedTrousers = 2109;
    private const uint CapturedShirt = 3529;

    /// <summary>The 22:31 player's own shirt — dropped out of slot 10 and picked straight back
    /// up into the bag (click-5 server.log L2157-2276). ITEM_CLASS 25002, empty 2017 MODEL_NAME,
    /// 2016 mesh <c>Survivor&lt;gender&gt;_Chest_Shirt_TintTshirt.adr</c>.</summary>
    private const uint TheirShirt = 2071;

    internal static void Run()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 38: a garment picked up into an EMPTY slot is worn -------------");

        SwitchDefaultsOn();
        TheApparelClassesResolveToBodySlots();
        WardrobeChangeRefreshesProjectedLoadout();
        OccupiedSlotStillBags();
        DroppedTrousersPickedUpAreWornAgain();
        AShirtGrantedIntoAnEmptyChestSlotIsWorn();
        HelmetChainIsUntouched();

        Console.WriteLine(
            _failures == 0
                ? $"[R38] {_checks} check(s), all OK"
                : $"[R38] ⚠️ {_failures} of {_checks} check(s) FAILED");
    }

    // =============================================================================================
    //  0. THE SWITCH AND THE TABLE
    // =============================================================================================

    private static void SwitchDefaultsOn()
    {
        Check(
            ZoneInventory.AutoWearPickedUpClothing,
            "AutoWearPickedUpClothing defaults to the FIXED behaviour (ON)",
            $"= {ZoneInventory.AutoWearPickedUpClothing}");
    }

    private static void TheApparelClassesResolveToBodySlots()
    {
        // Every apparel class must have a loadout-3 row (or the garment could never be worn) and
        // none of them may be a class the helmet / vest / pack path already owns.
        (uint Definition, uint Slot, uint Equipment)[] expected =
        [
            (CapturedShirt, 10, 3),      // 25002 chest
            (CapturedTrousers, 14, 4),   // 25003 legs
            (2324, 16, 2),          // 25008 hands — the reference's shredded gloves
            (2323, 28, 28),         // 25040 face — the reference's shredded face wrap
            (2247, 29, 29),         // 25045 eyewear — the 22:31 player's glasses
        ];

        int wrong = 0;
        var detail = new List<string>();

        foreach ((uint definition, uint slot, uint equipment) in expected)
        {
            uint resolvedSlot = ZoneInventory.LoadoutSlotForPublic(definition);
            uint resolvedEquipment = ZoneInventory.RenderEquipmentSlotFor(definition, resolvedSlot);
            bool ok = ZoneInventory.IsApparel(definition)
                && resolvedSlot == slot && resolvedEquipment == equipment;

            if (!ok)
            {
                wrong++;
            }

            detail.Add(
                $"{definition}: apparel={ZoneInventory.IsApparel(definition)} loadout {resolvedSlot} "
                    + $"equipment {resolvedEquipment}{(ok ? string.Empty : " ✗")}");
        }

        Check(
            wrong == 0,
            "every apparel class resolves to its loadout-3 slot and its body equipment slot",
            string.Join("; ", detail));

        Check(
            !ZoneInventory.IsApparel(2827) && !ZoneInventory.IsApparel(2271)
                && !ZoneInventory.IsApparel(2124) && !ZoneInventory.IsApparel(1529)
                && !ZoneInventory.IsApparel(68),
            "and a helmet, a vest, a pack, the pouch and a rifle are NOT apparel",
            "2827 / 2271 / 2124 / 1529 / 68 all answer false — their paths are unchanged");
    }

    // =============================================================================================
    //  1. A WARDROBE PICK AFTER SEEDING UPDATES THE PHYSICAL PROJECTED ITEM
    // =============================================================================================

    private static void WardrobeChangeRefreshesProjectedLoadout()
    {
        const uint selectedShirt = 2889; // Twin Galaxies Hoodie, ITEM_CLASS 25002 -> slot 10.
        ZoneSession session = ArmedSession(38_241, 0x00c0ffee00000380UL, "r38wardrobe");

        (uint slot, InventoryItem? before) = WornApparel(session, 25002);
        if (before is null)
        {
            Check(false, "the wardrobe-sync probe could arm itself",
                "the starter outfit wears no ITEM_CLASS 25002 (chest) row");
            return;
        }

        ulong originalGuid = before.Guid;
        string model = ZoneWardrobe.MeshOf(selectedShirt, "r38 wardrobe sync", log: false);
        int outfitIndex = session.Outfit.FindIndex(static a => a.Slot == 3);

        if (outfitIndex < 0 || model.Length == 0)
        {
            Check(false, "the selected shirt resolves on the outfit",
                $"outfit index {outfitIndex}, model \"{model}\"");
            return;
        }

        session.Outfit[outfitIndex] = new EquipmentAttachment(
            3,
            selectedShirt,
            selectedShirt,
            model,
            GameData.TextureAliasOf(selectedShirt));

        // This is the call every later SetLoadoutSlots makes. It must no longer be a no-op merely
        // because the menu seeded the starter loadout before the wardrobe click.
        ZoneInventory.EnsureStarterLoadout(session);

        bool synchronised = session.Loadout.TryGetValue(slot, out InventoryItem? selected)
            && selected.ItemDefinitionId == selectedShirt
            && selected.Guid == originalGuid
            && selected.Projected;

        Check(
            synchronised,
            "a wardrobe pick made after starter seeding updates the inventory's projected item",
            $"slot {slot}: {before.ItemDefinitionId}->{selected?.ItemDefinitionId ?? 0}, guid "
                + $"0x{selected?.Guid ?? 0:x16} (expected 0x{originalGuid:x16}), "
                + $"projected={selected?.Projected}");

        if (!synchronised || selected is null)
        {
            return;
        }

        _ = ZoneLoot.Drop(session, selected.Guid, 1);
        WorldEntity? dropped = ZoneWorldObjects.Near(session.PlayerX, session.PlayerZ, 5f)
            .LastOrDefault(static entity => entity.ItemDefinitionId == selectedShirt);

        bool droppedExact = dropped?.ItemDefinitionId == selectedShirt;
        if (dropped is not null)
        {
            _ = ZoneLoot.Pickup(session, dropped, "r38 wardrobe sync");
        }

        bool rewornExact = session.Loadout.TryGetValue(slot, out InventoryItem? reworn)
            && reworn.ItemDefinitionId == selectedShirt
            && session.Outfit.Any(a => a.Slot == 3 && a.ItemDefinitionId == selectedShirt);

        Check(
            droppedExact && rewornExact,
            "dropping and re-picking that projected garment preserves the selected definition",
            $"ground {dropped?.ItemDefinitionId ?? 0}, loadout {reworn?.ItemDefinitionId ?? 0}, "
                + $"outfit chest {session.Outfit.FirstOrDefault(a => a.Slot == 3).ItemDefinitionId}");
    }

    // =============================================================================================
    //  2. OCCUPIED SLOT -> BAG (the starter outfit already wears trousers)
    // =============================================================================================

    private static void OccupiedSlotStillBags()
    {
        ZoneSession session = ArmedSession(38_242, 0x00c0ffee00000381UL, "r38occupied");

        (uint slot, InventoryItem? worn) = WornApparel(session, 25003);

        if (worn is null)
        {
            Check(false, "the occupied-slot probe could arm itself",
                "the starter outfit wears no ITEM_CLASS 25003 (legs) row");
            return;
        }

        ulong wornGuid = worn.Guid;

        bool granted = ZoneInventory.TryGrant(session, CapturedTrousers, 1, out List<byte[]> packets);

        bool inBag = session.Inventory.Any(i => i.ItemDefinitionId == CapturedTrousers);
        bool slotUnchanged = session.Loadout.TryGetValue(slot, out InventoryItem? still)
            && still.Guid == wornGuid;

        Check(
            granted && inBag && slotUnchanged,
            $"a second pair of trousers ({CapturedTrousers}) while slot {slot} is worn goes to the BAG",
            $"granted={granted}, in the bag={inBag}, slot {slot} still holds "
                + $"{still?.ItemDefinitionId ?? 0} guid 0x{still?.Guid ?? 0:x16} "
                + $"({(worn.Projected ? "the wardrobe outfit" : "a real item")}) — "
                + "the occupancy test runs before the wear, as it always has for helmets");

        Check(
            At(packets, 0x87, 0x04) < 0 && At(packets, 0x95, 0x02) < 0 && At(packets, 0xc9, 0x06) >= 0,
            "...and the wire is the CONTAINER fork: no 87 04, no 95 02, a c9 06 grid update",
            Names(packets));
    }

    // =============================================================================================
    //  2. DROP THE WORN TROUSERS, PICK THEM UP OFF THE FLOOR -> WORN AGAIN
    // =============================================================================================

    private static void DroppedTrousersPickedUpAreWornAgain()
    {
        ZoneSession session = ArmedSession(38_243, 0x00c0ffee00000382UL, "r38trousers");

        (uint slot, InventoryItem? worn) = WornApparel(session, 25003);

        if (worn is null)
        {
            Check(false, "the drop/re-wear probe could arm itself",
                "the starter outfit wears no ITEM_CLASS 25003 (legs) row");
            return;
        }

        uint definition = worn.ItemDefinitionId;
        uint equipmentSlot = ZoneInventory.RenderEquipmentSlotFor(definition, slot);

        _ = ZoneLoot.Drop(session, worn.Guid, 1);

        Check(
            !session.Loadout.ContainsKey(slot)
                && !session.Outfit.Any(a => a.ItemDefinitionId == definition),
            $"the drop empties loadout slot {slot} and takes {definition} off the body",
            $"loadout {session.Loadout.Count} occupant(s), outfit {session.Outfit.Count} "
                + "attachment(s) — the 22:31 player's L2131 state");

        WorldEntity? dropped = null;

        foreach (WorldEntity entity in ZoneWorldObjects.Near(session.PlayerX, session.PlayerZ, 5f))
        {
            if (entity.ItemDefinitionId == definition)
            {
                dropped = entity;
            }
        }

        if (dropped is null)
        {
            Check(false, "the drop left a folded garment within reach", "no world entity within 5 m");
            return;
        }

        // Through FollowLoadout, because that send-chokepoint hook is what places the a1 05 behind
        // the 87 04 on the wire — the handler itself does not (and must not, or it doubles).
        List<byte[]> burst = ZoneAbilities.FollowLoadout(
            session, ZoneLoot.Pickup(session, dropped, "r38 selftest"));

        bool wornAgain = session.Loadout.TryGetValue(slot, out InventoryItem? back)
            && back.ItemDefinitionId == definition && !back.Projected;
        bool notInBag = !session.Inventory.Any(i => i.ItemDefinitionId == definition);
        int attached = session.Outfit.FindIndex(a => a.ItemDefinitionId == definition);
        uint attachedSlot = attached >= 0 ? session.Outfit[attached].Slot : 0;
        string attachedModel = attached >= 0 ? session.Outfit[attached].ModelName : "none";

        Check(
            wornAgain && notInBag && attached >= 0 && attachedSlot == equipmentSlot,
            $"picking the folded garment up puts {definition} BACK ON THE BODY, not in the bag",
            $"loadout slot {slot} = {back?.ItemDefinitionId ?? 0} guid 0x{back?.Guid ?? 0:x16}, "
                + $"bag copies {session.Inventory.Count(i => i.ItemDefinitionId == definition)}, "
                + $"attachment on equipment slot {attachedSlot} (\"{attachedModel}\")");

        int reward = At(burst, 0x1c, 0x02);
        int delete = At(burst, 0x11, 0x04);
        int containers = At(burst, 0xc9, 0x02);
        int add = At(burst, 0x11, 0x02);
        int loadout = At(burst, 0x87, 0x04);
        int manager = At(burst, 0xa1, 0x05);
        int dress = At(burst, 0x95, 0x02);

        int managers = burst.Count(p => p.Length >= 2 && p[0] == 0xa1 && p[1] == 0x05);

        Check(
            reward >= 0 && delete >= 0 && add >= 0 && loadout >= 0 && manager >= 0 && dress >= 0
                && reward < delete && delete < add && add < loadout && loadout < manager
                && manager < dress && managers == 1,
            "on the wire, in the reference order: 1c 02 reward -> 11 04 -> 11 02 -> 87 04 -> a1 05 -> 95 02, ONE a1 05",
            $"reward #{reward}, ItemDelete #{delete}, InitEquippedContainers #{containers}, "
                + $"ItemAdd #{add}, SetLoadoutSlots #{loadout}, AbilityManager #{manager} "
                + $"({managers} in the burst), SetCharacterEquipmentSlot #{dress} of {burst.Count} "
                + "— the reference's L426-440 per-slot run (11 02 | 87 04 | a1 05 | 95 02) with the loadout "
                + "fork's reward placement (refsessions 19:37:48.929: 1c 02 before 11 04); the "
                + "a1 05 is FollowLoadout's, not the handler's");

        Check(
            containers >= 0 && containers > delete && containers < add,
            "the garment is a container (ITEM_TYPE 43, PARAM1 29) so the list is restated before the add",
            $"c9 02 #{containers} between 11 04 #{delete} and 11 02 #{add} — the TS-1087 backpack "
                + "shape 11 04 | c9 02 | 11 02 | 87 04 | 95 02");

        ulong addGuid = add >= 0 && burst[add].Length >= 31 ? BitConverter.ToUInt64(burst[add], 23) : 0;
        uint addDefinition = add >= 0 && burst[add].Length >= 19 ? BitConverter.ToUInt32(burst[add], 15) : 0;
        ulong dressGuid = dress >= 0 && burst[dress].Length >= 30 ? BitConverter.ToUInt64(burst[dress], 22) : 0;
        uint dressSlot = dress >= 0 && burst[dress].Length >= 18 ? BitConverter.ToUInt32(burst[dress], 14) : 0;

        Check(
            back is not null && addGuid == back.Guid && addDefinition == definition
                && dressGuid == back.Guid && dressSlot == equipmentSlot,
            "the 11 02 and the 95 02 name the SAME new guid, and the 95 02 dresses the body slot",
            $"ItemAdd def {addDefinition} guid 0x{addGuid:x16}; SetCharacterEquipmentSlot slot "
                + $"{dressSlot} guid 0x{dressGuid:x16}; loadout guid 0x{back?.Guid ?? 0:x16} — the reference's "
                + "L419 -> L425: the 95 02 guid equals the guid of the 11 02 that preceded it");

        // And now the slot is occupied by a REAL item: a further pair goes to the bag.
        bool again = ZoneInventory.TryGrant(session, CapturedTrousers, 1, out List<byte[]> second);

        Check(
            again && session.Inventory.Any(i => i.ItemDefinitionId == CapturedTrousers)
                && session.Loadout.TryGetValue(slot, out InventoryItem? kept)
                && kept.ItemDefinitionId == definition && At(second, 0x87, 0x04) < 0,
            $"a further pair ({CapturedTrousers}) now that slot {slot} is worn for real goes to the bag",
            $"granted={again}, slot {slot} keeps {definition}, {Names(second)}");
    }

    // =============================================================================================
    //  3. A SHIRT INTO AN EMPTY CHEST SLOT (the grant path the console's /give reaches)
    // =============================================================================================

    private static void AShirtGrantedIntoAnEmptyChestSlotIsWorn()
    {
        ZoneSession session = ArmedSession(38_244, 0x00c0ffee00000383UL, "r38shirt");

        (uint slot, InventoryItem? worn) = WornApparel(session, 25002);

        if (worn is null)
        {
            Check(false, "the shirt probe could arm itself",
                "the starter outfit wears no ITEM_CLASS 25002 (chest) row");
            return;
        }

        _ = ZoneLoot.Drop(session, worn.Guid, 1);

        // The garment's mesh is NOT in the 2017 sheet (every KOTK garment's MODEL_NAME is empty
        // there); it has to come off the wardrobe's ladder or the shirt can never be worn.
        string mesh = ZoneWardrobe.MeshOf(TheirShirt, "r38 selftest", log: false);

        Check(
            GameData.ModelNameOf(TheirShirt).Length == 0 || mesh.Length > 0,
            $"the 22:31 player's shirt {TheirShirt} resolves a mesh through the wardrobe's ladder",
            $"sheet \"{GameData.ModelNameOf(TheirShirt)}\", ladder \"{mesh}\" — the 2017 "
                + "ClientItemDefinitions row has no MODEL_NAME, the 2016 definitions do");

        bool granted = ZoneInventory.TryGrant(session, TheirShirt, 1, out List<byte[]> handler);
        List<byte[]> packets = ZoneAbilities.FollowLoadout(session, handler);

        bool wornNow = session.Loadout.TryGetValue(slot, out InventoryItem? shirt)
            && shirt.ItemDefinitionId == TheirShirt;
        int attached = session.Outfit.FindIndex(a => a.ItemDefinitionId == TheirShirt);
        uint attachedSlot = attached >= 0 ? session.Outfit[attached].Slot : 0;
        string attachedModel = attached >= 0 ? session.Outfit[attached].ModelName : "none";

        Check(
            granted && wornNow && attached >= 0 && attachedSlot == 3
                && !session.Inventory.Any(i => i.ItemDefinitionId == TheirShirt),
            $"the shirt {TheirShirt} granted with the chest slot EMPTY is worn on equipment slot 3",
            $"granted={granted}, loadout slot {slot} = {shirt?.ItemDefinitionId ?? 0}, attachment "
                + $"slot {attachedSlot} \"{attachedModel}\"");

        int add = At(packets, 0x11, 0x02);
        int loadout = At(packets, 0x87, 0x04);
        int manager = At(packets, 0xa1, 0x05);
        int dress = At(packets, 0x95, 0x02);

        Check(
            add >= 0 && loadout > add && manager > loadout && dress > manager
                && packets.Count(p => p.Length >= 2 && p[0] == 0xa1 && p[1] == 0x05) == 1
                && handler.All(p => !(p.Length >= 2 && p[0] == 0xa1 && p[1] == 0x05)),
            "with the same wire chain: 11 02 -> 87 04 -> a1 05 -> 95 02 (the handler emits NO a1 05 of its own)",
            $"handler {Names(handler)}; wire {Names(packets)}");
    }

    // =============================================================================================
    //  4. THE HELMET CHAIN HAS NO a1 05 — byte-frozen since round 22
    // =============================================================================================

    private static void HelmetChainIsUntouched()
    {
        ZoneSession session = ArmedSession(38_245, 0x00c0ffee00000384UL, "r38helmet");

        // 2827 — the helmet the round-22 comment names (PASSIVE_EQUIP_SLOT_ID 1).
        bool granted = ZoneInventory.TryGrant(session, 2827, 1, out List<byte[]> packets);

        Check(
            granted && At(packets, 0x87, 0x04) >= 0 && At(packets, 0x95, 0x02) >= 0
                && At(packets, 0xa1, 0x05) < 0 && At(packets, 0xc9, 0x02) < 0,
            "a helmet still auto-equips through the round-22 handler chain, unchanged",
            $"granted={granted}, {Names(packets)} — 11 04 | 11 02 | 87 04 | 95 02, no container "
                + "restate (not a container item), no handler-side a1 05");
    }

    // =============================================================================================
    //  helpers
    // =============================================================================================

    /// <summary>A world-entered session wearing the starter outfit, with its carrier announced —
    /// the state the F key finds a player in.</summary>
    private static ZoneSession ArmedSession(int port, ulong characterId, string name)
    {
        ZoneSession session = FakeSession(port, characterId, name);
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        session.HasPlayerPosition = true;
        ZoneInventory.InitializeContainers(session);
        ZoneInventory.EnsureStarterLoadout(session);
        return session;
    }

    /// <summary>The loadout row of the given apparel ITEM_CLASS the starter outfit wears.</summary>
    private static (uint Slot, InventoryItem? Item) WornApparel(ZoneSession session, uint itemClass)
    {
        foreach ((uint slot, InventoryItem item) in session.Loadout.OrderBy(p => p.Key))
        {
            if (GameData.Item2017Column(item.ItemDefinitionId, "ITEM_CLASS") == itemClass)
            {
                return (slot, item);
            }
        }

        return (0, null);
    }

    private static int At(List<byte[]> packets, byte a, byte b) =>
        packets.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

    private static string Names(List<byte[]> packets) =>
        packets.Count == 0
            ? "no packets"
            : $"{packets.Count} packet(s): " + string.Join(
                " ",
                packets.Select(p => $"{p[0]:x2}{(p.Length > 1 ? $"{p[1]:x2}" : string.Empty)}"));

    private static void Check(bool ok, string what, string detail)
    {
        _checks++;

        if (!ok)
        {
            _failures++;
        }

        Console.WriteLine($"  {(ok ? "✓" : "✗")} {what} — {detail}");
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
        var session = new ZoneSession(soe, character);
        session.Match.Reset();
        return session;
    }
}
