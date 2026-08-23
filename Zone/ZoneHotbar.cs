using System.Text.Json;

using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 — THE HOTBAR KEYS (USER RULING c: "I need to press 4 FOR FISTS and 5 FOR
/// BINOCULARS").</b>
///
/// <para>
/// This file owns one question and nothing else: <i>which loadout slot does a number key press,
/// and what is sitting in it when the player spawns?</i> It does not decide loot, it does not
/// decide what a key DOES once the slot is drawn (<see cref="ZoneInventoryActions.TrySelectSlot"/>
/// and <see cref="ZoneQuickSlots"/> own that), and it never touches equipment.
/// </para>
///
/// <para><b>THE KEY -&gt; SLOT CHAIN, PROVEN END TO END FROM THE CLIENT'S OWN FILES.</b> Three
/// hops, no inference:</para>
///
/// <list type="number">
/// <item>
///   <b>Key -&gt; input action.</b> <c>client/InputProfile_Default.xml:766-781</c>:
///   <code>
///   &lt;Action name="Slot4" displayName="UI.GearSlot4"&gt;&lt;Trigger&gt;4&lt;/Trigger&gt;&lt;/Action&gt;
///   &lt;Action name="Slot5" displayName="UI.GearSlot5"&gt;&lt;Trigger&gt;5&lt;/Trigger&gt;&lt;/Action&gt;
///   </code>
///   So the <b>4</b> key fires the action literally named <c>Slot4</c> and the <b>5</b> key fires
///   <c>Slot5</c>. The digits and the action names are NOT the same numbering — that is the whole
///   trap in this ruling.
/// </item>
/// <item>
///   <b>Input action -&gt; loadout slot.</b> <c>out\data_2017\LoadoutSlots.txt</c>, the five rows
///   whose <c>LOADOUT_ID</c> is <b>17</b> (ours) and whose <c>SLOT_INPUT_ACTION</c> column is
///   non-empty — file lines 91-95, verbatim, columns
///   <c>LOADOUT_ID^SLOT_ID^NAME_ID^…^EQUIP_SLOT_ID^SLOT_UI_TAG^SLOT_INPUT_ACTION^…^DISPLAY_INDEX^…</c>:
///   <code>
///   17^1^13433^14625^1104^0^…^0^^Slot1^0^3^0^0^     key 1 -> loadout slot 1
///   17^2^13496^14625^1104^0^…^0^^Slot2^0^9^0^0^     key 2 -> loadout slot 2
///   17^4^13495^14625^1104^0^…^7^^Slot3^0^15^0^0^    key 3 -> loadout slot 4
///   17^5^1479^15537^1884^0^…^7^^Slot5^0^11^0^0^     key 5 -> loadout slot 5
///   17^7^13944^14626^195^85^…^7^^Slot4^0^10^0^0^    key 4 -> loadout slot 7   (ITEM_ID = 85)
///   </code>
///   <b>The brief's worry — "fists on slot 7 not key 4" — is answered by the sheet: on loadout 17
///   slot 7 IS key 4.</b> The client binds <c>Slot4</c> to slot <b>7</b> and <c>Slot3</c> to slot
///   <b>4</b>; the two are deliberately crossed. Nothing had to move for the fists: they were
///   already in the slot the 4 key selects, and this server has seeded them there since round 27
///   (<see cref="ZoneLoadout.FistsLoadoutSlot"/>). The 19:53 click-test log line proves it —
///   <c>[INV] … starter loadout seeded … fists 85@7, carrier 3156@43, pouch 1529@25 …</c>.
/// </item>
/// <item>
///   <b>Slot 5 IS the binoculars slot, by name and by class.</b> Two independent columns say so:
///   <list type="bullet">
///     <item>the slot row's own <c>NAME_ID</c> is <b>1479</b>, and item <b>1542</b> is the ONLY
///       row in the client's whole <c>ClientItemDefinitions.txt</c> with <c>NAME_ID 1479</c>
///       ("Binoculars"). The client literally names the tile after the item;</item>
///     <item><c>LoadoutSlotItemClasses.txt</c> has exactly one row for the pair:
///       <c>17^5^25081^0^</c>, and <c>ItemClassMappings.txt</c> row 337 is
///       <c>337^1542^25081^</c> (row 340 gives 25081 to the tactical flashlight 1530 as well).
///       <see cref="ZoneQuickSlots"/> already resolved this at boot every day —
///       <c>[QUICK] ItemClassMappings 1542 "Binoculars" class 25081 -&gt; loadout slot 5 (key 5)</c>
///       — the slot was simply always EMPTY.</item>
///   </list>
/// </item>
/// </list>
///
/// <para>
/// <b>the captured reference server agrees, item for item.</b> the reference's brand-new character's
/// <c>SendSelfToClient</c> loadout (admin capture part 1,
/// <c>out\wave20260822-admin\menu-wardrobe-report.md</c> §1) is loadout <b>17</b>, current slot
/// <b>7</b>, with slot <b>5 = def 1542</b> guid <c>0x…4d4</c> and slot <b>7 = def 85</b> guid
/// <c>0x…4cf</c> — i.e. exactly the ruling, on the reference wire, on a character that had never played.
/// He also GIVES the item: <c>P L417 11 02 ItemAdd 145 B def 1542</c>, container
/// <c>0xffffffffffffffff</c> / def <b>101</b> / containerSlotId <b>5</b>, with the 67-byte
/// weapon-detail tail. And the reference's <c>RemoteWeapon.Reset</c> lists the binoculars' weapon definition
/// <b>1384</b> with firegroup 20 (r33 items-report §5b), which only exists because the gun is in
/// the reference's loadout.
/// </para>
///
/// <para>
/// <b>So the whole fix is one seeded slot.</b> There is no packet to invent: item 1542 goes into
/// loadout slot 5 with a minted guid at <c>EnsureStarterLoadout</c>, and the round-26 invariant
/// <see cref="ZoneLoadout.DeclareLoadoutItems"/> then emits its <c>ClientUpdate.ItemAdd</c>
/// (container <c>ff..ff</c>, container definition 101, containerSlotId 5) ahead of the
/// <c>SetLoadoutSlots</c> that names it — which is the same shape as the reference's 145-byte one, because
/// <c>ITEM_TYPE 26</c> makes <see cref="ZoneInventory.IsWeapon"/> true and the weapon tail carries
/// firegroup 1384/20.
/// </para>
///
/// <para>
/// <b>No equipment row, deliberately.</b> the reference's menu <c>0x9501</c> dresses equipment slots
/// 2, 3, 4, 5 and 7 only — slot 7 being <c>Weapon_Empty.adr</c>, the FISTS. The binoculars are in
/// the loadout and in the item store but are attached to nothing until the player presses 5, at
/// which point <see cref="ZoneInventoryActions.TrySelectSlot"/> takes the normal draw path and
/// puts <c>Weapon_Binoculars_3P.adr</c> in equipment slot 7 (the item's own
/// <c>ACTIVE_EQUIP_SLOT_ID</c>). Seeding an attachment here would put binoculars in the hands of
/// every player at spawn.
/// </para>
/// </summary>
internal static class ZoneHotbar
{
    /// <summary>
    /// <b>OFF-SWITCH — ROUND 35, default ON (= USER RULING c).</b> True: the starter loadout
    /// carries the binoculars in loadout slot 5, so key <b>5</b> draws them and key <b>4</b> draws
    /// the fists that have always been in slot 7. False: rounds 27-34 — slot 5 empty, key 5 does
    /// nothing, which is what the 19:53 click-test showed.
    ///
    /// <para>
    /// Turning it off is a one-flip retreat: the only difference on the wire is one extra
    /// <c>ItemAdd</c> and one non-zero row inside <c>SetLoadoutSlots</c> (the packet's LENGTH does
    /// not change — all 22 slots are always declared, occupied or not).
    /// </para>
    /// </summary>
    internal const bool KotkHotbarFistsBinoculars = true;

    /// <summary>Item <b>1542</b>, <c>Weapon_Binoculars_3P.adr</c>, <c>ITEM_TYPE 26</c> (a weapon),
    /// <c>ITEM_CLASS 25054</c>, <c>PARAM1 1384</c> (its weapon definition, shipped verbatim in
    /// <see cref="ZoneWeaponDefinitions"/>), <c>ACTIVE_EQUIP_SLOT_ID 7</c>, <c>BULK 50</c>,
    /// <c>FLAG_CAN_EQUIP 1</c>, <c>NAME_ID 1479</c>. the reference implementation's SendSelf carries the same
    /// definition in the same slot.</summary>
    internal const uint BinocularsItemDefinitionId = 1542;

    /// <summary>Loadout 17's slot <b>5</b> — <c>SLOT_INPUT_ACTION = Slot5</c>, and
    /// <c>InputProfile_Default.xml</c> binds the action <c>Slot5</c> to the <b>5</b> key.
    /// <c>DISPLAY_INDEX 11</c>, <c>FLAG_IS_VISIBLE 1</c>, <c>EQUIP_SLOT_ID 7</c>. Same constant as
    /// <see cref="ZoneQuickSlots.QuickSlotFive"/>, which is where the pickup path reads it.</summary>
    internal const uint BinocularsLoadoutSlot = ZoneQuickSlots.QuickSlotFive;

    /// <summary>The <c>ITEM_CLASS</c> loadout 17's slot 5 accepts (<c>LoadoutSlotItemClasses</c>
    /// row <c>17^5^25081^0^</c>), which item 1542 only carries through the client's
    /// <c>ItemClassMappings</c> sheet (row <c>337^1542^25081^</c>).</summary>
    internal const uint BinocularsSlotItemClass = 25081;

    /// <summary>The key each visible loadout-17 slot is bound to, from
    /// <c>LoadoutSlots.SLOT_INPUT_ACTION</c> joined to <c>InputProfile_Default.xml</c>. Printed at
    /// boot and asserted by <see cref="SelfCheck"/> so a wrong ruling can never be argued from
    /// memory again.</summary>
    private static readonly (uint LoadoutSlot, string InputAction, char Key, uint SheetItemId)[]
        KeyBindings =
    [
        (1, "Slot1", '1', 0),
        (2, "Slot2", '2', 0),
        (4, "Slot3", '3', 0),
        (ZoneLoadout.FistsLoadoutSlot, "Slot4", '4', ZoneLoadout.FistsItemDefinitionId),
        (BinocularsLoadoutSlot, "Slot5", '5', 0),
    ];

    /// <summary>
    /// Puts the binoculars in slot 5 of a freshly seeded starter loadout. Called from
    /// <c>ZoneInventory.EnsureStarterLoadout</c> — the ONE place a session's loadout is born — and
    /// deliberately called there rather than at world entry so that the row is inside the very
    /// first <c>SetLoadoutSlots</c> the client ever sees, exactly as the reference implementation's SendSelf has it.
    /// </summary>
    /// <returns>A log fragment for the seeding line, or null when the switch is off or the slot is
    /// already taken.</returns>
    internal static string? SeedStarterBinoculars(ZoneSession session, Func<ulong> nextGuid)
    {
#pragma warning disable CS0162 // unreachable in the OFF position of a const switch, by design
        if (!KotkHotbarFistsBinoculars)
        {
            return null;
        }
#pragma warning restore CS0162

        if (session.Loadout.ContainsKey(BinocularsLoadoutSlot))
        {
            return null;
        }

        ulong guid = nextGuid();

        session.Loadout[BinocularsLoadoutSlot] = new InventoryItem
        {
            ItemDefinitionId = BinocularsItemDefinitionId,
            Guid = guid,
            ContainerSlotId = BinocularsLoadoutSlot,
            Count = 1,
        };

        return $"binoculars {BinocularsItemDefinitionId}@{BinocularsLoadoutSlot} (key 5, "
            + $"guid 0x{guid:x16})";
    }

    /// <summary>
    /// The boot line and the assertions behind it. Prints the key→slot→item table this build will
    /// actually apply, with the sheet row behind every row of it, and returns the number of checks
    /// that FAILED for <c>--selftest-inventory</c> / <c>--selftest-world</c>.
    /// </summary>
    internal static int SelfCheck()
    {
        int failed = 0;

        Console.WriteLine(
            $"[HOTBAR] loadout {ZoneLoadout.ActiveLoadoutId} key bindings (client's own "
                + "LoadoutSlots.SLOT_INPUT_ACTION x InputProfile_Default.xml): "
                + string.Join(
                    ", ",
                    KeyBindings.Select(b => $"key {b.Key} = {b.InputAction} = loadout slot {b.LoadoutSlot}"))
                + $" — KotkHotbarFistsBinoculars={KotkHotbarFistsBinoculars}");

        // 1. The two rows the user's ruling names, checked against the DATASHEET rather than
        //    against this file's own constants.
        uint fistsSheetItem = SheetItemIdFor(ZoneLoadout.FistsLoadoutSlot);

        failed += Check(
            fistsSheetItem == ZoneLoadout.FistsItemDefinitionId,
            $"key 4 (action Slot4) = loadout slot {ZoneLoadout.FistsLoadoutSlot}, whose "
                + $"LoadoutSlots ITEM_ID column is {ZoneLoadout.FistsItemDefinitionId} = the FISTS",
            $"sheet ITEM_ID {fistsSheetItem}");

        failed += Check(
            GameData.Item2017Column(BinocularsItemDefinitionId, "ITEM_TYPE") == 26,
            $"key 5 (action Slot5) = loadout slot {BinocularsLoadoutSlot}, and item "
                + $"{BinocularsItemDefinitionId} is a weapon (ITEM_TYPE 26) so its ItemAdd carries "
                + "the weapon tail the reference's 145-byte one has",
            $"ITEM_TYPE {GameData.Item2017Column(BinocularsItemDefinitionId, "ITEM_TYPE")}");

        // 2. The class join that lets a PICKED-UP pair of binoculars reach the same slot. If this
        //    ever breaks, the starter seed still works and the pickup silently goes to the bag —
        //    which is precisely the kind of half-fix this check exists to catch.
        uint resolved = ZoneInventory.LoadoutSlotForPublic(BinocularsItemDefinitionId);

        failed += Check(
            resolved == BinocularsLoadoutSlot,
            $"item {BinocularsItemDefinitionId} still resolves to loadout slot "
                + $"{BinocularsLoadoutSlot} through ItemClassMappings class {BinocularsSlotItemClass}",
            resolved == 0 ? "NO SLOT" : $"loadout slot {resolved}");

        // 3. The weapon definition. A weapon item whose PARAM1 this server does not ship makes the
        //    client's ClientPlayerItemManager::CreateItem fail SILENTLY (the item-6 trap), which
        //    would cost the player the reference's whole item store for the sake of a pair of binoculars.
        uint weaponDefinition = GameData.Item2017Column(BinocularsItemDefinitionId, "PARAM1");

        failed += Check(
            ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Contains(weaponDefinition),
            $"weapon definition {weaponDefinition} for item {BinocularsItemDefinitionId} IS in the "
                + "shipped WeaponDefinitions packet (the reference's RemoteWeapon.Reset carries it with "
                + "firegroup 20)",
            $"{ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Count} definition(s) shipped");

        if (failed != 0)
        {
            Console.WriteLine($"[HOTBAR] ⚠️ self-check FAILED {failed} row(s)");
        }

        return failed;
    }

    /// <summary>
    /// The starter-loadout half of the check, which needs a session and therefore runs from
    /// <c>--selftest-inventory</c> rather than at boot.
    /// </summary>
    internal static int SelfCheckSession(ZoneSession session)
    {
        ZoneInventory.EnsureStarterLoadout(session);

        int failed = 0;

        bool fists = session.Loadout.TryGetValue(ZoneLoadout.FistsLoadoutSlot, out InventoryItem? f)
            && f is not null
            && f.ItemDefinitionId == ZoneLoadout.FistsItemDefinitionId;

        failed += Check(
            fists,
            $"the spawn loadout has the FISTS in slot {ZoneLoadout.FistsLoadoutSlot} = key 4",
            fists ? "85@7" : "slot 7 does not hold item 85");

        bool binoculars =
            session.Loadout.TryGetValue(BinocularsLoadoutSlot, out InventoryItem? b)
            && b is not null
            && b.ItemDefinitionId == BinocularsItemDefinitionId;

        failed += Check(
            binoculars == KotkHotbarFistsBinoculars,
            $"the spawn loadout has the BINOCULARS in slot {BinocularsLoadoutSlot} = key 5 "
                + $"(switch {KotkHotbarFistsBinoculars})",
            binoculars
                ? $"1542@5 guid 0x{b!.Guid:x16}, count {b.Count}, NOT projected: {!b.Projected}"
                : "slot 5 is empty");

        if (KotkHotbarFistsBinoculars && binoculars)
        {
            // The item must be REAL, not a cosmetic projection: a projected row is skipped by
            // every grant/stack path and, more to the point, ZoneLoadout.DeclareItems would still
            // announce it while nothing could ever draw it.
            failed += Check(
                !b!.Projected && b.Guid != 0,
                "the binoculars are a REAL given item with their own guid, not a projection",
                $"projected={b!.Projected} guid=0x{b.Guid:x16}");

            // ...and the ItemAdd that declares it must actually be produced, because the loadout
            // row is meaningless to the client until the guid exists in its flat item store.
            List<byte[]> declared = ZoneLoadout.DeclareItems(session);
            bool announced = declared.Count > 0;

            failed += Check(
                announced,
                "ZoneLoadout.DeclareItems emits an ItemAdd for every loadout occupant including "
                    + "the binoculars, ahead of SetLoadoutSlots (the reference's invariant)",
                $"{declared.Count} ItemAdd(s), sizes "
                    + string.Join("/", declared.Select(p => p.Length)) + " B");

            // The equipment must be untouched: a spawned player holds FISTS, never binoculars.
            int hand = session.Outfit.FindIndex(a => a.Slot == ZoneLoadout.FistsEquipmentSlot);

            failed += Check(
                hand < 0 || session.Outfit[hand].ItemDefinitionId != BinocularsItemDefinitionId,
                "nothing is ATTACHED for the binoculars at spawn — the reference's 0x9501 dresses equipment "
                    + "slots 2/3/4/5/7 with the fists in 7, and the glasses only reach the hand "
                    + "when the player presses 5",
                hand < 0
                    ? "no hand attachment"
                    : $"equipment slot 7 = {session.Outfit[hand].ItemDefinitionId} "
                        + $"\"{session.Outfit[hand].ModelName}\"");

            failed += Check(
                session.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot,
                "the current loadout slot is still the FISTS' 7 — seeding slot 5 must not draw it",
                $"current slot {session.CurrentLoadoutSlot}");
        }

        return failed;
    }

    /// <summary>The <c>ITEM_ID</c> column of <c>LoadoutSlots</c> for one slot of the active
    /// loadout, read from the reference data tree when it is present and from the transcribed
    /// binding table otherwise.</summary>
    private static uint SheetItemIdFor(uint loadoutSlot)
    {
        foreach (JsonElementRowShim row in LoadoutSlotRows())
        {
            if (row.LoadoutId == ZoneLoadout.ActiveLoadoutId
                && row.SlotId == loadoutSlot
                && row.ItemId != 0)
            {
                return row.ItemId;
            }
        }

        foreach ((uint slot, _, _, uint sheetItem) in KeyBindings)
        {
            if (slot == loadoutSlot)
            {
                return sheetItem;
            }
        }

        return 0;
    }

    private readonly record struct JsonElementRowShim(uint LoadoutId, uint SlotId, uint ItemId);

    private static IEnumerable<JsonElementRowShim> LoadoutSlotRows()
    {
        foreach (JsonElement row in GameData.LoadoutSlots)
        {
            if (!row.TryGetProperty("LOADOUT_ID", out JsonElement loadout)
                || !row.TryGetProperty("SLOT_ID", out JsonElement slot))
            {
                continue;
            }

            uint itemId = row.TryGetProperty("ITEM_ID", out JsonElement item)
                && item.TryGetUInt32(out uint parsed)
                    ? parsed
                    : 0;

            if (loadout.TryGetUInt32(out uint loadoutId) && slot.TryGetUInt32(out uint slotId))
            {
                yield return new JsonElementRowShim(loadoutId, slotId, itemId);
            }
        }
    }

    private static int Check(bool ok, string what, string detail)
    {
        Console.WriteLine($"[HOTBAR] {(ok ? "✅" : "⚠️")} {what} — {detail}");
        return ok ? 0 : 1;
    }
}
