using LoginServer.Data;
using System.Security.Cryptography;
using System.Text.Json;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// ReferenceData.WeaponDefinitions (0x17 0x04) — the weapon table the client cannot invent.
///
/// ⚠️ <b>ROUND 22 SUPERSEDES MOST OF THE HISTORY BELOW.</b> This packet no longer carries one
/// hand-written weapon, nor six: it carries the reference's WHOLE table (126 weapon definitions
/// with real per-weapon fire groups, fire modes and ammo), packed by a walker over the
/// reference's own 1087 schema and byte-identical to what <c>packWeaponDefinitions()</c>
/// produces. See <see cref="ReferenceWeaponTable"/> for the two byte sources that disproved the
/// 2,056-byte inflate cap, and <c>docs\ghidra-knowledge\06-weapon-container-layouts.md</c> §6.
/// The narrative from here to that switch is the round-15..21 record, kept because its reasoning
/// about the LZ4 framing is still exactly right and still load-bearing; the hand-written writer
/// at the bottom of the file is now the revert path, nothing more.
///
/// Why this exists: putting the M16A4 in <c>items1</c> made the client refuse to load with
/// <c>ClientPlayerItemManager::CreateItem - weapon definition not found for weapon ID 6</c>.
/// Item 68's definition carries <c>param1: 6</c>, a WEAPON-definition id — a different table
/// from item definitions, and one this server had never sent.
///
/// The data is genuinely not in the client. There is no <c>WeaponDefinitions.txt</c> among the
/// 282 tables extracted from the 2017 packs, and <c>FireModeDisplayStats.txt</c> ships with its
/// damage columns all zero. Weapon handling is server-authored, which is why the client waits
/// for it over the wire.
///
/// EVERY WRITE BELOW WAS GENERATED FROM THE SCHEMA, not transcribed. `fire_mode_defs` alone is
/// 167 fields; hand-typing that is how a desync gets introduced and then hunted for hours. The
/// generator walked `client_protocol_1087.schm` lines 2018-2379 and emitted one call per field
/// in declaration order, and only the handful of identifying values below were then patched by
/// name. Re-generate the same way rather than editing field order here.
///
/// Values are deliberately minimal and mostly zero. This first version answers ONE question —
/// does the client accept the packet and stop rejecting weapon 6 — and nothing about recoil,
/// spread or damage is claimed to be right.
///
/// ✅ COMPRESSION WAS THE DEFECT, and the file's own warning below called it three days before
/// it was proved. See <see cref="Lz4CompressedBlock"/> — this packet was never parsed at all.
///
/// The old warning, kept because its reasoning was right and its stopping rule was wrong:
///
/// > ⚠️ COMPRESSION IS THE FIRST THING TO SUSPECT IF IT IS REJECTED. The schema declares
/// > `stream:u32 weapon_byteswithlength`, a plain length-prefixed blob, and that is what is
/// > written. But the neighbouring 0x17 0x06 carries a schema note that the reference sends its
/// > block LZ4-compressed on Z1BR, and `ZoneItemDefinitions` had to retract an "accepted
/// > uncompressed" conclusion for exactly this reason. Pre-registered rule, same as that file's:
/// > if the client logs `failed to unserialize a packet to process`, compression is the cause and
/// > `lz4.c` already exists to fix it. Absence of that line is what counts as accepted.
///
/// The rule in that last sentence is the SAME false rule `ZoneItemDefinitions` already retracted
/// once, and it failed the same way twice: the client never logs anything here, because the
/// outer packet unserialises perfectly. It is the INNER blob that is thrown away, silently, at a
/// gate with no error path. "No error line" was never evidence of acceptance.
/// </summary>
// ROUND 25 (combat-oracle): `partial` so the two reference tables this server never sent —
// ProjectileDefinitions (0x17 0x05) and ItemClassDefinitions (0x17 0x01) — can live in their own
// file, ZoneReferenceTables.cs, while reusing the DataSchema walker below rather than copying it.
internal static partial class ZoneWeaponDefinitions
{
    /// <summary>The M16A4's weapon-definition id, read from item 68's <c>param1</c>.</summary>
    private const uint WeaponId = 6;

