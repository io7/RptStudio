using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using static RptStudio.Core.FormulaInputs;

namespace RptStudio.Printing;

internal static class PrintData
{
    public static RuntimeOverrides Read(JsonElement data, ReportDefinition report, Dictionary<DataRow, JsonElement>? sourceRows = null)
    {
        var result = new RuntimeOverrides();
        long remainingCells = 2_000_000;
        if (data.ValueKind == JsonValueKind.Array)
        {
            result.Data = Table(data, report, ref remainingCells, sourceRows: sourceRows);
            return result;
        }
        if (data.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Use a JSON array of rows, or an object containing rows or tables and optional subreports.");
        var properties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (!properties.Add(property.Name)) throw new ArgumentException($"Duplicate preview property '{property.Name}'.");
            switch (property.Name)
            {
                case "reportDate": // Read once for the whole printed report.
                case "parameters": // Applied after reading the native saved values.
                    break;
                case "subreportParameters":
                    PrintSubreportParameters.Read(report, property.Value);
                    break;
                case "rows":
                case "tables":
                    if (result.Data != null) throw new ArgumentException("Choose either rows or tables for the main report.");
                    result.Data = property.Name == "rows" ? Table(property.Value, report, ref remainingCells, sourceRows: sourceRows)
                        : Joined(property.Value, report, ref remainingCells);
                    break;
                case "subreports" when property.Value.ValueKind == JsonValueKind.Object:
                    var children = ScopedSubreports(report).ToArray();
                    var assigned = new HashSet<SubreportObject>();
                    foreach (var sub in property.Value.EnumerateObject())
                    {
                        var matches = children.Where(c => Matches(c.Placement, c.Scope, sub.Name)).Select(c => c.Placement).ToArray();
                        if (matches.Length == 0) throw new ArgumentException($"No subreport is named '{sub.Name}'.");
                        if (matches.Any(c => !assigned.Add(c))) throw new ArgumentException($"Duplicate data for subreport '{sub.Name}'.");
                        var child = matches[0].Report!;
                        var value = sub.Value;
                        if (value.ValueKind == JsonValueKind.Array)
                            result.SubreportData.Add(sub.Name, Table(value, child, ref remainingCells, sourceRows: sourceRows));
                        else if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 1 && value.TryGetProperty("tables", out var tables))
                            result.SubreportData.Add(sub.Name, Joined(tables, child, ref remainingCells));
                        else
                            throw new ArgumentException($"Supply a row array or a tables object for subreport '{sub.Name}'.");
                    }
                    break;
                default:
                    throw new ArgumentException($"Use rows or tables and optional parameters or subreports for preview data. Check '{property.Name}'.");
            }
        }
        return result;
    }

    internal static IEnumerable<SubreportObject> Descendants(ReportDefinition report) =>
        ScopedSubreports(report).Select(child => child.Placement);

    internal static string ChildScope(string parent, SubreportObject child) =>
        FormattableString.Invariant($"{parent}/{child.SubdocumentIndex}");

    internal static bool IsScope(string key) => key.StartsWith('/') &&
        key[1..].Split('/').All(segment => segment.Length > 0 && segment.All(char.IsAsciiDigit));

    internal static bool Matches(SubreportObject child, string scope, string key) =>
        IsScope(key) ? scope == key : child.IsNamed(key);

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

    private static DataTable Joined(JsonElement input, ReportDefinition report, ref long remainingCells)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply tables as an object keyed by saved table alias.");
        var aliases = TableAliases(report);
        var tables = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in input.EnumerateObject())
        {
            if (!aliases.Contains(entry.Name, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"No saved table has the alias '{entry.Name}'.");
            if (tables.ContainsKey(entry.Name)) throw new ArgumentException($"Duplicate data for table '{entry.Name}'.");
            tables.Add(entry.Name, Table(entry.Value, report, ref remainingCells, entry.Name));
        }
        var required = aliases.Where(report.ReadsTable).ToArray();
        foreach (var name in required)
            if (!tables.ContainsKey(name)) throw new ArgumentException($"Supply rows for table '{name}'. Use [] for an empty table.");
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
        var joined = LinkedTables.Join(report.TableLinks, required, tables, remainingCells);
        remainingCells -= (long)joined.Rows.Count * Math.Max(1, joined.Columns.Count);
        return joined;
    }

    private static DataTable Table(JsonElement rows, ReportDefinition report, ref long remainingCells, string? alias = null,
        Dictionary<DataRow, JsonElement>? sourceRows = null)
    {
        if (rows.ValueKind != JsonValueKind.Array) throw new ArgumentException("Each dataset must be a JSON array of rows.");
        var dates = Columns(report).Where(c => alias == null || c.Table.Equals(alias, StringComparison.OrdinalIgnoreCase)).SelectMany(c => new[] { (Name: c.Table + "." + c.Column, c.Type), (Name: c.Column, c.Type) })
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.All(c => c.Type == "DateTime"))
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
                    JsonValueKind.String when value.TryGetDateTime(out var date) => date,
                    _ => throw new ArgumentException($"Invalid value for '{cell.Name}'. Use an ISO date or a supported decimal number.")
                };
            }
            table.Rows.Add(row);
            if (sourceRows != null && item.GetPropertyCount() < table.Columns.Count) sourceRows.Add(row, item);
        }
        return table;
    }
}
