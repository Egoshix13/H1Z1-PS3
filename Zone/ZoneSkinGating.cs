using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 29 — THE PICKUP GATE.</b> A helmet, a backpack, a plate carrier and a gun are
/// <i>looted</i> in KOTK; the wardrobe pick for one of them is a SKIN waiting for the item that
/// wears it, not a garment. This class owns the one question every dress path now asks:
/// <i>is this pick allowed on the body yet?</i>
///
/// <para>
/// <b>The user's ruling (2026-08-22).</b> "Helmets shouldn't be coming into the pre-game lobby —
/// they should be picked up in the world and then the skin transfers onto it."
/// </para>
///
/// <para>
/// <b>The datasheet says exactly this, and it says it twice</b> (PROVEN —
/// <c>reference\h1z1-server\data\2017\dataSources\</c>):
/// </para>
/// <list type="bullet">
/// <item><c>SkinItemSlot.txt</c> <c>SELECT_PREVIEW_ONLY</c> = 1 for slot <b>10</b> (bodyarmor),
///   <b>11</b> (guns) and <b>12</b> (melee); 0 for the other eight apparel slots.</item>
/// <item><c>SkinItemSlotItem.txt</c> <c>SELECT_PREVIEW_ONLY</c> = 1 for exactly three prototype
///   rows: <b>2827</b> (head row 2 — "Anarchy Motorcycle Helmet", the HELMET strip), <b>2172</b>
///   (head row 16 — "Light Blue Tactical Helmet") and <b>2570</b> (chest row 4 — "Tan Ghillie
///   Suit"). Every other row is 0.</item>
/// </list>
/// <para>
/// "Preview only" is the client's own word for it: the tile is shown on the wardrobe preview and
/// worn only on the looted item. The server already read this flag once, for the <c>0x80</c>
/// selectability override (<see cref="ZoneWardrobe"/>); it had never been read as a WEAR gate.
/// </para>
///
/// <para>
/// <b>The capture agrees</b> (PROVEN — <c>out\wave20260822-r28\capture-parity\referenceDecode\</c>):
/// the reference implementation's lobby <c>0x9501</c> is five slots in all eleven sessions
/// (<c>[2 hands, 3 chest, 4 legs, 5 feet, 7 Weapon_Empty]</c>) — no slot 1, no slot 10, no slot
/// 100 — while the reference's login <c>0xad23</c> rows include <c>(2827, guid, 2169)</c>, i.e. a helmet
/// SELECTED in the helmet strip. The selection exists and the body does not show it. the reference's
/// co-players DO wear slot 1 when it is a <i>hat</i>
/// (<c>SurvivorMale_Head_Hat_Boonie.adr</c>, <c>packets_1119_63022.log</c> 22:48:10), so slot 1
/// is not banned — the HELMET CLASS is.
/// </para>
///
/// <para>
/// <b>Re-deriving the class when the category is unknown.</b> The wardrobe folds 2827/2172 into
/// 2158 ("first row wins", <see cref="ZoneWardrobe"/>) because every head item carries PARAM1 0,
/// so a stored pick of <c>{"1": 3440}</c> does not remember which strip it was browsed in. Two
/// independent answers now exist and both are datasheet-driven:
/// </para>
/// <list type="number">
/// <item><b>The browsed category is persisted</b> (round 29, <c>ApparelCategories</c> in the
///   account file) — the client tells us the strip in field 4 of every <c>0xad31</c>.</item>
/// <item><b><c>IS_ARMOR</c></b> (column 69 of <c>ClientItemDefinitions.txt</c>, also in
///   <c>ServerItemDefinitions_2017.json</c>) is <b>1</b> for all 58 head-class helmets and 0 for
///   every hat. Spot-checked: 3440 Black Unicorn Full Helmet = 1, 3551 Red Bone Full Helmet = 1,
///   3727 Infernal Demon Mask = 1, 2827/2172/2169/2170/2171/2290 = 1; 2158 Blue Z Trucker Cap =
///   0, 2484 Toxic Boonie Hat = 0. This is the fallback for a pick saved before round 29.</item>
/// </list>
/// <para>
/// A mesh test (<c>_Head_Helmet</c> / <c>_Head_Mask</c>) is the last resort, for an id with no
/// sheet row at all. That is also the fix to <c>ZoneLoadout.IsHelmetMesh</c>, which only matched
/// <c>_Helmet</c> and therefore let <c>Head_Mask_Unicorn.adr</c> walk into the world.
/// </para>
/// </summary>
internal static class ZoneSkinGating
{
    // =============================================================================================
    //  SWITCHES
    // =============================================================================================

    /// <summary>
    /// <b>Deliverable 1.</b> <c>true</c> (default): a wardrobe pick whose CATEGORY is
    /// SELECT_PREVIEW_ONLY, or whose equipment slot is loot-only, is RECORDED but never put on
    /// the body — in the menu/lobby as well as in the world. <c>false</c> = round-28 behaviour
    /// exactly (every pick worn in the menu, loot-only slots dropped only once
    /// <c>WorldReleased</c>).
    /// </summary>
    internal const bool PreviewOnlySkinsGated = true;

