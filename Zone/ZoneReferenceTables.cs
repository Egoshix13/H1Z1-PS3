using System.Security.Cryptography;
using System.Text.Json;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>
/// <b>ROUND 25 (combat-oracle) — the two reference-data tables this server never sent.</b>
///
/// <para>
/// The click-proven TS-1087 reference sends FIVE reference-data packets to this client; we sent
/// three. Its 2026-08-21 19:36 session
/// (<c>out\refsessions\20260821-193623\packets.log</c>, lines 1691-1700) has, per
/// <c>ClientIsReady</c>, in this order:
/// </para>
/// <code>
///   1701 ReferenceData.ItemClassDefinitions     3,786 B   &lt;-- WE NEVER SENT THIS
///   1703 ReferenceData.ProfileDefinitions           6 B   &lt;-- WE NEVER SENT THIS (and it is EMPTY)
///   1705 ReferenceData.ProjectileDefinitions    5,876 B   &lt;-- WE NEVER SENT THIS
///   1704 ReferenceData.WeaponDefinitions       41,296 B   (ours, same 245,500-byte body)
///   1706 ReferenceData.DynamicAppearance    1,183,658 B   (ours)
/// </code>
///
/// <para>
/// <b>ProjectileDefinitions is the one with teeth.</b> A 1087 weapon fires by walking
/// weapon definition -&gt; fire group -&gt; fire mode -&gt;
/// <c>FIRE_MODE_PROJECTILE_MAPPING_DATA</c> -&gt; <c>PROJECTILE_DEFINITION</c> id, and that last
/// hop lands in a table which, on this server, was EMPTY. The weapon definitions we already send
/// name projectile ids the client then cannot resolve — and an unresolvable projectile is exactly
/// the shape of the 19:24 failure: the client emitted <b>one</b> <c>Weapon.Weapon</c> in nine
/// minutes and never a fire packet with a gun in hand, so there was nothing for this server to
/// refuse. Nothing was rejected. The trigger never armed.
/// </para>
///
/// <para>
/// <b>ProfileDefinitions ACQUITS the profile theory.</b> The reference's <c>1703</c> is six bytes:
/// <c>17 03 00 00 00 00</c> — an EMPTY array, zero profiles. Round 24 suspected
/// <c>profiles_count 0</c> of costing us magazine state; the reference has zero profiles too, and
/// on it shooting and reloading work perfectly. Profiles are not the magazine bug.
/// </para>
///
/// <para>
/// <b>Provenance (law 1).</b> The schema is the reference's own 1087
/// <c>projectileDefinitionSchema</c> / <c>ReferenceData.ItemClassDefinitions</c> schema lifted out
/// of <c>referenceData.ts</c>; the table is the game's own datasheet
/// (<c>2016\dataSources\ServerProjectileDefinitions.json</c> and
/// <c>ServerItemClassDefinitions.json</c>, the latter re-nested into the packer's
/// <c>{ID, ITEMCLASS_DATA}</c> element shape). Packed through the same <c>DataSchema</c> walker
/// that already reproduces the weapon table, they reproduce the reference session's bytes
/// EXACTLY: 30,887 body bytes / md5 <c>50d076d9d4b09c33d696ff1b58c1f13c</c> for the projectiles
/// (verified against the session's own inflated LZ4 block), 3,784 body bytes / 84 rows for the
/// item classes. Both are asserted at build time here and again by <c>--selftest-weapondefs</c>.
/// </para>
/// </summary>
internal static partial class ZoneWeaponDefinitions
{
    private const string ProjectileSchemaAsset = "projectileDefinitionSchema.json";
    private const string ProjectileTableAsset = "projectileDefinitions.json";
    private const string ItemClassSchemaAsset = "itemClassDefinitionSchema.json";
    private const string ItemClassTableAsset = "itemClassDefinitions.json";

