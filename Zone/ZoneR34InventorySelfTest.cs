using System.Net;
using LoginServer.Data;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 34 (r34-inventory) — the four things the 18:55 click test showed, each asserted on the
/// packets, not on the source.</b>
///
/// <para>
/// Every check here guards a defect whose failure mode is <b>silence</b>: the server does the right
/// thing to its own state and never tells the client, so nothing logs, nothing throws, and the
/// player simply cannot do the thing. That is exactly the class of bug round 33 found in the DROP
/// path (<c>ZoneLoot.CapturedDropChain</c>) and exactly why these run.
/// </para>
///
/// <list type="number">
/// <item><b>Take a worn item off</b> — <c>ZoneInventoryActions.ReferenceUnequipDrag</c>. The
///   unequip must end with <c>a1 05</c> + <c>95 03 UnsetCharacterEquipmentSlot</c>, and the
///   attachment must be gone from <c>session.Outfit</c>.</item>
/// <item><b>Shred</b> — <c>ZoneItemUse.ReferenceShred</c>. An item that can never be shredded is
///   refused IMMEDIATELY, not after the client's 1,000/3,000 ms salvage bar; a shreddable one
///   still puts nothing on the wire while that bar runs and then sends the reference implementation's chain.</item>
/// <item><b>Drop, then pick it up again</b> — <c>ZoneLoot.DroppedItemRePickup</c>. The dropped
///   entity's <c>d7</c> must be followed by <c>eb 04 ClientNpcComponent</c> and
///   <c>eb 04 ClientInteractComponent</c> (the reference's own order at
///   <c>refsessions/20260821-193623</c> 19:38:28.393), and the pickup that follows must actually
///   grant the item.</item>
/// <item><b>The military backpack's model</b> — <c>ZoneSkinGating.BackpackModelByDef</c>. A
///   wardrobe pick whose mesh differs from the looted item's own mesh must NOT be transferred.
///   </item>
/// </list>
/// </summary>
internal static class ZoneR34InventorySelfTest
{
    private static int _checks;
    private static int _failures;

    internal static void Run()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 34: unequip / shred / drop-and-re-pickup / backpack model -----");

        UnequipTakesTheAttachmentOff();
        ShredRefusesBeforeTheBar();
        DroppedItemIsInteractableAgain();
        SkinDoesNotChangeTheModel();