    /// <summary>
    /// <b>Deliverable 2.</b> <c>true</c> (default): when the BASE item is looted or equipped in
    /// the world, the gated pick's mesh / texture alias / appearance row is substituted into the
    /// attachment for that equipment slot, keeping the looted item's own definition id and guid.
    /// <c>false</c> = the base item renders bare, as it did through round 28.
    /// </summary>
    internal const bool SkinTransfersOnPickup = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 34 (default ON). THE "I EQUIPPED A MILITARY BACKPACK AND IT GAVE ME
    /// THE SMALLER INCORRECT ONE" FIX.</b>
    ///
    /// <para>
    /// True: <b>a wardrobe pick may re-tint a looted item, never re-model it.</b> The skin
    /// transfer below runs only when the pick's mesh is the SAME mesh the looted definition
    /// carries; when the meshes differ, the transfer is declined and the looted item wears its
    /// own model, its own texture alias and its own appearance row (its item id, through
    /// <c>ZoneCharacterEquipment.GroundItemAppearanceFallback</c>). False: round 29's behaviour —
    /// any class-matched pick's mesh is smeared over any looted base.
    /// </para>
    /// <para>
    /// <b>Evidence, from the 18:55 click test, both halves of the same event:</b>
    /// </para>
    /// <code>
    ///   server.log L7795  [SKINGATE] SKIN TRANSFER: looted 2121 (Green Camo Military Backpack)
    ///                     into equipment slot 10 wears pick 2051 (Camouflage Backpack)
    ///                     mesh "Survivor&lt;gender&gt;_Back_Backpack_Mansport_Tintable.adr"
    ///   client AttachmentProcessor.log  18:58:52  ProcessNewAttachment:
    ///                     Name="SurvivorMale_Back_Backpack_Mansport_Tintable.adr", Slot=10
    /// </code>
    /// <para>
    /// The military backpack's own mesh is <c>SurvivorMale_Back_Backpack_Military.adr</c> (boot
    /// line <c>[SKIN] ground-wearable tint coverage … 2121 Green Camo Military Backpack
    /// (SurvivorMale_Back_Backpack_Military.adr) -&gt; [328,329]</c>), and the client's
    /// AttachmentProcessor log for the whole session contains <b>no</b>
    /// <c>Backpack_Military.adr</c> line at all — the Mansport bag is the small civilian
    /// rucksack, which is exactly what the user reported seeing.
    /// </para>
    /// <para>
    /// The same line fixes the body armour: L5795 dressed looted 2271 <i>Laminated Tactical Body
    /// Armor</i> (<c>Armor_Kevlar_Basic_Velcro.adr</c>) in pick 2477's
    /// <c>Armor_Kevlar_Military.adr</c>, and the client duly attached
    /// <c>SurvivorMale_Armor_Kevlar_Military.adr</c> at 18:57:45.
    /// </para>
    /// <para>
    /// <b>Why this rule and not a wider one.</b> A KOTK skin is a tint + decal + shader group on a
    /// model; the silhouette is the item's tier, and the tier is what the player reads off another
    /// player at 80 m. A skin that changes the mesh changes the tier on screen, which is a gameplay
    /// lie no capture supports. Nothing here is inferred about which skins EXIST — only about which
    /// mesh gets drawn — so a future capture of the reference server re-skinning a looted pack can widen it
    /// with real bytes.
    /// </para>
    /// </summary>
    internal const bool BackpackModelByDef = true;

    /// <summary>
    /// <b>Deliverable 3.</b> <c>true</c> (default): a looted or drawn weapon consults
    /// <c>session.WeaponSkins</c> and renders the skin's third-person mesh + appearance row on
    /// the HELD attachment. The hotbar <c>ItemAdd</c> keeps the BASE item id.
    ///
    /// <para>
    /// <b>EVIDENCE GRADE: INFERRED.</b> No skinned weapon exists anywhere in the eleven captured
    /// sessions — the reference's own <c>0xad23</c> weapon rows are <c>(10, 3699)</c>, <c>(2229, 3698)</c>,
    /// <c>(83, 3707)</c>, i.e. each gun category holding its DEFAULT account item, so he had no
    /// weapon skin selected either. The wire shape of a skinned pickup is unrecorded. See the
    /// report's "what tonight's capture must record".
    /// </para>
    /// </summary>
    internal const bool WeaponSkinOnHeldWeapon = true;

    /// <summary>
    /// <b>ROUND 35 — "weapons aren't automatically skinning when picking them up".</b>
    /// <c>true</c> (default): the moment a gun enters the player's hands — looted off the floor,
    /// granted by <c>/give</c>, dragged out of the bag, or drawn from a hotbar slot — the
    /// <c>ad 23 SetSkinItem</c> row for that gun's CATEGORY is (re-)stated to the client
    /// immediately in front of the item's own <c>11 02 ItemAdd</c>, alongside the round-29
    /// held attachment.
    ///
    /// <para>
    /// <b>Grade: the PACKET is capture-proven, the PLACEMENT is ours.</b> 0xad23 is the only
    /// statement about weapon skins anywhere on the reference wire and it carries exactly this pair
    /// (<c>packets_1119_53544.log</c> L23 <c>ad2301000000 0a000000 &lt;char&gt; 730e0000 01</c> =
    /// AR-15 category 10 wears account item 3699). What he never does is repeat it mid-match,
    /// because in the reference session the pick was made BEFORE the transfer and the ready reply had
    /// already stated it. So this row is deliberately emitted ONLY when the category's pick is
    /// something other than its own prototype: with no skin chosen the wire is byte-identical to
    /// round 34, and with one chosen the client is told again at the exact moment it materialises
    /// the item rather than being asked to remember a statement from world entry.
    /// </para>
    /// </summary>
    internal const bool AutoWeaponSkinOnPickup = true;

    // =============================================================================================
    //  SLOTS
    // =============================================================================================

    /// <summary>
    /// wardrobe SKIN slot -&gt; character EQUIPMENT slot. The inverse of
    /// <c>ZoneWardrobe.SlotIdByItemClass</c> composed with <c>PASSIVE_EQUIP_SLOT_ID</c>, written
    /// out because the gate is asked its question from BOTH directions: a click knows the skin
    /// slot, a pickup knows the equipment slot.
    /// </summary>
    private static readonly (uint SkinSlot, uint EquipmentSlot, uint ItemClass)[] SlotMap =
    [
        (1, 1, 25000),     // head      (hats AND helmets)
        (2, 3, 25002),     // chest
        (3, 10, 25004),    // back      (the backpack)
        (4, 5, 25005),     // feet
        (5, 4, 25003),     // legs
        (6, 2, 25008),     // hands
        (8, 28, 25040),    // face
        (9, 29, 25045),    // eyes
        (10, 100, 25041),  // bodyarmor
    ];

