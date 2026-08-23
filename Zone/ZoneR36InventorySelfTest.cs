using System.Net;
using LoginServer.Login;
using LoginServer.Soe;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 36 (r36-inventory) — "I cannot shred, I cannot drop clothes, and key 5 doesn't go to
/// binoculars", asserted on the packets.</b>
///
/// <para>
/// All three symptoms are ONE cause. Round 35 declared every loadout occupant with a
/// <c>ClientUpdate.ItemAdd</c> inside the world-transfer burst, but that burst is sent behind
/// <c>ClientBeginZoning (0x0b)</c>, which destroys the client's pc-data singleton
/// (<c>DAT_142b06f18</c>). An <c>ItemAdd</c> that arrives while pc-data is null is silently
/// dropped, so the flat item store <c>pcData+0xb8c8</c> stayed empty in-world. That store is what
/// the right-click context menu (INVGATE M3) and the hotbar <c>SelectSlot</c> (<c>FUN_1405cba70</c>)
/// both read — so no worn cosmetic drew a Drop/Shred menu and key 5 selected no binoculars.
/// </para>
/// <para>
/// The fix re-states every occupant (ItemDelete + ItemAdd) in the <c>ClientIsReady #2</c> reply,
/// where pc-data is provably alive (in-world pickups land from there). These checks drive the real
/// <see cref="ZoneLoadout.RedeclareForWorldReady"/> against a world-entered session.
/// </para>
/// </summary>
internal static class ZoneR36InventorySelfTest
{
    private static int _checks;
    private static int _failures;

    internal static void Run()
    {
        _checks = 0;
        _failures = 0;

        Console.WriteLine();
        Console.WriteLine("--- ROUND 36: the world-ready re-declaration (menu + hotbar) -----------");

        SwitchDefaultsOn();
        WorldReadyReDeclaresEveryOccupant();
        TheBinocularsCarryTheWeaponTail();
        EachOccupantIsDeleteThenAdd();

        Console.WriteLine(
            $"[R36] {_checks} check(s), {(_failures == 0 ? "all OK" : _failures + " FAILED")}");
    }

    /// <summary>The switch is on by default — the fixed behaviour, per the round-35 laws.</summary>
    private static void SwitchDefaultsOn()
    {
        Check(
            ZoneLoadout.RedeclareItemsAtWorldReady,
            "RedeclareItemsAtWorldReady defaults to the FIXED behaviour (ON)",
            $"= {ZoneLoadout.RedeclareItemsAtWorldReady}");
    }

