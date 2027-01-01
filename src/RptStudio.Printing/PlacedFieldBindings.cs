using System.Data;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// Crystal stores the table at each placement. The converter sees only FieldObject.FieldName
// and resolves an ambiguous bare name to the first database field. A qualified Crystal
// expression uses its existing table-aware path, including type conversion and formatting.
internal static class PlacedFieldBindings
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static bool HasSharedColumns(ReportDefinition report) =>
        SharedColumns(report).Count > 0 || report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
            .Any(sub => sub.Report != null && HasSharedColumns(sub.Report));

    internal static HashSet<string> SharedColumns(ReportDefinition report, bool bareInput = false)
    {
        var tables = report.DataSources.SelectMany(s => s.Tables).ToArray();
        var schema = tables.SelectMany(t => t.Columns.Select(c => (Table: TableName(t), Column: c.Name)));
        var fields = report.Fields.OfType<DatabaseField>().Where(f => f.TableName.Length > 0)
            .Select(f => (Table: f.TableName, Column: f.ColumnName));
        if (bareInput)
        {
            // A parsed field may still carry the physical table name. Combine
            // both sources of column ownership without counting an alias twice.
            var aliases = tables.Select(TableName).ToHashSet(Names);
            var owners = tables.Where(t => !aliases.Contains(t.Name)).GroupBy(t => t.Name, Names)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => TableName(g.Single()), Names);
            var declared = schema.Select(p => p.Column).ToHashSet(Names);
            fields = fields.Select(f => (Table: owners.GetValueOrDefault(f.Table, f.Table), f.Column))
                .Where(f => aliases.Contains(f.Table) || !declared.Contains(f.Column));
        }
        return schema.Concat(fields)
            .GroupBy(p => bareInput ? p.Column : RdlConverter.SubreportRdlName("", p.Column), Names)
            .Where(g => g.Select(p => p.Table).Distinct(Names).Skip(1).Any())
            .SelectMany(g => g.Select(p => p.Column)).ToHashSet(Names);
    }

    private static string TableName(TableDefinition table) => table.Alias.Length > 0 ? table.Alias : table.Name;

    // The names that the data can have for a column of the report: with the alias or the name of its table. The list of columns of a table can be incomplete.
    internal static HashSet<string> Qualified(ReportDefinition report, string column)
    {
        var tables = report.DataSources.SelectMany(s => s.Tables).ToArray();
        var fields = report.Fields.OfType<DatabaseField>().Where(f => Names.Equals(f.ColumnName, column)).Select(f => f.TableName).ToHashSet(Names);
        return tables.Where(t => t.Columns.Any(c => Names.Equals(c.Name, column)) || Known(t).Any(fields.Contains)).SelectMany(Known).Concat(fields)
            .Where(table => table.Length > 0).Select(table => table + "." + column).ToHashSet(Names);

        // The name of a table can be the alias of another one.
        string[] Known(TableDefinition table) => tables.Any(other => other != table && Names.Equals(TableName(other), table.Name)) ? [TableName(table)] : [TableName(table), table.Name];
    }

    // Only a unique physical table can stand in for its saved alias.
    internal static DatabaseField? PhysicalField(ReportDefinition report, string source)
    {
        int dot = source.LastIndexOf('.');
        if (dot <= 0 || source[0] is '@' or '#' or '?' or '%') return null;
        string alias = source[..dot], column = source[(dot + 1)..];
        var tables = report.DataSources.SelectMany(s => s.Tables).ToArray();
        var table = tables.FirstOrDefault(t => Names.Equals(t.Alias, alias));
        if (table == null || table.Name.Length == 0 || tables.Any(t => Names.Equals(TableName(t), table.Name)) ||
            tables.Count(t => Names.Equals(t.Name, table.Name)) != 1) return null;
        var fields = report.Fields.OfType<DatabaseField>().Where(f => Names.Equals(f.ColumnName, column));
        return fields.Any(f => Names.Equals(f.TableName, alias)) ? null : fields.FirstOrDefault(f => Names.Equals(f.TableName, table.Name));
    }

    public static void Apply(ReportDefinition report, ReportLayout layout)
    {
        var shared = SharedColumns(report);
        var bindings = new Bindings(report);
        foreach (var group in layout.Groups)
            if (group.CaptionField is { } source) bindings.Register(source, shared);
        foreach (var band in layout.Sections)
        {
            var objects = report.Sections[band.FileIndex].Objects;
            foreach (var item in band.Objects)
                if (item.PrintedSummary?.Definition.Second is { } second) bindings.Register(second, shared);
            for (int i = 0; i < objects.Count; i++)
            {
                if (objects[i] is SubreportObject { Report: { } child } sub)
                {
                    var placement = band.Objects.FirstOrDefault(o => o.Name == sub.Name && o.Bounds == sub.Bounds && o.SubreportId != null);
                    var nested = layout.Subreports.FirstOrDefault(s => s.Id == placement?.SubreportId);
                    if (nested != null) Apply(child, nested.Layout);
                    continue;
                }
                if (objects[i] is not FieldObject field || !shared.Contains(field.FieldName)) continue;
                var placements = band.Objects.Where(o => o.Kind == "Field" && o.Name == field.Name && o.Bounds == field.Bounds);
                bool isSummary = field.SummaryFunction != null || placements.Any(o => o.PlacedSummary?.ModelIndex == i);
                var sources = isSummary
                    ? placements.Where(o => o.PlacedSummary?.ModelIndex == i).Select(o => o.PlacedSummary?.Source)
                    : placements.Select(o => o.Binding);
                var matches = sources.OfType<string>().Distinct(Names).ToArray();
                if (matches.Length != 1) continue;
                string source = matches[0], suffix = "." + field.FieldName;
                if (!source.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || source.Length <= suffix.Length) continue;
                if (isSummary && source.IndexOfAny(['{', '}', '\r', '\n']) >= 0) continue;
                if (bindings.Bind(source, source[..^suffix.Length], field.FieldName) is not { } formula) continue;
                objects[i] = new FieldObject { Name = field.Name, FieldName = "@" + formula, Bounds = field.Bounds,
                    SummaryFunction = field.SummaryFunction, PercentageOfGroupLevel = field.PercentageOfGroupLevel,
                    Format = field.Format, SuppressFormula = field.SuppressFormula, SuppressOverride = field.SuppressOverride };
            }
        }

        // The converter discovers table-specific dataset fields from groups and formula
        // fields before it translates record selection. Register the same bindings for
        // columns read only by the filter, leaving the selection and its clauses intact.
        if (shared.Count > 0 && report.RecordSelectionFormula is { Length: > 0 } selection)
            foreach (var token in CrystalExpressions.Parse(selection).Tokens)
            {
                if (token.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm) continue;
                bindings.Register(token.Text[1..^1].Trim(), shared);
            }
    }

    // A display rule is evaluated after conversion, so the converter cannot see its
    // field references. Give each qualified input its own dataset column just as
    // we do for a placement or a record selection.
    internal static void RegisterFormatInputs(ReportDefinition report, IReadOnlySet<string> sources,
        IReadOnlySet<DataTable> tables, Action<long> reserve)
    {
        if (sources.Count == 0) return;
        var bindings = new Bindings(report);
        foreach (string source in sources)
        {
            // Other formulas may still read the physical name. Preserve the
            // declared field and supply its value from alias-keyed preview rows.
            if (PhysicalField(report, source) is { } field)
            {
                string physical = field.TableName + "." + field.ColumnName;
                foreach (var table in tables)
                {
                    if (table.Columns.Contains(physical) || !table.Columns.Contains(source)) continue;
                    reserve(table.Rows.Count);
                    var input = table.Columns[source]!;
                    var output = table.Columns.Add(physical, input.DataType);
                    foreach (DataRow row in table.Rows) row[output] = row[input];
                }
                bindings.Register(physical);
                continue;
            }
            bindings.Register(source);
        }
    }

    private sealed class Bindings(ReportDefinition report)
    {
        private readonly Dictionary<string, string> formulas = new(Names);
        private readonly HashSet<string> taken = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(Names);
        private int next;

        public void Register(string source, HashSet<string>? shared = null)
        {
            int dot = source.LastIndexOf('.');
            if (dot <= 0 || source[0] is '@' or '#' or '?' or '%') return;
            string column = source[(dot + 1)..].Trim();
            if (shared == null || shared.Contains(column))
                Bind(source, source[..dot].Trim(), column, formatInput: shared == null);
        }

        public string? Bind(string source, string alias, string name, bool formatInput = false)
        {
            if (formulas.TryGetValue(source, out var formula)) return formula;
            var fields = report.Fields.OfType<DatabaseField>();
            // The first column owns the sanitized name. Later tables get their
            // own qualified dataset fields without displacing another value.
            string key = RdlConverter.SubreportRdlName("", name);
            var first = fields.FirstOrDefault(f => Names.Equals(RdlConverter.SubreportRdlName("", f.ColumnName), key));
            var database = fields.FirstOrDefault(f => Names.Equals(f.ColumnName, name) && Names.Equals(f.TableName, alias));
            if (database == null)
            {
                // Keep an existing calculation and the unresolved-input warning
                // if the new schema column would take its dataset name.
                if (formatInput && first == null && report.Fields.Any(f => f is FormulaField or RunningTotalField &&
                    Names.Equals(RdlConverter.SubreportRdlName("", f.Name), key))) return null;
                var schema = report.DataSources.SelectMany(s => s.Tables).FirstOrDefault(t => Names.Equals(TableName(t), alias));
                if (schema == null || schema.Columns.FirstOrDefault(c => Names.Equals(c.Name, name)) is not { } column) return null;
                // The parser takes the table of a column from a formula, but only where the names have plain letters. Without its
                // table, a column that two tables have reads neither.
                if (!formatInput && (database = fields.FirstOrDefault(f => Names.Equals(f.ColumnName, name) && f.TableName.Length == 0)) != null) database.TableName = TableName(schema);
                else
                {
                    database = new DatabaseField { Name = column.Name, ColumnName = column.Name,
                        TableName = TableName(schema), DataType = column.DataType };
                    report.Fields.Add(database);
                    taken.Add(database.Name);
                }
            }
            // PrintFieldNames tells two columns of one table apart. A bare name must then still mean the column of this table.
            if (first == null || Names.Equals(first.TableName, alias) && Names.Equals(fields.First(f => Names.Equals(f.ColumnName, name)).TableName, alias)) return null;
            string expression = "{" + source + "}";
            // Only format inputs are registered after record formulas have been rewritten.
            // A selection needs its own binding even if a formula still reads the same column.
            if (formatInput && report.Fields.OfType<FormulaField>().Any(f => Names.Equals(f.FormulaText, expression))) return null;
            do { formula = "RptStudioBinding" + ++next; } while (!taken.Add(formula));
            formulas.Add(source, formula);
            report.Fields.Add(new FormulaField { Name = formula, FormulaText = expression, ResultType = database.DataType, DateOnly = database.DateOnly });
            return formula;
        }
    }
}
