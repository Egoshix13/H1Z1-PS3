using LoginServer.Data;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 35 (r35-dropanim) — "guns can now be dropped but the animations still pretend you are
/// holding a gun".</b>
///
/// <para>
/// This file is one rule, taken verbatim from the reference server's <c>clearEquipmentSlot</c>
/// (<c>zoneserver.ts:9106-9139</c>):
/// </para>
/// <code>
///   if (equipmentSlotId === EquipSlots.RHAND) {          // RHAND = 7
///     client.character.currentLoadoutSlot = LoadoutSlots.FISTS;          // FISTS = 7
///     client.character.equipItem(this, client.character._loadout[LoadoutSlots.FISTS]);
///   }
/// </code>
/// <para>
/// <b>Emptying the right hand is not the same as putting the fists back into it.</b> Rounds 33 and
/// 34 taught the drop / unequip / shred / throw paths to send
/// <c>95 03 UnsetCharacterEquipmentSlot(7)</c>, which is what takes the gun's MODEL off the body —
/// and then stopped. The reference does not stop there: clearing RHAND immediately re-equips the
/// fists, which is an <c>equipItem</c> and therefore ends in
/// <c>95 02 SetCharacterEquipmentSlot</c> putting <c>Weapon_Empty.adr</c> back on slot 7. Without
/// that second packet the client's right hand has NO attachment at all, and its animation state
/// machine keeps the last weapon's pose — the user's "the animations still pretend you are holding
/// a gun".
/// </para>
///
/// <para>
/// <b>PROOF, from the user's own 19:53-20:02 click session</b>
/// (<c>out\wave20260822-r35\click-2\client-logs\AttachmentProcessor.log</c>, the client's own
/// attachment log, tab-separated with local timestamps):
/// </para>
/// <code>
///   19:59:54  ProcessNewAttachment: Name="Weapons_PumpShotgun01.adr",    Slot=7
///   19:59:54  ProcessNewAttachment: Name="Weapons_PumpShotgun01_3P.adr", Slot=7
///   19:59:58  RemoveAttachmentInternal: Name="Weapons_PumpShotgun01.adr"      &lt;- our 95 03
///   19:59:58  RemoveAttachmentInternal: Name="Weapons_PumpShotgun01_3P.adr"   &lt;- our 95 03
///   (nothing — slot 7 is left EMPTY for the rest of the session)
/// </code>
/// <para>
/// The whole session contains 26 <c>ProcessNewAttachment ... Weapon_Empty.adr, Slot=7</c> lines —
/// every one of them from a full re-dress (<c>95 01</c>) or a login, never from a drop. The server
/// log's matching lines are 10026-10028 (drop of AK 2229 out of loadout slot 1,
/// <c>UnsetCharacterEquipmentSlot(7)</c>) and 13106-13108 (pump shotgun 1374, same).
/// </para>
///
/// <para>
/// <b>Why the reference implementation's capture does not show this and is not evidence against it.</b> the reference's two drops
/// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c> L5270 → L5280-5291, and L5534 →
/// L5543-5555) drop an item that was NOT in the reference's hand: the loadout he sends immediately afterwards
/// (L5281, 660 B) still carries <c>currentSlotId = 7</c> and item 85 (fists, guid <c>…04cf</c>) in
/// loadout slot 7, and the dropped guid <c>…03b4</c> sat between slot 0x0a (<c>…03b3</c>) and slot
/// 0x10 (<c>…03b5</c>) — an apparel slot. He was holding fists before AND after, so the reference server had
/// no RHAND to clear and the reference wire cannot contain the packet. The reference session
/// (<c>out\refsessions\20260821-193623\packets.log</c>) has the same gap from the other side: its
/// two drops (19:38:25.858 and 19:38:28.393) are BAG items — <c>c9 06 UpdateEquippedContainer</c>,
/// no loadout row, no <c>95 03</c> — and its 33 <c>87 06 Loadout.SelectSlot</c> are all c2s with
/// <b>no server reply at all</b> (19:37:26.110 selects slot 7 and the next s2c packet is an
/// unrelated <c>cf10</c> 78 ms later). So a normal hotbar swap to fists is client-local and proves
/// nothing either. the reference implementation is the only oracle that covers "the item in your hand went
/// away", and it is unambiguous.
/// </para>
///
/// <para>
/// <b>The two cases the user named are the same case.</b> "Last gun dropped" and "gun dropped while
/// other guns remain" both end in <c>clearEquipmentSlot(RHAND)</c>, and the reference goes to FISTS
/// in both — it never auto-draws the remaining gun. That is why this rule is keyed on the
/// EQUIPMENT slot that emptied and not on how many weapons are left.
/// </para>
/// </summary>
internal static class ZoneHandReset
{
    /// <summary>
    /// <b>OFF-SWITCH — ROUND 35 (default ON = the reference's behaviour). THE "MY CHARACTER STILL
    /// POSES WITH A GUN AFTER I DROPPED IT" FIX.</b>
    ///
    /// <para>
    /// True: whenever the ACTIVE hand slot (<see cref="ZoneCharacterEquipment.SlotRHand"/> = 7) is
    /// cleared — a drop, a right-click REMOVE, a shred, the last throwable leaving the hand — the
    /// server follows the <c>95 03</c> with the reference's fists re-equip: the character's
    /// <c>currentLoadoutSlot</c> goes to FISTS and one <c>95 02 SetCharacterEquipmentSlot</c> puts
    /// <c>Weapon_Empty.adr</c> back on slot 7.
    /// </para>
    /// <para>
    /// False: rounds 33-34 exactly — the hand is emptied and never refilled.
    /// </para>
    /// </summary>
    internal const bool DropResetsSelfStance = true;

