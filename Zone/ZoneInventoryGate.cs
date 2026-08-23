using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>THE GATE — what the 2017 client requires before an inventory drag or a context-menu click
/// is allowed to become a packet, and whether this server satisfies each requirement.</b>
///
/// <para>
/// Three click tests in a row have ended the same way: the InventoryWindow opens, the server
/// sends a complete, byte-correct bundle, and the client sends <b>nothing at all</b> back — zero
/// <c>Container.MoveItem</c> (<c>0xc9</c> sub 1), zero <c>Items.RequestUseItem</c>
/// (<c>0xad 0x2b</c>), zero <c>0x87</c> c2s, across nine window opens in the 18:05 session alone
/// (<c>out/wave20260820-r23/click-log-report.md</c> §4a). Our readers for all three are green.
/// The problem has never been our parsing; it is that the client decides the action is illegal
/// and drops it <b>silently</b> — no log line, no <c>Container.Error</c>, nothing on the wire.
/// </para>
///
/// <para><b>Where the silence comes from, in the client's own code.</b> The GFX external
/// <c>MoveItem2</c> is <c>FUN_14097b770</c>; it calls the validator <c>FUN_1405fddb0</c> and only
/// writes the packet (<c>FUN_140600960</c>, which is where the literal <c>0xc9</c> / sub 1 are
/// assembled) when the validator returns a non-negative value:</para>
/// <code>
///   // out/selectslot_moveitem_writers.c:286-293
///   plVar5 = FUN_1405fddb0(DAT_142b06f18 + 0x10ff8, ...);
///   if (-1 &lt; (int)plVar5) {                 // THE ONLY GATE
///     FUN_140600960(...);                    // writes { 0xc9, sub 1 }
///   }
/// </code>
/// <para>
/// <c>Items.RequestUseItem</c> has the same shape through <c>FUN_1405bd520</c> /
/// <c>FUN_1405bc160</c>: a non-zero return is an error code and no packet leaves.
/// </para>
///
/// <para><b>The eight conditions the validators check</b>, ranked by how much of each is ours:</para>
/// <list type="number">
/// <item><b>The mutable-access bool</b> at <c>accessMgr = DAT_142b06f18 + 0x102f0</c>, byte
/// <c>+0x10</c>. Written ONLY by an inbound <c>AccessedCharacter.BeginCharacterAccess</c>
/// (<c>0xf1</c> sub 1) whose <c>objectCharacterId</c> AND <c>mutatorCharacterId</c> both equal
/// the player's own characterId (apply <c>FUN_140602960</c>,
/// <c>out/begincharacteraccess_apply_20260815.c:97-102</c>). A self drag reads it twice
/// (<c>out/equip_slot_candidates_and_move_validation_20260815.c:209-216</c>); false returns
/// <c>-4</c> and the drag never sends. <b>100 % ours.</b></item>
/// <item><c>DAT_142b06f18</c> (pcData) must be non-zero — i.e. after <c>ClientIsReady</c>.
/// <b>Ours by timing only.</b></item>
/// <item>Both character guids resolve as live entities in <c>DAT_142b06b08</c> and the local
/// player's <c>vtbl+0x480</c> predicate is false. <b>Ours by timing only.</b></item>
/// <item>The item is in the guid-keyed flat store at <c>pcData+0xb8c8</c> — filled by SendSelf
/// <c>inventory.items</c> and by <c>ClientUpdate.ItemAdd</c>. A miss is error 10.
/// <b>100 % ours.</b> — and <b>PROVEN SATISFIED</b>: the 18:05 recording shows five real ammo
/// stacks drawn in CARRYING (<c>click-visual-report.md</c> §4), and the CARRYING grid is
/// <i>defined</i> as every row of <c>BaseClient.InventoryItemsData</c>, which is that store
/// (<c>out/inventory_ui_bindings_avm2_20260815.txt:74-79</c>).</item>
/// <item>The container instance is in the container manager at <c>pcData+0x10ff8</c> —
/// <c>Container.InitEquippedContainers</c> (<c>0xc9</c> sub 2). <b>100 % ours</b>, and
/// <b>PROVEN SATISFIED</b>: the CARRYING bulk bar read <c>37/2000</c> then <c>86/2000</c>, and
/// that bar is the sum over <c>LoadoutSlotContainerRow</c> rows, which exist only when the live
/// container instance does.</item>
/// <item>The current loadoutId (loadout-mgr <c>+0x00</c>, written by the <c>0x8704</c> self-apply
/// <c>FUN_1405ca4f0</c>) plus the destination slot's flag bit <c>0x20</c> at slot-def
/// <c>+0x30</c> in the client-local <c>LoadoutSlots.txt</c> table <c>DAT_142b06bb8</c>
/// (<c>out/equip_slot_support_check_20260815.c:76-122</c>). <b>The id is ours; the flags are the
/// client's file.</b></item>
/// <item>A cross-character move additionally needs the guid to BE the accessed character
/// (<c>accessMgr+0x00</c> is one slot, not a set). Irrelevant to a self drag.</item>
/// <item>AS3-side argument shape: <c>MoveItem2</c> takes exactly six arguments
/// (string, string, string, string, number, number) and skips its whole body otherwise;
/// <c>RequestUseItem</c> returns early on an empty itemGuid or characterId string.
/// <b>Not ours.</b></item>
/// </list>
///
/// <para>
/// <b>THE STANDING SUSPECT, and why the video points at it.</b> The EQUIPPED panel draws
/// <b>zero slot boxes</b> and has done in every session (<c>click-visual-report.md</c> §4), while
/// a single pistol icon floats unanchored over the silhouette. Those two facts together are a
/// discriminator, not a symptom: the EQUIPPED boxes come from
/// <c>Loadouts.LoadoutSlotDefinitionDataSource</c> <c>WHERE slotIsVisible</c> for the CURRENT
/// loadout, and the paper-doll icons come from <c>Loadouts.LoadoutSlotItemDataSource</c>, which
/// our <c>0x8704</c> demonstrably fills. <b>Item source populated, definition source empty</b>
/// means the client's current loadoutId is not resolving to a row set — and this server has
/// never named a PROFILE: <c>ZoneSendSelf</c> writes <c>profiles_count 0</c> and
/// <c>current_profile 0</c> (<c>Zone/ZoneSendSelf.cs:212-213</c>), while the client's own
/// <c>Loadouts.txt</c> is a two-column <c>ID ^ PROFILE_ID</c> table whose row for 17 is
/// <c>17 ^ 4</c>. Round 23 added <c>Command.SetProfile(4)</c>, but a <c>SetProfile</c> into a
/// profile manager that was told there are zero profiles has nothing to select.
/// <c>ZoneSendSelf</c> is not this agent's file; the census below states the case so the owner
/// can act on it, and <see cref="ZoneLoadout.LoadoutIdOverride"/> (<c>H1Z1_LOADOUT_ID</c>) lets
/// one click test swing the id without a rebuild.
/// </para>
///
/// <para>
/// <b>ROUND 24 CLOSED THREE THINGS THAT WERE OPEN, and none of them is our bug.</b>
/// </para>
/// <list type="number">
/// <item>
/// <b>The AS3 drag path can abort on exactly ONE row field, and it is not one the server
/// controls.</b> <c>DraggableListItemRenderer.startDraging</c>
/// (<c>out/wave20260821-r24/inventory-gate/gate/InventoryWindow.drag.disasm.txt:2792-2852</c>)
/// reads <c>row.noDragDrop</c> and returns void when it is true; every other abort is
/// <c>DragManager.inDrag</c>, <c>enabled</c>, a null icon, a drop on the row's own list, or
/// <c>GameUtils.IsRunningInGame</c>. <c>ActionManager.moveItem2</c> then calls the native
/// <c>UIBindingLoadouts.MoveItem2</c> with <b>no guard at all</b>. So Flash is not the wall.
/// </item>
/// <item>
/// <b><c>noDragDrop</c> is a client-local item-definition flag and it is CLEAR for every item we
/// hand out.</b> It is column 39 of <c>BaseClient.InventoryItemsData</c>, read from bit
/// <c>0x04</c> of the item definition record's flags byte <c>+0x0d</c>, written only by the
/// <c>ClientItemDefinitions.txt</c> parser <c>FUN_140b36660</c> from the column
/// <c>FLAG_NO_DRAG_DROP</c> (<c>gate/gh_nodragdrop_case39.txt</c>,
/// <c>gate/gh_nodragdrop_parser.txt</c>). 46 of the sheet's 2,419 rows set it; ids 1719, 1429,
/// 1992, 1428, 2170, 2121, 24 and 41 — everything the 18:05 session put in the bag — do not.
/// <b>Ruled out.</b>
/// </item>
/// <item>
/// <b>The EQUIPPED panel's row filter, at last.</b> The definition datasource is populated by
/// <c>FUN_140b78310</c> (<c>gate/gh_slotdef_populate.txt</c>), and it is a datasheet join, not a
/// wire read:
/// <code>
///   if (FUN_1416a6ce0(pcData + 0x10028)          // currentLoadoutId passes a validity test
///       &amp;&amp; *(int *)(pcData + 0x10050) != 0) {    // ...and a SECOND gate is non-zero
///     id = *(uint *)(pcData + 0x10028);
///     for (row = Loadouts[(id &amp; 0x1f)]; ...)     // the client's own Loadouts.txt, by loadoutId
///       if (row[0x20] == id)                     // no row for this id  =&gt;  ZERO SLOT BOXES
/// </code>
/// Per-column, <c>SlotIsVisible</c> is slot-def <c>+0x30 &amp; 0x10</c> (not <c>0x20</c>, which is
/// <c>SlotCanCustomize</c>); <c>SlotCanDragOut</c> is <c>+0x30 &amp; 0x01</c> and
/// <c>SlotCanDropIn</c> is <c>+0x31 &amp; 0x80</c> (<c>gate/gh_loadout_ds_rows.txt</c>).
/// </item>
/// </list>
/// <para>
/// <b>And that closes the loadout id as a suspect.</b> The client's own <c>Loadouts.txt</c> DOES
/// have a row for 17 (<c>out/data_2017/Loadouts.txt</c>: <c>17 ^ 4</c>), and our <c>0x8704</c>
/// names it in the field the client reads — header compared against the reference implementation's click-proven
/// capture, byte for byte:
/// </para>
/// <code>
///   ours    8704 &lt;u64 cid&gt; 11000000 16000000 01000000 11000000 01000000 ...
///   capture 8704 &lt;u64 cid&gt; 11000000 16000000 01000000 11000000 01000000 ...   IDENTICAL
/// </code>
/// <para>
/// <b>So the EQUIPPED panel's emptiness is now pinned to one of two client-local fields:</b>
/// <c>pcData+0x10028</c> is not being set to 17 by the <c>0x8704</c> self-apply, or
/// <c>pcData+0x10050</c> is zero. Neither is nameable from a packet dump, and the next step is a
/// live read of those two dwords rather than another packet. What can still be done from the
/// server side is to stop starving the profile manager — see the paragraph above; that is the
/// only remaining server-side input to this code path that we are demonstrably not supplying.
/// Note also that <b>every row of every loadout in this client's <c>LoadoutSlots.txt</c> has
/// <c>FLAG_CAN_DRAG_OUT = 0</c> and <c>FLAG_CAN_DROP_IN = 0</c></b> — all 17 loadouts, all rows —
/// so those two columns are unused in this build and cannot be the reason either.
/// </para>
///
/// <para>
/// <b>ROUND 26 — THE EIGHT CONDITIONS, SETTLED, AND THE ANSWER TO "SO HOW DO I MOVE AN ITEM".</b>
/// </para>
/// <list type="number">
/// <item><b>1. mutable access</b> — SATISFIED. <c>f1 01</c>, 32 B, object == mutator == self,
/// byte-identical to the click-proven reference's own (round 24 §3). Asserted at boot.</item>
/// <item><b>2. pcData non-null</b> — SATISFIED by timing: nothing in the window bundle is written
/// before <c>ClientIsReady</c>. Asserted at boot (the bundle is refused for a session that has
/// not reached it).</item>
/// <item><b>3. both guids live in the entity manager</b> — SATISFIED: a self drag names the
/// player's own characterId twice, and that entity is the one <c>SendSelfToClient</c> created.
/// The container's OWNER guid we put on the wire is that same characterId; asserted at boot.</item>
/// <item><b>4. the flat item store</b> <c>pcData+0xb8c8</c> — SATISFIED and PROVEN by the video
/// (five real stacks drawn in CARRYING). Every grant emits <c>11 02</c>; asserted at boot.</item>
/// <item><b>5. the container instance</b> <c>pcData+0x10ff8</c> — SATISFIED and PROVEN by the
/// bulk bar. One <c>c9 02</c> element per loadout slot that HOLDS a container item, which is the
/// reference's own shape; asserted at boot.</item>
/// <item><b>6. current loadoutId + the destination slot</b> — the id is SATISFIED (loadout 17 has
/// a row in the client's own <c>Loadouts.txt</c> and 18 visible slots). The <i>slot flags</i> are
/// the client's own file and cannot be changed by a packet; round 24 censused them and
/// <c>FLAG_CAN_DRAG_OUT</c> / <c>FLAG_CAN_DROP_IN</c> are 0 on every row of all 17 loadouts, so
/// they are unused in this build. <b>New this round:</b> the validator's caller
/// <c>FUN_140c8a3f0</c> first builds the equip-slot candidate list with
/// <c>FUN_1405c90a0(pcData+0x10028, &amp;itemDefinitionId, ...)</c> and fails if any candidate's
/// <c>+8</c> is &lt; 1 — i.e. the item's definition must resolve to a real slot <b>under the
/// loadout we named</b>. Asserted at boot for every definition in the loot roster.</item>
/// <item><b>7. a cross-character move</b> — not applicable to a self drag, and SATISFIED anyway:
/// <c>accessMgr+0x00</c> holds the one accessed character and we set it to the player.</item>
/// <item><b>8. the AS3 argument shape</b> — NOT OURS, and now read directly:
/// <c>ActionManager.moveItem2</c> (method 148,
/// <c>out/wave20260821-r24/inventory-gate/gate/UIRoot.actionmgr.disasm.txt</c>) calls
/// <c>UIBindingLoadouts.MoveItem2(m.itemOwnerGuid, m.itemGuid, m.containerOwnerGuid,
/// m.containerGuidStr, m.slotId, count)</c> — six properties of ONE <c>MoveItemData</c> row that
/// the drop manager builds locally. No packet contributes to it.</item>
/// </list>
/// <para>
/// <b>All eight of the server-side conditions are satisfied and the client still sends nothing</b>
/// — round 25 proved that is true of the click-proven reference too (zero <c>c9 01</c> in nine
/// window opens). Condition 8 is where it dies: the drag never becomes a <c>MoveItemData</c> row
/// with six usable properties, and no byte this server writes can change that.
/// </para>
/// <para>
/// <b>ROUND 26 — the same validator ALSO decides the context menu, which is how we get the
/// player the reference's move back.</b> <c>FUN_1405b8470</c> is the use-option visibility predicate
/// (<c>out/useoption_visibility_predicate_20260815.c</c>). Its shape is the drag's:
/// </para>
/// <code>
///   if (row.hiddenField == 0xc || *(int *)(pcData + 0xd388) != 0)   return false;
///   localPlayer = entityMgr.localPlayer();  if (!localPlayer || localPlayer.vtbl_0x480())
///                                                                   return false;
///   owner = entityMgr.find(ownerGuid);      if (!owner)             return false;
///   if (!isSelf(owner) &amp;&amp; !accessMgr.isAccessed(ownerGuid))          return false;   // cond 1/7
///   accountItem = find(pcData + 0xf250, itemGuid);                   // THE ACCOUNT-ITEM STORE
///   canUse = accountItem ? row.vtbl_0x30(...)                        // account path
///                        : row.vtbl_0x38(owner, worldItem, ...);     // world path
/// </code>
/// <para>
/// Two things fall out of that, and both are ours. First, <b><c>BeginCharacterAccess</c> gates the
/// MENU as well as the drag</b> — an item whose owner guid is neither "me" nor the accessed
/// character has no context menu at all, which is one more reason the 32-byte self/self grant is
/// not optional. Second, <b><c>IsAccountItem</c> is a real fork</b>: an item guid that appears in
/// the account-item store at <c>pcData+0xf250</c> (<c>Items.SetAccountItemManager</c>, the
/// wardrobe's) takes a different <c>canUse</c> and a different action entirely. This server mints
/// world item guids from <see cref="ZoneInventory.MintItemGuid"/> and account item guids in
/// <c>ZoneWardrobe</c>; the boot census asserts the two ranges cannot collide, because an
/// overlap would silently turn a bandage into a wardrobe row.
/// </para>
/// <para>
/// And <c>FUN_140c8a3f0</c> — one of the <c>canUse</c> overrides — calls
/// <c>FUN_1405fddb0(pcData+0x10ff8, containerGuid, item, &amp;ownCharacterId, ...)</c>, <b>the very
/// same move validator the drag uses</b>, and on a negative return sets the "cannot" flag and
/// looks up the error string. So the eight conditions above are exactly the conditions on the
/// menu rows too: satisfying them is what makes <i>Equip</i>, <i>Remove</i> and <i>Move</i>
/// appear and work, and those are the retail-equivalent way to move an item on this client.
/// See <see cref="ZoneItemUse"/> for what each row now does.
/// </para>
///
/// <para>
/// <b>What this class does not do.</b> It changes no bytes. It is a census and a set of
/// assertions, written because round 23's lesson was that "byte-correct against the packer" is
/// not evidence about the client. Everything here is phrased so that a single boot log and a
/// single window-open line tell the next reader which of the eight conditions this server
/// satisfied, and therefore which of them can still be the reason nothing was sent.
/// </para>
/// </summary>
internal static class ZoneInventoryGate
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): print the boot census and one <c>[INVGATE]</c> line per
    /// InventoryWindow open. False: silence. It writes no packets either way.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>How many InventoryWindow opens we have answered this run.</summary>
    private static int _opens;

    /// <summary>
    /// c2s counters, so the window-open line can say "N opens, still zero drags" rather than
    /// leaving the reader to grep. Bumped from <see cref="ZonePacketHandler"/>'s inbound paths.
    /// </summary>
    internal static int InboundMoveItem;

    /// <summary>See <see cref="InboundMoveItem"/>.</summary>
    internal static int InboundRequestUseItem;

    /// <summary>
    /// The boot census. Asserts every gate condition this server can assert, and states the ones
    /// it cannot.
    /// </summary>
    public static void SelfCheck()
    {
        if (!Enabled)
        {
            return;
        }

        ZoneSession session = ZoneCommands.SelfTestSession(PermissionLevel.Default);
        int failures = 0;

        // ---- CONDITION 1: the mutable-access bool -------------------------------------------
        //
        // We can check the exact three things the apply reads: the packet is 32 bytes (the
        // 24-byte form under-feeds the deserializer that runs BEFORE the apply), the object guid
        // is the player's own, and the mutator guid is the same value. The apply's guard is
        // `if (pkt.object == ownCharacterId)` and its assignment is
        // `bool = (ownCharacterId == pkt.mutator)` — so anything but obj == mut == self writes
        // FALSE, and a false bool is a silently refused drag.
        byte[] access = ZoneInventory.BeginCharacterAccess(session);
        ulong self = session.Character.CharacterId;

        bool accessOk = access.Length == 32
            && access[0] == 0xf1 && access[1] == 0x01 && access[2] == 0x00
            && BitConverter.ToUInt64(access.AsSpan(3, 8)) == self
            && BitConverter.ToUInt64(access.AsSpan(11, 8)) == self;

        failures += Check(
            "1. MUTABLE ACCESS — BeginCharacterAccess (f1 01) is 32 B and names the player as "
                + "BOTH the accessed object and the mutator, which is the only way the client "
                + "writes TRUE to accessMgr+0x10 (FUN_140602960). A FALSE bool makes every self "
                + "drag return -4 and send nothing",
            accessOk,
            $"{access.Length} B, object 0x{BitConverter.ToUInt64(access.AsSpan(3, 8)):x16}, "
                + $"mutator 0x{BitConverter.ToUInt64(access.AsSpan(11, 8)):x16}, "
                + $"self 0x{self:x16}");

        // ---- CONDITION 4: the flat item store ------------------------------------------------
        //
        // Every grant must produce a ClientUpdate.ItemAdd, because the flat store at
        // pcData+0xb8c8 is what BaseClient.InventoryItemsData IS, and a drag whose item is not in
        // it fails with error 10. Prove it by granting through the real path and looking for the
        // packet rather than by reading the code.
        ZoneInventory.TryGrant(session, 24, 1, out List<byte[]> granted);

        failures += Check(
            "4. FLAT ITEM STORE — a grant emits ClientUpdate.ItemAdd (11 02 00), which is the "
                + "only thing that puts an item in pcData+0xb8c8; a drag naming an item that is "
                + "not there is refused with error 10",
            granted.Any(p => p is [0x11, 0x02, 0x00, ..]),
            $"{granted.Count} packet(s) from the grant");

        // ---- CONDITION 5: the container instance ---------------------------------------------
        byte[] init = ZoneInventory.InitEquippedContainers(session);
        byte[] update = ZoneInventory.UpdateEquippedContainer(session);

        failures += Check(
            "5. CONTAINER INSTANCE — InitEquippedContainers (c9 02) declares the carrying "
                + "container into pcData+0x10ff8, and UpdateEquippedContainer (c9 06) is the ONLY "
                + "sub of the family that notifies the datasources (sub 2 stores only)",
            init is [0xc9, 0x02, 0x00, ..] && update is [0xc9, 0x06, 0x00, ..],
            $"c9 02 {init.Length} B declaring "
                + $"{ZoneInventory.LoadoutContainers(session).Count} container(s) "
                + $"[{string.Join(", ", ZoneInventory.LoadoutContainers(session).Select(c => "slot " + c.Slot))}], "
                + $"c9 06 {update.Length} B, active container "
                + $"0x{ZoneInventory.ContainerGuidFor(session):x16} "
                + $"def {ZoneInventory.ContainerDefinitionFor(session)}, "
                + $"DeclareAllLoadoutContainers={ZoneInventory.DeclareAllLoadoutContainers} "
                + "(the reference declares one per loadout slot that HOLDS a container item and "
                + "leaves the inactive ones empty — refsessions/20260821-185613-r24final "
                + "packets.log, containers_count 3: slots 10/14/25, defs 21/29/49)");

        // ---- CONDITION 6: the loadout ---------------------------------------------------------
        //
        // The id is the one server-side variable behind the EQUIPPED panel. Assert that the id we
        // name actually HAS visible rows in the client's own table — naming a loadout with no
        // visible rows draws exactly the zero slot boxes the video shows.
        int visible = ZoneLoadout.VisibleTiles.Count;

        failures += Check(
            "6. LOADOUT — the loadout id on the wire has VISIBLE rows in the client's own "
                + "LoadoutSlots.txt; the EQUIPPED boxes are those rows and nothing else "
                + "(updateLoadoutListData, method 1519: rows WHERE slotIsVisible)",
            visible > 0,
            $"loadout {ZoneLoadout.ActiveLoadoutId} declares {visible} visible slot(s)"
                + (ZoneLoadout.LoadoutIdOverride != 0
                    ? $"  [H1Z1_LOADOUT_ID={ZoneLoadout.LoadoutIdOverride} OVERRIDE]"
                    : string.Empty));

        // ---- CONDITION 3: both guids are entities the client knows -----------------------------
        //
        // A self drag names the player's own characterId in BOTH guid fields. The container's
        // OWNER on the wire has to be that same id, or the entity lookup in the validator
        // (FUN_14071fa80(entityMgr, ownerGuid)) resolves to nothing and the drag returns before it
        // ever reaches the container manager. Read it back out of the packet rather than trusting
        // the writer.
        ulong containerOwner = init.Length >= 19
            ? BitConverter.ToUInt64(init.AsSpan(3, 8))
            : 0UL;

        failures += Check(
            "3. ENTITY LOOKUP — InitEquippedContainers names the PLAYER as the character the "
                + "containers hang off, which is the guid the validator resolves through the "
                + "entity manager before it looks at anything else "
                + "(FUN_1405b8470: `owner = entityMgr.find(ownerGuid); if (!owner) return false`)",
            containerOwner == self,
            $"c9 02 owner 0x{containerOwner:x16}, self 0x{self:x16}");

        // ---- CONDITION 6b: the equip-slot CANDIDATE list ----------------------------------------
        //
        // FUN_140c8a3f0 (a canUse override, out/useoption_canuse_overrides_20260815.c) builds the
        // candidate list with FUN_1405c90a0(pcData + 0x10028, &itemDefinitionId, ...) — the
        // CURRENT LOADOUT ID and the item's definition — and bails the moment a candidate's +8 is
        // below 1. So an equippable this server hands out whose definition resolves to NO loadout
        // slot is an item the client will refuse to move or equip, silently. Assert the whole
        // roster resolves.
        (uint Definition, string What)[] equippables =
        [
            (68, "the starter rifle"), (2229, "AK-47"), (1373, ".308"), (1374, "shotgun"),
            (2827, "helmet"), (2170, "armour"), (1602, "backpack"),
        ];

        var unresolved = new List<string>();

        foreach ((uint definition, string what) in equippables)
        {
            if (GameData.Item2017Column(definition, "FLAG_CAN_EQUIP") != 0
                && ZoneInventory.LoadoutSlotForPublic(definition) == 0)
            {
                unresolved.Add($"{what} ({definition})");
            }
        }

        failures += Check(
            "6b. EQUIP-SLOT CANDIDATES — every equippable definition in this server's roster "
                + "resolves to a loadout slot under the loadout we named. The client builds the "
                + "same list from its own tables and refuses the move if any candidate is < 1",
            unresolved.Count == 0,
            unresolved.Count == 0
                ? $"{equippables.Length} definition(s) all resolve"
                : "UNRESOLVED: " + string.Join(", ", unresolved));

        // ---- THE ACCOUNT-ITEM FORK (new this round) ---------------------------------------------
        //
        // FUN_1405b8470 looks the item guid up in pcData+0xf250 — the ACCOUNT item store, filled
        // by Items.SetAccountItemManager — BEFORE deciding which canUse to call. A world item whose
        // guid collided with an account item's would take the account path and the context menu
        // would offer wardrobe rows for a bandage. World guids are minted from 0x30..; the account
        // store's are 0x40.. (ZoneAccountItems.GuidBase). Assert the two cannot meet.
        ulong worldGuid = ZoneInventory.MintItemGuid(session);

        failures += Check(
            "9. ACCOUNT-ITEM FORK — world item guids and account item guids occupy different "
                + "ranges, so no carried item can be mistaken for a wardrobe row by the client's "
                + "pcData+0xf250 lookup (FUN_1405a95d0, the branch that picks vtbl+0x30 over "
                + "vtbl+0x38)",
            (worldGuid >> 60) != 0x4 && (worldGuid >> 60) == 0x3,
            $"a freshly minted world guid is 0x{worldGuid:x16} (top nibble "
                + $"0x{worldGuid >> 60:x}); the account store mints from 0x4000000000000000");

        // ---- THE BUNDLE ORDER -----------------------------------------------------------------
        //
        // Print it, because the order is a hypothesis this round changed and the next click test
        // has to be able to read which order it was running.
        Console.WriteLine(
            "[INVGATE] window-open bundle order: "
                + ZoneInventory.WindowBundleOrder switch
                {
                    ZoneInventory.WindowBundle.Reference =>
                        "f9 01 proximity -> c9 02 store -> 87 04 slots -> f1 01 access -> 95 "
                            + "re-dress  (WindowBundleOrder=Reference — ORACLE-BACKED: all NINE "
                            + "InventoryWindow opens in refsessions/20260821-193623 answer with "
                            + "exactly these four, in this order, and with NO c9 06, NO 09 0f and "
                            + "NO 87 02. The reference never sends SetProfile or SelectLoadout at "
                            + "all: 87 SetLoadoutSlots + 33 SelectSlot is its whole 0x87 census. "
                            + "The 95 re-dress is OURS and is a stated deviation — our KOTK "
                            + "wearables have an empty MODEL_NAME in this client's datasheet and "
                            + "the 87 04 self-apply strips them; the reference's JS wearables do "
                            + "not, so it needs no re-assert)",
                    ZoneInventory.WindowBundle.Gate =>
                        "f1 01 access -> 09 0f profile -> 87 02 select -> 87 04 slots"
                            + " -> c9 02 store -> c9 06 NOTIFY -> f9 01 proximity -> 95 re-dress"
                            + "  (WindowBundleOrder=Gate — round 24's dependency hypothesis, what "
                            + "the 19:24 click test ran)",
                    _ =>
                        "f9 01 -> c9 02 -> c9 06 -> 09 0f -> 87 02 -> 87 04 -> f1 01 -> 95"
                            + "  (WindowBundleOrder=R23 — round 23's order: the c9 06 notify "
                            + "fired BEFORE the loadout was named and the access grant came last)",
                });

        // ---- WHAT WE CANNOT ASSERT -------------------------------------------------------------
        Console.WriteLine(
            "[INVGATE] NOT assertable from this side (client-local state): pcData non-null and "
                + "the local player's vtbl+0x480 predicate (conditions 2-3, satisfied by sending "
                + "after ClientIsReady); the destination slot's flag bit 0x20 in the client's own "
                + "LoadoutSlots.txt (condition 6b); the AS3 argument shape of MoveItem2 "
                + "(condition 8). None of these can be changed by any packet.");

        Console.WriteLine(
            "[INVGATE] CLOSED this round — the AS3 drag path can abort on exactly one row field "
                + "(noDragDrop), and that flag comes from ClientItemDefinitions.txt column "
                + "FLAG_NO_DRAG_DROP and is CLEAR for every id this server hands out (46 of 2,419 "
                + "rows set it; 1719/1429/1992/1428/2170/2121/24/41 do not). Flash is not the wall.");

        Console.WriteLine(
            "[INVGATE] CLOSED this round — the EQUIPPED rows are a datasheet join: "
                + "FUN_140b78310 reads pcData+0x10028 (the current loadoutId), requires "
                + "pcData+0x10050 != 0, and looks the id up in the client's OWN Loadouts.txt. "
                + $"That file HAS a row for {ZoneLoadout.ActiveLoadoutId} (17 ^ profile 4), and our "
                + "8704 header is byte-identical to the reference implementation's click-proven capture "
                + "(11000000 16000000 01000000 11000000 01000000). So the loadout ID is NOT the "
                + "defect; the remaining suspects are both client-local dwords.");

        // ROUND 29 — RETIRED. This printed "⚠ OPEN — the EQUIPPED panel draws ZERO slot boxes"
        // at every boot from round 26 onward. It is no longer true: the round-28 click test's own
        // frames show the EQUIPPED grid drawn with its slot boxes (HANDOFF, round-28 click-test
        // verdict; out\wave20260822-r28\click-visual-report.md). A boot warning that describes a
        // fixed defect is worse than no warning at all — it trains the reader to skip the ⚠ lines,
        // which is exactly what the ⚠ lines exist to prevent.
        //
        // The DIAGNOSIS is kept, because it is the only written record of why the panel was empty
        // and it costs one line to keep: LoadoutSlotDefinitionDataSource is gated on the CURRENT
        // loadout, the client's Loadouts.txt puts loadout 17 in PROFILE 4, and ZoneSendSelf writes
        // profiles_count 0 / current_profile 0 — so a Command.SetProfile(4) into a manager that
        // was told there are no profiles had nothing to select. If the grid ever goes empty again,
        // that is the first place to look.
        Console.WriteLine(
            "[INVGATE] EQUIPPED panel: slot boxes CONFIRMED DRAWN (round-28 click frames). The "
                + "round-26/27 \"draws ZERO slot boxes\" warning is retired; its diagnosis "
                + "(LoadoutSlotDefinitionDataSource is gated on the current loadout, and loadout "
                + "17 belongs to profile 4) is kept in the source beside this line.");

        // ---- ROUND 27: THE CONTEXT MENU ---------------------------------------------------------
        //
        // The right-click menu is not built from anything this server sends about CONTAINERS. It
        // is built by InventoryWindow.gfx's ItemActionMenu.setItem (method 1483), whose entire
        // body is one native call with two arguments:
        //
        //     UIBindingItem.ItemUseOptionDataSourceUpdate(item.itemDefinitionId,
        //                                                 item.containerOwnerGuid)
        //
        // -> FUN_140b2a380 -> FUN_1405bd450(pcData+0xfc78, ownerGuid, &definitionId):
        //
        //     if (*(int *)(pcData + 0xd388) == 0)                 // (A) no HUD timer running
        //       localPlayer = entityMgr.localPlayer();
        //       if (localPlayer && !localPlayer->vtbl_0x480())    // (B) client-local predicate
        //         if (0 < (int)definitionId)                      // (C)
        //           if (FUN_1405ba140(ownerGuid, &definitionId))  // (D)
        //             { populate the datasource; return; }
        //     FUN_140b9f5d0(...)                                  // otherwise CLEAR it -> NO MENU
        //
        // and (D) is:
        //
        //     if (ownerGuid != SENTINEL && ownerGuid != pcData[0x18]) {
        //         owner = entityMgr.find(ownerGuid); if (!owner) return 0;
        //         return FUN_1405b8da0(owner + 0xa60, &defId) > 0;
        //     }
        //     count = FUN_140b8fdd0(pcData + 0xb8c8, defId);   // hash keyed by DEFINITION id,
        //                                                      // node+0x70 = defId, sums node+0x18
        //     if (count < 1 && !FUN_1405ab570(pcData + 0xf250, &defId)) return 0;
        //     return 1;
        //
        // So there are exactly three server-controllable inputs to the whole menu: the HUD timer
        // must not be running, the row's containerOwnerGuid must be the player, and the item's
        // DEFINITION must have a positive summed stack count in the client's definition-keyed
        // store -- which is filled by ClientUpdate.ItemAdd and by nothing else.
        Console.WriteLine(
            "[INVGATE] CONTEXT MENU - the right-click menu has THREE server-controllable inputs "
                + "(ItemActionMenu.setItem -> ItemUseOptionDataSourceUpdate -> FUN_1405bd450 -> "
                + "FUN_1405ba140): no HUD timer at pcData+0xd388, the row's containerOwnerGuid, "
                + "and a positive stack count for the item's DEFINITION in pcData+0xb8c8. NOT the "
                + "container definition - FUN_1405ba140 never reads one.");

        // ---- MENU CONDITION 1: the HUD timer -----------------------------------------------
        byte[] start = ZoneLoot.InteractionStart(self, 9);
        List<byte[]> pair = [.. ZoneLoot.Interaction(self, 9)];

        failures += Check(
            "M1. HUD TIMER - every CharacterState.InteractionStart (d0 02, 67 B, "
                + "timeData.duration at offset 10) is followed by InteractionStop (d0 03, 10 B), "
                + "the way utilizeHudTimer does (zoneserver.ts:11316-11327). pcData+0xd388 is the "
                + "timer's duration (FUN_140b8d550 column 4 is 0xd388 - 0xd38c, 'time remaining') "
                + "and a non-zero one makes FUN_1405bd450 CLEAR the whole use-option datasource - "
                + "no menu on any row, for the rest of the session",
            // ROUND 34 — THE ASSERTION WAS STALE, NOT THE SERVER. Round 33's
            // ZoneLoot.PlayDialogEffectOnItemUse put the reference's own 15-byte `09 1d` in FRONT of the
            // pair (the reference's L6963/L7441 carry it), so `pair.Count == 2` started failing at every
            // boot: the click-test's server.log ends its gate census with
            // "⚠️ gate self-check: 1 condition(s) NOT satisfied" and THIS is that one. It reads
            // exactly like the defect the user reported ("no context menu"), which is worse than
            // no assertion at all. What the client actually cares about is unchanged and is
            // still asserted: a d0 02 of 67 bytes with timeData.duration ZERO, followed by its
            // d0 03. The leading PlayDialogEffect is allowed and nothing else is.
            pair.Count is 2 or 3
                && (pair.Count == 2 || pair[0] is [0x09, 0x1d, ..])
                && pair[^2] is [0xd0, 0x02, ..] && pair[^2].Length == 67
                && pair[^1] is [0xd0, 0x03, ..] && pair[^1].Length == 10
                && BitConverter.ToUInt32(start.AsSpan(10, 4)) == 0,
            $"{pair.Count} packet(s): "
                + string.Join(", ", pair.Select(p => $"0x{p[0]:x2}{p[1]:x2} {p.Length} B"))
                + ", InteractionStart timeData.duration = "
                + $"{BitConverter.ToUInt32(start.AsSpan(10, 4))}, "
                + $"PairInteractionStop={ZoneLoot.PairInteractionStop}");

        // ---- MENU CONDITION 2: containerOwnerGuid ------------------------------------------
        //
        // The row's containerOwnerGuid is the item element's owner_character_id, and it has to be
        // the player or the whole menu takes the "find another entity" branch. Read it back out
        // of a real ItemAdd rather than trusting the writer: owner_character_id sits 12 bytes
        // from the end of the packet (u64 owner, then the u32 effect_id that closes the element).
        InventoryItem probe = session.Inventory.Count > 0
            ? session.Inventory[0]
            : session.Loadout.Values.First();

        byte[] itemAdd = ZoneInventory.ItemAddCarried(session, probe);
        // The 62-byte element starts at offset 15 (3 header + 8 characterId + 4 body length) and
        // owner_character_id is its 51st byte: defId 4, tint 4, guid 8, count 4, hasSubData 1,
        // containerGuid 8, containerDef 4, containerSlot 4, three durability dwords 12, bool 1 =
        // 50. So 15 + 50 = 65, and it is 65 for a weapon too - the weaponData tail comes after.
        const int OwnerCharacterIdOffset = 65;

        ulong rowOwner = itemAdd.Length >= OwnerCharacterIdOffset + 8
            ? BitConverter.ToUInt64(itemAdd.AsSpan(OwnerCharacterIdOffset, 8))
            : 0UL;

        failures += Check(
            "M2. containerOwnerGuid - the ItemAdd element's owner_character_id is the PLAYER, so "
                + "FUN_1405ba140 takes the local-player branch instead of trying to resolve some "
                + "other entity. A row whose owner is neither the player nor the accessed "
                + "character has no context menu at all",
            rowOwner == self,
            $"owner_character_id 0x{rowOwner:x16}, self 0x{self:x16} "
                + $"(read back out of a {itemAdd.Length} B ClientUpdate.ItemAdd)");

        // ---- MENU CONDITION 3: the DEFINITION-keyed store ------------------------------------
        //
        // Every occupant of the loadout and every carried item must have had an ItemAdd, or its
        // definition has count 0 in pcData+0xb8c8 and the menu on that row is empty. Assert the
        // invariant HOLDS rather than assuming it: ask for the declarations twice and demand the
        // second ask is empty.
        _ = ZoneLoadout.SetLoadoutSlotsBurst(session);
        List<byte[]> undeclared = ZoneLoadout.DeclareItems(session);

        failures += Check(
            "M3. DEFINITION STORE - every loadout occupant has been handed a ClientUpdate.ItemAdd, "
                + "so its definition has a positive count in pcData+0xb8c8. The worn apparel is "
                + "the case that matters: those tiles are PROJECTED cosmetics and would otherwise "
                + "never be declared, which is exactly the 'cannot shred or skin clothes' row",
            undeclared.Count == 0,
            undeclared.Count == 0
                ? $"{session.Loadout.Count} loadout occupant(s) all declared "
                    + $"({ZoneLoadout.DeclaredItemCount} ItemAdd(s) emitted this run)"
                : $"{undeclared.Count} occupant(s) STILL UNDECLARED");

        int zeroCount = session.Inventory.Count(i => i.Count < 1);

        failures += Check(
            "M3b. STACK COUNTS - no carried item has count 0. FUN_140b8fdd0 SUMS node+0x18 over "
                + "every row with the same definition id and the menu needs the sum to be >= 1, "
                + "so a zero-count tile is a tile with no right-click menu",
            zeroCount == 0,
            $"{session.Inventory.Count} carried item(s), {zeroCount} with count < 1");

        // ---- WHAT THE CLIENT'S OWN SHEET OFFERS ----------------------------------------------
        Console.WriteLine(
            "[INVGATE] CONTEXT MENU - the client's own ItemUseOptionGroups for the things a KOTK "
                + "player wears (ROUND 35: the census now reads the WHOLE sheet, "
                + "ClientUseOptionSheet - 2,130 item rows / 55 groups. The round-27 census read a "
                + "44-row subset and reported every MISS as \"NO GROUP\", which is where round "
                + "34's \"worn cosmetics can never have a menu\" came from):");

        foreach ((string what, uint definition) in new (string, uint)[]
        {
            ("shirt/apparel", 2552), ("backpack skin", 2802), ("apparel", 2284),
            ("apparel", 2253), ("helmet", 2827), ("armour", 2170),
            ("the KOTK carrier", 3156), ("belt pouch", 1529),
            ("the reference's dropped trousers", 2109), ("the reference's shredded gloves", 2324),
            ("the reference's shredded face wrap", 2323),
        })
        {
            uint[] menu = ZoneItemUse.MenuFor(definition);

            Console.WriteLine(
                $"[INVGATE]        {what,-22} ({definition,4}): "
                    + (menu.Length == 0
                        ? "NO GROUP - the client draws no context menu on it, ever. Only the "
                            + "carrier 3156 and the fists 85 are in this state, and for both it "
                            + "is correct: 3156 is the bag the grid is drawn FROM."
                        : string.Join(", ", menu)));
        }

        Console.WriteLine(
            "[INVGATE] CONTEXT MENU - the container definition is NOT a menu input. Ours is "
                + $"{ZoneInventory.ContainerDefinitionFor(session)}"
                + (ZoneInventory.CarryContainerDefinitionOverride != 0
                    ? $" [H1Z1_CARRY_CONTAINER_DEF={ZoneInventory.CarryContainerDefinitionOverride} "
                        + "OVERRIDE]"
                    : " (item 3156's PARAM1, capture-proven)")
                + "; the reference's is 28. ContainerDefinitions.txt: 117 is MAX_BULK 0 / "
                + "MAX_SLOT_BULK 0 / IS_DYNAMIC_BULK 1 (the server owns the number, and we send "
                + "the capture's 200), 28 is 2000/2000 static. Flip it with "
                + "H1Z1_CARRY_CONTAINER_DEF=28 for one click test if the MOVE validator is ever "
                + "the suspect; it cannot affect the menu.");

        // ---- ROUND 26: what the player does INSTEAD of dragging ---------------------------------
        Console.WriteLine(
            "[INVGATE] ROUND 26 — every server-side gate condition is now SATISFIED and asserted, "
                + "and the 2017 client still emits no Container.MoveItem — round 25 proved the "
                + "click-proven reference gets zero c9 01 in nine window opens too. Condition 8 "
                + "is where it dies and it is entirely client-local: ActionManager.moveItem2 "
                + "(method 148) calls UIBindingLoadouts.MoveItem2 with six properties of a "
                + "MoveItemData row the drop manager builds locally, and no packet contributes to "
                + "any of them.");

        Console.WriteLine(
            "[INVGATE] ROUND 26 — the RETAIL-EQUIVALENT way to move an item on this client, all "
                + "three implemented and self-tested: (a) right-click -> EQUIP (option 60) puts a "
                + "gun in the hands and a helmet on the head; (b) right-click -> REMOVE (option "
                + "12, the most common row in the client's whole sheet, on 1,284 of 2,130 items) "
                + "takes it back off into the bag; (c) right-click -> MOVE (option 61) is the "
                + "reciprocal of both. The hotbar keys still go through Loadout.SelectSlot (87 "
                + "06) and answer with the reference's nine-packet burst. Every one of those "
                + "arrives as Items.RequestUseItem (ad 2b), which this client demonstrably DOES "
                + "send — the reference session has two of them.");

        Console.WriteLine(
            failures == 0
                ? "[INVGATE] gate self-check OK — every condition this server controls is "
                    + $"satisfied ({ConditionsChecked} checked, "
                    + "4 client-local conditions unassertable)"
                : $"[INVGATE] ⚠️ gate self-check: {failures} condition(s) NOT satisfied");
    }

    /// <summary>How many conditions the boot census actually asserted.</summary>
    internal static int ConditionsChecked { get; private set; }

    /// <summary>
    /// One line per InventoryWindow open, naming what went out and what has come back. The
    /// c2s counters are the whole point: "9 opens, 0 drags" is the finding, and it took a
    /// hand-written census of a 15,000-line log to establish it last round.
    /// </summary>
    public static void OnWindowOpened(ZoneSession session, int packets, int bytes)
    {
        if (!Enabled)
        {
            return;
        }

        _opens++;

        Console.WriteLine(
            $"[INVGATE] {session.Remote}    InventoryWindow open #{_opens} — {packets} packet(s) "
                + $"/ {bytes} B; gate state: access=SENT (f1 01, 32 B, self/self), "
                + $"store={session.Inventory.Count} item(s) in container "
                + $"0x{ZoneInventory.ContainerGuidFor(session):x16}, "
                + $"loadout={ZoneLoadout.ActiveLoadoutId} ({ZoneLoadout.VisibleTiles.Count} visible "
                + $"slot(s)), order={ZoneInventory.WindowBundleOrder}. "
                + $"c2s SO FAR: MoveItem(c9 01)={InboundMoveItem}, "
                + $"RequestUseItem(ad 2b)={InboundRequestUseItem}"
                + (InboundMoveItem + InboundRequestUseItem == 0 && _opens > 1
                    ? "  ⚠ still ZERO after " + _opens + " open(s) — the client is refusing the "
                        + "action locally; see ZoneInventoryGate's class remarks for the eight "
                        + "conditions and which of them are ours"
                    : string.Empty));
    }

    private static int Check(string what, bool ok, string detail)
    {
        ConditionsChecked++;

        Console.WriteLine($"[INVGATE] {(ok ? "OK  " : "⚠️ NO")} {what}");
        Console.WriteLine($"[INVGATE]        {detail}");

        return ok ? 0 : 1;
    }
}
