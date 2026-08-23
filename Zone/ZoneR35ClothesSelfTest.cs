using System.Net;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-clothes) — "I cannot drop clothes or shred clothes", asserted on the packets.</b>
///
/// <para>
/// Round 34 answered this report with <c>NOT FIXABLE FROM THIS SIDE</c>: the worn KOTK cosmetics
/// were said to have no row in the client's <c>ItemIdUseOptionGroupId.txt</c>, so no context menu
/// could ever be drawn on them. That was wrong twice over, and both halves are asserted here.
/// </para>
///
/// <list type="number">
/// <item><b>The sheet.</b> The 44-row subset rounds 26-34 used agrees with the full 2,130-row
///   sheet everywhere it has a row — and is SHORT exactly where the clothes are. Every worn
///   definition this server seeds has a use-option group, and the group offers Drop, Shred or
///   both. <see cref="ClientUseOptionSheet"/>.</item>
/// <item><b>the reference implementation's wire.</b> Definitions 2109 (trousers), 2324 (gloves) and 2323 (face wrap)
///   — the three items he dropped and shredded in the admin capture — resolve to groups that
///   offer the option he actually clicked.</item>
/// <item><b>The handlers.</b> Right-click → Drop and right-click → Shred on a WORN cosmetic now
///   produce the reference implementation's chains instead of a refusal, and the attachment comes off the body.
///   <c>ZoneItemUse.ClothesDropShred</c>.</item>
/// <item><b>The row the client needs.</b> Every loadout occupant is declared again across the
///   world transfer, because the client rebuilds its flat item store there and the context menu's
///   third condition is a positive count for the row's definition.
///   <c>ZoneLoadout.RedeclareItemsOnWorldEntry</c>.</item>
/// <item><b>What is still refused.</b> The fists and the carrying container — the only two worn
///   things with no row in the sheet at all.</item>
/// </list>
/// </summary>
internal static class ZoneR35ClothesSelfTest
{
    private static int _checks;
    private static int _failures;

    /// <summary>The three definitions the user acted on in the reference implementation's capture, with the option
    /// id the reference's client sent and the capture line it is on.</summary>
    private static readonly (uint Definition, uint Option, string Where)[] CapturedClicks =
    [
        (2109, 4, "L5270 ad2b option 4 guid …03b4, ItemAdd L105 — ITEM_CLASS 25003, trousers"),
        (2324, 6, "L6679 ad2b option 6 guid …03b5, ItemAdd L109 — ITEM_CLASS 25008, gloves"),
        (2323, 6, "L7216 ad2b option 6 guid …03b7, ItemAdd L119 — ITEM_CLASS 25040, face wrap"),
    ];

    /// <summary>The cosmetics this server seeds or the wardrobe can pick, and whether the client's
    /// own sheet offers SalvageItem on them. 2253 / 2247 are group 63: drop, no shred.</summary>
    private static readonly (uint Definition, bool Shreddable, string What)[] WornRoster =
    [
        (2552, true, "shirt/apparel"),
        (2802, true, "scrubs shirt"),
        (2284, true, "apparel"),
        (3895, true, "backwards cap"),
        (3875, true, "warmup trousers"),
        (2445, true, "fingerless gloves"),
        (2261, true, "bandana"),
        (1529, true, "belt pouch"),
        (2889, true, "hoodie (group 65 = group 4 + HoodieUp/Down)"),
        (2088, true, "chest shirt"),
        (2177, true, "straight-leg jeans"),
        (2324, true, "fingerless gloves (the reference's shredded pair)"),
        (2253, false, "group 63 — drop and remove, no shred"),
        (2247, false, "biker glasses, group 63"),
    ];

    internal static void Run()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 35: the worn cosmetics are real items ------------------------");

        TheSheetIsCompleteAndAgreesWithTheSubset();
        CapturedThreeClicksResolve();
        TheWornRosterHasAMenu();
        DroppingWornTrousersSendsCapturedChain();
        ShreddingWornGlovesProducesCloth();
        TheFistsAndTheCarrierAreStillRefused();
        WorldEntryRedeclaresEveryOccupant();

