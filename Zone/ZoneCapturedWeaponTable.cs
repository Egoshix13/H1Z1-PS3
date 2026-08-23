using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// ROUND 33 (<c>r33-weapons</c>) — <b>the reference implementation's ReferenceData.WeaponDefinitions, byte for
/// byte</b>, and the schema READER that lets this server read a table it did not write.
///
/// <para>
/// <b>The user's report:</b> "the reference's firing is more accurate than mine". The client has no weapon
/// table of its own (see <see cref="ZoneWeaponDefinitions"/>'s header: there is no
/// <c>WeaponDefinitions.txt</c> in the 2017 packs and <c>FireModeDisplayStats.txt</c> ships with
/// its damage columns zeroed) — cone of fire, recoil, refire time, pellet count and range ALL
/// arrive over <c>0x17 0x04</c>. So the difference in feel between the reference server and ours is, in
/// its entirety, the difference between these two packets.
/// </para>
///
/// <para>
/// <b>What the diff showed</b> (full table in
/// <c>research/wave20260822-r33\weapons-report.md</c>; both bodies parse to the last byte
/// with the SAME 1087 schema, so this is a data difference, not a layout one):
/// </para>
/// <list type="bullet">
/// <item>the AR-15's hip-fire mode (fire mode 8) has <c>COF_RECOIL 0.38</c> and
///   <c>COF_SCALAR_MOVING 3.5</c> on ours and <c>0.0</c> / <c>1.0</c> on the reference's — i.e. our crosshair
///   blooms 0.38 per shot and triples while walking, the reference's does neither;</item>
/// <item>the AK-47 (fire mode 78): <c>COF_RECOIL 0.6</c> ours vs <c>0.28</c> the reference's,
///   <c>COF_SCALAR_MOVING 3.0</c> vs <c>1.0</c>;</item>
/// <item>the pump shotgun fires <b>12</b> pellets on ours and <b>8</b> on the reference's — which is also the
///   retail PS3 number (<c>docs\retail-ps3\00-SPEC.md</c>, recorded there as a known mismatch);</item>
/// <item>the .44 Magnum: ours <c>REFIRE_TIME_MS 450</c>, the reference's <c>120</c> with a
///   <c>FIRE_COOLDOWN_DURATION_MS 450</c> instead;</item>
/// <item>97 of the 126 shared weapon rows and 67 of the 300 shared fire modes differ somewhere.</item>
/// </list>
///
/// <para>
/// <b>Why the whole packet and not a patch.</b> Every field this file could patch by hand is a
/// field somebody would have to re-derive later; the reference's 41,281 bytes are a byte source at the top of
/// the authority ladder (a live server this exact client shoots straight on). Shipping them
/// verbatim is both the smallest change and the most defensible one — and it costs nothing,
/// because the reference table stays in the tree as the OFF row.
/// </para>
///
/// <para>
/// <b>Provenance.</b> <c>Data\capturedWeaponDefinitions.bin</c> is the packet as it left the reference's
/// server, taken from <c>research/ingest-admin-20260822-part1\packets_1119_53544.log</c>
/// line 10 (match, udp/1119 sess 53544, +179 ms). The same md5 appears in
/// <c>packets_1118_53809.log</c> line 11 and <c>packets_1118_62892.log</c> line 26 — the two menu
/// sessions — so all three of the reference sessions send an identical table.
/// </para>
/// </summary>
internal static partial class ZoneWeaponDefinitions
{
    /// <summary>
    /// <b>OFF-SWITCH — the round-33 headline.</b> True (default, = the reference implementation's behaviour): the
    /// <c>0x17 0x04</c> on the wire is the captured packet, byte for byte, and every server-side
    /// join (<see cref="Rows"/>, <see cref="ShippedWeaponDefinitionIds"/>) reads the reference's rows. False:
    /// the round-22 path — our own LZ4 re-pack of the TS-1087 reference's table
    /// (<see cref="ReferenceWeaponTable"/>), unchanged and still asserted by
    /// <c>--selftest-weapondefs</c>.
    ///
    /// <para>
    /// This is the one-variable revert for "shooting changed and I do not like it": flip it to
    /// false, rebuild, and the wire returns to the exact 40,125-byte packet main shipped.
    /// </para>
    /// </summary>
    internal const bool CapturedWeaponTable = true;