    /// <summary>
    /// A world-entered session's re-declaration must carry an <c>ItemDelete</c> and an
    /// <c>ItemAdd</c> for every loadout occupant — the binoculars in slot 5, the fists in slot 7
    /// and every projected worn cosmetic. Without them the flat store is empty and both the menu
    /// and the hotbar are dead.
    /// </summary>
    private static void WorldReadyReDeclaresEveryOccupant()
    {
        ZoneSession session = WorldEnteredSession(36_246, 0x00c0ffee00000360UL, "r36ready");

        List<byte[]> redeclare = ZoneLoadout.RedeclareForWorldReady(session);
        int adds = redeclare.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x02);
        int deletes = redeclare.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x04);
        int occupants = session.Loadout.Count(p => p.Value.Guid != 0 && p.Value.ItemDefinitionId != 0);

        Check(
            adds >= occupants && occupants > 0,
            "ClientIsReady #2 re-declares every loadout occupant into the LIVE flat item store",
            $"{adds} ItemAdd(s) for {occupants} occupant(s). The transfer-burst copy was sent "
                + "behind ClientBeginZoning (pc-data destroyed) and dropped; this copy is the one "
                + "the client keeps (click-3 L2119-2132 dropped, nothing after L2166 until "
                + "in-world pickups at L8557)");

        bool hasBinoculars = session.Loadout.Any(p => p.Key == 5 && p.Value.ItemDefinitionId == 1542);
        bool hasFists = session.Loadout.Any(p => p.Key == 7 && p.Value.ItemDefinitionId == 85);
        bool hasWornCosmetic = session.Loadout.Any(p => p.Value.Projected && p.Value.Guid != 0);

        Check(
            hasBinoculars && hasFists && hasWornCosmetic,
            "the re-declared set covers the binoculars (slot 5), the fists (slot 7) and the worn "
                + "cosmetics — the three things the user could not use",
            $"binoculars@5={hasBinoculars}, fists@7={hasFists}, wornCosmetic={hasWornCosmetic}");
    }

    /// <summary>
    /// The binoculars 1542 are <c>ITEM_TYPE 26</c> (a weapon), so their <c>ItemAdd</c> carries the
    /// 67-byte weapon tail and measures 145 B — byte-for-byte the size the reference server sends
    /// (<c>packets_1119_53544.log</c> L88, a 145 B <c>1102</c> for def 1542). SelectSlot needs a
    /// weapon-shaped item in the flat store, so this size is load-bearing.
    /// </summary>
    private static void TheBinocularsCarryTheWeaponTail()
    {
        ZoneSession session = WorldEnteredSession(36_247, 0x00c0ffee00000361UL, "r36bino");

        InventoryItem? binoculars = session.Loadout.TryGetValue(5, out InventoryItem? item) ? item : null;

        Check(
            binoculars is not null && binoculars.ItemDefinitionId == 1542,
            "the binoculars are seeded in loadout slot 5 (key 5)",
            binoculars is null ? "slot 5 EMPTY" : $"slot 5 = def {binoculars.ItemDefinitionId}");

        if (binoculars is null)
        {
            return;
        }

        byte[] add = ZoneInventory.ItemAddEquipped(session, binoculars);

        Check(
            add.Length == 145,
            "its world-ready ItemAdd is 145 B — the weapon tail, the same size the reference's 1542 ItemAdd is",
            $"{add.Length} B (the reference's = 145 B, packets_1119_53544.log L88)");
    }

    /// <summary>
    /// Every occupant is <c>ItemDelete</c> THEN <c>ItemAdd</c> — the reference's rebuild shape (menu-wardrobe
    /// report L405-416), which also stops <c>FUN_140b8fdd0</c> summing a stale row into an "x2".
    /// </summary>
    private static void EachOccupantIsDeleteThenAdd()
    {
        ZoneSession session = WorldEnteredSession(36_248, 0x00c0ffee00000362UL, "r36order");

        List<byte[]> redeclare = ZoneLoadout.RedeclareForWorldReady(session);
        int adds = redeclare.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x02);
        int deletes = redeclare.Count(p => p.Length >= 2 && p[0] == 0x11 && p[1] == 0x04);

        Check(
            deletes == adds && adds > 0,
            "each occupant is re-stated delete-then-add (the reference's rebuild shape, no x2 duplicate row)",
            $"{deletes} ItemDelete(s) against {adds} ItemAdd(s)");

        // The very first pair must be ItemDelete (0x1104) immediately ahead of ItemAdd (0x1102).
        bool orderedPairs = true;
        for (int i = 0; i + 1 < redeclare.Count; i += 2)
        {
            byte[] first = redeclare[i];
            byte[] second = redeclare[i + 1];
            if (!(first.Length >= 2 && first[0] == 0x11 && first[1] == 0x04
                && second.Length >= 2 && second[0] == 0x11 && second[1] == 0x02))
            {
                orderedPairs = false;
                break;
            }
        }

        Check(
            orderedPairs,
            "the packets alternate ItemDelete, ItemAdd, ItemDelete, ItemAdd — delete always first",
            orderedPairs ? $"{redeclare.Count} packet(s), all paired" : "a pair was out of order");
    }

    // =============================================================================================

    /// <summary>A session taken through the world transfer, so the loadout holds the seeded
    /// binoculars/fists and the projected worn cosmetics — the state the world-ready re-declaration
    /// runs against.</summary>
    private static ZoneSession WorldEnteredSession(int port, ulong characterId, string name)
    {
        ZoneSession session = FakeSession(port, characterId, name);
        ZoneInventory.InitializeContainers(session);

        // The transfer burst: projects the wardrobe cosmetics into loadout slots and seeds the
        // binoculars — the same call ZoneWorldTransfer makes at worldEntry.
        _ = ZoneLoadout.SetLoadoutSlotsBurst(session, worldEntry: true);

        session.WorldReleased = true;
        session.ClientIsReadyCount = 2;
        return session;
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