        Console.WriteLine(
            _failures == 0
                ? $"[R35] {_checks} check(s), all OK"
                : $"[R35] ⚠️ {_failures} of {_checks} check(s) FAILED");
    }

    /// <summary>
    /// The <c>--selftest-render</c> half: a cosmetic that has been dropped is no longer in the
    /// <c>0x9501</c> the server would build for that character. A drop that leaves the outfit
    /// alone is the "took it off and I am still wearing it" failure, one layer down.
    /// </summary>
    internal static bool RenderChecks()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 35 (render): a dropped cosmetic leaves the dress -------------");

        ZoneSession session = FakeSession(35_745, 0x00c0ffee00000355UL, "r35render");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        ZoneInventory.InitializeContainers(session);
        ZoneLoadout.SetLoadoutSlotsBurst(session, worldEntry: true);

        (uint slot, InventoryItem? trousers) = ProjectedRow(session, 4);

        if (trousers is null)
        {
            Check(false, "the render probe could arm itself", "no projected row in the loadout offers DropItem");
            return _failures == 0;
        }

        uint definition = trousers.ItemDefinitionId;

        uint equipmentSlot = session.Outfit
            .Where(a => a.ItemDefinitionId == definition)
            .Select(a => a.Slot)
            .FirstOrDefault();

        byte[] before = ZoneCharacterEquipment.Build(session);
        _ = ZoneLoot.Drop(session, trousers.Guid, 1);
        byte[] after = ZoneCharacterEquipment.Build(session);

        Check(
            equipmentSlot != 0 && !session.Outfit.Any(a => a.ItemDefinitionId == definition),
            "the dropped cosmetic is off the ATTACHMENT list",
            $"definition {definition} was worn on equipment slot {equipmentSlot}, "
                + $"{session.Outfit.Count} attachment(s) left");

        Check(
            after.Length < before.Length,
            "and the SetCharacterEquipment the server would send is one slot shorter",
            $"0x9501 {before.Length} B -> {after.Length} B (loadout slot {slot} freed)");

        Check(
            !session.Loadout.ContainsKey(slot),
            "the loadout row is gone too, so 87 04 stops naming an item the client deleted",
            $"{session.Loadout.Count} occupant(s) left");

        Console.WriteLine(
            _failures == 0
                ? $"[R35] {_checks} render check(s), all OK"
                : $"[R35] ⚠️ {_failures} of {_checks} render check(s) FAILED");

        return _failures == 0;
    }

    // =============================================================================================
    //  1. THE SHEET
    // =============================================================================================

    private static void TheSheetIsCompleteAndAgreesWithTheSubset()
    {
        Check(
            ClientUseOptionSheet.ItemGroup.Count == 2130,
            "the whole ItemIdUseOptionGroupId.txt ships, not a subset",
            $"{ClientUseOptionSheet.ItemGroup.Count} item rows (sheet: 2,130), "
                + $"{ClientUseOptionSheet.GroupOptions.Count} groups (sheet: 55). The round-27 "
                + "census read 44 rows and reported every MISS as \"NO GROUP\"");

        int disagreements = 0;
        var first = string.Empty;

        foreach ((uint definition, uint[] subset) in ZoneItemUse.SubsetMenus())
        {
            uint[] sheet = ClientUseOptionSheet.MenuFor(definition);

            if (!subset.SequenceEqual(sheet))
            {
                disagreements++;
                first = first.Length > 0
                    ? first
                    : $"def {definition}: subset [{string.Join(",", subset)}] vs sheet "
                        + $"[{string.Join(",", sheet)}]";
            }
        }

        Check(
            disagreements == 0,
            "and every row of the old 44-row subset agrees with it exactly",
            disagreements == 0
                ? "44 of 44 identical — the subset was never WRONG, only short, which is why the "
                    + "misses were mistaken for the client's own answer"
                : $"{disagreements} disagreement(s), first: {first}");

        Check(
            ClientUseOptionSheet.MenuFor(85).Length == 0
                && ClientUseOptionSheet.MenuFor(3156).Length == 0,
            "the fists (85) and the carrier (3156) really do have no row",
            "both answer with an empty menu, and those two are the whole of what round 34's "
                + "sentence was true for");
    }

    // =============================================================================================
    //  2. the reference's THREE CLICKS
    // =============================================================================================

    private static void CapturedThreeClicksResolve()
    {
        foreach ((uint definition, uint option, string where) in CapturedClicks)
        {
            uint[] menu = ZoneItemUse.MenuFor(definition);

            Check(
                Array.IndexOf(menu, option) >= 0,
                $"the client's sheet offers option {option} on definition {definition} — the row "
                    + "the user actually clicked on the captured reference server",
                menu.Length == 0
                    ? $"NO MENU AT ALL, which would make the capture impossible. {where}"
                    : $"menu [{string.Join(",", menu)}]. {where}");
        }
    }

    private static void TheWornRosterHasAMenu()
    {
        int noMenu = 0;
        int noShred = 0;

        foreach ((uint definition, bool shreddable, string what) in WornRoster)
        {
            uint[] menu = ZoneItemUse.MenuFor(definition);

            if (menu.Length == 0)
            {
                noMenu++;
                Console.WriteLine($"    ⚠️ {definition} ({what}) has no menu");
                continue;
            }

            if (Array.IndexOf(menu, 4u) < 0)
            {
                noMenu++;
                Console.WriteLine($"    ⚠️ {definition} ({what}) has no DropItem row");
            }

            if ((Array.IndexOf(menu, 6u) >= 0) != shreddable)
            {
                noShred++;
                Console.WriteLine(
                    $"    ⚠️ {definition} ({what}) SalvageItem={Array.IndexOf(menu, 6u) >= 0}, expected "
                        + $"{shreddable}");
            }
        }

        Check(
            noMenu == 0,
            $"all {WornRoster.Length} worn definitions this server can seed offer DropItem (4)",
            "including every one of the five tiles the 19:53 player right-clicked and got nothing "
                + "from: 3895 cap, 2889 hoodie, 3875 trousers, 2445 gloves, 2261 bandana");

        Check(
            noShred == 0,
            "and SalvageItem (6) is offered on exactly the ones the sheet puts in groups 4 / 65",
            "2253 and 2247 are group 63 — drop and remove but no shred — which is the client's "
                + "own answer and is left alone");
    }

    // =============================================================================================
    //  3. THE HANDLERS
    // =============================================================================================

    private static void DroppingWornTrousersSendsCapturedChain()
    {
        ZoneSession session = FakeSession(35_742, 0x00c0ffee00000351UL, "r35drop");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        ZoneInventory.InitializeContainers(session);

        (uint slot, InventoryItem? trousers) = ProjectedRow(session, 4);

        if (trousers is null)
        {
            Check(false, "the drop probe could arm itself", "no projected row in the loadout offers DropItem");
            return;
        }

        List<byte[]> burst = RequestUseItem(session, trousers.Guid, 4);

        int At(byte a, byte b) => burst.FindIndex(p => p.Length >= 2 && p[0] == a && p[1] == b);

        int delete = At(0x11, 0x04);
        int loadout = At(0x87, 0x04);
        int manager = At(0xa1, 0x05);
        int unset = At(0x95, 0x03);
        int entity = burst.FindIndex(p => p.Length >= 1 && p[0] == 0xd7);

        Check(
            burst.Count > 0,
            $"DROP (option 4) on the WORN cosmetic {trousers.ItemDefinitionId} is no longer refused",
            burst.Count > 0
                ? $"{burst.Count} packet(s): "
                    + string.Join(" ", burst.Select(p => $"{p[0]:x2}{(p.Length > 1 ? $"{p[1]:x2}" : string.Empty)}"))
                : "ZERO packets — TryRemove still refuses the Projected row "
                    + "(ZoneItemUse.ClothesDropShred)");

        Check(
            delete >= 0 && loadout >= 0 && manager >= 0 && unset >= 0 && entity >= 0
                && delete < loadout && loadout < manager && manager < unset && unset < entity,
            "and it carries the reference's whole drop chain in the reference order: 11 04 -> 87 04 -> a1 05 -> 95 03 -> d7",
            $"ItemDelete #{delete}, SetLoadoutSlots #{loadout}, AbilityManager #{manager}, "
                + $"UnsetEquipmentSlot #{unset}, world entity #{entity} of {burst.Count} — the "
                + "same chain the reference server sent at capture L5280-L5290 for item 2109");

        // ROUND 35 — and it lands as a GARMENT. the reference's two clothing drops carry actorModelId 9736
        // (Common_Props_Clothes_FoldedPants.adr, item 2109 / ITEM_CLASS 25003) and 9249
        // (FoldedShirt, item 3529 / 25002) at capture L5285 and L5555; ours used to carry 9,
        // the burlap bag every model-less item falls back to.
        // The actorModelId is a u32 after characterId, a VARIABLE-length transientId, the empty
        // petName, nameId and one byte — so it is found rather than indexed, and the offset is
        // reported. On the reference's 194-byte d7 it sits at 20 (transientId 2 B).
        int at = -1;
        uint groundModel = 0;

        for (int i = 9; entity >= 0 && i + 4 <= Math.Min(burst[entity].Length, 40); i++)
        {
            uint candidate = BitConverter.ToUInt32(burst[entity], i);

            if (candidate is 9249 or 9736 or 9491 or 10050 or 9504 or 10040 or 66)
            {
                at = i;
                groundModel = candidate;
                break;
            }
        }

        Check(
            groundModel is 9249 or 9736,
            "and the dropped garment wears one of the reference's two proven clothing ground models",
            $"actorModelId {groundModel} at offset {at} of the d7 — the reference's 9736 = "
                + "Common_Props_Clothes_FoldedPants.adr at L5285 (item 2109, ITEM_CLASS 25003) "
                + "and 9249 = FoldedShirt at L5555 (item 3529, 25002). It comes out of the 2016 "
                + "ServerItemDefinitions WORLD_MODEL_ID column, which agrees with the reference wire on all "
                + "three garment classes; ZoneWorldObjects.DroppedClothesGroundModel="
                + $"{ZoneWorldObjects.DroppedClothesGroundModel} is the belt-and-braces for the "
                + "classes that column leaves blank (9 = Common_Props_BurlapBag.adr otherwise)");

        Check(
            !session.Loadout.ContainsKey(slot)
                && !session.Outfit.Any(a => a.ItemDefinitionId == trousers.ItemDefinitionId),
            $"the worn cosmetic {trousers.ItemDefinitionId} is off the loadout AND off the body",
            $"loadout {session.Loadout.Count} occupant(s), outfit {session.Outfit.Count} "
                + "attachment(s)");
    }

    private static void ShreddingWornGlovesProducesCloth()
    {
        ZoneSession session = FakeSession(35_743, 0x00c0ffee00000352UL, "r35shred");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        ZoneInventory.InitializeContainers(session);

        // 2324 — the very definition he shredded, and the one the DEFAULT outfit wears on
        // equipment slot 2. ITEM_CLASS 25008, use-option group 4, option 6, BUSY_MSEC 1,000.
        (uint slot, InventoryItem? gloves) = ProjectedRow(session, 6);

        if (gloves is null)
        {
            Check(false, "the shred probe could arm itself", "no projected row in the loadout offers SalvageItem");
            return;
        }

        List<byte[]> duringTheBar = RequestUseItem(session, gloves.Guid, 6);

        // ROUND 37 — the request opens the d0 02 cast bar (duration = BUSY_MSEC 1,000) and is then
        // silent until the pump completes. Rounds 33-36 expected 0 packets; the reference implementation's capture
        // shows the InteractionStart carrying the busy duration at +39 ms, the same packet the reference's
        // bandage sends, and THAT draws the centre-screen bar. See ZoneItemUse.ShredShowsCastBar.
        bool castBarOnly =
            ZoneItemUse.ShredShowsCastBar
                ? duringTheBar.Count == 1
                    && duringTheBar[0] is [0xd0, 0x02, ..] && duringTheBar[0].Length == 67
                    && BitConverter.ToUInt32(duringTheBar[0], 10) == 1000
                : duringTheBar.Count == 0;

        Check(
            castBarOnly && ZoneItemUse.IsShredding(session),
            $"SHRED (option 6) on the WORN cosmetic {gloves.ItemDefinitionId} opens the d0 02 cast bar (duration 1,000) and sends nothing else while it runs",
            castBarOnly
                ? "the cast-bar d0 02 (duration 1,000) then silence, shred pending — the reference's own shape "
                    + "(capture L6679: InteractionStart at +39 ms, then the chain at +1,032 ms)"
                : $"{duringTheBar.Count} packet(s) went out during the bar, or the shred was "
                    + $"REFUSED (pending={ZoneItemUse.IsShredding(session)})");

        List<byte[]> after = ZoneItemUse.CompleteShredNow(session);

        bool cloth = after.Any(p => p.Length >= 3 && p[0] == 0x11 && p[1] == 0x02)
            && session.Inventory.Any(i => i.ItemDefinitionId == 23);

        Check(
            cloth,
            "and when it finishes the cosmetic is gone and Cloth (definition 23) is in the bag",
            $"{after.Count} packet(s), bag holds "
                + string.Join(", ", session.Inventory.Select(i => $"{i.ItemDefinitionId} x{i.Count}"))
                + " — the reference's L6958 is 11 02 def 23 count 1 into the carrying container");

        Check(
            after.Any(p => p.Length >= 2 && p[0] == 0x95 && p[1] == 0x03)
                && !session.Outfit.Any(a => a.ItemDefinitionId == gloves.ItemDefinitionId)
                && !session.Loadout.ContainsKey(slot),
            "the shred also sends 95 03 and takes the attachment off",
            $"outfit {session.Outfit.Count} attachment(s), loadout {session.Loadout.Count} "
                + "occupant(s) — the reference's L6958 unsets equipment slot 2, which is the hands");
    }

    private static void TheFistsAndTheCarrierAreStillRefused()
    {
        ZoneSession session = FakeSession(35_744, 0x00c0ffee00000353UL, "r35refuse");
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        ZoneInventory.InitializeContainers(session);

        ulong fists = 0;
        ulong carrier = 0;

        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (slot == ZoneLoadout.FistsLoadoutSlot)
            {
                fists = equipped.Guid;
            }

            if (slot == ZoneInventory.ContainerLoadoutSlotFor(session))
            {
                carrier = equipped.Guid;
            }
        }

        int loadoutBefore = session.Loadout.Count;

        _ = RequestUseItem(session, fists, 4);
        _ = RequestUseItem(session, carrier, 4);

        Check(
            session.Loadout.Count == loadoutBefore,
            "the FISTS and the CARRIER are still refused, and they are the only two that are",
            $"{loadoutBefore} occupant(s) before and after two DropItem requests — both have no "
                + "row in the client's sheet, so no menu ever offers this and the refusal is a "
                + "belt-and-braces");
    }

    // =============================================================================================
    //  4. THE ROW THE MENU NEEDS
    // =============================================================================================

    private static void WorldEntryRedeclaresEveryOccupant()
    {
        ZoneSession session = FakeSession(35_746, 0x00c0ffee00000354UL, "r35declare");
        ZoneInventory.InitializeContainers(session);

        // The MENU: the wardrobe's screen-change rebuild declares every worn item (its own
        // ItemDelete + ItemAdd per slot). Standing in for it with the same call the login burst
        // makes is enough — what matters is that the guids end up marked declared.
        List<byte[]> menu = ZoneLoadout.SetLoadoutSlotsBurst(session);
        int menuAdds = menu.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x02);

        // A second ask in the same phase must be silent — that invariant is what round 26 built
        // and it is still correct.
        List<byte[]> again = ZoneLoadout.SetLoadoutSlotsBurst(session);
        int repeatAdds = again.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x02);

        // ...and then the world transfer, which is where the client throws its item store away.
        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        List<byte[]> world = ZoneLoadout.SetLoadoutSlotsBurst(session, worldEntry: true);
        int worldAdds = world.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x02);
        int worldDeletes = world.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x04);

        Check(
            repeatAdds == 0,
            "a second SetLoadoutSlots in the SAME phase declares nothing new",
            $"{menuAdds} ItemAdd(s) the first time, {repeatAdds} the second");

        Check(
            worldAdds >= session.Loadout.Count,
            "but the WORLD TRANSFER declares every occupant again — the client rebuilt its store",
            $"{worldAdds} ItemAdd(s) for {session.Loadout.Count} occupant(s). Without this the "
                + "worn cosmetics keep menu-time rows the world no longer has, the definition's "
                + "count in pcData+0xb8c8 is 0, and the client draws no right-click menu on them "
                + "(INVGATE M3). That is the 19:53 session: 9 occupants seeded, 4 declared");

        Check(
            worldDeletes >= worldAdds,
            "and each one is re-stated delete-then-add, the way the reference's rebuild does",
            $"{worldDeletes} ItemDelete(s) against {worldAdds} ItemAdd(s) — menu-wardrobe report "
                + "L405-416 is eleven 11 04 followed by the same items back as 11 02. It also "
                + "stops FUN_140b8fdd0 summing a duplicate row into an \"x2\" on a worn tile");
    }

    // =============================================================================================

    /// <summary>
    /// The first PROJECTED loadout row — a worn wardrobe cosmetic — whose definition this client's
    /// own sheet offers <paramref name="option"/> on. Picked by the sheet rather than named by id
    /// so the probe follows the default outfit wherever ZoneCharacterEquipment moves it; the
    /// offline default wears 12 (head, group 8), 92 (chest, group 4) and 86 (legs, group 4), and
    /// 86 is the same ITEM_CLASS 25003 as the trousers the user dropped on the captured reference server.
    /// </summary>
    private static (uint Slot, InventoryItem? Item) ProjectedRow(ZoneSession session, uint option)
    {
        ZoneInventory.EnsureStarterLoadout(session);

        foreach ((uint slot, InventoryItem item) in session.Loadout.OrderBy(p => p.Key))
        {
            if (item.Projected && Array.IndexOf(ZoneItemUse.MenuFor(item.ItemDefinitionId), option) >= 0)
            {
                return (slot, item);
            }
        }

        return (0, null);
    }

    /// <summary>The same 47-byte <c>Items.RequestUseItem</c> round 34 built, through the same real
    /// dispatcher — so these checks prove the routing as well as the handler.</summary>
    private static List<byte[]> RequestUseItem(ZoneSession session, ulong itemGuid, uint option)
    {
        byte[] inner = new byte[47];

        inner[0] = 0xad;
        inner[1] = 0x2b;
        BitConverter.GetBytes(1u).CopyTo(inner, 2);
        BitConverter.GetBytes(0u).CopyTo(inner, 6);
        BitConverter.GetBytes(option).CopyTo(inner, 10);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 14);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 22);
        BitConverter.GetBytes(session.Character.CharacterId).CopyTo(inner, 30);
        BitConverter.GetBytes(itemGuid).CopyTo(inner, 38);
        inner[46] = 0;

        return ZoneItemUse.Handle(session, inner);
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
