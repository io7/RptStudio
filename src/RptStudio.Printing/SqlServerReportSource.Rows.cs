using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OpenMcdf;
using RptStudio.Core;

namespace RptStudio.Printing;

public static partial class SqlServerReportSource
{
    private const int MaxRows = 10_000;

    public static async Task<PrintedReport> PrintAsync(byte[] template, SqlServerSelection selection, JsonElement previous,
        JsonElement ranges = default, string? reportPath = null)
    {
        VerifyReport(template, selection);
        using var data = WithConnection(selection.Connection, connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = RowsQuery(selection, Catalog(connection));
            command.CommandTimeout = 20;
            using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            return PreviewData(ReadJson(reader), selection.Table, previous);
        });
        var result = await PrintedReport.RenderAsync(template, data.RootElement, ranges, reportPath: reportPath);
        int count = data.RootElement.GetProperty("tables").GetProperty(selection.Table.Name).GetArrayLength();
        return result with { RefreshedData = data.RootElement.GetRawText(),
            RefreshMessage = count == 1 ? "Loaded 1 row from SQL Server." : $"Loaded {count} rows from SQL Server." };
    }

    internal static void VerifyReport(byte[] template, SqlServerSelection selection)
    {
        if (selection?.Table is not { Columns.Length: >= 1 and <= 256 } table ||
            table.Columns.Any(c => c == null) || selection.Connection == null) throw MissingChoice();
        var layout = ReportDocument.Open(template).Layout;
        if (PrintOlapGrids.Refusal(layout) is { } refusal) throw new InvalidDataException(refusal);
        if (layout.LegacyArchive != null || layout.Subreports.Count != 0)
            throw new InvalidDataException("SQL Server preview supports a single table or view without subreports.");
        using var root = RootStorage.Open(new MemoryStream(template, writable: false));
        // Match opening the report. The stored stream fits in the template, while
        // the expanded schema has its own budget.
        int budget = ContentsCodec.MaxPayloadSize;
        var columns = SavedDatabaseSchema.Read(root, template.Length, ref budget);
        var expected = table.Columns.Select(c => table.Name + "." + c.Name).ToHashSet(StringComparer.Ordinal);
        if (columns.Count != table.Columns.Length || expected.Count != table.Columns.Length ||
            !expected.SetEquals(layout.DatabaseFields) || !expected.SetEquals(columns.Select(c => c.Source)))
            throw new InvalidDataException("Choose the table or view that matches every field in this report.");
        foreach (var column in columns)
        {
            string? kind = column.Type switch { 11 => "Text", 4 => "Integer", 6 => "Number", 16 => "Decimal", _ => null };
            if (kind == null || !table.Columns.Any(c => c.Name == column.Name && c.Type == kind))
                throw new InvalidDataException("A SQL Server field type differs from the report. Check the source or create a new report.");
        }
    }

    internal static string RowsQuery(SqlServerSelection selection, SqlServerObject[] catalog)
    {
        var table = Resolve(selection, catalog);
        var order = table.Columns.SingleOrDefault(c => c.Name == selection.OrderBy)
            ?? throw new InvalidDataException("Choose a selected field for the preview row order.");
        // Every identifier below comes from the server catalog. The report supplies no SQL.
        static string Quote(string value) => "[" + value.Replace("]", "]]") + "]";
        static string Field(SqlServerColumn column)
        {
            string key = Quote(column.Name);
            return column.SqlType switch
            {
                "money" or "smallmoney" => $"CONVERT(decimal(19,4), t.{key}) AS {key}",
                "bit" => $"CONVERT(int, t.{key}) AS {key}",
                _ => $"t.{key}"
            };
        }
        // Ask for one extra row to distinguish a full result from a truncated one. Read
        // JSON as text so neither a driver locale nor a JS number round-trip changes a value.
        int limit = Math.Min(MaxRows, PrintData.MaxCells / table.Columns.Length) + 1;
        return $"""
            SELECT TOP ({limit}) {string.Join(", ", table.Columns.Select(Field))}
            FROM {Quote(table.Schema)}.{Quote(table.Name)} AS t
            ORDER BY t.{Quote(order.Name)} ASC
            FOR JSON PATH, INCLUDE_NULL_VALUES
            """;
    }

    internal static string ReadJson(DbDataReader reader)
    {
        // SQL Server can split one FOR JSON result across physical rows.
        var text = new StringBuilder();
        char[] buffer = new char[4096];
        if (reader.FieldCount != 1) throw Changed();
        // FOR JSON can return no physical rows for an empty result. Only this case means [].
        if (!reader.Read()) return "[]";
        do
        {
            long offset = 0;
            while (true)
            {
                long count = reader.GetChars(0, offset, buffer, 0, buffer.Length);
                if (count <= 0) break;
                if (text.Length + count > PrintData.MaxJsonBytes) throw TooLarge();
                text.Append(buffer, 0, (int)count);
                offset += count;
            }
        } while (reader.Read());
        return text.ToString();
    }

    internal static JsonDocument PreviewData(string rows, SqlServerObject table, JsonElement previous)
    {
        if (Encoding.UTF8.GetByteCount(rows) > PrintData.MaxJsonBytes) throw TooLarge();
        try
        {
            using var batch = JsonDocument.Parse(rows);
            if (batch.RootElement.ValueKind != JsonValueKind.Array) throw Changed();
            int count = batch.RootElement.GetArrayLength();
            if (count > MaxRows || (long)count * table.Columns.Length > PrintData.MaxCells) throw TooLarge();
            var types = table.Columns.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in batch.RootElement.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) throw Changed();
                names.Clear();
                foreach (var pair in row.EnumerateObject())
                {
                    if (!names.Add(pair.Name) || !types.TryGetValue(pair.Name, out var type)) throw Changed();
                    var value = pair.Value;
                    if (value.ValueKind == JsonValueKind.Null) continue;
                    if (type == "Text" ? value.ValueKind != JsonValueKind.String :
                        value.ValueKind != JsonValueKind.Number || !(type switch
                        {
                            "Integer" => value.TryGetInt64(out _),
                            "Decimal" => value.TryGetDecimal(out _),
                            "Number" => CheckNumber(value),
                            _ => false
                        })) throw Changed();
                }
                if (names.Count != types.Count) throw Changed();
            }
            using var bytes = new MemoryStream();
            using (var json = new Utf8JsonWriter(bytes))
            {
                json.WriteStartObject();
                PrintData.WriteRefreshSettings(json, previous, includeSubreportParameters: false);
                DataClock.At(DateTime.Now).Write(json);
                json.WriteStartObject("tables");
                json.WritePropertyName(table.Name);
                json.WriteRawValue(rows, skipInputValidation: true); // Parsed and checked above.
                json.WriteEndObject();
                json.WriteEndObject();
            }
            if (bytes.Length > PrintData.MaxJsonBytes) throw TooLarge();
            return JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        }
        catch (JsonException)
        {
            throw new InvalidDataException("SQL Server returned incomplete preview data. Try refreshing again.");
        }
    }

    private static bool CheckNumber(JsonElement value)
    {
        // PrintData reads all JSON numbers as decimals. Parsing a very small rate
        // can succeed while rounding it to zero. Compare at the source precision.
        if (value.TryGetDouble(out var source) && double.IsFinite(source) &&
            value.TryGetDecimal(out var number) &&
            double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) == source)
            return true;
        throw new InvalidDataException("A SQL Server number would lose precision in print preview. Convert it to text in a view or choose another field.");
    }

    private static InvalidDataException TooLarge() =>
        new("SQL Server preview exceeds 10,000 rows, two million cells or 8 MiB. Choose fewer fields or a smaller view.");
}
