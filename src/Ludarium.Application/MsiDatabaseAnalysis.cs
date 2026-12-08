using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace Ludarium.Application;

public sealed record MsiCabinetRelationship(int DiskId, int LastSequence, string Cabinet, bool Embedded,
    bool StreamPresent, string? VolumeLabel, string? Source);

public sealed record MsiFileRelationship(string Key, string FileName, long Size, int Sequence,
    string? Version, string? Language, int Attributes);

public sealed record MsiDatabaseInspection(IReadOnlyDictionary<string, string> Properties,
    IReadOnlyList<MsiCabinetRelationship> Cabinets, IReadOnlyList<MsiFileRelationship> Files,
    int CodePage, IReadOnlyList<string> Findings)
{
    public bool IsComplete => Findings.Count == 0;
}

public static class MsiDatabaseAnalysis
{
    private const int MaxStreamBytes = 8 * 1024 * 1024;
    private const int MaxTotalBytes = 24 * 1024 * 1024;
    private const int MaxStrings = 100_000;
    private const int MaxRows = 100_000;
    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._!";

    public static MsiDatabaseInspection Inspect(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("MSI path must be absolute.", nameof(path));

        cancellationToken.ThrowIfCancellationRequested();
        using var root = RootStorage.OpenRead(path);
        var budget = new ReadBudget(MaxTotalBytes);
        var pool = ReadRequired(root, "_StringPool", budget, cancellationToken);
        var data = ReadRequired(root, "_StringData", budget, cancellationToken);
        var strings = ParseStrings(pool, data);
        var columns = ParseColumns(ReadRequired(root, "_Columns", budget, cancellationToken), strings);
        var findings = new List<string>();

        var properties = ReadTable(root, "Property", columns, strings, budget, findings, cancellationToken)
            .Where(row => row.TryGetValue("Property", out _) && row.TryGetValue("Value", out _))
            .GroupBy(row => row["Property"], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last()["Value"], StringComparer.OrdinalIgnoreCase);

        var media = ReadTable(root, "Media", columns, strings, budget, findings, cancellationToken);
        var cabinets = new List<MsiCabinetRelationship>(media.Count);
        foreach (var row in media)
        {
            var cabinet = Value(row, "Cabinet");
            if (cabinet.Length == 0) continue;
            var embedded = cabinet[0] == '#';
            var cabinetName = embedded ? cabinet[1..] : cabinet;
            var present = embedded && StreamExists(root, cabinetName);
            if (embedded && !present) findings.Add($"Embedded cabinet stream '{cabinetName}' is missing.");
            cabinets.Add(new(ParseInt(row, "DiskId"), ParseInt(row, "LastSequence"), cabinetName,
                embedded, present, NullIfEmpty(Value(row, "VolumeLabel")), NullIfEmpty(Value(row, "Source"))));
        }

        var fileRows = ReadTable(root, "File", columns, strings, budget, findings, cancellationToken);
        var files = fileRows.Select(row => new MsiFileRelationship(Value(row, "File"), Value(row, "FileName"),
            ParseLong(row, "FileSize"), ParseInt(row, "Sequence"), NullIfEmpty(Value(row, "Version")),
            NullIfEmpty(Value(row, "Language")), ParseInt(row, "Attributes"))).ToArray();

        foreach (var file in files)
            if (file.Sequence <= 0) findings.Add($"File '{file.Key}' has an invalid media sequence.");
        if (cabinets.Count > 0 && files.Any(file => file.Sequence > cabinets.Max(cabinet => cabinet.LastSequence)))
            findings.Add("One or more files are not covered by a Media table sequence range.");

        return new(properties, cabinets, files, strings.CodePage, findings.Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static string EncodeStreamName(string name)
    {
        var result = new StringBuilder((name.Length + 1) / 2);
        for (var index = 0; index < name.Length; index += 2)
        {
            var first = Alphabet.IndexOf(name[index]);
            var second = index + 1 < name.Length ? Alphabet.IndexOf(name[index + 1]) : -1;
            if (first >= 0 && second >= 0) result.Append((char)(0x3800 + first + (second << 6)));
            else if (first >= 0 && second < 0) result.Append((char)(0x4800 + first));
            else
            {
                result.Append(name[index]);
                if (index + 1 < name.Length) { result.Append(name[index + 1]); index++; }
            }
        }
        return result.ToString();
    }

    private static MsiStrings ParseStrings(byte[] poolBytes, byte[] dataBytes)
    {
        if (poolBytes.Length < 4) throw new InvalidDataException("MSI string pool header is truncated.");
        var codePage = BinaryPrimitives.ReadUInt16LittleEndian(poolBytes);
        var offset = 4;
        var dataOffset = 0;
        var values = new List<string>();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding encoding;
        try { encoding = codePage == 0 ? Encoding.Latin1 : Encoding.GetEncoding(codePage); }
        catch (ArgumentException) { encoding = Encoding.Latin1; }
        while (offset < poolBytes.Length)
        {
            if (offset + 4 > poolBytes.Length) throw new InvalidDataException("MSI string pool entry is truncated.");
            var length = BinaryPrimitives.ReadUInt16LittleEndian(poolBytes.AsSpan(offset, 2));
            var references = BinaryPrimitives.ReadUInt16LittleEndian(poolBytes.AsSpan(offset + 2, 2));
            offset += 4;
            long actualLength = length;
            if (length == 0 && references != 0)
            {
                if (offset + 4 > poolBytes.Length) throw new InvalidDataException("MSI long string length is truncated.");
                actualLength = BinaryPrimitives.ReadUInt32LittleEndian(poolBytes.AsSpan(offset, 4));
                offset += 4;
            }
            if (actualLength < 0 || actualLength > MaxStreamBytes || dataOffset + actualLength > dataBytes.Length)
                throw new InvalidDataException("MSI string data exceeds its declared bounds.");
            values.Add(encoding.GetString(dataBytes, dataOffset, (int)actualLength));
            dataOffset += (int)actualLength;
            if (values.Count > MaxStrings) throw new InvalidDataException("MSI string pool exceeds the configured entry limit.");
        }
        return new(codePage, values);
    }

    private static Dictionary<string, List<MsiColumn>> ParseColumns(byte[] bytes, MsiStrings strings)
    {
        const int rowSize = 8;
        if (bytes.Length % rowSize != 0) throw new InvalidDataException("MSI _Columns table is truncated.");
        var rows = bytes.Length / rowSize;
        if (rows > MaxRows) throw new InvalidDataException("MSI _Columns table exceeds the row limit.");
        var result = new Dictionary<string, List<MsiColumn>>(StringComparer.OrdinalIgnoreCase);
        for (var row = 0; row < rows; row++)
        {
            var tableId = ReadColumnU16(bytes, rows, 0, row);
            var number = ReadColumnU16(bytes, rows, 1, row);
            var nameId = ReadColumnU16(bytes, rows, 2, row);
            var attributes = ReadColumnU16(bytes, rows, 3, row);
            var table = strings.Get(tableId);
            if (!result.TryGetValue(table, out var list)) result[table] = list = [];
            list.Add(new(strings.Get(nameId), number, attributes));
        }
        foreach (var list in result.Values) list.Sort((left, right) => left.Number.CompareTo(right.Number));
        return result;
    }

    private static List<Dictionary<string, string>> ReadTable(RootStorage root, string tableName,
        IReadOnlyDictionary<string, List<MsiColumn>> allColumns, MsiStrings strings, ReadBudget budget,
        List<string> findings, CancellationToken cancellationToken)
    {
        if (!allColumns.TryGetValue(tableName, out var columns)) return [];
        byte[] bytes;
        try { bytes = ReadRequired(root, tableName, budget, cancellationToken); }
        catch (Exception exception) when (exception is KeyNotFoundException or FileNotFoundException)
        { findings.Add($"Declared MSI table '{tableName}' has no stream."); return []; }
        var rowWidth = columns.Sum(column => column.Width);
        if (rowWidth <= 0 || bytes.Length % rowWidth != 0)
            throw new InvalidDataException($"MSI table '{tableName}' has an invalid row layout.");
        var rowCount = bytes.Length / rowWidth;
        if (rowCount > MaxRows) throw new InvalidDataException($"MSI table '{tableName}' exceeds the row limit.");
        var columnOffset = 0;
        var output = Enumerable.Range(0, rowCount).Select(_ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var column in columns)
        {
            for (var row = 0; row < rowCount; row++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var offset = columnOffset + row * column.Width;
                long raw = column.Width == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))
                    : BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
                output[row][column.Name] = column.IsInteger
                    ? raw == 0 ? string.Empty : (raw - (column.Width == 4 ? 0x80000000L : 0x8000L)).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : raw == 0 ? string.Empty : strings.Get(checked((int)raw));
            }
            columnOffset += rowCount * column.Width;
        }
        return output;
    }