    /// <summary>
    /// <b>OFF-SWITCH (default OFF = a deliberate divergence from the reference, named in the
    /// report).</b>
    ///
    /// <para>
    /// The reference's <c>equipItem</c> is generic plumbing: it <c>deleteItem</c>s and re-<c>addItem</c>s
    /// whatever it equips, so its fists re-equip also puts <c>11 04 ItemDelete</c> + <c>11 02
    /// ItemAdd</c> for the fists guid on the wire. This server's fists row is already declared and
    /// has never moved, so re-announcing it is item-manager churn with nothing behind it — and
    /// <c>ClientPlayerItemManager::CreateItem</c> churn is the exact mechanism that cost rounds 20
    /// and 22 (law 5). True restores the reference's literal two extra packets.
    /// </para>
    /// </summary>
    internal const bool FistsReAddItemRow = false;

    /// <summary>
    /// <b>OFF-SWITCH (default OFF).</b> The reference's fists <c>equipItem</c> also calls
    /// <c>updateLoadout</c>, i.e. a SECOND <c>87 04</c>. Every caller of
    /// <see cref="FistsBackInHand"/> has already emitted one in the same burst, built AFTER
    /// <c>currentLoadoutSlot</c> was moved to FISTS, so ours already says exactly what the second
    /// one would say — and a second <c>87 04</c> would earn a second
    /// <c>a1 05 SetActivatableAbilityManager</c> from <see cref="ZoneAbilities"/>'s expansion.
    /// True sends it anyway.
    /// </summary>
    internal const bool FistsResendsLoadout = false;

    /// <summary>The mesh the client draws for empty hands. Read from the item sheet at run time;
    /// this is the fallback and the value every capture and every reference dress carries.</summary>
    internal const string FistsModelName = "Weapon_Empty.adr";

    /// <summary>
    /// The reference's <c>if (equipmentSlotId === EquipSlots.RHAND)</c>, as a predicate the call
    /// sites can read.
    /// </summary>
    internal static bool IsActiveHand(uint equipmentSlot) =>
        equipmentSlot == ZoneCharacterEquipment.SlotRHand;