    /// <summary>The wardrobe skin slot behind a character equipment slot, or 0.</summary>
    internal static uint SkinSlotOfEquipmentSlot(uint equipmentSlot)
    {
        foreach ((uint skin, uint equipment, _) in SlotMap)
        {
            if (equipment == equipmentSlot)
            {
                return skin;
            }
        }

        return 0;
    }

    /// <summary>The character equipment slot a wardrobe skin slot dresses, or 0.</summary>
    internal static uint EquipmentSlotOfSkinSlot(uint skinSlot)
    {
        foreach ((uint skin, uint equipment, _) in SlotMap)
        {
            if (skin == skinSlot)
            {
                return equipment;
            }
        }

        return 0;
    }

    /// <summary>The 2017 ITEM_CLASS a wardrobe skin slot draws from, or 0.</summary>
    private static uint ItemClassOfSkinSlot(uint skinSlot)
    {
        foreach ((uint skin, _, uint itemClass) in SlotMap)
        {
            if (skin == skinSlot)
            {
                return itemClass;
            }
        }

        return 0;
    }

    // =============================================================================================
    //  THE DATASHEET
    // =============================================================================================

    private static bool _built;

    /// <summary>SkinItemSlotItem PROTOTYPE_ITEM_IDs with SELECT_PREVIEW_ONLY = 1.</summary>
    private static readonly HashSet<uint> PreviewOnlyPrototypes = [];

    /// <summary>SkinItemSlot SLOT_IDs with SELECT_PREVIEW_ONLY = 1.</summary>
    private static readonly HashSet<uint> PreviewOnlySkinSlots = [];

    /// <summary>Every SkinItemSlotItem prototype -&gt; its SKIN_ITEM_SLOT_ID. This is the map the
    /// wardrobe's folded category list cannot supply: it keeps 2827 and 2172 as first-class
    /// browsable strips of slot 1 instead of collapsing them into 2158.</summary>
    private static readonly Dictionary<uint, uint> SkinSlotByPrototype = [];

    /// <summary>The floor, used when the datasheets fail to load. Exactly the rows the sheets
    /// carry today — 2827/2172 head, 2570 chest, slots 10/11/12.</summary>
    private static readonly uint[] FallbackPreviewOnlyPrototypes = [2827, 2172, 2570];

    private static readonly uint[] FallbackPreviewOnlySlots = [10, 11, 12];

    internal static void Build()
    {
        if (_built)
        {
            return;
        }

        _built = true;

        Datasheet slots = GameData.SkinItemSlot;
        Datasheet slotItems = GameData.SkinItemSlotItem;

        foreach (string[] row in slots.Rows)
        {
            if (slots.UInt32(row, "SELECT_PREVIEW_ONLY") == 1)
            {
                PreviewOnlySkinSlots.Add(slots.UInt32(row, "SLOT_ID"));
            }
        }

        foreach (string[] row in slotItems.Rows)
        {
            uint prototype = slotItems.UInt32(row, "PROTOTYPE_ITEM_ID");
            uint skinSlot = slotItems.UInt32(row, "SKIN_ITEM_SLOT_ID");

            if (prototype == 0)
            {
                continue;
            }

            SkinSlotByPrototype[prototype] = skinSlot;

            if (slotItems.UInt32(row, "SELECT_PREVIEW_ONLY") == 1)
            {
                PreviewOnlyPrototypes.Add(prototype);
            }
        }

        if (PreviewOnlySkinSlots.Count == 0)
        {
            foreach (uint slot in FallbackPreviewOnlySlots)
            {
                PreviewOnlySkinSlots.Add(slot);
            }
        }

        if (PreviewOnlyPrototypes.Count == 0)
        {
            foreach (uint prototype in FallbackPreviewOnlyPrototypes)
            {
                PreviewOnlyPrototypes.Add(prototype);
            }
        }

        Console.WriteLine(
            $"[SKINGATE] preview-only slots [{string.Join(",", PreviewOnlySkinSlots.Order())}], "
                + $"preview-only prototypes [{string.Join(",", PreviewOnlyPrototypes.Order())}], "
                + $"{SkinSlotByPrototype.Count} prototype strip(s) filed; gated="
                + $"{PreviewOnlySkinsGated} transfer={SkinTransfersOnPickup} "
                + $"weapon={WeaponSkinOnHeldWeapon}");
    }

    /// <summary>The SKIN slot a SkinItemSlotItem prototype browses, or 0 — including the two
    /// helmet strips the wardrobe's category folding hides.</summary>
    internal static uint SkinSlotOfPrototype(uint prototypeItemId)
    {
        Build();
        return SkinSlotByPrototype.GetValueOrDefault(prototypeItemId);
    }

    // =============================================================================================
    //  THE GATE
    // =============================================================================================

    /// <summary>
    /// <c>true</c> when the item is HELMET CLASS: <c>IS_ARMOR = 1</c> on a head-class row, or, for
    /// an id with no sheet row, a <c>_Head_Helmet</c> / <c>_Head_Mask</c> mesh.
    /// </summary>
    internal static bool IsHelmetClass(uint itemDefinitionId, string modelName)
    {
        string isArmor = GameData.ClientColumn(itemDefinitionId, "IS_ARMOR");

        if (isArmor.Length > 0)
        {
            return isArmor == "1";
        }

        return IsHelmetMeshName(modelName);
    }