    /// <summary>The reference's own uncompressed ProjectileDefinitions body, taken by inflating
    /// the LZ4 block of the <c>1705</c> it sent on 2026-08-21 19:36:57 — 131 rows.</summary>
    private const int ProjectileBodyBytes = 30_887;

    private const string ProjectileBodyMd5 = "50d076d9d4b09c33d696ff1b58c1f13c";

    /// <summary>
    /// ROUND 29: the md5 of the body actually SHIPPED after the effect-id audit
    /// (<see cref="ZoneEffects.ClientKnownEffectsOnly"/>). Pinned as a constant for the same reason
    /// <see cref="ProjectileBodyMd5"/> is: so a later, unnoticed change to the audit is a loud
    /// self-test failure rather than a silent new table. The audit rewrites 15 u32 fields across 14
    /// of the 131 rows to 0, so the LENGTH is still <see cref="ProjectileBodyBytes"/>.
    /// </summary>
    private const string ProjectileAuditedBodyMd5 = "80a7a3af11041468215e8a43b25ef469";

    /// <summary>The md5 of the body BEFORE the audit — filled by the build so the self-check can
    /// state the reference parity separately from what goes on the wire.</summary>
    private static string _projectilePreAuditMd5 = string.Empty;

    /// <summary>The whole <c>1705</c> on the wire: <c>17 05</c> + 8-byte compression header +
    /// block. NOT wrapped in a <c>byteswithlength</c> the way <c>1704</c> is — the reference's
    /// schema for this packet is a bare custom packer (referenceData.ts:1130).</summary>
    private const int ProjectileWireBytes = 5_876;

    /// <summary>The reference's ItemClassDefinitions body. NOT compressed — the schema is a plain
    /// array with no custom packer, so the packet is <c>17 01</c> then the rows.</summary>
    private const int ItemClassBodyBytes = 3_784;

    private const int ItemClassWireBytes = 3_786;

    private const int ItemClassRows = 84;

    // ---- ROUND 33 (r33-weapons): the one row the reference's 1701 has and the reference's does not --------

    /// <summary>
    /// <b>OFF-SWITCH.</b> True (default, = the reference implementation's behaviour): item class <b>25082</b> is
    /// appended to <c>ReferenceData.ItemClassDefinitions</c>, making the packet
    /// <see cref="CapturedItemClassWireBytes"/> bytes / <see cref="CapturedItemClassRows"/> rows and
    /// byte-identical to the reference's. False: the reference's 3,786-byte / 84-row packet, unchanged.
    ///
    /// <para>
    /// <b>Evidence.</b> The 2026-08-22 admin capture's <c>17 01</c> is 3,831 B
    /// (<c>out\ingest-admin-20260822-part1\packets_1119_53544.log</c> line 1685, md5
    /// <c>3e03c7b96b60b0cf8c6e32fa2ff99467</c>; identical in <c>packets_1118_62892.log</c> line
    /// 145) against our 3,786. Parsed with the same 1087 <c>ItemClassDefinitions</c> schema, the
    /// two tables agree on all 84 shared rows field for field and the reference's carries ONE extra, appended
    /// last: <c>{ID 25082, NAME_ID 15830, ICON_ID 1}</c>, every other column 0.
    /// </para>
    /// <para>
    /// <b>Why it is worth the 45 bytes.</b> 25082 is the client's HOODIE item-class group
    /// (<c>ItemClassMappings.txt</c>; see <c>ZoneQuickSlots.MappedClasses</c>' census, which names
    /// it as one of the 17 mapping classes). It moves no loadout slot, so this cannot change
    /// placement — but a class id that the client's own sheets reference and this packet does not
    /// define is precisely the shape of the wardrobe tile defects rounds 27-29 kept chasing, and
    /// the reference server defines it. Adding a row the reference wire carries can only bring us closer to him.
    /// </para>
    /// </summary>
    private const bool CapturedItemClassRow25082 = true;

    private const int CapturedItemClassRows = 85;

    private const int CapturedItemClassBodyBytes = 3_829;

