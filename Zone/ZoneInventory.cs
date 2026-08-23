using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>One item the player is carrying. Mutable: a stack's count changes in place.</summary>
internal sealed class InventoryItem
{
    public required uint ItemDefinitionId { get; init; }

    public required ulong Guid { get; init; }

    public required uint ContainerSlotId { get; set; }

    public int Count { get; set; }

    /// <summary>
    /// ROUND 29 (shot-itemupdate). The item's <c>currentDurability</c> as the reference tracks it
    /// (<c>baseItem.ts:45</c>): -1 means "never touched" and the writers fall back to the base
    /// value for the definition, exactly as before. Firing a gun takes 5 off it per shot
    /// (<c>handleWeaponFire</c> -> <c>damageItem(weaponItem, 5)</c>, zoneserver.ts:11112-11114)
    /// and the reference tells the client with a 73-byte <c>ClientUpdate.ItemUpdate</c> — see
    /// <c>ZoneCombat.ShotItemUpdate</c>.
    /// </summary>
    public int CurrentDurability { get; set; } = -1;

    /// <summary>
    /// ROUND 22. True for a loadout entry that is a PROJECTION of a worn cosmetic rather than a
    /// real item the client was ever handed an <c>ItemAdd</c> for.
    ///
    /// <para>
    /// It exists for one reason: the login outfit wears a backpack MODEL (item 1355, ITEM_CLASS
    /// 25004, container definition 27, MAX_BULK 1600). Projecting it into loadout slot 12 so the
    /// EQUIPPED panel has a tile is right; letting a wardrobe skin silently become the player's
    /// carrying container and give them 1,600 bulk at spawn is not. Projected items are listed in
    /// <c>SetLoadoutSlots</c> and are invisible to <see cref="CarryContainerItem"/>.
    /// </para>
    /// </summary>
    public bool Projected { get; init; }
}

/// <summary>
/// The carried inventory: one container, the items in it, and the packets that put a picked-up
/// item into the client's inventory window.
///
/// <para>
/// <b>What was broken.</b> The 2026-08-15 in-world session proved streaming and interaction:
/// ground loot rendered, F reached the server, and the entity was removed. Nothing was ever
/// GRANTED, so from the player's side F simply deleted the item. This is the other half.
/// </para>
///
/// <para>
/// <b>The chain, from the reference.</b> <c>ItemObject.OnPlayerSelect</c> (itemobject.ts:186)
/// calls <c>pickupItem</c> (zoneserver.ts:9517), which calls
/// <c>character.lootItem</c> (basefullcharacter.ts:481) and then deletes the world entity.
/// <c>lootItem</c> forks three ways — account item, loadout slot, container — and this port takes
/// the container fork (<c>lootContainerItem</c> :640) for EVERYTHING. Two reasons:
/// </para>
/// <list type="bullet">
/// <item>
/// The loadout fork goes through <c>equipItem</c>. This server has no loadout model to equip
/// into, and law 1 exists because an equip-shaped path is how cosmetics got contaminated before.
/// A rifle sitting in the carried grid instead of the hands is a smaller, visible, honest gap.
/// </item>
/// <item>
/// The container fork is the one that ends in a packet this server can already write correctly —
/// the item element below is the SendSelf <c>items1</c> element, byte-walked and twice proved.
/// </item>
/// </list>
///
/// <para>
/// <b>The container.</b> Retail's KOTK pre-match kit gives the character a Belt Pouch
/// (<c>data/loadouts.ts:43</c>, <c>characterKotkLoadout</c>), so that is the container the world
/// loot lands in — real retail furniture, not an invention. Its numbers come from the reference's
/// own tables and are spelled out on the constants below.
/// </para>
///
/// <para>
/// <b>Deliberately not ported</b> (each is its own wave): stacking a pickup into an existing
/// stack of the same definition (<c>ClientUpdate.ItemUpdate</c>), weapons going to the hands,
/// durability and <c>set_damage</c> functions, dropping, moving, and the whole use-option
/// factory. Grants are additive and one-way.
/// </para>
///
/// <para>
/// <b>Not shipped, and for a reason worth writing down: <c>Reward.AddNonRewardItem</c></b> — the
/// acquisition toast the reference sends alongside every grant (addContainerItem,
/// zoneserver.ts:9662). Its TS id is <c>0x1c02</c>, but the <c>0x1c</c> family has ONLY a base
/// row in <c>out/registrations.md</c> (<c>0x1c 0x0000 cPacketIdRewardBase</c>), its handler
/// <c>FUN_1407e24c0</c> — reached from <c>case 0x1c:</c> in the master dispatcher — is not
/// decompiled in any current artifact, and the packet carries no characterId, so there is no
/// guid at a known offset to infer the header width from. Shipping it would mean guessing a
/// sub-opcode width, which is the single most expensive kind of guess in this project. The
/// pickup SOUND does not depend on it (that is
/// <see cref="ZoneInteraction.PlayWorldCompositeEffect"/>); this would only add the on-screen
/// "you picked up X" line. Decompile <c>FUN_1407e24c0</c> first.
/// </para>
///
/// <para>
/// <b>THE ONE OPEN QUESTION, and the next lever if a granted item does not appear.</b> The client
/// has two inventory datasources and this chain deliberately targets one of them. The CARRYING
/// grid is a flat store at <c>pcData+0xb8c8</c> whose only notify is <c>FUN_140b90290</c>, called
/// from ItemAdd's self path <c>FUN_140632270</c> — that is the path below, and it is why ItemAdd
/// is the packet that makes an item visible rather than merely stored. The per-container PANEL is
/// a different source: <c>Loadouts.LoadoutSlotContainerDataSource</c>
/// (<c>FUN_140b77230</c>) resolves a LOADOUT SLOT's definition to a containerDefinitionId and
/// then to a live container instance, so it renders nothing unless the belt pouch also sits in
/// loadout slot 25 of a <c>SetLoadoutSlots</c> (0x8704).
/// </para>
/// <para>
/// This server's SetLoadoutSlots currently sends one empty slot, and that is left ALONE on
/// purpose: its client self-apply re-derives loadout-backed equipment slots from
/// ClientItemDefinitions and strips any whose MODEL_NAME is empty — the exact mechanism behind
/// the half-dressed-login saga, and slot 25 carries EQUIP_SLOT_ID 11. Adding a slot there to
/// chase an inventory panel could undress the character, which is another wave's ground. So: if
/// the click-test shows items granted in the log but no tile in the window, put the belt pouch in
/// loadout slot 25 — and watch what the character is wearing when you do.
/// </para>
/// </summary>
internal static class ZoneInventory
{
    // ---- the container ---------------------------------------------------------------------

    /// <summary><c>Items.BELT_POUCH</c> (enums.ts:1198). The KOTK kit's carrying container.</summary>
    private const uint BeltPouchItemDefinitionId = 1529;

    /// <summary>
    /// The belt pouch's <c>PARAM1</c>, which for a container item IS its container-definition id
    /// (ServerItemDefinitions.json row 1529 → PARAM1 49). Everything below is that row of
    /// ContainerDefinitions.json, read 2026-08-15:
    /// <c>{"ID":49,"MAXIMUM_SLOTS":9999,"MAX_BULK":100,"MAX_SLOT_BULK":100,...}</c>.
    /// </summary>
    private const uint BeltPouchContainerDefinitionId = 49;

    /// <summary>MAXIMUM_SLOTS. 9999 for container definitions 49 AND 117 (ContainerDefinitions
    /// .json), and 9999 (<c>0f270000</c>) on the capture's wire for the KOTK carrier.</summary>
    private const uint ContainerSlots = 9999;

    private const uint BeltPouchMaxBulk = 100;

    /// <summary>
    /// Loadout 3, slot 25 — resolved the way the reference resolves it, through
    /// LoadoutSlotItemClasses: the belt pouch's ITEM_CLASS is 25013, and the only loadout-3 row
    /// for that class is SLOT 25 (which LoadoutSlots.json confirms as a real slot, EQUIP_SLOT_ID
    /// 11, FLAG_AUTO_EQUIP 1). The container element is keyed on this id client-side, so a wrong
    /// one files the container under a slot the inventory window is not looking at.
    /// </summary>
    private const uint BeltPouchLoadoutSlotId = 25;

    // ---- ROUND 22: the KOTK carrying container ------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the bag the inventory window shows is the KOTK carrying
    /// container the capture declares — item 3156 in loadout slot 43, container definition 117,
    /// 200 bulk. False: round 21's belt pouch (item 1529, slot 25, definition 49, 100 bulk).
    ///
    /// <para>
    /// <b>Capture-proven, in-world session</b> (<c>invdump/inventory_1119_s2c.txt</c> [11], 135 B):
    /// </para>
    /// <code>
    ///   c9 02 00 &lt;ignore&gt; &lt;characterId&gt; 01000000
    ///     2b000000                                   loadoutSlotId = 43
    ///     0212000000000030 75000000 &lt;char&gt; 0f270000  guid / definitionId 117 / slots 9999
    ///     01000000 ...one item...                    the bandage stack
    ///     01 c8000000 1c000000 04000000 01           showBulk / maxBulk 200 / 28 / bulkUsed / limit
    /// </code>
    /// <para>
    /// and the matching <c>8704</c> holds item <b>3156</b> in loadout slot <b>43</b> with exactly
    /// that guid — so <b>the container's guid IS the container item's guid</b>. Item 3156's
    /// <c>PARAM1</c> is 117 and its ITEM_CLASS 25068 is the only class LoadoutSlotItemClasses maps
    /// to loadout-17 slot 43. Three fields, three independent confirmations.
    /// </para>
    /// <para>
    /// The belt pouch (1529, ITEM_CLASS 25013 → slot 25) is still worn — the capture wears both —
    /// it just is not the container the grid is drawn from.
    /// </para>
    /// </summary>
    internal const bool UseKotkCarryContainer = true;

    /// <summary>Item 3156 — the KOTK carrying container, capture-proven in loadout slot 43.</summary>
    private const uint KotkCarryItemDefinitionId = 3156;

    /// <summary>Item 3156's <c>PARAM1</c>. ContainerDefinitions row 117 is
    /// <c>IS_DYNAMIC_BULK 1, MAX_BULK 0</c>, so the sheet cannot supply the capacity — the
    /// capture's wire does. See <see cref="KotkCarryMaxBulk"/>.</summary>
    private const uint KotkCarryContainerDefinitionId = 117;

    /// <summary>Loadout 17, slot 43 — <c>LoadoutSlotItemClasses</c> 17/43/25068.</summary>
    private const uint KotkCarryLoadoutSlotId = 43;

    /// <summary>
    /// 200. Straight off the capture's wire (<c>c8000000</c> at the container's
    /// <c>maxBulk</c>). ContainerDefinitions 117 says <c>MAX_BULK 0, IS_DYNAMIC_BULK 1</c>, i.e.
    /// the server owns the number; this is the number the reference server chose.
    /// </summary>
    private const uint KotkCarryMaxBulk = 200;

    /// <summary>
    /// <c>containerData.unknownDword1</c>. The capture writes <b>28</b> for the KOTK carrier and
    /// this server has always written 0. UNPROVEN in meaning; written the capture's way because
    /// the capture is the authority on the byte. <see cref="ContainerUnknownDword1For"/>.
    /// </summary>
    private const uint KotkCarryUnknownDword1 = 28;

    /// <summary>
    /// <c>LoadoutSlots.BACK</c> for loadout 17 — ITEM_CLASS 25004, which is what every BACKPACK in
    /// the 2017 sheet is (items 144, 2038, 1602… with container definitions 31/22/28 and MAX_BULK
    /// 300 / 1000 / 2000). Slot 43's only occupant in the whole sheet is item 3156, the starter
    /// carrier, so a backpack is a SECOND container and not a replacement for the first.
    /// </summary>
    private const uint BackpackLoadoutSlotId = 12;

    /// <summary>
    /// The loadout slots that can hold a container, best FIRST. This server draws the inventory
    /// window from ONE container, so a worn backpack — which is bigger than the starter carrier in
    /// every row of the sheet — is the one that wins.
    /// </summary>
    private static uint[] CarrySlotPriority =>
        UseKotkCarryContainer
            ? [BackpackLoadoutSlotId, KotkCarryLoadoutSlotId]
            : [BackpackLoadoutSlotId, BeltPouchLoadoutSlotId];

    /// <summary>The DEFAULT carry slot — the one the starter carrier is seeded into and the one
    /// the guards protect. Not necessarily the slot the bag is in right now: see
    /// <see cref="ContainerLoadoutSlotFor"/>.</summary>
    public static uint ContainerLoadoutSlotId =>
        UseKotkCarryContainer ? KotkCarryLoadoutSlotId : BeltPouchLoadoutSlotId;

    /// <summary>True when this item definition IS a container — its <c>PARAM1</c> names a row of
    /// ContainerDefinitions. The belt pouch, the KOTK carrier and every backpack.</summary>
    public static bool IsContainerItem(uint itemDefinitionId)
    {
        uint definition = GameData.Item2017Column(itemDefinitionId, "PARAM1");

        return definition != 0 && GameData.ContainerDefinitions.ContainsKey(definition);
    }