    /// <summary>
    /// EVERY weapon-definition id this server actually puts on the wire — right now exactly one.
    ///
    /// <para>
    /// <b>This is a safety gate, not trivia.</b> The client's <c>ClientPlayerItemManager::CreateItem</c>
    /// refuses an item whose definition names a weapon id it has no definition for, and it does so
    /// by SILENTLY desynchronising: the 2026-08-15 stall was one 62-byte rifle element in SendSelf
    /// naming weapon 6 before this packet was framed correctly, and the only symptom was
    /// <c>ClientIsReady #2</c> never arriving. Any code that hands the client a weapon ITEM must
    /// check that item's <c>PARAM1</c> against this set first — see
    /// <c>ZoneInventory.TryEquipToLoadout</c>.
    /// </para>
    /// <para>
    /// Grow this set only by adding a real definition to <see cref="WriteDefinitions"/> in the same
    /// commit. A number here with no block on the wire is worse than no number at all.
    /// </para>
    /// </summary>

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default): the packet carries weapon 6 plus as many of
    /// <see cref="WeaponDefinitionPriority"/> as fit under
    /// <see cref="ClientInflateBufferBytes"/>. False: exactly the 898-byte, weapon-6-only packet
    /// that has been on this wire since 2026-08-15, byte for byte.
    ///
    /// <para>
    /// <b>Why this is the fix.</b> Round 21 decompiled
    /// <c>ClientPlayerItemManager::CreateItem</c> (<c>FUN_14049dfb0</c>) and it is unambiguous:
    /// for an item whose definition has <c>ITEM_TYPE == 0x14</c> at <c>+0xac</c>, the client takes
    /// <c>PARAM1</c> from <c>+0x1f4</c> and looks it up in the weapon-definition manager's hash
    /// (<c>DAT_142b06f78 + 0x60 + (id &amp; 0xff) * 8</c>, chained through <c>+0xf8</c>, matching
    /// <c>+0xf0</c>) — the SAME table and the SAME bucket function
    /// <c>FUN_140a15860</c> fills from this packet. A miss does not abort: the item is still
    /// constructed, with a null weapon definition, which is the silent desync of the item manager
    /// that also builds the wardrobe tiles. So every weapon-definition id this server can hand out
    /// must be in this packet, and until round 21 exactly one was.
    /// </para>
    /// </summary>
    private const bool ShipExtraWeaponDefinitions = true;

    // ============================ THE REFERENCE WEAPON TABLE ============================
    //
    // Round 22. Everything above this line is the round-21 hand-written path, kept verbatim as
    // the revert. Everything below is the table the click-proven servers actually send.

    /// <summary>
    /// <b>MASTER OFF-SWITCH, and the round-22 headline.</b> True (default): this packet carries
    /// the reference's WHOLE weapon table — 126 weapon definitions, 147 fire groups, 300 fire
    /// modes, 59 player-state groups, 234 projectile mappings, 16 aim-assist rows — packed by a
    /// walker over the reference's own 1087 schema, and byte-identical to what
    /// <c>packWeaponDefinitions()</c> produces. False: the round-21 path above (six weapons, or
    /// the 898-byte weapon-6-only packet with <see cref="ShipExtraWeaponDefinitions"/> also
    /// false).
    ///
    /// <para>
    /// <b>THE 2,056-BYTE INFLATE CAP IS DISPROVEN.</b> Two independent sources, both outranking
    /// the Ghidra reading that produced the cap:
    /// </para>
    /// <list type="number">
    /// <item><b>the reference implementation's live server, in the capture</b> (byte source (a), the top of the
    ///   priority list). <c>research/zonedecode_menu\samples_1118_64205_s2c.txt</c>,
    ///   <c>cPacketIdReferenceDataBase (x6)</c>, first 48 bytes:
    ///   <c>17 04 | 3b a1 00 00 | 33 a1 00 00 | b8 c0 03 00 | …</c> — a <b>41,275-byte</b>
    ///   byteswithlength carrying a 41,267-byte LZ4 block that inflates to
    ///   <b>245,432 bytes</b>. the reference's client renders skins, holds guns and shoots.</item>
    /// <item><b>The TS-1087 reference under node</b> (byte source (b)). Its
    ///   <c>ReferenceData.WeaponDefinitions</c> is <b>41,296 bytes on the wire, 245,500
    ///   uncompressed</b> — the same packet, 68 bytes apart because the reference data-source revision
    ///   differs. That server is click-proven on THIS client, shotgun fire included.</item>
    /// </list>
    /// <para>
    /// 245 KB is <b>119x</b> the alleged 2,056-byte ceiling. <c>local_830[2056]</c> in
    /// <c>FUN_140a1c0f0</c> is the <c>SoeUtil::Array</c>'s INLINE storage, not its capacity
    /// ceiling: <c>FUN_1402bd020</c> calls the virtual allocator and copies, exactly as the
    /// round-21 note suspected but could not prove. The cap cost sixteen weapons and every
    /// per-weapon fire mode; it is gone.
    /// </para>
    /// </summary>
    private const bool ReferenceWeaponTable = true;

    /// <summary>The schema, lifted verbatim out of the reference's compiled
    /// <c>ClientProtocol_1087/referenceData.js</c> (294 named fields, order checked against the
    /// .ts source) by <c>tools/tsoracle\weapondefs-gen.js</c>. Data, not code, for the
    /// same reason <c>itemDefinitions.json</c> is: the field ORDER is the load-bearing part and
    /// transcribing 294 fields by hand is how a desync gets introduced.</summary>
    private const string SchemaAsset = "weaponDefinitionSchema.json";

    /// <summary>The table, from <c>data/2016/dataSources/ServerWeaponDefinitions.json</c>, with
    /// every scalar that already equals its schema default removed — a trim the generator proves
    /// lossless by re-packing the trimmed table and comparing md5 before it writes the file
    /// (1.86 MB -&gt; 944 KB, same 245,500 bytes out).</summary>
    private const string TableAsset = "weaponDefinitions.json";

    /// <summary>What the reference's own packer produces for that table, measured under node.
    /// The walker below must reproduce it exactly; if it does not, this file logs loudly and
    /// falls back to the round-21 packet rather than shipping bytes nobody has checked.</summary>
    private const int ReferenceBodyBytes = 245_500;

    private const string ReferenceBodyMd5 = "e0f4f536a1312645042d9ef151afb255";

    /// <summary>One node of the reference schema.</summary>
    private sealed record SchemaField(
        string Name, string Type, SchemaField[] Fields, JsonElement Default);

    private static JsonDocument? _schemaDocument;
    private static JsonDocument? _tableDocument;
    private static SchemaField[]? _schema;
    private static JsonElement _table;
    private static bool _tableLoaded;
    private static byte[]? _packet;

    private static string AssetPath(string file) =>
        Path.Combine(AppContext.BaseDirectory, "Data", file);

    private static bool TryLoadReferenceTable()
    {
        if (_tableLoaded)
        {
            return _schema is not null;
        }

        _tableLoaded = true;

        try
        {
            // NOT `using`: every SchemaField.Default is a JsonElement pointing INTO the schema
            // document, and every value read out of the table points into the table document.
            // Disposing either turns the whole schema into ObjectDisposedException at the first
            // defaulted field. Both documents live as long as the process, which is correct —
            // they are the reference table.
            _schemaDocument = JsonDocument.Parse(File.ReadAllBytes(AssetPath(SchemaAsset)));
            _schema = ParseSchema(_schemaDocument.RootElement);
            _tableDocument = JsonDocument.Parse(File.ReadAllBytes(AssetPath(TableAsset)));
            _table = _tableDocument.RootElement;
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[zone] ⚠️ WeaponDefinitions: could not load Data\\{SchemaAsset} / Data\\{TableAsset} "
                    + $"({e.GetType().Name}: {e.Message}) — falling back to the round-21 packet, so every "
                    + "weapon outside the six-id set will fail CreateItem.");
            _schema = null;
            return false;
        }
    }

    private static SchemaField[] ParseSchema(JsonElement array)
    {
        var fields = new List<SchemaField>();

        foreach (JsonElement f in array.EnumerateArray())
        {
            SchemaField[] children = f.TryGetProperty("fields", out JsonElement sub)
                ? ParseSchema(sub)
                : [];

            fields.Add(new SchemaField(
                f.GetProperty("name").GetString()!,
                f.GetProperty("type").GetString()!,
                children,
                f.TryGetProperty("defaultValue", out JsonElement d) ? d : default));
        }

        return [.. fields];
    }

    /// <summary>
    /// The reference's <c>DataSchema.pack</c>, in C#. Arrays are a u32 count then the elements;
    /// a schema is inlined; a string is u32 byte-length then UTF-8; a boolean is one byte; and a
    /// field that is absent from the object takes the schema's <c>defaultValue</c> — the exact
    /// fallback <c>getValueFromObject -&gt; getDefaultValue</c> performs, which is what makes the
    /// trimmed table legal.
    /// </summary>
    private static void WriteSchemaFields(PacketWriter w, SchemaField[] fields, JsonElement obj)
    {
        foreach (SchemaField f in fields)
        {
            JsonElement value = f.Default;

            if (obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty(f.Name, out JsonElement present))
            {
                value = present;
            }

            switch (f.Type)
            {
                case "array":
                    int count = value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;
                    w.WriteUInt32((uint)count);

                    if (count > 0)
                    {
                        foreach (JsonElement element in value.EnumerateArray())
                        {
                            WriteSchemaFields(w, f.Fields, element);
                        }
                    }

                    break;

                case "schema":
                    WriteSchemaFields(w, f.Fields, value);
                    break;

                case "uint32":
                    w.WriteUInt32(Unsigned(value));
                    break;

                case "uint16":
                    w.WriteUInt16((ushort)Unsigned(value));
                    break;

                case "uint8":
                    w.WriteUInt8((byte)Unsigned(value));
                    break;

                case "float":
                    w.WriteSingle(value.ValueKind == JsonValueKind.Number ? (float)value.GetDouble() : 0f);
                    break;

                case "boolean":
                    w.WriteBool(value.ValueKind == JsonValueKind.True);
                    break;

                case "string":
                    w.WriteString(value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty);
                    break;

                default:
                    throw new InvalidOperationException(
                        $"WeaponDefinitions schema field '{f.Name}' has unsupported type '{f.Type}'");
            }
        }
    }

    private static uint Unsigned(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? unchecked((uint)(long)value.GetDouble()) : 0u;

    /// <summary>The whole uncompressed body, or null if the assets are missing or the walker
    /// does not reproduce the reference's bytes.</summary>
    private static byte[]? BuildReferenceBody()
    {
        if (!TryLoadReferenceTable() || _schema is null)
        {
            return null;
        }

        var body = new PacketWriter(ReferenceBodyBytes + 4096);
        WriteSchemaFields(body, _schema, _table);
        byte[] bytes = body.ToArray();

        string md5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

        if (bytes.Length != ReferenceBodyBytes || md5 != ReferenceBodyMd5)
        {
            Console.WriteLine(
                $"[zone] ⚠️ WeaponDefinitions body is {bytes.Length} B / md5 {md5}, but the reference's "
                    + $"own packer produces {ReferenceBodyBytes} B / md5 {ReferenceBodyMd5} "
                    + "(captured weapon-table census). Falling back "
                    + "to the round-21 packet — a body nobody has checked is how the client ends up "
                    + "holding no weapon definitions at all, silently.");
            return null;
        }

        return bytes;
    }

    // ---- the join the reference does, for ZoneCombatWeapons --------------------------------

    /// <summary>
    /// weapon definition -&gt; first fire group -&gt; first fire mode, the exact join
    /// <c>getWeaponAmmoId</c> / <c>getWeaponReloadTime</c> / <c>getWeaponClipSize</c> perform
    /// (zoneserver.ts:8629-8686). Now that the whole table is shipped, these numbers are read
    /// from the same rows the CLIENT receives instead of a hand-copied subset.
    /// </summary>
    /// <param name="ClipSize">AMMO_SLOTS[0].CLIP_SIZE.</param>
    /// <param name="AmmoItemId">FIRE_MODE.AMMO_ITEM_ID.</param>
    /// <param name="ReloadMs">FIRE_MODE.RELOAD_TIME_MS.</param>
    /// <param name="RefireMs">FIRE_MODE.REFIRE_TIME_MS.</param>
    /// <param name="Pellets">FIRE_MODE.PELLETS_PER_SHOT.</param>
    /// <param name="AnimationSetName">WEAPON.ANIMATION_SET_NAME — for logs.</param>
    /// <param name="FireGroupId">WEAPON.FIRE_GROUPS[0].FIRE_GROUP_ID — the id the reference puts
    /// on the wire in <c>ItemAdd</c>'s weapon tail (<c>pGetItemWeaponData</c>,
    /// basefullcharacter.ts:1224). Added round 23 for the weapon-tail agent; it is the same
    /// FIRE_GROUPS[0] this join already reads, just kept instead of thrown away.</param>
    internal readonly record struct WeaponTableRow(
        int ClipSize, uint AmmoItemId, int ReloadMs, int RefireMs, int Pellets, string AnimationSetName,
        uint FireGroupId = 0);

    private static Dictionary<uint, WeaponTableRow>? _rows;

    /// <summary>Every shipped weapon's structural numbers, keyed by weapon-definition id.</summary>
    internal static IReadOnlyDictionary<uint, WeaponTableRow> Rows => _rows ??= BuildRows();

    private static Dictionary<uint, WeaponTableRow> BuildRows()
    {
        var rows = new Dictionary<uint, WeaponTableRow>();

        // ROUND 33: when the wire carries the reference's table, the joins must read the reference's rows — otherwise
        // ZoneCombatWeapons would size magazines and refire delays from rows the client never got.
        // Six of the 126 shared weapons change here (report §3); the rest are identical.
#pragma warning disable CS0162 // One arm is unreachable by design: this is the off-switch.
        if (CapturedWeaponTable && TryLoadCapturedTable())
        {
            return BuildRowsFromCapturedTable();
        }
#pragma warning restore CS0162

        if (!TryLoadReferenceTable() || _schema is null)
        {
            return rows;
        }

        var groups = new Dictionary<uint, JsonElement>();
        var modes = new Dictionary<uint, JsonElement>();

        foreach (JsonElement g in TableArray("FIRE_GROUP_DEFINITIONS"))
        {
            groups[(uint)g.GetProperty("ID").GetInt64()] = g;
        }

        foreach (JsonElement m in TableArray("FIRE_MODE_DEFINITIONS"))
        {
            modes[(uint)m.GetProperty("ID").GetInt64()] = m;
        }

        foreach (JsonElement weapon in TableArray("WEAPON_DEFINITIONS"))
        {
            uint id = (uint)weapon.GetProperty("ID").GetInt64();

            if (!weapon.TryGetProperty("DATA", out JsonElement data))
            {
                continue;
            }

            int clip = 0;
            string animSet = Str(data, "ANIMATION_SET_NAME");

            if (First(data, "AMMO_SLOTS") is JsonElement slot)
            {
                clip = (int)Num(slot, "CLIP_SIZE");
            }

            uint ammo = 0;
            int reload = 0, refire = 0, pellets = 0;

            // Kept separately from the join below because the wire wants the weapon's OWN
            // FIRE_GROUPS[0].FIRE_GROUP_ID even when the group's fire mode cannot be resolved.
            uint fireGroupId = First(data, "FIRE_GROUPS") is JsonElement firstGroup
                ? (uint)Num(firstGroup, "FIRE_GROUP_ID")
                : 0;

            if (First(data, "FIRE_GROUPS") is JsonElement fireGroup
                && groups.TryGetValue((uint)Num(fireGroup, "FIRE_GROUP_ID"), out JsonElement group)
                && group.TryGetProperty("DATA", out JsonElement groupData)
                && First(groupData, "FIRE_MODES") is JsonElement fireMode
                && modes.TryGetValue((uint)Num(fireMode, "FIRE_MODE_ID"), out JsonElement mode)
                && mode.TryGetProperty("DATA", out JsonElement modeOuter)
                && modeOuter.TryGetProperty("DATA", out JsonElement modeData))
            {
                ammo = (uint)Num(modeData, "AMMO_ITEM_ID");
                reload = (int)Num(modeData, "RELOAD_TIME_MS");
                refire = (int)Num(modeData, "REFIRE_TIME_MS");
                pellets = (int)Num(modeData, "PELLETS_PER_SHOT");
            }

            rows[id] = new WeaponTableRow(clip, ammo, reload, refire, pellets, animSet, fireGroupId);
        }

        return rows;
    }

    private static Dictionary<uint, uint[]>? _fireModesByGroup;

    /// <summary>
    /// <c>FIRE_GROUP_DEFINITIONS[id].FIRE_MODES[].FIRE_MODE_ID</c>, in sheet order — the payload
    /// of <c>RemoteWeapon.Reset</c>'s <c>firegroups[].unknownArray1</c>.
    ///
    /// <para>
    /// <b>Proven against the reference implementation's wire.</b> the reference's 164-byte Resets carry firegroup 20 with
    /// <c>{0,160},{1,29}</c> and firegroup 12 with <c>{0,15}</c>; this table answers
    /// <c>[160,29]</c> and <c>[15]</c> for the same two ids. The array is
    /// <c>{ordinal, FIRE_MODE_ID}</c> and nothing else.
    /// </para>
    /// <para>
    /// Empty for a group the shipped sheet does not have, which makes
    /// <see cref="ZoneCombatWire.RemoteWeaponReset"/> write a firegroup with a zero-length inner
    /// array rather than invent one.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<uint> FireModeIdsFor(uint fireGroupId)
    {
        _fireModesByGroup ??= BuildFireModes();

        return _fireModesByGroup.TryGetValue(fireGroupId, out uint[]? modes) ? modes : [];
    }

    private static Dictionary<uint, uint[]> BuildFireModes()
    {
        var byGroup = new Dictionary<uint, uint[]>();

        if (!TryLoadReferenceTable())
        {
            return byGroup;
        }

        foreach (JsonElement g in TableArray("FIRE_GROUP_DEFINITIONS"))
        {
            uint id = (uint)g.GetProperty("ID").GetInt64();

            if (!g.TryGetProperty("DATA", out JsonElement data)
                || !data.TryGetProperty("FIRE_MODES", out JsonElement list)
                || list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var ids = new List<uint>(list.GetArrayLength());

            foreach (JsonElement mode in list.EnumerateArray())
            {
                ids.Add((uint)Num(mode, "FIRE_MODE_ID"));
            }

            byGroup[id] = [.. ids];
        }

        return byGroup;
    }

    private static IEnumerable<JsonElement> TableArray(string name) =>
        _table.ValueKind == JsonValueKind.Object
            && _table.TryGetProperty(name, out JsonElement a)
            && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray()
                : [];

    private static JsonElement? First(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement a)
            && a.ValueKind == JsonValueKind.Array
            && a.GetArrayLength() > 0
                ? a[0]
                : null;

    private static double Num(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : 0;

    private static string Str(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()!
            : string.Empty;

    /// <summary>
    /// The client inflates this packet's LZ4 block into a <c>SoeUtil::Array&lt;u8&gt;</c> whose
    /// stack storage in <c>FUN_140a1c0f0</c> is <b>2,056 bytes</b>, and the decompression call
    /// receives that array's capacity as <c>dstCapacity</c>. If the array cannot grow, an
    /// oversized blob makes <c>LZ4_decompress_safe</c> fail, the whole <c>if</c> is skipped and
    /// the client keeps NO weapon definitions at all — with no log line anywhere. That is the
    /// exact failure this file already paid for once (the raw-blob era, 2026-08-11 to 08-15).
    ///
    /// <para>
    /// <c>FUN_1402bd020</c> DOES call a virtual allocator and copy, so the array probably does grow
    /// on the heap — retail plainly ships far more than 2 KB of weapon definitions. But "probably"
    /// is not a byte source, and being wrong costs the wardrobe. So the body is capped here, the
    /// ids that do not fit are named in the boot log, and <b>raising this constant is the one-line
    /// experiment</b>: raise it, log in, and check that the guns still resolve.
    /// </para>
    /// </summary>
    /// <para>
    /// ⚠️ <b>RETRACTED (round 22).</b> The experiment was run and the cap lost: the reference implementation's live
    /// server puts <b>245,432</b> uncompressed bytes through this inflater and the TS-1087
    /// reference 245,500 — 119x this number, on clients that work. This constant now only bounds
    /// the round-21 revert path (<see cref="ReferenceWeaponTable"/> false); it does not bound
    /// what the client can inflate.
    /// </para>
    private const int ClientInflateBufferBytes = 2056;

    /// <summary>Head-room under <see cref="ClientInflateBufferBytes"/> for the fire-group,
    /// fire-mode and three trailing empty lists that follow the weapon entries.</summary>
    private const int UncompressedBodyCeiling = 2000;

    /// <summary>
    /// Which guns matter, most-first, so that truncation drops the least useful.
    ///
    /// <para>
    /// Order and evidence: <b>6</b> is item 68's <c>PARAM1</c> (the M16A4/AR15, the rifle the
    /// loadout fork puts in hands) and is the curated entry. <b>1374</b> is the pump shotgun, the
    /// one weapon whose fire loop is click-proven on the TS track. <b>2</b> is the M1911 and
    /// <b>1405</b> the AK-47, both named by the combat wave. <b>1404</b> is the .45 Auto and is
    /// here on direct client evidence: <c>client/GameMessages_stale_20260820-191216.log</c>
    /// line 122047 logs <c>weapon definition not found for weapon ID 1404</c> followed by
    /// <c>Could not find weapon definition for weapon in slot=0</c> — a real pistol pickup this
    /// server could not describe. The rest are <c>ZoneCombatWeapons</c>' table in descending
    /// likelihood of being looted.
    /// </para>
    /// </summary>
    private static readonly uint[] WeaponDefinitionPriority =
    [
        WeaponId, 1374, 2, 1405, 1404, 1400, 1401, 1373, 1388, 1450,
        1452, 1448, 1449, 1451, 10, 113, 1387, 1399, 1414, 9, 1396, 1415,
    ];

    /// <summary>Magazine size per weapon-definition id, from
    /// <c>data/2016/dataSources/ServerWeaponDefinitions.json</c> (the same join
    /// <c>ZoneCombatWeapons</c> uses). 30 for anything not listed.</summary>
    private static readonly Dictionary<uint, uint> ClipSizes = new()
    {
        [WeaponId] = 30, [10] = 30, [1405] = 30, [1448] = 30, [1449] = 30,
        [1374] = 6, [1450] = 6, [1452] = 6, [1388] = 6,
        [1373] = 5, [1400] = 7, [2] = 7, [1404] = 7,
        [1401] = 15, [1451] = 15,
        [113] = 1, [1387] = 1, [1399] = 1, [1414] = 1,
        [9] = 0, [1396] = 0, [1415] = 0,
    };

    private static uint ClipSizeFor(uint weaponDefinitionId) =>
        ClipSizes.TryGetValue(weaponDefinitionId, out uint clip) ? clip : 30u;

    /// <summary>The curated entry's four strings. Every shipped weapon reuses them: they name an
    /// animation set and a magazine model, and a wrong-but-present name is a cosmetic defect where
    /// an absent DEFINITION is a silent item-manager desync.</summary>
    private const string CuratedAnimSetName = "Pistol";

    private const string CuratedClipModelName = "Weapon_NC_PistolMag_Clip.adr";
    private const string CuratedReloadWeaponBone = "CLIP";
    private const string CuratedReloadCharacterBone = "L_WEAPON";

    /// <summary>Bytes one <see cref="WriteWeaponDef"/> entry costs on the wire, measured once from
    /// the writer itself rather than counted by hand.</summary>
    private static readonly int WeaponDefEntryBytes = MeasureWeaponDefEntry();

    private static int MeasureWeaponDefEntry()
    {
        var probe = new PacketWriter(512);
        WriteWeaponDef(
            probe, WeaponId, 30, CuratedAnimSetName, CuratedClipModelName,
            CuratedReloadWeaponBone, CuratedReloadCharacterBone);
        return probe.Position;
    }

    /// <summary>
    /// The ids actually written, in <see cref="WeaponDefinitionPriority"/> order, truncated so the
    /// uncompressed body stays under <see cref="UncompressedBodyCeiling"/>. Computed once; the
    /// boot log names both the survivors and the casualties.
    /// </summary>
    private static readonly uint[] EmittedWeaponDefinitionIds = ChooseWeaponDefinitionIds();

    /// <summary>
    /// Every weapon-definition id this server actually puts on the wire, whichever path built the
    /// packet. Reading it BUILDS the packet if it has not been built yet, because a gate that
    /// answers before the packet exists is a gate that lies — and this set is what
    /// <c>ZoneInventory</c> / <c>ZoneInventoryActions</c> use to decide whether a CreateItem is
    /// safe.
    /// </summary>
    public static IReadOnlySet<uint> ShippedWeaponDefinitionIds => ShippedSet;

    private static HashSet<uint>? _shipped;

    private static HashSet<uint> ShippedSet
    {
        get
        {
            if (_shipped is null)
            {
                Build();
            }

            return _shipped ?? [];
        }
    }

    private static uint[] ChooseWeaponDefinitionIds()
    {
#pragma warning disable CS0162 // One arm is unreachable by design: this is the off-switch.
        if (!ShipExtraWeaponDefinitions)
        {
            return [WeaponId];
        }

        // Everything that is not a weapon_defs entry: the count, fire_group_defs, fire_mode_defs
        // and the three trailing empty lists. Measured by building the packet with one weapon and
        // subtracting, so it cannot drift when the fire-mode block changes.
        int fixedBytes = BaselineBodyBytes - WeaponDefEntryBytes;
        var chosen = new List<uint>();
        int used = fixedBytes;

        foreach (uint id in WeaponDefinitionPriority)
        {
            if (used + WeaponDefEntryBytes > UncompressedBodyCeiling)
            {
                break;
            }

            chosen.Add(id);
            used += WeaponDefEntryBytes;
        }

        return [.. chosen];
#pragma warning restore CS0162
    }

    /// <summary>The uncompressed body this file produced for exactly one weapon, which is what the
    /// 898-byte packet twenty-plus sessions accepted was built from. Used only to derive the fixed
    /// (non-per-weapon) cost.</summary>
    private const int BaselineBodyBytes = 879;

    private const uint FireGroupId = 6;
    private const uint FireModeId = 8;

    /// <summary>
    /// ON. The blob inside the length prefix is <b>LZ4-compressed and carries an 8-byte header</b>,
    /// and shipping it raw — which is what this file did from 2026-08-11 to 2026-08-15 — is why
    /// weapon 6 never registered.
    ///
    /// <para>
    /// Proved twice, independently. <b>(1) The client's own parser.</b> Base 0x17 dispatches on
    /// the u8 sub at payload+1 (<c>FUN_14040c160</c>) and sub 4 reaches the bulk parser
    /// <c>FUN_140a1c0f0</c>, decompiled 2026-08-15. After freeing its five definition lists it
    /// reads the length-prefixed blob (<c>FUN_140a14b30</c>) and then, from the START of that
    /// blob, reads TWO u32s before touching any content:
    /// </para>
    /// <code>
    ///   pauVar8 = *(u32 *)(blob + 0);                       // -> arg 2 of the inflater
    ///   uVar9   = *(u32 *)(blob + 4);                       // -> arg 4 of the inflater
    ///   ok = FUN_141559d20(blob + 8, pauVar8, &amp;outArray, uVar9);
    ///   if (ok) { ...parse weapon_defs, fire_group_defs, fire_mode_defs... }
    /// </code>
    /// <para>
    /// i.e. <c>decompress(src, srcSize, dst, dstCapacity)</c>. Everything downstream — including
    /// the validator <c>FUN_140a199d0</c> — sits inside that <c>if</c>. A failed inflate is not an
    /// error, it is a no-op, and no line is written anywhere.
    /// </para>
    /// <para>
    /// <b>(2) The reference server.</b> <c>packWeaponDefinitionData</c>
    /// (ClientProtocol_1087/referencedata.ts:848) emits exactly
    /// <c>u32 compressedLength | u32 uncompressedLength | LZ4 block</c> inside the same
    /// <c>byteswithlength</c>, and its weapons register on this client.
    /// </para>
    /// <para>
    /// <b>What the client was actually doing with our packet:</b> reading our first two body u32s
    /// — <c>weapon_defs count = 1</c> and <c>id1 = 6</c> — as the two lengths, then trying to
    /// inflate 1 byte into a 6-byte buffer. It fails, the <c>if</c> is skipped, and the client
    /// reports the packet accepted while holding no weapon definitions at all. That is the exact
    /// observed symptom: 883/885 bytes on the wire, no unserialize failure, and
    /// <c>CreateItem - weapon definition not found for weapon ID 6</c> every time.
    /// </para>
    /// <para>
    /// It also settles why <c>020b613</c> (the fire-mode field-count fix) changed nothing, as
    /// <c>out/csharp_stall_diagnosis_20260815.md</c> §4.7 recorded without an explanation: the
    /// fire-mode block was never reached. The 2026-08-14 field layout in
    /// <c>out/firemode_chain_20260814.c</c> is untouched by this and remains the best reading —
    /// it has simply never been tested, because nothing has ever parsed it.
    /// </para>
    /// <para>
    /// ⚠️ THIS DOES NOT AUTHORISE <c>ZoneSendSelf.SendRifleAsOwnedItem</c>. That flag stays false
    /// until a RUN shows the <c>CreateItem</c> line gone, and this run cannot show that — with
    /// <c>items1_count = 0</c> nothing asks for weapon 6, so the line is absent either way.
    /// Reading it takes a second, separate run with the rifle flag flipped, AFTER
    /// <c>ClientIsReady #2</c> has been seen. Do not collapse those two runs into one.
    /// </para>
    /// <para>
    /// Turn OFF to restore the exact 885-byte packet the last four sessions carried. The wider
    /// kill switch is <c>ZoneOnLogin.SendWeaponDefinitions</c>, which drops the packet entirely.
    /// </para>
    /// </summary>
    private const bool Lz4CompressedBlock = true;

    /// <summary>
    /// The 0x17 0x04 packet, built once and cached. Same bytes for every client — 245 KB of
    /// weapon table does not need re-packing per login, and cannot differ.
    /// </summary>
    public static byte[] Build() => _packet ??= BuildPacket();


    /// <summary>
    /// <c>--selftest-weapondefs</c>. Offline, in-process, no socket. Five assertions, each one a
    /// thing that has actually gone wrong on this packet before:
    ///
    /// <list type="number">
    /// <item>the two data assets load at all (a missing <c>CopyToOutputDirectory</c> is silent);</item>
    /// <item>the body the walker produces is byte-identical to the reference packer's — length
    ///   AND md5, measured under node in
    ///   <c>research/wave20260820-r22\weapon-defs\oracle\census.txt</c>;</item>
    /// <item>the wire framing is the one <c>FUN_140a1c0f0</c> reads: <c>17 04</c>, a
    ///   byteswithlength that accounts for every remaining byte with no slack, then
    ///   <c>u32 compressed | u32 uncompressed</c> and a block of exactly that compressed length;</item>
    /// <item>the block inflates back to the body (the client's failure mode for a bad block is
    ///   SILENCE, so this is the only place it can be caught);</item>
    /// <item>every weapon-definition id any shipped item's <c>PARAM1</c> can name has a definition
    ///   in the packet — the exact lookup <c>CreateItem</c> performs, and the thing whose absence
    ///   produced 150 <c>weapon definition not found</c> / <c>weapon in slot=0</c> pairs on
    ///   2026-08-20.</item>
    /// </list>
    /// </summary>
    public static bool SelfTest()
    {
        var failures = new List<string>();

        byte[] packet = Build();

        if (packet.Length < 14 || packet[0] != 0x17 || packet[1] != 0x04)
        {
            failures.Add($"opcode is not 17 04 ({packet.Length} B)");
        }
        else
        {
            uint withLength = BitConverter.ToUInt32(packet, 2);
            uint compressed = BitConverter.ToUInt32(packet, 6);
            uint uncompressed = BitConverter.ToUInt32(packet, 10);

            if (withLength != packet.Length - 6)
            {
                failures.Add(
                    $"byteswithlength {withLength} does not account for the remaining "
                        + $"{packet.Length - 6} bytes");
            }

            if (compressed != packet.Length - 14)
            {
                failures.Add(
                    $"compressed length {compressed} does not match the {packet.Length - 14} "
                        + "bytes of block that follow it");
            }

            // ROUND 33: two rows, one per switch position. ON = the captured packet (the body md5
            // is the reference's, and the extra value assertions live in ZoneCapturedWeaponTable); OFF = the
            // round-22 reference re-pack, unchanged.
            int expectedBody = CapturedWeaponTable ? CapturedBodyBytes : ReferenceBodyBytes;
            string expectedMd5 = CapturedWeaponTable ? CapturedBodyMd5 : ReferenceBodyMd5;
            string which = CapturedWeaponTable ? "the reference implementation's captured" : "the reference's";

            if (CapturedWeaponTable || ReferenceWeaponTable)
            {
                if (uncompressed != expectedBody)
                {
                    failures.Add(
                        $"uncompressed length {uncompressed} != {which} {expectedBody}");
                }
                else
                {
                    byte[] inflated = Lz4Block.Decompress(
                        packet.AsSpan(14), (int)uncompressed);
                    string md5 = Convert.ToHexString(MD5.HashData(inflated)).ToLowerInvariant();

                    if (md5 != expectedMd5)
                    {
                        failures.Add(
                            $"the block inflates to md5 {md5}, not {which} {expectedMd5}");
                    }
                }
            }
        }

        if (CapturedWeaponTable)
        {
            failures.AddRange(CapturedSelfTestFailures(packet));
        }

        if ((CapturedWeaponTable || ReferenceWeaponTable) && Rows.Count == 0)
        {
            failures.Add(
                "the weapon table is empty — neither Data\\capturedWeaponDefinitions.bin nor "
                    + "Data\\weaponDefinitions.json produced any rows");
        }

        // Coverage: every PARAM1 a weapon item can name must be in the packet.
        var uncovered = new List<string>();
        int weaponItems = 0;

        foreach (uint itemId in GameData.ServerItemDefinitions.Keys)
        {
            if (GameData.Item2017Column(itemId, "ITEM_TYPE") != 26)
            {
                continue;
            }

            uint param1 = GameData.Item2017Column(itemId, "PARAM1");

            if (param1 == 0)
            {
                continue;
            }

            weaponItems++;

            if (!ShippedWeaponDefinitionIds.Contains(param1))
            {
                uncovered.Add($"item {itemId} -> weapon def {param1}");
            }
        }

        if (uncovered.Count > 0)
        {
            failures.Add(
                $"{uncovered.Count} weapon item(s) name a weapon definition this packet does not "
                    + $"carry — CreateItem will desync the client's item manager for each: "
                    + string.Join(", ", uncovered.Take(12)));
        }

        // ROUND 25 (combat-oracle), one line: the two reference tables this server never sent are
        // packed from the same walker and asserted against the reference session's own bytes. See
        // ZoneReferenceTables.cs — an empty projectile table is why the trigger never armed.
        int tableFailures = ReferenceTableSelfCheck();

        for (int i = 0; i < tableFailures; i++)
        {
            failures.Add("a round-25 reference table does not match the reference session");
        }

        Console.WriteLine(
            $"[WEAPONDEFS] self-test: packet {packet.Length} B, {ShippedWeaponDefinitionIds.Count} "
                + $"definition(s), {weaponItems} weapon item(s) checked, {uncovered.Count} uncovered, "
                + $"{failures.Count} failure(s)");

        foreach (string f in failures)
        {
            Console.WriteLine($"[WEAPONDEFS] ⚠ {f}");
        }

        Console.WriteLine(
            failures.Count == 0
                ? "[WEAPONDEFS] ✅ all checks passed"
                : "[WEAPONDEFS] ❌ FAILED");

        return failures.Count == 0;
    }

    private static byte[] BuildPacket()
    {
#pragma warning disable CS0162 // One arm is unreachable by design: this is the off-switch.
        // ROUND 33 (r33-weapons): the captured packet, byte for byte, is the first choice — the
        // client has no weapon table of its own, so this packet IS the spread/recoil/fire-rate the
        // user compared when he said "the reference's firing is more accurate than mine". See
        // ZoneCapturedWeaponTable.cs. Falls through to the reference table if the asset fails any of
        // its six checks, and says so loudly.
        if (CapturedWeaponTable)
        {
            byte[]? captured = BuildCapturedPacket();

            if (captured is not null)
            {
                return captured;
            }
        }

        if (ReferenceWeaponTable)
        {
            byte[]? full = BuildReferencePacket();

            if (full is not null)
            {
                return full;
            }
        }

        return BuildRound21Packet();
#pragma warning restore CS0162
    }

    /// <summary>
    /// The whole reference table on the wire: <c>17 04 | u32 byteswithlength | u32 compressed |
    /// u32 uncompressed | LZ4 block</c> — the framing <c>FUN_140a1c0f0</c> reads and the framing
    /// <c>packWeaponDefinitionData</c> writes. Returns null (and says why) if anything about the
    /// body fails its check, so the caller can fall back rather than ship unchecked bytes.
    /// </summary>
    private static byte[]? BuildReferencePacket()
    {
        byte[]? uncompressed = BuildReferenceBody();

        if (uncompressed is null)
        {
            return null;
        }

        // The REAL LZ4 encoder, not CompressLiteralsOnly. 245,500 bytes of mostly-zero rows
        // compress to ~41 KB (the reference gets 41,267 for its own revision of the table); the
        // literals-only encoder would put ~246 KB and ~484 fragments on every login's critical
        // path for bytes the client throws away after inflating them. Both are valid LZ4 blocks:
        // an encoder is free to choose different sequences, and the client's inflater is the
        // stock LZ4_decompress_safe, so only the INFLATED bytes have to match — and they are
        // md5-checked above.
        byte[] block = Lz4Block.Compress(uncompressed);

        // The client's failure mode for a bad block is SILENCE — the whole parse sits inside
        // `if (ok)` with no error path — so decode it back here, where a failure is loud.
        byte[] roundTrip = Lz4Block.Decompress(block, uncompressed.Length);

        if (!roundTrip.AsSpan().SequenceEqual(uncompressed))
        {
            Console.WriteLine(
                "[zone] ⚠️ WeaponDefinitions LZ4 block does NOT decode back to its own body — "
                    + "falling back to the round-21 packet.");
            return null;
        }

        var w = new PacketWriter(block.Length + 64);
        w.WriteUInt8(0x17);                        // cPacketIdReferenceDataBase
        w.WriteUInt8(0x04);                        // ReferenceData.WeaponDefinitions (u8 sub)

        int lengthAt = w.ReserveUInt32();
        int start = w.Position;

        w.WriteUInt32((uint)block.Length);         // compressed   -> inflater arg 2
        w.WriteUInt32((uint)uncompressed.Length);  // uncompressed -> inflater arg 4
        w.WriteBytes(block);

        w.PatchUInt32(lengthAt, (uint)(w.Position - start));
        byte[] packet = w.ToArray();

        var ids = new HashSet<uint>();

        foreach (KeyValuePair<uint, WeaponTableRow> row in Rows)
        {
            ids.Add(row.Key);
        }

        _shipped = ids;

        Console.WriteLine(
            $"[zone] WeaponDefinitions built: {packet.Length} bytes on the wire, "
                + $"{uncompressed.Length} body bytes (md5 {ReferenceBodyMd5}), lz4 ON (8-byte header); "
                + $"{ids.Count} weapon def(s) with REAL per-weapon fire groups / fire modes / ammo — "
                + "the reference's whole table, byte-identical to packWeaponDefinitions(); "
                + "0 id(s) dropped (the 2,056-byte inflate cap is disproven — the reference implementation's live "
                + "server sends 245,432 uncompressed bytes here and the TS-1087 reference 245,500)");

        // Named guns, so a boot log reads as something a person can check against the wardrobe
        // rather than a count. These six are the ones this project has hit by name.
        Console.WriteLine(
            "[zone] WeaponDefinitions census: "
                + string.Join(
                    "; ",
                    new uint[] { 6, 1374, 1388, 1401, 1405, 1373 }
                        .Where(id => Rows.ContainsKey(id))
                        .Select(id =>
                        {
                            WeaponTableRow r = Rows[id];
                            return $"{id} {(r.AnimationSetName.Length > 0 ? r.AnimationSetName : "?")} "
                                + $"clip {r.ClipSize} ammo {r.AmmoItemId} reload {r.ReloadMs}ms "
                                + $"refire {r.RefireMs}ms pellets {r.Pellets}";
                        })));

        ZoneCombatWeapons.SelfCheck();

        return packet;
    }

    private static byte[] BuildRound21Packet()
    {
        var body = new PacketWriter(4096);
        WriteDefinitions(body);
        byte[] uncompressed = body.ToArray();

        var w = new PacketWriter(uncompressed.Length + 64);

        w.WriteUInt8(0x17);                   // cPacketIdReferenceDataBase
        w.WriteUInt8(0x04);                   // ReferenceDataWeaponDefinitions — sub-opcode is u8 here

        // stream:u32 weapon_byteswithlength — FUN_140a14b30 reads this, and everything below is
        // inside it.
        int lengthAt = w.ReserveUInt32();
        int start = w.Position;

#pragma warning disable CS0162 // The raw branch is unreachable while Lz4CompressedBlock is true.
        if (Lz4CompressedBlock)
        {
            // The literals-only encoder is the one already proven against THIS client: the item
            // definitions packet has been wrapping all 48 of its blocks with it since 2026-08-05
            // and the client decodes every one. It makes the block a few bytes larger than the
            // input, which is irrelevant here — the inflater's destination is a 0x808-byte (2056)
            // array and this body is well under it.
            byte[] block = Lz4Block.CompressLiteralsOnly(uncompressed);

            // The client's failure mode for a bad block is SILENCE — FUN_140a1c0f0 skips the whole
            // parse and logs nothing — so the block is decoded back here, where a failure is loud.
            // Cheap (a couple of KB, once per login) and it is the only check that stands between a
            // body-size change and a client holding zero weapon definitions.
            byte[] roundTrip = Lz4Block.Decompress(block, uncompressed.Length);

            if (!roundTrip.AsSpan().SequenceEqual(uncompressed))
            {
                Console.WriteLine(
                    "[zone] ⚠️ WeaponDefinitions LZ4 block does NOT decode back to its own body — "
                        + "the client will silently keep no weapon definitions at all.");
            }

            w.WriteUInt32((uint)block.Length);        // compressed length   -> inflater arg 2
            w.WriteUInt32((uint)uncompressed.Length); // uncompressed length -> inflater arg 4
            w.WriteBytes(block);

            if (uncompressed.Length > 2048)
            {
                // The client inflates into a fixed 2056-byte array. Overrunning it is not
                // something to discover from a client that says nothing.
                Console.WriteLine(
                    $"[zone] ⚠️ WeaponDefinitions body is {uncompressed.Length} bytes — the "
                        + "client's inflate destination is 2056. Expect a silent drop.");
            }
        }
        else
        {
            w.WriteBytes(uncompressed);
        }
#pragma warning restore CS0162

        w.PatchUInt32(lengthAt, (uint)(w.Position - start));
        byte[] packet = w.ToArray();

        _shipped = [.. EmittedWeaponDefinitionIds];

        uint[] dropped = [.. WeaponDefinitionPriority.Except(EmittedWeaponDefinitionIds)];

        Console.WriteLine(
            $"[zone] WeaponDefinitions built: {packet.Length} bytes on the wire, "
                + $"{uncompressed.Length} body bytes, "
                + $"lz4 {(Lz4CompressedBlock ? "ON (8-byte header)" : "OFF — the client will not parse this")}"
                + $"; {EmittedWeaponDefinitionIds.Length} weapon def(s) "
                + $"[{string.Join(",", EmittedWeaponDefinitionIds)}] @ {WeaponDefEntryBytes} B each, "
                + $"sharing fire group {FireGroupId} / fire mode {FireModeId}"
                + (dropped.Length == 0
                    ? string.Empty
                    : $"; ⚠️ {dropped.Length} id(s) DROPPED to stay under the client's "
                        + $"{ClientInflateBufferBytes}-byte inflate buffer "
                        + $"[{string.Join(",", dropped)}] — an item whose PARAM1 is one of these "
                        + "will fail CreateItem and desync the client's item manager, so the "
                        + "inventory gate must keep refusing them"));

        return packet;
    }

    private static void WriteDefinitions(PacketWriter w)
    {
        // weapon_defs count, then one entry per shipped weapon. EVERY entry shares fire group 6
        // and fire mode 8: the client's CreateItem lookup only needs the weapon_defs hash to
        // contain the id (FUN_14049dfb0 -> mgr+0x60+(id&0xff)*8, match on entry+0xf0), and giving
        // each gun its own ~700-byte fire mode would blow the client's inflate buffer for the
        // sake of numbers this server does not yet use.
        uint[] ids = EmittedWeaponDefinitionIds;
        w.WriteUInt32((uint)ids.Length);      // weapon_defs count

        foreach (uint id in ids)
        {
            WriteWeaponDef(
                w,
                id,
                ClipSizeFor(id),
                CuratedAnimSetName,
                CuratedClipModelName,
                CuratedReloadWeaponBone,
                CuratedReloadCharacterBone);
        }

        w.WriteUInt32(1);                     // fire_group_defs count
  w.WriteUInt32(FireGroupId);         // id3
  w.WriteUInt32(FireGroupId);         // id4
        w.WriteUInt32(1);                     // fire_mode_list count
  w.WriteUInt32(FireModeId);          // fire_mode_1
  w.WriteUInt8(0);                    // flags2
  w.WriteUInt32(0);                   // chamber_duration_ms
  w.WriteUInt32(0);                   // image_set_override
  w.WriteUInt32(0);                   // transition_duration_ms
  w.WriteUInt32(0);                   // anim_actor_slot_override
  w.WriteUInt32(0);                   // deployable_id
  w.WriteUInt32(0);                   // spin_up_time_ms
  w.WriteUInt32(0);                   // spin_up_movement_modifier
  w.WriteUInt32(0);                   // spin_up_turn_rate_modifier
  w.WriteUInt32(0);                   // spool_up_time_ms
  w.WriteUInt32(0);                   // spool_up_initial_refire_ms

        // FIRE MODE DEF — the field set the client's DATA parser FUN_140a13a30 reads, extracted
        // mechanically from its bounds-check anchors (out/firemode_chain_20260814.c, 2026-08-14).
        // TWO corrections vs the earlier (2026-08-13) reading, and this is why weapon 6 never
        // registered — a short entry desyncs the fire_mode_defs array and the weapon drops:
        //
        //   1. SIX consecutive u16 at dests +0x18,+0x1c,+0x20,+0x24,+0x28,+0x30 —
        //      fire_duration_ms, fire_cooldown_duration_ms, refire_time_ms, FIRE_DELAY_MS,
        //      auto_fire_time_ms, cook_time_ms. The C# writer had FIVE; FIRE_DELAY_MS (+0x24) was
        //      missing, leaving the entry 2 bytes short. RESTORED below.
        //   2. THIRTEEN consecutive 4-byte fields at +0x58..+0x88 (pellet_spread .. unkRefFloat1,
        //      with the out-of-order +0x6c/+0x68 pair that caused the 08-13 miscount to 12).
        //      unkRefFloat1 (+0x88) is REAL and STAYS. (The earlier "remove the 13th field"
        //      instruction — csharp-port-plan §4 and 01-protocol-opcode-authority §2.5 — is the
        //      stale reading; it would leave the entry 6 bytes short. Do NOT re-remove it.)
        w.WriteUInt32(1);                     // fire_mode_defs count
  w.WriteUInt32(FireModeId);          // id5
  w.WriteUInt32(FireModeId);          // id6
  w.WriteUInt8(80);                   // flag1
  w.WriteUInt8(16);                   // flag2
  w.WriteUInt8(96);                   // flag3
  w.WriteUInt8(0);                    // type
  w.WriteUInt32(1429);                // ammo_item_id
  w.WriteUInt8(0);                    // ammo_slot
  w.WriteUInt8(1);                    // burst_count
  w.WriteUInt16(0);                   // fire_duration_ms
  w.WriteUInt16(0);                   // fire_cooldown_duration_ms
  w.WriteUInt16(120);                 // refire_time_ms
  w.WriteUInt16(0);                   // fire_delay_ms — the missing field; see block comment below
  w.WriteUInt16(0);                   // auto_fire_time_ms
  w.WriteUInt16(0);                   // cook_time_ms
  w.WriteSingle(100f);                // range
  w.WriteUInt8(1);                    // ammo_per_shot
  w.WriteUInt16(2800);                // reload_time_ms
  w.WriteUInt16(0);                   // reload_chamber_time_ms
  w.WriteUInt16(0);                   // reload_ammo_fill_time_ms
  w.WriteUInt16(0);                   // reload_loop_start_time_ms
  w.WriteUInt16(0);                   // reload_loop_end_time_ms
  w.WriteUInt8(0);                    // pellets_per_shot
  w.WriteSingle(0f);                  // pellet_spread
  w.WriteSingle(0f);                  // cof_recoil
  w.WriteSingle(1f);                  // cof_scalar
  w.WriteSingle(0f);                  // cof_scalar_moving
  w.WriteSingle(0f);                  // cof_override
  w.WriteSingle(0f);                  // recoil_angle_min
  w.WriteSingle(0f);                  // recoil_angle_max
  w.WriteSingle(0f);                  // recoil_horizontal_tolerance
  w.WriteSingle(0f);                  // recoil_horizontal_min
  w.WriteSingle(0f);                  // recoil_horizontal_max
  w.WriteSingle(0f);                  // recoil_magnitude_min
  w.WriteSingle(0f);                  // recoil_magnitude_max
  w.WriteSingle(0f);                  // unkRefFloat1
  w.WriteUInt16(0);                   // recoil_recovery_delay_ms
  w.WriteSingle(0f);                  // recoil_recovery_rate
  w.WriteSingle(0f);                  // recoil_recovery_acceleration
  w.WriteUInt8(0);                    // recoil_shots_at_min_magnitude
  w.WriteSingle(0f);                  // recoil_max_total_magnitude
  w.WriteSingle(0f);                  // recoil_increase
  w.WriteSingle(0f);                  // recoil_increase_crouched
  w.WriteSingle(0f);                  // recoil_first_shot_modifier
  w.WriteSingle(0f);                  // recoil_horizontal_min_increase
  w.WriteSingle(0f);                  // recoil_horizontal_max_increase
  w.WriteUInt16(40);                  // fire_detect_range
  w.WriteSingle(3f);                  // effect_group
  w.WriteSingle(1f);                  // player_state_group_id
  w.WriteSingle(1f);                  // movement_modifier
  w.WriteSingle(1f);                  // turn_modifier
  w.WriteSingle(0f);                  // lock_on_icon_id
  w.WriteSingle(0f);                  // lock_on_angle
  w.WriteSingle(0f);                  // lock_on_radius
  w.WriteSingle(0f);                  // lock_on_range
  w.WriteSingle(0f);                  // lock_on_range_close
  w.WriteSingle(0f);                  // lock_on_range_far
  w.WriteUInt16(0);                   // lock_on_acquire_time_ms
  w.WriteUInt16(0);                   // lock_on_acquire_time_close_ms
  w.WriteUInt16(0);                   // lock_on_acquire_time_far_ms
  w.WriteUInt16(0);                   // lock_on_lose_time_ms
  w.WriteSingle(1f);                  // default_zoom
  w.WriteSingle(0f);                  // fp_offset_x
  w.WriteSingle(0f);                  // fp_offset_y
  w.WriteSingle(0f);                  // fp_offset_z
  w.WriteUInt8(5);                    // reticle_id
  w.WriteUInt8(0);                    // full_screen_effect
  w.WriteUInt32(0);                   // heat_per_shot
  w.WriteUInt32(0);                   // heat_threshold
  w.WriteUInt16(0);                   // heat_recovery_delay_ms
  w.WriteSingle(0f);                  // sway_amplitude_x
  w.WriteSingle(0f);                  // sway_amplitude_y
  w.WriteSingle(0f);                  // sway_period_x
  w.WriteSingle(0f);                  // sway_period_y
  w.WriteSingle(0f);                  // sway_initial_y_offset
  w.WriteSingle(0f);                  // arms_fov_scalar
  w.WriteSingle(0f);                  // anim_kick_magnitude
  w.WriteSingle(0f);                  // anim_recoil_magnitude
  w.WriteUInt32(0);                   // description_id
  w.WriteUInt32(0);                   // indirect_effect
  w.WriteSingle(0f);                  // bullet_arc_kick_angle
  w.WriteSingle(0f);                  // projectile_speed_override
  w.WriteUInt32(0);                   // inherit_from_id
  w.WriteSingle(0f);                  // inherit_from_charge_power
  w.WriteUInt32(0);                   // hud_image_id
  w.WriteUInt32(0);                   // target_requirement
  w.WriteUInt32(0);                   // fire_anim_duration_ms
  w.WriteUInt8(0);                    // sequential_fire_anim_start
  w.WriteUInt8(0);                    // sequential_fire_anim_count
  w.WriteSingle(0f);                  // cylof_recoil
  w.WriteSingle(0f);                  // cylof_scalar
  w.WriteSingle(0f);                  // cylof_scalar_moving
  w.WriteSingle(0f);                  // cylof_override
  w.WriteUInt32(0);                   // melee_composite_effect_id
  w.WriteUInt32(0);                   // melee_ability_id
  w.WriteSingle(0f);                  // sway_crouch_scalar
  w.WriteSingle(0f);                  // sway_prone_scalar
  w.WriteSingle(0f);                  // launch_pitch_additive_degrees
  w.WriteBool(false);                 // tp_force_camera_overrides
  w.WriteSingle(0f);                  // tp_camera_look_offset_x
  w.WriteSingle(0f);                  // tp_camera_look_offset_y
  w.WriteSingle(0f);                  // tp_camera_look_offset_z
  w.WriteSingle(0f);                  // tp_camera_position_offset_x
  w.WriteSingle(0f);                  // tp_camera_position_offset_y
  w.WriteSingle(0f);                  // tp_camera_position_offset_z
  w.WriteSingle(0f);                  // tp_camera_fov
  w.WriteBool(false);                 // fp_force_camera_overrides
  w.WriteSingle(0f);                  // tp_extra_lead_from_pitch_a
  w.WriteSingle(0f);                  // tp_extra_lead_from_pitch_b
  w.WriteSingle(0f);                  // tp_extra_lead_pitch_a
  w.WriteSingle(0f);                  // tp_extra_lead_pitch_b
  w.WriteSingle(0f);                  // tp_extra_height_from_pitch_a
  w.WriteSingle(0f);                  // tp_extra_height_from_pitch_b
  w.WriteSingle(0f);                  // tp_extra_height_pitch_a
  w.WriteSingle(0f);                  // tp_extra_height_pitch_b
  w.WriteSingle(0f);                  // fp_camera_fov
  w.WriteSingle(0f);                  // tp_cr_camera_look_offset_x
  w.WriteSingle(0f);                  // tp_cr_camera_look_offset_y
  w.WriteSingle(0f);                  // tp_cr_camera_look_offset_z
  w.WriteSingle(0f);                  // tp_cr_camera_position_offset_x
  w.WriteSingle(0f);                  // tp_cr_camera_position_offset_y
  w.WriteSingle(0f);                  // tp_cr_camera_position_offset_z
  w.WriteSingle(0f);                  // tp_pr_camera_look_offset_x
  w.WriteSingle(0f);                  // tp_pr_camera_look_offset_y
  w.WriteSingle(0f);                  // tp_pr_camera_look_offset_z
  w.WriteSingle(0f);                  // tp_pr_camera_position_offset_x
  w.WriteSingle(0f);                  // tp_pr_camera_position_offset_y
  w.WriteSingle(0f);                  // tp_pr_camera_position_offset_z
  w.WriteSingle(0f);                  // tp_cr_extra_lead_from_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_lead_from_pitch_b
  w.WriteSingle(0f);                  // tp_cr_extra_lead_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_lead_pitch_b
  w.WriteSingle(0f);                  // tp_cr_extra_height_from_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_height_from_pitch_b
  w.WriteSingle(0f);                  // tp_cr_extra_height_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_height_pitch_b
  w.WriteSingle(0f);                  // tp_pr_extra_lead_from_pitch_a
  w.WriteSingle(0f);                  // tp_pr_extra_lead_from_pitch_b
  w.WriteSingle(0f);                  // tp_pr_extra_lead_pitch_a
  w.WriteSingle(0f);                  // tp_pr_extra_lead_pitch_b
  w.WriteSingle(0f);                  // tp_pr_extra_height_from_pitch_a
  w.WriteSingle(0f);                  // tp_pr_extra_height_from_pitch_b
  w.WriteSingle(0f);                  // tp_pr_extra_height_pitch_a
  w.WriteSingle(0f);                  // tp_pr_extra_height_pitch_b
  w.WriteSingle(0f);                  // tp_camera_distance
  w.WriteSingle(0f);                  // tp_cr_camera_distance
  w.WriteSingle(0f);                  // tp_pr_camera_distance
  w.WriteSingle(0f);                  // tp_cr_camera_fov
  w.WriteSingle(0f);                  // tp_pr_camera_fov
  w.WriteSingle(0f);                  // fp_cr_camera_fov
  w.WriteSingle(0f);                  // fp_pr_camera_fov
  w.WriteBool(false);                 // force_fp_scope
  w.WriteUInt32(0);                   // aim_assist_config
  w.WriteBool(false);                 // allow_depth_adjustment
  w.WriteSingle(0f);                  // tp_extra_draw_from_pitch_a
  w.WriteSingle(0f);                  // tp_extra_draw_from_pitch_b
  w.WriteSingle(0f);                  // tp_extra_draw_pitch_a
  w.WriteSingle(0f);                  // tp_extra_draw_pitch_b
  w.WriteSingle(0f);                  // tp_cr_extra_draw_from_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_draw_from_pitch_b
  w.WriteSingle(0f);                  // tp_cr_extra_draw_pitch_a
  w.WriteSingle(0f);                  // tp_cr_extra_draw_pitch_b
  w.WriteSingle(0f);                  // tp_camera_pos_offset_y_mov
  w.WriteSingle(0f);                  // tp_camera_look_offset_y_mov
  w.WriteSingle(0f);                  // tp_cr_camera_pos_offset_y_mov
  w.WriteSingle(0f);                  // tp_cr_camera_look_offset_y_mov
  w.WriteBool(false);                 // tp_allow_move_heights
  w.WriteUInt32(0);                   // unkRefDword1

        // player_state_group_defs — fire mode 8 names PLAYER_STATE_GROUP_ID 1, so an empty list
        // here leaves a dangling reference. Still empty for THIS run: the question under test is
        // whether weapon 6 registers at all, and adding a second unproven structure at the same
        // time would confound it. This is the first thing to add if it still does not.
        w.WriteUInt32(0);                     // player_state_group_defs count
        w.WriteUInt32(0);                     // fire_mode_projectile_mapping_data count
        w.WriteUInt32(0);                     // aim_assist_defs count
    }

    /// <summary>
    /// ONE <c>weapon_defs</c> entry. Extracted verbatim from the single hard-coded entry this
    /// file carried before round 21 — the field order and every constant are unchanged, so
    /// weapon 6 still serialises to exactly the bytes twenty-plus sessions accepted. The only
    /// things a caller may vary are the id, the magazine size and the four strings, because
    /// those are the only fields that differ between the guns this server can hand out and
    /// everything else is shared through fire group 6 / fire mode 8.
    /// </summary>
    private static void WriteWeaponDef(
        PacketWriter w,
        uint weaponId,
        uint clipSize,
        string animSetName,
        string clipModelName,
        string reloadWeaponBone,
        string reloadCharacterBone)
    {
        w.WriteUInt32(weaponId);            // id1
        w.WriteUInt32(weaponId);            // id2
        w.WriteUInt32(1);                   // weapon_group_id
        w.WriteUInt8(16);                   // flags1
        w.WriteUInt32(150);                 // equip_ms
        w.WriteUInt32(150);                 // unequip_ms
        w.WriteUInt32(0);                   // from_passive_ms
        w.WriteUInt32(0);                   // to_passive_ms
        w.WriteUInt32(0);                   // xp_category
        w.WriteUInt32(266);                 // to_iron_sights_ms
        w.WriteUInt32(266);                 // from_iron_sights_ms
        w.WriteUInt32(266);                 // to_iron_sights_anim_ms
        w.WriteUInt32(266);                 // from_iron_sights_anim_ms
        w.WriteUInt32(300);                 // sprint_recovery_ms
        w.WriteUInt32(0);                   // next_use_delay_msec
        w.WriteSingle(1f);                  // turn_rate_modifier
        w.WriteSingle(1f);                  // movement_speed_modifier
        w.WriteUInt32(0);                   // propulsion_type
        w.WriteUInt32(0);                   // heat_bleed_off_rate
        w.WriteUInt32(0);                   // heat_capacity
        w.WriteUInt32(0);                   // overheat_penalty_ms
        w.WriteUInt32(0);                   // range_string_id
        w.WriteUInt32(0);                   // melee_detect_width
        w.WriteUInt32(0);                   // melee_detect_height
        w.WriteString(animSetName);         // anim_set_name
        w.WriteUInt32(0);                   // vehicle_fp_camera_id
        w.WriteUInt32(0);                   // vehicle_tp_camera_id
        w.WriteUInt32(0);                   // overheat_effect_id
        w.WriteSingle(-85f);                // min_pitch
        w.WriteSingle(85f);                 // max_pitch
        w.WriteUInt32(4158717999);         // audio_game_object
        w.WriteUInt32(1);                     // ammo_slots count
        w.WriteUInt32(1);                   // ammo_id
        w.WriteUInt32(clipSize);            // clip_size
        w.WriteUInt32(9999);                // capacity
        w.WriteBool(true);                  // start_empty
        w.WriteUInt32(60);                  // refill_ammo_per_tick
        w.WriteUInt32(0);                   // refill_ammo_delay_ms
        w.WriteUInt32(0);                   // clip_attachment_slot
        w.WriteString(clipModelName);       // clip_model_name
        w.WriteString(reloadWeaponBone);    // reload_weapon_bone
        w.WriteString(reloadCharacterBone); // reload_character_bone
        w.WriteUInt32(1);                     // fire_groups count
        w.WriteUInt32(FireGroupId);         // fire_group_id
    }
}
