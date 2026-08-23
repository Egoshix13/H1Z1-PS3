using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <c>Items.RequestUseItem</c> (<c>0xad 0x2b</c>) — <b>every context-menu click in the game</b>,
/// and, since the 2017 client emits no <c>Container.MoveItem</c> of its own (see
/// <see cref="ZoneInventoryGate"/>), the ONLY channel through which a player can act on an item.
///
/// <para>
/// <b>The wire, and why the old parser could never have worked.</b> The 2016 protocol ended this
/// packet with a <c>subData</c> block whose shape depended on the use option. 1087 replaced it
/// with a TYPED PARAMETER BLOCK, and pointing the 2016 parser at it overran the buffer — the
/// 2026-08-14 session's three pickup attempts all died on <c>RangeError 75&gt;71</c>. The layout
/// below is from the client's own writer (<c>FUN_1405b43e0</c>,
/// <c>out/requestuseitem_0xad2b_writer_20260814.c</c>) and confirmed field-for-field against the
/// reference schema (<c>ClientProtocol_1087/items.ts:623-646</c>) and its parser:
/// </para>
/// <code>
///   ad 2b
///   u32  itemCount            how many the click means (1 unless a stack dialog said otherwise)
///   u32  unknownDword1
///   u32  itemUseOption        the menu row that was clicked
///   u64  characterId          the player
///   u64  targetCharacterId    where it is going  (0 for most)
///   u64  sourceCharacterId    where it is coming FROM — the ITEM OBJECT for a ground pickup
///   u64  itemGuid             the item
///   u8   noParams
///   if noParams == 0, five COUNTED lists, in this order:
///     intParamsA    u32 count, then {u32 paramId, u32 value}
///     intParamsB    u32 count, then {u32 paramId, u32 value}
///     qwordParams   u32 count, then {u32 paramId, u64 value}
///     vectorParams  u32 count, then {u32 paramId, 4 x f32}
///     stringParams  u32 count, then {u32 paramId, u32 length, chars}
/// </code>
/// <para>
/// <b><c>intParamsA</c> paramId 1 is the TILE'S COUNT AT CLICK TIME — and on a DROP that is the
/// quantity the player is dropping (ROUND 38, the user's "if I drag items out of my inventory
/// they should all go out, not 1 bullet at a time").</b> Rounds 25-37 read it as "not a count"
/// on the strength of three consecutive drops of one stack sending 8, 7, 6 while each drop
/// removed exactly one — but each removed exactly one BECAUSE this server fed <c>itemCount</c>
/// (a constant 1 in the client's writer, <c>out/requestuseitem_0xad2b_writer_20260814.c</c>:
/// "itemCount(=1 const)") into the count, so the client merely reported the stack this server
/// had left it with. The 2017 client has no drop-quantity dialog: a right-click → Drop on a
/// stack of 30 (click-5, 22:34:5x, server.log L9175: <c>option=4 count=1 … stack-at-click 30</c>)
/// and the reference session's drop of a stack of 19 (<c>refsessions/20260821-193623</c>,
/// <c>itemCount=1 intParamsA=[{1,19}]</c>) both mean "drop the stack". So for <c>DropItem</c>
/// the count is: <c>itemCount</c> when it is &gt; 1 (a quantity dialog spoke — none exists on
/// this client, but the field is honoured), else the paramId-1 value, else the whole carried
/// stack (the 47 B short form). See <see cref="DropWholeStackOnDrag"/>. For CONSUME / SALVAGE
/// the value is still only the stack size — the client eats one bandage per click — and those
/// handlers keep their one-per-click count.
/// </para>
///
/// <para>
/// <b>ROUND 26 — THE OPTION IDS ARE NOT THE REFERENCE'S ENUM.</b> Every round before this one
/// dispatched on <c>ItemUseOptions</c> from the reference server's <c>enums.ts</c>, which is the
/// <i>Just Survive</i> ruleset's list. The 2017 KOTK client decides the menu from its OWN three
/// datasheets, and they do not agree:
/// </para>
/// <list type="bullet">
///   <item><c>ItemIdUseOptionGroupId.txt</c> — item id → use-option GROUP id (2,130 rows).</item>
///   <item><c>ItemUseOptionGroups.txt</c> — group → the option ids in it, in display order.</item>
///   <item><c>ItemUseOptions.txt</c> — option id → <c>TYPE_NAME</c>, name, animation, busy time.</item>
/// </list>
/// <para>
/// Reading them (<c>out/data_2017/</c>, this client's own extracted data) says exactly what the
/// player can click, and it is <b>not</b> what this server was answering:
/// </para>
/// <code>
///   a BANDAGE (24)          -> 103 Consume, 4 Drop, 12 Remove, 59 Loot, 61 Move
///   a FIRST AID KIT (78)    ->  59, 52 Consume, 56 Consume, 61, 4, 12
///   the BR MED KIT (2424)   ->  99 Consume, 4, 12, 59, 61
///   a RIFLE (68, 1373, ...) ->   7 Unload, 4, 12, 59, 60 Equip, 88 Skin      (NO 61 Move)
///   a BACKPACK (1602, ...)  ->   6 SHRED, 4, 12, 59, 60, 61, 88
///   a HELMET / VEST (2170)  ->  63 Salvage, 4, 60, 59, 61, 12, 88
///   AMMO (1429, 2325, ...)  ->   4, 12, 59, 61, 87 Salvage
///   the FISTS (85)          ->  NO ROW AT ALL — the client offers no menu on them, ever
/// </code>
/// <para>
/// Round 25's server handled options 1, 2, 3, 4, 26, 52, 59, 60, 61 and refused 18/87. So
/// <b>clicking "Use" on a bandage sent option 103 and hit the "no handler" branch</b>; the med kit
/// sent 99; "Shred" sent 6, not 87; and the single most common option in the whole sheet —
/// <b>12 <c>RemoveItem</c>, offered on 1,284 of 2,130 items, more than DROP</b> — had never been
/// implemented by this server OR by the reference, whose enum has no 12 at all. That is the
/// user's "I'm unable to do things such as shred and easily move items", seen from the data.
/// </para>
/// <para>
/// This file now dispatches on the client sheet's <c>TYPE_NAME</c> rather than on a hand-kept list
/// of ids, so an id in a group we have not censused lands in the right handler by construction
/// instead of in the "no handler" branch.
/// </para>
/// </summary>
internal static class ZoneItemUse
{
    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): <c>0xad2b</c> is parsed and acted on. False: it is
    /// logged with its hex and ignored, which is the pre-round-21 server.
    /// </summary>
    internal static readonly bool Enabled = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 38 (default ON = retail KOTK and the user's ruling). THE "ONE BULLET
    /// AT A TIME" DROP.</b> True: <c>DropItem</c> (option 4, and 73/79) drops the quantity the
    /// client named — <c>itemCount</c> if it is above 1, else <c>intParamsA</c> paramId 1 (the
    /// tile's count, i.e. the WHOLE STACK on this dialog-less client), else everything carried
    /// under that guid. False: rounds 22-37, where the constant <c>itemCount = 1</c> was the
    /// count and every Drop on a stack shed exactly one round.
    ///
    /// <para>
    /// <b>Evidence.</b> click-5 (<c>out\wave20260822-r38\click-5</c>): the user right-clicked the
    /// 30-round 9mm stack (recording 22:34:53, frame <c>dragdrop-frames\inv_221.5.png</c> shows the
    /// menu with the cursor on Drop) → <c>ad2b option=4 count=1 … stack-at-click 30</c>
    /// (server.log L9175) → we answered <c>took 1 … x29 left</c> → "You dropped 1 9mm Round"
    /// (frame 22:35:01). The client's writer hard-codes <c>itemCount = 1</c>
    /// (<c>out/requestuseitem_0xad2b_writer_20260814.c</c>), so <c>itemCount</c> can never carry
    /// a stack, and the only per-click quantity on the wire is paramId 1. The TS reference
    /// (<c>zonepackethandlers.ts:2854-2861</c>) has the same bug and the same "8, 7, 6"
    /// misreading; the reference implementation's capture only ever drops single items (count 1 on every
    /// <c>ad2b</c> option 4), so it can neither confirm nor refute. Drag-out-to-world never
    /// reached either server: the client refused it locally (<c>DropManager
    /// itemDroppedSingleItemRow wasValidDrop: false</c> + <c>ErrorCannotChangeItemOwnerInventory</c>
    /// in its console, frame 22:35:12) — the only drop path this client sends is option 4.
    /// </para>
    /// </summary>
    internal static readonly bool DropWholeStackOnDrag = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH.</b> True (default): <c>SalvageItem</c> option <b>6</b> — the client's
    /// "Shred", offered on 504 items — consumes one and grants <b>Cloth (item 23)</b>, which is
    /// what the reference's <c>shredItemPass</c> (<c>zoneserver.ts:10713-10724</c>) produces:
    /// <c>removeInventoryItem</c> then <c>lootItem(generateItem(Items.CLOTH, count))</c>.
    /// False: round 25's silent refusal.
    ///
    /// <para>
    /// <b>The count is 1, and that is the reference's own arithmetic on THIS client's data.</b>
    /// <c>shredItem</c> switches on <c>ITEM_TYPE</c>: 36/39 → 1, 34 → 4, anything else → the chat
    /// line <c>"[ERROR] Unknown salvage item or count."</c> while the initial <c>count = 1</c>
    /// stands (the default branch has no <c>return</c>). Censused over the 504 shreddable rows of
    /// the 2017 <c>ClientItemDefinitions.txt</c>: <b>371 are ITEM_TYPE 43, 131 are 36, one is 39,
    /// one is 1 — and ITEM_TYPE 34 does not exist anywhere in the sheet.</b> So on KOTK data the
    /// answer is always one Cloth. We produce the item and say what happened instead of printing
    /// retail's error line, because the item is gone either way and a toast that names the result
    /// is the difference between "shred works" and "shred ate my bag".
    /// </para>
    /// </summary>
    internal static readonly bool ShredProducesCloth = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH — a deliberate step BEYOND the reference.</b> True (default):
    /// <c>SalvageItem</c> option <b>87</b> on the eight ammunition definitions runs the
    /// reference's <c>salvageItemPass</c> recipe (<c>zoneserver.ts:10727-10739</c>) —
    /// <c>ALLOY_LEAD</c> (3779) × <i>n</i>, <c>SHARD_BRASS</c> (3780) × 1,
    /// <c>GUNPOWDER_REFINED</c> (3805) × 1, plus <c>SHARD_PLASTIC</c> (3775) × 1 for 12-gauge;
    /// <i>n</i> is 2 for 12GA/762/308/44 and 1 for the rest. All four output definitions EXIST as
    /// rows in this client's own item sheet (checked: 3775, 3779, 3780 and 3805 are all present).
    ///
    /// <para>
    /// The reference itself answers this option with <c>if (server.isBattleRoyale()) return;</c>
    /// — on a KOTK ruleset it does nothing at all, silently, which is precisely the experience
    /// being complained about. The client offers the option on exactly the eight ammunition ids
    /// this server hands out; refusing it without a word is worse than honouring it. False:
    /// refuse, but say so out loud, which is still better than round 25.
    /// </para>
    /// </summary>
    internal static readonly bool SalvageAmmoEnabled = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH.</b> True (default): <c>SalvageItem</c> options that are neither 6 nor
    /// an ammunition 87 — chiefly <b>63</b>, the option the client offers on every helmet and vest
    /// (group 56) — are treated as a shred: consume one, grant one Cloth, name it in the toast.
    /// The reference has no case for 63 at all, so there is no sourced recipe; this is a STATED
    /// EXTENSION, taken because 63's <c>TYPE_NAME</c> is <c>SalvageItem</c> and the only
    /// item-destroying pass the reference owns is <c>shredItemPass</c>. False: refuse with the
    /// reason, out loud.
    /// </summary>
    internal static readonly bool SalvageArmourAsShred = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's behaviour).</b> True: a shred runs the
    /// reference implementation chain, on the reference's clock. False: round 26-32's instant shred with its reward toast and
    /// chat line.
    ///
    /// <para>
    /// <b>The clock is the finding.</b> the reference's two shreds
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>) are
    /// <c>ad2b</c> option <b>6</b> at +29,187 ms answered at +30,219 (L6955-6958) and
    /// <c>ad2b</c> option 6 at +31,216 answered at +32,247 (L7437-7444) — <b>1,032 and 1,031
    /// ms</b>. Row 6 of this file's own transcription of the client's <c>ItemUseOptions.txt</c>
    /// is <c>(6, "SalvageItem", 1265, 10, 1000)</c>: <c>BUSY_MSEC = 1000</c>. The server waits out
    /// the client's own bar and sends NOTHING in between — between L6679 and L6955 there is not
    /// one item packet.
    /// </para>
    /// <para>
    /// ⚠️ The timeline file <c>timeline_1119_53544.md</c> reads these as "option 1536". That is a
    /// mis-aligned u32 scan of the same bytes (it starts one byte into the packet, so <c>2b 01 00
    /// 00</c> reads as 299 and the option field lands two bytes late); the hex is
    /// <c>ad2b 01000000 00000000 <b>06000000</b> …</c> and the option is <b>6</b>. The brief's
    /// "option 1536" is that artefact.
    /// </para>
    /// <para>
    /// <b>The chain.</b> <c>11 04 ItemDelete(source)</c> → <c>87 04 SetLoadoutSlots</c> →
    /// <c>a1 05 SetActivatableAbilityManager</c> → <c>11 02 ItemAdd</c> (scrap definition
    /// <b>23</b>, into the backpack container, count 1) the FIRST time and <c>11 03 ItemUpdate</c>
    /// (count 2) the second → <c>95 03 UnsetCharacterEquipmentSlot</c> →
    /// <c>09 1d PlayDialogEffect(self, 0)</c> → <c>c9 06</c> → <c>d0 03</c>. No
    /// <c>Reward.AddNonRewardItem</c> and no chat line: he sends neither.
    /// </para>
    /// </summary>
    internal static readonly bool CapturedShredChain = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 34 (default ON). THE "SHRED DOES NOTHING" FIX.</b>
    ///
    /// <para>
    /// True: a shred is <b>validated before</b> the client's own 1,000 ms salvage bar is waited
    /// out, and a worn item that IS shredded takes its attachment off every other player's screen
    /// too. False: rounds 33's behaviour — arm the timer unconditionally, discover a second later
    /// that the item could never be shredded, and leave the viewers dressing the wearer in
    /// something that no longer exists.
    /// </para>
    /// <para>
    /// <b>Why it matters, and why the click test could not show it.</b> With
    /// <see cref="CapturedShredChain"/> on, <c>Shred</c> deliberately puts <b>nothing</b> on the
    /// wire for <c>BUSY_MSEC</c> — 1,000 ms for option 6, and <b>3,000 ms</b> for option 63, the
    /// row every helmet and vest in this client's sheet carries. If the item then turns out to be
    /// un-removable (a <c>Projected</c> wardrobe cosmetic, the fists, or the carrying container
    /// itself — the three cases <c>ZoneInventory.TryRemove</c> refuses), the player has watched a
    /// three-second bar run to completion and gets a refusal after it. From the chair that is
    /// indistinguishable from a dead menu, and "shred does nothing" is exactly what was reported.
    /// The 18:55 session cannot prove or disprove it because the client never sent a single
    /// <c>ad2b</c> with a SalvageItem option — its two <c>ad2b</c> were option 4 (drop) and
    /// option 52 (first aid kit) — so this is a defect found by reading, stated as such.
    /// </para>
    /// <para>
    /// <b>ROUND 35 CORRECTION — the paragraph that used to stand here was wrong.</b> It said
    /// shredding the clothes the player wears "is impossible on this client and no server change
    /// reaches it", because 2552 / 2802 / 2284 / 2253 have "no row at all" in
    /// <c>ItemIdUseOptionGroupId.txt</c>. They all have rows. The claim came from
    /// <see cref="ItemUseOptionGroup"/>, a 44-row SUBSET of that sheet whose misses were reported
    /// as "no group"; the sheet itself gives 2552 / 2802 / 2284 group <b>4</b> (option 6
    /// SalvageItem first, option 4 DropItem second) and 2253 group <b>63</b> (drop, no shred). The
    /// complete sheet now ships in <see cref="ClientUseOptionSheet"/> and
    /// <see cref="MenuFor"/> reads it. the reference implementation's capture settles it from the other end: he
    /// dropped item 2109 (trousers) and shredded 2324 (gloves) and 2323 (face wrap), all three
    /// worn cosmetics — see <see cref="ClothesDropShred"/> for the packet lines.
    /// </para>
    /// </summary>
    internal static readonly bool ReferenceShred = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 37 (default ON). THE "SHRED NEEDS A CENTRE-SCREEN TIMER" FIX.</b>
    ///
    /// <para>
    /// The user's 21:39 click-test: "Shredding worked but it needs to show a timer in the middle
    /// of my screen, similar to bandage and first aid kit." Rounds 33-36 assumed the client draws
    /// its own salvage bar from the sheet's <c>BUSY_MSEC</c> and so
    /// <see cref="CapturedShredChain"/> put <b>nothing</b> on the wire for the busy window. That
    /// assumption was wrong: the bar is server-drawn. the reference implementation's capture proves it — the reference's shred
    /// (<c>packets_1119_53544.log</c> +29,187 request) answers at +29,226 with a
    /// <c>CharacterState.InteractionStart</c> (<c>d0 02</c>, 70 B) carrying
    /// <c>timeData.duration = 0x3e8 = 1000</c>, <c>stringId = 0x2f61 (the item's NAME_ID)</c> and
    /// <c>animationId = 0x0a</c> — byte-for-byte the same shape the reference's bandage sends at +32,643
    /// (<c>duration 0x7d0 = 2000</c>). That single <c>d0 02</c> with a real duration is what the
    /// client turns into the cast bar; the reference reaches it through
    /// <c>utilizeHudTimer -> startInteractionTimer -> "CharacterState.InteractionStart"</c>
    /// (<c>zoneserver.ts:8296</c>), the identical path our own bandage uses
    /// (<see cref="ZoneMedical.BeginCast"/>).
    /// </para>
    /// <para>
    /// True (default): the moment a shred's timer is armed, the server sends that
    /// <c>InteractionStart</c> with <c>duration = BUSY_MSEC</c>, the item's own <c>NAME_ID</c> and
    /// the option's animation — so the bar runs for 1,000 ms (option 6) or 3,000 ms (option 63),
    /// then <see cref="CompleteShred"/> runs the chain and closes it with the existing
    /// <c>d0 03 InteractionStop</c>. False: rounds 33-36 — silence for the busy window, no bar.
    /// </para>
    /// </summary>
    internal static readonly bool ShredShowsCastBar = true;

    /// <summary>
    /// <b>ROUND 35 SWITCH (r35-clothes) — "I cannot drop clothes or shred clothes".</b>
    /// True (default): a WORN wardrobe cosmetic is a real item — it can be dropped (option 4),
    /// shredded (option 6) and removed to the bag (option 12), exactly as it can on the reference implementation's
    /// server. False: rounds 22-34's behaviour, where every <c>Projected</c> loadout row was
    /// refused by <c>ZoneInventory.TryRemove</c> and by <c>ZoneInventoryActions.TryUnequip</c>.
    ///
    /// <para>
    /// <b>the reference implementation's capture, which outranks every reading of the client.</b> All line numbers
    /// are <c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c>:
    /// </para>
    /// <code>
    ///   L5270 +23,937  c2s ad2b option 4 (DropItem)   item guid 0x30000000000003b4
    ///   L5280-L5290    s2c 11 04 -> 87 04 -> a1 05 -> 95 03 slot 4 -> c9 02 -> d7 -> 0f 4a
    ///   L6679 +29,187  c2s ad2b option 6 (SalvageItem) item guid 0x30000000000003b5
    ///   L6955 +30,219  s2c 11 04 -> 87 04 -> a1 05 -> 11 02 def 23 (Cloth) -> 95 03 slot 2 -> 09 1d
    ///   L7216 +31,216  c2s ad2b option 6              item guid 0x30000000000003b7
    ///   L7437 +32,247  s2c the same chain, 11 03 ItemUpdate Cloth count 2
    /// </code>
    /// <para>
    /// <b>What those three items were.</b> Their <c>11 02 ItemAdd</c> rows are in the same file —
    /// L105 (guid <c>…03b4</c>, definition <b>2109</b>), L109 (<c>…03b5</c>, <b>2324</b>) and
    /// L119 (<c>…03b7</c>, <b>2323</b>). This client's own <c>ClientItemDefinitions.txt</c>
    /// (<c>RuntimeData7\dataSources</c>) makes them <c>NAME_ID 1037</c> ITEM_CLASS
    /// <b>25003</b> — trousers, the same class as the warmups this server seeds — ITEM_CLASS
    /// <b>25008</b> (hands: gloves, which is why the reference's <c>95 03</c> unset equipment slot 2) and
    /// ITEM_CLASS <b>25040</b> (face). <b>All three are worn wardrobe cosmetics, not loot.</b>
    /// He dropped the reference's trousers and shredded the reference's gloves and the reference's face wrap.
    /// </para>
    /// <para>
    /// <b>And the client agrees.</b> <c>ItemIdUseOptionGroupId.txt</c> gives 2109 / 2323 / 2324 —
    /// and 2552 / 2802 / 2284 / 3895 / 3875 / 2445 / 2261 / 1529 — group <b>4</b>, whose rows are
    /// <c>6 SalvageItem, 4 DropItem, 12 RemoveItem, 59 LootItem, 60 EquipItem, 61 MoveItem,
    /// 88 SkinItem</c>; 2253 / 2247 get group <b>63</b> (drop and remove, no shred) and the hoodie
    /// 2889 group <b>65</b> (group 4 plus HoodieUp/HoodieDown). See
    /// <see cref="ClientUseOptionSheet"/> and <see cref="FullUseOptionSheet"/>.
    /// </para>
    /// <para>
    /// <b>What is still refused, and correctly.</b> The FISTS (85) and the carrying container
    /// (3156) are the only two things a KOTK player wears that have no row in the sheet at all,
    /// so the client draws no menu on them and this server never has to answer for them. The
    /// refusals for both are kept, with their words unchanged, for the day something else routes
    /// a request at them.
    /// </para>
    /// </summary>
    internal const bool ClothesDropShred = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH — option 12, the most common row in the whole sheet.</b> True (default):
    /// <c>RemoveItem</c> takes the item OUT of wherever it is and puts it in the carrying bag —
    /// an equipped gun leaves its loadout slot and lands in the grid; an item already in the bag
    /// gets a container repaint so the tile settles where the server says it is.
    ///
    /// <para>
    /// <b>There is no oracle for what "Remove" does, and this is the honest reading.</b> The
    /// reference server has no <c>12</c> in <c>ItemUseOptions</c>, so it has never answered this
    /// click either. What the client's own sheet gives us is the shape of the family: the battery
    /// series is <c>73 DropItem / 74 RemoveItem / 75 LootItem / 76 MoveItem</c> and the generic
    /// series is <c>4 DropItem / 12 RemoveItem / 59 LootItem / 61 MoveItem</c> — the same four
    /// verbs, so 12 is to 4/59/61 what 74 is to 73/75/76. Drop puts it on the floor and Loot
    /// brings it in from elsewhere, which leaves Remove as "take it off / take it out", toward the
    /// player's own bag. It NEVER destroys anything, which is the one reading that could not be
    /// undone if it turned out to be wrong.
    /// </para>
    /// </summary>
    internal static readonly bool RemoveItemToBag = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH — option 61.</b> True (default): <c>MoveItem</c> with no second
    /// container is RECIPROCAL — an item in a loadout slot moves to the bag, and a bag item that
    /// can be equipped moves to its loadout slot. That makes the context menu a complete
    /// substitute for the drag this client will not send. False: round 25's behaviour, which was
    /// unequip-only and therefore did nothing at all for the bag half.
    ///
    /// <para>
    /// The reference's MOVE moves between the player's container and a MOUNTED one and refuses
    /// outright when there is no mounted container ("Invalid target character 1!"). This server
    /// has one container in the normal case, so a literal port would refuse every click. Stated
    /// deviation.
    /// </para>
    /// </summary>
    internal static readonly bool MoveIsReciprocal = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH — option 7, offered on every rifle, shotgun and pistol (85 items).</b>
    /// True (default): <c>UnloadWeapon</c> empties the gun's magazine into the bag as real
    /// ammunition items, the way the reference's <c>item.weapon.unload()</c> does. False: refuse
    /// with the reason. The magazine read and written here is <see cref="ZoneCombat"/>'s per-guid
    /// runtime — the same number <c>ZoneInventory.WriteWeaponDataTail</c> reports — so the tile
    /// and the HUD cannot disagree after an unload.
    /// </summary>
    internal static readonly bool UnloadWeaponEnabled = true;

    /// <summary>
    /// <b>ROUND 26 SWITCH.</b> True (default): an option this server cannot serve answers with a
    /// visible line (<see cref="ZoneAdmin.Say"/> — a TextAlert AND a chat line) as well as a log
    /// line. False: log only, which is round 25 and is indistinguishable from a broken server.
    /// </summary>
    internal static readonly bool AnswerRefusalsOnScreen = true;

    /// <summary>The sub-opcode. <c>0xad</c> is a u8-sub family, so the header is two bytes.</summary>
    public const byte RequestUseItemSub = 0x2b;

    // ---- the client's own use-option table ------------------------------------------------------

    /// <summary>
    /// One row of the client's <c>ItemUseOptions.txt</c>. <see cref="TypeName"/> is the column the
    /// client's own factory registry keys on (<c>ItemUseOptionLoadFunc::AddDefinition</c>,
    /// <c>out/useoption_adddefinition_factory_20260815.c</c> — it hashes <c>TYPE_NAME</c> to find
    /// the handler class), and it is what this file dispatches on.
    /// </summary>
    /// <param name="Id"><c>ITEM_USE_OPTION_ID</c>.</param>
    /// <param name="TypeName"><c>TYPE_NAME</c> — the nine ItemActions verbs plus the account ones.</param>
    /// <param name="NameId"><c>NAME_ID</c> — the menu label's string id.</param>
    /// <param name="AnimationId"><c>INTERACTION_ANIMATION_ID</c> — what
    /// <c>CharacterState.InteractionStart</c> should carry for this action.</param>
    /// <param name="BusyMs"><c>BUSY_MSEC</c> — how long the client's own use bar runs.</param>
    internal readonly record struct ClientUseOption(
        uint Id, string TypeName, uint NameId, uint AnimationId, uint BusyMs);

    /// <summary>
    /// <b>All 78 rows of this client's <c>ItemUseOptions.txt</c>, verbatim.</b> Transcribed rather
    /// than loaded because the three use-option sheets are NOT in the reference server's data tree
    /// (<c>upstream/data\2017\dataSources\</c> ships four files and
    /// none of them is this one) — they come from the client's own extracted data at
    /// <c>research/data_2017\</c>, which is not a deploy input. 78 rows × 5 numbers is a
    /// cheaper dependency than a new runtime data path.
    /// </summary>
    private static readonly ClientUseOption[] ClientUseOptions =
    [
        new(1, "ConsumeItem", 1260, 13, 0),
        new(2, "ConsumeItem", 1261, 14, 0),
        new(3, "ConsumeItem", 1262, 2, 0),
        new(4, "DropItem", 1263, 11, 0),
        new(5, "PlaceItem", 1264, 11, 0),
        new(6, "SalvageItem", 1265, 10, 1000),
        new(7, "UnloadWeapon", 1266, 0, 0),
        new(8, "PlaceItem", 1530, 0, 0),
        new(9, "ConsumeItem", 1268, 0, 0),
        new(10, "ConsumeItem", 1269, 0, 0),
        new(11, "ConsumeItem", 1270, 0, 0),
        new(12, "RemoveItem", 683, 0, 0),
        new(13, "PlaceItem", 1330, 0, 0),
        new(14, "PlaceItem", 1270, 0, 0),
        new(15, "SalvageItem", 1355, 6, 0),
        new(16, "RepairItem", 1360, 6, 0),
        new(17, "ConsumeItem", 1458, 2, 1000),
        new(18, "SalvageItem", 8978, 2, 0),
        new(19, "UseItem", 9023, 0, 0),
        new(20, "GiveItem", 9103, 0, 0),
        new(24, "UseAccountRecipeItem", 9296, 0, 0),
        new(25, "UseAccountDeliveryTriggerItem", 9274, 0, 0),
        new(26, "UseAccountGiveRewardSetItem", 9530, 0, 0),
        new(31, "SalvageItem", 9844, 6, 0),
        new(32, "GiveItem", 9865, 0, 0),
        new(33, "UseAccountGiveRewardSetItem", 9894, 0, 0),
        new(34, "ShowEmoteUI", 11066, 0, 0),
        new(35, "SalvageItem", 1355, 6, 0),
        new(36, "UseItemOnCharacter", 11148, 0, 0),
        new(41, "UseItemOnCharacter", 1270, 0, 0),
        new(43, "UseItemOnCharacter", 11131, 0, 0),
        new(44, "UseItemOnCharacter", 11148, 0, 0),
        new(46, "UseAccountGiveRewardSetItem", 12150, 0, 0),
        new(47, "ConsumeItem", 1262, 3, 0),
        new(51, "UnloadWeapon", 12290, 0, 0),
        new(52, "ConsumeItem", 1262, 3, 0),
        new(53, "ConsumeItem", 1262, 0, 0),
        new(55, "ShowGrinderUI", 12417, 0, 0),
        new(56, "ConsumeItem", 12424, 0, 0),
        new(57, "UseDeliveryTriggerItem", 9274, 2, 0),
        new(58, "UseDeliveryTriggerItem", 9274, 2, 0),
        new(59, "LootItem", 1327, 9, 0),
        new(60, "EquipItem", 13637, 0, 0),
        new(61, "MoveItem", 13639, 0, 0),
        new(62, "StartVehicle", 14166, 2, 7000),
        new(63, "SalvageItem", 15152, 10, 3000),
        new(66, "LootItem", 1327, 9, 0),
        new(67, "MoveItem", 13639, 0, 0),
        new(68, "LootItem", 14294, 9, 30000),
        new(69, "MoveItem", 14293, 0, 30000),
        new(70, "StartVehicle", 14166, 2, 7000),
        new(71, "StartVehicle", 14166, 2, 7000),
        new(72, "StartVehicle", 14166, 2, 7000),
        new(73, "DropItem", 1263, 11, 0),
        new(74, "RemoveItem", 683, 0, 0),
        new(75, "LootItem", 1327, 9, 0),
        new(76, "MoveItem", 13639, 0, 0),
        new(77, "LootItem", 14294, 9, 20000),
        new(78, "MoveItem", 14293, 0, 20000),
        new(79, "DropItem", 1263, 11, 0),
        new(80, "RemoveItem", 683, 0, 0),
        new(81, "LootItem", 1327, 9, 0),
        new(82, "MoveItem", 13639, 0, 0),
        new(83, "LootItem", 14294, 9, 25000),
        new(84, "MoveItem", 14293, 0, 25000),
        new(85, "OpenCrate", 9246, 0, 0),
        new(87, "SalvageItem", 15152, 10, 0),
        new(88, "SkinItem", 11903, 0, 0),
        new(94, "DragAndDropItem", 0, 0, 0),
        new(95, "ConsumeItem", 1262, 18, 3000),
        new(96, "HoodieUp", 15828, 0, 0),
        new(97, "HoodieDown", 15829, 0, 0),
        new(98, "ScrapAccountItem", 15147, 10, 0),
        new(99, "ConsumeItem", 1262, 18, 5000),
        new(100, "DragAndDropItem", 0, 0, 0),
        new(101, "DragAndDropItem", 0, 0, 0),
        new(102, "DragAndDropItem", 0, 0, 0),
        new(103, "ConsumeItem", 1262, 18, 1000),
    ];

    private static readonly Dictionary<uint, ClientUseOption> OptionById =
        ClientUseOptions.ToDictionary(o => o.Id);

    /// <summary>
    /// <c>ItemIdUseOptionGroupId.txt</c>, restricted to the definitions this server can actually
    /// hand a player: the KOTK loot roster (<c>Data/kotk/kotk2017-loot.json</c>), the starter
    /// loadout, the consumables and the two shred outputs. The full sheet is 2,130 rows and none
    /// of the others can reach a session.
    /// </summary>
    private static readonly Dictionary<uint, uint> ItemUseOptionGroup = new()
    {
        [1] = 4,      // EquippableContainer (Belt Pouch), ITEM_TYPE 43
        [2] = 3,      // Weapon
        [10] = 3,     // Weapon (AR-15)
        [14] = 52,    // Weapon
        [23] = 8,     // Cloth — the shred output
        [24] = 45,    // Bandage
        [41] = 8,     // Generic
        [65] = 52,    // Weapon
        [68] = 3,     // Weapon (the starter rifle)
        [78] = 44,    // First Aid Kit
        [112] = 8,    // Ammo
        [1355] = 4,   // EquippableContainer (the login-outfit backpack MODEL)
        [1373] = 3,   // Weapon (.308)
        [1374] = 3,   // Weapon (shotgun)
        [1428] = 62,  // AMMO_45
        [1429] = 62,  // AMMO_223
        [1469] = 62,  // AMMO_308
        [1511] = 62,  // AMMO_12GA
        [1602] = 4,   // EquippableContainer
        [1718] = 3,   // Weapon
        [1719] = 62,  // AMMO_44
        [1751] = 44,  // Gauze
        [1991] = 3,   // Weapon
        [1992] = 62,  // AMMO_380
        [1997] = 3,   // Weapon
        [1998] = 62,  // AMMO_9MM
        [2121] = 4,   // EquippableContainer
        [2124] = 4,   // EquippableContainer
        [2169] = 56,  // InfantryEquipment (armour)
        [2170] = 56,  // InfantryEquipment
        [2171] = 56,  // InfantryEquipment
        [2172] = 56,  // InfantryEquipment
        [2214] = 44,  // Dressed Bandage
        [2229] = 3,   // Weapon (AK-47)
        [2235] = 52,  // Weapon
        [2236] = 52,  // Weapon
        [2237] = 52,  // Weapon
        [2246] = 3,   // Weapon
        [2271] = 63,  // InfantryEquipment
        [2290] = 56,  // InfantryEquipment
        [2325] = 62,  // AMMO_762
        [2424] = 66,  // BR Med Kit
        [2751] = 3,   // Weapon
        [2827] = 56,  // helmet
    };

    /// <summary>
    /// <c>ItemUseOptionGroups.txt</c> for the ten groups the roster above uses, in the sheet's own
    /// <c>DISPLAY_INDEX</c> order — which is the order the rows appear in the context menu.
    /// </summary>
    private static readonly Dictionary<uint, uint[]> UseOptionGroups = new()
    {
        [3] = [7, 4, 12, 59, 60, 88],           // weapons
        [4] = [6, 4, 12, 59, 60, 61, 88],       // equippable containers — the SHRED group
        [8] = [4, 12, 59, 61],                  // plain stackables
        [44] = [59, 52, 56, 61, 4, 12],         // med kit / gauze / dressed bandage
        [45] = [103, 4, 12, 59, 61],            // bandage
        [52] = [61, 59, 60, 4, 12],             // the other weapon group
        [56] = [63, 4, 60, 59, 61, 12, 88],     // helmets and vests
        [62] = [4, 12, 59, 61, 87],             // ammunition — the SALVAGE group
        [63] = [4, 12, 59, 61, 60, 88],         // one more armour group
        [66] = [99, 4, 12, 59, 61],             // BR med kit
    };

    /// <summary>
    /// The options the 1087 client will offer on this definition, in menu order — or an empty
    /// array when the sheet gives the item no group at all, which is a real and important case:
    /// the FISTS (85) and the kevlar vest (2604) have no row in
    /// <c>ItemIdUseOptionGroupId.txt</c>, so right-clicking them produces no menu on ANY server.
    /// </summary>
    public static uint[] MenuFor(uint itemDefinitionId)
    {
#pragma warning disable CS0162 // const off-switch
        if (FullUseOptionSheet)
        {
            return ClientUseOptionSheet.MenuFor(itemDefinitionId);
        }

        return ItemUseOptionGroup.TryGetValue(itemDefinitionId, out uint group)
            && UseOptionGroups.TryGetValue(group, out uint[]? options)
                ? options
                : [];
#pragma warning restore CS0162
    }

    /// <summary>
    /// <b>ROUND 35 SWITCH (r35-clothes).</b> True (default): <see cref="MenuFor"/> answers from
    /// <see cref="ClientUseOptionSheet"/> — the client's <c>ItemIdUseOptionGroupId.txt</c> and
    /// <c>ItemUseOptionGroups.txt</c> transcribed WHOLE (2,130 rows / 55 groups). False: the
    /// 44-row hand-picked subset below, which is what rounds 26-34 used.
    ///
    /// <para>
    /// The subset is not wrong, it is short: all 44 of its rows and all ten of its groups agree
    /// with the sheet byte for byte (asserted at boot by <c>ZoneItemsSelfTest</c>). But a MISS in
    /// a lookup table reads exactly like a "no such row" answer from the sheet, and that is how
    /// round 34 came to write "the worn KOTK cosmetics have NO row in this client's
    /// ItemIdUseOptionGroupId.txt" into the handoff. They have rows; we had not transcribed them.
    /// </para>
    /// </summary>
    internal const bool FullUseOptionSheet = true;

    /// <summary>
    /// The hand-picked 44-row subset rounds 26-34 shipped, resolved through its own ten groups —
    /// so <c>ZoneR35ClothesSelfTest</c> can prove it agrees with the full sheet everywhere it has
    /// a row. It is kept, and kept checked, because it is the OFF row of
    /// <see cref="FullUseOptionSheet"/>.
    /// </summary>
    public static IEnumerable<(uint Definition, uint[] Menu)> SubsetMenus()
    {
        foreach ((uint definition, uint group) in ItemUseOptionGroup)
        {
            yield return (
                definition,
                UseOptionGroups.TryGetValue(group, out uint[]? options) ? options : []);
        }
    }

    /// <summary>Whether the client can offer this option on this definition. Used to log a click
    /// the sheet says should have been impossible rather than to refuse it — the sheet censused
    /// here covers the roster, not the world.</summary>
    public static bool MenuOffers(uint itemDefinitionId, uint option) =>
        Array.IndexOf(MenuFor(itemDefinitionId), option) >= 0;

    private static ClientUseOption Option(uint id) =>
        OptionById.TryGetValue(id, out ClientUseOption row)
            ? row
            : new ClientUseOption(id, "UNKNOWN", 0, 0, 0);

    private static string UseOptionName(uint option)
    {
        ClientUseOption row = Option(option);

        // The verb the player sees is the TYPE_NAME; the id disambiguates the several rows that
        // share one. Both go in the log line because a report that says "Consume" cannot be
        // matched back to a sheet row and a report that says "103" cannot be read.
        return row.TypeName == "UNKNOWN" ? "UNKNOWN" : $"{row.TypeName}";
    }

    /// <summary>2 header + 4 + 4 + 4 + 8 + 8 + 8 + 8 = the fixed part, before <c>noParams</c>.</summary>
    private const int FixedBytes = 46;

    // ---- dispatch --------------------------------------------------------------------------------

    /// <summary>
    /// <b>ROUND 27 — the Q / E keypress.</b> The two quick-use slots are input ACTIONS
    /// (<c>ConsumeItem1</c> = Q, <c>ConsumeItem2</c> = E in
    /// <c>InputProfile_Default.xml:512-517</c>), not hotbar draws, so "select slot 41" means
    /// "use what is in slot 41". Which option that is comes from the client's own sheet, never
    /// from a constant: a bandage's only Use is <b>103</b>, the BR med kit's is <b>99</b>, the
    /// first aid kit offers <b>52</b> and <b>56</b>. Picking the first
    /// <c>ConsumeItem</c>/<c>UseItem</c> row of that item's own menu is what the client would have
    /// sent had the player right-clicked the tile instead.
    /// </summary>
    public static List<byte[]> UseQuickSlotItem(ZoneSession session, InventoryItem item)
    {
        foreach (uint option in MenuFor(item.ItemDefinitionId))
        {
            ClientUseOption row = Option(option);

            if (row.TypeName is not ("ConsumeItem" or "UseItem"))
            {
                continue;
            }

            Console.WriteLine(
                $"[QUICK] {session.Remote}    quick-use key on item {item.ItemDefinitionId} "
                    + $"x{item.Count} -> the client's own option {option} ({row.TypeName}, "
                    + $"animation {row.AnimationId}, bar {row.BusyMs} ms)");

            return Consume(session, item.Guid, row);
        }

        return Refuse(
            session,
            $"Item {item.ItemDefinitionId} has no Use option in the client's own sheet — the "
                + "quick-use key cannot do anything with it.",
            0,
            item.Guid);
    }

    public static List<byte[]> Handle(ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (!Enabled)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    RequestUseItem ignored — ZoneItemUse.Enabled is false "
                    + $"({inner.Length} bytes)");
            return [];
        }

        if (inner.Length < FixedBytes)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    ⚠️ RequestUseItem is {inner.Length} bytes, needs at "
                    + $"least {FixedBytes} — hex {Hex(inner)}");
            return [];
        }

        uint itemCount = BitConverter.ToUInt32(inner[2..6]);
        uint useOption = BitConverter.ToUInt32(inner[10..14]);
        ulong targetCharacterId = BitConverter.ToUInt64(inner[22..30]);
        ulong sourceCharacterId = BitConverter.ToUInt64(inner[30..38]);
        ulong itemGuid = BitConverter.ToUInt64(inner[38..46]);

        // The reference's own count resolution (zonepackethandlers.ts:2854-2861): itemCount or 1.
        // That is right for CONSUME / SALVAGE / UNLOAD, which act on one per click. It is WRONG
        // for DROP — see DropWholeStackOnDrag and ResolveDropCount below.
        int count = itemCount > 0 ? (int)itemCount : 1;

        bool gotStack = TryReadStackSize(inner, out uint stackSize);
        string stackNote = gotStack ? $", stack-at-click {stackSize}" : string.Empty;

        ClientUseOption row = Option(useOption);
        InventoryItem? carried = ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == itemGuid);

        int dropCount = row.TypeName == "DropItem"
            ? ResolveDropCount(itemCount, gotStack, stackSize, carried?.Count ?? 0)
            : count;
        string dropNote = row.TypeName == "DropItem" && carried is not null
            ? $" drop={dropCount} of {carried.Count}"
                + (DropWholeStackOnDrag ? string.Empty : " (DropWholeStackOnDrag is OFF)")
            : string.Empty;

        Console.WriteLine(
            $"[INV] {session.Remote}    RequestUseItem option={useOption} "
                + $"({row.TypeName}) count={count} "
                + $"item=0x{itemGuid:x16}"
                + (carried is null ? string.Empty : $" def={carried.ItemDefinitionId}")
                + $" source=0x{sourceCharacterId:x16} "
                + $"target=0x{targetCharacterId:x16}{stackNote}{dropNote} ({inner.Length} B)"
                + (carried is not null && MenuFor(carried.ItemDefinitionId).Length > 0
                    ? $"  [the client's sheet offers {string.Join("/", MenuFor(carried.ItemDefinitionId))} "
                        + $"on def {carried.ItemDefinitionId}"
                        + (MenuOffers(carried.ItemDefinitionId, useOption)
                            ? "]"
                            : $" — {useOption} is NOT one of them, which is worth reading twice]")
                    : string.Empty));

        // Dispatch on the client's own TYPE_NAME. Every id in the sheet maps to one of these
        // nineteen strings, so a group this server has not censused still lands in the right
        // handler instead of in "no handler".
        switch (row.TypeName)
        {
            case "LootItem":
                return Loot(session, itemGuid, sourceCharacterId);

            case "EquipItem":
                return ZoneInventoryActions.TryEquip(session, itemGuid, 0, out List<byte[]> equipped)
                    ? equipped
                    : Refuse(session, "That cannot be equipped.", useOption, itemGuid);

            case "RemoveItem":
                return Remove(session, itemGuid, row);

            case "MoveItem":
                return Move(session, itemGuid, row);

            case "DropItem":
                return ZoneLoot.Drop(session, itemGuid, dropCount);

            case "UnloadWeapon":
                return Unload(session, itemGuid, row);

            case "SalvageItem":
                return Salvage(session, itemGuid, row);

            case "ConsumeItem":
            case "UseItem":
                return Consume(session, itemGuid, row);

            case "OpenCrate":
            case "ScrapAccountItem":
            case "ShowGrinderUI":
            case "UseAccountRecipeItem":
            case "UseAccountDeliveryTriggerItem":
            case "UseAccountGiveRewardSetItem":
            case "UseDeliveryTriggerItem":
                // ACCOUNT items live in the wardrobe manager (Items.SetAccountItemManager), not in
                // the world inventory, and every one of these options mutates an account, not a
                // match. This server's account item store is ZoneWardrobe's and is read-only in
                // world. Refused with the reason rather than silently.
                return Refuse(
                    session,
                    "That is an account item — crates, scrapping and reward bundles are opened "
                        + "from the main menu, not in a match.",
                    useOption,
                    itemGuid);

            case "SkinItem":
                return Refuse(
                    session,
                    "Skins are applied in the WARDROBE, not in a match.",
                    useOption,
                    itemGuid);

            case "PlaceItem":
                // Deployables (traps, campfires, storage) are a Just Survive mechanic. KOTK has
                // no placement system at all and inventing one here would put an entity in the
                // world with no owner, no persistence and no removal path.
                return Refuse(
                    session,
                    "Nothing can be placed in Battle Royale.",
                    useOption,
                    itemGuid);

            case "RepairItem":
                return Refuse(
                    session,
                    "Repair needs a repair kit and a durability model this server does not have "
                        + "yet.",
                    useOption,
                    itemGuid);

            case "HoodieUp":
            case "HoodieDown":
                // PARAM1 = 1 on both rows; the effect is a MODEL swap on the worn hoodie, which
                // lives in ZoneCharacterEquipment / ZoneDynamicAppearance and is not this agent's
                // file. Named rather than half-done.
                return Refuse(
                    session,
                    "The hood is cosmetic and this server does not swap it yet.",
                    useOption,
                    itemGuid);

            case "ShowEmoteUI":
                return Refuse(session, "Emotes are not wired up yet.", useOption, itemGuid);

            case "GiveItem":
            case "UseItemOnCharacter":
                return Refuse(
                    session,
                    "Using an item on another player is not implemented.",
                    useOption,
                    itemGuid);

            case "StartVehicle":
                // 62/70/71/72 are the HOTWIRE options. They belong to the mount path
                // (ZoneMount.cs), which is not this agent's file this round; the log line names
                // the target so the owner can pick it up.
                Console.WriteLine(
                    $"[INV] {session.Remote}    StartVehicle option {useOption} on target "
                        + $"0x{targetCharacterId:x16} — the hotwire path lives in ZoneMount and is "
                        + "not wired to RequestUseItem yet. KOTK cars start without parts, so the "
                        + "client should be offering the *_NO_PARTS rows (90-93) and this one is "
                        + "worth reporting if it keeps arriving.");
                return Refuse(session, "That vehicle cannot be started from here.", useOption, itemGuid);

            case "DragAndDropItem":
                // 94/100/101/102 exist only on vehicle parts and hotwire items and carry a busy
                // time in PARAM1 (20000 / 30000 / 7000 / 25000 ms). No item this server hands out
                // is in one of those groups.
                Console.WriteLine(
                    $"[INV] {session.Remote}    DragAndDropItem option {useOption} — a vehicle-part "
                        + "drag. No definition in this server's roster is in group 55 or 57, so "
                        + "this arriving at all is new information.");
                return [];

            default:
                Console.WriteLine(
                    $"[INV] {session.Remote}    ⚠️ RequestUseItem option {useOption} is NOT A ROW "
                        + "of this client's ItemUseOptions.txt (78 rows, ids 1-103). Item "
                        + $"0x{itemGuid:x16} untouched. Either the sheet transcribed into this "
                        + "file is stale or the client is not the one this project reversed.");
                return [];
        }
    }

    // ---- LOOT -------------------------------------------------------------------------------------

    /// <summary>
    /// A ground pickup asked for by the proximity panel or the take-item context menu, rather than
    /// by the interact key.
    ///
    /// <para>
    /// <b>Two ways to name the item, and both are honoured.</b> The reference's ItemObject has a
    /// world guid (<c>characterId</c>) and an independent positive item guid
    /// (<c>item.itemGuid</c>), and the panel row carries both. The action writer may put the item
    /// guid in <c>itemGuid</c> and the ItemObject in <c>sourceCharacterId</c>, so both indexes are
    /// tried before the request is rejected.
    /// </para>
    /// </summary>
    private static List<byte[]> Loot(ZoneSession session, ulong itemGuid, ulong sourceCharacterId)
    {
        if (!ZoneWorldObjects.TryGetItem(itemGuid, out WorldEntity target)
            && !ZoneWorldObjects.TryGet(itemGuid, out target)
            && !ZoneWorldObjects.TryGet(sourceCharacterId, out target))
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    LOOT names 0x{itemGuid:x16} / 0x{sourceCharacterId:x16}"
                    + " — neither is a world entity this server placed. Ignored.");
            return [];
        }

        if (target.Kind != WorldEntityKind.Loot)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    LOOT names 0x{target.CharacterId:x16}, which is a "
                    + $"{target.Kind} and not loot. Ignored.");
            return [];
        }

        return ZoneLoot.Pickup(session, target, "panel");
    }

    // ---- REMOVE (option 12) and MOVE (option 61) --------------------------------------------------

    /// <summary>
    /// <c>RemoveItem</c> — always toward the player's own bag, never destructive. See
    /// <see cref="RemoveItemToBag"/> for why that is the reading.
    /// </summary>
    private static List<byte[]> Remove(ZoneSession session, ulong itemGuid, ClientUseOption row)
    {
        if (!RemoveItemToBag)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    RemoveItem — ZoneItemUse.RemoveItemToBag is false");
            return [];
        }

        if (session.Loadout.Any(p => p.Value.Guid == itemGuid))
        {
            if (ZoneInventoryActions.TryUnequip(session, itemGuid, out List<byte[]> unequipped))
            {
                unequipped.AddRange(
                    ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));
                return unequipped;
            }

            // It IS equipped and it would not come off. The player has to be told which of the
            // three reasons it was, because from the chair all three look like a dead menu — and
            // the commonest one is not a bug at all.
            return Refuse(session, UnequipRefusal(session, itemGuid), row.Id, itemGuid);
        }

        // Already in the bag. The client asked for a move it has already drawn locally, so the
        // right answer is the repaint that settles the tile where the server says it is — the same
        // two packets a window open sends for the container. Answering with silence is what makes
        // the tile snap back a second later with no explanation.
        InventoryItem? item = session.Inventory.FirstOrDefault(i => i.Guid == itemGuid);

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    RemoveItem 0x{itemGuid:x16} — neither equipped nor "
                    + "carried; a stale guid");
            return [];
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    RemoveItem item {item.ItemDefinitionId} guid=0x{itemGuid:x16}"
                + $" — already in the carrying container at slot {item.ContainerSlotId}; "
                + "re-announcing the container so the tile settles");

        return
        [
            ZoneInventory.ItemUpdate(session, item),
            ZoneInventory.UpdateEquippedContainer(session),
        ];
    }

    /// <summary>
    /// Why <c>TryUnequip</c> said no, in words the player can act on.
    ///
    /// <para>
    /// <b>The commonest answer is not a defect and never will be.</b> Every gun in the 2017 sheet
    /// is <c>BULK 1500</c> and the KOTK carrier is 200, so a weapon <i>cannot</i> be put in the
    /// bag on this ruleset — which is exactly why loadout slots 1/2/4 exist. Round 25 answered
    /// that case with a log line the player could not see; the menu closed and nothing happened,
    /// and "nothing happened" is what the user reported.
    /// </para>
    /// </summary>
    private static string UnequipRefusal(ZoneSession session, ulong itemGuid)
    {
        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (equipped.Guid != itemGuid)
            {
                continue;
            }

#pragma warning disable CS0162 // const off-switch
            if (!ClothesDropShred && equipped.Projected)
            {
                return "That is a wardrobe cosmetic — it comes off in the wardrobe.";
            }
#pragma warning restore CS0162

            if (slot == ZoneLoadout.FistsLoadoutSlot)
            {
                return "You cannot put your fists away.";
            }

            if (slot == ZoneInventory.ContainerLoadoutSlotFor(session))
            {
                return "That is the bag everything else is in. Equip a different one instead.";
            }

            uint bulkEach = GameData.ItemColumn(equipped.ItemDefinitionId, "BULK", 1);
            (int used, int max) = ZoneInventory.Bulk(session);

            return $"No room: item {equipped.ItemDefinitionId} is "
                + $"{bulkEach * Math.Max(equipped.Count, 1)} bulk and the bag holds {used}/{max}."
                + (ZoneInventory.IsWeapon(equipped.ItemDefinitionId)
                    ? " Weapons never fit in a KOTK bag — that is what the weapon slots are for. "
                        + "Equip another gun into this slot, or drop this one."
                    : string.Empty);
        }

        return "That is not equipped.";
    }

    /// <summary>
    /// <c>MoveItem</c> — the reciprocal of <see cref="Remove"/>. See <see cref="MoveIsReciprocal"/>.
    /// </summary>
    private static List<byte[]> Move(ZoneSession session, ulong itemGuid, ClientUseOption row)
    {
        // Equipped -> bag, always. That half is the reference's own unequip.
        if (session.Loadout.Any(p => p.Value.Guid == itemGuid))
        {
            if (ZoneInventoryActions.TryUnequip(session, itemGuid, out List<byte[]> unequipped))
            {
                unequipped.AddRange(
                    ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));
                return unequipped;
            }

            return Refuse(session, UnequipRefusal(session, itemGuid), row.Id, itemGuid);
        }

        if (!MoveIsReciprocal)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    MoveItem — not equipped, and "
                    + "ZoneItemUse.MoveIsReciprocal is false");
            return [];
        }

        InventoryItem? item = session.Inventory.FirstOrDefault(i => i.Guid == itemGuid);

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    MoveItem 0x{itemGuid:x16} — neither equipped nor "
                    + "carried; a stale guid");
            return [];
        }

        // Bag -> loadout, when the item is something the loadout can hold. This is the half that
        // gives the player a way to arm himself without the drag the client refuses to send.
        if (GameData.Item2017Column(item.ItemDefinitionId, "FLAG_CAN_EQUIP") != 0
            && ZoneInventoryActions.TryEquip(session, itemGuid, 0, out List<byte[]> equipped))
        {
            equipped.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));

            Console.WriteLine(
                $"[INV] {session.Remote}    MoveItem item {item.ItemDefinitionId} — bag -> loadout "
                    + "(the reciprocal half; ZoneItemUse.MoveIsReciprocal)");

            return equipped;
        }

        Console.WriteLine(
            $"[INV] {session.Remote}    MoveItem item {item.ItemDefinitionId} — nothing to move it "
                + "to: it is in the one carrying container this server models and it cannot be "
                + "equipped. Re-announcing the container.");

        return
        [
            ZoneInventory.ItemUpdate(session, item),
            ZoneInventory.UpdateEquippedContainer(session),
        ];
    }

    // ---- UNLOAD (option 7) ------------------------------------------------------------------------

    private static List<byte[]> Unload(ZoneSession session, ulong itemGuid, ClientUseOption row)
    {
        InventoryItem? gun = ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == itemGuid);

        if (gun is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    Unload 0x{itemGuid:x16} — not carried");
            return [];
        }

        if (!UnloadWeaponEnabled)
        {
            return Refuse(session, "Unloading is switched off on this server.", row.Id, itemGuid);
        }

        ZoneCombatWeapons.WeaponProfile profile = ZoneCombatWeapons.For(gun.ItemDefinitionId);

        if (profile.AmmoItemId == 0)
        {
            // The reference's own answer, verbatim in spirit: "Unload weapon failed for item N.
            // Please report this!" — an alert, not silence.
            return Refuse(
                session,
                $"Unload failed for item {gun.ItemDefinitionId} — this server has no ammunition "
                    + "definition for it.",
                row.Id,
                itemGuid);
        }

        // The magazine is ZoneCombat's per-guid runtime, which is also what the ItemAdd weapon
        // tail reports (ZoneInventory.WeaponTailAmmoCount). Reading and writing it here rather
        // than keeping a second number is what stops the tile and the HUD disagreeing.
        int rounds = ZoneCombat.StateOf(session).Weapons.TryGetValue(
            itemGuid, out ZoneCombat.WeaponRuntime? live)
            ? Math.Max(live.AmmoCount, 0)
            // ROUND 29 (r29-guns-reload): the same one expression the trigger and the HUD tail
            // use. Under ReferenceLootParity an unseen gun holds 0, so "unload" on a gun nobody has
            // fired now correctly answers "That weapon is already empty" instead of minting a clip.
            : ZoneCombat.DefaultMagazineFor(gun.ItemDefinitionId, profile);

        if (rounds <= 0)
        {
            return Refuse(session, "That weapon is already empty.", row.Id, itemGuid);
        }

        var packets = new List<byte[]>();

        if (!ZoneInventory.TryGrant(session, profile.AmmoItemId, rounds, out List<byte[]> granted))
        {
            return Refuse(
                session,
                $"No room for {rounds} round(s) of ammunition — drop something first.",
                row.Id,
                itemGuid);
        }

        // Only zero it once the ammunition is definitely in the bag. The other order loses rounds
        // on a full bag, which is the kind of defect that is invisible until someone counts.
        ZoneCombat.SeedGroundWeaponMagazine(session, itemGuid, gun.ItemDefinitionId, 0);

        packets.AddRange(granted);
        packets.Add(ZoneLoot.RewardNotification(profile.AmmoItemId, rounds));
        packets.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));

        // The weapon tile itself carries the magazine in its ItemAdd tail, so it has to be
        // re-announced or the HUD keeps showing the rounds we just took out.
        packets.Add(ZoneInventory.ItemDeleteFor(session, itemGuid));
        packets.Add(
            session.Loadout.Any(pair => pair.Value.Guid == itemGuid)
                ? ZoneInventory.ItemAddEquipped(session, gun)
                : ZoneInventory.ItemAddCarried(session, gun));
        packets.Add(ZoneInventory.UpdateEquippedContainer(session));

        Console.WriteLine(
            $"[INV] {session.Remote}    UNLOAD item {gun.ItemDefinitionId} guid=0x{itemGuid:x16} — "
                + $"{rounds} round(s) of {profile.AmmoItemId} into the bag, magazine now 0/"
                + $"{profile.ClipSize}, {packets.Count} packet(s)");

        return packets;
    }

    // ---- SHRED / SALVAGE (options 6, 63, 87 and the rest of the SalvageItem rows) -----------------

    /// <summary><c>Items.CLOTH</c> — the reference's <c>shredItemPass</c> output, and a real row of
    /// this client's own item sheet (id 23, MAX_STACK_SIZE 9999, BULK 1).</summary>
    private const uint Cloth = 23;

    /// <summary>KOTK crafting material obtained by salvaging any real helmet.</summary>
    private const uint ArmorScrap = 3499;

    /// <summary>KOTK crafting material obtained by shredding a Tan Military Backpack.</summary>
    private const uint CompositeFabric = 3500;

    /// <summary>The four <c>salvageItemPass</c> outputs. All present in the 2017 client sheet.</summary>
    private const uint AlloyLead = 3779;

    /// <summary>See <see cref="AlloyLead"/>.</summary>
    private const uint ShardBrass = 3780;

    /// <summary>See <see cref="AlloyLead"/>.</summary>
    private const uint GunpowderRefined = 3805;

    /// <summary>See <see cref="AlloyLead"/>.</summary>
    private const uint ShardPlastic = 3775;

    /// <summary>
    /// The eight ammunition definitions the reference's <c>salvageAmmo</c> allows, and — not by
    /// coincidence — exactly the eight items in this client's group 62, the only group in the
    /// whole sheet that offers option 87.
    /// </summary>
    private static readonly uint[] SalvageableAmmo =
        [1428, 1429, 1469, 1511, 1719, 1992, 1998, 2325];

    /// <summary><c>AMMO_12GA</c>, <c>AMMO_762</c>, <c>AMMO_308</c>, <c>AMMO_44</c> — the four that
    /// yield two lead instead of one (<c>salvageAmmo</c>, zoneserver.ts:10416-10422).</summary>
    private static readonly uint[] DoubleLeadAmmo = [1511, 2325, 1469, 1719];

    /// <summary><b>SELF-TESTS ONLY.</b> Runs a salvage by option id, so the boot check can drive
    /// the real path rather than a copy of it.</summary>
    internal static List<byte[]> Salvage(ZoneSession session, ulong itemGuid, uint optionId) =>
        RowFor(optionId) is { } row ? Salvage(session, itemGuid, row) : [];

    private static List<byte[]> Salvage(ZoneSession session, ulong itemGuid, ClientUseOption row)
    {
        InventoryItem? item = ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == itemGuid);

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    {row.TypeName} {row.Id} on 0x{itemGuid:x16} — not "
                    + "carried, nothing consumed");
            return [];
        }

        bool isAmmo = Array.IndexOf(SalvageableAmmo, item.ItemDefinitionId) >= 0;

        if (isAmmo)
        {
            if (!SalvageAmmoEnabled)
            {
                return Refuse(
                    session,
                    "Salvaging ammunition is disabled in Battle Royale.",
                    row.Id,
                    itemGuid);
            }

            return SalvageAmmo(session, item, row);
        }

        // Option 6 is the client's SHRED. Everything else that is a SalvageItem row and is not
        // ammunition (chiefly 63, the armour option) goes down the same path under its own switch.
        bool shred = row.Id == 6 ? ShredProducesCloth : SalvageArmourAsShred;

        if (!shred)
        {
            return Refuse(
                session,
                row.Id == 6
                    ? "Shredding is switched off on this server."
                    : "There is no recipe for salvaging that.",
                row.Id,
                itemGuid);
        }

        return Shred(session, item, row);
    }

    /// <summary>
    /// KOTK salvage — remove one, then grant the recipe materials published by this client's
    /// crafting hints and the contemporaneous Pre-Season-3 item guide.
    /// </summary>
    // ---- ROUND 33: the reference implementation's shred, on the reference's clock -------------------------------------------

    private sealed class PendingShred
    {
        public ulong ItemGuid;
        public uint OptionId;
        public uint AnimationId;
        public long DueAtMs;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ZoneSession, PendingShred> Shredding = [];

    /// <summary>Shreds completed this run — for the self-test and the report.</summary>
    internal static int ShredsCompleted;

    /// <summary>
    /// One tick of any running shred, driven from <c>ZoneCombat.PumpTimers</c> — the same pump
    /// the medical cast bar and the reload timers ride, for the same reason: this server has no
    /// timer thread.
    /// </summary>
    internal static void Pump(ZoneSession session)
    {
        if (!Shredding.TryGetValue(session, out PendingShred? pending)
            || ZoneHeartbeat.ServerClockMs < pending.DueAtMs)
        {
            return;
        }

        Shredding.Remove(session);

        foreach (byte[] packet in CompleteShred(session, pending))
        {
            ZonePacketHandler.PushTo(session, [packet]);
        }
    }

    /// <summary><b>SELF-TESTS ONLY.</b> Finishes a running shred at once and RETURNS its packets
    /// instead of pushing them — the same shape, and the same reason, as
    /// <c>ZoneMedical.CompleteCastNow</c>.</summary>
    internal static List<byte[]> CompleteShredNow(ZoneSession session)
    {
        if (!Shredding.TryGetValue(session, out PendingShred? pending))
        {
            return [];
        }

        Shredding.Remove(session);
        return CompleteShred(session, pending);
    }

    /// <summary>True while this session's client is running its salvage bar.</summary>
    internal static bool IsShredding(ZoneSession session) =>
        Shredding.TryGetValue(session, out _);

    /// <summary>
    /// Why <c>ZoneInventory.TryRemove</c> is going to refuse this item, in words the player can
    /// act on — or an empty string when it will not. The three cases are its own ROUND 22 guard,
    /// read here WITHOUT removing anything so the answer can be given before the client's salvage
    /// bar runs rather than after it. See <see cref="ReferenceShred"/>.
    /// </summary>
    private static string ShredRefusal(ZoneSession session, InventoryItem item)
    {
        foreach ((uint slot, InventoryItem equipped) in session.Loadout)
        {
            if (equipped.Guid != item.Guid)
            {
                continue;
            }

#pragma warning disable CS0162 // const off-switch
            if (!ClothesDropShred && equipped.Projected)
            {
                return "That is a wardrobe cosmetic, not a real item — it cannot be shredded. "
                    + "Change it in the wardrobe.";
            }
#pragma warning restore CS0162

            if (slot == ZoneLoadout.FistsLoadoutSlot)
            {
                return "You cannot shred your fists.";
            }

            if (slot == ZoneInventory.ContainerLoadoutSlotFor(session))
            {
                return "That is the bag everything else is in. Equip a different one first.";
            }

            return string.Empty;
        }

        return string.Empty;
    }

    private static List<byte[]> Shred(ZoneSession session, InventoryItem item, ClientUseOption row)
    {
        // ROUND 34 — VALIDATE BEFORE THE BAR, NOT AFTER IT. See ReferenceShred.
#pragma warning disable CS0162 // const off-switch
        if (ReferenceShred && ShredRefusal(session, item) is { Length: > 0 } why)
        {
            return Refuse(session, why, row.Id, item.Guid);
        }
#pragma warning restore CS0162

#pragma warning disable CS0162 // const off-switch
        if (CapturedShredChain && row.BusyMs > 0)
        {
            Shredding.Remove(session);
            Shredding.Add(
                session,
                new PendingShred
                {
                    ItemGuid = item.Guid,
                    OptionId = row.Id,
                    AnimationId = row.AnimationId,
                    DueAtMs = ZoneHeartbeat.ServerClockMs + row.BusyMs,
                });

            // ROUND 37 — the cast bar. the reference server answers the shred request +39 ms later with a
            // CharacterState.InteractionStart (d0 02) carrying the busy duration, the item's
            // NAME_ID and the option's animation — the SAME packet the bandage sends — and that is
            // what draws the centre-screen timer. Rounds 33-36 sent nothing here, so no bar. See
            // ShredShowsCastBar.
            var armed = new List<byte[]>();

#pragma warning disable CS0162 // const off-switch
            if (ShredShowsCastBar)
            {
                uint nameId = GameData.ItemColumn(item.ItemDefinitionId, "NAME_ID", 0);
                armed.Add(ZoneMedical.InteractionStart(
                    session.Character.CharacterId, (int)row.BusyMs, nameId, row.AnimationId));

                Console.WriteLine(
                    $"[INV] {session.Remote}    SHRED (option {row.Id}) item "
                        + $"{item.ItemDefinitionId} — ShredShowsCastBar: CharacterState."
                        + $"InteractionStart (d0 02) duration {row.BusyMs} ms, stringId {nameId} "
                        + $"(NAME_ID), animation {row.AnimationId}; the centre-screen bar runs, "
                        + "then the chain (the reference's shred answered the same at +39 ms, like the reference's bandage)");
            }
            else
            {
                Console.WriteLine(
                    $"[INV] {session.Remote}    SHRED (option {row.Id}) item "
                        + $"{item.ItemDefinitionId} — CapturedShredChain: NOTHING on the wire for "
                        + $"{row.BusyMs} ms while the client's own salvage bar runs (the reference's two shreds "
                        + "answered at +1,032 and +1,031 ms, BUSY_MSEC 1000), then the chain");
            }
#pragma warning restore CS0162

            return armed;
        }
#pragma warning restore CS0162

        return ShredNow(session, item, row);
    }

    private static List<byte[]> CompleteShred(ZoneSession session, PendingShred pending)
    {
        InventoryItem? item =
            ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == pending.ItemGuid);

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    SHRED bar finished but item 0x{pending.ItemGuid:x16} "
                    + "is gone — dropped/consumed mid-bar, nothing shredded");
            return [];
        }

        ClientUseOption row = RowFor(pending.OptionId)
            ?? new ClientUseOption(pending.OptionId, "SalvageItem", 0, pending.AnimationId, 0);

        ShredsCompleted++;
        return ShredNow(session, item, row);
    }

    private static ClientUseOption? RowFor(uint optionId)
    {
        foreach (ClientUseOption candidate in ClientUseOptions)
        {
            if (candidate.Id == optionId)
            {
                return candidate;
            }
        }

        return null;
    }

    private static List<byte[]> ShredNow(
        ZoneSession session, InventoryItem item, ClientUseOption row)
    {
        uint itemType = GameData.Item2017Column(item.ItemDefinitionId, "ITEM_TYPE");
        (uint Definition, int Count)[] yielded = ShredYield(item.ItemDefinitionId);
        string yieldText = string.Join(
            ", ", yielded.Select(y => $"{ShredMaterialName(y.Definition)} x{y.Count}"));

        // Read BEFORE the removal — the attachment list is keyed off the loadout row TryRemove is
        // about to drop. Same argument as ZoneLoot.Drop's.
        bool fromLoadout = session.Loadout.Any(p => p.Value.Guid == item.Guid);
        int attached = fromLoadout
            ? session.Outfit.FindIndex(
                a => a.ItemGuid == item.Guid || a.ItemDefinitionId == item.ItemDefinitionId)
            : -1;
        uint equipmentSlot = attached >= 0 ? session.Outfit[attached].Slot : 0;

        // Item first, exactly as shredItemPass does: removeInventoryItem, THEN lootItem. The other
        // order lets a disconnect mid-burst leave the player holding both.
        if (!ZoneInventory.TryRemove(session, item.Guid, 1, out List<byte[]> packets))
        {
            return Refuse(session, "That could not be shredded.", row.Id, item.Guid);
        }

        int removedCount = packets.Count;

        var granted = new List<byte[]>();

        foreach ((uint definition, int count) in yielded)
        {
            if (!ZoneInventory.TryGrant(session, definition, count, out List<byte[]> oneGrant))
            {
                // The item is already gone. This can only happen if shredding an equipped
                // container reduced capacity; name the missing output instead of failing silently.
                packets.AddRange(
                    Say(
                        session,
                        $"Shredded, but there was no room for {ShredMaterialName(definition)} "
                            + $"x{count}."));
                return packets;
            }

            granted.AddRange(oneGrant);
        }

        // ROUND 33 — the reference's chain, and what it does NOT contain.
        //
        //   1104 ItemDelete -> 8704 SetLoadoutSlots   (TryRemove, above)
        //   a105 SetActivatableAbilityManager          <- inserted below, was missing
        //   1102 ItemAdd / 1103 ItemUpdate              (all recipe outputs, above)
        //   9503 UnsetCharacterEquipmentSlot           <- inserted below, was missing
        //   091d PlayDialogEffect(self, 0)             <- inserted below, was missing
        //   c9 06 UpdateEquippedContainer  /  d0 03    (TryGrant / InteractionStop)
        //
        // He sends NO Reward.AddNonRewardItem and NO chat line for a shred; both of ours went out
        // in front of the player as a toast and a system message that the reference server never produces.
#pragma warning disable CS0162 // const off-switch
        if (CapturedShredChain)
        {
            // The ability manager belongs between the loadout rebuild and the grant, which is
            // where TryRemove's output ends and TryGrant's begins.
            packets.Insert(removedCount, ZoneAbilities.SetActivatableAbilityManager(session));
            packets.AddRange(granted);

            if (equipmentSlot != 0)
            {
                packets.Add(ZoneCharacterEquipment.UnsetSlot(
                    session.Character.CharacterId, equipmentSlot));
                session.Outfit.RemoveAt(attached);

                // ROUND 35 — shredding the gun in your hand empties RHAND, and the reference's
                // clearEquipmentSlot puts the fists back. See ZoneHandReset.DropResetsSelfStance.
                packets.AddRange(
                    ZoneHandReset.FistsBackInHand(session, equipmentSlot, "a shred"));

                // ROUND 34 (one line) — and take it off every OTHER player's copy of this
                // character too. The 95 03 above is addressed to the shredder alone, so without
                // this the viewers go on rendering a plate that no longer exists. Identical to
                // what TryUnequip has always done. See ReferenceShred.
#pragma warning disable CS0162 // const off-switch
                if (ReferenceShred)
                {
                    ZoneVisibility.Redress(session, $"shredded item {item.ItemDefinitionId}");
                }
#pragma warning restore CS0162
            }

            // 091d, 15 B, effectId 0 — L6963/L7441, `09 1d 00 <char u64> 00 00 00 00`.
            packets.Add(ZoneCombatThrowables.PlayDialogEffect(session.Character.CharacterId, 0));
            packets.Add(ZoneLoot.InteractionStop(session.Character.CharacterId));

            Console.WriteLine(
                $"[INV] {session.Remote}    SHRED (option {row.Id}) item {item.ItemDefinitionId} "
                    + $"(ITEM_TYPE {itemType}) -> {yieldText} — CapturedShredChain, "
                    + $"{packets.Count} packet(s), UnsetEquipmentSlot({equipmentSlot}), no reward "
                    + "toast and no chat line (he sends neither)");

            return packets;
        }
#pragma warning restore CS0162

        packets.AddRange(granted);

        foreach ((uint definition, int count) in yielded)
        {
            packets.Add(ZoneLoot.RewardNotification(definition, count));
        }

        packets.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));
        packets.AddRange(Say(session, $"Shredded item {item.ItemDefinitionId} -> {yieldText}."));

        Console.WriteLine(
            $"[INV] {session.Remote}    SHRED (option {row.Id}) item {item.ItemDefinitionId} "
                + $"(ITEM_TYPE {itemType}) -> {yieldText}, client bar {row.BusyMs} ms, "
                + $"{packets.Count} packet(s)");

        return packets;
    }

    /// <summary>
    /// The six crafting materials are not inferred from <c>ITEM_TYPE</c>: every KOTK wearable in
    /// this sheet is type 43. The stable discriminator is its item class, with the Tan Military
    /// Backpack's extra Composite Fabric identified by its recipe-backed definition id.
    /// </summary>
    private static (uint Definition, int Count)[] ShredYield(uint itemDefinitionId)
    {
        if (ZoneRetailBalance.IsHelmet(itemDefinitionId))
        {
            return [(ArmorScrap, 2)];
        }

        if (itemDefinitionId == 2124)
        {
            return [(Cloth, 4), (CompositeFabric, 4)];
        }

        uint itemClass = GameData.Item2017Column(itemDefinitionId, "ITEM_CLASS");

        // Any normal backpack, shirt/hoodie, or pair of pants. This deliberately covers plain
        // colour variants and cosmetic twins without maintaining another brittle id list.
        if (itemClass is 25002 or 25003 or 25004)
        {
            return [(Cloth, 4)];
        }

        return [(Cloth, 1)];
    }

    private static string ShredMaterialName(uint itemDefinitionId) => itemDefinitionId switch
    {
        Cloth => "Scrap of Cloth",
        ArmorScrap => "Armor Scrap",
        CompositeFabric => "Composite Fabric",
        _ => $"item {itemDefinitionId}",
    };

    /// <summary><c>salvageItemPass</c> — lead, brass, gunpowder, and plastic for 12-gauge.</summary>
    private static List<byte[]> SalvageAmmo(
        ZoneSession session, InventoryItem item, ClientUseOption row)
    {
        int lead = Array.IndexOf(DoubleLeadAmmo, item.ItemDefinitionId) >= 0 ? 2 : 1;

        if (!ZoneInventory.TryRemove(session, item.Guid, 1, out List<byte[]> packets))
        {
            return Refuse(session, "That could not be salvaged.", row.Id, item.Guid);
        }

        var yielded = new List<(uint Definition, int Count)>();

        if (item.ItemDefinitionId == 1511)
        {
            yielded.Add((ShardPlastic, 1));   // AMMO_12GA only
        }

        yielded.Add((AlloyLead, lead));
        yielded.Add((ShardBrass, 1));
        yielded.Add((GunpowderRefined, 1));

        foreach ((uint definition, int count) in yielded)
        {
            if (ZoneInventory.TryGrant(session, definition, count, out List<byte[]> granted))
            {
                packets.AddRange(granted);
                packets.Add(ZoneLoot.RewardNotification(definition, count));
            }
        }

        packets.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));
        packets.AddRange(
            Say(
                session,
                $"Salvaged 1 x {item.ItemDefinitionId} -> "
                    + string.Join(", ", yielded.Select(y => $"{y.Definition} x{y.Count}"))));

        Console.WriteLine(
            $"[INV] {session.Remote}    SALVAGE (option {row.Id}) ammunition "
                + $"{item.ItemDefinitionId} -> "
                + string.Join(", ", yielded.Select(y => $"{y.Definition} x{y.Count}"))
                + $", {packets.Count} packet(s). NOTE: the reference refuses this outright on a "
                + "battle-royale ruleset (isBattleRoyale early return); this server honours it on "
                + "purpose — ZoneItemUse.SalvageAmmoEnabled.");

        return packets;
    }

    // ---- consumables ------------------------------------------------------------------------------

    /// <summary>
    /// One consumable row: the item, how much health it restores in total, and how long the client
    /// shows its use bar for.
    ///
    /// <para>
    /// Values are the reference's <c>data/useoptions.ts</c> rows, converted from its tick model
    /// (<c>healCount</c> ticks of +100 health, one a second, from <c>starthealingInterval</c>,
    /// character.ts:383-437) into a single total. This server heals in one step rather than over
    /// ticks because it has no per-session timer wheel; the number of health points is identical,
    /// only the animation of the bar filling is not.
    /// </para>
    /// </summary>
    private readonly record struct Consumable(uint ItemDefinitionId, int Health, string Name);

    /// <summary>
    /// The consumables this server serves. Ids from the reference's <c>Items</c> enum; health from
    /// its <c>healCount × 100</c>.
    ///
    /// <para>
    /// Deliberately SHORT. Every row here is a row whose item id and heal amount are both sourced;
    /// food and drink are excluded because they move HUNGER and HYDRATION, which this server does
    /// not track at all — granting them would be a HUD that lies. Bandage, gauze, dressed bandage
    /// and both med kits are the four things a KOTK player actually uses.
    /// </para>
    /// </summary>
    private static readonly Consumable[] Consumables =
    [
        new(24, 900, "Bandage"),              // BANDAGE,         healCount 9
        new(1751, 900, "Gauze"),              // GAUZE,           healCount 9
        new(2214, 3000, "Dressed Bandage"),   // BANDAGE_DRESSED, healCount 30
        new(78, 9900, "First Aid Kit"),       // FIRST_AID,       healCount 99
        new(2423, 1000, "Field Bandage"),     // retail model overrides this fallback
        new(2424, 9900, "Tactical First Aid Kit"),
        new(3375, 500, "Procoagulant"),        // retail model: +5 HP and stops bleeding
    ];

    private static List<byte[]> Consume(ZoneSession session, ulong itemGuid, ClientUseOption row)
    {
        InventoryItem? item = ZoneInventory.AllItems(session).FirstOrDefault(i => i.Guid == itemGuid);

        if (item is null)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    use 0x{itemGuid:x16} — not carried, nothing sent");
            return [];
        }

        Consumable? found = null;
        foreach (Consumable candidate in Consumables)
        {
            if (candidate.ItemDefinitionId == item.ItemDefinitionId)
            {
                found = candidate;
                break;
            }
        }

        if (found is null)
        {
            // The reference's own answer is a chat line: "[ERROR] consumable not mapped to item
            // Definition N". Nothing is consumed, so the item is not lost.
            return Refuse(
                session,
                $"Item {item.ItemDefinitionId} is not a consumable this server maps.",
                row.Id,
                itemGuid);
        }

        Consumable consumable = found.Value;

        // =========================================================================================
        //
        //  ROUND 29 — THE MEDICAL CAST BAR, AND IT FORKS BEFORE THE ITEM IS SPENT.
        //
        //  The reference does NOT remove the item on the click: useConsumable hands the whole job
        //  to utilizeHudTimer and useComsumablePass runs in its CALLBACK, `timeout` milliseconds
        //  later (zoneserver.ts:9886-9948). So a bandage that is interrupted is not lost, and the
        //  health does not move until the bar finishes. ZoneMedical owns all of that; see its
        //  remarks for the duration's source (retail apply time, not the client's BUSY_MSEC 0) and
        //  for the cancel rules.
        //
        //  Returns null when the switch is off or the item has no cast, and everything below then
        //  runs exactly as it did in round 28.
        //
        // =========================================================================================
        if (ZoneMedical.BeginCast(session, itemGuid, item.ItemDefinitionId, row.AnimationId)
            is { } cast)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    {consumable.Name} ({consumable.ItemDefinitionId}) via "
                    + $"option {row.Id} — CAST BAR {ZoneMedical.DurationMsFor(item.ItemDefinitionId)}"
                    + $" ms started, animation {row.AnimationId}, client bar {row.BusyMs} ms. The "
                    + "item is spent and the heal begins when the bar finishes.");

            return cast;
        }

        // The item goes first, exactly as useComsumablePass does — remove, then heal. Consuming
        // after healing would let a disconnect mid-burst leave the player healed AND holding it.
        //
        // ROUND 22: ONE of the stack, not the stack.
        if (!ZoneInventory.TryRemove(session, itemGuid, 1, out List<byte[]> packets))
        {
            return [];
        }

        int before = session.Match.Health;

        // ROUND 28 — RETAIL MEDICAL. A bandage is 10 HP over 10 s after a 3 s apply and a first aid
        // kit 60 HP over 60 s after a 5 s apply (S41), so the health does NOT jump here:
        // ZoneRetailBalance schedules the ticks and ZoneCombat.PumpTimers grants them, one a
        // second, sending its own ResourceEvent each time. It also stops the bleeding. When the
        // switch is off, or the item has no retail row (the Dressed Bandage), the round-21
        // one-step heal below runs unchanged.
        if (ZoneRetailBalance.BeginHeal(session, item.ItemDefinitionId))
        {
            packets.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));

            Console.WriteLine(
                $"[INV] {session.Remote}    applied {consumable.Name} "
                    + $"({consumable.ItemDefinitionId}) via option {row.Id} — RETAIL heal over "
                    + $"time, health {before}/{ZoneMatch.FullHealth} for now, {packets.Count} "
                    + $"packet(s), animation {row.AnimationId}, client bar {row.BusyMs} ms");

            return packets;
        }

        int after = Math.Min(ZoneMatch.FullHealth, before + consumable.Health);
        session.Match.Health = after;

        // The client's health bar does not move on its own — the server owns the number and the
        // ONLY packet that tells the client is ResourceEvent.
        packets.Add(ResourceEvent(session.Character.CharacterId, HealthResourceId, after));

        // The use bar. ROUND 26: the animation id is the one the CLIENT'S OWN sheet gives this
        // option, not a constant. Option 52 is animation 3 while the bandage's own option, 103, is
        // animation 18 — sending 3 for a bandage plays the wrong arm.
        packets.AddRange(ZoneLoot.Interaction(session.Character.CharacterId, row.AnimationId));

        Console.WriteLine(
            $"[INV] {session.Remote}    consumed {consumable.Name} ({consumable.ItemDefinitionId}) "
                + $"via option {row.Id} — health {before} -> {after}/{ZoneMatch.FullHealth}, "
                + $"{packets.Count} packet(s), animation {row.AnimationId}, client bar "
                + $"{row.BusyMs} ms");

        return packets;
    }

    /// <summary><c>ResourceIds.HEALTH</c> / <c>ResourceTypes.HEALTH</c>, both 1.</summary>
    private const uint HealthResourceId = 1;

    /// <summary>
    /// <c>ResourceEvent</c> (<c>8e 00</c>) carrying <c>eventData</c> variant <b>3</b>,
    /// <c>UpdateCharacterResource</c> — the packet that moves a HUD bar.
    ///
    /// <para>
    /// <b>82 bytes</b>, oracle-verified (<c>tools/tsoracle/inventory/pack.js</c>,
    /// <c>ResourceEvent/health</c>). Layout: 2 header, <c>gameTime</c> u32, the variant tag u8,
    /// then <c>characterId</c> u64, <c>resourceId</c> u32, <c>resourceType</c> u32,
    /// <c>initialValue</c> u32, and 55 bytes of fields this server has no values for.
    /// </para>
    /// <para>
    /// <c>gameTime</c> is <see cref="ZoneHeartbeat.ServerClockMs"/> — ONE server clock (law 8),
    /// never a per-client echo.
    /// </para>
    /// </summary>
    public static byte[] ResourceEvent(ulong characterId, uint resourceId, int value)
    {
        var w = new PacketWriter(96);

        w.WriteUInt8(0x8e);
        w.WriteUInt8(0x00);

        w.WriteUInt32((uint)ZoneHeartbeat.ServerClockMs);   // gameTime
        w.WriteUInt8(3);                                    // eventData variant: UpdateCharacterResource

        w.WriteUInt64(characterId);
        w.WriteUInt32(resourceId);
        w.WriteUInt32(resourceId);                          // resourceType — the reference passes
                                                            // resourceType ?? resourceId, and for
                                                            // health the two are both 1 anyway
        w.WriteUInt32((uint)Math.Max(value, 0));            // initialValue

        // unknownDword4, three floats, three dwords, two bytes, three guids, one bool. 55 bytes,
        // all zero — the values the reference's four-argument updateResource leaves at default.
        for (int i = 0; i < 55; i++)
        {
            w.WriteUInt8(0);
        }

        byte[] packet = w.ToArray();

        if (packet.Length != ResourceEventBytes)
        {
            Console.WriteLine(
                $"[INV] ⚠️ ResourceEvent is {packet.Length} bytes, expected {ResourceEventBytes}");
        }

        return packet;
    }

    /// <summary>Oracle: 82 B.</summary>
    private const int ResourceEventBytes = 82;

    // ---- refusals -----------------------------------------------------------------------------

    /// <summary>
    /// A refusal the PLAYER can see. Round 25 refused several options with a log line only, which
    /// from the chair is indistinguishable from a server that crashed: the menu closes and nothing
    /// happens. Every refusal now costs one TextAlert and one chat line.
    /// </summary>
    private static List<byte[]> Refuse(
        ZoneSession session, string message, uint option, ulong itemGuid)
    {
        Console.WriteLine(
            $"[INV] {session.Remote}    option {option} ({Option(option).TypeName}) on "
                + $"0x{itemGuid:x16} REFUSED — {message}");

        return Say(session, message);
    }

    private static List<byte[]> Say(ZoneSession session, string message)
    {
        _ = session;
        return AnswerRefusalsOnScreen ? ZoneAdmin.Say(message) : [];
    }

    // ---- the typed-param block --------------------------------------------------------------

    /// <summary>
    /// The DROP quantity (ROUND 38, <see cref="DropWholeStackOnDrag"/>). Pure, so the selftest can
    /// table it: <c>itemCount</c> above 1 wins (a quantity dialog — none exists on this client,
    /// honoured if one ever speaks); else the tile's count from <c>intParamsA</c> paramId 1 (the
    /// whole stack as the client sees it, clamped to what is actually carried); else — the 47 B
    /// short form with no param block — everything carried under that guid.
    /// <see cref="ZoneLoot.Drop"/> clamps again to [1, carried].
    /// </summary>
    internal static int ResolveDropCount(
        uint itemCount, bool hasStackAtClick, uint stackAtClick, int carriedCount)
    {
#pragma warning disable CS0162 // const off-switch
        if (!DropWholeStackOnDrag)
        {
            return itemCount > 0 ? (int)itemCount : 1;
        }
#pragma warning restore CS0162

        if (itemCount > 1)
        {
            return (int)itemCount;
        }

        int whole = Math.Max(carriedCount, 1);

        if (hasStackAtClick && stackAtClick > 0)
        {
            return (int)Math.Min(stackAtClick, (uint)whole);
        }

        return whole;
    }

    /// <summary>
    /// Reads <c>intParamsA</c>'s paramId-1 value if the block is present — the tile's count at
    /// click time. On a DROP it is the quantity (see <see cref="ResolveDropCount"/>); on every
    /// other option it is logged only (the class remarks say why).
    /// </summary>
    private static bool TryReadStackSize(ReadOnlySpan<byte> inner, out uint stackSize)
    {
        stackSize = 0;

        if (inner.Length <= FixedBytes || inner[FixedBytes] != 0)
        {
            return false;   // noParams — the short form, 47 bytes total
        }

        int offset = FixedBytes + 1;

        if (offset + 4 > inner.Length)
        {
            return false;
        }

        uint entries = BitConverter.ToUInt32(inner[offset..(offset + 4)]);
        offset += 4;

        for (uint i = 0; i < entries; i++)
        {
            if (offset + 8 > inner.Length)
            {
                return false;
            }

            uint paramId = BitConverter.ToUInt32(inner[offset..(offset + 4)]);
            uint value = BitConverter.ToUInt32(inner[(offset + 4)..(offset + 8)]);
            offset += 8;

            if (paramId == 1)
            {
                stackSize = value;
                return true;
            }
        }

        return false;
    }

    private static string Hex(ReadOnlySpan<byte> bytes)
    {
        int show = Math.Min(bytes.Length, 96);
        string hex = Convert.ToHexString(bytes[..show]).ToLowerInvariant();
        return bytes.Length > show ? $"{hex}... (+{bytes.Length - show})" : hex;
    }

    // ---- boot self-check ------------------------------------------------------------------------

    /// <summary>
    /// Parses a hand-built <c>0xad2b</c> whose bytes were round-tripped through the reference's own
    /// parser, asserts this file reads the same fields out of it, and — new in round 26 — prints
    /// the CONTEXT MENU this client will draw for the definitions this server hands out, so a
    /// click test can be read against what the player could actually have clicked.
    /// </summary>
    public static void SelfCheck()
    {
        // itemCount 1, unknownDword1 0, itemUseOption 60 (EQUIP), characterId 0x1111,
        // targetCharacterId 0x2222, sourceCharacterId 0x3333, itemGuid 0x4444,
        // noParams 0, intParamsA = [{paramId 1, value 8}], four empty lists. 75 bytes total —
        // the exact buffer the reference's parser was verified against, and the exact length of
        // both RequestUseItem packets in the reference session.
        byte[] probe =
        [
            0xad, 0x2b,
            0x01, 0, 0, 0,
            0, 0, 0, 0,
            60, 0, 0, 0,
            0x11, 0x11, 0, 0, 0, 0, 0, 0,
            0x22, 0x22, 0, 0, 0, 0, 0, 0,
            0x33, 0x33, 0, 0, 0, 0, 0, 0,
            0x44, 0x44, 0, 0, 0, 0, 0, 0,
            0x00,                                   // noParams = 0
            0x01, 0, 0, 0, 0x01, 0, 0, 0, 0x08, 0, 0, 0,   // intParamsA: 1 entry {1, 8}
            0, 0, 0, 0,                             // intParamsB
            0, 0, 0, 0,                             // qwordParams
            0, 0, 0, 0,                             // vectorParams
            0, 0, 0, 0,                             // stringParams
        ];

        uint option = BitConverter.ToUInt32(probe.AsSpan()[10..14]);
        ulong guid = BitConverter.ToUInt64(probe.AsSpan()[38..46]);
        bool gotStack = TryReadStackSize(probe, out uint stack);

        bool ok = probe.Length == 75 && option == 60 && guid == 0x4444UL && gotStack && stack == 8;

        Console.WriteLine(
            $"[INV] RequestUseItem self-check {(ok ? "OK" : "⚠️ MISMATCH")} — {probe.Length} B "
                + $"(reference parser and the reference session: 75), option {option} "
                + $"(expected 60), guid 0x{guid:x} (expected 0x4444), stack-at-click {stack} "
                + $"(expected 8; on a DROP that value IS the quantity — round 38, "
                + $"DropWholeStackOnDrag={DropWholeStackOnDrag}). Enabled={Enabled}");

        // ---- the option table itself -------------------------------------------------------
        int handled = 0;
        int refused = 0;

        foreach (ClientUseOption row in ClientUseOptions)
        {
            switch (row.TypeName)
            {
                case "LootItem" or "EquipItem" or "RemoveItem" or "MoveItem" or "DropItem"
                    or "UnloadWeapon" or "SalvageItem" or "ConsumeItem" or "UseItem":
                    handled++;
                    break;
                default:
                    refused++;
                    break;
            }
        }

        Console.WriteLine(
            $"[INV] ItemUseOptions: {ClientUseOptions.Length} rows transcribed from this client's "
                + $"own ItemUseOptions.txt; {handled} ACTED ON, {refused} answered with a visible "
                + "refusal. Dispatch is on TYPE_NAME, so an id in a group this server has not "
                + "censused still lands in the right handler.");

        Console.WriteLine(
            "[INV] the context menu this client draws, per definition this server hands out "
                + "(ItemIdUseOptionGroupId.txt -> ItemUseOptionGroups.txt):");

        foreach ((string what, uint definition) in new (string, uint)[]
        {
            ("starter rifle", 68), ("AK-47", 2229), (".308", 1373), ("bandage", 24),
            ("first aid kit", 78), ("BR med kit", 2424), ("belt pouch", 1), ("backpack", 1602),
            ("helmet", 2827), ("armour", 2170), (".223 ammo", 1429), ("fists", 85),
            // ROUND 35 — the rows round 34 reported as "NO GROUP". Every one of them has one.
            ("worn shirt", 2552), ("worn hoodie", 2889), ("worn trousers", 3875),
            ("worn gloves", 2445), ("worn mask", 2261), ("worn glasses", 2247),
            ("the carrier", 3156),
        })
        {
            uint[] menu = MenuFor(definition);

            Console.WriteLine(
                $"[INV]        {what,-14} ({definition,4}): "
                    + (menu.Length == 0
                        ? "NO GROUP — the client offers no context menu on it at all"
                        : string.Join(
                            ", ",
                            menu.Select(o => $"{o} {Option(o).TypeName}"))));
        }

        Console.WriteLine(
            "[INV] switches: ShredProducesCloth=" + ShredProducesCloth
                + ", SalvageAmmoEnabled=" + SalvageAmmoEnabled
                + ", SalvageArmourAsShred=" + SalvageArmourAsShred
                + ", RemoveItemToBag=" + RemoveItemToBag
                + ", MoveIsReciprocal=" + MoveIsReciprocal
                + ", UnloadWeaponEnabled=" + UnloadWeaponEnabled
                + ", AnswerRefusalsOnScreen=" + AnswerRefusalsOnScreen
                + ", CapturedShredChain=" + CapturedShredChain
                + ", ReferenceShred=" + ReferenceShred);

        Console.WriteLine(
            "[INV] ROUND 34 — the four things a KOTK player can take off or shred, and the packet "
                + "each one was missing: (1) RemoveItem/MoveItem out of a loadout slot now ends "
                + "with a1 05 + 95 03 UnsetCharacterEquipmentSlot (ZoneInventoryActions."
                + "ReferenceUnequipDrag = " + ZoneInventoryActions.ReferenceUnequipDrag
                + ") — without it the server moved the plate into the bag and the client went on "
                + "wearing it; (2) a shred is refused BEFORE the client's "
                + "1,000/3,000 ms salvage bar instead of after it (ReferenceShred); (3) a dropped "
                + "item now carries its two Replication.CreateComponent packets (ZoneLoot."
                + "DroppedItemRePickup = " + ZoneLoot.DroppedItemRePickup
                + ") — the ClientInteractComponent is the [F] prompt, and without it a dropped "
                + "item is visible and unlootable; (4) a wardrobe pick may re-tint a looted item "
                + "but never re-model it (ZoneSkinGating.BackpackModelByDef = "
                + ZoneSkinGating.BackpackModelByDef
                + ") — the military backpack drew the small Mansport bag.");

        Console.WriteLine(
            "[INV] ROUND 35 — THE ROUND-34 \"NOT FIXABLE FROM THIS SIDE\" LINE WAS WRONG AND IS "
                + "WITHDRAWN. It said the worn KOTK cosmetics have no row in this client's "
                + "ItemIdUseOptionGroupId.txt. They have rows: 2552 / 2802 / 2284 / 3895 / 3875 / "
                + "2445 / 2261 / 1529 are group 4 (6 SalvageItem, 4 DropItem, 12 RemoveItem, "
                + "59, 60, 61, 88 SkinItem), 2253 / 2247 are group 63 (drop and remove, no "
                + "shred) and the hoodie 2889 is group 65 (group 4 plus HoodieUp/HoodieDown). "
                + "The claim came from a 44-row SUBSET of a 2,130-row sheet whose misses read as "
                + "\"no group\"; the whole sheet now ships in ClientUseOptionSheet "
                + "(FullUseOptionSheet=" + FullUseOptionSheet + "). Only the FISTS (85) and the "
                + "carrying container (3156) really have no row, and for both that is correct.");

        Console.WriteLine(
            "[INV] ROUND 35 — the reference capture settles it from the other end: in "
                + "ingest-admin-20260822-part1/packets_1119_53544.log the user DROPPED item guid "
                + "…03b4 (ad2b option 4, L5270) and SHREDDED …03b5 (option 6, L6679) and …03b7 "
                + "(option 6, L7216). Their ItemAdd rows L105/L109/L119 give definitions 2109, "
                + "2324 and 2323 = ITEM_CLASS 25003 trousers, 25008 gloves (the reference's 95 03 unset "
                + "equipment slot 2 = hands) and 25040 face wrap. All three are WORN WARDROBE "
                + "COSMETICS. So: clothes are droppable and shreddable on the reference wire, and now on "
                + "ours (ZoneItemUse.ClothesDropShred=" + ClothesDropShred + ", "
                + "ZoneLoadout.RedeclareItemsOnWorldEntry="
                + ZoneLoadout.RedeclareItemsOnWorldEntry + ").");

        Console.WriteLine(
            "[INV] ROUND 35 — the SECOND half, and the one that actually kept the menu blank: a "
                + "worn cosmetic needs a ClientUpdate.ItemAdd IN THE WORLD, because the context "
                + "menu's third condition is a positive count for its definition in "
                + "pcData+0xb8c8 (INVGATE M3). In the 19:53 session nine loadout occupants were "
                + "seeded and four were declared — the five missing ones were the clothing tiles, "
                + "skipped because the wardrobe had already declared them in the MENU, which the "
                + "client's world-entry rebuild throws away. RedeclareItemsOnWorldEntry re-states "
                + "every occupant across the transfer, ItemDelete then ItemAdd, the reference's own shape.");

        Console.WriteLine(
            "[INV] ROUND 35 — what is STILL client-local and not worth chasing: DRAGGING. ZERO "
                + "Container.MoveItem (c9 01) reached this server in the 19:53 session (9 window "
                + "opens, 3 ad2b, all drops) or the TS reference in refsessions/20260821-193623 "
                + "(9 window opens). The right-click menu is the path on this client, for clothes "
                + "as for everything else.");

        Console.WriteLine(
            "[INV] ROUND 35 — ground CLOTHING is a non-question for KOTK 2017: the ground set "
                + "(Data/kotk/kotk2017-ground-set.json, 30 distinct item ids) contains no "
                + "shirt, trousers or glove at all — the wearables on the floor are helmets, "
                + "vests and backpacks, and those already drop and shred. Retail KOTK dressed the "
                + "player from the wardrobe, not from a house. So \"drop/shred clothes\" can only "
                + "mean the worn ones, which is what this round serves.");
    }
}