    /// <summary>The mesh half of the helmet test. <c>_Head_Helmet*</c> AND <c>_Head_Mask_*</c> —
    /// the round-28 version only had the first, which is why
    /// <c>Survivor&lt;gender&gt;_Head_Mask_Unicorn.adr</c> walked into the world.</summary>
    internal static bool IsHelmetMeshName(string modelName) =>
        modelName.Contains("_Head_Helmet", StringComparison.OrdinalIgnoreCase)
            || modelName.Contains("_Head_Mask", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The whole gate, for a wardrobe PICK that is about to be dressed. Answers from the equipment
    /// slot the attachment claims, so it can be asked by both the click path and the restore path
    /// without either having to carry the skin slot around.
    /// </summary>
    /// <param name="session">Supplies the browsed category, when one was recorded.</param>
    /// <param name="attachment">The pick's attachment — equipment slot, item id, mesh.</param>
    /// <param name="reason">Filled with the byte-level reason, for the log.</param>
    internal static bool IsGatedPick(
        ZoneSession session, EquipmentAttachment attachment, out string reason)
    {
        Build();
        reason = string.Empty;

        uint skinSlot = SkinSlotOfEquipmentSlot(attachment.Slot);

        if (skinSlot == 0)
        {
            // Not an apparel equipment slot at all (slot 7, the hand). The weapon side is gated
            // by SkinItemSlot 11/12 and never reaches session.Outfit in the first place.
            return false;
        }

        // 1. SLOT-level SELECT_PREVIEW_ONLY — slot 10 (bodyarmor -> equipment 100).
        if (PreviewOnlySkinSlots.Contains(skinSlot))
        {
            reason =
                $"SkinItemSlot.txt slot {skinSlot} carries SELECT_PREVIEW_ONLY=1 (body armour is "
                    + "looted, never worn out of the wardrobe)";
            return true;
        }

        // 2. The BACK. The sheet says 0 here, but the reference implementation's lobby 0x9501 has no slot 10 in any
        //    of eleven sessions, round 27's LootOnlyEquipmentSlots already calls it loot, and the
        //    user's ruling names the backpack alongside the helmet. Grade B.
        if (Array.IndexOf(ZoneLoadout.LootOnlyEquipmentSlots, attachment.Slot) >= 0)
        {
            reason =
                $"equipment slot {attachment.Slot} is loot-only (the reference implementation's lobby 0x9501 carries "
                    + "neither slot 10 nor slot 100 in any of 11 captured sessions)";
            return true;
        }

        // 3. CATEGORY-level SELECT_PREVIEW_ONLY — the browsed strip, persisted since round 29.
        uint browsed = session.ApparelCategoryBySlot.GetValueOrDefault(skinSlot);

        if (browsed != 0 && PreviewOnlyPrototypes.Contains(browsed))
        {
            reason =
                $"the pick was browsed in strip {browsed} ({GameData.NameOf(browsed)}), whose "
                    + "SkinItemSlotItem.txt row carries SELECT_PREVIEW_ONLY=1";
            return true;
        }

        // 4. The ITEM's own class, for a pick saved before the category was persisted. IS_ARMOR=1
        //    on a head item is a helmet - 58 of them in the sheet, and not one hat.
        if (skinSlot == 1 && IsHelmetClass(attachment.ItemDefinitionId, attachment.ModelName))
        {
            reason =
                $"item {attachment.ItemDefinitionId} ({GameData.NameOf(attachment.ItemDefinitionId)}) "
                    + $"is HELMET class (IS_ARMOR=1 / mesh \"{attachment.ModelName}\") — a helmet "
                    + "is armour, and armour is looted";
            return true;
        }

        return false;
    }

    // =============================================================================================
    //  THE TRANSFER
    // =============================================================================================

    /// <summary>How many attachments the transfer has re-skinned this run. Log accounting.</summary>
    internal static int Transfers { get; private set; }

    /// <summary>How many picks the gate has kept off a body this run.</summary>
    internal static int Gated { get; private set; }

    /// <summary>How many transfers <see cref="BackpackModelByDef"/> has declined this run — a
    /// pick that would have changed the looted item's MESH rather than its tint.</summary>
    internal static int Declined { get; private set; }

    internal static void CountGated() => Gated++;

    /// <summary>
    /// <b>THE SKIN TRANSFER.</b> The base item has just been looted or equipped into
    /// <paramref name="equipmentSlot"/>; if the player has a GATED pick waiting for that slot and
    /// the base item is of the same class, this returns the attachment to send instead — the
    /// skin's mesh, the skin's texture alias, the skin's appearance row — carrying the LOOTED
    /// item's definition id and guid so the loadout, the item manager and
    /// <c>ClearEquipmentFor</c> all still see the base item.
    ///
    /// <para>
    /// Returns <c>null</c> when nothing is waiting, which is every path this server took before
    /// round 29.
    /// </para>
    /// </summary>
    internal static EquipmentAttachment? Reskin(
        ZoneSession session,
        uint equipmentSlot,
        uint baseItemDefinitionId,
        string baseModelName,
        ulong itemGuid = 0)
    {
#pragma warning disable CS0162 // const off-switch
        if (!SkinTransfersOnPickup)
        {
            return null;
        }
#pragma warning restore CS0162

        Build();

        uint skinSlot = SkinSlotOfEquipmentSlot(equipmentSlot);

        if (skinSlot == 0
            || !session.ApparelSkins.TryGetValue(skinSlot, out uint pick)
            || pick == 0
            || pick == baseItemDefinitionId)
        {
            return null;
        }

        // The pick has to be one the gate is HOLDING BACK. A cosmetic hat is already on the body
        // and must not be smeared over a looted helmet - retail replaces the hat with the helmet.
        var pickProbe = new EquipmentAttachment(
            equipmentSlot, pick, pick, ZoneWardrobe.MeshOf(pick, "gated pick", log: false));

        if (!IsGatedPick(session, pickProbe, out string reason))
        {
            return null;
        }

        // ... and the BASE item has to be the thing that wears it. Class-matched, so a looted
        // rucksack cannot be dressed by an armour pick.
        uint expectedClass = ItemClassOfSkinSlot(skinSlot);
        uint baseClass = GameData.Item2017Column(baseItemDefinitionId, "ITEM_CLASS");

        if (expectedClass != 0 && baseClass != 0 && baseClass != expectedClass)
        {
            return null;
        }

        // A helmet skin only goes on a HELMET, not on a looted boonie hat that happens to share
        // equipment slot 1.
        if (skinSlot == 1 && !IsHelmetClass(baseItemDefinitionId, baseModelName))
        {
            return null;
        }

        string mesh = ZoneWardrobe.MeshOf(pick, "skin transfer", log: false);

        if (mesh.Length == 0)
        {
            Console.WriteLine(
                $"[SKINGATE] {session.Remote}    pick {pick} for equipment slot {equipmentSlot} has "
                    + "no mesh in either item sheet or the appearance table — the looted "
                    + $"{baseItemDefinitionId} stays bare");
            return null;
        }

        // ROUND 34 — A SKIN RE-TINTS, IT DOES NOT RE-MODEL. See BackpackModelByDef: this is the
        // whole of the "military backpack showed the smaller incorrect one" defect. Both meshes
        // carry the same "Survivor<gender>_" placeholder at this point, so they are directly
        // comparable; the compare is ordinal-ignore-case because the two sheets that supply them
        // disagree about capitalisation on a handful of rows.
#pragma warning disable CS0162 // const off-switch
        if (BackpackModelByDef
            && baseModelName.Length > 0
            && !string.Equals(mesh, baseModelName, StringComparison.OrdinalIgnoreCase))
        {
            Declined++;

            Console.WriteLine(
                $"[SKINGATE] {session.Remote}    skin transfer DECLINED for looted "
                    + $"{baseItemDefinitionId} ({GameData.NameOf(baseItemDefinitionId)}) in "
                    + $"equipment slot {equipmentSlot}: pick {pick} "
                    + $"({GameData.NameOf(pick)}) is a DIFFERENT MESH "
                    + $"(\"{mesh}\" vs the item's own \"{baseModelName}\"). A skin re-tints, it "
                    + "does not re-model — the looted item keeps its own model and appearance. "
                    + "BackpackModelByDef");

            return null;
        }
#pragma warning restore CS0162

        Transfers++;

        Console.WriteLine(
            $"[SKINGATE] {session.Remote}    SKIN TRANSFER: looted {baseItemDefinitionId} "
                + $"({GameData.NameOf(baseItemDefinitionId)}) into equipment slot {equipmentSlot} "
                + $"wears pick {pick} ({GameData.NameOf(pick)}) mesh \"{mesh}\" appearance {pick} "
                + $"— {reason}");

        return new EquipmentAttachment(
            equipmentSlot,
            baseItemDefinitionId,          // the LOOTED item keeps the id: guid, loadout, unequip
            pick,                          // ... and the SKIN supplies the appearance row
            mesh,
            GameData.TextureAliasOf(pick),
            itemGuid);
    }

    // =============================================================================================
    //  SELF-CHECK  (runs inside --selftest-render)
    // =============================================================================================

    /// <summary>
    /// Proves the gate offline, on the exact ids the 12:05 click-test wore wrongly, before a
    /// client ever connects. Everything here is a datasheet fact or a capture fact; nothing needs
    /// a socket.
    /// </summary>
    internal static void SelfCheck(Action<string, bool, string> check)
    {
        Build();

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var probe = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x7100000000000029UL });

