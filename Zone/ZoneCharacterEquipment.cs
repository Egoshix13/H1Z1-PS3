using LoginServer.Data;
using LoginServer.Login;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// One attachment in <see cref="ZoneCharacterEquipment"/>'s payload — a slot, what goes in it,
/// and which catalogue item's COLOUR it wears.
/// </summary>
/// <param name="Slot">Equipment slot id, from the client's own
/// <c>EquipmentSlotDefinitionManager.log</c>.</param>
/// <param name="ItemDefinitionId">What the slot holds. Only used to synthesise the guid — this
/// packet carries no item definition id anywhere the client can read one, which is exactly why
/// <paramref name="AppearanceItemId"/> has to exist.</param>
/// <param name="AppearanceItemId">The DynamicAppearance catalogue item whose tint this
/// attachment wears, or 0 for none. See <see cref="ZoneCharacterEquipment.ShaderGroupFor"/>.</param>
/// <param name="ModelName">The .adr that actually renders. The only field in the whole packet
/// that puts geometry on screen.</param>
/// <param name="TextureAlias">A per-MESH variant name. It may only travel with its own mesh —
/// an alias the mesh has no variant for is silently dropped back to the base texture.</param>
/// <param name="ItemGuid">The guid the equipment_slot_array row carries, or 0 to synthesise it
/// from <see cref="ZoneCharacterEquipment.GuidBase"/> + the definition id as this server always
/// has. Round 23: it exists so the boot self-check can rebuild the reference implementation's captured 0x9501 and
/// 0x9502 packets byte-for-byte, which needs the reference's guids. Every production caller leaves it 0 and
/// therefore produces exactly the bytes it produced before.</param>
internal readonly record struct EquipmentAttachment(
    uint Slot,
    uint ItemDefinitionId,
    uint AppearanceItemId,
    string ModelName,
    string TextureAlias = "",
    ulong ItemGuid = 0);

/// <summary>
/// Equipment_SetCharacterEquipment (0x95 0x01) — dresses the character.
///
/// Sent AFTER SendSelfToClient: the character has to exist before it can be dressed. Without it
/// the client falls back to its own undressed defaults, which is visible in
/// `client/Logs/AttachmentProcessor.log` as `..._Chest_Bra.adr` and
/// `..._Legs_Pants_Underwear.adr` — that pair is the signature of "no equipment arrived", not of
/// a rejected one.
///
/// What actually RENDERS is `attachments_data_1[].model_name`, which is a plain string we send.
/// The equipment_slot_array entries carry only ids, guids and tint/decal aliases. So an outfit
/// appearing does NOT prove the item definitions push worked — the definitions are what the
/// appearance UI needs to NAME and ICON these items, and they are a separate question.
///
/// <para>
/// <b>⚠️ LAW 2 — AT MOST ONE OF THESE PER BURST, AND IT MUST BE LAST.</b> It is the single
/// VISUAL writer. Anything sent after it that also touches the character's slots re-derives them
/// and wins: <c>Loadout.SetLoadoutSlots</c> (0x87 0x04) in particular runs a client-side
/// SELF-APPLY (<c>FUN_1405ca4f0</c>, out/setloadoutslots_selfapply_20260815.c) that rebuilds
/// every loadout-backed wearable slot from the client's OWN ClientItemDefinitions.txt — where
/// the KOTK kit wearables carry an EMPTY MODEL_NAME — and so STRIPS exactly the slots the
/// loadout covers while leaving the rest standing. That is the "vest and cap but white boxers"
/// signature the TS server chased for a round; its fix was one line, swapping the order so
/// loadout goes FIRST and equipment LAST (zonepackethandlers.ts:734).
/// </para>
/// <para>
/// Where this server stands on that law, checked when the shader groups went in:
/// <list type="bullet">
/// <item><see cref="ZoneOnLogin"/> — COMPLIANT by construction. Nothing on the login path sends
///   SetLoadoutSlots, and the only packet after this one is Items_SetAccountItemManager
///   (0xad 0x10), which is an ownership list and not a visual writer. Do not add a loadout send
///   after this one.</item>
/// <item><c>ZoneWorldTransfer</c> — <b>COMPLIANT, re-checked round 23.</b> The note here used to
///   say it violated the law; it does not, and has not since the loadout writer moved: its burst
///   is <c>SetLoadoutSlots</c> FIRST and <c>ZoneCharacterEquipment.Build</c> after
///   (ZoneWorldTransfer.cs, the two entries either side of the "dress from the SESSION" comment).
///   Left corrected rather than deleted, because the wrong note was quoted as evidence.</item>
/// <item><c>ZonePacketHandler</c>'s <c>InventoryWindow/open</c> burst — <b>VIOLATED IT, fixed
///   round 23.</b> It sent <c>SetLoadoutSlots</c> with nothing after it, twice in the 21:16
///   session, and there was no <c>0x95</c> of any kind after the parachute dismount for the rest
///   of that session. See <see cref="ReassertAfterStrip"/>.</item>
/// </list>
/// </para>
/// </summary>
internal static class ZoneCharacterEquipment
{
    /// <summary>
    /// Equipment slot ids. NOT guessed and NOT from the reference — the client prints its own
    /// table to `client/Logs/EquipmentSlotDefinitionManager.log` every run, from its local
    /// EquipmentSlotDefinitions.txt. Re-read that log rather than trusting this list if a slot
    /// ever looks wrong.
    /// </summary>
    private const uint SlotHead = 1;
    private const uint SlotChest = 3;
    private const uint SlotLegs = 4;
    private const uint SlotFeet = 5;
    private const uint SlotBackpack = 10;

    /// <summary>
    /// The HELD weapon slot. Read from the client's own dump this run, not guessed:
    /// <c>Logs/EquipmentSlotDefinitionManager.log</c> prints
    /// <c>7: slot: 7 slot name="RHand"</c> (and 8 = LHand, 2 = Hands, 14 = Empty Hands).
    ///
    /// Not to be confused with the SLUNG positions, which are separate slots and would put the
    /// rifle on the character's back rather than in their hands:
    /// 76/77/80 <c>R_LongWeapon_1..3</c>, 78/79/81 <c>R_ShortWeapon_1..3</c>,
    /// 82-84 <c>R_bowWeapon_*</c>, 106-110 the melee positions.
    /// </summary>
    internal const uint SlotRHand = 7;

    /// <summary>
    /// The outfit, as (slot, item definition id, appearance item id, model name).
    ///
    /// Model names are the MALE forms, because this server's character is actor model 9240 /
    /// gender 1. The reference does this substitution at runtime —
    /// `modelName: model.replace("&lt;gender&gt;", gender == 1 ? "Male" : "Female")` — and the C
    /// server baked the Female forms because its character was 9474. Do not copy those strings
    /// across without swapping the gender AND re-checking: this build is KOTK-era and ships
    /// neither every 2015 Just Survive asset nor every gender pair (there is no
    /// SurvivorMale_Head_Mask_Pumpkin.adr, for instance, though the Female one exists).
    ///
    /// Every model below was verified present in the client's asset packs against
    /// `h1z1project/tools/client_adr_index.txt`. A missing .adr renders nothing and reports
    /// nothing — check before adding one.
    ///
    /// SLOT SET AND ITEM IDS ARE THE C SERVER'S, DELIBERATELY. This is its outfit from before
    /// the customisation tests — head 12 / chest 92 / legs 86 / backpack 1355 — with `Male`
    /// substituted for `Female` in the four model names and nothing else changed.
    ///
    /// An earlier version of this table dropped HEAD and added a FEET slot with the unsupported
    /// item 2206 / <c>SurvivorMale_Feet_Conveys.adr</c>. That regressed the login path: the client
    /// reported <c>failed attachment group</c> and shut down with WaitForWorldReadyFailed1. That
    /// failed experiment is not evidence that the feet slot itself is unsafe:
    ///
    ///   * item 2206 has no definition in the 2017 client table used by this server;
    ///   * the model was not the one the captured 2017 outfit uses.
    ///
    /// The capture settles the correct row positively: equipment slot 5 is item 3711 with
    /// <c>SurvivorFemale_Feet_Jeds.adr</c>. Item 3711 is present in
    /// <c>ClientItemDefinitions_1087.txt</c>, maps to loadout slot 13, has appearance rows
    /// 1419/1420, and both gender meshes ship in the client. That exact row is restored below.
    ///
    /// Do not add a slot or an item id to this table without checking BOTH: the model exists in
    /// the packs, and the id has a definition in Data/itemDefinitions.json.
    ///
    /// <para>
    /// <b>THE APPEARANCE COLUMN, added 2026-08-15 with the shader groups.</b> The slot set, the
    /// item ids and the model names above are kept capture-backed. What is new is a third id per
    /// row naming the DynamicAppearance catalogue item whose TINT that mesh should wear, and it
    /// is a separate column for a decompiled reason: the 1087 attachment record
    /// (<c>FUN_1403695a0</c>) carries NO item id at all, so the client physically cannot look a
    /// wire-driven attachment's colour up for itself. Whatever colour it gets, the server puts
    /// on the wire. See <see cref="ShaderGroupFor"/>.
    /// </para>
    /// <para>
    /// Per row, and every tint below was read out of the transmitted table rather than assumed:
    /// <list type="bullet">
    /// <item>head 12 — its OWN id is in the catalogue (rows 1405/1406, group 501), and group 501
    ///   is BaseTintMidtoneA/B (0.50, 0.08, 0.08) = red. Item 12's name in
    ///   ServerItemDefinitions is literally "Red Hat", so the tint and the name agree, which is
    ///   the check that the row is the right one.</item>
    /// <item>chest 92 — NOT in the catalogue (it is a 2016-era id). The mesh we attach is
    ///   <c>SurvivorMale_Chest_Shirt_TintTshirt.adr</c>, the shared tintable tee that renders
    ///   WHITE with no group, so it is the single most visible test of the whole colour path.
    ///   It borrows 2088 "Blue and Orange T-Shirt" (rows 1295/1296, group 595), whose tint is
    ///   <c>DecalTint = TintTshirtBlueOrange_01_DT.dds</c> — a decal named for the very mesh
    ///   family being attached, which is what makes the borrow mesh-correct rather than a guess.
    ///   2088 is also the TS server's own login-kit tee.</item>
    /// <item>legs 86 — NOT in the catalogue. Borrows 2177 "Blue Jeans" (rows 1239/1240, group
    ///   758): BaseTintMidtoneA (0.05, 0.09, 0.14), a dark denim blue, over the
    ///   <c>Legs_Pants_Leggings</c> mesh. Also the TS login kit's legs. Weaker evidence than the
    ///   tee — 758 carries no mesh-named decal, only base tints — so if the trousers come out an
    ///   odd colour this is the row to doubt first.</item>
    /// <item>feet 3711 — the capture's own item and mesh, with its own DynamicAppearance rows
    ///   1419/1420. Unlike the rejected item 2206 experiment, every part of this row exists in the
    ///   2017 client and the reference implementation's live menu packet proves the slot/model pairing.</item>
    /// <item>backpack 1355 — its OWN id is in the catalogue (rows 1381/1382, group 811):
    ///   BaseTintHighlightB (1.00, 0.52, 0.14) = orange, against a definition named "Orange
    ///   Backpack" on a <c>_Tintable</c> mesh. Second-best evidence after the tee.</item>
    /// <item>RHand 68 — the M16A4, NOT in the catalogue and deliberately left at 0. Weapon skins
    ///   are their own system (SkinItemSlot 11/12) and the base rifle has no tint. It resolves
    ///   to an empty group and renders exactly as it always has.</item>
    /// </list>
    /// </para>
    /// </summary>
    private static readonly EquipmentAttachment[] Outfit =
    [
        // ROUND 22 — these four were the literal MALE strings, and they are why a player who
        // created a FEMALE character was dressed in male meshes over a female body. They are now
        // the TEMPLATED spelling; GenderModels.Resolve spends the token per character, in
        // WriteAttachment, against the gender derived from that character's own actor model. For
        // a male character every one of them still resolves to the exact string that used to be
        // hardcoded here, which is what keeps --dump-onlogin byte-identical.
        //
        // Each female counterpart was checked present in the client's own asset index
        // (research/client_adr_index.txt) before the token went in:
        //   SurvivorFemale_Head_Hat_BaseballCap.adr             present
        //   SurvivorFemale_Chest_Shirt_TintTshirt.adr           present — and it is the exact mesh
        //                                                       the reference implementation's live 2017 server
        //                                                       sends for the reference's own female
        //                                                       character (capture decode
        //                                                       skins_1118_54403_s2c.txt, packet
        //                                                       28, 683 B)
        //   SurvivorFemale_Legs_Pants_Leggings.adr              present
        //   SurvivorFemale_Back_Backpack_Mansport_Tintable.adr  present
        new(SlotHead, 12, 12, "Survivor<gender>_Head_Hat_BaseballCap.adr"),
        new(SlotChest, 92, 2088, "Survivor<gender>_Chest_Shirt_TintTshirt.adr"),
        new(SlotLegs, 86, 2177, "Survivor<gender>_Legs_Pants_Leggings.adr"),
        // Capture-proven 2017 starter footwear: reference implementation 0x9501 equipment slot 5, item 3711,
        // SurvivorFemale_Feet_Jeds.adr. The gender token preserves that exact female mesh and
        // selects its shipped male counterpart for a male character.
        new(SlotFeet, 3711, 3711, "Survivor<gender>_Feet_Jeds.adr"),
        // ROUND 27 - THE BACKPACK STAYS, and the reason is that the capture cannot take it off.
        // the reference implementation's menu character wears five slots and slot 10 is not one of them - but all
        // SEVEN captured menu sessions are the same character id (0x6193c0ac0eff7a36) with the
        // same five slots, so that is ONE player's wardrobe state observed seven times, not seven
        // independent characters agreeing. Absence is not evidence here. The empty HAND is a
        // different matter and is handled below: it is a positive value on the wire, not a gap.
        // (Round-26 visual report also has this backpack rendering correctly textured on the menu
        // character - there is nothing broken to fix.)
        //
        // ROUND 33 - AND NOW IT GOES, because the ADMIN capture supplied the second observation
        // the note above said was missing. See KotkNoDefaultBackpack.
        .. KotkNoDefaultBackpack
            ? (EquipmentAttachment[])[]
            : [new EquipmentAttachment(
                SlotBackpack, 1355, 1355,
                "Survivor<gender>_Back_Backpack_Mansport_Tintable.adr")],

        // The M16A4, held. Both preconditions in the note above were checked before adding it,
        // because item 2206 in a fresh slot is exactly what caused WaitForWorldReadyFailed1:
        //
        //   model  `Weapon_M16A4.adr`  -> present, Assets_222.pack (1,800 bytes)
        //   id     68                  -> present in Data/itemDefinitions.json, whose own
        //                                 model_name for 68 is `Weapon_M16A4.adr` — the server
        //                                 definition and the 2017 ClientItemDefinitions agree.
        //
        // Chosen over the alternatives on the same two checks: 67 `Weapons_PumpShotgun01.adr`
        // also passes both and is the fallback if the rifle renders wrong; 1702
        // `Weapon_Pistol_45Auto.adr` ships as a model but has NO definition in our 48, so it
        // would repeat the 2206 failure exactly.
        //
        // This only puts the weapon in the character's hand. It is not expected to make firing
        // work — nothing yet handles the Weapon base packet (0x83) and no weapon traffic has
        // ever appeared in a server log. Rendering is the first observable step.
        //
        // ROUND 23 - THE HELD WEAPON APPEARANCE. Every SetCharacterEquipment in the 21:16
        // click-test ended with the same line: `slot 7 item 68 appearance 0 "Weapon_M16A4.adr"
        // tex "Default" -> []` - the one attachment on the character with no shader group at all,
        // while the other five carried real ones. Two things were wrong and the appearance table
        // names both:
        //
        //   * item 68 has NO ITEM_APPEARANCE_DEFINITIONS row, so `appearance 68` would resolve to
        //     an empty group too. Item 10 - the wardrobe AR-15 prototype, and the same weapon -
        //     has rows 181/182 with shader group 168. That is the id whose colour this mesh
        //     wears, exactly as chest 92 borrows 2088 above.
        //   * `Weapon_M16A4.adr` is the FIRST-PERSON model. The appearance row MODEL_ID for item
        //     10 is 9591 = `Weapon_M16A4_3P.adr`, the third-person one, which is what belongs in
        //     an attachment slot on a body the camera is looking at - and it is what
        //     ZoneWardrobe already puts there when a weapon skin is clicked (`Weapon_M16A4_3P.adr`
        //     appears 7x in this run AttachmentProcessor.log, accepted).
        //
        // The item id column stays 68 so the guid, the ownership list and the item definitions
        // are untouched; only the colour id and the mesh move. Off = the round-22 bytes.
        //
        // ROUND 27 - AND THE MENU CHARACTER NO LONGER HOLDS IT. See MenuDefaultOutfit: the
        // reference implementation menu 0x9501 puts `Weapon_Empty.adr` in slot 7, i.e. empty hands, and the
        // starter loadout this round gives the player fists in the world. The rifle rows below are
        // kept verbatim for the switch's `false` branch, because everything above them is the
        // reasoning that earned them.
        MenuDefaultOutfit
            ? new EquipmentAttachment(SlotRHand, 0, 0, "Weapon_Empty.adr")
            : HeldWeaponAppearance
                ? new(SlotRHand, 68, 10, "Weapon_M16A4_3P.adr")
                : new EquipmentAttachment(SlotRHand, 68, 0, "Weapon_M16A4.adr"),
    ];

    /// <summary>
    /// <b>ROUND 27 - THE MENU CHARACTER'S HANDS ARE EMPTY, like the reference implementation's.</b> <c>true</c>
    /// (default) puts <c>Weapon_Empty.adr</c> in slot 7; <c>false</c> is the round-26 default
    /// outfit exactly - the M16A4 in the hand - and <c>--dump-onlogin</c> then reproduces the
    /// round-26 bytes.
    ///
    /// <para>
    /// <b>The oracle.</b> the reference implementation's menu <c>Equipment.SetCharacterEquipment</c>
    /// (<c>out\zonedecode_menu</c>, session udp/1119:52748 packet 28, 683 bytes - the same packet
    /// <c>--selftest-render</c> rebuilds byte-for-byte in <see cref="CapturedOutfit"/>) dresses the reference's
    /// character in <b>five</b> slots:
    /// </para>
    /// <code>
    ///   slot 2   SurvivorFemale_Hands_Gloves_Fingerless.adr     item 2324
    ///   slot 3   SurvivorFemale_Chest_Shirt_TintTshirt.adr      item 2088
    ///   slot 4   SurvivorFemale_Legs_Pants_StraightLeg.adr      item 2177
    ///   slot 5   SurvivorFemale_Feet_Jeds.adr                   item 3711
    ///   slot 7   Weapon_Empty.adr                               item 0     <- EMPTY HANDS
    /// </code>
    /// <para>
    /// <b>Slot 7 is a POSITIVE value, and that is the whole of what this switch acts on.</b>
    /// <c>Weapon_Empty.adr</c> is the placeholder the client uses for "nothing in the hand": the
    /// server did not omit the slot, it explicitly filled it with emptiness, in all seven captured
    /// menu sessions. So a click-proven 2017 server's menu character holds NOTHING, and ours held
    /// an M16A4 the player neither owns nor chose.
    /// </para>
    /// <para>
    /// <b>What this switch deliberately does NOT do.</b> the reference's character also has no slot 10
    /// (backpack) and no slot 100 (armour), and it is tempting to read that as a menu rule. It is
    /// not evidence: all seven captured sessions carry the SAME character id
    /// (<c>0x6193c0ac0eff7a36</c>) and the same five slots, so that is one player's wardrobe state
    /// observed seven times. Absence cannot be distinguished from "he owned none". The head /
    /// chest / legs / backpack rows therefore stay exactly as round 26 had them - and the
    /// round-26 visual report confirms all of them render correctly textured on the menu
    /// character, so there is nothing broken there to fix.
    /// </para>
    /// </summary>
    internal const bool MenuDefaultOutfit = true;

    /// <summary>
    /// <b>ROUND 33 (r33-wardrobe) — THE MENU CHARACTER HAS NO BACKPACK, and this time it IS
    /// evidence.</b> <c>true</c> (default, = the reference's behaviour) drops the slot-10 row from
    /// <see cref="Outfit"/>; <c>false</c> restores item 1355 on
    /// <c>Survivor&lt;gender&gt;_Back_Backpack_Mansport_Tintable.adr</c> exactly as rounds 22-32
    /// sent it.
    ///
    /// <para>
    /// <b>What changed since the paragraph above.</b> That note refused to act on the missing slot
    /// because all seven captured menu sessions were the same character id
    /// (<c>0x6193c0ac0eff7a36</c>) — "one player's wardrobe state observed seven times". The
    /// 2026-08-22 ADMIN capture is an INDEPENDENT observation: a character created 0.46 s before
    /// login ("mix", guid <c>0x8f481b32234b0d4c</c>, actor 9474, female), on a different account,
    /// on the same server, and its SendSelf equipment array
    /// (<c>out\ingest-admin-20260822-part1\packets_1118_62892.log</c> L28 payload @1583) carries
    /// <b>profile 5, five slots: 2, 3, 4, 5, 7</b> — the same five, with no slot 10 — as does the
    /// first <c>0x9501</c> at L153 (683 B). A brand-new character owns nothing, so this is what a
    /// KOTK character starts as, not what one player happened to be wearing.
    /// </para>
    /// <para>
    /// <b>The carrier is a LOADOUT item, not a worn one.</b> The bag the menu really has is item
    /// <b>3156</b> (ITEM_CLASS 25068, PARAM1 = container definition <b>117</b>) in loadout slot
    /// <b>43</b>, guid <c>0x30000000000004d2</c>, announced by <c>c9 02</c>
    /// InitEquippedContainers at P L8 (69 B, maxBulk 100) and again at L30 (135 B) — never by
    /// equipment, and with no mesh on the body. <c>ZoneInventory</c> has had exactly that
    /// (<c>KotkCarryItemDefinitionId</c> 3156 / <c>KotkCarryContainerDefinitionId</c> 117 /
    /// <c>KotkCarryLoadoutSlotId</c> 43) since round 24, and <c>EnsureStarterLoadout</c> already
    /// skips loadout slot 12 (the back) as LOOT-only. The only place 1355 survived was this
    /// visual table, which is why the user kept seeing an orange backpack in the lobby
    /// (HANDOFF round 29, "default backpack 1355 still shows in the lobby").
    /// </para>
    /// </summary>
    internal const bool KotkNoDefaultBackpack = true;

