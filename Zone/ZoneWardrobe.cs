using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>One SkinItemSlot 11/12 row: a weapon-skin CATEGORY.</summary>
/// <param name="SlotId">SkinItemSlot.SLOT_ID — 11 guns, 12 melee.</param>
/// <param name="StaticViewLocation">The gear-screen viewpoint name for that slot.</param>
/// <param name="PrototypeItemId">SkinItemSlotItem.PROTOTYPE_ITEM_ID — the CATEGORY id, wire
/// field 4 of the click, and the ONLY id the client's prototype hash will resolve.</param>
/// <param name="Param1">ClientItemDefinitions.PARAM1 of the prototype — the family key that
/// decides which skins belong to this category.</param>
internal readonly record struct WeaponSkinCategory(
    uint SlotId,
    string StaticViewLocation,
    uint PrototypeItemId,
    uint Param1);

/// <summary>
/// The KOTK main-menu WARDROBE: the grids, what the account owns, and what a tile click does.
///
/// <para>
/// <b>The grid tiles are NOT SkinItemSlotItem.txt.</b> That sheet has 27 rows total — 16 apparel
/// prototypes and 11 weapon-skin rows — nowhere near the ~32 pants tiles the grid draws. The
/// tiles are the client's <c>AcctItemConversions</c> table filtered by apparel ITEM_CLASS: every
/// conversion row whose REWARD_ITEM_ID is an item in one of the nine apparel classes gets a tile
/// in that class's slot grid, padlocked until the server announces ownership of its
/// ACCOUNT_ITEM_ID. The 27 rows are something else entirely — the apparel ones are per-slot
/// defaults, and the weapon ones are CATEGORIES, not tiles.
/// </para>
/// <para>
/// <b>The ACCOUNT_ITEM_ID is the load-bearing id, and 0 is fatal.</b> Ghidra, artifact
/// <c>out/accountitems_lock_gate_and_conversions_20260814.c</c> FINDING 5: the wardrobe editor's
/// datasource push (<c>FUN_1405c45a0</c>) looks each announced skin item's wire dword2 up in the
/// AcctItemConversion table (keyed by ACCOUNT_ITEM_ID, requiring REWARD_ITEM_ID &gt; 0) and pushes
/// NOTHING on a miss. Sending 0 there leaves the editor empty, Flash never runs its select
/// callback, the manager's selected-collection field stays 0, and the equip gate silently no-ops
/// every tile click. Every skin element in every packet below therefore carries a real
/// ACCOUNT_ITEM_ID or the item is not announced at all.
/// </para>
/// <para>
/// <b>Weapon skins are a THREE-level selection</b>, not two: SLOT TYPE (1 apparel / 2 weapons) ->
/// SLOT (11 guns / 12 melee) -> CATEGORY (AR-15, AK-47, machete…) -> the skin grid. A weapon skin
/// is a COMPLETE weapon item sharing its base weapon's PARAM1, which is what makes the world
/// carry gameplay-neutral, and membership of a category IS PARAM1 equality.
/// </para>
/// <para>
/// PERSISTENCE: selections live on the <see cref="ZoneSession"/> and die with it. The shared
/// save-file layer (<c>%APPDATA%\h1emu\*.json</c>, shapes in the reference's
/// <c>src\types\savedata.ts</c>) is a later wave, and half a save format is worse than none.
/// </para>
/// </summary>
internal static class ZoneWardrobe
{
    /// <summary>
    /// Master switch for the whole wardrobe — grant, announce and the click handlers. False
    /// returns the login push to the pre-wardrobe configuration in one rebuild. Camera and
    /// mannequin work is separate and unaffected.
    ///
    /// <para>
    /// <c>static readonly</c> rather than <c>const</c> on purpose: as a const the compiler folds
    /// the guards away and then warns that the disabled paths are unreachable, which would mean
    /// deleting the very guards this switch exists to provide.
    /// </para>
    /// </summary>
    internal static readonly bool Enabled = true;

    // ---- ROUND 22 switches (wardrobe-menu agent) ----------------------------------------------

    /// <summary>
    /// <b>THE ROUND-22 FIX for "not all skins work".</b> Every 0xad22 collection element names its
    /// CATEGORY's SkinItemSlotItem PROTOTYPE_ITEM_ID (apparel as well as weapons) and carries
    /// <see cref="FlagOverridePreviewOnly"/>, instead of naming the skin's own id with a zero flag.
    ///
    /// <para>
    /// PROVEN, verbatim, from the editor datasource push <c>FUN_1405c45a0</c>
    /// (<c>out/_tmp_decomp_run6.txt</c>). Its per-element survival predicate is a CONJUNCTION:
    /// <code>
    /// slotDef = FUN_141637c50(slotTable, elem-&gt;itemDefinitionId) != 0
    ///   &amp;&amp; row = FUN_1416a56a0(slotDef, elem-&gt;itemDefinitionId) != 0        // MUST be a PROTOTYPE
    ///   &amp;&amp; (elem-&gt;byte1 &gt; 0x7f || (slotDef.SELECT_PREVIEW_ONLY &lt; 1 &amp;&amp; row.SELECT_PREVIEW_ONLY &lt; 1))
    ///   &amp;&amp; AcctItemConversion[elem-&gt;dword2].REWARD_ITEM_ID &gt; 0
    /// </code>
    /// The <c>row != 0</c> conjunct sits OUTSIDE the OR, so a non-prototype itemDefinitionId drops
    /// the element before anything else is looked at. This server named each apparel skin by its
    /// OWN id, and only 13 of 536 apparel ids are prototypes — so 523 of 536 apparel elements were
    /// discarded by the client, and 3 of the surviving 13 died on SELECT_PREVIEW_ONLY. Ten tiles
    /// reached the editor datasource out of 536 announced.
    /// </para>
    /// <para>
    /// The flag byte matters independently: SkinItemSlot row 10 (bodyarmor) carries
    /// SELECT_PREVIEW_ONLY = 1 <i>at the slot level</i>, so without <c>0x80</c> every one of the
    /// 27 bodyarmor tiles is dropped whatever else is right.
    /// </para>
    /// <para>
    /// False restores the round-21 shape byte-for-byte (own id, flag 0 on apparel).
    /// </para>
    /// </summary>
    private const bool PrototypeKeyedCollectionTiles = true;

    /// <summary>
    /// The 0xad22 <c>items[]</c> (worn) rows and the collection members are keyed by the CATEGORY
    /// prototype id rather than by the wardrobe SLOT id.
    ///
    /// <para>
    /// PROVEN by <c>FUN_1416a4a50(mgr, mgr+0x180, mgr+0x18c)</c> (<c>out/_tmp_ws_worn.txt</c>): the
    /// OUTER key is <c>mgr+0x180</c> = SkinItemSlot.SLOT_TYPE_ID (which collection), and the INNER
    /// key — the wrapper dword at <c>elem+0x28</c>, bucketed <c>% 0xb</c> — is <c>mgr+0x18c</c>,
    /// which <c>FUN_1405c5860</c> feeds straight into <c>FUN_1416a56a0(slotDef, itemId)</c>, i.e.
    /// it is a PROTOTYPE_ITEM_ID, not a slot id. The user's own click wire confirms it from the
    /// other direction: field 4 of every captured 0xad31 is a prototype (2158 head, 3250 chest,
    /// 2121 back, 2109 legs, 10/1374/1373 guns), never a slot number.
    /// </para>
    /// <para>
    /// It also fixes a collision that was invisible: the eleven WEAPON worn rows were keyed by
    /// <c>SlotId</c>, so nine of them shared the key 11 and two shared 12. Keyed by category they
    /// are eleven distinct rows, one per category, which is what the UI asks for.
    /// </para>
    /// </summary>
    private const bool CategoryKeyedSkinRows = true;

    /// <summary>
    /// A weapon-category tile click puts the chosen skin into the menu character's RIGHT HAND
    /// (equipment slot 7) so the pick is VISIBLE.
    ///
    /// <para>
    /// Until round 21 the only surface a weapon pick rendered on was the yard mannequin, and
    /// <c>ZoneStaticView.UseYardMannequin</c> is now false (the reference sends zero 0xd6 —
    /// <c>wave20260820/menu_visual_parity.md</c> §4). The 19:31 click-test is the proof of what
    /// that left behind: eight weapon tiles were clicked, all eight resolved and were recorded,
    /// and all eight emitted a <c>SetCharacterEquipment</c> BYTE-IDENTICAL to the one before it.
    /// Nothing on screen could change. The reference's menu character is the real
    /// <c>SendSelfToClient</c> player and its slot 7 already carries a weapon in our own login
    /// outfit (item 68, <c>Weapon_M16A4.adr</c>), so this swaps that one attachment and nothing
    /// else — no loadout, no container, no CreateItem (law: the equipItem/container trap).
    /// </para>
    /// </summary>
    private const bool WeaponPreviewInHand = true;

    /// <summary>
    /// 0xad23 <c>Items.SetSkinItem</c> is written the way the CAPTURE writes it: the
    /// <c>unknownQword1</c> guid is the CHARACTER's id and <c>unknownByte1</c> is <c>0x01</c>.
    ///
    /// <para>
    /// Capture bytes, byte-identical in all seven sessions of <c>game_clean.pcapng</c>
    /// (<c>out/zonedecode_menu/channeldata_111*_s2c.txt</c>), e.g.
    /// <c>ad23 01000000 b5080000 367aff0eacc09361 720e0000 01</c> — item 2229, guid = the
    /// character id <c>0x6193c0ac0eff7a36</c> that the same session's SendSelfToClient carries,
    /// ACCOUNT_ITEM_ID 3698 (which is exactly AcctItemConversions' row for reward 2229), flag 1.
    /// This server sent a synthesised per-item guid and flag 0x80. <c>FUN_1405c3d70</c>, the
    /// 0xad23 handler, is not decompiled in any artifact, so the capture is the only authority
    /// there is (law 1a) and it is unanimous.
    /// </para>
    /// </summary>
    /// <remarks><c>static readonly</c> not <c>const</c>: as a const the compiler folds the
    /// guard away and then warns that the revert branch is unreachable, which would mean
    /// deleting the very branch the switch exists to provide (same reason as
    /// <see cref="Enabled"/>).</remarks>
    private static readonly bool SkinItemMatchesCapture = true;

    /// <summary>
    /// Announce the worn skin of every category with its own 0xad23 at login, immediately after
    /// the three manager packets.
    ///
    /// <para>
    /// CAPTURE-PROVEN: the reference sends exactly twelve 0xad23 packets in the login burst, right
    /// after SendSelfToClient and the 0xc9 character-access packet, and repeats them on the game
    /// gateway — and it sends NO 0xad10, NO 0xad22 and NO 0xad27 at all. It is the only way its
    /// client is told what is currently worn. This server told the client only through 0xad22's
    /// worn array, whose consumer <c>FUN_140ba3820</c> nobody has decompiled.
    /// </para>
    /// </summary>
    private const bool AnnounceWornSkinItemsAtLogin = true;

    /// <summary>
    /// <b>ROUND 35 — "weapons aren't automatically skinning when picking them up".</b> The
    /// <c>0xad23</c> rows go out at <b>ClientIsReady</b> as well, i.e. into the WORLD, not only
    /// into the menu.
    ///
    /// <para>
    /// <b>WHY THIS IS THE BUG.</b> Round 29's <see cref="NoManagersAtReady"/> withheld four
    /// packets from the ready reply — 0xad10, 0xad22, 0xad27 <i>and</i> 0xad23 — because the
    /// first three drive the client's DynamicAppearance recomposite (the purple suit). 0xad23
    /// drives nothing of the sort and the reference implementation's ADMIN capture sends it in the MATCH session
    /// twice: <c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c> L14-L36 (+211 ms,
    /// interleaved with the 3,598-B SendSelfToClient) and L46-L75 (+5,220 ms, the ClientIsReady
    /// reply) — 21 rows each time, including the three WEAPON rows
    /// <c>ad2301000000 0a000000 &lt;char&gt; 730e0000 01</c> (category 10 AR-15 → account item
    /// 3699), <c>b5080000 … 720e0000</c> (2229 AK-47 → 3698) and <c>02000000 … 790e0000</c>
    /// (2 M1911A1 → 3705). Those three are exactly the picks the user made in the reference's menu at
    /// +73.6 s / +77.1 s / +81.7 s (<c>ops\Items__cItemPacketIdRequestSetSkinItemByItemId.txt</c>).
    /// Meanwhile <c>0xad10 / 0xad22 / 0xad27</c> appear <b>zero</b> times in the whole capture,
    /// so keeping those withheld is still capture-parity.
    /// </para>
    /// <para>
    /// <b>WHAT THE CLIENT DOES WITH IT.</b> Nothing else on the reference wire mentions a weapon skin: no
    /// <c>95 02</c> is ever sent for equipment slot 7 (slot 7 is <c>Weapon_Empty.adr</c> in every
    /// 0x9501 of the session), the 145-B weapon <c>11 02 ItemAdd</c> tail carries firegroups and
    /// durability and no skin field, and the 660-B <c>87 04</c> loadout rows carry
    /// <c>{hotbar, 17, slot, def, guid, 0xff, slot}</c> and no skin column. The pairing
    /// "weapon definition → account skin item" is stated ONCE per session by 0xad23 and the
    /// client applies it itself to any gun of that definition. Our world client never received
    /// the table at all (19:53 click-test, <c>server.log.utf8.txt</c> L983
    /// "0xad10/0xad22/0xad27/0xad23 withheld", and ClientIsReady #2 at L2195 is
    /// <c>wardrobe=no</c>) — so no gun it picked up could ever be skinned.
    /// </para>
    /// </summary>
    internal const bool SkinItemsAtReady = true;

    /// <summary>
    /// <b>ROUND 35 — the login announce's FIRST dword is the CATEGORY, never the pick.</b>
    ///
    /// <para>
    /// <c>ad 23</c> is <c>{u32 1, u32 categoryPrototype, u64 char, u32 accountItem, u8 1}</c> and
    /// the two fields are independent: the reference's announce says
    /// <c>(3250 → 2088)</c>, <c>(2668 → 2324)</c>, <c>(2109 → 2177)</c> — the CATEGORY on the
    /// left and the chosen item's account id on the right (menu-wardrobe-report §2.1), and after
    /// the picks the reference's match session says <c>(2209 → 3697)</c>, <c>(2215 → 3696)</c>,
    /// <c>(10 → 3699)</c>, <c>(2229 → 3698)</c>, <c>(2 → 3705)</c>
    /// (<c>packets_1119_53544.log</c> L46-L75). This writer put the PICK in both fields, which
    /// is invisible while nothing is picked (the two are then the same id, which is why every
    /// dump and every previous click-test looked right) and wrong the instant one is: a chosen
    /// AR-15 skin went out as <c>(2592 → 2673)</c>, naming a category the client has no strip
    /// for, so the row was dropped and the gun stayed stock. <c>false</c> restores the round-34
    /// bytes.
    /// </para>
    /// </summary>
    internal const bool SkinItemRowIsCategoryKeyed = true;

    /// <summary>
    /// An apparel skin with no MODEL_NAME in either sheet inherits its CATEGORY prototype's mesh.
    ///
    /// <para>
    /// A skin is the same mesh with a different shader group — that is what PARAM1 equality MEANS,
    /// and the click log proves it: item 2778 "Crown Military Backpack" has an empty MODEL_NAME in
    /// the client's 2017 sheet and resolved, via the 2016 sheet, to exactly its category
    /// prototype 2121's mesh <c>Survivor&lt;gender&gt;_Back_Backpack_Military.adr</c>. Three of the
    /// five head clicks in the 19:31 session (3895, 3885, 2156) found no mesh in EITHER sheet and
    /// were logged as "recorded but nothing is attached" — a click that cannot change anything.
    /// The appearance id stays the SKIN's own, so the shader group (the colour) is still the
    /// skin's.
    /// </para>
    /// </summary>
    private const bool InheritCategoryModel = true;

    /// <summary>
    /// ITEM_CLASS -> wardrobe SLOT_ID, the nine apparel slots.
    ///
    /// <para>
    /// Derived from the 16 curated prototypes — each slot's prototypes all share one ITEM_CLASS —
    /// and safe to classify by, because the server and client catalogues agree on
    /// PASSIVE_EQUIP_SLOT_ID for every shared apparel id (0 mismatches across 686). Classifying by
    /// ITEM_CLASS is classifying by render slot.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, uint> SlotIdByItemClass = new()
    {
        [25000] = 1,   // head       (PASSIVE_EQUIP_SLOT_ID 1)
        [25002] = 2,   // chest      (3)
        [25004] = 3,   // back       (10)
        [25005] = 4,   // feet       (5)
        [25003] = 5,   // legs       (4)
        [25008] = 6,   // hands      (2)
        [25040] = 8,   // face       (28)
        [25045] = 9,   // eyes       (29)
        [25041] = 10,  // bodyarmor  (100)
    };

    /// <summary>
    /// The 16 CURATED apparel prototypes — SkinItemSlotItem.txt's own rows, flattened. No longer
    /// the whole grant (that is the full datasheet catalogue below); this stays the curated core
    /// and the guaranteed floor, so a datasheet that fails to load can never regress the wardrobe
    /// below the set that has been click-proven.
    /// </summary>
    private static readonly (uint SlotId, uint[] Prototypes)[] CuratedSlots =
    [
        (1, [2158, 2827, 2172]),   // head
        (2, [3250, 2570]),         // chest
        (3, [2038, 2121, 2125]),   // back
        (4, [2209, 2215, 2563]),   // feet
        (5, [2109]),               // legs
        (6, [2668]),               // hands
        (8, [2870]),               // face
        (9, [2254]),               // eyes
        (10, [2271]),              // bodyarmor
    ];

    /// <summary>
    /// ITEM_CLASS values that make a row a WEAPON skin: 25036 rifles/shotguns, 4096 pistols,
    /// 4098 melee, 25038 bows, 25037 thrown (no prototype family today, kept so the census
    /// matches the reference's own 66-row count exactly).
    /// </summary>
    private static readonly HashSet<uint> WeaponItemClasses = [4096, 4098, 25036, 25037, 25038];

    /// <summary>SkinItemSlot.SLOT_TYPE_ID for the two WEAPON slots; apparel slots are all 1.</summary>
    private const uint SlotTypeWeapons = 2;

    /// <summary>
    /// The <c>unknownByte1</c> override: "the server says this tile really is selectable, ignore
    /// SELECT_PREVIEW_ONLY".
    ///
    /// <para>
    /// PROVEN (<c>out/weaponskins_wardrobe_20260815.c</c> §4a): the editor datasource push keeps a
    /// collection element only if
    /// <c>row != 0 &amp;&amp; (elem-&gt;byte1 &gt; 0x7f || (slot.SELECT_PREVIEW_ONLY &lt; 1 &amp;&amp; row.SELECT_PREVIEW_ONLY &lt; 1))</c>
    /// — and SkinItemSlot rows 11 and 12 BOTH carry SELECT_PREVIEW_ONLY = 1 at the SLOT level. So
    /// for weapons the <c>&gt;= 0x80</c> branch is the only surviving one: without this byte no
    /// weapon tile can reach the grid at all, whatever else is sent. Set on WEAPON elements only,
    /// which keeps the change bisectable against the working apparel wardrobe.
    /// </para>
    /// </summary>
    private const byte FlagOverridePreviewOnly = 0x80;

    /// <summary>
    /// The six wearable -> ACCOUNT_ITEM_ID pairs proven by decompile in
    /// <c>out/accountitems_lock_gate_and_conversions_20260814.c</c>.
    ///
    /// <para>
    /// They are the fixed point everything about the wardrobe is checked against. A datasheet
    /// that disagrees with them is not the client's own sheet, and the failure is otherwise
    /// invisible: a wrong-but-parseable AcctItemConversions.txt still produces a full-looking
    /// wardrobe in which every tile is dead.
    /// </para>
    /// </summary>
    private static readonly (uint Wearable, uint AccountItem)[] ProvenConversionPairs =
    [
        (2158, 1856), (2038, 2022), (2827, 2839), (3250, 3262), (2125, 3692), (2570, 3695),
    ];

    // ---- the catalogue, built once ------------------------------------------------------------

    private static readonly Dictionary<uint, uint> _slotIdByItem = [];
    private static readonly List<uint> _catalogItemIds = [];
    private static readonly Dictionary<uint, uint> _accountItemIdByWearable = [];
    private static readonly Dictionary<uint, uint> _wearableByAccountItemId = [];
    private static readonly List<uint> _grantItemIds = [];

    /// <summary>
    /// The APPAREL categories — the middle row of the wardrobe UI, and the round-22 discovery.
    ///
    /// <para>
    /// The apparel wardrobe has exactly the same three-level shape as the weapon wardrobe:
    /// SLOT (1 head … 10 bodyarmor) -&gt; CATEGORY (a SkinItemSlotItem PROTOTYPE_ITEM_ID) -&gt; the
    /// skin grid, with membership decided by ClientItemDefinitions PARAM1 equality. That was
    /// asserted for weapons in round 15 and merely assumed to be weapons-only; the user's own
    /// 19:31 click log settles it for apparel, because every apparel click the client sent named a
    /// PROTOTYPE in field 4 — <c>category=2158</c> for five different hats, <c>category=3250</c>
    /// for a hoodie, <c>category=2121</c> for a backpack, <c>category=2109</c> for warmup pants —
    /// and each clicked skin's PARAM1 equals that prototype's (2778 = 28 = 2121; 3875 = 29 = 2109;
    /// 2889 = 21 = 3250; the head family is PARAM1 0).
    /// </para>
    /// <para>
    /// Eleven apparel categories over nine slots (the back slot has three: rucksack 22, military
    /// 28, satchel 45). Where two prototypes share a PARAM1 the FIRST SkinItemSlotItem row wins,
    /// which is the same tie-break the weapon side uses — and the client agrees: it sent 2158 (row
    /// 1), never 2827 (row 2) or 2172 (row 16), and 3250 (row 3), never 2570 (row 4).
    /// </para>
    /// </summary>
    private static readonly List<WeaponSkinCategory> _apparelCategories = [];
    private static readonly Dictionary<uint, uint> _apparelParam1ByItem = [];
    private static readonly Dictionary<uint, uint> _apparelCategoryByItem = [];
    private static readonly Dictionary<uint, List<uint>> _apparelCatalogByCategory = [];
    private static readonly List<uint> _apparelNoCategory = [];

    private static readonly List<WeaponSkinCategory> _weaponCategories = [];
    private static readonly Dictionary<uint, uint> _weaponParam1ByItem = [];
    private static readonly Dictionary<uint, uint> _weaponCategoryByItem = [];
    private static readonly Dictionary<uint, List<uint>> _weaponCatalogByCategory = [];
    private static readonly Dictionary<uint, uint> _weaponAccountItemIdByItem = [];
    private static readonly Dictionary<uint, uint> _weaponByAccountItemId = [];
    private static readonly List<uint> _weaponGrantItemIds = [];

    private static bool _built;

    /// <summary>Everything the account owns, apparel then weapon skins — what 0xad10 announces.</summary>
    public static IReadOnlyList<uint> GrantItemIds
    {
        get { Build(); return _grantItemIds; }
    }

    public static IReadOnlyList<uint> WeaponGrantItemIds
    {
        get { Build(); return _weaponGrantItemIds; }
    }

    public static IReadOnlyList<WeaponSkinCategory> WeaponCategories
    {
        get { Build(); return _weaponCategories; }
    }

    /// <summary>
    /// Reads the client's own datasheets into the catalogue, once, and prints the census.
    ///
    /// <para>
    /// The census is not decoration. Every number below has a published reference value, and a
    /// datasheet that has been copied from the wrong place, truncated, or re-saved with different
    /// line endings produces a wardrobe that looks fine and is silently short. The six
    /// Ghidra-proven wearable -> ACCOUNT_ITEM_ID pairs are re-checked here for the same reason,
    /// which is exactly the check the reference runs.
    /// </para>
    /// </summary>
    public static void Build()
    {
        if (_built)
        {
            return;
        }

        _built = true;

        BuildApparelCatalog();
        BuildWeaponCatalog();
    }