        System.IO.TextWriter console = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        EquipmentAttachment Pick(uint slotId, uint itemId)
        {
            uint equipment = EquipmentSlotOfSkinSlot(slotId);
            return new EquipmentAttachment(
                equipment, itemId, itemId,
                ZoneWardrobe.MeshOf(itemId, "selfcheck", log: false),
                GameData.TextureAliasOf(itemId));
        }

        // The datasheet rows the whole gate stands on.
        bool sheetRows =
            PreviewOnlyPrototypes.Contains(2827)
            && PreviewOnlyPrototypes.Contains(2172)
            && PreviewOnlyPrototypes.Contains(2570)
            && PreviewOnlySkinSlots.Contains(10)
            && PreviewOnlySkinSlots.Contains(11)
            && PreviewOnlySkinSlots.Contains(12);

        string prototypes = string.Join(",", PreviewOnlyPrototypes.Order());
        string slotList = string.Join(",", PreviewOnlySkinSlots.Order());

        // 3440 = the unicorn the 12:05 lobby wore. Browsed strip unknown (a pre-round-29 save),
        // so this is the IS_ARMOR re-derivation on its own.
        EquipmentAttachment unicorn = Pick(1, 3440);
        bool unicornGated = IsGatedPick(probe, unicorn, out string unicornWhy);

        // 2484 Toxic Boonie Hat - same slot, same ITEM_CLASS, same PARAM1, and a COSMETIC.
        EquipmentAttachment boonie = Pick(1, 2484);
        bool boonieGated = IsGatedPick(probe, boonie, out _);

        // 2477 Toxic Body Armor (equipment 100) and 2121 backpack (equipment 10).
        bool armourGated = IsGatedPick(probe, Pick(10, 2477), out _);
        bool packGated = IsGatedPick(probe, Pick(3, 2121), out _);

        // A chest pick browsed in the GHILLIE strip 2570 vs the same slot browsed in 3250.
        probe.ApparelCategoryBySlot[2] = 2570;
        bool ghillieGated = IsGatedPick(probe, Pick(2, 3250), out _);
        probe.ApparelCategoryBySlot[2] = 3250;
        bool teeGated = IsGatedPick(probe, Pick(2, 3250), out _);
        probe.ApparelCategoryBySlot.Remove(2);

        // The transfer. Pick 3440 held back; loot 2170 Red Motorcycle Helmet.
        probe.ApparelSkins[1] = 3440;
        EquipmentAttachment? transferred = Reskin(
            probe, 1, 2170, "Survivor<gender>_Head_Helmet_Motorcycle_Tintable.adr");

        // ... and the same pick must NOT smear onto a looted BOONIE HAT in the same slot.
        EquipmentAttachment? wrongBase = Reskin(
            probe, 1, 2484, "Survivor<gender>_Head_Hat_Boonie.adr");

        // A cosmetic pick is already worn and must never be transferred.
        probe.ApparelSkins[1] = 2484;
        EquipmentAttachment? cosmeticTransfer = Reskin(
            probe, 1, 2170, "Survivor<gender>_Head_Helmet_Motorcycle_Tintable.adr");
        probe.ApparelSkins.Remove(1);

        Console.SetOut(console);

