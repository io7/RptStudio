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

    internal static HashSet<string> SharedColumns(ReportDefinition report) =>
        report.DataSources.SelectMany(s => s.Tables).SelectMany(t => t.Columns.Select(c => (Table: t.Alias.Length > 0 ? t.Alias : t.Name, Column: c.Name)))
            .Concat(report.Fields.OfType<DatabaseField>().Where(f => f.TableName.Length > 0).Select(f => (f.TableName, f.ColumnName)))
            .GroupBy(p => p.Item2, Names).Where(g => g.Select(p => p.Item1).Distinct(Names).Skip(1).Any())
            .Select(g => g.Key).ToHashSet(Names);

    public static void Apply(ReportDefinition report, ReportLayout layout)
    {
        var shared = SharedColumns(report);
        var bindings = new Bindings(report, shared);
        foreach (var band in layout.Sections)
        {
            var objects = report.Sections[band.FileIndex].Objects;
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
                bindings.Register(token.Text[1..^1].Trim());
            }
    }

    // A display rule is evaluated after conversion, so the converter cannot see its
    // field references. Give each qualified input its own dataset column just as
    // we do for a placement or a record selection.
    internal static void RegisterFormatInputs(ReportDefinition report, IEnumerable<string> sources)
    {
        var qualified = sources.Where(s => s.Contains('.')).ToHashSet(Names);
        if (qualified.Count == 0) return;
        var shared = SharedColumns(report);
        if (shared.Count == 0) return;
        var bindings = new Bindings(report, shared);
        foreach (string source in qualified) bindings.Register(source);
    }

    private sealed class Bindings(ReportDefinition report, HashSet<string> shared)
    {
        private readonly Dictionary<string, string> formulas = new(Names);
        private readonly HashSet<string> taken = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(Names);
        private int next;

        public void Register(string source)
        {
            int dot = source.LastIndexOf('.');
            if (dot <= 0 || source[0] is '@' or '#' or '?' or '%') return;
            string column = source[(dot + 1)..].Trim();
            if (shared.Contains(column)) Bind(source, source[..dot].Trim(), column, registerOnly: true);
        }

        public string? Bind(string source, string alias, string name, bool registerOnly = false)
        {
            if (formulas.TryGetValue(source, out var formula)) return formula;
            var definitions = report.Fields.OfType<DatabaseField>().Where(f => Names.Equals(f.ColumnName, name)).ToList();
            if (definitions.Count > 0 && Names.Equals(definitions[0].TableName, alias)) return null;
            var database = definitions.FirstOrDefault(f => Names.Equals(f.TableName, alias));
            if (database == null)
            {
                var schema = report.DataSources.SelectMany(s => s.Tables).FirstOrDefault(t => Names.Equals(t.Alias.Length > 0 ? t.Alias : t.Name, alias));
                var column = schema?.Columns.FirstOrDefault(c => Names.Equals(c.Name, name));
                if (column == null) return null;
                database = new DatabaseField { Name = column.Name, ColumnName = column.Name, TableName = alias, DataType = column.DataType };
                report.Fields.Add(database);
            }
            string expression = "{" + source + "}";
            if (registerOnly && report.Fields.OfType<FormulaField>().Any(f => Names.Equals(f.FormulaText, expression))) return null;
            do { formula = "RptStudioBinding" + ++next; } while (!taken.Add(formula));
            formulas.Add(source, formula);
            report.Fields.Add(new FormulaField { Name = formula, FormulaText = expression, ResultType = database.DataType, DateOnly = database.DateOnly });
            return formula;
        }
    }
}
