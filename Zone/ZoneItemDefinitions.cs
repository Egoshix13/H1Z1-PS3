using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// CommandItemDefinitions (0x09 0x0047) — pushes item definitions to the client.
///
/// Sent BEFORE SendSelfToClient and before the equipment and account-items packets: anything
/// that names an item id needs the definition loaded first. The definitions themselves produce
/// nothing visible; they are what the appearance UI needs to NAME and ICON an item.
///
/// ❌ RETRACTED — "SENT UNCOMPRESSED, SETTLED 2026-08-05" was wrong, and wrong for an
/// instructive reason.
///
/// That conclusion rested on a pre-registered rule: if the client rejected this packet it would
/// print `failed to unserialize a packet to process` in its log. No such line appeared, all
/// 14555 bytes were acked, and the packet was recorded as ACCEPTED UNCOMPRESSED — with the
/// reference's LZ4 wrapper dismissed as not applying to 1087.
///
/// The rule was sound. The packet was addressed to sub-opcode `0x4700` — `0x0047` with its
/// bytes swapped — so the client resolved it to no handler and dropped it before any
/// unserializer ran. Silence was never evidence of acceptance; it was evidence of an opcode
/// that does not exist. Every ack was for bytes the client threw away.
///
/// With the opcode corrected the client speaks for the first time, and it disagrees:
/// `Received item definition data` followed by `Failed to unserialize client item definition`,
/// 144 of each. That line appears in no earlier log in this project — checked against every
/// archived run and all three 2026-08-03 captures.
///
/// So the wrapper IS required, and this now follows the reference
/// (ClientProtocol_1080/shared.ts:864 `packItemDefinitionData`), per definition:
///
///     u32 ID  |  u16 compressedLen  |  u16 uncompressedLen  |  LZ4 block( u32 ID + fields )
///
/// The general lesson is the one this project keeps paying for: a negative result is only
/// evidence if the packet was delivered. Confirm the opcode before believing the silence.
///
/// <para>
/// ✅ CONFIRMED ACCEPTED, 2026-08-15. `Failed to unserialize client item definition` occurs in
/// exactly ONE client session (GameMessages.log:60561-60843, the pre-wrapper attempt) and in
/// none of the twenty-four sessions since; every session since answers `Received item definition
/// data, id: N` / `Overwriting existing item definition in cache, id: N` for all 48. There is a
/// stronger proof still: the client reads `param1: 6` out of item 68's block — 63 fields deep —
/// and goes looking for weapon definition 6 by that number. A block misaligned by so much as one
/// field could not produce that. The layout below is right, doubled id included.
/// </para>
/// <para>
/// ⚠️ The block opens with the id TWICE — once from <c>inner.WriteUInt32(id)</c> and again as
/// <c>Fields[0] = defs_id</c>. The doubling is NOT a defect: it is the C server's
/// `client_protocol_1087.c` shape, and the param1 evidence above proves the 1087 client reads it
/// that way. <see cref="TablePacker"/> deliberately does not reproduce it, and neither should
/// anything else.
/// </para>
/// <para>
/// ✅ AND THE REFERENCE AGREES AFTER ALL — an earlier note here claimed it "writes it ONCE", which
/// was reading one half of a two-part packer (re-checked 2026-08-18). `packItemDefinitionData`
/// (ClientProtocol_1087/shared.ts:884) really does write the id only once, as the first dword
/// INSIDE the LZ4 block. The other one comes from the array element schema that CALLS it,
/// `Command.ItemDefinitions` in ClientProtocol_1087/command.ts:300 —
/// <c>{ name: "ID", type: "uint32" }</c> followed by the custom-packed <c>definitionData</c>. So
/// the reference emits <c>u32 ID | u16 comp | u16 raw | lz4( u32 ID | fields )</c>, which is
/// exactly the shape below. There is no disagreement to resolve; there never was.
/// </para>
/// </summary>
internal static class ZoneItemDefinitions
{
    /// <summary>
    /// ⛔ OFF since 2026-08-21 (round 21, skins-regression). The full catalogue is what took the
    /// wardrobe away, and this is not a hypothesis — it is the only thing that changed.
    ///
    /// <list type="number">
    ///   <item><b>One-variable dump proof.</b> <c>--dump-onlogin</c> at the skins-PROVEN build
    ///     (main @ <c>61c2ef7</c>, the last commit before round 19) versus main @ <c>7acace7</c>:
    ///     <b>12 of 13 files byte-identical</b>, including <c>wardrobe_0_0xad10</c> (33,810 B),
    ///     <c>wardrobe_1_0xad22</c> (13,002 B), <c>wardrobe_2_0xad27</c> (11,274 B), SendSelf,
    ///     the 0x95 equipment packet, DynamicAppearance and WeaponDefinitions. The ONE delta is
    ///     this packet, 15,275 → 244,668 B. Nothing else about the wardrobe moved between the
    ///     click that worked and the two clicks that did not.</item>
    ///   <item><b>The client does not want them.</b> Item definitions are CLIENT-LOCAL on 1087:
    ///     the client loads its own complete <c>ClientItemDefinitions.txt</c> at startup into the
    ///     manager at <c>DAT_142b06ec0</c> and asks for anything it is missing with
    ///     <c>Command.ItemDefinitionRequest 0x090045</c> (ghidra-knowledge
    ///     02-decompiled-functions-by-subsystem.md, "Item definitions are CLIENT-LOCAL on 1087" —
    ///     *"no upfront server definitions are needed for catalog items"*). Its own
    ///     <c>Logs\ItemDefinitions.log</c> from the 2026-08-20 click says so out loud:
    ///     <b>2,364 of the 2,419 we pushed were logged as
    ///     <c>Overwriting existing item definition in cache</c></b> — we REPLACED the client's own
    ///     correct table for every wardrobe item with our reconstruction.</item>
    ///   <item><b>And the reconstruction is lossy, provably.</b> 55 of the 2,419 ids logged
    ///     <c>Received</c> with no <c>Overwriting</c>, i.e. the reference project's 2017 sheet is a
    ///     DIFFERENT CUT from this client's own. Sixteen wire fields have no column in that sheet
    ///     and go out as 0/""/false. <c>MODEL_NAME</c> is EMPTY in the 2017 sheet for 615 of the
    ///     713 apparel ids — the very hazard the <see cref="BuildFullCatalogue"/> remarks already
    ///     name for the curated 48 ("law 2 says the client strips anything with an empty
    ///     MODEL_NAME on self-apply") and which was never extended to the other 2,371.</item>
    ///   <item><b>The client's string resolver agrees.</b> <c>Logs\StringLookup.log</c> for the
    ///     click-2 session: 4,718 <c>Code string mapping for ID … not found!</c> entries, the
    ///     first one landing at 07:20:01 — the same second <c>ItemDefinitions.log</c> records the
    ///     last definition — and running at ~166/s through the menu and both wardrobe opens.
    ///     That is ~2 failures per definition WE send, and it scales 1:1 with the count: the
    ///     48-definition sessions produce ~100 of the same line.</item>
    /// </list>
    ///
    /// <para>
    /// The two round-20 suspects are excluded, not merely deprioritised. <c>weapon definition not
    /// found</c> appears exactly SIX times in the whole 35 MB <c>GameMessages.log</c> — at lines
    /// 9,674 (id 6) and 122,047 (id 1404), both hundreds of thousands of lines before the
    /// 2026-08-20 sessions, which begin at line 610,323. Neither click asked for weapon 6. And
    /// there is NO client-side persistent item cache to poison: the only files the client writes
    /// are ClientConfig.ini, UserOptions.ini, InputProfile_User.xml and Logs\*; the "cache" in
    /// its own message is the in-process manager, rebuilt from its own datasheet every launch.
    /// </para>
    /// <para>
    /// ⚠️ Flipping this back to <c>true</c> is a ONE-VARIABLE run and nothing else. When it is on,
    /// <see cref="FullCatalogueFieldFixes"/> decides whether the 2,371 non-curated rows are the
    /// raw 2017 sheet (what the two failed clicks saw) or the corrected form.
    /// </para>
    /// </summary>
    private const bool UseFullCatalogue = false;

