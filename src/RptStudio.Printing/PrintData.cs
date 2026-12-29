using System.Data;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;
using static RptStudio.Core.FormulaInputs;

namespace RptStudio.Printing;

internal static class PrintData
{
    // One JSON snapshot can contain a parent and several child sources. Each reader
    // checks the bounds as it reads. Joined tables also charge cells during expansion.
    internal const int MaxJsonBytes = 8 * 1024 * 1024;
    internal const int MaxCells = GroupSelection.MaxCells;

    // Check the caller's UTF-8 slice once. Projecting a child can re-escape
    // characters and make an otherwise valid snapshot appear larger.
    internal static void CheckInputSize(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Undefined && JsonMarshal.GetRawUtf8Value(data).Length > MaxJsonBytes)
            throw new ArgumentException("Choose fewer rows or smaller values. Print preview data is limited to 8 MiB.", nameof(data));
    }

    // Only user inputs cross a refresh. The source supplies every row again.
    internal static void WriteRefreshSettings(Utf8JsonWriter writer, JsonElement previous, bool includeSubreportParameters)
    {
        if (previous.ValueKind != JsonValueKind.Object) return;
        foreach (var property in previous.EnumerateObject())
        {
            if (property.Name is "parameters" or "reportDate" or "reportTime" ||
                (includeSubreportParameters && property.Name == "subreportParameters"))
                property.WriteTo(writer);
        }
    }

    public static RuntimeOverrides Read(JsonElement data, ReportDefinition report, Dictionary<DataRow, JsonElement>? sourceRows = null,
        IReadOnlyDictionary<ReportDefinition, HashSet<string>>? pictureFields = null)
    {
        var result = new RuntimeOverrides();
        long remainingCells = MaxCells;
        if (data.ValueKind == JsonValueKind.Array)
        {
            result.Data = Table(data, report, ref remainingCells, sourceRows: sourceRows);
            return result;
        }
        if (data.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Use a JSON array of rows, or an object containing rows or tables and optional subreports.");
        foreach (var property in PreviewProperties(data))
        {
            switch (property.Name)
            {
                case "reportDate":
                case "reportTime": // Read once for the whole printed report.
                case "dataDate":
                case "dataTime":
                case "parameters": // Applied after reading the native saved values.
                    break;
                case "subreportParameters":
                    PrintSubreportParameters.Read(report, property.Value);
                    break;
                case "rows":
                case "tables":
                    if (result.Data != null) throw new ArgumentException("Choose either rows or tables for the main report.");
                    result.Data = property.Name == "rows" ? Table(property.Value, report, ref remainingCells, sourceRows: sourceRows)
                        : Joined(property.Value, report, ref remainingCells, pictureFields?.GetValueOrDefault(report));
                    break;
                case "subreports":
                    foreach (var (sub, child) in SubreportInputs(property.Value, report))
                    {
                        var value = sub.Value;
                        if (value.ValueKind == JsonValueKind.Array)
                            result.SubreportData.Add(sub.Name, Table(value, child, ref remainingCells, sourceRows: sourceRows));
                        else
                            result.SubreportData.Add(sub.Name, Joined(value.GetProperty("tables"), child, ref remainingCells, pictureFields?.GetValueOrDefault(child)));
                    }
                    break;
                default:
                    throw new ArgumentException($"Use rows or tables and optional parameters or subreports for preview data. Check '{property.Name}'.");
            }
        }
        return result;
    }

    internal static IEnumerable<JsonProperty> PreviewProperties(JsonElement data)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new ArgumentException($"Duplicate preview property '{property.Name}'.");
            yield return property;
        }
    }

    // A placement name, report name and numeric scope can all address the same child.
    // Resolve aliases before projecting rows for either the full report or a preview tab.
    internal static IEnumerable<(JsonProperty Entry, ReportDefinition Child)> SubreportInputs(JsonElement entries, ReportDefinition report)
    {
        if (entries.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Supply subreports as an object keyed by placement or report name.");
        var children = ScopedSubreports(report).ToArray();
        var assigned = new HashSet<SubreportObject>();
        foreach (var entry in entries.EnumerateObject())
        {
            var matches = ResolveSubreportKey(children, entry.Name);
            if (matches.Any(c => !assigned.Add(c))) throw new ArgumentException($"Duplicate data for subreport '{entry.Name}'.");
            var value = entry.Value;
            if (value.ValueKind != JsonValueKind.Array && !(value.ValueKind == JsonValueKind.Object &&
                value.EnumerateObject().Count() == 1 && value.TryGetProperty("tables", out _)))
                throw new ArgumentException($"Supply a row array or a tables object for subreport '{entry.Name}'.");
            yield return (entry, matches[0].Report!);
        }
    }

    internal static Dictionary<ReportDefinition, (ReportLayout Layout, HashSet<DataTable> Tables)> Scopes(
        ReportDefinition report, ReportLayout layout, RuntimeOverrides data, SubreportCompanions? companions = null)
    {
        var scopes = new Dictionary<ReportDefinition, (ReportLayout Layout, HashSet<DataTable> Tables)>();
        var visited = new HashSet<(ReportDefinition Report, DataTable? Rows)>();
        Collect(report, layout, "", data.Data);
        return scopes;

        // One embedded definition may have several placements with distinct datasets.
        // Choose its print fields once, after finding all the datasets that must supply them.
        void Collect(ReportDefinition definition, ReportLayout scope, string path, DataTable? table)
        {
            if (!visited.Add((definition, table))) return;
            if (!scopes.TryGetValue(definition, out var entry))
            {
                entry = (scope, []);
                scopes.Add(definition, entry);
            }
            if (table != null) entry.Tables.Add(table);
            foreach (var sub in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                string childPath = ChildScope(path, sub);
                var child = scope.Subreports.FirstOrDefault(s => s.Id == childPath);
                if (child == null || sub.Report == null) continue;
                var source = companions?.Source(sub) ?? sub;
                string? name = data.SubreportData.Keys.FirstOrDefault(key => Matches(source, childPath, key));
                Collect(sub.Report, child.Layout, childPath, name == null ? null : data.SubreportData[name]);
            }
        }
    }

    internal static DataColumn? FindColumn(DataTable data, string fieldName) => GroupSelection.FindColumn(data, fieldName);

    internal static long AvailableCells(RuntimeOverrides data) =>
        MaxCells - data.SubreportData.Values.Append(data.Data).OfType<DataTable>().Distinct()
            .Sum(t => (long)t.Rows.Count * Math.Max(1, t.Columns.Count));

    // An unreadable design is not a child with no rows. Both offline refreshes replace
    // the entire snapshot, so neither can silently leave a child out.
    internal static void CheckRefreshDesigns(ReportDefinition report, ReportLayout layout)
    {
        var available = AvailableScopes(layout).ToHashSet(StringComparer.Ordinal);
        foreach (var (placement, scope) in ScopedSubreports(report, includeUnavailable: true))
            if (placement.Report == null || !available.Contains(scope))
                throw new InvalidDataException($"Cannot read the embedded design for {placement.Name} ({scope}).");
    }

    private static IEnumerable<string> AvailableScopes(ReportLayout layout)
    {
        foreach (var child in layout.Subreports)
        {
            yield return child.Id;
            foreach (var scope in AvailableScopes(child.Layout)) yield return scope;
        }
    }

    internal static IEnumerable<SubreportObject> Descendants(ReportDefinition report) =>
        ScopedSubreports(report).Select(child => child.Placement);

    internal static string ChildScope(string parent, SubreportObject child) =>
        FormattableString.Invariant($"{parent}/{child.SubdocumentIndex}");

    internal static bool IsScope(string key) => key.StartsWith('/') &&
        key[1..].Split('/').All(segment => segment.Length > 0 && segment.All(char.IsAsciiDigit));

    internal static bool Matches(SubreportObject child, string scope, string key) =>
        IsScope(key) ? scope == key : child.IsNamed(key);

    internal static SubreportObject[] ResolveSubreportKey(
        IEnumerable<(SubreportObject Placement, string Scope)> children, string key, string? paramName = null)
    {
        var matches = children.Where(c => Matches(c.Placement, c.Scope, key)).ToArray();
        if (matches.Length == 0) throw new ArgumentException($"No subreport is named '{key}'.", paramName);
        // One design can have several placements. Distinct designs can also share a file name.
        var scopes = matches.Select(c => c.Scope).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (scopes.Length > 1)
            throw new ArgumentException($"Subreport key '{key}' matches multiple subreports. Use a structural scope such as '{scopes[0]}' or '{scopes[1]}'.", paramName);
        // A shared parent can lead us to the same nested placement more than once.
        return matches.Select(c => c.Placement).Distinct().ToArray();
    }

    internal static IEnumerable<(SubreportObject Placement, string Scope)> ScopedSubreports(ReportDefinition report, string parent = "", bool includeUnavailable = false)
    {
        foreach (var child in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            string scope = ChildScope(parent, child);
            if (includeUnavailable || child.Report != null) yield return (child, scope);
            if (child.Report != null)
                foreach (var nested in ScopedSubreports(child.Report, scope, includeUnavailable)) yield return nested;
        }
    }

    // The editor starts with no preview rows. Once rows are supplied, an omitted child
    // differs from a child explicitly given an empty table. Report it only if the
    // engine actually asks for that child's data during the final rendering pass.
    internal static Dictionary<string, string> MissingSubreportWarnings(ReportDefinition report, RuntimeOverrides data,
        IReadOnlyDictionary<string, SubreportObject> placements, IReadOnlyDictionary<string, DataTable> supplied,
        SubreportCompanions? companions)
    {
        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        if (placements.Count == 0 || (data.Data?.Rows.Count is not > 0 && !data.SubreportData.Values.Any(t => t.Rows.Count > 0)))
            return messages;

        var scopes = ScopedSubreports(report).ToDictionary(p => p.Placement, p => p.Scope);
        foreach (var (stem, child) in placements)
        {
            if (supplied.ContainsKey(stem) || child.OnDemand || child.SuppressOverride == true ||
                child.Report == null || TableAliases(child.Report).Length == 0) continue;
            string name = companions?.PlacementName(stem) ?? child.SubreportName;
            if (name.Length == 0) name = child.ReportName;
            messages.Add(stem, $"Subreport {name} ({scopes[child]}) has no preview data. " +
                "Supply its rows under 'subreports' or use [] for an empty result.");
        }
        return messages;
    }

    internal static string[] TableAliases(ReportDefinition report)
    {
        var names = report.DataSources.SelectMany(s => s.Tables).Select(t => t.Alias.Length > 0 ? t.Alias : t.Name).ToArray();
        return (names.Length > 0 ? names.AsEnumerable() : report.Fields.OfType<DatabaseField>().Select(f => f.TableName))
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string Describe(ReportDefinition report)
    {
        var lines = new List<string>();
        void DescribeTables(string section, ReportDefinition definition)
        {
            var aliases = TableAliases(definition);
            if (aliases.Length == 0) return;
            if (lines.Count != 0) lines.Add("");
            lines.Add(section);
            var fields = Columns(definition).ToLookup(c => c.Table, StringComparer.OrdinalIgnoreCase);
            foreach (var alias in aliases)
            {
                var columns = fields[alias].Select(c => c.Column).Distinct(StringComparer.OrdinalIgnoreCase);
                lines.Add($"{alias} ({string.Join(", ", columns)})");
            }
            foreach (var link in definition.TableLinks)
            {
                string op = link.Operator switch { LinkOperator.GreaterThan => ">", LinkOperator.LessThan => "<",
                    LinkOperator.GreaterOrEqual => ">=", LinkOperator.LessOrEqual => "<=", LinkOperator.NotEqual => "!=", _ => "=" };
                lines.Add($"{link.SourceTable}.{link.SourceColumn} {op} {link.TargetTable}.{link.TargetColumn} ({link.JoinType})");
            }
        }
        DescribeTables("Main report", report);
        foreach (var sub in Descendants(report))
            DescribeTables("Subreport " + (sub.SubreportName.Length == 0 ? sub.Name : sub.SubreportName), sub.Report!);
        return string.Join(Environment.NewLine, lines);
    }

    internal static DataTable Joined(JsonElement input, ReportDefinition report, ref long remainingCells,
        HashSet<string>? pictureFields = null, int maxRows = int.MaxValue)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply tables as an object keyed by saved table alias.");
        var aliases = TableAliases(report);
        var tables = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in input.EnumerateObject())
        {
            if (!aliases.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"No saved table has the alias '{entry.Name}'.");
            if (tables.ContainsKey(entry.Name)) throw new ArgumentException($"Duplicate data for table '{entry.Name}'.");
            if (entry.Value.ValueKind == JsonValueKind.Array && entry.Value.GetArrayLength() > maxRows)
                throw new ArgumentException(FormattableString.Invariant($"Table '{entry.Name}' exceeds the preview limit of {maxRows:N0} rows."));
            tables.Add(entry.Name, Table(entry.Value, report, ref remainingCells, entry.Name));
        }
        // Older readers do not count a database picture as a table reference. Include an
        // otherwise unused alias when the caller actually supplied a picture from it.
        bool SuppliesPicture(string alias) => pictureFields is { Count: > 0 } && tables.TryGetValue(alias, out var table)
            && table.Columns.Cast<DataColumn>().Any(c => pictureFields.Contains(alias + "." + c.ColumnName)
                && table.Rows.Cast<DataRow>().Any(row => !row.IsNull(c)));
        var required = aliases.Where(alias => report.ReadsTable(alias) || SuppliesPicture(alias)).ToArray();
        foreach (var name in required)
            if (!tables.ContainsKey(name)) throw new ArgumentException($"Supply rows for table '{name}'. Use [] for an empty table.");
        // With one source and no links, flat rows already give every field an unambiguous
        // binding. Reuse the charged cells instead of allocating two aliases for each one.
        // A dotted column can itself look like a qualified name, so keep its original mapping.
        if (aliases.Length == 1 && required.Length == 1 && report.TableLinks.Count == 0 &&
            tables[required[0]].Columns.Cast<DataColumn>().All(c => !c.ColumnName.Contains('.')))
            return tables[required[0]];
        var lacking = PrintMissingColumns.In(tables, report);

        foreach (var key in report.TableLinks.SelectMany(l => new[] { (Table: l.SourceTable, Column: l.SourceColumn), (Table: l.TargetTable, Column: l.TargetColumn) }).Distinct())
            if (tables.TryGetValue(key.Table, out var table) && table.Rows.Count > 0 && !table.Columns.Contains(key.Column))
                throw new ArgumentException($"Table '{key.Table}' needs its link column '{key.Column}'.");

        // Keep an absent column null in its own table. A bare column from the other side
        // of an outer join must never supply its value when the renderer qualifies fields.
        var declared = Columns(report).ToLookup(c => c.Table, StringComparer.OrdinalIgnoreCase);
        var supplied = required.SelectMany(n => tables[n].Columns.Cast<DataColumn>().Select(c => c.ColumnName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in required)
        {
            var table = tables[name];
            var missing = declared[name].Where(c => supplied.Contains(c.Column) && !table.Columns.Contains(c.Column))
                .DistinctBy(c => c.Column, StringComparer.OrdinalIgnoreCase).ToArray();
            long extraCells = (long)table.Rows.Count * (Math.Max(1, table.Columns.Count + missing.Length) - Math.Max(1, table.Columns.Count));
            if (extraCells > remainingCells)
                throw new ArgumentException("The saved table columns exceed the print preview limit of two million cells. Choose fewer preview rows.");
            remainingCells -= extraCells;
            foreach (var column in missing)
                table.Columns.Add(column.Column, column.Type switch {
                    "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                    "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Decimal" or "Currency" => typeof(decimal),
                    _ => typeof(string) });
        }
        var joined = LinkedTables.Join(report.TableLinks, required, tables, remainingCells, maxRows);
        remainingCells -= (long)joined.Rows.Count * Math.Max(1, joined.Columns.Count);
        PrintMissingColumns.Note(joined, lacking);
        return joined;
    }

    private static DataTable Table(JsonElement rows, ReportDefinition report, ref long remainingCells, string? alias = null,
        Dictionary<DataRow, JsonElement>? sourceRows = null)
    {
        if (rows.ValueKind != JsonValueKind.Array) throw new ArgumentException("Each dataset must be a JSON array of rows.");
        var dates = Columns(report).Where(c => alias == null || c.Table.Equals(alias, StringComparison.OrdinalIgnoreCase)).SelectMany(c => new[] { (Name: c.Table + "." + c.Column, c.Type), (Name: c.Column, c.Type) })
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.All(c => c.Type == "DateTime"))
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A Time column has no date. Its value arrives with the date the source happened to give
        // it, or with none (saved rows), and must group, sort and print as the time alone.
        var times = report.Fields.OfType<DatabaseField>().Where(f => alias == null || f.TableName.Equals(alias, StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => new[] { (Name: f.TableName + "." + f.ColumnName, f.TimeOnly), (Name: f.ColumnName, f.TimeOnly) })
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.All(f => f.TimeOnly))
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var types = new Dictionary<string, Type?>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each preview row must be a JSON object.");
            seen.Clear();
            foreach (var cell in row.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(cell.Name) || !seen.Add(cell.Name)) throw new ArgumentException("Each row needs distinct, nonempty column names.");
                Type? type = cell.Value.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => dates.Contains(cell.Name) ? typeof(DateTime) : typeof(string),
                    JsonValueKind.Number => typeof(decimal),
                    JsonValueKind.True or JsonValueKind.False => typeof(bool),
                    _ => throw new ArgumentException($"Use a scalar value for column '{cell.Name}'.")
                };
                types.TryGetValue(cell.Name, out var existing);
                if (existing != null && type != null && existing != type)
                    throw new ArgumentException($"Use one value type for column '{cell.Name}'.");
                types[cell.Name] = existing ?? type;
            }
            // DataTable reserves storage for every column, including the missing cells of sparse JSON.
            if ((long)rows.GetArrayLength() * Math.Max(1, types.Count) > remainingCells)
                throw new ArgumentException("Choose fewer rows or columns. Print preview can contain up to two million cells across all datasets.");
        }
        remainingCells -= (long)rows.GetArrayLength() * Math.Max(1, types.Count);
        var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var (name, type) in types) table.Columns.Add(name, type ?? typeof(string));
        foreach (var item in rows.EnumerateArray())
        {
            var row = table.NewRow();
            foreach (var cell in item.EnumerateObject())
            {
                var value = cell.Value;
                if (value.ValueKind == JsonValueKind.Null) continue;
                row[cell.Name] = value.ValueKind switch
                {
                    JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
                    JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                    JsonValueKind.String when types[cell.Name] != typeof(DateTime) => value.GetString()!,
                    JsonValueKind.String when times.Contains(cell.Name) && TimeOnly.TryParseExact(value.GetString(), "HH:mm:ss.FFFFFFF",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) => TimeValues.OnDay(time),
                    JsonValueKind.String when value.TryGetDateTime(out var date) =>
                        times.Contains(cell.Name) ? TimeValues.OnDay(date) : date,
                    _ => throw new ArgumentException($"Invalid value for '{cell.Name}'. Use an ISO date or a supported decimal number.")
                };
            }
            table.Rows.Add(row);
            if (sourceRows != null && item.GetPropertyCount() < table.Columns.Count) sourceRows.Add(row, item);
        }
        return table;
    }
}