    /// <summary>the captured packet, as captured. Not a re-pack: the LZ4 block is the reference's encoder's output and
    /// is shipped untouched, so the wire bytes are identical and not merely equivalent.</summary>
    private const string CapturedPacketAsset = "capturedWeaponDefinitions.bin";

    /// <summary>Length of the captured packet, from the pcap decode
    /// (<c>packets_1119_53544.log</c> line 10, <c>len=41281</c>).</summary>
    internal const int CapturedPacketBytes = 41_281;

    internal const string CapturedPacketMd5 = "1d1e3651dd45e5ca19b05bffced4394f";

    /// <summary>What the reference's LZ4 block inflates to. Note this is NOT the 245,432 recorded in
    /// <c>docs\ghidra-knowledge\06-weapon-container-layouts.md</c> §6.1 — that row mis-read
    /// <c>0x0003c0b8</c>; the correct decimal is 245,944, and the header u32 in the asset says
    /// so. The KB row is corrected in the round-33 report.</summary>
    internal const int CapturedBodyBytes = 245_944;

    internal const string CapturedBodyMd5 = "2a921c3f072fa3ed7e064a212dd2d382";

    /// <summary>Row counts the reference's table carries, asserted so a silently-truncated asset cannot pass.
    /// Ours (the reference) has 126 weapons and the same 147 / 300 / 59 / 234 / 16; the reference's two extra
    /// weapon rows are ids <b>0</b> and <b>1</b>, placeholder "Pistol" rows whose fire groups
    /// (0 and 1) are not defined in the reference table — harmless, and shipped as-is because a byte
    /// source is only a byte source if it is not edited.</summary>
    internal const int CapturedWeaponRows = 128;

    internal const int CapturedFireGroupRows = 147;
    internal const int CapturedFireModeRows = 300;
    internal const int CapturedPlayerStateGroupRows = 59;
    internal const int CapturedProjectileMappingRows = 234;
    internal const int CapturedAimAssistRows = 16;

    /// <summary>The parsed table, cached. Null until <see cref="TryLoadCapturedTable"/> has run;
    /// null afterwards means the asset failed a check and this server fell back.</summary>
    private static Dictionary<string, object?>? _capturedTable;

    private static bool _capturedLoadAttempted;

    private static byte[]? _capturedPacket;

    private static string? _capturedFailure;

    /// <summary>Why the reference implementation's table is not in use, or null if it is (or was never asked for).
    /// Printed at boot and by the self-test so a fallback can never be silent — the historical
    /// failure mode of this whole packet is silence.</summary>
    internal static string? CapturedTableFailure => _capturedFailure;

    // ---- loading and verifying the asset ---------------------------------------------------