        check(
            "ROUND 29: the SELECT_PREVIEW_ONLY rows are read out of the datasheets",
            sheetRows,
            $"prototypes [{prototypes}] (expect 2172,2570,2827), slots [{slotList}] (expect "
                + "10,11,12) - SkinItemSlotItem.txt rows 2/4/16 and SkinItemSlot.txt rows 10/11/12");

        check(
            "ROUND 29: head pick 3440 \"Black Unicorn Full Helmet\" is HELD BACK from the lobby "
                + "(this is the body the user saw on 2026-08-22 12:03)",
            unicornGated,
            unicornGated ? unicornWhy : "NOT gated - it would walk into the lobby again");

        check(
            "ROUND 29: head pick 2484 \"Toxic Boonie Hat\" is still WORN - the gate bans the "
                + "helmet CLASS, not slot 1 (the reference's co-players wear Head_Hat_Boonie in the lobby)",
            !boonieGated,
            $"IS_ARMOR=\"{GameData.ClientColumn(2484, "IS_ARMOR")}\" vs 3440's "
                + $"\"{GameData.ClientColumn(3440, "IS_ARMOR")}\"");

        check(
            "ROUND 29: the body-armour pick (equipment 100) and the backpack pick (equipment 10) "
                + "are held back in the MENU too, not only after WorldReleased",
            armourGated && packGated,
            $"armour {armourGated}, pack {packGated} - the reference's lobby 0x9501 carries neither slot in "
                + "any of 11 captured sessions");

        check(
            "ROUND 29: the browsed STRIP decides a chest pick - 2570 (Tan Ghillie Suit, "
                + "SELECT_PREVIEW_ONLY=1) is held back, 3250 is worn",
            ghillieGated && !teeGated,
            $"browsed 2570 -> gated {ghillieGated}; browsed 3250 -> gated {teeGated}. Both tiles "
                + "are ITEM_CLASS 25002 / PARAM1 0 / IS_ARMOR 0, so only the strip can separate "
                + "them - which is why round 29 persists it");

        // ROUND 34 — THIS ASSERTION CHANGED SIDES, DELIBERATELY, AND BOTH SIDES ARE STILL
        // CHECKED. Round 29 required the pick's MESH to land on the looted item; the 18:55 click
        // test proved what that does in practice, so BackpackModelByDef now declines any pick
        // whose mesh is not the looted item's own. Pick 3440 is Head_Mask_Unicorn and the loot is
        // Head_Helmet_Motorcycle_Tintable — two different silhouettes — so ON = declined.
        check(
            BackpackModelByDef
                ? "ROUND 34: looting helmet 2170 does NOT take pick 3440's MESH - a skin re-tints, "
                    + "it does not re-model (the 18:55 military backpack drew the small Mansport "
                    + "bag this way)"
                : "ROUND 29: looting helmet 2170 transfers the held-back pick 3440 onto it, "
                    + "keeping the LOOTED item's definition id",
            BackpackModelByDef
                ? transferred is null
                : transferred is { } t
                    && t.ItemDefinitionId == 2170
                    && t.AppearanceItemId == 3440
                    && t.ModelName.Contains("Unicorn", StringComparison.OrdinalIgnoreCase)
                    && t.Slot == 1,
            transferred is { } shown
                ? $"slot {shown.Slot} item {shown.ItemDefinitionId} appearance "
                    + $"{shown.AppearanceItemId} \"{shown.ModelName}\""
                : "declined - the looted helmet keeps Head_Helmet_Motorcycle_Tintable, its own "
                    + "appearance row [1127,1128] and its own alias (BackpackModelByDef)");

        check(
            "ROUND 29: the helmet pick does NOT smear onto a looted BOONIE HAT, and a COSMETIC "
                + "pick is never transferred (it is already on the body)",
            wrongBase is null && cosmeticTransfer is null,
            $"boonie base -> {(wrongBase is null ? "null" : "TRANSFERRED")}, cosmetic pick -> "
                + $"{(cosmeticTransfer is null ? "null" : "TRANSFERRED")}");

