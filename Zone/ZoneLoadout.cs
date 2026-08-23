using System.Text.Json;
using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// Loadout_SetLoadoutSlots (<c>0x87 0x04</c>) — the character's loadout, which is the model behind
/// the hotbar, the "what is in my hands" question, and — the round-22 finding — the inventory
/// window's EQUIPPED panel and every drag target in it.
///
/// <para>
/// <b>Byte-proven.</b> The capture caught 15 of these, all 660 bytes, all the same shape
/// (<c>out/wave20260820/invdump/inventory_1118_s2c.txt</c>). Walked:
/// </para>
/// <code>
///   87 04 | u64 character_id | u32 loadout_id | u32 slot_count
///         | slot_count x { u32 hotbar_slot_id | u32 loadout_id | u32 slot_id
///                        | u32 item_definition_id | u64 loadout_item_guid
///                        | u8 unk_byte_1 | u32 unk_dword_1 }
///         | u32 current_slot_id
/// </code>
/// <para>
/// 2 + 8 + 4 + 4 + 22*29 + 4 = 660 for the captured packet.
/// </para>
///
/// <para>
/// <b>⚠️ ROUND 22 — THE ZERO-c2s DIAGNOSIS LIVES HERE.</b> On 2026-08-20 the player opened the
/// inventory window ten times with an item in the bag and the client sent NO
/// <c>Container.MoveItem</c>, <c>Items.RequestUseItem</c> or anything else inbound. The server log
/// shows what we sent: <c>&lt;- tunnel ch=0 zone opcode=0x87 51 bytes 8704...03000000...</c>
/// — <b>loadout id 3 with ONE slot in it</b>, the belt pouch. Three independent sources say that
/// is not a packet a KOTK client can build an inventory from:
/// </para>
/// <list type="number">
/// <item>The <b>capture</b> (law 1a): 660 bytes, <b>loadout id 17</b>, <b>22 slots</b> listed —
/// every slot of the loadout, empty ones included — and <c>currentSlotId 7</c> (FISTS).</item>
/// <item>The <b>client's own 2017 datasheet</b> <c>out/data_2017/LoadoutSlots.txt</c>: loadout 17
/// has exactly 22 rows and exactly the slot ids the capture lists
/// (1,2,4,5,7,10,11,12,13,14,16,25,27,28,29,38,40,41,43,45,47,48), with row 17/7 carrying
/// <c>ITEM_ID 85</c> and <c>ACTIVE_EQUIP_SLOT_ID 7</c> — the fists, exactly as the capture holds
/// them. Loadout 3 is the 2016 survival loadout and has a different slot set.</item>
/// <item>The <b>TS-1087 reference</b> (law 1b), click-proven for inventory drags on this client,
/// also lists EVERY slot of its loadout (<c>getLoadoutSlots()</c>, basefullcharacter.ts:1082 maps
/// over all of <c>LoadoutSlots.json</c>'s rows for the loadout id, not over the occupied ones).
/// It sends 24 slots, never 1.</item>
/// </list>
/// <para>
/// The client's EQUIPPED tiles come from the
/// <c>LoadoutSlotDefinitionDataSource</c> / <c>LoadoutSlotItemDataSource</c> join
/// (<c>out/inventory_ui_bindings_native_20260815.c</c>); with one slot declared there is one tile
/// and nowhere to drag anything TO, so no drag can complete and no <c>MoveItem</c> can be emitted.
/// Fixed by <see cref="UseKotkLoadout"/>.
/// </para>
///
/// <para>
/// <b>LAW 3 — this packet re-derives the character's wearable slots client-side.</b> Its self-apply
/// (<c>FUN_1405ca4f0</c>, out/setloadoutslots_selfapply_20260815.c) rebuilds every loadout-backed
/// WEARABLE slot from the client's own ClientItemDefinitions and STRIPS any whose MODEL_NAME is
/// empty. So it must never be the last visual writer in a burst: loadout FIRST,
/// <c>Equipment.SetCharacterEquipmentSlot</c> LAST.
/// </para>
/// </summary>
internal static class ZoneLoadout
{
    /// <summary>
    /// <b>OFF-SWITCH — the round-22 headline.</b> True (default): the loadout is the KOTK one the
    /// capture and the client's own 2017 datasheet both describe — id <see cref="KotkLoadoutId"/>,
    /// every slot listed, <c>currentSlotId</c> defaulting to FISTS. False restores round 21's
    /// packet exactly: loadout id 3, occupied slots only, <c>currentSlotId</c> straight from the
    /// session (0 at login). Flip it if the client stops accepting the loadout at all — the
    /// symptom would be the EQUIPPED panel going blank rather than getting fuller.
    /// </summary>
    internal const bool UseKotkLoadout = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): loadout slot 7 declares item 85 (<c>Weapon_Empty.adr</c>)
    /// so the hands are FISTS rather than nothing, which is what the capture holds in every one of
    /// its 15 loadout packets. No <c>ClientUpdate.ItemAdd</c> is sent for it — the capture does not
    /// send one either (item 85's guid <c>0x3000000000000304</c> predates both recorded sessions),
    /// and an ItemAdd for a weapon whose <c>PARAM1</c> is definition 12 would walk into law 5.
    /// False leaves slot 7 empty.
    /// </summary>
    internal const bool DeclareFistsSlot = true;

    /// <summary><c>LoadoutIds.CHARACTER</c> (enums.ts:443) — the 2016 survival loadout, and what
    /// this server sent until round 22.</summary>
    public const uint CharacterLoadoutId = ZoneInventory.CharacterLoadoutId;

    /// <summary>
    /// The KOTK battle-royale loadout. <b>Capture-proven</b>: every <c>8704</c> in
    /// <c>invdump/inventory_1118_s2c.txt</c> and <c>_1119_</c> carries 17, and the client's own
    /// <c>data_2017/LoadoutSlots.txt</c> has 22 rows for it.
    /// </summary>
    public const uint KotkLoadoutId = 17;

    /// <summary>Item 85, <c>Weapon_Empty.adr</c> — the fists.</summary>
    public const uint FistsItemDefinitionId = 85;

    /// <summary>
    /// <c>LoadoutSlots.FISTS</c> — the slot a bare-handed character's <c>currentLoadoutSlot</c>
    /// sits in, holding item 85.
    ///
    /// <para>
    /// <b>THE SLOT-7 TRAP.</b> Two unrelated numbering systems both use 7: LOADOUT slot 7 is
    /// FISTS, EQUIPMENT slot 7 is <c>RHand</c>. A picked-up rifle goes in loadout slot 1
    /// (<c>PRIMARY</c>) and RENDERS in equipment slot 7. The capture shows both at once.
    /// </para>
    /// </summary>
    public const uint FistsLoadoutSlot = 7;

    /// <summary>
    /// <b>ROUND 23 — CLICK-TEST ATTRIBUTION LEVER.</b> <c>H1Z1_LOADOUT_ID</c> overrides the
    /// loadout id on the wire with no rebuild. The EQUIPPED panel drew ZERO slot boxes in the
    /// 2026-08-20 21:16 session even though the 660 B <c>8704</c> was byte-identical to the
    /// capture, and the panel's tiles are built from the CLIENT'S OWN <c>LoadoutSlots.txt</c>
    /// rows of whatever loadout id this packet names — wire source NONE, per
    /// <c>out/inventory_ui_bindings_avm2_20260815.txt</c>, <c>updateLoadoutListData</c> (method
    /// 1519): "rows = LoadoutSlotDefinitionRow[] WHERE slotIsVisible, sorted by SlotDisplayIndex".
    /// So the id is the ONE server-side variable behind that panel, and a tester must be able to
    /// swing it between 17 and 3 in one session rather than one build.
    /// </summary>
    public static uint LoadoutIdOverride { get; } =
        uint.TryParse(Environment.GetEnvironmentVariable("H1Z1_LOADOUT_ID"), out uint fromEnv)
            && fromEnv != 0
                ? fromEnv
                : 0;

    /// <summary>The loadout id actually written on the wire.</summary>
    public static uint ActiveLoadoutId => LoadoutIdOverride != 0
        ? LoadoutIdOverride
        : UseKotkLoadout ? KotkLoadoutId : CharacterLoadoutId;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23.</b> True (default): <c>Loadout.SelectLoadout</c> (<c>87 02</c>,
    /// 6 bytes, <c>{ u32 loadoutId }</c>) goes out immediately BEFORE every
    /// <c>SetLoadoutSlots</c>, declaring which loadout is current before its contents arrive.
    ///
    /// <para>
    /// <b>Sources.</b> TS-1087 <c>loadout.ts:19-24</c> (<c>"Loadout.SelectLoadout", 0x8702,
    /// { loadoutId: uint32 }</c>) and the client's own loadout dispatcher
    /// <c>FUN_1405c9f60</c>, whose <c>case 2</c> is live and lands in <c>FUN_1405ca160</c> —
    /// which reads a u8 base, a s8 sub (gated <c>sub-1 &lt; 7</c>) and one u32, then calls the
    /// selection vcall <c>(*vtbl + 0x540)</c>. It is a NO-OP in the client when the id does not
    /// resolve, which is why it is safe to send unconditionally.
    /// </para>
    /// <para>
    /// <b>UNPROVEN</b>: the capture contains no <c>8702</c> (all 15 + 8 of its <c>0x87</c>
    /// packets are sub 04). This is source (b), the reference packer, not (a), the wire.
    /// </para>
    /// </summary>
    internal static readonly bool SendSelectLoadout = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 33 (default ON = the reference implementation's bytes). THE HEADLINE RISK OF THIS
    /// ROUND, and it reverts with one flip.</b>
    ///
    /// <para>
    /// True: <c>Loadout.SelectLoadout</c> (<c>87 02</c>) is sent <b>once per session</b> carrying
    /// the <b>current slot id</b> — the reference's L3250, <c>87 02 07 00 00 00</c>, the only one in a
    /// 50-second session that contains 52 <c>SetLoadoutSlots</c>. False: rounds 23-32 — one in
    /// front of every <c>SetLoadoutSlots</c> carrying <see cref="ActiveLoadoutId"/> (17).
    /// </para>
    /// <para>
    /// <b>Why it is a risk worth naming.</b> Round 23 added the packet to explain an EQUIPPED
    /// panel that drew its silhouette but no tile list, and the client's own handler
    /// (<c>FUN_1405ca160</c>) is a documented no-op for an id that does not resolve — so a value
    /// of 7 may simply do nothing where 17 did something. That reasoning was built on the
    /// reference packer (law-1 source b) because no capture had ever carried an <c>8702</c>. One
    /// now does, and law 1 puts the wire above the packer. If the EQUIPPED panel regresses at the
    /// click test, this switch is the first thing to turn off — and it is the ONLY change in this
    /// round that touches the byte-frozen login burst.
    /// </para>
    /// </summary>
    internal static readonly bool CapturedSelectLoadout = true;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23, UNPROVEN, DEFAULT ON.</b> True: <c>Command.SetProfile</c>
    /// (<c>09 0f 00</c>, <c>{ u32 profileId, u32 tab }</c>) is sent with
    /// <see cref="KotkProfileId"/> ahead of the loadout, so the client's active profile is the
    /// one its own <c>Loadouts.txt</c> ties to the loadout we are about to declare.
    ///
    /// <para>
    /// <b>Why this is here.</b> The client's <c>Loadouts.txt</c> (extracted from this very
    /// client, <c>out/data_2017/Loadouts.txt</c>) is a two-column table <c>ID ^ PROFILE_ID</c>:
    /// loadout <b>17 belongs to profile 4</b>, loadout 3 to profile 5. This server has never
    /// named a profile at all — <c>SendSelf</c> writes <c>profiles_count 0</c> and
    /// <c>current_profile 0</c> — while <c>Equipment.SetCharacterEquipment</c> says 5 and
    /// <c>SetCharacterEquipmentSlot</c> says 3 (both capture-matched, both cosmetic). A loadout
    /// whose profile the client never selected is the best remaining explanation for an EQUIPPED
    /// panel that draws its silhouette and its paper-doll gun slot but NO tile list.
    /// </para>
    /// <para>
    /// Layout from TS-1087 <c>command.ts</c> <c>"Command.SetProfile", 0x090f00,
    /// { profileId: uint32, tab: uint32 }</c>; registration
    /// <c>0x09/0x000f cCommandPacketIdSetProfile</c>. <b>UNPROVEN on the wire.</b>
    /// </para>
    /// </summary>
    internal static readonly bool SendKotkProfile = true;

    /// <summary>
    /// <c>Loadouts.txt</c> row <c>17 ^ 4</c> — the profile the client's own table ties the KOTK
    /// loadout to. 5 is loadout 3's (the 2016 survival profile).
    /// </summary>
    public const uint KotkProfileId = 4;

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 23, DEFAULT OFF.</b> True: after the full <c>8704</c> the server
    /// also sends one <c>Loadout.SetLoadoutSlot</c> (<c>87 05</c>) per OCCUPIED slot. That sub is
    /// the second documented client-side grid-rebuild trigger (<c>FUN_1405ca960</c> ->
    /// <c>FUN_1405ca780</c>, <c>out/inventory_ui_bindings_native_20260815.c</c>). It is OFF
    /// because nothing has ever measured it and a redundant per-slot burst is a real risk to a
    /// packet family that is currently byte-correct. It exists so the next click-test can try it
    /// without a code change.
    /// </summary>
    internal static readonly bool SendPerSlotLoadout = false;

    /// <summary>
    /// Every slot of loadout 17, in the capture's order (ascending). The primary source is the
    /// reference data tree's <c>LoadoutSlots.json</c>, which carries loadout 17's 22 rows; the
    /// literal below is the same list from the client's own <c>data_2017/LoadoutSlots.txt</c> and
    /// is used when the data tree is absent. The two were compared row for row.
    /// </summary>
    private static readonly uint[] KotkSlotsFallback =
        [1, 2, 4, 5, 7, 10, 11, 12, 13, 14, 16, 25, 27, 28, 29, 38, 40, 41, 43, 45, 47, 48];

    private static uint[]? _slots;

    /// <summary>The slot ids this loadout declares, ascending. Cached — it never changes.</summary>
    public static IReadOnlyList<uint> Slots => _slots ??= BuildSlots();

    private static uint[] BuildSlots()
    {
        uint loadoutId = ActiveLoadoutId;
        var found = new List<uint>();

        foreach (JsonElement row in GameData.LoadoutSlots)
        {
            if (!row.TryGetProperty("LOADOUT_ID", out JsonElement id)
                || !id.TryGetUInt32(out uint value) || value != loadoutId)
            {
                continue;
            }

            if (row.TryGetProperty("SLOT_ID", out JsonElement slot)
                && slot.TryGetUInt32(out uint slotId) && slotId != 0)
            {
                found.Add(slotId);
            }
        }

        if (found.Count == 0)
        {
            Console.WriteLine(
                $"[INV] ⚠️ LoadoutSlots.json has no rows for loadout {loadoutId} — falling back to "
                    + $"the client datasheet's literal list ({KotkSlotsFallback.Length} slots). "
                    + "Expected only on a machine with no reference data tree.");
            return KotkSlotsFallback;
        }

        found.Sort();
        return [.. found];
    }

    /// <summary>
    /// The whole loadout as the client should see it.
    ///
    /// <para>
    /// With <see cref="UseKotkLoadout"/> ON this is 660 bytes and it matches the capture byte for
    /// byte when the same occupants are fed in — asserted at boot by <see cref="SelfCheck"/>
    /// against the reference packer's own output
    /// (<c>tools/tsoracle/inventory/pack.js Loadout.SetLoadoutSlots/kotk</c>).
    /// </para>
    /// </summary>
    public static byte[] SetLoadoutSlots(ZoneSession session)
    {
        ZoneInventory.EnsureStarterLoadout(session);

        return Build(session.Character.CharacterId, session.Loadout, session.CurrentLoadoutSlot);
    }

    /// <summary>The writer proper, with no session — so the self-check can feed it the capture's
    /// own occupants and demand the capture's own bytes back.</summary>
    public static byte[] Build(
        ulong characterId,
        IReadOnlyDictionary<uint, InventoryItem> loadout,
        uint currentSlotId)
    {
        IReadOnlyList<uint> slots = UseKotkLoadout ? Slots : OccupiedOnly(loadout);

        uint loadoutId = ActiveLoadoutId;

        // The capture's currentSlotId is 7 (FISTS) for a character holding nothing. Round 21 sent
        // 0, which is not a slot of any loadout. 0 stays the answer when the KOTK loadout is
        // switched off, because that is the byte the frozen login burst used to carry.
        uint current = CurrentSlotFor(currentSlotId);

        var w = new PacketWriter(64 + (slots.Count * 32));
        w.WriteUInt8(0x87);
        w.WriteUInt8(0x04);                      // u8 sub — NOT followed by a 0x00

        w.WriteUInt64(characterId);              // character_id
        w.WriteUInt32(loadoutId);                // loadout_id

        w.WriteUInt32((uint)slots.Count);        // loadout_slot_data_count
        foreach (uint slot in slots)
        {
            loadout.TryGetValue(slot, out InventoryItem? item);

            WriteSlotElement(w, slot, loadoutId, item);
        }

        w.WriteUInt32(current);                  // current_slot_id

        return w.ToArray();
    }

    /// <summary>
    /// <b>ROUND 23 - the whole "make the EQUIPPED panel exist" burst, in client order.</b>
    ///
    /// <para>
    /// <c>Command.SetProfile</c> (which loadout table the client is allowed to read) -&gt;
    /// <c>Loadout.SelectLoadout</c> (which loadout of that table is current) -&gt;
    /// <c>Loadout.SetLoadoutSlots</c> (what is in it) -&gt; optionally one
    /// <c>Loadout.SetLoadoutSlot</c> per occupant. Each optional member has its own switch and
    /// each is a documented no-op in the client when it does not apply, so with all three off the
    /// burst degrades to exactly round 22's single packet.
    /// </para>
    /// </summary>
    public static List<byte[]> Burst(ZoneSession session)
    {
        var burst = new List<byte[]>(4);

        if (SendKotkProfile)
        {
            burst.Add(SetProfile(KotkProfileId));
        }

        // =========================================================================================
        //
        //  ROUND 33 — 87 02 IS NO LONGER UNPROVEN, AND BOTH THINGS WE GUESSED ABOUT IT WERE WRONG.
        //
        //  the reference implementation's ADMIN capture is the first wire that carries one:
        //  out\ingest-admin-20260822-part1\packets_1119_53544.log L3250, +15,736 ms,
        //  `87 02 07 00 00 00`. It is the ONLY 87 02 in a 50-second session that contains 52
        //  `87 04 SetLoadoutSlots`, and its u32 is 7 — while every one of those 52 SetLoadoutSlots
        //  declares loadoutId 17 and currentSlotId 7. So:
        //
        //    * the u32 the 1087 schema calls `loadoutId` carries the CURRENT SLOT on the reference wire (7,
        //      the fists), not the loadout id (17);
        //    * it is sent ONCE, right behind the burst that first puts something in the hand
        //      (L3240-3249: ItemDelete, SwitchFireMode, UnsetEquipmentSlot 7, ItemAdd the fists,
        //      SetLoadoutSlots, ability manager, SetEquipmentSlot 7, UninitAbility) — not in front
        //      of every loadout packet, which is what rounds 23-32 did.
        //
        //  See CapturedSelectLoadout. Its OFF row is exactly rounds 23-32.
        //
        // =========================================================================================
        if (SendSelectLoadout)
        {
#pragma warning disable CS0162 // const off-switch
            if (!CapturedSelectLoadout)
            {
                burst.Add(SelectLoadout(ActiveLoadoutId));
            }
            else if (!session.SelectLoadoutSent)
            {
                session.SelectLoadoutSent = true;
                burst.Add(SelectLoadout(CurrentSlotFor(session.CurrentLoadoutSlot)));

                Console.WriteLine(
                    $"[LOADOUT] {session.Remote}    Loadout.SelectLoadout 87 02 = "
                        + $"{CurrentSlotFor(session.CurrentLoadoutSlot)} (the CURRENT SLOT, the reference's "
                        + "value) sent ONCE this session — CapturedSelectLoadout; rounds 23-32 sent "
                        + $"{ActiveLoadoutId} in front of every SetLoadoutSlots");
            }
#pragma warning restore CS0162
        }

        burst.Add(SetLoadoutSlots(session));

        if (SendPerSlotLoadout)
        {
            foreach (KeyValuePair<uint, InventoryItem> occupant
                in session.Loadout.OrderBy(e => e.Key))
            {
                burst.Add(SetLoadoutSlot(session, occupant.Key, occupant.Value));
            }
        }

        return burst;
    }

    /// <summary>
    /// Loadout_SelectLoadout (<c>0x87 0x02</c>) - 6 bytes, <c>{ u32 loadoutId }</c>.
    /// TS-1087 <c>loadout.ts:19</c>; client handler <c>FUN_1405ca160</c> (dispatcher
    /// <c>FUN_1405c9f60</c> case 2), which reads u8 base + s8 sub + one u32 and then calls the
    /// loadout-selection vcall <c>(*vtbl + 0x540)</c>. See <see cref="SendSelectLoadout"/>.
    /// </summary>
    /// <summary>
    /// <b>ROUND 25 — <c>ReferenceData.ProfileDefinitions</c> (<c>17 03</c>), six bytes, count 0.</b>
    ///
    /// <para>
    /// The reference sends this in its <c>ClientIsReady</c> response, twice per session, and the
    /// bytes are <c>170300000000</c> — an EMPTY definition array. So does the retail SOE capture
    /// (see <c>out\wave20260821-r24\sendself-profile-report.md</c> §0: both oracles send
    /// <c>profiles = []</c>). We sent nothing at all, which is not the same thing: the client's
    /// profile-definition manager is left never-initialised rather than initialised-empty.
    /// </para>
    /// <para>
    /// It is six bytes and it is byte-identical to the oracle, so it is cheap; it is also the last
    /// packet in the reference's reference-data trio that this server can honestly produce.
    /// <c>ItemClassDefinitions</c> (3,786 B) and <c>ProjectileDefinitions</c> (5,876 B) carry real
    /// Just Survive content we have no KOTK equivalent for and are NOT faked here.
    /// </para>
    /// </summary>
    public static byte[] ProfileDefinitions()
    {
        var w = new PacketWriter(8);

        w.WriteUInt8(0x17);
        w.WriteUInt8(0x03);
        w.WriteUInt32(0);            // profiles: count 0

        return w.ToArray();
    }

    /// <summary>
    /// <b>OFF-SWITCH — ROUND 25.</b> True (default): the six-byte empty
    /// <c>ReferenceData.ProfileDefinitions</c> rides the ClientIsReady reply, as the reference's
    /// does. False: nothing is sent, which is every round up to 24.
    /// </summary>
    internal static readonly bool SendProfileDefinitions = true;

    public static byte[] SelectLoadout(uint loadoutId)
    {
        var w = new PacketWriter(8);

        w.WriteUInt8(0x87);
        w.WriteUInt8(0x02);          // u8 sub - the 0x87 family reads ONE byte (FUN_1405c9f60)
        w.WriteUInt32(loadoutId);

        return w.ToArray();
    }

    /// <summary>
    /// Command_SetProfile (<c>0x09 0x000f</c>) - 11 bytes, <c>{ u32 profileId, u32 tab }</c>.
    /// TS-1087 <c>command.ts</c> <c>0x090f00</c>; registration
    /// <c>0x09/0x000f cCommandPacketIdSetProfile</c>. The 0x09 family's sub is u16 LE.
    /// See <see cref="SendKotkProfile"/>.
    /// </summary>
    public static byte[] SetProfile(uint profileId)
    {
        var w = new PacketWriter(16);

        w.WriteUInt8(0x09);
        w.WriteUInt8(0x0f);
        w.WriteUInt8(0x00);          // u16 LE sub 0x000f
        w.WriteUInt32(profileId);
        w.WriteUInt32(0);            // tab

        return w.ToArray();
    }

    /// <summary>
    /// Loadout_SetLoadoutSlot (<c>0x87 0x05</c>) - one slot, not the whole loadout.
    /// TS-1087 <c>loadout.ts:54</c>: <c>{ characterId: u64, loadoutSlot: loadoutSlotData,
    /// currentSlotId: u32 }</c>, where <c>loadoutSlotData</c> is the same 29-byte element
    /// <see cref="Build"/> writes. OFF by default - see <see cref="SendPerSlotLoadout"/>.
    /// </summary>
    public static byte[] SetLoadoutSlot(ZoneSession session, uint slot, InventoryItem item)
    {
        var w = new PacketWriter(48);

        w.WriteUInt8(0x87);
        w.WriteUInt8(0x05);

        w.WriteUInt64(session.Character.CharacterId);
        WriteSlotElement(w, slot, ActiveLoadoutId, item);
        w.WriteUInt32(CurrentSlotFor(session.CurrentLoadoutSlot));

        return w.ToArray();
    }

    /// <summary>
    /// How many tiles the EQUIPPED panel will draw for the loadout this server declares.
    ///
    /// <para>
    /// <b>It is a client-side number and the server can only predict it</b>, but predicting it is
    /// the point: the panel's rows are the CLIENT's own <c>LoadoutSlots</c> rows for the current
    /// loadout <c>WHERE FLAG_IS_VISIBLE</c>, sorted by <c>DISPLAY_INDEX</c>
    /// (<c>updateLoadoutListData</c>, InventoryWindow.gfx method 1519 - wire source NONE).
    /// Loadout 17 has <b>18</b> such rows and <c>InventoryWindow.gfx</c> declares exactly
    /// eighteen renderers, <c>loadoutItem_1..18</c> - two independent sources agreeing, which is
    /// the strongest evidence that 17 is the loadout this UI was authored for. Loadout 3 has 15.
    /// </para>
    /// <para>
    /// Logging it turns "the EQUIPPED panel looks wrong" into "the server said 18 and the
    /// screenshot has N", which is a measurement instead of an impression.
    /// </para>
    /// </summary>
    public static IReadOnlyList<(uint Slot, int DisplayIndex)> VisibleTiles =>
        _visibleTiles ??= BuildVisibleTiles();

    private static (uint Slot, int DisplayIndex)[]? _visibleTiles;

    private static (uint Slot, int DisplayIndex)[] BuildVisibleTiles()
    {
        uint loadoutId = ActiveLoadoutId;
        var tiles = new List<(uint Slot, int DisplayIndex)>();

        foreach (JsonElement row in GameData.LoadoutSlots)
        {
            if (!row.TryGetProperty("LOADOUT_ID", out JsonElement id)
                || !id.TryGetUInt32(out uint value) || value != loadoutId)
            {
                continue;
            }

            if (!row.TryGetProperty("FLAG_IS_VISIBLE", out JsonElement visible)
                || !visible.TryGetInt32(out int isVisible) || isVisible == 0)
            {
                continue;
            }

            uint slotId = row.TryGetProperty("SLOT_ID", out JsonElement slot)
                && slot.TryGetUInt32(out uint parsed) ? parsed : 0;

            int display = row.TryGetProperty("DISPLAY_INDEX", out JsonElement order)
                && order.TryGetInt32(out int index) ? index : 0;

            if (slotId != 0)
            {
                tiles.Add((slotId, display));
            }
        }

        return [.. tiles.OrderBy(t => t.DisplayIndex)];
    }

    /// <summary>The capture's 29-byte loadout slot element. Shared by <c>8704</c> and
    /// <c>8705</c> so the two can never drift.</summary>
    private static void WriteSlotElement(
        PacketWriter w, uint slot, uint loadoutId, InventoryItem? item)
    {
        w.WriteUInt32(slot);                          //   hotbar_slot_id = slot id
        w.WriteUInt32(loadoutId);                     //   loadout_id_1
        w.WriteUInt32(slot);                          //   slot_id
        w.WriteUInt32(item?.ItemDefinitionId ?? 0);   //   item_def_id1
        w.WriteUInt64(item?.Guid ?? 0);               //   loadout_item_guid - MUST be the guid
                                                      //   the ItemAdd used, or the client
                                                      //   resolves this slot to an item it has
                                                      //   never been given
        w.WriteUInt8(255);                            //   unk_byte_1 - the reference's 0xff
        w.WriteUInt32(slot);                          //   unk_dword_1 = slot id
    }

    /// <summary>The capture's <c>currentSlotId</c> rule: 7 (FISTS) for a character holding
    /// nothing, never 0 - 0 is not a slot of any loadout.</summary>
    private static uint CurrentSlotFor(uint currentSlotId) =>
        UseKotkLoadout && currentSlotId == 0 ? FistsLoadoutSlot : currentSlotId;

    /// <summary>Round 21's shape: only the slots that hold something, ascending.</summary>
    private static uint[] OccupiedOnly(IReadOnlyDictionary<uint, InventoryItem> loadout)
    {
        var slots = new List<uint>(loadout.Keys);
        slots.Sort();
        return [.. slots];
    }

    // ---- boot self-check --------------------------------------------------------------------

    /// <summary>
    /// Demands the capture's own 660 bytes back out of this writer when it is fed the capture's
    /// own characterId, slot table and occupants. The expected hex is the reference packer's
    /// output (<c>node tools/tsoracle/inventory/pack.js Loadout.SetLoadoutSlots/kotk</c>) and it
    /// is character-for-character what the captured reference server put on the wire.
    /// </summary>
    public static void SelfCheck()
    {
        const ulong Character = 0x6193c0ac0eff7a36UL;

        var loadout = new Dictionary<uint, InventoryItem>
        {
            [7] = new()
            {
                ItemDefinitionId = 85,
                Guid = 0x3000000000000304UL,
                ContainerSlotId = 7,
                Count = 1,
            },
            [10] = new()
            {
                ItemDefinitionId = 2088,
                Guid = 0x3000000000037af4UL,
                ContainerSlotId = 10,
                Count = 1,
            },
        };

        byte[] packet = Build(Character, loadout, FistsLoadoutSlot);
        string hex = Convert.ToHexString(packet).ToLowerInvariant();

        bool ok = UseKotkLoadout
            ? hex == CaptureSetLoadoutSlotsHex
            : packet.Length == 2 + 8 + 4 + 4 + (loadout.Count * 29) + 4;

        Console.WriteLine(
            $"[INV] loadout self-check {(ok ? "OK" : "⚠️ MISMATCH")} — SetLoadoutSlots "
                + $"{packet.Length} B, loadout id {ActiveLoadoutId}, {Slots.Count} slot(s) declared, "
                + $"UseKotkLoadout={UseKotkLoadout}, DeclareFistsSlot={DeclareFistsSlot}"
                + (ok
                    ? UseKotkLoadout
                        ? " — byte-identical to the capture's 660 B 8704 (and to the TS packer)"
                        : " — round-21 occupied-only shape"
                    : $"\n         ours {hex}\n         want {CaptureSetLoadoutSlotsHex}"));

        // ROUND 23 — THE EQUIPPED-PANEL PREDICTION. The tile list is client-local
        // (LoadoutSlots rows of the CURRENT loadout WHERE FLAG_IS_VISIBLE, sorted by
        // DISPLAY_INDEX — InventoryWindow.gfx updateLoadoutListData, method 1519). Printing the
        // number the client SHOULD draw is the only way a screenshot can falsify this packet.
        IReadOnlyList<(uint Slot, int DisplayIndex)> tiles = VisibleTiles;

        Console.WriteLine(
            $"[INV] EQUIPPED panel prediction — loadout {ActiveLoadoutId} declares {tiles.Count} "
                + $"VISIBLE slot(s), so the panel must draw {tiles.Count} slot box(es) in this "
                + $"order: {string.Join(", ", tiles.Select(t => t.Slot))}"
                + (tiles.Count == 0
                    ? "  ⚠️ ZERO — this loadout id has no visible rows and the panel WILL be "
                        + "empty. Set H1Z1_LOADOUT_ID to one that does."
                    : $"  (InventoryWindow.gfx has 18 renderers, loadoutItem_1..18; "
                        + $"loadout 17 = 18 tiles, loadout 3 = 15)")
                + $"  SendSelectLoadout={SendSelectLoadout}, SendKotkProfile={SendKotkProfile}"
                + $" (profile {KotkProfileId}), SendPerSlotLoadout={SendPerSlotLoadout}"
                + (LoadoutIdOverride != 0
                    ? $", H1Z1_LOADOUT_ID={LoadoutIdOverride} OVERRIDE ACTIVE"
                    : string.Empty));
    }

    // ---- ROUND 27 - THE RETAIL STARTER KIT ----------------------------------------------------

    /// <summary>
    /// <b>OFF-SWITCH - ROUND 27, and the headline of this round.</b> True (default): a player
    /// arrives in the world wearing the reference's COSMETICS AND NOTHING ELSE - empty hands (the fists,
    /// <c>Weapon_Empty.adr</c>, in equipment slot 7), no backpack on the reference's back, no body armour on
    /// the reference's chest. False restores rounds 22-26: the login outfit's M16A4 welded into the reference's right
    /// hand, the Mansport backpack on equipment slot 10, whatever armour the wardrobe last picked
    /// on equipment slot 100, and all three projected into the loadout on top of that.
    ///
    /// <para>
    /// <b>The user, verbatim (2026-08-21):</b> <i>"I shouldn't be running around holding a gun and
    /// armour and a backpack though, it's not correct like retail."</i> He is right, and the
    /// reference implementation capture says so in bytes.
    /// </para>
    ///
    /// <para>
    /// <b>Evidence 1 - the reference implementation's server, at the reference player's spawn.</b>
    /// <c>out\wave20260820\invdump\inventory_1119_s2c.txt</c> is the in-world conversation. Its
    /// first burst builds the loadout one <c>ItemAdd</c> + <c>8704</c> pair at a time and ends at
    /// [85] with exactly eight occupied slots:
    /// </para>
    /// <code>
    ///   loadout  7 = 85    Weapon_Empty      the FISTS
    ///   loadout 10 = 2088  chest             cosmetic
    ///   loadout 13 = 3711  feet              cosmetic
    ///   loadout 14 = 2177  legs              cosmetic
    ///   loadout 16 = 2324  hands             cosmetic
    ///   loadout 25 = 1529  belt pouch
    ///   loadout 40 = 2423  bandage           ConsumeItem1
    ///   loadout 43 = 3156  the carrier       (4 x 2423 inside it, [87])
    /// </code>
    /// <para>
    /// <b>No slot 12 (back), no slot 38 (armour), no weapon slot at all</b>, and the
    /// <c>0x9501</c> that closes the burst ([89], 683 B) attaches five slots and five meshes:
    /// </para>
    /// <code>
    ///   equipment 2 SurvivorFemale_Hands_Gloves_Fingerless.adr
    ///   equipment 3 SurvivorFemale_Chest_Shirt_TintTshirt.adr
    ///   equipment 4 SurvivorFemale_Legs_Pants_StraightLeg.adr
    ///   equipment 5 SurvivorFemale_Feet_Jeds.adr
    ///   equipment 7 Weapon_Empty.adr            &lt;- THE HANDS, and they are EMPTY
    /// </code>
    ///
    /// <para>
    /// <b>Evidence 2 - the client's own datasheet says the carrier CANNOT render.</b>
    /// <c>out\data_2017\LoadoutSlots.txt</c>, loadout 17, column <c>EQUIP_SLOT_ID</c>:
    /// slot 11 -&gt; 1 (Head), 10 -&gt; 3 (Chest), 14 -&gt; 4 (Legs), 13 -&gt; 5 (Feet),
    /// 16 -&gt; 2 (Hands), 28 -&gt; 28 (Face), 29 -&gt; 29 (Eyes), 25 -&gt; 11 (belt),
    /// <b>12 -&gt; 10 (Back)</b>, <b>38 -&gt; 100 (body armour)</b> - and
    /// <b>43 -&gt; 0</b>. The carrying container has NO equipment slot, so no mesh of it can ever
    /// hang on the body: it is a container and a tile, never a backpack. That is why the reference implementation's
    /// capture sends no <c>0x9502</c> for item 3156 and why nothing here has to hide it. The two
    /// rows that DO render a bag and a vest are 12 and 38, and they are the two this switch
    /// refuses to fill at spawn.
    /// </para>
    ///
    /// <para>
    /// <b>Evidence 3 - what we were actually sending.</b> The 2026-08-21 21:21 session
    /// (<c>out\wave20260821-r27\starter-loadout\z1-server-2121.txt</c>) L602:
    /// <c>slot 10 item 1355 "Survivor&lt;g&gt;_Back_Backpack_Mansport_Tintable.adr"</c>,
    /// <c>slot 7 item 68 "Weapon_M16A4_3P.adr"</c>,
    /// <c>slot 100 item 2477 "Survivor&lt;g&gt;_Armor_Kevlar_Military.adr"</c> - and L2014
    /// <c>starter loadout seeded ... worn 1355@12 ... worn 2477@38</c>. The recording agrees:
    /// <c>out\wave20260821-r26\click-visual\frames\f_0120.jpg</c> and <c>f_0400.jpg</c> show an
    /// olive military pack and a green kevlar vest on a character in pink scrubs.
    /// </para>
    ///
    /// <para>
    /// <b>What this switch does NOT touch.</b> The MENU. Slots 10 and 100 are real wardrobe
    /// categories (<c>ZoneWardrobe.SlotIdByItemClass</c> 25004 -&gt; back, 25041 -&gt; bodyarmor),
    /// exactly as retail KOTK sold backpack and armour SKINS - a skin you have chosen, applied to
    /// the pack or the plate you LOOT. So the pick keeps being recorded, the wardrobe preview
    /// keeps wearing it, and only the character who has left the menu for the world is stripped
    /// back to cosmetics + fists.
    /// </para>
    /// </summary>
    internal const bool RetailStarterKit = true;

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): a HELMET picked in the wardrobe's head category is
    /// loot-only too - it is armour with a different mesh - so it comes off with the vest at
    /// world entry while an ordinary hat stays on. Recognised by mesh name
    /// (<c>..._Head_Helmet_...</c>), because head cosmetics and head armour share equipment slot 1
    /// and there is no other column that separates them. Weaker evidence than the two loot-only
    /// SLOTS, hence its own switch: the reference implementation's capture wore no head item at spawn at all, so it
    /// neither confirms nor denies this one.
    /// </summary>
    internal const bool RetailStarterKitDropsHelmets = true;

    /// <summary>
    /// The EQUIPMENT slots a retail KOTK player does not arrive wearing: <b>10</b> = Back (the
    /// backpack), <b>100</b> = body armour. Both are looted in-match. From
    /// <c>data_2017/LoadoutSlots.txt</c>'s <c>EQUIP_SLOT_ID</c> column for loadout 17 and from the
    /// reference implementation spawn <c>0x9501</c>, which carries neither.
    /// </summary>
    internal static readonly uint[] LootOnlyEquipmentSlots = [10, 100];

    /// <summary>
    /// The LOADOUT slots behind them - 12 (-&gt; equipment 10, the back) and 38 (-&gt; equipment
    /// 100, the armour). A looted pack or vest still lands here through the normal grant path;
    /// what <see cref="RetailStarterKit"/> stops is the COSMETIC PROJECTION filling them at spawn.
    /// </summary>
    internal static readonly uint[] LootOnlyLoadoutSlots = [12, 38];

    /// <summary><c>EquipmentSlots.RHand</c> - the hands. Loadout 7 (FISTS) renders here; so does a
    /// drawn rifle. See the slot-7 trap on <see cref="FistsLoadoutSlot"/>.</summary>
    internal const uint FistsEquipmentSlot = 7;

    /// <summary>Item 85's mesh, and the only thing a retail spawn has in its hands. the reference implementation's
    /// <c>0x9501</c> attaches this exact string to equipment slot 7.</summary>
    internal const string FistsModelName = "Weapon_Empty.adr";

    /// <summary>True for an equipment slot a retail spawn must not be wearing.</summary>
    internal static bool IsLootOnlyEquipmentSlot(uint slot) =>
        RetailStarterKit && Array.IndexOf(LootOnlyEquipmentSlots, slot) >= 0;

    /// <summary>True for a loadout slot the cosmetic projection must leave empty.</summary>
    internal static bool IsLootOnlyLoadoutSlot(uint slot) =>
        RetailStarterKit && Array.IndexOf(LootOnlyLoadoutSlots, slot) >= 0;

    /// <summary>
    /// A helmet is armour wearing a hat's equipment slot.
    ///
    /// <para>
    /// <b>ROUND 29 - THE UNICORN ESCAPED THIS TEST.</b> It matched <c>_Helmet</c> only, and the
    /// user's saved head pick 3440 "Black Unicorn Full Helmet" renders
    /// <c>Survivor&lt;gender&gt;_Head_Mask_Unicorn.adr</c> - no <c>_Helmet</c> anywhere in the
    /// string - so the 12:05 world-entry <c>0x9501</c> (L1654) still carried slot 1 = 3440 while
    /// the <c>[KIT]</c> line (L1652) reported removing only the vest and the pack. The test now
    /// asks the DATASHEET first (<c>IS_ARMOR</c> = 1 for all 58 head-class helmets, 0 for every
    /// hat) and falls back to a mesh test that covers <c>_Head_Mask_*</c> as well as
    /// <c>_Head_Helmet*</c>. See <see cref="ZoneSkinGating.IsHelmetClass"/>.
    /// </para>
    /// </summary>
    internal static bool IsHelmetMesh(string modelName) =>
        RetailStarterKitDropsHelmets
            && (modelName.Contains("_Helmet", StringComparison.OrdinalIgnoreCase)
                || (ZoneSkinGating.PreviewOnlySkinsGated
                    && ZoneSkinGating.IsHelmetMeshName(modelName)));

    /// <summary>Item-aware form of <see cref="IsHelmetMesh"/>: the sheet's <c>IS_ARMOR</c> column
    /// decides, and the mesh only answers for an id with no row.</summary>
    internal static bool IsHelmetItem(uint itemDefinitionId, string modelName) =>
        RetailStarterKitDropsHelmets
            && (ZoneSkinGating.PreviewOnlySkinsGated
                ? ZoneSkinGating.IsHelmetClass(itemDefinitionId, modelName)
                : IsHelmetMesh(modelName));

    /// <summary>How many attachments this switch has taken off characters. Boot/log accounting
    /// only.</summary>
    public static int RetailStarterKitStrips { get; private set; }

    /// <summary>
    /// Strips a session's outfit back to what a retail KOTK player drops in wearing: cosmetics,
    /// and the fists in equipment slot 7.
    ///
    /// <para>
    /// Runs at WORLD ENTRY (see <see cref="SetLoadoutSlotsBurst"/>'s <c>worldEntry</c>), before
    /// <c>ZoneInventory.EnsureStarterLoadout</c> projects the outfit into the loadout and before
    /// <c>ZoneCharacterEquipment.BuildAndRecord(session, "world entry")</c> puts it on the wire -
    /// the same burst, in that order, so one call covers both the model and the picture. It is
    /// deliberately NOT run on the Tab bundle: by then the player may be holding a rifle he
    /// looted, and emptying the reference's hands every time he opens the reference's inventory would be a worse bug than
    /// the one this fixes.
    /// </para>
    ///
    /// <para>Idempotent: a second call on an already-retail outfit changes nothing and logs
    /// nothing.</para>
    /// </summary>
    public static int ApplyRetailStarterKit(ZoneSession session, string reason)
    {
#pragma warning disable CS0162 // const off-switch
        if (!RetailStarterKit)
        {
            return 0;
        }
#pragma warning restore CS0162

        var removed = new List<string>();

        for (int i = session.Outfit.Count - 1; i >= 0; i--)
        {
            EquipmentAttachment worn = session.Outfit[i];

            if (IsLootOnlyEquipmentSlot(worn.Slot))
            {
                removed.Add(
                    $"{worn.ItemDefinitionId} \"{worn.ModelName}\" off equipment slot {worn.Slot} "
                        + $"({(worn.Slot == 100 ? "body armour" : "the backpack")} is LOOT)");
                session.Outfit.RemoveAt(i);
                continue;
            }

            if (IsHelmetItem(worn.ItemDefinitionId, worn.ModelName))
            {
                removed.Add(
                    $"{worn.ItemDefinitionId} \"{worn.ModelName}\" off equipment slot {worn.Slot} "
                        + "(a helmet is armour, and armour is LOOT)");
                session.Outfit.RemoveAt(i);
            }
        }

        // The hands. the reference implementation's spawn 0x9501 attaches Weapon_Empty.adr to equipment slot 7 with
        // the FISTS' own guid, so this replaces the row in place rather than deleting it - the
        // character must have hands, they must simply be empty.
        int hand = session.Outfit.FindIndex(a => a.Slot == FistsEquipmentSlot);

        if (hand >= 0 && session.Outfit[hand].ModelName != FistsModelName)
        {
            removed.Add(
                $"{session.Outfit[hand].ItemDefinitionId} \"{session.Outfit[hand].ModelName}\" out "
                    + "of the hands (a retail spawn drops with FISTS)");
        }

        if (hand >= 0)
        {
            session.Outfit[hand] = FistsAttachment(session);
        }
        else
        {
            session.Outfit.Add(FistsAttachment(session));
            removed.Add("fists ADDED to equipment slot 7 (the outfit had no hands at all)");
        }

        // The loadout is projected FROM the outfit, so it has to be seeded after the strip. This
        // is idempotent (StarterLoadoutSeeded) and is the call DeclareItems would make anyway.
        ZoneInventory.EnsureStarterLoadout(session);

        // ...and now that the fists have a loadout guid, the equipment row can carry it, exactly
        // as the capture's does (0x9501 slot 7 guid == 8704 slot 7 guid == 0x3000000000000304).
        hand = session.Outfit.FindIndex(a => a.Slot == FistsEquipmentSlot);

        if (hand >= 0)
        {
            session.Outfit[hand] = FistsAttachment(session);
        }

        if (removed.Count == 0)
        {
            return 0;
        }

        RetailStarterKitStrips += removed.Count;

        Console.WriteLine(
            $"[KIT] {session.Remote}    RETAIL STARTER KIT ({reason}) - {removed.Count} change(s): "
                + string.Join("; ", removed)
                + $". The player drops in wearing cosmetics only, {session.Outfit.Count} "
                + "attachment(s), fists in equipment slot 7 - the reference implementation's capture spawn "
                + "(invdump/inventory_1119_s2c.txt [85]/[89]) to the slot.");

        return removed.Count;
    }

    /// <summary>
    /// The EQUIPMENT slot a loadout slot renders in, read from the datasheet's own
    /// <c>EQUIP_SLOT_ID</c> column rather than from a table in this file. 0 means "renders
    /// nowhere" - which is the answer for slot 43, the carrying container, and is the whole
    /// reason a KOTK carrier is not a visible backpack.
    /// </summary>
    public static uint EquipmentSlotForLoadoutSlot(uint loadoutSlot)
    {
        uint loadoutId = ActiveLoadoutId;

        foreach (JsonElement row in GameData.LoadoutSlots)
        {
            if (row.TryGetProperty("LOADOUT_ID", out JsonElement id)
                && id.TryGetUInt32(out uint value) && value == loadoutId
                && row.TryGetProperty("SLOT_ID", out JsonElement slot)
                && slot.TryGetUInt32(out uint slotId) && slotId == loadoutSlot
                && row.TryGetProperty("EQUIP_SLOT_ID", out JsonElement equip)
                && equip.TryGetUInt32(out uint equipSlot))
            {
                return equipSlot;
            }
        }

        return 0;
    }

    /// <summary>
    /// ROUND 27 - the retail starter kit's assertions, shared by <c>--selftest-inventory</c> and
    /// <c>--selftest-match</c>. Runs against a THROWAWAY copy of the session's outfit so a caller
    /// can assert on a live session without dressing or undressing it.
    /// </summary>
    public static int SelfTestRetailStarterKit(ZoneSession session)
    {
        int failures = 0;

        // 1. The datasheet, not this file, is what says which loadout slots render a bag and a
        //    vest - and that the carrier renders nothing at all.
        uint back = EquipmentSlotForLoadoutSlot(12);
        uint armour = EquipmentSlotForLoadoutSlot(38);
        uint carrier = EquipmentSlotForLoadoutSlot(ZoneInventory.ContainerLoadoutSlotId);

        failures += Check(
            back == 10 && armour == 100,
            "KIT: the two loot-only loadout slots are the ones the client's own LoadoutSlots "
                + "EQUIP_SLOT_ID column maps to the back and the armour",
            $"loadout 12 -> equipment {back} (expected 10), loadout 38 -> equipment {armour} "
                + "(expected 100)");

        failures += Check(
            carrier == 0,
            $"KIT: the carrying container (loadout {ZoneInventory.ContainerLoadoutSlotId}, item "
                + $"{ZoneInventory.ContainerItemDefinitionId}) has NO equipment slot, so it can "
                + "never draw a backpack on the body",
            $"EQUIP_SLOT_ID {carrier} — the reference implementation's capture accordingly sends no 0x9502 for it");

        // 2. A world entry leaves cosmetics + fists and nothing else.
        ApplyRetailStarterKit(session, "selftest");

        var wornSlots = new List<uint>();
        foreach (EquipmentAttachment worn in session.Outfit)
        {
            wornSlots.Add(worn.Slot);
        }

        failures += Check(
            !wornSlots.Contains(10) && !wornSlots.Contains(100),
            "KIT: after world entry the character wears NO backpack (equipment 10) and NO body "
                + "armour (equipment 100)",
            $"equipment slot(s) worn: {string.Join(", ", wornSlots)}");

        int hand = session.Outfit.FindIndex(a => a.Slot == FistsEquipmentSlot);

        failures += Check(
            hand >= 0 && session.Outfit[hand].ModelName == FistsModelName,
            $"KIT: equipment slot {FistsEquipmentSlot} holds {FistsModelName} — the hands are "
                + "EMPTY, exactly as the reference implementation's spawn 0x9501 has them",
            hand >= 0
                ? $"item {session.Outfit[hand].ItemDefinitionId} \"{session.Outfit[hand].ModelName}\""
                    + $" guid 0x{session.Outfit[hand].ItemGuid:x16}"
                : "NO HAND ATTACHMENT AT ALL");

        failures += Check(
            hand >= 0
                && session.Loadout.TryGetValue(FistsLoadoutSlot, out InventoryItem? fists)
                && fists is not null
                && session.Outfit[hand].ItemGuid == fists.Guid,
            "KIT: the hands' equipment guid IS the fists' loadout guid (capture: 0x9501 slot 7 == "
                + "8704 slot 7 == 0x3000000000000304)",
            hand >= 0 ? $"0x{session.Outfit[hand].ItemGuid:x16}" : "-");

        // 3. The loadout the gates read must still be the full 22-slot KOTK one, and must not
        //    have grown a cosmetic bag or vest.
        failures += Check(
            !session.Loadout.ContainsKey(12) && !session.Loadout.ContainsKey(38),
            "KIT: the loadout leaves 12 (back) and 38 (armour) EMPTY at spawn, as the reference implementation's "
                + "capture does",
            $"{session.Loadout.Count} occupant(s): "
                + string.Join(", ", session.Loadout.Select(o => $"{o.Value.ItemDefinitionId}@{o.Key}")));

        failures += Check(
            session.Loadout.ContainsKey(ZoneInventory.ContainerLoadoutSlotId)
                && session.Loadout.ContainsKey(FistsLoadoutSlot),
            "KIT: the carrier and the fists are still there — the inventory gate needs both",
            $"carrier@{ZoneInventory.ContainerLoadoutSlotId}="
                + $"{session.Loadout.GetValueOrDefault(ZoneInventory.ContainerLoadoutSlotId)?.ItemDefinitionId}, "
                + $"fists@{FistsLoadoutSlot}="
                + $"{session.Loadout.GetValueOrDefault(FistsLoadoutSlot)?.ItemDefinitionId}");

        byte[] loadout = SetLoadoutSlots(session);
        int expected = 2 + 8 + 4 + 4 + (Slots.Count * 29) + 4;

        failures += Check(
            loadout.Length == expected && Slots.Count == 22,
            "KIT: the retail kit did not shrink the packet — all 22 slots are still declared, so "
                + "the EQUIPPED panel still has 22 places to drop something",
            $"{loadout.Length} B, {Slots.Count} slot(s)");

        // 4. Nothing the player is wearing may be a weapon.
        var weapons = new List<string>();
        foreach (EquipmentAttachment worn in session.Outfit)
        {
            if (worn.ItemDefinitionId != FistsItemDefinitionId
                && ZoneInventory.IsWeapon(worn.ItemDefinitionId))
            {
                weapons.Add($"{worn.ItemDefinitionId}@{worn.Slot} \"{worn.ModelName}\"");
            }
        }

        failures += Check(
            weapons.Count == 0,
            "KIT: no weapon is worn at spawn — the player loots the reference's first gun",
            weapons.Count == 0 ? "clean" : string.Join(", ", weapons));

        return failures;
    }

    /// <summary>
    /// The empty-hands attachment: item 85, <c>Weapon_Empty.adr</c>, no appearance row (the fists
    /// have no shader group and the capture sends none), tint alias <c>"Default"</c> as the
    /// capture does, and the FISTS' own loadout guid once one has been minted.
    /// </summary>
    internal static EquipmentAttachment FistsAttachment(ZoneSession session)
    {
        ulong guid =
            session.Loadout.TryGetValue(FistsLoadoutSlot, out InventoryItem? fists)
                && fists is not null
                    ? fists.Guid
                    : 0;

        return new EquipmentAttachment(
            FistsEquipmentSlot, FistsItemDefinitionId, 0, FistsModelName, "Default", guid);
    }

    // ---- ROUND 26 - THE TAB FLASH: every guid in this packet must EXIST on the client ---------

    /// <summary>
    /// <b>OFF-SWITCH - ROUND 26.</b> True (default): before this server declares a loadout, it
    /// declares the ITEMS that loadout names, with one <c>ClientUpdate.ItemAdd</c>
    /// (<c>11 02</c>) per occupant the client has not already been handed. False restores rounds
    /// 21-25, where the projected apparel rows named guids the client had never seen.
    ///
    /// <para>
    /// <b>The reference's invariant, measured.</b> In
    /// <c>out\refsessions\20260821-193623\packets.log</c> the login <c>87 04</c>
    /// (19:36:57.497, 718 B, loadout 3, 24 slots) names thirteen occupied slots, and
    /// <b>every one of their thirteen guids already appears inside the
    /// <c>SendSelfToClient</c> sent two seconds earlier</b> - at two offsets each: once in the
    /// flat <c>items1</c> array near the head of the packet (offsets 326 / 594 / 724 / 787 /
    /// 1165 / 1291 ...) and once in its <c>loadoutSlots</c> tail (19729 / 19816 / 19845 / 19874 /
    /// 19903 ...). The five synthetic ones are literally
    /// <c>0x5000000000000000 | itemDefinitionId</c> (2778 -> <c>...0ada</c>, 2889 ->
    /// <c>...0b49</c>, 2284 -> <c>...08ec</c>, 2253 -> <c>...08cd</c>, 2477 -> <c>...09ad</c>),
    /// which is that server minting a guid for a loadout-only row and then still shipping the
    /// row. Afterwards it keeps the invariant with <c>ItemAdd</c>: 96 of them in eight minutes,
    /// and its <c>Loadout.SelectSlot</c> burst is <c>ItemDelete -> ItemAdd -> SetLoadoutSlots</c>
    /// precisely so the guid exists before the slot names it.
    /// </para>
    /// <para>
    /// <b>Ours did not.</b> <c>ZoneSendSelf</c> writes <c>items1_count = 0</c> (its
    /// <c>SendRifleAsOwnedItem</c> is documented "MUST STAY false"), and
    /// <c>ZoneInventory.EnsureStarterLoadout</c> mints guids for the projected worn apparel
    /// (<c>ProjectWornIntoLoadout</c>) that no packet ever declared. So the 660-byte <c>87 04</c>
    /// pointed four apparel slots and the carrier at rows the client's flat item store
    /// (<c>pcData+0xb8c8</c>) does not contain. That does NOT actually strip anything - see
    /// <c>ZoneCharacterEquipment.LoadoutSelfApplyStrips</c>, which is where round 23's premise is
    /// falsified - but it is the one structural difference between our packet and the
    /// reference's, and it is what makes the EQUIPPED panel's <c>LoadoutSlotItemDataSource</c>
    /// join find nothing.
    /// </para>
    /// <para>
    /// The <c>ItemAdd</c> used is <see cref="ZoneInventory.ItemAddEquipped"/> - container guid
    /// <c>0xffffffffffffffff</c>, container definition <b>101</b>, which is byte-for-byte the
    /// shape the reference uses for a loadout-resident item (its own
    /// <c>1102 00 | charId | ... | ffffffffffffffff | 65000000 | slotId</c>).
    /// </para>
    /// </summary>
    internal const bool DeclareLoadoutItems = true;

    /// <summary>
    /// Which item guids this session's client has already been handed a row for - by
    /// <see cref="DeclareItems"/> or by any <c>ZoneInventory.ItemAdd</c>. Per-session and
    /// collectable with it; nothing here outlives the connection.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ZoneSession, Declarations> DeclaredItems = new();

    /// <summary>What this session's client has been handed a row for, and what it USED to hold
    /// before the world change wiped its item store. See <see cref="RedeclareItemsOnWorldEntry"/>.
    /// </summary>
    private sealed class Declarations
    {
        public HashSet<ulong> Guids { get; } = [];

        public HashSet<ulong> Stale { get; } = [];
    }

    private static Declarations DeclarationsFor(ZoneSession session) =>
        DeclaredItems.GetValue(session, static _ => new Declarations());

    private static HashSet<ulong> DeclaredFor(ZoneSession session) =>
        DeclarationsFor(session).Guids;

    /// <summary>
    /// <b>ROUND 35 SWITCH (r35-clothes).</b> True (default): every guid this session declared in
    /// the MENU is forgotten at the world transfer and declared again in the world, with the
    /// reference's own <c>ItemDelete</c> in front of each <c>ItemAdd</c>. False: rounds 26-34's
    /// behaviour, where the set was per-CONNECTION and a guid declared once was never declared
    /// again.
    ///
    /// <para>
    /// <b>The defect it fixes, from the 19:53 click test.</b> The user's session seeded nine
    /// loadout occupants (<c>server.log.utf8.txt</c> L1230: <c>fists 85@7, carrier 3156@43,
    /// pouch 1529@25, worn 3895@11, worn 2889@10, worn 3875@14, worn 2445@16, worn 2261@28,
    /// worn 2247@29</c>) and then declared <b>four</b> of them in the world (L2128: <c>85@7,
    /// 2889@10, 1529@25, 3156@43</c>). The five that were missed are precisely the five clothing
    /// tiles he right-clicked and got nothing from. They were missed because the wardrobe's
    /// screen-change rebuild had already sent an <c>ItemAdd</c> for each of them <i>in the menu</i>
    /// (<c>ZoneWardrobe.RebuildChurnsLoadoutItems</c>, one <c>11 04</c> + <c>11 02</c> per worn
    /// slot per screen change), so <c>DeclareItems</c> considered them done.
    /// </para>
    /// <para>
    /// They are not done: the client rebuilds its item store across a world change — the comment
    /// on <c>ZoneWorldTransfer</c>'s burst has said so since wave 2b — and the context menu's
    /// third condition is a POSITIVE COUNT for the row's definition in <c>pcData+0xb8c8</c>,
    /// which only an <c>ItemAdd</c> in the world can put there (<c>ZoneInventoryGate</c> M3).
    /// No row, no menu, and nothing the player clicks ever reaches the wire: the whole 19:53
    /// session contains three <c>ad2b</c>, all of them drops of guns.
    /// </para>
    /// <para>
    /// The <c>ItemDelete</c> in front is the reference server's own shape (menu-wardrobe report L405-416:
    /// eleven <c>11 04</c> then the same items back as <c>11 02</c> with fresh guids) and it also
    /// removes the one risk of re-declaring: <c>FUN_140b8fdd0</c> SUMS the count over every row
    /// with the same definition, so a duplicate row would make a worn tile read "x2".
    /// </para>
    /// </summary>
    internal const bool RedeclareItemsOnWorldEntry = true;

    /// <summary>
    /// The client is about to rebuild its flat item store, so everything this server has declared
    /// stops being true. Called from <see cref="SetLoadoutSlotsBurst"/> at world entry — the one
    /// place a session crosses that line.
    /// </summary>
    private static void MarkDeclarationsStale(ZoneSession session, string why)
    {
#pragma warning disable CS0162 // const off-switch
        if (!RedeclareItemsOnWorldEntry)
        {
            return;
        }
#pragma warning restore CS0162

        Declarations box = DeclarationsFor(session);

        if (box.Guids.Count == 0)
        {
            return;
        }

        box.Stale.UnionWith(box.Guids);
        box.Guids.Clear();

        Console.WriteLine(
            $"[INV] {session.Remote}    {box.Stale.Count} item declaration(s) INVALIDATED by "
                + $"{why} — the client rebuilds its flat item store across a world change, so "
                + "every loadout occupant is declared again below (ItemDelete + ItemAdd, the reference's "
                + "own shape). Without this the worn cosmetics keep the menu-time rows the world "
                + "no longer has, and the client draws no right-click menu on them "
                + "(RedeclareItemsOnWorldEntry)");
    }

    /// <summary>
    /// Record that the client has been sent an <c>ItemAdd</c> for this guid, so
    /// <see cref="DeclareItems"/> never sends a second one. Called from
    /// <c>ZoneInventory.ItemAdd</c> (one line) - the single place this server writes that packet.
    /// </summary>
    public static void NoteItemDeclared(ZoneSession session, ulong guid)
    {
        if (guid != 0)
        {
            DeclaredFor(session).Add(guid);
        }
    }

    /// <summary>Record that an item's row has been deleted client-side, so a later loadout that
    /// names it declares it again. Called from <c>ZoneInventory.ItemDelete</c> (one line).</summary>
    public static void NoteItemDeleted(ZoneSession session, ulong guid) =>
        DeclaredFor(session).Remove(guid);

    /// <summary>How many <c>ItemAdd</c>s this server has emitted to keep the invariant. Boot/log
    /// accounting only.</summary>
    public static int DeclaredItemCount { get; private set; }

    /// <summary>
    /// The <c>ItemAdd</c>s that must precede a <c>SetLoadoutSlots</c> so that every guid it names
    /// resolves on the client. Empty after the first one of a session - the set only grows when a
    /// new occupant arrives, and every normal grant path already sends its own <c>ItemAdd</c>.
    /// </summary>
    public static List<byte[]> DeclareItems(ZoneSession session)
    {
        ZoneInventory.EnsureStarterLoadout(session);

#pragma warning disable CS0162 // const off-switch
        if (!DeclareLoadoutItems)
        {
            return [];
        }
#pragma warning restore CS0162

        Declarations box = DeclarationsFor(session);
        HashSet<ulong> declared = box.Guids;
        var packets = new List<byte[]>();
        var named = new List<string>();

        foreach (uint slot in Slots)
        {
            if (!session.Loadout.TryGetValue(slot, out InventoryItem? item)
                || item is null
                || item.Guid == 0
                || item.ItemDefinitionId == 0
                || !declared.Add(item.Guid))
            {
                continue;
            }

            // ROUND 35 — a guid the client was told about BEFORE the world change is re-stated
            // delete-then-add, the way the reference server re-states every loadout item on a rebuild.
            // ItemAdd calls NoteItemDeclared, so the add has to come after the delete or the
            // delete's NoteItemDeleted would undo it.
            bool restated = box.Stale.Remove(item.Guid);

            if (restated)
            {
                packets.Add(ZoneInventory.ItemDelete(session.Character.CharacterId, item.Guid));
            }

            packets.Add(ZoneInventory.ItemAddEquipped(session, item));
            declared.Add(item.Guid);
            named.Add(
                $"{item.ItemDefinitionId}@{slot} (0x{item.Guid:x16}{(restated ? ", restated" : string.Empty)})");
            DeclaredItemCount++;
        }

        if (packets.Count > 0)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    loadout items DECLARED - {named.Count} "
                    + "ClientUpdate.ItemAdd(11 02) ahead of SetLoadoutSlots so every guid the "
                    + "loadout names exists in the client's flat item store, which is the "
                    + "reference's own invariant (all 13 of its login loadout guids are inside "
                    + $"its SendSelf): {string.Join(", ", named)}");
        }

        return packets;
    }

    /// <summary>
    /// <c>SetLoadoutSlots</c> with its item declarations in front of it - the reference's order
    /// (<c>ItemAdd</c> before the slot that names the item). Callers that can take a burst use
    /// this; the ones that can only take one packet still call <see cref="SetLoadoutSlots"/>, and
    /// by then a session has long since been declared.
    /// </summary>
    /// <param name="worldEntry">ROUND 27. True only for the ONE burst that carries a character out
    /// of the menu and into a world (<c>ZoneWorldTransfer</c>): that is the moment the retail
    /// starter kit is applied, because it is the last moment before the loadout is projected and
    /// the first at which the menu's preview no longer matters. Every other caller - the Tab
    /// window bundle above all - leaves the outfit alone, so a looted rifle stays in the player's
    /// hands. See <see cref="ApplyRetailStarterKit"/>.</param>
    public static List<byte[]> SetLoadoutSlotsBurst(ZoneSession session, bool worldEntry = false)
    {
        if (worldEntry)
        {
            ApplyRetailStarterKit(session, "world entry");

            // ROUND 35 (one line): the client's flat item store does not survive the world
            // change, so neither may our record of it. See RedeclareItemsOnWorldEntry.
            MarkDeclarationsStale(session, "the world transfer");
        }

        return [.. DeclareItems(session), SetLoadoutSlots(session)];
    }

    /// <summary>
    /// <b>ROUND 36 SWITCH (r36-inventory).</b> True (default): every loadout occupant is declared
    /// AGAIN — <c>ItemDelete</c> + <c>ItemAdd</c> per item — in the <c>ClientIsReady #2</c> reply,
    /// i.e. once the player is in the world and the client's pc-data object is alive. False:
    /// rounds 26-35, where the only world-side declaration was inside the transfer burst.
    ///
    /// <para>
    /// <b>The defect it fixes, proven byte-for-byte on the 21:01 click test.</b> Round 35 moved
    /// the world-side <c>ItemAdd</c> declaration into the world-transfer burst
    /// (<c>RedeclareItemsOnWorldEntry</c>, inside <see cref="SetLoadoutSlotsBurst"/> at
    /// <c>worldEntry: true</c>). But that burst is sent behind <c>ClientBeginZoning (0x0b)</c>,
    /// which <b>destroys the client's pc-data singleton</b> (<c>DAT_142b06f18</c>, Ghidra KB
    /// 02-doc §5: "it does NOT exist during the SendSelf/ClientBeginZoning load window, and
    /// ClientBeginZoning destroys it"). A <c>ClientUpdate.ItemAdd</c> that arrives while pc-data
    /// is null is <b>silently dropped</b> — no log line, no error. So all ten declarations in the
    /// transfer burst (<c>click-3\server.log.utf8.txt</c> L2119-2132) never reached the flat item
    /// store <c>pcData+0xb8c8</c>, and after <c>ClientIsReady #2</c> (L2166) nothing re-sent them.
    /// </para>
    /// <para>
    /// The EQUIPPED tiles still draw, because the loadout manager (<c>pcData+0x10028</c>) is a
    /// SEPARATE store fed by <c>SendSelf.loadoutSlots</c> and <c>0x8704</c> with no def-gate
    /// (<c>FUN_140b78470</c>). But two things read the FLAT store and so both broke:
    /// </para>
    /// <list type="bullet">
    /// <item>the right-click context menu — condition M3 is a positive count for the row's
    ///   definition in <c>pcData+0xb8c8</c> (<c>FUN_1405ba140</c>), so no worn cosmetic drew a
    ///   Drop/Shred menu: <b>zero</b> <c>ad2b</c> for clothing in the whole session;</item>
    /// <item>the hotbar — <c>Loadout.SelectSlot</c> resolves the slot's item in the flat store
    ///   (<c>FUN_1405cba70</c>: walk the guid-keyed hash, bail if not found), so <b>key 5 sent no
    ///   <c>87 06</c></b> for the binoculars in slot 5. The only <c>87 06</c> that fired were for
    ///   the two guns the player LOOTED in-world (slots 1/2), whose <c>ItemAdd</c> landed because
    ///   the pickup path runs after <c>ClientIsReady #2</c> with pc-data alive (L8557+).</item>
    /// </list>
    /// <para>
    /// the reference's match session declares the same items once, right after the reference's <c>SendSelf</c> and before
    /// the reference's own <c>ClientIsReady</c> (<c>packets_1119_53544.log</c> L77-140, timeline +5226 ms) —
    /// pc-data alive there because that connection has no <c>ClientBeginZoning</c> after its
    /// <c>SendSelf</c>. Our in-place transfer tears pc-data down mid-session, so the faithful
    /// equivalent moment is <c>ClientIsReady #2</c>, which is provably pc-data-alive (in-world
    /// pickups work from there). The transfer-burst copy is left in place (harmless: dropped) so
    /// the byte-frozen transfer dump is untouched; this is the copy that actually lands.
    /// </para>
    /// </summary>
    internal const bool RedeclareItemsAtWorldReady = true;

    /// <summary>
    /// Re-state every loadout occupant into the client's now-alive flat item store, at
    /// <c>ClientIsReady #2</c>. Each item is sent <c>ItemDelete</c> then <c>ItemAdd</c> — the reference's own
    /// rebuild shape, which also stops <c>FUN_140b8fdd0</c> summing a stale row into an "x2". This
    /// is a FORCED pass: it ignores the per-session declared set, because the transfer-burst
    /// declaration marked these guids "declared" while the client actually dropped them.
    /// See <see cref="RedeclareItemsAtWorldReady"/> for the full proof.
    /// </summary>
    public static List<byte[]> RedeclareForWorldReady(ZoneSession session)
    {
#pragma warning disable CS0162 // const off-switch
        if (!RedeclareItemsAtWorldReady)
        {
            return [];
        }
#pragma warning restore CS0162

        ZoneInventory.EnsureStarterLoadout(session);

        var packets = new List<byte[]>();
        var named = new List<string>();
        HashSet<ulong> declared = DeclaredFor(session);

        foreach (uint slot in Slots)
        {
            if (!session.Loadout.TryGetValue(slot, out InventoryItem? item)
                || item is null
                || item.Guid == 0
                || item.ItemDefinitionId == 0)
            {
                continue;
            }

            packets.Add(ZoneInventory.ItemDeleteFor(session, item.Guid));
            packets.Add(ZoneInventory.ItemAddEquipped(session, item));
            declared.Add(item.Guid); // it is now genuinely in the live flat store
            named.Add($"{item.ItemDefinitionId}@{slot} (0x{item.Guid:x16})");
        }

        if (packets.Count > 0)
        {
            Console.WriteLine(
                $"[INV] {session.Remote}    world-ready RE-DECLARE - {named.Count} loadout "
                    + "occupant(s) re-stated (ItemDelete+ItemAdd) into the LIVE flat item store at "
                    + "ClientIsReady #2, because the transfer-burst copy was sent behind "
                    + "ClientBeginZoning (pc-data destroyed) and silently dropped. This is what "
                    + "the right-click menu (INVGATE M3) and the hotbar SelectSlot both read, so "
                    + "it is the fix for both 'cannot drop/shred clothes' and 'key 5 does nothing "
                    + $"for binoculars' (RedeclareItemsAtWorldReady): {string.Join(", ", named)}");
        }

        return packets;
    }

    /// <summary>
    /// ROUND 26 - the LOBBY assertion the orchestrator asked for, callable from
    /// <c>ZoneMatchFlow.SelfTest</c>. A <c>SetLoadoutSlots</c> built for a lobby session must
    /// carry the character's worn apparel in its slots, and every guid it names must have been
    /// declared. Returns the number of failures and prints one line per check.
    /// </summary>
    public static int SelfTestLobbyDress(ZoneSession session)
    {
        int failures = 0;

        // ROUND 27: the lobby IS a world entry, so the kit runs here and everything the lobby
        // asserts below is asserted against a retail-correct character.
        failures += SelfTestRetailStarterKit(session);

        List<byte[]> burst = SetLoadoutSlotsBurst(session, worldEntry: true);
        byte[] loadout = burst[^1];

        var declared = new HashSet<ulong>(DeclaredFor(session));

        // Every occupied slot's guid must be one the client has a row for.
        var undeclared = new List<string>();
        foreach (KeyValuePair<uint, InventoryItem> occupant in session.Loadout)
        {
            if (occupant.Value.Guid != 0 && !declared.Contains(occupant.Value.Guid))
            {
                undeclared.Add($"{occupant.Value.ItemDefinitionId}@{occupant.Key}");
            }
        }

        failures += Check(
            undeclared.Count == 0,
            "LOBBY: every guid the lobby's SetLoadoutSlots names has an ItemAdd behind it",
            undeclared.Count == 0
                ? $"{session.Loadout.Count} occupant(s), {declared.Count} declared"
                : $"UNDECLARED: {string.Join(", ", undeclared)}");

        // The worn apparel must actually be in the packet - this is the "invisible in the lobby"
        // regression guard: a lobby loadout that names no apparel is one the EQUIPPED panel and
        // the paper doll cannot draw.
        int apparel = 0;
        foreach (KeyValuePair<uint, InventoryItem> occupant in session.Loadout)
        {
            if (occupant.Key != FistsLoadoutSlot
                && occupant.Value.ItemDefinitionId != 0
                && !ZoneInventory.IsWeapon(occupant.Value.ItemDefinitionId))
            {
                apparel++;
            }
        }

        failures += Check(
            apparel > 0,
            "LOBBY: the lobby's SetLoadoutSlots carries the worn apparel, not an empty loadout",
            $"{apparel} non-weapon occupant(s) in {loadout.Length} B, loadout {ActiveLoadoutId}");

        return failures;
    }

    private static int Check(bool ok, string what, string detail)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}  -  {detail}");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// The capture's <c>8704</c>, verbatim: <c>invdump/inventory_1119_s2c.txt</c> [72], and the
    /// identical output of <c>pack.js Loadout.SetLoadoutSlots/kotk</c>.
    /// </summary>
    private const string CaptureSetLoadoutSlotsHex =
        "8704367aff0eacc093611100000016000000"
        + "010000001100000001000000000000000000000000000000ff01000000"
        + "020000001100000002000000000000000000000000000000ff02000000"
        + "040000001100000004000000000000000000000000000000ff04000000"
        + "050000001100000005000000000000000000000000000000ff05000000"
        + "070000001100000007000000550000000403000000000030ff07000000"
        + "0a000000110000000a00000028080000f47a030000000030ff0a000000"
        + "0b000000110000000b000000000000000000000000000000ff0b000000"
        + "0c000000110000000c000000000000000000000000000000ff0c000000"
        + "0d000000110000000d000000000000000000000000000000ff0d000000"
        + "0e000000110000000e000000000000000000000000000000ff0e000000"
        + "100000001100000010000000000000000000000000000000ff10000000"
        + "190000001100000019000000000000000000000000000000ff19000000"
        + "1b000000110000001b000000000000000000000000000000ff1b000000"
        + "1c000000110000001c000000000000000000000000000000ff1c000000"
        + "1d000000110000001d000000000000000000000000000000ff1d000000"
        + "260000001100000026000000000000000000000000000000ff26000000"
        + "280000001100000028000000000000000000000000000000ff28000000"
        + "290000001100000029000000000000000000000000000000ff29000000"
        + "2b000000110000002b000000000000000000000000000000ff2b000000"
        + "2d000000110000002d000000000000000000000000000000ff2d000000"
        + "2f000000110000002f000000000000000000000000000000ff2f000000"
        + "300000001100000030000000000000000000000000000000ff30000000"
        + "07000000";
}