    /// <summary>
    /// The carrying container ITEM for this session: the best container the character is wearing.
    /// Equipping a backpack is what changes the player's capacity, and this is the one place that
    /// decides which bag the window is drawn from.
    /// </summary>
    public static InventoryItem? CarryContainerItem(ZoneSession session)
    {
        foreach (uint slot in CarrySlotPriority)
        {
            if (session.Loadout.TryGetValue(slot, out InventoryItem? item)
                && !item.Projected
                && IsContainerItem(item.ItemDefinitionId))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>The loadout slot the ACTIVE bag is worn in — what
    /// <c>Container.InitEquippedContainers</c> has to declare as its <c>loadoutSlotId</c>.</summary>
    public static uint ContainerLoadoutSlotFor(ZoneSession session)
    {
        foreach (uint slot in CarrySlotPriority)
        {
            if (session.Loadout.TryGetValue(slot, out InventoryItem? item)
                && !item.Projected
                && IsContainerItem(item.ItemDefinitionId))
            {
                return slot;
            }
        }

        return ContainerLoadoutSlotId;
    }

    /// <summary>
    /// <b>ROUND 27 — the container-definition experiment, switchable without a rebuild.</b>
    /// <c>H1Z1_CARRY_CONTAINER_DEF=&lt;n&gt;</c> forces the carrying container's
    /// <c>containerDefinitionId</c> to <c>n</c>; 0 (default) means "use the container item's own
    /// <c>PARAM1</c>", which for the KOTK carrier (item 3156) is <b>117</b>.
    ///
    /// <para>
    /// <b>The hypothesis it exists to test, and why the default did NOT move.</b> The round-26
    /// log analyst found the one measurable divergence between our bag and the reference's: the
    /// reference's bag <c>ItemAdd</c>s carry container definition <b>28</b>, ours <b>117</b>, and
    /// the client's own <c>ContainerDefinitions.txt</c> makes them look very different —
    /// <c>28 = MAX_BULK 2000 / MAX_SLOT_BULK 2000 / IS_DYNAMIC_BULK 0</c> against
    /// <c>117 = MAX_BULK 0 / MAX_SLOT_BULK 0 / IS_DYNAMIC_BULK 1</c>. A zero slot-bulk limit is
    /// exactly the shape that would refuse every "does this fit here" test.
    /// </para>
    /// <para>
    /// <b>It is NOT the context-menu gate, and that is now proven rather than argued.</b> The
    /// right-click menu is built by <c>ItemActionMenu.setItem</c>, which calls exactly one native
    /// with exactly two arguments — <c>UIBindingItem.ItemUseOptionDataSourceUpdate(
    /// item.itemDefinitionId, item.containerOwnerGuid)</c> (InventoryWindow.gfx method 1483) —
    /// and the gate behind it is <c>FUN_1405ba140</c>:
    /// </para>
    /// <code>
    ///   FUN_1405ba140(ownerGuid, &amp;itemDefinitionId):
    ///     if (ownerGuid != SENTINEL &amp;&amp; ownerGuid != pcData[0x18] /* the local player */) {
    ///         owner = entityMgr.find(ownerGuid);  if (!owner) return 0;
    ///         return FUN_1405b8da0(owner + 0xa60, &amp;defId) &gt; 0;
    ///     }
    ///     count = FUN_140b8fdd0(pcData + 0xb8c8, defId);   // hash keyed by ITEM DEFINITION id
    ///     if (count &lt; 1 &amp;&amp; !FUN_1405ab570(pcData + 0xf250, &amp;defId)) return 0;  // account items
    ///     return 1;
    /// </code>
    /// <para>
    /// Two inputs, and <b>neither is a container definition</b> — the whole menu turns on the
    /// item's DEFINITION id having a positive summed stack count in the client's
    /// definition-keyed store at <c>pcData+0xb8c8</c> (filled only by
    /// <c>ClientUpdate.ItemAdd</c>), or the definition being an owned account item. So flipping
    /// 117 to 28 cannot make Shred or Skin appear, and 117 is <b>capture-proven</b> — it is what
    /// the reference implementation's click-proven server puts on the wire for item 3156, alongside
    /// <c>maxBulk 200</c>, which is what <c>IS_DYNAMIC_BULK 1</c> means: the sheet declines to
    /// supply the number and the SERVER owns it. Changing a capture-proven field on a hypothesis
    /// the client's own code refutes would be a regression dressed as a fix.
    /// </para>
    /// <para>
    /// The override stays because the definition is still a live suspect for the <i>move</i>
    /// validator (<c>FUN_1405fddb0</c>), which does read bulk, and one click test can now try 28
    /// with an environment variable instead of a rebuild.
    /// </para>
    /// </summary>
    internal static uint CarryContainerDefinitionOverride { get; } =
        uint.TryParse(
            Environment.GetEnvironmentVariable("H1Z1_CARRY_CONTAINER_DEF"),
            out uint forced)
            ? forced
            : 0u;

    /// <summary>The container definition of whatever is worn in the carry slot — a container
    /// item's <c>PARAM1</c> IS its container definition id.</summary>
    public static uint ContainerDefinitionFor(ZoneSession session)
    {
        if (CarryContainerDefinitionOverride != 0)
        {
            return CarryContainerDefinitionOverride;
        }

        InventoryItem? carrier = CarryContainerItem(session);

        if (carrier is null)
        {
            return UseKotkCarryContainer
                ? KotkCarryContainerDefinitionId
                : BeltPouchContainerDefinitionId;
        }

        uint definition = GameData.Item2017Column(carrier.ItemDefinitionId, "PARAM1");

        return definition != 0
            ? definition
            : UseKotkCarryContainer ? KotkCarryContainerDefinitionId : BeltPouchContainerDefinitionId;
    }

    /// <summary>
    /// How much this session can carry. <c>ContainerDefinitions.MAX_BULK</c> when the sheet has a
    /// number (a real backpack: definition 31 is 300, for example); the capture's 200 for the
    /// dynamic-bulk KOTK carrier; and a LOUD line for anything else, because a silently wrong
    /// capacity shows up as "that item would not fit" and nothing else.
    /// </summary>
    public static uint ContainerMaxBulkFor(ZoneSession session)
    {
        uint definition = ContainerDefinitionFor(session);

        if (GameData.ContainerDefinitions.TryGetValue(definition, out System.Text.Json.JsonElement row)
            && row.TryGetProperty("MAX_BULK", out System.Text.Json.JsonElement max)
            && max.TryGetUInt32(out uint maxBulk)
            && maxBulk > 0)
        {
            return maxBulk;
        }

        if (definition == KotkCarryContainerDefinitionId)
        {
            return KotkCarryMaxBulk;                  // IS_DYNAMIC_BULK 1; the capture says 200
        }

        if (definition == BeltPouchContainerDefinitionId)
        {
            return BeltPouchMaxBulk;
        }

        Console.WriteLine(
            $"[INV] ⚠️ container definition {definition} has no MAX_BULK in ContainerDefinitions "
                + $"and is not one this server has wire evidence for — using {KotkCarryMaxBulk} "
                + "(the capture's KOTK carrier). UNPROVEN.");

        return KotkCarryMaxBulk;
    }

    /// <summary>See <see cref="KotkCarryUnknownDword1"/>.</summary>
    private static uint ContainerUnknownDword1For(ZoneSession session) =>
        UseKotkCarryContainer && ContainerDefinitionFor(session) == KotkCarryContainerDefinitionId
            ? KotkCarryUnknownDword1
            : 0;

    /// <summary>Fallback BULK for an item with no 2016 row. 1 rather than 0: a zero-bulk item
    /// would let the pouch hold an unbounded number of them and the bulk bar would lie.</summary>
    private const uint DefaultItemBulk = 1;

    // ---- guids -----------------------------------------------------------------------------

    /// <summary>
    /// Item guids live in their own nibble, like every other family here — items 0x4 (account
    /// items, equipment), NPCs 0x5, vehicles 0x6, players 0x7, mannequin 0x8, world loot 0xa,
    /// doors 0xb, world vehicles 0xc. 0x3 is free and is what carried inventory uses.
    ///
    /// <para>
    /// The SOE session id is folded in so two clients cannot be handed the same guid for
    /// different items. Layout: nibble 0x3 in bits 60-63, session id in bits 24-55, a per-session
    /// counter in bits 0-23. The counter cannot reach the session id inside one session (16.7
    /// million pickups) and the session id cannot reach the nibble (it is 32 bits at bit 24).
    /// </para>
    /// </summary>
    private const ulong ItemGuidBase = 0x3000000000000000UL;

    /// <summary>
    /// The container is itself an item and needs a guid of its own — the one the item elements
    /// point at through <c>containerGuid</c>. Index 0 is reserved for it, so the first picked-up
    /// item is index 1 and no item can ever collide with its own container.
    ///
    /// <para>
    /// ROUND 22: the answer now comes from the ITEM worn in the carry slot when there is one,
    /// because the capture proves the container's guid IS the container item's guid (loadout slot
    /// 43 holds item 3156 at <c>0x3000000000001202</c> and the container's <c>guid</c> field is
    /// the same number). The reserved index-0 guid is what the starter carrier is minted with, so
    /// the two agree for every session that has not swapped its bag.
    /// </para>
    /// </summary>
    public static ulong ContainerGuidFor(ZoneSession session) =>
        CarryContainerItem(session)?.Guid ?? ItemGuidFor(session, 0);

    /// <summary>
    /// <c>ContainerDefinitions.MAX_BULK</c> for one definition id, or the KOTK carrier's 200 when
    /// the sheet has no number. The per-container form of <see cref="ContainerMaxBulkFor"/>,
    /// needed since round 24 declares more than one container.
    /// </summary>
    private static uint MaxBulkForDefinition(uint definition)
    {
        if (GameData.ContainerDefinitions.TryGetValue(definition, out System.Text.Json.JsonElement row)
            && row.TryGetProperty("MAX_BULK", out System.Text.Json.JsonElement max)
            && max.TryGetUInt32(out uint maxBulk)
            && maxBulk > 0)
        {
            return maxBulk;
        }

        return KotkCarryMaxBulk;
    }

    /// <summary>The item definition the carrying container IS, for the loadout slot that has to
    /// declare it. See <see cref="ContainerLoadoutSlotId"/>.</summary>
    public static uint ContainerItemDefinitionId =>
        UseKotkCarryContainer ? KotkCarryItemDefinitionId : BeltPouchItemDefinitionId;

    /// <summary>Kept for callers written before <see cref="ContainerLoadoutSlotId"/> existed.</summary>
    public static uint LoadoutSlotId => ContainerLoadoutSlotId;

    /// <summary><c>LoadoutIds.CHARACTER</c> (enums.ts:443). The reference's own comment on this
    /// field is "needs to be 3" (character.ts:1419).</summary>
    public const uint CharacterLoadoutId = 3;

    private static ulong ItemGuidFor(ZoneSession session, uint index) =>
        ItemGuidBase | ((ulong)session.Soe.SessionId << 24) | index;

    /// <summary>Mints the next item guid. Was <c>Inventory.Count + 1</c> until items could also
    /// live in a loadout slot, at which point a count over ONE of the two stores would have handed
    /// the same guid to two items. The counter starts at 1, so the first pickup of a session is
    /// unchanged.</summary>
    private static ulong NextItemGuid(ZoneSession session) =>
        ItemGuidFor(session, session.NextItemIndex++);

    /// <summary>The same mint, for the split path in <see cref="ZoneInventoryActions"/> — a split
    /// stack is a NEW item and needs a guid no other item has ever had.</summary>
    public static ulong MintItemGuid(ZoneSession session) => NextItemGuid(session);

    // ---- ROUND 22: the KOTK starter loadout ---------------------------------------------------

    /// <summary>The capture-proven KOTK starter medical item in quick-use slot Q.</summary>
    internal const uint StarterBandageItemDefinitionId = 2423;

    /// <summary>The capture carries one stack of four Field Bandages at spawn.</summary>
    internal const int StarterBandageCount = 4;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the apparel the character is WEARING is projected into
    /// its empty loadout slots so the inventory window's EQUIPPED panel has tiles in it, which is
    /// exactly what the capture's loadout carries (items 2088 / 3711 / 2177 / 2324 in loadout
    /// slots 10 / 13 / 14 / 16) and what the reference does deliberately
    /// (<c>pGetLoadoutSlots</c>'s <c>_kotkWornTiles</c> overlay, character.ts:1395-1409 — "the
    /// client's EQUIPPED tiles come from the LoadoutSlotDefinitionDataSource /
    /// LoadoutSlotItemDataSource join, which needs an itemDefinitionId > 0 in the slot entry").
    ///
    /// <para>
    /// It NEVER overwrites a real occupant, and it deliberately projects APPAREL ONLY. A weapon
    /// projected into a loadout slot would ask the client to resolve a weapon definition for an
    /// item it was never handed — law 5, and the 2026-08-15 stall. Weapons only ever enter the
    /// loadout through the full equip burst, which does send the ItemAdd.
    /// </para>
    /// </summary>
    internal const bool ProjectWornIntoLoadout = true;

    /// <summary>
    /// Fills the loadout with what a KOTK 2017 character starts with, once per session.
    ///
    /// <para>
    /// <b>Sourced from the capture's first in-world inventory burst</b>
    /// (<c>invdump/inventory_1119_s2c.txt</c>, the eight <c>8704</c> packets parsed in
    /// <c>out/wave20260820-r22/inventory/</c>): loadout 17 filling up slot by slot with
    /// </para>
    /// <code>
    ///   slot  7 = item   85  Weapon_Empty.adr   the FISTS
    ///   slot 10 = item 2088  chest              worn apparel
    ///   slot 13 = item 3711  feet               worn apparel
    ///   slot 14 = item 2177  legs               worn apparel
    ///   slot 16 = item 2324  hands              worn apparel
    ///   slot 25 = item 1529  belt pouch
    ///   slot 40 = item 2423  ConsumeItem1       a bandage in the quick-use slot
    ///   slot 43 = item 3156  the carrying container (definition 117, 200 bulk)
    /// </code>
    /// <para>
    /// This server's worn apparel is whatever the player picked in the wardrobe, so the four
    /// apparel rows are projected from <see cref="ZoneSession.Outfit"/> rather than hard-coded.
    /// The fists, the pouch and the carrier are the fixed three.
    /// </para>
    /// <para>
    /// Idempotent and cheap: it runs on the first <c>SetLoadoutSlots</c> of a session and is a
    /// dictionary lookup after that.
    /// </para>
    /// </summary>
    public static void EnsureStarterLoadout(ZoneSession session)
    {
        if (session.StarterLoadoutSeeded)
        {
            // The menu can seed the loadout before the player finishes choosing wardrobe skins.
            // Keep only projected apparel in step with the current outfit; real loot is never
            // replaced. Without this, the inventory tile keeps the old starter definition and a
            // drop/re-pick changes the character back into that old garment.
            var refreshed = new List<string>();
            SyncProjectedApparel(session, refreshed);

            if (refreshed.Count > 0)
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    wardrobe -> projected loadout sync: "
                        + string.Join("; ", refreshed));
            }

            return;
        }

        session.StarterLoadoutSeeded = true;

#pragma warning disable CS0162 // Unreachable when UseKotkLoadout is true — that is the switch.
        if (!ZoneLoadout.UseKotkLoadout)
        {
            // Round 21's shape: the carrying container was the ONLY loadout entry, and it was
            // appended by the writer rather than held in the session. Seed it here so the writer
            // stays a pure reader of session.Loadout in both modes.
            Seed(session, BeltPouchLoadoutSlotId, BeltPouchItemDefinitionId, ItemGuidFor(session, 0));
            return;
        }
#pragma warning restore CS0162

        var seeded = new List<string>();

        if (ZoneLoadout.DeclareFistsSlot)
        {
            Seed(session, ZoneLoadout.FistsLoadoutSlot, ZoneLoadout.FistsItemDefinitionId,
                NextItemGuid(session));
            seeded.Add($"fists {ZoneLoadout.FistsItemDefinitionId}@{ZoneLoadout.FistsLoadoutSlot}");
        }

        // ROUND 35 — USER RULING (c), "5 FOR BINOCULARS". Seeded HERE, before the cosmetic
        // projection below, so that slot 5 can never be taken by anything else and so that the row
        // is inside the very first SetLoadoutSlots the client is sent — which is where the
        // reference implementation's SendSelf carries it (slot 5 = def 1542). See ZoneHotbar for the three-hop
        // key -> action -> slot proof out of the client's own sheets.
        if (ZoneHotbar.SeedStarterBinoculars(session, () => NextItemGuid(session)) is string glasses)
        {
            seeded.Add(glasses);
        }

        // The captured in-world loadout carries item 2423 x4 in slot 40 (ConsumeItem1 / Q).
        // It is a real occupied loadout row, not a bag item; crafting more 2423 then merges into
        // this same stack through the ordinary quick-slot path.
        Seed(
            session,
            ZoneQuickSlots.QuickSlotQ,
            StarterBandageItemDefinitionId,
            NextItemGuid(session),
            count: StarterBandageCount);
        seeded.Add(
            $"bandages {StarterBandageItemDefinitionId}x{StarterBandageCount}"
                + $"@{ZoneQuickSlots.QuickSlotQ}");

        // The carrying container. Index 0 is its reserved guid — see ContainerGuidFor.
        Seed(session, ContainerLoadoutSlotId, ContainerItemDefinitionId, ItemGuidFor(session, 0));
        seeded.Add(
            $"carrier {ContainerItemDefinitionId}@{ContainerLoadoutSlotId} "
                + $"(def {ContainerDefinitionFor(session)}, {ContainerMaxBulkFor(session)} bulk)");

        if (UseKotkCarryContainer)
        {
            // The capture wears the belt pouch AS WELL as the carrier; it is simply not the
            // container the grid draws from.
            Seed(session, BeltPouchLoadoutSlotId, BeltPouchItemDefinitionId, NextItemGuid(session));
            seeded.Add($"pouch {BeltPouchItemDefinitionId}@{BeltPouchLoadoutSlotId}");
        }

#pragma warning disable CS0162 // Unreachable when ProjectWornIntoLoadout is false — that is the switch.
        if (ProjectWornIntoLoadout)
        {
            SyncProjectedApparel(session, seeded);
        }
#pragma warning restore CS0162

        if (session.CurrentLoadoutSlot == 0)
        {
            session.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    starter loadout seeded — loadout {ZoneLoadout.ActiveLoadoutId}, "
                + $"{ZoneLoadout.Slots.Count} slot(s) declared, {session.Loadout.Count} occupied: "
                + string.Join(", ", seeded)
                + $"; current slot {session.CurrentLoadoutSlot} (FISTS)");
    }

    /// <summary>
    /// Makes projected EQUIPPED-panel apparel match <see cref="ZoneSession.Outfit"/>. A wardrobe
    /// pick can happen after the menu's first loadout declaration, so one-shot seeding is not
    /// enough. Existing projected rows retain their guid while their definition changes; real
    /// looted rows (<see cref="InventoryItem.Projected"/> false) always win and are untouched.
    /// </summary>
    private static void SyncProjectedApparel(ZoneSession session, List<string> changes)
    {
        var desired = new Dictionary<uint, EquipmentAttachment>();

        foreach (EquipmentAttachment worn in session.Outfit)
        {
            if (worn.ItemDefinitionId == 0 || IsWeapon(worn.ItemDefinitionId))
            {
                continue;
            }

            uint slot = LoadoutSlotFor(worn.ItemDefinitionId);

            if (slot == 0
                || slot == ZoneLoadout.FistsLoadoutSlot
                || !ZoneLoadout.Slots.Contains(slot))
            {
                continue;
            }

            // Backpack and body-armour wardrobe picks are previews for loot-only equipment.
            if (ZoneLoadout.IsLootOnlyLoadoutSlot(slot))
            {
                continue;
            }

            desired[slot] = worn;
        }

        foreach ((uint slot, InventoryItem existing) in session.Loadout
                     .Where(static pair => pair.Value.Projected)
                     .ToList())
        {
            if (!desired.Remove(slot, out EquipmentAttachment replacement))
            {
                session.Loadout.Remove(slot);
                changes.Add($"removed stale projected {existing.ItemDefinitionId}@{slot}");
                continue;
            }

            if (existing.ItemDefinitionId == replacement.ItemDefinitionId)
            {
                continue;
            }

            session.Loadout[slot] = new InventoryItem
            {
                ItemDefinitionId = replacement.ItemDefinitionId,
                Guid = existing.Guid,
                ContainerSlotId = slot,
                Count = existing.Count,
                CurrentDurability = existing.CurrentDurability,
                Projected = true,
            };

            changes.Add(
                $"updated projected {existing.ItemDefinitionId}->{replacement.ItemDefinitionId}"
                    + $"@{slot} (guid 0x{existing.Guid:x16} preserved)");
        }

        foreach ((uint slot, EquipmentAttachment worn) in desired.OrderBy(static pair => pair.Key))
        {
            if (session.Loadout.ContainsKey(slot))
            {
                continue; // A real looted occupant owns the slot.
            }

            Seed(session, slot, worn.ItemDefinitionId, NextItemGuid(session), projected: true);
            changes.Add($"worn {worn.ItemDefinitionId}@{slot}");
        }
    }

    private static void Seed(
        ZoneSession session,
        uint slot,
        uint itemDefinitionId,
        ulong guid,
        bool projected = false,
        int count = 1)
    {
        if (itemDefinitionId == 0 || session.Loadout.ContainsKey(slot))
        {
            return;
        }

        session.Loadout[slot] = new InventoryItem
        {
            ItemDefinitionId = itemDefinitionId,
            Guid = guid,
            ContainerSlotId = slot,
            Count = Math.Max(count, 1),
            Projected = projected,
        };
    }

