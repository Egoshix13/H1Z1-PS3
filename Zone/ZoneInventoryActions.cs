using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// The CLIENT-INITIATED half of the inventory: equip, unequip, move, use — and the small public
/// surface the combat agent asked for.
///
/// <para>
/// <b>Why it is a second file and not more of <see cref="ZoneInventory"/>.</b> ZoneInventory is
/// the WRITER side: it owns the byte layouts and the three packets the capture proved. Everything
/// here is a client REQUEST being served, has no captured bytes behind it at all (the capture
/// contains zero c2s inventory packets — the recorded player never opened their window), and is
/// ported from the reference's handlers with its packer as the oracle. Keeping the proven writers
/// and the unproven request handling in separate files means a regression in one is not a
/// regression in the other, and the off-switch below turns this whole surface off without
/// touching a byte of what already works.
/// </para>
///
/// <para>
/// <b>The reference's equip sequence</b>, which every method here ends on
/// (<c>equipItem</c>, basefullcharacter.ts:291-440, and byte-proven eight times over in the
/// capture — <c>out/wave20260820/inventory_layouts.md</c> §0):
/// </para>
/// <code>
///   ClientUpdate.ItemDelete             11 04 00   drop the client's old view of the guid
///   Container.UpdateEquippedContainer   c9 06 00   the bag it LEFT, now one item shorter
///   ClientUpdate.ItemAdd                11 02 00   hand it back, into container def 101
///   Loadout.SetLoadoutSlots             87 04      the loadout model
///   Equipment.SetCharacterEquipmentSlot 95 02      the VISUAL, and LAST  ← law 3
/// </code>
/// </summary>
internal static class ZoneInventoryActions
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the client can equip, unequip, move and use items.
    /// False: every inbound inventory request is logged and ignored, which is exactly the
    /// pre-round-21 server (it had no handlers at all).
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): equipping a WEAPON from the grid makes it the current
    /// loadout slot, which renders it in the hand (equipment slot 7). False: the weapon goes to
    /// its loadout slot but the character keeps holding whatever they held, so it appears slung.
    ///
    /// <para>
    /// This is the same mechanism as <c>ZoneInventory.LoadoutForkEnabled</c> — which is OFF —
    /// and it is separately switched because it is a DIFFERENT risk. The fork fires on PICKUP,
    /// unasked, for whatever the player happens to walk over; this fires only when the player
    /// deliberately clicks Equip on an item they are already carrying. Both go through the same
    /// weapon-definition gate (<see cref="ZoneWeaponDefinitions.ShippedWeaponDefinitionIds"/>),
    /// which is what stops a <c>CreateItem</c> for weapon 6 — the definition the client does not
    /// have and the stall that wiped the wardrobe twice. An item that fails the gate is refused
    /// with a chat-visible log line rather than equipped.
    /// </para>
    /// </summary>
    internal static readonly bool WeaponIntoHands = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 34 (default ON = the reference implementation's behaviour). THE "CANNOT DRAG CLOTHES
    /// OFF" FIX.</b>
    ///
    /// <para>
    /// True: taking a worn item off — the client's own <c>RemoveItem</c> (option 12) and
    /// <c>MoveItem</c> (option 61), which are the only ways this client can move an equipped
    /// thing into the bag — ends with the reference implementation's unequip tail:
    /// </para>
    /// <code>
    ///   11 04  ItemDelete                     (TryRemove's half, already sent)
    ///   11 02  ItemAdd                        the item reappears as a bag row
    ///   c9 06  UpdateEquippedContainer        the grid repaints
    ///   87 04  SetLoadoutSlots                the loadout row is now empty
    ///   a1 05  SetActivatableAbilityManager   rebuilt without that item's ability
    ///   95 03  UnsetCharacterEquipmentSlot    THE ATTACHMENT COMES OFF THE CHARACTER
    /// </code>
    /// <para>
    /// False: rounds 22-33 — everything above except the last two packets.
    /// </para>
    /// <para>
    /// <b>Evidence.</b> <c>out\wave20260822-admin\weapons-items-report.md</c> §4, decoded from
    /// <c>packets_1119_53544.log</c>: "At an UNEQUIP/drop the order is <c>SetLoadoutSlots → a105
    /// → UnsetEquipmentSlot(9503)</c>". Round 33 gave the DROP path exactly that tail
    /// (<c>ZoneLoot.CapturedDropChain</c>) and called it the "cannot drop the last gun" fix; the
    /// UNEQUIP path — the same three server states, reached from a different menu row — was never
    /// given it. So this server moved the plate into the bag, rebuilt the loadout, and left the
    /// client believing the attachment was still on the body: <b>you take your armour off and you
    /// are still wearing it</b>, which is the user's "can't drag off clothes".
    /// </para>
    /// <para>
    /// The attachment slot is now read back off <see cref="ZoneSession.Outfit"/> <b>by guid</b>,
    /// the way <c>ZoneLoot.Drop</c> reads it, instead of being re-derived from
    /// <c>ACTIVE_EQUIP_SLOT_ID</c>. Those two disagree for anything the skin transfer touched
    /// (the attachment keeps the LOOTED definition id but not necessarily its sheet slot), and a
    /// silent disagreement here leaves a ghost attachment nothing can ever remove.
    /// </para>
    /// <para>
    /// <b>ROUND 35 correction.</b> This paragraph used to say the worn KOTK cosmetics were "still
    /// refused" because their definitions have "no use-option group at all". They all have one —
    /// the sentence came from a 44-row subset of the sheet, not the sheet. Group 4 offers Shred,
    /// Drop, Remove and Move on the shirt, the trousers, the gloves, the mask and the pouch, and
    /// the reference implementation's capture shows him using two of those rows on worn items. The unequip refusal
    /// below is now behind <c>ZoneItemUse.ClothesDropShred</c>; the fists and the carrier keep
    /// theirs, which is the whole of what the client really cannot offer.
    /// </para>
    /// </summary>
    internal static readonly bool ReferenceUnequipDrag = true;

    // ---- equip ------------------------------------------------------------------------------

    /// <summary>
    /// Equips a carried item into a loadout slot — the context menu's "Equip" and the drag onto a
    /// loadout slot both land here.
    /// </summary>
    /// <param name="requestedSlot">The slot the client named, or 0 to let the item's ITEM_CLASS
    /// choose one the way <c>getLoadoutSlot</c> does.</param>
    public static bool TryEquip(
        ZoneSession session, ulong itemGuid, uint requestedSlot, out List<byte[]> packets)
    {
        packets = [];

        if (!Enabled)
        {
            return false;
        }

        int index = session.Inventory.FindIndex(i => i.Guid == itemGuid);

        // ROUND 22 — the item may ALREADY be in a loadout slot. Dragging a rifle from weapon slot
        // 1 to weapon slot 2 is a MoveItem with the loadout container guid, and until now it fell
        // through here as "not in the bag" and did nothing. A KOTK weapon can never be in the bag
        // at all (BULK 1500 against a 200-bulk carrier), so loadout-to-loadout is the ONLY way to
        // rearrange guns.
        uint fromLoadoutSlot = 0;

        if (index < 0)
        {
            foreach ((uint candidate, InventoryItem equipped) in session.Loadout)
            {
                if (equipped.Guid == itemGuid && !equipped.Projected)
                {
                    fromLoadoutSlot = candidate;
                    break;
                }
            }

            if (fromLoadoutSlot == 0)
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    equip 0x{itemGuid:x16} — not in the bag "
                        + $"({session.Inventory.Count} carried) and not in any loadout slot; a "
                        + "stale guid");
                return false;
            }
        }

        InventoryItem item = index >= 0
            ? session.Inventory[index]
            : session.Loadout[fromLoadoutSlot];
        uint definitionId = item.ItemDefinitionId;

        if (GameData.Item2017Column(definitionId, "FLAG_CAN_EQUIP") == 0)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    equip item {definitionId} — FLAG_CAN_EQUIP is 0, "
                    + "the client should not have offered Equip; refusing");
            return false;
        }

        // Only REAL occupants block a slot. A projected cosmetic tile is a picture, and a looted
        // backpack must be allowed to take slot 12 from the wardrobe's backpack model.
        var occupied = new HashSet<uint>(
            session.Loadout.Where(kv => !kv.Value.Projected).Select(kv => kv.Key));

        uint slot = requestedSlot != 0
            ? requestedSlot
            : ZoneInventory.LoadoutSlotForPublic(definitionId, occupied);

        if (slot == 0 || slot == ZoneLoadout.FistsLoadoutSlot)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    equip item {definitionId} — no loadout-"
                    + $"{ZoneLoadout.ActiveLoadoutId} slot (resolved {slot}); FISTS is never a "
                    + "destination. Refusing");
            return false;
        }

        bool weapon = ZoneInventory.IsWeapon(definitionId);

        // THE GATE THAT COST TWO ROUNDS. A weapon whose PARAM1 names a weapon definition this
        // server does not ship makes the client's ClientPlayerItemManager::CreateItem fail
        // SILENTLY and desync — the wardrobe empties and the session can stall. Refuse loudly
        // instead; the item stays safely in the bag.
        if (weapon)
        {
            uint weaponDefinitionId = GameData.Item2017Column(definitionId, "PARAM1");

            if (!ZoneWeaponDefinitions.ShippedWeaponDefinitionIds.Contains(weaponDefinitionId))
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    ⚠️ equip weapon {definitionId} needs weapon "
                        + $"definition {weaponDefinitionId}, which this server does not ship "
                        + $"({string.Join(",", ZoneWeaponDefinitions.ShippedWeaponDefinitionIds)})"
                        + " — REFUSED. Equipping it would make CreateItem fail silently and take "
                        + "the wardrobe with it (2026-08-15, 2026-08-20).");
                return false;
            }
        }

        // ROUND 22. Equipping into the CARRY slot swaps the bag itself — a bigger backpack. The
        // whole carried grid moves with it (every item element writes its containerGuid from
        // ContainerGuidFor at send time, so they all re-point at the new bag automatically), and
        // the client has to be told with a fresh InitEquippedContainers because the container GUID
        // changed, not just its contents.
        bool swappingTheBag = ZoneInventory.IsContainerItem(definitionId)
            && (slot == ZoneInventory.ContainerLoadoutSlotId
                || slot == ZoneInventory.ContainerLoadoutSlotFor(session)
                || ZoneInventory.LoadoutSlotForPublic(definitionId) == slot);

        // The item that is already there comes off first, into the bag, so nothing is destroyed by
        // an equip. The reference does the same (equipContainerItem's displaced-item path).
        if (session.Loadout.TryGetValue(slot, out InventoryItem? displaced))
        {
            session.Loadout.Remove(slot);

            if (displaced.Projected)
            {
                // A PROJECTION of a worn cosmetic — the client was never handed an ItemAdd for it,
                // so there is nothing to delete and nothing to put in the bag. It simply stops
                // being listed once the real item takes the slot.
                Console.WriteLine(
                    $"[INV] {session.Remote}    equip covers the projected cosmetic tile "
                        + $"{displaced.ItemDefinitionId} in loadout slot {slot}");
            }
            else if (swappingTheBag)
            {
                // The old bag cannot be put inside itself, and it cannot be left in the loadout.
                // It is deleted, loudly — a KOTK starter satchel being thrown away when a real
                // backpack is found. (BULK 9999 means it would never fit in the new bag anyway.)
                packets.Add(ZoneInventory.ItemDeleteFor(session, displaced.Guid));

                Console.WriteLine(
                    $"[INV] {session.Remote}    equip REPLACES the carrying container: item "
                        + $"{displaced.ItemDefinitionId} guid=0x{displaced.Guid:x16} discarded "
                        + $"for item {definitionId}");
            }
            else
            {
                session.Inventory.Add(displaced);
                displaced.ContainerSlotId = ZoneInventory.ContainerSlotFor(session.Inventory.Count - 1);

                Console.WriteLine(
                    $"[INV] {session.Remote}    equip displaces item {displaced.ItemDefinitionId} "
                        + $"from loadout slot {slot} back into the bag");
            }
        }

        if (index >= 0)
        {
            session.Inventory.RemoveAt(index);
            ZoneInventory.Renumber(session);
        }
        else
        {
            session.Loadout.Remove(fromLoadoutSlot);

            if (session.CurrentLoadoutSlot == fromLoadoutSlot)
            {
                session.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;
            }
        }

        item.ContainerSlotId = slot;
        session.Loadout[slot] = item;

        // WHAT PUTS IT IN THE HAND. equipItem picks ACTIVE_EQUIP_SLOT_ID (7 / RHAND for every
        // weapon) only when the loadout slot being filled IS the character's current slot;
        // otherwise it picks a passive slot and the weapon hangs on the back. The reference's own
        // EQUIP branch sets currentLoadoutSlot first for exactly this reason
        // (zonepackethandlers.ts:2987-3036).
        bool intoHands = weapon && WeaponIntoHands;

        if (intoHands)
        {
            session.CurrentLoadoutSlot = slot;
        }

        uint equipmentSlot = intoHands
            ? GameData.Item2017Column(definitionId, "ACTIVE_EQUIP_SLOT_ID")
            : ZoneInventory.RenderEquipmentSlotFor(definitionId, slot);

        if (equipmentSlot == 0)
        {
            equipmentSlot = ZoneInventory.RenderEquipmentSlotFor(definitionId, slot);
        }

        string modelName = GameData.ModelNameOf(definitionId);

        packets.Add(ZoneInventory.ItemDeleteFor(session, itemGuid));
        packets.Add(ZoneInventory.ItemAddEquipped(session, item));

        if (swappingTheBag)
        {
            // Sub 2 STORES the new container, sub 6 is the only one that notifies the datasources
            // — both, in that order, exactly as the world-release announce does.
            packets.Add(ZoneInventory.InitEquippedContainers(session));
        }

        packets.Add(ZoneInventory.UpdateEquippedContainer(session));
        packets.Add(ZoneLoadout.SetLoadoutSlots(session));

        // The VISUAL, and only when there is something to show. An attachment with an empty
        // MODEL_NAME is what SetLoadoutSlots' self-apply STRIPS — the half-dressed-login
        // mechanism — so a model-less item is equipped in the model and left off the character.
        if (equipmentSlot != 0 && modelName.Length > 0)
        {
            // ROUND 29 - the same two substitutions the auto-equip path makes, on the path a
            // player takes when he drags a helmet out of the reference's bag instead of walking over it:
            // a gated apparel pick (helmet / pack / plate) transfers onto the base item, and a
            // weapon skin transfers onto a gun going into the hand. Both keep the base item's id.
            var attachment =
                ZoneSkinGating.Reskin(session, equipmentSlot, definitionId, modelName)
                ?? ZoneWardrobe.HeldWeaponSkin(session, equipmentSlot, definitionId)
                ?? new EquipmentAttachment(
                    equipmentSlot, definitionId, 0, modelName,
                    GameData.TextureAliasOf(definitionId));

            // ROUND 35. Same statement as the loot path: the ad23 row for this gun's category,
            // in front of the visual writer, and only when a skin was actually picked.
            if (ZoneWardrobe.WeaponSkinRowFor(session, definitionId) is { } equipSkinRow)
            {
                packets.Add(equipSkinRow);
            }

            int existing = session.Outfit.FindIndex(a => a.Slot == equipmentSlot);
            if (existing >= 0)
            {
                session.Outfit[existing] = attachment;
            }
            else
            {
                session.Outfit.Add(attachment);
            }

            packets.Add(ZoneCharacterEquipment.SetSlot(
                session.Character.CharacterId, item.Guid, attachment,
                session.Character.ModelGender));  // ROUND 22 — dress the wearer's own body

            // ROUND 24 equipment-resend hook (one line). THE LONE 0x9502. SetLoadoutSlots two
            // lines above runs the client-side self-apply that STRIPS every loadout-backed
            // wearable slot; a per-slot 0x9502 then re-adds ONE of them, and the client rebuilds
            // its proxied attachment group from that one entry — which is why the 18:05 session
            // logged 59 "Invalid Attachment Group load" and put the player back in
            // SurvivorMale_Legs_Pants_Underwear.adr / Chest_Bra.adr / Weapon_Empty.adr. The full
            // 0x9501 summary goes LAST, which is law 3 and the reference implementation's capture order
            // (four 0x9502, then one 0x9501). Off-switch:
            // ZoneCharacterEquipment.SuppressIdenticalRedress.
            packets.AddRange(
                ZoneCharacterEquipment.SummaryAfterSlot(session, $"equipped item {definitionId}"));

            ZoneVisibility.Redress(session, $"equipped item {definitionId}");
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    equip item {definitionId} guid=0x{itemGuid:x16} -> "
                + $"loadout slot {slot}, equipment slot {equipmentSlot}"
                + (fromLoadoutSlot != 0 ? $" (from loadout slot {fromLoadoutSlot})" : string.Empty)
                + (intoHands ? " (IN HANDS — current slot set)" : " (passive)")
                + $", {packets.Count} packet(s)");

        return true;
    }

    // ---- unequip ----------------------------------------------------------------------------

    /// <summary>
    /// Takes an item out of a loadout slot and puts it in the bag.
    ///
    /// <para>
    /// <b>The fists trap is handled here and only here.</b> When the slot being emptied is the
    /// one in the character's hand, the reference does not leave the hand empty — it puts FISTS
    /// back (<c>clearEquipmentSlot</c>, zoneserver.ts:9106-9139: "if equipmentSlotId ===
    /// EquipSlots.RHAND, currentLoadoutSlot = FISTS; equipItem(fists)"). Leaving
    /// <c>CurrentLoadoutSlot</c> at a now-empty slot is what makes a character hold an invisible
    /// weapon and stop responding to the fire button.
    /// </para>
    /// </summary>
    public static bool TryUnequip(ZoneSession session, ulong itemGuid, out List<byte[]> packets)
    {
        packets = [];

        if (!Enabled)
        {
            return false;
        }

        uint slot = 0;
        InventoryItem? item = null;

        foreach ((uint candidate, InventoryItem equipped) in session.Loadout)
        {
            if (equipped.Guid == itemGuid)
            {
                slot = candidate;
                item = equipped;
                break;
            }
        }

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    unequip 0x{itemGuid:x16} — not in any loadout slot");
            return false;
        }

        // ROUND 22 GUARD — the same two slots TryRemove refuses. Taking the bag off would leave
        // every carried item pointing at a container guid the client can no longer resolve, and
        // taking the fists off leaves the hand holding nothing at all.