    /// <summary>
    /// ON. Only reachable when <see cref="UseFullCatalogue"/> is on, and it never touches the
    /// curated 48 (they win their own ids before this runs), so the <c>fullcat</c> decode probe
    /// stays 48/48 identical either way.
    ///
    /// <para>Three corrections to the raw 2017 sheet, each with a named source:</para>
    /// <list type="bullet">
    ///   <item><c>model_name</c> — the sheet leaves it blank for 615 of the 713 apparel ids.
    ///     Filled from <see cref="GameData.ModelNameOf"/>, which is the resolution this server
    ///     already uses to DRESS the character (2017 wins when non-empty, the 2016 definition is
    ///     the floor, templated <c>Survivor&lt;gender&gt;_</c> beats a gender-baked spelling).
    ///     The <c>&lt;gender&gt;</c> token is client-proven on this exact wire: items 12, 76, 86,
    ///     92, 1355, 1432, 1602… all carry it in the curated 48.</item>
    ///   <item><c>texture_alias</c> — same floor, but only when the 2016 alias belongs to the mesh
    ///     that was just resolved (the item-2364 trap: an alias may only travel with its own
    ///     mesh). No "Default" is invented; blank stays blank, which is what the curated 48
    ///     carry.</item>
    ///   <item><c>item_type_1</c> — the reference packer's <c>ITEM_TYPE_1</c> is
    ///     <c>ITEM_TYPE</c> (ClientProtocol_1087/shared.ts itemDefinitionSchema, *"also
    ///     ITEM_TYPE?"*). We wrote 0. The 48 curated rows keep their proven 0 regardless; this
    ///     only fills the 2,371 rows no client has ever accepted anyway.</item>
    /// </list>
    /// </summary>
    private const bool FullCatalogueFieldFixes = true;

    /// <summary>
    /// Field order is the load-bearing part of this file and comes from
    /// `case Zone_Packet_Kind_CommandItemDefinitions:` in the schema, at the `item_defs` entry
    /// level. The JSON keys are the schema's own field names, so a missing key throws at startup
    /// with the name in the message rather than producing a quietly misaligned packet.
    ///
    /// <para>
    /// <c>Column</c> is the ClientItemDefinitions.txt / ServerItemDefinitions_2017.json column
    /// that feeds this field when the FULL catalogue is built. It is not a guess: every non-null
    /// entry below was recovered mechanically, by taking the 48-definition JSON as an oracle and
    /// asking which datasheet column reproduces it for all 48 ids. Against
    /// <c>data\2016\dataSources\ServerItemDefinitions.json</c> — which is where those 48 came
    /// from — the map below reproduces 70 of the 71 fields EXACTLY, the single exception being
    /// <c>item_type_1</c> (see its own note).
    /// </para>
    /// <para>
    /// <see cref="Flags1"/>/<see cref="Flags2"/> mark the two bitflag bytes, which are packed
    /// from eight and five boolean columns respectively. <c>null</c> marks a wire field with no
    /// datasheet column at all — those are written as 0 / "" / false, which is what the 48
    /// definitions the client has been accepting all carry. (The reference's TypeScript schema
    /// gives them junk defaults instead — 921, 922, 28, "testStringAAA", true — because its
    /// packer relies on schema defaults for keys the datasheet does not have. Do not copy those:
    /// zero is what has been on the wire and accepted.)
    /// </para>
    /// </summary>
    private static readonly Field[] Fields =
    [
        new("defs_id", FieldKind.U32, "ID"),
        new("bitflags1", FieldKind.U8, Flags1),
        new("bitflags2", FieldKind.U8, Flags2),
        new("name_id", FieldKind.U32, "NAME_ID"),
        new("description_id", FieldKind.U32, "DESCRIPTION_ID"),
        new("content_id", FieldKind.U32, "CONTENT_ID"),
        new("image_set_id", FieldKind.U32, "IMAGE_SET_ID"),
        new("tint_id", FieldKind.U32, null),
        new("hud_image_set_id", FieldKind.U32, "HUD_IMAGE_SET_ID"),
        new("unk_dword_1", FieldKind.U32, null),
        new("unk_dword_2", FieldKind.U32, null),
        new("cost", FieldKind.U32, "COST"),
        new("item_class", FieldKind.U32, "ITEM_CLASS"),
        new("profile_override", FieldKind.U32, "PROFILE_OVERRIDE"),
        new("model_name", FieldKind.String, "MODEL_NAME"),
        new("texture_alias", FieldKind.String, "TEXTURE_ALIAS"),
        new("gender_usage", FieldKind.U32, "GENDER_USAGE"),
        new("item_type", FieldKind.U32, "ITEM_TYPE"),
        new("category_id", FieldKind.U32, "CATEGORY_ID"),
        new("weapon_trail_effect_id", FieldKind.U32, "WEAPON_TRAIL_EFFECT_ID"),
        new("composite_effect_id", FieldKind.U32, "COMPOSITE_EFFECT_ID"),
        new("power_rating", FieldKind.U32, "POWER_RATING"),
        new("min_profile_rank", FieldKind.U32, "MIN_PROFILE_RANK"),
        new("rarity", FieldKind.U32, "RARITY"),
        new("activatable_ability_id", FieldKind.U32, "ACTIVATABLE_ABILITY_ID"),
        new("activatable_ability_set_id", FieldKind.U32, null),
        new("passive_ability_id", FieldKind.U32, "PASSIVE_ABILITY_ID"),
        new("passive_ability_set_id", FieldKind.U32, "PASSIVE_ABILITY_SET_ID"),
        new("max_stack_size", FieldKind.U32, "MAX_STACK_SIZE"),
        new("min_stack_size", FieldKind.U32, "MIN_STACK_SIZE"),
        new("tint_alias", FieldKind.String, null),
        new("tint_group_id", FieldKind.U32, null),
        new("member_discount", FieldKind.U32, "MEMBER_DISCOUNT"),
        new("vip_rank_required", FieldKind.U32, "VIP_RANK_REQUIRED"),
        new("race_set_id", FieldKind.U32, "RACE_SET_ID"),
        new("ui_model_camera_id_1", FieldKind.U32, "UI_MODEL_CAMERA_ID"),
        new("equip_count_max", FieldKind.U32, "EQUIP_COUNT_MAX"),

        // The schema's spelling, kept so it matches the JSON key. Signed: the sheet uses -1.
        new("curreny_type", FieldKind.I32, "CURRENCY_TYPE"),

        new("datasheet_id", FieldKind.U32, "DATASHEET_ID"),

        // ⚠️ NO COLUMN, and this is the ONE field where the reference disagrees with the data
        // this server has been sending. The TypeScript packer derives `ITEM_TYPE_1: ITEM_TYPE`;
        // the 48 definitions the 1087 client has accepted twenty-four times all carry 0. Zero
        // wins this wave — it is the value with a client behind it — and the disagreement is
        // recorded here rather than resolved, because resolving it needs its own run.
        new("item_type_1", FieldKind.U32, null),

        new("skill_set_id", FieldKind.U32, "SKILL_SET_ID"),
        new("overlay_texture", FieldKind.String, "OVERLAY_TEXTURE"),
        new("decal_slot", FieldKind.String, "DECAL_SLOT"),
        new("overlay_adjustment", FieldKind.U32, "OVERLAY_ADJUSTMENT"),
        new("trial_duration_sec", FieldKind.U32, "TRIAL_DURATION_SEC"),
        new("next_trial_delay_sec", FieldKind.U32, "NEXT_TRIAL_DELAY_SEC"),
        new("client_use_requirement", FieldKind.U32, "CLIENT_USE_REQUIREMENT_ID"),
        new("override_appearance", FieldKind.String, "OVERRIDE_APPEARANCE"),
        new("override_camera_id", FieldKind.U32, "OVERRIDE_CAMERA_ID"),
        new("unk_dword_3", FieldKind.U32, null),
        new("unk_dword_4", FieldKind.U32, null),
        new("unk_dword_5", FieldKind.U32, null),
        new("bulk", FieldKind.U32, "BULK"),
        new("active_equip_slot_id", FieldKind.U32, "ACTIVE_EQUIP_SLOT_ID"),
        new("passive_equip_slot_id", FieldKind.U32, "PASSIVE_EQUIP_SLOT_ID"),
        new("passive_equip_slot_group_id", FieldKind.U32, "PASSIVE_EQUIP_SLOT_GROUP_ID"),
        new("unk_dword_6", FieldKind.U32, null),
        new("grinder_reward_set_id", FieldKind.U32, "GRINDER_REWARD_SET_ID"),
        new("build_bar_group_id", FieldKind.U32, "BUILD_BAR_GROUP_ID"),
        new("unk_string_1", FieldKind.String, null),
        new("unk_bool_1", FieldKind.Bool, null),
        new("is_armor", FieldKind.Bool, "IS_ARMOR"),
        new("unk_dword_7", FieldKind.U32, null),
        new("param1", FieldKind.U32, "PARAM1"),
        new("param2", FieldKind.U32, "PARAM2"),
        new("param3", FieldKind.U32, "PARAM3"),
        new("string_param1", FieldKind.String, "STRING_PARAM1"),

        // The same sheet column as ui_model_camera_id_1. The wire carries it twice; the sheet
        // has it once. Confirmed against the oracle for all 48.
        new("ui_model_camera_id_2", FieldKind.U32, "UI_MODEL_CAMERA_ID"),

        new("unk_dword_8", FieldKind.U32, null),
        new("scrap_value_override", FieldKind.I32, "SCRAP_VALUE_OVERRIDE"),
        new("stats_item_def_2", FieldKind.EmptyList, null),
    ];