    /// <summary>
    /// The tail of the reference's <c>clearEquipmentSlot</c>. Call it immediately AFTER the
    /// <c>95 03</c> for <paramref name="clearedEquipmentSlot"/> and add the result to the same
    /// burst; it returns an empty list (and touches nothing) for any slot that is not the hand, so
    /// a caller may call it unconditionally.
    /// </summary>
    /// <param name="session">The character whose hand emptied — the DROPPER, not a viewer.</param>
    /// <param name="clearedEquipmentSlot">The equipment slot the <c>95 03</c> just cleared.</param>
    /// <param name="reason">For the log line; "drop", "unequip", "shred", "threw the last one".</param>
    public static List<byte[]> FistsBackInHand(
        ZoneSession session, uint clearedEquipmentSlot, string reason)
    {
        var packets = new List<byte[]>();

#pragma warning disable CS0162 // const off-switch
        if (!DropResetsSelfStance || !IsActiveHand(clearedEquipmentSlot))
        {
            return packets;
        }
#pragma warning restore CS0162

        // `client.character.currentLoadoutSlot = LoadoutSlots.FISTS` — the callers all do this
        // already for the slot they emptied, but the rule here is about the HAND and must hold
        // even when the loadout slot that emptied was not the current one (a skin transfer can put
        // an attachment on RHAND from a slot the hand is not on).
        session.CurrentLoadoutSlot = ZoneLoadout.FistsLoadoutSlot;

        session.Loadout.TryGetValue(ZoneLoadout.FistsLoadoutSlot, out InventoryItem? fists);

        uint definitionId = fists?.ItemDefinitionId ?? ZoneLoadout.FistsItemDefinitionId;
        string model = GameData.ModelNameOf(definitionId);

        if (model.Length == 0)
        {
            model = FistsModelName;
        }

        var attachment = new EquipmentAttachment(
            ZoneCharacterEquipment.SlotRHand,
            definitionId,
            0,                                   // no DynamicAppearance tint — fists have none
            model,
            GameData.TextureAliasOf(definitionId),
            fists?.Guid ?? 0);

        // The rendered outfit is the session's. Without this the next full 0x9501 (a dress heal, a
        // wardrobe close, a world transfer) would put the DROPPED gun back in the character's hand
        // — the same argument as ZoneInventory's held-weapon fork, in reverse.
        int at = session.Outfit.FindIndex(a => a.Slot == ZoneCharacterEquipment.SlotRHand);

        if (at >= 0)
        {
            session.Outfit[at] = attachment;
        }
        else
        {
            session.Outfit.Add(attachment);
        }

#pragma warning disable CS0162 // const off-switches
        if (FistsReAddItemRow && fists is not null)
        {
            packets.Add(ZoneInventory.ItemDelete(session.Character.CharacterId, fists.Guid));
            packets.Add(ZoneInventory.ItemAddIntoLoadout(session, fists));
        }

        if (FistsResendsLoadout)
        {
            packets.Add(ZoneLoadout.SetLoadoutSlots(session));
        }
#pragma warning restore CS0162

        packets.Add(ZoneCharacterEquipment.SetSlot(
            session.Character.CharacterId,
            ZoneCharacterEquipment.EquipmentGuidOf(attachment),
            attachment,
            session.Character.ModelGender));
        ZoneCharacterEquipment.MarkSlotSynced(session);

        Console.WriteLine(
            $"[HAND] {session.Remote}    RHAND (equipment slot {clearedEquipmentSlot}) emptied by "
                + $"{reason} — DropResetsSelfStance: currentLoadoutSlot -> "
                + $"{ZoneLoadout.FistsLoadoutSlot} (FISTS) and one 95 02 "
                + $"SetCharacterEquipmentSlot puts item {definitionId} \"{model}\" back on slot "
                + $"{ZoneCharacterEquipment.SlotRHand}. WITHOUT THIS the client's right hand has "
                + "no attachment and keeps the last weapon's pose");

        return packets;
    }

    /// <summary>
    /// Boot line. Prints the three sheet values the rule depends on, because every one of them is
    /// a silent failure if it is wrong: a fists item with no <c>MODEL_NAME</c> would put an empty
    /// mesh string on the wire and the client would draw nothing at all.
    /// </summary>
    public static void SelfCheck()
    {
        uint definitionId = ZoneLoadout.FistsItemDefinitionId;
        string model = GameData.ModelNameOf(definitionId);
        uint active = GameData.Item2017Column(definitionId, "ACTIVE_EQUIP_SLOT_ID");

        bool ok = model.Length > 0;

        Console.WriteLine(
            $"[HAND] fists re-equip {(DropResetsSelfStance ? "ON" : "OFF")} "
                + $"(DropResetsSelfStance) — clearing equipment slot "
                + $"{ZoneCharacterEquipment.SlotRHand} (RHAND) re-equips loadout slot "
                + $"{ZoneLoadout.FistsLoadoutSlot}: item {definitionId}, ACTIVE_EQUIP_SLOT_ID "
                + $"{active}, MODEL_NAME \"{(ok ? model : FistsModelName + " (FALLBACK — the "
                    + "sheet has no MODEL_NAME for the fists)")}\"; "
                + $"ItemDelete/ItemAdd={FistsReAddItemRow}, second 87 04={FistsResendsLoadout}. "
                + "Reference: zoneserver.ts clearEquipmentSlot 9106-9139");
    }
}
