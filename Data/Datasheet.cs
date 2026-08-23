using System.Globalization;

namespace LoginServer.Data;

/// <summary>
/// A Forgelight <c>^</c>-delimited datasheet, as shipped in the client's own data files and
/// re-exported by the reference server under <c>dataSources\*.txt</c>.
///
/// <para>
/// Format, measured against ClientItemDefinitions.txt / AcctItemConversions.txt /
/// SkinItemSlot.txt / SkinItemSlotItem.txt rather than assumed:
/// </para>
/// <list type="bullet">
///   <item>Line 1 is the header. It starts with the literal <c>#*</c> and names every column.</item>
///   <item>Every line, header included, ENDS with a trailing <c>^</c>. Splitting naively
///     therefore yields one extra empty field at the end, which is dropped here — otherwise the
///     column count is one too many and every by-index read past the end silently returns "".</item>
///   <item>Empty means empty: <c>^^</c> is a present-but-blank field, not a missing one.</item>
/// </list>
/// <para>
/// Columns are addressed by NAME, never by index. The 2017 and 2016 cuts of the same sheet do not
/// have the same columns in the same order, and an index that quietly points at the wrong column
/// produces plausible numbers rather than an error.
/// </para>
/// </summary>
internal sealed class Datasheet
{
    private readonly Dictionary<string, int> _columnIndex;

    private Datasheet(string name, string[] columns, List<string[]> rows)
    {
        Name = name;
        Columns = columns;
        Rows = rows;

        _columnIndex = new Dictionary<string, int>(columns.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < columns.Length; i++)
        {
            // First occurrence wins. A duplicate column name is a defect in the sheet, not
            // something to resolve by preferring the later one.
            _columnIndex.TryAdd(columns[i], i);
        }
    }

    public string Name { get; }

    public IReadOnlyList<string> Columns { get; }

    public IReadOnlyList<string[]> Rows { get; }

    public int RowCount => Rows.Count;

    /// <summary>A sheet that was never loaded. Reads as zero rows rather than as null, so a
    /// missing data tree costs a consumer an empty loop instead of a NullReferenceException.</summary>
    public static Datasheet Empty(string name) => new(name, [], []);

    public static Datasheet Load(string name, string path)
    {
        string[] lines = File.ReadAllLines(path);

        if (lines.Length == 0)
        {
            throw new InvalidDataException($"{path} is empty — no header row.");
        }

        string[] columns = SplitRow(lines[0].TrimStart('#', '*'));
        var rows = new List<string[]>(lines.Length - 1);

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] fields = SplitRow(line);

            // Short rows are padded rather than rejected: a trailing run of empty fields is
            // sometimes omitted, and losing a whole row over it would silently shrink the
            // catalogue. A row with MORE fields than the header is a real inconsistency and is
            // kept as-is so a consumer reading by name still gets the right columns.
            if (fields.Length < columns.Length)
            {
                string[] padded = new string[columns.Length];
                Array.Fill(padded, string.Empty);
                fields.CopyTo(padded, 0);
                fields = padded;
            }

            rows.Add(fields);
        }

        return new Datasheet(name, columns, rows);
    }

    /// <summary>Splits one line and drops the empty field the trailing <c>^</c> produces.</summary>
    private static string[] SplitRow(string line)
    {
        string trimmed = line.TrimEnd('\r');
        if (trimmed.EndsWith('^'))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.Split('^');
    }

    public bool HasColumn(string column) => _columnIndex.ContainsKey(column);

    /// <summary>Index of a named column. Throws rather than returning -1: every call site here
    /// would go on to read the wrong column, and a wrong column reads as plausible data.</summary>
    public int ColumnIndex(string column) =>
        _columnIndex.TryGetValue(column, out int index)
            ? index
            : throw new InvalidDataException(
                $"{Name} has no column \"{column}\". Columns: {string.Join(", ", Columns)}");

    public string String(string[] row, string column)
    {
        int index = ColumnIndex(column);
        return index < row.Length ? row[index] : string.Empty;
    }

    /// <summary>
    /// A numeric cell as u32. Blank reads as 0 — the sheets use an empty field and a literal 0
    /// interchangeably for "none" — but a cell with non-numeric content throws, because that
    /// means the column is not the one the caller thinks it is.
    /// </summary>
    public uint UInt32(string[] row, string column)
    {
        string value = String(row, column);
        if (value.Length == 0)
        {
            return 0;
        }

        return uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsed)
            ? parsed
            : throw new InvalidDataException($"{Name}.{column} is not a u32: \"{value}\"");
    }

    public int Int32(string[] row, string column)
    {
        string value = String(row, column);
        if (value.Length == 0)
        {
            return 0;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : throw new InvalidDataException($"{Name}.{column} is not an i32: \"{value}\"");
    }

    public float Single(string[] row, string column)
    {
        string value = String(row, column);
        if (value.Length == 0)
        {
            return 0f;
        }

        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : throw new InvalidDataException($"{Name}.{column} is not a float: \"{value}\"");
    }

    /// <summary>Rows indexed by the sheet's own id column, for the joins these tables exist for.
    /// Later duplicates overwrite earlier ones, matching how the client binds its own rows.</summary>
    public Dictionary<uint, string[]> ById(string idColumn)
    {
        var byId = new Dictionary<uint, string[]>(Rows.Count);
        foreach (string[] row in Rows)
        {
            byId[UInt32(row, idColumn)] = row;
        }

        return byId;
    }
}
