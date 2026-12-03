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
        var scopes = new Dictionary<ReportDefinition, (ReportLayout Layout, HashSet<DataTable> Tables)>();
        var visited = new HashSet<(ReportDefinition Report, DataTable? Rows)>();
        Collect(report, layout, "", data.Data);
        foreach (var (definition, scope) in scopes)
            Bind(definition, scope.Layout, scope.Tables, originals, reportDate, Reserve);

        void Reserve(long cells)
        {
            remaining -= cells;
            if (remaining < 0) throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");
        }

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
                string childPath = path + "/" + sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture);
                var child = scope.Subreports.FirstOrDefault(s => s.Id == childPath);
                if (child == null || sub.Report == null) continue;
                string? name = data.SubreportData.Keys.FirstOrDefault(key => sub.IsNamed(key));
                Collect(sub.Report, child.Layout, childPath, name == null ? null : data.SubreportData[name]);
            }
        }
    }

    private static void Bind(ReportDefinition report, ReportLayout layout, HashSet<DataTable> tables,
        IReadOnlyDictionary<DataRow, JsonElement> originals, DateOnly reportDate, Action<long> reserve)
    {
        if (tables.Count == 0) return;
        var grids = report.Sections.SelectMany(s => s.Objects).OfType<CrossTabObject>().ToArray();
        var gridKeys = grids.SelectMany(Fields).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groupKeys = report.Groups.Select(g => g.FieldName).Where(f => f.StartsWith('@')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = groupKeys.Count > 0 && !report.ConvertDatabaseNulls && tables.Any(t => t.Rows.Count > 0)
            ? report.Fields.OfType<FormulaField>().Where(f => groupKeys.Contains("@" + f.Name) &&
                layout.Formulas.ContainsKey(f.Name) && CrystalExpressions.IsNumericRecordGroup(f)).ToArray() : [];
        var fields = gridKeys.Concat(groups.Select(f => "@" + f.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (fields.Length == 0) return;

        var sourceColumns = tables.ToDictionary(t => t, t => t.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToArray());
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).Concat(sourceColumns.Values.SelectMany(names => names))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fallbackFlags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long rowCount = tables.Sum(t => (long)t.Rows.Count);
        int next = 0;
        foreach (string field in fields)
        {
            var formula = report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.TrimStart('@').Equals(field[1..], StringComparison.OrdinalIgnoreCase));
            columns.Add(field, AddColumn(formula?.ResultType ?? "String", DBNull.Value));
        }
        foreach (var (table, names) in sourceColumns)
        {
            // Pair results with the row that supplied the inputs, including sparse overrides.
            JsonElement Inputs(DataRow row)
            {
                var supplied = originals.TryGetValue(row, out var sparse) ? sparse.EnumerateObject().Select(f => f.Name) : names;
                return JsonSerializer.SerializeToElement(supplied.ToDictionary(name => name, name => row.IsNull(name) ? null : row[name]));
            }
            void DeferGroupError(int index, string field, string message)
            {
                if (gridKeys.Contains(field)) throw new ArgumentException($"{field}: {message}");
                if (!fallbackFlags.TryGetValue(field, out var flag))
                {
                    flag = AddColumn("Boolean", false);
                    fallbackFlags.Add(field, flag);
                }
                table.Rows[index][flag] = true;
            }
            var rows = table.Rows.Cast<DataRow>();
            var values = RecordFormulas.Project(rows.Select(Inputs), layout, fields, reportDate, DeferGroupError);
            foreach (var (row, record) in rows.Zip(values))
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

        foreach (var formula in groups)
        {
            string field = "@" + formula.Name;
            string computed = "{" + columns[field] + "}";
            // A group is read after record selection, including a child's per-placement links.
            // On an unevaluable row let the renderer read the original expression at that point.
            formula.FormulaText = fallbackFlags.TryGetValue(field, out var flag)
                ? $"If Not {{{flag}}} Then {computed} Else\n{formula.FormulaText}" : computed;
        }
        foreach (var grid in grids)
        {
            for (int i = 0; i < grid.RowGroupFields.Count; i++) grid.RowGroupFields[i] = Column(grid.RowGroupFields[i]);
            for (int i = 0; i < grid.ColumnGroupFields.Count; i++) grid.ColumnGroupFields[i] = Column(grid.ColumnGroupFields[i]);
            for (int i = 0; i < grid.Cells.Count; i++)
                if (columns.TryGetValue(grid.Cells[i].FieldName, out var name)) grid.Cells[i] = grid.Cells[i] with { FieldName = name };
        }
        string Column(string field) => columns.GetValueOrDefault(field, field);

        string AddColumn(string type, object defaultValue)
        {
            reserve(rowCount);
            string name;
            do { name = "RptStudioRecordValue" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            Type dataType = type switch {
                "DateTime" => typeof(DateTime), "Boolean" => typeof(bool),
                "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" => typeof(decimal),
                _ => typeof(string) };
            foreach (var table in tables)
                table.Columns.Add(new DataColumn(name, dataType) { DefaultValue = defaultValue });
            report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = type });
            return name;
        }
    }
}
