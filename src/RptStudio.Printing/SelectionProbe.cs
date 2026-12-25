// Adapted from Majorsilence.Crystal.RptEngine v0.5.0 under the MIT license.
// Copyright (c) 2026 Peter Gill. See PRINTING-LICENSES.txt.
using System.Collections;
using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Runtime;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Which of the pushed rows the report's own record selection keeps, found by letting the
/// engine apply it. A top or bottom N ranks only those rows, as Crystal does, and the engine
/// gives no public way to read its filtered rows back, so this renders a probe: the report's
/// <c>DataSet1</c> as converted (its query, fields and the filters record selection became),
/// its parameters, and a table listing a row number, exported to CSV and read back. The same
/// table lists the value of each group on a formula, so that runs of a group in original
/// order can be numbered on it.
/// </summary>
internal static class SelectionProbe
{
    /// <summary>
    /// The data with its top or bottom N ranks (<see cref="PrintTopN.AddRanksAsync"/>), or
    /// its runs of groups in original order (<see cref="TableJoiner.AddGroupRuns"/>), counted
    /// over the rows <paramref name="rdl"/>'s record selection keeps. Unchanged for a report
    /// with neither, and for data that has its runs already.
    /// </summary>
    public static async Task<DataTable> RankAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms, List<string>? warnings = null, string? cut = null)
    {
        // A fixed subreport that its headers fill prints none of its groups, but can have a chart of them (see PrintFixedSubreports).
        if (report.Groups.Any(g => g.TopN is not null))
            return data.Rows.Count == 0 || cut != null && !PrintTopN.IsRead(report, cut) ? data : await PrintTopN.AddRanksAsync(report, rdl, data, parms, warnings ?? []);
        if (!report.Groups.Any(g => RdlConverter.GroupsByRun(report, g)) || HasRuns(report, data)) return data;
        // Crystal numbers the runs on a formula's value on each record; the engine evaluates
        // the formula, so the probe reads it back for every group on one.
        var formulaGroups = report.Groups.Select((g, index) => (Group: g, Index: index)).Where(g => g.Group.FieldName.StartsWith('@')).ToList();
        var (selected, formulaValues) = await SelectedRowsAsync(rdl, data, parms, formulaGroups);
        var numbered = TableJoiner.AddGroupRuns(report, ConvertedKeys(report, data), selected, formulaValues);
        if (!report.ConvertDatabaseNulls) return numbered;
        if (!HasRuns(report, numbered)) return data;
        // Only the runs count a null as converted. The page and the formulas do that themselves.
        var result = data.Copy();
        foreach (var run in numbered.Columns.Cast<DataColumn>().Where(c => !data.Columns.Contains(c.ColumnName)))
        {
            var column = result.Columns.Add(run.ColumnName, run.DataType);
            for (int row = 0; row < result.Rows.Count; row++) result.Rows[row][column] = numbered.Rows[row][run];
        }
        return result;
    }

    // A null that the report converts is in one run with the zero or the empty text beside it.
    private static DataTable ConvertedKeys(ReportDefinition report, DataTable data)
    {
        if (!report.ConvertDatabaseNulls) return data;
        var converted = data.Copy();
        foreach (var column in report.Groups.Where(g => !g.FieldName.StartsWith('@')).Select(g => PrintData.FindColumn(converted, PrintGroupOrders.Qualified(g))).OfType<DataColumn>())
        {
            if (column.DataType == typeof(DateTime) || column.DataType == typeof(byte[])) continue;
            object value = column.DataType == typeof(string) ? "" : Convert.ChangeType(0, column.DataType, CultureInfo.InvariantCulture);
            foreach (DataRow row in converted.Rows)
                if (row.IsNull(column)) row[column] = value;
        }
        return converted;
    }

    internal static bool HasRuns(ReportDefinition report, DataTable data) => report.Groups.Any(g => data.Columns.Contains(RdlConverter.GroupRunField(g.Level)));

    public static async Task<ISet<int>?> SelectedIndicesAsync(string rdl, DataTable data, IDictionary? parms) =>
        (await SelectedRowsAsync(rdl, data, parms, [])).Selected;

    internal sealed record GroupRow(int RecordNumber, int[] Levels, IReadOnlyDictionary<string, string> Names, string[] Values);

    // Project the converted report's own filters, group keys and print order onto the input
    // row IDs. A row filtered out by the renderer has no position in the printed report. The values are expressions of the
    // report that give a text for each record.
    // Each of the totals is an expression that gets the number of its group, and that the engine evaluates once for each group.
    internal static async Task<GroupRow?[]> GroupRowsAsync(ReportDefinition report, string rdl, DataTable ranked, IDictionary? parms,
        IReadOnlyList<FormulaEngine.GroupField> names, bool includeSortsWithoutDetails = false, bool everyGroup = false,
        IReadOnlyList<(int Level, Func<string, string> Expression)>? totals = null,
        IReadOnlyList<string>? values = null, bool anyTable = false)
    {
        int count = report.Groups.Count;
        values ??= [];
        var (_, found) = await ProbeAsync(rdl, ranked, parms, [], grouped: report, names: names,
            detailSorts: includeSortsWithoutDetails || anyTable ? report.SortFields : null, everyGroup: everyGroup, more: values, anyTable: anyTable, totals: totals);
        if (found == null || found.Count != count + 1 + names.Count + values.Count)
            throw new NotSupportedException("GroupNumber needs the report's printed group order.");
        var result = new GroupRow?[ranked.Rows.Count];
        for (int row = 0; row < result.Length; row++)
        {
            if (found[count][row] == null) continue;
            int Ordinal(int column) => int.TryParse(found[column][row] as string, out int n) && n > 0 ? n :
                throw new InvalidDataException("The renderer did not return a valid record or group number.");
            var captions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < names.Count; ++i) captions[names[i].Input] = found[count + 1 + i][row] as string ?? "";
            result[row] = new(Ordinal(count), Enumerable.Range(0, count).Select(Ordinal).ToArray(), captions,
                Enumerable.Range(count + 1 + names.Count, values.Count).Select(column => found[column][row] as string ?? "").ToArray());
        }
        return result;
    }

    // The selection null when it keeps every row, or cannot be evaluated here: a subreport's
    // selection can read parameters its parent passes per instance. The ranks are then
    // counted over every row. The formula values null when they cannot be evaluated either,
    // and the groups then break on their values.
    private static async Task<(ISet<int>? Selected, IReadOnlyDictionary<int, IReadOnlyList<object?>>? FormulaValues)> SelectedRowsAsync(
        string rdl, DataTable data, IDictionary? parms, List<(GroupDefinition Group, int Index)> formulaGroups)
    {
        if (formulaGroups.Count > 0)
        {
            try
            {
                return await ProbeAsync(rdl, data, parms, formulaGroups);
            }
            catch (Exception)
            {
                // A formula the probe cannot evaluate leaves the record selection to find alone.
            }
        }
        try
        {
            return ((await ProbeAsync(rdl, data, parms, [])).Selected, null);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static async Task<(ISet<int>? Selected, IReadOnlyDictionary<int, IReadOnlyList<object?>>? FormulaValues)> ProbeAsync(
        string rdl, DataTable data, IDictionary? parms, List<(GroupDefinition Group, int Index)> formulaGroups,
        ReportDefinition? grouped = null, IReadOnlyList<FormulaEngine.GroupField>? names = null,
        IReadOnlyList<SortField>? detailSorts = null, bool everyGroup = false, IReadOnlyList<(int Level, Func<string, string> Expression)>? totals = null,
        IReadOnlyList<string>? more = null, bool anyTable = false)
    {
        var source = XDocument.Parse(rdl);
        XNamespace ns = source.Root!.Name.Namespace;
        var dataSet = source.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet")
            .FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1");
        if (dataSet is null) return (null, null);
        bool filtered = dataSet.Element(ns + "Filters") is not null;

        // Each formula group's value as the converted report groups on it: the last of the
        // expressions of its Grouping, after any run.
        var expressions = new List<(int Level, string Expression)>();
        foreach (var (group, index) in formulaGroups)
        {
            string? expression = source.Descendants(ns + "Grouping")
                .FirstOrDefault(g => (string?)g.Attribute("Name") == $"Group{index + 1}")
                ?.Element(ns + "GroupExpressions")?.Elements(ns + "GroupExpression").LastOrDefault()?.Value;
            if (expression is null) return (null, null);
            expressions.Add((group.Level, expression));
        }
        XElement? probeGroups = null;
        XElement? tableFilters = null;
        XElement? detailSorting = null, header = null;
        if (grouped != null)
        {
            int count = grouped.Groups.Count;
            var table = source.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
            var tableGroups = table?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
            if (tableGroups.Length != count || table == null && detailSorts is not { Count: > 0 } && !anyTable) return (null, null);
            // The header of a group is evaluated once for each of its instances. Its cells are empty.
            int cellCount = count + 2 + (names?.Count ?? 0) + (more?.Count ?? 0);
            XElement? Header(int level, string number) => totals?.Where(t => t.Level == level).ToArray() is { Length: > 0 } own ? new XElement(ns + "Header", new XElement(ns + "TableRows",
                own.Select((t, i) => Row(ns, Enumerable.Range(0, cellCount).Select(c => Cell(ns, FormattableString.Invariant($"Total{level + 1}_{i}_{c}"), c == 0 ? "=" + t.Expression(number) : "")))))) : null;
            header = Header(-1, "0");
            probeGroups = Groups(ns, tableGroups, level => Header(level, PrintGroupNumbers.Expression(tableGroups, level, Table)));
            for (int level = 0; level < tableGroups.Length; level++)
                expressions.Add((level, "=" + PrintGroupNumbers.Expression(tableGroups, level, Table)));
            expressions.Add((count, "=RowNumber(Nothing)"));
            if (names != null)
                for (int i = 0; i < names.Count; ++i)
                    expressions.Add((count + 1 + i, "=" + PrintGroupNames.Expression(names[i], grouped, table!)));
            if (more != null)
                for (int i = 0; i < more.Count; ++i) expressions.Add((count + 1 + (names?.Count ?? 0) + i, more[i]));
            if (count == 0) probeGroups = null;
            detailSorting = table?.Element(ns + "Details")?.Element(ns + "Sorting");
            // The table's filters are the top and bottom N that leave the other groups out.
            tableFilters = everyGroup ? null : table?.Element(ns + "Filters");
            // A cross-tab can be the only report object. Its explicit record sorts still
            // determine the band's first and last records when no detail table is emitted.
            if (detailSorting == null && detailSorts is { Count: > 0 })
            {
                var fields = dataSet.Element(ns + "Fields")!.Elements(ns + "Field").ToArray();
                detailSorting = new XElement(ns + "Sorting", detailSorts.Select(sort =>
                {
                    string sourceName = sort.TableName.Length == 0 ? sort.FieldName : sort.TableName + "." + sort.FieldName;
                    var field = fields.FirstOrDefault(f => string.Equals((string?)f.Element(ns + "DataField"), sourceName, StringComparison.OrdinalIgnoreCase));
                    string name = (string?)field?.Attribute("Name") ?? PrintFieldNames.Own(grouped, sourceName) ?? RdlConverter.SubreportRdlName("", sort.FieldName.TrimStart('@'));
                    return new XElement(ns + "SortBy", new XElement(ns + "SortExpression", $"=Fields!{name}.Value"),
                        sort.Direction == SortDirection.Descending ? new XElement(ns + "Direction", "Descending") : null);
                }));
            }
        }
        // With no filter on the dataset and no formula to evaluate, every row is kept, and
        // nothing needs rendering.
        if (!filtered && expressions.Count == 0) return (null, null);

        var probeSet = new XElement(dataSet);
        string rowIdField = "CrystalRowId";
        var fieldNames = probeSet.Descendants(ns + "Field").Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (fieldNames.Contains(rowIdField) || data.Columns.Contains(rowIdField)) rowIdField += "_";
        probeSet.Element(ns + "Fields")?.Add(new XElement(ns + "Field", new XAttribute("Name", rowIdField),
            new XElement(ns + "DataField", rowIdField), new XElement(ns + "TypeName", "Int32")));

        var cells = expressions.Select(e => e.Expression).Prepend($"=Fields!{rowIdField}.Value").Select((value, i) => Cell(ns, $"Probe{i}", value));
        var probe = Report(source.Root, probeSet, expressions.Count + 1, tableFilters, header, probeGroups,
            new XElement(ns + "Details", detailSorting, new XElement(ns + "TableRows", Row(ns, cells))));

        var withIds = data.Copy();
        var idColumn = withIds.Columns.Add(rowIdField, typeof(int));
        for (int i = 0; i < withIds.Rows.Count; i++)
            withIds.Rows[i][idColumn] = i;

        var parsed = await new RDLParser(PrintTimeFunctions.Rewrite(probe.ToString())) { SkipDatabaseSchemaValidation = true }.Parse();
        using (parsed)
        {
            await parsed.DataSets["DataSet1"].SetData(withIds);
            await parsed.RunGetData(parms ?? new Hashtable());
            using var gen = new MemoryStreamGen();
            await parsed.RunRender(gen, OutputPresentationType.CSV);
            string csv = Encoding.UTF8.GetString(((MemoryStream)gen.GetStream()).ToArray());
            var ids = new HashSet<int>();
            var values = expressions.Select(_ => new object?[data.Rows.Count]).ToList();
            foreach (var record in CsvRecords(csv))
            {
                if (record.Count != expressions.Count + 1 || !int.TryParse(record[0], out int id)
                    || id < 0 || id >= data.Rows.Count)
                    continue;
                ids.Add(id);
                for (int e = 0; e < expressions.Count; e++)
                    values[e][id] = record[e + 1];
            }
            if (expressions.Count == 0) return (ids, null);
            var byLevel = expressions.Select((e, i) => (e.Level, Values: (IReadOnlyList<object?>)values[i]))
                .ToDictionary(e => e.Level, e => e.Values);
            return (filtered ? ids : null, byLevel);
        }
    }

    /// <summary>The name of the table in a probe.</summary>
    internal const string Table = "Probe";

    private static XElement Cell(XNamespace ns, string name, string value) => new(ns + "TableCell",
        new XElement(ns + "ReportItems", new XElement(ns + "Textbox", new XAttribute("Name", name), new XElement(ns + "Value", value))));

    private static XElement Row(XNamespace ns, IEnumerable<XElement> cells) =>
        new(ns + "TableRow", new XElement(ns + "Height", "0.2in"), new XElement(ns + "TableCells", cells));

    private static XElement Groups(XNamespace ns, XElement[] groups, Func<int, XElement?> header) => new(ns + "TableGroups", groups.Select((group, level) =>
    {
        var grouping = group.Element(ns + "Grouping")!;
        return new XElement(ns + "TableGroup", new XElement(ns + "Grouping", grouping.Attribute("Name"), grouping.Element(ns + "GroupExpressions"), grouping.Element(ns + "Filters")),
            group.Element(ns + "Sorting"), header(level));
    }));

    // A report with the data of another one, and one table.
    private static XDocument Report(XElement source, XElement dataSet, int columns, params object?[] table)
    {
        XNamespace ns = source.Name.Namespace;
        return new(new XElement(ns + "Report",
            new XElement(ns + "PageHeight", "11in"),
            new XElement(ns + "PageWidth", "8.5in"),
            new XElement(ns + "Width", "2in"),
            source.Element(ns + "DataSources"),
            new XElement(ns + "DataSets", dataSet),
            source.Element(ns + "ReportParameters"),
            new XElement(ns + "Body",
                new XElement(ns + "Height", "1in"),
                new XElement(ns + "ReportItems",
                    new XElement(ns + "Table", new XAttribute("Name", Table),
                        new XElement(ns + "DataSetName", "DataSet1"),
                        new XElement(ns + "TableColumns", Enumerable.Range(0, columns)
                            .Select(_ => new XElement(ns + "TableColumn", new XElement(ns + "Width", "1in")))),
                        table)))));
    }

    /// <summary>The type name of each expression in the converted report's groups, or null for one that the engine cannot compile.</summary>
    internal static async Task<string?[]> TypesAsync(string rdl, IReadOnlyList<string> expressions)
    {
        if (expressions.Count == 0) return [];
        var source = XDocument.Parse(rdl);
        XNamespace ns = source.Root!.Name.Namespace;
        var dataSet = source.Root.Element(ns + "DataSets")!.Elements(ns + "DataSet").Single(d => (string?)d.Attribute("Name") == "DataSet1");
        const string Prefix = "RptStudioTyped";
        dataSet.Element(ns + "Fields")!.Add(expressions.Select((e, i) => new XElement(ns + "Field", new XAttribute("Name", Prefix + i), new XElement(ns + "Value", "=" + e))));
        var groups = source.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1")?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        // Each field is read once, or it is left out with the others that nothing reads.
        var probe = Report(source.Root, dataSet, 1, groups.Length == 0 ? null : Groups(ns, groups, _ => null), new XElement(ns + "Details", new XElement(ns + "TableRows",
            expressions.Select((_, i) => Row(ns, [Cell(ns, $"Probe{i}", $"=Fields!{Prefix}{i}.Value")])))));
        using var parsed = await new RDLParser(SubreportCompilation.WithoutUnusedFields(probe.ToString())) { SkipDatabaseSchemaValidation = true }.Parse();
        var problems = (parsed.ErrorItems ?? Array.Empty<object>()).Cast<object?>().Select(e => e?.ToString() ?? "").ToArray();
        var fields = (IDictionary)Read(Read(DataSet(parsed.ReportDefinition, "DataSet1")!, "Fields"), "Items");
        return expressions.Select((e, i) => problems.Any(p => p.Contains("'=" + e + "'", StringComparison.Ordinal)) ? null : (TypeCode)Read(fields[Prefix + i]!, "Type") switch
        {
            TypeCode.Decimal => "Decimal", TypeCode.Double => "Double", TypeCode.Int32 => "Int32", TypeCode.String => "String",
            TypeCode.DateTime => "DateTime", TypeCode.Boolean => "Boolean", _ => "Object"
        }).ToArray();
    }

    /// <summary>The engine's definition of a dataset.</summary>
    internal static object? DataSet(ReportDefn report, string name) => ((IDictionary)Read(Read(report, "DataSetsDefn"), "Items"))[name];

    // The engine keeps its definition of a report to itself.
    private static object Read(object from, string property) => from.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(from)!;

    // The records of the engine's CSV: fields separated by commas, a quoted field's quotes
    // doubled, records ended by a line feed that is not inside quotes.
    private static IEnumerable<List<string>> CsvRecords(string csv)
    {
        var record = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < csv.Length; i++)
        {
            char c = csv[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { record.Add(field.ToString()); field.Clear(); }
            else if (c == '\n')
            {
                record.Add(field.ToString());
                field.Clear();
                yield return record;
                record = [];
            }
            else if (c != '\r') field.Append(c);
        }
        if (field.Length > 0 || record.Count > 0)
        {
            record.Add(field.ToString());
            yield return record;
        }
    }
}
