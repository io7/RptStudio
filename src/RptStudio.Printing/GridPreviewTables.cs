using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

// Normalizes desktop worker cross-tab preview payloads that supply linked "tables"
// into the flat {"rows":[...]} form expected by ReportDocument.PreviewCrossTab,
// reusing PrintData + LinkedTables while preserving the 1 MiB JSON and 5,000-row budgets.
internal static class GridPreviewTables
{
    internal const int MaxJsonBytes = 1024 * 1024;
    internal const int MaxRows = 5000;

    internal static string Normalize(byte[] template, ReportDocument doc, string id, string data)
    {
        if (data is null) return data!;
        if (data.Length > MaxJsonBytes || Encoding.UTF8.GetByteCount(data) > MaxJsonBytes)
            throw new ArgumentException("Choose a JSON file of 1 MiB or less.");

        using var parsedJson = JsonDocument.Parse(data);
        var root = parsedJson.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return data;

        bool hasTables = false, hasRows = false, hasInput = false, hasSubreports = false, hasSubreportParameters = false;
        string? duplicateName = null, unknownName = null;
        JsonElement tablesElement = default, inputElement = default;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seen.Add(prop.Name) && duplicateName == null) duplicateName = prop.Name;
            switch (prop.Name)
            {
                case "tables":
                    hasTables = true;
                    tablesElement = prop.Value;
                    break;
                case "rows":
                    hasRows = true;
                    break;
                case "input":
                    hasInput = true;
                    inputElement = prop.Value;
                    break;
                case "subreports":
                    hasSubreports = true;
                    break;
                case "subreportParameters":
                    hasSubreportParameters = true;
                    break;
                case "reportDate":
                case "reportTime":
                case "parameters":
                    break;
                default:
                    unknownName ??= prop.Name;
                    break;
            }
        }

        if (!hasTables)
        {
            if (hasInput && inputElement.ValueKind == JsonValueKind.Object && HasProperty(inputElement, "tables"))
                throw new ArgumentException("Supply 'tables' at the top level of the cross-tab preview JSON, not inside 'input'.");
            return data;
        }

        if (duplicateName != null) throw new ArgumentException($"Duplicate preview property '{duplicateName}'.");
        if (hasRows) throw new ArgumentException("Choose either rows or tables for the main report.");
        if (hasInput) throw new ArgumentException("Choose either 'input' or 'tables' for cross-tab preview data.");
        if (hasSubreports || hasSubreportParameters)
            throw new ArgumentException("Cross-tab preview does not accept 'subreports' or 'subreportParameters' with 'tables'. Supply tables for the selected report only.");
        if (unknownName != null)
            throw new ArgumentException($"Use 'tables' with optional 'reportDate', 'reportTime', or 'parameters' for cross-tab preview data. Check '{unknownName}'.");
        if (tablesElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Supply tables as an object keyed by saved table alias.");

        PrintClock.Read(root);
        if (root.TryGetProperty("parameters", out var suppliedParameters) && suppliedParameters.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Supply preview parameters as a JSON object.");

        string scope = ResolveGridScope(doc, id);
        if (LegacyArchive.IsArchive(template))
            throw new InvalidDataException("Cross-tab table preview is unavailable for this legacy archive.");
        using var stream = new MemoryStream(template, writable: false);
        var parsed = RptParser.Parse(stream);
        if (!parsed.Success || parsed.Report == null)
            throw new InvalidDataException("This template cannot be read for table preview.");
        var targetReport = ResolveScopeReport(parsed.Report, scope);

        long cellBudget = ValidateTablesAndComputeBudget(tablesElement, targetReport);
        RuntimeOverrides overrides;
        try
        {
            overrides = PrintData.Read(root, targetReport, maxCells: cellBudget);
        }
        catch (ArgumentException ex) when (cellBudget < PrintData.MaxCells && ex.Message.Contains("two million cells", StringComparison.Ordinal))
        {
            throw new ArgumentException("Joined cross-tab preview exceeds 5,000 rows. Choose fewer preview rows.", ex);
        }

        var joined = overrides.Data ?? new DataTable { Locale = CultureInfo.InvariantCulture };
        if (joined.Rows.Count > MaxRows)
            throw new ArgumentException("Joined cross-tab preview exceeds 5,000 rows. Choose fewer preview rows.");

        return SerializeNormalized(root, joined);
    }

    private static bool HasProperty(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
            if (prop.Name == name) return true;
        return false;
    }

    private static string ResolveGridScope(ReportDocument doc, string id)
    {
        if (string.IsNullOrEmpty(id)) throw new ArgumentException("Choose a cross-tab to preview.");
        int separator = id.LastIndexOf(':');
        if (separator < 0) throw new ArgumentException("Choose a cross-tab to preview.");
        string scope = id[..separator];
        var layout = doc.Layout;
        string path = "";
        foreach (var node in scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + node;
            layout = layout.Subreports.FirstOrDefault(s => s.Id == path)?.Layout
                ?? throw new ArgumentException("Choose a cross-tab to preview.");
        }
        if (scope != path || !layout.Sections.SelectMany(s => s.Objects).Any(o => o.Id == id && o.CrossTab != null))
            throw new ArgumentException("Choose a cross-tab to preview.");
        return scope;
    }

    private static ReportDefinition ResolveScopeReport(ReportDefinition root, string scope)
    {
        if (scope.Length == 0) return root;
        foreach (var (placement, childScope) in PrintData.ScopedSubreports(root))
            if (childScope == scope && placement.Report != null)
                return placement.Report;
        throw new ArgumentException("Choose a cross-tab to preview.");
    }

    private static long ValidateTablesAndComputeBudget(JsonElement tablesElement, ReportDefinition report)
    {
        var aliases = PrintData.TableAliases(report);
        if (aliases.Length == 0)
            throw new ArgumentException("This report has no saved tables. Supply preview rows as a JSON array or under 'rows'.");
        var aliasSet = new HashSet<string>(aliases, StringComparer.OrdinalIgnoreCase);
        var tableStats = new Dictionary<string, (int Rows, HashSet<string> Columns)>(StringComparer.OrdinalIgnoreCase);
        long inputCells = 0;

        foreach (var entry in tablesElement.EnumerateObject())
        {
            if (!aliasSet.Contains(entry.Name))
                throw new ArgumentException($"No saved table has the alias '{entry.Name}'.");
            if (tableStats.ContainsKey(entry.Name))
                throw new ArgumentException($"Duplicate data for table '{entry.Name}'.");
            if (entry.Value.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Each dataset must be a JSON array of rows.");
            int rowCount = entry.Value.GetArrayLength();
            if (rowCount > MaxRows)
                throw new ArgumentException($"Table '{entry.Name}' has {rowCount} rows. Cross-tab preview supports up to 5,000 rows per table.");

            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in entry.Value.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each preview row must be a JSON object.");
                foreach (var cell in row.EnumerateObject())
                    columns.Add(cell.Name);
            }

            long cells = (long)rowCount * Math.Max(1, columns.Count);
            if (cells > PrintData.MaxCells - inputCells)
                throw new ArgumentException("Choose fewer rows or columns. Print preview can contain up to two million cells across all datasets.");
            inputCells += cells;
            tableStats.Add(entry.Name, (rowCount, columns));
        }

        var required = aliases.Where(report.ReadsTable).ToArray();
        foreach (var name in required)
            if (!tableStats.ContainsKey(name))
                throw new ArgumentException($"Supply rows for table '{name}'. Use [] for an empty table.");

        var declared = FormulaInputs.Columns(report).ToLookup(c => c.Table, StringComparer.OrdinalIgnoreCase);
        var suppliedColumns = required.SelectMany(n => tableStats[n].Columns).ToHashSet(StringComparer.OrdinalIgnoreCase);
        long extraCells = 0;
        int qualifiedColumns = 0;
        var bareCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in required)
        {
            var (rowCount, columns) = tableStats[name];
            var missing = declared[name]
                .Where(c => suppliedColumns.Contains(c.Column) && !columns.Contains(c.Column))
                .Select(c => c.Column)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            long addCells = (long)rowCount * (Math.Max(1, columns.Count + missing.Length) - Math.Max(1, columns.Count));
            if (addCells > PrintData.MaxCells - inputCells - extraCells)
                throw new ArgumentException("The saved table columns exceed the print preview limit of two million cells. Choose fewer preview rows.");
            extraCells += addCells;
            qualifiedColumns += columns.Count + missing.Length;

            foreach (var col in columns)
                bareCounts[col] = bareCounts.GetValueOrDefault(col) + 1;
            foreach (var col in missing)
                bareCounts[col] = bareCounts.GetValueOrDefault(col) + 1;
        }

        int bareColumns = bareCounts.Count(kv => kv.Value == 1);
        int maxJoinedColumns = Math.Max(1, qualifiedColumns + bareColumns);
        long remainingBudget = PrintData.MaxCells - inputCells - extraCells;
        long joinedBudget = Math.Min(remainingBudget, (long)MaxRows * maxJoinedColumns);
        return inputCells + extraCells + joinedBudget;
    }

    private static string SerializeNormalized(JsonElement root, DataTable joined)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is "reportDate" or "reportTime" or "parameters")
                {
                    prop.WriteTo(writer);
                    CheckJsonRoom(writer, 0);
                }
            }

            writer.WritePropertyName("rows");
            writer.WriteStartArray();
            CheckJsonRoom(writer, 2);

            var columns = joined.Columns.Cast<DataColumn>().ToArray();
            var nameOverhead = new int[columns.Length];
            for (int c = 0; c < columns.Length; c++)
                nameOverhead[c] = Encoding.UTF8.GetByteCount(columns[c].ColumnName) + 4;

            foreach (DataRow row in joined.Rows)
            {
                CheckJsonRoom(writer, 2);
                writer.WriteStartObject();
                for (int c = 0; c < columns.Length; c++)
                {
                    CheckJsonRoom(writer, nameOverhead[c]);
                    writer.WritePropertyName(columns[c].ColumnName);
                    object value = row[c];
                    if (value is null || value == DBNull.Value)
                    {
                        CheckJsonRoom(writer, 4);
                        writer.WriteNullValue();
                    }
                    else
                    {
                        WriteValue(writer, value, columns[c].ColumnName);
                    }
                    CheckJsonRoom(writer, 0);
                }
                writer.WriteEndObject();
                CheckJsonRoom(writer, 0);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            CheckJsonRoom(writer, 0);
        }

        if (buffer.Length > MaxJsonBytes)
            throw new ArgumentException("Joined cross-tab preview data exceeds 1 MiB. Choose fewer rows or smaller values.");
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteValue(Utf8JsonWriter writer, object value, string columnName)
    {
        switch (value)
        {
            case string text:
                CheckJsonRoom(writer, text.Length + 2);
                writer.WriteStringValue(text);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case DateTime dt:
                writer.WriteStringValue(FormatDateTime(dt));
                break;
            default:
                throw new ArgumentException($"Unsupported value type '{value.GetType().Name}' for column '{columnName}'.");
        }
    }

    private static string FormatDateTime(DateTime dt) =>
        dt.TimeOfDay == TimeSpan.Zero
            ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : dt.Ticks % TimeSpan.TicksPerSecond == 0
                ? dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
                : dt.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);

    private static void CheckJsonRoom(Utf8JsonWriter writer, int incomingBytes)
    {
        if (incomingBytes > MaxJsonBytes - (writer.BytesCommitted + writer.BytesPending))
            throw new ArgumentException("Joined cross-tab preview data exceeds 1 MiB. Choose fewer rows or smaller values.");
    }
}
