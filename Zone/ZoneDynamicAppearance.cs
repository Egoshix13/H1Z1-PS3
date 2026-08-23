using System.IO.Compression;
using System.Security.Cryptography;
using LoginServer.Data;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// ReferenceData.DynamicAppearance (0x17 0x06) — the SKIN tables.
///
/// A skin is not art the client looks up by name. It is an item id resolved through three
/// joined tables into a set of shader parameter values:
///
///   ITEM_APPEARANCE_DEFINITIONS   item id  -> model id + shader_parameter_group_id
///   SHADER_SEMANTIC_DEFINITIONS   group id -> which semantic slots that group fills
///   SHADER_PARAMETER_DEFINITIONS  group id -> the values, one row per semantic
///
/// The client ships none of it: its own <c>ClientItemDefinitions.txt</c> has zero rows using
/// <c>OVERLAY_TEXTURE</c>, so every skin the pre-Season-3 client ever displayed arrived from the
/// server through this packet. The artifact settles it harder still — the three
/// <c>*Definitions.txt</c> datasheets are in NO client pack (all 256 <c>Assets_*.pack</c> were
/// checked), so they only ever arrived over 0x17 06.
///
/// SCHEMA READING VALIDATED AGAINST REAL DATA. The reference's
/// <c>sampleData/dynamicappearance.json</c> has all three sections with field names matching the
/// schema one for one, including the doubled-id pattern the weapon table also uses
/// (<c>ID</c> outside, <c>ITEM_APPEARANCE_DATA.ID</c> inside = schema <c>id</c> + <c>data_id</c>).
/// That is the third independent confirmation of this schema-reading approach.
///
/// <para>
/// ⚠️ SUPERSEDED NOTE, KEPT BECAUSE IT RECORDS WHY THE PACKET WAS A THREE-ROW STUB UNTIL
/// 2026-08-15 EVENING. It read:
/// <i>"SIZE IS THE REAL PROBLEM, NOT THE LAYOUT. The reference's full table is 58 MB. It cannot
/// go on the wire as one packet ... What is written here is a deliberately tiny subset — three
/// rows total — whose only job is to answer whether the client ACCEPTS the packet shape at
/// all."</i>
/// The 58 MB figure was the 2016 JS2016 dump. The TS side solved this by TRIMMING rather than
/// compressing: <c>scripts/genDynamicAppearance1087.js</c> emits
/// <c>data/2017/dataSources/dynamicappearance_1087.json</c>, the KOTK apparel + weapon-skin
/// catalogue only, in the SAME id space (no renumbering). That file is 1,476 item appearances /
/// 714 shader semantics / 20,845 shader parameters and packs to ~1.18 MB — large, but one
/// packet, and it is what the TS server has been shipping successfully since round 15.
/// </para>
///
/// <para>
/// FRAMING, byte-walked against the reader decompile
/// (<c>out/dynamicappearance_1087_wire_and_datasheets_20260815.c</c> §2-4) before this was ever
/// enabled:
/// <code>
///   FUN_140389f10   u8 0x17, u8 0x06, then THREE bare arrays. No stream length. No LZ4.
///   FUN_140387510   ITEM_APPEARANCE_DEFINITIONS: i32 count, per element u32 key then
///                   FUN_1403701a0 = SIX u32 into a 0x38 node -> 28 bytes/element
///   FUN_14037eb20   SHADER_SEMANTIC_DEFINITIONS: i32 count, per element u32 key then
///                   FUN_14037d990 = i32 count + that many u32 into an ordered set
///   FUN_14037fdb0   SHADER_PARAMETER_DEFINITIONS: i32 count, per element u32 key then
///                   FUN_140378dc0 = string, 4 x u32 float, u32, u8 bool, string, u32
/// </code>
/// The TS 1087 schema (<c>ClientProtocol_1087/referenceData.ts</c> entry <c>0x1706</c>) declares
/// exactly that, and the TS packer writes strings as u32 length + bytes and booleans as one
/// byte — the same primitives <see cref="PacketWriter"/> writes. So matching the TS wire framing
/// here is matching the reader, not matching TypeScript.
/// </para>
///
/// <para>
/// ⚠️ THE FIRST BISECT LEVER IS <see cref="ZoneOnLogin"/>'s <c>SendDynamicAppearance</c>, the
/// direct analogue of the TS <c>DYNAMIC_APPEARANCE_1087_ENABLED</c> (zoneserver.ts:45). Flip it
/// to <c>false</c> and rebuild to return to the exact pre-2026-08-15 login sequence. The SECOND
/// lever is <see cref="EquipmentShaderGroupsEnabled"/> below (the TS
/// <c>KOTK_EQUIPMENT_SHADER_GROUPS_1087</c>) — a two-step bisect, in that order, exactly as the
/// TS HANDOFF prescribes.
/// </para>
///
/// <para>
/// ⚠️ KNOWN RISK, LOGGED RATHER THAN FIXED: at ~1.18 MB this packet becomes ~2,350 SOE
/// DataFragments in one burst, and <see cref="Soe.ReliableOutputStream"/>'s resend cache holds
/// 1,024. If the client reports OutOfOrder for a sequence more than 1,024 datagrams back, the
/// resend logs "not in cache" and the stream is dead. That is the FIRST thing to read in the log
/// if enabling this stalls the login — not the table contents. The sequence number itself is
/// fine (u16, 65,535 per session). The TS server ships the same bytes over an SOE layer with a
/// larger window.
/// </para>
///
/// Pre-registered rejection rule, same as <see cref="ZoneItemDefinitions"/> and
/// <see cref="ZoneWeaponDefinitions"/>: if the client logs
/// <c>failed to unserialize a packet to process</c> at a size resembling this packet's, the
/// shape or the compression is wrong. Absence of that line at this size is what counts as
/// accepted.
/// </summary>
internal static class ZoneDynamicAppearance
{
    /// <summary>
    /// TINT ON THE WIRE — the second bisect lever, and the direct port of the TS
    /// <c>KOTK_EQUIPMENT_SHADER_GROUPS_1087</c> (zoneserver.ts:93).
    ///
    /// <para>
    /// Two things ride on this being true, and they are the same fact seen from both ends:
    /// </para>
    /// <list type="number">
    /// <item>SHADER_SEMANTIC_DEFINITIONS goes on the wire POPULATED. Sending it empty is not a
    ///   no-op — the reader <c>FUN_14037eb20</c> frees every node before refilling, so an empty
    ///   array WIPES the client's ITEM_ID -> appearance-row index, and with it the only route
    ///   the client has from an ITEM_ID to a shader parameter group when it composes a character
    ///   LOCALLY (wardrobe preview, and the local player's own recomposite
    ///   <c>FUN_140582990</c>). That is law 7, and round 13 paid for it.</item>
    /// <item><see cref="ShaderGroupsByItem"/> — the ITEM_ID -> row-id map
    ///   <see cref="ZoneCharacterEquipment"/> answers attachment SHADER_PARAMETER_GROUPs from —
    ///   is built FROM THE ROWS THIS PACKET TRANSMITS. A sent id can therefore never miss in the
    ///   client's by-ID table. That is what makes the tint safe where 2026-08-12 was not: that
    ///   run hung every Solo transfer at WaitForWorldReady/ActorReadyToDraw=0 because equipment
    ///   carried semantics the client had no definitions for.</item>
    /// </list>
    ///
    /// <para>
    /// Setting this to <c>false</c> sends SHADER_SEMANTIC_DEFINITIONS empty AND empties the
    /// equipment map, which is the round-13 behaviour: table present, no tint. It is a strictly
    /// smaller change than turning the whole packet off, which is why it is the SECOND lever.
    /// </para>
    /// </summary>
    internal const bool EquipmentShaderGroupsEnabled = true;