    // ---- the loadout fork ----------------------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): a picked-up WEAPON is equipped into a loadout slot and
    /// rendered in the character's right hand, which is the reference's <c>lootItem</c> loadout fork
    /// (basefullcharacter.ts:496-508). False: everything goes to the belt pouch, which is what this
    /// file did from 2026-08-15 to 2026-08-20 and is still the fallback for every item the fork
    /// refuses.
    ///
    /// <para>
    /// It is a switch rather than a rewrite because the fork touches the two mechanisms that have
    /// each cost this project a round: <c>Loadout.SetLoadoutSlots</c>'s wearable-stripping
    /// self-apply (see <see cref="ZoneLoadout"/>), and <c>CreateItem</c>'s refusal of a weapon whose
    /// definition never shipped (see <see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/>).
    /// If a pickup ever stalls the client again, turn this false FIRST and re-test before looking
    /// anywhere else.
    /// </para>
    /// <para>
    /// <b>RE-ENABLED 2026-08-21 (round 21), and the reason matters.</b> Three things changed:
    /// </para>
    /// <list type="number">
    /// <item>
    /// <b>The evidence for disabling it was STALE.</b> The six
    /// "weapon definition not found for weapon ID 6" lines in <c>client/GameMessages.log</c>
    /// are at lines ~9,674 and ~122,047; the 2026-08-20 session starts at line ~610,323. They were
    /// never written by the run that was being diagnosed. The skins regression it was blamed for
    /// has since been root-caused to round 19's full item catalogue (fixed separately with
    /// <c>UseFullCatalogue=false</c>) — a completely different mechanism.
    /// </item>
    /// <item>
    /// <b>Without the fork, a rifle cannot be picked up AT ALL.</b> The M16A4's <c>BULK</c> is
    /// 1500 and the belt pouch's <c>MAX_BULK</c> is 100, so every weapon that falls through to the
    /// container fork is refused with "NO SPACE" and left on the ground. That is not a degraded
    /// experience, it is a whole category of loot that does nothing — measured by
    /// <c>--selftest-world</c>, which is how it was found.
    /// </item>
    /// <item>
    /// <b>The gate that actually matters is still here and still closed.</b> A weapon whose
    /// <c>PARAM1</c> is not in <see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/> is
    /// refused and falls through, so the fork can only ever equip a weapon whose definition this
    /// server puts on the wire.
    /// </item>
    /// </list>
    /// <para>
    /// ⚠️ It is UNTESTED IN A CLICK, and it is the highest-risk single flag in this wave. If a
    /// pickup stalls the client or the wardrobe empties again, turn this false FIRST — a rifle
    /// then goes back to being unpickupable, which is a bad game but a working one.
    /// </para>
    /// <para>
    /// The 2026-08-20 note, kept verbatim: the fork asked <c>CreateItem</c> for weapon ID 6 —
    /// the exact 2026-08-15 stall fingerprint — and the client logged
    /// "weapon definition not found for weapon ID 6" x3, desyncing the ClientPlayerItemManager that
    /// also builds the wardrobe tiles (skins vanished from the menu). Weapon 6's definition still
    /// does not ship. Re-enable only once weapon 6 is in
    /// <see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/> with a client-accepted
    /// definition, or the fork picks an id that is. See HANDOFF round-20 fix note.
    /// </para>
    /// </summary>
    private const bool LoadoutForkEnabled = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 27.</b> True (default): a picked-up item whose ITEM_CLASS names a
    /// QUICK-USE loadout slot (40 = Q, 41 = E) is placed THERE instead of in the bag. False:
    /// round 26, where every medical item went to the pouch and no key could reach it.
    /// See <see cref="ZoneQuickSlots"/>.
    /// </summary>
    private const bool QuickUseForkEnabled = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): <c>ItemAdd</c>'s <c>weaponData</c> tail is written the
    /// reference's way — ONE zero byte for a non-weapon, the full block for a weapon. False:
    /// the full block for everything, which is what this file wrote before 2026-08-20.
    ///
    /// <para>
    /// The true branch is byte-proven. All 16 <c>ClientUpdate.ItemAdd</c> packets in the capture are
    /// 78 bytes — 3 header + 8 characterId + 4 length + a 63-byte body — and 63 is the 62-byte item
    /// element plus exactly one zero byte. The reference's packer says the same thing in source:
    /// <c>packItemWeaponData</c> returns a single boolean when <c>isWeapon</c> is false
    /// (shared.ts:1507). Ours wrote 32 bytes there for every item, making every ItemAdd 109 bytes.
    /// </para>
    /// <para>
    /// ⚠️ The WEAPON branch is NOT proven — the capture never adds a weapon — and it is
    /// <see cref="ZoneSendSelf"/>'s byte-walked 40-byte block, not this file's old 32-byte one:
    /// that copy was missing the two trailing array counts (<c>character_stats1</c>,
    /// <c>unk_array_221</c>). If a picked-up rifle is the one item that fails to appear, this tail
    /// is the first suspect and the 62-byte element in front of it is not.
    /// </para>
    /// </summary>
    private const bool ReferenceWeaponDataTail = true;

    /// <summary><c>ItemTypes.WEAPON</c> (enums.ts) — the value <c>isWeapon</c> tests
    /// <c>ITEM_TYPE</c> against (zoneserver.ts:8823).</summary>
    private const uint WeaponItemType = 26;

    /// <summary><c>LOADOUT_CONTAINER_ID</c> (utils/constants.ts:25). An <c>ItemAdd</c> that names
    /// this as its container definition — with a container guid of all-ones — is how the client is
    /// told the item is EQUIPPED in a loadout slot rather than sitting in a bag. Byte-proven: every
    /// captured equip writes <c>containerGuid=0xffffffffffffffff, containerDefinitionId=101,
    /// containerSlotId=&lt;loadout slot&gt;</c>.</summary>
    private const uint LoadoutContainerDefinitionId = 101;

    /// <summary>The container guid a loadout-equipped item carries. All-ones, from the capture —
    /// NOT zero, which is a value the client range-checks.</summary>
    private const ulong NoContainerGuid = 0xFFFFFFFFFFFFFFFFUL;

    /// <summary><c>ITEM_TYPE == 26</c>, the reference's own <c>isWeapon</c> test.</summary>
    public static bool IsWeapon(uint itemDefinitionId) =>
        GameData.Item2017Column(itemDefinitionId, "ITEM_TYPE") == WeaponItemType;

    /// <summary>
    /// The loadout slot this item class occupies in loadout 3, resolved exactly as the reference's
    /// <c>getLoadoutSlot</c> does (zoneserver.ts) — the FIRST <c>LoadoutSlotItemClasses</c> row
    /// whose <c>ITEM_CLASS</c> matches and whose <c>LOADOUT_ID</c> is 3. 0 when the item has no
    /// loadout home, which is the reference's own "not equippable" answer.
    ///
    /// <para>
    /// For the M16A4 (item 68, ITEM_CLASS 4096) the loadout-3 rows are SLOT 1, 3, 4 and 15, and the
    /// first is 1 — <c>LoadoutSlots.PRIMARY</c>. It is emphatically NOT slot 7: that is
    /// <c>FISTS</c>. See <see cref="ZoneLoadout.FistsLoadoutSlot"/>.
    /// </para>
    /// </summary>
    private static uint LoadoutSlotFor(uint itemDefinitionId, IReadOnlySet<uint>? occupied = null)
    {
        uint first = 0;

        // ROUND 27. An item answers to MORE THAN ONE ITEM_CLASS. The ITEM_CLASS column is only the
        // first; the client's own ItemClassMappings sheet gives it the rest, and for every medical
        // item in the game the column says 16053 — a 190-row generic bucket that no loadout slot in
        // any loadout accepts — while the mapping says 25009 (slot 41, E) or 25080 (slot 40, Q).
        // Reading the column alone is why a first aid kit could only ever reach the bag.
        // See ZoneQuickSlots.ClassesOf.
        foreach (uint itemClass in ZoneQuickSlots.ClassesOf(itemDefinitionId))
        {
            uint answer = LoadoutSlotForClass(itemClass, occupied, ref first);
            if (answer != 0)
            {
                return answer;
            }
        }

        return occupied is null ? first : 0;
    }

    /// <summary>One pass of <see cref="LoadoutSlotFor"/> over a single ITEM_CLASS. Returns the
    /// first FREE slot of that class, 0 if there is none, and records the first slot of the class
    /// (free or not) in <paramref name="first"/> so the occupancy-blind caller still gets the
    /// reference's own <c>getLoadoutSlot</c> answer.</summary>
    private static uint LoadoutSlotForClass(
        uint itemClass, IReadOnlySet<uint>? occupied, ref uint first)
    {
        if (itemClass == 0)
        {
            return 0;
        }

        foreach (System.Text.Json.JsonElement row in GameData.LoadoutSlotItemClasses)
        {
            if (!row.TryGetProperty("ITEM_CLASS", out System.Text.Json.JsonElement rowClass)
                || !rowClass.TryGetUInt32(out uint value) || value != itemClass)
            {
                continue;
            }

            if (!row.TryGetProperty("LOADOUT_ID", out System.Text.Json.JsonElement rowLoadout)
                || !rowLoadout.TryGetUInt32(out uint loadoutId)
                || loadoutId != ZoneLoadout.ActiveLoadoutId)
            {
                continue;
            }

            if (!row.TryGetProperty("SLOT", out System.Text.Json.JsonElement rowSlot)
                || !rowSlot.TryGetUInt32(out uint slot) || slot == 0)
            {
                continue;
            }

            // The FISTS slot is never a destination for loot. It is where item 85
            // (Weapon_Empty.adr) lives and dropping a rifle in it is the trap this file names.
            if (slot == ZoneLoadout.FistsLoadoutSlot)
            {
                continue;
            }

            if (first == 0)
            {
                first = slot;
            }

            // getAvailableLoadoutSlot: prefer a free one over the reference's first match, so a
            // second rifle goes to SECONDARY rather than replacing the primary in silence.
            if (occupied is null || !occupied.Contains(slot))
            {
                return slot;
            }
        }

        return 0;
    }

    /// <summary>
    /// The reference's <c>lootItem</c> loadout fork, for WEAPONS only.
    ///
    /// <para>
    /// <b>What the reference does and what this deliberately does differently.</b> The reference
    /// equips into the item's loadout slot and, because that slot is not the character's
    /// <c>currentLoadoutSlot</c> (which starts at FISTS 7), renders it in a PASSIVE equipment slot —
    /// the rifle appears slung on the back and the player presses 1 to draw it. This server has no
    /// <c>Loadout.SelectSlot</c> handler yet, so a slung rifle would be unreachable; instead the
    /// equipped weapon is made the current slot, which is what makes the equipment slot resolve to
    /// <c>ACTIVE_EQUIP_SLOT_ID</c> = 7 (RHand) and puts it IN HANDS. Both halves are the
    /// reference's own logic (basefullcharacter.ts:329-337); only the choice of current slot is
    /// ours, and it is one line.
    /// </para>
    /// <para>
    /// <b>Four gates, each one a scar.</b> A candidate must (1) be a weapon by <c>ITEM_TYPE</c>,
    /// (2) carry <c>FLAG_CAN_EQUIP</c>, (3) resolve to a real loadout-3 slot that is not FISTS and
    /// to a non-empty MODEL_NAME — an empty model is what the SetLoadoutSlots self-apply strips,
    /// and it is the half-dressed-login mechanism — and (4) name a weapon definition this server
    /// ACTUALLY SHIPS. Gate 4 is the 2026-08-15 stall: an item naming weapon id 6 before the
    /// definitions packet was framed correctly made <c>CreateItem</c> fail and the client never
    /// reached ClientIsReady #2, with no error line anywhere. Anything that fails a gate falls
    /// through to the belt pouch, unchanged.
    /// </para>
    /// </summary>
    private static bool TryEquipToLoadout(
        ZoneSession session,
        uint itemDefinitionId,
        int count,
        out List<byte[]> packets,
        int groundMagazine = -1)
    {
        packets = [];

        EnsureStarterLoadout(session);

        if (!IsWeapon(itemDefinitionId))
        {
            return false;
        }

        if (GameData.Item2017Column(itemDefinitionId, "FLAG_CAN_EQUIP") == 0)
        {
            return false;
        }

        uint slot = LoadoutSlotFor(itemDefinitionId, new HashSet<uint>(session.Loadout.Keys));
        if (slot == 0)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    weapon {itemDefinitionId} has no free loadout-3 slot "
                    + "— falling back to the belt pouch");
            return false;
        }

        // A HELD weapon uses ACTIVE_EQUIP_SLOT_ID (7 = RHand) and nothing else — the fork below
        // makes this slot the current one, and `equipItem` picks ACTIVE precisely when the slot
        // being filled IS the current slot. PASSIVE is the slung position and belongs to
        // RenderEquipmentSlotFor, which is for WEARABLES.
        uint equipmentSlot = GameData.Item2017Column(itemDefinitionId, "ACTIVE_EQUIP_SLOT_ID");
        string modelName = GameData.ModelNameOf(itemDefinitionId);

        if (equipmentSlot == 0 || modelName.Length == 0)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    weapon {itemDefinitionId} has ACTIVE_EQUIP_SLOT_ID "
                    + $"{equipmentSlot} / model \"{modelName}\" — nothing to render, falling back "
                    + "to the belt pouch");
            return false;
        }

        uint weaponDefinitionId = GameData.Item2017Column(itemDefinitionId, "PARAM1");
        if (!ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Contains(weaponDefinitionId))
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    ⚠️ weapon {itemDefinitionId} needs weapon definition "
                    + $"{weaponDefinitionId}, which this server does not ship "
                    + $"({string.Join(",", ZoneWeaponDefinitions.ShippedWeaponDefinitionIds)}). "
                    + "Equipping it would make ClientPlayerItemManager::CreateItem fail SILENTLY "
                    + "— falling back to the belt pouch");
            return false;
        }

        var item = new InventoryItem
        {
            ItemDefinitionId = itemDefinitionId,
            Guid = NextItemGuid(session),
            ContainerSlotId = slot,          // the LOADOUT slot, which is what goes on the wire
            Count = Math.Max(count, 1),
        };

        session.Loadout[slot] = item;
        session.CurrentLoadoutSlot = slot;   // ... which is what puts it in the HANDS, not slung

        // ROUND 29 - DELIVERABLE 3. "weapon skins are their own system" was true and was also the
        // bug: nothing ever crossed from that system onto a looted gun, so a player who had bought
        // and clicked an AR-15 skin picked up a stock AR-15. The held attachment now asks
        // session.WeaponSkins for this gun's CATEGORY (10 AR-15, 2229 AK, 83 machete ...) and
        // wears the skin's _3P mesh + appearance row when one is selected, keeping the base item's
        // id and guid so the hotbar tile and the item manager still name the gun that was looted.
        // INFERRED: no skinned weapon exists in the capture. Off: ZoneSkinGating.WeaponSkinOnHeldWeapon.
        var attachment =
            // itemGuid deliberately left 0: the attachment keeps this server's synthesised
            // GuidBase + definition id, which is what every 0x9501 has always carried.
            ZoneWardrobe.HeldWeaponSkin(session, equipmentSlot, itemDefinitionId)
            ?? new EquipmentAttachment(
                equipmentSlot,
                itemDefinitionId,
                0,                           // no DynamicAppearance tint: a BASE weapon has none.
                                             // See ZoneCharacterEquipment.ShaderGroupFor.
                modelName,
                GameData.TextureAliasOf(itemDefinitionId));

        // The rendered outfit is the session's, so the held weapon has to be recorded there too —
        // otherwise the next full SetCharacterEquipment (a dress heal, a wardrobe close, a world
        // transfer) would put the login rifle back in the character's hand.
        int existing = session.Outfit.FindIndex(a => a.Slot == equipmentSlot);
        if (existing >= 0)
        {
            session.Outfit[existing] = attachment;
        }
        else
        {
            session.Outfit.Add(attachment);
        }

        // The reference's own order, and the capture's: delete, add, loadout, equipment-slot
        // (basefullcharacter.ts:405-435). Loadout BEFORE the visual writer — law 2.
        // ROUND 24 (r24-kotk-containers): the magazine this gun was lying on the floor with, stated
        // before the ItemAdd is built - WriteWeaponDataTail reads it back out of ZoneCombat, and
        // without this it falls back to StartWeaponsLoaded and reports a full clip for every gun
        // in the world. This is the HANDS fork, which is the fork a rifle actually takes.
        if (groundMagazine >= 0)
        {
            ZoneCombat.SeedGroundWeaponMagazine(session, item.Guid, itemDefinitionId, groundMagazine);
        }

        // ROUND 35 — "weapons aren't automatically skinning when picking them up". The one
        // packet on the reference implementation's wire that says which skin a weapon definition wears, stated
        // again in front of the ItemAdd that materialises this gun. Null (and no byte on the
        // wire) unless this player has actually picked a skin for the category. See
        // ZoneWardrobe.WeaponSkinRowFor / ZoneSkinGating.AutoWeaponSkinOnPickup.
        byte[]? skinRow = ZoneWardrobe.WeaponSkinRowFor(session, itemDefinitionId);

        byte[] delete = ItemDelete(session.Character.CharacterId, item.Guid);
        byte[] add = ItemAdd(session, item, NoContainerGuid, LoadoutContainerDefinitionId);
        byte[] loadout = ZoneLoadout.SetLoadoutSlots(session);
        byte[] equipment = ZoneCharacterEquipment.SetSlot(
            session.Character.CharacterId, item.Guid, attachment,
            session.Character.ModelGender);   // ROUND 22 — dress the wearer's own body

        if (skinRow is not null)
        {
            packets.Add(skinRow);
        }

        packets.AddRange([delete, add, loadout, equipment]);

        // ROUND 24 equipment-resend hook (one line). The full 0x9501 summary LAST, after the
        // per-slot 0x9502 — the reference implementation's capture order, and the fix for the lone-0x9502 rebuild
        // that put the 18:05 player back in the reference's underwear (59 "Invalid Attachment Group load").
        // SetLoadoutSlots above has just stripped every loadout-backed wearable slot client-side.
        packets.AddRange(
            ZoneCharacterEquipment.SummaryAfterSlot(session, $"equipped weapon {itemDefinitionId}"));

        Console.WriteLine(
            $"[LOOT] {session.Remote}    EQUIPPED weapon {itemDefinitionId} "
                + $"(\"{modelName}\", weapon def {weaponDefinitionId}) guid=0x{item.Guid:x16} "
                + $"-> loadout slot {slot}, current slot {slot}, equipment slot {equipmentSlot} "
                + $"— ItemDelete {delete.Length} B + ItemAdd {add.Length} B + SetLoadoutSlots "
                + $"{loadout.Length} B + SetCharacterEquipmentSlot {equipment.Length} B");

        return true;
    }

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the FIRST helmet / backpack / body armour a player picks
    /// up is worn immediately instead of going into the bag. False: everything goes to the bag,
    /// which is the pre-round-21 behaviour.
    ///
    /// <para>
    /// This is retail behaviour on 2017 KOTK and it is also what makes armour VISIBLE — an item
    /// sitting in a bag renders nowhere. It is deliberately a different mechanism from
    /// <see cref="LoadoutForkEnabled"/>, which is off: that fork is for WEAPONS, and a weapon is
    /// the one thing that can ask <c>CreateItem</c> for a definition the client does not have
    /// (the weapon-6 stall). A wearable names no weapon definition at all, so this path cannot
    /// reproduce that failure — which is why it can be on while the weapon fork is off.
    /// </para>
    /// </summary>
    private const bool AutoEquipWearablesEnabled = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 34 (default ON). THE SECOND HALF OF "I DROPPED IT AND COULD NOT PICK
    /// IT UP AGAIN".</b>
    ///
    /// <para>
    /// True: <see cref="ZoneSession.AutoEquipped"/> is released for a loadout slot as soon as that
    /// slot is empty, so the next helmet / vest / pack the player walks over goes ON THE BODY
    /// again. False: rounds 22-33 — the set was a one-way latch and a slot could be auto-equipped
    /// into exactly once per session, for ever.
    /// </para>
    /// <para>
    /// <b>Why it is the bug.</b> Auto-equip is the only way a wearable ever gets worn on this
    /// server, and it is also the only way most wearables can be PICKED UP at all: helmet 250
    /// bulk, vest 500, military pack 500, against a starter carrier of
    /// <see cref="KotkCarryMaxBulk"/> = 200. With the latch set, the second pickup fell through to
    /// <see cref="TryGrant"/>'s bag path, failed the bulk test, and logged
    /// <c>NO SPACE for item 2271 x1 (500 bulk); the bag holds 0/200 — left on the ground</c>. The
    /// 18:55 player dropped body armour 2271 out of loadout slot 38 (server.log L5891-5894) and
    /// then could not take it back, which is exactly this.
    /// </para>
    /// <para>
    /// The rule the latch existed for survives untouched, because it was never the latch: "a
    /// second helmet goes to the bag rather than swapping the one you are wearing" is the
    /// OCCUPANCY test, and that still runs first and still refuses.
    /// </para>
    /// </summary>
    private const bool ReEquipAfterSlotEmpties = true;

    /// <summary>
    /// The item classes this server will auto-equip on pickup: helmet, body armour, backpack and
    /// belt pouch. Values from the reference's own <c>ItemClasses</c> enum and its
    /// <c>LoadoutSlotItemClasses.json</c> rows for loadout 3 —
    /// 25000 → slot 11 (HEAD), 25041 <c>BODY_ARMOR</c> → slot 38 (ARMOR),
    /// 25004 <c>BACKPACKS</c> → slot 12 (BACK), 25013 <c>POUCHES</c> → slot 25 (BELT).
    ///
    /// <para>
    /// <b>Deliberately NARROWER than the reference.</b> The reference has no auto-equip function
    /// at all: <c>lootItem</c> equips ANY item whose <c>getAvailableLoadoutSlot</c> resolves —
    /// weapons, shirts, trousers, boots, everything (basefullcharacter.ts:481-509). Two of those
    /// are excluded here for reasons this project has already paid for:
    /// </para>
    /// <list type="bullet">
    /// <item><b>Weapons</b> — they name a weapon definition, and a definition the client does not
    /// have is the weapon-6 stall that wiped the wardrobe twice. They stay on
    /// <see cref="LoadoutForkEnabled"/>, which is OFF.</item>
    /// <item><b>Clothing</b> (chest 25002, legs 25003, footwear 25005) — equipping those rewrites
    /// the character's visible composite, and the composite is the exact thing that is currently
    /// regressed (skins missing from the wardrobe, another agent's wave). Adding a second writer
    /// to it this round would make that bug harder to find, not easier.</item>
    /// </list>
    /// <para>
    /// The three the brief names — backpack, helmet, armour — are all in, plus the pouch, because
    /// a bigger bag is the one pickup that changes what the player can carry. Widening this array
    /// to the reference's full behaviour is a one-line change once the composite is trusted again.
    /// </para>
    /// </summary>
    private static readonly uint[] AutoEquipItemClasses = [25000, 25041, 25004, 25013];

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 38 (r38-autowear, default ON). "IF I HAVE NO SHIRT OR TROUSERS ON AND
    /// I PICK ONE UP OFF THE FLOOR I SHOULD AUTOMATICALLY WEAR IT."</b>
    ///
    /// <para>
    /// True: a picked-up garment — shirt, trousers, boots, gloves, face wrap, eyewear (every
    /// <c>ITEM_CLASS</c> in <see cref="ApparelItemClasses"/>) — goes ON THE BODY when its loadout
    /// slot is empty, through the same path that has dressed helmets, vests and packs since round
    /// 22. False: rounds 22-37 — clothing was deliberately left out of
    /// <see cref="AutoEquipItemClasses"/> while the composite was distrusted, so every garment went
    /// to the bag. That exclusion is what the 22:31 click test shows (click-5 server.log L2131-2278:
    /// the player drops the reference's bandana 2261 out of slot 28 and the reference's shirt 2071 out of slot 10, picks
    /// both straight back up, and both land <c>granted ... slot=1 bulk=10</c> / <c>slot=2
    /// bulk=50</c> in the bag — still bare-chested).
    /// </para>
    /// <para>
    /// <b>The oracle.</b> The reference's <c>lootItem</c> has one test — <c>if
    /// (this.getAvailableLoadoutSlot(server, itemDefId)) equipItem(...)</c> — and no "is this
    /// clothing" clause anywhere (basefullcharacter.ts:481-509), so on the captured reference server a shirt
    /// picked up into a free chest slot is worn, not bagged. the reference wire for a garment going on is
    /// the per-slot run of the reference's wardrobe rebuild (menu-wardrobe-report §2.2, packets_1119_53544.log
    /// L426-440): <c>11 04 | 11 02 | 87 04 | a1 05 | 95 02</c> — ItemDelete, ItemAdd, the
    /// loadout, the ability manager, the slot dress. A garment is ITEM_TYPE 43 with a PARAM1
    /// container (shirt 21, trousers 29), so the container list is restated too, exactly as the
    /// TS-1087 backpack pickup does it (<c>11 04 | c9 02 | 11 02 | 87 04 | 95 02</c>,
    /// refsessions/20260821-193623 19:37:48.929). The helmet / vest / pack chain is untouched;
    /// the <c>a1 05</c> is added for apparel only, because that is where the reference wire carries it.
    /// </para>
    /// <para>
    /// <b>Occupancy is stricter for clothing than for a helmet.</b> A PROJECTED cosmetic tile in
    /// slot 11 is a wardrobe cap and a looted helmet is allowed to cover it (round 22). A projected
    /// shirt in slot 10 IS a shirt on the body — and since round 35 it is a real, declared,
    /// droppable item — so for apparel a projected occupant counts as occupied and the second
    /// shirt goes to the bag. "If I have no shirt on" is the whole of the condition.
    /// </para>
    /// </summary>
    internal const bool AutoWearPickedUpClothing = true;

    /// <summary>
    /// The apparel classes, from the loadout-3 rows of <c>LoadoutSlotItemClasses.json</c> and
    /// this client's <c>ClientItemDefinitions.txt</c> (PASSIVE_EQUIP_SLOT_ID in brackets):
    /// 25002 chest → slot 10 [3], 25003 legs → 14 [4], 25005 footwear → 13 [5], 25008 hands → 16
    /// [2], 25040 face → 28 [28], 25045 eyewear → 29 [29]. the reference implementation's drops and shreds are
    /// 2109 (25003), 3529 (25002), 2324 (25008) and 2323 (25040); the 22:31 player's were 2071
    /// (25002) and 2261 (25040). NOT in the list: 25039 / 25077 (hair, equipment slot 27 — not a
    /// garment and never on the floor), 25053 (one row, slot 104) and 25079 (one row, a Weapon).
    /// </summary>
    internal static readonly uint[] ApparelItemClasses = [25002, 25003, 25005, 25008, 25040, 25045];

    /// <summary>True when the item's <c>ITEM_CLASS</c> is one of <see cref="ApparelItemClasses"/>.</summary>
    public static bool IsApparel(uint itemDefinitionId) =>
        ApparelItemClasses.Contains(GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS"));

    /// <summary>
    /// First-pickup auto-equip for WEARABLES — helmet, backpack, body armour, and (round 38)
    /// clothing.
    ///
    /// <para>
    /// Gates, in order, and every one of them is "do not repeat a known failure":
    /// </para>
    /// <list type="number">
    /// <item>The switch.</item>
    /// <item>Not a weapon. Weapons go through <see cref="TryEquipToLoadout"/> and its weapon-
    /// definition gate; this path must never touch one, because the only way to desync the
    /// client's item manager is to name a weapon definition it lacks.</item>
    /// <item><c>FLAG_CAN_EQUIP</c>.</item>
    /// <item>An <c>ITEM_CLASS</c> in <see cref="AutoEquipItemClasses"/>, and a real loadout-3
    /// slot for it.</item>
    /// <item>The slot is EMPTY, and this session has not already auto-equipped into it. FIRST
    /// pickup only: walking over a second helmet must fill the bag, not silently swap the one
    /// being worn for a worse one.</item>
    /// <item>A non-empty <c>MODEL_NAME</c> and a real <c>ACTIVE_EQUIP_SLOT_ID</c>. An attachment
    /// with an empty model is what <c>SetLoadoutSlots</c>' self-apply STRIPS, and that is the
    /// half-dressed-login mechanism this project has already paid for once.</item>
    /// </list>
    /// <para>
    /// Packet order is <c>equipItem</c>'s and law 3's at once — ItemDelete, ItemAdd,
    /// SetLoadoutSlots, and the visual LAST.
    /// </para>
    /// </summary>
    private static bool TryAutoEquipWearable(
        ZoneSession session, uint itemDefinitionId, int count, out List<byte[]> packets)
    {
        packets = [];

#pragma warning disable CS0162 // Unreachable when the switch is false — that is the switch.
        if (!AutoEquipWearablesEnabled || IsWeapon(itemDefinitionId))
        {
            return false;
        }
#pragma warning restore CS0162

        if (GameData.Item2017Column(itemDefinitionId, "FLAG_CAN_EQUIP") == 0)
        {
            return false;
        }

        uint itemClass = GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS");

        // ROUND 38 — CLOTHING. The reference's lootItem equips anything with a free loadout slot;
        // this list was narrowed to helmet / vest / pack / pouch in round 22 while the composite
        // was distrusted, and the 22:31 session shows the cost: a dropped shirt picked back up
        // went to the bag. See AutoWearPickedUpClothing.
#pragma warning disable CS0162 // const off-switch
        bool apparel = AutoWearPickedUpClothing && ApparelItemClasses.Contains(itemClass);
#pragma warning restore CS0162

        if (!AutoEquipItemClasses.Contains(itemClass) && !apparel)
        {
            return false;
        }

        uint slot = LoadoutSlotFor(itemDefinitionId);
        if (slot == 0)
        {
            return false;
        }

        // ROUND 22: a PROJECTED cosmetic tile does not count as an occupant. Without this, the
        // wardrobe cap projected into loadout slot 11 would make the first real helmet the player
        // ever walks over unwearable, for ever, in silence.
        //
        // ROUND 38: ...except for CLOTHING. A projected shirt is a shirt on the body (and since
        // round 35 a real, declared, droppable item), so a second shirt goes to the bag — "if I
        // have no shirt on" is the user's whole condition. The helmet rule above is unchanged.
        bool projectedOccupant =
            session.Loadout.TryGetValue(slot, out InventoryItem? sitting) && sitting.Projected;

        if (session.Loadout.ContainsKey(slot) && (!projectedOccupant || apparel))
        {
            if (apparel)
            {
                Console.WriteLine(
                    $"[LOOT] {session.Remote}    clothing {itemDefinitionId} — loadout slot {slot} "
                        + $"is already worn ({sitting!.ItemDefinitionId}"
                        + (projectedOccupant ? ", the wardrobe outfit" : string.Empty)
                        + "); the garment goes to the bag (AutoWearPickedUpClothing: an EMPTY "
                        + "slot is worn, an occupied one is not)");
            }

            return false;
        }

        // ROUND 34 — THE LATCH HAS TO BE RELEASED WHEN THE SLOT EMPTIES. See
        // ReEquipAfterSlotEmpties: session.AutoEquipped was a one-way latch, so the SECOND time a
        // player picked up a vest — including the vest they had just dropped — auto-equip was
        // refused and the item fell through to the bag, where a 500-bulk vest cannot fit in the
        // 200-bulk starter carrier. The pickup then said "NO SPACE ... left on the ground", which
        // from the chair is "I dropped it and I could not pick it up again".
        //
        // The rule the latch was written for is unharmed: "a second helmet goes to the bag, it
        // does not swap the one you are wearing" is the OCCUPANCY test above, and that still runs
        // first. This only says that an EMPTY slot is an empty slot however it got that way.
#pragma warning disable CS0162 // const off-switch
        if (ReEquipAfterSlotEmpties)
        {
            session.AutoEquipped.Remove(slot);
        }
#pragma warning restore CS0162

        if (!session.AutoEquipped.Add(slot))
        {
            return false;
        }

        // ⚠️ ROUND 22 — THIS USED TO READ ACTIVE_EQUIP_SLOT_ID AND THAT IS ZERO FOR EVERY
        // WEARABLE IN THE 2017 SHEET. Helmet 2827: ACTIVE 0, PASSIVE 1. Kevlar 2604: ACTIVE 0,
        // PASSIVE 100. Backpack 2038: ACTIVE 0, PASSIVE 10. So this method bailed on its own
        // zero-check for every helmet, every vest and every backpack in the game, and auto-equip
        // has never once fired since it was written — silently, because the item then fell
        // through to the bag with a log line indistinguishable from a normal pickup.
        // See RenderEquipmentSlotFor.
        uint equipmentSlot = RenderEquipmentSlotFor(itemDefinitionId, slot);

        // ROUND 38 — a GARMENT's mesh comes off the wardrobe's ladder, not the item sheet alone.
        // The 2017 ClientItemDefinitions row of every KOTK garment (2071, 2109, 3529, 2889, 86,
        // 92 ...) has an EMPTY MODEL_NAME; the wardrobe dresses those from the 2016 definitions
        // and the appearance table (ZoneWardrobe.MeshOf, round 23's three-source ladder), and a
        // shirt picked up off the floor must wear the same mesh it wore before it was dropped.
        // The sheet-only read stays for the helmet / vest / pack path, byte-frozen.
        // KOTK recipe armour (3378) is one of the rows whose two item sheets leave MODEL_NAME
        // blank while ITEM_APPEARANCE_DEFINITIONS names its real worn mesh. Use the same
        // three-source resolver for every wearable; for ordinary helmets/packs it returns the
        // exact sheet model, while crafted Makeshift Armor can finally auto-equip and render.
        string modelName = ZoneWardrobe.MeshOf(
            itemDefinitionId,
            apparel ? "auto-worn garment" : "auto-worn wearable",
            log: false);

        if (equipmentSlot == 0 || modelName.Length == 0)
        {
            if (apparel)
            {
                Console.WriteLine(
                    $"[LOOT] {session.Remote}    clothing {itemDefinitionId} cannot be worn — "
                        + $"equipment slot {equipmentSlot}, mesh \"{modelName}\" (no row in the "
                        + "2017 sheet, the 2016 definitions or the appearance table); it goes to "
                        + "the bag");
            }

            // Give the slot back — this item could not be worn, but the next one of its kind
            // might be, and refusing forever because of one bad row would be a silent downgrade.
            session.AutoEquipped.Remove(slot);
            return false;
        }

        var item = new InventoryItem
        {
            ItemDefinitionId = itemDefinitionId,
            Guid = NextItemGuid(session),
            ContainerSlotId = slot,
            Count = Math.Max(count, 1),
        };

        if (projectedOccupant)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    auto-equip covers the projected cosmetic tile "
                    + $"{session.Loadout[slot].ItemDefinitionId} in loadout slot {slot}");
        }

        session.Loadout[slot] = item;

        // ROUND 29 - DELIVERABLE 2, THE SKIN TRANSFER. The helmet / pack / plate the player just
        // walked over is what the wardrobe pick has been waiting for: if a preview-only pick is
        // held back for this equipment slot and this base item is of its class, the attachment
        // wears the SKIN's mesh, alias and appearance row while keeping the LOOTED item's
        // definition id and guid - so the loadout, the item manager, ClearEquipmentFor and the
        // hotbar are all untouched, and only the geometry on screen changes.
        // Off-switch: ZoneSkinGating.SkinTransfersOnPickup.
        var attachment =
            ZoneSkinGating.Reskin(session, equipmentSlot, itemDefinitionId, modelName)
            ?? new EquipmentAttachment(
                equipmentSlot,
                itemDefinitionId,
                0,
                modelName,
                GameData.TextureAliasOf(itemDefinitionId));

        int existing = session.Outfit.FindIndex(a => a.Slot == equipmentSlot);
        if (existing >= 0)
        {
            session.Outfit[existing] = attachment;
        }
        else
        {
            session.Outfit.Add(attachment);
        }

        packets.Add(ItemDelete(session.Character.CharacterId, item.Guid));

        // ROUND 25 — RE-DECLARE THE CONTAINER SET, HERE, IN THE REFERENCE'S OWN SLOT.
        //
        // refsessions/20260821-193623, 19:37:48.929 — the human picks up a backpack:
        //
        //   1c 02 reward | 11 04 delete | c9 02 InitEquippedContainers 339 B | 11 02 add |
        //   87 04 slots  | 95 02 slot   | f9 01 proximity
        //
        // 339 bytes where the login burst's was 293: the new bag is a NEW container instance with
        // its own guid and its own maxBulk, and the reference tells the client the moment it is
        // worn. Round 24 changed the carrying container on the server and told the client at the
        // NEXT window open — the 19:24 log has the guid going 0x304c421b35000000 ->
        // 0x304c421b3500000d between open #3 and #4 — so between the pickup and the next TAB the
        // client's container store still held the 200-bulk starter carrier while the server was
        // filling a 2000-bulk one. Every ItemAdd in that gap named a container the client did not
        // have. Off-switch: ReDeclareContainersOnWear.
        if (ReDeclareContainersOnWear && IsContainerItem(itemDefinitionId))
        {
            packets.Add(InitEquippedContainers(session));

            Console.WriteLine(
                $"[LOOT] {session.Remote}    worn item {itemDefinitionId} IS a container — "
                    + $"re-declaring the container set now (c9 02, active container "
                    + $"0x{ContainerGuidFor(session):x16}, {ContainerMaxBulkFor(session)} bulk), "
                    + "not at the next window open");
        }

        packets.Add(ItemAdd(session, item, NoContainerGuid, LoadoutContainerDefinitionId));
        packets.Add(ZoneLoadout.SetLoadoutSlots(session));

        // ROUND 38 — the ability manager. the reference wire puts `a1 05` between the loadout and the slot
        // dress every time a garment goes on (packets_1119_53544.log L426-440: 11 02 | 87 04 |
        // a1 05 | 95 02 for 3711, 2177, 2324). It is deliberately NOT added here:
        // ZoneAbilities.FollowLoadout already appends exactly one SetActivatableAbilityManager
        // behind every 87 04 at the send chokepoints (ZonePacketHandler.PushTo and the tunnelled
        // reply), which lands it in the reference's position. A second copy here doubled it on the wire (the
        // first 38242 bot burst: two a1 05 282 B after the 87 04) — the r38 self-test asserts the
        // wire shape THROUGH FollowLoadout instead.

        packets.Add(ZoneCharacterEquipment.SetSlot(
            session.Character.CharacterId, item.Guid, attachment,
            session.Character.ModelGender));  // ROUND 22 — dress the wearer's own body

        // ROUND 24 equipment-resend hook (one line). Same as the weapon path above: the full
        // 0x9501 goes LAST so the client rebuilds its attachment group from SIX slots and not
        // from the one this pickup changed. This is the helmet at L11274 of the 18:05 session.
        packets.AddRange(
            ZoneCharacterEquipment.SummaryAfterSlot(
                session, $"auto-equipped wearable {itemDefinitionId}"));

        Console.WriteLine(
            apparel
                ? $"[LOOT] {session.Remote}    AUTO-WORN clothing {itemDefinitionId} "
                    + $"(model \"{modelName}\") guid=0x{item.Guid:x16} -> loadout slot {slot}, "
                    + $"equipment slot {equipmentSlot} — the slot was empty, so it goes on the "
                    + "body: ItemDelete + ItemAdd + SetLoadoutSlots (+ the ability manager "
                    + "FollowLoadout appends) + SetCharacterEquipmentSlot (AutoWearPickedUpClothing)"
                : $"[LOOT] {session.Remote}    AUTO-EQUIPPED wearable {itemDefinitionId} "
                    + $"(model \"{modelName}\") guid=0x{item.Guid:x16} -> loadout slot {slot}, "
                    + $"equipment slot {equipmentSlot} — first pickup of this slot");

        // Everyone who can see this player has to see the armour too, or it is worn only on the
        // wearer's screen. ZoneVisibility.Redress is the existing mechanism for exactly this.
        ZoneVisibility.Redress(session, $"auto-equipped item {itemDefinitionId}");

        return true;
    }

    // ---- the surface ZoneInventoryActions and the combat agent build on -------------------------
    //
    // Thin wrappers, deliberately. The layouts, the switches and the byte-count assertions stay in
    // THIS file, which is the one with captured bytes behind it; the request handling lives in
    // ZoneInventoryActions, which has none. Anything that wants a packet asks for it here.

    /// <summary>
    /// <see cref="LoadoutSlotFor"/>, for callers outside this file. Resolves the loadout-3 slot an
    /// item class belongs in, preferring one that is free.
    /// </summary>
    public static uint LoadoutSlotForPublic(uint itemDefinitionId, IReadOnlySet<uint>? occupied = null)
        => LoadoutSlotFor(itemDefinitionId, occupied);

    /// <summary>One <c>ClientUpdate.ItemDelete</c> for this session's character.</summary>
    public static byte[] ItemDeleteFor(ZoneSession session, ulong itemGuid) =>
        ItemDelete(session.Character.CharacterId, itemGuid);

    /// <summary>
    /// <c>ClientUpdate.ItemAdd</c> naming the item as EQUIPPED — container definition 101 with an
    /// all-ones container guid, which is the one field that distinguishes "in a loadout slot" from
    /// "in a bag" (byte-proven, every captured equip).
    /// </summary>
    public static byte[] ItemAddEquipped(ZoneSession session, InventoryItem item) =>
        ItemAdd(session, item, NoContainerGuid, LoadoutContainerDefinitionId);

    /// <summary>
    /// <c>ClientUpdate.ItemUpdate</c> for an item in a LOADOUT slot — the reference's
    /// <c>updateLoadoutItem</c> (zoneserver.ts:9671), which is <c>pGetItemData(item,
    /// LOADOUT_CONTAINER_ID)</c> and therefore names container definition 101 with the all-ones
    /// guid, not the bag. ROUND 27: the ordinary <see cref="ItemUpdate"/> names the BAG, so using
    /// it to change the count of a stack of grenades or first aid kits sitting in a quick slot
    /// would tell the client the stack had MOVED into the pouch.
    /// </summary>
    /// <summary>
    /// The real (non-projected) loadout item with this guid, or null — <c>getLoadoutItem(guid)</c>
    /// (basefullcharacter.ts), the lookup <c>updateItem</c> makes before choosing
    /// <c>updateLoadoutItem</c>.
    /// </summary>
    public static InventoryItem? LoadoutItemByGuid(ZoneSession session, ulong guid)
    {
        foreach (InventoryItem item in session.Loadout.Values)
        {
            if (item.Guid == guid && !item.Projected)
            {
                return item;
            }
        }

        return null;
    }

    public static byte[] ItemUpdateEquipped(ZoneSession session, InventoryItem item)
    {
        var w = new PacketWriter(96);

        w.WriteUInt8(0x11);
        w.WriteUInt8(0x03);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);

        WriteItemElement(w, session, item, NoContainerGuid, LoadoutContainerDefinitionId);

        return CheckSize(w.ToArray(), 11 + ItemElementBytes, "ClientUpdate.ItemUpdate");
    }

    /// <summary><c>ClientUpdate.ItemAdd</c> naming the item as sitting in the belt pouch.</summary>
    public static byte[] ItemAddCarried(ZoneSession session, InventoryItem item) =>
        ItemAdd(session, item);

    /// <summary>Whether the pouch can take another <paramref name="bulk"/> of stuff.</summary>
    public static bool HasBulkSpace(ZoneSession session, int bulk) =>
        BulkUsed(session) + bulk <= ContainerMaxBulkFor(session);

    /// <summary>How full the pouch is, for a log line or a HUD.</summary>
    public static (int Used, int Max) Bulk(ZoneSession session) =>
        (BulkUsed(session), (int)ContainerMaxBulkFor(session));

    // ---- removal -------------------------------------------------------------------------------

    /// <summary>
    /// Takes one item away from the player, wherever it is: the belt pouch or a loadout slot.
    ///
    /// <para>
    /// <b>There is no client request for this and that is a finding, not an omission.</b> The
    /// capture contains ZERO c2s inventory packets — no <c>Container.MoveItem</c> (0xc9 0x0001), no
    /// drop, no equip request — across both conversations, because the recorded session never
    /// opened its inventory. So this is a server-side method for other systems (consume-on-use,
    /// death, an admin command) rather than a handler, and the c2s side stays unported until a
    /// capture actually carries one. See <c>out/wave20260820/inventory_layouts.md</c> §7.
    /// </para>
    /// <para>
    /// Packets: <c>ClientUpdate.ItemDelete</c> always, then whichever view the item was in —
    /// <c>Container.UpdateEquippedContainer</c> for a pouch item,
    /// <c>Loadout.SetLoadoutSlots</c> for an equipped one.
    /// </para>
    /// </summary>
    /// <returns>False when the player is not holding that guid; <paramref name="packets"/> is then
    /// empty.</returns>
    public static bool TryRemove(ZoneSession session, ulong itemGuid, out List<byte[]> packets) =>
        TryRemove(session, itemGuid, int.MaxValue, out packets);

    /// <summary>
    /// The same, for <paramref name="count"/> of a stack. ROUND 22: taking PART of a stack is now
    /// possible because <see cref="ItemUpdate"/> exists — round 21 had to drop the whole stack
    /// because it had no packet that could correct a count (doors-loot-report open risk 6).
    /// </summary>
    public static bool TryRemove(
        ZoneSession session, ulong itemGuid, int count, out List<byte[]> packets)
    {
        packets = [];

        int index = session.Inventory.FindIndex(i => i.Guid == itemGuid);
        if (index >= 0)
        {
            InventoryItem removed = session.Inventory[index];
            int take = Math.Clamp(count, 1, removed.Count);

            if (take < removed.Count)
            {
                removed.Count -= take;

                packets.Add(ItemUpdate(session, removed));
                packets.Add(UpdateEquippedContainer(session));

                Console.WriteLine(
                    $"[LOOT] {session.Remote}    took {take} of item {removed.ItemDefinitionId} "
                        + $"guid=0x{itemGuid:x16} (x{removed.Count} left in the stack, "
                        + $"{BulkUsed(session)}/{ContainerMaxBulkFor(session)} bulk) — ItemUpdate "
                        + "+ UpdateEquippedContainer");

                return true;
            }

            session.Inventory.RemoveAt(index);
            Renumber(session);

            packets.Add(ItemDelete(session.Character.CharacterId, itemGuid));
            packets.Add(UpdateEquippedContainer(session));

            Console.WriteLine(
                $"[LOOT] {session.Remote}    removed item {removed.ItemDefinitionId} "
                    + $"x{removed.Count} guid=0x{itemGuid:x16} from the bag "
                    + $"({session.Inventory.Count} item(s) left, {BulkUsed(session)}/"
                    + $"{ContainerMaxBulkFor(session)} bulk) — ItemDelete + UpdateEquippedContainer");

            return true;
        }

        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (equipped.Guid != itemGuid)
            {
                continue;
            }

            // ROUND 22 GUARD. Slot 7 holds the FISTS and the carry slot holds the bag the whole
            // inventory hangs off. Removing either leaves the client with a loadout entry it can
            // see and a container it cannot resolve, so both are refused loudly instead.
            // ROUND 35 — the Projected clause is gone by default. A worn cosmetic IS a real
            // item on the reference implementation's wire: he dropped one (definition 2109) and shredded two
            // (2324, 2323) in the admin capture, and this client's own use-option sheet offers
            // Shred/Drop/Remove on every one of their definitions. See
            // ZoneItemUse.ClothesDropShred for the capture lines. The FISTS and the carrier keep
            // their refusals: those two are the only worn things with no row in the sheet, so no
            // menu ever offers them, and removing either would leave the client with a loadout
            // entry it can see and a container it cannot resolve.
            if ((equipped.Projected && !ZoneItemUse.ClothesDropShred)
                || slot == ZoneLoadout.FistsLoadoutSlot
                || slot == ContainerLoadoutSlotFor(session))
            {
                Console.WriteLine(
                    $"[LOOT] {session.Remote}    ⚠️ refusing to remove item "
                        + $"{equipped.ItemDefinitionId} from loadout slot {slot} — that is "
                        + (slot == ZoneLoadout.FistsLoadoutSlot
                            ? "the FISTS slot"
                            : slot == ContainerLoadoutSlotFor(session)
                                ? "the carrying container the inventory window is drawn from"
                                : "a PROJECTED cosmetic tile, not a real item"));
                return false;
            }

#pragma warning disable CS0162 // const off-switch
            if (equipped.Projected && ZoneItemUse.ClothesDropShred)
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    removing WORN COSMETIC {equipped.ItemDefinitionId} "
                        + $"from loadout slot {slot} — ClothesDropShred: the reference capture drops item "
                        + "2109 and shreds 2324/2323, all three worn cosmetics, and this client's "
                        + "ItemIdUseOptionGroupId.txt puts every one of them in a group that "
                        + "offers Drop and Shred");
            }