    private const int CapturedItemClassWireBytes = 3_831;

    private const string CapturedItemClassPacketMd5 = "3e03c7b96b60b0cf8c6e32fa2ff99467";

    /// <summary>the reference's extra row, in the same <c>{ID, ITEMCLASS_DATA}</c> element shape the table
    /// asset uses. Every column absent from this object takes the schema default (0), which is
    /// what the reference's row carries.</summary>
    private const string CapturedItemClassExtraRow =
        """{"ID":25082,"ITEMCLASS_DATA":{"ID":25082,"NAME_ID":15830,"ICON_ID":1}}""";

    private static byte[]? _projectilePacket;
    private static byte[]? _itemClassPacket;
    private static byte[]? _profilePacket;

    /// <summary>
    /// <c>ReferenceData.ProjectileDefinitions</c> (<c>0x17 0x05</c>) — 5,876 bytes, the table
    /// every fired round resolves through. Empty array if the assets are missing or the body does
    /// not reproduce the reference's, in which case nothing is sent.
    /// </summary>
    public static byte[] ProjectileDefinitions() => _projectilePacket ??= BuildProjectilePacket();

    /// <summary><c>ReferenceData.ItemClassDefinitions</c> (<c>0x17 0x01</c>) — 3,786 bytes,
    /// uncompressed, 84 rows.</summary>
    public static byte[] ItemClassDefinitions() => _itemClassPacket ??= BuildItemClassPacket();

    /// <summary>
    /// <c>ReferenceData.ProfileDefinitions</c> (<c>0x17 0x03</c>) — the reference's own six bytes,
    /// an EMPTY array. Sent because the reference sends it, not because it carries anything.
    /// </summary>
    public static byte[] ProfileDefinitions() =>
        _profilePacket ??= [0x17, 0x03, 0x00, 0x00, 0x00, 0x00];

    /// <summary>
    /// The three tables as one list, in the reference's own order (ItemClass -&gt; Profile -&gt;
    /// Projectile). A table that failed its own check is DROPPED rather than sent broken.
    /// </summary>
    public static List<byte[]> ReferenceTables()
    {
        var list = new List<byte[]>(2);

        // ProfileDefinitions is deliberately NOT in this list. Round 25's inventory-oracle landed
        // it on main first (ZoneLoadout.ProfileDefinitions, sent from the ClientIsReady reply,
        // which is where the reference sends it) and the two writers agree byte for byte. It stays
        // here as a builder so the self-check can keep asserting those six bytes, but it is sent
        // once, from there.
        foreach (byte[] packet in new[] { ItemClassDefinitions(), ProjectileDefinitions() })
        {
            if (packet.Length > 0)
            {
                list.Add(packet);
            }
        }

        return list;
    }

    private static byte[]? BuildBodyFrom(string schemaAsset, string tableAsset, out string what) =>
        BuildBodyFrom(schemaAsset, tableAsset, null, out what);