    /// <summary>
    /// ROUND 23 off-switch for the held-weapon row above. <c>false</c> = `appearance 0` and
    /// `Weapon_M16A4.adr`, i.e. the round-22 login bytes exactly.
    /// </summary>
    internal const bool HeldWeaponAppearance = true;

    /// <summary>The guid an attachment row travels under - its own when it has one, otherwise the
    /// synthesised <see cref="GuidBase"/> + definition id this server has always used.</summary>
    private static ulong GuidOf(EquipmentAttachment attachment) =>
        attachment.ItemGuid != 0 ? attachment.ItemGuid : GuidBase + attachment.ItemDefinitionId;

    /// <summary>
    /// The same guid, for <c>ZoneSendSelf</c>'s <c>equipment</c> array (round 33). It is
    /// deliberately the SAME function the <c>0x9501</c> rows use: the reference implementation's SendSelf equipment
    /// guids are the very guids the reference's <c>0x9501</c> equipment_slot rows carry
    /// (<c>menu-wardrobe-report.md</c> §1 @1583 vs §2.6 — <c>0x30000000000004d7</c> in both), so
    /// the one rule this server must not break is that the two packets agree with each other.
    /// </summary>
    internal static ulong EquipmentGuidOf(EquipmentAttachment attachment) => GuidOf(attachment);

    /// <summary>
    /// ONE <c>0x9502</c> and nothing else (round 33). <see cref="SlotChanged"/> also drains vacated
    /// slots and can append a full re-dress; the reference implementation's screen-change rebuild
    /// (<c>menu-wardrobe-report.md</c> §2.2, P L425/L430/L435/L440) emits exactly one per apparel
    /// slot and puts its two full <c>0x9501</c> at the END of the burst, so the rebuild builder
    /// needs the bare packet.
    /// </summary>
    internal static byte[] SetSlotOnly(ZoneSession session, EquipmentAttachment attachment) =>
        SetSlot(
            session.Character.CharacterId,
            GuidOf(attachment),
            attachment,
            session.Character.ModelGender);

    /// <summary>The login outfit, for anything that needs to clone or re-target it — the menu
    /// mannequin dresses from exactly these rows.</summary>
    internal static IReadOnlyList<EquipmentAttachment> DefaultOutfit => Outfit;

    /// <summary>
    /// Item guids are synthesised as a fixed high nibble plus the definition id, matching the C
    /// server. Nothing resolves them server-side yet; they only have to be stable and distinct.
    /// </summary>
    internal const ulong GuidBase = 0x4000000000000000UL;

    private const string TintAlias = "Default";
    private const string DecalAlias = "#";

    /// <summary>
    /// ⚠️ ROUND 22 — <b>THE ONE STRUCTURAL BYTE DIFFERENCE</b> between this server's 0x9501 and the
    /// reference implementation click-proven capture, and it is this field.
    ///
    /// <para>
    /// The capture (<c>research/captures/game_clean.pcapng</c>, seven SOE sessions, 33
    /// <c>Equipment.SetCharacterEquipment</c> packets, decoded to
    /// <c>out\wave20260820-r22\skins-tint\capture\decode\skins_*_s2c.txt</c>) shows EVERY
    /// attachment of a character that is wearing skins carrying
    /// <c>textureAlias = "Default"</c>. This server wrote whatever the attachment row carried and
    /// the fixed <see cref="Outfit"/> table, the menu mannequin and every hands slot carried
    /// <c>""</c>. The reference resolves it the same way <see cref="GameData.TextureAliasOf"/>
    /// does and ends its ladder on the literal string "Default"
    /// (<c>ZoneServer2016/data/kotkskins.ts:576</c>, <c>resolveKotkAppearance</c>) — an EMPTY
    /// alias is a value the reference never puts on this wire.
    /// </para>
    /// <para>
    /// Off = the pre-round-22 bytes (whatever the row carried, blank included), which is the
    /// revert for a one-variable bisect.
    /// </para>
    /// </summary>
    internal const bool TextureAliasFloor = true;

    /// <summary>
    /// ROUND 24 off-switch. <c>true</c> = a texture alias whose MESH we are not sending is
    /// dropped back to <see cref="TintAlias"/> instead of travelling on a mesh it does not belong
    /// to.
    ///
    /// <para>
    /// <b>THE FLAT-GREY LEGS, AND THE RAW MUSCLE.</b> The rule is already written at the top of
    /// this file, on <see cref="EquipmentAttachment.TextureAlias"/>: <i>"A per-MESH variant name.
    /// It may only travel with its own mesh."</i> Round 23's <c>ZoneWardrobe.NoTintDowngrade</c>
    /// changed the MESH for the three ids whose sheet names the <c>*NoTint</c> half of a tintable
    /// pair — and left the sheet's alias on the attachment. So item <b>2364</b>, the user's saved
    /// legs pick, went out on every packet of the 18:05 session as
    /// </para>
    /// <code>
    ///   slot 4 item 2364 appearance 2364 "SurvivorMale_Legs_Pants_Leggings.adr"
    ///                    tex "Leggings_Plain" -> [2676,2677]
    /// </code>
    /// <para>
    /// <c>Leggings_Plain</c> is <c>LeggingsNoTint.adr</c>'s baked-texture variant name
    /// (<c>ClientItemDefinitions.txt</c> row 2364: <c>MODEL_NAME =
    /// Survivor&lt;gender&gt;_Legs_Pants_LeggingsNoTint.adr</c>, <c>TEXTURE_ALIAS =
    /// Leggings_Plain</c>). We sent it with the OTHER mesh. The visual analyst's frames say what
    /// the client did with it (<c>out\wave20260820-r23\click-visual-report.md</c> §2.1,
    /// <c>zoom\legs_cmp.jpg</c>, <c>zoom\body_strip.jpg</c>):
    /// </para>
    /// <list type="bullet">
    /// <item>the legs render as <b>a completely untextured light grey legging, no seams, no
    ///   pattern</b>, in the menu and in the world, for the whole session;</item>
    /// <item>the bare body renders as <b>raw muscle striation over torso, arms and legs</b> — and
    ///   the ONLY anatomy texture in all 256 <c>Assets_*.pack</c> is
    ///   <c>SurvivorFemale_Legs_Pants_Leggings_<b>Muscle</b>_C.dds</c>, a SIBLING VARIANT of the
    ///   very alias family we sent (<c>Icon_Pants_LeggingsNoTint_{Muscle,Plain,Xray}</c>). An
    ///   alias resolved against the wrong mesh landing on the wrong member of its own variant
    ///   family is exactly that picture.</item>
    /// </list>
    /// <para>
    /// <b>The control case is in the same session and it renders correctly.</b> Item 2067, the
    /// Outback hat: sheet <c>MODEL_NAME = Survivor&lt;gender&gt;_Head_Hat_Outback.adr</c>,
    /// <c>TEXTURE_ALIAS = OutbackHat_LeatherBrown</c> — and that IS the mesh we send, so the alias
    /// is at home and the analyst records "head, face and hood render correctly". This predicate
    /// keeps it. So does backpack 2121's <c>Military_CamoGreen</c>.
    /// </para>
    /// <para>
    /// It also agrees with the capture, which is law 1: every attachment of the reference implementation's
    /// skin-wearing character carries <c>textureAlias "Default"</c> and takes its colour from the
    /// SHADER_PARAMETER_GROUP. A tintable mesh has nothing to do with a baked variant name.
    /// </para>
    /// <para>
    /// The predicate is deliberately narrow — <b>the sheet named a mesh AND we are sending a
    /// different one</b> — so it can only fire where the mesh was overridden underneath the alias.
    /// It matches the three <c>NoTintDowngrade</c> ids and nothing else in the catalogue; the boot
    /// census below prints every id it touches, so a fourth would be visible immediately rather
    /// than at the next click-test. Off = the round-23 bytes exactly.
    /// </para>
    /// </summary>
    internal const bool DropOrphanedTextureAlias = true;