        // -------------------------------------------------------------------------------------
        //  THE WHOLE LOGIN PATH, on the exact save the 12:05 session logged: head 3440 (unicorn,
        //  from the helmet strip), armour 2477, back 2121, legs 2109, feet 2209.
        // -------------------------------------------------------------------------------------
        var dressed = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x710000000000002aUL });

        Console.SetOut(System.IO.TextWriter.Null);

        ZoneWardrobe.RestorePicks(
            dressed,
            new Dictionary<uint, uint> { [1] = 3440, [10] = 2477, [3] = 2121, [5] = 2109, [4] = 2209 },
            new Dictionary<uint, uint>(),
            new Dictionary<uint, uint> { [1] = 2827 });

        Console.SetOut(console);

        bool wearsHelmet = dressed.Outfit.Exists(
            a => a.ItemDefinitionId == 3440
                || a.ModelName.Contains("Unicorn", StringComparison.OrdinalIgnoreCase));
        bool wearsArmour = dressed.Outfit.Exists(a => a.Slot == 100);
        bool wearsPickedPack = dressed.Outfit.Exists(a => a.Slot == 10 && a.ItemDefinitionId == 2121);
        bool wearsLegs = dressed.Outfit.Exists(a => a.Slot == 4 && a.ItemDefinitionId == 2109);
        bool wearsFeet = dressed.Outfit.Exists(a => a.Slot == 5 && a.ItemDefinitionId == 2209);

        check(
            "ROUND 29: the LOGIN DRESS built from a real save (head 3440 helmet, armour 2477, "
                + "back 2121, legs 2109, feet 2209) carries the COSMETICS and none of the three "
                + "loot-gated picks",
            !wearsHelmet && !wearsArmour && !wearsPickedPack && wearsLegs && wearsFeet,
            $"{dressed.Outfit.Count} slot(s): "
                + string.Join(
                    ", ",
                    dressed.Outfit.Select(a => $"{a.Slot}={a.ItemDefinitionId}"))
                + $" | helmet worn {wearsHelmet}, armour slot 100 {wearsArmour}, picked pack "
                + $"{wearsPickedPack}, legs 2109 {wearsLegs}, feet 2209 {wearsFeet}");

        // ... and looting the helmet in the world puts the unicorn on.
        Console.SetOut(System.IO.TextWriter.Null);
        EquipmentAttachment? afterLoot = Reskin(
            dressed, 1, 2170, "Survivor<gender>_Head_Helmet_Motorcycle_Tintable.adr");
        EquipmentAttachment? vestLoot = Reskin(
            dressed, 100, 2604, "Survivor<gender>_Armor_Kevlar_Basic.adr");
        EquipmentAttachment? packLoot = Reskin(
            dressed, 10, 1602, "Survivor<gender>_Back_Backpack_Military.adr");
        Console.SetOut(console);

        // ROUND 34 — same change, on the whole save. Head 3440 (Mask_Unicorn) onto 2170
        // (Helmet_Motorcycle) and armour 2477 (Kevlar_Military) onto 2604 (Kevlar_Basic) are
        // MESH changes and are now declined; back 2121 onto 1602 is the SAME mesh
        // (Back_Backpack_Military.adr both sides), so it still re-tints. That last row is the
        // proof the switch is a rule and not an off button.
        check(
            BackpackModelByDef
                ? "ROUND 34: the SAME save, once the base items are looted, takes only the picks "
                    + "that do not change the MESH - helmet 3440 and vest 2477 declined, pack "
                    + "1602 -> 2121 still transferred (same Back_Backpack_Military.adr)"
                : "ROUND 29: the SAME save, once the base items are looted, wears all three skins "
                    + "- helmet 2170 -> 3440, vest 2604 -> 2477, pack 1602 -> 2121",
            BackpackModelByDef
                ? afterLoot is null && vestLoot is null
                    && packLoot is { AppearanceItemId: 2121 }
                : afterLoot is { AppearanceItemId: 3440 }
                    && vestLoot is { AppearanceItemId: 2477 }
                    && packLoot is { AppearanceItemId: 2121 },
            $"head {(afterLoot is { } h ? $"{h.ItemDefinitionId}->{h.AppearanceItemId} \"{h.ModelName}\"" : "none")}; "
                + $"armour {(vestLoot is { } v ? $"{v.ItemDefinitionId}->{v.AppearanceItemId}" : "none")}; "
                + $"back {(packLoot is { } p ? $"{p.ItemDefinitionId}->{p.AppearanceItemId}" : "none")}");

        // -------------------------------------------------------------------------------------
        //  ROUND 35 - PICKUP -> SKIN, end to end, on the real handlers.
        //
        //  The 19:53 click-test report was "weapons aren't automatically skinning when picking
        //  them up". Three things had to be true and the middle one was not:
        //    1. the pick is recorded and survives a reload  (round 21 accounts - unchanged)
        //    2. the world client is TOLD the pairing        (ad23 - withheld at ClientIsReady
        //       until this round; ZoneWardrobe.SkinItemsAtReady)
        //    3. the gun that arrives wears it               (round 29 held attachment)
        //  This drives ZoneInventory.TryGrant - the same entry a floor pickup, a /give and the
        //  loot fork all take - and asserts 2 and 3 on the packets that come back out.
        // -------------------------------------------------------------------------------------
        const uint ArCategory = 10;                 // the AR-15 strip, PARAM1 6
        uint arSkin = ZoneWardrobe.FirstWeaponSkinIn(ArCategory);
        uint arSkinAccountItem = ZoneWardrobe.WireAccountItemId(arSkin);

        var stock = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x710000000000002bUL });
        var skinned = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x710000000000002cUL });

        Console.SetOut(System.IO.TextWriter.Null);

        ZoneWardrobe.RestorePicks(
            skinned,
            new Dictionary<uint, uint>(),
            new Dictionary<uint, uint> { [ArCategory] = arSkin });

        bool stockGranted = ZoneInventory.TryGrant(stock, ArCategory, 1, out List<byte[]> stockPackets);
        bool skinGranted = ZoneInventory.TryGrant(skinned, ArCategory, 1, out List<byte[]> skinPackets);

        List<byte[]> readyRows = ZoneWardrobe.ReadySkinRows(skinned, "--selftest-render");

        Console.SetOut(console);

        // ad23 = ad | 23 | u32 1 | u32 category | u64 char | u32 accountItem | u8 1  (23 bytes)
        static (uint Category, uint AccountItem)? SkinRow(byte[] p) =>
            p.Length == 23 && p[0] == 0xad && p[1] == 0x23
                ? (BitConverter.ToUInt32(p, 6), BitConverter.ToUInt32(p, 18))
                : null;

        var skinRows = skinPackets.Select(SkinRow).Where(r => r is not null).Select(r => r!.Value).ToList();
        var stockRows = stockPackets.Select(SkinRow).Where(r => r is not null).Select(r => r!.Value).ToList();

        EquipmentAttachment? skinnedHand = skinned.Outfit.Find(a => a.Slot == 7);
        EquipmentAttachment? stockHand = stock.Outfit.Find(a => a.Slot == 7);

        InventoryItem? skinnedGun = skinned.Loadout.Values.FirstOrDefault(
            item => item.ItemDefinitionId == ArCategory);

        bool switchedToFists = ZoneInventoryActions.TrySelectSlot(
            skinned, ZoneLoadout.FistsLoadoutSlot, out List<byte[]> holsterPackets);

        EquipmentAttachment? skinnedBack = skinned.Outfit
            .Where(a => a.Slot != 7 && a.ItemDefinitionId == ArCategory)
            .Select(a => (EquipmentAttachment?)a)
            .FirstOrDefault();

        var readyPairs = readyRows.Select(SkinRow).Where(r => r is not null).Select(r => r!.Value).ToList();
        bool readyNamesTheGun = readyPairs.Exists(
            r => r.Category == ArCategory && r.AccountItem == arSkinAccountItem);

        check(
            "ROUND 35: the catalogue has a real non-default AR-15 skin to test with, and it has "
                + "an ACCOUNT_ITEM_ID the client can resolve",
            arSkin != 0 && arSkin != ArCategory && arSkinAccountItem != 0,
            $"category {ArCategory} -> skin {arSkin} ({GameData.NameOf(arSkin)}) = account item "
                + $"{arSkinAccountItem}");

        check(
            "ROUND 35: ClientIsReady in the WORLD carries the ad23 row that names this player's "
                + "AR-15 skin (the reference's match session sends 21 such rows, packets_1119_53544.log "
                + "L46-L75; ours sent none until this round)",
            ZoneWardrobe.SkinItemsAtReady && readyNamesTheGun,
            $"{readyRows.Count} row(s) at ready; category {ArCategory} -> "
                + $"{readyPairs.FirstOrDefault(r => r.Category == ArCategory).AccountItem} "
                + $"(expect {arSkinAccountItem})");

        check(
            "ROUND 35: PICKING UP an AR-15 sends the ad23 row for its category with the picked "
                + "skin's account item, in front of the ItemAdd (AutoWeaponSkinOnPickup)",
            skinGranted
                && skinRows.Exists(
                    r => r.Category == ArCategory && r.AccountItem == arSkinAccountItem),
            $"granted {skinGranted}, {skinPackets.Count} packet(s), ad23 row(s) "
                + string.Join(", ", skinRows.Select(r => $"{r.Category}->{r.AccountItem}")));

        check(
            "ROUND 35: ... and the gun in the hand wears the SKIN's appearance row, keeping the "
                + "looted item's own definition id (round 29's held attachment, now reachable)",
            skinnedHand is { ItemDefinitionId: ArCategory } hand
                && hand.AppearanceItemId == arSkin
                && hand.ModelName.Length > 0,
            skinnedHand is { } shownHand
                ? $"slot 7 item {shownHand.ItemDefinitionId} appearance "
                    + $"{shownHand.AppearanceItemId} \"{shownHand.ModelName}\""
                : "nothing in equipment slot 7");

        check(
            "ROUND 35: a player who picked NO weapon skin gets the round-34 bytes exactly - no "
                + "ad23 on the pickup, and the stock gun's own appearance",
            stockGranted
                && stockRows.Count == 0
                && stockHand is { ItemDefinitionId: ArCategory, AppearanceItemId: 0 },
            $"granted {stockGranted}, {stockRows.Count} ad23 row(s), hand "
                + (stockHand is { } bare
                    ? $"item {bare.ItemDefinitionId} appearance {bare.AppearanceItemId}"
                    : "empty"));

        check(
            "ROUND 41: holstering a skinned weapon preserves its skin on the passive/back slot "
                + "instead of rebuilding it with appearance 0 (the grey-back regression)",
            switchedToFists
                && skinnedGun is not null
                && skinnedBack is { } back
                && back.AppearanceItemId == arSkin
                && back.ModelName.Length > 0
                && back.ItemGuid == skinnedGun.Guid
                && holsterPackets.Any(p => p is [0x95, 0x02, ..]),
            skinnedBack is { } shownBack
                ? $"slot {shownBack.Slot}, item {shownBack.ItemDefinitionId}, appearance "
                    + $"{shownBack.AppearanceItemId}, guid 0x{shownBack.ItemGuid:x16}, "
                    + $"\"{shownBack.ModelName}\""
                : "no passive attachment");

        check(
            "ROUND 29: ZoneLoadout.IsHelmetMesh now catches Head_Mask_* as well as _Helmet - the "
                + "unicorn survived world entry on 2026-08-22 because it caught neither",
            ZoneLoadout.IsHelmetMesh("Survivor<gender>_Head_Mask_Unicorn.adr")
                && ZoneLoadout.IsHelmetMesh("SurvivorMale_Head_Helmet_Motorcycle_Tintable.adr")
                && !ZoneLoadout.IsHelmetMesh("Survivor<gender>_Head_Hat_BaseballCap.adr")
                && !ZoneLoadout.IsHelmetItem(12, "Survivor<gender>_Head_Hat_BaseballCap.adr"),
            "Head_Mask_Unicorn TRUE, Head_Helmet_Motorcycle TRUE, Head_Hat_BaseballCap FALSE "
                + "(the login outfit's own head row, item 12 IS_ARMOR=0)");
    }

    /// <summary>
    /// The one-line boot statement, so a bisect can be read straight out of the log.
    /// </summary>
    internal static void LogBoot()
    {
        Build();

        Console.WriteLine(
            $"[SKINGATE] PreviewOnlySkinsGated={PreviewOnlySkinsGated} "
                + $"SkinTransfersOnPickup={SkinTransfersOnPickup} "
                + $"WeaponSkinOnHeldWeapon={WeaponSkinOnHeldWeapon} "
                + $"BackpackModelByDef={BackpackModelByDef} — a helmet / backpack / body "
                + "armour / weapon skin is worn only once the base item is LOOTED; the lobby "
                + "character wears cosmetics only; and a pick may re-TINT the looted item but "
                + "never re-MODEL it (round 34: the military backpack was drawing the small "
                + "Mansport bag because pick 2051's mesh was smeared over it)");

        Console.WriteLine(
            $"[SKINGATE] ROUND 35 weapon skins: AutoWeaponSkinOnPickup={AutoWeaponSkinOnPickup} "
                + $"SkinItemsAtReady={ZoneWardrobe.SkinItemsAtReady} "
                + $"SkinItemRowIsCategoryKeyed={ZoneWardrobe.SkinItemRowIsCategoryKeyed} — the "
                + "ad23 SetSkinItem table now goes out at ClientIsReady (the WORLD, not only the "
                + "menu) keyed by CATEGORY with the pick's account item, and a gun arriving in "
                + "the hand restates its own row. That table is the only thing on the reference implementation's "
                + "wire that names a weapon's skin (packets_1119_53544.log L14-L36 and L46-L75); "
                + "no 95 02 for slot 7, no skin field in the 145-B weapon ItemAdd, no skin "
                + "column in the 660-B 87 04 loadout");
    }
}