#pragma warning disable CS0162 // const off-switch — ZoneItemUse.ClothesDropShred
        if (item.Projected && !ZoneItemUse.ClothesDropShred)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ unequip REFUSED for item {item.ItemDefinitionId} in "
                    + $"loadout slot {slot} — it is a PROJECTED cosmetic tile, not a real item. "
                    + "Cosmetics come off in the wardrobe, not the inventory.");
            return false;
        }
#pragma warning restore CS0162

        if (slot == ZoneLoadout.FistsLoadoutSlot
            || slot == ZoneInventory.ContainerLoadoutSlotFor(session))
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ unequip REFUSED for loadout slot {slot} — that is "
                    + (slot == ZoneLoadout.FistsLoadoutSlot
                        ? "the FISTS slot"
                        : "the carrying container the whole grid hangs off")
                    + ". Equip a replacement instead.");
            return false;
        }

        uint bulkEach = GameData.ItemColumn(item.ItemDefinitionId, "BULK", 1);
        if (!ZoneInventory.HasBulkSpace(session, (int)bulkEach * Math.Max(item.Count, 1)))
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    unequip item {item.ItemDefinitionId} — NO SPACE: it is "
                    + $"{bulkEach * Math.Max(item.Count, 1)} bulk against "
                    + $"{ZoneInventory.Bulk(session).Used}/{ZoneInventory.Bulk(session).Max} used. "
                    + "For a WEAPON this is not a bug and never will be: every gun in the 2017 "
                    + "sheet is 1500 bulk against a KOTK carrier of 200, which is exactly why "
                    + "loadout slots 1/2/4 exist. Drag it to another weapon slot, or DROP it. The "
                    + "reference answers this with NoSpaceNotification and leaves the item "
                    + "equipped, and so does this.");
            return false;
        }

        // ROUND 34 — READ THE ATTACHMENT BEFORE THE LOADOUT ROW GOES. Same argument as
        // ZoneLoot.Drop's: the outfit entry is keyed off the item, and the resolver below would
        // otherwise return the first FREE slot of the class, which is precisely the one that is
        // not free. Matching on the guid first and the definition second is what survives the
        // skin transfer (ZoneSkinGating.Reskin keeps the LOOTED definition id on the attachment).
        int attached = session.Outfit.FindIndex(
            a => (a.ItemGuid != 0 && a.ItemGuid == item.Guid)
                || a.ItemDefinitionId == item.ItemDefinitionId);

        uint attachmentSlot = attached >= 0 ? session.Outfit[attached].Slot : 0;

        // ROUND 35 — read the hand BEFORE the loadout row goes, for the same reason ZoneLoot.Drop
        // does: the line below sends currentLoadoutSlot back to FISTS and after that nothing can
        // tell a drawn gun from a slung one. See ZoneHandReset.DropResetsSelfStance.
        uint handBefore = session.CurrentLoadoutSlot;

        session.Loadout.Remove(slot);
        session.Inventory.Add(item);
        item.ContainerSlotId = ZoneInventory.ContainerSlotFor(session.Inventory.Count - 1);

        // The hand. See the remarks — an empty current slot is worse than fists.
        if (session.CurrentLoadoutSlot == slot)
        {
            session.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;
        }

        // The attachment has to come off the rendered outfit too, or the next full
        // SetCharacterEquipment puts the item back on the character.
        if (attached >= 0)
        {
            session.Outfit.RemoveAt(attached);
        }
        else
        {
            // Round 22-33's resolver, kept as the fallback for an item that never made it into
            // the outfit (a quick-slot consumable, a gun that was slung but never drawn).
            uint sheetSlot = GameData.Item2017Column(item.ItemDefinitionId, "ACTIVE_EQUIP_SLOT_ID");
            session.Outfit.RemoveAll(a =>
                a.Slot == sheetSlot && a.ItemDefinitionId == item.ItemDefinitionId);
        }

        packets.Add(ZoneInventory.ItemDeleteFor(session, itemGuid));
        packets.Add(ZoneInventory.ItemAddCarried(session, item));
        packets.Add(ZoneInventory.UpdateEquippedContainer(session));
        packets.Add(ZoneLoadout.SetLoadoutSlots(session));

        // ROUND 34 — THE TAIL THAT MAKES THE CLOTHES ACTUALLY COME OFF. See ReferenceUnequipDrag
        // for the capture line: the reference's unequip is 87 04 -> a1 05 -> 95 03, and this server sent
        // neither of the last two, so the client kept the attachment on the body.