    /// <summary>
    /// ROUND 22, appearance-table agent - <b>SHIP the reference implementation's TABLE, NOT OUR DATASHEET'S.</b>
    ///
    /// <para>
    /// The user's symptom was "most skins are grey". Round 22's skins-tint agent proved the wire
    /// SHAPE correct and then measured the only remaining difference: <b>coverage</b>. The
    /// reference implementation click-proven server - the one whose character is visibly wearing skins - sends a
    /// <c>ReferenceData.DynamicAppearance</c> covering 1,667 item ids; ours covered 714. An item
    /// with no row in this table has no tint by ANY route (the three appearance datasheets are in
    /// no client pack - all 256 <c>Assets_*.pack</c> checked), so its tintable mesh composites
    /// <c>DecalTint</c>=<c>white.dds</c> / <c>TilingTint</c>=<c>grey.dds</c>. <b>That is the
    /// grey.</b>
    /// </para>
    ///
    /// <para>
    /// With this <c>true</c> the packet is the reference's, byte for byte:
    /// <c>Data\capturedDynamicAppearance.bin</c> is the 6,625,396-byte <c>0x17 06</c> he sent in
    /// session udp/1119:52748 of <c>research/captures/game_clean.pcapng</c>, deflated to
    /// 664,385 bytes on disk. It is decoded at boot into the same row objects the datasheet path
    /// uses, re-packed through the same three writers below, and the result is compared to the
    /// captured bytes - if a single byte differs the packet is refused and this falls back to the
    /// datasheet table rather than shipping something nobody has checked.
    /// </para>
    ///
    /// <para>
    /// It settles three things at once that could not be settled separately (law 1: the capture
    /// outranks our data sheet):
    /// </para>
    /// <list type="number">
    /// <item><b>952 more tintable item ids</b> (714 -&gt; 1,666 with a non-zero ITEM_ID).</item>
    /// <item><b>The 95 disagreeing appearance rows.</b> Of the 1,476 rows we already sent, 95
    ///   differ from the reference wire: 51 name a different <c>SHADER_PARAMETER_GROUP_ID</c> (row 35 ours
    ///   1851 / the reference's 28; row 336 - item 2778, a backpack the user wore at 19:35 - ours 252 / the reference's
    ///   3264), 44 a different <c>GENDER_ID</c>, 2 a different <c>MODEL_ID</c>, 1 a different
    ///   inner id. Ours match <c>data/2016/sampleData/dynamicappearance.json</c> exactly, so this
    ///   is a different cut of the same dump; the reference's is the one a client demonstrably renders skins
    ///   from.</item>
    /// <item><b>46 shared shader-parameter groups whose parameter rows differ</b> - and, decisively,
    ///   the 851 parameter groups the reference's appearance rows reference that we never transmitted.
    ///   Adopting the reference's group IDS without the reference's groups would have been the 2026-08-12
    ///   <c>ActorReadyToDraw=0</c> hang (law 7); adopting both together cannot be, because every
    ///   id in the packet is defined by the same packet.</item>
    /// </list>
    ///
    /// <para>
    /// <b>Cost, measured not assumed:</b> 1,183,658 -&gt; 6,625,396 bytes, ~2,349 -&gt; ~13,146 SOE
    /// fragments. There is no compressed form to fall back on: the 1087 reader
    /// (<c>FUN_140389f10</c>) reads three bare arrays with no stream length and no LZ4, and the
    /// reference's own <c>0x1706</c> schema declares plain fields with no packer - so the reference implementation's
    /// 6.6 MB went out uncompressed too, and the client accepted it. The transport this rides is
    /// the round-17 ack-evicted <see cref="Soe.ReliableOutputStream"/> with round-21 pacing, which
    /// has no fixed cache ceiling to overflow.
    /// </para>
    ///
    /// <para>
    /// Set to <c>false</c> to return to the 1,183,658-byte datasheet table, byte-identical to
    /// round 22's merged main. That is the one-variable revert.
    /// </para>
    /// </summary>
    internal const bool CapturedAppearanceTable = true;

    /// <summary>The capture, deflated. Regenerate with
    /// <c>node tools/tsoracle\appearance-oracle.js &lt;captured_dynappearance.json&gt;
    /// &lt;outDir&gt; &lt;compare.bin&gt; --asset &lt;Data dir&gt;</c>, which packs the decoded rows with
    /// the REFERENCE server's own 1087 packer and only then writes the asset.</summary>
    private const string CapturedTableAsset = "capturedDynamicAppearance.bin";

    /// <summary>Length of the reference implementation's captured <c>0x17 06</c>, from the pcap. The decoder
    /// consumes it to the last byte and the re-packer reproduces it exactly; both are
    /// asserted.</summary>
    private const int CapturedPacketBytes = 6_625_396;

    private const string CapturedPacketMd5 = "59d33ecb0580512fa13c4a78d69d084b";

    private const int CapturedItemAppearanceRows = 3_551;
    private const int CapturedShaderSemanticRows = 1_667;
    private const int CapturedShaderParameterRows = 119_158;

    /// <summary>Which table the packet in <see cref="Build"/> actually came from. Read by the
    /// census and by <c>--selftest-appearance</c> so a fallback can never be silent.</summary>
    public static string TableSource { get; private set; } = "(not packed yet)";

    /// <summary>
    /// One real row from the reference's table, kept whole rather than invented:
    /// item 2411 -> model 9506, gender 1, shader group 1.
    ///
    /// <para>
    /// This is now the FALLBACK, used only when <see cref="GameData.DynamicAppearance"/> loaded
    /// no rows — i.e. on a machine with no reference checkout. It is kept rather than deleted
    /// because it is the shape that was reasoned out against the decompile by hand, and because
    /// a server that boots without the data tree must still produce a well-formed packet rather
    /// than an empty one (an empty SHADER_SEMANTIC_DEFINITIONS wipes the client index — see
    /// <see cref="EquipmentShaderGroupsEnabled"/>).
    /// </para>
    /// </summary>
    private const uint SampleItemId = 2411;
    private const uint SampleModelId = 9506;
    private const uint SampleShaderGroupId = 1;

    /// <summary>
    /// ITEM_ID -> the ITEM_APPEARANCE_DEFINITIONS ROW IDS for that item, built from the rows
    /// this packet actually transmits.
    ///
    /// <para>
    /// <b>Row ids, not semantic ids.</b> The name SHADER_SEMANTIC_ID on the wire is a misnomer
    /// inherited from the schema. <c>out/dynamicappearance_1087_equipment_shader_group_20260815.c</c>:
    /// the datasheet binder <c>FUN_14170b510</c> inserts each row's <c>ID</c> column into a set
    /// keyed by that row's <c>ITEM_ID</c>, and the matching serialiser <c>FUN_14170adc0</c>
    /// emits exactly that container as the wire's SHADER_SEMANTIC_DEFINITIONS array. So the
    /// array is "item id -> its appearance rows", and an equipment attachment's
    /// SHADER_PARAMETER_GROUP carries the same row ids.
    /// </para>
    /// <para>
    /// Two entries per item normally (one per gender); four for the 21 hooded chest items.
    /// </para>
    /// </summary>
    public static IReadOnlyDictionary<uint, uint[]> ShaderGroupsByItem => Packed.Value.Groups;

    /// <summary>
    /// ROUND 25. One <c>ITEM_APPEARANCE_DEFINITIONS</c> row as the client will read it, keyed by
    /// row id - <b>after</b> the reference overlay, i.e. the values that are actually on the wire.
    /// </summary>
    internal readonly record struct AppearanceRow(
        uint Item, uint Model, uint Gender, uint Group, string Mesh);

    /// <summary>The packed packet and the three indexes built from the SAME rows it contains, so
    /// nothing can answer a question about the wire out of data the wire does not carry.</summary>
    internal readonly record struct PackedTable(
        byte[] Bytes,
        Dictionary<uint, uint[]> Groups,
        Dictionary<uint, AppearanceRow> Rows,
        Dictionary<uint, (string DecalTint, string TilingTint)> Tints);

    /// <summary>Row id -&gt; the row, as transmitted. The census reads it to say which mesh the
    /// client will pick for a given body, which is what "did the skin cover the model?" asks.
    /// </summary>
    internal static IReadOnlyDictionary<uint, AppearanceRow> RowsById => Packed.Value.Rows;

    /// <summary>
    /// SHADER_PARAMETER_GROUP_ID -&gt; the two texture parameters that decide whether a tintable
    /// mesh shows a pattern or a flat colour. <c>white.dds</c> / <c>grey.dds</c> / "" ARE the
    /// untinted composite - that is what "the skin is grey" looks like from the data side.
    /// </summary>
    internal static IReadOnlyDictionary<uint, (string DecalTint, string TilingTint)> GroupTints =>
        Packed.Value.Tints;

    /// <summary>The two indexes above, built from the rows the packet actually transmits.</summary>
    private static (Dictionary<uint, AppearanceRow> Rows,
        Dictionary<uint, (string, string)> Tints) BuildIndexes(DynamicAppearanceTable table)
    {
        var rows = new Dictionary<uint, AppearanceRow>();
        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            rows[row.Id] = new AppearanceRow(
                row.Data.ItemId,
                row.Data.ModelId,
                row.Data.GenderId,
                row.Data.ShaderParameterGroupId,
                GenderModels.MeshOfModelId(row.Data.ModelId));
        }

        var tints = new Dictionary<uint, (string, string)>();
        foreach (ShaderParameterDefinition parameter in table.ShaderParameterDefinitions)
        {
            tints.TryGetValue(parameter.Id, out (string Decal, string Tiling) pair);
            if (string.Equals(parameter.Data.Semantic, "DecalTint", StringComparison.Ordinal))
            {
                pair.Decal = parameter.Data.TextureDefault ?? string.Empty;
            }
            else if (string.Equals(parameter.Data.Semantic, "TilingTint", StringComparison.Ordinal))
            {
                pair.Tiling = parameter.Data.TextureDefault ?? string.Empty;
            }
            else
            {
                continue;
            }

            tints[parameter.Id] = pair;
        }