#pragma warning restore CS0162

            // ROUND 27 — PART of a loadout stack. A quick slot holds a STACK (the client's own
            // MAX_STACK_SIZE; three first aid kits draw as one tile with a 3 on it), and eating one
            // of three must not delete the tile. A count-only mutation is updateLoadoutItem, which
            // sends ItemUpdate against container definition 101 and deliberately does NOT call
            // updateLoadout (zoneserver.ts:9671). This distinction is functional, not cosmetic:
            // SetLoadoutSlots is followed by SetActivatableAbilityManager, and rebuilding that
            // manager while a medical interaction is ending suspends the drawn weapon until the
            // player changes slots. the reference implementation's option-95 capture likewise completes with 1103
            // then d003 and no 8704/a105 between them.
            if (count < equipped.Count)
            {
                int taken = Math.Max(count, 1);
                equipped.Count -= taken;

                packets.Add(ItemUpdateEquipped(session, equipped));

                Console.WriteLine(
                    $"[LOOT] {session.Remote}    took {taken} of item {equipped.ItemDefinitionId} "
                        + $"out of {ZoneQuickSlots.Describe(slot)} (x{equipped.Count} left on the "
                        + "tile) — ItemUpdate(container def 101) only; loadout topology unchanged");

                return true;
            }

            session.Loadout.Remove(slot);

            // Whatever was in hand is not any more. Back to FISTS, which is where the reference
            // puts the hand when it clears RHAND (clearEquipmentSlot, zoneserver.ts:9106-9139) and
            // what the capture's currentSlotId carries when nothing is drawn.
            if (session.CurrentLoadoutSlot == slot)
            {
                session.CurrentLoadoutSlot = ZoneLoadout.UseKotkLoadout
                    ? ZoneLoadout.FistsLoadoutSlot
                    : 0;
            }

            packets.Add(ItemDelete(session.Character.CharacterId, itemGuid));
            packets.Add(ZoneLoadout.SetLoadoutSlots(session));

            Console.WriteLine(
                $"[LOOT] {session.Remote}    removed item {equipped.ItemDefinitionId} "
                    + $"guid=0x{itemGuid:x16} from loadout slot {slot} — ItemDelete + "
                    + "SetLoadoutSlots");

            return true;
        }

        Console.WriteLine(
            $"[LOOT] {session.Remote}    remove 0x{itemGuid:x16} — not carried, nothing sent");

        return false;
    }

    /// <summary>Everything the player is holding, pouch first then loadout — for callers that need
    /// to name a guid (an admin command, a death drop) without knowing which store it is in.</summary>
    public static IEnumerable<InventoryItem> AllItems(ZoneSession session) =>
        session.Inventory.Concat(session.Loadout.Values);

    // ---- the grant -----------------------------------------------------------------------------

    /// <summary>
    /// Announces the (empty) carrying container to the client. Must happen before any
    /// <c>ItemAdd</c>: an item names its container by guid, and an item whose container the
    /// client has never heard of has nowhere to be drawn.
    ///
    /// <para>
    /// <b>TIMING IS A HARD PRECONDITION, and it fails silently.</b> Both 0xc9 readers gate their
    /// whole body on the client's pc-data existing —
    /// <c>if (((char)local_e8 == '\0') &amp;&amp; (DAT_142b06f18 != 0))</c> in <c>FUN_1405ff0a0</c> and
    /// the same test in <c>FUN_1405ff760</c> (<c>out/loadout_container_subhandlers.c</c>). There
    /// is no log line and no error when it is null. <c>DAT_142b06f18</c> only exists once the
    /// client has finished building its own character, and <b>ClientBeginZoning destroys it</b> —
    /// so a container announced anywhere in the transfer burst, or moments after SendSelf, is
    /// thrown away in silence. It goes out on world release for exactly the reason entities do.
    /// </para>
    /// <para>
    /// <b>Two packets, not one.</b> Sub 2 is STORE-ONLY: it files the container and fires no
    /// datasource notify. The only 0xc9 sub that rebuilds the loadout datasources is sub 6
    /// (<c>FUN_1405c9c40(pcData+0x10028)</c>). So the init is followed immediately by an
    /// UpdateEquippedContainer for the same container — otherwise the pouch exists but no grid
    /// repaints until the first pickup happens to send one.
    /// </para>
    /// <para>
    /// Also sent here: the self-access grant. It is not needed to DISPLAY an item — for
    /// <c>objectCharacterId == own characterId</c> the apply function only sets an access-rights
    /// bool and returns — but that bool is the round-9 root cause for every client-initiated
    /// equip, move and drag being refused, so the inventory is worth granting access to at the
    /// moment it starts existing.
    /// </para>
    /// </summary>
    public static List<byte[]> InitializeContainers(ZoneSession session)
    {
        EnsureStarterLoadout(session);

        if (session.ContainersInitialized)
        {
            return [];
        }

        session.ContainersInitialized = true;

        byte[] init = InitEquippedContainers(session);
        byte[] notify = UpdateEquippedContainer(session);

        // ROUND 35 (r35-parachute), ONE LINE, DECLARED. The self-access grant used to be appended
        // here unconditionally. It is a UI variable this server never wrote back to FALSE, and the
        // drop's forced loading card makes the client rebuild its whole HUD from exactly those
        // variables — which is the inventory that opens itself under the canopy. the reference implementation's live
        // server sends opcode 0xf1 zero times in seven sessions. See ZoneDropAccess.
        List<byte[]> access = ZoneDropAccess.WorldReleaseAccessGrant(session);

        Console.WriteLine(
            $"[LOOT] {session.Remote}    carrying container announced — "
                + $"item {CarryContainerItem(session)?.ItemDefinitionId ?? ContainerItemDefinitionId}, "
                + $"container def {ContainerDefinitionFor(session)}, "
                + $"loadout slot {ContainerLoadoutSlotId}, {ContainerMaxBulkFor(session)} bulk, "
                + $"guid 0x{ContainerGuidFor(session):x16} — InitEquippedContainers {init.Length} B "
                + $"+ UpdateEquippedContainer {notify.Length} B (sub 2 stores, only sub 6 notifies) "
                + (access.Count == 0
                    ? "+ NO BeginCharacterAccess (ZoneDropAccess.NoAccessGrantAtWorldRelease)"
                    : $"+ BeginCharacterAccess {access[0].Length} B"));

        return [init, notify, .. access];
    }

    /// <summary>
    /// Puts one item in the player's hands, or refuses.
    ///
    /// <para>
    /// Refusal is a real outcome, not an error path: the pouch holds 100 bulk and a rifle is 30
    /// of it. The reference answers a full container with <c>Character.NoSpaceNotification</c>
    /// and LEAVES THE ITEM ON THE GROUND (lootContainerItem :661-668). This returns false and the
    /// caller leaves the world entity alone, which is the same outcome without a packet this
    /// server has not byte-walked.
    /// </para>
    /// </summary>
    /// <returns>False when nothing was granted; <paramref name="packets"/> is then empty.</returns>
    /// <param name="groundMagazine">
    /// ROUND 24 HOOK (r24-kotk-containers), additive and defaulted: rounds already in this
    /// weapon's magazine as it lay on the floor, or <c>-1</c> for "the loot model has no opinion",
    /// which is every non-pickup caller and every world with the KOTK model off. See
    /// <see cref="ZoneCombat.SeedGroundWeaponMagazine"/>.
    /// </param>
    /// <param name="groundReserve">
    /// ROUND 24 HOOK: rounds of this weapon's own calibre bundled with it, granted as an ordinary
    /// second item through this same method. Retail's reserve — the AK-47 in <c>compr.mp4</c>
    /// arrived at 0/30 with no ammunition pickup before it.
    /// </param>
    public static bool TryGrant(
        ZoneSession session,
        uint itemDefinitionId,
        int count,
        out List<byte[]> packets,
        int groundMagazine = -1,
        int groundReserve = 0)
    {
        packets = [];

        if (!session.ContainersInitialized)
        {
            // Only reachable if a pickup somehow beats world release. Announce the container
            // first rather than dropping the grant — the ordering is what matters, not where it
            // was triggered from.
            packets.AddRange(InitializeContainers(session));
        }

        // THE LOADOUT FORK (lootItem, basefullcharacter.ts:496-508). A weapon that passes every
        // gate goes into the character's hands; everything else — and every weapon that fails a
        // gate — falls through to the container fork below, exactly as before.
#pragma warning disable CS0162 // Unreachable when LoadoutForkEnabled is false — that is the switch.
        if (LoadoutForkEnabled
            && TryEquipToLoadout(
                session, itemDefinitionId, count, out List<byte[]> equipped, groundMagazine))
        {
            packets.AddRange(equipped);
            GrantGroundReserve(session, itemDefinitionId, groundReserve, packets);
            return true;
        }
#pragma warning restore CS0162

        // ROUND 27 — THE QUICK-USE FORK. The reference's lootItem has ONE test —
        // `if (this.getAvailableLoadoutSlot(server, itemDefId))` — and no "is this a weapon" gate
        // anywhere in it (basefullcharacter.ts:481-509). Ours had one, so a medical item that
        // resolves to loadout slot 40 (Q) or 41 (E) fell straight through to the pouch. This fork
        // is that missing half, kept separate from the weapon fork above because a consumable takes
        // no equipment slot and must NOT become currentLoadoutSlot.
        if (QuickUseForkEnabled
            && !IsWeapon(itemDefinitionId)
            && ZoneQuickSlots.IsUseSlot(ZoneQuickSlots.SlotFor(session, itemDefinitionId))
            && ZoneQuickSlots.TryPlace(session, itemDefinitionId, count, out List<byte[]> quick))
        {
            packets.AddRange(quick);
            return true;
        }

        // WEARABLES. Retail puts the first helmet / backpack / armour straight on the character;
        // see TryAutoEquipWearable for why this can be on while the weapon fork above is off.
        if (TryAutoEquipWearable(session, itemDefinitionId, count, out List<byte[]> worn))
        {
            packets.AddRange(worn);
            return true;
        }

        uint bulkEach = GameData.ItemColumn(itemDefinitionId, "BULK", DefaultItemBulk);
        int bulkNeeded = (int)bulkEach * Math.Max(count, 1);
        int bulkUsed = BulkUsed(session);

        uint maxBulk = ContainerMaxBulkFor(session);

        if (bulkUsed + bulkNeeded > maxBulk)
        {
            Console.WriteLine(
                $"[LOOT] {session.Remote}    NO SPACE for item {itemDefinitionId} x{count} "
                    + $"({bulkNeeded} bulk); the bag holds {bulkUsed}/{maxBulk} — left on "
                    + "the ground");

            // Whatever is already in `packets` is the container announcement, and it STAYS. The
            // session has been marked initialised, so clearing the list here would swallow the
            // only announcement that will ever be made and leave every later grant naming a
            // container the client has never heard of — a refusal must not cost the container.
            return false;
        }

        // ROUND 22 — STACKING. The reference merges into an existing stack of the same definition
        // before it ever mints a new item (`getAvailableItemStack`, zoneserver.ts): a second lot of
        // .223 goes ONTO the first, it does not sit next to it. Without this every pickup made a
        // new tile and a bag of ammo looked like a bag of ones.
        if (MaxStackSize(itemDefinitionId) > 1)
        {
            InventoryItem? stack = session.Inventory.FirstOrDefault(i =>
                i.ItemDefinitionId == itemDefinitionId
                && i.Count + count <= MaxStackSize(itemDefinitionId));

            if (stack is not null)
            {
                stack.Count += Math.Max(count, 1);

                // ItemUpdate carries the new count; the container update repaints the bulk bar.
                byte[] stackUpdate = ItemUpdate(session, stack);
                byte[] stackContainer = UpdateEquippedContainer(session);

                packets.Add(stackUpdate);
                packets.Add(stackContainer);

                Console.WriteLine(
                    $"[LOOT] {session.Remote}    granted item {itemDefinitionId} x{count} MERGED "
                        + $"into the stack at bag slot {stack.ContainerSlotId} (now x{stack.Count} "
                        + $"of {MaxStackSize(itemDefinitionId)}), bulk "
                        + $"{bulkUsed + bulkNeeded}/{maxBulk} — ItemUpdate {stackUpdate.Length} B "
                        + $"+ UpdateEquippedContainer {stackContainer.Length} B");

                return true;
            }
        }

        // ROUND 23. slotId is the count of items ALREADY in the container PLUS ONE — the
        // reference is 1-based in all three of its assignments (basefullcharacter.ts:934, :941,
        // :1355) and slot 0 draws in no cell. See OneBasedContainerSlots.
        var item = new InventoryItem
        {
            ItemDefinitionId = itemDefinitionId,
            Guid = NextItemGuid(session),
            ContainerSlotId = ContainerSlotFor(session.Inventory.Count),
            Count = Math.Max(count, 1),
        };

        session.Inventory.Add(item);

        // ItemAdd first, then the container update — the reference's order (addContainerItem
        // :9654 addItem, :9660 updateContainer). The container update carries the whole item
        // list, so sending it first would describe an item the client has not been given yet.
        // ROUND 24 (r24-kotk-containers): state the magazine BEFORE the ItemAdd is built, because
        // WriteWeaponDataTail reads it out of ZoneCombat. Without this the tail falls back to
        // StartWeaponsLoaded and every gun on the map arrives with a full clip.
        if (groundMagazine >= 0 && IsWeapon(itemDefinitionId))
        {
            ZoneCombat.SeedGroundWeaponMagazine(session, item.Guid, itemDefinitionId, groundMagazine);
        }

        byte[] add = ItemAdd(session, item);
        byte[] update = UpdateEquippedContainer(session);

        packets.Add(add);
        packets.Add(update);

        Console.WriteLine(
            $"[LOOT] {session.Remote}    granted item {itemDefinitionId} x{item.Count} "
                + $"guid=0x{item.Guid:x16} slot={item.ContainerSlotId} "
                + $"bulk={bulkNeeded} ({bulkUsed + bulkNeeded}/{maxBulk} used, "
                + $"{session.Inventory.Count} item(s) carried) — ItemAdd {add.Length} B + "
                + $"UpdateEquippedContainer {update.Length} B"
                + (groundMagazine >= 0 && IsWeapon(itemDefinitionId)
                    ? $", magazine {groundMagazine} round(s) from the ground"
                    : string.Empty));

        GrantGroundReserve(session, itemDefinitionId, groundReserve, packets);

        return true;
    }

    /// <summary>
    /// <b>ROUND 24 (r24-kotk-containers): the reserve stack retail bundles with a ground weapon.</b>
    /// Of three proven pickups in the retail footage the 12GA arrived at 0/12 and the AK-47 at
    /// 0/30, with no ammunition pickup anywhere in the prompt scan before them, and the AR-15 at
    /// 0/0. So the gun sometimes brings a magazine or two of its own calibre with it.
    ///
    /// <para>
    /// Granted as an ORDINARY item through <see cref="TryGrant"/>, so it stacks with ammunition
    /// already carried, costs bulk, and can be refused for space like anything else. The recursion
    /// is one level deep by construction: ammunition is never a weapon, so the inner call takes
    /// neither the loadout fork nor this branch.
    /// </para>
    /// </summary>
    private static void GrantGroundReserve(
        ZoneSession session, uint itemDefinitionId, int rounds, List<byte[]> packets)
    {
        if (rounds <= 0 || !IsWeapon(itemDefinitionId))
        {
            return;
        }

        uint ammoId = Data.Kotk2017Loot.AmmoFor(itemDefinitionId);

        if (ammoId == 0 || !TryGrant(session, ammoId, rounds, out List<byte[]> reserve))
        {
            return;
        }

        packets.AddRange(reserve);

        Console.WriteLine(
            $"[LOOT] {session.Remote}    ... and the {rounds} reserve round(s) of item {ammoId} "
                + "that were bundled with it (retail: the AK-47 in compr.mp4 was taken at 0/30)");
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23, THE "LOOT PICKED UP GOES NOWHERE" FIX.</b> True (default):
    /// container slot ids are <b>1-based</b>, exactly as the click-proven reference assigns them.
    /// False restores round 22's 0-based index.
    ///
    /// <para>
    /// The 2026-08-20 21:16 session picked up .223 x6 and the CARRYING panel read
    /// <c>12/200</c> over an empty grid for the next 29 seconds. The item was in the container
    /// and the client had been told about it — in <b>slot 0</b>, which is not a cell:
    /// </para>
    /// <code>
    ///   basefullcharacter.ts:934   newItem.slotId  = Object.keys(items).length + 1;
    ///   basefullcharacter.ts:941   lootItem.slotId = Object.keys(items).length + 1;
    ///   basefullcharacter.ts:1355  container.items[item.itemGuid].slotId = idx + 1;
    /// </code>
    /// <para>
    /// All three of the reference's assignments are <c>+ 1</c>. A bag with no drawn tiles is also
    /// nothing to drag FROM, which is half of the zero-c2s symptom — see the round-22
    /// click-log report §3 and §10.
    /// </para>
    /// </summary>
    internal static readonly bool OneBasedContainerSlots = true;

    /// <summary>The slot id of the first item in a container: 1 with the reference's rule.</summary>
    private static uint FirstContainerSlot => OneBasedContainerSlots ? 1u : 0u;

    /// <summary>The slot id an item at dense index <paramref name="index"/> gets.</summary>
    internal static uint ContainerSlotFor(int index) => (uint)index + FirstContainerSlot;

    /// <summary>How long a containerData block comes out for this session's item list.</summary>
    private static int ContainerDataBytes(ZoneSession session) =>
        EmptyContainerDataBytes + (session.Inventory.Count * ContainerItemBytes);

    /// <summary>
    /// <c>MAX_STACK_SIZE</c> from the 2017 item sheet, floored at 1. Bandages and every round of
    /// ammunition are 9999; a rifle, a backpack and a helmet are 1, which is what makes the
    /// merge/split paths refuse to touch them.
    /// </summary>
    /// <summary>
    /// Which EQUIPMENT slot an item RENDERS in when it is worn rather than held.
    ///
    /// <para>
    /// Three sources, in order, and the order is the reference's own
    /// (<c>equipItem</c> / <c>getAvailablePassiveEquipmentSlot</c>, basefullcharacter.ts:329-337):
    /// </para>
    /// <list type="number">
    /// <item><c>PASSIVE_EQUIP_SLOT_ID</c> — what a worn item uses. Helmet 2827 is 1, kevlar 2604
    /// is 100, backpack 2038 is 10.</item>
    /// <item><c>ACTIVE_EQUIP_SLOT_ID</c> — what a HELD item uses (7 = RHand for every weapon).
    /// Zero for every wearable in the 2017 sheet, which is the trap.</item>
    /// <item>The loadout sheet's own <c>EQUIP_SLOT_ID</c> column for this loadout and slot —
    /// loadout 17 row 11 says 1, row 38 says 100, row 12 says 10, i.e. it agrees with (1)
    /// independently. It is the fallback for an item row that carries neither.</item>
    /// </list>
    /// </summary>
    public static uint RenderEquipmentSlotFor(uint itemDefinitionId, uint loadoutSlot)
    {
        uint passive = GameData.Item2017Column(itemDefinitionId, "PASSIVE_EQUIP_SLOT_ID");

        if (passive != 0)
        {
            return passive;
        }

        uint active = GameData.Item2017Column(itemDefinitionId, "ACTIVE_EQUIP_SLOT_ID");

        if (active != 0)
        {
            return active;
        }

        foreach (System.Text.Json.JsonElement row in GameData.LoadoutSlots)
        {
            if (row.TryGetProperty("LOADOUT_ID", out System.Text.Json.JsonElement id)
                && id.TryGetUInt32(out uint loadoutId)
                && loadoutId == ZoneLoadout.ActiveLoadoutId
                && row.TryGetProperty("SLOT_ID", out System.Text.Json.JsonElement slotId)
                && slotId.TryGetUInt32(out uint value)
                && value == loadoutSlot
                && row.TryGetProperty("EQUIP_SLOT_ID", out System.Text.Json.JsonElement equip)
                && equip.TryGetUInt32(out uint equipSlot))
            {
                return equipSlot;
            }
        }

        return 0;
    }

    /// <summary>
    /// Bag slot ids are a dense 1-based insertion index (<c>pGetContainerData</c> assigns
    /// <c>idx + 1</c>, basefullcharacter.ts:1355). Removing from the middle would leave a hole
    /// the next insertion collides with, so the list is renumbered.
    /// </summary>
    public static void Renumber(ZoneSession session)
    {
        for (int i = 0; i < session.Inventory.Count; i++)
        {
            session.Inventory[i].ContainerSlotId = ContainerSlotFor(i);
        }
    }

    /// <summary>
    /// The KOTK medical pair is counted in tens by every contemporary guide and the captured
    /// server sends Field Bandage 2423 x4 in one ItemAdd. Their client rows nevertheless say
    /// MAX_STACK_SIZE 1, so treating that field literally truncates a multi-craft or pickup.
    /// </summary>
    internal const bool RetailKotkMedicalStacks = true;

    public static int MaxStackSize(uint itemDefinitionId) =>
        RetailKotkMedicalStacks && itemDefinitionId is 2423 or 2424
            ? 9999
            : (int)Math.Max(GameData.ItemColumn(itemDefinitionId, "MAX_STACK_SIZE", 1), 1);

    private static int BulkUsed(ZoneSession session) =>
        session.Inventory.Sum(item =>
            (int)GameData.ItemColumn(item.ItemDefinitionId, "BULK", DefaultItemBulk) * item.Count);

    // ---- byte-count self-checks ----------------------------------------------------------------
    //
    // A mid-packet desync on 1087 is SILENT (law 10) — the cursor clamps, a sticky fail flag is
    // set, and later arrays bail without a word. "No error" is never evidence of acceptance, so
    // every size these writers can know in advance is asserted the moment it is written rather
    // than reconstructed from a capture afterwards.

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): <c>BeginCharacterAccess</c> carries the 8-byte
    /// <c>itemsData</c> block its length field promises, matching the reference packer byte for
    /// byte (32 B). False restores the 24-byte form this file wrote before round 21.
    ///
    /// <para>
    /// A switch rather than a straight fix because this packet is sent at world release, inside
    /// the burst that also announces the container — if the inventory window stops appearing at
    /// all, this is the first thing to flip.
    /// </para>
    /// </summary>
    private const bool ReferenceAccessItemsData = true;

    /// <summary>3 header + 8 objectCharacterId + 8 mutatorCharacterId + 1 dontOpenInventory
    /// + 4 itemsData length + 8 itemsData body. Oracle-proven, see the writer.</summary>
    private const int BeginCharacterAccessBytes = 32;

    /// <summary>What this file wrote until round 21 — a length field with no body behind it.</summary>
    private const int LegacyBeginCharacterAccessBytes = 24;

    /// <summary>8 guid + 4 definitionId + 8 associatedCharacterId + 4 slots + 4 items count
    /// + 1 showBulk + 4 maxBulk + 4 unknownDword1 + 4 bulkUsed + 1 hasBulkLimit.</summary>
    private const int EmptyContainerDataBytes = 42;

    /// <summary>4 itemDefinitionId hash key + the 62-byte item element.</summary>
    private const int ContainerItemBytes = 4 + ItemElementBytes;

    /// <summary>4 def id + 4 tint + 8 guid + 4 count + 1 hasSubData + 8 container guid
    /// + 4 container def + 4 container slot + 4 + 4 + 4 durability + 1 bool + 8 owner
    /// + 4 effect id.</summary>
    private const int ItemElementBytes = 62;

    /// <summary>3 header + 8 characterId + 8 itemGuid. Proven 30 times over in the capture.</summary>
    private const int ItemDeleteBytes = 19;

    /// <summary>The empty <c>weaponData</c>: one boolean, false. Byte-proven — 16/16 captured
    /// ItemAdds end on it.</summary>
    private const int EmptyWeaponDataTailBytes = 1;

    /// <summary>
    /// ⚠️ <b>RETRACTED, round 23.</b> The round-22 tail: 1 + 4 + <b>4</b> + 1 + 1 + 4 + 1 + 1 + 1 +
    /// 4 + 1 + 4 + 1 + 4 + 4 + 4 = 40 bytes, with a <b>u32</b> firegroups count. The client reads a
    /// <b>u8</b> there (<c>FUN_140b3b3a0</c>, one <c>char</c> load, decompile archived at
    /// <c>out\wave20260820-r23\weapon-tail\gh_weapondata_readers.c</c>) and the reference's own
    /// packer calls the field an <c>array8</c> — so an empty tail is <b>37</b> bytes, not 40, and
    /// this shape overran the length-prefixed body by three. Kept only as the off-switch's revert:
    /// see <see cref="ReferenceWeaponTailContents"/>.
    /// </summary>
    private const int LegacyZeroWeaponDataTailBytes = 40;

    /// <summary>
    /// The weapon tail with both arrays EMPTY, from the client's own reader: 1 unknownBoolean1
    /// + 4 ammoSlots count + <b>1</b> firegroups count + 23 (the thirteen scalars) + 4
    /// characterStats count + 4 unknownArray1 count. Cross-checked against the reference packer —
    /// <c>node tools\tsoracle\inventory\pack.js ItemAdd/weapon-empty</c> is 114 B = 15 + 62 + 37.
    /// </summary>
    private const int EmptyArraysWeaponDataTailBytes = 37;

    /// <summary>One <c>ammoSlots</c> element: a single u32.</summary>
    private const int AmmoSlotBytes = 4;

    /// <summary>One <c>firegroups</c> element with its own <c>unknownArray1</c> emptied:
    /// u32 firegroupId + u8 count.</summary>
    private const int FireGroupHeaderBytes = 5;

    /// <summary>One <c>firegroups[].unknownArray1</c> element: u8 + 3 × u32.</summary>
    private const int FireGroupEntryBytes = 13;

    /// <summary>How many <c>unknownArray1</c> entries the reference puts under the one fire group
    /// it sends — two, both all-zero, commented <c>// maybe firemodes?</c>
    /// (basefullcharacter.ts:1229-1244). Copied rather than reasoned about: nothing on this machine
    /// says what they mean, and the reference is click-proven on this client build.</summary>
    private const int ReferenceFireGroupEntries = 2;

    /// <summary>What the pre-2026-08-20 tail was: <see cref="WeaponDataTailBytes"/> without the two
    /// trailing array counts. Restored when <see cref="ReferenceWeaponDataTail"/> is false.</summary>
    private const int LegacyWeaponDataTailBytes = 32;

    /// <summary>Logs loudly when a packet is not the size its own field list says it must be.
    /// It cannot fire from the writes below — which is the point: if it ever does, something
    /// changed a writer without changing the arithmetic beside it.</summary>
    private static byte[] CheckSize(byte[] packet, int expected, string name)
    {
        if (packet.Length != expected)
        {
            Console.WriteLine(
                $"[LOOT] ⚠️ {name} is {packet.Length} bytes, expected {expected} — the client "
                    + "reports nothing when a packet is the wrong length, so this line is the "
                    + "only warning there will be");
        }

        return packet;
    }

    // ---- writers -------------------------------------------------------------------------------

    /// <summary>
    /// ClientUpdate_ItemAdd (0x11 0x0002) — <c>11 02 00</c>, then the characterId, then the
    /// length-prefixed item.
    ///
    /// <para>
    /// The three-byte header is doubly settled: ClientUpdate 0x11 is already proven on this
    /// server (<c>11 19 00</c>, <c>11 20 00</c> — which visibly changes movement — and
    /// <c>11 34 00</c> all land), and the family dispatcher <c>FUN_140404f20</c>
    /// (<c>out/inventory_datasource_clientupdate_20260814.c</c>) reads the sub through a
    /// <c>short *</c> at offset 1 and switches on it, with <c>case 2:</c> seeding
    /// <c>{0x11, 2}</c>.
    /// </para>
    /// <para>
    /// That same handler shows the two things that make this packet land: the client builds a
    /// NESTED BYTE READER over the data span (<c>reader.base / .len / .cursor / .end</c>) — which
    /// is the <c>byteswithlength</c> shape, so the u32 length below is real and load-bearing —
    /// and it takes the SELF path only when the characterId matches its own
    /// (<c>if (local_10d0 == *(undefined ***)(lVar24 + 0x18)) FUN_140632270(...)</c>). That self
    /// path is the only thing in the client that notifies the carrying grid to repaint, so this
    /// packet is not merely how the item is stored — it is how it becomes visible.
    /// </para>
    /// <para>
    /// ⚠️ <b>Contained risk.</b> The inner deserializer is not decompiled in any current artifact,
    /// so the weapon-data tail's widths come from <see cref="ZoneSendSelf"/>'s byte-walked copy of
    /// the same tail rather than from this packet's own reader. The length prefix bounds the
    /// damage: a wrong tail can cost this ITEM, but it cannot desynchronise the packet or the
    /// stream. If items arrive but do not appear, the tail is the first suspect and the element
    /// in front of it — twice proved at its exact size — is not.
    /// </para>
    /// </summary>
    /// <remarks>
    /// ⚠️ <b>2026-08-20, byte-proven against the capture:</b> the reference's ItemAdd is <b>78
    /// bytes</b> for an ordinary item (3 + 8 + 4 + 63, where 63 = the 62-byte element + one zero
    /// weaponData byte), and ours was <b>109</b> because it wrote the full 32-byte weapon block for
    /// everything. All 16 captured ItemAdds are 78 B. See
    /// <see cref="ReferenceWeaponDataTail"/> and <c>out/wave20260820/inventory_layouts.md</c> §2.
    /// </remarks>
    private static byte[] ItemAdd(ZoneSession session, InventoryItem item) =>
        ItemAdd(session, item, ContainerGuidFor(session), ContainerDefinitionFor(session));

    /// <summary>
    /// ROUND 35 — the loadout-container form, for callers outside this file that re-announce an
    /// item sitting in a LOADOUT slot (<see cref="ZoneHandReset"/>'s optional fists re-add). It is
    /// the same call the held-weapon fork makes; the two constants it needs are private here.
    /// </summary>
    internal static byte[] ItemAddIntoLoadout(ZoneSession session, InventoryItem item) =>
        ItemAdd(session, item, NoContainerGuid, LoadoutContainerDefinitionId);

    /// <summary>The same packet with the item's container named explicitly — the belt pouch for a
    /// carried item, or <c>0xffffffffffffffff</c> / definition 101 for one equipped in a loadout
    /// slot.</summary>
    internal static byte[] ItemAdd(
        ZoneSession session, InventoryItem item, ulong containerGuid, uint containerDefinitionId)
    {
        var w = new PacketWriter(128);

        w.WriteUInt8(0x11);
        w.WriteUInt8(0x02);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);   // characterId — whose inventory

        // `data` is a byteswithlength block: a u32 byte length, then the item element and the
        // weapon-data tail. The length is patched after writing so it can never drift from the
        // content, which is the failure this protocol punishes silently.
        int at = w.ReserveUInt32();
        int start = w.Position;

        WriteItemElement(w, session, item, containerGuid, containerDefinitionId);
        int tail = WriteWeaponDataTail(w, session, item, containerDefinitionId);

        w.PatchUInt32(at, (uint)(w.Position - start));

        // ROUND 26 (one line): the client now has a row for this guid, so ZoneLoadout never
        // declares it a second time. This is the single place this server writes ItemAdd.
        ZoneLoadout.NoteItemDeclared(session, item.Guid);

        // 3 header + 8 characterId + 4 length prefix + the length-prefixed body.
        return CheckSize(w.ToArray(), 15 + ItemElementBytes + tail, "ClientUpdate.ItemAdd");
    }

    /// <summary>
    /// ClientUpdate_ItemDelete (<c>0x11 0x0004</c>) — 19 bytes, and the single most byte-proven
    /// packet in this file: the capture carries <b>30</b> of them, every one 19 bytes long, every
    /// one <c>11 04 00 | u64 characterId | u64 itemGuid</c>
    /// (<c>out/wave20260820/invdump/inventory_1118_s2c.txt</c> [35] onward). The reference's schema
    /// agrees field for field (clientUpdate.ts:61-69).
    ///
    /// <para>
    /// The reference sends it before EVERY equip as well as for a real removal — <c>equipItem</c>
    /// calls <c>deleteItem</c> on the item it is about to add (basefullcharacter.ts:405), so the
    /// client drops the old view before being handed the new one. That is why the capture's equip
    /// bursts read delete-then-add for guids the client had never been told about.
    /// </para>
    /// </summary>
    public static byte[] ItemDelete(ulong characterId, ulong itemGuid)
    {
        var w = new PacketWriter(24);

        w.WriteUInt8(0x11);
        w.WriteUInt8(0x04);
        w.WriteUInt8(0x00);

        w.WriteUInt64(characterId);
        w.WriteUInt64(itemGuid);

        return CheckSize(w.ToArray(), ItemDeleteBytes, "ClientUpdate.ItemDelete");
    }

    /// <summary>
    /// ClientUpdate_ItemUpdate (<c>0x11 0x0003</c>) — <b>73 bytes</b>. The packet that corrects an
    /// item the client already has: a stack whose COUNT changed, or a slot that moved.
    ///
    /// <para>
    /// <c>11 03 00 | u64 characterId | itemSchema</c> — note it is a plain <c>schema</c>, not a
    /// <c>byteswithlength</c>, and it carries no <c>weaponData</c> tail (clientUpdate.ts:0x110300).
    /// 3 + 8 + 62 = 73, oracle-verified: <c>node tools/tsoracle/inventory/pack.js ItemUpdate</c>.
    /// </para>
    /// <para>
    /// <b>This server never wrote one until round 22</b>, which is why round 21 had to drop whole
    /// stacks rather than a part of one (<c>doors-loot-report.md</c> open risk 6) and why picking
    /// up two lots of the same ammo made two stacks instead of one. Both are fixed by this packet
    /// existing.
    /// </para>
    /// </summary>
    public static byte[] ItemUpdate(ZoneSession session, InventoryItem item)
    {
        var w = new PacketWriter(96);

        w.WriteUInt8(0x11);
        w.WriteUInt8(0x03);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);

        WriteItemElement(w, session, item);

        return CheckSize(w.ToArray(), 11 + ItemElementBytes, "ClientUpdate.ItemUpdate");
    }

    /// <summary>
    /// Container_InitEquippedContainers (0xc9 0x0002) — the container list, one element.
    /// </summary>
    internal static byte[] InitEquippedContainers(ZoneSession session)
    {
        EnsureStarterLoadout(session);

        var w = new PacketWriter(256);

        WriteContainerHeader(w, 0x02, session);

        // ROUND 24 — the reference declares one container per loadout slot that holds one, and
        // two of its three are empty. See DeclareAllLoadoutContainers for the packets.log lines.
        List<(uint Slot, InventoryItem Item)> containers = DeclareAllLoadoutContainers
            ? LoadoutContainers(session)
            : [];

        if (containers.Count == 0)
        {
            w.WriteUInt32(1);                          // containers_count

            // The `containers` wrapper is loadoutSlotId + containerData (shared.ts:2722). It is
            // the ONLY difference between this packet's element and UpdateEquippedContainer's.
            w.WriteUInt32(ContainerLoadoutSlotFor(session)); // loadout_slot_id   node+0x54
            WriteContainerData(w, session);

            // 3 header + 8 ignore + 8 characterId + 4 count + 4 loadoutSlotId + the container.
            return CheckSize(
                w.ToArray(), 27 + ContainerDataBytes(session), "InitEquippedContainers");
        }

        w.WriteUInt32((uint)containers.Count);         // containers_count

        ulong activeGuid = ContainerGuidFor(session);
        int expected = 23;

        foreach ((uint slot, InventoryItem item) in containers)
        {
            bool isActive = item.Guid == activeGuid;

            IReadOnlyList<InventoryItem> items = isActive ? session.Inventory : [];
            uint definition = GameData.Item2017Column(item.ItemDefinitionId, "PARAM1");

            if (definition == 0)
            {
                definition = ContainerDefinitionFor(session);
            }

            w.WriteUInt32(slot);                       // loadout_slot_id   node+0x54

            WriteContainerData(
                w,
                session,
                item.Guid,
                definition,
                items,
                isActive ? ContainerMaxBulkFor(session) : MaxBulkForDefinition(definition),
                isActive ? (uint)BulkUsed(session) : 0);

            expected += 4 + EmptyContainerDataBytes + (items.Count * ContainerItemBytes);
        }

        return CheckSize(w.ToArray(), expected, "InitEquippedContainers");
    }

    /// <summary>
    /// Container_UpdateEquippedContainer (0xc9 0x0006) — the same container after a change, with
    /// no loadoutSlotId wrapper (shared.ts:2701 containerData used directly).
    /// </summary>
    internal static byte[] UpdateEquippedContainer(ZoneSession session)
    {
        EnsureStarterLoadout(session);

        var w = new PacketWriter(1024);

        WriteContainerHeader(w, 0x06, session);
        WriteContainerData(w, session);

        // 3 header + 8 ignore + 8 characterId + the container. No count, no loadoutSlotId.
        return CheckSize(
            w.ToArray(), 19 + ContainerDataBytes(session), "UpdateEquippedContainer");
    }

    /// <summary>
    /// The two-guid preamble both container packets share: <c>ignore</c> then <c>characterId</c>,
    /// both the player's own id.
    ///
    /// <para>
    /// <c>ignore</c> is the reference's name for a broadcast-exclusion guid, and it passes the
    /// SAME characterId (initializeContainerList :9628-9629, updateContainer :9706-9707). These
    /// packets are unicast here, so the field is inert either way — it is written the reference's
    /// way rather than zeroed because a zero guid is the kind of value a client range-checks.
    /// </para>
    /// </summary>
    private static void WriteContainerHeader(PacketWriter w, byte sub, ZoneSession session)
    {
        w.WriteUInt8(ContainerBase);
        w.WriteUInt8(sub);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);   // ignore
        w.WriteUInt64(session.Character.CharacterId);   // characterId
    }

    /// <summary>
    /// Container family base opcode. <b>Sub is u16 LE — a THREE byte header</b>, and that is
    /// proven rather than assumed.
    ///
    /// <para>
    /// It was worth proving: <c>docs/ghidra-knowledge/01-protocol-opcode-authority.md</c> lists
    /// 0xc9 as an "UNPROVEN width hypothesis … the 0xc9 family may be u8/2-byte", and the same
    /// document's family rule for 0x0f turned out to be wrong in the other direction (see
    /// <see cref="ZoneInteraction"/>). Three independent reads settle it:
    /// </para>
    /// <list type="bullet">
    /// <item>
    /// The family dispatcher <c>FUN_1405ff660</c> (<c>out/loadout_container_cd15_batch1.c</c>)
    /// declares its cursor <c>short *</c>, advances it by <c>psVar6 + 1</c> — two bytes — and
    /// loads the sub as <c>sVar5 = *psVar6</c>, a 16-bit read, before requiring eight more bytes
    /// for the first u64.
    /// </item>
    /// <item>
    /// The reader <c>FUN_1405ff0a0</c> walks <c>base u8 @0, sub s16 LE @1, u64 ignore @3, u64
    /// characterId @11, containers array @19</c>.
    /// </item>
    /// <item>
    /// Decisively, the CLIENT'S OWN header writer for this family, <c>FUN_1405fc4e0</c>
    /// (<c>out/moveitem_selectslot_header_writers.c</c>), emits 1 byte then 2 bytes then the
    /// 8-byte payload field. Its neighbour in the same file, <c>FUN_1405c62f0</c>, is the 0x87
    /// writer and emits 1 byte then 1 — the two families side by side, in the client's own code.
    /// </item>
    /// </list>
    /// <para>
    /// General rule, from that pair: <b>0x0f / 0x87 / 0x89 / 0x95 / 0xad are u8-sub (2-byte);
    /// 0x09 / 0x11 / 0xc9 / 0xcf / 0xf1 are u16 LE (3-byte).</b>
    /// </para>
    /// </summary>
    private const byte ContainerBase = 0xc9;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 24. The window-open bundle in the order the client's own
    /// dependency graph wants.</b> True (default):
    /// </summary>
    /// <remarks>
    /// <code>
    ///   f1 01 BeginCharacterAccess     the mutable-access bool, before any tile exists
    ///   09 0f SetProfile               which profile the loadout belongs to
    ///   87 02 SelectLoadout            which loadout is current
    ///   87 04 SetLoadoutSlots          what is in it   (+ 87 05 per slot, if enabled)
    ///   c9 02 InitEquippedContainers   STORE the container
    ///   c9 06 UpdateEquippedContainer  the ONE packet of the family that NOTIFIES datasources
    ///   f9 01 ProximateItems.List      the right-hand panel
    ///   95 xx re-dress                 law 3, the visual writer goes last
    /// </code>
    /// <para>
    /// False restores round 23's order, which was <c>f9 01</c>, <c>c9 02</c>, <c>c9 06</c>,
    /// <c>09 0f</c>, <c>87 02</c>, <c>87 04</c>, <c>f1 01</c>, <c>95</c>.
    /// </para>
    /// <para>
    /// <b>Why the order can matter at all.</b> The client's UI decompile is explicit that
    /// <c>0xc9</c> sub 2 and SendSelf <b>store only</b>, and that the datasource rebuild triggers
    /// are exactly <c>FUN_1405ca4f0</c> (<c>0x8704</c>), <c>FUN_1405ca780</c> (<c>0x87</c> sub 5),
    /// <c>FUN_1405cac00</c> and <c>FUN_1405c9c40</c> (<c>0xc9</c> sub 6)
    /// (<c>out/inventory_ui_bindings_native_20260815.c:62-70</c>). Round 23 fired the sub-6
    /// notify <i>before</i> naming the loadout, so the one rebuild in the bundle ran against a
    /// loadout the client had not been told about yet, and the later <c>0x8704</c> rebuild ran
    /// against containers that were stored but not re-notified. Putting every STORE ahead of the
    /// single NOTIFY removes that question. The access grant moves to the front for a plainer
    /// reason: it is the bool that decides whether anything the player then grabs may move, and
    /// there is no state it depends on.
    /// </para>
    /// <para>
    /// <b>This is a HYPOTHESIS, not a proof.</b> No capture contains a window-open burst — the
    /// reference implementation recorded player never opened an inventory (<c>invdump/inventory_1118_c2s.txt</c>
    /// has no inventory action of any kind), so ordering has no oracle. It is switched for
    /// exactly that reason.
    /// </para>
    /// </remarks>
    internal static readonly bool GateOrderedWindowBundle = true;

    // ---- ROUND 25 — the window-open bundle now has an ORACLE -------------------------------------

    /// <summary>
    /// <b>The order the window-open bundle goes out in.</b> Round 24 said, in this file, that the
    /// order was "a HYPOTHESIS, not a proof … no capture contains a window-open burst". That is no
    /// longer true. <c>research/refsessions\20260821-193623\packets.log</c> is eight minutes
    /// of a human playing the click-proven TS-1087 reference on THIS client, and it contains
    /// <b>nine</b> <c>InventoryWindow open</c> events. Every one of them is answered with the same
    /// four packets, in the same order, and with nothing else:
    ///
    /// <code>
    ///   19:38:24.732  s2c  154 B  ProximateItems.List                      f9 01
    ///   19:38:24.732  s2c  603 B  Container.InitEquippedContainers         c9 02
    ///   19:38:24.733  s2c  718 B  Loadout.SetLoadoutSlots                  87 04
    ///   19:38:24.733  s2c   32 B  AccessedCharacter.BeginCharacterAccess   f1 01
    /// </code>
    ///
    /// <para>
    /// <b>What the reference does NOT send at window open, and we did:</b>
    /// <c>Container.UpdateEquippedContainer</c> (<c>c9 06</c>), <c>Command.SetProfile</c>
    /// (<c>09 0f</c>) and <c>Loadout.SelectLoadout</c> (<c>87 02</c>). The last two it never sends
    /// at all, in the whole session: its <c>cPacketIdLoadoutsBase</c> census is 87
    /// <c>SetLoadoutSlots</c> + 33 <c>SelectSlot</c> and nothing else. So the loadout is named by
    /// the <c>loadoutId</c> field inside <c>87 04</c> (and by <c>SendSelfToClient</c>'s
    /// <c>loadoutSlots</c>, which r24 restored), never by a separate selection packet.
    /// </para>
    /// <para>
    /// <b>The one thing the reference cannot settle</b> is the trailing <c>0x95</c> re-dress. The
    /// reference is Just Survive content whose wearables have real <c>MODEL_NAME</c> values in
    /// this client's datasheet; our KOTK wearables do not, so the client-side <c>87 04</c>
    /// self-apply strips them and round 23 had to re-assert. That packet therefore stays, under
    /// its own owner's switch (<c>ZoneCharacterEquipment.ReassertAfterStrip</c>), and is listed as
    /// a stated deviation rather than silently dropped.
    /// </para>
    /// </summary>
    internal enum WindowBundle
    {
        /// <summary>The reference session's own four packets, in its own order. Default.</summary>
        Reference,

        /// <summary>Round 24's dependency-ordered eight. <see cref="GateOrderedWindowBundle"/>.</summary>
        Gate,

        /// <summary>Round 23's order.</summary>
        R23,
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> <see cref="WindowBundle.Reference"/> (default) replays the
    /// reference session's bundle exactly. <see cref="WindowBundle.Gate"/> and
    /// <see cref="WindowBundle.R23"/> restore round 24's and round 23's orders, which are what the
    /// 19:24 and 21:16 click tests ran.
    /// </summary>
    internal static readonly WindowBundle WindowBundleOrder = WindowBundle.Reference;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): putting on a container item re-declares the
    /// container set (<c>c9 02</c>) in the same burst, which is what the reference does. False:
    /// round 24's behaviour — the client learns about the new bag at the next window open.
    /// </summary>
    internal static readonly bool ReDeclareContainersOnWear = true;

    /// <summary>
    /// The packets an <c>InventoryWindow open</c> is answered with. Called from
    /// <c>ZonePacketHandler</c>'s UIEvent branch (one line, declared).
    ///
    /// <para>
    /// The re-dress is NOT included: it belongs to <c>ZoneCharacterEquipment</c> and the caller
    /// appends it, so this method stays a pure statement about the inventory families.
    /// </para>
    /// </summary>
    public static List<byte[]> WindowOpenBundle(ZoneSession session) =>
        WindowBundleOrder switch
        {
            WindowBundle.Reference =>
            [
                // f9 01 — the right-hand panel FIRST. The reference recomputes proximity as part
                // of opening the window and the list precedes every container packet in all nine
                // of its opens.
                .. ZoneProximity.OnInventoryOpened(session),

                // c9 02 — the container STORE, carrying its items.
                InitEquippedContainers(session),

                // 87 04 — what is in the loadout, and which slot is current. This is the packet
                // whose client-side self-apply rebuilds the grids.
                // ROUND 26: SetLoadoutSlotsBurst, not SetLoadoutSlots — any loadout occupant the
                // client has never been handed an ItemAdd for gets one FIRST, which is the
                // reference's invariant (all 13 guids of its login 87 04 are inside its SendSelf).
                // After the first burst of a session this adds nothing, so the window bundle
                // stays the reference's four packets. See ZoneLoadout.DeclareLoadoutItems.
                .. ZoneLoadout.SetLoadoutSlotsBurst(session),

                // f1 01 — the mutable-access bool, LAST. Round 24 put it first on the argument
                // that "it depends on nothing"; the oracle puts it last, and the oracle is the
                // server whose drags the user says work.
                BeginCharacterAccess(session),
            ],

            WindowBundle.Gate =>
            [
                BeginCharacterAccess(session),
                .. ZoneLoadout.Burst(session),
                InitEquippedContainers(session),
                UpdateEquippedContainer(session),
                .. ZoneProximity.OnInventoryOpened(session),
            ],

            _ =>
            [
                .. ZoneProximity.OnInventoryOpened(session),
                InitEquippedContainers(session),
                UpdateEquippedContainer(session),
                .. ZoneLoadout.Burst(session),
                BeginCharacterAccess(session),
            ],
        };



    /// <summary>
    /// One <c>containerData</c> block.
    ///
    /// <para>
    /// <b>Layout is the byte-walked one</b>, lifted from <see cref="ZoneSendSelf"/>'s
    /// <c>WriteContainers</c> — the same reader, reached from a different packet:
    /// </para>
    /// <code>
    ///   FUN_14036f930:  u64 -> node+0x00    guid
    ///                   u32 -> node+0x08    definitionId
    ///                   u64 -> node+0x10    associatedCharacterId
    ///                   u32 -> node+0x2c    slots
    ///                   FUN_14037f470       items array
    ///                   u8  -> node+0x29    showBulk
    ///                   u32 -> node+0x30    maxBulk
    ///                   u32 -> node+0x34    unknownDword1
    ///                   u32 -> node+0x38    bulkUsed
    ///                   u8  -> node+0x3c    hasBulkLimit
    ///   FUN_14037f470:  [i32 count] then per element
    ///                   u32 -> node+0x68    itemDefinitionId (hash key)
    ///                   FUN_140372230       *** the 62-byte item element ***
    /// </code>
    /// <para>
    /// Note where the scalars sit: <c>showBulk</c> and the three bulk dwords come AFTER the items
    /// array, not grouped with <c>slots</c> where the field NAMES would put them. That ordering
    /// is the whole reason the decompile was walked rather than the schema read.
    /// </para>
    /// </summary>
    private static void WriteContainerData(PacketWriter w, ZoneSession session) =>
        WriteContainerData(
            w,
            session,
            ContainerGuidFor(session),
            ContainerDefinitionFor(session),
            session.Inventory,
            ContainerMaxBulkFor(session),
            (uint)BulkUsed(session));

    /// <summary>
    /// The same block for an EXPLICIT container, so that a session wearing more than one
    /// container item can declare all of them the way the reference does. See
    /// <see cref="DeclareAllLoadoutContainers"/>.
    /// </summary>
    private static void WriteContainerData(
        PacketWriter w,
        ZoneSession session,
        ulong containerGuid,
        uint containerDefinitionId,
        IReadOnlyList<InventoryItem> items,
        uint maxBulk,
        uint bulkUsed)
    {
        w.WriteUInt64(containerGuid);                       // guid                  node+0x00
        w.WriteUInt32(containerDefinitionId);               // definition_id         node+0x08
        w.WriteUInt64(session.Character.CharacterId);       // associated_char_id    node+0x10
        w.WriteUInt32(ContainerSlots);                      // slots                 node+0x2c

        w.WriteUInt32((uint)items.Count);                   // items_count
        foreach (InventoryItem item in items)
        {
            w.WriteUInt32(item.ItemDefinitionId);           // item_def_id (hash key) node+0x68
            WriteItemElement(w, session, item, containerGuid, containerDefinitionId);
        }

        w.WriteUInt8(1);                                    // show_bulk             node+0x29
        w.WriteUInt32(maxBulk);                             // max_bulk              node+0x30
        w.WriteUInt32(ContainerUnknownDword1For(session));   // unk_dword_1           node+0x34
        w.WriteUInt32(bulkUsed);                            // bulk_used             node+0x38
        w.WriteUInt8(1);                                    // has_bulk_limit        node+0x3c
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 24, and the one change in this round with a NEW ORACLE behind it.</b>
    /// True (default): <see cref="InitEquippedContainers"/> declares EVERY loadout slot that holds
    /// a container item, not just the active carry bag. False: round 23's single container.
    ///
    /// <para>
    /// <b>The oracle.</b> The reference server, run locally on the TS-1087 build this client is
    /// click-proven against (<c>out/refsessions/20260821-185613-r24final/packets.log:34+</c>,
    /// <c>ref-oracle</c>'s rig), sends its <c>c9 02</c> with <c>containers_count = 3</c>:
    /// </para>
    /// <code>
    ///   c9 02 00 &lt;cid&gt; &lt;cid&gt; 03000000
    ///     slot 10  guid 0x300000000024393c  def 21  slots 9999  items 0  bulk 0/50
    ///     slot 14  guid 0x300000000024393e  def 29  slots 9999  items 0  bulk 0/50
    ///     slot 25  guid 0x300000000024393d  def 49  slots 9999  items 2  bulk .../50
    /// </code>
    /// <para>
    /// Three containers, keyed by LOADOUT SLOT, each with its own guid, its own definition and its
    /// own item list — and two of the three are EMPTY. We declared exactly one. A loadout slot
    /// that holds a container item and has no declared instance is precisely the case the client's
    /// <c>LoadoutSlotContainerDataSource</c> getter <c>FUN_140b77230</c> cannot resolve: it reads
    /// the item definition's <c>+0x1f4</c> containerDefinitionId, looks the live container up in
    /// the <c>pcData+0x10ff8</c> manager, and renders tiles and bulk ONLY when it finds one
    /// (<c>docs/ghidra-knowledge/02-decompiled-functions-by-subsystem.md:528-534</c>). Our starter
    /// loadout has put a pouch in slot 25 since round 21 and has never declared it.
    /// </para>
    /// <para>
    /// The ACTIVE bag keeps the item list; the others are declared empty, because this server's
    /// inventory model is one flat list per session and inventing a second one would be a fiction.
    /// That is a real deviation from the reference and it is written here rather than hidden: the
    /// reference's slot-25 pouch holds its two items and ours will hold none until the model has
    /// per-container item lists.
    /// </para>
    /// </summary>
    internal static readonly bool DeclareAllLoadoutContainers = true;

    /// <summary>
    /// Every loadout slot this session wears a container in, ascending, with the ACTIVE carry slot
    /// first — the reference orders by slot and puts no special weight on the active one, but
    /// ours has to stay first so that a reader looking for "the bag" finds it where round 23 left
    /// it.
    /// </summary>
    internal static List<(uint Slot, InventoryItem Item)> LoadoutContainers(ZoneSession session)
    {
        uint active = ContainerLoadoutSlotFor(session);
        var found = new List<(uint Slot, InventoryItem Item)>();

        foreach (KeyValuePair<uint, InventoryItem> entry in session.Loadout.OrderBy(e => e.Key))
        {
            // ⚠ PARAM1 IS NOT A CONTAINER FLAG. It is a multi-purpose column, and the FISTS
            // (item 85, Weapon_Empty) carry PARAM1 = 12, which happens to be a real container
            // definition id — so a bare IsContainerItem test declares the player's hands as a
            // bag. The reference's own three containers are slots 10, 14 and 25, all wearables;
            // it never declares the weapon slot. Excluding weapons is what makes ours agree.
            if (!entry.Value.Projected
                && IsContainerItem(entry.Value.ItemDefinitionId)
                && !IsWeapon(entry.Value.ItemDefinitionId))
            {
                found.Add((entry.Key, entry.Value));
            }
        }

        int activeAt = found.FindIndex(e => e.Slot == active);

        if (activeAt > 0)
        {
            (uint Slot, InventoryItem Item) carrier = found[activeAt];
            found.RemoveAt(activeAt);
            found.Insert(0, carrier);
        }

        return found;
    }

    /// <summary>
    /// AccessedCharacter_BeginCharacterAccess (0xf1 0x0001), addressed to the player's OWN
    /// character.
    ///
    /// <para>
    /// This is the round-9 root cause, and it is the difference between an inventory you can look
    /// at and one you can use: every client-initiated equip, move and drag on 1087 is gated on an
    /// access bool that ONLY an inbound BeginCharacterAccess writes. The apply function
    /// <c>FUN_140602960</c> (<c>out/begincharacteraccess_apply_20260815.c</c>) takes the self
    /// path when the two guids match and does nothing else:
    /// </para>
    /// <code>
    ///   if (local_res18 == local_res10) {              // objectCharacterId == own characterId
    ///     bVar8 = local_res10 == *(longlong *)(param_2 + 0x20);   // ... and mutator is self too
    ///     *(bool *)(param_1 + 2) = bVar8;              // THE BOOL
    ///     FUN_140badf30(param_1[5],bVar8);
    ///     return;                                      // itemsData ignored, nothing opens
    ///   }
    /// </code>
    /// <para>
    /// Header is <c>f1 01 00</c> — 0xf1 is one of the u16 LE families (dispatcher
    /// <c>FUN_140602630</c>, <c>out/inventory_datasource_containers_20260814.c</c>, reads the sub
    /// as a 16-bit value at offset 1 and lands its first u64 at offset 3). Base row confirmed at
    /// <c>out/registrations.md</c>: <c>0xf1 / cPacketIdAccessedCharacterBase</c>.
    /// </para>
    /// </summary>
    public static byte[] BeginCharacterAccess(ZoneSession session)
    {
        // ROUND 35 (r35-parachute), one line: every grant goes on the ledger so that exactly one
        // revoke can take it back when the panel closes or the drop teleports the player. See
        // ZoneDropAccess.
        session.CharacterAccessGranted = true;

        var w = new PacketWriter(32);

        w.WriteUInt8(0xf1);
        w.WriteUInt8(0x01);
        w.WriteUInt8(0x00);

        w.WriteUInt64(session.Character.CharacterId);   // objectCharacterId  — self
        w.WriteUInt64(session.Character.CharacterId);   // mutatorCharacterId — self, or the bool
                                                        // is written FALSE and nothing is gained

        // dontOpenInventory. The auto-open Lua fire is on the EXTERNAL-guid path only, so this is
        // inert for a self grant — 1 rather than 0 so that if that ever changes, the grant does
        // not throw a window in the player's face at the moment they gain control.
        w.WriteUInt8(1);

        // ⚠️ THE DEFECT THIS ROUND FIXED, and it is on the ONE packet the self-access law rests
        // on. `itemsData` is a byteswithlength: a u32 BYTE COUNT followed by that many bytes of a
        // nested schema. This wrote the count as 0 and then wrote nothing — a 24-byte packet whose
        // length field says "the nested block is empty" while the nested schema still wants a u32
        // array count and a u32 field inside it.
        //
        // The reference's packer, run as an oracle (tools/tsoracle/inventory/pack.js,
        // `AccessedCharacter.BeginCharacterAccess/self`), emits THIRTY-TWO bytes:
        //
        //   f10100 <obj u64> <mut u64> 01 | 08000000 | 00000000 00000000
        //                                   ^len = 8   ^items count  ^unknownDword1
        //
        // and the reference sends exactly this shape for the self grant
        // (zonepackethandlers.ts, InventoryWindow/open: `itemsData: { items: [], unknownDword1: 0 }`).
        // A client that reads a 0-length block where 8 bytes of schema are expected has no reason
        // to report anything — the round-9 symptom was the context menu never offering Equip and
        // drags never emitting Container.MoveItem, which is what a silently-refused access grant
        // looks like from the player's side.
#pragma warning disable CS0162 // The else is unreachable while the switch is true — that IS the switch.
        if (ReferenceAccessItemsData)
        {
            w.WriteUInt32(8);                           // itemsData byte length
            w.WriteUInt32(0);                           // itemsData.items — none
            w.WriteUInt32(0);                           // itemsData.unknownDword1
        }
        else
        {
            w.WriteInt32(0);                            // the old, short form
        }
#pragma warning restore CS0162

        return CheckSize(
            w.ToArray(),
            ReferenceAccessItemsData
                ? BeginCharacterAccessBytes
                : LegacyBeginCharacterAccessBytes,
            "BeginCharacterAccess");
    }

    /// <summary>
    /// The 62-byte item element, reader <c>FUN_140372230</c>.
    ///
    /// <para>
    /// This is character-for-character the element <see cref="ZoneSendSelf"/> writes for its
    /// <c>items1</c> array — the one proved twice at exactly the predicted size. It is repeated
    /// here rather than shared because that one lives inside a guarded, currently-unreachable
    /// block owned by another wave; when the two are merged, THIS is the copy with a live caller.
    /// </para>
    /// <para>
    /// 62 bytes: 4 def id + 4 tint + 8 guid + 4 count + 1 hasSubData + 8 container guid + 4
    /// container def + 4 container slot + 4 base durability + 4 current durability + 4 max
    /// durability + 1 bool + 8 owner + 4 effect id.
    /// </para>
    /// </summary>
    private static void WriteItemElement(PacketWriter w, ZoneSession session, InventoryItem item) =>
        WriteItemElement(w, session, item, ContainerGuidFor(session), ContainerDefinitionFor(session));

    private static void WriteItemElement(
        PacketWriter w,
        ZoneSession session,
        InventoryItem item,
        ulong containerGuid,
        uint containerDefinitionId)
    {
        w.WriteUInt32(item.ItemDefinitionId);               // item_def_id
        w.WriteUInt32(0);                                   // tint_id
        w.WriteUInt64(item.Guid);                           // guid
        w.WriteUInt32((uint)item.Count);                    // count
        w.WriteUInt8(0);                                    // has_sub_data — omits the nested block
        w.WriteUInt64(containerGuid);                       // container_guid
        w.WriteUInt32(containerDefinitionId);               // container_def_id
        w.WriteUInt32(item.ContainerSlotId);                // container_slot_id
        // Durability. The reference's getItemBaseDurability (zoneserver.ts) answers 0 for a
        // generic and 2000 for a weapon, and the capture agrees — every clothing element is
        // 0/0/0 and the two non-clothing ones carry real numbers. Only weapons are given a value
        // here because only weapons are a case this server can source; everything else keeps the
        // 0/0/0 it has always sent.
        uint durability = IsWeapon(item.ItemDefinitionId) ? WeaponBaseDurability : 0;
        // pGetItemData: baseDurability and maxDurabilityFromDefinition are the DEFINITION's
        // value, currentDurability is the item's own (basefullcharacter.ts:1283-1287). The
        // reference session's 77 per-shot ItemUpdates carry 2000 / 1876.. / 2000 for the AK-47.
        uint current = item.CurrentDurability >= 0 ? (uint)item.CurrentDurability : durability;

        w.WriteUInt32(durability);                          // base_durability
        w.WriteUInt32(current);                             // current_durability
        w.WriteUInt32(durability);                          // max_durability_from_def

        // ⚠️ 2026-08-20: this was 0 and the reference writes TRUE — `unknownBoolean1: true` in
        // pGetItemData (basefullcharacter.ts), and byte 64 of all 16 captured ItemAdd elements is
        // 0x01. It is the only field of the 62-byte element that did not match the wire.
        w.WriteUInt8(ReferenceItemElementBoolean ? (byte)1 : (byte)0);   // unk_bool_13

        w.WriteUInt64(session.Character.CharacterId);       // owner_character_id
        w.WriteUInt32(0);                                   // effect_id
    }

    /// <summary>
    /// The same 62-byte element, written for a WORLD item that nobody owns yet — the proximity
    /// panel's rows (<see cref="ZoneProximity"/>).
    ///
    /// <para>
    /// It is this file's writer rather than a copy in <see cref="ZoneProximity"/> because the
    /// client parses all three uses — ItemAdd, the container list and the proximity list — with
    /// the SAME reader (<c>FUN_140372230</c>). Two copies of a 62-byte layout is two places to fix
    /// when one field moves, and this element has already had one field wrong once (the
    /// <see cref="ReferenceItemElementBoolean"/> round).
    /// </para>
    /// <para>
    /// Three fields differ from a carried item and all three are "it is on the ground": the
    /// container guid is 0 and the container definition is 0 (it is in no container), and the
    /// owner is the ItemObject. The item guid is a separate positive <c>0x3...</c> instance guid;
    /// the list's trailing associated-character field is the world entity guid the client names
    /// back to us when the row is clicked.
    /// </para>
    /// </summary>
    internal static void WriteWorldItemElement(PacketWriter w, WorldEntity entity)
    {
        w.WriteUInt32(entity.ItemDefinitionId);             // item_def_id
        w.WriteUInt32(0);                                   // tint_id
        w.WriteUInt64(entity.ItemGuid);                     // guid — positive item instance
        w.WriteUInt32((uint)Math.Max(entity.StackCount, 1)); // count
        w.WriteUInt8(0);                                    // has_sub_data
        w.WriteUInt64(0);                                   // container_guid — none, it is loose
        w.WriteUInt32(0);                                   // container_def_id
        w.WriteUInt32(0);                                   // container_slot_id

        uint durability = IsWeapon(entity.ItemDefinitionId) ? WeaponBaseDurability : 0;

        w.WriteUInt32(durability);                          // base_durability
        w.WriteUInt32(durability);                          // current_durability
        w.WriteUInt32(durability);                          // max_durability_from_def
        w.WriteUInt8(ReferenceItemElementBoolean ? (byte)1 : (byte)0);   // unk_bool_13

        // ownerCharacterId = the ITEM OBJECT's own guid, not 0 and not a player's. Straight from
        // getProximityItems (zoneserver.ts:1732ff, `ownerCharacterId: object.characterId`) and
        // confirmed against the packer oracle: byte 120 of the 80-byte one-item list is the
        // object guid, appearing TWICE — here and again as associatedCharacterGuid at the end.
        w.WriteUInt64(entity.CharacterId);                  // owner_character_id

        // effectId 0. The reference sets `unknownDword9: 1` here, but that name does not exist in
        // the 1087 itemSchema — the field is `effectId` — so the value is dropped and the packer
        // emits 0. Verified: bytes 136-139 of the oracle's one-item list are 00000000. Writing 1
        // "because the reference implementation says so" would have been a real divergence from the
        // reference's own WIRE.
        w.WriteUInt32(0);                                   // effect_id
    }

    /// <summary><c>getItemBaseDurability</c>'s answer for a weapon (zoneserver.ts).</summary>
    internal const uint WeaponBaseDurability = 2000;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the 62-byte item element's <c>unknownBoolean1</c> is
    /// written 1, matching <c>pGetItemData</c> and all 16 captured elements. False restores the 0
    /// this file wrote before 2026-08-20.
    ///
    /// <para>
    /// It is a switch rather than a straight fix because the field's MEANING is unknown — the name
    /// is <c>unknownBoolean1</c> in the reference too — and this element is also written into the
    /// container packets that make the inventory window render. If the pouch stops drawing, this is
    /// a one-flag bisect.
    /// </para>
    /// </summary>
    private const bool ReferenceItemElementBoolean = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 23).</b> True (default): <c>ItemAdd</c>'s weapon tail carries the
    /// weapon's REAL ammo slot and fire group, at the widths the client's own reader uses. False:
    /// exactly the round-22 shape — every field zero, and a <b>u32</b> firegroups count — which is
    /// what this file wrote until 2026-08-21.
    ///
    /// <para>
    /// <b>The round-22 tail was wrong twice, and the second one is a width.</b> It wrote
    /// <c>ammo_slots_count = 0</c> and <c>fire_groups_count = 0</c> for every weapon, so a
    /// picked-up rifle reached the client with no magazine and no fire group; and it wrote that
    /// second count as a <b>u32</b>, which is three bytes more than the client reads, so every
    /// field after it landed at the wrong offset and the reader ran past the end of the
    /// length-prefixed body and set its own error flag.
    /// </para>
    /// <para>
    /// <b>The layout is PROVEN from the client, which is what the capture cannot do</b> — the
    /// capture never adds a weapon (16/16 <c>ItemAdd</c>s are non-weapons, 78 B). ClientUpdate
    /// <c>11 02 00</c> lands in <c>FUN_140404f20</c> case 2, whose reader
    /// (<c>FUN_14036e580</c>) takes <c>u8, s16, u64 characterId, i32 length</c> and hands the
    /// span on; the self path <c>FUN_140632270</c> calls <c>FUN_1404fdba0</c>, which invokes the
    /// item object's <b><c>vtable + 0x48</c></b> deserialiser over that span. For a weapon item
    /// that slot is <c>FUN_140b416d0</c>:
    /// </para>
    /// <code>
    /// FUN_1404a7a70   u8                                     unknownData1.unknownBoolean1
    /// FUN_140b3b3a0   FUN_140b3b8e0  i32 count, count x u32   ammoSlots
    ///                 1 byte count,  count x FUN_140b3b650    firegroups   &lt;- u8, NOT u32
    ///                   FUN_140b3b650: u32 firegroupId, 1 byte count,
    ///                                  count x FUN_140b3b2f0 {u8,u32,i32,i32}
    ///                 u8,u8,u32,u8,i8,i8,f32,u8,u32,u8,i32    the thirteen scalars (23 B)
    /// FUN_14037eeb0   i32 count                               characterStats
    /// FUN_14037e950   i32 count                               unknownArray1
    /// </code>
    /// <para>
    /// The reference packer agrees field for field and byte for byte: <c>packItemWeaponData</c>
    /// (shared.ts:1507) calls <c>firegroups</c> an <c>array8</c>, and run under node the whole
    /// packet measures <b>114 B</b> with both arrays empty (37-byte tail) and <b>149 B</b> loaded
    /// (72-byte tail). Two independent sources, one of them the client itself. Decompiles archived
    /// at <c>out\wave20260820-r23\weapon-tail\gh_*.c</c>.
    /// </para>
    /// </summary>
    internal const bool ReferenceWeaponTailContents = true;

    /// <summary>
    /// <b>OFF-SWITCH (round 23).</b> True (default): the single <c>ammoSlots</c> entry carries the
    /// magazine <see cref="ZoneCombat"/> will actually let the player fire — the live round count
    /// for a weapon it has already seen, and the clip size otherwise (which is the same number,
    /// because <c>ZoneCombat.StartWeaponsLoaded</c> hands a newly-seen weapon a full magazine).
    /// False writes 0 rounds, which is the reference's own value for a freshly generated weapon
    /// (<c>new Weapon(item)</c> defaults <c>ammoCount</c> to 0, weapon.ts:38).
    ///
    /// <para>
    /// This is the one place the two halves of "a gun that works" have to agree: the number on the
    /// HUD comes from here, and the number that decides whether a trigger pull is refused comes
    /// from <c>ZoneCombat</c>. Reading the latter is the only way to guarantee they cannot drift.
    /// </para>
    /// </summary>
    internal const bool WeaponTailAmmoFromCombatState = true;

    /// <summary>
    /// The weapon-data tail that follows the item element inside ItemAdd's <c>data</c> block
    /// (<c>packItemWeaponData</c>, shared.ts:1507). Returns how many bytes it wrote, because with
    /// real contents in it the tail is no longer a constant length.
    /// </summary>
    private static int WriteWeaponDataTail(
        PacketWriter w, ZoneSession session, InventoryItem item, uint containerDefinitionId)
    {
        // packItemWeaponData's own fork: `if (!obj["isWeapon"]) return one boolean` (shared.ts).
        // The capture is unambiguous - 16/16 ItemAdds are 78 bytes and end on a single 0x00.
        if (ReferenceWeaponDataTail && !IsWeapon(item.ItemDefinitionId))
        {
            w.WriteUInt8(0);                                // weaponData - not a weapon
            return EmptyWeaponDataTailBytes;
        }

        // One arm of this method is unreachable by design: the switch is a const, so with it
        // false everything below the early return is dead, and with it true the return is.
#pragma warning disable CS0162
        if (!ReferenceWeaponTailContents)
        {
            return WriteLegacyZeroWeaponDataTail(w);
        }

        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(item.ItemDefinitionId);
        uint weaponDefinitionId = ZoneCombatWeapons.WeaponDefinitionIdFor(item.ItemDefinitionId);
        uint fireGroupId =
            ZoneWeaponDefinitions.Rows.TryGetValue(
                weaponDefinitionId, out ZoneWeaponDefinitions.WeaponTableRow row)
                ? row.FireGroupId
                : 0;

        // getWeaponAmmoId's test, taken through the merged profile rather than the raw sheet: the
        // sheet's weapon 10 (the second AR-15 row) has an EMPTY AMMO_SLOTS array, and a sheet zero
        // means "not stated", not "no magazine". ZoneCombatWeapons already resolves that the same
        // way for the firing side, so the tile and the trigger agree about the same gun.
        bool hasAmmoSlot = profile.AmmoItemId != 0 && profile.ClipSize > 0;
        uint ammoInMagazine = hasAmmoSlot ? WeaponTailAmmoCount(session, item, profile) : 0;
        bool hasFireGroup = fireGroupId != 0;

        int bytes = EmptyArraysWeaponDataTailBytes;

        w.WriteUInt8(0);                                    // unknownData1.unknown_boolean_1

        // ammoSlots: array (u32 count), one u32 per element. FUN_140b3b8e0.
        w.WriteUInt32(hasAmmoSlot ? 1u : 0u);               // ammo_slots_count

        if (hasAmmoSlot)
        {
            w.WriteUInt32(ammoInMagazine);                  // ammo_slots[0].ammo_slot
            bytes += AmmoSlotBytes;
        }

        // firegroups: array8 - a ONE-BYTE count. This is the width the round-22 tail got wrong.
        w.WriteUInt8(hasFireGroup ? (byte)1 : (byte)0);     // fire_groups_count  (u8!)

        if (hasFireGroup)
        {
            w.WriteUInt32(fireGroupId);                     // fire_groups[0].firegroup_id
            w.WriteUInt8(ReferenceFireGroupEntries);        // ...unknown_array_1 count (u8)
            bytes += FireGroupHeaderBytes + (ReferenceFireGroupEntries * FireGroupEntryBytes);

            for (int i = 0; i < ReferenceFireGroupEntries; i++)
            {
                w.WriteUInt8(0);                            // unknown_byte_1
                w.WriteUInt32(0);                           // unknown_dword_1
                w.WriteUInt32(0);                           // unknown_dword_2
                w.WriteUInt32(0);                           // unknown_dword_3
            }
        }

        // The thirteen scalars, in the reference's own values (basefullcharacter.ts:1248-1259).
        // Three of them are -1 and that is not a stand-in for "unknown": the packer writes them
        // signed, and a 0 there is a different value the client will believe.
        w.WriteUInt8((byte)WeaponTailEquipmentSlot(session, item, containerDefinitionId));
        w.WriteUInt8(1);                                    // unknown_byte_2  - the reference's 1
        w.WriteUInt32(0);                                   // unknown_dword_1
        w.WriteUInt8(0);                                    // unknown_byte_3
        w.WriteInt8(-1);                                    // unknown_byte_4
        w.WriteInt8(-1);                                    // unknown_byte_5
        w.WriteSingle(0f);                                  // unknown_float_1
        w.WriteUInt8(0);                                    // unknown_byte_6
        w.WriteUInt32(0);                                   // unknown_dword_2
        w.WriteUInt8(0);                                    // unknown_byte_7
        w.WriteInt32(-1);                                   // unknown_dword_3

        w.WriteUInt32(0);                                   // character_stats_count
        w.WriteUInt32(0);                                   // unknown_array_1_count

        return bytes;
#pragma warning restore CS0162
    }

    /// <summary>
    /// How many rounds the magazine holds RIGHT NOW, read from the combat state so the HUD and the
    /// trigger cannot disagree. See <see cref="WeaponTailAmmoFromCombatState"/>.
    /// </summary>
    private static uint WeaponTailAmmoCount(
        ZoneSession session, InventoryItem item, ZoneCombatWeapons.WeaponProfile profile)
    {
        // Unreachable by design either way: the switch is a const.
#pragma warning disable CS0162
        if (!WeaponTailAmmoFromCombatState)
        {
            return 0;
        }

        if (ZoneCombat.StateOf(session).Weapons.TryGetValue(
                item.Guid, out ZoneCombat.WeaponRuntime? live))
        {
            return (uint)Math.Max(live.AmmoCount, 0);
        }

        // Not seen by combat yet. WeaponFor() will create it with exactly this value the first
        // time the client names the guid, so announcing it now is not a guess about the future -
        // it is the same expression. ROUND 29: literally the same expression now, because both
        // sides call ZoneCombat.DefaultMagazineFor - which is 0 for a gun under
        // ReferenceLootParity (the reference's generateItem builds `new Weapon(item)`, ammoCount 0) and 1 for
        // a throwable, whose chamber round 27 proved must never be empty.
        return (uint)Math.Max(
            ZoneCombat.DefaultMagazineFor(item.ItemDefinitionId, profile), 0);
#pragma warning restore CS0162
    }

    /// <summary>
    /// <c>getActiveEquipmentSlot</c> (basefullcharacter.ts:214) — which equipment slot this item is
    /// attached to at the moment the ItemAdd goes out, or 0 for one sitting in a bag.
    ///
    /// <para>
    /// It is COMPUTED from equipItem's own rule rather than read back off the session's attachment
    /// list, because the reference fills <c>_equipment</c> BEFORE it sends the ItemAdd
    /// (basefullcharacter.ts:341-406) — reading our own outfit here would answer with the state
    /// from before this very equip.
    /// </para>
    /// </summary>
    private static uint WeaponTailEquipmentSlot(
        ZoneSession session, InventoryItem item, uint containerDefinitionId)
    {
        // An item in a bag is attached to nothing, and getActiveEquipmentSlot answers 0 for it.
        if (containerDefinitionId != LoadoutContainerDefinitionId)
        {
            return 0;
        }

        // A weapon in the CURRENT loadout slot is in the hand and takes ACTIVE_EQUIP_SLOT_ID
        // (7 = RHand for every gun in the 2017 sheet); anything else takes the slot it renders in.
        if (IsWeapon(item.ItemDefinitionId) && item.ContainerSlotId == session.CurrentLoadoutSlot)
        {
            uint active = GameData.Item2017Column(item.ItemDefinitionId, "ACTIVE_EQUIP_SLOT_ID");

            if (active != 0)
            {
                return active;
            }
        }

        return RenderEquipmentSlotFor(item.ItemDefinitionId, item.ContainerSlotId);
    }

    /// <summary>
    /// The round-22 tail, byte for byte, for <see cref="ReferenceWeaponTailContents"/> = false.
    /// Every field zero and a u32 firegroups count — kept so one flag reverts the whole change.
    /// </summary>
    private static int WriteLegacyZeroWeaponDataTail(PacketWriter w)
    {
        w.WriteUInt8(0);                                    // unknownData1.unknown_boolean_1
        w.WriteUInt32(0);                                   // ammo_slots_count
        w.WriteUInt32(0);                                   // fire_groups_count (u32 - the bug)
        w.WriteUInt8(0);                                    // equipment_slot_id
        w.WriteUInt8(0);                                    // unk_byte_2
        w.WriteUInt32(0);                                   // unk_dword_1
        w.WriteUInt8(0);                                    // unk_byte_3
        w.WriteInt8(0);                                     // unk_byte_4
        w.WriteInt8(0);                                     // unk_byte_5
        w.WriteSingle(0f);                                  // unk_float_1
        w.WriteUInt8(0);                                    // unk_byte_6
        w.WriteUInt32(0);                                   // unk_dword_2
        w.WriteUInt8(0);                                    // unk_byte_7
        w.WriteInt32(0);                                    // unk_dword_3

#pragma warning disable CS0162 // Unreachable by design: the round-21 revert inside the revert.
        if (!ReferenceWeaponDataTail)
        {
            return LegacyWeaponDataTailBytes;
        }
#pragma warning restore CS0162

        w.WriteUInt32(0);                                   // character_stats_count
        w.WriteUInt32(0);                                   // unk_array_1_count

        return LegacyZeroWeaponDataTailBytes;
    }
}