    private static byte[] ReadRequired(RootStorage root, string logicalName, ReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = root.OpenStream(EncodeStreamName(logicalName));
        if (stream.Length > MaxStreamBytes) throw new InvalidDataException($"MSI stream '{logicalName}' exceeds the configured limit.");
        budget.Add(stream.Length);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool StreamExists(RootStorage root, string logicalName)
    {
        try { using var _ = root.OpenStream(EncodeStreamName(logicalName)); return true; }
        catch (Exception exception) when (exception is KeyNotFoundException or FileNotFoundException) { return false; }
    }

    private static ushort ReadColumnU16(byte[] bytes, int rows, int column, int row) =>
        BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((column * rows + row) * 2, 2));
    private static string Value(IReadOnlyDictionary<string, string> row, string key) => row.TryGetValue(key, out var value) ? value : string.Empty;
    private static int ParseInt(IReadOnlyDictionary<string, string> row, string key) => int.TryParse(Value(row, key), out var value) ? value : 0;
    private static long ParseLong(IReadOnlyDictionary<string, string> row, string key) => long.TryParse(Value(row, key), out var value) ? value : 0;
    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private sealed record MsiColumn(string Name, int Number, int Attributes)
    {
        public bool IsInteger => (Attributes & 0x0f00) < 0x0800;
        public int Width => IsInteger && (Attributes & 0x0fff) == 0x0104 ? 4 : 2;
    }

    private sealed record MsiStrings(int CodePage, IReadOnlyList<string> Values)
    {
        public string Get(int reference) => reference > 0 && reference <= Values.Count
            ? Values[reference - 1]
            : throw new InvalidDataException($"MSI string reference {reference} is out of bounds.");
    }

    private sealed class ReadBudget(long limit)
    {
        private long _used;
        public void Add(long bytes)
        {
            _used = checked(_used + bytes);
            if (_used > limit) throw new InvalidDataException("MSI metadata exceeds the aggregate read limit.");
        }
    }
}