        Console.WriteLine(
            _failures == 0
                ? $"[R34] {_checks} check(s), all OK"
                : $"[R34] ⚠️ {_failures} of {_checks} check(s) FAILED");
    }

    private static void Check(bool ok, string what, string detail)
    {
        _checks++;

        if (!ok)
        {
            _failures++;
        }

        Console.WriteLine($"  {(ok ? "✓" : "✗")} {what} — {detail}");
    }

    // =============================================================================================
    //  1. "CAN'T DRAG OFF CLOTHES" — the unequip's missing 95 03.
    // =============================================================================================

    /// <summary>
    /// Right-click → REMOVE (option 12) on a worn helmet. The item has to land in the bag AND the
    /// attachment has to come off the character — and that second half is a packet, not a field.
    /// </summary>
    private static void UnequipTakesTheAttachmentOff()
    {
        ZoneSession session = FakeSession(34_342, 0x00c0ffee00000341UL, "r34unequip");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        ZoneInventory.InitializeContainers(session);

        // 2170 Red Motorcycle Helmet: ground loot, use-option group 56 (63/4/60/59/61/12/88), so
        // the client really does offer REMOVE on it.
        const uint Helmet = 2170;

        // THE BAG HAS TO BE BIG ENOUGH, AND THAT IS ITS OWN FINDING. Every KOTK wearable is
        // bulkier than the starter carrier: helmet 2170/2172/2827 = BULK 250, vest 2271 = 500,
        // military pack 2121 = 500 (ServerItemDefinitions_2017.json and the 2016 sheet agree), and
        // the KOTK carrier 3156 / container definition 117 is 200 (ZoneInventory.KotkCarryMaxBulk,
        // the reference implementation's c9 02 field `c8000000`). So with the starter bag alone NOTHING that is
        // worn can ever be taken off — TryUnequip answers NO SPACE and leaves it equipped, which
        // is the reference's NoSpaceNotification behaviour and is deliberate. Find a backpack
        // first, exactly as the 18:55 player did (2121 -> container definition 28, 2000 bulk).
        if (!ZoneInventory.TryGrant(session, 2121, 1, out _))
        {
            Check(false, "the unequip probe could arm itself", "TryGrant(2121) refused");
            return;
        }

        Check(
            ZoneInventory.ContainerMaxBulkFor(session) >= 250,
            "a worn item can only come off into a bag big enough to hold it",
            $"carrying container is now {ZoneInventory.ContainerMaxBulkFor(session)} bulk after "
                + "the military backpack; the STARTER carrier is 200 against a helmet's 250 and a "
                + "vest's 500, so with the starter bag alone nothing worn can be removed — it is "
                + "dropped or shredded instead. Capture-backed (the reference's c9 02 maxBulk = 200), stated "
                + "here so it is never mistaken for the missing 95 03 below");

        if (!ZoneInventory.TryGrant(session, Helmet, 1, out _))
        {
            Check(false, "the unequip probe could arm itself", "TryGrant(2170) refused");
            return;
        }

        InventoryItem? helmet =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == Helmet);

        if (helmet is null)
        {
            Check(false, "the unequip probe could arm itself", "no helmet after the grant");
            return;
        }

        // TryGrant auto-equips a wearable, which is the state the player is in when they right-
        // click it. Assert that first, or the rest proves nothing.
        bool worn = session.Loadout.Any(p => p.Value.Guid == helmet.Guid)
            && session.Outfit.Any(a => a.ItemDefinitionId == Helmet);

        if (!worn)
        {
            Check(false, "the unequip probe could arm itself", "the helmet was not auto-equipped");
            return;
        }

        List<byte[]> burst = RequestUseItem(session, helmet.Guid, 12);

        int At(byte a, byte b) => burst.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

        int itemDelete = At(0x11, 0x04);
        int itemAdd = At(0x11, 0x02);
        int loadout = At(0x87, 0x04);
        int manager = At(0xa1, 0x05);
        int unset = At(0x95, 0x03);

        Check(
            unset >= 0,
            "REMOVE (option 12) on a worn helmet sends 95 03 UnsetCharacterEquipmentSlot",
            unset >= 0
                ? $"packet #{unset} of {burst.Count} is 95 03 — WITHOUT THIS the client goes on "
                    + "wearing the item the server has already put in the bag, which is the "
                    + "user's \"can't drag off clothes\""
                : $"NO 95 03 in {burst.Count} packet(s): "
                    + string.Join(" ", burst.Select(p => $"{p[0]:x2}{p[1]:x2}")));

        Check(
            itemDelete >= 0 && itemAdd >= 0 && loadout >= 0 && manager >= 0 && unset >= 0
                && loadout < manager && manager < unset,
            "and in the reference's unequip order: ... 87 04 -> a1 05 -> 95 03",
            $"ItemDelete #{itemDelete}, ItemAdd #{itemAdd}, SetLoadoutSlots #{loadout}, "
                + $"AbilityManager #{manager}, UnsetEquipmentSlot #{unset} of {burst.Count} "
                + "(weapons-items-report.md §4: \"At an UNEQUIP/drop the order is SetLoadoutSlots "
                + "-> a105 -> UnsetEquipmentSlot(9503)\")");

        Check(
            !session.Outfit.Any(a => a.ItemDefinitionId == Helmet)
                && session.Inventory.Any(i => i.Guid == helmet.Guid),
            "the helmet is off the body and in the bag",
            $"{session.Outfit.Count} attachment(s) left, {session.Inventory.Count} bag item(s), "
                + $"loadout {session.Loadout.Count}");
    }

    // =============================================================================================
    //  2. "CAN'T SHRED" — the refusal now beats the bar.
    // =============================================================================================

    private static void ShredRefusesBeforeTheBar()
    {
        ZoneSession session = FakeSession(34_343, 0x00c0ffee00000342UL, "r34shred");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        ZoneInventory.InitializeContainers(session);

        // The carrying container itself — one of the three things TryRemove refuses. Before this
        // round the player watched a full salvage bar and THEN got the refusal.
        ulong carrier = 0;

        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (slot == ZoneInventory.ContainerLoadoutSlotFor(session))
            {
                carrier = equipped.Guid;
            }
        }

        if (carrier == 0)
        {
            Check(false, "the shred probe could arm itself", "no carrying container in the loadout");
            return;
        }

        List<byte[]> refusal = RequestUseItem(session, carrier, 6);

        Check(
            refusal.Count > 0 && !ZoneItemUse.IsShredding(session),
            "shredding the bag everything is in is refused AT ONCE, not after the salvage bar",
            $"{refusal.Count} packet(s) back and IsShredding={ZoneItemUse.IsShredding(session)} "
                + "(option 6 carries BUSY_MSEC 1000, option 63 carries 3000 — a refusal that "
                + "arrives after those reads as a dead menu)");

        // ...and a real one still runs the reference implementation's silent bar and then the reference's chain.
        const uint Helmet = 2170;

        if (!ZoneInventory.TryGrant(session, Helmet, 1, out _))
        {
            Check(false, "the shred probe could arm its second half", "TryGrant(2170) refused");
            return;
        }

        InventoryItem? helmet =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == Helmet);

        if (helmet is null)
        {
            Check(false, "the shred probe could arm its second half", "no helmet after the grant");
            return;
        }

        List<byte[]> silence = RequestUseItem(session, helmet.Guid, 6);

        // ROUND 37 — the request now opens the d0 02 cast bar (duration = BUSY_MSEC 1,000) and is
        // otherwise silent until the pump completes. Rounds 33-36 expected 0 packets here; the
        // reference implementation capture shows a CharacterState.InteractionStart at +39 ms carrying the busy
        // duration (the same packet the reference's bandage sends) — that IS the centre-screen bar. See
        // ZoneItemUse.ShredShowsCastBar.
        bool castBarOnly =
            ZoneItemUse.ShredShowsCastBar
                ? silence.Count == 1
                    && silence[0] is [0xd0, 0x02, ..] && silence[0].Length == 67
                    && BitConverter.ToUInt32(silence[0], 10) == 1000
                : silence.Count == 0;

        Check(
            castBarOnly && ZoneItemUse.IsShredding(session),
            "a shreddable item opens with the d0 02 cast bar (duration 1,000) and nothing else "
                + "while the client's own bar runs (ShredShowsCastBar)",
            $"{silence.Count} packet(s), IsShredding={ZoneItemUse.IsShredding(session)} "
                + "(the reference's shred answered at +39 ms with the cast bar, then the chain at +1,032 ms, "
                + "packets_1119_53544.log L6679->L6955)");

        List<byte[]> chain = ZoneItemUse.CompleteShredNow(session);

        int At(byte a, byte b) => chain.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

        Check(
            At(0x11, 0x04) >= 0 && At(0xa1, 0x05) >= 0 && At(0x95, 0x03) >= 0
                && At(0x09, 0x1d) >= 0
                && !session.Outfit.Any(a => a.ItemDefinitionId == Helmet)
                && session.Inventory.Any(i => i.ItemDefinitionId == 3499 && i.Count == 2),
            "...and the completed shred takes the attachment off and grants two Armor Scrap",
            $"{chain.Count} packet(s): ItemDelete #{At(0x11, 0x04)}, AbilityManager "
                + $"#{At(0xa1, 0x05)}, UnsetEquipmentSlot #{At(0x95, 0x03)}, PlayDialogEffect "
                + $"#{At(0x09, 0x1d)}; "
                + $"{session.Inventory.Where(i => i.ItemDefinitionId == 3499).Sum(i => i.Count)} "
                + "Armor Scrap in the bag");
    }

    // =============================================================================================
    //  3. "I DROPPED IT AND COULDN'T PICK IT UP AGAIN" — the two eb 04 components.
    // =============================================================================================

    private static void DroppedItemIsInteractableAgain()
    {
        ZoneSession session = FakeSession(34_344, 0x00c0ffee00000343UL, "r34drop");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        session.HasPlayerPosition = true;

        ZoneInventory.InitializeContainers(session);

        // 2271 Laminated Tactical Body Armor — the exact item the 18:55 player dropped and could
        // not pick up again (server.log L5890-5894, world entity 0xafffffffffffffff).
        const uint Armour = 2271;

        if (!ZoneInventory.TryGrant(session, Armour, 1, out _))
        {
            Check(false, "the drop/re-pickup probe could arm itself", "TryGrant(2271) refused");
            return;
        }

        InventoryItem? armour =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.ItemDefinitionId == Armour);

        if (armour is null)
        {
            Check(false, "the drop/re-pickup probe could arm itself", "no armour after the grant");
            return;
        }

        List<byte[]> burst = ZoneLoot.Drop(session, armour.Guid, 1);

        int lightweight = burst.FindIndex(p => p.Length >= 1 && p[0] == 0xd7);

        List<int> components = [];

        for (int i = 0; i < burst.Count; i++)
        {
            if (burst[i].Length >= 2 && burst[i][0] == 0xeb && burst[i][1] == 0x04)
            {
                components.Add(i);
            }
        }

        string Names(int index) =>
            System.Text.Encoding.ASCII.GetString(burst[index]);

        Check(
            components.Count == 2 && lightweight >= 0 && components[0] > lightweight,
            "the dropped item's d7 is followed by BOTH Replication.CreateComponent packets",
            components.Count == 2
                ? $"d7 #{lightweight}, eb 04 #{components[0]} ({burst[components[0]].Length} B) "
                    + $"and #{components[1]} ({burst[components[1]].Length} B) of {burst.Count} — "
                    + "the reference's own order at refsessions/20260821-193623 19:38:28.393"
                : $"{components.Count} eb 04 packet(s) in {burst.Count}: the "
                    + "ClientInteractComponent IS the [F] prompt, so without it the item is "
                    + "visible and unlootable — exactly the 18:55 report");

        Check(
            components.Count == 2
                && Names(components[0]).Contains("ClientNpcComponent")
                && Names(components[1]).Contains("ClientInteractComponent"),
            "...ClientNpcComponent first, ClientInteractComponent second",
            components.Count == 2
                ? "both names present in the reference's order"
                : "not both components were sent");

        // And the entity really is takeable: the same guid, through the same handler the F key
        // and the proximity panel both reach.
        WorldEntity? dropped = null;

        foreach (WorldEntity entity in ZoneWorldObjects.Near(
            session.PlayerX, session.PlayerZ, 5f))
        {
            if (entity.ItemDefinitionId == Armour)
            {
                dropped = entity;
            }
        }

        int back = dropped is null
            ? 0
            : ZoneLoot.Pickup(session, dropped, "r34 selftest").Count;

        Check(
            dropped is not null && back > 0
                && ZoneInventory.AllItems(session).Any(i => i.ItemDefinitionId == Armour),
            "and picking the dropped entity up again gives the item back",
            dropped is null
                ? "the drop left no world entity within 5 m"
                : $"world entity 0x{dropped.CharacterId:x16} -> {back} packet(s), "
                    + $"{ZoneInventory.AllItems(session).Count(i => i.ItemDefinitionId == Armour)} "
                    + "copy of item 2271 carried");
    }

    // =============================================================================================
    //  4. "THE MILITARY BACKPACK GAVE ME THE SMALLER INCORRECT ONE".
    // =============================================================================================

    private static void SkinDoesNotChangeTheModel()
    {
        ZoneSession session = FakeSession(34_345, 0x00c0ffee00000344UL, "r34pack");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;

        // The 18:55 player's own pick: 2051 Camouflage Backpack, whose mesh is the small Mansport
        // rucksack, held back for equipment slot 10 (skin slot 6, the BACK).
        const uint Pick = 2051;
        const uint Military = 2121;
        const uint BackEquipmentSlot = 10;

        uint skinSlot = ZoneSkinGating.SkinSlotOfEquipmentSlot(BackEquipmentSlot);
        session.ApparelSkins[skinSlot] = Pick;

        string baseMesh = ZoneWardrobe.MeshOf(Military, "r34 selftest", log: false);
        string pickMesh = ZoneWardrobe.MeshOf(Pick, "r34 selftest", log: false);

        Check(
            baseMesh.Length > 0 && pickMesh.Length > 0
                && !string.Equals(baseMesh, pickMesh, StringComparison.OrdinalIgnoreCase),
            "the click test's own pair really are two different meshes",
            $"looted 2121 = \"{baseMesh}\", pick 2051 = \"{pickMesh}\" — the client attached the "
                + "SECOND one at 18:58:52 (AttachmentProcessor.log, Slot=10) and there is no "
                + "Backpack_Military line anywhere in that log");

        EquipmentAttachment? transfer = ZoneSkinGating.Reskin(
            session, BackEquipmentSlot, Military, baseMesh);

        Check(
            transfer is null,
            "a pick with a DIFFERENT mesh is not transferred onto a looted item",
            transfer is null
                ? "declined — the military backpack keeps its own model, its own alias and its "
                    + "own appearance row (BackpackModelByDef)"
                : $"TRANSFERRED as \"{transfer.Value.ModelName}\" — the player would see the small bag");

        // ...and the transfer is not switched off wholesale: a pick that IS the same mesh (a
        // re-tint, which is what a KOTK skin actually is) still comes through.
        EquipmentAttachment? retint = ZoneSkinGating.Reskin(
            session, BackEquipmentSlot, Military, pickMesh);

        Check(
            retint is not null && retint.Value.ItemDefinitionId == Military,
            "but a SAME-mesh pick still re-tints the looted item",
            retint is null
                ? "declined — BackpackModelByDef is too wide, it has turned the skin system off"
                : $"transferred: definition {retint.Value.ItemDefinitionId} (the looted item), "
                    + $"appearance {retint.Value.AppearanceItemId} (the skin), mesh "
                    + $"\"{retint.Value.ModelName}\"");
    }

    /// <summary>
    /// Builds a real 47-byte <c>Items.RequestUseItem</c> (<c>ad 2b</c>) and drives it through the
    /// REAL dispatcher, so these checks prove the routing as well as the handler — the same
    /// argument as <c>ZonePacketHandler.HandleTunnelled</c>'s. Layout from
    /// <c>out\wave20260822-admin\weapons-items-report.md</c> §2b, confirmed on all eight of the reference's.
    /// </summary>
    private static List<byte[]> RequestUseItem(ZoneSession session, ulong itemGuid, uint option)
    {
        byte[] inner = new byte[47];

        inner[0] = 0xad;
        inner[1] = 0x2b;
        BitConverter.GetBytes(1u).CopyTo(inner, 2);                       // itemCount
        BitConverter.GetBytes(0u).CopyTo(inner, 6);                       // unknownDword1
        BitConverter.GetBytes(option).CopyTo(inner, 10);                  // itemUseOption
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 14);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 22);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 30);
        BitConverter.GetBytes(itemGuid).CopyTo(inner, 38);
        inner[46] = 0;                                                    // noParams

        return ZoneItemUse.Handle(session, inner);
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
