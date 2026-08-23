using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 27 — THE QUICK-USE SLOTS.</b> Which loadout slot a picked-up item belongs in when it
/// is not a gun, why a first aid kit has to reach <b>E</b> rather than the bag, and what leaves
/// the hotbar when a grenade is thrown.
///
/// <para>
/// <b>The user's report.</b> <i>"Items are being picked up in the carrying section but not going
/// into their correct slots so that they can be used. For example the first aid kit should go to
/// slot E and be usable."</i> and <i>"Grenade threw and made animation but it didn't go off and
/// icon stayed in the bar."</i>
/// </para>
///
/// <para>
/// <b>THE FIVE FACTS THAT DECIDE EVERYTHING BELOW</b>, all read out of the CLIENT'S OWN data, not
/// guessed:
/// <list type="number">
/// <item>
///   <c>client/InputProfile_Default.xml:512-517</c> — the two quick-use keys are input
///   actions, not hotbar keys:
///   <code>
///   &lt;Action name="ConsumeItem1" displayName="UI.UseFirstAid"  &gt;&lt;Trigger&gt;Q&lt;/Trigger&gt;&lt;/Action&gt;
///   &lt;Action name="ConsumeItem2" displayName="UI.UseFirstAid2" &gt;&lt;Trigger&gt;E&lt;/Trigger&gt;&lt;/Action&gt;
///   </code>
/// </item>
/// <item>
///   <c>out\data_2017\LoadoutSlots.txt</c>, loadout <b>17</b> (ours) — the SLOT_INPUT_ACTION column
///   binds those actions to loadout slots: <b>slot 40 = ConsumeItem1 = Q</b>,
///   <b>slot 41 = ConsumeItem2 = E</b>. Both are FLAG_IS_VISIBLE with DISPLAY_INDEX 4 and 5, so
///   they are the two tiles between the weapon tiles on the bar. The weapon keys are the same
///   column: <c>Slot1 -&gt; slot 1</c>, <c>Slot2 -&gt; slot 2</c>, <c>Slot3 -&gt; slot 4</c>,
///   <c>Slot4 -&gt; slot 7</c> (FISTS), <c>Slot5 -&gt; slot 5</c>.
///   The reference names the same two numbers in its own enum:
///   <c>LoadoutSlots.ITEM1 = 40, ITEM2 = 41</c> (models/enums.ts:466-467).
/// </item>
/// <item>
///   <c>out\data_2017\LoadoutSlotItemClasses.txt</c> / the reference's
///   <c>2016\dataSources\LoadoutSlotItemClasses.json</c> — which ITEM_CLASS each of those slots
///   accepts under loadout 17: <b>slot 40 takes 25080</b>, <b>slot 41 takes 25009</b>,
///   <b>slot 5 takes 25081</b>, and slots 1/2/4 take 4096, 4098, 25036, 25037, 25038, 25047 and
///   <b>25078 — THROWABLES</b>. A grenade therefore belongs in a WEAPON slot on this ruleset,
///   which is why the user could throw one at all.
/// </item>
/// <item>
///   <b><c>out\data_2017\ItemClassMappings.txt</c> — THE SHEET NOBODY HAD READ.</b> 258 rows of
///   <c>ITEM_ID -&gt; CLASS_ID</c> that give an item a class <em>in addition to</em> the ITEM_CLASS
///   column of <c>ClientItemDefinitions</c>. Without it every medical item in the game is
///   ITEM_CLASS <b>16053</b> — a 190-row generic bucket that also holds .223 ammunition and that no
///   loadout slot in any loadout accepts — and therefore <b>no medical item can ever reach a quick
///   slot</b>. That is exactly what the 21:21 session shows: two pickups of item 78 answered with
///   the seven-packet BAG burst (<c>server.log</c> L9052, L13138) while the grenade's pickup got
///   the nine-packet LOADOUT burst (L9513). See <see cref="MappedClasses"/>.
/// </item>
/// <item>
///   The reference's own fork is <c>lootItem</c> (basefullcharacter.ts:481-509):
///   <c>if (this.getAvailableLoadoutSlot(server, itemDefId)) { Reward.AddNonRewardItem;
///   equipItem(...) } else lootContainerItem(...)</c>. It is a class-table lookup and nothing
///   else — there is no "is this a weapon" test anywhere in it. <b>Ours had one</b>
///   (<c>ZoneInventory.TryEquipToLoadout</c> opened with <c>if (!IsWeapon(...)) return false;</c>),
///   which is the second half of why a med kit fell through to the pouch even once its class was
///   right.
/// </item>
/// </list>
/// </para>
///
/// <para>
/// <b>What this file is NOT.</b> It does not decide loot content (<c>ZoneLootTables</c>), it does
/// not detonate anything (<c>ZoneCombat*</c>), and it does not touch the STARTER kit half of
/// <c>ZoneLoadout</c>. It owns one question — "given an item definition, which loadout slot is its
/// home under loadout 17, and is that a quick-USE slot or a drawn slot?" — and the packet bursts
/// that follow from the answer.
/// </para>
/// </summary>
internal static class ZoneQuickSlots
{
    // ---- the slots -----------------------------------------------------------------------------