    private static void BuildApparelCatalog()
    {
        Datasheet clientItems = GameData.ClientItemDefinitions;
        Datasheet conversions = GameData.AcctItemConversions;

        if (clientItems.RowCount > 0)
        {
            foreach (string[] row in clientItems.Rows)
            {
                uint itemClass = clientItems.UInt32(row, "ITEM_CLASS");
                if (!SlotIdByItemClass.TryGetValue(itemClass, out uint slotId))
                {
                    continue;
                }

                uint id = clientItems.UInt32(row, "ID");
                if (id == 0 || _slotIdByItem.ContainsKey(id))
                {
                    continue;
                }

                _slotIdByItem[id] = slotId;
                _catalogItemIds.Add(id);
            }
        }

        // The curated prototypes are catalogue members even if the datasheet failed to load —
        // the grant path must never regress below the wardrobe that has been proven to work.
        foreach ((uint slotId, uint[] prototypes) in CuratedSlots)
        {
            foreach (uint prototype in prototypes)
            {
                if (_slotIdByItem.TryAdd(prototype, slotId))
                {
                    _catalogItemIds.Add(prototype);
                }
            }
        }

        if (conversions.RowCount > 0)
        {
            foreach (string[] row in conversions.Rows)
            {
                uint reward = conversions.UInt32(row, "REWARD_ITEM_ID");
                uint accountItemId = conversions.UInt32(row, "ACCOUNT_ITEM_ID");

                if (reward == 0 || accountItemId == 0 || !_slotIdByItem.ContainsKey(reward))
                {
                    continue;
                }

                // First conversion row wins on the four rewards that have two: either
                // ACCOUNT_ITEM_ID satisfies the client's lookup, and one stable pick keeps the
                // announce packets deterministic.
                _accountItemIdByWearable.TryAdd(reward, accountItemId);

                // The inverse covers BOTH rows of a double-rowed reward: a click could carry
                // either account id, and no account id in the sheet maps to two apparel rewards.
                _weaponByAccountItemId.TryAdd(0, 0);   // placeholder, see BuildWeaponCatalog
                _wearableByAccountItemId.TryAdd(accountItemId, reward);
            }
        }

        _weaponByAccountItemId.Remove(0);

        // Grantable = has a conversion row (an id without one can never unlock its tile
        // client-side, so granting it would only bloat the packet), plus the curated prototypes
        // unconditionally — three of them have no conversion row and have always been granted.
        var granted = new HashSet<uint>();

        foreach ((uint _, uint[] prototypes) in CuratedSlots)
        {
            foreach (uint prototype in prototypes)
            {
                if (granted.Add(prototype))
                {
                    _grantItemIds.Add(prototype);
                }
            }
        }

        foreach (uint id in _catalogItemIds)
        {
            if (_accountItemIdByWearable.ContainsKey(id) && granted.Add(id))
            {
                _grantItemIds.Add(id);
            }
        }

        BuildApparelCategories();

        var perSlot = new SortedDictionary<uint, int>();
        foreach (uint id in _grantItemIds)
        {
            uint slot = _slotIdByItem[id];
            perSlot[slot] = perSlot.GetValueOrDefault(slot) + 1;
        }

        Console.WriteLine(
            $"[SKIN] wardrobe catalog: {_catalogItemIds.Count} apparel items, "
                + $"{_grantItemIds.Count} grantable (per slot: "
                + string.Join(" ", perSlot.Select(p => $"{p.Key}:{p.Value}")) + "). "
                + "Reference counts for the same two datasheets: 713 catalog / 539 grantable.");

        Console.WriteLine(
            $"[SKIN] apparel wardrobe: {_apparelCategories.Count} categories (per category: "
                + string.Join(" ", _apparelCategories.Select(
                    c => $"{c.PrototypeItemId}:{_apparelCatalogByCategory[c.PrototypeItemId].Count}"))
                + $"), {_apparelCategoryByItem.Count} tiles filed, {_apparelNoCategory.Count} "
                + "conversion-backed apparel item(s) whose PARAM1 matches no prototype family "
                + (_apparelNoCategory.Count > 0
                    ? $"and can never be shown: {string.Join(",", _apparelNoCategory)}"
                    : "(none)"));

        foreach ((uint wearable, uint accountItem) in ProvenConversionPairs)
        {
            uint actual = _accountItemIdByWearable.GetValueOrDefault(wearable);
            if (actual != accountItem)
            {
                Console.WriteLine(
                    $"[SKIN] AcctItemConversions parse FAILED cross-check: wearable {wearable} -> "
                        + $"{actual}, Ghidra-proven {accountItem} — the sheet being read is not "
                        + "the client's.");
            }
        }
    }

    /// <summary>
    /// Files every apparel tile under its CATEGORY — the SkinItemSlotItem prototype whose PARAM1
    /// it shares. See <see cref="_apparelCategories"/> for why the apparel wardrobe has categories
    /// at all; this is the same construction <see cref="BuildWeaponCatalog"/> performs for slots
    /// 11 and 12, run over the nine SLOT_TYPE_ID 1 slots.
    /// </summary>
    private static void BuildApparelCategories()
    {
        Datasheet clientItems = GameData.ClientItemDefinitions;
        Datasheet slots = GameData.SkinItemSlot;
        Datasheet slotItems = GameData.SkinItemSlotItem;

        if (slots.RowCount == 0 || slotItems.RowCount == 0 || clientItems.RowCount == 0)
        {
            Console.WriteLine(
                "[SKIN] SkinItemSlot.txt / SkinItemSlotItem.txt / ClientItemDefinitions.txt did "
                    + "not load — apparel CATEGORIES are unavailable this run; the collection "
                    + "falls back to naming each skin by its own id (the round-21 shape).");
            return;
        }

        foreach (string[] row in clientItems.Rows)
        {
            uint id = clientItems.UInt32(row, "ID");
            if (id != 0 && _slotIdByItem.ContainsKey(id))
            {
                _apparelParam1ByItem.TryAdd(id, clientItems.UInt32(row, "PARAM1"));
            }
        }

        var apparelSlots = new Dictionary<uint, string>();
        foreach (string[] row in slots.Rows)
        {
            if (slots.UInt32(row, "SLOT_TYPE_ID") != SlotTypeWeapons)
            {
                apparelSlots[slots.UInt32(row, "SLOT_ID")] =
                    slots.String(row, "STATIC_VIEW_LOCATION").Trim();
            }
        }

        // (slot, PARAM1) -> category. PARAM1 alone is NOT unique across slots — five of the eleven
        // apparel families are PARAM1 0 — so the key has to carry the slot, unlike the weapon side
        // where the eleven PARAM1s happen to be pairwise distinct.
        var categoryByFamily = new Dictionary<(uint Slot, uint Param1), WeaponSkinCategory>();

        foreach (string[] row in slotItems.Rows)
        {
            uint slotId = slotItems.UInt32(row, "SKIN_ITEM_SLOT_ID");
            if (!apparelSlots.TryGetValue(slotId, out string? view))
            {
                continue;
            }

            uint prototype = slotItems.UInt32(row, "PROTOTYPE_ITEM_ID");
            if (prototype == 0)
            {
                continue;
            }

            uint param1 = _apparelParam1ByItem.GetValueOrDefault(prototype);
            var category = new WeaponSkinCategory(slotId, view, prototype, param1);

            // FIRST ROW WINS, and the client agrees — it never once sent 2827/2172 (head) or 2570
            // (chest) as a category, only the first row of each family.
            if (!categoryByFamily.TryAdd((slotId, param1), category))
            {
                continue;
            }

            _apparelCategories.Add(category);
            _apparelCatalogByCategory[prototype] = [];
        }

        foreach (uint itemId in _grantItemIds)
        {
            uint slotId = _slotIdByItem.GetValueOrDefault(itemId);
            uint param1 = _apparelParam1ByItem.GetValueOrDefault(itemId);

            if (categoryByFamily.TryGetValue((slotId, param1), out WeaponSkinCategory category))
            {
                _apparelCategoryByItem[itemId] = category.PrototypeItemId;
                _apparelCatalogByCategory[category.PrototypeItemId].Add(itemId);
            }
            else if (_accountItemIdByWearable.ContainsKey(itemId))
            {
                // Owned, conversion-backed, and homeless: no prototype in its slot shares its
                // PARAM1, so no category in the client's own strip can ever hold it.
                _apparelNoCategory.Add(itemId);
            }
        }
    }

    private static void BuildWeaponCatalog()
    {
        Datasheet clientItems = GameData.ClientItemDefinitions;
        Datasheet slots = GameData.SkinItemSlot;
        Datasheet slotItems = GameData.SkinItemSlotItem;
        Datasheet conversions = GameData.AcctItemConversions;

        if (clientItems.RowCount > 0)
        {
            foreach (string[] row in clientItems.Rows)
            {
                uint itemClass = clientItems.UInt32(row, "ITEM_CLASS");
                if (!WeaponItemClasses.Contains(itemClass))
                {
                    continue;
                }

                uint id = clientItems.UInt32(row, "ID");
                if (id != 0)
                {
                    _weaponParam1ByItem.TryAdd(id, clientItems.UInt32(row, "PARAM1"));
                }
            }
        }

        if (slots.RowCount == 0 || slotItems.RowCount == 0)
        {
            Console.WriteLine(
                "[SKIN] SkinItemSlot.txt / SkinItemSlotItem.txt did not load — the WEAPON "
                    + "wardrobe (slots 11/12) is disabled this run; apparel is unaffected.");
            return;
        }

        var weaponSlots = new Dictionary<uint, string>();
        foreach (string[] row in slots.Rows)
        {
            if (slots.UInt32(row, "SLOT_TYPE_ID") == SlotTypeWeapons)
            {
                weaponSlots[slots.UInt32(row, "SLOT_ID")] =
                    slots.String(row, "STATIC_VIEW_LOCATION").Trim();
            }
        }

        var categoryByParam1 = new Dictionary<uint, WeaponSkinCategory>();

        foreach (string[] row in slotItems.Rows)
        {
            uint slotId = slotItems.UInt32(row, "SKIN_ITEM_SLOT_ID");
            if (!weaponSlots.TryGetValue(slotId, out string? view))
            {
                continue;
            }

            uint prototype = slotItems.UInt32(row, "PROTOTYPE_ITEM_ID");
            if (prototype == 0)
            {
                continue;
            }

            uint param1 = _weaponParam1ByItem.GetValueOrDefault(prototype);
            if (param1 == 0)
            {
                Console.WriteLine(
                    $"[SKIN] weapon category prototype {prototype} (slot {slotId}) has no "
                        + "weapon-class ClientItemDefinitions row — skipping the category");
                continue;
            }

            var category = new WeaponSkinCategory(slotId, view, prototype, param1);

            // The 11 prototypes' PARAM1 values are pairwise distinct, so one family can never
            // claim two categories — checked rather than assumed, because membership is decided
            // by PARAM1 equality and an ambiguity there would silently mis-file every skin.
            if (!categoryByParam1.TryAdd(param1, category))
            {
                Console.WriteLine(
                    $"[SKIN] weapon categories {categoryByParam1[param1].PrototypeItemId} and "
                        + $"{prototype} share PARAM1 {param1} — membership is ambiguous; keeping "
                        + $"{categoryByParam1[param1].PrototypeItemId}");
                continue;
            }

            _weaponCategories.Add(category);
            _weaponCatalogByCategory[prototype] = [];
        }

        var orphans = new List<uint>();

        if (conversions.RowCount > 0)
        {
            var seen = new HashSet<uint>();

            foreach (string[] row in conversions.Rows)
            {
                uint reward = conversions.UInt32(row, "REWARD_ITEM_ID");
                uint accountItemId = conversions.UInt32(row, "ACCOUNT_ITEM_ID");

                if (reward == 0 || accountItemId == 0
                    || !_weaponParam1ByItem.TryGetValue(reward, out uint param1)
                    || !seen.Add(reward))
                {
                    continue;
                }

                _weaponGrantItemIds.Add(reward);
                _weaponAccountItemIdByItem[reward] = accountItemId;
                _weaponByAccountItemId.TryAdd(accountItemId, reward);

                if (!categoryByParam1.TryGetValue(param1, out WeaponSkinCategory category))
                {
                    // Weapon-class conversion rewards that belong to NO prototype family: they
                    // can never be displayed (no category can hold them) but they are legitimately
                    // owned account items, so they are granted and simply get no tile.
                    orphans.Add(reward);
                    continue;
                }

                _weaponCategoryByItem[reward] = category.PrototypeItemId;
                _weaponCatalogByCategory[category.PrototypeItemId].Add(reward);
            }
        }

        // The prototype is always its own category's index-0 default, whatever order the sheet
        // gave it — it is itself a conversion reward and it is the category's "no skin" state.
        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            List<uint> list = _weaponCatalogByCategory[category.PrototypeItemId];
            int at = list.IndexOf(category.PrototypeItemId);

            if (at > 0)
            {
                list.RemoveAt(at);
                list.Insert(0, category.PrototypeItemId);
            }
            else if (at < 0)
            {
                list.Insert(0, category.PrototypeItemId);
                _weaponCategoryByItem[category.PrototypeItemId] = category.PrototypeItemId;
            }
        }

        if (orphans.Count > 0)
        {
            Console.WriteLine(
                $"[SKIN] weapon skins: {orphans.Count} conversion rewards are weapon-class but "
                    + "belong to NO SkinItemSlotItem prototype family and get no UI tile "
                    + $"(granted anyway): {string.Join(",", orphans)}");
        }