    /// <summary>
    /// Pack one reference table. <paramref name="tableOverride"/> lets a caller supply an already
    /// parsed, already edited copy of the table instead of the file on disk — round 29 uses it to
    /// pack the effect-id-audited projectile table AFTER the untouched one has proved its md5
    /// against the reference's own session bytes.
    /// </summary>
    private static byte[]? BuildBodyFrom(
        string schemaAsset, string tableAsset, JsonDocument? tableOverride, out string what)
    {
        what = $"Data\\{schemaAsset} + Data\\{tableAsset}";

        try
        {
            // NOT `using`, for the same reason TryLoadReferenceTable does not dispose its two
            // documents: every schema default is a JsonElement pointing INTO the schema document
            // and every value read out of the table points into the table document. Both live as
            // long as the process, which is correct — they are the reference table.
            JsonDocument schemaDoc = JsonDocument.Parse(File.ReadAllBytes(AssetPath(schemaAsset)));
            JsonDocument tableDoc =
                tableOverride ?? JsonDocument.Parse(File.ReadAllBytes(AssetPath(tableAsset)));

            SchemaField[] schema = ParseSchema(schemaDoc.RootElement);

            var body = new PacketWriter(64 * 1024);
            WriteSchemaFields(body, schema, tableDoc.RootElement);
            return body.ToArray();
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[zone] WARN {what} could not be packed ({e.GetType().Name}: {e.Message}) — the "
                    + "packet will not be sent.");
            return null;
        }
    }

    private static byte[] BuildProjectilePacket()
    {
        byte[]? uncompressed =
            BuildBodyFrom(ProjectileSchemaAsset, ProjectileTableAsset, out string what);

        if (uncompressed is null)
        {
            return [];
        }

        string md5 = Convert.ToHexString(MD5.HashData(uncompressed)).ToLowerInvariant();
        _projectilePreAuditMd5 = md5;

        if (uncompressed.Length != ProjectileBodyBytes || md5 != ProjectileBodyMd5)
        {
            Console.WriteLine(
                $"[zone] WARN ProjectileDefinitions body is {uncompressed.Length} B / md5 {md5}, "
                    + $"but the reference server's own session bytes inflate to "
                    + $"{ProjectileBodyBytes} B / md5 {ProjectileBodyMd5}. NOT SENDING {what} — a "
                    + "projectile table nobody has checked is how a gun silently refuses to fire.");
            return [];
        }

        // ---- ROUND 29 (r29-sky-effects): the effect-id audit ------------------------------------
        //
        // ORDER MATTERS. The md5 gate above has already proved that this server packs the
        // reference's own 131 rows byte-for-byte; that parity proof is not weakened by anything
        // below, it is a precondition of it. ONLY THEN is the table re-packed with the composite
        // effect ids this client build cannot resolve zeroed out.
        //
        // Those ids are the whole of the "Failed to QueueCompositeEffectAtLocation due to missing
        // effect definition for Id #N" flood: TRACER_EFFECT_ID 5836 (rifles, 13 rows), 5840
        // (shotgun) and FP_TRACER_EFFECT_ID 5904 (the same shotgun row, which is why the client
        // logs 5840 and 5904 in pairs). See ZoneEffects for the two-log proof. 0 is this table's
        // own "no effect" value — 96 of the 131 rows already ship 0 in these columns — so the
        // client's reader handles the replacement value on this exact table every boot.
        //
        // THE COST, stated plainly: a fired round draws no tracer. It drew none before either —
        // the lookup failed and the client logged it — so nothing visible is lost; what is lost is
        // byte-parity with the reference's ProjectileDefinitions body. That is the sanctioned dump
        // delta in the report. ZoneEffects.ClientKnownEffectsOnly=false restores the reference's exact bytes.
        var audit = ZoneEffects.SanitiseProjectileTable(
            File.ReadAllBytes(AssetPath(ProjectileTableAsset)));

        if (audit is { } patched)
        {
            byte[]? audited = BuildBodyFrom(
                ProjectileSchemaAsset, ProjectileTableAsset, patched.Table, out _);

            if (audited is null || audited.Length != uncompressed.Length)
            {
                Console.WriteLine(
                    $"[FX] ⚠️ the audited ProjectileDefinitions body is "
                        + $"{(audited is null ? "unpackable" : $"{audited.Length} B")}, not the "
                        + $"{uncompressed.Length} B the untouched table packs to. A u32 rewrite "
                        + "cannot change the length, so something else moved — SHIPPING THE "
                        + "REFERENCE'S BYTES UNALTERED and leaving the effect ids in place.");
            }
            else
            {
                string auditedMd5 =
                    Convert.ToHexString(MD5.HashData(audited)).ToLowerInvariant();

                Console.WriteLine(
                    $"[FX] ProjectileDefinitions audited: {patched.Patch.Fields} effect-id "
                        + $"field(s) across {patched.Patch.Rows} of 131 row(s) zeroed — "
                        + string.Join(
                            ", ",
                            patched.Patch.ByEffect.Select(e => $"{e.Id} in {e.Column} x{e.Rows}"))
                        + $". Body stays {audited.Length} B; md5 {md5} -> {auditedMd5} "
                        + "(SANCTIONED delta — the reference's ids are for a later client build).");

                uncompressed = audited;
                md5 = auditedMd5;
            }
        }

        byte[] block = Lz4Block.Compress(uncompressed);
        byte[] roundTrip = Lz4Block.Decompress(block, uncompressed.Length);

        if (!roundTrip.AsSpan().SequenceEqual(uncompressed))
        {
            Console.WriteLine(
                "[zone] WARN ProjectileDefinitions LZ4 block does not decode back to its own body "
                    + "— not sending it.");
            return [];
        }

        var w = new PacketWriter(block.Length + 16);
        w.WriteUInt8(0x17);                        // cPacketIdReferenceDataBase
        w.WriteUInt8(0x05);                        // ReferenceData.ProjectileDefinitions
        w.WriteUInt32((uint)block.Length);         // compressed   -> inflater arg 2
        w.WriteUInt32((uint)uncompressed.Length);  // uncompressed -> inflater arg 4
        w.WriteBytes(block);

        byte[] packet = w.ToArray();

        Console.WriteLine(
            $"[zone] ProjectileDefinitions built: {packet.Length} B on the wire, "
                + $"{uncompressed.Length} body bytes (md5 {md5}), 131 projectile row(s) — the body "
                + "the click-proven reference sent THIS client on 2026-08-21 19:36"
                + (audit is null
                    ? string.Empty
                    : ", with round 29's effect-id audit applied on top (see the [FX] line above)")
                + ". This is the table a fired round resolves through.");

        return packet;
    }

    private static byte[] BuildItemClassPacket()
    {
        byte[]? body = BuildBodyFrom(ItemClassSchemaAsset, ItemClassTableAsset, out string what);

        if (body is null)
        {
            return [];
        }

        if (body.Length != ItemClassBodyBytes)
        {
            Console.WriteLine(
                $"[zone] WARN ItemClassDefinitions body is {body.Length} B, the reference's is "
                    + $"{ItemClassBodyBytes} B. NOT SENDING {what}.");
            return [];
        }

        // ROUND 33: ORDER MATTERS, exactly as it does for the projectile audit above. The
        // reference-parity check has already passed on the pristine asset; only then is the reference's one
        // extra row appended, and the result is checked against the captured packet md5 rather than
        // against a length we chose.
        int rows = ItemClassRows;

#pragma warning disable CS0162 // One arm is unreachable by design: this is the off-switch.
        if (CapturedItemClassRow25082)
        {
            byte[]? withCapturedRow = AppendItemClassRow(body, CapturedItemClassExtraRow);

            if (withCapturedRow is not null && withCapturedRow.Length == CapturedItemClassBodyBytes)
            {
                body = withCapturedRow;
                rows = CapturedItemClassRows;
            }
            else
            {
                Console.WriteLine(
                    "[zone] WARN ItemClassDefinitions: could not append the reference implementation's item class "
                        + $"25082 (got {withCapturedRow?.Length.ToString() ?? "null"} B, expected "
                        + $"{CapturedItemClassBodyBytes}) — sending the reference's 84-row table.");
            }
        }
#pragma warning restore CS0162

        var w = new PacketWriter(body.Length + 8);
        w.WriteUInt8(0x17);                   // cPacketIdReferenceDataBase
        w.WriteUInt8(0x01);                   // ReferenceData.ItemClassDefinitions
        w.WriteBytes(body);

        byte[] packet = w.ToArray();

        string packetMd5 = Convert.ToHexString(MD5.HashData(packet)).ToLowerInvariant();
        bool isCaptured = packet.Length == CapturedItemClassWireBytes
            && packetMd5 == CapturedItemClassPacketMd5;

        Console.WriteLine(
            $"[zone] ItemClassDefinitions built: {packet.Length} B on the wire, {rows} row(s)"
                + (rows == CapturedItemClassRows
                    ? isCaptured
                        ? " — byte-identical to the reference implementation's captured 3,831-byte 1701 (md5 "
                            + $"{CapturedItemClassPacketMd5}); the extra row is item class 25082, "
                            + "the hoodie group (SANCTIONED delta, r33-weapons)"
                        : $" — ⚠️ md5 {packetMd5} is NOT the reference's {CapturedItemClassPacketMd5}"
                    : " — byte-identical to the reference's 3,786-byte 1701."));

        return packet;
    }

    /// <summary>
    /// Appends one element to the <c>ITEMCLASS_DEFINITIONS</c> array of an already-packed body:
    /// the body is <c>u32 count</c> then the elements, so this bumps the count and writes the
    /// element with the SAME schema walker that wrote the rest. Returns null if anything about
    /// the row cannot be packed — the caller then ships the reference's table.
    /// </summary>
    private static byte[]? AppendItemClassRow(byte[] body, string elementJson)
    {
        try
        {
            JsonDocument schemaDoc =
                JsonDocument.Parse(File.ReadAllBytes(AssetPath(ItemClassSchemaAsset)));
            SchemaField[] schema = ParseSchema(schemaDoc.RootElement);

            // The table's single top-level field is the array; its element fields are what one row
            // is made of.
            SchemaField array = schema[0];

            using var element = JsonDocument.Parse(elementJson);
            var w = new PacketWriter(256);
            WriteSchemaFields(w, array.Fields, element.RootElement);
            byte[] row = w.ToArray();

            byte[] result = new byte[body.Length + row.Length];
            body.CopyTo(result, 0);
            row.CopyTo(result, body.Length);

            uint count = BitConverter.ToUInt32(result, 0);
            BitConverter.GetBytes(count + 1).CopyTo(result, 0);

            return result;
        }
        catch (Exception e)
        {
            Console.WriteLine(
                $"[zone] WARN ItemClassDefinitions: the reference implementation's extra row would not pack "
                    + $"({e.GetType().Name}: {e.Message}).");
            return null;
        }
    }

    /// <summary>The round-25 half of <see cref="SelfTest"/>: the three tables against the numbers
    /// taken from the reference session itself. Returns the failure count.</summary>
    internal static int ReferenceTableSelfCheck()
    {
        int failures = 0;

        byte[] projectiles = ProjectileDefinitions();

        // The BODY is what is compared, not the wire length. Both servers LZ4 the same bytes with
        // different encoders — ours is the literals-and-short-matches encoder in Lz4Block and
        // happens to beat the reference's here (5,799 B on the wire against its 5,876), exactly as
        // it does for WeaponDefinitions (40,125 against 41,296). LZ4 is a self-describing block
        // format: the client inflates both to the same 30,887 bytes.
        if (projectiles.Length < 10
            || projectiles[0] != 0x17 || projectiles[1] != 0x05
            || BitConverter.ToUInt32(projectiles, 6) != ProjectileBodyBytes)
        {
            Console.WriteLine(
                $"[zone]   FAIL ProjectileDefinitions is {projectiles.Length} B and does not "
                    + $"declare a {ProjectileBodyBytes}-byte body");
            failures++;
        }
        else
        {
            byte[] inflated = Lz4Block.Decompress(projectiles.AsSpan(10), ProjectileBodyBytes);
            string md5 = Convert.ToHexString(MD5.HashData(inflated)).ToLowerInvariant();

            // ROUND 29: TWO assertions where there used to be one, because there are now two
            // bodies. (1) the table as the reference wrote it still packs to the reference's md5 — that is the
            // parity proof and it is unconditional; (2) the body actually on the wire is the one
            // the effect-id audit produced, pinned so a later silent change to the audit fails
            // here. With ZoneEffects.ClientKnownEffectsOnly off the two are the same body.
            if (_projectilePreAuditMd5 != ProjectileBodyMd5)
            {
                Console.WriteLine(
                    $"[zone]   FAIL ProjectileDefinitions packs the reference's own table to md5 "
                        + $"{_projectilePreAuditMd5}, not the reference's {ProjectileBodyMd5} — the packer, not "
                        + "the audit, is wrong");
                failures++;
            }

            string expected = ZoneEffects.ClientKnownEffectsOnly
                ? ProjectileAuditedBodyMd5
                : ProjectileBodyMd5;

            if (md5 != expected)
            {
                Console.WriteLine(
                    $"[zone]   FAIL ProjectileDefinitions inflates to md5 {md5}, expected "
                        + $"{expected} (audit={ZoneEffects.ClientKnownEffectsOnly})");
                failures++;
            }
            else
            {
                Console.WriteLine(
                    $"[zone]   ok ReferenceData.ProjectileDefinitions {projectiles.Length} B on "
                        + $"the wire, body {ProjectileBodyBytes} B / md5 {md5} — the reference "
                        + $"session's own table packed byte-for-byte (md5 {ProjectileBodyMd5}"
                        + (ZoneEffects.ClientKnownEffectsOnly
                            ? ") and then effect-id audited (r29: tracer ids this build cannot "
                                + "resolve zeroed; same length, sanctioned delta"
                            : ", audit off")
                        + $"). Its wire packet is {ProjectileWireBytes} B; the difference is the "
                        + "LZ4 encoder, not the content.");
            }
        }

        byte[] itemClasses = ItemClassDefinitions();

        // ROUND 33: two rows, one per CapturedItemClassRow25082 position. ON asserts the captured packet md5
        // (the strongest form available — the reference's 3,831 bytes from the capture); OFF asserts the
        // reference's length and row count exactly as round 25 did.
        int expectedItemClassWire =
            CapturedItemClassRow25082 ? CapturedItemClassWireBytes : ItemClassWireBytes;

        int expectedItemClassRows =
            CapturedItemClassRow25082 ? CapturedItemClassRows : ItemClassRows;

        string itemClassMd5 =
            Convert.ToHexString(MD5.HashData(itemClasses)).ToLowerInvariant();

        if (itemClasses.Length != expectedItemClassWire
            || itemClasses[0] != 0x17 || itemClasses[1] != 0x01
            || BitConverter.ToUInt32(itemClasses, 2) != expectedItemClassRows
            || (CapturedItemClassRow25082 && itemClassMd5 != CapturedItemClassPacketMd5))
        {
            Console.WriteLine(
                $"[zone]   FAIL ItemClassDefinitions is {itemClasses.Length} B / md5 "
                    + $"{itemClassMd5} — expected {expectedItemClassWire} B / "
                    + $"{expectedItemClassRows} rows"
                    + (CapturedItemClassRow25082 ? $" / md5 {CapturedItemClassPacketMd5}" : string.Empty));
            failures++;
        }
        else
        {
            Console.WriteLine(
                $"[zone]   ok ReferenceData.ItemClassDefinitions {itemClasses.Length} B, "
                    + $"{expectedItemClassRows} rows — "
                    + (CapturedItemClassRow25082
                        ? $"byte-identical to the reference implementation's capture (md5 {CapturedItemClassPacketMd5})"
                        : "the reference session's bytes exactly"));
        }

        byte[] profiles = ProfileDefinitions();

        if (profiles.Length != 6 || profiles[1] != 0x03 || BitConverter.ToUInt32(profiles, 2) != 0)
        {
            Console.WriteLine(
                "[zone]   FAIL ProfileDefinitions is not the reference's empty 6 bytes");
            failures++;
        }
        else
        {
            Console.WriteLine(
                "[zone]   ok ReferenceData.ProfileDefinitions 6 B, ZERO profiles — exactly what "
                    + "the reference sends, and shooting/reloading work there. profiles_count 0 "
                    + "is NOT the magazine bug.");
        }

        return failures;
    }
}