        return (rows, tints);
    }

    /// <summary>The packet, packed ONCE. At ~1.18 MB this is not something to rebuild per login
    /// — the TS side caches it at boot for the same reason (packDynamicAppearance1087).</summary>
    public static byte[] Build() => Packed.Value.Bytes;

    // =============================================================================================
    // ROUND 23 — THE MESH ROUTE. `ITEM_APPEARANCE_DEFINITIONS.MODEL_ID` -> Models.json -> .adr.
    // =============================================================================================

    /// <summary>
    /// ROUND 23 off-switch for the whole mesh route. <c>false</c> = <see cref="MeshFor"/> always
    /// answers "", i.e. exactly the round-22 behaviour.
    /// </summary>
    internal const bool AppearanceMeshes = true;

    /// <summary>
    /// ITEM_ID -&gt; (male mesh, female mesh), read out of the appearance rows THIS SERVER
    /// TRANSMITS and resolved through <see cref="GenderModels.MeshOfModelId"/>.
    ///
    /// <para>
    /// <b>Why this exists (round 23).</b> 8 of the 10 tiles the user clicked in the 21:16 session
    /// resolved to items whose MODEL_NAME is empty in the client's 2017 sheet AND in the 2016
    /// server sheet, so the server dressed the character in the CATEGORY PROTOTYPE's mesh:
    /// five different backpack tiles all put the identical
    /// <c>SurvivorMale_Back_Backpack_Military.adr</c> on him. The appearance table knows better
    /// and always did — every one of those items has an ITEM_APPEARANCE_DEFINITIONS row naming a
    /// <c>MODEL_ID</c>, per gender:
    /// </para>
    /// <code>
    ///   3964 -> 9699/9700  Back_Backpack_Survivor        (we sent Backpack_Military)
    ///   3888 -> 10111/10112 Back_Backpack_Urban          (we sent Backpack_Military)
    ///   3930 -> 9638/9641  Chest_Jacket_Suit             (we sent Chest_Shirt_TintTshirt)
    ///   3928 -> 9739/9740  Chest_Hoodie_Down_Tintable    (we sent Chest_Shirt_TintTshirt)
    ///   3898 -> 9756/9755  Feet_WrestlingBoots           (we sent Feet_Workboots)
    ///   3929 -> 9632/9633  Feet_Conveys_Tintable         (we sent Feet_Workboots)
    /// </code>
    /// <para>
    /// <b>Why the table is allowed to answer this.</b> The reference server's own resolver
    /// (<c>kotkskins.ts resolveKotkAppearance</c>) has no such route — it has a hand-audited
    /// <c>KOTK_MODEL_NAME_OVERRIDES</c> of THREE ids instead, written by a human who worked them
    /// out one at a time. This route reproduces all three EXACTLY and per gender, with nothing
    /// entered by hand (2158 -&gt; Head_Hat_BaseballCap, 2254 -&gt; Eyes_Glasses_MetalFrame,
    /// 2668 -&gt; Hands_Gloves_Fingerless). A mechanism that independently reproduces every
    /// hand-audited answer is the mechanism those answers came from.
    /// </para>
    /// <para>
    /// <b>Why it is a FALLBACK and not an override.</b> Law 1: the capture wins. the reference implementation's
    /// wire dresses the reference's second character's legs (item 2109) in
    /// <c>SurvivorFemale_Legs_Pants_Leggings.adr</c>, which is the 2016 sheet's MODEL_NAME — while
    /// the appearance table's MODEL_ID for 2109 is 10006/10007
    /// (<c>Legs_Pants_StraightLeg</c>). So where a sheet has an answer the sheet keeps it, and 83
    /// of the 387 apparel items where both sources speak would otherwise have been changed on no
    /// evidence. The ONE documented exception is the NoTint downgrade — see
    /// <c>ZoneWardrobe.MeshOf</c>.
    /// </para>
    /// <para>
    /// Built by DECODING the packet this server actually sends, so the mesh route can never name
    /// an item the wire did not carry — the same law-7 guarantee <see cref="ShaderGroupsByItem"/>
    /// has, obtained the same structural way rather than by a check.
    /// </para>
    /// </summary>
    private static readonly Lazy<Dictionary<uint, (string? Male, string? Female)>> Meshes =
        new(BuildMeshes, LazyThreadSafetyMode.ExecutionAndPublication);

    private static Dictionary<uint, (string? Male, string? Female)> BuildMeshes()
    {
        var meshes = new Dictionary<uint, (string? Male, string? Female)>();

        if (!AppearanceMeshes || !GenderModels.ModelIdMeshes || GenderModels.ModelRowCount == 0)
        {
            return meshes;
        }

        DynamicAppearanceTable table;
        try
        {
            table = Decode(Build());
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[SKIN] appearance meshes: the transmitted table did not decode ({e.Message}) — "
                    + "the MODEL_ID mesh route is OFF for this run.");
            return meshes;
        }

        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            uint itemId = row.Data.ItemId;
            if (itemId == 0)
            {
                continue;
            }

            string mesh = GenderModels.MeshOfModelId(row.Data.ModelId);
            if (mesh.Length == 0)
            {
                continue;
            }

            meshes.TryGetValue(itemId, out (string? Male, string? Female) pair);

            // GENDER_ID 1 male, 2 female, 0 = "either" (the 21 hooded chest items carry four rows,
            // two of them gender 0). A gender-0 row fills whichever side is still empty, and the
            // baked prefix of the mesh itself is the tie-break — the row's own model tells us
            // which body it is for far more reliably than a zeroed column does.
            uint declared = row.Data.GenderId != 0
                ? row.Data.GenderId
                : GenderModels.BakedGenderOf(mesh);

            if (declared == GenderModels.Female)
            {
                if (pair.Female is not { Length: > 0 })
                {
                    pair.Female = mesh;
                }
            }
            else if (declared == GenderModels.Male)
            {
                if (pair.Male is not { Length: > 0 })
                {
                    pair.Male = mesh;
                }
            }
            else
            {
                // A genderless mesh (Weapon_*.adr) — it is both.
                pair.Male ??= mesh;
                pair.Female ??= mesh;
            }

            meshes[itemId] = pair;
        }

        return meshes;
    }

    /// <summary>How many item ids the mesh route can answer for, for the boot census.</summary>
    internal static int MeshItemCount => Meshes.Value.Count;

    /// <summary>
    /// The mesh the appearance table names for an item, in the templated
    /// <c>Survivor&lt;gender&gt;_…</c> spelling whenever the two genders' rows are the same mesh
    /// spelled twice, or "" when the table has no model for it.
    /// </summary>
    internal static string MeshFor(uint itemDefinitionId, uint gender = GenderModels.Male) =>
        Meshes.Value.TryGetValue(itemDefinitionId, out (string? Male, string? Female) pair)
            ? GenderModels.Templated(pair.Male ?? string.Empty, pair.Female ?? string.Empty, gender)
            : string.Empty;

    /// <summary>
    /// ⚠️ ROUND 22 — <b>THE GREY CENSUS.</b> How many of the items the wardrobe can actually put
    /// on the character have an ITEM_APPEARANCE_DEFINITIONS row in the table this server
    /// TRANSMITS, and the id list of the ones that do not.
    ///
    /// <para>
    /// It exists because "the skin is grey" had no server-side reading. The three appearance
    /// datasheets are in NO client pack — all 256 <c>Assets_*.pack</c> were checked
    /// (<c>out/dynamicappearance_1087_wire_and_datasheets_20260815.c</c> §8) — so an item with no
    /// row here can never be tinted by ANY path: not from the wire (the attachment's
    /// SHADER_PARAMETER_GROUP would be empty) and not from the client's own local recomposite
    /// (<c>FUN_140582990</c> hashes the ITEM_ID into the very table this packet builds). Its
    /// tintable mesh then composites DecalTint=<c>white.dds</c> / TilingTint=<c>grey.dds</c>,
    /// which is the grey the player reports.
    /// </para>
    /// <para>
    /// Measured against the reference implementation's captured 0x1706 (session udp/1119:52748, 6,625,396 bytes,
    /// 3,551 appearances / 1,667 semantics / 119,158 parameters — decoded in
    /// <c>out/wave20260820-r22/skins-tint/capture/decode/captured_dynappearance.json</c>): every
    /// row id this server sends is byte-identical to the reference's for the same id, and the 714 item keys
    /// we send agree with the reference's exactly. The gap is coverage, not correctness — he can tint 1,667
    /// item ids and we can tint 714 (605 wardrobe-granted ids: 582 covered, 15 not).
    /// </para>
    /// </summary>
    public static void TintSelfCheck()
    {
        IReadOnlyDictionary<uint, uint[]> groups = ShaderGroupsByItem;

        Console.WriteLine($"[SKIN] appearance table: {TableSource}");

        if (groups.Count == 0)
        {
            Console.WriteLine(
                "[SKIN] ⚠ tint coverage: the transmitted appearance table maps ZERO items — "
                    + "every tintable mesh will render grey. Either the data tree is missing or "
                    + $"{nameof(EquipmentShaderGroupsEnabled)} is off.");
            return;
        }

        List<uint> wardrobe;
        try
        {
            wardrobe = [.. ZoneWardrobe.GrantItemIds];
        }
        catch (Exception e)
        {
            Console.WriteLine($"[SKIN] tint coverage: wardrobe catalogue unavailable ({e.Message})");
            return;
        }

        var uncovered = wardrobe.Where(id => !groups.ContainsKey(id)).Distinct().Order().ToList();
        int covered = wardrobe.Distinct().Count() - uncovered.Count;

        Console.WriteLine(
            $"[SKIN] tint coverage: {groups.Count:N0} item id(s) tintable on the wire; of the "
                + $"{wardrobe.Distinct().Count():N0} wardrobe-granted ids, {covered:N0} have "
                + $"appearance rows and {uncovered.Count:N0} do NOT (those render grey whatever "
                + "the equipment packet says).");

        if (uncovered.Count > 0)
        {
            Console.WriteLine(
                "[SKIN]   no appearance rows: " + string.Join(",", uncovered.Take(40))
                    + (uncovered.Count > 40 ? ", …" : string.Empty));

            if (CapturedAppearanceTable)
            {
                // Read straight off the reference implementation's wire: the reference's table has no appearance row for these
                // five either, so 534/539 is reference PARITY, not a gap left over. And they are
                // not grey - none of the five is a *_Tintable.adr. Four carry their own
                // TEXTURE_ALIAS (2060 CowboyHat_Straw, 2061 CowboyHat_White, 2282
                // CombatBoots_Cheetah 'default0', 3474 Mask_UncleSam 'default0') and 2393 is a
                // whole distinct mesh (Backpack_Military_Rasta), so they composite from a texture
                // or a model, which is a path that never needed a shader parameter group.
                var alsoMissingFromReferenceWire = new HashSet<uint>
                {
                    2060, 2061, 2282, 2393, 3474,
                };

                if (uncovered.All(alsoMissingFromReferenceWire.Contains))
                {
                    Console.WriteLine(
                        "[SKIN]   parity: the reference implementation's click-proven server has no row for those "
                            + "ids either, and none of them is a *_Tintable.adr - they are "
                            + "distinct-mesh / distinct-TEXTURE_ALIAS skins, not tint-group "
                            + "skins. This IS reference coverage.");
                }
                else
                {
                    Console.WriteLine(
                        "[SKIN]   ⚠ "
                            + string.Join(
                                ",",
                                uncovered.Where(id => !alsoMissingFromReferenceWire.Contains(id)))
                            + " are uncovered here but ARE on the reference implementation's wire - the shipped "
                            + "table is not the capture");
                }
            }
        }
    }

    /// <summary>
    /// ITEM_ID -&gt; the appearance ROW IDS for that item, from the rows a packet actually carries
    /// and nothing else. Shared by both table paths so a sent id can never miss in the client's
    /// by-ID table (the 2026-08-12 <c>ActorReadyToDraw=0</c> hang was exactly that miss).
    /// ITEM_ID 0 is skipped: the reference implementation's table has 22 appearance rows with no item, and their
    /// own semantics key (0) is on the reference wire, but nothing can equip item 0.
    /// </summary>
    /// <summary>
    /// ROUND 25 off-switch. <c>false</c> = the reference implementation's capture goes out with its own
    /// <c>GENDER_ID</c> and <c>SHADER_PARAMETER_GROUP_ID</c> columns untouched, i.e. exactly the
    /// round-24 bytes and the round-24 defects.
    /// </summary>
    internal const bool ReferenceRowOverlay = true;

    /// <summary>Row id -&gt; what the overlay changed and why. Read by the boot census and by
    /// <c>--selftest-render</c>; never on the wire.</summary>
    internal static readonly SortedDictionary<uint, string> OverlaidRows = [];

    /// <summary>Rows still carrying GENDER_ID 0 after the overlay and the mesh repair, because
    /// their MODEL_ID names no mesh this server can read, so nothing can say which body they
    /// belong to. Named at boot rather than left silent.</summary>
    internal static readonly SortedSet<uint> UnrepairableRows = [];

    /// <summary>
    /// <b>THE REFERENCE OVERLAY - the round-25 skin fix, and it is a DATA fix, not a wire fix.</b>
    ///
    /// <para>
    /// Round 22 adopted the reference implementation's captured 6.6 MB <c>0x1706</c> for its COVERAGE: it can tint
    /// 1,666 item ids where our datasheet table covers 714. That was right and stays. What round
    /// 22 could not check is that the reference's cut is also <b>WRONG in 91 fields</b>, and every one of them
    /// is invisible to a female player - which is what the reference's character was.
    /// </para>
    /// <para>
    /// The 19:36 reference session settles it, because that server transmits a
    /// <c>ReferenceData.DynamicAppearance</c> of <b>1,183,658 bytes</b> which IS our datasheet
    /// table: 1,475 of its 1,476 rows are field-for-field identical to
    /// <c>data\2017\dataSources\dynamicappearance_1087.json</c> (the one difference is the inner
    /// doubled id of row 174, which its packer writes as 0). Its 1,476 row ids are a strict SUBSET
    /// of the reference implementation's 3,551, and the 714 item keys the two share have <b>identical</b> row lists.
    /// So the two tables merge field-wise with no structural change at all: same row count, same
    /// order, same length, same law-7 guarantee.
    /// </para>
    /// <list type="number">
    /// <item><b>SHADER_PARAMETER_GROUP_ID - the reference always wins (51 rows).</b> Most of the
    ///   51 are a pure re-numbering (both groups carry the same DecalTint/TilingTint textures), but
    ///   six are not, and they are the user's "some are still grey":
    ///   <c>row 336 = item 2778 SurvivorMale_Back_Backpack_Military</c> - the reference's cut points the MALE
    ///   row at group 3264 (<c>TilingTint = Cloud_01_TT.dds</c>) while the FEMALE row 337 and the
    ///   reference both say group 252 (<c>Splatter_01_TT.dds</c>); item 2789 gets
    ///   <c>DecalTint = white.dds</c> instead of <c>ShowdownFree_01_DT.dds</c>; items 2586 and 2834
    ///   get <c>TilingTint = grey.dds</c> instead of <c>norm.dds</c> / <c>ForestCamo_01_TT.dds</c>.
    ///   <c>white.dds</c> and <c>grey.dds</c> ARE the untinted composite - that is the grey, in the
    ///   data, on the male side only. All 26 group ids the overlay introduces are already defined
    ///   by parameter rows in the reference implementation's packet, so law 7 is untouched and the packet does
    ///   not change length.</item>
    /// <item><b>GENDER_ID - the reference wins only where the reference's is 0 (40 rows).</b>
    ///   <c>ITEM_APPEARANCE_DEFINITIONS.GENDER_ID</c> is how the client decides which of an item's
    ///   rows applies to the body it is dressing, and the row it picks supplies the MESH it loads.
    ///   182 of the reference's 3,551 rows carry 0. Item 3405 (Neko-chan Hoodie, the chest skin the user wore
    ///   into the 19:24 match) has four rows: 1081/1082 = the hood-DOWN pair with GENDER_ID 2/1,
    ///   and 1597/1598 = the hood-UP pair with GENDER_ID <b>0/0</b> - 1597 naming model 9653
    ///   <c>SurvivorFemale_Chest_Hoodie_Up_Tintable.adr</c>. With both rows claiming "any body" the
    ///   client took the first and dressed a MALE character in the FEMALE torso:
    ///   <c>gm-clicksession.log</c> L11951
    ///   <c>ProcessNewAttachment: Name="SurvivorFemale_Chest_Hoodie_Up_Tintable.adr", Slot=3</c>
    ///   (x46 in the session), plus a <c>SurvivorMale_Chest_Bra.adr</c> underlayer where it failed
    ///   to cover - strings this server never emitted. A female torso on a male skeleton is exactly
    ///   "the skin did not completely go over the model".</item>
    /// <item><b>The 4 rows where BOTH declare a gender and they disagree keep the reference's value</b> (748,
    ///   749, 1463, 1464). On all four the reference implementation's GENDER_ID agrees with the row's own mesh name
    ///   and the reference's contradicts it, so importing the reference there would be a
    ///   regression. <b>ITEM_ID and MODEL_ID are never overlaid</b> for the same reason: they name
    ///   WHICH mesh, and the reference's cut is the mesh source (the reference's rows 748/749 point at models 10255/10256,
    ///   which the reference's cut does not have at all).</item>
    /// <item><b>Then the mesh-name repair for what the reference cannot reach (106 rows).</b>
    ///   <c>MODEL_ID</c> -&gt; <c>Models.txt</c> -&gt; <c>SurvivorMale_...</c> /
    ///   <c>SurvivorFemale_...</c> is a statement by the asset itself about which body it fits and
    ///   cannot disagree with the truth the way a zeroed column can. It agrees with the reference
    ///   on 38 of the 38 rows where both speak and the mesh is named, which is what earns it the
    ///   right to answer for the rest. Whatever is still 0 names a model id in no
    ///   <c>Models.txt</c> row we have (11123-11126, 11193/11194, 11353/11354 - items 5716-5730,
    ///   5880, 6192, 6400): those cannot render at all and are listed rather than guessed at.</item>
    /// </list>
    /// </summary>
    private static int OverlayReferenceRows(DynamicAppearanceTable table)
    {
        OverlaidRows.Clear();
        UnrepairableRows.Clear();

#pragma warning disable CS0162 // const off-switch
        if (!ReferenceRowOverlay)
        {
            return 0;
        }
#pragma warning restore CS0162

        var reference = new Dictionary<uint, ItemAppearanceData>();
        foreach (ItemAppearanceDefinition row
            in GameData.DynamicAppearance.ItemAppearanceDefinitions)
        {
            reference[row.Id] = row.Data;
        }

        void Note(uint id, string what)
        {
            OverlaidRows[id] = OverlaidRows.TryGetValue(id, out string? already)
                ? already + "; " + what
                : what;
        }

        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            if (reference.TryGetValue(row.Id, out ItemAppearanceData? theirs))
            {
                if (theirs.ShaderParameterGroupId != row.Data.ShaderParameterGroupId)
                {
                    Note(
                        row.Id,
                        $"item {row.Data.ItemId} SHADER_PARAMETER_GROUP_ID "
                            + $"{row.Data.ShaderParameterGroupId} -> "
                            + $"{theirs.ShaderParameterGroupId} (the reference's own value for the "
                            + "same row id)");
                    row.Data.ShaderParameterGroupId = theirs.ShaderParameterGroupId;
                }

                if (row.Data.GenderId == 0 && theirs.GenderId != 0)
                {
                    Note(
                        row.Id,
                        $"item {row.Data.ItemId} GENDER_ID 0 -> {theirs.GenderId} (the reference's "
                            + "own value for the same row id)");
                    row.Data.GenderId = theirs.GenderId;
                }
            }

            if (row.Data.GenderId != 0)
            {
                continue;
            }

            string mesh = GenderModels.MeshOfModelId(row.Data.ModelId);
            uint declared = GenderModels.BakedGenderOf(mesh);
            if (declared == 0)
            {
                UnrepairableRows.Add(row.Id);
                continue;
            }

            row.Data.GenderId = declared;
            Note(
                row.Id,
                $"item {row.Data.ItemId} GENDER_ID 0 -> {declared} (from its own MODEL_ID "
                    + $"{row.Data.ModelId} = \"{mesh}\"; the reference has no row {row.Id})");
        }

        GenderlessMeshRowFloor(table);

        return OverlaidRows.Count;
    }

    /// <summary>
    /// ROUND 25 off-switch for the one-item rule below.
    /// </summary>
    internal const bool SplitDoubledGenderlessRows = true;

    /// <summary>
    /// <b>THE FLAT-WHITE WEAPON IN THE HANDS — one row, one item, and it is item 10.</b>
    ///
    /// <para>
    /// A weapon mesh is genderless: <c>Weapon_M16A4_3P.adr</c> hangs on either body. The table
    /// still lists such an item TWICE, once per gender, naming the SAME <c>MODEL_ID</c> both times —
    /// 296 two-row items in the transmitted table do exactly that, and 295 of them split their
    /// <c>GENDER_ID</c> 1 and 2 the way item 2229's AK-47 does (rows 97/98, model 9534 twice) and
    /// item 3720's shotgun does (rows 1425/1426, model 9519 twice).
    /// </para>
    /// <para>
    /// <b>Item 10 — the AR-15 / M16A4, which is the weapon this server puts in the menu
    /// character's hands — is the ONE exception:</b> rows 181 and 182 both name model 9591 and
    /// both declare <c>GENDER_ID 2</c>. On a MALE body the client therefore finds no applicable
    /// appearance row at all, applies no shader parameter group, and composites the tintable
    /// weapon mesh against <c>DecalTint = white.dds</c> — the user's "the weapon in my hands is
    /// flat white, in the menu and in the world". The reference's own table cannot settle it: item
    /// 10 is not among its 714 ITEM_IDs, so this is the reference implementation's capture alone and it is
    /// self-evidently a slip.
    /// </para>
    /// <para>
    /// The predicate is therefore as narrow as the evidence: exactly two rows, the same MODEL_ID
    /// on both, the same GENDER_ID on both. It matches <b>1 of 3,551 rows</b> in the whole table,
    /// and the boot census names it every run rather than letting it hide.
    /// </para>
    /// </summary>
    private static void GenderlessMeshRowFloor(DynamicAppearanceTable table)
    {
#pragma warning disable CS0162 // const off-switch
        if (!SplitDoubledGenderlessRows)
        {
            return;
        }
#pragma warning restore CS0162

        var byItem = new Dictionary<uint, List<ItemAppearanceDefinition>>();
        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            if (row.Data.ItemId == 0)
            {
                continue;
            }

            if (!byItem.TryGetValue(row.Data.ItemId, out List<ItemAppearanceDefinition>? rows))
            {
                rows = [];
                byItem[row.Data.ItemId] = rows;
            }

            rows.Add(row);
        }

        foreach ((uint itemId, List<ItemAppearanceDefinition> rows) in byItem)
        {
            if (rows.Count != 2
                || rows[0].Data.ModelId != rows[1].Data.ModelId
                || rows[0].Data.GenderId != rows[1].Data.GenderId
                || rows[0].Data.GenderId == 0)
            {
                continue;
            }

            uint had = rows[1].Data.GenderId;
            uint other = had == GenderModels.Male ? GenderModels.Female : GenderModels.Male;
            rows[1].Data.GenderId = other;

            OverlaidRows[rows[1].Id] =
                (OverlaidRows.TryGetValue(rows[1].Id, out string? already) ? already + "; " : "")
                    + $"item {itemId} GENDER_ID {had} -> {other} - both of its rows named model "
                    + $"{rows[1].Data.ModelId} "
                    + $"\"{GenderModels.MeshOfModelId(rows[1].Data.ModelId)}\" AND the same gender, "
                    + "so a "
                    + $"{GenderModels.NameOf(other)} body had no applicable row and the mesh "
                    + "composited untinted white";
        }
    }

    private static Dictionary<uint, uint[]> BuildGroups(DynamicAppearanceTable table)
    {
        var groups = new Dictionary<uint, uint[]>();

        if (EquipmentShaderGroupsEnabled)
        {
            var accumulating = new Dictionary<uint, List<uint>>();
            foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
            {
                uint itemId = row.Data.ItemId;
                if (itemId == 0)
                {
                    continue;
                }

                if (!accumulating.TryGetValue(itemId, out List<uint>? rows))
                {
                    rows = [];
                    accumulating[itemId] = rows;
                }

                rows.Add(row.Id);
            }

            foreach ((uint itemId, List<uint> rows) in accumulating)
            {
                groups[itemId] = [.. rows];
            }
        }

        return groups;
    }

    /// <summary>
    /// THE CAPTURED TABLE, and the boot self-check that earns the right to send it.
    ///
    /// <para>
    /// Five gates, in order, and any one of them failing returns <c>null</c> so <see cref="Pack"/>
    /// falls back to the datasheet table rather than shipping unverified bytes:
    /// </para>
    /// <list type="number">
    /// <item>the asset inflates;</item>
    /// <item>it is exactly <see cref="CapturedPacketBytes"/> bytes and its md5 is the capture's;</item>
    /// <item>OUR OWN DECODER consumes it to the last byte, giving 3,551 / 1,667 / 119,158 rows;</item>
    /// <item>those rows, written back out through the same three writers this file uses for the
    ///   datasheet table, reproduce the captured bytes EXACTLY - which is what proves the writer
    ///   and the reader agree about the reference implementation's rows, not just about ours;</item>
    /// <item>every <c>SHADER_PARAMETER_GROUP_ID</c> an appearance row names is defined by a
    ///   parameter row in the SAME packet (law 7 - a group the client cannot resolve is the
    ///   <c>ActorReadyToDraw=0</c> hang).</item>
    /// </list>
    ///
    /// <para>
    /// The re-packed bytes are what goes on the wire, not the file's - so what the client gets is
    /// always something this server's own writer produced, and the byte-compare is the assertion
    /// that the two are the same thing.
    /// </para>
    /// </summary>
    private static PackedTable? TryPackCapturedTable()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Data", CapturedTableAsset);

        byte[] captured;
        try
        {
            using FileStream file = File.OpenRead(path);
            using var inflate = new ZLibStream(file, CompressionMode.Decompress);
            using var buffer = new MemoryStream(CapturedPacketBytes);
            inflate.CopyTo(buffer);
            captured = buffer.ToArray();
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[SKIN] captured appearance table: Data\\{CapturedTableAsset} could not be read "
                    + $"({e.Message})");
            return null;
        }

        if (captured.Length != CapturedPacketBytes)
        {
            Console.WriteLine(
                $"[SKIN] captured appearance table: inflated to {captured.Length:N0} bytes, "
                    + $"expected {CapturedPacketBytes:N0} - the asset is not the capture");
            return null;
        }

        string md5 = Convert.ToHexString(MD5.HashData(captured)).ToLowerInvariant();
        if (md5 != CapturedPacketMd5)
        {
            Console.WriteLine(
                $"[SKIN] captured appearance table: md5 {md5}, expected {CapturedPacketMd5} - the "
                    + "asset is not the capture");
            return null;
        }

        DynamicAppearanceTable table;
        try
        {
            table = Decode(captured);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[SKIN] captured appearance table: decode failed ({e.Message})");
            return null;
        }

        if (table.ItemAppearanceDefinitions.Count != CapturedItemAppearanceRows
            || table.ShaderSemanticDefinitions.Count != CapturedShaderSemanticRows
            || table.ShaderParameterDefinitions.Count != CapturedShaderParameterRows)
        {
            Console.WriteLine(
                $"[SKIN] captured appearance table: decoded "
                    + $"{table.ItemAppearanceDefinitions.Count:N0}/"
                    + $"{table.ShaderSemanticDefinitions.Count:N0}/"
                    + $"{table.ShaderParameterDefinitions.Count:N0} rows, expected "
                    + $"{CapturedItemAppearanceRows:N0}/{CapturedShaderSemanticRows:N0}/"
                    + $"{CapturedShaderParameterRows:N0}");
            return null;
        }

        var w = new PacketWriter(CapturedPacketBytes);
        w.WriteUInt8(0x17);
        w.WriteUInt8(0x06);
        WriteItemAppearances(w, table);
        WriteShaderSemantics(w, table);
        WriteShaderParameters(w, table);
        byte[] rebuilt = w.ToArray();

        // With the tint switch off SHADER_SEMANTIC_DEFINITIONS goes out empty on purpose, so the
        // packet is deliberately NOT the capture and the byte-compare would be meaningless.
        if (EquipmentShaderGroupsEnabled)
        {
            if (!rebuilt.AsSpan().SequenceEqual(captured))
            {
                int at = 0;
                int limit = Math.Min(rebuilt.Length, captured.Length);
                while (at < limit && rebuilt[at] == captured[at])
                {
                    at++;
                }

                Console.WriteLine(
                    $"[SKIN] captured appearance table: re-packing the decoded rows produced "
                        + $"{rebuilt.Length:N0} bytes that differ from the capture at offset "
                        + $"{at:N0} - the writer and the decoder disagree, so this is NOT sent");
                return null;
            }
        }

        // ROUND 25 - THE REFERENCE OVERLAY. It runs AFTER the byte-compare above, so that
        // check still proves decoder/writer parity against the reference capture; what goes on the wire is
        // the overlaid table, and every changed field is named in OverlaidRows.
        int overlaid = OverlayReferenceRows(table);
        if (overlaid > 0)
        {
            var repack = new PacketWriter(CapturedPacketBytes);
            repack.WriteUInt8(0x17);
            repack.WriteUInt8(0x06);
            WriteItemAppearances(repack, table);
            WriteShaderSemantics(repack, table);
            WriteShaderParameters(repack, table);
            byte[] withGenders = repack.ToArray();

            if (withGenders.Length != rebuilt.Length)
            {
                Console.WriteLine(
                    $"[SKIN] appearance REFERENCE OVERLAY changed the packet LENGTH "
                        + $"({rebuilt.Length:N0} -> {withGenders.Length:N0}) - it only ever writes a "
                        + "u32 in place, so this is a writer defect; the overlay is DISCARDED");
            }
            else
            {
                int deltas = 0;
                for (int at = 0; at < rebuilt.Length; at++)
                {
                    if (rebuilt[at] != withGenders[at])
                    {
                        deltas++;
                    }
                }

                rebuilt = withGenders;
                Console.WriteLine(
                    $"[SKIN] appearance REFERENCE OVERLAY: {overlaid:N0} row(s) of "
                        + $"{table.ItemAppearanceDefinitions.Count:N0} changed - the 19:36 "
                        + "reference session's own SHADER_PARAMETER_GROUP_ID for every row it also "
                        + "has, its GENDER_ID wherever the capture's was 0, then the MODEL_ID mesh "
                        + $"name for the rest; {UnrepairableRows.Count:N0} row(s) stay at "
                        + "GENDER_ID 0 because their model is in no Models.txt row. "
                        + $"{deltas:N0} byte(s) of {rebuilt.Length:N0} differ from the capture and "
                        + "every one of them is a GENDER_ID or SHADER_PARAMETER_GROUP_ID field");
            }
        }

        Dictionary<uint, uint[]> groups = BuildGroups(table);

        // Law 7, asserted rather than assumed: a group id no parameter row in this packet defines
        // is a group the client cannot resolve.
        var defined = new HashSet<uint>();
        foreach (ShaderParameterDefinition parameter in table.ShaderParameterDefinitions)
        {
            defined.Add(parameter.Id);
        }

        var dangling = new SortedSet<uint>();
        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            uint group = row.Data.ShaderParameterGroupId;
            if (group != 0 && !defined.Contains(group))
            {
                dangling.Add(group);
            }
        }

        if (dangling.Count > 0)
        {
            Console.WriteLine(
                $"[SKIN] captured appearance table: {dangling.Count:N0} shader parameter "
                    + $"group(s) are referenced but not defined in the same packet "
                    + $"({string.Join(",", dangling.Take(20))}) - not sent");
            return null;
        }

        int fragments = (rebuilt.Length + 503) / 504;

        Console.WriteLine(
            $"[TABLE] DynamicAppearance: the reference implementation's CAPTURED TABLE - "
                + $"{table.ItemAppearanceDefinitions.Count:N0} item appearances, "
                + $"{table.ShaderSemanticDefinitions.Count:N0} shader semantics, "
                + $"{table.ShaderParameterDefinitions.Count:N0} shader parameters -> "
                + $"{rebuilt.Length:N0} bytes, ~{fragments:N0} SOE fragments "
                + $"(md5 {CapturedPacketMd5}, from game_clean.pcapng udp/1119:52748)");

        Console.WriteLine(
            "[TABLE] DynamicAppearance: self-check OK - the asset inflates to the captured "
                + "length and md5, our decoder consumes it to the last byte, and re-packing the "
                + "decoded rows through this file's own writers reproduces the capture "
                + "byte-for-byte");

        Console.WriteLine(
            $"[TABLE] DynamicAppearance: equipment shader groups "
                + (EquipmentShaderGroupsEnabled
                    ? $"ON - {groups.Count:N0} items mapped to appearance rows"
                    : "OFF (ZoneDynamicAppearance.EquipmentShaderGroupsEnabled=false) - "
                        + "SHADER_SEMANTIC_DEFINITIONS sent EMPTY, which WIPES the client index"));

        TableSource =
            $"reference implementation capture (Data\\{CapturedTableAsset}), {rebuilt.Length:N0} B, "
                + $"{groups.Count:N0} tintable item id(s)";

        (Dictionary<uint, AppearanceRow> rows, Dictionary<uint, (string, string)> tints) =
            BuildIndexes(table);

        return new PackedTable(rebuilt, groups, rows, tints);
    }

    /// <summary>
    /// The inverse of the three writers below - the same field walk, read instead of written.
    ///
    /// <para>
    /// It exists so the packet can be proved rather than trusted: nothing on the serving path
    /// decodes, exactly as <c>Lz4Block.Decompress</c> exists only for self-checks. It throws on
    /// any short read and on a single trailing byte, because a decoder that tolerates slack
    /// cannot prove anything about a packet the client reads strictly.
    /// </para>
    /// </summary>
    internal static DynamicAppearanceTable Decode(byte[] packet)
    {
        int at = 0;

        uint U32()
        {
            if (at + 4 > packet.Length)
            {
                throw new InvalidDataException($"short read of a u32 at {at}");
            }

            uint value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                packet.AsSpan(at));
            at += 4;
            return value;
        }

        float F32()
        {
            if (at + 4 > packet.Length)
            {
                throw new InvalidDataException($"short read of a float at {at}");
            }

            float value = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(
                packet.AsSpan(at));
            at += 4;
            return value;
        }

        string Str()
        {
            int length = checked((int)U32());
            if (length < 0 || at + length > packet.Length)
            {
                throw new InvalidDataException($"string of {length} bytes overruns at {at}");
            }

            string value = System.Text.Encoding.UTF8.GetString(packet, at, length);
            at += length;
            return value;
        }

        if (packet.Length < 2 || packet[0] != 0x17 || packet[1] != 0x06)
        {
            throw new InvalidDataException("not a ReferenceData.DynamicAppearance packet");
        }

        at = 2;
        var table = new DynamicAppearanceTable();

        uint appearances = U32();
        table.ItemAppearanceDefinitions.Capacity = checked((int)appearances);
        for (uint i = 0; i < appearances; i++)
        {
            table.ItemAppearanceDefinitions.Add(new ItemAppearanceDefinition
            {
                Id = U32(),
                Data = new ItemAppearanceData
                {
                    Id = U32(),
                    ItemId = U32(),
                    ModelId = U32(),
                    GenderId = U32(),
                    ClientRequirementId = U32(),
                    ShaderParameterGroupId = U32(),
                },
            });
        }

        uint semantics = U32();
        table.ShaderSemanticDefinitions.Capacity = checked((int)semantics);
        for (uint i = 0; i < semantics; i++)
        {
            var semantic = new ShaderSemanticDefinition { ShaderParameterGroupId = U32() };
            uint entries = U32();
            semantic.Semantics.Capacity = checked((int)entries);
            for (uint j = 0; j < entries; j++)
            {
                semantic.Semantics.Add(new ShaderSemanticEntry { ShaderSemanticId = U32() });
            }

            table.ShaderSemanticDefinitions.Add(semantic);
        }

        uint parameters = U32();
        table.ShaderParameterDefinitions.Capacity = checked((int)parameters);
        for (uint i = 0; i < parameters; i++)
        {
            uint id = U32();
            var data = new ShaderParameterData
            {
                Semantic = Str(),
                Float1 = F32(),
                Float2 = F32(),
                Float3 = F32(),
                Float4 = F32(),
                UnknownDword1 = U32(),
            };

            if (at >= packet.Length)
            {
                throw new InvalidDataException($"short read of the bool at {at}");
            }

            data.BooleanDefault = packet[at++] != 0;
            data.TextureDefault = Str();
            data.ShaderValueTypeId = U32();

            table.ShaderParameterDefinitions.Add(
                new ShaderParameterDefinition { Id = id, Data = data });
        }

        if (at != packet.Length)
        {
            throw new InvalidDataException(
                $"consumed {at:N0} of {packet.Length:N0} bytes - the field walk is wrong");
        }

        return table;
    }

    /// <summary>
    /// <c>--selftest-appearance</c>. Offline, no socket: packs the packet this server would send,
    /// decodes it BACK, and asserts the decoded rows are the reference implementation's - including the individual
    /// rows the 95-row disagreement is about, which is the whole point of the switch.
    /// </summary>
    public static bool AppearanceSelfTest()
    {
        var failures = new List<string>();
        byte[] packet = Build();
        IReadOnlyDictionary<uint, uint[]> groups = ShaderGroupsByItem;

        Console.WriteLine($"[SKIN] appearance table source: {TableSource}");

        DynamicAppearanceTable decoded;
        try
        {
            decoded = Decode(packet);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[SKIN] --selftest-appearance FAILED: the built packet does not "
                + $"decode ({e.Message})");
            return false;
        }

        Console.WriteLine(
            $"[SKIN] built packet decodes back to {decoded.ItemAppearanceDefinitions.Count:N0} "
                + $"item appearances, {decoded.ShaderSemanticDefinitions.Count:N0} shader "
                + $"semantics, {decoded.ShaderParameterDefinitions.Count:N0} shader parameters "
                + $"({packet.Length:N0} bytes, ~{(packet.Length + 503) / 504:N0} SOE fragments)");

        if (CapturedAppearanceTable)
        {
            if (decoded.ItemAppearanceDefinitions.Count != CapturedItemAppearanceRows)
            {
                failures.Add(
                    $"item appearances {decoded.ItemAppearanceDefinitions.Count} != "
                        + $"{CapturedItemAppearanceRows}");
            }

            if (decoded.ShaderParameterDefinitions.Count != CapturedShaderParameterRows)
            {
                failures.Add(
                    $"shader parameters {decoded.ShaderParameterDefinitions.Count} != "
                        + $"{CapturedShaderParameterRows}");
            }

            if (EquipmentShaderGroupsEnabled
                && decoded.ShaderSemanticDefinitions.Count != CapturedShaderSemanticRows)
            {
                failures.Add(
                    $"shader semantics {decoded.ShaderSemanticDefinitions.Count} != "
                        + $"{CapturedShaderSemanticRows}");
            }

            // Four rows from the 95 the two tables disagree about. Round 22 asserted the reference's value
            // here to prove the capture asset was on the wire rather than the datasheet; round 25
            // asserts the REFERENCE'S value, because ReferenceRowOverlay now takes it for every
            // row the 19:36 session's own table also carries - and these four are exactly that
            // kind of row. the reference's identity is still proved, by the byte-compare in TryPackCapturedTable
            // and by the 3,551/1,667/119,158 row counts above; what is asserted here is that the
            // overlay ran. With ReferenceRowOverlay off the expected values flip back to the reference's
            // (28 / 3282 / 3264 / 166), which is the one-variable revert.
            (uint Row, uint Item, uint Group)[] expected = ReferenceRowOverlay
                ?
                [
                    (35, 2446, 1851),    // the reference capture says 28
                    (93, 2480, 70),      // the reference capture says 3282
                    (336, 2778, 252),    // the reference capture says 3264 - the MALE backpack, and the
                                         // FEMALE row 337 says 252 in the reference's table too, so the reference's own
                                         // cut disagrees with itself here
                    (173, 2586, 1850),   // the reference capture says 166 (TilingTint grey.dds)
                ]
                :
                [
                    (35, 2446, 28),
                    (93, 2480, 3282),
                    (336, 2778, 3264),
                    (173, 2586, 166),
                ];

            var byRow = new Dictionary<uint, ItemAppearanceData>();
            foreach (ItemAppearanceDefinition row in decoded.ItemAppearanceDefinitions)
            {
                byRow[row.Id] = row.Data;
            }

            foreach ((uint row, uint item, uint group) in expected)
            {
                if (!byRow.TryGetValue(row, out ItemAppearanceData? data))
                {
                    failures.Add($"appearance row {row} is missing");
                }
                else if (data.ItemId != item || data.ShaderParameterGroupId != group)
                {
                    failures.Add(
                        $"appearance row {row}: item {data.ItemId} group "
                            + $"{data.ShaderParameterGroupId}, expected item {item} group "
                            + $"{group} (ReferenceRowOverlay={ReferenceRowOverlay})");
                }
            }
        }

        // Every group an appearance row names must be defined in the same packet - the check that
        // stands between this table and the 2026-08-12 ActorReadyToDraw=0 hang.
        var defined = new HashSet<uint>();
        foreach (ShaderParameterDefinition parameter in decoded.ShaderParameterDefinitions)
        {
            defined.Add(parameter.Id);
        }

        int dangling = 0;
        foreach (ItemAppearanceDefinition row in decoded.ItemAppearanceDefinitions)
        {
            if (row.Data.ShaderParameterGroupId != 0
                && !defined.Contains(row.Data.ShaderParameterGroupId))
            {
                dangling++;
            }
        }

        if (dangling > 0)
        {
            failures.Add($"{dangling} appearance row(s) name a group this packet does not define");
        }

        // The ITEM_ID -> rows map the equipment packet answers from must be the transmitted one.
        foreach ((uint item, uint[] rows) in groups)
        {
            if (rows.Length == 0)
            {
                failures.Add($"item {item} maps to an empty row list");
                break;
            }
        }

        TintSelfCheck();

        if (failures.Count == 0)
        {
            Console.WriteLine("[SKIN] --selftest-appearance: ALL CHECKS PASSED");
            return true;
        }

        foreach (string failure in failures)
        {
            Console.WriteLine($"[SKIN] --selftest-appearance FAILED: {failure}");
        }

        return false;
    }

    private static readonly Lazy<PackedTable> Packed =
        new(Pack, LazyThreadSafetyMode.ExecutionAndPublication);

    private static PackedTable Pack()
    {
        if (CapturedAppearanceTable)
        {
            PackedTable? captured = TryPackCapturedTable();
            if (captured is { } fromCapture)
            {
                return fromCapture;
            }

            Console.WriteLine(
                "[SKIN] the captured appearance table did not verify - falling back to the "
                    + "2016-datasheet table. Skins outside its 714 ids will render grey. The "
                    + "reason is the line above this one.");
        }

        DynamicAppearanceTable table = GameData.DynamicAppearance;

        if (table.ItemAppearanceDefinitions.Count == 0)
        {
            Console.WriteLine(
                "[TABLE] DynamicAppearance: the reference table loaded ZERO item appearances — "
                    + "packing the three-row sample instead. Colour will not work; this is the "
                    + "no-data-tree fallback, not a configuration.");
            return new PackedTable(PackSample(), [], [], []);
        }

        // The ITEM_ID -> row ids map, from the rows below and nothing else. Built BEFORE the
        // write so the log line can report it, and so the two can never describe different data.
        Dictionary<uint, uint[]> groups = BuildGroups(table);

        // ---- expected byte count, BEFORE anything is written ---------------------------------
        //
        // Law 10: a mid-packet desync on 1087 is SILENT. The cursor clamps, a sticky fail flag is
        // set, and every later array bails without a word. So the size is predicted from the
        // field spec first and the writer is checked against it — "the client did not complain"
        // is never evidence.
        long expected = ExpectedBytes(table);

        Console.WriteLine(
            $"[TABLE] DynamicAppearance: {table.ItemAppearanceDefinitions.Count:N0} item "
                + $"appearances, {SemanticsOnTheWire(table).Count:N0} shader semantics, "
                + $"{table.ShaderParameterDefinitions.Count:N0} shader parameters -> "
                + $"{expected:N0} bytes expected (uncompressed, 3 bare arrays + 2 opcode bytes)");

        var w = new PacketWriter((int)expected);

        w.WriteUInt8(0x17);                   // cPacketIdReferenceDataBase
        w.WriteUInt8(0x06);                   // ReferenceDataDynamicAppearance

        // NOTE: unlike its neighbour 0x17 0x04, this packet has NO `stream:u32` wrapper — the
        // three lists sit at top level. That asymmetry is in the schema and is deliberate;
        // adding a length prefix here would desynchronise the whole packet. Confirmed against
        // FUN_140389f10: three array reads, nothing between them.

        WriteItemAppearances(w, table);
        WriteShaderSemantics(w, table);
        WriteShaderParameters(w, table);

        byte[] bytes = w.ToArray();

        if (bytes.Length != expected)
        {
            throw new InvalidDataException(
                $"DynamicAppearance wrote {bytes.Length:N0} bytes but the field spec predicted "
                    + $"{expected:N0}. One of the two is wrong; do not send this.");
        }

        // ~504 usable bytes per SOE DataFragment (512 datagram - 4 header - 4 total-length
        // prefix on the first). Printed because the fragment COUNT, not the byte count, is what
        // the resend cache is sized against — see the class remarks.
        int fragments = (bytes.Length + 503) / 504;

        Console.WriteLine(
            $"[TABLE] DynamicAppearance: {bytes.Length:N0} bytes packed, ~{fragments:N0} SOE "
                + $"fragments. TS packs 1,184,436 bytes for the same three sections; the "
                + $"difference is round 16's missing-DDS blanking (38 rows had an unresolvable "
                + $"TEXTURE_DEFAULT emptied in the regenerated datasheet — "
                + $"out/dynamicappearance_missing_assets_20260815.txt), which shortens strings "
                + $"and shortens the packet. Same row counts, so the same table.");

        TableSource =
            $"2016 datasheet (dynamicappearance_1087.json), {bytes.Length:N0} B, "
                + $"{groups.Count:N0} tintable item id(s)";

        Console.WriteLine(
            $"[TABLE] DynamicAppearance: equipment shader groups "
                + (EquipmentShaderGroupsEnabled
                    ? $"ON — {groups.Count:N0} items mapped to appearance rows"
                    : "OFF (ZoneDynamicAppearance.EquipmentShaderGroupsEnabled=false) — "
                        + "SHADER_SEMANTIC_DEFINITIONS sent EMPTY, which WIPES the client index"));

        (Dictionary<uint, AppearanceRow> rows, Dictionary<uint, (string, string)> tints) =
            BuildIndexes(table);

        return new PackedTable(bytes, groups, rows, tints);
    }

    /// <summary>
    /// What SHADER_SEMANTIC_DEFINITIONS actually goes out as. Law 7 lives here: with the tint
    /// switch off this is empty, and an empty array is destructive rather than neutral.
    /// </summary>
    private static IReadOnlyList<ShaderSemanticDefinition> SemanticsOnTheWire(
        DynamicAppearanceTable table) =>
        EquipmentShaderGroupsEnabled ? table.ShaderSemanticDefinitions : [];

    /// <summary>
    /// Bytes the three sections must occupy, from the field widths alone. Strings are MEASURED
    /// (u32 length + UTF-8 bytes, no terminator); the bool is one byte.
    /// </summary>
    private static long ExpectedBytes(DynamicAppearanceTable table)
    {
        long total = 2;                                   // the two opcode bytes

        // ITEM_APPEARANCE_DEFINITIONS: u32 count, then 7 u32 per element (outer id + six).
        total += sizeof(uint);
        total += (long)table.ItemAppearanceDefinitions.Count * 7 * sizeof(uint);

        // SHADER_SEMANTIC_DEFINITIONS: u32 count, then per element u32 group id + u32 inner
        // count + one u32 per entry.
        total += sizeof(uint);
        foreach (ShaderSemanticDefinition semantic in SemanticsOnTheWire(table))
        {
            total += sizeof(uint) + sizeof(uint) + ((long)semantic.Semantics.Count * sizeof(uint));
        }

        // SHADER_PARAMETER_DEFINITIONS: u32 count, then per element the id and the body.
        total += sizeof(uint);
        foreach (ShaderParameterDefinition parameter in table.ShaderParameterDefinitions)
        {
            total += sizeof(uint);                                            // ID
            total += sizeof(uint) + Utf8Length(parameter.Data.Semantic);      // SEMANTIC
            total += 4 * sizeof(float);                                       // FLOAT1..4_DEFAULT
            total += sizeof(uint);                                            // unknownDword1
            total += sizeof(byte);                                            // BOOLEAN_DEFAULT
            total += sizeof(uint) + Utf8Length(parameter.Data.TextureDefault); // TEXTURE_DEFAULT
            total += sizeof(uint);                                            // SHADER_VALUE_TYPE_ID
        }

        return total;
    }

    private static int Utf8Length(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : System.Text.Encoding.UTF8.GetByteCount(value);

    /// <summary>
    /// ITEM_APPEARANCE_DEFINITIONS. Seven u32 per element and the order is the client's own
    /// datasheet column order — see the CLIENT_REQUIREMENT_ID note below, which is the field
    /// that cost round 13.
    /// </summary>
    private static void WriteItemAppearances(PacketWriter w, DynamicAppearanceTable table)
    {
        w.WriteUInt32((uint)table.ItemAppearanceDefinitions.Count);

        foreach (ItemAppearanceDefinition row in table.ItemAppearanceDefinitions)
        {
            w.WriteUInt32(row.Id);              // id
            w.WriteUInt32(row.Data.Id);         // data_id — doubled id, as in the weapon table
            w.WriteUInt32(row.Data.ItemId);     // item_id
            w.WriteUInt32(row.Data.ModelId);    // model_id
            w.WriteUInt32(row.Data.GenderId);   // gender_id — 1 male, 2 female

            // CLIENT_REQUIREMENT_ID — SIX inner u32s, not five. The 1087 element reader
            // FUN_1403701a0 does SIX u32 reads (+0x00..+0x14), and the datasheet row binder
            // FUN_14170b510 (ItemAppearanceDefinitions.txt) names the columns in this exact
            // order:
            //   ID +0x00, ITEM_ID +0x04, MODEL_ID +0x08, GENDER_ID +0x0c,
            //   CLIENT_REQUIREMENT_ID +0x10, SHADER_PARAMETER_GROUP_ID +0x14
            // — so the wire order IS the column order, and CLIENT_REQUIREMENT_ID sits between
            // GENDER_ID and SHADER_PARAMETER_GROUP_ID. The 1080/2016 schema declares only FIVE;
            // sending it desyncs from element #1 (the next element's outer id is read as
            // shader_parameter_group_id, then the stream overruns and the abort flag is set), the
            // appearance map ends up empty, and every tintable mesh composites untinted.
            // Source: out/dynamicappearance_1087_wire_and_datasheets_20260815.c §4-5.
            // Fixed in commit 2c6b5b8 and preserved here verbatim.
            w.WriteUInt32(row.Data.ClientRequirementId);      // client_requirement_id
            w.WriteUInt32(row.Data.ShaderParameterGroupId);   // shader_parameter_group_id
        }
    }

    /// <summary>
    /// SHADER_SEMANTIC_DEFINITIONS — the nested one, and the one law 7 is about.
    ///
    /// <para>
    /// Its outer key is NOT a shader group id despite the column name: in the 1087 datasheet it
    /// is the ITEM_ID, and the inner list is that item's ITEM_APPEARANCE_DEFINITIONS row ids.
    /// The reference data proves it at row 0 — key 2411 with entries {1, 2}, which are exactly
    /// the two gender rows for item 2411 in the section above. Left named as the datasheet names
    /// it because the datasheet is the byte authority; see <see cref="ShaderGroupsByItem"/> for
    /// what it means.
    /// </para>
    /// </summary>
    private static void WriteShaderSemantics(PacketWriter w, DynamicAppearanceTable table)
    {
        IReadOnlyList<ShaderSemanticDefinition> semantics = SemanticsOnTheWire(table);

        w.WriteUInt32((uint)semantics.Count);

        foreach (ShaderSemanticDefinition semantic in semantics)
        {
            w.WriteUInt32(semantic.ShaderParameterGroupId);      // the ITEM_ID key
            w.WriteUInt32((uint)semantic.Semantics.Count);       // shader_parameter_group count

            foreach (ShaderSemanticEntry entry in semantic.Semantics)
            {
                w.WriteUInt32(entry.ShaderSemanticId);           // an ITEM_APPEARANCE row id
            }
        }
    }

    /// <summary>
    /// SHADER_PARAMETER_DEFINITIONS — the values themselves: tint RGB triples and the
    /// <c>*_TT.dds</c> / <c>*_DT.dds</c> texture names. Body layout is IDENTICAL to the
    /// 2016/1080 schema (FUN_140378dc0); no 1087 drift here.
    /// </summary>
    private static void WriteShaderParameters(PacketWriter w, DynamicAppearanceTable table)
    {
        w.WriteUInt32((uint)table.ShaderParameterDefinitions.Count);

        foreach (ShaderParameterDefinition parameter in table.ShaderParameterDefinitions)
        {
            ShaderParameterData data = parameter.Data;

            w.WriteUInt32(parameter.Id);            // id
            w.WriteString(data.Semantic);           // semantic — a NAME, e.g. "DecalTintShadow"
            w.WriteSingle(data.Float1);             // float1_default
            w.WriteSingle(data.Float2);             // float2_default
            w.WriteSingle(data.Float3);             // float3_default
            w.WriteSingle(data.Float4);             // float4_default
            w.WriteUInt32(data.UnknownDword1);      // unknown_dword_1 — unnamed in the client's
                                                    // own column strings, so it stays unnamed
            w.WriteBool(data.BooleanDefault);       // boolean_default — ONE byte (+0x38)
            w.WriteString(data.TextureDefault);     // texture_default
            w.WriteUInt32(data.ShaderValueTypeId);  // shader_value_type_id
        }
    }

    /// <summary>
    /// The original three-row packet, unchanged, for a machine with no reference data tree. See
    /// the note on <see cref="SampleItemId"/> for why this survived.
    /// </summary>
    private static byte[] PackSample()
    {
        var w = new PacketWriter(512);

        w.WriteUInt8(0x17);                   // cPacketIdReferenceDataBase
        w.WriteUInt8(0x06);                   // ReferenceDataDynamicAppearance

        // --- item_appearance_definitions -------------------------------------------------
        w.WriteUInt32(1);                     // count
        w.WriteUInt32(1);                     // id
        w.WriteUInt32(1);                     // data_id — doubled id, as in the weapon table
        w.WriteUInt32(SampleItemId);          // item_id
        w.WriteUInt32(SampleModelId);         // model_id
        w.WriteUInt32(1);                     // gender_id — 1 = male, matching our character
        w.WriteUInt32(0);                     // client_requirement_id — 0 = no requirement gate
        w.WriteUInt32(SampleShaderGroupId);   // shader_parameter_group_id

        // --- shader_semantic_definitions -------------------------------------------------
        w.WriteUInt32(1);                     // count
        w.WriteUInt32(SampleItemId);          // the ITEM_ID key
        w.WriteUInt32(1);                     // shader_parameter_group count
        w.WriteUInt32(1);                     // an ITEM_APPEARANCE row id

        // --- shader_parameter_definitions ------------------------------------------------
        w.WriteUInt32(1);                     // count
        w.WriteUInt32(1);                     // id
        w.WriteString("DecalTintShadow");     // semantic — a real semantic from the reference
        w.WriteSingle(0f);                    // float1_default
        w.WriteSingle(0f);                    // float2_default
        w.WriteSingle(0f);                    // float3_default
        w.WriteSingle(0.5f);                  // float4_default
        w.WriteUInt32(0);                     // unknown_dword_1
        w.WriteBool(false);                   // boolean_default
        w.WriteString(string.Empty);          // texture_default
        w.WriteUInt32(2);                     // shader_value_type_id

        return w.ToArray();
    }
}