        Console.WriteLine(
            $"[SKIN] weapon wardrobe: {_weaponCategories.Count} categories, "
                + $"{_weaponGrantItemIds.Count} conversion-backed weapon skins (per category: "
                + string.Join(" ", _weaponCategories.Select(
                    c => $"{c.PrototypeItemId}:{_weaponCatalogByCategory[c.PrototypeItemId].Count}"))
                + "). Reference counts: 11 categories / 66 skins.");
    }

    // ---- lookups -------------------------------------------------------------------------------

    /// <summary>The wardrobe slot an apparel id belongs to, or 0 for anything outside the
    /// catalogue — a weapon skin, or a forged id from a client request. Callers MUST reject 0
    /// rather than equipping blind.</summary>
    private static uint SlotOf(uint itemDefinitionId)
    {
        Build();
        return _slotIdByItem.GetValueOrDefault(itemDefinitionId);
    }

    private static uint AccountItemIdOf(uint itemDefinitionId)
    {
        Build();
        return _accountItemIdByWearable.GetValueOrDefault(itemDefinitionId);
    }

    private static uint WearableByAccountItem(uint accountItemId)
    {
        Build();
        return _wearableByAccountItemId.GetValueOrDefault(accountItemId);
    }

    private static uint WeaponAccountItemIdOf(uint itemDefinitionId)
    {
        Build();
        return _weaponAccountItemIdByItem.GetValueOrDefault(itemDefinitionId);
    }

    private static uint WeaponByAccountItem(uint accountItemId)
    {
        Build();
        return _weaponByAccountItemId.GetValueOrDefault(accountItemId);
    }

    /// <summary>
    /// <b>ROUND 35, for the self-tests.</b> A catalogued weapon skin in this category that is NOT
    /// the category's own prototype — i.e. a real, non-default pick, resolved from the shipped
    /// datasheets rather than hard-coded, so the test cannot rot when the catalogue moves.
    /// Lowest id first, for a stable answer. 0 when the category has only its prototype.
    /// </summary>
    internal static uint FirstWeaponSkinIn(uint categoryPrototypeId)
    {
        Build();

        uint best = 0;

        foreach ((uint item, uint prototype) in _weaponCategoryByItem)
        {
            if (prototype != categoryPrototypeId
                || item == categoryPrototypeId
                || WeaponAccountItemIdOf(item) == 0)
            {
                continue;
            }

            if (best == 0 || item < best)
            {
                best = item;
            }
        }

        return best;
    }

    /// <summary>
    /// The ACCOUNT_ITEM_ID for any catalogue item, apparel or weapon, or 0 when it has no
    /// conversion row. The reference's <c>kotkWireAccountItemId</c> — weapons first, because a
    /// weapon skin is never in the apparel map and vice versa.
    /// </summary>
    public static uint WireAccountItemId(uint itemDefinitionId)
    {
        Build();

        uint weapon = WeaponAccountItemIdOf(itemDefinitionId);
        return weapon != 0 ? weapon : AccountItemIdOf(itemDefinitionId);
    }

    /// <summary>The category owning a PROTOTYPE_ITEM_ID — wire field 4 of a click — or null for
    /// any id the client could not have sent as a category.</summary>
    private static WeaponSkinCategory? CategoryOfPrototype(uint prototypeItemId)
    {
        Build();
        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            if (category.PrototypeItemId == prototypeItemId)
            {
                return category;
            }
        }

        return null;
    }

    /// <summary>The category a weapon SKIN belongs to (PARAM1 family membership), or null when
    /// the id is not a catalogued weapon skin.</summary>
    private static WeaponSkinCategory? CategoryOfItem(uint itemDefinitionId)
    {
        Build();
        return _weaponCategoryByItem.TryGetValue(itemDefinitionId, out uint prototype)
            ? CategoryOfPrototype(prototype)
            : null;
    }

    /// <summary>The APPAREL category owning a prototype id — wire field 4 of an apparel click —
    /// or null when the id is not one of the eleven.</summary>
    private static WeaponSkinCategory? ApparelCategoryOfPrototype(uint prototypeItemId)
    {
        Build();
        foreach (WeaponSkinCategory category in _apparelCategories)
        {
            if (category.PrototypeItemId == prototypeItemId)
            {
                return category;
            }
        }

        return null;
    }

    /// <summary>The APPAREL category a skin belongs to (slot + PARAM1 family), or null when the
    /// item is not a catalogued apparel skin or its family has no prototype.</summary>
    private static WeaponSkinCategory? ApparelCategoryOfItem(uint itemDefinitionId)
    {
        Build();
        return _apparelCategoryByItem.TryGetValue(itemDefinitionId, out uint prototype)
            ? ApparelCategoryOfPrototype(prototype)
            : null;
    }

    /// <summary>
    /// The apparel skin worn in a CATEGORY: the session's pick for that category's slot when the
    /// pick actually belongs to the category, otherwise the category's own prototype.
    ///
    /// <para>
    /// Picks are stored per SLOT, not per category, and stay that way — that is the shape the
    /// account file on disk already holds (<c>ZoneAccounts.SaveSkins</c>) and re-keying it would
    /// silently discard every saved wardrobe. A slot with several categories (back: rucksack,
    /// military, satchel) therefore shows the worn item in ONE category and the prototype in the
    /// others, which is also what the player is actually wearing: one back item, not three.
    /// </para>
    /// </summary>
    private static uint SelectedApparelSkin(ZoneSession? session, WeaponSkinCategory category) =>
        SelectedApparelSkin(session, category, null);

    /// <summary>
    /// <b>ROUND 37 — THE GEAR CLICK THAT SWAPPED THE ARMOUR AND THE BACKPACK.</b> A worn row names
    /// what is ON THE BODY, and a pick the gate is holding back is not on the body.
    ///
    /// <para>
    /// <b>The symptom (21:39 session, <c>out\wave20260822-r37\click-4</c>).</b> The menu character
    /// wore the client's own defaults for the two slots this server never dresses in the lobby —
    /// <c>Back_Backpack_Survivor</c> (slot 10) and <c>Armor_Kevlar_Basic_Patches</c> (slot 100),
    /// AttachmentProcessor.log 21:39:53. The Gear click (<c>ea 01 kotkappearancegear</c> then
    /// <c>CUSTOMIZATION_WINDOW open</c>, server.log L1363/L1380) was answered with the manager
    /// burst <c>ad 10 + ad 14 + ad 22 + ad 27 + ad 23 x22 + 95 02 x6</c>, and 8 ms later the client
    /// tore both slots down and re-attached <c>Back_Backpack_Military</c> and
    /// <c>Armor_Kevlar_Military</c> (21:40:40, three full recomposites). Neither mesh is in any
    /// <c>0x95</c> this server sent: they are the account's SAVED picks — back 2777, body armour
    /// 2477 — which the login had explicitly refused to wear (L698-699 <c>RECORDED but NOT worn</c>,
    /// <see cref="ZoneSkinGating.IsGatedPick"/>) and which this method nevertheless announced as
    /// WORN in the <c>ad 22</c> rows (<c>2121 -&gt; 2777</c>, <c>2271 -&gt; 2477</c>). The client's
    /// skin manager believed the rows over the body. The same <c>ad 23</c> rows at ClientIsReady
    /// did nothing because no manager existed yet (NoManagersAtReady), which is why the menu and
    /// the Gear screen disagreed — and the Military pair then stuck for the rest of the menu
    /// (recording t=76.5 s).
    /// </para>
    /// <para>
    /// <b>What the reference implementation's wire says.</b> the reference's <c>ad 23</c> rows for these two slots are keyed by
    /// the BASE items and name the base items — <c>3156 -&gt; 3156</c> (the carrier),
    /// <c>3711 -&gt; 3711</c> — i.e. "no skin", and the reference's Gear open sends nothing at all
    /// (<c>ingest-admin-20260822-part1</c> P L624-L635: <c>ea 02</c> + <c>11 0a</c> + <c>0f 20</c>).
    /// The sibling prototype rows this server already sends for the back (2038 Mansport, 2125
    /// makeshift satchel) and the armour prototype 2271 (Kevlar_Basic_Velcro) never rendered in
    /// that session, so a row that names its category prototype is what "no skin" looks like on
    /// this wire.
    /// </para>
    /// <para>
    /// <b>The rule.</b> A pick is announced only when <c>session.Outfit</c> carries it in the
    /// category's equipment slot (<see cref="ZoneSkinGating.EquipmentSlotOfSkinSlot"/>) — as the
    /// item or as the appearance a <see cref="ZoneSkinGating.Reskin"/> transfer put on a looted
    /// base item. Otherwise the row names the category prototype, exactly as if no pick existed.
    /// The pick itself stays recorded and saved, and still transfers onto the looted pack or
    /// plate. The wardrobe WINDOW still previews a click (the per-click <c>ad 23</c> is built from
    /// the click, not from here), and the close resync returns the body to what it wears. The
    /// <c>--dump-onlogin</c> bytes are untouched: a null session has no picks and already named
    /// every prototype.
    /// </para>
    /// <para>
    /// Off = the round-29 rows: every saved pick announced as worn, whether or not the gate let it
    /// on the body.
    /// </para>
    /// </summary>
    internal const bool GearScreenShowsWornItems = true;

    /// <param name="demoted">When non-null, receives one line per pick announced as its prototype
    /// because it is not on the body — for the announce log.</param>
    private static uint SelectedApparelSkin(
        ZoneSession? session, WeaponSkinCategory category, List<string>? demoted)
    {
        Build();

        if (session is not null
            && session.ApparelSkins.TryGetValue(category.SlotId, out uint picked)
            && _apparelCategoryByItem.GetValueOrDefault(picked) == category.PrototypeItemId)
        {
#pragma warning disable CS0162 // The OFF row of GearScreenShowsWornItems — deliberate.
            if (GearScreenShowsWornItems && !PickIsOnTheBody(session, category, picked))
            {
                demoted?.Add(
                    $"{category.StaticViewLocation.Replace("kotkappearancegear", string.Empty)} "
                        + $"{picked} ({GameData.NameOf(picked)}) -> {category.PrototypeItemId}");
                return category.PrototypeItemId;
            }
#pragma warning restore CS0162

            return picked;
        }

        return category.PrototypeItemId;
    }

    /// <summary>
    /// True when the pick is what the character's equipment slot for this category actually
    /// carries — the pick itself (a lobby cosmetic the login dressed) or the appearance a skin
    /// transfer laid over a looted base item. A category with no equipment slot behind it keeps
    /// the round-29 answer.
    /// </summary>
    private static bool PickIsOnTheBody(ZoneSession session, WeaponSkinCategory category, uint picked)
    {
        uint equipmentSlot = ZoneSkinGating.EquipmentSlotOfSkinSlot(category.SlotId);

        if (equipmentSlot == 0)
        {
            return true;
        }

        foreach (EquipmentAttachment worn in session.Outfit)
        {
            if (worn.Slot == equipmentSlot
                && (worn.AppearanceItemId == picked || worn.ItemDefinitionId == picked))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a live character has an equipment attachment behind this apparel category. The
    /// skin-manager's prototype row is not an inert "none" value on this client: for an empty
    /// back or armour slot it composites the category's default backpack / vest in the Gear
    /// preview. Empty body slots must therefore be represented by NO manager row at all.
    ///
    /// <para>A null session is the offline packet-dump path and deliberately keeps the complete
    /// catalogue-shaped row set. Categories without a body equipment slot retain their historic
    /// behaviour too.</para>
    /// </summary>
    private static bool CategoryHasWornBodyItem(ZoneSession? session, WeaponSkinCategory category)
    {
        if (session is null)
        {
            return true;
        }

        uint equipmentSlot = ZoneSkinGating.EquipmentSlotOfSkinSlot(category.SlotId);
        return equipmentSlot == 0 || session.Outfit.Any(a => a.Slot == equipmentSlot);
    }

    /// <summary>The one log line for a demoted pick list, or nothing when every pick is worn.</summary>
    private static void LogDemotedPicks(List<string> demoted, string packet)
    {
        if (demoted.Count == 0)
        {
            return;
        }

        Console.WriteLine(
            $"[SKIN] {packet}: {demoted.Count} saved pick(s) NOT on the body announced as the "
                + "category prototype (no skin), so the Gear screen shows what is worn — "
                + string.Join("; ", demoted) + " (GearScreenShowsWornItems)");
    }

    /// <summary>True when the id is in the category's PARAM1 family. The server-side membership
    /// check on every click: a forged id from another category, or an apparel id, must never
    /// equip here.</summary>
    private static bool IsInCategory(uint itemDefinitionId, WeaponSkinCategory category) =>
        _weaponParam1ByItem.GetValueOrDefault(itemDefinitionId) == category.Param1
            && _weaponCategoryByItem.GetValueOrDefault(itemDefinitionId) == category.PrototypeItemId;

    /// <summary>
    /// <b>ROUND 29.</b> The weapon-skin category a BASE weapon belongs to - the question the loot
    /// and draw paths have to ask and never did.
    ///
    /// <para>
    /// Three routes, widest last. (1) the id IS a category prototype: the eleven strips are
    /// themselves guns (10 AR-15, 2229 AK-47, 83 machete ...) and a looted AR-15 is item 10.
    /// (2) the id is a catalogued skin filed under a category. (3) PARAM1 family - the column the
    /// whole weapon side keys on - read from the catalogue map first and from the 2017 sheet for
    /// an id the wardrobe never granted.
    /// </para>
    /// </summary>
    internal static WeaponSkinCategory? WeaponCategoryForBaseItem(uint itemDefinitionId)
    {
        if (!Enabled || itemDefinitionId == 0)
        {
            return null;
        }

        Build();

        if (CategoryOfPrototype(itemDefinitionId) is { } direct)
        {
            return direct;
        }

        if (CategoryOfItem(itemDefinitionId) is { } filed)
        {
            return filed;
        }

        uint param1 = _weaponParam1ByItem.GetValueOrDefault(itemDefinitionId);

        if (param1 == 0)
        {
            param1 = GameData.Item2017Column(itemDefinitionId, "PARAM1");
        }

        if (param1 == 0)
        {
            return null;
        }

        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            if (category.Param1 == param1)
            {
                return category;
            }
        }

        return null;
    }

    /// <summary>
    /// <b>ROUND 29 - DELIVERABLE 3.</b> The HELD attachment a base weapon should wear, given this
    /// session's saved weapon skins, or <c>null</c> when nothing is selected for its category.
    ///
    /// <para>
    /// The returned attachment keeps the BASE item's definition id (so the guid, the loadout and
    /// <c>ClearEquipmentFor</c> are unchanged) and carries the SKIN's third-person mesh and
    /// appearance row - the same pair <see cref="PreviewAttachment"/> already puts on the menu
    /// character's hand, which is the only shape for this that has ever been rendered by the 1087
    /// client (`Weapon_M16A4_3P.adr` accepted 7x in AttachmentProcessor.log).
    /// </para>
    ///
    /// <para>
    /// <b>EVIDENCE GRADE: INFERRED.</b> The capture has no skinned weapon in it at all. See
    /// <see cref="ZoneSkinGating.WeaponSkinOnHeldWeapon"/>.
    /// </para>
    /// </summary>
    internal static EquipmentAttachment? HeldWeaponSkin(
        ZoneSession session,
        uint equipmentSlot,
        uint baseItemDefinitionId,
        ulong itemGuid = 0)
    {
#pragma warning disable CS0162 // const off-switch
        if (!ZoneSkinGating.WeaponSkinOnHeldWeapon || !Enabled)
        {
            return null;
        }
#pragma warning restore CS0162

        if (session.WeaponSkins.Count == 0)
        {
            return null;
        }

        if (WeaponCategoryForBaseItem(baseItemDefinitionId) is not { } category)
        {
            return null;
        }

        if (!session.WeaponSkins.TryGetValue(category.PrototypeItemId, out uint skin)
            || skin == 0
            || skin == baseItemDefinitionId)
        {
            return null;
        }

        if (PreviewAttachment(skin, category) is not { } preview)
        {
            return null;
        }

        Console.WriteLine(
            $"[SKINGATE] {session.Remote}    WEAPON SKIN: {baseItemDefinitionId} "
                + $"({GameData.NameOf(baseItemDefinitionId)}) in equipment slot {equipmentSlot} "
                + $"wears category {category.PrototypeItemId} pick {skin} "
                + $"({GameData.NameOf(skin)}) mesh \"{preview.ModelName}\" appearance {skin} "
                + "(INFERRED - the capture has no skinned weapon; the hotbar ItemAdd keeps the "
                + "base id)");

        return new EquipmentAttachment(
            equipmentSlot,
            baseItemDefinitionId,
            skin,
            preview.ModelName,
            preview.TextureAlias,
            itemGuid);
    }

    /// <summary>
    /// The weapon skin selected for a CATEGORY, or the category's own prototype when nothing has
    /// been picked. There is no "no skin" weapon state — the prototype IS the default, and it is
    /// itself a conversion reward.
    /// </summary>
    public static uint SelectedWeaponSkin(ZoneSession? session, uint categoryPrototypeId)
    {
        Build();

        if (session is not null
            && session.WeaponSkins.TryGetValue(categoryPrototypeId, out uint chosen)
            && CategoryOfItem(chosen)?.PrototypeItemId == categoryPrototypeId)
        {
            return chosen;
        }

        return categoryPrototypeId;
    }

    // ---- outbound ------------------------------------------------------------------------------

    /// <summary>
    /// Items.SetSkinItemManager (0xad 0x22) — the wardrobe's contents: what is WORN per slot, and
    /// the COLLECTIONS the grids draw from.
    ///
    /// <para>
    /// <b>NO leading byte pair.</b> The reader consumes a "u8 then i8" before the payload, and an
    /// earlier reading of that as a missing wire header cost a round: they are the OPCODE BYTES
    /// RE-READ — the family sub-dispatcher hands the handler the buffer starting at 0xad
    /// (<c>out/skin_ad22_framing_rootcause_20260813.c</c>; calibrated against a headerless 0xad10,
    /// which consumes exactly). Prepending two bytes shifted the whole payload by 2, the skinItems
    /// count read as ~589,000, and EVERY send was silently discarded. After the two opcode bytes
    /// the wire is: u32, u32, string, then the three arrays.
    /// </para>
    /// <para>
    /// TWO COLLECTIONS go out. Collections are keyed by SLOT TYPE — both client readers bucket the
    /// collection map by the selected slot type — so a weapons screen looking for type 2 finds
    /// nothing whatsoever unless a second element is announced under it. That second element is
    /// also the one-line off-switch back to the apparel-only wardrobe.
    /// </para>
    /// </summary>
    /// <summary>
    /// The WHOLE wardrobe announce, in order: ownership, then the grids, then the selected
    /// collection. One entry point, called from every place the wardrobe has to be (re)stated.
    ///
    /// <para>
    /// <b>Ordering is the same rule as everywhere else on this protocol</b>: 0xad10 first,
    /// because a collection element in 0xad22 names an item by an id the client can only judge
    /// as owned once the ownership hash holds it; 0xad27 last, because it selects a collection
    /// the packet before it created.
    /// </para>
    /// <para>
    /// <b>WHERE THIS IS CALLED FROM, and why it moved (2026-08-15 click-test).</b> It used to be
    /// spliced into the LOGIN PUSH, which put ~50 KB of wardrobe immediately behind a 1.18 MB
    /// reference table, before the client had processed SendSelfToClient and before it had said
    /// ClientIsReady. The reference sends it from ClientIsReady instead
    /// (<c>sendKotkSkinManagerData</c>), and ALSO re-sends it when the wardrobe window actually
    /// opens, with this reasoning attached: <i>"the wardrobe payloads are byte-proven clean yet
    /// tiles stayed locked. One candidate is the client not RETAINING manager state sent at
    /// ClientIsReady by the time the wardrobe opens — so re-announce when the window actually
    /// opens (idempotent)."</i> That is the exact symptom this server hit, so it now does both.
    /// </para>
    /// </summary>
    /// <summary>No skin-manager packets in the ClientIsReady reply — see the comment inside
    /// <see cref="Announce"/>. OFF = rounds 21-29 (managers at ready; purple menu character).</summary>
    internal const bool NoManagersAtReady = true;

    public static List<byte[]> Announce(ZoneSession? session, string reason)
    {
        if (!Enabled)
        {
            return [];
        }

        Build();

        if (NoManagersAtReady && reason.StartsWith("ClientIsReady", StringComparison.Ordinal))
        {
            // ROUND 29 (click 12:45, AttachmentProcessor.log 12:43:59-12:44:00): at ClientIsReady
            // the client's skin-manager recomposite runs AFTER our 0x9501 no matter which order
            // the packets are sent in (managers-first was tried and the fallback body — paper
            // bag, suit jacket, slacks, work boots — still replaced the outfit 60-300 ms later,
            // twice). the reference implementation's sends NO 0xad10 / 0xad22 / 0xad27 in any of the reference's 11 sessions; the
            // managers this server needs for the wardrobe grid go out again at window OPEN and
            // CLOSE (ResyncManagers), where the "dress LAST" ordering is proven to hold. So the
            // ready reply keeps only the escrow packets he is seen to send.
            // ROUND 35. 0xad23 came OUT of that withheld list: the reference implementation's sends the whole
            // SetSkinItem table in the MATCH session's ready reply (packets_1119_53544.log
            // L46-L75), and it is the ONLY statement on the reference wire that names a weapon's skin.
            // Withholding it is why a picked-up gun was never skinned. See SkinItemsAtReady.
            List<byte[]> readySkinRows = SkinItemsAtReady ? WornSkinItems(session) : [];

            Console.WriteLine(
                $"[SKIN] wardrobe announce ({reason}) — NoManagersAtReady: 0xad10/0xad22/0xad27 "
                    + "withheld (capture parity — he sends none of the three in any session), "
                    + $"escrow + {readySkinRows.Count} x 0xad23 sent (SkinItemsAtReady: the reference's ready "
                    + "reply carries 21 of them, weapon rows included)");
            return
            [
                .. ZoneAccountItems.SendEscrowAccountItemManager
                    ? (byte[][])[ZoneAccountItems.BuildEscrow()] : [],
                .. ZoneAccountItems.AnnounceEscrowState
                    ? (byte[][])[ZoneAccountItems.BuildEscrowState()] : [],
                .. readySkinRows,
            ];
        }

        Console.WriteLine($"[SKIN] wardrobe announce ({reason})");

        return
        [
            ZoneAccountItems.Build(),

            // ROUND 23 - the ONE account-item packet the reference implementation's click-proven server sends and
            // this one never has. It is why every appearance page said "Account items are not
            // currently available." while the grids were full. Off-switch:
            // ZoneAccountItems.SendEscrowAccountItemManager.
            .. ZoneAccountItems.SendEscrowAccountItemManager
                ? (byte[][])[ZoneAccountItems.BuildEscrow()] : [],
            .. ZoneAccountItems.AnnounceEscrowState
                ? (byte[][])[ZoneAccountItems.BuildEscrowState()] : [],

            SetSkinItemManager(session),
            SetCurrentSkinItemCollection(),
            .. WornSkinItems(session),
        ];
    }

    /// <summary>
    /// The MANAGER half of the announce — 0xad22 with the worn rows rebuilt from the session's
    /// current picks, then 0xad27 — without re-sending the 33 KB ownership list.
    ///
    /// <para>
    /// Sent when the wardrobe window CLOSES, and the reason is a staleness bug the click-test
    /// exposed. 0xad22's <c>items</c> array is the client's per-slot WORN list. This server sent
    /// it at ClientIsReady and at window OPEN, and never again — because the per-click packet,
    /// <c>Items.SetSkinItem</c> (0xad23), <b>cannot update it</b>: its leading dword is the
    /// literal 1, not a slot id (schema <c>{unknownDword1: 1, ...skinItemSchema}</c>), so nothing
    /// in a click tells the client WHICH slot changed. After the nine picks in the 18:45 session
    /// the client's worn list still named the nine DEFAULT prototypes it was given before the
    /// first click.
    /// </para>
    /// <para>
    /// That matters at close specifically, because close is when the client rebuilds the local
    /// character's composite from its OWN skin-manager state rather than from our packet — the
    /// path that resolves ITEM_ID to a shader group locally by hashing the id into
    /// DynamicAppearanceManager's ITEM_ID table (the SHADER_SEMANTIC_DEFINITIONS index we
    /// transmit). A composite built from a stale worn list is a composite of the wrong ids.
    /// </para>
    /// <para>
    /// <b>ORDERING IS THE ROUND-11 LESSON AND IT IS NOT NEGOTIABLE.</b> The reference once ended
    /// its PER-CLICK burst with this resync and the menu model visibly stopped changing: the
    /// resync drives the client's DynamicAppearance recomposite, and that recomposite's fallback
    /// body became the LAST writer. Its fix was to move the resync to the window open/close
    /// boundaries and keep exactly one <c>SetCharacterEquipment</c> after it, LAST. So this is
    /// only ever sent BEFORE the equipment packet, never after and never per click.
    /// </para>
    /// <para>
    /// The ownership list is deliberately NOT re-sent here: nothing the player can do in the
    /// wardrobe changes what the account owns, and 0xad10 is 33 KB.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 34 — the equipment writer that must follow a MANAGER burst.</b> Append this LAST
    /// to any burst that carried <c>0xad10</c> / <c>0xad22</c> / <c>0xad27</c> / <c>0xad23</c>, so
    /// the client's skin-manager recomposite is not the last thing to touch the character. See
    /// <see cref="DressAfterManagers"/> for the 18:55 proof that it is the purple suit, and
    /// <see cref="ManagerDressIsFull"/> for the one flip to the round-29 full-dress shape.
    /// </summary>
    internal static List<byte[]> DressAfterManagerBurst(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // The OFF rows of DressAfterManagers / ManagerDressIsFull.
        if (!Enabled || !DressAfterManagers || session.WorldTransferSent)
        {
            return [];
        }

        if (ManagerDressIsFull)
        {
            return ZoneCharacterEquipment.BuildIfChanged(session, reason);
        }
#pragma warning restore CS0162

        // Empty apparel slots are omitted from ad22/ad23 themselves. The live Gear trace proved
        // that a prototype row causes the preview-only pack/vest and a later 9503 cannot retract
        // that manager state. Reassert only the attachments the body really wears; every packet
        // remains incremental, so there is no full 9501 teardown/naked frame.
        return ZoneCharacterEquipment.ReassertPerSlot(session, reason);
    }

    public static List<byte[]> ResyncManagers(ZoneSession session, string reason)
    {
        if (!Enabled)
        {
            return [];
        }

        Build();

        Console.WriteLine($"[SKIN] manager resync ({reason}) — worn rows rebuilt from the session");

        return [SetSkinItemManager(session), SetCurrentSkinItemCollection(), .. WornSkinItems(session)];
    }

    /// <param name="session">The client's selections, or null when there is no client — the
    /// offline <c>--dump-onlogin</c> path, which then announces every slot's default.</param>
    public static byte[] SetSkinItemManager(ZoneSession? session)
    {
        Build();

        var w = new PacketWriter(64 * 1024);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x22);

        w.WriteUInt32(0);                       // unknownDword1
        w.WriteUInt32(0);                       // unknownDword2
        w.WriteString(string.Empty);            // unknownString1

        // ---- items: what is WORN right now (the highlighted tile) ----
        //
        // The wrapper dword is the INNER key of the manager's per-collection hash, matched against
        // mgr+0x18c (FUN_1416a4a50). That field holds a PROTOTYPE id, not a slot id — see
        // CategoryKeyedSkinRows. Keyed by slot the eleven weapon rows collapsed onto two keys.
        List<(uint Key, uint ItemId, uint AccountItemId, byte Flags)> worn = [];

        var demoted = new List<string>(2);

        if (CategoryKeyedSkinRows && _apparelCategories.Count > 0)
        {
            foreach (WeaponSkinCategory category in _apparelCategories)
            {
                if (!CategoryHasWornBodyItem(session, category))
                {
                    continue;
                }

                uint itemId = SelectedApparelSkin(session, category, demoted);
                worn.Add((category.PrototypeItemId, itemId, AccountItemIdOf(itemId), 0));
            }
        }
        else
        {
            foreach ((uint slotId, uint[] prototypes) in CuratedSlots)
            {
                uint itemId = session is not null
                    && session.ApparelSkins.TryGetValue(slotId, out uint picked)
                        ? picked
                        : prototypes[0];

                worn.Add((slotId, itemId, AccountItemIdOf(itemId), 0));
            }
        }

        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            uint itemId = SelectedWeaponSkin(session, category.PrototypeItemId);
            worn.Add((
                CategoryKeyedSkinRows ? category.PrototypeItemId : category.SlotId,
                itemId,
                WeaponAccountItemIdOf(itemId),
                FlagOverridePreviewOnly));
        }

        w.WriteUInt32((uint)worn.Count);        // items count
        foreach ((uint key, uint itemId, uint accountItemId, byte flags) in worn)
        {
            WriteSkinItem(w, key, itemId, accountItemId, flags);
        }

        w.WriteUInt32(0);                       // emotes count

        // ---- itemCollection: the GRIDS ----
        w.WriteUInt32(2);                       // itemCollection count

        // Collection 1 — apparel. The id must be >= 1; the client's validator rejects 0.
        uint apparelTiles = WriteCollection(w, 1, _grantItemIds, weapons: false);

        // Collection 2 — weapons, keyed by SkinItemSlot.SLOT_TYPE_ID.
        uint weaponTiles = WriteCollection(w, SlotTypeWeapons, _weaponGrantItemIds, weapons: true);

        byte[] packet = w.ToArray();

        LogDemotedPicks(demoted, "SetSkinItemManager 0xad22 worn rows");

        // The counts printed are the ones WRITTEN, not the ones offered: an element with no
        // conversion row is skipped rather than announced with a 0 the client would drop anyway.
        // Printing the input sizes here would say 539/66 and quietly hide the 3 and 6 that never
        // reach a grid — which is exactly the kind of gap this project's failures hide in.
        Console.WriteLine(
            $"[SKIN] SetSkinItemManager 0xad22: {worn.Count} worn rows, collection 1 = "
                + $"{apparelTiles} apparel tiles (of {_grantItemIds.Count} granted; the rest have "
                + $"no AcctItemConversions row), collection {SlotTypeWeapons} = {weaponTiles} "
                + $"weapon tiles (of {_weaponGrantItemIds.Count} granted; the rest belong to no "
                + $"category), {packet.Length:N0} bytes");

        return packet;
    }

    /// <summary>
    /// Items.SetCurrentSkinItemCollection (0xad 0x27) — pre-selects collection 1 so the equip
    /// gate's collection requirement is satisfied from the start.
    ///
    /// <para>
    /// The client's tile-click equip gate hard-requires the manager's selected-collection field to
    /// be &gt;= 1, and only this packet sets it. Selecting a slot in the UI resets it, but the
    /// collections announced above keep it selectable per slot; this covers the initial state.
    /// Same framing retraction as 0xad22: no leading byte pair — the "u8, i8" the reader consumes
    /// are the opcode bytes, and the validator's 1..0x39 gate is satisfied by the sub-opcode byte
    /// 0x27 (= 39) itself.
    /// </para>
    /// </summary>
    public static byte[] SetCurrentSkinItemCollection()
    {
        Build();

        var w = new PacketWriter(32 * 1024);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x27);

        w.WriteUInt32(1);                       // collectionId — must be >= 1
        w.WriteString(string.Empty);            // unknownString1

        WriteSkinItemArray(w, _grantItemIds, weapons: false);
        w.WriteUInt32(0);                       // emotes count

        return w.ToArray();
    }

    /// <summary>
    /// Items.SetSkinItem (0xad 0x23) — the per-click grid-highlight update, and the ONLY packet a
    /// click sends before the single equipment writer.
    /// </summary>
    private static byte[] SetSkinItem(
        ZoneSession? session, uint itemDefinitionId, uint accountItemId, byte flags)
    {
        var w = new PacketWriter(64);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x23);

        w.WriteUInt32(1);                       // unknownDword1 — literal 1 in the capture too

        if (SkinItemMatchesCapture)
        {
            // Capture parity, all seven sessions: the guid is the CHARACTER's and the flag is 1.
            WriteSkinItemBody(
                w, itemDefinitionId, accountItemId, 0x01,
                session?.Character.CharacterId ?? ZoneCharacterEquipment.GuidBase + itemDefinitionId);
        }
        else
        {
            WriteSkinItemBody(w, itemDefinitionId, accountItemId, flags);
        }

        return w.ToArray();
    }

    /// <summary>
    /// One 0xad23 per CATEGORY, apparel then weapons — the reference's login announce of what the
    /// character is currently wearing (see <see cref="AnnounceWornSkinItemsAtLogin"/>).
    /// </summary>
    public static List<byte[]> WornSkinItems(ZoneSession? session)
    {
        Build();

        if (!Enabled || !AnnounceWornSkinItemsAtLogin)
        {
            return [];
        }

        var packets = new List<byte[]>(_apparelCategories.Count + _weaponCategories.Count);
        var demoted = new List<string>(2);

        foreach (WeaponSkinCategory category in _apparelCategories)
        {
            if (!CategoryHasWornBodyItem(session, category))
            {
                continue;
            }

            uint itemId = SelectedApparelSkin(session, category, demoted);
            packets.Add(
                SetSkinItem(
                    session,
                    SkinItemRowIsCategoryKeyed ? category.PrototypeItemId : itemId,
                    AccountItemIdOf(itemId),
                    0x01));
        }

        LogDemotedPicks(demoted, "SetSkinItem 0xad23 announce");

        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            uint itemId = SelectedWeaponSkin(session, category.PrototypeItemId);
            packets.Add(
                SetSkinItem(
                    session,
                    SkinItemRowIsCategoryKeyed ? category.PrototypeItemId : itemId,
                    WeaponAccountItemIdOf(itemId),
                    0x01));
        }

        Console.WriteLine(
            $"[SKIN] SetSkinItem 0xad23 x{packets.Count} — the worn skin of every category "
                + $"({_apparelCategories.Count} apparel + {_weaponCategories.Count} weapon), the "
                + "way the capture announces them (the reference sends 12 and no manager packets "
                + "at all)");

        return packets;
    }

    /// <summary>
    /// <b>ROUND 35.</b> The single <c>ad 23 SetSkinItem</c> row a gun needs the instant it
    /// arrives — the category it belongs to, and the account item this player picked for it.
    ///
    /// <para>
    /// Returns <c>null</c> unless the player has actually chosen something other than the
    /// category's own prototype, so a server with no weapon picks writes the round-34 bytes
    /// exactly. See <see cref="ZoneSkinGating.AutoWeaponSkinOnPickup"/> for the evidence grade.
    /// </para>
    /// </summary>
    internal static byte[]? WeaponSkinRowFor(ZoneSession session, uint baseItemDefinitionId)
    {
#pragma warning disable CS0162 // const off-switch
        if (!Enabled || !ZoneSkinGating.AutoWeaponSkinOnPickup)
        {
            return null;
        }
#pragma warning restore CS0162

        if (WeaponCategoryForBaseItem(baseItemDefinitionId) is not { } category)
        {
            return null;
        }

        uint chosen = SelectedWeaponSkin(session, category.PrototypeItemId);

        if (chosen == 0 || chosen == category.PrototypeItemId)
        {
            return null;                    // nothing picked — the stock gun, and stock bytes
        }

        uint accountItem = WeaponAccountItemIdOf(chosen);

        if (accountItem == 0)
        {
            return null;                    // no conversion row: the client could not resolve it
        }

        Console.WriteLine(
            $"[SKIN] {session.Remote}    weapon {baseItemDefinitionId} "
                + $"({GameData.NameOf(baseItemDefinitionId)}) arrives in category "
                + $"{category.PrototypeItemId} -> ad23 says it wears pick {chosen} "
                + $"({GameData.NameOf(chosen)}) = account item {accountItem} "
                + "(AutoWeaponSkinOnPickup)");

        return SetSkinItem(session, category.PrototypeItemId, accountItem, 0x01);
    }

    /// <summary>
    /// <b>ROUND 35.</b> The <c>0xad23</c> table on its own, for a ready that is NOT the first one
    /// on this connection — i.e. world entry after the match transfer.
    ///
    /// <para>
    /// the reference implementation's menu and the reference's match are two separate connections
    /// (<c>a7 0d</c> redirect to gateway port 1119, menu-wardrobe-report §3), and BOTH of them
    /// get the whole table at their own ready. Ours is one connection, so the announce keyed on
    /// <c>ClientIsReadyCount == 1</c> fired for the menu only and the world client crossed into
    /// the match with no SetSkinItem table — which is why the gun it picked up came out stock.
    /// This is the table and nothing else: no managers (he sends none, ever), no escrow (already
    /// sent on this connection at ready #1), no equipment.
    /// </para>
    /// </summary>
    public static List<byte[]> ReadySkinRows(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // const off-switch
        if (!Enabled || !SkinItemsAtReady)
        {
            return [];
        }
#pragma warning restore CS0162

        List<byte[]> rows = WornSkinItems(session);

        if (rows.Count > 0)
        {
            Console.WriteLine(
                $"[SKIN] {session.Remote}    {rows.Count} x 0xad23 SetSkinItem re-announced at "
                    + $"{reason} — the world client's own copy of the skin table (the reference's match "
                    + "session gets 21 rows at ITS ready: packets_1119_53544.log L46-L75). "
                    + "Without this a picked-up gun has no skin to wear. SkinItemsAtReady");
        }

        return rows;
    }

    /// <returns>How many tiles were actually written.</returns>
    private static uint WriteCollection(
        PacketWriter w, uint collectionId, List<uint> items, bool weapons)
    {
        w.WriteUInt32(collectionId);            // unknownDword1 — the collection / slot-type key
        w.WriteUInt32(0);                       // unknownDword2
        w.WriteString(string.Empty);            // unknownString1

        uint written = WriteSkinItemArray(w, items, weapons);

        w.WriteUInt32(0);                       // emotes count

        return written;
    }

    /// <summary>
    /// One grid's worth of tiles.
    ///
    /// <para>
    /// <b>A WEAPON element's itemDefinitionId is the CATEGORY'S PROTOTYPE, never the skin's own
    /// id</b> (<c>out/weaponskins_wardrobe_20260815.c</c> §4b): the client resolves that field
    /// through the SkinItemSlotItem prototype hash, and a non-prototype id returns 0 and the
    /// element is dropped BEFORE the conversion lookup ever runs. The skin itself is named by
    /// the ACCOUNT_ITEM_ID in the next field, which the conversion hash turns back into the
    /// REWARD_ITEM_ID the tile shows. Apparel elements carry their own id, as they always have.
    /// </para>
    /// </summary>
    /// <returns>How many tiles were actually written.</returns>
    private static uint WriteSkinItemArray(PacketWriter w, List<uint> items, bool weapons)
    {
        int at = w.ReserveUInt32();
        uint written = 0;

        foreach (uint itemId in items)
        {
            uint accountItemId = weapons ? WeaponAccountItemIdOf(itemId) : AccountItemIdOf(itemId);

            // An element with no conversion row is not announced at all rather than announced
            // with 0: the client drops it on the lookup miss anyway, and a 0 here is the exact
            // shape of the dead-click bug this catalogue exists to avoid.
            if (accountItemId == 0)
            {
                continue;
            }

            if (weapons)
            {
                if (CategoryOfItem(itemId) is not { } category)
                {
                    continue;
                }

                WriteSkinItem(
                    w,
                    CategoryKeyedSkinRows ? category.PrototypeItemId : category.SlotId,
                    category.PrototypeItemId,
                    accountItemId,
                    FlagOverridePreviewOnly);
            }
            else if (PrototypeKeyedCollectionTiles && _apparelCategories.Count > 0)
            {
                // THE ROUND-22 FIX. The element names the CATEGORY's prototype (the only ids
                // FUN_1416a56a0 resolves; everything else is dropped before the conversion lookup
                // runs) and carries the 0x80 override (without it every bodyarmor tile dies on
                // SkinItemSlot row 10's slot-level SELECT_PREVIEW_ONLY). The tile itself is named
                // by the ACCOUNT_ITEM_ID in the next field, exactly as on the weapon side.
                if (ApparelCategoryOfItem(itemId) is not { } category)
                {
                    continue;
                }

                WriteSkinItem(
                    w,
                    CategoryKeyedSkinRows ? category.PrototypeItemId : category.SlotId,
                    category.PrototypeItemId,
                    accountItemId,
                    FlagOverridePreviewOnly);
            }
            else
            {
                WriteSkinItem(w, _slotIdByItem.GetValueOrDefault(itemId), itemId, accountItemId, 0);
            }

            written++;
        }

        w.PatchUInt32(at, written);

        return written;
    }

    /// <summary>One <c>skinItems</c> element: a slot key, then the skin item body.</summary>
    private static void WriteSkinItem(
        PacketWriter w, uint slotId, uint itemDefinitionId, uint accountItemId, byte flags)
    {
        w.WriteUInt32(slotId);                  // unknownDword1 — the slot this row belongs to
        WriteSkinItemBody(w, itemDefinitionId, accountItemId, flags);
    }

    /// <summary>
    /// The shared <c>skinItemSchema</c> body: definition id, the backing account item guid, the
    /// ACCOUNT_ITEM_ID, and the preview-only override byte.
    ///
    /// <para>
    /// The guid must be the ACCOUNT item's, never a fresh world-item guid — it is the same guid
    /// space Items.SetAccountItemManager announced, and this server synthesises both from
    /// <see cref="ZoneCharacterEquipment.GuidBase"/> plus the definition id, so the two agree by
    /// construction.
    /// </para>
    /// </summary>
    private static void WriteSkinItemBody(
        PacketWriter w, uint itemDefinitionId, uint accountItemId, byte flags, ulong? guid = null)
    {
        w.WriteUInt32(itemDefinitionId);                             // itemDefinitionId
        w.WriteUInt64(guid ?? ZoneCharacterEquipment.GuidBase + itemDefinitionId);  // unknownQword1
        w.WriteUInt32(accountItemId);                                // unknownDword2
        w.WriteUInt8(flags);                                         // unknownByte1
    }

    // ---- inbound -------------------------------------------------------------------------------

    /// <summary>
    /// THE ONE refusal path. Every click this server does not act on leaves through here and logs
    /// exactly one greppable line, <c>[SKIN] refused …</c>, naming the wire fields and the reason.
    ///
    /// <para>
    /// Round 22 requirement, and it is not bookkeeping: the 19:31 click-test produced 16 clicks,
    /// three of which changed nothing, and the log for those three said
    /// <i>"the selection is recorded but nothing is attached"</i> — worded differently from the
    /// other five no-op paths, none of which contained the word "refused", so
    /// <c>grep refused</c> over a click-test log returned zero hits while three clicks were dead.
    /// One wording, one line, one grep.
    /// </para>
    /// </summary>
    private static List<byte[]> Refuse(
        ushort subOpcode, uint categoryId, uint clicked, string reason)
    {
        Console.WriteLine(
            $"[SKIN] refused 0xad{subOpcode:x2} category={categoryId} clicked={clicked} — {reason}");
        return [];
    }

    /// <summary>
    /// A wardrobe tile click. Handles 0xad30 <c>RequestSetSkinItem</c>, 0xad31
    /// <c>SetSkinItemByItemId</c> (the one the UI actually sends) and 0xad33
    /// <c>RequestUnsetSkinItem</c> — one C++ packet family, one shape.
    ///
    /// <para>
    /// <b>Sub-opcode assignments</b> come from the client's own registration table
    /// (<c>out/registrations.json</c>, subOpcodes 48-53): 0xad30 RequestSetSkinItem, 0xad31
    /// RequestSetSkinItemByItemId, 0xad32 RequestSetSkinItemFlags, 0xad33 RequestUnsetSkinItem,
    /// 0xad34 RequestRemoveSkinItem, 0xad35 RequestSetEmoteItemByItemId. An earlier reading had
    /// the whole block shifted DOWN by one.
    /// </para>
    /// <para>
    /// <b>Field truth</b> (round 15/16). After the two opcode bytes come five little-endian u32s:
    /// <c>1, 0, slotTYPE, CATEGORY prototype id, clicked id</c>. The schema's names for fields 3-5
    /// are all misnomers.
    /// <list type="bullet">
    /// <item>Field 3 is the slot TYPE, not a slot id — and in practice it is ALWAYS 1, even for
    ///   weapon clicks (the round-15 prediction that it would carry 2 was falsified by session
    ///   153101). It is editor-internal and useless. The slot is ALWAYS derived from the item.</item>
    /// <item>Field 4 is the selected CATEGORY's prototype id, which is what actually routes a
    ///   click: a weapon category prototype is never an apparel id, so recognising one is the
    ///   reliable discriminator. The slot-type test is kept as a fallback in case a later client
    ///   build does send 2.</item>
    /// <item>Field 5 is the CLICKED TILE, and it carries the ACCOUNT_ITEM_ID the server announced
    ///   — which is why it is resolved through the inverse conversion map FIRST. Round 10's full
    ///   catalogue made field 4 resolve for every click, so a wearable-first order silently
    ///   re-equipped whatever was already worn: 22 clicks in one session, zero model changes.</item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>0xad32 (RequestSetSkinItemFlags) is deliberately not decoded.</b> Its schema is empty in
    /// the reference and no capture of it exists, so any field reading would be invention. It is
    /// logged by name and length so a real one shows up in the log the first time it is sent.
    /// </para>
    /// </summary>
    public static List<byte[]> HandleClick(
        ZoneSession session, ushort subOpcode, ReadOnlySpan<byte> body)
    {
        if (!Enabled)
        {
            return [];
        }

        Build();

        if (subOpcode == 0x32)
        {
            Console.WriteLine(
                $"[SKIN] inbound 0xad32 RequestSetSkinItemFlags, {body.Length} bytes — no field "
                    + "shape is known for this packet (empty schema, never captured), so it is "
                    + "logged rather than guessed at.");
            return [];
        }

        if (body.Length < 20)
        {
            return Refuse(
                subOpcode, 0, 0,
                $"truncated: {body.Length} bytes on the wire, five u32s expected");
        }

        uint field1 = BitConverter.ToUInt32(body[0..4]);
        uint field2 = BitConverter.ToUInt32(body[4..8]);
        uint slotType = BitConverter.ToUInt32(body[8..12]);
        uint categoryId = BitConverter.ToUInt32(body[12..16]);
        uint clicked = BitConverter.ToUInt32(body[16..20]);

        Console.WriteLine(
            $"[SKIN] inbound 0xad{subOpcode:x2}: {field1}, {field2}, slotType={slotType}, "
                + $"category={categoryId}, clicked={clicked}");

        // WEAPON BRANCH, taken BEFORE any apparel resolution — see the field-truth note above.
        if (slotType == SlotTypeWeapons || CategoryOfPrototype(categoryId) is not null)
        {
            return HandleWeaponClick(session, subOpcode, categoryId, clicked);
        }

        return HandleApparelClick(
            session, subOpcode, categoryId, clicked, unset: subOpcode == 0x33);
    }

    private static List<byte[]> HandleApparelClick(
        ZoneSession session, ushort subOpcode, uint wearableField, uint clickedField, bool unset)
    {
        // 1. the ACCOUNT-ITEM field, through the inverse conversion map — the clicked tile.
        uint itemDefinitionId = 0;

        if (clickedField > 0)
        {
            uint inverse = WearableByAccountItem(clickedField);
            if (inverse > 0 && SlotOf(inverse) > 0)
            {
                itemDefinitionId = inverse;
            }
            else if (SlotOf(clickedField) > 0)
            {
                // The legacy 0xad30 family, where the field carried a wearable id directly.
                itemDefinitionId = clickedField;
            }
        }

        // 2. only if that failed, the wearable field.
        if (itemDefinitionId == 0 && wearableField > 0 && SlotOf(wearableField) > 0)
        {
            itemDefinitionId = wearableField;
        }

        uint slotId = SlotOf(itemDefinitionId);
        if (itemDefinitionId == 0 || slotId == 0)
        {
            return Refuse(
                subOpcode, wearableField, clickedField,
                "neither field resolves to a catalogued wardrobe item (no AcctItemConversions "
                    + "row maps the clicked ACCOUNT_ITEM_ID back to an apparel id, and the id "
                    + "itself is not in any of the nine apparel ITEM_CLASSes)");
        }

        // ROUND 29 — THE STRIP THE PLAYER BROWSED, INCLUDING THE ONES THE CATEGORY FOLD HIDES.
        //
        // `_apparelCategories` keys on (slot, PARAM1) and every head item carries PARAM1 0, so the
        // helmet strips 2827 / 2172 collapse into 2158 and ApparelCategoryOfPrototype(2827) is
        // null - which is why the comment at the fold said "the client never once sent 2827/2172".
        // It does: earlier sessions log `[SKIN] inbound 0xad31: … slotType=1, category=2827,
        // clicked=3443` before `slot 1 -> item 3440 (Black Unicorn Full Helmet)`. Field 4 is a
        // SkinItemSlotItem PROTOTYPE_ITEM_ID whether or not our fold kept it, so it is filed from
        // the raw sheet here. This is what makes SELECT_PREVIEW_ONLY answerable after a restart.
        //
        // Deliberately NOT registered as a category: the mismatch refusal below compares the
        // clicked item's OWNING (folded) category against the browsed one, and turning 2827 into a
        // category would make every helmet click fail that comparison.
        if (ZoneSkinGating.SkinSlotOfPrototype(wearableField) == slotId && wearableField != 0)
        {
            session.ApparelCategoryBySlot[slotId] = wearableField;
        }

        // Mirror the browsed CATEGORY, exactly as the weapon branch does. Field 4 is the client's
        // mgr+0x18c, i.e. the prototype of the category strip entry the player is standing on —
        // proven by the 19:31 wire (2158 head, 3250 chest, 2121 back, 2109 legs).
        if (ApparelCategoryOfPrototype(wearableField) is { } browsed)
        {
            session.ApparelCategoryBySlot[browsed.SlotId] = browsed.PrototypeItemId;

            if (ApparelCategoryOfItem(itemDefinitionId) is { } owning
                && owning.PrototypeItemId != browsed.PrototypeItemId)
            {
                return Refuse(
                    subOpcode, wearableField, clickedField,
                    $"skin {itemDefinitionId} is in category {owning.PrototypeItemId} (PARAM1 "
                        + $"{owning.Param1}), not the browsed category {browsed.PrototypeItemId} "
                        + $"(PARAM1 {browsed.Param1})");
            }
        }

        if (unset)
        {
            // There is no "bare" apparel state in this dataset — the 2017 character is never
            // rendered without a mesh in each slot — so an unset reverts the slot to its first
            // curated prototype rather than emptying it.
            foreach ((uint curatedSlot, uint[] prototypes) in CuratedSlots)
            {
                if (curatedSlot == slotId)
                {
                    itemDefinitionId = prototypes[0];
                    break;
                }
            }
        }

        // Server-side ownership re-check. grantAllKotkSkins unlocks the whole catalogue for a
        // solo account, but a client must never be able to equip something it was never granted,
        // and the client is the one that chose this id.
        if (!_accountItemIdByWearable.ContainsKey(itemDefinitionId)
            && !IsCuratedPrototype(itemDefinitionId))
        {
            return Refuse(
                subOpcode, wearableField, clickedField,
                $"item {itemDefinitionId} was never granted to this account");
        }

        if (BuildApparelAttachment(itemDefinitionId) is not { } attachment)
        {
            return Refuse(
                subOpcode, wearableField, clickedField,
                $"item {itemDefinitionId} ({GameData.NameOf(itemDefinitionId)}) has no mesh — no "
                    + "MODEL_NAME in the 2017 or the 2016 sheet, and "
                    + (InheritCategoryModel
                        ? "no category prototype with one either"
                        : "InheritCategoryModel is off"));
        }

        session.ApparelSkins[slotId] = itemDefinitionId;
        ApplyToOutfit(session, attachment);
        ZoneAccounts.SaveSkins(session);        // round-21 accounts hook — persist the pick

        Console.WriteLine(
            $"[SKIN] slot {slotId} -> item {itemDefinitionId} "
                + $"({GameData.NameOf(itemDefinitionId)}) model {attachment.ModelName}");

        // ROUND 33. The pick is RECORDED above and that is all the reference server does on a click; the
        // outfit goes out on the next screen change. See WardrobeClickAd23Only.
        if (WardrobeClickAd23Only)
        {
            return ClickAd23Only(
                session,
                wearableField,
                clickedField,
                ZoneSkinGating.SkinSlotOfPrototype(wearableField),
                weapon: false);
        }

#pragma warning disable CS0162 // The OFF row of WardrobeClickAd23Only — deliberate.
        return ClickBurst(
            session,
            SetSkinItem(session, itemDefinitionId, AccountItemIdOf(itemDefinitionId), 0),
            attachment);
#pragma warning restore CS0162
    }

    /// <summary>
    /// The WEAPON half of a tile click.
    ///
    /// <para>
    /// <b>This deliberately never touches the character's own slot 7.</b> On the real character
    /// slot 7 is the LIVE active-weapon slot, and overwriting it desynchronises the loadout the
    /// client has already been told about — the same class of mistake as the equip/container trap
    /// (law 1). The weapon skin is rendered on the MANNEQUIN, which is a remote PC and therefore
    /// re-dresses mid-window, and would be carried into the world by id substitution at equip and
    /// pickup time — which this server does not reach yet.
    /// </para>
    /// </summary>
    private static List<byte[]> HandleWeaponClick(
        ZoneSession session, ushort subOpcode, uint categoryPrototypeId, uint clickedField)
    {
        // 1. the clicked tile — ACCOUNT-ITEM field first, then the same field read as a plain
        //    definition id, which covers any variant that sends it directly.
        uint itemDefinitionId = 0;

        if (clickedField > 0)
        {
            uint viaAccountItem = WeaponByAccountItem(clickedField);
            if (viaAccountItem > 0)
            {
                itemDefinitionId = viaAccountItem;
            }
            else if (CategoryOfItem(clickedField) is not null)
            {
                itemDefinitionId = clickedField;
            }
        }

        // 2. the category — the wire's own prototype id, falling back to the family the clicked
        //    skin belongs to. They must agree, and a mismatch is rejected below.
        WeaponSkinCategory? resolved = CategoryOfPrototype(categoryPrototypeId)
            ?? (itemDefinitionId > 0 ? CategoryOfItem(itemDefinitionId) : null);

        if (resolved is not { } category)
        {
            return Refuse(
                subOpcode, categoryPrototypeId, clickedField,
                $"category {categoryPrototypeId} is not a SkinItemSlotItem prototype of slot 11 "
                    + "or 12, and the clicked id names no weapon skin either");
        }

        // Mirror the client's category selection even when the pick itself fails: the mannequin's
        // held weapon follows the browsed category, and the browse happened regardless. The client
        // owns this UI state and only ever mentions it inside a click, so this mirror is the only
        // way the server can know it.
        session.WeaponCategoryBySlot[category.SlotId] = category.PrototypeItemId;

        if (itemDefinitionId == 0)
        {
            return Refuse(
                subOpcode, categoryPrototypeId, clickedField,
                $"in category {category.PrototypeItemId}, the clicked id resolves to no "
                    + "catalogued weapon skin (it is not an announced ACCOUNT_ITEM_ID and not a "
                    + "conversion-backed weapon-class item)");
        }

        if (!IsInCategory(itemDefinitionId, category))
        {
            return Refuse(
                subOpcode, categoryPrototypeId, clickedField,
                $"weapon skin {itemDefinitionId} (PARAM1 "
                    + $"{_weaponParam1ByItem.GetValueOrDefault(itemDefinitionId)}) is not in "
                    + $"category {category.PrototypeItemId} (PARAM1 {category.Param1})");
        }

        session.WeaponSkins[category.PrototypeItemId] = itemDefinitionId;
        ZoneAccounts.SaveSkins(session);        // round-21 accounts hook — persist the pick

        Console.WriteLine(
            $"[SKIN] weapon category {category.PrototypeItemId} (slot {category.SlotId}) -> item "
                + $"{itemDefinitionId} ({GameData.NameOf(itemDefinitionId)})");

        // The mannequin re-reads the selection when it re-dresses, so putting the new skin in its
        // hand is a matter of forcing a re-dress with the current held id refreshed. With
        // ZoneStaticView.UseYardMannequin = false (round 21) this is inert on its own, which is
        // why the click ALSO goes into the real character's hand below.
        session.Mannequin.HeldWeapon = itemDefinitionId;

        // ROUND 33. the reference's five weapon-skin clicks (P L1464-L1513) are answered with ad23 + ChatText
        // "<weapon> skin saved successfully." and NOTHING else — slot 7 stays `Weapon_Empty.adr`
        // in every 95 01 of the session and no 95 02 is ever sent for a weapon, while the client
        // renders the skinned AR/AK/M1911 in hand by itself (report §2.3, m_70_105.png rows 3-4).
        // So the pick is recorded, the hand is left alone, and the preview stays client-side.
        if (WardrobeClickAd23Only)
        {
            return ClickAd23Only(
                session, categoryPrototypeId, clickedField, skinSlot: 0, weapon: true);
        }

#pragma warning disable CS0162 // The OFF row of WardrobeClickAd23Only — deliberate.
        EquipmentAttachment? changedSlot = null;

        if (WeaponPreviewInHand && PreviewAttachment(itemDefinitionId, category) is { } held)
        {
            ApplyToOutfit(session, held);
            changedSlot = held;
            Console.WriteLine(
                $"[SKIN] weapon preview -> equipment slot {SlotRightHand} model {held.ModelName} "
                    + $"(appearance {held.AppearanceItemId}) — the menu character now holds it");
        }
        else if (WeaponPreviewInHand)
        {
            Console.WriteLine(
                $"[SKIN] weapon {itemDefinitionId} and its category {category.PrototypeItemId} "
                    + "both have an empty MODEL_NAME in the 2017 and 2016 sheets — the pick is "
                    + "recorded but the hand keeps the previous mesh");
        }

        return ClickBurst(
            session,
            SetSkinItem(
                session,
                itemDefinitionId,
                WeaponAccountItemIdOf(itemDefinitionId),
                FlagOverridePreviewOnly),
            changedSlot);
#pragma warning restore CS0162
    }

    /// <summary>
    /// The per-click packet burst, and it is short on purpose.
    ///
    /// <para>
    /// <b>LAW 2, and the flicker it fixed</b> (<c>out/wardrobe_equip_visual_native_20260815.c</c>):
    /// ONLY Items.SetSkinItem, then AT MOST ONE full Equipment.SetCharacterEquipment, sent LAST —
    /// the single visual writer. Two things were removed from this path to get there:
    /// <list type="bullet">
    /// <item>the per-slot <c>SetCharacterEquipmentSlot</c>, which is a redundant extra preview
    ///   WIPE (every inbound 0x95 zeroes the preview and skin maps before applying);</item>
    /// <item>the 0xad22/0xad27 manager resync, which drives the client's DynamicAppearance
    ///   recomposite whose FALLBACK BODY then becomes the last writer — so the menu model visibly
    ///   never changed. Those managers are resynced on customisation-window open only.</item>
    /// </list>
    /// </para>
    /// <para>
    /// The mannequin's dress is also a SetCharacterEquipment, and it goes out here too. That is
    /// not a violation: law 2 is about the last writer for ONE character's slots, and the ghost's
    /// packet names a different characterId, so it cannot overwrite the player's. The ordering
    /// matches the reference's, which is the click-proven one — and it matters, because the
    /// ghost is a REMOTE PC and therefore immune to the DynamicAppearance preview fallback that
    /// masks the LOCAL player's re-dress until the window closes. The ghost is what makes a click
    /// visibly land at all.
    /// </para>
    /// </summary>
    /// <para>
    /// <b>ROUND 23 - the per-slot writer is BACK, and this time with the capture behind it.</b>
    /// The bullet above says the <c>0x9502</c> was removed as "a redundant extra preview WIPE".
    /// the reference implementation's click-proven wire disagrees: he dresses a character with FOUR <c>0x9502</c>,
    /// one per slot, and THEN one <c>0x9501</c> summary - in that order, in all seven captured
    /// sessions (skins_1119_52748_s2c.txt packets 24-28). So the per-slot packet goes FIRST and
    /// the single full packet still goes LAST, which is both the reference order and law 3. What was
    /// actually wrong was the reverse: 25 full <c>0x9501</c> and zero <c>0x9502</c>, 11 of them
    /// byte-identical repeats - see <c>ZoneCharacterEquipment.SuppressIdenticalRedress</c>.
    /// </para>
    // =============================================================================================
    // ROUND 33 (r33-wardrobe) — WHAT the reference server ACTUALLY DOES IN THE WARDROBE
    //
    // Source: the 2026-08-22 reference implementation-server ADMIN capture, part 1, session 1118:62892
    //   decode  research/ingest-admin-20260822-part1\packets_1118_62892.log   (cited as "P")
    //   report  research/wave20260822-admin\menu-wardrobe-report.md           (§2.2 - §2.5)
    //   video   research/recordings\session_20260822-164816.mkv
    //
    // Seventeen tile clicks in 77 s, twelve screen changes, one female character created 0.46 s
    // before login. Three facts, and each has its own switch below.
    // =============================================================================================

    /// <summary>
    /// <b>A TILE CLICK SENDS <c>ad 23</c> AND A CHAT LINE. NOTHING ELSE.</b> Default ON = the reference's
    /// behaviour; <c>false</c> restores <see cref="ClickBurst"/>, i.e. rounds 23-32 exactly.
    ///
    /// <para>
    /// Every one of the reference's seventeen <c>ad 31</c> RequestSetSkinItemByItemId is answered 32-39 ms
    /// later by exactly one <c>ad 23</c> echoing the request's own (field 4, field 5) pair, plus a
    /// <c>06 05 00</c> ChatText 8-9 ms after that — and by <b>no <c>95 01</c>, no <c>95 02</c>, no
    /// <c>95 03</c>, no <c>11 02</c>/<c>11 04</c>, no <c>c9</c></b> (report §2.3, the 17-row table
    /// at P L651…L1512).
    /// </para>
    /// <para>
    /// <b>The preview is CLIENT-SIDE.</b> flick_43.png (rec 43.3-45.7, 10 fps) shows the chest
    /// cycling tee -&gt; tank top -&gt; tee -&gt; purple -&gt; white -&gt; green while only TWO
    /// <c>ad 31</c> crossed the wire in that window: the client draws every hovered tile itself.
    /// The server's only job on a click is to RECORD the pick; the outfit reaches the wire on the
    /// next screen change (see <see cref="StaticViewFullRebuild"/>).
    /// </para>
    /// <para>
    /// <b>This is the flicker.</b> §2.4 measured the naked (bra/panties) body on the reference server too —
    /// one 10-fps frame per full <c>95 01</c>, at rec 40.6 / 41.4 / 73.4 / 77.4, each behind a
    /// rebuild or a lone <c>95 01</c> — and NEVER on a tile click (24 consecutive frames through
    /// three clicks). Our <see cref="ClickBurst"/> put a <c>95 02</c> (+ <c>95 03</c> drain, +
    /// mannequin re-dress) on every click, which is the one thing the reference's click never does.
    /// </para>
    /// <para>
    /// <b>The second <c>ad 23</c>.</b> Twice in the capture a click is answered with TWO: P
    /// L694-695 (click 2215-&gt;3749 replies (2209-&gt;3697) then (2215-&gt;3749)) and P L700-701
    /// (click 2215-&gt;3696 replies (2209-&gt;3697) then (2215-&gt;3696)). 2209 and 2215 are both
    /// SkinItemSlot 4 (feet) strips, and 2209 already held a pick from L687. So a click
    /// re-announces the still-current pick of every OTHER category in the SAME skin slot before
    /// announcing its own. <see cref="PickByCategory"/> is the state that makes that answerable.
    /// </para>
    /// </summary>
    internal const bool WardrobeClickAd23Only = true;

    /// <summary>
    /// <b>NOTHING FROM US WHILE THE PLAYER BROWSES — the "random vest" fix.</b> Default ON = the reference's
    /// behaviour; <c>false</c> restores round 29's wardrobe-open / wardrobe-close dress and its
    /// 750 ms heal.
    ///
    /// <para>
    /// <b>What the capture says browsing costs.</b> Report §2.5: switching category is a bare
    /// <c>ea 01 "kotkappearancegearfeet"</c> (P L673, +20963) answered with <c>ea 02</c> +
    /// <c>11 0a</c> + <c>0f 20</c> WeaponStance and <b>no 95, no 11, no ad, no c9</b> — legs the
    /// same at L703-705. Across the whole 77-second menu the reference server sends equipment ONLY inside a
    /// screen-change rebuild (§2.2) and never anywhere else. There is no packet in the capture
    /// that could put a garment on the body while a strip is being browsed.
    /// </para>
    /// <para>
    /// <b>So the vest was ours, and this is the writer.</b> Round 29 (HANDOFF, click 13:10) left
    /// two residues open: "an occasional split-second NAKED body" and "ONE random vest while
    /// browsing the chest strip". Both come out of
    /// <c>ZonePacketHandler</c>'s CUSTOMIZATION_WINDOW handler, which on open sends
    /// <c>ZoneWardrobe.Announce</c> + a full <c>0x9501</c> and then arms
    /// <c>ZoneSession.DressHealDueAt</c> — a SECOND full <c>0x9501</c> fired 750 ms later, by a
    /// sweep, at whatever moment the player happens to be hovering tiles. A full <c>0x9501</c> is
    /// measured (§2.4) to strip and rebuild the whole attachment group: one naked frame, then the
    /// server's idea of the outfit lands on top of the client's local preview. That is exactly
    /// "a garment appears out of nowhere while I browse", and the captured reference server can never do it
    /// because it has no wardrobe-open dress and no heal at all.
    /// </para>
    /// <para>
    /// <b>What replaces them</b> is the reference's own mechanism, not silence: backing out of the appearance
    /// screen IS an <c>ea 01 kotkdefault</c>/<c>kotkcharacter</c>, which
    /// <see cref="StaticViewFullRebuild"/> answers with the full rebuild — the same recovery the
    /// close-path dress was added for in round 23, now fired by the packet the reference server fires it
    /// on. The manager announce on open is kept: <c>ad 22</c>/<c>ad 27</c>/<c>ad 23</c> carry no
    /// attachment data, so they cannot dress or strip anything.
    /// </para>
    /// </summary>
    internal const bool NoLocalWardrobePreview = true;

    /// <summary>
    /// <b>THE OUTFIT REACHES THE WIRE ON A SCREEN CHANGE, AS A FULL REBUILD.</b> Default ON = the reference's
    /// behaviour; <c>false</c> is round 32's silence (<c>ea 02</c> + <c>11 0a</c> only), which with
    /// <see cref="WardrobeClickAd23Only"/> on would mean a pick NEVER shows.
    ///
    /// <para>
    /// Report §2.2. Twelve bursts in 77 s, every one triggered by an <c>ea 01</c>
    /// StaticViewRequest that changes SCREEN — <c>kotkdefault</c> (P L399), <c>kotkcharacter</c>
    /// (L481/L889/L1018/L1265), <c>kotkappearance</c> (L553/L802/L1349/L1519/L1756) — and never by
    /// a click or by a <c>kotkappearancegear*</c> strip. Burst #1, P L402-468:
    /// </para>
    /// <code>
    ///   ea 02 + 11 0a                       the camera answer
    ///   11 04 ItemDelete x11                every loadout item destroyed
    ///   per apparel slot: 11 02 ItemAdd (NEW guid), 87 04 Loadout, a1 05 abilities, 95 02
    ///   c9 02 / c9 06                       the carrier re-announced
    ///   95 01, 95 01                        the full dress TWICE, byte-identical (L456, L468)
    ///   ad 23 x10                           the login announce again (x17 after the picks)
    /// </code>
    /// <para>
    /// The two <c>95 01</c> are LAST, which is law 3, and they are identical — so
    /// <see cref="ZoneCharacterEquipment.BuildIfChanged"/>'s duplicate suppression must be bypassed
    /// here rather than fought.
    /// </para>
    /// <para>
    /// <b>What this server churns.</b> the reference server destroys and re-creates EVERY loadout item on
    /// every screen change (the reference's guid counter climbs 0x4cf -&gt; 0x6b4 across the session). Ours
    /// re-guids only the PROJECTED apparel rows (<see cref="RebuildChurnsLoadoutItems"/>): the
    /// fists, the belt pouch and the carrier are real items with live container state, and
    /// re-guiding them mid-menu would be inventing a fault the capture cannot adjudicate. Every
    /// other packet, and the order, is the reference's.
    /// </para>
    /// </summary>
    internal const bool StaticViewFullRebuild = true;

    /// <summary>The item-churn half of <see cref="StaticViewFullRebuild"/>, on the projected
    /// apparel rows only. <c>false</c> keeps the dress and drops the <c>11 04</c>/<c>11 02</c>
    /// pairs.</summary>
    private const bool RebuildChurnsLoadoutItems = true;

    // =============================================================================================
    // ROUND 34 (r34-wardrobe) — the 18:55 click-test: "naked for a split second EVERY time I click
    // something", "he still wears the PURPLE suit in the appearance section".
    // =============================================================================================

    /// <summary>
    /// <b>ROUND 34 — the naked frame on every menu click.</b> <c>true</c>: the screen-change
    /// rebuild only runs when the outfit has actually CHANGED since the last dress this client
    /// received. A screen change with nothing new to say gets the camera answer alone.
    ///
    /// <para>
    /// <b>The evidence, paired.</b> The 18:55 session contains <b>zero</b> tile clicks — no
    /// <c>ad 31</c> ever reached the server, and the <c>[SKIN] click answered the reference's way</c> line
    /// never appears after boot. What the user was clicking is the MENU: six
    /// <c>[SKIN] static-view … -&gt; FULL REBUILD</c> lines in eleven seconds
    /// (<c>server.log.utf8.txt</c> L1131 kotkdefault, L1220 kotkcharacter, L1298 kotkappearance,
    /// L1465 kotkappearance, L1537 kotkcharacter, L1645 kotkdefault), each of them 55 packets
    /// ending in the 952-byte dress sent twice. The client's own
    /// <c>client-logs\AttachmentProcessor.log</c> answers each one with a chest teardown, and the
    /// gap to the re-attach is <b>90, 91, 229, 76, 95 and 534 ms</b> (18:55:49 → 18:56:13). That
    /// is the split second, once per click, exactly as reported.
    /// </para>
    /// <para>
    /// <b>Why skipping is not a divergence.</b> the reference server rebuilds on every screen change because
    /// it re-creates its loadout items every time; the outfit it puts on the wire is the same
    /// outfit. The observable difference between "send the same dress again" and "send nothing"
    /// is one teardown, and the client is the thing that judges it. A screen change that FOLLOWS a
    /// pick still rebuilds — which is the only job the rebuild has
    /// (<see cref="WardrobeClickAd23Only"/> deliberately leaves the pick unspoken until then).
    /// </para>
    /// <para>
    /// <c>false</c> = round 33: rebuild on every screen change whether or not anything moved.
    /// </para>
    /// </summary>
    internal const bool NoReDressOnClick = true;

    /// <summary>
    /// <b>ROUND 34 — law 3 inside the rebuild.</b> <c>true</c>: the <c>ad 23</c> announce goes
    /// BETWEEN the two full dresses, so the burst's last packet is equipment.
    ///
    /// <para>
    /// This is the capture's own order and round 33 got it wrong: P L456 <c>95 01</c> → L457-467
    /// <c>ad 23</c> ×10 → <b>L468 <c>95 01</c></b> (<c>menu-wardrobe-report.md</c> §2.2). Round 33
    /// appended the announce after both dresses, which hands the client's skin-manager recomposite
    /// the last word — the round-11 lesson this file has already paid for twice, and half of the
    /// purple suit.
    /// </para>
    /// </summary>
    private const bool DressLastInRebuild = true;

    /// <summary>
    /// <b>ROUND 34 — THE PURPLE SUIT.</b> <c>true</c>: any burst that carries the wardrobe MANAGER
    /// packets ends with an equipment writer, so the client's recomposite is never the last thing
    /// to touch the character.
    ///
    /// <para>
    /// <b>Proof, from the client's own attachment log.</b> The 18:55 session:
    /// </para>
    /// <code>
    ///  server.log L1371  [UI] CUSTOMIZATION_WINDOW open
    ///  server.log L1374-1377  0xad10 (33,810 B) + 0xad14 + 0xad22 (13,023 B) + 0xad23 x22, NO 0x95
    ///  AttachmentProcessor 7321840  REMOVE SurvivorMale_Chest_Hoodie_Up_Tintable.adr
    ///  AttachmentProcessor 7321848  ADD    SurvivorMale_Chest_Jacket_Suit.adr      &lt;-- the suit
    ///  AttachmentProcessor 7321855  REMOVE SurvivorMale_Legs_Pants_Warmups.adr
    ///  AttachmentProcessor 7321862  ADD    SurvivorMale_Legs_Pants_Slacks.adr      &lt;-- the slacks
    /// </code>
    /// <para>
    /// The server never sends either mesh; the client composited them itself, 8 ms after the
    /// manager burst. The recording confirms the colour — the appearance screen at
    /// <c>session_20260822-185529.mkv</c> t=22.5 s shows the character in lilac slacks
    /// (<c>out\wave20260822-r34\frames\f_22.5.png</c>), while the main menu at t=28.6 s shows the
    /// real hoodie and warmups. It happens a second time at 7328401 (18:55:57), 6 ms after the
    /// <c>CUSTOMIZATION_WINDOW/close</c> manager resync (server.log L1611-1613) — the other burst
    /// that carries managers and no equipment.
    /// </para>
    /// <para>
    /// <b>This is a re-run of round 29, not a new defect.</b> Round 29's cure was written on this
    /// very path ("at most one SetCharacterEquipment LAST"); round 33 removed the dress from the
    /// open and close bursts because the reference implementation's sends no equipment there — but the reference implementation's also
    /// sends no <c>ad10</c>/<c>ad22</c>/<c>ad27</c> ANYWHERE, so on the reference wire there is no
    /// recomposite to out-write. Keeping the reference's manager silence is not an option while our grid is
    /// built from <c>ad22</c>'s collections; keeping the reference's LAST-WRITER rule is.
    /// </para>
    /// <para>
    /// <b>And it does not cost a naked frame</b>, because the writer is per-slot
    /// (<see cref="ZoneCharacterEquipment.ReassertPerSlot"/>): 6-9 ms of churn per slot in the
    /// same attachment log, against 76-534 ms for a full dress. Flip
    /// <see cref="ManagerDressIsFull"/> if the per-slot writer turns out not to beat the
    /// recomposite.
    /// </para>
    /// <para>
    /// <c>false</c> = round 33: managers with nothing behind them.
    /// </para>
    /// </summary>
    internal const bool DressAfterManagers = true;

    /// <summary>
    /// The one-flip alternative to <see cref="DressAfterManagers"/>'s per-slot writer: send the
    /// full <c>0x9501</c> instead. <b>OFF by default</b> — it is round 29's shape and it works,
    /// but it costs the teardown this round is here to remove. Flip it only if the click-test
    /// shows the suit surviving the per-slot re-assert.
    /// </summary>
    private const bool ManagerDressIsFull = false;

    /// <summary>
    /// The three viewpoints that are a SCREEN, not a category strip. Read straight off the
    /// capture's twelve rebuild triggers (§2.2); a <c>kotkappearancegear*</c> or
    /// <c>kotkappearanceweapons*</c> name is a strip and gets the ack alone — except
    /// <c>kotkappearanceweaponsguns</c>, which P L1449-1450 answers with a LONE <c>95 01</c> and no
    /// churn, recorded in the report and deliberately NOT implemented (one observation, and it is
    /// the burst that produced a naked frame at rec 77.4).
    /// </summary>
    private static readonly string[] ScreenChangeViewpoints =
        ["kotkdefault", "kotkcharacter", "kotkappearance"];

    /// <summary>
    /// Per-session (category prototype -&gt; the ACCOUNT_ITEM_ID last clicked in it), which is the
    /// only state the second-<c>ad 23</c> rule needs. Weak-keyed on the session exactly like
    /// <c>ZoneCharacterEquipment.LastSent</c>, so a disconnect takes it with it — and deliberately
    /// NOT a new field on <c>ZoneSession</c>, which four other round-33 agents are editing.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ZoneSession, Dictionary<uint, uint>> PickByCategory = new();

    /// <summary>
    /// The display name the reference's ChatText uses, per category prototype.
    ///
    /// <para>
    /// <b>Derivation, reproducible.</b> <c>SkinItemSlotItem.txt</c> gives each prototype a
    /// <c>PROTOTYPE_NAME_ID</c>; the client's locale file is a plain TSV of
    /// <c>hash TAB ucdt TAB text</c> keyed by the Bob Jenkins <c>lookup2</c> hash of
    /// <c>"Global.Text.&lt;id&gt;"</c> (<c>docs\findings.md</c>, "Countdown text gate, round 2").
    /// Hashing all 27 prototype name ids against <c>client/Locale\en_us_data.dat</c>
    /// reproduces <b>every one of the ten strings the capture contains</b>, exactly:
    /// 3250-&gt;13624 "Shirt", 2209-&gt;13941 "Sturdy Footwear", 2215-&gt;13940 "Fast Footwear",
    /// 2109-&gt;978 "Pants", 2668-&gt;680 "Gloves", 2870-&gt;11138 "Face", 2254-&gt;12010 "Eyes",
    /// 10-&gt;32 "AR-15", 2229-&gt;11954 "AK-47", 2-&gt;24 "M1911A1" (report §2.3). The other
    /// seventeen come from the same pass and are the same grade of evidence.
    /// </para>
    /// <para>
    /// Baked as a table rather than read at runtime on purpose: the locale lives under
    /// <c>the target client</c>, which the server must never depend on, and 27 strings is not a data
    /// tree. The name id is in the comment so the decode can be repeated.
    /// </para>
    /// </summary>
    private static readonly Dictionary<uint, string> CategoryDisplayNames = new()
    {
        [2158] = "Hat",                 // name id 13434
        [2827] = "Motorcycle Helmet",   // 1514
        [2172] = "Tactical Helmets",    // 13942
        [3250] = "Shirt",               // 13624   <- capture-confirmed
        [2570] = "Full-Body Suit",      // 13943
        [2038] = "Mansport Backpack",   // 13684
        [2121] = "Military Backpack",   // 1513
        [2125] = "Satchel",             // 1172
        [2271] = "Body Armor",          // 11162
        [2254] = "Eyes",                // 12010   <- capture-confirmed
        [2870] = "Face",                // 11138   <- capture-confirmed
        [2209] = "Sturdy Footwear",     // 13941   <- capture-confirmed
        [2215] = "Fast Footwear",       // 13940   <- capture-confirmed
        [2563] = "Stealth Footwear",    // 13939
        [2668] = "Gloves",              // 680     <- capture-confirmed
        [2109] = "Pants",               // 978     <- capture-confirmed
        [2229] = "AK-47",               // 11954   <- capture-confirmed
        [10] = "AR-15",                 // 32      <- capture-confirmed
        [1374] = "12GA Pump Shotgun",   // 1055
        [1373] = ".308 Hunting Rifle",  // 1054
        [83] = "Machete",               // 8941
        [1991] = "R380",                // 11008
        [1997] = "M9",                  // 11019
        [2] = "M1911A1",                // 24      <- capture-confirmed
        [1718] = ".44 Magnum",          // 8957
        [1986] = "Recurve Bow",         // 11000
        [84] = "Combat Knife",          // 364
    };

    /// <summary>The name the reference's ChatText puts in front of "equipped successfully."; the item's own
    /// name is the fallback for a prototype the sheet has never heard of.</summary>
    internal static string CategoryDisplayName(uint prototypeItemId) =>
        CategoryDisplayNames.TryGetValue(prototypeItemId, out string? name)
            ? name
            : GameData.NameOf(prototypeItemId);

    /// <summary>
    /// <c>Items.SetSkinItem</c> (0xad23), written the way the reference's 251 rows are: 23 bytes,
    /// <c>ad 23 | u32 1 | u32 categoryPrototype | u64 characterGuid | u32 accountItem | u8 1</c>
    /// (report §2.1 / §2.3, P L655 <c>ad23 01000000 b20c0000 &lt;guid&gt; 400e0000 01</c>).
    ///
    /// <para>
    /// The two ids are ECHOED from the request, not re-derived: field 4 as the definition dword and
    /// field 5 as the account item. Ours resolved both through the conversion map first
    /// (report D2), which is why a click could answer with an id the client had not asked about.
    /// </para>
    /// </summary>
    internal static byte[] EchoSkinItem(
        ZoneSession session, uint categoryPrototypeId, uint accountItemId)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0xad);
        w.WriteUInt8(0x23);
        w.WriteUInt32(1);                       // unknownDword1 — the literal 1, in the reference's rows too
        WriteSkinItemBody(
            w, categoryPrototypeId, accountItemId, 0x01, session.Character.CharacterId);

        return w.ToArray();
    }

    /// <summary>
    /// The whole answer to a tile click under <see cref="WardrobeClickAd23Only"/>: the
    /// re-announce (if the slot has another category with a live pick), the click's own
    /// <c>ad 23</c>, and one <c>06 05 00</c> ChatText — reusing
    /// <c>ZoneAdmin.ChatText</c> so there is still exactly ONE writer for that packet.
    /// </summary>
    /// <param name="skinSlot">SkinItemSlot id for the re-announce test, or 0 for a weapon click
    /// (the reference's weapon clicks never produced a second <c>ad 23</c>).</param>
    private static List<byte[]> ClickAd23Only(
        ZoneSession session,
        uint categoryPrototypeId,
        uint clickedAccountItem,
        uint skinSlot,
        bool weapon)
    {
        var packets = new List<byte[]>(3);
        Dictionary<uint, uint> picks = PickByCategory.GetOrCreateValue(session);

        if (!weapon && skinSlot != 0)
        {
            foreach (uint other in picks.Keys.Where(k => k != categoryPrototypeId).Order().ToList())
            {
                if (ZoneSkinGating.SkinSlotOfPrototype(other) == skinSlot)
                {
                    packets.Add(EchoSkinItem(session, other, picks[other]));
                }
            }
        }

        picks[categoryPrototypeId] = clickedAccountItem;
        packets.Add(EchoSkinItem(session, categoryPrototypeId, clickedAccountItem));

        string line = weapon
            ? CategoryDisplayName(categoryPrototypeId) + " skin saved successfully."
            : CategoryDisplayName(categoryPrototypeId) + " equipped successfully.";

        packets.Add(ZoneAdmin.ChatText(line));

        Console.WriteLine(
            $"[SKIN] click answered the reference's way: {packets.Count - 1} x ad23 (category "
                + $"{categoryPrototypeId} -> account item {clickedAccountItem}) + ChatText "
                + $"'{line}' — no 95 01/02/03, no item churn (WardrobeClickAd23Only)");

        return packets;
    }

    /// <summary>
    /// <b>THE SCREEN-CHANGE REBUILD</b> — see <see cref="StaticViewFullRebuild"/> for the capture
    /// order this reproduces. Returns [] for a category strip, for a viewpoint that is not one of
    /// the reference's three screens, once the player has left for the world, or with the switch off.
    /// </summary>
    internal static List<byte[]> OnStaticViewScreenChange(ZoneSession session, string viewpoint)
    {
        if (!Enabled || !StaticViewFullRebuild || session.WorldTransferSent)
        {
            return [];
        }

        if (Array.IndexOf(ScreenChangeViewpoints, viewpoint) < 0)
        {
            return [];
        }

        Build();
        ZoneInventory.EnsureStarterLoadout(session);

        // ROUND 34 — the naked frame on every menu click. Nothing has moved since the last dress
        // this client received, so the whole rebuild would be 55 packets that re-state the outfit
        // the client is already wearing, and the client pays for them with an attachment-group
        // teardown (76-534 ms of bare body, AttachmentProcessor.log 18:55:49-18:56:13). The camera
        // answer that has already been appended ahead of this call is the whole reply, which is
        // what a screen change costs on any menu the player is only navigating.
        // Off-switch: NoReDressOnClick.
#pragma warning disable CS0162 // The OFF row of NoReDressOnClick — deliberate.
        if (NoReDressOnClick && ZoneCharacterEquipment.OutfitUnchanged(session))
        {
            Console.WriteLine(
                $"[SKIN] static-view '{viewpoint}' -> no rebuild: the outfit is byte-identical to "
                    + "the dress this client already has, and a rebuild would cost it a full "
                    + "attachment teardown for nothing (NoReDressOnClick). A pick re-arms it");
            return [];
        }
#pragma warning restore CS0162

        var packets = new List<byte[]>(48);
        int churned = 0;

        foreach (EquipmentAttachment worn in session.Outfit.OrderBy(a => a.Slot).ToList())
        {
            if (worn.Slot == SlotRightHand)
            {
                // the reference's hand row is Weapon_Empty.adr in every 95 01 of the session and no 95 02 is
                // ever sent for it (report §2.3). It rides the two full packets at the end.
                continue;
            }

            (uint loadoutSlot, InventoryItem? old) = LoadoutRowFor(session, worn);

            if (RebuildChurnsLoadoutItems && old is not null)
            {
                var fresh = new InventoryItem
                {
                    ItemDefinitionId = old.ItemDefinitionId,
                    Guid = ZoneInventory.MintItemGuid(session),
                    ContainerSlotId = old.ContainerSlotId,
                    Count = old.Count,
                    Projected = old.Projected,
                };

                session.Loadout[loadoutSlot] = fresh;
                churned++;

                packets.Add(ZoneInventory.ItemDeleteFor(session, old.Guid));      // 11 04
                packets.Add(ZoneInventory.ItemAddEquipped(session, fresh));       // 11 02, new guid
                packets.Add(ZoneLoadout.SetLoadoutSlots(session));                // 87 04
                packets.Add(ZoneAbilities.SetActivatableAbilityManager(session)); // a1 05
            }

            packets.Add(ZoneCharacterEquipment.SetSlotOnly(session, worn));       // 95 02
        }

        packets.Add(ZoneInventory.InitEquippedContainers(session));               // c9 02

        // The two full dresses, LAST and byte-identical, exactly as P L456 / L468. MarkSent rather
        // than BuildIfChanged: the point of the second copy is that it IS identical, which the
        // duplicate suppressor would otherwise eat.
        byte[] dress = ZoneCharacterEquipment.Build(session);
        ZoneCharacterEquipment.MarkSent(session, dress, "static-view rebuild " + viewpoint);

        // ROUND 34 — the reference order is 95 01, ad 23 xN, 95 01 (P L456 -> L457-467 -> L468), not
        // 95 01, 95 01, ad 23 xN. The difference is which packet the client processes LAST, and
        // the ad 23 announce drives the skin-manager recomposite whose fallback body is the suit.
        // Off-switch: DressLastInRebuild.
#pragma warning disable CS0162 // The OFF rows of DressLastInRebuild — deliberate.
        if (DressLastInRebuild)
        {
            packets.Add(dress);
            packets.AddRange(WornSkinItems(session));                             // ad 23 xN
            packets.Add(dress);
        }
        else
        {
            packets.Add(dress);
            packets.Add(dress);
            packets.AddRange(WornSkinItems(session));                             // ad 23 xN
        }
#pragma warning restore CS0162

        Console.WriteLine(
            $"[SKIN] static-view '{viewpoint}' -> FULL REBUILD, the reference order: {churned} loadout "
                + $"item(s) re-guided, {packets.Count} packet(s), dress {dress.Length} B sent "
                + "twice, "
                + (DressLastInRebuild
                    ? "the ad23 announce BETWEEN them so equipment is the last writer "
                        + "(DressLastInRebuild)"
                    : "the ad23 announce after both (round 33)")
                + " (StaticViewFullRebuild)");

        return packets;
    }

    /// <summary>The projected loadout row that backs a worn attachment, or (0, null). Matched on
    /// the item definition, which is what the projection copied out of the outfit in the first
    /// place (<c>ZoneInventory.EnsureStarterLoadout</c>, ProjectWornIntoLoadout).</summary>
    private static (uint Slot, InventoryItem? Item) LoadoutRowFor(
        ZoneSession session, EquipmentAttachment worn)
    {
        if (worn.ItemDefinitionId == 0)
        {
            return (0, null);
        }

        foreach ((uint slot, InventoryItem item) in session.Loadout)
        {
            if (item.Projected && item.ItemDefinitionId == worn.ItemDefinitionId)
            {
                return (slot, item);
            }
        }

        return (0, null);
    }

    private static List<byte[]> ClickBurst(
        ZoneSession session, byte[] setSkinItem, EquipmentAttachment? changed = null) =>
    [
        setSkinItem,
        .. changed is { } slot
            ? ZoneCharacterEquipment.SlotChanged(session, slot, "wardrobe click")
            : ZoneCharacterEquipment.BuildIfChanged(session, "wardrobe click"),
        .. ZoneMannequin.Redress(session),
    ];

    /// <summary>
    /// Replays REAL captured clicks against the catalogue at boot, and prints how each one would
    /// route.
    ///
    /// <para>
    /// Law 10 applied to the INBOUND direction. A wardrobe click's failure mode is not a crash or
    /// a malformed packet — it is a resolution that silently lands on the wrong item, or on
    /// nothing, and produces no log at all. That is exactly what happened for a whole session on
    /// the reference: 22 clicks, zero model changes, because the resolution order was wrong and
    /// every click re-equipped what was already worn. The five captures below are from that
    /// investigation's own log, and replaying them proves the routing before a client ever sends
    /// one.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 33 — the click, replayed through the REAL handler, asserted against the capture.</b>
    /// Called from <c>--selftest-render</c>.
    ///
    /// <para>
    /// It replays the capture's own feet sequence, which is the one that proves both halves of
    /// <see cref="WardrobeClickAd23Only"/> at once: click (2209 -&gt; 3748) at P L684, click
    /// (2209 -&gt; 3697) at L687, then click (2215 -&gt; 3749) at L693 — whose reply is TWO
    /// <c>ad 23</c>, the still-current 2209 pick first and the new 2215 pick second (P L694-695),
    /// with the ChatText "Fast Footwear equipped successfully." behind them (L696).
    /// </para>
    /// </summary>
    internal static void Round33SelfCheck(Action<string, bool, string> check)
    {
        Build();

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var probe = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x7100000000000033UL });

        List<byte[]> first;
        List<byte[]> second;
        List<byte[]> third;

        System.IO.TextWriter console = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            first = HandleClick(probe, 0x31, ClickBody(1, 2209, 3748));
            second = HandleClick(probe, 0x31, ClickBody(1, 2209, 3697));
            third = HandleClick(probe, 0x31, ClickBody(1, 2215, 3749));
        }
        finally
        {
            Console.SetOut(console);
        }

        static bool IsAd23(byte[] p) => p.Length == 23 && p[0] == 0xad && p[1] == 0x23;
        static bool IsChat(byte[] p) => p.Length > 2 && p[0] == 0x06 && p[1] == 0x05 && p[2] == 0x00;
        static bool IsEquipment(byte[] p) => p.Length > 1 && p[0] == 0x95;
        static bool IsItem(byte[] p) => p.Length > 1 && p[0] == 0x11 && p[1] is 0x02 or 0x04;
        static string Shape(List<byte[]> b) =>
            b.Count == 0 ? "(nothing)" : string.Join(" ", b.Select(p => $"{p[0]:x2}{p[1]:x2}"));

        List<byte[]> all = [.. first, .. second, .. third];

        check(
            "ROUND 33 item 1: a wardrobe click sends NO equipment packet - the reference's 17 clicks produced "
                + "zero 95 01 / 95 02 / 95 03 (menu-wardrobe-report.md §2.3)",
            !WardrobeClickAd23Only || !all.Exists(IsEquipment),
            $"3 clicks -> {all.Count} packet(s): {Shape(all)}");

        check(
            "ROUND 33 item 1: a wardrobe click sends NO ItemAdd/ItemDelete either",
            !WardrobeClickAd23Only || !all.Exists(IsItem),
            $"{all.Count(IsItem)} of {all.Count} packet(s) are 11 02 / 11 04");

        check(
            "ROUND 33 item 1: a click on a fresh category answers with ONE ad23 + ONE ChatText "
                + "(P L684 -> L685/686, 22 bytes in, 23 + 49 out)",
            !WardrobeClickAd23Only
                || (first.Count == 2 && IsAd23(first[0]) && IsChat(first[1])),
            $"click (2209 -> 3748) -> {first.Count} packet(s): {Shape(first)}");

        check(
            "ROUND 33 item 1: a click in a SECOND category of the same skin slot re-announces the "
                + "first one before its own - the reference's TWO ad23 at P L694-695 ((2209->3697) then "
                + "(2215->3749))",
            !WardrobeClickAd23Only
                || (third.Count == 3 && IsAd23(third[0]) && IsAd23(third[1]) && IsChat(third[2])),
            $"click (2215 -> 3749) -> {third.Count} packet(s): {Shape(third)}");

        check(
            "ROUND 33 item 1: the ad23 ECHOES the request's own (field 4, field 5) pair rather "
                + "than re-deriving them (report D2, P L655 ad23 01000000 b20c0000 <guid> "
                + "400e0000 01)",
            !WardrobeClickAd23Only
                || (third.Count >= 2
                    && BitConverter.ToUInt32(third[1], 6) == 2215
                    && BitConverter.ToUInt32(third[1], 18) == 3749
                    && BitConverter.ToUInt64(third[1], 10) == probe.Character.CharacterId
                    && third[1][22] == 0x01),
            third.Count >= 2
                ? $"category {BitConverter.ToUInt32(third[1], 6)}, account item "
                    + $"{BitConverter.ToUInt32(third[1], 18)}, guid 0x"
                    + $"{BitConverter.ToUInt64(third[1], 10):x16}, flag {third[1][22]}"
                : "no second ad23 to read");

        string chatLine = third.Count >= 3 && IsChat(third[^1])
            ? System.Text.Encoding.UTF8.GetString(
                third[^1], 7, (int)BitConverter.ToUInt32(third[^1], 3))
            : "(no ChatText)";

        check(
            "ROUND 33 item 1: the ChatText is the CATEGORY's locale name - 'Fast Footwear "
                + "equipped successfully.' for strip 2215 (P L696, PROTOTYPE_NAME_ID 13940)",
            !WardrobeClickAd23Only
                || chatLine == "Fast Footwear equipped successfully.",
            chatLine);

        check(
            "ROUND 33 item 2: a category STRIP viewpoint produces no rebuild - the reference's "
                + "kotkappearancegearfeet is answered with ea 02 + 11 0a + 0f 20 only "
                + "(report §2.5, P L673-676)",
            OnStaticViewScreenChange(probe, "kotkappearancegearfeet").Count == 0
                && OnStaticViewScreenChange(probe, "kotkappearancegearchest").Count == 0,
            "kotkappearancegearfeet / kotkappearancegearchest -> 0 packet(s)");

        // ---- item 3: the screen-change rebuild, in the reference order ------------------------------------
        List<byte[]> rebuild;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            rebuild = OnStaticViewScreenChange(probe, "kotkappearance");
        }
        finally
        {
            Console.SetOut(console);
        }

        static bool Is(byte[] p, byte a, byte b) => p.Length > 1 && p[0] == a && p[1] == b;

        int firstDress = rebuild.FindIndex(p => Is(p, 0x95, 0x01));
        int lastAd23 = rebuild.FindLastIndex(IsAd23);
        int container = rebuild.FindIndex(p => Is(p, 0xc9, 0x02));

        check(
            "ROUND 33 item 3: a SCREEN change rebuilds - the reference's ea 01 kotkappearance answers with "
                + "the whole burst, not the camera alone (report §2.2, P L402-468)",
            !StaticViewFullRebuild || rebuild.Count > 10,
            $"kotkappearance -> {rebuild.Count} packet(s): "
                + string.Join(" ", rebuild.Take(24).Select(p => $"{p[0]:x2}{p[1]:x2}"))
                + (rebuild.Count > 24 ? " …" : string.Empty));

        check(
            "ROUND 33 item 3: every apparel slot is churned as 11 04 -> 11 02 -> 87 04 -> a1 05 "
                + "-> 95 02, in that order (P L426-430)",
            !StaticViewFullRebuild
                || !rebuild.Where((_, k) => k < firstDress).Any(p => Is(p, 0x95, 0x01))
                    && ChurnOrderHolds(rebuild),
            $"{rebuild.Count(p => Is(p, 0x11, 0x04))} delete(s), "
                + $"{rebuild.Count(p => Is(p, 0x11, 0x02))} add(s), "
                + $"{rebuild.Count(p => Is(p, 0x87, 0x04))} loadout(s), "
                + $"{rebuild.Count(p => Is(p, 0xa1, 0x05))} ability manager(s), "
                + $"{rebuild.Count(p => Is(p, 0x95, 0x02))} per-slot equip(s)");

        int lastDress = rebuild.FindLastIndex(p => Is(p, 0x95, 0x01));

        check(
            "ROUND 33 item 3: the container announce precedes the dress, and the two 95 01 are "
                + "BYTE-IDENTICAL, exactly as P L456 / L468",
            !StaticViewFullRebuild
                || (container >= 0
                    && firstDress > container
                    && rebuild.Count(p => Is(p, 0x95, 0x01)) == 2
                    && lastDress > firstDress
                    && rebuild[firstDress].AsSpan().SequenceEqual(rebuild[lastDress])),
            $"c9 02 at [{container}], 95 01 x{rebuild.Count(p => Is(p, 0x95, 0x01))} at "
                + $"[{firstDress}] and [{lastDress}], "
                + $"{(firstDress >= 0 ? rebuild[firstDress].Length : 0)} B each");

        // ---- ROUND 34: law 3 inside the rebuild ------------------------------------------------
        check(
            "ROUND 34 (DressLastInRebuild): the ad23 announce sits BETWEEN the two dresses and "
                + "the burst ENDS on 95 01 - the reference's own order, P L456 -> L457-467 -> L468. Round 33 "
                + "put both dresses first and left the announce last, which hands the client's "
                + "skin-manager recomposite the final word (half the purple suit)",
            !StaticViewFullRebuild || !DressLastInRebuild
                || (firstDress >= 0
                    && lastAd23 > firstDress
                    && lastAd23 < lastDress
                    && lastDress == rebuild.Count - 1
                    && rebuild.Skip(firstDress + 1).Take(lastDress - firstDress - 1).All(IsAd23)),
            $"95 01 at [{firstDress}], ad23 x{rebuild.Count(IsAd23)} up to [{lastAd23}], "
                + $"95 01 at [{lastDress}] of {rebuild.Count}; tail = "
                + string.Join(
                    " ", rebuild.Skip(Math.Max(0, rebuild.Count - 3)).Select(p => $"{p[0]:x2}{p[1]:x2}")));

        // ---- ROUND 34: the naked frame on every menu click --------------------------------------
        List<byte[]> again;
        List<byte[]> afterPick;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            again = OnStaticViewScreenChange(probe, "kotkcharacter");
            HandleClick(probe, 0x31, ClickBody(1, 3250, 3648));
            afterPick = OnStaticViewScreenChange(probe, "kotkappearance");
        }
        finally
        {
            Console.SetOut(console);
        }

        check(
            "ROUND 34 (NoReDressOnClick): a SECOND screen change with no pick in between sends "
                + "NOTHING - the outfit is byte-identical to the dress the client already has, "
                + "and a rebuild would cost it a full attachment teardown (the 18:55 session's "
                + "six rebuilds in 11 s, chest re-attach 76-534 ms later, "
                + "client-logs\\AttachmentProcessor.log)",
            !NoReDressOnClick || again.Count == 0,
            $"kotkcharacter straight after kotkappearance -> {again.Count} packet(s): "
                + Shape(again));

        check(
            "ROUND 34 (NoReDressOnClick): a screen change that FOLLOWS a pick still rebuilds - "
                + "that is the rebuild's whole job, since WardrobeClickAd23Only leaves the pick "
                + "unspoken until then",
            !NoReDressOnClick || !StaticViewFullRebuild || afterPick.Count > 10,
            $"click (3250 -> 3648) then kotkappearance -> {afterPick.Count} packet(s)");

        // ---- ROUND 34: the purple suit ----------------------------------------------------------
        List<byte[]> managerDress;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            managerDress = DressAfterManagerBurst(probe, "selftest manager burst");
        }
        finally
        {
            Console.SetOut(console);
        }

        check(
            "ROUND 34 (DressAfterManagers): the wardrobe open/close manager burst is followed by "
                + "an equipment writer, so the client's recomposite is never the last writer - "
                + "the suit + slacks it composited 8 ms after our ad10/ad22/ad27/ad23 at 18:55:50 "
                + "and again 6 ms after the close resync at 18:55:57 (AttachmentProcessor.log "
                + "7321848 / 7328401, recording t=22.5 s)",
            !DressAfterManagers || managerDress.Count > 0,
            $"{managerDress.Count} packet(s): {Shape(managerDress)}");

        check(
            "ROUND 40 (Gear preview continuity): the manager tail is incremental only - 95 03 "
                + "is not used for absent apparel; occupied slots are reasserted with 95 02 and "
                + "there is never a full 95 01 teardown",
            !DressAfterManagers || ManagerDressIsFull
                || (managerDress.Count > 0
                    && managerDress.TrueForAll(
                        p => Is(p, 0x95, 0x02))),
            $"{managerDress.Count(p => Is(p, 0x95, 0x03))} unset, "
                + $"{managerDress.Count(p => Is(p, 0x95, 0x02))} per-slot, "
                + $"{managerDress.Count(p => Is(p, 0x95, 0x01))} full");

        uint[] actualManagerUnsets =
        [
            .. managerDress
                .Where(p => Is(p, 0x95, 0x03) && p.Length >= 22)
                .Select(p => BitConverter.ToUInt32(p, 18))
                .Order(),
        ];

        check(
            "ROUND 41 (absent gear omission): a missing backpack/body-armour/apparel slot emits "
                + "no 95 03 clear - the category is omitted from the manager rows, because the "
                + "live client kept the advertised prototype composite after a later clear",
            !DressAfterManagers || ManagerDressIsFull
                || actualManagerUnsets.Length == 0,
            $"sent [{string.Join(",", actualManagerUnsets)}]");
    }

    /// <summary>Every <c>95 02</c> in the rebuild is preceded, within the four packets before it,
    /// by its own <c>11 04 / 11 02 / 87 04 / a1 05</c> group — or by nothing at all, which is the
    /// un-churned slot case. Anything else is the wrong order.</summary>
    private static bool ChurnOrderHolds(List<byte[]> burst)
    {
        for (int i = 0; i < burst.Count; i++)
        {
            if (burst[i] is not [0x95, 0x02, ..] || i < 4)
            {
                continue;
            }

            bool group = burst[i - 4] is [0x11, 0x04, ..]
                && burst[i - 3] is [0x11, 0x02, ..]
                && burst[i - 2] is [0x87, 0x04, ..]
                && burst[i - 1] is [0xa1, 0x05, ..];

            bool unchurned = burst[i - 1] is [0x95, 0x02, ..] or [0xea, ..];

            if (!group && !unchurned)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The 20-byte body of an <c>ad 31</c> RequestSetSkinItemByItemId, as the client
    /// sends it: <c>u32 1, u32 0, u32 slotType, u32 categoryPrototype, u32 clickedAccountItem</c>
    /// (report §2.3).</summary>
    private static byte[] ClickBody(uint slotType, uint categoryPrototypeId, uint clicked)
    {
        var body = new byte[20];
        BitConverter.TryWriteBytes(body.AsSpan(0), 1u);
        BitConverter.TryWriteBytes(body.AsSpan(4), 0u);
        BitConverter.TryWriteBytes(body.AsSpan(8), slotType);
        BitConverter.TryWriteBytes(body.AsSpan(12), categoryPrototypeId);
        BitConverter.TryWriteBytes(body.AsSpan(16), clicked);
        return body;
    }

    public static void SelfCheck()
    {
        Build();

        // (field 4, field 5, what it must resolve to, what it is)
        // Apparel: the eight-capture set from h1z1-1087-run_20260814-203458.err.log — field 4 is
        // the wearable and field 5 is the ACCOUNT_ITEM_ID, and field 5 is the one that identifies
        // the CLICKED tile.
        (uint Field4, uint Field5, uint Expect, string What)[] apparel =
        [
            (2158, 1856, 2158, "head, Blue Z Trucker Cap"),
            (3250, 3262, 3250, "chest, Battle Royale Crown T-Shirt"),
            (2038, 2022, 2038, "back"),
            (2209, 3748, 2209, "feet"),
            (2668, 2669, 2668, "hands"),
        ];

        int failures = 0;

        foreach ((uint field4, uint field5, uint expect, string what) in apparel)
        {
            bool routesToWeapons = CategoryOfPrototype(field4) is not null;
            uint resolved = WearableByAccountItem(field5);

            if (resolved == 0 && SlotOf(field5) > 0)
            {
                resolved = field5;
            }

            if (resolved == 0 && SlotOf(field4) > 0)
            {
                resolved = field4;
            }

            bool ok = !routesToWeapons && resolved == expect && SlotOf(resolved) > 0;
            failures += ok ? 0 : 1;

            Console.WriteLine(
                $"[SKIN] self-check apparel click ({field4}, {field5}) -> item {resolved} "
                    + $"slot {SlotOf(resolved)} [{what}] — {(ok ? "OK" : "MISROUTED")}");
        }

        // Weapons: field 4 carries a CATEGORY prototype (10 AR-15, 2229 AK-47, 2 M1911A1 were all
        // captured live), which is the reliable discriminator — the round-15 prediction that
        // field 3 would carry slot TYPE 2 was falsified, the client sends 1 there for weapons too.
        foreach (uint prototype in (uint[])[10, 2229, 2])
        {
            WeaponSkinCategory? category = CategoryOfPrototype(prototype);
            bool ok = category is not null;
            failures += ok ? 0 : 1;

            Console.WriteLine(
                $"[SKIN] self-check weapon click category {prototype} -> "
                    + (category is { } c
                        ? $"slot {c.SlotId} \"{c.StaticViewLocation}\" PARAM1 {c.Param1}, "
                            + $"{_weaponCatalogByCategory[c.PrototypeItemId].Count} tiles — OK"
                        : "NOT A CATEGORY — MISROUTED"));
        }

        // OWNERSHIP, IN BOTH ID SPACES — the 2026-08-15 "every tile is locked" regression.
        //
        // The client's ownership hash is keyed by whatever itemDefinitionId the Flash tile hands
        // the equip gate, and the wardrobe deals in two id spaces at once. Announcing only the
        // wearable ids leaves every ACCOUNT_ITEM_ID unowned, which is silent server-side and
        // renders as a padlock on every tile. Assert both halves for the same proven pairs, so
        // this can only regress loudly.
        var ownedIds = new HashSet<uint>();
        foreach (ZoneAccountItems.OwnedRow row in ZoneAccountItems.OwnedRows())
        {
            ownedIds.Add(row.ItemDefinitionId);
        }

        int unowned = 0;

        foreach ((uint wearable, uint accountItem) in ProvenConversionPairs)
        {
            bool wearableOwned = ownedIds.Contains(wearable);
            bool accountOwned = ownedIds.Contains(accountItem);

            if (!wearableOwned || !accountOwned)
            {
                unowned++;
                Console.WriteLine(
                    $"[SKIN] self-check ownership {wearable}/{accountItem}: wearable "
                        + $"{(wearableOwned ? "owned" : "NOT OWNED")}, ACCOUNT_ITEM_ID "
                        + $"{(accountOwned ? "owned" : "NOT OWNED")} — a tile in the missing id "
                        + "space renders LOCKED");
            }
        }

        Console.WriteLine(
            $"[SKIN] self-check ownership: {ownedIds.Count} ids announced across both id spaces, "
                + $"{ProvenConversionPairs.Length - unowned}/{ProvenConversionPairs.Length} proven pairs owned in BOTH");

        failures += unowned;

        failures += CheckPickSurvivesEverySend();

        failures += CheckGatedPickRowsNameThePrototype();

        TileCensus();

        failures += ReplayClickTest();

        if (failures > 0)
        {
            Console.WriteLine(
                $"[SKIN] SELF-CHECK FAILED on {failures} check(s). The wardrobe will render "
                    + "locked tiles, or accept clicks and silently equip the wrong thing, and "
                    + "produce no error either way. Check that the AcctItemConversions.txt being "
                    + "read is the client's own sheet.");
        }
    }

    /// <summary>
    /// Replays the SIXTEEN REAL CLICKS of the 2026-08-20 19:31 click-test through the live
    /// handler and asserts what each one does.
    ///
    /// <para>
    /// These are not synthesised: every (category, clicked) pair below is copied out of
    /// <c>a retained server log</c>, where the user opened the wardrobe twice,
    /// browsed head / chest / back / legs and then the guns screen, and clicked sixteen tiles.
    /// Thirteen resolved; three logged <i>"the selection is recorded but nothing is attached"</i>
    /// and changed nothing; and all eight weapon clicks emitted a <c>SetCharacterEquipment</c>
    /// byte-identical to the previous one. That session is the specification for this method: the
    /// same sixteen inputs must now produce sixteen visible outcomes, and any that cannot must
    /// say so in one <c>[SKIN] refused</c> line.
    /// </para>
    /// <para>
    /// It doubles as the guard for the new category membership test. Every one of the eight
    /// apparel clicks carried a PROTOTYPE in field 4 (2158, 3250, 2121, 2109) and a skin from that
    /// prototype's PARAM1 family in field 5, which is the evidence the apparel category model
    /// rests on — so if the filing ever drifts, these replays refuse and this fails loudly rather
    /// than the wardrobe going quiet on a real client.
    /// </para>
    /// </summary>
    private static int ReplayClickTest()
    {
        // (category = wire field 4, clicked = wire field 5, the item it must resolve to)
        (uint Category, uint Clicked, uint Expect, bool Weapon)[] captured =
        [
            (2158, 3915, 3895, false), (2158, 3905, 3885, false), (2158, 3667, 2156, false),
            (2158, 3273, 3272, false), (2158, 2485, 2484, false), (3250, 2888, 2889, false),
            (2121, 2783, 2778, false), (2109, 3876, 3875, false),
            (10, 3925, 3513, true), (10, 3699, 10, true), (10, 3597, 3586, true),
            (10, 3476, 3475, true), (10, 2672, 2593, true), (10, 2797, 2788, true),
            (1374, 3752, 3720, true), (1373, 2940, 2906, true),
        ];

        int misrouted = 0;
        int equipped = 0;
        int noMesh = 0;

        foreach ((uint category, uint clicked, uint expect, bool weapon) in captured)
        {
            uint resolved = weapon
                ? WeaponByAccountItem(clicked)
                : WearableByAccountItem(clicked);

            if (resolved != expect)
            {
                misrouted++;
                Console.WriteLine(
                    $"[SKIN] self-check REPLAY ({category}, {clicked}) resolved to {resolved}, "
                        + $"the 19:31 session resolved it to {expect} — MISROUTED");
                continue;
            }

            if (weapon)
            {
                WeaponSkinCategory? owning = CategoryOfPrototype(category);
                bool inFamily = owning is { } c && IsInCategory(resolved, c);
                bool hasMesh = owning is { } c2 && PreviewAttachment(resolved, c2) is not null;

                if (!inFamily || !hasMesh)
                {
                    misrouted++;
                    Console.WriteLine(
                        $"[SKIN] self-check REPLAY weapon ({category}, {clicked}) -> {resolved}: "
                            + $"inCategory={inFamily} hasMesh={hasMesh} — the click would change "
                            + "NOTHING on screen");
                    continue;
                }

                equipped++;
                continue;
            }

            WeaponSkinCategory? apparel = ApparelCategoryOfPrototype(category);

            if (apparel is { } a && _apparelCategoryByItem.GetValueOrDefault(resolved) != a.PrototypeItemId)
            {
                misrouted++;
                Console.WriteLine(
                    $"[SKIN] self-check REPLAY apparel ({category}, {clicked}) -> {resolved} is "
                        + $"filed under category {_apparelCategoryByItem.GetValueOrDefault(resolved)}, "
                        + $"but the client browsed {a.PrototypeItemId} — the new membership test "
                        + "would REFUSE a click the client really sent");
                continue;
            }

            if (BuildApparelAttachment(resolved) is null)
            {
                noMesh++;
            }
            else
            {
                equipped++;
            }
        }

        Console.WriteLine(
            $"[SKIN] self-check REPLAY of the 19:31 click-test: {captured.Length} real clicks, "
                + $"{equipped} change the character, {noMesh} have no mesh in any sheet and are "
                + $"refused with a reason, {misrouted} MISROUTED"
                + (misrouted == 0 ? " — OK" : " — BROKEN"));

        return misrouted;
    }

    /// <summary>
    /// EVERY tile the wardrobe announces, classified by whether a click on it can change
    /// anything — the round-22 deliverable, printed at boot so a click-test has the list before
    /// it starts rather than after.
    ///
    /// <para>
    /// "Can a click change anything" is not the same question as "did the packet parse". A tile
    /// dies at one of five places, and only the last of them ever produced a log line before:
    /// no CATEGORY prototype (the client's own strip has nowhere to put it), no
    /// AcctItemConversions row (the announce skips it, so no tile is drawn), not owned in either
    /// id space (renders padlocked), no mesh anywhere (equips a nothing), or refused server-side.
    /// </para>
    /// </summary>
    private static void TileCensus()
    {
        Build();

        var apparelNoMesh = new List<uint>();
        int apparelInherited = 0;

        foreach ((uint itemId, uint prototype) in _apparelCategoryByItem)
        {
            if (AccountItemIdOf(itemId) == 0)
            {
                continue;   // not announced as a tile at all — counted separately below
            }

            // ROUND 23: counted through the SAME ladder the wire uses (sheets, then the
            // appearance table MODEL_ID), so the census can never describe a resolution the
            // client is not given. Before this round it counted the sheets only, and reported
            // "92 wear their category mesh / 45 have no mesh anywhere" while the appearance
            // table had a mesh for most of them.
            if (MeshOf(itemId, "census", log: false).Length > 0)
            {
                continue;
            }

            if (InheritCategoryModel && MeshOf(prototype, "census", log: false).Length > 0)
            {
                apparelInherited++;
                continue;
            }

            apparelNoMesh.Add(itemId);
        }

        var weaponNoMesh = new List<uint>();
        int weaponInherited = 0;

        foreach (WeaponSkinCategory category in _weaponCategories)
        {
            foreach (uint itemId in _weaponCatalogByCategory[category.PrototypeItemId])
            {
                if (WeaponAccountItemIdOf(itemId) == 0)
                {
                    continue;
                }

                if (MeshOf(itemId, "census", log: false).Length > 0)
                {
                    continue;
                }

                if (MeshOf(category.PrototypeItemId, "census", log: false).Length > 0)
                {
                    weaponInherited++;
                    continue;
                }

                weaponNoMesh.Add(itemId);
            }
        }

        // ROUND 23 - how much of the wardrobe the appearance table is carrying, and which ids.
        var fromAppearance = new List<uint>();
        var downgraded = new List<uint>();

        foreach (uint itemId in _grantItemIds)
        {
            string sheet = GameData.ModelNameOf(itemId);
            string resolved = MeshOf(itemId, "census", log: false);

            if (resolved.Length == 0)
            {
                continue;
            }

            if (sheet.Length == 0)
            {
                fromAppearance.Add(itemId);
            }
            else if (sheet != resolved)
            {
                downgraded.Add(itemId);
            }
        }

        Console.WriteLine(
            $"[SKIN] appearance-table meshes: {fromAppearance.Count} granted id(s) wear the mesh "
                + "their ITEM_APPEARANCE_DEFINITIONS MODEL_ID names because BOTH item sheets "
                + "leave MODEL_NAME empty (round 22 dressed these in their category prototype's "
                + "mesh, or in nothing) — e.g. "
                + string.Join(
                    ", ",
                    fromAppearance
                        .Take(6)
                        .Select(id => $"{id}={MeshOf(id, "census", log: false)}"))
                + (downgraded.Count > 0
                    ? $"; and {downgraded.Count} NoTint downgrade(s): "
                        + string.Join(
                            ", ",
                            downgraded.Select(
                                id => $"{id} {GameData.ModelNameOf(id)} -> "
                                    + MeshOf(id, "census", log: false)))
                    : "; no NoTint downgrades")
                + $" (switches ZoneWardrobe.AppearanceTableMeshes / NoTintDowngrade)");

        var grantedNoTile = _grantItemIds.Where(id => AccountItemIdOf(id) == 0).ToList();

        Console.WriteLine(
            "[SKIN] tile census — every announced tile, and every id that can NEVER become one:");
        Console.WriteLine(
            $"[SKIN]   apparel: {_apparelCategoryByItem.Count} tiles across "
                + $"{_apparelCategories.Count} categories; {apparelInherited} wear their "
                + "category's mesh because they carry none of their own"
                + (apparelNoMesh.Count > 0
                    ? $"; {apparelNoMesh.Count} have NO mesh anywhere and equip nothing visible: "
                        + string.Join(",", apparelNoMesh.Take(24))
                        + (apparelNoMesh.Count > 24 ? ",…" : string.Empty)
                    : "; every tile has a mesh"));
        Console.WriteLine(
            $"[SKIN]   weapons: {_weaponCategoryByItem.Count} tiles across "
                + $"{_weaponCategories.Count} categories; {weaponInherited} wear their "
                + "category's mesh"
                + (weaponNoMesh.Count > 0
                    ? $"; {weaponNoMesh.Count} have NO mesh anywhere: "
                        + string.Join(",", weaponNoMesh.Take(24))
                    : "; every tile has a mesh"));
        Console.WriteLine(
            $"[SKIN]   granted with NO AcctItemConversions row, so no tile is ever drawn for them "
                + $"({grantedNoTile.Count}): {string.Join(",", grantedNoTile)} — these are "
                + "CATEGORY PROTOTYPES, not skins; the client's strip shows them as the category "
                + "heading and there is nothing to fix.");
        Console.WriteLine(
            $"[SKIN]   apparel with a conversion row but NO category ({_apparelNoCategory.Count})"
                + (_apparelNoCategory.Count > 0
                    ? $": {string.Join(",", _apparelNoCategory)} — its PARAM1 matches no "
                        + "SkinItemSlotItem prototype in its slot, so the client's own category "
                        + "strip has nowhere to draw it. Not fixable server-side."
                    : "."));
        if (WeaponPreviewInHand)
        {
            // ASSET EXISTENCE, the round-15 lesson (item 2206 in a fresh slot = the
            // WaitForWorldReadyFailed1 hang): every mesh named here was checked against the
            // client's own pack index research/pack1-index.txt before this was turned on.
            // All 11 category meshes are present, and so are all 491 apparel meshes the wardrobe
            // can equip (399 own + 92 inherited) — 0 misses.
            Console.WriteLine(
                "[SKIN]   weapon preview meshes (equipment slot 7, verified present in the "
                    + "client's pack index): "
                    + string.Join(
                        " ",
                        _weaponCategories.Select(
                            c => $"{c.PrototypeItemId}={GameData.ModelNameOf(c.PrototypeItemId)}")));
        }

        Console.WriteLine(
            "[SKIN]   weapon-class conversion rewards with NO SkinItemSlotItem family "
                + "(1442,2961-2965): ITEM_CLASS 25037 (thrown), PARAM1 1394/1436. The 2017 sheet "
                + "has categories for slots 11 (guns) and 12 (melee) only — there is no thrown "
                + "slot, so retail cannot show them either. Granted, never drawn, correct.");
    }

    /// <summary>
    /// Replays a REAL captured click on a scratch session and proves the pick reaches all three
    /// places it has to — the equipment packet, the equipment packet's shader group, and the
    /// 0xad22 WORN row.
    ///
    /// <para>
    /// This is the guard for the 2026-08-15 persistence defects, and it exists because both of
    /// them were invisible server-side. The picks were resolving perfectly and being logged
    /// (nine <c>[SKIN] slot N -&gt; item X</c> lines), the equipment packet built from them was
    /// correct, and yet the character reverted: once because the TRANSFER burst dressed from the
    /// fixed outfit table instead of the session, and once because the 0xad22 worn rows the
    /// client composites from at window-close still named the pre-click defaults. Neither
    /// produced a warning. Both are now assertions that run before a client can connect.
    /// </para>
    /// <para>
    /// Click 2485 -&gt; item 2484 "Toxic Boonie Hat" is used because it is one of the nine real
    /// captures in the 18:45 log AND its shader group is unambiguous — group 44, a green so
    /// distinctive the reference names it as one of the two items worth judging tint by.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 37.</b> The two saved picks of the 21:39 session — back 2777, body armour 2477 —
    /// on a session whose body does NOT carry them (the lobby, where the gate holds both back).
    /// The <c>ad 22</c> worn rows and the <c>ad 23</c> announce must omit both categories; a
    /// prototype is not a harmless "none" row on this client. The moment the outfit DOES carry
    /// the pick (a looted 2121 re-tinted by the transfer, appearance 2777), the back row must
    /// appear and name the pick. Decoded off the packets this server would actually send. See
    /// <see cref="GearScreenShowsWornItems"/>.
    /// </summary>
    private static int CheckGatedPickRowsNameThePrototype()
    {
        const uint BackSlot = 3, BackCategory = 2121, BackPick = 2777;
        const uint ArmourSlot = 10, ArmourCategory = 2271, ArmourPick = 2477;

        if (_apparelCategoryByItem.GetValueOrDefault(BackPick) != BackCategory
            || _apparelCategoryByItem.GetValueOrDefault(ArmourPick) != ArmourCategory)
        {
            Console.WriteLine(
                "[SKIN] self-check gear rows SKIPPED: 2777 / 2477 are not filed under categories "
                    + "2121 / 2271 in this catalogue");
            return 0;
        }

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new Login.PlayerCharacter());

        // The login restore path: the picks are RECORDED and the body has no slot 10 / 100.
        session.ApparelSkins[BackSlot] = BackPick;
        session.ApparelSkins[ArmourSlot] = ArmourPick;
        session.Outfit.RemoveAll(a => a.Slot == 10 || a.Slot == 100);

        int failures = 0;

        void Check(string what, bool ok, string detail)
        {
            Console.WriteLine($"  {(ok ? "✓" : "✗")} {what} — {detail}");
            if (!ok)
            {
                failures++;
            }
        }

        Console.WriteLine(
            "[SKIN] self-check gear rows: saved picks 2777 / 2477 on a body that does not wear "
                + "them must produce no manager rows for those empty slots");

        (uint backRow, uint armourRow) = WornRowsOf(SetSkinItemManager(session), BackCategory, ArmourCategory);

        Check(
            "ad 22 omits the empty back category",
            backRow == 0,
            $"key 2121 -> item {backRow} (zero means absent)");
        Check(
            "ad 22 omits the empty body-armour category",
            armourRow == 0,
            $"key 2271 -> item {armourRow} (zero means absent)");

        (uint backAccount, uint armourAccount) = AnnounceRowsOf(WornSkinItems(session), BackCategory, ArmourCategory);

        Check(
            "ad 23 omits the empty back category",
            backAccount == 0,
            $"category 2121 -> account item {backAccount} (zero means absent)");
        Check(
            "ad 23 omits the empty body-armour category",
            armourAccount == 0,
            $"category 2271 -> account item {armourAccount} (zero means absent)");

        // The transfer: a looted 2121 wearing the pick's appearance (ZoneSkinGating.Reskin).
        session.Outfit.Add(
            new EquipmentAttachment(10, BackCategory, BackPick, "Survivor<gender>_Back_Backpack_Military.adr"));

        (uint backWorn, uint armourStill) = WornRowsOf(SetSkinItemManager(session), BackCategory, ArmourCategory);

        Check(
            "once the body carries the pick (looted pack re-tinted by the transfer) the back row names it",
            backWorn == BackPick,
            $"key 2121 -> item {backWorn}");
        Check(
            "and the armour row, still not on the body, remains absent",
            armourStill == 0,
            $"key 2271 -> item {armourStill}");

        // A live session with no pick also omits empty categories. The null-session offline dump
        // remains the only complete catalogue-shaped form.
        var bare = new ZoneSession(soe, new Login.PlayerCharacter());
        bare.Outfit.RemoveAll(a => a.Slot == 10 || a.Slot == 100);
        (uint bareBack, uint bareArmour) = WornRowsOf(SetSkinItemManager(bare), BackCategory, ArmourCategory);

        Check(
            "a live session with no pick also omits both empty categories",
            bareBack == 0 && bareArmour == 0,
            $"key 2121 -> {bareBack}, key 2271 -> {bareArmour}");

        Console.WriteLine(
            failures == 0
                ? "[SKIN] self-check gear rows: 7/7 OK"
                : $"[SKIN] self-check gear rows: {failures} FAILED");

        return failures;
    }

    /// <summary>The item ids of the two worn rows keyed <paramref name="keyA"/> / <paramref name="keyB"/>
    /// in a 0xad22, decoded with the same 21-byte walk as <see cref="CheckPickSurvivesEverySend"/>.</summary>
    private static (uint A, uint B) WornRowsOf(byte[] manager, uint keyA, uint keyB)
    {
        uint a = 0, b = 0;
        int offset = 2 + 4 + 4 + 4;
        uint count = BitConverter.ToUInt32(manager, offset);
        offset += 4;

        for (uint i = 0; i < count && offset + 21 <= manager.Length; i++)
        {
            uint key = BitConverter.ToUInt32(manager, offset);
            uint itemId = BitConverter.ToUInt32(manager, offset + 4);

            if (key == keyA)
            {
                a = itemId;
            }
            else if (key == keyB)
            {
                b = itemId;
            }

            offset += 21;
        }

        return (a, b);
    }

    /// <summary>The account item carried by the 0xad23 rows keyed <paramref name="keyA"/> /
    /// <paramref name="keyB"/>: <c>{u32 1, u32 category, u64 guid, u32 accountItem, u8}</c>.</summary>
    private static (uint A, uint B) AnnounceRowsOf(List<byte[]> rows, uint keyA, uint keyB)
    {
        uint a = 0, b = 0;

        foreach (byte[] row in rows)
        {
            if (row.Length < 23 || row[0] != 0xad || row[1] != 0x23)
            {
                continue;
            }

            uint key = BitConverter.ToUInt32(row, 6);
            uint account = BitConverter.ToUInt32(row, 18);

            if (key == keyA)
            {
                a = account;
            }
            else if (key == keyB)
            {
                b = account;
            }
        }

        return (a, b);
    }

    private static int CheckPickSurvivesEverySend()
    {
        const uint ClickedAccountItem = 2485;
        const uint ExpectedItem = 2484;
        const uint HeadSlot = 1;

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(soe, new Login.PlayerCharacter());

        // The click, through the real inbound path — category and clicked id exactly as captured.
        _ = HandleApparelClick(session, 0x31, 2158, ClickedAccountItem, unset: false);

        bool pickRecorded = session.ApparelSkins.GetValueOrDefault(HeadSlot) == ExpectedItem;

        // (1) the OUTFIT the equipment packet is built from.
        EquipmentAttachment worn = session.Outfit.FirstOrDefault(a => a.Slot == HeadSlot);
        bool inOutfit = worn.AppearanceItemId == ExpectedItem;

        // (2) its TINT — an empty group here is the grey-skin signature (law 7).
        bool tinted = ZoneDynamicAppearance.ShaderGroupsByItem.TryGetValue(
            ExpectedItem, out uint[]? rows) && rows.Length > 0;

        // (3) the 0xad22 WORN row, decoded back off the packet this server would actually send.
        //     Element layout: u32 key, u32 itemDefinitionId, u64 guid, u32 accountItemId, u8
        //     flags — the same walk the announce was verified with. The KEY is the head
        //     CATEGORY's prototype under CategoryKeyedSkinRows and the head SLOT id without it
        //     (FUN_1416a4a50's inner key is mgr+0x18c, a prototype); both spellings are accepted
        //     here so the assertion tests the PICK, not the switch.
        uint headKey = CategoryKeyedSkinRows && _apparelCategories.Count > 0
            ? _apparelCategoryByItem.GetValueOrDefault(ExpectedItem, HeadSlot)
            : HeadSlot;

        byte[] manager = SetSkinItemManager(session);
        bool inWornRows = false;
        int offset = 2 + 4 + 4 + 4;                       // opcode, 2 dwords, empty string length
        uint wornCount = BitConverter.ToUInt32(manager, offset);
        offset += 4;

        for (uint i = 0; i < wornCount && offset + 21 <= manager.Length; i++)
        {
            uint key = BitConverter.ToUInt32(manager, offset);
            uint itemId = BitConverter.ToUInt32(manager, offset + 4);

            if (key == headKey && itemId == ExpectedItem)
            {
                inWornRows = true;
            }

            offset += 21;
        }

        // (4) ROUND 22: the same pick has to reach the 0xad23 the reference announces it with —
        //     the only route the capture uses at all.
        //
        //     ROUND 35: it reaches it as the ROW'S SECOND field. `ad 23` is
        //     {u32 1, u32 categoryPrototype, u64 char, u32 accountItem, u8 1} and the announce
        //     writes the CATEGORY on the left and the PICK's account item on the right
        //     (SkinItemRowIsCategoryKeyed — the reference's (3250 -> 2088), (2209 -> 3697), (10 -> 3699)).
        //     This assertion used to read the pick out of the LEFT field, which only ever held
        //     it because the two fields were being written from the same variable. Both spellings
        //     are accepted so the assertion tests the PICK, not the switch.
        uint expectedAccountItem = WireAccountItemId(ExpectedItem);

        bool inSkinItems = WornSkinItems(session).Any(
            packet => packet.Length >= 23
                && (BitConverter.ToUInt32(packet, 6) == ExpectedItem
                    || (expectedAccountItem != 0
                        && BitConverter.ToUInt32(packet, 18) == expectedAccountItem)));

        bool ok = pickRecorded && inOutfit && tinted && inWornRows && inSkinItems;

        Console.WriteLine(
            $"[SKIN] self-check pick 2485 -> {ExpectedItem}: recorded={pickRecorded} "
                + $"in-outfit={inOutfit} tinted={tinted} "
                + $"({(rows is null ? "-" : string.Join(",", rows))}) "
                + $"in-0xad22-worn-rows={inWornRows} in-0xad23={inSkinItems} — "
                + (ok ? "OK" : "A PICK IS BEING DROPPED"));

        return ok ? 0 : 1;
    }

    private static bool IsCuratedPrototype(uint itemDefinitionId)
    {
        foreach ((uint _, uint[] prototypes) in CuratedSlots)
        {
            if (Array.IndexOf(prototypes, itemDefinitionId) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The character's RIGHT-HAND (active weapon) rendering slot — the one
    /// <c>ZoneCharacterEquipment</c>'s login outfit already fills with item 68
    /// <c>Weapon_M16A4.adr</c>. It is an ATTACHMENT slot in the 0x95 packet, not a loadout slot
    /// and not a container: nothing here creates an item or touches <c>ZoneLoadout</c>.
    /// </summary>
    private const uint SlotRightHand = 7;

    /// <summary>
    /// The held-weapon attachment for a picked weapon skin, or null when neither the skin nor its
    /// category has a mesh. 57 of the 60 weapon tiles carry an empty MODEL_NAME in the client's
    /// own 2017 sheet, so the category-prototype fallback is the normal path here, not the
    /// exception.
    /// </summary>
    private static EquipmentAttachment? PreviewAttachment(
        uint itemDefinitionId, WeaponSkinCategory category)
    {
        // ROUND 23 — the same three-source ladder the apparel side uses. 57 of the 60 weapon
        // tiles carry no MODEL_NAME, and the appearance table answers for most of them: item 10
        // -> rows 181/182 -> model 9591 `Weapon_M16A4_3P.adr`, item 2229 -> rows 97/98 -> 9534
        // `Weapon_AK47_3P.adr`. Falling back to the CATEGORY's mesh was how every skin in a
        // category ended up as the same gun.
        string model = MeshOf(itemDefinitionId, "weapon skin");

        if (model.Length == 0)
        {
            model = MeshOf(category.PrototypeItemId, "weapon category");
        }

        if (model.Length == 0)
        {
            return null;
        }

        // ROUND 22 — was `model.Replace("<gender>", "Male")`. The token now survives into
        // session.Outfit and is spent by ZoneCharacterEquipment.WriteAttachment against the
        // gender derived from THIS character's actor model, so a female player's weapon preview
        // is held by female hands.
        return new EquipmentAttachment(
            SlotRightHand, itemDefinitionId, itemDefinitionId, model,
            GameData.TextureAliasOf(itemDefinitionId));
    }

    // =============================================================================================
    // ROUND 23 - MESH RESOLUTION. One ladder, used by apparel and weapons alike.
    // =============================================================================================

    /// <summary>
    /// ROUND 23 off-switch. <c>false</c> = the round-22 ladder exactly (2017 client sheet, then
    /// 2016 server sheet, then the category prototype mesh), with no appearance-table route and
    /// no NoTint downgrade.
    /// </summary>
    private const bool AppearanceTableMeshes = true;

    /// <summary>
    /// ROUND 23 off-switch for the ONE case where the appearance table is allowed to OVERRULE a
    /// sheet that has an answer. <c>false</c> = the sheet always wins, i.e. the legs stay grey.
    /// See <see cref="MeshOf"/>.
    /// </summary>
    private const bool NoTintDowngrade = true;

    /// <summary>Comparison key for two .adr names: gender spelling and case removed.</summary>
    private static string MeshKey(string modelName) =>
        modelName
            .Trim()
            .ToLowerInvariant()
            .Replace("<gender>", string.Empty, StringComparison.Ordinal)
            .Replace("survivorfemale", "survivor", StringComparison.Ordinal)
            .Replace("survivormale", "survivor", StringComparison.Ordinal);

    /// <summary>
    /// <b>THE MESH LADDER (round 23).</b> Item sheets first, appearance table second, and one
    /// named exception where the appearance table overrules a sheet.
    ///
    /// <para>
    /// <b>1. The sheets</b> (<see cref="GameData.ModelNameOf"/>: the client own 2017
    /// ClientItemDefinitions row when it is non-empty, else the 2016 server definition). This is
    /// the reference own order and the capture agrees with it: the reference implementation's dresses item 2109 in
    /// <c>Legs_Pants_Leggings</c>, the 2016 sheet answer, even though the appearance table
    /// MODEL_ID for 2109 is <c>Legs_Pants_StraightLeg</c>. 304 of the 387 apparel items where
    /// both sources speak already agree; of the 83 that do not, only the three below have any
    /// evidence for changing, so the other 80 are deliberately left on the sheet answer.
    /// </para>
    ///
    /// <para>
    /// <b>2. THE NoTint DOWNGRADE - this is the grey legs, and it is the whole of symptom 1.</b>
    /// The user saved legs pick is item 2364. Its 2017 sheet row says
    /// <c>Survivor&lt;gender&gt;_Legs_Pants_LeggingsNoTint.adr</c> + TEXTURE_ALIAS
    /// <c>Leggings_Plain</c>; its appearance rows (2676/2677, shader group 1575) say MODEL_ID
    /// 9630/9631 = <c>Legs_Pants_Leggings.adr</c> - the same mesh family, the TINTABLE half of the
    /// pair. Three independent facts say the appearance row is right for this item:
    /// </para>
    /// <list type="number">
    /// <item><b>A tint group on a NoTint mesh is a contradiction.</b> The row carries a real
    ///   SHADER_PARAMETER_GROUP_ID (1575). Only the tintable half of the pair can composite one;
    ///   a <c>*NoTint</c> mesh takes its colour from a baked texture and ignores the group. We
    ///   were sending the group AND the un-tintable mesh, so nothing coloured it.</item>
    /// <item><b>The baked texture the NoTint mesh would need DOES NOT EXIST for a male
    ///   character.</b> All 256 <c>Assets_*.pack</c> (55,837 files,
    ///   <c>research/pack1-index.txt</c>) contain exactly three Plain/Muscle/Xray leggings
    ///   textures and every one is FEMALE:
    ///   <c>SurvivorFemale_Legs_Pants_Leggings_{Plain,Muscle,Xray}_C.dds</c>. There is no
    ///   <c>SurvivorMale_Legs_Pants_*_C.dds</c> in the entire client. So on the male body the
    ///   alias resolves to nothing and the mesh composites its untextured base - which is the
    ///   "uniform light-grey leggings shape with no texture detail at all" in frames f_0032 /
    ///   f_0038 / f_0117.</item>
    /// <item><b>It also explains the muscle frames.</b> The only anatomy/musculature texture in
    ///   the whole asset set is <c>SurvivorFemale_Legs_Pants_Leggings_Muscle_C.dds</c> - a
    ///   sibling variant of the very alias family we asked for, on the very mesh family we
    ///   attached. That is why the raw muscle appeared on the LEGS and nowhere else
    ///   (f_0026/f_0029, 21:16:28-34) before settling to grey.</item>
    /// </list>
    /// <para>
    /// So: when the sheet mesh is the <c>NoTint</c> spelling of the mesh the appearance row
    /// names, and the item HAS a shader group, the appearance row wins. That predicate matches
    /// exactly three ids in the whole catalogue - 2364, 2365, 2366 - and nothing else, which is
    /// why it is a rule and not a list.
    /// </para>
    ///
    /// <para>
    /// <b>3. The appearance table</b>, for the 131 apparel ids (and most of the 60 weapon tiles)
    /// with no MODEL_NAME anywhere. See <see cref="ZoneDynamicAppearance.MeshFor"/>.
    /// </para>
    /// <para>
    /// Only after all three fail does <see cref="BuildApparelAttachment"/> reach for the CATEGORY
    /// PROTOTYPE mesh, and it now says out loud that it is guessing.
    /// </para>
    /// </summary>
    internal static string MeshOf(uint itemDefinitionId, string what, bool log = true)
    {
        string sheet = GameData.ModelNameOf(itemDefinitionId);

#pragma warning disable CS0162 // const off-switches
        if (!AppearanceTableMeshes)
        {
            return sheet;
        }
#pragma warning restore CS0162

        string appearance = ZoneDynamicAppearance.MeshFor(itemDefinitionId);

        if (sheet.Length > 0)
        {
            if (NoTintDowngrade
                && appearance.Length > 0
                && MeshKey(sheet) != MeshKey(appearance)
                && MeshKey(sheet).Replace("notint", string.Empty, StringComparison.Ordinal)
                    == MeshKey(appearance)
                && ZoneDynamicAppearance.ShaderGroupsByItem.ContainsKey(itemDefinitionId))
            {
                if (log && NoTintDowngrades.Add(itemDefinitionId))
                {
                    Console.WriteLine(
                        $"[SKIN] {what} {itemDefinitionId} ({GameData.NameOf(itemDefinitionId)}): "
                            + $"the item sheet names the UN-TINTABLE mesh {sheet} while the item "
                            + "carries shader group ["
                            + string.Join(
                                ",", ZoneDynamicAppearance.ShaderGroupsByItem[itemDefinitionId])
                            + $"] - wearing the tintable half of the pair, {appearance}, which is "
                            + "what its ITEM_APPEARANCE_DEFINITIONS MODEL_ID names. A tint group "
                            + "on a NoTint mesh renders untextured grey.");
                }

                return appearance;
            }

            return sheet;
        }

        // ROUND 33 — THIS ROUTE STAYS, and the ADMIN capture is why. Item 3711 "Green Zeds" has
        // an empty MODEL_NAME in BOTH item sheets, and the reference implementation's 683-byte 0x9501 dresses
        // equipment slot 5 with `SurvivorFemale_Feet_Jeds.adr` — the mesh its
        // ITEM_APPEARANCE_DEFINITIONS MODEL_ID names and nothing else can supply. That packet is
        // reproduced BYTE FOR BYTE by --selftest-render, so the route is capture-proven, not
        // inferred. (An earlier r33 draft removed it on the strength of the 780-byte packet's
        // slot-3 model "" — see the report's open questions for why that single parsed field does
        // not outrank a whole packet that rebuilds exactly.)
        if (appearance.Length > 0 && log && AppearanceMeshItems.Add(itemDefinitionId))
        {
            Console.WriteLine(
                $"[SKIN] {what} {itemDefinitionId} ({GameData.NameOf(itemDefinitionId)}) has no "
                    + "MODEL_NAME in either item sheet - its ITEM_APPEARANCE_DEFINITIONS row "
                    + $"names {appearance}");
        }

        return appearance;
    }

    /// <summary>Once-per-id gates for the two mesh-route log lines.</summary>
    private static readonly HashSet<uint> NoTintDowngrades = [];

    private static readonly HashSet<uint> AppearanceMeshItems = [];

    /// <summary>
    /// The equipment attachment for an apparel skin, or null when it has no mesh in either sheet.
    ///
    /// <para>
    /// Model-less picks are a REAL part of this catalogue, not an error path: the reference counts
    /// 107 granted ids with an empty MODEL_NAME. They are selectable and render nothing, and no
    /// model is invented for them — a made-up mesh is worse than a missing one, because it renders
    /// something wrong and confidently.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>ROUND 27 - THE 21:21 CLICK REPLAY, and it is the proof for the menu flicker fix.</b>
    ///
    /// <para>
    /// The user's 21:21 session made seven wardrobe clicks, all on the head category (2158), all
    /// accepted, all changing the character (server log L1651-L1752). The client answered with
    /// <b>ten</b> <c>ProxiedCharacterAttachmentGroup has no entries!</c> and ten
    /// <c>Invalid Attachment Group load</c>, every one naming
    /// <c>guid: 8142508126285856770</c> = <c>0x7100000000000002</c> - the player's OWN character -
    /// and every one immediately behind a full <c>0x9501</c>. The client logs one such pair each
    /// time it is asked to drop and rebuild the whole attachment group, which is what a full
    /// <c>Equipment.SetCharacterEquipment</c> asks for; a per-slot <c>0x9502</c> touches one
    /// attachment and produces none.
    /// </para>
    /// <para>
    /// So the fix has a falsifiable prediction: replay those exact seven clicks through the real
    /// burst builder and <b>count the full <c>0x9501</c> addressed to the player's own character</b>.
    /// Round 26 produced seven. This must produce ZERO - and therefore zero teardowns, and
    /// therefore zero <c>has no entries</c>. The mannequin's own <c>0x9501</c> is deliberately not
    /// counted: it names the GHOST's character id, which is a different actor and is not what the
    /// client complained about.
    /// </para>
    /// </summary>
    internal static (int Clicks, int Full, int PerSlot, int Unset, List<string> Detail)
        MenuClickReplay(ZoneSession session)
    {
        Build();

        // The seven clicks, read out of the 21:21 server log: `[SKIN] inbound 0xad31 ... clicked=`
        // and the `[SKIN] slot 1 -> item` line it resolved to, in order.
        (uint Clicked, uint Item, string What)[] clicks =
        [
            (1856, 2158, "Blue Z Trucker Cap"),
            (3915, 3895, "InfantryEquipment / BackwardsBaseballCap"),
            (3905, 3885, "InfantryEquipment / Beanie"),
            (3667, 2156, "Tan Cap"),
            (3666, 2155, "Red Cap"),
            (2743, 2804, "Military Scrubs Cap"),
            (2756, 2552, "Red Scrubs Cap"),
        ];

        int full = 0;
        int perSlot = 0;
        int unset = 0;
        var detail = new List<string>();

        System.IO.TextWriter console = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            foreach ((uint clicked, uint item, string what) in clicks)
            {
                if (BuildApparelAttachment(item) is not { } attachment)
                {
                    detail.Add($"click {clicked} -> {item} ({what}): NO MESH, refused");
                    continue;
                }

                ApplyToOutfit(session, attachment);

                List<byte[]> burst =
                    ZoneCharacterEquipment.SlotChanged(session, attachment, "21:21 replay");

                int thisFull = burst.Count(p => p.Length > 1 && p[0] == 0x95 && p[1] == 0x01);
                int thisSlot = burst.Count(p => p.Length > 1 && p[0] == 0x95 && p[1] == 0x02);
                int thisUnset = burst.Count(p => p.Length > 1 && p[0] == 0x95 && p[1] == 0x03);

                full += thisFull;
                perSlot += thisSlot;
                unset += thisUnset;

                detail.Add(
                    $"click {clicked} -> {item} ({what}) slot {attachment.Slot}: "
                        + $"{thisSlot}x 0x9502, {thisUnset}x 0x9503, {thisFull}x 0x9501");
            }
        }
        finally
        {
            Console.SetOut(console);
        }

        return (clicks.Length, full, perSlot, unset, detail);
    }

    private static EquipmentAttachment? BuildApparelAttachment(uint itemDefinitionId)
    {
        uint slot = GameData.PassiveEquipSlotOf(itemDefinitionId);
        if (slot == 0)
        {
            Console.WriteLine(
                $"[SKIN] item {itemDefinitionId} has no PASSIVE_EQUIP_SLOT_ID in either sheet — "
                    + "cannot dress it");
            return null;
        }

        string model = MeshOf(itemDefinitionId, "apparel skin");

        if (model.Length == 0 && InheritCategoryModel
            && ApparelCategoryOfItem(itemDefinitionId) is { } category)
        {
            // Same PARAM1 family = same mesh, different shader group. That is what a skin IS, and
            // the catalogue proves it: 2778 "Crown Military Backpack" carries no MODEL_NAME of its
            // own and resolves, through the 2016 sheet, to precisely its category prototype 2121's
            // Survivor<gender>_Back_Backpack_Military.adr. The appearance id below stays the
            // SKIN's, so the colour is still the skin's.
            model = MeshOf(category.PrototypeItemId, "apparel category");

            if (model.Length > 0)
            {
                Console.WriteLine(
                    $"[SKIN] item {itemDefinitionId} ({GameData.NameOf(itemDefinitionId)}) has no "
                        + $"mesh of its own in EITHER item sheet AND no "
                        + $"ITEM_APPEARANCE_DEFINITIONS row with a MODEL_ID — wearing its "
                        + $"category {category.PrototypeItemId}'s mesh {model} (this is a "
                        + "GUESS: every tile in the category will look the same)");
            }
        }

        if (model.Length == 0)
        {
            return null;
        }

        // ROUND 22 — was `model.Replace("<gender>", "Male")` under the note "this server's
        // character is actor model 9240 / gender 1". It is not, once a player creates a female
        // character. The token now survives into session.Outfit and is spent per character by
        // ZoneCharacterEquipment.WriteAttachment.
        return new EquipmentAttachment(
            slot, itemDefinitionId, itemDefinitionId, model,
            GameData.TextureAliasOf(itemDefinitionId));
    }

    /// <summary>
    /// Puts an attachment into the session's outfit, replacing whatever held that equipment slot.
    ///
    /// <para>
    /// EQUIPMENT LAYER ONLY (law 1). This writes a list that exists solely to be serialised into
    /// SetCharacterEquipment packets. It is not a loadout, not a container, and nothing derived
    /// from it is persisted or broadcast — which is precisely the distinction that keeps cosmetics
    /// out of the equip path that has corrupted menu characters before.
    /// </para>
    /// </summary>
    private static void ApplyToOutfit(ZoneSession session, EquipmentAttachment attachment)
    {
        // ROUND 29 - THE PICKUP GATE, AND IT DOES NOT ASK WHERE THE CHARACTER IS.
        //
        // The user's ruling: "helmets shouldn't be coming into the pre-game lobby - they should be
        // picked up in the world and then the skin transfers onto it". The datasheet says the same
        // thing in SELECT_PREVIEW_ONLY and the reference implementation's lobby 0x9501 shows the same thing on the
        // wire (a helmet SELECTED in the reference's 0xad23, no slot 1 on the reference's body, in all 11 sessions). So a
        // preview-only pick is recorded and never worn - menu, lobby and world alike - and is put
        // on the body only by ZoneSkinGating.Reskin, when the base item is looted.
        //
        // The wardrobe WINDOW still previews it: ClickBurst's per-click 0x9502 is untouched, and
        // the close re-dress rebuilds from this list, so the preview lives exactly as long as the
        // window does. Off-switch: ZoneSkinGating.PreviewOnlySkinsGated.
#pragma warning disable CS0162 // const off-switch
        if (ZoneSkinGating.PreviewOnlySkinsGated
            && ZoneSkinGating.IsGatedPick(session, attachment, out string gateReason))
        {
            ZoneSkinGating.CountGated();
            Console.WriteLine(
                $"[SKINGATE] {session.Remote}    pick {attachment.ItemDefinitionId} "
                    + $"\"{attachment.ModelName}\" RECORDED but NOT worn (equipment slot "
                    + $"{attachment.Slot}) - {gateReason}. It goes on the body when the base item "
                    + "is looted.");
            return;
        }
#pragma warning restore CS0162

        // ROUND 27 (declared, one condition). In the MENU every pick is worn, so the wardrobe
        // preview still shows the backpack and the armour skin the player is buying. Once the
        // character is in the world those two equipment slots are LOOT (ZoneLoadout's
        // LootOnlyEquipmentSlots) and a pick is only a skin waiting for the pack or plate that
        // wears it - so it is recorded by the caller and simply not put on the body.
        if (session.WorldReleased && ZoneLoadout.IsLootOnlyEquipmentSlot(attachment.Slot))
        {
            Console.WriteLine(
                $"[KIT] {session.Remote}    wardrobe pick {attachment.ItemDefinitionId} "
                    + $"\"{attachment.ModelName}\" RECORDED but not worn - equipment slot "
                    + $"{attachment.Slot} is loot-only in the world (retail starter kit)");
            return;
        }

        int at = session.Outfit.FindIndex(a => a.Slot == attachment.Slot);

        if (at >= 0)
        {
            session.Outfit[at] = attachment;
        }
        else
        {
            session.Outfit.Add(attachment);
        }
    }

    /// <summary>
    /// ROUND-21 ACCOUNTS HOOK. Replays a stored set of picks onto a fresh session without emitting
    /// a single packet, so the login burst that follows dresses the character in what the player
    /// last chose rather than in the default outfit. Returns the number of apparel picks that
    /// actually landed.
    ///
    /// <para>
    /// This is deliberately NOT <see cref="HandleClick"/>: a click answers with a burst
    /// (SetSkinItem + a re-dress) that would be a second SetCharacterEquipment in the login
    /// sequence, and wave law 3 allows exactly one, sent last. Restoring the maps and the outfit
    /// list means the ONE SetCharacterEquipment the login burst already sends carries the right
    /// models.
    /// </para>
    ///
    /// <para>
    /// Ownership is re-checked per pick, same as a live click: the store is a file on disk and a
    /// hand-edited file must not be able to hand somebody an item the catalogue never granted.
    /// </para>
    /// </summary>
    public static int RestorePicks(
        ZoneSession session,
        IReadOnlyDictionary<uint, uint> apparel,
        IReadOnlyDictionary<uint, uint> weapons,
        IReadOnlyDictionary<uint, uint>? categories = null)
    {
        if (!Enabled)
        {
            return 0;
        }

        Build();

        // ROUND 29 - the browsed CATEGORY comes back BEFORE the picks, because it is the thing the
        // gate asks about. Without it the only re-derivation left is the item's own IS_ARMOR
        // column, which answers for helmets but cannot tell a ghillie chest (strip 2570) from an
        // ordinary shirt (strip 3250) - both are ITEM_CLASS 25002 with IS_ARMOR 0.
        if (categories is not null)
        {
            foreach ((uint slotId, uint prototypeId) in categories)
            {
                if (prototypeId != 0 && ZoneSkinGating.SkinSlotOfPrototype(prototypeId) == slotId)
                {
                    session.ApparelCategoryBySlot[slotId] = prototypeId;
                }
            }
        }

        int applied = 0;

        foreach ((uint slotId, uint itemDefinitionId) in apparel)
        {
            if (!_accountItemIdByWearable.ContainsKey(itemDefinitionId)
                && !IsCuratedPrototype(itemDefinitionId))
            {
                Console.WriteLine(
                    $"[SKIN] stored pick {itemDefinitionId} for slot {slotId} is not in this "
                        + "catalogue — skipped (the item list changed since it was saved)");
                continue;
            }

            if (BuildApparelAttachment(itemDefinitionId) is not { } attachment)
            {
                continue;
            }

            session.ApparelSkins[slotId] = itemDefinitionId;
            ApplyToOutfit(session, attachment);
            applied++;
        }

        foreach ((uint categoryId, uint itemDefinitionId) in weapons)
        {
            if (CategoryOfPrototype(categoryId) is null)
            {
                continue;
            }

            session.WeaponSkins[categoryId] = itemDefinitionId;
        }

        return applied;
    }
}