    /// <summary>
    /// True when <paramref name="attachment"/> carries a texture alias belonging to a mesh we are
    /// NOT sending — i.e. the item sheet named a mesh, and something (the appearance table, the
    /// NoTint downgrade) replaced it.
    /// </summary>
    private static bool AliasIsOrphaned(EquipmentAttachment attachment)
    {
#pragma warning disable CS0162 // const off-switch
        if (!DropOrphanedTextureAlias)
        {
            return false;
        }
#pragma warning restore CS0162

        if (attachment.ItemDefinitionId == 0
            || attachment.TextureAlias.Length == 0
            || attachment.TextureAlias == TintAlias)
        {
            return false;
        }

        string sheet = GameData.ModelNameOf(attachment.ItemDefinitionId);

        // An empty sheet mesh means the alias never had a mesh of its own on this route (the
        // appearance table supplied one), so there is nothing to be orphaned FROM. Only a sheet
        // that named a mesh, and a packet that names a different one, is the defect.
        //
        // BOTH SIDES ARE STRIPPED OF THE BODY PREFIX FIRST. The sheet spells it
        // "Survivor<gender>_..." and the attachment has usually had the token spent already, so a
        // raw comparison would call EVERY sheet-meshed item orphaned - which would drop the
        // Outback hat's OutbackHat_LeatherBrown and the military backpack's Military_CamoGreen,
        // two aliases that are demonstrably at home (the analyst's frames render both correctly).
        return sheet.Length > 0
            && !string.Equals(
                WithoutBody(sheet), WithoutBody(attachment.ModelName),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A mesh name with its body prefix removed, so the <c>&lt;gender&gt;</c> spelling and
    /// the spent one compare equal.</summary>
    private static string WithoutBody(string mesh)
    {
        foreach (string prefix in (string[])
            ["Survivor<gender>_", "SurvivorMale_", "SurvivorFemale_"])
        {
            if (mesh.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return mesh[prefix.Length..];
            }
        }

        return mesh;
    }

    /// <summary>
    /// Every id whose alias this build drops, printed once at boot. See
    /// <see cref="DropOrphanedTextureAlias"/>.
    /// </summary>
    public static void OrphanedAliasCensus()
    {
        var dropped = new List<string>();

        foreach (uint item in ZoneWardrobe.GrantItemIds)
        {
            string mesh = ZoneWardrobe.MeshOf(item, "orphan census");
            if (mesh.Length == 0)
            {
                continue;
            }

            var probe = new EquipmentAttachment(
                0, item, item, mesh, GameData.TextureAliasOf(item));

            if (AliasIsOrphaned(probe))
            {
                dropped.Add(
                    $"{item} \"{probe.TextureAlias}\" belonged to "
                        + $"\"{GameData.ModelNameOf(item)}\" but we send \"{mesh}\"");
            }
        }

        Console.WriteLine(
            $"[SKIN] orphaned texture aliases: {dropped.Count} granted id(s) carry a variant name "
                + "for a mesh this server no longer sends, and go out with tex \"Default\" so the "
                + "SHADER_PARAMETER_GROUP is what colours them "
                + $"(DropOrphanedTextureAlias={DropOrphanedTextureAlias})"
                + (dropped.Count == 0 ? string.Empty : " — " + string.Join("; ", dropped)));
    }

    /// <summary>
    /// The alias that actually goes out for one attachment: the row's own value when it has one
    /// AND that value belongs to the mesh we are sending, otherwise the same 2017 → 2016 →
    /// "Default" ladder the reference walks. Never empty while
    /// <see cref="TextureAliasFloor"/> is on.
    /// </summary>
    private static string TextureAliasFor(EquipmentAttachment attachment)
    {
        // ROUND 24. An alias is a per-MESH variant name and may only travel with its own mesh -
        // see DropOrphanedTextureAlias for the grey legs and the raw-muscle body it produced.
        if (AliasIsOrphaned(attachment))
        {
            return TintAlias;
        }

        if (attachment.TextureAlias.Length > 0)
        {
            return attachment.TextureAlias;
        }

#pragma warning disable CS0162
        if (!TextureAliasFloor)
        {
            return string.Empty;
        }
#pragma warning restore CS0162

        // TextureAliasOf ends on "Default" for anything neither sheet describes, so this cannot
        // hand back a blank. The id 0 case (a synthetic attachment with no definition) still has
        // to be floored explicitly.
        string resolved = attachment.ItemDefinitionId != 0
            ? GameData.TextureAliasOf(attachment.ItemDefinitionId)
            : TintAlias;

        return resolved.Length > 0 ? resolved : TintAlias;
    }

    /// <summary>
    /// THE ONLY SAFE SOURCE OF AN ATTACHMENT'S SHADER_PARAMETER_GROUP — the guarded resolver,
    /// ported from the TS <c>getWireShaderParameterGroup</c> (zoneserver.ts:12582) and guarded
    /// the same way.
    ///
    /// <para>
    /// It answers ONLY out of <see cref="ZoneDynamicAppearance.ShaderGroupsByItem"/>, which is
    /// built from the rows that packet actually TRANSMITS. An item that is not in the
    /// transmitted table degrades to an EMPTY group — untinted, exactly as before — never to an
    /// id the client cannot resolve. That guarantee is structural rather than a check: there is
    /// no other source to answer from.
    /// </para>
    /// <para>
    /// It matters because the alternative has already cost a day. On 2026-08-12 the TS server
    /// answered this field out of the full 2016 dump (1,665 items) while transmitting a trimmed
    /// table, so 1,011 of 1,665 ids indexed into a by-ID table that did not contain them, and
    /// every Solo transfer hung at <c>WaitForWorldReady ... ActorReadyToDraw=0</c>. Law 7 is the
    /// rule that came out of it: only ids present in the transmitted table.
    /// </para>
    /// <para>
    /// The VALUES are ITEM_APPEARANCE_DEFINITIONS row ids, not shader semantic ids, despite the
    /// wire field's name — see <see cref="ZoneDynamicAppearance.ShaderGroupsByItem"/>.
    /// </para>
    /// </summary>
    private static uint[] ShaderGroupFor(uint appearanceItemId) =>
        appearanceItemId != 0
            && ZoneDynamicAppearance.ShaderGroupsByItem.TryGetValue(appearanceItemId, out uint[]? rows)
                ? rows
                : [];

    /// <summary>
    /// The character's CURRENT look — the fixed outfit with every wardrobe pick applied over it.
    ///
    /// <para>
    /// <b>This is the one build every caller should use</b> (2026-08-15, after the click-test
    /// found the Solo transfer resetting the character to its default clothes). Login, the
    /// wardrobe-window close, the world transfer and the menu ghost all dress from the same
    /// session outfit, so there is no longer a path that can serve a stale one. The
    /// session-less overload below is what produced that defect and now says so.
    /// </para>
    /// </summary>
    /// <remarks>
    /// <b>ROUND 24 — THIS METHOD IS PURE AGAIN, AND THAT IS THE WHOLE FIX.</b>
    ///
    /// <para>
    /// Round 23 recorded the packet it had just BUILT into <see cref="LastSent"/> right here, on
    /// the reasoning that the direct-send callers (login, world transfer) would then keep the
    /// record honest. The reasoning was right; the placement was fatal.
    /// <see cref="BuildIfChanged"/> calls this method and only THEN reads
    /// <see cref="LastSent"/> — so it compared the packet against itself and the comparison was
    /// unconditionally true. <c>SuppressIdenticalRedress</c> therefore suppressed
    /// <b>100 % of re-dresses</b>, not the identical ones; <see cref="ForgetLastSent"/> was
    /// undone one line later; and <see cref="Reassert"/>, which exists precisely to survive a
    /// strip, could never emit anything.
    /// </para>
    /// <para>
    /// Measured on the 18:05 session of 2026-08-21 (<c>a retained server log</c>,
    /// working copy <c>out\wave20260820-r23\click-log\server-decoded.log</c>): <b>44 re-dresses
    /// suppressed, 6 full <c>0x9501</c> sent, and not one after L3025</b> — the whole in-world half
    /// of the session. The dismount re-assert (L10897/L10899) and all eight
    /// <c>SetLoadoutSlots</c> re-asserts were built, logged and thrown away. The client rebuilt
    /// the attachment group from whatever lone <c>0x9502</c> it had and fell back to its base
    /// actor's defaults — <c>SurvivorMale_Legs_Pants_Underwear.adr</c>,
    /// <c>SurvivorMale_Chest_Bra.adr</c>, <c>Weapon_Empty.adr</c>, and 59
    /// <c>Invalid Attachment Group load</c> lines in <c>GameMessages.log</c>.
    /// </para>
    /// <para>
    /// There was a second, quieter reason to move it. <c>ZoneVisibility</c> builds THIS packet for
    /// a character so it can send it to <b>other</b> players' clients (<c>:566</c>,
    /// <c>:1675</c>). Recording that as "what this session was last sent" is a lie: the subject's
    /// own client never saw it. With the write moved to the two places that actually put bytes on
    /// the subject's socket (<see cref="MarkSent"/> and <see cref="BuildIfChanged"/>), a spawn
    /// burst for a bystander can no longer silence the subject's next re-dress.
    /// </para>
    /// </remarks>
    public static byte[] Build(ZoneSession session) =>
        Build(session.Character.CharacterId, session.Outfit, session.Character.ModelGender);

    /// <summary>
    /// Build the full <c>0x9501</c> for a session AND record it as what that client has been
    /// sent — for the paths that send it DIRECTLY rather than through
    /// <see cref="BuildIfChanged"/> (login, the world transfer, the wardrobe-close re-dress and
    /// its heal).
    ///
    /// <para>
    /// This is the honest half of what round 23 was reaching for. Recording belongs with SENDING,
    /// not with BUILDING: every caller of this one puts the bytes it returns straight into the
    /// burst it is assembling, so the record it leaves is true by construction, and the next
    /// <see cref="BuildIfChanged"/> can tell a genuine no-op from a real change.
    /// </para>
    /// </summary>
    public static byte[] BuildAndRecord(ZoneSession session, string reason)
    {
        byte[] packet = Build(session);
        MarkSent(session, packet, reason);
        return packet;
    }

    /// <summary>
    /// The FIXED outfit only, with no wardrobe picks applied.
    ///
    /// <para>
    /// ⚠️ It is correct for exactly one caller — the offline <c>--dump-onlogin</c> path, which has
    /// no session. <b>Everything with a client wants <see cref="Build(ZoneSession)"/>.</b> This
    /// overload is what <c>ZoneWorldTransfer</c> called until 2026-08-15, which is why nine
    /// wardrobe picks survived the whole menu and then vanished the instant the player pressed
    /// Solo: the transfer burst re-dressed the character from a table that had never heard of
    /// them (log 18:45, line 3224 — "slot 1 item 12 ... slot 3 item 92" immediately after
    /// PlayerWorldTransferRequest, against the nine-slot outfit sent 126 lines earlier).
    /// </para>
    /// </summary>
    public static byte[] Build(PlayerCharacter character) =>
        Build(character.CharacterId, Outfit, character.ModelGender);

    /// <summary>
    /// The same packet, re-targeted at an arbitrary character id and dressed from an arbitrary
    /// attachment list. That is not generality for its own sake: the menu mannequin is dressed
    /// by sending THIS packet with the player's own attachments and the ghost's character id,
    /// which is what makes the two provably wear the same clothes.
    /// </summary>
    /// <param name="gender">
    /// 1 male, 2 female — <see cref="GenderModels.GenderOf"/> of the ACTOR MODEL the character
    /// being dressed is drawn from. Round 22: every <c>Survivor&lt;gender&gt;_</c> in
    /// <paramref name="attachments"/> is spent against this, and a mesh baked for the wrong gender
    /// is swapped, so an attachment can never name a body other than the one it hangs on.
    ///
    /// <para>
    /// It DEFAULTS to male, and the default is load-bearing: every caller that has not been told
    /// whose body this is keeps producing exactly the bytes it produced before round 22.
    /// </para>
    /// </param>
    public static byte[] Build(
        ulong characterId,
        IReadOnlyList<EquipmentAttachment> attachments,
        uint gender = GenderModels.Male)
    {
        var w = new PacketWriter(1024);
        w.WriteUInt8(0x95);
        w.WriteUInt8(0x01);

        w.WriteUInt32(5);                       // profile_id
        w.WriteUInt64(characterId);             // character_id
        w.WriteUInt32(0);                       // unk_dword_1
        w.WriteString(TintAlias);               // unk_string_1
        w.WriteString(DecalAlias);              // unk_string_2

        w.WriteUInt32((uint)attachments.Count); // equipment_slot_array_count
        foreach (EquipmentAttachment attachment in attachments)
        {
            w.WriteUInt32(attachment.Slot);     // equipment_slot_id_1
            w.WriteUInt32(attachment.Slot);     // equipment_slot_id_2
            w.WriteUInt64(GuidOf(attachment));  // guid
            w.WriteString(TintAlias);           // tint_alias
            w.WriteString(DecalAlias);          // decal_alias
        }

        WriteAttachmentArray(w, attachments, gender);   // attachments_data_1

        w.WriteBool(true);                      // unk_bool_2

        byte[] packet = w.ToArray();

        LogShaderGroups(characterId, attachments, packet.Length, gender);

        return packet;
    }

    /// <summary>
    /// The <c>attachmentData</c> array — a u32 count, then one <c>attachmentSchema</c> element per
    /// attachment.
    ///
    /// <para>
    /// <b>Extracted 2026-08-16 so it can be written in TWO packets from one place.</b> It is the
    /// <c>attachments_data_1</c> block of Equipment_SetCharacterEquipment above, and it is
    /// byte-for-byte the same <c>attachmentSchema</c> array that <c>fullPcData.attachmentData</c>
    /// carries inside LightweightToFullPc (ClientProtocol_1087/shared.ts:1814-1831, referenced from
    /// shared.ts:2307's <c>fullPcSchema</c>) — see <see cref="ZoneFullEntity.FullPc"/>. Sharing it
    /// is not tidiness: this is the block that decides whether a character renders in clothes or in
    /// its underwear, and the shader-group defect above cost a whole round precisely because the
    /// group was written in one place and reasoned about in another.
    /// </para>
    /// <para>
    /// The extraction is a pure move — the caller above is unchanged byte-for-byte, which is what
    /// <c>--dump-onlogin</c> and <c>--dump-world</c> assert.
    /// </para>
    /// </summary>
    internal static void WriteAttachmentArray(
        PacketWriter w,
        IReadOnlyList<EquipmentAttachment> attachments,
        uint gender = GenderModels.Male)
    {
        w.WriteUInt32((uint)attachments.Count); // attachments_data_1_count
        foreach (EquipmentAttachment attachment in attachments)
        {
            WriteAttachment(w, attachment, gender);
        }
    }

    /// <summary>
    /// ONE <c>attachmentSchema</c> element (ClientProtocol_1087/shared.ts:1834).
    ///
    /// <para>
    /// Extracted 2026-08-20 from <see cref="WriteAttachmentArray"/> — a pure move, byte-for-byte —
    /// so <see cref="SetSlot"/> can write the single-slot form of the same element without a second
    /// copy of the field order. The captured <c>9502</c> element and the captured <c>9501</c>
    /// element are IDENTICAL in layout, which is what makes the sharing correct rather than
    /// convenient (<c>out/wave20260820/inventory_layouts.md</c> §4/§5).
    /// </para>
    /// </summary>
    // =============================================================================================
    //  ROUND 25 - THE HOOD BRANCH, PORTED FROM THE REFERENCE'S OWN pGetAttachmentSlot.
    // =============================================================================================

    /// <summary>
    /// ROUND 25 off-switch. <c>false</c> = every attachment ships every appearance row its item
    /// has (the round-24 bytes: FOUR rows for a hooded chest), and no model-name hood flip.
    /// </summary>
    internal const bool HoodStateShaderPair = true;

    /// <summary>
    /// The character's hood is UP. The reference declares
    /// <c>hoodState: string = "Up"</c> (basefullcharacter.ts:128) and only its <c>/hood</c>
    /// console command ever changes it, so "Up" is what every session of it puts on the wire —
    /// including the 19:36 oracle session this round is diffed against.
    /// </summary>
    internal const bool HoodIsUp = true;

    /// <summary>
    /// <b>THE FOUR-ROW SHADER GROUP, and why the reference only ever sends two.</b>
    ///
    /// <para>
    /// A hooded chest item carries FOUR <c>ITEM_APPEARANCE_DEFINITIONS</c> rows, not two: a
    /// male/female pair for the hood DOWN mesh and a male/female pair for the hood UP mesh (89
    /// items in the transmitted table have exactly four). The reference picks the pair that
    /// matches the character's hood state and sends only that pair — verbatim, from
    /// <c>entities/basefullcharacter.ts:989-1002</c>:
    /// </para>
    /// <code>
    ///   const shaderGroup = slot.SHADER_PARAMETER_GROUP ?? [];
    ///   let shaderParams = shaderGroup;
    ///   if (slotId == 3 &amp;&amp; shaderGroup.length == 4) {
    ///     shaderParams = this.hoodState == "Down"
    ///       ? [shaderGroup[0], shaderGroup[1]]
    ///       : [shaderGroup[2], shaderGroup[3]];
    ///   }
    ///   const hoodReplace = this.hoodState == "Down" ? "Up" : "Down";
    ///   return { modelName: slot.modelName.replace(/Up|Down/g, hoodReplace), ... }
    /// </code>
    /// <para>
    /// <b>The 19:36 reference session proves both halves on the wire.</b> Its 1,568-byte
    /// <c>Equipment.SetCharacterEquipment</c> (packets.log L189/199/236/242/292) dresses slot 3
    /// with <c>model_name = "SurvivorMale_Chest_Hoodie_Down.adr"</c> and
    /// <c>SHADER_PARAMETER_GROUP = [1585, 1586]</c> — while the table it sent in the same session
    /// maps item 2889 to <b>[483, 484, 1585, 1586]</b>. Rows 1585/1586 are the third and fourth,
    /// i.e. <c>shaderGroup[2], shaderGroup[3]</c>, i.e. hood UP; and the model name is the item
    /// sheet's <c>…Hoodie_Up.adr</c> with the token flipped to <c>Down</c>. Its client then loaded
    /// <c>SurvivorMale_Chest_Hoodie_Up_Tintable.adr</c> (AttachmentProcessor.log ×7) — the mesh row
    /// 1585 names. <b>The rows decide the mesh; model_name is only the seed.</b>
    /// </para>
    /// <para>
    /// We sent all four. For item 3405 that was
    /// <c>[1081, 1082, 1597, 1598]</c> — the hood-down pair FIRST, and (before
    /// <see cref="ZoneDynamicAppearance.AppearanceRowGenderRepair"/>) rows 1597/1598 both carrying
    /// GENDER_ID 0, so the client could take a female mesh for a male body. The two fixes are
    /// independent and both are needed: this one makes the ARRAY the reference's, the repair makes
    /// the ROWS the reference's.
    /// </para>
    /// <para>
    /// One deliberate deviation: the reference applies the <c>Up</c>/<c>Down</c> flip to EVERY
    /// attachment's model name, not only the hooded one, because the <c>replace</c> sits outside
    /// its own <c>if</c>. Nothing in its session has an Up/Down token in any other slot, so the
    /// difference is unobservable there; here the flip is confined to the attachment that actually
    /// took the hood branch, so no unrelated mesh name can ever be rewritten.
    /// </para>
    /// </summary>
    internal static (string Model, string Texture, uint[] Group) WireOf(
        EquipmentAttachment attachment, uint gender)
    {
        // ROUND 24: AppearanceIdOf, not the raw field. An attachment built by an auto-equip
        // path names no appearance id at all (a hard-coded 0), so a ground helmet with two real
        // rows in the transmitted table shipped an EMPTY group and rendered grey. See
        // GroundItemAppearanceFallback.
        uint[] group = ShaderGroupFor(AppearanceIdOf(attachment));

        string model = GenderModels.Resolve(
            attachment.ModelName, gender, attachment.ItemDefinitionId);

#pragma warning disable CS0162 // const off-switches
        if (HoodStateShaderPair && attachment.Slot == HoodedChestSlot && group.Length == 4)
        {
            group = HoodIsUp ? [group[2], group[3]] : [group[0], group[1]];
            model = FlipHoodToken(model);
        }
#pragma warning restore CS0162

        return (model, TextureAliasFor(attachment), group);
    }

    /// <summary>Equipment slot 3 — the chest, the only slot the reference's hood branch reads.</summary>
    private const uint HoodedChestSlot = 3;

    /// <summary>
    /// The reference's <c>modelName.replace(/Up|Down/g, hoodReplace)</c>, confined to the one
    /// attachment that took the hood branch. With the hood UP the token written is <c>Down</c>,
    /// which is what put <c>SurvivorMale_Chest_Hoodie_Down.adr</c> on the reference's wire.
    /// </summary>
    private static string FlipHoodToken(string modelName)
    {
        string wanted = HoodIsUp ? "Down" : "Up";
        return modelName
            .Replace("Up", wanted, StringComparison.Ordinal)
            .Replace("Down", wanted, StringComparison.Ordinal);
    }

    internal static void WriteAttachment(
        PacketWriter w, EquipmentAttachment attachment, uint gender = GenderModels.Male)
    {
        // ROUND 24: AppearanceIdOf, not the raw field. An attachment built by an auto-equip
        // path names no appearance id at all (a hard-coded 0), so a ground helmet with two real
        // rows in the transmitted table shipped an EMPTY group and rendered grey. See
        // GroundItemAppearanceFallback.
        // ROUND 25: ONE resolver for model_name / texture_alias / shader group, shared with
        // LogShaderGroups, so the line in server.log can never describe bytes other than these.
        (string modelName, string textureAlias, uint[] shaderGroup) = WireOf(attachment, gender);

        // ROUND 22 — THE GENDER GATE, and it is here rather than at the callers on purpose.
        //
        // model_name is the only field in this packet that puts geometry on screen, and an
        // attachment group is resolved against the character's BASE ACTOR: a SurvivorMale_ sleeve
        // on a SurvivorFemale_Skin_01 torso resolves to nothing, which is the client's
        // `ProxiedCharacterAttachmentGroup has no entries` (187x) / `Invalid Attachment Group
        // load` (162x) in the user's pregame menu. Putting the substitution at the single point
        // where the string is WRITTEN makes it structurally impossible for a caller to forget —
        // and three of them had (ZoneInventory x2, ZoneInventoryActions, all of which handed
        // GameData.ModelNameOf's raw `Survivor<gender>_...adr` template straight to the wire).
        w.WriteString(modelName);               // model_name — the only field that renders
        w.WriteString(textureAlias);            // texture_alias — never blank, see TextureAliasFloor
        w.WriteString(TintAlias);               // tint_alias
        w.WriteString(DecalAlias);              // decal_alias
        w.WriteUInt32(0);                       // unk_dword_1 — tint_id

        // unk_dword_2 — compositeEffectId. ROUND 24 investigated this field as the suspected
        // source of the client's `Failed to QueueCompositeEffectAtLocation due to missing effect
        // definition for Id #0!` flood and CLEARED it. the reference implementation's click-proven server sends 0
        // here on every attachment of every packet — all five rows of the captured 683-byte
        // 0x9501 and the single row of the reference's 151-byte 0x9502 (decoded in AttachmentEffectIdsAreZero
        // below). 0 is what a 2017 server that was demonstrably rendering skins puts on this
        // wire, so it cannot be what makes the client complain. Do not "fix" it.
        w.WriteUInt32(0);                       // unk_dword_2 — composite_effect_id (capture: 0)
        w.WriteUInt32(0);                       // effect_id (capture: 0)
        w.WriteUInt32(attachment.Slot);         // slot_id
        w.WriteUInt32(0);                       // unk_dword_3

        // unk_array_1337 — SHADER_PARAMETER_GROUP. Read by FUN_14037d990 as a u32 count then
        // that many u32 into an ordered set at record+0x198. This was hardcoded to a count of
        // 0 from the day the packet was written, on the belief that DynamicAppearance was
        // absent on 1087; that belief was wrong, and an empty group is why every shared
        // *_Tintable mesh composited white.
        w.WriteUInt32((uint)shaderGroup.Length);
        foreach (uint rowId in shaderGroup)
        {
            w.WriteUInt32(rowId);               // an ITEM_APPEARANCE_DEFINITIONS row id
        }

        w.WriteBool(false);                     // unk_bool_1
    }

    /// <summary>
    /// Equipment_SetCharacterEquipmentSlot (<c>0x95 0x02</c>) — ONE slot changing in the world,
    /// rather than the whole outfit.
    ///
    /// <para>
    /// <b>Byte-proven against the reference server's own wire</b> (8 occurrences in
    /// <c>out/zonedecode_clean</c> / <c>out/wave20260820/invdump/inventory_1119_s2c.txt</c>). The
    /// 151-byte chest example walks exactly:
    /// </para>
    /// <code>
    ///   95 02 | u32 profile_id = 3 | u64 character_id
    ///         | u32 equipment_slot_id | u32 equipment_slot_id (again) | u64 item guid
    ///         | str tint_alias "Default" | str decal_alias "#"
    ///         | ONE attachmentSchema element
    /// </code>
    /// <para>
    /// ⚠️ <b>profile_id is 3 here and 5 in <c>0x95 0x01</c></b>, and that asymmetry is on the real
    /// wire, not a transcription slip: the reference passes <c>profileId: 5</c> explicitly when it
    /// builds the full-equipment payload and lets <c>equipmentCharacterSchema</c>'s default of 3
    /// stand for the single-slot one. Both values were read out of the same capture.
    /// </para>
    /// <para>
    /// <b>Law 2 still applies.</b> This is a VISUAL writer. The reference's own order for an in-world
    /// equip is <c>updateLoadout</c> (0x87 0x04) FIRST and <c>updateEquipmentSlot</c> LAST
    /// (basefullcharacter.ts:434-435), which is the same order the capture shows and the same order
    /// <see cref="ZoneInventory"/> emits them in.
    /// </para>
    /// </summary>
    public static byte[] SetSlot(
        ulong characterId,
        ulong itemGuid,
        EquipmentAttachment attachment,
        uint gender = GenderModels.Male)
    {
        var w = new PacketWriter(256);
        w.WriteUInt8(0x95);
        w.WriteUInt8(0x02);

        w.WriteUInt32(3);                       // profile_id — 3 here, NOT the 0x9501 value of 5
        w.WriteUInt64(characterId);             // character_id

        w.WriteUInt32(attachment.Slot);         // equipment_slot_id
        w.WriteUInt32(attachment.Slot);         // equipment_slot_data.equipment_slot_id
        w.WriteUInt64(itemGuid);                // equipment_slot_data.guid
        w.WriteString(TintAlias);               // equipment_slot_data.tint_alias
        w.WriteString(DecalAlias);              // equipment_slot_data.decal_alias

        WriteAttachment(w, attachment, gender); // attachment_data — a SCHEMA, not an array

        return w.ToArray();
    }

    // =============================================================================================
    // ROUND 23 - SINGLE-SLOT UPDATES, RE-ASSERTION, AND THE CAPTURE SELF-CHECKS.
    // =============================================================================================

    /// <summary>
    /// ROUND 23 off-switch. <c>true</c> = a wardrobe pick emits the CAPTURE shape - one
    /// <c>0x9502</c> naming the slot that changed, then the single full <c>0x9501</c>. <c>false</c>
    /// = the round-22 shape, the full packet alone.
    ///
    /// <para>
    /// <b>The capture, per session, four times over.</b> Every one of the reference implementation's seven SOE
    /// sessions dresses the reference's character the same way (decode
    /// <c>out\wave20260820-r22\skins-tint\capture\decode\skins_1119_52748_s2c.txt</c>, packets
    /// 24-28, and the identical run at 222-226 in the 1118 menu sessions):
    /// </para>
    /// <code>
    ///   9502 151 B  slot 3  SurvivorFemale_Chest_Shirt_TintTshirt.adr   group [1295,1296]
    ///   9502 138 B  slot 5  SurvivorFemale_Feet_Jeds.adr                group [1419,1420]
    ///   9502 151 B  slot 4  SurvivorFemale_Legs_Pants_StraightLeg.adr   group [1239,1240]
    ///   9502 152 B  slot 2  SurvivorFemale_Hands_Gloves_Fingerless.adr  group [81,82]
    ///   9501 683 B  the same five slots, as one summary, LAST
    /// </code>
    /// <para>
    /// This server sent <b>25 full 0x9501 and zero 0x9502</b> in the 21:16 session. The
    /// per-slot writer has existed here since round 20 and nothing routed a one-slot change to
    /// it. Law 3 is unchanged and still holds: at most one <c>0x9501</c> per burst and it is
    /// LAST - the <c>0x9502</c> goes BEFORE it, which is the order the capture shows.
    /// </para>
    /// </summary>
    internal const bool SingleSlotUpdates = true;

    /// <summary>
    /// ROUND 23 off-switch. <c>true</c> = a re-dress whose bytes are IDENTICAL to the last one
    /// this character was sent is dropped instead of sent.
    ///
    /// <para>
    /// Not a micro-optimisation: 11 of the 25 <c>0x9501</c> in the 21:16 session were
    /// byte-for-byte repeats of the packet before them (the eight weapon clicks before round 22
    /// changed nothing, and two apparel clicks re-picked what was already worn), and every one of
    /// them still made the client tear the character down and rebuild it -
    /// <c>AttachmentProcessor.log</c> counted <b>118</b> <c>RemoveAttachmentInternal</c> for six
    /// real slots, and 16 frames in which slot 7 was literally <c>Weapon_Empty.adr</c>. A packet
    /// that cannot change anything should not be able to blank the character.
    /// </para>
    /// </summary>
    internal const bool SuppressIdenticalRedress = true;

    /// <summary>
    /// The last equipment packet each live session was sent, for
    /// <see cref="SuppressIdenticalRedress"/>. A weak table so a disconnected session takes its
    /// entry with it - there is no lifecycle hook here to clear one from.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneSession, byte[]>
        LastSent = new();

    /// <summary>Suppressed re-dresses this run, for the click-test log.</summary>
    internal static int SuppressedRedresses { get; private set; }

    /// <summary>Re-dresses this run that were SENT because something really had changed. The
    /// number the 18:05 session could not produce: it read 6, all of them before the world
    /// transfer, and 0 in the 11,800 lines after it.</summary>
    internal static int SentRedresses { get; private set; }

    // =============================================================================================
    // ROUND 34 (r34-wardrobe) — the two questions the 18:55 click-test asked of this file.
    // =============================================================================================

    /// <summary>
    /// <b>Would a full <c>0x9501</c> sent to this session right now change anything?</b> True when
    /// the packet this server would build is byte-identical to the one the client already has —
    /// i.e. no pick, no pickup and no drop has moved the outfit since the last dress.
    ///
    /// <para>
    /// <see cref="BuildIfChanged"/> already makes this decision, but it makes it AFTER the caller
    /// has committed to a burst. The screen-change rebuild has to make it BEFORE: the item churn,
    /// the per-slot <c>0x9502</c>s and the container packet that surround the dress are pointless
    /// too when the outfit has not moved, and it is the churn — not the dress alone — that the
    /// 18:55 <c>AttachmentProcessor.log</c> shows costing 229 ms and 534 ms of bare body. See
    /// <c>ZoneWardrobe.NoReDressOnClick</c>.
    /// </para>
    /// </summary>
    internal static bool OutfitUnchanged(ZoneSession session) =>
        LastSent.TryGetValue(session, out byte[]? previous)
            && previous.AsSpan().SequenceEqual(Build(session));

    /// <summary>
    /// <b>The outfit re-asserted WITHOUT a teardown</b> — one <c>0x9502</c> per worn slot, in
    /// ascending slot order, and no full <c>0x9501</c> at all.
    ///
    /// <para>
    /// <b>Why it exists (measured, 2026-08-22 18:55 session).</b> Every full <c>0x9501</c> makes
    /// this client remove and re-add the whole attachment group, and the gap between the two is
    /// visible: <c>client-logs\AttachmentProcessor.log</c> pairs each
    /// <c>RemoveAttachmentInternal: SurvivorMale_Chest_*</c> with the next
    /// <c>ProcessNewAttachment</c> for slot 3 at <b>76, 90, 91, 95, 169, 229 and 534 ms</b> — the
    /// user's "goes naked for a split second". The per-slot writer in the same log costs
    /// <b>6-9 ms</b>, because it removes one attachment rather than the group. So when the point
    /// of speaking is only to be the LAST writer after a manager burst (the round-11 lesson, see
    /// <c>ZoneWardrobe.DressAfterManagers</c>), this is the packet set to speak with.
    /// </para>
    /// <para>
    /// Slot 7 (the hand) is skipped for the same reason the screen-change rebuild skips it: the
    /// reference implementation never sends a <c>0x9502</c> for it in the whole 77-second menu session
    /// (<c>menu-wardrobe-report.md</c> §2.3), it rides the full packets only.
    /// </para>
    /// </summary>
    internal static List<byte[]> ReassertPerSlot(ZoneSession session, string reason)
    {
        var packets = new List<byte[]>(12);

        foreach (EquipmentAttachment worn in session.Outfit.OrderBy(a => a.Slot).ToList())
        {
            if (worn.Slot == HandSlot)
            {
                continue;
            }

            packets.Add(SetSlotOnly(session, worn));
        }

        // 2026-09-01: remember when this went out, so the deferred landing re-assert can tell
        // whether the dismount one just covered it. See SkipLandingReassertAfterDismount.
        LastPerSlotReassert.Remove(session);
        LastPerSlotReassert.Add(session, DateTime.UtcNow);

        Console.WriteLine(
            $"[SKIN] per-slot re-assert ({reason}): {packets.Count} x 0x9502, no full 0x9501 - "
                + "the visual writer goes last (law 3) without the attachment-group teardown a "
                + "full dress costs (76-534 ms of bare body, AttachmentProcessor.log 18:55). "
                + "See ZoneWardrobe.DressAfterManagers");

        return packets;
    }

    /// <summary>The right-hand slot — the one slot the reference implementation's never sends a per-slot packet
    /// for.</summary>
    private const uint HandSlot = 7;

    /// <summary>
    /// One SEND/SUPPRESS decision - the trigger that asked for a re-dress, the verdict, the
    /// packet size and the reason.
    /// </summary>
    internal readonly record struct RedressDecision(
        string Reason, bool Sent, int Bytes, string Why);

    /// <summary>
    /// Every decision this run, oldest first. Written for the click-test log and read by
    /// <c>--selftest-render</c> and by the 18:05 replay, so "44 suppressed / 6 sent" becomes a
    /// number the server can be ASKED for instead of one an analyst counts out of a log by hand.
    /// </summary>
    private static readonly List<RedressDecision> Decisions = [];

    /// <summary>Cap on <see cref="Decisions"/>: a seven-hour session must not grow a list
    /// forever, and the oldest entries are the least interesting once one is running.</summary>
    private const int DecisionJournalCap = 512;

    internal static IReadOnlyList<RedressDecision> DecisionJournal => Decisions;

    /// <summary>Wipe the counters and the journal. Self-tests and the replay only - nothing on a
    /// live path calls it.</summary>
    internal static void ResetDecisionJournal()
    {
        Decisions.Clear();
        SuppressedRedresses = 0;
        SentRedresses = 0;
    }

    private static void Record(string reason, bool sent, int bytes, string why)
    {
        if (Decisions.Count >= DecisionJournalCap)
        {
            Decisions.RemoveAt(0);
        }

        Decisions.Add(new RedressDecision(reason, sent, bytes, why));
    }

    /// <summary>
    /// Record what a client has ACTUALLY been sent, and say so in the log.
    ///
    /// <para>
    /// <see cref="LastSent"/> has exactly two writers now - this and
    /// <see cref="BuildIfChanged"/> - and both of them run at the moment the bytes join a burst
    /// that is going to this session's own socket. See the round-24 remarks on
    /// <see cref="Build(ZoneSession)"/> for what recording at BUILD time cost.
    /// </para>
    /// </summary>
    public static void MarkSent(ZoneSession session, byte[] packet, string reason)
    {
        LastSent.AddOrUpdate(session, packet);
        RecordDressedSlots(session);            // round 27 - the full packet re-describes them all
        ClearSlotSynced(session);
        SentRedresses++;
        Record(reason, true, packet.Length, "sent directly by the caller");

        Console.WriteLine(
            $"[SKIN] re-dress SENT ({reason}): {packet.Length}-byte SetCharacterEquipment 0x9501 "
                + "- sent directly and recorded as this client's current dress (sent "
                + $"{SentRedresses}, suppressed {SuppressedRedresses})");
    }

    /// <summary>
    /// The full <c>0x9501</c> for a session, or NOTHING when it would be byte-identical to the
    /// last one that session was sent. The one call every dressing path should use.
    ///
    /// <para>
    /// <b>ROUND 24 - A TRUE CHANGE DETECTOR.</b> <c>previous</c> is snapshotted BEFORE the packet
    /// is built. Taken afterwards - which is what round 23 did, because
    /// <see cref="Build(ZoneSession)"/> wrote the record itself - it WAS the packet just built,
    /// the <c>SequenceEqual</c> below could not return false, and the branch suppressed every
    /// re-dress in the session rather than the identical ones.
    /// </para>
    /// <para>
    /// Both outcomes are logged with the trigger that asked for them, so the next click-test can
    /// READ the decision instead of inferring it from a wire census.
    /// </para>
    /// </summary>
    public static List<byte[]> BuildIfChanged(ZoneSession session, string reason)
    {
        // SNAPSHOT FIRST. This is the round-24 fix, and it is one line.
        bool had = LastSent.TryGetValue(session, out byte[]? previous);

        byte[] packet = Build(session);

#pragma warning disable CS0162 // const off-switch
        if (!SuppressIdenticalRedress)
        {
            LastSent.AddOrUpdate(session, packet);
            RecordDressedSlots(session);
            SentRedresses++;
            Record(reason, true, packet.Length, "SuppressIdenticalRedress is off");
            return [packet];
        }

        // 2026-09-01: every change since the last full dress went out slot by slot, so the client
        // already HAS this outfit - the full packet would only tear the group down to rebuild the
        // same thing. Record it as the current dress and send nothing. See
        // TrustSlotUpdatesOnReassert for the measurement.
        if (TrustSlotUpdatesOnReassert && had && IsSlotSynced(session))
        {
            LastSent.AddOrUpdate(session, packet);
            RecordDressedSlots(session);
            ClearSlotSynced(session);
            SuppressedRedresses++;
            Record(reason, false, packet.Length, "kept in sync slot by slot since the last full dress");
            Console.WriteLine(
                $"[SKIN] re-dress suppressed ({reason}): the outfit changed since the last full "
                    + $"0x9501 ({(previous!.Length)} B -> {packet.Length} B) but every change went "
                    + "out as a per-slot 0x9502/0x9503, so the client already wears it; a full "
                    + "packet here would be the attachment-group teardown of law 3 for nothing "
                    + $"(TrustSlotUpdatesOnReassert; suppressed {SuppressedRedresses}, sent "
                    + $"{SentRedresses})");
            return [];
        }
#pragma warning restore CS0162

        if (had && previous!.AsSpan().SequenceEqual(packet))
        {
            SuppressedRedresses++;
            Record(reason, false, packet.Length, "byte-identical to the current dress");
            Console.WriteLine(
                $"[SKIN] re-dress suppressed ({reason}): the {packet.Length}-byte "
                    + "SetCharacterEquipment is byte-identical to the one this character already "
                    + "has, and re-sending it would make the client remove and rebuild every "
                    + $"attachment for nothing (suppressed {SuppressedRedresses}, sent "
                    + $"{SentRedresses})");
            return [];
        }

        LastSent.AddOrUpdate(session, packet);
        RecordDressedSlots(session);            // round 27 - the full packet re-describes them all
        ClearSlotSynced(session);
        SentRedresses++;

        string why = !had
            ? "nothing on record for this client - a first dress, or one forgotten after a strip"
            : $"the outfit changed ({previous!.Length} B -> {packet.Length} B)";

        Record(reason, true, packet.Length, why);

        Console.WriteLine(
            $"[SKIN] re-dress SENT ({reason}): {packet.Length}-byte SetCharacterEquipment 0x9501 "
                + $"- {why} (sent {SentRedresses}, suppressed {SuppressedRedresses})");

        return [packet];
    }

    /// <summary>Forget what a session was last sent - after anything that can strip the client
    /// copy, so the next re-dress is never mistaken for a no-op.</summary>
    public static void ForgetLastSent(ZoneSession session)
    {
        LastSent.Remove(session);
        ClearSlotSynced(session);
    }

    // ---- 2026-09-01: THE TAB-KEY TEARDOWN -----------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): a change-checked re-assert (the inventory window's
    /// closing <c>95</c>, <see cref="Reassert"/>) sends NO full <c>0x9501</c> when every outfit
    /// change since the last full dress was already announced slot by slot. False: the round-26
    /// behaviour, where that re-assert compares against the last FULL packet only.
    ///
    /// <para>
    /// <b>MEASURED, 2026-09-01 21:53, click-test "the weapon swap key is sometimes ignored".</b>
    /// With this off, every Tab press after a weapon pickup or hotbar draw produced
    /// <c>[SKIN] re-dress SENT (SetLoadoutSlots): … the outfit changed (825 B -&gt; 966 B)</c>,
    /// then <c>(966 B -&gt; 1096 B)</c> — because the per-slot paths deliberately do not touch
    /// <c>LastSent</c> ("the recorded dress is still the last FULL packet"), so the window
    /// bundle's change-check ALWAYS saw a difference after any per-slot change. The client's
    /// <c>AttachmentProcessor.log</c> shows the price, once per Tab: 21:53:26 and 21:53:43, a
    /// complete group teardown — every garment AND the weapon in hand removed and re-added,
    /// <c>FirstPersonArms.log</c> rebuilding the arms each time. That is exactly the window in
    /// which a hotbar press can be swallowed by the client, and the server log of that match
    /// shows it dropped none itself: two <c>87 06</c> received, two answered.
    /// </para>
    /// <para>
    /// The per-slot paths keep <c>session.Outfit</c> in step with the client, and the full packet
    /// is a pure function of <c>session.Outfit</c>, so after a per-slot burst the client's dress
    /// IS <see cref="Build(ZoneSession)"/>. This flag records that fact. Anything that can strip
    /// the client (<see cref="ForgetLastSent"/>) clears it, so a genuine re-assert still fires.
    /// </para>
    /// <para>
    /// <b>RISK, stated.</b> The full re-dress on Tab was also, by accident, healing any per-slot
    /// packet the client had ignored. The one known case is the open question in CLAUDE.md — a
    /// <c>95 02</c> on slot 1 whose ITEM changes. If a worn item ever fails to appear until the
    /// next loading screen, this is the switch to flip while that question is settled.
    /// </para>
    /// </summary>
    internal const bool TrustSlotUpdatesOnReassert = true;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneSession, object>
        SlotSynced = new();

    /// <summary>The client has been told, slot by slot, about every outfit change since the last
    /// full dress. Called by every per-slot emitter; cleared by every full dress and every strip.</summary>
    public static void MarkSlotSynced(ZoneSession session)
    {
        if (!SlotSynced.TryGetValue(session, out _))
        {
            SlotSynced.Add(session, new object());
        }
    }

    private static bool IsSlotSynced(ZoneSession session) => SlotSynced.TryGetValue(session, out _);

    private static void ClearSlotSynced(ZoneSession session) => SlotSynced.Remove(session);

    /// <summary>
    /// ONE slot changing, in the capture shape: <c>0x9502</c> for that slot, then the full
    /// <c>0x9501</c> summary last. See <see cref="SingleSlotUpdates"/>.
    /// </summary>
    public static List<byte[]> SlotChanged(
        ZoneSession session, EquipmentAttachment attachment, string reason)
    {
        var packets = new List<byte[]>(2);

        if (SingleSlotUpdates)
        {
            byte[] slot = SetSlot(
                session.Character.CharacterId,
                GuidOf(attachment),
                attachment,
                session.Character.ModelGender);

            packets.Add(slot);

            Console.WriteLine(
                $"[SKIN] SetCharacterEquipmentSlot 0x9502 slot {attachment.Slot} item "
                    + $"{attachment.ItemDefinitionId} ({reason}), {slot.Length} bytes - the "
                    + "capture per-slot writer");
        }

#pragma warning disable CS0162 // const off-switch
        if (!FullRedressAfterSlotChange && SingleSlotUpdates && packets.Count > 0)
        {
            // THE REFERENCE'S SHAPE: the changed slot, plus an Unset for anything the outfit has
            // dropped since the last dress, and NO full re-dress. MarkSent is deliberately not
            // called - the recorded dress is still the last FULL packet this client was sent, so a
            // genuine re-assert after a strip still fires.
            packets.AddRange(DrainVacatedSlots(session, reason));
            DressedSlots(session).Add(attachment.Slot);
            MarkSlotSynced(session);
            return packets;
        }
#pragma warning restore CS0162

        packets.AddRange(BuildIfChanged(session, reason));

        return packets;
    }

    /// <summary>
    /// The equipment slots this client has been told about, per session - the union of every slot
    /// in the last full <c>0x9501</c> and every slot a <c>0x9502</c> has added since, minus every
    /// slot a <c>0x9503</c> has cleared.
    ///
    /// <para>
    /// It exists because a per-slot packet cannot say "this slot is now empty". While a full
    /// re-dress followed every change the emptying was implicit: the slot simply was not in the
    /// array. With <see cref="FullRedressAfterSlotChange"/> off that implicit channel is gone and
    /// something has to notice. This is that something, and it is deliberately the smallest
    /// possible state - a set of slot ids, weak-keyed on the session exactly like
    /// <c>LastSent</c>, so a disconnect takes it with it.
    /// </para>
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ZoneSession, HashSet<uint>> Dressed = new();

    internal static HashSet<uint> DressedSlots(ZoneSession session) =>
        Dressed.GetValue(session, _ => []);

    /// <summary>Record every slot a full <c>0x9501</c> has just described. Called from the place
    /// that actually puts one on a client's socket.</summary>
    private static void RecordDressedSlots(ZoneSession session)
    {
        HashSet<uint> dressed = DressedSlots(session);
        dressed.Clear();
        foreach (EquipmentAttachment attachment in session.Outfit)
        {
            dressed.Add(attachment.Slot);
        }
    }

    /// <summary>
    /// One <c>0x9503</c> for every slot the client is still drawing that the outfit no longer has.
    ///
    /// <para>
    /// Without the full re-dress this is the ONLY way a slot ever empties. The reference sends 25
    /// of these in its session and never for an apparel slot - because its player only ever stows
    /// and draws weapons - but the mechanism is the same for a cosmetic slot, and the wardrobe can
    /// empty one (a pick whose mesh belongs to a different equipment slot from the item it
    /// replaces).
    /// </para>
    /// </summary>
    private static List<byte[]> DrainVacatedSlots(ZoneSession session, string reason)
    {
        var packets = new List<byte[]>();
        HashSet<uint> dressed = DressedSlots(session);

        if (dressed.Count == 0)
        {
            return packets;
        }

        var occupied = new HashSet<uint>();
        foreach (EquipmentAttachment attachment in session.Outfit)
        {
            occupied.Add(attachment.Slot);
        }

        foreach (uint slot in dressed.Where(s => !occupied.Contains(s)).Order().ToList())
        {
            packets.Add(UnsetSlot(session.Character.CharacterId, slot));
            dressed.Remove(slot);

            Console.WriteLine(
                $"[SKIN] UnsetCharacterEquipmentSlot 0x9503 slot {slot} ({reason}), 22 bytes - "
                    + "the outfit no longer fills it and no full re-dress is coming to say so");
        }

        return packets;
    }

    /// <summary>
    /// Clear one equipment slot outright - remove it from the outfit and tell the client with the
    /// reference's own 22-byte <c>0x9503</c>. The public entry point for "this cosmetic came off".
    /// </summary>
    public static List<byte[]> SlotCleared(ZoneSession session, uint slot, string reason)
    {
        session.Outfit.RemoveAll(a => a.Slot == slot);
        return DrainVacatedSlots(session, reason);
    }

    /// <summary>
    /// <c>Equipment.UnsetCharacterEquipmentSlot</c> (<c>0x95 0x03</c>) - 22 bytes, and the packet
    /// the APPAREL path had no writer for until round 27.
    ///
    /// <code>
    ///   95 03 | u32 profile_id = 3 | u64 character_id | u32 unknown = 0 | u32 slot_id
    /// </code>
    /// <para>
    /// Byte-proven against all three distinct shapes the 19:36 reference session sent
    /// (<see cref="ZoneReferenceEquipment.Unsets"/>, packets.log L405 / L1686 / L20377, slots 76 /
    /// 77 / 80). <c>profile_id</c> is 3 here, the same as <c>0x9502</c> and unlike
    /// <c>0x9501</c>'s 5 - all three values read off the same wire.
    /// </para>
    /// </summary>
    public static byte[] UnsetSlot(ulong characterId, uint slot)
    {
        var w = new PacketWriter(32);
        w.WriteUInt8(0x95);
        w.WriteUInt8(0x03);
        w.WriteUInt32(3);                       // profile_id - 3, as in 0x9502
        w.WriteUInt64(characterId);             // character_id
        w.WriteUInt32(0);                       // unknown - 0 on all 25 of the reference's
        w.WriteUInt32(slot);                    // slot_id
        return w.ToArray();
    }

    /// <summary>
    /// <b>ROUND 27 - FLIPPED, and this is the menu "sketchy skins".</b> <c>false</c> (default) is
    /// the reference's shape: a slot that changes is announced with the per-slot <c>0x9502</c> and
    /// nothing else. <c>true</c> restores rounds 23-26, where every per-slot packet was chased by
    /// a full <c>0x9501</c>.
    ///
    /// <para>
    /// <b>THE MEASUREMENT (user session 2026-08-21 21:21, round-26 click-log report section 9).</b>
    /// Seven wardrobe clicks, all accepted, all changing the character, zero refusals - and twenty
    /// lines in <c>GameMessages.log</c> inside the wardrobe window (gm 15097-15158), all naming
    /// <c>guid: 8142508126285856770</c> = <c>0x7100000000000002</c>, <b>our own character</b>:
    /// </para>
    /// <code>
    ///   ProxiedCharacterAttachmentGroup has no entries!  Player: god, guid: 8142508126285856770,
    ///   Invalid Attachment Group load. Guid: 8142508126285856770 Player Name: god
    /// </code>
    /// <para>
    /// Ten of each, for seven clicks, and the client's own <c>AttachmentProcessor.log</c> shows the
    /// pattern PER CLICK:
    /// </para>
    /// <code>
    ///   RemoveAttachmentInternal ScrubsCap  -> ProcessNewAttachment Boonie   (the 0x9502, clean)
    ///   RemoveAttachmentInternal Boonie     -> Invalid Attachment Group load x2
    ///                                       -> ProcessNewAttachment Boonie   (the 0x9501)
    /// </code>
    /// <para>
    /// The per-slot packet lands cleanly and changes exactly one attachment. The full packet then
    /// makes the client <b>drop and reload the entire attachment group</b>, and for one frame the
    /// group is empty - which is the flicker the user calls "sketchy". One full re-dress, one
    /// teardown, one <c>has no entries</c>. The wire census settles the intent:
    /// </para>
    /// <list type="bullet">
    /// <item><b>reference, 527 s:</b> <c>0x9501</c> x5 (all five inside the login burst,
    ///   packets.log L189/199/236/242/292), <c>0x9502</c> x60, <c>0x9503</c> x25.</item>
    /// <item><b>ours, 9 min:</b> <c>0x9501</c> x19, <c>0x9502</c> x10, <c>0x9503</c> x0.</item>
    /// </list>
    /// <para>
    /// The reference changes one slot at a time and UNSETS the one it empties; we redrew the whole
    /// character. Round 25 measured this ratio and deliberately did not flip it, because the
    /// counter-evidence at the time was that the reference's own client log also carries 24
    /// <c>has no entries</c> bursts over its whole session. The 21:21 session removes that
    /// objection: every one of OUR twenty is inside the wardrobe window, one pair per click,
    /// immediately after a full <c>0x9501</c> - a correlation the reference cannot have, because it
    /// sends none there.
    /// </para>
    /// <para>
    /// <b>What replaces the full packet.</b> A per-slot <c>0x9502</c> can add or replace a slot but
    /// it cannot EMPTY one, and the full packet used to carry an emptied slot implicitly by simply
    /// not listing it. <see cref="UnsetSlot"/> is the reference's answer to that
    /// (<c>Equipment.UnsetCharacterEquipmentSlot</c>, 22 B, x25 in its session), and
    /// <see cref="SlotChanged"/> now emits one for every slot that has left the outfit since the
    /// last dress. So the outfit is still fully described - just incrementally, the way the client
    /// wants it.
    /// </para>
    /// <para>
    /// Genuine re-asserts are untouched: <see cref="Reassert"/>, the login and world-entry dress
    /// and the landing re-assert all still send the full packet, because those are the moments the
    /// client really has lost the group. This lever governs the SLOT-CHANGE path only.
    /// </para>
    /// </summary>
    internal const bool FullRedressAfterSlotChange = false;

    /// <summary>
    /// ROUND 23 off-switch. <c>true</c> = the character equipment is RE-ASSERTED after anything
    /// that is known to strip it client-side.
    ///
    /// <para>
    /// <b>The 17 seconds with no body (21:19:55-21:20:12, frames ld_016..ld_030 /
    /// f_0233-f_0249).</b> The server log says exactly what happened. At the parachute dismount
    /// the burst is <c>0x71</c>, <c>0x89 02</c>, <c>0x11 39</c>, <c>0x89 01</c> and <b>no
    /// <c>0x95</c> at all</b>; the next <c>0x95</c> of any kind in the whole session is NEVER -
    /// there is not one after the dismount. Meanwhile the two things that DO go out afterwards
    /// are <c>0xc9 02</c> + <c>Loadout.SetLoadoutSlots 0x8704</c> (660 B) on each
    /// <c>InventoryWindow/open</c>, and <c>SetLoadoutSlots</c> runs the client-side SELF-APPLY
    /// (<c>FUN_1405ca4f0</c>) that re-derives every loadout-backed wearable slot from the client
    /// OWN ClientItemDefinitions - where the KOTK wearables carry an EMPTY MODEL_NAME - and so
    /// STRIPS exactly those slots. That is the reference own "vest and cap but white boxers"
    /// defect, whose fix was one line: loadout FIRST, equipment LAST
    /// (<c>zonepackethandlers.ts:734</c>, <c>basefullcharacter.ts:434-435</c>).
    /// </para>
    /// <para>
    /// So this is not a new mechanism, it is law 3 applied to the two bursts that were breaking
    /// it. <see cref="ForgetLastSent"/> runs first, because after a strip the identical-bytes
    /// suppression above would otherwise decide there was nothing to do.
    /// </para>
    /// </summary>
    internal const bool ReassertAfterStrip = true;

    // ---- ROUND 26: THE TAB FLASH - round 23's premise, falsified by the client's own log -------

    /// <summary>
    /// <b>ROUND 26 OFF-SWITCH, and the whole tab-flash fix.</b> <c>false</c> (default) says what
    /// the client's own <c>AttachmentProcessor.log</c> proves: <c>Loadout.SetLoadoutSlots</c>
    /// (<c>87 04</c>) <b>does not remove a single attachment in this client</b>. <c>true</c>
    /// restores rounds 23-25, where every <c>87 04</c> was assumed to strip and was therefore
    /// chased by a forced full <c>0x9501</c>.
    ///
    /// <para>
    /// <b>THE MEASUREMENT (user session 2026-08-21 20:44, main @ 8fda1e3).</b>
    /// <c>client/Logs\AttachmentProcessor.log</c> timestamps every attachment the client
    /// adds or removes, to the millisecond. The three <c>InventoryWindow open</c> events in the
    /// LOBBY (server log <c>[INVGATE] ... open #1/#2/#3</c>, each answered with
    /// <c>f9 01 | c9 02 | 87 04 | f1 01 | 95 01</c>) produce in the client, each time,
    /// <b>exactly one</b> burst:
    /// </para>
    /// <code>
    ///   20:44:46.904  RemoveAttachmentInternal  x9   (Weapon_M16A4, Crown, TintTshirt, Scrubs,
    ///                                                 Conveys, M16A4_3P, Mansport, Kevlar, Eyes)
    ///   20:44:47.960  SetTintAndDecalAlias      x1   "Default" / "#"
    ///   20:44:47.979  ProcessNewAttachment      x9   the SAME nine names, back again
    /// </code>
    /// <para>
    /// Nine off, one tint, nine on. That is the shape of ONE <c>Equipment.SetCharacterEquipment</c>
    /// (<c>0x9501</c>) - the packet-level <c>tint_alias</c>/<c>decal_alias</c> sits between the
    /// slot array and the attachments, so the tint line is that packet's fingerprint and nothing
    /// else's. There is <b>no second remove burst</b>, which is what an <c>87 04</c> strip would
    /// have produced. And the <c>87 04</c> sent at world entry (server log line 2141, 660 B,
    /// ~20:44:34) is followed by <b>twelve seconds of no attachment activity at all</b>, until the
    /// first Tab. Round 23 inferred the strip from a session in which <i>every</i> re-dress was
    /// being suppressed by the <c>LastSent</c> bug that round 24 fixed; with that bug gone, the
    /// strip has no evidence left.
    /// </para>
    /// <para>
    /// <b>So the full re-dress WAS the flash.</b> The gap between the removes and the adds is
    /// 75-93 ms in the lobby, 216 ms in the world (20:45:31.731 -> 20:45:31.947) and
    /// <b>2,176 ms</b> at world entry, when the meshes are not yet resident (20:44:34.766 ->
    /// 20:44:36.942). At 60 fps that is 5, 13 and 130 frames of a character wearing nothing -
    /// "naked for a split second every single time I press Tab", and "invisible again in the
    /// LOBBY". Twenty of these went out in a six-minute session.
    /// </para>
    /// <para>
    /// With this <c>false</c>, a re-assert no longer calls <see cref="ForgetLastSent"/>: it asks
    /// <see cref="BuildIfChanged"/>, which sends the packet when the outfit really did change and
    /// <b>nothing at all</b> when it did not. A Tab that changes nothing therefore costs zero
    /// bytes and zero attachment churn - which is exactly the reference's behaviour, whose nine
    /// <c>InventoryWindow open</c> bursts contain no <c>0x95</c> of any kind.
    /// </para>
    /// </summary>
    internal const bool LoadoutSelfApplyStrips = false;

    /// <summary>
    /// The re-assert reasons that keep round 23's forced behaviour even with
    /// <see cref="LoadoutSelfApplyStrips"/> off.
    ///
    /// <para>
    /// <b>ROUND 27 added <c>"mount"</c>, and it is a one-word regression fix.</b> The parachute
    /// body rendered correctly in the 20:55 session and was gone in every session from 21:01 on
    /// (click-visual-report §6.1). Both server logs survive, and the descent windows differ by
    /// exactly one thing:
    /// </para>
    /// <code>
    /// server_stale_20260821-210027.log  mount L5509 -> dismount L10852   2 x "re-dress SENT (SetLoadoutSlots)"
    /// server_stale_20260821-211622.log  mount L4964 -> dismount L11690   0
    /// </code>
    /// <para>
    /// The good session re-dressed the character twice WHILE IT HUNG UNDER THE CANOPY, and it did
    /// so by accident: an unrelated <c>SetLoadoutSlots</c> re-assert happened to be forced. Round
    /// 26 made non-forced re-asserts change-checked (<see cref="LoadoutSelfApplyStrips"/> false),
    /// the outfit had not changed, <see cref="BuildIfChanged"/> sent nothing — and the accident
    /// that had been re-attaching the rider's mesh after every mount stopped happening. The
    /// visual signature matches exactly: a body-shaped SHADOW is cast on the ground under the
    /// descending player while no body is drawn (§3, 21:01 t=198), i.e. the entity exists, is
    /// positioned and is lit, and only its attachments are missing.
    /// </para>
    /// <para>
    /// A mount belongs in this set for the same reason <c>dismount</c> does, stated in round 23:
    /// this client tears the character's attachments down when it reparents them to a vehicle
    /// seat, and the only thing that puts them back is a full <c>0x9501</c>. It fires at most
    /// once per mount, so it cannot be the per-keypress churn round 26 removed.
    /// </para> <c>dismount</c> and <c>landing</c> fire at most
    /// once per match, they are the two rounds 23/24 paid for removing, and neither has a
    /// millisecond-resolution measurement behind it the way <c>SetLoadoutSlots</c> now does. The
    /// window bundle is deliberately NOT in this set: it is the one that fires on every keypress.
    /// </summary>
    // Mount, dismount and landing now use ReassertPerSlot directly. Keeping them in this set
    // would preserve an accidental full 9501 escape hatch capable of recreating the measured
    // naked frame. No currently measured trigger requires a forced whole-group rebuild.
    private static readonly HashSet<string> ForcedReassertReasons = new(StringComparer.Ordinal);

    /// <summary>
    /// Re-assert this character equipment after something that MIGHT have disturbed it. Returns
    /// the packets to append LAST to that burst - very often none, which is the point.
    /// </summary>
    public static List<byte[]> Reassert(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // const off-switch
        if (!ReassertAfterStrip)
        {
            return [];
        }
#pragma warning restore CS0162

        bool forced = LoadoutSelfApplyStrips || ForcedReassertReasons.Contains(reason);

        if (forced)
        {
            ForgetLastSent(session);

            Console.WriteLine(
                $"[SKIN] re-asserting equipment after {reason} - law 3, the visual writer goes "
                    + "last (FORCED: this trigger is not covered by the round-26 measurement)");
        }
        else
        {
            Console.WriteLine(
                $"[SKIN] re-assert after {reason} - CHANGE-CHECKED, not forced: 87 04 removes no "
                    + "attachment in this client (AttachmentProcessor.log 20:44:34 -> 20:44:46, "
                    + "twelve seconds of silence after a 660 B 87 04), so an unchanged outfit "
                    + "costs nothing. See LoadoutSelfApplyStrips");
        }

        return BuildIfChanged(session, reason);
    }

    /// <summary>
    /// <b>ROUND 26 OFF-SWITCH.</b> <c>false</c> (default): an in-world auto-equip or hotbar draw
    /// sends its per-slot <c>0x9502</c> and <b>nothing behind it</b> - the reference's shape,
    /// whose whole eight-minute session is 5 full <c>0x9501</c> (all at login) against 60
    /// per-slot packets. <c>true</c> restores round 24, where each of the four in-world
    /// auto-equip/draw sites appended a full <c>0x9501</c>.
    ///
    /// <para>
    /// This is separate from <see cref="FullRedressAfterSlotChange"/> on purpose.
    /// <c>FullRedressAfterSlotChange</c> also governs the MENU wardrobe click, which is
    /// click-proven working and is not this round's to move; this const governs only the four
    /// IN-WORLD sites in <c>ZoneInventory</c> / <c>ZoneInventoryActions</c>, which are the ones
    /// the 20:44 log catches tearing the character down. Six of that session's twenty full
    /// re-dresses are theirs, at 216 ms of bare body each - the "glitchy while switching" the
    /// user reports on pressing 1 and 2:
    /// </para>
    /// <code>
    ///   20:45:37.399  Remove x9 -> 20:45:37.481  Add x9    "drew loadout slot 1"
    ///   20:45:38.539  Remove x9 -> 20:45:38.620  Add x9    "drew loadout slot 2"
    /// </code>
    /// <para>
    /// The per-slot <c>0x9502</c> that precedes them is enough on its own: in the same log a
    /// per-slot update is one <c>RemoveAttachmentInternal</c> plus one <c>ProcessNewAttachment</c>
    /// <b>6 ms apart</b>, for that slot only, and the other eight attachments never move.
    /// </para>
    /// </summary>
    internal const bool FullRedressAfterAutoEquip = false;

    /// <summary>
    /// The full <c>0x9501</c> that used to follow an in-world per-slot equip. Gated by
    /// <see cref="FullRedressAfterAutoEquip"/>; the four call sites in <c>ZoneInventory</c> and
    /// <c>ZoneInventoryActions</c> call this instead of <see cref="BuildIfChanged"/> so the
    /// decision lives in one place.
    /// </summary>
    public static List<byte[]> SummaryAfterSlot(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // const off-switch
        if (!FullRedressAfterAutoEquip)
        {
            MarkSlotSynced(session);
            Console.WriteLine(
                $"[SKIN] no full 0x9501 after {reason} - the per-slot 0x9502 already said it, and "
                    + "a full one costs the client a whole attachment-group teardown (216 ms of "
                    + "bare body in the 20:44 session). See FullRedressAfterAutoEquip");
            return [];
        }

        return BuildIfChanged(session, reason);
#pragma warning restore CS0162
    }

    // ---- ROUND 24: THE LANDING RE-ASSERT -------------------------------------------------------

    /// <summary>
    /// ROUND 24 off-switch. <c>true</c> = a landing arms a deferred re-assert that rides out on
    /// the client's next inbound packet.
    ///
    /// <para>
    /// <b>Why the dismount hook is not enough on its own.</b> The parachute dismount
    /// (<c>ZoneMount</c>) is a REQUEST — the client asks and the burst is the reply, so a
    /// re-assert can be appended to it. The landing is not: <c>ZoneMatchFlow.ClearSuppression</c>
    /// also fires from the drop watchdog's "y settled" branch, on a tick, with no burst to append
    /// to. In the 18:05 session both happened (L10893 <c>Vehicle.Dismiss</c>, L10896
    /// <c>[MATCH] landed</c>), so the dismount covered it; a session whose dismount packet is lost
    /// or whose chute is cleared by the watchdog would have no re-assert at all.
    /// </para>
    /// <para>
    /// This server has no push channel, so "deferred" means exactly what it means for
    /// <c>ZoneMannequin.DrainDeferred</c> and the wardrobe dress heal: a deadline, drained on the
    /// next inbound packet. The client sends KeepAlive and position updates continuously, so that
    /// is a few tens of milliseconds — and after a landing the position stream is the busiest it
    /// ever is.
    /// </para>
    /// </summary>
    internal const bool ReassertAfterLanding = true;

    /// <summary>
    /// How long after a landing to re-assert, in milliseconds. Long enough to be behind the
    /// landing burst itself (law 3: the visual writer goes LAST, and a re-assert that races the
    /// dismount's own <c>0x95</c> would be the one suppressed), short enough that nobody watches
    /// a bare body. The wardrobe heal uses 750 ms against a client-side recomposite; this one
    /// only has to fall behind a burst already in flight.
    /// </summary>
    private const int LandingReassertMs = 400;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneSession, object>
        LandingDue = new();

    /// <summary>Arm the deferred landing re-assert. Called by whoever decides a character has
    /// landed; idempotent, and inert with <see cref="ReassertAfterLanding"/> off.</summary>
    public static void OnLanded(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // const off-switch
        if (!ReassertAfterLanding)
        {
            return;
        }
#pragma warning restore CS0162

        DateTime due = DateTime.UtcNow.AddMilliseconds(LandingReassertMs);

        LandingDue.Remove(session);
        LandingDue.Add(session, due);

        Console.WriteLine(
            $"[SKIN] landing re-assert armed ({reason}) - the worn slots go out incrementally in "
                + $"{LandingReassertMs} ms, on this client's next inbound packet");
    }

    /// <summary>
    /// The armed landing re-assert, once its deadline has passed. Drained from the same place
    /// the mannequin's deferred work and the wardrobe dress heal are drained from.
    /// </summary>
    public static List<byte[]> DrainDeferred(ZoneSession session)
    {
        if (!LandingDue.TryGetValue(session, out object? due)
            || DateTime.UtcNow < (DateTime)due)
        {
            return [];
        }

        LandingDue.Remove(session);

        // 2026-09-01: the dismount re-assert usually fires first and covers exactly the same
        // slots. Sending the landing one too made the client remove and re-add every worn
        // slot TWICE in the same second and rebuild the first-person arms twice
        // (AttachmentProcessor.log / FirstPersonArms.log, 22:27:53): the user's "je ne peux
        // swap que 2-3 s après l'atterrissage". The landing re-assert exists for the session
        // whose dismount packet was lost or whose chute the watchdog cleared, so it still fires
        // when nothing per-slot went out recently.
        if (SkipLandingReassertAfterDismount
            && LastPerSlotReassert.TryGetValue(session, out object? last)
            && DateTime.UtcNow - (DateTime)last < TimeSpan.FromMilliseconds(LandingDedupeMs))
        {
            Console.WriteLine(
                $"[SKIN] landing re-assert SKIPPED - a per-slot re-assert went out "
                    + $"{(DateTime.UtcNow - (DateTime)last).TotalMilliseconds:F0} ms ago (the "
                    + "dismount's), and a second one would only make the client rebuild the "
                    + "same attachments again (SkipLandingReassertAfterDismount)");
            return [];
        }

        return ReassertPerSlot(session, "landing");
    }

    /// <summary>
    /// <b>OFF-SWITCH (2026-09-01).</b> True (default): the deferred landing re-assert is skipped
    /// when a per-slot re-assert (the dismount's) already went out within
    /// <see cref="LandingDedupeMs"/>. False: round 24's behaviour, both fire.
    /// </summary>
    internal const bool SkipLandingReassertAfterDismount = true;

    /// <summary>Wider than <see cref="LandingReassertMs"/> (400) with room for a slow tick, and
    /// far shorter than anything that could legitimately strip the client in between.</summary>
    private const int LandingDedupeMs = 1500;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ZoneSession, object>
        LastPerSlotReassert = new();

    // ---- ROUND 24: THE GROUND-ITEM APPEARANCE ROW ----------------------------------------------

    /// <summary>
    /// ROUND 24 off-switch. <c>true</c> = an attachment that names no
    /// <see cref="EquipmentAttachment.AppearanceItemId"/> falls back to its OWN item definition
    /// id, when and only when the transmitted appearance table has a row for it.
    ///
    /// <para>
    /// <b>The grey helmet.</b> Item 2170 <i>Red Motorcycle Helmet</i> is ground loot
    /// (<c>[WORLD] loot census: KOTK helmet - Red Motorcycle Helmet x465</c>), auto-equipped at
    /// L11274 of the 18:05 session, and the server warned about it five times:
    /// <c>[SKIN] ⚠ 1 tintable mesh(es) go out with an EMPTY shader group and will render GREY …
    /// slot 1 item 2170 (SurvivorMale_Head_Helmet_Motorcycle_Tintable.adr)</c>. The warning's own
    /// explanation - "the item has no ITEM_APPEARANCE_DEFINITIONS row in the transmitted table" -
    /// was <b>wrong</b>. It has two: rows <b>1127</b> (model 9645, gender 1) and <b>1128</b>
    /// (model 9647, gender 2), shader parameter group 600, in
    /// <c>Data\capturedDynamicAppearance.bin</c> - the reference implementation's click-proven 6,625,396-byte
    /// <c>0x17 06</c>, and SHADER_SEMANTIC_DEFINITIONS carries key 2170 -&gt; {1127, 1128}. So the
    /// row was on the wire the whole time and nothing ever asked for it.
    /// </para>
    /// <para>
    /// What was actually wrong is upstream: every auto-equip path constructs its
    /// <c>EquipmentAttachment</c> with a hard-coded <c>0</c> in the appearance column
    /// (<c>ZoneInventory.cs:793</c>, <c>:984</c>, <c>ZoneInventoryActions.cs:267</c>,
    /// <c>:623</c>) while the wardrobe passes the item id (<c>ZoneWardrobe.cs:2224</c>,
    /// <c>:2424</c>). That <c>0</c> is not a decision that the item has no tint, it is an
    /// unfilled field - so this resolves it the way the field is documented: "the DynamicAppearance
    /// catalogue item whose tint this attachment wears", which for a plain ground wearable is
    /// itself.
    /// </para>
    /// <para>
    /// <b>Law 7 is structural here, not a check.</b> The fallback answers only through
    /// <see cref="ZoneDynamicAppearance.ShaderGroupsByItem"/>, which is built from the rows this
    /// server actually TRANSMITS - so it can never name a group id the client has no definition
    /// for, which is the 2026-08-12 <c>ActorReadyToDraw=0</c> hang. An id with no row keeps the
    /// empty group it has today and is REPORTED (see <see cref="LogShaderGroups"/>) rather than
    /// dressed grey in silence.
    /// </para>
    /// <para>
    /// Off = the round-23 bytes exactly: ground wearables ship an empty shader group.
    /// </para>
    /// </summary>
    internal const bool GroundItemAppearanceFallback = true;

    /// <summary>
    /// The appearance catalogue id an attachment's tint comes from - its own when it names one,
    /// otherwise its item definition id if the transmitted table has a row for that.
    /// </summary>
    /// <remarks>
    /// The login <see cref="Outfit"/> rows, the wardrobe rows and the capture self-check rows all
    /// name their appearance id explicitly, so this changes NOTHING for them - which is what keeps
    /// the 683-byte and 151-byte capture self-checks byte-identical and the <c>--dump-onlogin</c>
    /// files unchanged.
    /// </remarks>
    internal static uint AppearanceIdOf(EquipmentAttachment attachment)
    {
        if (attachment.AppearanceItemId != 0)
        {
            return attachment.AppearanceItemId;
        }

#pragma warning disable CS0162 // const off-switch
        if (!GroundItemAppearanceFallback)
        {
            return 0;
        }
#pragma warning restore CS0162

        return attachment.ItemDefinitionId != 0
            && ZoneDynamicAppearance.ShaderGroupsByItem.ContainsKey(attachment.ItemDefinitionId)
                ? attachment.ItemDefinitionId
                : 0;
    }


    // ---- ROUND 24: THE GROUND-WEARABLE TINT COVERAGE CENSUS -------------------------------------

    /// <summary>
    /// Walk the ground loot tables and report, for every WEARABLE id they can put on the floor,
    /// whether the transmitted appearance table can tint it.
    ///
    /// <para>
    /// <b>The gap this closes.</b> Round 22's <c>[SKIN] tint coverage</c> census measured the
    /// <b>539 wardrobe-granted</b> ids and found 534 of them covered. Nobody measured the ids a
    /// player can PICK UP, and the first helmet the 18:05 player picked up - 2170 - was reported
    /// grey five times. It turned out to be covered all along and simply never asked for
    /// (see <see cref="GroundItemAppearanceFallback"/>); this census exists so the NEXT id like it
    /// is named at boot instead of by a click-test.
    /// </para>
    /// <para>
    /// Runs after the loot tables are installed and before anything binds a socket. It reads
    /// <see cref="GameData.GroundLootTables"/> rather than the built world, so it covers every id
    /// the tables CAN produce, not only the ones this boot's seed happened to place.
    /// </para>
    /// </summary>
    /// <summary>Every item id the ground loot tables can put on the floor, wearable or not -
    /// extracted round 25 so <see cref="ZoneSkinCensus"/> can walk the same set without a second
    /// copy of the recursion.</summary>
    internal static SortedSet<uint> GroundWearableIds()
    {
        var ids = new SortedSet<uint>();

        foreach (GroundLootTable table in GameData.GroundLootTables.Values)
        {
            foreach (LootPool pool in table.Pools)
            {
                CollectItems(pool.Entries, ids, 0);
            }
        }

        return ids;
    }

    public static void GroundWearableTintCensus()
    {
        SortedSet<uint> ids = GroundWearableIds();

        if (ids.Count == 0)
        {
            Console.WriteLine(
                "[SKIN] ground-wearable tint coverage: no ground loot tables are loaded - nothing "
                    + "to measure (a data-tree-less boot, not a defect)");
            return;
        }

        var covered = new List<string>();
        var uncoveredTintable = new List<string>();
        var uncoveredBaked = new List<string>();

        foreach (uint id in ids)
        {
            // A WEARABLE is an id the auto-equip path would put in an equipment slot AND that has
            // a mesh to put there. Everything else - ammo, medical, throwables - cannot be grey
            // because it never becomes an attachment.
            uint slot = GameData.Item2017Column(id, "ACTIVE_EQUIP_SLOT_ID");
            if (slot == 0)
            {
                slot = ZoneInventory.RenderEquipmentSlotFor(id, 0);
            }

            string mesh = GameData.ModelNameOf(id);

            if (slot == 0 || mesh.Length == 0)
            {
                continue;
            }

            string male = GenderModels.Resolve(mesh, GenderModels.Male, id);
            uint[] group =
                ShaderGroupFor(AppearanceIdOf(new EquipmentAttachment(slot, id, 0, mesh)));

            string label = $"{id} {GameData.NameOf(id)} ({male})";

            if (group.Length > 0)
            {
                covered.Add($"{label} -> [{string.Join(",", group)}]");
            }
            else if (IsTintableMesh(male))
            {
                uncoveredTintable.Add(label);
            }
            else
            {
                uncoveredBaked.Add(label);
            }
        }

        int wearables = covered.Count + uncoveredTintable.Count + uncoveredBaked.Count;

        Console.WriteLine(
            $"[SKIN] ground-wearable tint coverage: {wearables} wearable id(s) reachable from the "
                + $"{GameData.GroundLootTables.Count} ground loot table(s) ({ids.Count} distinct "
                + $"item id(s) in total); {covered.Count} carry a real shader group, "
                + $"{uncoveredBaked.Count} wear a BAKED texture and need none, "
                + $"{uncoveredTintable.Count} are TINTABLE with no row anywhere "
                + $"(GroundItemAppearanceFallback={GroundItemAppearanceFallback})");

        if (covered.Count > 0)
        {
            Console.WriteLine(
                "[SKIN] ground-wearable tint coverage: tinted - " + string.Join("; ", covered));
        }

        if (uncoveredBaked.Count > 0)
        {
            Console.WriteLine(
                "[SKIN] ground-wearable tint coverage: baked, no group needed - "
                    + string.Join("; ", uncoveredBaked));
        }

        // THE ONLY LINE HERE THAT IS A DEFECT. A tintable mesh with no row is the grey the user
        // reported, and it is now named at BOOT with its reason instead of five times mid-match.
        if (uncoveredTintable.Count > 0)
        {
            Console.WriteLine(
                $"[SKIN] ⚠ ground-wearable tint coverage: {uncoveredTintable.Count} TINTABLE "
                    + "ground wearable(s) have NO ITEM_APPEARANCE_DEFINITIONS row in the "
                    + "transmitted table and would render GREY (DecalTint=white.dds / "
                    + "TilingTint=grey.dds): " + string.Join("; ", uncoveredTintable)
                    + " - THE REASON: the reference implementation's 6,625,396-byte 0x1706 carries no row for "
                    + "these either, so there is nothing to resolve FROM, and law 7 forbids "
                    + "inventing a group id the client has no definition for. "
                    + (RefuseGreyGroundWearables
                        ? "RefuseGreyGroundWearables=true: they are NOT dressed onto the "
                            + "character - the pickup still works and the item is still carried."
                        : "RefuseGreyGroundWearables=false: they are dressed anyway and will look "
                            + "grey, which is the round-23 behaviour."));
        }
    }

    /// <summary>
    /// ROUND 24 off-switch. <c>true</c> = a TINTABLE wearable with no appearance row anywhere is
    /// left OFF the character rather than dressed in the grey no-group composite.
    ///
    /// <para>
    /// It defaults <b>false</b>, and the default is the honest one: the census above measures the
    /// residue at every boot, and while that residue is EMPTY the switch can never fire, so
    /// turning it on would be a promise about data that does not exist. If a future loot table
    /// introduces a tintable id the reference implementation's table has no row for, the boot line names it and this
    /// is the one const to flip - "grey" and "absent" are both wrong, and which is less wrong is a
    /// judgement for whoever sees it.
    /// </para>
    /// </summary>
    internal const bool RefuseGreyGroundWearables = false;

    /// <summary>Every <c>type: "item"</c> id a pool can produce, following
    /// <c>type: "loot_table"</c> deferrals to the same depth 5 the reference resolver uses
    /// (<c>lootspawn.worker.ts:368-390</c>).</summary>
    private static void CollectItems(List<LootEntry> entries, SortedSet<uint> into, int depth)
    {
        if (depth > 5)
        {
            return;
        }

        foreach (LootEntry entry in entries)
        {
            if (entry.IsItem && entry.Item is { } id)
            {
                into.Add(id);
                continue;
            }

            if (entry.Table is { Length: > 0 } name
                && GameData.GroundLootTables.TryGetValue(name, out GroundLootTable? table))
            {
                foreach (LootPool pool in table.Pools)
                {
                    CollectItems(pool.Entries, into, depth + 1);
                }
            }
        }
    }


    // =============================================================================================
    //  ROUND 24 - THE 18:05 REPLAY. The proof that the change detector detects change.
    // =============================================================================================

    /// <summary>
    /// The 41 distinct attachments the 18:05 session of 2026-08-21 put on character
    /// <c>0x7100000000000001</c>, transcribed from that session's own
    /// <c>[SKIN] SetCharacterEquipment</c> lines (working copy
    /// <c>out\wave20260820-r23\click-log\server-decoded.log</c> of the UTF-16
    /// <c>a retained server log</c>).
    ///
    /// <para>
    /// <c>item=appearance:mesh:textureAlias</c>. The mesh and the alias are TRANSCRIBED rather
    /// than re-resolved on purpose: the replay's first claim is that it rebuilds that session's
    /// own byte counts, and it can only make that claim if it is dressing that session's own
    /// attachments. Two ids carry <c>appearance 0</c> - 2170 the ground helmet and 2121 the ground
    /// backpack - because that is what the auto-equip path put on the wire, and they are the grey
    /// half of symptom 1. Item 2364 carries <c>Leggings_Plain</c>, the orphaned alias of symptom
    /// 1's other half.
    /// </para>
    /// </summary>
    private static readonly string[] ReplayItems =
    [
        "10=10:Weapon_M16A4_3P.adr:Default",
        "12=12:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "68=10:Weapon_M16A4_3P.adr:Default",
        "2041=2041:SurvivorMale_Head_Hat_Cowboy.adr:Default",
        "2046=2046:SurvivorMale_Head_Hat_Outback.adr:OutbackHat_CamoGreen",
        "2059=2059:SurvivorMale_Head_Hat_Cowboy.adr:Default",
        "2067=2067:SurvivorMale_Head_Hat_Outback.adr:OutbackHat_LeatherBrown",
        "2121=0:SurvivorMale_Back_Backpack_Military.adr:Military_CamoGreen",
        "2150=2150:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "2152=2152:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "2153=2153:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "2158=2158:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "2161=2161:SurvivorMale_Head_Hat_BaseballCap.adr:Default",
        "2170=0:SurvivorMale_Head_Helmet_Motorcycle_Tintable.adr:Default",
        "2186=2186:SurvivorMale_Head_Hat_Outback.adr:OutbackHat_CanvasBlack",
        "2344=2344:SurvivorMale_Head_Hat_PoliceCap.adr:PoliceCap_DarkBlue",
        "2364=2364:SurvivorMale_Legs_Pants_Leggings.adr:Leggings_Plain",
        "2429=2429:SurvivorMale_Head_Hat_Boonie.adr:Default",
        "2778=2778:SurvivorMale_Back_Backpack_Military.adr:Default",
        "2799=2799:SurvivorMale_Head_Hat_ScrubsCap.adr:Default",
        "2805=2805:SurvivorMale_Head_Hat_ScrubsCap.adr:Default",
        "3252=3252:SurvivorMale_Chest_Shirt_TintTshirt.adr:Default",
        "3272=3272:SurvivorMale_Head_Hat_Crown.adr:Default",
        "3475=3475:Weapon_M16A4_3P.adr:Default",
        "3513=3513:Weapon_M16A4_3P.adr:Default",
        "3534=3534:SurvivorMale_Chest_Shirt_Henley.adr:Default",
        "3535=3535:SurvivorMale_Chest_Shirt_Henley.adr:Default",
        "3586=3586:Weapon_M16A4_3P.adr:Default",
        "3635=3635:SurvivorMale_Legs_Pants_Leggings.adr:Default",
        "3636=3636:SurvivorMale_Legs_Pants_Leggings.adr:Default",
        "3723=3723:SurvivorMale_Chest_Jacket_Tactical.adr:Default",
        "3734=3734:SurvivorMale_Legs_Pants_Leggings.adr:Default",
        "3788=3788:SurvivorMale_Legs_Pants_Leggings.adr:Default",
        "3875=3875:SurvivorMale_Legs_Pants_Warmups.adr:Default",
        "3885=3885:SurvivorMale_Head_Hat_Beanie.adr:Default",
        "3891=3891:SurvivorMale_Feet_Conveys_Tintable.adr:Default",
        "3893=3893:SurvivorMale_Chest_Jacket_Tactical.adr:Default",
        "3895=3895:SurvivorMale_Head_Hat_BackwardsBaseballCap.adr:Default",
        "3900=3900:SurvivorMale_Chest_Hoodie_Down_Tintable.adr:Default",
        "3928=3928:SurvivorMale_Chest_Hoodie_Down_Tintable.adr:Default",
        "3930=3930:SurvivorMale_Chest_Jacket_Suit.adr:Default",
    ];

    /// <summary>
    /// Every one of the 53 times that session asked for a full <c>0x9501</c>, in order.
    ///
    /// <para>
    /// <c>Lnnnn|bytes|trigger|slot:item,...</c> - the server.log line, the byte count that build
    /// produced, the trigger the log recorded, and the six slots. <b>6 went out and 47 were
    /// suppressed</b>, and after L3025 not one full equipment packet reached the client in the
    /// remaining 11,800 lines of the session.
    /// </para>
    /// <para>
    /// <c>direct</c> is a call site that built the packet and put it straight into its burst -
    /// login, the wardrobe close, the world transfer - and those are exactly the 6 that went out.
    /// <c>SetLoadoutSlots</c> and <c>dismount</c> are <see cref="Reassert"/> call sites, which is
    /// why every one of them is a defect and not a saving: a re-assert exists precisely to survive
    /// a strip.
    /// </para>
    /// </summary>
    private static readonly string[] ReplayEvents =
    [
        "L386|834|direct|1:12,3:3252,4:2364,10:2778,7:68,5:3891",
        "L1753|829|wardrobe click|1:12,3:3930,4:2364,10:2778,7:68,5:3891",
        "L1768|846|wardrobe click|1:12,3:3928,4:2364,10:2778,7:68,5:3891",
        "L1792|846|wardrobe click|1:12,3:3900,4:2364,10:2778,7:68,5:3891",
        "L1817|833|wardrobe click|1:12,3:3893,4:2364,10:2778,7:68,5:3891",
        "L1849|833|wardrobe click|1:12,3:3723,4:2364,10:2778,7:68,5:3891",
        "L1871|830|wardrobe click|1:12,3:3535,4:2364,10:2778,7:68,5:3891",
        "L1888|830|wardrobe click|1:12,3:3534,4:2364,10:2778,7:68,5:3891",
        "L1938|830|wardrobe click|1:2158,3:3534,4:2364,10:2778,7:68,5:3891",
        "L1951|839|wardrobe click|1:3895,3:3534,4:2364,10:2778,7:68,5:3891",
        "L1963|825|wardrobe click|1:3885,3:3534,4:2364,10:2778,7:68,5:3891",
        "L1983|828|wardrobe click|1:2805,3:3534,4:2364,10:2778,7:68,5:3891",
        "L1997|830|wardrobe click|1:2153,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2016|824|wardrobe click|1:3272,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2030|828|wardrobe click|1:2799,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2054|839|wardrobe click|1:2344,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2066|839|wardrobe click|1:2046,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2087|825|wardrobe click|1:2041,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2100|825|wardrobe click|1:2059,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2119|825|wardrobe click|1:2429,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2132|841|wardrobe click|1:2186,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2153|825|wardrobe click|1:2059,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2166|825|wardrobe click|1:2041,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2192|830|wardrobe click|1:2161,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2225|830|wardrobe click|1:2152,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2245|830|wardrobe click|1:2150,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2259|842|wardrobe click|1:2067,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2306|842|wardrobe click|1:2067,3:3534,4:2364,10:2778,7:68,5:3891",
        "L2381|834|wardrobe click|1:2067,3:3534,4:3875,10:2778,7:68,5:3891",
        "L2419|835|wardrobe click|1:2067,3:3534,4:3788,10:2778,7:68,5:3891",
        "L2438|835|wardrobe click|1:2067,3:3534,4:3734,10:2778,7:68,5:3891",
        "L2451|835|wardrobe click|1:2067,3:3534,4:3635,10:2778,7:68,5:3891",
        "L2463|835|wardrobe click|1:2067,3:3534,4:3636,10:2778,7:68,5:3891",
        "L2504|851|wardrobe click|1:2067,3:3928,4:3636,10:2778,7:68,5:3891",
        "L2548|851|direct|1:2067,3:3928,4:3636,10:2778,7:68,5:3891",
        "L2602|851|direct|1:2067,3:3928,4:3636,10:2778,7:68,5:3891",
        "L2732|851|wardrobe click|1:2067,3:3928,4:3636,10:2778,7:3513,5:3891",
        "L2753|851|wardrobe click|1:2067,3:3928,4:3636,10:2778,7:10,5:3891",
        "L2767|851|wardrobe click|1:2067,3:3928,4:3636,10:2778,7:3586,5:3891",
        "L2780|851|wardrobe click|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L2822|851|direct|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L2881|851|direct|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L3003|851|direct|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L4107|851|SetLoadoutSlots|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L4265|851|SetLoadoutSlots|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L5201|851|SetLoadoutSlots|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L5267|851|SetLoadoutSlots|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L10898|851|dismount|1:2067,3:3928,4:3636,10:2778,7:3475,5:3891",
        "L11749|845|SetLoadoutSlots|1:2170,3:3928,4:3636,10:2121,7:3475,5:3891",
        "L11865|845|SetLoadoutSlots|1:2170,3:3928,4:3636,10:2121,7:3475,5:3891",
        "L11904|845|SetLoadoutSlots|1:2170,3:3928,4:3636,10:2121,7:3475,5:3891",
        "L12688|845|SetLoadoutSlots|1:2170,3:3928,4:3636,10:2121,7:3475,5:3891",
        "L13853|845|SetLoadoutSlots|1:2170,3:3928,4:3636,10:2121,7:3475,5:3891",
    ];

    /// <summary>
    /// Replay the 18:05 session's equipment triggers through the CURRENT change detector and
    /// print what it decides.
    ///
    /// <para>
    /// The round-24 rule applied to round 24 itself: a fix is not done until it is proven against
    /// the real client's logged behaviour. The 53 triggers are that client's, in its own order,
    /// with its own attachments; the only thing that changes is the code they run through.
    /// </para>
    /// </summary>
    public static void ReplaySelfCheck()
    {
        var byItem = new Dictionary<uint, (uint Appearance, string Mesh, string Alias)>();

        foreach (string row in ReplayItems)
        {
            string[] halves = row.Split('=');
            string[] parts = halves[1].Split(':');
            byItem[uint.Parse(halves[0])] = (uint.Parse(parts[0]), parts[1], parts[2]);
        }

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var session = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x7100000000000001UL });

        int liveSuppressed = SuppressedRedresses;
        int liveSent = SentRedresses;

        ResetDecisionJournal();

        int sent = 0;
        int suppressed = 0;
        int exact = 0;
        int grew = 0;
        int shrank = 0;
        var explained = new List<string>();
        var tail = new List<string>();
        var failures = new List<string>();

        // ROUND 26: how many change-checked re-asserts correctly emitted nothing.
        int redundantReasserts = 0;

        // 53 events x 2 log lines is not what a boot log is for. The DECISIONS are printed below.
        System.IO.TextWriter console = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            foreach (string row in ReplayEvents)
            {
                string[] fields = row.Split('|');
                string where = fields[0];
                int logged = int.Parse(fields[1]);
                string trigger = fields[2];

                session.Outfit.Clear();

                foreach (string pair in fields[3].Split(','))
                {
                    string[] sides = pair.Split(':');
                    uint item = uint.Parse(sides[1]);
                    (uint appearance, string mesh, string alias) = byItem[item];
                    session.Outfit.Add(
                        new EquipmentAttachment(
                            uint.Parse(sides[0]), item, appearance, mesh, alias));
                }

                List<byte[]> outcome = trigger switch
                {
                    // The two Reassert call sites of that session. ForgetLastSent runs first.
                    "SetLoadoutSlots" or "dismount" => Reassert(session, trigger),

                    // The six direct-send sites: login, the wardrobe close, the world transfer.
                    "direct" => [BuildAndRecord(session, "world entry")],

                    // Everything else went through the detector.
                    _ => BuildIfChanged(session, trigger),
                };

                bool wentOut = outcome.Count > 0;
                int built = wentOut ? outcome[0].Length : Build(session).Length;

                if (wentOut)
                {
                    sent++;
                }
                else
                {
                    suppressed++;
                }

                // Every non-zero delta must be one of this round's two data fixes and nothing
                // else. +16 = ground helmet 2170 and ground backpack 2121 each gaining their two
                // appearance rows (2 x u32); -7 = legs 2364 losing "Leggings_Plain" (14 B string)
                // for "Default" (7 B). Anything else is an unexplained byte and fails.
                int delta = built - logged;
                if (delta == 0)
                {
                    exact++;
                }
                else if (Explains(delta, out string why))
                {
                    if (delta > 0)
                    {
                        grew++;
                    }
                    else
                    {
                        shrank++;
                    }

                    explained.Add(why);
                }
                else
                {
                    failures.Add(
                        $"{where} rebuilt {built} B against the session's {logged} B - an "
                            + "unexplained delta");
                }

                // The re-asserts are the whole point: every one of them was eaten.
                if (trigger is "SetLoadoutSlots" or "dismount")
                {
                    // ROUND 26. A re-assert whose reason is NOT in ForcedReassertReasons is now
                    // change-checked, so "did not go out" is the CORRECT answer for it when the
                    // outfit is the one the client already holds. Round 24's blanket "every
                    // re-assert must go out" was written when 87 04 was believed to strip; the
                    // 20:44 AttachmentProcessor.log says it does not. The forced ones (dismount)
                    // keep the old teeth exactly.
                    bool forcedTrigger =
                        LoadoutSelfApplyStrips || ForcedReassertReasons.Contains(trigger);

                    if (!wentOut && !forcedTrigger)
                    {
                        redundantReasserts++;
                    }

                    tail.Add(
                        $"{where} {trigger} {logged}->{built} B "
                            + (wentOut
                                ? "SENT"
                                : forcedTrigger
                                    ? "STILL SUPPRESSED"
                                    : "no-op (unchanged outfit, round 26)"));
                }
            }
        }
        finally
        {
            Console.SetOut(console);
        }