    /// <summary>
    /// Loads <c>Data\capturedWeaponDefinitions.bin</c> and puts it through every check that could
    /// distinguish "the captured packet" from "a file of the right size": length, md5, the
    /// <c>17 04 | u32 byteswithlength | u32 compressed | u32 uncompressed</c> framing
    /// <c>FUN_140a1c0f0</c> reads, the inflate, the inflated body's md5, a parse that must consume
    /// the body to its last byte, and a re-pack that must reproduce the body exactly. The last
    /// two matter because the SERVER-side joins read the parsed rows: if the reader is wrong,
    /// the wire is still right but <c>ZoneCombatWeapons</c> silently gets nonsense.
    /// </summary>
    private static bool TryLoadCapturedTable()
    {
        if (_capturedLoadAttempted)
        {
            return _capturedTable is not null;
        }

        _capturedLoadAttempted = true;

        try
        {
            byte[] packet = File.ReadAllBytes(AssetPath(CapturedPacketAsset));

            if (packet.Length != CapturedPacketBytes)
            {
                return CapturedFail($"asset is {packet.Length} B, the captured packet is {CapturedPacketBytes} B");
            }

            string packetMd5 = Convert.ToHexString(MD5.HashData(packet)).ToLowerInvariant();

            if (packetMd5 != CapturedPacketMd5)
            {
                return CapturedFail($"asset md5 {packetMd5} is not the reference's {CapturedPacketMd5}");
            }

            if (packet[0] != 0x17 || packet[1] != 0x04)
            {
                return CapturedFail($"asset does not start 17 04 ({packet[0]:x2} {packet[1]:x2})");
            }

            uint withLength = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(2));
            uint compressed = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(6));
            uint uncompressed = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(10));

            if (withLength != packet.Length - 6 || compressed != packet.Length - 14)
            {
                return CapturedFail(
                    $"framing is byteswithlength {withLength} / compressed {compressed} for a "
                        + $"{packet.Length}-byte packet");
            }

            if (uncompressed != CapturedBodyBytes)
            {
                return CapturedFail(
                    $"header says the body inflates to {uncompressed}, not {CapturedBodyBytes}");
            }

            byte[] body = Lz4Block.Decompress(packet.AsSpan(14), (int)uncompressed);
            string bodyMd5 = Convert.ToHexString(MD5.HashData(body)).ToLowerInvariant();

            if (bodyMd5 != CapturedBodyMd5)
            {
                return CapturedFail($"the block inflates to md5 {bodyMd5}, not {CapturedBodyMd5}");
            }

            if (!TryLoadReferenceTable() || _schema is null)
            {
                return CapturedFail("the 1087 schema (Data\\weaponDefinitionSchema.json) did not load");
            }

            int position = 0;
            Dictionary<string, object?> table = ReadSchemaFields(body, ref position, _schema);

            if (position != body.Length)
            {
                return CapturedFail(
                    $"the 1087 schema consumed {position} of {body.Length} body bytes — the reference's table "
                        + "is not the layout we think it is");
            }

            // Lossless-read proof: pack what we just read with the writer that already reproduces
            // the reference's own packer, and demand the original bytes back.
            var repack = new PacketWriter(body.Length + 4096);
            WriteParsedFields(repack, _schema, table);
            byte[] roundTrip = repack.ToArray();

            if (!roundTrip.AsSpan().SequenceEqual(body))
            {
                return CapturedFail(
                    $"re-packing the parsed table produced {roundTrip.Length} B that differ from "
                        + "the reference's body — the reader is lossy, so the server-side joins cannot be trusted");
            }

            _capturedTable = table;
            _capturedPacket = packet;
            return true;
        }
        catch (Exception e)
        {
            return CapturedFail($"{e.GetType().Name}: {e.Message}");
        }
    }

    private static bool CapturedFail(string why)
    {
        _capturedFailure = why;
        _capturedTable = null;
        _capturedPacket = null;

        Console.WriteLine(
            $"[zone] ⚠️ WeaponDefinitions: the reference implementation's captured table was REFUSED ({why}) — "
                + "falling back to the TS-1087 reference table. Shooting will feel like main did, "
                + "not like the reference server.");

        return false;
    }

    /// <summary>the captured packet, or null if the asset failed a check.</summary>
    private static byte[]? BuildCapturedPacket()
    {
        if (!TryLoadCapturedTable() || _capturedPacket is null || _capturedTable is null)
        {
            return null;
        }

        _shipped = [.. Rows.Keys];

        Console.WriteLine(
            $"[WEAPONDEFS] CapturedWeaponTable=ON — shipping the captured 0x17 04 verbatim: "
                + $"{_capturedPacket.Length} B on the wire (md5 {CapturedPacketMd5}), {CapturedBodyBytes} "
                + $"body bytes (md5 {CapturedBodyMd5}), {CapturedWeaponRows} weapon def(s), "
                + $"{CapturedFireGroupRows} fire group(s), {CapturedFireModeRows} fire mode(s), "
                + $"{CapturedPlayerStateGroupRows} player-state group(s). Source: "
                + "out\\ingest-admin-20260822-part1\\packets_1119_53544.log line 10 (identical in "
                + "both menu sessions). Spread/recoil/fire-rate/pellets are now the reference's.");

        Console.WriteLine(
            "[WEAPONDEFS] accuracy deltas vs the reference table this replaces: AR-15 (def 6) "
                + "COF_RECOIL 0.38->0.00 and COF_SCALAR_MOVING 3.5->1.0; AK-47 (def 1405) "
                + "COF_RECOIL 0.60->0.28 and COF_SCALAR_MOVING 3.0->1.0; pump shotgun (def 1374) "
                + "PELLETS_PER_SHOT 12->8; .44 Magnum (def 1388) REFIRE_TIME_MS 450->120 with a "
                + "450 ms FIRE_COOLDOWN. Flip ZoneWeaponDefinitions.CapturedWeaponTable to false to "
                + "revert the whole packet in one variable.");

        ZoneCombatWeapons.SelfCheck();

        return _capturedPacket;
    }

    // ---- the joins, off the reference's rows ------------------------------------------------------------

    /// <summary>
    /// The same <c>weapon -&gt; FIRE_GROUPS[0] -&gt; FIRE_MODES[0]</c> join
    /// <see cref="BuildRows"/> performs against the reference JSON, but against the parsed capture
    /// — so <c>ZoneCombatWeapons</c>, the loot tables, <c>/give</c> and the weapon tail all read
    /// the rows the CLIENT is holding rather than rows nobody sent.
    /// </summary>
    private static Dictionary<uint, WeaponTableRow> BuildRowsFromCapturedTable()
    {
        var rows = new Dictionary<uint, WeaponTableRow>();

        if (_capturedTable is null)
        {
            return rows;
        }

        var groups = new Dictionary<uint, Dictionary<string, object?>>();
        var modes = new Dictionary<uint, Dictionary<string, object?>>();

        foreach (Dictionary<string, object?> g in RowsOf(_capturedTable, "FIRE_GROUP_DEFINITIONS"))
        {
            groups[U(g, "ID")] = g;
        }

        foreach (Dictionary<string, object?> m in RowsOf(_capturedTable, "FIRE_MODE_DEFINITIONS"))
        {
            modes[U(m, "ID")] = m;
        }

        foreach (Dictionary<string, object?> weapon in RowsOf(_capturedTable, "WEAPON_DEFINITIONS"))
        {
            uint id = U(weapon, "ID");

            if (Sub(weapon, "DATA") is not Dictionary<string, object?> data)
            {
                continue;
            }

            int clip = 0;

            if (FirstRow(data, "AMMO_SLOTS") is Dictionary<string, object?> slot)
            {
                clip = (int)U(slot, "CLIP_SIZE");
            }

            string animSet = S(data, "ANIMATION_SET_NAME");

            uint fireGroupId = FirstRow(data, "FIRE_GROUPS") is Dictionary<string, object?> firstGroup
                ? U(firstGroup, "FIRE_GROUP_ID")
                : 0;

            uint ammo = 0;
            int reload = 0, refire = 0, pellets = 0;

            if (groups.TryGetValue(fireGroupId, out Dictionary<string, object?>? group)
                && Sub(group, "DATA") is Dictionary<string, object?> groupData
                && FirstRow(groupData, "FIRE_MODES") is Dictionary<string, object?> fireMode
                && modes.TryGetValue(U(fireMode, "FIRE_MODE_ID"), out Dictionary<string, object?>? mode)
                && Sub(mode, "DATA") is Dictionary<string, object?> modeOuter
                && Sub(modeOuter, "DATA") is Dictionary<string, object?> modeData)
            {
                ammo = U(modeData, "AMMO_ITEM_ID");
                reload = (int)U(modeData, "RELOAD_TIME_MS");
                refire = (int)U(modeData, "REFIRE_TIME_MS");
                pellets = (int)U(modeData, "PELLETS_PER_SHOT");
            }

            rows[id] = new WeaponTableRow(clip, ammo, reload, refire, pellets, animSet, fireGroupId);
        }

        return rows;
    }

    private static List<Dictionary<string, object?>> RowsOf(
        Dictionary<string, object?> parent, string name) =>
        parent.TryGetValue(name, out object? v) && v is List<Dictionary<string, object?>> list
            ? list
            : [];

    private static Dictionary<string, object?>? Sub(Dictionary<string, object?> parent, string name) =>
        parent.TryGetValue(name, out object? v) ? v as Dictionary<string, object?> : null;

    private static Dictionary<string, object?>? FirstRow(
        Dictionary<string, object?> parent, string name)
    {
        List<Dictionary<string, object?>> rows = RowsOf(parent, name);
        return rows.Count > 0 ? rows[0] : null;
    }

    private static uint U(Dictionary<string, object?> parent, string name) =>
        parent.TryGetValue(name, out object? v)
            ? v switch
            {
                uint u => u,
                ushort s => s,
                byte b => b,
                float f => (uint)f,
                _ => 0u,
            }
            : 0u;

    private static string S(Dictionary<string, object?> parent, string name) =>
        parent.TryGetValue(name, out object? v) && v is string s ? s : string.Empty;

    // ---- the schema reader (the inverse of WriteSchemaFields) ------------------------------

    /// <summary>
    /// <c>DataSchema.parse</c>, in C#, and the exact inverse of
    /// <see cref="WriteSchemaFields"/>: an array is a u32 count then the elements, a schema is
    /// inlined, a string is a u32 byte-length then UTF-8, a boolean is one byte. Every read is
    /// bounds-checked by the span accessors, so a malformed asset throws rather than walking off
    /// the end — and <see cref="TryLoadCapturedTable"/> turns the throw into a loud fallback.
    /// </summary>
    private static Dictionary<string, object?> ReadSchemaFields(
        byte[] b, ref int p, SchemaField[] fields)
    {
        var obj = new Dictionary<string, object?>(fields.Length);

        foreach (SchemaField f in fields)
        {
            switch (f.Type)
            {
                case "array":
                {
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
                    p += 4;
                    var list = new List<Dictionary<string, object?>>((int)Math.Min(count, 1 << 20));

                    for (uint i = 0; i < count; i++)
                    {
                        list.Add(ReadSchemaFields(b, ref p, f.Fields));
                    }

                    obj[f.Name] = list;
                    break;
                }

                case "schema":
                    obj[f.Name] = ReadSchemaFields(b, ref p, f.Fields);
                    break;

                case "uint32":
                    obj[f.Name] = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
                    p += 4;
                    break;

                case "uint16":
                    obj[f.Name] = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(p));
                    p += 2;
                    break;

                case "uint8":
                    obj[f.Name] = b[p];
                    p += 1;
                    break;

                case "float":
                    obj[f.Name] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(p));
                    p += 4;
                    break;

                case "boolean":
                    obj[f.Name] = b[p] != 0;
                    p += 1;
                    break;

                case "string":
                {
                    uint n = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(p));
                    p += 4;
                    obj[f.Name] = Encoding.UTF8.GetString(b, p, (int)n);
                    p += (int)n;
                    break;
                }

                default:
                    throw new InvalidOperationException(
                        $"WeaponDefinitions schema field '{f.Name}' has unsupported type '{f.Type}'");
            }
        }

        return obj;
    }

    /// <summary>Packs a tree produced by <see cref="ReadSchemaFields"/>. Exists only to prove the
    /// reader is lossless — nothing ships these bytes, because the captured packet ships as
    /// captured.</summary>
    private static void WriteParsedFields(
        PacketWriter w, SchemaField[] fields, Dictionary<string, object?> obj)
    {
        foreach (SchemaField f in fields)
        {
            obj.TryGetValue(f.Name, out object? value);

            switch (f.Type)
            {
                case "array":
                {
                    var list = value as List<Dictionary<string, object?>> ?? [];
                    w.WriteUInt32((uint)list.Count);

                    foreach (Dictionary<string, object?> element in list)
                    {
                        WriteParsedFields(w, f.Fields, element);
                    }

                    break;
                }

                case "schema":
                    WriteParsedFields(w, f.Fields, value as Dictionary<string, object?> ?? []);
                    break;

                case "uint32":
                    w.WriteUInt32(value is uint u ? u : 0u);
                    break;

                case "uint16":
                    w.WriteUInt16(value is ushort s ? s : (ushort)0);
                    break;

                case "uint8":
                    w.WriteUInt8(value is byte bt ? bt : (byte)0);
                    break;

                case "float":
                    w.WriteSingle(value is float fl ? fl : 0f);
                    break;

                case "boolean":
                    w.WriteBool(value is true);
                    break;

                case "string":
                    w.WriteString(value as string ?? string.Empty);
                    break;

                default:
                    throw new InvalidOperationException(
                        $"WeaponDefinitions schema field '{f.Name}' has unsupported type '{f.Type}'");
            }
        }
    }

    // ---- the ON row of --selftest-weapondefs ------------------------------------------------

    /// <summary>
    /// Assertions that only make sense when <see cref="CapturedWeaponTable"/> is ON. Returns the
    /// failures, so <see cref="SelfTest"/> can fold them into its own list. Kept here rather than
    /// in the main file so the OFF row stays exactly the round-22 test.
    /// </summary>
    private static List<string> CapturedSelfTestFailures(byte[] packet)
    {
        var failures = new List<string>();

        if (!TryLoadCapturedTable() || _capturedTable is null)
        {
            failures.Add(
                "the reference implementation's captured table did not load: " + (_capturedFailure ?? "unknown reason"));
            return failures;
        }

        string md5 = Convert.ToHexString(MD5.HashData(packet)).ToLowerInvariant();

        if (packet.Length != CapturedPacketBytes || md5 != CapturedPacketMd5)
        {
            failures.Add(
                $"the shipped packet is {packet.Length} B / md5 {md5}, not the reference's {CapturedPacketBytes} "
                    + $"B / {CapturedPacketMd5}");
        }

        (string Name, int Expected)[] counts =
        [
            ("WEAPON_DEFINITIONS", CapturedWeaponRows),
            ("FIRE_GROUP_DEFINITIONS", CapturedFireGroupRows),
            ("FIRE_MODE_DEFINITIONS", CapturedFireModeRows),
            ("PLAYER_STATE_GROUP_DEFINITIONS", CapturedPlayerStateGroupRows),
            ("FIRE_MODE_PROJECTILE_MAPPING_DATA", CapturedProjectileMappingRows),
            ("AIM_ASSIST_DEFINITIONS", CapturedAimAssistRows),
        ];

        foreach ((string name, int expected) in counts)
        {
            int actual = RowsOf(_capturedTable, name).Count;

            if (actual != expected)
            {
                failures.Add($"{name} has {actual} row(s), the captured packet carries {expected}");
            }
        }

        // The four numbers the user will feel, asserted by value so a future asset swap that
        // quietly changes the shooting cannot pass this test.
        (uint Weapon, uint Mode, string Field, float Expected)[] feel =
        [
            (6, 8, "COF_RECOIL", 0f),
            (6, 8, "COF_SCALAR_MOVING", 1f),
            (1405, 78, "COF_RECOIL", 0.28f),
            (1405, 78, "COF_SCALAR_MOVING", 1f),
        ];

        foreach ((uint weapon, uint mode, string field, float expected) in feel)
        {
            if (FireModeData(mode) is not Dictionary<string, object?> data)
            {
                failures.Add($"fire mode {mode} (weapon {weapon}) is missing from the reference's table");
                continue;
            }

            float actual = data.TryGetValue(field, out object? v) && v is float f ? f : float.NaN;

            if (Math.Abs(actual - expected) > 1e-4f)
            {
                failures.Add(
                    $"weapon {weapon} fire mode {mode} {field} is {actual}, the reference capture says {expected}");
            }
        }

        // The pellet count, because it is the one difference a player can count on a wall.
        if (Rows.TryGetValue(1374, out WeaponTableRow shotgun) && shotgun.Pellets != 8)
        {
            failures.Add($"pump shotgun (def 1374) fires {shotgun.Pellets} pellets, the reference's says 8");
        }

        return failures;
    }

    private static Dictionary<string, object?>? FireModeData(uint fireModeId)
    {
        if (_capturedTable is null)
        {
            return null;
        }

        foreach (Dictionary<string, object?> m in RowsOf(_capturedTable, "FIRE_MODE_DEFINITIONS"))
        {
            if (U(m, "ID") == fireModeId)
            {
                return Sub(m, "DATA") is Dictionary<string, object?> outer ? Sub(outer, "DATA") : null;
            }
        }

        return null;
    }
}
