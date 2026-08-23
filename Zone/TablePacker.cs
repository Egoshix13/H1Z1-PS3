using System.Globalization;
using System.Text;
using PacketWriter = LoginServer.Login.LoginWriter;

namespace LoginServer.Zone;

/// <summary>One field of a bulk reference table, in the widths the zone protocol has.</summary>
internal enum TableFieldKind
{
    U8,
    U16,
    U32,
    U64,

    /// <summary>32-bit float, little-endian like everything above the SOE layer.</summary>
    F32,

    /// <summary>u32 byte length, then UTF-8 bytes. No terminator.</summary>
    String,

    /// <summary>u32 byte length, then the bytes verbatim — no UTF-8 round trip.</summary>
    Bytes,
}

/// <summary>A named column. The name is for diagnostics only; ORDER is what goes on the wire.</summary>
internal readonly record struct TableField(string Name, TableFieldKind Kind)
{
    public static TableField U8(string name) => new(name, TableFieldKind.U8);

    public static TableField U16(string name) => new(name, TableFieldKind.U16);

    public static TableField U32(string name) => new(name, TableFieldKind.U32);

    public static TableField U64(string name) => new(name, TableFieldKind.U64);

    public static TableField F32(string name) => new(name, TableFieldKind.F32);

    public static TableField String(string name) => new(name, TableFieldKind.String);

    public static TableField Bytes(string name) => new(name, TableFieldKind.Bytes);
}

/// <summary>
/// Writes a BULK REFERENCE TABLE — DynamicAppearance, the full item catalogue, account items —
/// from an ordered field spec plus rows, as the length-prefixed array the client reads.
///
/// <para>
/// ⚠️ SCOPE. This exists for tables with thousands of rows and no interesting structure, where
/// hand-writing the writer means hand-writing a loop that is wrong in exactly one field. The
/// ~20 hand-written packet writers in this directory are NOT to be converted to it: their
/// comments are the byte authority for this project, they encode where each field came from in
/// the client's decompiled reader, and that provenance does not survive being turned into a
/// field list. A generic packer knows the widths; it does not know why.
/// </para>
/// <para>
/// EVERY PACK LOGS ITS EXPECTED BYTE COUNT BEFORE IT RETURNS, and then checks the bytes actually
/// written against it. That is the standing rule for this protocol and it is not optional here:
/// a mid-packet desync on 1087 is SILENT — the client's cursor clamps, a sticky fail flag is set,
/// and every later array bails without a word. A size printed before the run is what makes the
/// difference between "the client ignored it" and "we sent 12 bytes fewer than we meant to".
/// </para>
/// </summary>
internal sealed class TablePacker
{
    private readonly TableField[] _fields;

    public TablePacker(string name, params TableField[] fields)
    {
        if (fields.Length == 0)
        {
            throw new ArgumentException("A table needs at least one field.", nameof(fields));
        }

        Name = name;
        _fields = fields;
    }

    /// <summary>Diagnostic name — appears in every [TABLE] line and in every error message.</summary>
    public string Name { get; }

    public IReadOnlyList<TableField> Fields => _fields;

    /// <summary>
    /// u32 count, then the rows, each field in spec order.
    ///
    /// <para>
    /// This is the shape of an array anywhere above the SOE layer, and it is what a bulk table
    /// looks like when it is not individually compressed. For the per-entry LZ4 wrapper the
    /// client uses on the big catalogues, see <see cref="PackLz4PerRow"/>.
    /// </para>
    /// </summary>
    public byte[] Pack(IReadOnlyList<object?[]> rows)
    {
        long expected = ExpectedByteCount(rows);
        LogExpected(rows.Count, expected, "uncompressed");

        var w = new PacketWriter((int)Math.Min(expected, int.MaxValue));
        PackInto(w, rows, logExpected: false);

        return w.ToArray();
    }

    /// <summary>
    /// The same array, written into a packet already under construction — for a table that sits
    /// inside a larger packet rather than being one.
    /// </summary>
    public void PackInto(PacketWriter w, IReadOnlyList<object?[]> rows, bool logExpected = true)
    {
        long expected = ExpectedByteCount(rows);

        if (logExpected)
        {
            LogExpected(rows.Count, expected, "uncompressed, embedded");
        }

        int start = w.Position;

        w.WriteUInt32((uint)rows.Count);

        for (int r = 0; r < rows.Count; r++)
        {
            WriteRow(w, rows[r], r);
        }

        Verify(w.Position - start, expected, "uncompressed");
    }