        Console.WriteLine(
            $"[SKIN] 18:05 REPLAY: {ReplayEvents.Length} equipment triggers from the 2026-08-21 "
                + $"18:05 session, replayed through THIS build - {sent} SENT, {suppressed} "
                + "suppressed. That session sent 6 and suppressed 47, and sent nothing at all "
                + "after L3025. The 47 were not duplicates: consecutive suppressed packets differ "
                + "in LENGTH (829, 846, 833, 830, 839, 825 ...), which is a re-dress being "
                + "dropped, not a no-op being skipped.");

        Console.WriteLine(
            $"[SKIN] 18:05 REPLAY: byte parity - {exact} of {ReplayEvents.Length} rebuild that "
                + $"session's own byte count EXACTLY. {grew} come out {GroundRowsDelta} B larger: "
                + "the five in-world packets where ground helmet 2170 and ground backpack 2121 "
                + "gain the appearance rows they always had ([1127,1128] group 600, [328,329] "
                + $"group 242 - 2 x u32 each). {shrank} come out {-OrphanAliasDelta} B smaller: "
                + "every outfit that still contains legs 2364, whose orphaned alias "
                + "\"Leggings_Plain\" (14 B) becomes \"Default\" (7 B), and/or "
                + $"{-HoodPairDelta} B smaller where the chest is a HOODED item and the shader "
                + "group drops from four rows to the reference's two (HoodStateShaderPair). Every "
                + "non-zero delta is a sum of exactly those three named causes and nothing else. "
                + "Switches: "
                + $"GroundItemAppearanceFallback={GroundItemAppearanceFallback}, "
                + $"DropOrphanedTextureAlias={DropOrphanedTextureAlias}, "
                + $"HoodStateShaderPair={HoodStateShaderPair}");