    /// <summary>Sentinel <see cref="Field.Column"/> for the first bitflag byte.</summary>
    private const string Flags1 = "@FLAGS1";

    /// <summary>Sentinel <see cref="Field.Column"/> for the second bitflag byte.</summary>
    private const string Flags2 = "@FLAGS2";

    /// <summary>
    /// bitflags1, bit by bit, from ClientProtocol_1087/shared.ts `itemDefinitionSchema`.
    /// Reproduces the oracle's byte for all 48 definitions, so the bit ORDER is confirmed and
    /// not merely copied.
    /// </summary>
    private static readonly (string Column, int Bit)[] Flags1Bits =
    [
        ("NO_TRADE", 0),
        ("COMBAT_ONLY", 1),
        ("NO_LIVE_GAMER", 2),
        ("SINGLE_USE", 3),
        ("NON_MINI_GAME", 4),
        ("MEMBERS_ONLY", 5),
        ("NO_SALE", 6),
        ("FORCE_DISABLE_PREVIEW", 7),
    ];

    /// <summary>bitflags2. Bits 5-7 have no column in either sheet and are always clear.</summary>
    private static readonly (string Column, int Bit)[] Flags2Bits =
    [
        ("PERSIST_PROFILE_SWITCH", 0),
        ("FLAG_QUICK_USE", 1),
        ("FLAG_NO_DRAG_DROP", 2),
        ("FLAG_ACCOUNT_SCOPE", 3),
        ("FLAG_CAN_EQUIP", 4),
    ];

    /// <summary>One wire field: its schema name, its width, and the datasheet column that feeds
    /// it when the full catalogue is built (<c>null</c> = no column, write the zero value).</summary>
    private readonly record struct Field(string Name, FieldKind Kind, string? Column);

    private enum FieldKind { U8, U32, I32, Bool, String, EmptyList }

    /// <summary>
    /// One definition, already resolved to wire values. <c>Values</c> is parallel to
    /// <see cref="Fields"/>: <c>uint</c> for U8/U32/Bool/EmptyList, <c>int</c> for I32,
    /// <c>string</c> for String. Resolving at load time rather than at pack time means a data
    /// defect is a startup message naming the field, not a misaligned packet at login.
    /// </summary>
    private readonly record struct Definition(uint Id, object[] Values);

    /// <summary>The hand-curated 48. Still the oracle, still the fallback, still the GRANT set.</summary>
    private static Definition[]? _curated;

    /// <summary>Built once, on first use — <see cref="GameData"/> is loaded after
    /// <see cref="Load"/> is called, so this cannot be built there.</summary>
    private static Definition[]? _full;

    /// <summary>
    /// Loads the curated definitions once. Called at startup rather than lazily on the first
    /// client so a malformed data file is a launch failure, not a mid-login one.
    /// </summary>
    public static void Load(string path)
    {
        JsonArray array = JsonNode.Parse(File.ReadAllText(path)) as JsonArray
            ?? throw new InvalidDataException($"{path} is not a JSON array.");

        var definitions = new Definition[array.Count];

        for (int i = 0; i < array.Count; i++)
        {
            JsonObject definition = array[i]?.AsObject()
                ?? throw new InvalidDataException("Item definition entry is not an object.");

            uint id = definition["defs_id"]?.GetValue<uint>()
                ?? throw new InvalidDataException("Item definition entry has no 'defs_id'.");

            var values = new object[Fields.Length];

            for (int f = 0; f < Fields.Length; f++)
            {
                Field field = Fields[f];

                if (!definition.TryGetPropertyValue(field.Name, out JsonNode? value) || value is null)
                {
                    throw new InvalidDataException(
                        $"Item definition {id} has no '{field.Name}'. The data file and the "
                            + "schema field list have diverged.");
                }

                values[f] = field.Kind switch
                {
                    FieldKind.I32 => value.GetValue<int>(),
                    FieldKind.String => value.GetValue<string>(),

                    // Every definition in this set has stats_item_def_2_count = 0; the generator
                    // refuses to emit one that does not, so there is no element writer to get
                    // wrong. The JSON carries `[]`, which has no numeric value to read.
                    FieldKind.EmptyList => 0u,

                    _ => value.GetValue<uint>(),
                };
            }

            definitions[i] = new Definition(id, values);
        }

        _curated = definitions;

        Console.WriteLine(
            $"[zone] loaded {definitions.Length} item definitions, {Fields.Length} fields each, "
                + $"from {Path.GetFileName(path)}");
    }

    /// <summary>
    /// The ids the account OWNS, and deliberately NOT the ids the catalogue SENDS.
    ///
    /// <para>
    /// <see cref="ZoneAccountItems"/> grants one account item per id returned here. That is the
    /// curated 48 and must stay the curated 48 even when the full catalogue is on the wire —
    /// granting 2,419 account items is a different decision, in a different packet, owned
    /// elsewhere. Sending a definition and owning the item are separate things.
    /// </para>
    /// </summary>
    public static uint[] DefinitionIds() =>
        _curated is null ? [] : [.. _curated.Select(d => d.Id).Where(id => id != 0)];