    /// <summary>
    /// u32 count, then per row: <c>u32 id | u16 compressedLen | u16 uncompressedLen | LZ4 block</c>.
    ///
    /// <para>
    /// This is the reference's <c>packItemDefinitionData</c> wrapper (ClientProtocol_1080
    /// shared.ts:864), the shape <see cref="ZoneItemDefinitions"/> was corrected to on 2026-08-05
    /// after the client answered `Failed to unserialize client item definition` 144 times to the
    /// unwrapped version. It is the only LZ4 framing this file offers, because it is the only one
    /// that has been confirmed against the client.
    /// </para>
    /// <para>
    /// The block holds exactly the spec's fields; the outer id is a copy of the field named by
    /// <paramref name="idField"/>, which lets the client index an entry without decompressing it.
    /// (<see cref="ZoneItemDefinitions"/> additionally repeats the id as the first bytes INSIDE
    /// its block. That is its own, verified, hand-written shape — do not read it as the general
    /// rule and do not reproduce it here.)
    /// </para>
    /// <para>
    /// Both lengths are u16, so one wrapped row cannot exceed 64 KB. A row that does throws
    /// rather than truncating: a silent truncation here looks exactly like a field-order bug.
    /// </para>
    /// </summary>
    public byte[] PackLz4PerRow(IReadOnlyList<object?[]> rows, string idField)
    {
        int idIndex = IndexOf(idField);
        long expectedUncompressed = ExpectedByteCount(rows);

        Console.WriteLine(
            $"[TABLE] {Name}: {rows.Count:N0} rows x {_fields.Length} fields, "
                + $"{expectedUncompressed:N0} bytes expected before LZ4 "
                + $"(u32 count + per-row u32 id + u16 + u16 + block)");

        var w = new PacketWriter(64 * 1024);
        w.WriteUInt32((uint)rows.Count);

        long uncompressedTotal = sizeof(uint);

        for (int r = 0; r < rows.Count; r++)
        {
            var row = new PacketWriter(1024);
            WriteRow(row, rows[r], r);

            byte[] uncompressed = row.ToArray();
            byte[] block = Lz4Block.CompressLiteralsOnly(uncompressed);

            if (block.Length > ushort.MaxValue || uncompressed.Length > ushort.MaxValue)
            {
                throw new InvalidDataException(
                    $"{Name} row {r} does not fit a u16 length "
                        + $"({uncompressed.Length} raw, {block.Length} wrapped).");
            }

            uncompressedTotal += uncompressed.Length;

            w.WriteUInt32(AsUInt32(rows[r][idIndex], _fields[idIndex], r));
            w.WriteUInt16((ushort)block.Length);
            w.WriteUInt16((ushort)uncompressed.Length);
            w.WriteBytes(block);
        }

        // The check is on the UNCOMPRESSED total: that is the number the field spec predicts, and
        // the compressed size is whatever the encoder made of it. Comparing the wrapped size to a
        // prediction would only be checking the encoder against itself.
        Verify(uncompressedTotal, expectedUncompressed, "LZ4 per row (uncompressed total)");

        byte[] packed = w.ToArray();
        Console.WriteLine($"[TABLE] {Name}: {packed.Length:N0} bytes on the wire once wrapped");

        return packed;
    }

    /// <summary>
    /// Bytes the spec says these rows must occupy: a u32 count, then every field at its fixed
    /// width, with strings and byte blobs measured rather than assumed.
    /// </summary>
    public long ExpectedByteCount(IReadOnlyList<object?[]> rows)
    {
        long total = sizeof(uint);

        for (int r = 0; r < rows.Count; r++)
        {
            object?[] row = rows[r];

            if (row.Length != _fields.Length)
            {
                throw new InvalidDataException(
                    $"{Name} row {r} has {row.Length} value(s), the spec has {_fields.Length} field(s).");
            }

            for (int f = 0; f < _fields.Length; f++)
            {
                total += _fields[f].Kind switch
                {
                    TableFieldKind.U8 => sizeof(byte),
                    TableFieldKind.U16 => sizeof(ushort),
                    TableFieldKind.U32 => sizeof(uint),
                    TableFieldKind.U64 => sizeof(ulong),
                    TableFieldKind.F32 => sizeof(float),
                    TableFieldKind.String =>
                        sizeof(uint) + Encoding.UTF8.GetByteCount(AsString(row[f], _fields[f], r)),
                    TableFieldKind.Bytes => sizeof(uint) + AsBytes(row[f], _fields[f], r).Length,
                    _ => throw new InvalidDataException($"{Name}.{_fields[f].Name}: unknown field kind."),
                };
            }
        }

        return total;
    }