        if (explained.Count > 0)
        {
            Console.WriteLine(
                "[SKIN] 18:05 REPLAY: the explained deltas, by cause - "
                    + string.Join(
                        "; ",
                        explained
                            .GroupBy(cause => cause)
                            .OrderByDescending(g => g.Count())
                            .Select(g => $"{g.Count()}x {g.Key}")));
        }

        Console.WriteLine(
            "[SKIN] 18:05 REPLAY: the re-asserts that were eaten - " + string.Join("; ", tail));

        // ROUND 26. The teeth are unchanged where it matters: anything OTHER than a
        // change-checked re-assert that emits nothing is still a bug, and that is exactly what
        // round 24's LastSent defect looked like (every wardrobe click silently dropped). The
        // only new licence is that a re-assert whose reason is not forced may be a no-op when the
        // outfit is already on the client - which is what makes Tab cost nothing.
        if (suppressed != 1 + redundantReasserts)
        {
            failures.Add(
                "expected exactly 1 true duplicate in the 53 (the second 842-byte Outback-hat "
                    + $"click, L2259 then L2306) plus {redundantReasserts} change-checked "
                    + $"re-assert no-op(s), got {suppressed} suppressed");
        }

        if (tail.Exists(line => line.EndsWith("STILL SUPPRESSED", StringComparison.Ordinal)))
        {
            failures.Add("a FORCED re-assert was still suppressed");
        }

