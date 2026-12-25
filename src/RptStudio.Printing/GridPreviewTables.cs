using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// Desktop cross-tab preview uses print's linked tables but evaluates its own rows and measures.
internal static class GridPreviewTables
{
    private const int MaxJsonBytes = 1024 * 1024;
    private const int MaxRows = 5000;

    internal static string Normalize(byte[] template, ReportLayout layout, string scope, string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length > MaxJsonBytes || Encoding.UTF8.GetByteCount(data) > MaxJsonBytes)
            throw new ArgumentException("Choose a JSON file of 1 MiB or less.");
        if (data.AsSpan().TrimStart().StartsWith("[")) return data;

        using var parsedJson = JsonDocument.Parse(data);
        var root = parsedJson.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return data;
        if (!root.TryGetProperty("tables", out var tables))
        {
            if (root.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
                input.TryGetProperty("tables", out _))
                throw new ArgumentException("Supply 'tables' at the top level of the cross-tab preview JSON, not inside 'input'.");
            return data;
        }

        foreach (var property in PrintData.PreviewProperties(root))
        {
            switch (property.Name)
            {
                case "tables" or "reportDate" or "reportTime" or "dataDate" or "dataTime": break;
                case "parameters":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("Supply preview parameters as a JSON object.");
                    break;
                case "rows": throw new ArgumentException("Choose either rows or tables for the main report.");
                case "input": throw new ArgumentException("Choose either 'input' or 'tables' for cross-tab preview data.");
                case "subreports" or "subreportParameters":
                    throw new ArgumentException("Cross-tab preview does not accept 'subreports' or 'subreportParameters' with 'tables'. Supply tables for the selected report only.");
                default:
                    throw new ArgumentException($"Use 'tables' with optional 'reportDate', 'reportTime', or 'parameters' for cross-tab preview data. Check '{property.Name}'.");
            }
        }
        PrintClock.Read(root);

        if (LegacyArchive.IsArchive(template))
            throw new InvalidDataException("Cross-tab table preview is unavailable for this legacy archive.");
        using var stream = new MemoryStream(template, writable: false);
        var parsed = RptParser.Parse(stream);
        if (!parsed.Success || parsed.Report == null)
            throw new InvalidDataException("This template cannot be read for table preview.");
        PrintStoredReferences.Restore(parsed.Report, layout, template);
        var targetReport = ResolveScopeReport(parsed.Report, scope);
        if (PrintData.TableAliases(targetReport).Length == 0)
            throw new ArgumentException("This report has no saved tables. Supply preview rows as a JSON array or under 'rows'.");

        long remainingCells = PrintData.MaxCells;
        var joined = PrintData.Joined(tables, targetReport, ref remainingCells, maxRows: MaxRows);
        return SerializeNormalized(root, joined);
    }

    private static ReportDefinition ResolveScopeReport(ReportDefinition root, string scope)
    {
        if (scope.Length == 0) return root;
        foreach (var (placement, childScope) in PrintData.ScopedSubreports(root))
            if (childScope == scope && placement.Report != null)
                return placement.Report;
        throw new ArgumentException("Choose a cross-tab to preview.");
    }

    private static string SerializeNormalized(JsonElement root, DataTable joined)
    {
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        PrintData.WriteRefreshSettings(writer, root, includeSubreportParameters: false);
        writer.WriteStartArray("rows");
        CheckJsonSize();
        foreach (DataRow row in joined.Rows)
        {
            writer.WriteStartObject();
            foreach (DataColumn column in joined.Columns)
            {
                CheckJsonSize(column.ColumnName.Length);
                writer.WritePropertyName(column.ColumnName);
                switch (row[column])
                {
                    case DBNull: writer.WriteNullValue(); break;
                    case string text:
                        CheckJsonSize(text.Length);
                        writer.WriteStringValue(text);
                        break;
                    case decimal number: writer.WriteNumberValue(number); break;
                    case bool flag: writer.WriteBooleanValue(flag); break;
                    case DateTime date when date.TimeOfDay == TimeSpan.Zero:
                        writer.WriteStringValue(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        break;
                    case DateTime date: writer.WriteStringValue(date); break;
                    default: throw new ArgumentException($"Unsupported value for column '{column.ColumnName}'.");
                }
                // A join can repeat a long value many times. Charge the actual escaped UTF-8 per cell.
                CheckJsonSize();
            }
            writer.WriteEndObject();
            CheckJsonSize();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        CheckJsonSize();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);

        void CheckJsonSize(int minimumBytes = 0)
        {
            if (writer.BytesCommitted + writer.BytesPending + minimumBytes > MaxJsonBytes)
                throw new ArgumentException("Joined cross-tab preview data exceeds 1 MiB. Choose fewer rows or smaller values.");
        }
    }
}