    private void WriteRow(PacketWriter w, object?[] row, int rowIndex)
    {
        if (row.Length != _fields.Length)
        {
            throw new InvalidDataException(
                $"{Name} row {rowIndex} has {row.Length} value(s), the spec has {_fields.Length} field(s).");
        }

        for (int f = 0; f < _fields.Length; f++)
        {
            TableField field = _fields[f];
            object? value = row[f];

            switch (field.Kind)
            {
                case TableFieldKind.U8:
                    w.WriteUInt8((byte)AsUInt64(value, field, rowIndex));
                    break;
                case TableFieldKind.U16:
                    w.WriteUInt16((ushort)AsUInt64(value, field, rowIndex));
                    break;
                case TableFieldKind.U32:
                    w.WriteUInt32(AsUInt32(value, field, rowIndex));
                    break;
                case TableFieldKind.U64:
                    w.WriteUInt64(AsUInt64(value, field, rowIndex));
                    break;
                case TableFieldKind.F32:
                    w.WriteSingle(AsSingle(value, field, rowIndex));
                    break;
                case TableFieldKind.String:
                    w.WriteString(AsString(value, field, rowIndex));
                    break;
                case TableFieldKind.Bytes:
                    w.WriteBytesAsString(AsBytes(value, field, rowIndex));
                    break;
                default:
                    throw new InvalidDataException($"{Name}.{field.Name}: unknown field kind.");
            }
        }
    }

    private int IndexOf(string fieldName)
    {
        for (int f = 0; f < _fields.Length; f++)
        {
            if (string.Equals(_fields[f].Name, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                return f;
            }
        }

        throw new InvalidDataException(
            $"{Name} has no field \"{fieldName}\". Fields: "
                + string.Join(", ", _fields.Select(field => field.Name)));
    }

    private void LogExpected(int rowCount, long expected, string shape) =>
        Console.WriteLine(
            $"[TABLE] {Name}: {rowCount:N0} rows x {_fields.Length} fields, "
                + $"{expected:N0} bytes expected ({shape})");

    /// <summary>
    /// Written bytes against predicted bytes. A mismatch means the spec and the writer disagree,
    /// which on this protocol is not a warning — it is a packet the client will read past the end
    /// of and then quietly discard everything after.
    /// </summary>
    private void Verify(long written, long expected, string shape)
    {
        if (written == expected)
        {
            return;
        }

        throw new InvalidDataException(
            $"{Name} wrote {written:N0} bytes but the field spec predicted {expected:N0} "
                + $"({shape}). One of the two is wrong; do not send this.");
    }

    // Values arrive as boxed objects because a table's columns are heterogeneous. Every
    // conversion names its field and row on failure — a table with 20,000 rows is not a place to
    // be told only that "the input string was not in a correct format".

    private ulong AsUInt64(object? value, TableField field, int rowIndex) =>
        value is null
            ? throw Missing(field, rowIndex)
            : Convert.ToUInt64(value, CultureInfo.InvariantCulture);

    private uint AsUInt32(object? value, TableField field, int rowIndex) =>
        value is null
            ? throw Missing(field, rowIndex)
            : Convert.ToUInt32(value, CultureInfo.InvariantCulture);

    private float AsSingle(object? value, TableField field, int rowIndex) =>
        value is null
            ? throw Missing(field, rowIndex)
            : Convert.ToSingle(value, CultureInfo.InvariantCulture);

    /// <summary>A null string is an empty string, not an error: the datasheets use a blank cell
    /// for "no model" everywhere, and rejecting it would reject most of the catalogue.</summary>
    private string AsString(object? value, TableField field, int rowIndex) =>
        value switch
        {
            null => string.Empty,
            string text => text,
            _ => throw new InvalidDataException(
                $"{Name} row {rowIndex} field \"{field.Name}\" is {value.GetType().Name}, "
                    + "expected a string."),
        };

    private byte[] AsBytes(object? value, TableField field, int rowIndex) =>
        value switch
        {
            null => [],
            byte[] bytes => bytes,
            _ => throw new InvalidDataException(
                $"{Name} row {rowIndex} field \"{field.Name}\" is {value.GetType().Name}, "
                    + "expected byte[]."),
        };

    private InvalidDataException Missing(TableField field, int rowIndex) =>
        new($"{Name} row {rowIndex} field \"{field.Name}\" is null; {field.Kind} has no null form.");
}
