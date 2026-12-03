using System.Data;
using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintRecordFormulas
{
    private static IEnumerable<string> Fields(CrossTabObject grid) =>
        grid.RowGroupFields.Concat(grid.ColumnGroupFields).Concat(grid.Cells.Select(c => c.FieldName)).Where(f => f.StartsWith('@'));

    internal static bool HasFormulas(ReportDefinition report) =>
        report.Groups.Any(g => g.FieldName.StartsWith('@')) ||
        report.Sections.SelectMany(s => s.Objects).Any(o => o is CrossTabObject grid && Fields(grid).Any()
            || o is SubreportObject { Report: { } child } && HasFormulas(child));

    internal static void Apply(ReportDefinition report, ReportLayout layout, RuntimeOverrides data,
        IReadOnlyDictionary<DataRow, JsonElement> originals, DateOnly reportDate)
    {
        long remaining = 2_000_000 - data.SubreportData.Values.Append(data.Data).OfType<DataTable>().Distinct()
            .Sum(t => (long)t.Rows.Count * Math.Max(1, t.Columns.Count));
        var visited = new HashSet<(ReportDefinition Report, DataTable? Rows)>();
        Visit(report, layout, "", data.Data);

        void Visit(ReportDefinition definition, ReportLayout scope, string path, DataTable? table)
        {
            if (!visited.Add((definition, table))) return;
            var objects = definition.Sections.SelectMany(s => s.Objects);
            var grids = objects.OfType<CrossTabObject>().ToArray();
            var groupKeys = definition.Groups.Select(g => g.FieldName).Where(f => f.StartsWith('@'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var groupFormulas = table is { Rows.Count: > 0 } && !definition.ConvertDatabaseNulls && groupKeys.Count > 0
                ? definition.Fields.OfType<FormulaField>().Where(f => groupKeys.Contains("@" + f.Name) &&
                    scope.Formulas.ContainsKey(f.Name) && CrystalExpressions.IsNumericRecordGroup(f)).ToArray() : [];
            var fields = grids.SelectMany(Fields).Concat(groupFormulas.Select(f => "@" + f.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (table != null && fields.Length > 0)
            {
                remaining -= (long)fields.Length * table.Rows.Count;
                if (remaining < 0) throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
                var sourceColumns = table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray();
                // Formula results follow the DataRow through filtering and reordering. A flat input
                // also retains which fields it supplied, including an explicit null override.
                JsonElement Inputs(DataRow row)
                {
                    var names = originals.TryGetValue(row, out var sparse)
                        ? sparse.EnumerateObject().Select(f => f.Name) : sourceColumns.AsEnumerable();
                    return JsonSerializer.SerializeToElement(names.ToDictionary(name => name, name => row.IsNull(name) ? null : row[name]));
                }
                var records = table.Rows.Cast<DataRow>();
                var projected = RecordFormulas.Project(records.Select(Inputs), scope, fields, reportDate);
                Bind(definition, grids, groupFormulas, table, fields, records.Zip(projected));
            }
            foreach (var sub in objects.OfType<SubreportObject>())
            {
                string childPath = path + "/" + sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture);
                var child = scope.Subreports.FirstOrDefault(s => s.Id == childPath);
                if (child == null || sub.Report == null) continue;
                string? name = data.SubreportData.Keys.FirstOrDefault(key => sub.IsNamed(key));
                Visit(sub.Report, child.Layout, childPath, name == null ? null : data.SubreportData[name]);
            }
        }
    }

    // Give the converter a typed field for each calculated value in this render.
    private static void Bind(ReportDefinition report, CrossTabObject[] grids, FormulaField[] groupFormulas, DataTable table, string[] fields,
        IEnumerable<(DataRow Row, JsonElement Values)> rows)
    {
        var columns = new Dictionary<string, DataColumn>(StringComparer.OrdinalIgnoreCase);
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).Concat(table.Columns.Cast<DataColumn>().Select(c => c.ColumnName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        foreach (string field in fields)
        {
            string name;
            do { name = "RptStudioRecordValue" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            var definition = report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.TrimStart('@').Equals(field[1..], StringComparison.OrdinalIgnoreCase));
            string type = definition?.ResultType ?? "String";
            var column = table.Columns.Add(name, type switch {
                "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" => typeof(decimal),
                _ => typeof(string) });
            columns.Add(field, column);
            report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = type });
        }
        foreach (var (row, record) in rows)
        {
            foreach (var (field, column) in columns)
            {
                var value = record.GetProperty(field);
                if (value.ValueKind != JsonValueKind.Null) row[column] = value.ValueKind switch {
                    JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
                    JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                    JsonValueKind.String => value.GetString()!,
                    _ => throw new ArgumentException($"Report formula '{field}' must return a scalar value.") };
            }
        }
        // Retain the native group, sorting options, placements and summary scopes.
        // Only this render's copy of the formula reads the calculated database field.
        foreach (var formula in groupFormulas)
            formula.FormulaText = "{" + columns["@" + formula.Name].ColumnName + "}";
        foreach (var grid in grids)
        {
            for (int i = 0; i < grid.RowGroupFields.Count; i++) grid.RowGroupFields[i] = Name(grid.RowGroupFields[i]);
            for (int i = 0; i < grid.ColumnGroupFields.Count; i++) grid.ColumnGroupFields[i] = Name(grid.ColumnGroupFields[i]);
            for (int i = 0; i < grid.Cells.Count; i++)
                if (columns.TryGetValue(grid.Cells[i].FieldName, out var column))
                    grid.Cells[i] = grid.Cells[i] with { FieldName = column.ColumnName };
        }
        string Name(string field) => columns.TryGetValue(field, out var column) ? column.ColumnName : field;
    }
}