    /// <summary>
    /// The packet, built once and handed to every client after that.
    ///
    /// <para>
    /// Cached because it is the same bytes for everyone — nothing in it depends on the character —
    /// and because building it is no longer free: the full catalogue is 2,419 LZ4 compressions,
    /// and re-running them per login would put that on the critical path of every join for a
    /// result that cannot differ.
    /// </para>
    /// </summary>
    private static byte[]? _packet;

    public static byte[] Build() => _packet ??= BuildOnce();

    // ==========================================================================================
    //  ROUND 22 - ON-REQUEST ITEM DEFINITIONS, AND WHY NOTHING GOES OUT UPFRONT ANY MORE
    // ==========================================================================================

    /// <summary>
    /// OFF since 2026-08-20 (round 22, skins-tint). <b>Capture-proven, not inferred.</b>
    ///
    /// <para>
    /// the reference implementation's click-proven server - the one whose character is wearing skins - sends
    /// <b>ZERO</b> item definitions. Every 0x09 sub-opcode in all seven SOE sessions of
    /// <c>research/captures/game_clean.pcapng</c> was censused
    /// (<c>out\wave20260820-r22\skins-tint\capture\decode\skins_*_s2c.txt</c>): 172 x
    /// <c>0x0040 AddWorldCommand</c>, a handful of <c>0x0050/0x0051</c>, one <c>0x04c6</c>,
    /// <c>0x0016</c> - and <b>not one <c>0x0047 Command.ItemDefinitions</c></b>. The client never
    /// sent <c>0x0045 Command.ItemDefinitionRequest</c> either: its c2s 0x09 subs across the whole
    /// capture are only <c>0x0016</c>, <c>0x004c</c> and <c>0x004d</c>. A full menu -> wardrobe ->
    /// world session on this exact client build needs no server definitions at all, because the
    /// definitions are CLIENT-LOCAL (it loads its own complete <c>ClientItemDefinitions.txt</c>
    /// into <c>DAT_142b06ec0</c> at startup).
    /// </para>
    /// <para>
    /// What our 48 were doing instead: the client's own <c>Logs\ItemDefinitions.log</c> from the
    /// 19:42 session records <b>46 <c>Overwriting existing item definition in cache</c></b> lines
    /// - we replaced 46 of the client's own correct rows with our reconstruction, and those rows
    /// are exactly what the client's LOCAL character composite reads: <c>FUN_140582990</c> builds
    /// an attachment record from <c>def+0x50</c> (MODEL_NAME), <c>def+0x68</c> (TEXTURE_ALIAS)
    /// and <c>def+0x80</c> (tintAlias), and hashes <c>def+8</c> (ITEM_ID) into the
    /// DynamicAppearance table for the shader group. Our rows carry the UNSUBSTITUTED
    /// <c>Survivor&lt;gender&gt;_...adr</c> template in MODEL_NAME (the wardrobe field probe
    /// prints it), which is not a path any pack contains.
    /// </para>
    /// <para>
    /// This is the byte-frozen login burst, so it is ONE variable and it is behind this const.
    /// <c>true</c> restores the 15,275-byte curated-48 packet exactly - that is the revert, and
    /// with <see cref="UseFullCatalogue"/> it is a two-step bisect, in that order.
    /// </para>
    /// </summary>
    internal const bool SendUpfrontItemDefinitions = false;

    /// <summary>
    /// <c>Command.ItemDefinitionRequest</c> - base 0x09, sub 0x0045 LE
    /// (<c>ClientProtocol_1087/command.ts:272</c>, one <c>uint32 ID</c>). The client sends it for
    /// any id its own table lacks; with <see cref="SendUpfrontItemDefinitions"/> off this is the
    /// ONLY way a definition reaches it, so it must be answered rather than logged and dropped.
    /// </summary>
    internal const ushort ItemDefinitionRequestSub = 0x0045;

    /// <summary>The ids already answered, so a client that asks in a loop is logged once.</summary>
    private static readonly HashSet<uint> _answered = [];

    /// <summary>
    /// Answers one <c>Command.ItemDefinitionRequest</c> with a
    /// <c>Command.ItemDefinitionReply</c> (0x09 0x0046).
    ///
    /// <para>
    /// Framing is the reference packer's, verified by RUNNING it under node
    /// (<c>out\wave20260820-r22\skins-tint\oracle\itemdefreply-oracle.js</c>,
    /// <c>H1Z1Protocol("ClientProtocol_1087").pack("Command.ItemDefinitionReply", ...)</c>):
    /// </para>
    /// <code>
    ///   09 46 00 | u32 dataLength | u32 ID | u16 compressedLen | u16 rawLen
    ///            | LZ4( u32 ID | 71 fields )
    /// </code>
    /// <para>
    /// The oracle's own output for id 2158 is
    /// <c>094600 62000000 6e080000 5a00 1d01 ...</c> - dataLength 0x62 = 4 + 4 + 90, i.e. the same
    /// <c>byteswithlength</c> wrapper the 0x0047 array uses minus the count dword. That is why
    /// <see cref="WriteBlock"/> and the per-entry header are shared with <see cref="Pack"/>
    /// rather than re-spelled here.
    /// </para>
    /// </summary>
    public static List<byte[]> HandleItemDefinitionRequest(
        ZoneSession session, ReadOnlySpan<byte> inner)
    {
        if (inner.Length < 7)
        {
            Console.WriteLine(
                $"[ITEMDEFS] WARN ItemDefinitionRequest is {inner.Length} bytes, needs 7 "
                    + "(09 45 00 + u32 id) - ignored.");
            return [];
        }

        uint id = BitConverter.ToUInt32(inner[3..7]);

        if (!TryDefinitionFor(id, out Definition definition, out string source))
        {
            Console.WriteLine(
                $"[ITEMDEFS] WARN client {session.Remote} asked for item definition {id} and "
                    + "NEITHER the curated 48 nor the 2017 sheet has a row for it - nothing "
                    + "answered. Whatever the client wanted that id for (a tile name, an icon, a "
                    + "mesh) stays blank.");
            return [];
        }

        byte[] reply = PackReply(definition);

        if (_answered.Add(id))
        {
            Console.WriteLine(
                $"[ITEMDEFS] ItemDefinitionRequest {id} -> reply {reply.Length} bytes ({source})");
        }

        return [reply];
    }

    /// <summary>
    /// One definition by id. The curated 48 win - they are the values twenty-four client sessions
    /// accepted - and everything else is built from the 2017 sheet through exactly the same
    /// resolver and field fixes the full catalogue uses, so an answered row and a catalogue row
    /// can never disagree.
    /// </summary>
    private static bool TryDefinitionFor(uint id, out Definition definition, out string source)
    {
        if (_curated is not null)
        {
            foreach (Definition candidate in _curated)
            {
                if (candidate.Id == id)
                {
                    definition = candidate;
                    source = "curated";
                    return true;
                }
            }

            _full ??= BuildFullCatalogue(_curated);

            foreach (Definition candidate in _full)
            {
                if (candidate.Id == id)
                {
                    definition = candidate;
                    source = "2017 sheet";
                    return true;
                }
            }
        }

        definition = default;
        source = "none";
        return false;
    }