    /// <summary><c>LoadoutSlots.ITEM1</c> — <c>SLOT_INPUT_ACTION = ConsumeItem1</c>, bound to
    /// <b>Q</b> ("UI.UseFirstAid"). Accepts ITEM_CLASS 25080 under loadout 17.</summary>
    public const uint QuickSlotQ = 40;

    /// <summary><c>LoadoutSlots.ITEM2</c> — <c>SLOT_INPUT_ACTION = ConsumeItem2</c>, bound to
    /// <b>E</b> ("UI.UseFirstAid2"). Accepts ITEM_CLASS 25009 under loadout 17. <b>This is the slot
    /// the user named.</b></summary>
    public const uint QuickSlotE = 41;

    /// <summary><c>SLOT_INPUT_ACTION = Slot5</c>, bound to <b>5</b>. Accepts ITEM_CLASS 25081 —
    /// binoculars (1542) and the tactical flashlight (1530), both of which reach it only through
    /// <see cref="MappedClasses"/>.</summary>
    public const uint QuickSlotFive = 5;

    /// <summary>
    /// The slots a keypress USES rather than DRAWS. Both have <c>EQUIP_SLOT_ID = 0</c> in
    /// <c>LoadoutSlots.txt</c>, i.e. nothing is attached to the character when they are filled —
    /// so making one of them <c>currentLoadoutSlot</c> would empty the player's hands and unslink
    /// the drawn weapon for no visible gain. See <see cref="IsUseSlot"/>.
    /// </summary>
    public static bool IsUseSlot(uint loadoutSlot) =>
        loadoutSlot == QuickSlotQ || loadoutSlot == QuickSlotE;

    /// <summary><c>ItemClasses.THROWABLES</c> / <c>WEAPON_THROWABLES</c> — the same 25078 under two
    /// names in the reference's enum (models/enums.ts:398, :404). Every grenade, the molotov and
    /// the brick carry it in <c>ClientItemDefinitions</c>: 14, 65, 66, 119, 1710, 2235, 2236, 2237,
    /// 2243, 2416, 3022, 3380.</summary>
    public const uint ThrowableItemClass = 25078;

    // ---- the class table -----------------------------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): an item's classes are its <c>ITEM_CLASS</c> column PLUS
    /// every row the client's own <c>ItemClassMappings</c> sheet gives it. False: the ITEM_CLASS
    /// column alone, which is round 26 — and which puts every medical item in the bag.
    /// </summary>
    public static bool UseItemClassMappings { get; set; } = true;