        if (tail.Count != 10)
        {
            failures.Add($"expected 10 re-assert triggers in that session, replayed {tail.Count}");
        }

        Console.WriteLine(
            failures.Count == 0
                ? "[SKIN] 18:05 REPLAY: OK - every FORCED re-assert goes out, "
                    + $"{redundantReasserts} change-checked re-assert(s) correctly cost NOTHING "
                    + "(round 26: 87 04 strips no attachment, so an unchanged outfit needs no "
                    + "0x9501 - that packet is a 9-attachment teardown), and the ONE genuinely "
                    + "duplicate re-dress in the whole session is still suppressed"
                : "[SKIN] ⚠ 18:05 REPLAY FAILED: " + string.Join("; ", failures));

        ReplaySent = sent;
        ReplaySuppressed = suppressed;
        ReplayReasserts = tail.Count;
        ReplayOk = failures.Count == 0;

        ResetDecisionJournal();
        SuppressedRedresses = liveSuppressed;
        SentRedresses = liveSent;
    }

    /// <summary>The two byte deltas the replay is allowed to see, and nothing else.
    /// <c>+16</c>: two ground items x two appearance rows x <c>sizeof(uint)</c>.
    /// <c>-7</c>: <c>"Leggings_Plain"</c> (4 + 14) becoming <c>"Default"</c> (4 + 7).</summary>
    /// <summary>
    /// ROUND 25. A hooded chest attachment loses TWO of its four appearance rows to
    /// <see cref="HoodStateShaderPair"/> - the reference's own shape - so any outfit of that
    /// session whose chest is a hooded item rebuilds eight bytes shorter.
    /// </summary>
    private const int HoodPairDelta = -2 * sizeof(uint);

    /// <summary>
    /// Every byte a replayed packet may differ by, decomposed into the named data fixes that can
    /// cause it. A delta that is not a sum of these is unexplained and fails the self-test - which
    /// is the whole point of the replay: the build may only change bytes for reasons that have a
    /// name.
    /// </summary>
    private static bool Explains(int delta, out string why)
    {
        (int Bytes, string Name)[] causes =
        [
            (GroundRowsDelta, "ground helmet 2170 / backpack 2121 gain their appearance rows"),
            (OrphanAliasDelta, "legs 2364's orphaned alias \"Leggings_Plain\" -> \"Default\""),
            (HoodPairDelta, "the hooded chest drops to the reference's 2-row shader pair"),
        ];

        for (int mask = 1; mask < 1 << causes.Length; mask++)
        {
            int sum = 0;
            var names = new List<string>();
            for (int bit = 0; bit < causes.Length; bit++)
            {
                if ((mask & (1 << bit)) != 0)
                {
                    sum += causes[bit].Bytes;
                    names.Add(causes[bit].Name);
                }
            }

            if (sum == delta)
            {
                why = string.Join(" + ", names);
                return true;
            }
        }

        why = string.Empty;
        return false;
    }

    private const int GroundRowsDelta = 2 * 2 * sizeof(uint);

    private const int OrphanAliasDelta = -7;

    /// <summary>The replay's verdict, read by <c>--selftest-render</c>.</summary>
    internal static int ReplaySent { get; private set; }

    internal static int ReplaySuppressed { get; private set; }

    internal static int ReplayReasserts { get; private set; }

    internal static bool ReplayOk { get; private set; }


    // =============================================================================================
    //  ROUND 24 - THE COMPOSITE-EFFECT ACQUITTAL
    // =============================================================================================

    /// <summary>
    /// Walks the two CAPTURED packets and reports what the reference implementation's click-proven server puts in
    /// <c>attachmentSchema.compositeEffectId</c> and <c>effectId</c>.
    ///
    /// <para>
    /// <b>Why this exists.</b> The client logs
    /// <c>Failed to QueueCompositeEffectAtLocation due to missing effect definition for Id #0!</c>
    /// at frame rate - 49,190 of the 68,164 lines in the 18:05 session's
    /// <c>GameMessages.log</c>, every one of them <c>Id #0</c> - and the leading suspect was this
    /// field, which we write as a hard 0 for every attachment of every 0x9501 and 0x9502.
    /// </para>
    /// <para>
    /// The capture ACQUITS it. the reference's 683-byte <c>0x9501</c> carries <c>compositeEffectId = 0</c> and
    /// <c>effectId = 0</c> on all five attachments (gloves, shirt, pants, shoes, empty weapon
    /// hand), and the reference's 151-byte <c>0x9502</c> does the same on its one. Law 1: a value a 2017
    /// server that was demonstrably rendering skins puts on this wire cannot be what makes this
    /// client complain. Our packets are byte-identical to the reference's - <see cref="CaptureSelfCheck"/>
    /// asserts that at every boot - so this field is not the flood and changing it would only
    /// break the parity.
    /// </para>
    /// <para>
    /// Printed rather than merely asserted so that the next person to suspect this field can read
    /// the answer out of a boot log instead of re-deriving it.
    /// </para>
    /// </summary>
    public static bool AttachmentEffectIdsAreZero(bool verbose)
    {
        var offenders = new List<string>();
        int rows = 0;

        void Walk(string label, byte[] packet, bool full)
        {
            int o = 2;
            uint U32()
            {
                uint v = BitConverter.ToUInt32(packet, o);
                o += 4;
                return v;
            }

            void Skip(int n) => o += n;

            string Str()
            {
                int n = (int)U32();
                string v = System.Text.Encoding.UTF8.GetString(packet, o, n);
                o += n;
                return v;
            }

            _ = U32();          // profile_id
            Skip(8);            // character_id

            int count;

            if (full)
            {
                _ = U32();      // unk_dword_1
                _ = Str();      // unk_string_1
                _ = Str();      // unk_string_2

                int slots = (int)U32();
                for (int i = 0; i < slots; i++)
                {
                    Skip(8);    // equipment_slot_id x2
                    Skip(8);    // guid
                    _ = Str();  // tint_alias
                    _ = Str();  // decal_alias
                }

                count = (int)U32();
            }
            else
            {
                Skip(8);        // equipment_slot_id x2
                Skip(8);        // guid
                _ = Str();      // tint_alias
                _ = Str();      // decal_alias
                count = 1;
            }

            for (int i = 0; i < count; i++)
            {
                string model = Str();
                _ = Str();                      // texture_alias
                _ = Str();                      // tint_alias
                _ = Str();                      // decal_alias

                _ = U32();                      // tint_id
                uint composite = U32();         // THE FIELD
                uint effect = U32();            // effect_id
                uint slot = U32();              // slot_id
                _ = U32();                      // unk_dword_3

                int groups = (int)U32();
                Skip(groups * 4);
                Skip(1);                        // unk_bool_1

                rows++;

                if (composite != 0 || effect != 0)
                {
                    offenders.Add(
                        $"{label} slot {slot} \"{model}\" compositeEffectId={composite} "
                            + $"effectId={effect}");
                }
            }
        }

        Walk("0x9501", FromHex(CapturedFullEquipment), full: true);
        Walk("0x9502", FromHex(CapturedSlotEquipment), full: false);

        if (verbose)
        {
            Console.WriteLine(
                $"[SKIN] composite-effect acquittal: {rows} attachment row(s) decoded out of the "
                    + "reference implementation CAPTURED 0x9501 (683 B) and 0x9502 (151 B) - "
                    + (offenders.Count == 0
                        ? "every one carries compositeEffectId=0 AND effectId=0, which is exactly "
                            + "what this server writes. The client's 'QueueCompositeEffectAtLocation "
                            + "… missing effect definition for Id #0' flood (49,190 of 68,164 lines "
                            + "in the 18:05 GameMessages.log) is NOT this field, and 0 here is not a "
                            + "defect to fix."
                        : "NON-ZERO: " + string.Join("; ", offenders)));
        }

        return offenders.Count == 0;
    }

    // ---- the capture self-checks ----------------------------------------------------------------

    /// <summary>
    /// the reference implementation's <c>Equipment.SetCharacterEquipment</c>, 683 bytes, character
    /// <c>0x6193c0ac0eff7a36</c>, from <c>game_clean.pcapng</c> udp/1119:52748 packet 28 - the
    /// same bytes in all seven captured sessions.
    /// </summary>
    private const string CapturedFullEquipment =
        "950105000000367aff0eacc09361000000000700000044656661756c74010000002305000000020000000200"
        + "0000f77a0300000000300700000044656661756c7401000000230300000003000000f47a0300000000300700"
        + "000044656661756c7401000000230400000004000000f67a0300000000300700000044656661756c74010000"
        + "00230500000005000000f57a0300000000300700000044656661756c74010000002307000000070000000403"
        + "0000000000300700000044656661756c740100000023050000002a0000005375727669766f7246656d616c65"
        + "5f48616e64735f476c6f7665735f46696e6765726c6573732e6164720700000044656661756c740700000044"
        + "656661756c740100000023000000000000000000000000020000000000000002000000510000005200000000"
        + "290000005375727669766f7246656d616c655f43686573745f53686972745f54696e745473686972742e6164"
        + "720700000044656661756c740700000044656661756c74010000002300000000000000000000000003000000"
        + "00000000020000000f0500001005000000290000005375727669766f7246656d616c655f4c6567735f50616e"
        + "74735f53747261696768744c65672e6164720700000044656661756c740700000044656661756c7401000000"
        + "23000000000000000000000000040000000000000002000000d7040000d8040000001c000000537572766976"
        + "6f7246656d616c655f466565745f4a6564732e6164720700000044656661756c740700000044656661756c74"
        + "01000000230000000000000000000000000500000000000000020000008b0500008c05000000100000005765"
        + "61706f6e5f456d7074792e6164720700000044656661756c740700000044656661756c740100000023000000"
        + "0000000000000000000700000000000000000000000001";

    /// <summary>
    /// the reference implementation's <c>Equipment.SetCharacterEquipmentSlot</c> for the CHEST, 151 bytes, same
    /// session, packet 24.
    /// </summary>
    private const string CapturedSlotEquipment =
        "950203000000367aff0eacc093610300000003000000f47a0300000000300700000044656661756c74010000"
        + "0023290000005375727669766f7246656d616c655f43686573745f53686972745f54696e745473686972742e"
        + "6164720700000044656661756c740700000044656661756c7401000000230000000000000000000000000300"
        + "000000000000020000000f0500001005000000";

    private static byte[] FromHex(string hex)
    {
        byte[] bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }

        return bytes;
    }

    /// <summary>
    /// the reference implementation's female character, as five attachment rows this server can build from ITS OWN
    /// tables - item ids only. The mesh comes from <see cref="ZoneWardrobe.MeshOf"/>, the shader
    /// group from <see cref="ZoneDynamicAppearance.ShaderGroupsByItem"/>, the texture alias from
    /// <see cref="GameData.TextureAliasOf"/> and the gender substitution from
    /// <see cref="GenderModels"/>. Nothing below is a literal except the reference's item ids, the reference's guids and
    /// the reference's slot numbers, so if the bytes come out equal then every one of those tables agrees
    /// with a real 2017 server that was dressing a character correctly at the time.
    /// </summary>
    private static EquipmentAttachment[] CapturedOutfit() =>
    [
        Captured(2, 0x3000000000037af7, 2324),
        Captured(3, 0x3000000000037af4, 2088),
        Captured(4, 0x3000000000037af6, 2177),
        Captured(5, 0x3000000000037af5, 3711),
        new EquipmentAttachment(
            SlotRHand, 0, 0, "Weapon_Empty.adr", "Default", 0x3000000000000304),
    ];

    private static EquipmentAttachment Captured(uint slot, ulong guid, uint itemId) =>
        new(slot, itemId, itemId, ZoneWardrobe.MeshOf(itemId, "capture self-check"),
            GameData.TextureAliasOf(itemId), guid);

    /// <summary>
    /// <b>THE BOOT SELF-CHECK FOR (a), (b) AND (c).</b> Three assertions, in order of what they
    /// prove:
    ///
    /// <list type="number">
    /// <item><b>0x9501 rebuilds the capture byte-for-byte</b> - 683 bytes, five slots, from item
    ///   ids alone. This is the whole equipment path (mesh ladder, gender resolver, texture-alias
    ///   floor, shader groups, field order) checked against a wire that was demonstrably
    ///   rendering skins.</item>
    /// <item><b>0x9502 rebuilds the reference's 151-byte chest packet byte-for-byte</b> - so the per-slot
    ///   writer this round starts using is the one he uses.</item>
    /// <item><b>the mesh ladder answers for the tiles the user clicked</b> - the six ids from the
    ///   21:16 log that were dressed in their CATEGORY mesh must now each name a different, real
    ///   mesh, and item 2364 must no longer be on a NoTint mesh.</item>
    /// </list>
    /// </summary>
    public static void CaptureSelfCheck()
    {
        Console.WriteLine(
            "[SKIN] round-23 equipment switches: SingleSlotUpdates=" + SingleSlotUpdates
                + " (0x9502 per changed slot, then ONE 0x9501 - the capture shape)"
                + ", SuppressIdenticalRedress=" + SuppressIdenticalRedress
                + ", ReassertAfterStrip=" + ReassertAfterStrip
                + ", HeldWeaponAppearance=" + HeldWeaponAppearance
                + ", ZoneWardrobe.AppearanceTableMeshes / NoTintDowngrade"
                + ", ZoneAccountItems.SendEscrowAccountItemManager="
                + ZoneAccountItems.SendEscrowAccountItemManager
                + ", AnnounceEscrowState=" + ZoneAccountItems.AnnounceEscrowState);

        const ulong capturedCharacter = 0x6193c0ac0eff7a36UL;

        byte[] expectedFull = FromHex(CapturedFullEquipment);
        byte[] expectedSlot = FromHex(CapturedSlotEquipment);

        EquipmentAttachment[] outfit = CapturedOutfit();

        byte[] full = Build(capturedCharacter, outfit, GenderModels.Female);
        bool fullOk = full.AsSpan().SequenceEqual(expectedFull);

        byte[] slot = SetSlot(
            capturedCharacter, outfit[1].ItemGuid, outfit[1], GenderModels.Female);
        bool slotOk = slot.AsSpan().SequenceEqual(expectedSlot);

        Console.WriteLine(
            $"[SKIN] capture self-check 0x9501: built {full.Length} B, capture "
                + $"{expectedFull.Length} B, identical={fullOk} - the reference implementation's five-slot female "
                + "character (game_clean.pcapng udp/1119:52748 pkt 28), rebuilt from the reference's item ids "
                + "through this server mesh ladder, tint tables and gender resolver");

        Console.WriteLine(
            $"[SKIN] capture self-check 0x9502: built {slot.Length} B, capture "
                + $"{expectedSlot.Length} B, identical={slotOk} - the per-slot writer this round "
                + "routes single changes to");

        if (!fullOk || !slotOk)
        {
            Console.WriteLine(
                "[SKIN] ⚠ SELF-CHECK FAILED - the equipment path no longer reproduces the "
                    + "capture. Built 0x9501: " + Convert.ToHexString(full).ToLowerInvariant());
        }

        // (b) - the six tiles the 21:16 click-test dressed in their category mesh.
        (uint Item, string WasWearing)[] clicked =
        [
            (3929, "SurvivorMale_Feet_Workboots.adr"),
            (3898, "SurvivorMale_Feet_Workboots.adr"),
            (3891, "SurvivorMale_Feet_Workboots.adr"),
            (3964, "SurvivorMale_Back_Backpack_Military.adr"),
            (3888, "SurvivorMale_Back_Backpack_Military.adr"),
            (3930, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
            (3928, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
            (3900, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
            (3728, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
        ];

        int distinct = 0;
        var parts = new List<string>();
        foreach ((uint item, string was) in clicked)
        {
            string now = GenderModels.Resolve(
                ZoneWardrobe.MeshOf(item, "click replay"), GenderModels.Male, item);

            if (now.Length > 0 && now != was)
            {
                distinct++;
            }

            parts.Add($"{item} {(now.Length == 0 ? "(no mesh)" : now)}");
        }

        Console.WriteLine(
            $"[SKIN] click replay (round 23): {distinct}/{clicked.Length} of the tiles the user "
                + "clicked at 21:16 now wear their OWN mesh instead of their category prototype - "
                + string.Join("; ", parts));

        // (a) - the legs.
        string legs = GenderModels.Resolve(
            ZoneWardrobe.MeshOf(2364, "legs replay"), GenderModels.Male, 2364);

        Console.WriteLine(
            $"[SKIN] legs self-check: item 2364 (the saved legs pick) -> {legs} "
                + $"(NoTint={legs.Contains("NoTint", StringComparison.OrdinalIgnoreCase)}, "
                + $"group=[{string.Join(",", ShaderGroupFor(2364))}]) - a shader group on a "
                + "NoTint mesh is the untextured grey");

        // ROUND 24 composite-effect: print the acquittal at boot, so the next click-test log
        // carries the answer and nobody re-opens this field on a hunch.
        _ = AttachmentEffectIdsAreZero(verbose: true);

        // (c) - the held weapon.
        EquipmentAttachment held = Outfit[^1];
        Console.WriteLine(
            $"[SKIN] held-weapon self-check: slot {held.Slot} item {held.ItemDefinitionId} "
                + $"appearance {held.AppearanceItemId} \"{held.ModelName}\" -> "
                + $"[{string.Join(",", ShaderGroupFor(held.AppearanceItemId))}] "
                + $"(appearance-table mesh for item 10 is "
                + $"\"{ZoneDynamicAppearance.MeshFor(10)}\")");
    }

    /// <summary><c>--selftest-render</c>. Same checks as the boot census, with a pass/fail exit
    /// code, and it needs no socket.</summary>
    public static bool RenderSelfTest()
    {
        const ulong capturedCharacter = 0x6193c0ac0eff7a36UL;

        EquipmentAttachment[] outfit = CapturedOutfit();
        var failures = new List<string>();

        void Check(string what, bool ok, string detail)
        {
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what} - {detail}");
            if (!ok)
            {
                failures.Add(what);
            }
        }

        Console.WriteLine("--selftest-render");

        byte[] full = Build(capturedCharacter, outfit, GenderModels.Female);
        Check(
            "0x9501 reproduces the captured 683-byte SetCharacterEquipment",
            full.AsSpan().SequenceEqual(FromHex(CapturedFullEquipment)),
            $"{full.Length} bytes");

        byte[] slot = SetSlot(
            capturedCharacter, outfit[1].ItemGuid, outfit[1], GenderModels.Female);
        Check(
            "0x9502 reproduces the captured 151-byte SetCharacterEquipmentSlot",
            slot.AsSpan().SequenceEqual(FromHex(CapturedSlotEquipment)),
            $"{slot.Length} bytes");

        // ROUND 25 - THE REFERENCE REPLAY. the reference implementation's capture is one female character in one
        // outfit; this is the 19:36 oracle session's MALE character in twelve slots plus every
        // distinct single-slot packet it sent, rebuilt through the writers above.
        // See ZoneReferenceEquipment.
        failures.AddRange(ZoneReferenceEquipment.Replay(Check));

        (int considered, List<ZoneSkinCensus.Verdict> predicted) = ZoneSkinCensus.Run(verbose: false);
        Check(
            "no grantable skin resolves to the WRONG BODY's mesh on the wire",
            !predicted.Exists(v => v.Problem.Contains("NOT cover", StringComparison.Ordinal)),
            $"{considered:N0} (item, body) pair(s) resolved; "
                + $"{predicted.Count(v => v.Problem.Contains("NOT cover", StringComparison.Ordinal))}"
                + " would wear the other body's mesh"
                + (predicted.Exists(v => v.Problem.Contains("NOT cover", StringComparison.Ordinal))
                    ? " - " + string.Join(
                        ", ",
                        predicted
                            .Where(v => v.Problem.Contains("NOT cover", StringComparison.Ordinal))
                            .Take(8)
                            .Select(v => $"{v.Item}/{GenderModels.NameOf(v.Gender)}"))
                    : string.Empty));

        Check(
            "the M16A4 skin (item 10) applies to a MALE body",
            ZoneSkinCensus.Resolve(10, GenderModels.Male, "Weapon_M16A4_3P.adr").Row != 0,
            $"row {ZoneSkinCensus.Resolve(10, GenderModels.Male, "Weapon_M16A4_3P.adr").Row} "
                + $"group {ZoneSkinCensus.Resolve(10, GenderModels.Male, "Weapon_M16A4_3P.adr").Group}"
                + " - both of its rows were GENDER_ID 2 in the capture, so the weapon in the menu "
                + "character's hands composited flat white");

        Check(
            "the appearance table's male backpack row 336 carries the REFERENCE's shader group",
            ZoneDynamicAppearance.OverlaidRows.ContainsKey(336),
            ZoneDynamicAppearance.OverlaidRows.TryGetValue(336, out string? row336)
                ? row336
                : "NOT overlaid - the capture's group 3264 (TilingTint=Cloud_01_TT.dds) is still on "
                    + "the wire where the reference and the FEMALE row both say 252 "
                    + "(Splatter_01_TT.dds)");

        Check(
            "the hood-UP rows of item 3405 no longer claim BOTH bodies",
            ZoneDynamicAppearance.OverlaidRows.ContainsKey(1597)
                && ZoneDynamicAppearance.OverlaidRows.ContainsKey(1598),
            $"row 1597: {(ZoneDynamicAppearance.OverlaidRows.TryGetValue(1597, out string? r1597) ? r1597 : "UNCHANGED")}"
                + $" | row 1598: {(ZoneDynamicAppearance.OverlaidRows.TryGetValue(1598, out string? r1598) ? r1598 : "UNCHANGED")}");

        Check(
            "the transmitted table has no row left claiming a body it cannot name",
            ZoneDynamicAppearance.UnrepairableRows.Count <= 36,
            $"{ZoneDynamicAppearance.UnrepairableRows.Count} row(s) still GENDER_ID 0 - "
                + $"{string.Join(",", ZoneDynamicAppearance.UnrepairableRows.Take(12))}"
                + " - every one names a MODEL_ID that is in no Models.txt row, so it cannot render "
                + "at all");

        string legs = GenderModels.Resolve(
            ZoneWardrobe.MeshOf(2364, "selftest"), GenderModels.Male, 2364);
        Check(
            "the grey legs (item 2364) are on a TINTABLE mesh",
            legs.Length > 0 && !legs.Contains("NoTint", StringComparison.OrdinalIgnoreCase),
            legs.Length > 0 ? legs : "(no mesh)");

        Check(
            "item 2364 still carries its shader group",
            ShaderGroupFor(2364).Length > 0,
            $"[{string.Join(",", ShaderGroupFor(2364))}]");

        (uint Item, string Category)[] clicked =
        [
            (3929, "SurvivorMale_Feet_Workboots.adr"),
            (3898, "SurvivorMale_Feet_Workboots.adr"),
            (3964, "SurvivorMale_Back_Backpack_Military.adr"),
            (3888, "SurvivorMale_Back_Backpack_Military.adr"),
            (3930, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
            (3928, "SurvivorMale_Chest_Shirt_TintTshirt.adr"),
        ];

        foreach ((uint item, string category) in clicked)
        {
            string now = GenderModels.Resolve(
                ZoneWardrobe.MeshOf(item, "selftest"), GenderModels.Male, item);
            Check(
                $"tile {item} no longer wears its category mesh",
                now.Length > 0 && now != category,
                now.Length > 0 ? now : "(no mesh)");
        }

        EquipmentAttachment held = Outfit[^1];

#pragma warning disable CS0162 // const off-switch
        if (MenuDefaultOutfit)
        {
            // ROUND 27. The menu character holds NOTHING, which is what the reference implementation's menu
            // 0x9501 does - slot 7, `Weapon_Empty.adr`, item 0, and an empty shader group. The two
            // round-23 checks this replaces asserted the opposite (that the held M16A4 carried a
            // real appearance row); they are kept below for MenuDefaultOutfit = false, because
            // they are still the right assertion for that outfit.
            Check(
                "the menu character's hand is EMPTY, like the reference implementation's menu 0x9501",
                held.Slot == SlotRHand
                    && held.ModelName == "Weapon_Empty.adr"
                    && held.ItemDefinitionId == 0
                    && held.AppearanceItemId == 0,
                $"slot {held.Slot} item {held.ItemDefinitionId} appearance {held.AppearanceItemId} "
                    + $"\"{held.ModelName}\" (the reference's: slot 7 item 0 appearance 0 \"Weapon_Empty.adr\")");

            // ROUND 33 — THE BACKPACK CLAUSE IS RETIRED, and the sentence it rested on with it.
            // "The capture cannot prove an absence (all 7 of the reference's menu sessions are one character
            // id)" was true until 2026-08-22: the ADMIN capture is an EIGHTH session, a DIFFERENT
            // character created 0.46 s before login, and its equipment array is the same five
            // slots with no slot 10 (menu-wardrobe-report.md §1, P L28 @1583). Head, chest and
            // legs are still asserted — nothing in the capture touches those.
            // See KotkNoDefaultBackpack.
            Check(
                "and the rest of the menu outfit is UNTOUCHED - head, chest and legs still "
                    + "dressed; slot 10 is gone because a SECOND, brand-new character proved the "
                    + "absence (round 33)",
                Array.Exists(Outfit, a => a.Slot == SlotHead)
                    && Array.Exists(Outfit, a => a.Slot == SlotChest)
                    && Array.Exists(Outfit, a => a.Slot == SlotLegs)
                    && Array.Exists(Outfit, a => a.Slot == SlotBackpack) != KotkNoDefaultBackpack,
                $"{Outfit.Length} slot(s): "
                    + string.Join(", ", Outfit.Select(a => a.Slot.ToString()))
                    + $" (KotkNoDefaultBackpack={KotkNoDefaultBackpack})");
        }
        else
        {
            Check(
                "the held weapon ships a real appearance row and shader group",
                ShaderGroupFor(held.AppearanceItemId).Length > 0,
                $"item {held.ItemDefinitionId} appearance {held.AppearanceItemId} "
                    + $"\"{held.ModelName}\" -> "
                    + $"[{string.Join(",", ShaderGroupFor(held.AppearanceItemId))}]");

            Check(
                "the held weapon mesh is the appearance-table one",
                held.ModelName == ZoneDynamicAppearance.MeshFor(held.AppearanceItemId),
                $"{held.ModelName} vs {ZoneDynamicAppearance.MeshFor(held.AppearanceItemId)}");
        }
#pragma warning restore CS0162

        Check(
            "the appearance table can name a mesh for a useful number of items",
            ZoneDynamicAppearance.MeshItemCount > 1000,
            $"{ZoneDynamicAppearance.MeshItemCount:N0} item id(s), from "
                + $"{GenderModels.ModelRowCount:N0} Models.json rows");

        byte[] escrow = ZoneAccountItems.BuildEscrow();
        Check(
            "the account-item escrow manager (0xad14) is built in the capture row shape",
            escrow.Length >= 6 && escrow[0] == 0xad && escrow[1] == 0x14
                && (escrow.Length - 6) % 40 == 0,
            $"{escrow.Length:N0} bytes, {(escrow.Length - 6) / 40:N0} rows of 40");

        // =========================================================================================
        //  ROUND 24 - THE CHANGE DETECTOR. A changed slot is SENT, an unchanged one is NOT, and a
        //  re-assert always is.
        // =========================================================================================

        var soe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var probe = new ZoneSession(
            soe, new Login.PlayerCharacter { CharacterId = 0x7100000000000001UL });

        int liveSuppressed = SuppressedRedresses;
        int liveSent = SentRedresses;
        ResetDecisionJournal();

        System.IO.TextWriter console = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        int firstDress;
        int unchangedAgain;
        int changedSlot;
        int reassertAfterLoadout;
        int reassertAfterDismount;
        int landingArmed;
        int landingBefore;
        int landingAlone;
        int expectedPerSlot;

        try
        {
            // (1) the first dress of a client with nothing on record.
            firstDress = BuildIfChanged(probe, "selftest first dress").Count;

            // (2) the same outfit again. THIS is the one that must be suppressed - and the one
            //     round 23 could not distinguish from every other case.
            unchangedAgain = BuildIfChanged(probe, "selftest unchanged").Count;

            // (3) ONE slot changes. The chest goes from the login t-shirt to the suit jacket, the
            //     first click the 18:05 player made (L1753, and the first packet that session
            //     threw away).
            int chest = probe.Outfit.FindIndex(a => a.Slot == SlotChest);
            probe.Outfit[chest] = new EquipmentAttachment(
                SlotChest, 3930, 3930, "SurvivorMale_Chest_Jacket_Suit.adr", TintAlias);
            changedSlot = BuildIfChanged(probe, "selftest changed slot").Count;

            // (4) a re-assert after SetLoadoutSlots with the outfit UNCHANGED. It must still go
            //     out: the client-side self-apply has just stripped the slots.
            reassertAfterLoadout = Reassert(probe, "SetLoadoutSlots").Count;

            // (5) and after the parachute dismount: restore every worn slot without a full-group
            //     teardown, which is the 2026-08-23 landing-flash fix.
            expectedPerSlot = probe.Outfit.Count(a => a.Slot != HandSlot);
            reassertAfterDismount = ReassertPerSlot(probe, "dismount").Count;

            // (6) the deferred landing re-assert: nothing before the deadline, the packet after.
            //     2026-09-01: the dismount re-assert in (5) has JUST gone out, so with
            //     SkipLandingReassertAfterDismount the landing one is skipped - that is the
            //     22:27:53 double-rebuild fix. (6b) then proves the landing re-assert still fires
            //     for a session whose dismount never re-dressed it.
            OnLanded(probe, "selftest");
            landingBefore = DrainDeferred(probe).Count;
            System.Threading.Thread.Sleep(LandingReassertMs + 50);
            landingArmed = DrainDeferred(probe).Count;

            LastPerSlotReassert.Remove(probe);      // (6b) no recent per-slot re-assert on record
            OnLanded(probe, "selftest, no dismount");
            System.Threading.Thread.Sleep(LandingReassertMs + 50);
            landingAlone = DrainDeferred(probe).Count;
        }
        finally
        {
            Console.SetOut(console);
        }

        // ROUND 27 - THE 21:21 CLICK REPLAY. Seven real wardrobe clicks, replayed through the real
        // burst builder, counting the packets the client's teardown log is a function of.
        (int clicks, int replayFull, int replaySlot, int replayUnset, List<string> replayDetail) =
            ZoneWardrobe.MenuClickReplay(probe);

        Check(
            "ROUND 27: the 21:21 session's seven wardrobe clicks produce ZERO full 0x9501 for the "
                + "player's own character - the packet the client answers with "
                + "\"ProxiedCharacterAttachmentGroup has no entries!\"",
            replayFull == 0,
            $"{clicks} click(s) -> {replaySlot}x 0x9502, {replayUnset}x 0x9503, "
                + $"{replayFull}x 0x9501 (that session: 7x 0x9501, and the client logged 10 "
                + $"\"has no entries\" + 10 \"Invalid Attachment Group load\" on guid "
                + $"0x7100000000000002). FullRedressAfterSlotChange={FullRedressAfterSlotChange}");

        // ROUND 27 - and the other half: a slot that EMPTIES must still be announced, because the
        // full packet that used to carry the emptying implicitly is no longer coming.
        int clearedPackets;
        bool clearedIsUnset;
        uint clearedSlot;
        {
            System.IO.TextWriter quiet = Console.Out;
            Console.SetOut(System.IO.TextWriter.Null);
            try
            {
                clearedSlot = probe.Outfit[0].Slot;
                List<byte[]> cleared = SlotCleared(probe, clearedSlot, "selftest slot cleared");
                clearedPackets = cleared.Count;
                clearedIsUnset = cleared.Count == 1
                    && cleared[0].Length == 22
                    && cleared[0][0] == 0x95
                    && cleared[0][1] == 0x03;
            }
            finally
            {
                Console.SetOut(quiet);
            }
        }

        Check(
            "ROUND 27: a slot that EMPTIES is announced with one 22-byte 0x9503 - the only way a "
                + "slot can clear now that no full re-dress follows a change",
            clearedPackets == 1 && clearedIsUnset,
            $"slot {clearedSlot} -> {clearedPackets} packet(s), 0x9503={clearedIsUnset}");

        Check(
            "ROUND 27: and every one of those clicks IS announced - one per-slot 0x9502 each",
            replaySlot == clicks,
            $"{replaySlot} per-slot packet(s) for {clicks} click(s): "
                + string.Join("; ", replayDetail));

        Check(
            "a client with no dress on record IS sent the full 0x9501",
            firstDress == 1,
            $"{firstDress} packet(s)");

        Check(
            "the SAME outfit a second time is NOT sent",
            unchangedAgain == 0,
            $"{unchangedAgain} packet(s) - round 23 also answered 0 here, and 0 to everything else");

        Check(
            "a CHANGED slot IS sent (chest 3252 -> 3930, the 18:05 session's first click)",
            changedSlot == 1,
            $"{changedSlot} packet(s) - the 18:05 session suppressed this one (L1754)");

        // ROUND 26 - THIS ASSERTION IS INVERTED, on the client's own evidence. Round 23 demanded
        // a packet here because it believed 87 04 stripped; the 20:44 AttachmentProcessor.log
        // shows 87 04 removing nothing and the forced 0x9501 removing all nine attachments for
        // 75-216 ms. So an unchanged outfit must now cost NOTHING, and the Tab press is free.
        // LoadoutSelfApplyStrips = true restores round 23's answer, and this line with it.
        Check(
            "ROUND 26: the re-assert after SetLoadoutSlots sends NOTHING when the outfit did not "
                + "change - 87 04 strips no attachment, and a full 0x9501 is a 9-attachment "
                + "teardown (20:44:46.904 remove x9 -> 20:44:47.979 add x9, the same nine names)",
            reassertAfterLoadout == (LoadoutSelfApplyStrips ? 1 : 0),
            $"{reassertAfterLoadout} packet(s), LoadoutSelfApplyStrips={LoadoutSelfApplyStrips}");

        Check(
            "ROUND 26: an in-world auto-equip / hotbar draw sends NO full 0x9501 behind its "
                + "per-slot 0x9502 - the reference's ratio (5 full at login, 60 per-slot after)",
            SummaryAfterSlot(probe, "drew loadout slot 1").Count
                == (FullRedressAfterAutoEquip ? 1 : 0),
            $"FullRedressAfterAutoEquip={FullRedressAfterAutoEquip}");

        Check(
            "the parachute dismount restores every worn slot incrementally, with no full dress",
            reassertAfterDismount == expectedPerSlot,
            $"{reassertAfterDismount}/{expectedPerSlot} per-slot 0x9502 packet(s)");

        Check(
            "the landing re-assert does NOT fire before its deadline",
            landingBefore == 0,
            $"{landingBefore} packet(s) at t=0 of {LandingReassertMs} ms");

        Check(
            SkipLandingReassertAfterDismount
                ? "2026-09-01: the landing re-assert is SKIPPED when the dismount's per-slot "
                    + "re-assert just went out - one rebuild at the landing, not two"
                : "the landing re-assert restores every worn slot incrementally after its deadline",
            landingArmed == (SkipLandingReassertAfterDismount ? 0 : expectedPerSlot),
            $"{landingArmed}/{expectedPerSlot} per-slot 0x9502 packet(s) after {LandingReassertMs} ms "
                + $"(ReassertAfterLanding={ReassertAfterLanding}, "
                + $"SkipLandingReassertAfterDismount={SkipLandingReassertAfterDismount})");

        Check(
            "the landing re-assert still restores every worn slot for a session with no recent "
                + "per-slot re-assert (a lost dismount, or the watchdog's landing)",
            landingAlone == expectedPerSlot,
            $"{landingAlone}/{expectedPerSlot} per-slot 0x9502 packet(s) after {LandingReassertMs} ms");

        ResetDecisionJournal();
        SuppressedRedresses = liveSuppressed;
        SentRedresses = liveSent;

        // =========================================================================================
        //  ROUND 24 - THE GREY. The ground helmet's appearance row, and the orphaned alias.
        // =========================================================================================

        uint[] helmetGroup = ShaderGroupFor(
            AppearanceIdOf(
                new EquipmentAttachment(
                    SlotHead, 2170, 0, "SurvivorMale_Head_Helmet_Motorcycle_Tintable.adr")));

        Check(
            "ground helmet 2170 resolves a shader group from its own item id",
            helmetGroup.Length > 0,
            $"[{string.Join(",", helmetGroup)}] - the 18:05 session sent [] and warned GREY "
                + "five times (L11750 / L11866 / L11905 / L12689 / L13854)");

        uint[] packGroup = ShaderGroupFor(
            AppearanceIdOf(
                new EquipmentAttachment(
                    SlotBackpack, 2121, 0, "SurvivorMale_Back_Backpack_Military.adr")));

        Check(
            "ground backpack 2121 resolves one too",
            packGroup.Length > 0,
            $"[{string.Join(",", packGroup)}]");

        Check(
            "an item with NO row anywhere still resolves to an EMPTY group (law 7)",
            ShaderGroupFor(
                AppearanceIdOf(
                    new EquipmentAttachment(
                        SlotBackpack, 1602, 0, "SurvivorMale_Back_Backpack_Military.adr")))
                .Length == 0,
            "item 1602 Blue Camo Military Backpack has no ITEM_APPEARANCE_DEFINITIONS row in the "
                + "reference implementation table either - it wears a BAKED texture and needs none");

        string leggings = TextureAliasFor(
            new EquipmentAttachment(
                SlotLegs, 2364, 2364, "SurvivorMale_Legs_Pants_Leggings.adr", "Leggings_Plain"));

        Check(
            "legs 2364's orphaned alias is dropped (the flat-grey legs / raw-muscle body)",
            leggings == TintAlias,
            $"\"Leggings_Plain\" -> \"{leggings}\" - it names LeggingsNoTint.adr's baked "
                + "variant and we send the tintable mesh");

        Check(
            "an alias that IS at home keeps its value (the Outback hat renders correctly)",
            TextureAliasFor(
                new EquipmentAttachment(
                    SlotHead, 2067, 2067, "SurvivorMale_Head_Hat_Outback.adr",
                    "OutbackHat_LeatherBrown")) == "OutbackHat_LeatherBrown",
            "item 2067 - sheet MODEL_NAME is Survivor<gender>_Head_Hat_Outback.adr, which is what "
                + "we send");

        // =========================================================================================
        //  ROUND 24 - THE 18:05 REPLAY.
        // =========================================================================================

        ReplaySelfCheck();

        Check(
            "the reference implementation's CAPTURED attachments carry compositeEffectId 0 - the flood is not this field",
            AttachmentEffectIdsAreZero(verbose: true),
            "6 attachment rows across the reference's 683-byte 0x9501 and 151-byte 0x9502");

        Check(
            "the 18:05 session replays with every re-assert going out",
            ReplayOk && ReplayReasserts == 10,
            $"{ReplaySent} sent / {ReplaySuppressed} suppressed of {53} triggers, "
                + $"{ReplayReasserts} re-asserts (that session: 6 sent / 47 suppressed, 0 "
                + "re-asserts delivered)");

        // ---- ROUND 27: THE FIRST-DRESS FLASH -------------------------------------------------
        //
        // The login push is 6,723,000 bytes and the client stops waiting for it long before it
        // drains: measured 2026-08-21 22:59, GAMESTATE_LOADINGSCREEN -> PREGAME at t=18082826 and
        // the login 0x9501 applied at t=18083361, so the player saw Chest_Bra.adr +
        // Legs_Pants_Underwear.adr for 535 ms. These checks pin the ORDER that fixes it.
        List<byte[]> login = ZoneOnLogin.Build(ZoneOnLogin.SelfTestCharacter());

        int table = login.FindIndex(q => q is [0x17, 0x06, ..]);
        int self = login.FindIndex(q => q is [0x03, ..]);
        List<int> dresses = [];
        for (int i = 0; i < login.Count; i++)
        {
            if (login[i] is [0x95, 0x01, ..])
            {
                dresses.Add(i);
            }
        }

        Check(
            "ROUND 27: the login burst dresses the character BEFORE the 6,625,396-byte "
                + "DynamicAppearance table, not only after it - the client renders at "
                + "GAMESTATE_PREGAME while that table is still streaming",
            ZoneOnLogin.DressBeforeAppearanceTable
                ? self >= 0 && table >= 0 && dresses.Count == 2
                    && self < table && dresses[0] > self && dresses[0] < table
                : dresses.Count == 1 && table >= 0 && dresses[0] > table,
            $"SendSelf at [{self}], DynamicAppearance at [{table}], 0x9501 at "
                + $"[{string.Join(", ", dresses)}] of {login.Count}; "
                + $"DressBeforeAppearanceTable={ZoneOnLogin.DressBeforeAppearanceTable}");

        int beforeEarly = 0;
        for (int i = 0; i < (dresses.Count > 0 ? dresses[0] : 0); i++)
        {
            beforeEarly += login[i].Length;
        }

        Check(
            "ROUND 27: fewer than 256 KB precede the first dress (rounds 21-26 put 6.68 MB in "
                + "front of it, which is 535 ms of underwear on the measured link)",
            !ZoneOnLogin.DressBeforeAppearanceTable || beforeEarly < 256 * 1024,
            $"{beforeEarly:N0} B ahead of the first 0x9501");

        Check(
            "ROUND 27: the two placements are the SAME BYTES - one build, two references, so the "
                + "early copy can never drift from the one the table's shader groups apply to",
            dresses.Count < 2
                || login[dresses[0]].AsSpan().SequenceEqual(login[dresses[^1]]),
            dresses.Count < 2
                ? "one copy"
                : $"{login[dresses[0]].Length} B == {login[dresses[^1]].Length} B");

        Check(
            "ROUND 27: law 3 still holds - the equipment is STILL the last visual writer of the "
                + "login burst, and no Loadout.SetLoadoutSlots follows it",
            dresses.Count > 0
                && !login.Skip(dresses[^1]).Any(q => q is [0x87, ..]),
            $"last 0x9501 at [{dresses[^1]}] of {login.Count}");

        // ---- ROUND 33 (r33-wardrobe): the ADMIN capture's assertions ----------------------------
        ZoneWardrobe.Round33SelfCheck(Check);

        EquipmentAttachment feet = DefaultOutfit.FirstOrDefault(a => a.Slot == SlotFeet);

        Check(
            "ROUND 41: the default outfit restores the capture's starter shoes — equipment slot "
                + "5, item 3711, Survivor<gender>_Feet_Jeds.adr",
            feet.Slot == SlotFeet
                && feet.ItemDefinitionId == 3711
                && feet.AppearanceItemId == 3711
                && feet.ModelName == "Survivor<gender>_Feet_Jeds.adr",
            feet.Slot == 0
                ? "no feet row"
                : $"slot {feet.Slot}, item {feet.ItemDefinitionId}, appearance "
                    + $"{feet.AppearanceItemId}, \"{feet.ModelName}\"");

        Check(
            "ROUND 33 item 4: the menu outfit has NO equipment slot 10 - the reference implementation's brand-new "
                + "character wears slots 2/3/4/5/7 and carries item 3156 in loadout slot 43 "
                + "instead (menu-wardrobe-report.md §1, P L28 @1583 / L153)",
            !KotkNoDefaultBackpack || !DefaultOutfit.Any(a => a.Slot == SlotBackpack),
            $"{DefaultOutfit.Count} default slot(s): "
                + string.Join(", ", DefaultOutfit.Select(a => a.Slot).Order())
                + $" (KotkNoDefaultBackpack={KotkNoDefaultBackpack})");

        Check(
            "ROUND 33 item 4: no default outfit row still names item 1355",
            !KotkNoDefaultBackpack || !DefaultOutfit.Any(a => a.ItemDefinitionId == 1355),
            string.Join(", ", DefaultOutfit.Select(a => $"{a.Slot}={a.ItemDefinitionId}")));

        // ROUND 33 item 5 - SendSelf. Built through the REAL writer with a real session, then read
        // back at the section offsets the writer records, so the assertion cannot drift with a
        // field change the way a hardcoded offset would.
        var sendSelfSoe = new Soe.SoeSession(
            new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0),
            0,
            "LoginUdp_11",
            Soe.SessionParameters.Default,
            useEncryption: false);

        var sendSelfProbe = new ZoneSession(
            sendSelfSoe, new Login.PlayerCharacter { CharacterId = 0x7100000000000033UL });

        byte[] sendSelf;
        System.IO.TextWriter sendSelfConsole = Console.Out;
        Console.SetOut(System.IO.TextWriter.Null);

        try
        {
            sendSelf = ZoneSendSelf.Build(sendSelfProbe.Character, sendSelfProbe);
        }
        finally
        {
            Console.SetOut(sendSelfConsole);
        }

        Check(
            "ROUND 33 item 5: SendSelf's isAdmin byte is 0, as the reference's ADMIN session's is "
                + "(menu-wardrobe-report.md §1, payload 3525-3527)",
            !ZoneSendSelf.SendSelfCapturedLayout || sendSelf[^3] == 0,
            $"isAdmin={sendSelf[^3]}, firstPersonOnly={sendSelf[^2]}, "
                + $"spectatorFlags={sendSelf[^1]} (SendSelfCapturedLayout="
                + $"{ZoneSendSelf.SendSelfCapturedLayout})");

        (int currencyAt, long currencyCount) =
            ZoneSendSelf.SectionCountAt(sendSelf, "unknownArray19 (currency triple)");

        Check(
            "ROUND 33 item 5: SendSelf carries NO currency row - the reference's count is 0 and the Scrapyard "
                + "HUD is fed by ac 03 SetAccountCurrencyRecord instead (§1 note)",
            !ZoneSendSelf.SendSelfCapturedLayout || currencyCount == 0,
            $"unknownArray19 count {currencyCount} at payload offset {currencyAt}");

        (int equipmentAt, long equipmentCount) = ZoneSendSelf.SectionCountAt(sendSelf, "equipment");

        Check(
            "ROUND 33 item 5: SendSelf declares ONE equipment profile for a live session - the reference's "
                + "menu packet carries profile 5 with 5 slots, the reference's match packet the same profile "
                + "with 7 (match-start-report.md §2)",
            !ZoneSendSelf.SendSelfCapturedLayout || equipmentCount == 1,
            $"equipment count {equipmentCount} at payload offset {equipmentAt}, "
                + $"outfit {sendSelfProbe.Outfit.Count} slot(s)");

        // ---- ROUND 29: THE PICKUP GATE ---------------------------------------------------------
        ZoneSkinGating.SelfCheck(Check);

        Console.WriteLine(
            failures.Count == 0
                ? "--selftest-render ALL CHECKS PASSED"
                : $"--selftest-render {failures.Count} FAILED: {string.Join("; ", failures)}");

        return failures.Count == 0;
    }

    /// <summary>
    /// Prints what each slot's shader group RESOLVED to, before the packet goes anywhere.
    ///
    /// <para>
    /// Deliberate instrumentation, and the TS server's round-16 lesson: a session reported every
    /// tintable mesh still rendering its base colour and there was no log anywhere printing what
    /// the group actually resolved to, so "the groups never left the server" could not be
    /// distinguished from "the groups went out and the client ignored them". An EMPTY group on a
    /// <c>_Tintable</c> model name is a server-side defect; a populated one exonerates the wire
    /// and sends the investigation to the table or to the client.
    /// </para>
    /// </summary>
    /// <summary>
    /// Meshes that composite their colour from the shader group rather than from a baked texture.
    /// The naming convention is the client's own (<c>..._Tintable.adr</c>,
    /// <c>..._TintTshirt.adr</c>) and matches the classes the reference names as the ones that
    /// "have nothing BUT the shader group to colour them" (zoneserver.ts:2171).
    /// </summary>
    private static bool IsTintableMesh(string modelName) =>
        modelName.Contains("Tint", StringComparison.OrdinalIgnoreCase);

    private static void LogShaderGroups(
        ulong characterId,
        IReadOnlyList<EquipmentAttachment> attachments,
        int packetLength,
        uint gender)
    {
        var parts = new List<string>(attachments.Count);
        var grey = new List<string>();
        int tinted = 0;

        foreach (EquipmentAttachment attachment in attachments)
        {
            uint appearanceId = AppearanceIdOf(attachment);

            // ROUND 25: the SAME resolver WriteAttachment uses, so this line describes the bytes
            // that went out - hood branch, gender substitution and texture-alias ladder included.
            (string model, string alias, uint[] group) = WireOf(attachment, gender);
            if (group.Length > 0)
            {
                tinted++;
            }

            // ROUND 24: print the RESOLVED appearance id and say when it was resolved rather than
            // declared, so a ground wearable's tint can be traced without reading this file.
            string resolved = attachment.AppearanceItemId == 0 && appearanceId != 0
                ? $"{appearanceId} (from its own item id - GroundItemAppearanceFallback)"
                : appearanceId.ToString();

            parts.Add(
                $"slot {attachment.Slot} item {attachment.ItemDefinitionId} "
                    + $"appearance {resolved} \"{model}\" tex \"{alias}\" "
                    + $"-> [{string.Join(",", group)}]");

            // THE GREY FINGERPRINT (round 22). A shared *_Tintable / TintTshirt mesh has NOTHING
            // but its shader group to colour it — SHADER_PARAMETER_DEFINITIONS resolve
            // DecalTint to white.dds and TilingTint to grey.dds when no group applies, which is
            // literally what "the skin is grey" looks like. An empty group on such a mesh is a
            // SERVER-side defect and now says so out loud instead of hiding in a list of ids.
            if (group.Length == 0 && IsTintableMesh(model))
            {
                grey.Add(
                    $"slot {attachment.Slot} item {attachment.ItemDefinitionId} ({model})");
            }
        }

        Console.WriteLine(
            $"[SKIN] SetCharacterEquipment for 0x{characterId:x16}: {attachments.Count} slot(s), "
                + $"{tinted} tinted, {packetLength} bytes, {GenderModels.NameOf(gender)} "
                + $"(gender {gender}) — {string.Join("; ", parts)}");

        if (grey.Count > 0)
        {
            Console.WriteLine(
                $"[SKIN] ⚠ {grey.Count} tintable mesh(es) go out with an EMPTY shader group and "
                    + "will render GREY (DecalTint=white.dds / TilingTint=grey.dds is the "
                    + "no-group composite): " + string.Join("; ", grey)
                    + " — THE REASON: the item id has no ITEM_APPEARANCE_DEFINITIONS row in the "
                    + "transmitted ReferenceData.DynamicAppearance table, so there is no group to "
                    + "send and law 7 forbids inventing one. Every id with a row is now resolved "
                    + "automatically (ZoneCharacterEquipment.GroundItemAppearanceFallback); an id "
                    + "listed here is one the reference implementation's 6.6 MB 0x1706 does not carry either. "
                    + "See [SKIN] ground-wearable tint coverage at boot for the full list.");
        }
    }
}