    /// <summary>Command.ItemDefinitionReply (0x09 0x0046) for one definition.</summary>
    private static byte[] PackReply(Definition definition)
    {
        byte[] uncompressed = WriteBlock(definition);
        byte[] block = Lz4Block.CompressLiteralsOnly(uncompressed);

        if (block.Length > ushort.MaxValue || uncompressed.Length > ushort.MaxValue)
        {
            throw new InvalidDataException(
                $"Item definition {definition.Id} does not fit a u16 length.");
        }

        var w = new PacketWriter(block.Length + 32);
        w.WriteUInt8(0x09);
        w.WriteUInt8(0x46);
        w.WriteUInt8(0x00);

        int lengthAt = w.ReserveUInt32();
        int start = w.Position;

        w.WriteUInt32(definition.Id);
        w.WriteUInt16((ushort)block.Length);
        w.WriteUInt16((ushort)uncompressed.Length);
        w.WriteBytes(block);

        w.PatchUInt32(lengthAt, (uint)(w.Position - start));
        return w.ToArray();
    }

    /// <summary>What <see cref="Build"/> actually chose, so the probe below reports the WIRE and
    /// not the intent. Null until the packet has been built once.</summary>
    private static Definition[]? _onTheWire;

    private static string _onTheWireSource = "not built";

    /// <summary>
    /// THE CLICK-TEST FINGERPRINT FOR SKINS. Prints, for the six Ghidra-proven skin pairs and the
    /// five slots the login burst actually dresses, the catalogue fields the client's wardrobe
    /// tile build and self-apply path read — and, for each id, whether this server is putting a
    /// definition on the wire for it AT ALL.
    ///
    /// <para>
    /// It exists because "the wardrobe is empty" and "the wardrobe is full" produce the same
    /// server log. The whole 2026-08-20 regression was invisible from this side: the wardrobe
    /// packets went out at their proven byte counts, the catalogue self-check was green, and the
    /// one thing that had changed — WHAT the 713 apparel ids' definitions now said — was printed
    /// nowhere. A line per proven pair costs eleven lines of boot log and makes the next
    /// click-test log evidence instead of an anecdote.
    /// </para>
    /// <para>
    /// <c>OFF-WIRE</c> is the HEALTHY reading when <see cref="UseFullCatalogue"/> is off: item
    /// definitions are client-local on 1087, so an id we say nothing about is an id the client
    /// resolves from its own datasheet — which is the state every wardrobe-working session has
    /// been in. <c>ON-WIRE</c> means we are overwriting the client's own row for that id, and the
    /// fields on the line are exactly what it will be overwritten WITH.
    /// </para>
    /// </summary>
    /// <summary>
    /// Boot self-check for the on-request path: packs a real
    /// <c>Command.ItemDefinitionReply</c> and prints its framing, so the shape can be read off a
    /// log instead of being taken on trust. The expected head is the node oracle's:
    /// <c>09 46 00 | u32 dataLength | u32 ID | u16 comp | u16 raw</c> with
    /// <c>dataLength == 8 + comp</c>.
    /// </summary>
    private static void ItemDefinitionReplySelfCheck()
    {
        Console.WriteLine(
            "[ITEMDEFS] upfront definitions: "
                + (SendUpfrontItemDefinitions
                    ? "ON — the client's own rows for every id we send are OVERWRITTEN "
                        + "(ItemDefinitions.log will show 'Overwriting existing item definition')"
                    : "OFF (capture parity: the reference server sends zero 0x0047) — the "
                        + "client keeps its own complete table and asks for gaps with 0x0045"));

        uint probe = _curated is { Length: > 0 } ? _curated[0].Id : 0;

        if (probe == 0 || !TryDefinitionFor(probe, out Definition definition, out string source))
        {
            Console.WriteLine(
                "[ITEMDEFS] WARN ItemDefinitionReply self-check skipped — no definition to pack.");
            return;
        }

        byte[] reply = PackReply(definition);

        uint dataLength = BitConverter.ToUInt32(reply.AsSpan(3, 4));
        uint id = BitConverter.ToUInt32(reply.AsSpan(7, 4));
        ushort comp = BitConverter.ToUInt16(reply.AsSpan(11, 2));
        ushort raw = BitConverter.ToUInt16(reply.AsSpan(13, 2));
        bool ok = reply[0] == 0x09 && reply[1] == 0x46 && reply[2] == 0x00
            && id == probe && dataLength == 8u + comp && reply.Length == 7 + dataLength;

        Console.WriteLine(
            $"[ITEMDEFS] ItemDefinitionReply self-check {(ok ? "OK" : "FAILED")}: id {id} "
                + $"({source}), {reply.Length} bytes, dataLength={dataLength}, comp={comp}, "
                + $"raw={raw} — 09 46 00 | u32 len | u32 ID | u16 comp | u16 raw | lz4");
    }