#pragma warning disable CS0162 // const off-switch
        if (ReferenceUnequipDrag)
        {
            packets.Add(ZoneAbilities.SetActivatableAbilityManager(session));

            // ROUND 35 — the same fallback as ZoneLoot.Drop's: a weapon taken out of the slot the
            // hand was on occupied RHAND whether or not the outfit had a row for it.
            if (attachmentSlot == 0 && slot == handBefore)
            {
                attachmentSlot = ZoneCharacterEquipment.SlotRHand;
            }

            if (attachmentSlot != 0)
            {
                packets.Add(ZoneCharacterEquipment.UnsetSlot(
                    session.Character.CharacterId, attachmentSlot));

                // ROUND 35 — and the fists go back into the hand. See ZoneHandReset: emptying
                // RHAND without re-equipping loadout slot 7 leaves the client with no attachment
                // there at all, and it keeps the last weapon's animation set.
                packets.AddRange(
                    ZoneHandReset.FistsBackInHand(session, attachmentSlot, "an unequip"));
            }
        }
#pragma warning restore CS0162

        ZoneVisibility.Redress(session, $"unequipped item {item.ItemDefinitionId}");

        Console.WriteLine(
            $"[INV] {session.Remote}    unequip item {item.ItemDefinitionId} guid=0x{itemGuid:x16} "
                + $"from loadout slot {slot} -> bag slot {item.ContainerSlotId}"
                + (session.CurrentLoadoutSlot == ZoneLoadout.FistsLoadoutSlot
                    ? ", hand back to FISTS"
                    : string.Empty)
                + (ReferenceUnequipDrag && attachmentSlot != 0
                    ? $", ReferenceUnequipDrag: + a1 05 + 95 03 UnsetCharacterEquipmentSlot"
                        + $"({attachmentSlot}) — the attachment comes OFF the body"
                    : ReferenceUnequipDrag
                        ? ", no attachment was on the body (nothing to unset)"
                        : string.Empty)
                + $", {packets.Count} packet(s)");

        return true;
    }

    // ---- move -------------------------------------------------------------------------------

    /// <summary>
    /// Moves an item to a different slot of the same bag, or between the bag and a loadout slot.
    /// This is where <c>Container.MoveItem</c> and <c>ItemUseOptions.MOVE</c> both arrive.
    ///
    /// <para>
    /// The discriminator is the reference's: <c>containerGuid == 0xffffffffffffffff</c>
    /// (<c>LOADOUT_CONTAINER_GUID</c>) means the destination is a LOADOUT slot, so the move is an
    /// equip; anything else is a bag-to-bag move (or, from a loadout slot, an unequip).
    /// </para>
    /// </summary>
    public static bool TryMove(
        ZoneSession session,
        ulong containerGuid,
        ulong itemGuid,
        uint newSlotId,
        out List<byte[]> packets) =>
        TryMove(session, containerGuid, itemGuid, newSlotId, 0, out packets);

    /// <summary>
    /// The same, with the <c>count</c> field of <c>Container.MoveItem</c> honoured — which is what
    /// makes SPLITTING a stack possible (drag half a pile of bandages into an empty cell) and, on
    /// arrival, MERGING it into a stack of the same thing.
    /// </summary>
    public static bool TryMove(
        ZoneSession session,
        ulong containerGuid,
        ulong itemGuid,
        uint newSlotId,
        uint count,
        out List<byte[]> packets)
    {
        packets = [];

        if (!Enabled)
        {
            return false;
        }

        const ulong LoadoutContainerGuid = 0xFFFFFFFFFFFFFFFFUL;

        if (containerGuid == LoadoutContainerGuid)
        {
            return TryEquip(session, itemGuid, newSlotId, out packets);
        }

        // Coming OUT of a loadout slot into a bag.
        if (session.Loadout.Values.Any(i => i.Guid == itemGuid))
        {
            return TryUnequip(session, itemGuid, out packets);
        }

        int index = session.Inventory.FindIndex(i => i.Guid == itemGuid);
        if (index < 0)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    move 0x{itemGuid:x16} — not carried, nothing sent");
            return false;
        }

        // A move inside one bag. This server has ONE container, so the only thing that changes is
        // the slot number — and the client is told by re-sending the whole container, which is
        // what the reference's updateContainer does as well.
        InventoryItem item = session.Inventory[index];
        uint oldSlot = item.ContainerSlotId;

        InventoryItem? occupant = session.Inventory.FirstOrDefault(
            i => i.ContainerSlotId == newSlotId && i.Guid != itemGuid);

        // ---- MERGE. Dropping a stack onto a stack of the same thing adds them together, up to
        // the item's MAX_STACK_SIZE. The reference's own rule, and the one a player expects.
        if (occupant is not null
            && occupant.ItemDefinitionId == item.ItemDefinitionId
            && ZoneInventory.MaxStackSize(item.ItemDefinitionId) > 1)
        {
            int room = ZoneInventory.MaxStackSize(item.ItemDefinitionId) - occupant.Count;
            int moved = Math.Min(room, count > 0 ? Math.Min((int)count, item.Count) : item.Count);

            if (moved > 0)
            {
                occupant.Count += moved;
                item.Count -= moved;

                packets.Add(ZoneInventory.ItemUpdate(session, occupant));

                if (item.Count == 0)
                {
                    session.Inventory.RemoveAt(index);
                    ZoneInventory.Renumber(session);
                    packets.Add(ZoneInventory.ItemDeleteFor(session, itemGuid));
                }
                else
                {
                    packets.Add(ZoneInventory.ItemUpdate(session, item));
                }

                packets.Add(ZoneInventory.UpdateEquippedContainer(session));

                Console.WriteLine(
                    $"[INV] {session.Remote}    MERGE item {item.ItemDefinitionId} x{moved} from "
                        + $"bag slot {oldSlot} into slot {newSlotId} (now x{occupant.Count} of "
                        + $"{ZoneInventory.MaxStackSize(item.ItemDefinitionId)}"
                        + (item.Count == 0 ? ", source stack gone" : $", x{item.Count} left")
                        + $") — {packets.Count} packet(s)");

                return true;
            }
        }

        // ---- SPLIT. A count smaller than the stack, dropped on an EMPTY cell, takes that many
        // out into a new item. Only possible now that ClientUpdate.ItemUpdate exists to correct
        // the source stack's count on the client (round 21 had no such packet).
        if (occupant is null && count > 0 && count < item.Count)
        {
            var half = new InventoryItem
            {
                ItemDefinitionId = item.ItemDefinitionId,
                Guid = ZoneInventory.MintItemGuid(session),
                ContainerSlotId = newSlotId,
                Count = (int)count,
            };

            item.Count -= (int)count;
            session.Inventory.Add(half);

            packets.Add(ZoneInventory.ItemUpdate(session, item));
            packets.Add(ZoneInventory.ItemAddCarried(session, half));
            packets.Add(ZoneInventory.UpdateEquippedContainer(session));

            Console.WriteLine(
                $"[INV] {session.Remote}    SPLIT item {item.ItemDefinitionId} x{count} out of bag "
                    + $"slot {oldSlot} into slot {newSlotId} as guid=0x{half.Guid:x16} "
                    + $"(x{item.Count} left) — {packets.Count} packet(s)");

            return true;
        }

        // ---- plain move / swap. If something already sits there, the two swap. That is what a
        // drag onto an occupied cell does on retail, and it is cheaper than refusing.
        if (occupant is not null)
        {
            occupant.ContainerSlotId = oldSlot;
        }

        item.ContainerSlotId = newSlotId;

        packets.Add(ZoneInventory.UpdateEquippedContainer(session));

        Console.WriteLine(
            $"[INV] {session.Remote}    move item {item.ItemDefinitionId} guid=0x{itemGuid:x16} "
                + $"bag slot {oldSlot} -> {newSlotId}"
                + (occupant is null
                    ? string.Empty
                    : $" (swapped with item {occupant.ItemDefinitionId})")
                + " — UpdateEquippedContainer");

        return true;
    }

    // ---- ROUND 22: pressing 1 / 2 / 3 ---------------------------------------------------------

    /// <summary>
    /// <c>Loadout.SelectSlot</c> (<c>0x87 0x06</c>, 14 bytes, c2s) — the hotbar key. It says
    /// "draw whatever is in loadout slot N", which is the packet that makes a SLUNG weapon
    /// reachable and the reason round 20 had to fudge <c>currentLoadoutSlot</c> on pickup.
    ///
    /// <para>
    /// Layout from the reference (loadout.ts:0x8706) and confirmed by running its packer:
    /// <c>8706 | u32 unknownDword1 | u32 slotId | u32 unknownDword2</c> = 14 B. The 0x87 family
    /// sub is u8 — settled by Ghidra 2026-08-13 (<c>FUN_1405c9f60</c> reads one byte at offset 1)
    /// and by the fact that our own outbound <c>8704</c> lands correctly at that width.
    /// </para>
    /// </summary>
    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): <c>Loadout.SelectSlot</c> is answered with the
    /// reference session's own nine-packet burst (re-announce both weapons with
    /// <c>ItemDelete</c>+<c>ItemAdd</c>, <c>SetLoadoutSlots</c> once per half, unset the drawn
    /// weapon's slung attachment, attach the old one to its slung slot). False: round 24's three
    /// packets — <c>SetLoadoutSlots</c> + <c>SetCharacterEquipmentSlot</c>(7) + the 0x9501 summary,
    /// which is what the 19:24 click test ran and on which the user could not switch weapons.
    /// </summary>
    internal static readonly bool ReferenceSelectSlotBurst = true;

    /// <summary>
    /// <b><c>EquipSlotItemClasses.json</c>, all 18 rows.</b> Where a weapon hangs when it is not in
    /// the hand is NOT its <c>PASSIVE_EQUIP_SLOT_ID</c> — for a weapon the reference ignores that
    /// column entirely and resolves the slot from the item's <c>ITEM_CLASS</c> through this table,
    /// taking the first row whose slot is FREE
    /// (<c>basefullcharacter.ts:329-339</c> and <c>:1155-1171 getAvailablePassiveEquipmentSlot</c>).
    ///
    /// <para>
    /// Getting this wrong is not academic. Our starter rifle, item 68, has
    /// <c>PASSIVE_EQUIP_SLOT_ID = 0</c> and <c>ITEM_CLASS = 4096</c>: reading the column answers
    /// "nowhere" and the gun would vanish from the character's back the instant it left the reference's hands,
    /// while the reference answers 78. The AK-47 (2229) and M24 (1373) the reference itself carried
    /// are <c>ITEM_CLASS</c> 25036/25037 and land on 76 — which is exactly the 76/77/80 the whole
    /// reference session uses.
    /// </para>
    /// <para>
    /// Eighteen rows, transcribed rather than loaded, because <c>Data\GameData.cs</c> is a shared
    /// file and this branch adds no loader to it. Source:
    /// <c>upstream/data\2016\dataSources\EquipSlotItemClasses.json</c>.
    /// </para>
    /// </summary>
    private static readonly (uint Slot, uint ItemClass)[] EquipSlotItemClasses =
    [
        (76, 25036), (76, 25037),
        (77, 25036), (77, 25037),
        (78, 4096), (78, 4098),
        (79, 4096), (79, 4098),
        (80, 25036), (80, 25037),
        (81, 4096), (81, 4098),
        (82, 25038), (83, 25038), (84, 25038),
        (85, 4098), (85, 25037),
        (103, 25047),
    ];

    /// <summary>
    /// Where this weapon hangs when it is not in the hand — the reference's own resolution, first
    /// FREE slot of the item's class. Zero when the item is not a weapon or its class has no row,
    /// which is the reference's answer too and means "attach nothing".
    /// </summary>
    private static uint PassiveEquipmentSlot(ZoneSession session, uint itemDefinitionId)
    {
        if (!ZoneInventory.IsWeapon(itemDefinitionId))
        {
            // A worn item DOES use the column; only weapons go through the class table.
            return GameData.Item2017Column(itemDefinitionId, "PASSIVE_EQUIP_SLOT_ID");
        }

        uint itemClass = GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS");

        if (itemClass == 0)
        {
            return 0;
        }

        foreach ((uint slot, uint rowClass) in EquipSlotItemClasses)
        {
            if (rowClass == itemClass && !session.Outfit.Exists(a => a.Slot == slot))
            {
                return slot;
            }
        }

        // Every slot of the class is taken. The reference returns 0 here as well, and 0 means the
        // gun goes back into the loadout with no attachment rather than stealing another gun's peg.
        return 0;
    }

    /// <summary>
    /// <c>Equipment.UnsetCharacterEquipmentSlot</c> (<c>95 03</c>) — 22 bytes.
    ///
    /// <code>
    ///   reference 19:37:33.530   9503 03000000 6cfcb9a7b430ab61 00000000 4c000000
    ///                            ^^^^ ^profile ^characterId     ^unk1    ^slotId 76
    /// </code>
    /// <para>
    /// <b>Declared duplication.</b> The natural home for this writer is
    /// <c>ZoneCharacterEquipment.cs</c>, which round 25 assigns to combat-oracle for the weapon
    /// slots. Writing it there from this branch would collide; it lives here, 12 lines, and moves
    /// the moment that agent's API lands.
    /// </para>
    /// </summary>
    internal static byte[] UnsetCharacterEquipmentSlot(ZoneSession session, uint slotId)
    {
        // 2026-09-01: a per-slot change the client is told about directly. See
        // ZoneCharacterEquipment.TrustSlotUpdatesOnReassert.
        ZoneCharacterEquipment.MarkSlotSynced(session);

        var w = new PacketWriter(24);

        w.WriteUInt8(0x95);
        w.WriteUInt8(0x03);
        w.WriteUInt32(ZoneLoadout.KotkProfileId);        // characterData.profileId
        w.WriteUInt64(session.Character.CharacterId);    // characterData.characterId
        w.WriteUInt32(0);                                // unknownDword1
        w.WriteUInt32(slotId);                           // slotId

        if (w.Position != 22)
        {
            Console.WriteLine(
                $"[INV] ⚠️ UnsetCharacterEquipmentSlot is {w.Position} bytes, the reference's is 22 "
                    + "— a wrong length on this protocol is SILENT");
        }

        return w.ToArray();
    }

    /// <summary>
    /// <b>ROUND 27.</b> <c>clearEquipmentSlot</c> (zoneserver.ts:9106-9139) for one item: whichever
    /// equipment slot this guid is attached to is unset, and if it was the HAND the character goes
    /// back to FISTS. Used when a grenade leaves the loadout because it was thrown — the third of
    /// <c>removeLoadoutItem</c>'s three packets. Returns an empty list when the item was attached
    /// to nothing, which is the reference's own answer (<c>getActiveEquipmentSlot</c> returns 0).
    /// </summary>
    public static List<byte[]> ClearEquipmentFor(
        ZoneSession session, ulong itemGuid, uint itemDefinitionId)
    {
        var packets = new List<byte[]>();

        int at = session.Outfit.FindIndex(
            a => a.ItemGuid == itemGuid || a.ItemDefinitionId == itemDefinitionId);

        if (at < 0)
        {
            return packets;
        }

        uint slot = session.Outfit[at].Slot;
        session.Outfit.RemoveAt(at);
        packets.Add(UnsetCharacterEquipmentSlot(session, slot));

        // ROUND 35 — throwing the LAST grenade empties RHAND exactly as dropping the last gun
        // does, and the reference answers both with clearEquipmentSlot's fists re-equip. Without
        // it the player stands there in the throwing pose with nothing in the hand.
        // See ZoneHandReset.DropResetsSelfStance.
        packets.AddRange(
            ZoneHandReset.FistsBackInHand(session, slot, "the item leaving the hand"));

        return packets;
    }

    public static bool TrySelectSlot(ZoneSession session, uint slotId, out List<byte[]> packets)
    {
        packets = [];

        if (!Enabled)
        {
            return false;
        }

        // ROUND 27 — THE QUICK-USE FORK. Slots 40 and 41 are ConsumeItem1/ConsumeItem2 (Q and E)
        // and their EQUIP_SLOT_ID is 0, so there is nothing to draw: making one of them
        // currentLoadoutSlot would take the player's rifle out of the reference's hands and attach nothing in
        // its place. The reference never meets this — its whole 33-strong SelectSlot census is
        // slots 1, 3, 4 and 7, the four weapon slots (refsessions\20260821-193623) — because
        // nothing was ever in ITEM1/ITEM2 during that capture. Pressing the key USES the item.
        if (ZoneQuickSlots.SelectSlotConsumesQuickSlot && ZoneQuickSlots.IsUseSlot(slotId))
        {
            if (!session.Loadout.TryGetValue(slotId, out InventoryItem? quick))
            {
                Console.WriteLine(
                    $"[QUICK] {session.Remote}    SelectSlot on {ZoneQuickSlots.Describe(slotId)} — "
                        + "the slot is empty, nothing sent (the reference answers an empty slot "
                        + "with a chat line and no packets, zonepackethandlers.ts:3864)");
                return true;
            }

            packets.AddRange(ZoneItemUse.UseQuickSlotItem(session, quick));
            return true;
        }

        if (!ZoneLoadout.Slots.Contains(slotId))
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ SelectSlot {slotId} is not a slot of loadout "
                    + $"{ZoneLoadout.ActiveLoadoutId} ({string.Join(",", ZoneLoadout.Slots)}) "
                    + "— ignored");
            return false;
        }

        uint previous = session.CurrentLoadoutSlot;
        session.CurrentLoadoutSlot = slotId;

        session.Loadout.TryGetValue(slotId, out InventoryItem? drawn);

        // ---- ROUND 25 — THE REFERENCE'S OWN SWITCH BURST -----------------------------------------
        //
        // refsessions/20260821-193623, 19:37:33.530-532, one press of the "2" key, decoded with the
        // reference's own ClientProtocol_1087 schema. Fifteen packets; the nine that are ours:
        //
        //   95 03  UnsetCharacterEquipmentSlot  slotId 76        take the DRAWN gun off the back
        //   11 04  ItemDelete                   the drawn gun
        //   11 02  ItemAdd  149 B               drawn gun, containerGuid ff..ff, def 101,
        //                                       containerSlotId = its LOADOUT slot, real durability
        //   87 04  SetLoadoutSlots  718 B       currentSlotId = the new slot
        //   95 02  SetCharacterEquipmentSlot 7  the drawn gun INTO THE HAND
        //   11 04  ItemDelete                   the gun that was in the hand
        //   11 02  ItemAdd  149 B               same shape, its own loadout slot
        //   87 04  SetLoadoutSlots  718 B       again
        //   95 02  SetCharacterEquipmentSlot 76 the old gun ONTO THE BACK
        //
        // (The other six are combat-oracle's: Abilities.UninitAbility x2, Weapon.Weapon x2,
        // Abilities.SetActivatableAbilityManager x2.)
        //
        // The ItemDelete+ItemAdd pair is not decoration. It is the ONLY way this protocol tells the
        // client's flat item store (pcData+0xb8c8) that an item's containerSlotId changed: there is
        // no "item moved" packet, so the reference drops the row and re-adds it with the new slot.
        // Round 24 sent SetLoadoutSlots + one SetCharacterEquipmentSlot and nothing else, so the
        // client's item rows kept the containerSlotId they were first added with and the hotbar
        // drew from stale rows — which is exactly the "hotbar showing a fist in slot 4 while a
        // rifle is carried" the r24 visual pass recorded.
        //
        // Equipment slot 7 is ACTIVE_EQUIP_SLOT_ID (the hand); 76/77/80 are PASSIVE_EQUIP_SLOT_ID
        // (the three slung positions). The reference's whole session uses exactly those four:
        // SetCharacterEquipmentSlot 7 x66, 76 x26, 77 x16, 80 x8; Unset 76 x13, 77 x8, 80 x4.
        InventoryItem? holstered = previous != slotId
            && previous != 0
            && session.Loadout.TryGetValue(previous, out InventoryItem? was)
            && ZoneInventory.IsWeapon(was.ItemDefinitionId)
                ? was
                : null;

        if (ReferenceSelectSlotBurst)
        {
            // The drawn weapon is coming OFF its slung position, so that attachment has to go.
            if (drawn is not null && ZoneInventory.IsWeapon(drawn.ItemDefinitionId))
            {
                // ⚠️ The slot to UNSET is the one this weapon is attached to RIGHT NOW, not the one
                // PassiveEquipmentSlot would pick: that resolver returns the first FREE slot of the
                // class, and the slot we want is precisely the one that is NOT free because this
                // gun is in it. Reading it back off the outfit is the only answer that cannot drift.
                int slung = session.Outfit.FindIndex(
                    a => a.Slot != ZoneCharacterEquipment.SlotRHand
                        && (a.ItemGuid == drawn.Guid || a.ItemDefinitionId == drawn.ItemDefinitionId));

                if (slung >= 0)
                {
                    packets.Add(UnsetCharacterEquipmentSlot(session, session.Outfit[slung].Slot));
                    session.Outfit.RemoveAt(slung);
                }

                packets.Add(ZoneInventory.ItemDeleteFor(session, drawn.Guid));
                packets.Add(ZoneInventory.ItemAddEquipped(session, drawn));
            }
        }

        packets.Add(ZoneLoadout.SetLoadoutSlots(session));

        // The VISUAL. Drawing a weapon moves it from its passive slot to the hand (equipment slot
        // 7); drawing an empty slot or the fists just leaves the hand as it is. Equipment LAST,
        // law 3.
        if (drawn is not null && ZoneInventory.IsWeapon(drawn.ItemDefinitionId))
        {
            uint equipmentSlot =
                GameData.Item2017Column(drawn.ItemDefinitionId, "ACTIVE_EQUIP_SLOT_ID");
            string modelName = GameData.ModelNameOf(drawn.ItemDefinitionId);

            if (equipmentSlot != 0 && modelName.Length > 0)
            {
                // ROUND 29 - DELIVERABLE 3, the DRAW path. Same substitution as the loot path:
                // the gun the player just pulled out wears the reference's saved skin for that category.
                var attachment =
                    ZoneWardrobe.HeldWeaponSkin(
                        session, equipmentSlot, drawn.ItemDefinitionId)
                    ?? new EquipmentAttachment(
                        equipmentSlot, drawn.ItemDefinitionId, 0, modelName,
                        GameData.TextureAliasOf(drawn.ItemDefinitionId));

                // ROUND 35, the DRAW path — same one-row statement as the loot and equip paths.
                if (ZoneWardrobe.WeaponSkinRowFor(session, drawn.ItemDefinitionId)
                    is { } drawSkinRow)
                {
                    packets.Add(drawSkinRow);
                }

                int existing = session.Outfit.FindIndex(a => a.Slot == equipmentSlot);
                if (existing >= 0)
                {
                    session.Outfit[existing] = attachment;
                }
                else
                {
                    session.Outfit.Add(attachment);
                }

                packets.Add(ZoneCharacterEquipment.SetSlot(
                    session.Character.CharacterId, drawn.Guid, attachment));

                // ROUND 24 equipment-resend hook (one line). Same reason as the equip path above:
                // a lone 0x9502 leaves the client to rebuild the whole attachment group from one
                // slot. The full summary goes last.
                packets.AddRange(
                    ZoneCharacterEquipment.SummaryAfterSlot(session, $"drew loadout slot {slotId}"));

                ZoneVisibility.Redress(session, $"drew loadout slot {slotId}");
            }
        }

        // The SECOND half of the reference's burst: the weapon that WAS in the hand goes back to
        // its slung position, re-announced the same way so its containerSlotId is current.
        if (ReferenceSelectSlotBurst && holstered is not null)
        {
            packets.Add(ZoneInventory.ItemDeleteFor(session, holstered.Guid));
            packets.Add(ZoneInventory.ItemAddEquipped(session, holstered));
            packets.Add(ZoneLoadout.SetLoadoutSlots(session));

            uint passive = PassiveEquipmentSlot(session, holstered.ItemDefinitionId);
            string model = GameData.ModelNameOf(holstered.ItemDefinitionId);

            EquipmentAttachment? resolved = passive == 0
                ? null
                : ZoneWardrobe.HeldWeaponSkin(
                    session, passive, holstered.ItemDefinitionId, holstered.Guid);

            if (resolved is null && passive != 0 && model.Length > 0)
            {
                resolved = new EquipmentAttachment(
                    passive, holstered.ItemDefinitionId, 0, model,
                    GameData.TextureAliasOf(holstered.ItemDefinitionId), holstered.Guid);
            }

            if (resolved is { } slung)
            {
                // A passive/back attachment is still the same weapon and therefore wears the
                // same category skin as the held slot. The old fallback hard-coded appearance 0,
                // which is why a skinned gun turned grey the instant another weapon was drawn.

                int at = session.Outfit.FindIndex(a => a.Slot == passive);
                if (at >= 0)
                {
                    session.Outfit[at] = slung;
                }
                else
                {
                    session.Outfit.Add(slung);
                }

                packets.Add(ZoneCharacterEquipment.SetSlot(
                    session.Character.CharacterId, holstered.Guid, slung));
            }
            else
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    weapon {holstered.ItemDefinitionId} "
                        + $"(ITEM_CLASS {GameData.Item2017Column(holstered.ItemDefinitionId, "ITEM_CLASS")}) "
                        + $"resolves to passive equipment slot {passive}, model \"{model}\" — it "
                        + "goes back to the loadout but NOTHING is attached to the back. A 0 means "
                        + "either the item is not in EquipSlotItemClasses.json (FISTS are not) or "
                        + "every slot of its class is already taken. Both are the reference's own "
                        + "answer (getAvailablePassiveEquipmentSlot returns 0), not a packet bug.");
            }
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    SelectSlot {previous} -> {slotId} — "
                + (drawn is null
                    ? "the slot is empty, hands unchanged"
                    : $"drew item {drawn.ItemDefinitionId} guid=0x{drawn.Guid:x16}")
                + $", {packets.Count} packet(s)");

        return true;
    }

    // ---- the API the combat agent asked for --------------------------------------------------

    /// <summary>
    /// The weapon the character is currently HOLDING, or null when their hands are empty.
    ///
    /// <para>
    /// "Holding" is precisely <c>CurrentLoadoutSlot</c> — the slot whose item renders in
    /// equipment slot 7 (RHAND). A weapon in loadout slot 3 while slot 1 is current is slung on
    /// the back and must not fire. FISTS (slot 7) is never a weapon and is answered as null.
    /// </para>
    /// <para>
    /// <b>For the combat agent.</b> Call this before accepting a fire packet; a null answer means
    /// the client is claiming to fire a weapon the server does not believe it holds.
    /// </para>
    /// </summary>
    public static InventoryItem? EquippedWeapon(ZoneSession session)
    {
        uint slot = session.CurrentLoadoutSlot;

        if (slot == 0 || slot == ZoneLoadout.FistsLoadoutSlot)
        {
            return null;
        }

        return session.Loadout.TryGetValue(slot, out InventoryItem? item)
            && ZoneInventory.IsWeapon(item.ItemDefinitionId)
                ? item
                : null;
    }

    /// <summary>
    /// The weapon definition id (<c>PARAM1</c>) of the held weapon, or 0. What the combat agent
    /// needs to pick a fire rate and a projectile.
    /// </summary>
    public static uint EquippedWeaponDefinitionId(ZoneSession session)
    {
        InventoryItem? held = EquippedWeapon(session);
        return held is null ? 0 : GameData.Item2017Column(held.ItemDefinitionId, "PARAM1");
    }

    /// <summary>How many of an ammo item the player is carrying, across every stack.</summary>
    public static int AmmoCount(ZoneSession session, uint ammoItemDefinitionId) =>
        session.Inventory
            .Where(i => i.ItemDefinitionId == ammoItemDefinitionId)
            .Sum(i => i.Count);

    /// <summary>
    /// Takes <paramref name="count"/> rounds of an ammo type out of the bag, sending the client
    /// the packets that keep its own count honest.
    ///
    /// <para>
    /// <b>For the combat agent</b>, on reload and on fire-if-you-model-it. Returns false and sends
    /// NOTHING when the player does not have that many — the caller must treat false as "the
    /// reload does not happen", not as "reload anyway". Partial consumption is deliberately not
    /// offered: a reload that half-works is a desync the client cannot be told about with the
    /// packets this server writes.
    /// </para>
    /// <para>
    /// Stacks are drained smallest-first so that a nearly-empty stack disappears rather than
    /// lingering at 1 forever.
    /// </para>
    /// </summary>
    public static bool TryConsumeAmmo(
        ZoneSession session, uint ammoItemDefinitionId, int count, out List<byte[]> packets)
    {
        packets = [];

        if (count <= 0)
        {
            return true;
        }

        if (AmmoCount(session, ammoItemDefinitionId) < count)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ammo {ammoItemDefinitionId} x{count} requested, only "
                    + $"{AmmoCount(session, ammoItemDefinitionId)} carried — refused");
            return false;
        }

        int remaining = count;

        foreach (InventoryItem stack in session.Inventory
            .Where(i => i.ItemDefinitionId == ammoItemDefinitionId)
            .OrderBy(i => i.Count)
            .ToList())
        {
            if (remaining <= 0)
            {
                break;
            }

            int take = Math.Min(stack.Count, remaining);
            stack.Count -= take;
            remaining -= take;

            if (stack.Count == 0)
            {
                session.Inventory.Remove(stack);
                packets.Add(ZoneInventory.ItemDeleteFor(session, stack.Guid));
            }
        }

        ZoneInventory.Renumber(session);
        packets.Add(ZoneInventory.UpdateEquippedContainer(session));

        Console.WriteLine(
            $"[INV] {session.Remote}    consumed ammo {ammoItemDefinitionId} x{count} "
                + $"({AmmoCount(session, ammoItemDefinitionId)} left) — {packets.Count} packet(s)");

        return true;
    }
}