    /// <summary>
    /// <b>OFF-SWITCH, and the one stated DEVIATION in this file.</b> True (default): the two
    /// Just Survive medical ids this server's ground actually draws are given the quick-use class
    /// their KOTK Battle Royale twins carry. False: only the client's own sheet is honoured, and a
    /// player who finds a First Aid Kit puts it in the reference's bag. See <see cref="LegacyEquivalents"/>.
    /// </summary>
    public static bool LegacyMedicalEquivalence { get; set; } = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> False (default): a quick-slot placement is <b>ItemAdd + SetLoadoutSlots</b>
    /// and nothing else, which is the reference's own PICKUP burst for a non-weapon
    /// non-container loadout item — the body-armour pickup at
    /// <c>refsessions\20260821-193623\packets.log</c> lines 3018/3020/3022, 19:37:43.168-169:
    /// <c>0f43 PlayWorldCompositeEffect effect 5148</c> ·
    /// <c>1102 ItemAdd containerGuid ff..ff, def 101, containerSlotId 38</c> ·
    /// <c>8704 SetLoadoutSlots slot 38 -&gt; item 2271</c>. No <c>ItemDelete</c>, no
    /// <c>SetCharacterEquipmentSlot</c>. True adds round 25's leading <c>ItemDelete</c> (which the
    /// weapon fork sends because the switch burst needs it to re-state a CHANGED
    /// <c>containerSlotId</c>; a brand-new guid has no row to re-state).
    /// </summary>
    public static bool QuickPlaceSendsItemDelete { get; set; }

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): <c>Loadout.SelectSlot</c> naming slot 40 or 41 CONSUMES
    /// what is in it instead of drawing it. False: round 26's behaviour — the slot becomes
    /// <c>currentLoadoutSlot</c>, which on a slot whose <c>EQUIP_SLOT_ID</c> is 0 empties the
    /// character's hands.
    /// </summary>
    public static bool SelectSlotConsumesQuickSlot { get; set; } = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): throwing a grenade removes one from the loadout slot and,
    /// when the stack is spent, clears the slot — <c>handleWeaponFire</c>'s THROWABLES branch,
    /// zoneserver.ts:11083-11104. False: round 26, where the icon stays in the bar forever and the
    /// phantom one-round magazine means the second throw is refused as "magazine empty".
    /// </summary>
    public static bool ConsumeThrowableOnThrow { get; set; } = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): when the thrown grenade was the last of its stack and the
    /// bag holds more of the same definition, one is promoted into the same slot — the reference's
    /// own "auto-equip the next similar grenade from inventory" (zoneserver.ts:11091-11103).
    /// </summary>
    public static bool AutoEquipNextThrowable { get; set; } = true;

    /// <summary>
    /// <b>THE ROWS OF <c>ItemClassMappings.txt</c> THAT CAN CHANGE A LOADOUT-17 PLACEMENT.</b>
    ///
    /// <para>
    /// The full sheet is 258 rows over 17 distinct CLASS_IDs
    /// (275, 16050, 16053, 25009, 25044, 25049, 25050, 25054, 25056, 25063, 25067, 25070, 25071,
    /// 25074, 25080, 25081, 25082). Loadout 17's <c>LoadoutSlotItemClasses</c> rows name 29 classes.
    /// The intersection — the only classes a mapping row can move an item INTO a loadout-17 slot
    /// with — is exactly three: <b>25009, 25080, 25081</b>. That intersection is five rows, and
    /// they are transcribed here rather than loaded because <c>Data\GameData.cs</c> and
    /// <c>Data\DataConfig.cs</c> are shared files this round (round 25 transcribed
    /// <c>EquipSlotItemClasses</c> into <c>ZoneInventoryActions</c> for the same reason).
    /// </para>
    /// <para>
    /// Every other mapping class is inert for placement: 25049/25050 are the weapon FILTER groups
    /// the store and the skin grid use, 25054 is the reference's <c>WEAPONS_GENERIC</c> which
    /// loadout <b>3</b> — not 17 — routes to slots 40/41, 25063/25070/25071/25074 are crafting
    /// tool groups, 25082 is the hoodie group, and 16050/16053/275/25044/25056/25067 land on no
    /// loadout slot at all.
    /// </para>
    /// <para>
    /// Source: <c>research/data_2017\ItemClassMappings.txt</c>, header
    /// <c>#*ID^ITEM_ID^CLASS_ID^</c>, rows 334-336 and the two 25081 rows. Names from the
    /// reference's <c>ServerItemDefinitions_2017.json</c>.
    /// </para>
    /// </summary>
    private static readonly (uint ItemDefinitionId, uint ItemClass, string Name)[] MappedClasses =
    [
        (2424, 25009, "Tactical First Aid Kit"),   // -> slot 41, E
        (3375, 25009, "Procoagulant"),             // -> slot 41, E
        (2423, 25080, "Field Bandage"),            // -> slot 40, Q
        (1542, 25081, "Binoculars"),               // -> slot 5
        (1530, 25081, "Tactical Flashlight"),      // -> slot 5
    ];

    /// <summary>
    /// <b>THE DEVIATION, NAMED.</b> Round 26 adopted the reference implementation's TS zone server's own ground
    /// tables verbatim (<c>ReferenceLootParity</c>, r26 reference-loot-parity report), and those tables
    /// are the <b>Just Survive</b> ruleset's: they draw <b>24 "Bandage"</b> and <b>78 "First Aid
    /// Kit"</b>, not the KOTK Battle Royale pair <b>2423 "Field Bandage"</b> and <b>2424 "Tactical
    /// First Aid Kit"</b>. The 21:21 census says so in one line:
    /// <c>[WORLD] loot census: BR item set confirmed — Bandage x3,007, First Aid Kit x1,852, ...</c>
    ///
    /// <para>
    /// Items 24 and 78 carry ITEM_CLASS 16053 and have no quick-use row in
    /// <c>ItemClassMappings</c>, so a purely data-driven server puts both in the bag — on OUR
    /// ruleset and on the reference's alike. The user's report is that the first aid kit should be
    /// on <b>E</b>. Rather than rewrite loot content (that is the loot owner's file), the two ids
    /// the ground actually hands out are given the class their BR twin carries in the client's own
    /// sheet. Nothing else about them changes: their models, their bulk, their stack size and their
    /// context-menu options stay exactly what the client's data says.
    /// </para>
    /// <para>
    /// Corroboration that this is the intended shape rather than an invention: the reference's own
    /// loadout <b>3</b> routes ITEM_CLASS 25054 to slots <b>40 and 41</b>
    /// (<c>LoadoutSlotItemClasses.json</c>), and item 24 "Bandage" is mapped to 25054 by the
    /// client's <c>ItemClassMappings</c>. So on the ruleset those ground tables were written for, a
    /// bandage already lives in ITEM1/ITEM2. Loadout 17 simply split 25054 into 25080 (Q) and
    /// 25009 (E) and re-pointed them at the BR item ids.
    /// </para>
    /// <para>
    /// The day the loot owner switches the ground to 2423/2424, this table becomes dead weight and
    /// <see cref="LegacyMedicalEquivalence"/> can go false with no other change.
    /// </para>
    /// </summary>
    private static readonly (uint ItemDefinitionId, uint ItemClass, uint TwinId, string Why)[]
        LegacyEquivalents =
    [
        (78, 25009, 2424, "First Aid Kit -> the class its BR twin Tactical First Aid Kit carries"),
        (24, 25080, 2423, "Bandage -> the class its BR twin Field Bandage carries"),
    ];

    /// <summary>
    /// Every ITEM_CLASS this definition answers to: the <c>ITEM_CLASS</c> column first (so a
    /// weapon's placement is bit-for-bit what round 25 proved), then the client's mapping rows,
    /// then the declared equivalence. Order matters — <see cref="ZoneInventory"/> takes the first
    /// class that resolves to a free slot.
    /// </summary>
    public static IEnumerable<uint> ClassesOf(uint itemDefinitionId)
    {
        uint baseClass = GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS");

        if (baseClass != 0)
        {
            yield return baseClass;
        }

        if (UseItemClassMappings)
        {
            foreach ((uint id, uint itemClass, _) in MappedClasses)
            {
                if (id == itemDefinitionId && itemClass != baseClass)
                {
                    yield return itemClass;
                }
            }
        }

        if (LegacyMedicalEquivalence)
        {
            foreach ((uint id, uint itemClass, _, _) in LegacyEquivalents)
            {
                if (id == itemDefinitionId && itemClass != baseClass)
                {
                    yield return itemClass;
                }
            }
        }
    }

    /// <summary>True when this definition is a grenade / molotov / brick — the class loadout 17
    /// lets share slots 1, 2 and 4 with the guns.</summary>
    public static bool IsThrowable(uint itemDefinitionId)
    {
        foreach (uint itemClass in ClassesOf(itemDefinitionId))
        {
            if (itemClass == ThrowableItemClass)
            {
                return true;
            }
        }

        return false;
    }

    // ---- placement -----------------------------------------------------------------------------

    /// <summary>
    /// The reference's <c>lootItem</c> fork for everything that is NOT a weapon and NOT a wearable:
    /// a consumable whose class names a quick-use slot goes into that slot, and the burst is
    /// <c>equipItem</c>'s consumable path — <b>ItemDelete, ItemAdd(loadout container),
    /// SetLoadoutSlots</b> and nothing else.
    ///
    /// <para>
    /// <b>Why no <c>Equipment.SetCharacterEquipmentSlot</c>.</b> <c>equipItem</c> sends one only
    /// <c>if (equipmentSlotId)</c> (basefullcharacter.ts:437), and for a non-weapon
    /// <c>equipmentSlotId</c> is <c>PASSIVE_EQUIP_SLOT_ID</c> — which is 0 for every consumable in
    /// the roster, and 0 is also what <c>LoadoutSlots.txt</c> gives slots 40 and 41 in the
    /// <c>EQUIP_SLOT_ID</c> column. Nothing is attached to the character; the tile is the whole
    /// visual.
    /// </para>
    /// <para>
    /// <b>Why <c>currentLoadoutSlot</c> is left alone.</b> Round 25's weapon fork sets it so the
    /// rifle lands in the HAND. Doing that here would take the drawn gun out of the player's hands
    /// every time he walked over a bandage.
    /// </para>
    /// </summary>
    public static bool TryPlace(
        ZoneSession session, uint itemDefinitionId, int count, out List<byte[]> packets)
    {
        packets = [];

        uint slot = SlotFor(session, itemDefinitionId);

        if (slot == 0)
        {
            return false;
        }

        int want = Math.Max(count, 1);
        int max = ZoneInventory.MaxStackSize(itemDefinitionId);

        // STACKING. The reference merges into the existing stack before it mints anything
        // (getAvailableItemStack); without it a second first aid kit would find slot 41 occupied
        // and fall through to the bag, which is the "some of them work" report waiting to happen.
        // updateLoadoutItem sends ItemUpdate only (zoneserver.ts:9671): the slot roster did not
        // change, so rebuilding the loadout and activatable-ability manager would be both redundant
        // and capable of suspending the weapon currently in hand.
        if (session.Loadout.TryGetValue(slot, out InventoryItem? standing)
            && !standing.Projected
            && standing.ItemDefinitionId == itemDefinitionId
            && standing.Count + want <= max)
        {
            standing.Count += want;

            packets.Add(ZoneInventory.ItemUpdateEquipped(session, standing));

            Console.WriteLine(
                $"[QUICK] {session.Remote}    stacked item {itemDefinitionId} x{want} into "
                    + $"{Describe(slot)} (now x{standing.Count} of {max}) — ItemUpdate only; "
                    + "loadout topology unchanged");

            return true;
        }

        if (session.Loadout.ContainsKey(slot))
        {
            Console.WriteLine(
                $"[QUICK] {session.Remote}    {Describe(slot)} already holds item "
                    + $"{session.Loadout[slot].ItemDefinitionId} — item {itemDefinitionId} goes to "
                    + "the bag (getAvailableLoadoutSlot returns 0 for a taken non-weapon slot, "
                    + "basefullcharacter.ts:1126)");
            return false;
        }

        var item = new InventoryItem
        {
            ItemDefinitionId = itemDefinitionId,
            Guid = ZoneInventory.MintItemGuid(session),
            ContainerSlotId = slot,        // the LOADOUT slot — what goes on the wire
            Count = Math.Min(want, max),
        };

        session.Loadout[slot] = item;

        if (QuickPlaceSendsItemDelete)
        {
            packets.Add(ZoneInventory.ItemDeleteFor(session, item.Guid));
        }

        packets.Add(ZoneInventory.ItemAddEquipped(session, item));
        packets.Add(ZoneLoadout.SetLoadoutSlots(session));

        Console.WriteLine(
            $"[QUICK] {session.Remote}    QUICK-EQUIPPED item {itemDefinitionId} x{item.Count} "
                + $"guid=0x{item.Guid:x16} -> {Describe(slot)} — "
                + (QuickPlaceSendsItemDelete ? "ItemDelete + " : string.Empty)
                + "ItemAdd(container def 101, containerSlotId = the loadout slot) + "
                + "SetLoadoutSlots; no equipment slot (EQUIP_SLOT_ID 0), hands "
                + $"unchanged (current slot {session.CurrentLoadoutSlot})");

        return true;
    }

    /// <summary>
    /// The loadout slot this definition belongs in, or 0. A thin wrapper over
    /// <see cref="ZoneInventory.LoadoutSlotForPublic"/> that refuses the slots this file must never
    /// hand out: FISTS, and the carrying container's own slot.
    /// </summary>
    public static uint SlotFor(ZoneSession session, uint itemDefinitionId)
    {
        var occupied = new HashSet<uint>(session.Loadout.Keys);
        uint slot = ZoneInventory.LoadoutSlotForPublic(itemDefinitionId, occupied);

        if (slot == 0)
        {
            // Nothing free. Ask again without the occupancy filter so an already-full quick slot
            // can be reported as "taken" rather than "has no home", which is a different log line
            // and a different bug.
            uint home = ZoneInventory.LoadoutSlotForPublic(itemDefinitionId);
            return home != 0 && session.Loadout.ContainsKey(home) ? home : 0;
        }

        return slot;
    }

    /// <summary>A slot number a human can read in a log line.</summary>
    public static string Describe(uint slot) => slot switch
    {
        QuickSlotQ => "loadout slot 40 (QUICK-USE, Q)",
        QuickSlotE => "loadout slot 41 (QUICK-USE, E)",
        QuickSlotFive => "loadout slot 5 (key 5)",
        1 => "loadout slot 1 (key 1)",
        2 => "loadout slot 2 (key 2)",
        4 => "loadout slot 4 (key 3)",
        ZoneLoadout.FistsLoadoutSlot => "loadout slot 7 (FISTS, key 4)",
        _ => $"loadout slot {slot}",
    };

    // ---- the throw ------------------------------------------------------------------------------

    /// <summary>
    /// <b>THE GRENADE'S ICON.</b> Called by <c>ZoneCombat.OnFire</c> after a shot is accepted, with
    /// the item guid the client named. When that guid is a THROWABLE sitting in a loadout slot the
    /// throw has spent one of it, exactly as <c>handleWeaponFire</c> does:
    ///
    /// <code>
    /// if (itemDefinition.ITEM_CLASS == ItemClasses.THROWABLES) {
    ///   this.createThrowableProjectile(client, packet, itemDefinition, true);
    ///   const similarItems = inv[itemDefinition.ID], currentSlotId = weaponItem.slotId;
    ///   this.removeInventoryItem(client.character, weaponItem);          // -&gt; removeLoadoutItem
    ///   if (nextNade) client.character.equipContainerItem(this, nextNade, currentSlotId);
    ///   return;
    /// }                                              // zoneserver.ts:11083-11104
    /// </code>
    ///
    /// <para>
    /// <c>removeInventoryItem</c> takes its loadout branch because the guid IS the loadout item,
    /// and <c>removeLoadoutItem</c> (zoneserver.ts:9235-9280) emits <b>ItemDelete</b>, then
    /// <b>SetLoadoutSlots</b>, then <b>UnsetCharacterEquipmentSlot</b> for whichever equipment slot
    /// the item was attached to. That is the burst below.
    /// </para>
    /// <para>
    /// <b>The stack.</b> The reference's grenades are one item per slot, so it deletes
    /// unconditionally. This server stacks them (the client's own MAX_STACK_SIZE), so a stack of
    /// three answers with <c>ItemUpdate</c> + <c>SetLoadoutSlots</c> and only the last one clears
    /// the slot. Stated: it is the same arithmetic the reference gets from having several one-item
    /// stacks and auto-equipping the next.
    /// </para>
    /// <para>
    /// <b>The phantom magazine.</b> A throwable resolves to a weapon profile with
    /// <c>ClipSize == 1</c>, so <c>OnFire</c> decrements it to 0 and every later throw is refused
    /// as "magazine empty". The reference re-chambers a throwable on reload
    /// (<c>weaponItem.weapon.ammoCount = 1</c>, zoneserver.ts:11151-11156); we re-seed the
    /// magazine of whatever ends up in the slot so the next throw is never refused.
    /// </para>
    /// </summary>
    public static List<byte[]> OnThrown(ZoneSession session, ulong itemGuid)
    {
        var packets = new List<byte[]>();

        if (!ConsumeThrowableOnThrow)
        {
            return packets;
        }

        uint slot = 0;
        InventoryItem? thrown = null;

        foreach ((uint candidate, InventoryItem item) in session.Loadout)
        {
            if (item.Guid == itemGuid)
            {
                slot = candidate;
                thrown = item;
                break;
            }
        }

        if (thrown is null || thrown.Projected || !IsThrowable(thrown.ItemDefinitionId))
        {
            return packets;
        }

        uint definitionId = thrown.ItemDefinitionId;

        if (thrown.Count > 1)
        {
            thrown.Count--;

            packets.Add(ZoneInventory.ItemUpdateEquipped(session, thrown));
            packets.Add(ZoneLoadout.SetLoadoutSlots(session));

            ZoneCombat.SeedGroundWeaponMagazine(session, thrown.Guid, definitionId, 1);

            Console.WriteLine(
                $"[QUICK] {session.Remote}    THREW throwable {definitionId} from {Describe(slot)} "
                    + $"— x{thrown.Count} left, ItemUpdate + SetLoadoutSlots, magazine re-chambered");

            return packets;
        }

        // The last one. removeLoadoutItem's own three packets.
        session.Loadout.Remove(slot);

        packets.Add(ZoneInventory.ItemDeleteFor(session, itemGuid));
        packets.Add(ZoneLoadout.SetLoadoutSlots(session));
        packets.AddRange(ZoneInventoryActions.ClearEquipmentFor(session, itemGuid, definitionId));

        if (session.CurrentLoadoutSlot == slot)
        {
            session.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;
        }

        Console.WriteLine(
            $"[QUICK] {session.Remote}    THREW the LAST throwable {definitionId} from "
                + $"{Describe(slot)} — ItemDelete + SetLoadoutSlots + UnsetCharacterEquipmentSlot; "
                + $"the tile is gone and the hands are back to FISTS ({packets.Count} packet(s))");

        // "auto-equip the next similar grenade from inventory if available."
        if (AutoEquipNextThrowable)
        {
            InventoryItem? next = null;
            foreach (InventoryItem carried in session.Inventory)
            {
                if (carried.ItemDefinitionId == definitionId)
                {
                    next = carried;
                    break;
                }
            }

            if (next is not null
                && ZoneInventory.TryRemove(session, next.Guid, next.Count, out List<byte[]> taken))
            {
                packets.AddRange(taken);

                if (TryPlace(session, definitionId, next.Count, out List<byte[]> promoted))
                {
                    packets.AddRange(promoted);

                    Console.WriteLine(
                        $"[QUICK] {session.Remote}    promoted the next {definitionId} x{next.Count} "
                            + $"out of the bag into {Describe(slot)}");
                }
            }
        }

        return packets;
    }

    // ---- the boot line --------------------------------------------------------------------------

    /// <summary>
    /// Prints, at every boot, the quick-slot table this server will actually apply — so a click
    /// test never has to guess which key a med kit landed on. Returns the number of checks that
    /// FAILED, for <c>--selftest-inventory</c>.
    /// </summary>
    public static int SelfCheck()
    {
        int failed = 0;

        Console.WriteLine(
            $"[QUICK] self-check — loadout {ZoneLoadout.ActiveLoadoutId}: slot {QuickSlotQ} = Q "
                + $"(ConsumeItem1/UI.UseFirstAid), slot {QuickSlotE} = E "
                + $"(ConsumeItem2/UI.UseFirstAid2), slot {QuickSlotFive} = key 5; "
                + $"mappings={UseItemClassMappings} equivalence={LegacyMedicalEquivalence} "
                + $"selectSlotConsumes={SelectSlotConsumesQuickSlot} "
                + $"throwConsumes={ConsumeThrowableOnThrow}");

        foreach ((uint id, uint itemClass, string name) in MappedClasses)
        {
            uint slot = ZoneInventory.LoadoutSlotForPublic(id);
            Console.WriteLine(
                $"[QUICK]   ItemClassMappings {id} \"{name}\" class {itemClass} -> "
                    + (slot == 0 ? "NO SLOT" : Describe(slot)));

            if (slot == 0)
            {
                failed++;
            }
        }

        foreach ((uint id, uint itemClass, uint twin, string why) in LegacyEquivalents)
        {
            uint slot = ZoneInventory.LoadoutSlotForPublic(id);
            Console.WriteLine(
                $"[QUICK]   DEVIATION {id} = class {itemClass} (twin {twin}) -> "
                    + (slot == 0 ? "NO SLOT" : Describe(slot)) + $" — {why}");

            if (LegacyMedicalEquivalence && slot == 0)
            {
                failed++;
            }
        }

        // The grenades the ground actually draws, and the guns, must still land on 1/2/4.
        foreach (uint throwable in (uint[])[65, 2235, 2236, 2237, 2243])
        {
            uint slot = ZoneInventory.LoadoutSlotForPublic(throwable);
            if (slot is not (1 or 2 or 4))
            {
                Console.WriteLine(
                    $"[QUICK]   ⚠️ throwable {throwable} resolves to {Describe(slot)} — loadout 17 "
                        + "gives ITEM_CLASS 25078 slots 1, 2 and 4 and nothing else");
                failed++;
            }
        }

        if (failed != 0)
        {
            Console.WriteLine($"[QUICK] ⚠️ self-check FAILED {failed} row(s)");
        }

        return failed;
    }
}