    public static void WardrobeFieldProbe()
    {
        _ = Build();

        // r22: with SendUpfrontItemDefinitions off the packet is still BUILT (so the probe, the
        // self-checks and the revert path all stay exercised) but never sent. The probe has to
        // report the WIRE, so when nothing is sent every id reads OFF-WIRE.
        Definition[] wire = SendUpfrontItemDefinitions ? _onTheWire ?? [] : [];
        var byId = wire.ToDictionary(d => d.Id);

        ItemDefinitionReplySelfCheck();

        Console.WriteLine(
            $"[ITEMDEFS] wardrobe field probe — {wire.Length:N0} definition(s) on the wire "
                + $"({(SendUpfrontItemDefinitions ? _onTheWireSource : "none sent upfront; "
                    + "answered on Command.ItemDefinitionRequest 0x0045 only")}); OFF-WIRE = the "
                + "client keeps its own local row, which is the state every skins-working "
                + "session ran in:");

        foreach ((uint id, string what) in ProbeIds)
        {
            if (!byId.TryGetValue(id, out Definition definition))
            {
                Console.WriteLine(
                    $"[ITEMDEFS]   {id,5} {what,-22} OFF-WIRE — client-local definition kept "
                        + $"(sheet says class={GameData.ClientColumn(id, "ITEM_CLASS")} "
                        + $"type={GameData.ClientColumn(id, "ITEM_TYPE")} "
                        + $"model=\"{GameData.ModelNameOf(id)}\")");
                continue;
            }

            object[] v = definition.Values;
            uint flags2 = (uint)v[FieldIndex("bitflags2")];

            Console.WriteLine(
                $"[ITEMDEFS]   {id,5} {what,-22} ON-WIRE  class={(uint)v[FieldIndex("item_class")]} "
                    + $"type={(uint)v[ItemTypeField]} type1={(uint)v[ItemType1Field]} "
                    + $"param1={(uint)v[FieldIndex("param1")]} "
                    + $"canEquip={((flags2 & (1u << 4)) != 0 ? 1 : 0)} "
                    + $"acctScope={((flags2 & (1u << 3)) != 0 ? 1 : 0)} "
                    + $"slot={(uint)v[FieldIndex("passive_equip_slot_id")]}"
                    + $"/{(uint)v[FieldIndex("active_equip_slot_id")]} "
                    + $"nameId={(uint)v[FieldIndex("name_id")]} "
                    + $"imageSet={(uint)v[FieldIndex("image_set_id")]} "
                    + $"model=\"{(string)v[ModelNameField]}\" "
                    + $"alias=\"{(string)v[TextureAliasField]}\"");
        }
    }

    /// <summary>
    /// The six wearable/account-item pairs <see cref="ZoneWardrobe"/> already asserts ownership
    /// for — the ones recovered from the client's own AcctItemConversions gate — plus the five
    /// ids the login burst dresses the character in. Between them they cover every path a skin
    /// takes: tile, ownership join, worn row and rendered attachment.
    /// </summary>
    private static readonly (uint Id, string What)[] ProbeIds =
    [
        (2158, "pair 1 wearable"), (1856, "pair 1 account"),
        (2038, "pair 2 wearable"), (2022, "pair 2 account"),
        (2827, "pair 3 wearable"), (2839, "pair 3 account"),
        (3250, "pair 4 wearable"), (3262, "pair 4 account"),
        (2125, "pair 5 wearable"), (3692, "pair 5 account"),
        (2570, "pair 6 wearable"), (3695, "pair 6 account"),
        (12, "worn slot 1 head"), (92, "worn slot 3 chest"),
        (86, "worn slot 4 legs"), (1355, "worn slot 10 back"),
        (68, "worn slot 7 hands"),
    ];

    private static byte[] BuildOnce()
    {
        Definition[] curated = _curated
            ?? throw new InvalidOperationException($"{nameof(Load)} was never called.");

        Definition[] definitions = curated;
        string source = "curated 48";

        // Which encoder writes the blocks. The curated path MUST stay on the literals-only one:
        // its 15,275 bytes are what twenty-four client sessions accepted and what --dump-onlogin
        // diffs against. See Lz4Block for why the two encoders are separate.
        bool realLz4 = false;

        // Whichever way UseFullCatalogue is set, one of the branches below is unreachable and the
        // compiler says so. Suppressed at both positions of the lever deliberately: this project
        // builds warning-clean, and a bisect that flips this const should not have to decide
        // whether a fresh warning means anything.
#pragma warning disable CS0162
        if (UseFullCatalogue)
        {
            _full ??= BuildFullCatalogue(curated);

            if (_full.Length <= curated.Length)
            {
                // GameData found no tree, or the sheet was empty. Falling back silently is how a
                // server ends up shipping 48 definitions while its log says 2,419.
                Console.WriteLine(
                    "[ITEMDEFS] ⚠ FULL CATALOGUE REQUESTED BUT UNAVAILABLE "
                        + $"({_full.Length} rows built) — falling back to the curated set.");
            }
            else if (SelfCheckCatalogue(_full))
            {
                definitions = _full;
                source = "full catalogue";
                realLz4 = true;
            }
            else
            {
                // SelfCheckCatalogue has already said what failed and why. The fallback is the
                // point: a block that does not round-trip here is a block the client answers with
                // "Failed to unserialize client item definition", and a login that names no item.
                Console.WriteLine(
                    "[ITEMDEFS] ⚠ falling back to the curated 48 — the full catalogue did not "
                        + "survive its own self-check.");
            }
        }
#pragma warning restore CS0162

        _onTheWire = definitions;
        _onTheWireSource = source;

        byte[] packet = Pack(definitions, realLz4);

        Console.WriteLine(
            $"[ITEMDEFS] built: {definitions.Length:N0} definitions x {Fields.Length} fields, "
                + $"{packet.Length:N0} bytes on the wire ({source}, "
                + $"{(realLz4 ? "LZ4 match finder" : "LZ4 literals-only")}), "
                + $"~{FragmentCount(packet.Length):N0} fragments at {SoeFragmentPayload} B");

        return packet;
    }

    /// <summary>
    /// The payload one SOE data fragment carries — <c>ReliableOutputStream</c>'s 512-byte datagram
    /// less its 4-byte header. Duplicated rather than exposed: this is for a log line, and widening
    /// the transport's surface so a packet builder can print a nicer number would be the wrong
    /// trade. Approximate on purpose — the first fragment also spends 4 bytes on the total length.
    /// </summary>
    private const int SoeFragmentPayload = 508;

    private static int FragmentCount(int packetBytes) =>
        (packetBytes + SoeFragmentPayload - 1) / SoeFragmentPayload;

    /// <summary>
    /// Compresses, decompresses and byte-compares EVERY definition before any of them is sent,
    /// and refuses the whole catalogue if one fails.
    ///
    /// <para>
    /// ⚠️ THIS IS THE ONLY PLACE AN ENCODER BUG CAN BE CAUGHT. The client's item-definition path
    /// fails the way everything on 1087 fails — <c>Failed to unserialize client item definition</c>
    /// at best, silence at worst — and it fails a whole login after the fact, at the cost of a
    /// click-test. A round trip against the raw fields is cheap, exhaustive over the real data,
    /// and runs before the socket is open.
    /// </para>
    /// <para>
    /// The u16 checks are here rather than only in <see cref="Pack"/> for the same reason: a
    /// definition that does not fit its length field is a diagnosable startup line, not a silently
    /// truncated block that reads as a field-order bug for a day.
    /// </para>
    /// </summary>
    private static bool SelfCheckCatalogue(Definition[] definitions)
    {
        long rawTotal = 0;
        long blockTotal = 0;
        long wrappedTotal = sizeof(uint);   // the item_defs_count that precedes the entries
        int largestBlock = 0;
        uint largestBlockId = 0;

        foreach (Definition definition in definitions)
        {
            byte[] raw = WriteBlock(definition);
            byte[] block = Lz4Block.Compress(raw);

            if (block.Length > ushort.MaxValue || raw.Length > ushort.MaxValue)
            {
                Console.WriteLine(
                    $"[ITEMDEFS] ⚠ self-check FAILED — definition {definition.Id} does not fit a "
                        + $"u16 length ({raw.Length:N0} raw, {block.Length:N0} compressed; the "
                        + "wire field is 16 bits).");
                return false;
            }

            byte[] roundTripped;

            try
            {
                roundTripped = Lz4Block.Decompress(block, raw.Length);
            }
            catch (InvalidDataException exception)
            {
                Console.WriteLine(
                    $"[ITEMDEFS] ⚠ self-check FAILED — definition {definition.Id} produced a block "
                        + $"the decoder rejected: {exception.Message}");
                return false;
            }

            if (!raw.AsSpan().SequenceEqual(roundTripped))
            {
                Console.WriteLine(
                    $"[ITEMDEFS] ⚠ self-check FAILED — definition {definition.Id} did not survive "
                        + $"the round trip ({raw.Length:N0} raw bytes in, {roundTripped.Length:N0} "
                        + $"out, first difference at offset {FirstDifference(raw, roundTripped)}).");
                return false;
            }

            rawTotal += raw.Length;
            blockTotal += block.Length;
            wrappedTotal += sizeof(uint) + sizeof(ushort) + sizeof(ushort) + block.Length;

            if (block.Length > largestBlock)
            {
                largestBlock = block.Length;
                largestBlockId = definition.Id;
            }
        }

        // The census fingerprint. Every number here is one a later run can be diffed against, and
        // the ratio is what justifies the packet being on the wire at all.
        Console.WriteLine(
            $"[ITEMDEFS] self-check OK — {definitions.Length:N0} definitions round-tripped "
                + "compress→decompress→compare, all lengths fit u16");
        Console.WriteLine(
            $"[ITEMDEFS] census: {rawTotal:N0} raw B → {blockTotal:N0} LZ4 B "
                + $"({(double)blockTotal / rawTotal:P1} of raw, {(double)rawTotal / blockTotal:F2}x), "
                + $"{wrappedTotal:N0} B wrapped, ~{FragmentCount((int)wrappedTotal):N0} fragments "
                + $"at {SoeFragmentPayload} B");
        Console.WriteLine(
            $"[ITEMDEFS] largest block: definition {largestBlockId} at {largestBlock:N0} B "
                + $"(u16 ceiling {ushort.MaxValue:N0})");

        return true;
    }

    private static int FirstDifference(byte[] left, byte[] right)
    {
        int shared = Math.Min(left.Length, right.Length);

        for (int i = 0; i < shared; i++)
        {
            if (left[i] != right[i])
            {
                return i;
            }
        }

        return shared;
    }

    private static byte[] Pack(IReadOnlyList<Definition> definitions, bool realLz4)
    {
        // Command_ItemDefinitions — base 0x09, sub 0x0047, little-endian on the wire.
        //
        // Was `09 00 47`, a big-endian sub-id the client reads as 0x4700: not a packet. The
        // schema's `0x9 0x4700:u16` is 0x0047 byte-swapped, the same defect as
        // `Command_RunSpeed`'s 0xc604. The registration table gives
        // `cCommandPacketIdItemDefinitions` = base 0x09, sub 0x0047, and the client's own
        // outbound packets fix the byte order.
        var w = new PacketWriter(64 * 1024);
        w.WriteUInt8(0x09);
        w.WriteUInt8(0x47);
        w.WriteUInt8(0x00);

        // Same stream contract as SendSelfToClient's payload_self: this u32 is the BYTE LENGTH
        // of everything after it, patched once known. Not a count.
        int lengthAt = w.ReserveUInt32();
        int start = w.Position;

        w.WriteUInt32((uint)definitions.Count);   // item_defs_count

        foreach (Definition definition in definitions)
        {
            // Per entry:  u32 ID  |  u16 compressedLen  |  u16 uncompressedLen  |  LZ4 block
            // and the block itself opens with the id AGAIN before the fields. The duplication
            // is the C server schema's, not a mistake — see the class remarks, where the
            // client's own `param1: 6` lookup proves the block is read this way.
            byte[] uncompressed = WriteBlock(definition);

            // ⚠️ The curated path stays on the literals-only encoder, unconditionally. Its output
            // is the 15,275-byte packet the client has accepted twenty-four times and the byte
            // oracle --dump-onlogin diffs against; a real encoder would produce a smaller, equally
            // valid, DIFFERENT block and quietly destroy that baseline. The full catalogue is the
            // only caller that gets the match finder, and every one of its blocks has already been
            // round-tripped by SelfCheckCatalogue before this loop runs.
            byte[] block = realLz4
                ? Lz4Block.Compress(uncompressed)
                : Lz4Block.CompressLiteralsOnly(uncompressed);

            // Both lengths are u16, so a single definition cannot exceed 64 KB once wrapped.
            // Nothing in this set comes close, but a silent truncation here would look exactly
            // like a field-order bug and cost a run to diagnose.
            if (block.Length > ushort.MaxValue || uncompressed.Length > ushort.MaxValue)
            {
                throw new InvalidDataException(
                    $"Item definition {definition.Id} does not fit a u16 length "
                        + $"({uncompressed.Length} raw, {block.Length} wrapped).");
            }

            w.WriteUInt32(definition.Id);               // ID, outside the block
            w.WriteUInt16((ushort)block.Length);        // compressed length
            w.WriteUInt16((ushort)uncompressed.Length); // uncompressed length
            w.WriteBytes(block);
        }

        w.PatchUInt32(lengthAt, (uint)(w.Position - start));
        return w.ToArray();
    }

    /// <summary>The uncompressed per-definition block: the id, then the 71 fields in order.</summary>
    private static byte[] WriteBlock(Definition definition)
    {
        var inner = new PacketWriter(512);
        inner.WriteUInt32(definition.Id);

        for (int f = 0; f < Fields.Length; f++)
        {
            object value = definition.Values[f];

            switch (Fields[f].Kind)
            {
                case FieldKind.U8:
                    inner.WriteUInt8((byte)(uint)value);
                    break;
                case FieldKind.U32:
                    inner.WriteUInt32((uint)value);
                    break;
                case FieldKind.I32:
                    inner.WriteInt32((int)value);
                    break;
                case FieldKind.Bool:
                    inner.WriteBool((uint)value != 0);
                    break;
                case FieldKind.String:
                    inner.WriteString((string)value);
                    break;
                case FieldKind.EmptyList:
                    inner.WriteUInt32(0);
                    break;
            }
        }

        return inner.ToArray();
    }

    /// <summary>
    /// The full 2017 catalogue, from <see cref="GameData.ClientItemDefinitions"/> — the 1087
    /// client's OWN <c>ClientItemDefinitions.txt</c>, 2,419 rows of 73 columns.
    ///
    /// <para>
    /// The 73 columns do not all ride the wire. Sixty-five of them do — fifty-two as fields and
    /// thirteen as bits of the two flag bytes — and EIGHT have no wire field at all:
    /// <c>CODE_FACTORY_NAME</c>, <c>SHADER_PARAMETER_GROUP_ID</c>, <c>USE_REQUIREMENT_ID</c>,
    /// <c>PLAYER_STUDIO_DISPLAY_NAME</c>, <c>USE_ITEM_RETICLE_ID</c>,
    /// <c>INTERACTION_ANIMATION_ID</c>, <c>FLAG_HIDE_ON_CLIENT</c> and
    /// <c>LOCATE_DESCRIPTION_ID</c>. In the other direction sixteen wire fields have no column
    /// and are written as zero — see the <c>null</c> entries in <see cref="Fields"/>.
    /// </para>
    /// <para>
    /// ⚠️ THE CURATED 48 WIN THEIR OWN IDS. Their values come from
    /// <c>data\2016\dataSources\ServerItemDefinitions.json</c>, which is the 2016 cut, and the
    /// 2017 sheet disagrees with it for 28 of the 71 fields — most consequentially
    /// <c>MODEL_NAME</c>, which the 2017 sheet leaves EMPTY for 29 of the 48. Law 2 says the
    /// client strips anything with an empty MODEL_NAME on self-apply, so taking the 2017 value
    /// would silently undress the character. The 2016 values are the ones with a working outfit
    /// behind them, so they override; every disagreement is logged rather than swallowed, and
    /// which cut is actually right for 1087 is a question for its own run.
    /// </para>
    /// </summary>
    private static Definition[] BuildFullCatalogue(Definition[] curated)
    {
        Datasheet sheet = GameData.ClientItemDefinitions;

        if (sheet.RowCount == 0)
        {
            Console.WriteLine(
                "[zone] item definitions: ClientItemDefinitions has 0 rows — no full catalogue. "
                    + "Is the reference data tree present? See [DATA] lines above.");
            return [];
        }

        var curatedById = curated.ToDictionary(d => d.Id);
        var definitions = new List<Definition>(sheet.RowCount);

        // field index -> (how many of the curated 48 the sheet disagrees with, first example)
        var disagreements = new Dictionary<int, (int Count, string? Example)>();
        int unparsable = 0;
        string? firstUnparsable = null;
        int overridden = 0;
        int modelFilled = 0;
        int aliasFilled = 0;
        int itemType1Filled = 0;

        foreach (string[] row in sheet.Rows)
        {
            object[] values = new object[Fields.Length];

            for (int f = 0; f < Fields.Length; f++)
            {
                values[f] = ResolveFromSheet(sheet, row, Fields[f], ref unparsable, ref firstUnparsable);
            }

            uint id = (uint)values[0];

            if (curatedById.TryGetValue(id, out Definition oracle))
            {
                for (int f = 0; f < Fields.Length; f++)
                {
                    if (values[f].Equals(oracle.Values[f]))
                    {
                        continue;
                    }

                    (int count, string? example) = disagreements.GetValueOrDefault(f);
                    disagreements[f] = (
                        count + 1,
                        example ?? $"id {id}: sheet {Show(values[f])} vs curated {Show(oracle.Values[f])}");
                }

                definitions.Add(oracle);   // the curated values win — see the remarks
                overridden++;
            }
            else
            {
                ApplyFieldFixes(id, values, ref modelFilled, ref aliasFilled, ref itemType1Filled);
                definitions.Add(new Definition(id, values));
            }
        }

        Console.WriteLine(
            $"[zone] item definitions: full catalogue built — {definitions.Count:N0} rows from "
                + $"{sheet.Name} ({sheet.Columns.Count} columns), {overridden} of them overridden "
                + "by the curated 48.");

        // Same treatment as UseFullCatalogue: one of these branches is unreachable whichever way
        // the const is set, and a bisect should not have to decide whether a fresh warning means
        // anything. See the lever's remarks.
#pragma warning disable CS0162
        if (FullCatalogueFieldFixes)
        {
            Console.WriteLine(
                $"[ITEMDEFS] field fixes applied to the {definitions.Count - overridden:N0} "
                    + $"non-curated rows: {modelFilled:N0} MODEL_NAME filled from the 2016 floor, "
                    + $"{aliasFilled:N0} TEXTURE_ALIAS, {itemType1Filled:N0} ITEM_TYPE_1 derived "
                    + "from ITEM_TYPE (reference packer parity). The curated 48 are untouched.");
        }
        else
        {
            Console.WriteLine(
                "[ITEMDEFS] ⚠ field fixes OFF — the 2,371 non-curated rows go out as the raw 2017 "
                    + "sheet, MODEL_NAME blank for ~615 apparel ids. This is the exact form the "
                    + "2026-08-20 clicks saw with the wardrobe empty.");
        }
#pragma warning restore CS0162

        if (unparsable > 0)
        {
            Console.WriteLine(
                $"[zone]   ⚠️ {unparsable:N0} numeric cell(s) did not parse and were written as 0. "
                    + $"First: {firstUnparsable}");
        }

        if (disagreements.Count > 0)
        {
            Console.WriteLine(
                $"[zone]   {disagreements.Count} field(s) where the 2017 sheet disagrees with the "
                    + "curated 2016 values (curated wins this wave):");

            foreach ((int f, (int count, string? example)) in disagreements.OrderByDescending(kv => kv.Value.Count))
            {
                Console.WriteLine(
                    $"[zone]     {Fields[f].Name} ({Fields[f].Column ?? "no column"}): "
                        + $"{count}/{curated.Length} — e.g. {example}");
            }
        }

        return [.. definitions];
    }

    /// <summary>The index of a wire field by its schema name. Throws rather than returning -1:
    /// a renamed field must fail at boot, not silently stop being fixed.</summary>
    private static int FieldIndex(string name) =>
        Array.FindIndex(Fields, f => f.Name == name) is int found and >= 0
            ? found
            : throw new InvalidOperationException($"No wire field named '{name}'.");

    private static readonly int ModelNameField = FieldIndex("model_name");
    private static readonly int TextureAliasField = FieldIndex("texture_alias");
    private static readonly int ItemTypeField = FieldIndex("item_type");
    private static readonly int ItemType1Field = FieldIndex("item_type_1");

    /// <summary>
    /// The corrections in <see cref="FullCatalogueFieldFixes"/>, applied to ONE non-curated row.
    ///
    /// <para>
    /// Order matters: the alias may only be inherited once the mesh it belongs to is known, so
    /// the model is resolved first and the 2016 alias is taken only when the 2016 row described
    /// the SAME mesh. That is the item-2364 rule from <see cref="GameData.TextureAliasOf"/>,
    /// minus its <c>"Default"</c> floor — inventing "Default" here would put a string on the wire
    /// that none of the 48 client-accepted definitions carry.
    /// </para>
    /// </summary>
    private static void ApplyFieldFixes(
        uint id, object[] values, ref int modelFilled, ref int aliasFilled, ref int itemType1Filled)
    {
#pragma warning disable CS0162
        if (!FullCatalogueFieldFixes)
        {
            return;
        }
#pragma warning restore CS0162

        if ((string)values[ModelNameField] is { Length: 0 }
            && GameData.ModelNameOf(id) is { Length: > 0 } model)
        {
            values[ModelNameField] = model;
            modelFilled++;
        }

        if ((string)values[TextureAliasField] is { Length: 0 }
            && GameData.ServerItemDefinitions2016.TryGetValue(id, out JsonElement row2016)
            && Text(row2016, "TEXTURE_ALIAS") is { Length: > 0 } alias2016
            && SameMesh(Text(row2016, "MODEL_NAME"), (string)values[ModelNameField]))
        {
            values[TextureAliasField] = alias2016;
            aliasFilled++;
        }

        if ((uint)values[ItemType1Field] == 0 && (uint)values[ItemTypeField] is uint itemType and > 0)
        {
            values[ItemType1Field] = itemType;
            itemType1Filled++;
        }
    }

    private static string Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object
            && row.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim() ?? string.Empty
                : string.Empty;

    /// <summary>Two .adr names for the same mesh family, ignoring how each spells the gender —
    /// the 2016 definitions template it, a handful of 2017 rows bake it in.</summary>
    private static bool SameMesh(string left, string right) =>
        left.Length > 0
        && right.Length > 0
        && MeshKey(left) == MeshKey(right);

    private static string MeshKey(string modelName) =>
        modelName
            .Trim()
            .ToLowerInvariant()
            .Replace("<gender>", string.Empty, StringComparison.Ordinal)
            .Replace("female", string.Empty, StringComparison.Ordinal)
            .Replace("male", string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// One wire value out of one datasheet row.
    ///
    /// <para>
    /// A non-numeric cell in a numeric column is COUNTED and written as zero rather than thrown
    /// on. 2,419 rows of third-party data is not a place where one odd cell should cost the whole
    /// catalogue — but a silently-zeroed field is exactly what this project keeps being bitten
    /// by, so the count and the first example are printed. Zero occurrences is the expected
    /// reading.
    /// </para>
    /// </summary>
    private static object ResolveFromSheet(
        Datasheet sheet, string[] row, Field field, ref int unparsable, ref string? firstUnparsable)
    {
        if (field.Column == Flags1)
        {
            return PackFlags(sheet, row, Flags1Bits);
        }

        if (field.Column == Flags2)
        {
            return PackFlags(sheet, row, Flags2Bits);
        }

        if (field.Column is null)
        {
            return field.Kind switch
            {
                FieldKind.String => string.Empty,
                FieldKind.I32 => 0,
                _ => 0u,
            };
        }

        string cell = sheet.String(row, field.Column);

        if (field.Kind == FieldKind.String)
        {
            return cell;
        }

        if (cell.Length == 0)
        {
            return field.Kind == FieldKind.I32 ? 0 : 0u;
        }

        if (!long.TryParse(cell, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
        {
            unparsable++;
            firstUnparsable ??= $"{field.Column} = \"{cell}\" (field {field.Name})";
            return field.Kind == FieldKind.I32 ? 0 : 0u;
        }

        // The sheet writes "no value" as -1 in several unsigned columns; unchecked truncation
        // reproduces what the 48-definition JSON carries for the same cells.
        return field.Kind == FieldKind.I32 ? (int)parsed : unchecked((uint)parsed);
    }

    private static uint PackFlags(Datasheet sheet, string[] row, (string Column, int Bit)[] bits)
    {
        uint packed = 0;

        foreach ((string column, int bit) in bits)
        {
            if (sheet.HasColumn(column) && sheet.String(row, column) is { Length: > 0 } cell
                && cell != "0")
            {
                packed |= 1u << bit;
            }
        }

        return packed;
    }

    private static string Show(object value) =>
        value is string text ? $"\"{text}\"" : value.ToString() ?? "null";
}
