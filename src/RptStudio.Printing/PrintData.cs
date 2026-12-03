using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;

namespace RptStudio.Printing;

internal static class PrintData
{
    public static RuntimeOverrides Read(JsonElement data, ReportDefinition report)
    {
        var result = new RuntimeOverrides();
        long remainingCells = 2_000_000;
        if (data.ValueKind == JsonValueKind.Array)
        {
            result.Data = Table(data, report, ref remainingCells);
            return result;
        }
        if (data.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Use a JSON array of rows, or an object containing rows and subreports.");
        var properties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in data.EnumerateObject())
        {
            if (!properties.Add(property.Name)) throw new ArgumentException($"Duplicate preview property '{property.Name}'.");
            switch (property.Name)
            {
                case "rows":
                    result.Data = Table(property.Value, report, ref remainingCells);
                    break;
                case "subreports" when property.Value.ValueKind == JsonValueKind.Object:
                    var children = Descendants(report).ToArray();
                    var assigned = new HashSet<SubreportObject>();
                    foreach (var sub in property.Value.EnumerateObject())
                    {
                        var matches = children.Where(c => c.IsNamed(sub.Name)).ToArray();
                        if (matches.Length == 0) throw new ArgumentException($"No subreport is named '{sub.Name}'.");
                        if (matches.Any(c => !assigned.Add(c))) throw new ArgumentException($"Duplicate data for subreport '{sub.Name}'.");
                        result.SubreportData.Add(sub.Name, Table(sub.Value, matches[0].Report!, ref remainingCells));
                    }
                    break;
                default:
                    throw new ArgumentException($"Use rows and a subreports object for preview data. Check '{property.Name}'.");
            }
        }
        return result;
    }

    private static IEnumerable<SubreportObject> Descendants(ReportDefinition report)
    {
        foreach (var child in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (child.Report == null) continue;
            yield return child;
            foreach (var nested in Descendants(child.Report)) yield return nested;
        }
    }

    private static DataTable Table(JsonElement rows, ReportDefinition report, ref long remainingCells)
    {
        if (rows.ValueKind != JsonValueKind.Array) throw new ArgumentException("Each dataset must be a JSON array of rows.");
        var declared = report.DataSources.SelectMany(s => s.Tables).SelectMany(t => t.Columns.Select(c =>
            (Table: string.IsNullOrEmpty(t.Alias) ? t.Name : t.Alias, Column: c.Name, Type: c.DataType)))
            .Concat(report.Fields.OfType<DatabaseField>().Select(f => (Table: f.TableName, Column: f.ColumnName, Type: f.DataType)));
        var dates = declared.SelectMany(c => new[] { (Name: c.Table + "." + c.Column, c.Type), (Name: c.Column, c.Type) })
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
        }
        return table;
    }
}
