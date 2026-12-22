using System.Data;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

// Rows without a column print as if every value in it were null: a filter on it keeps no row and a total
// is empty. The PDF still looks complete, so name the columns that the report needs.
//
// A DataTable declares its columns, so each one that the report reads and the table lacks is named. JSON
// rows can leave out a null value, and a field without a value prints blank as it should. There only the
// columns that choose the lines or make a total are named.
internal static class PrintMissingColumns
{
    private const string Property = "RptStudioMissingColumns";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // A join adds placeholders for some absent columns, so note what the supplied tables lack before it.
    internal static HashSet<string> In(IReadOnlyDictionary<string, DataTable> tables, ReportDefinition report) =>
        Columns(report).Where(f => tables.TryGetValue(f.TableName, out var table) && table.Rows.Count > 0 && !table.Columns.Contains(f.ColumnName))
            .Select(Source).ToHashSet(Names);

    internal static void Note(DataTable joined, HashSet<string> missing) => joined.ExtendedProperties[Property] = missing;

    internal static IEnumerable<string> Warnings(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, bool declared)
    {
        var placements = PrintData.ScopedSubreports(report).ToLookup(p => p.Placement.Report);
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            var tables = scope.Tables.Where(t => t.Rows.Count > 0).ToArray();
            var missing = tables.SelectMany(t => Missing(definition, t)).ToHashSet(Names);
            if (missing.Count == 0) continue;
            missing.IntersectWith(new Reader(definition, scope.Layout, tables).Fields(declared));
            if (missing.Count == 0) continue;
            string owner = placements[definition].FirstOrDefault() is { Placement: { } sub } place
                ? $"Subreport {(sub.SubreportName.Length > 0 ? sub.SubreportName : sub.ReportName)} ({place.Scope}): " : "";
            yield return $"{owner}The rows have no column for {string.Join(", ", missing.Order(Names))}. " +
                "Lines, totals or fields can be missing from this print. Add the column, with null where a row has no value.";
        }
    }

    private static string Source(DatabaseField field) => field.TableName + "." + field.ColumnName;

    private static IEnumerable<string> Missing(ReportDefinition report, DataTable rows) =>
        rows.ExtendedProperties[Property] as HashSet<string> ??
        Columns(report).Select(Source).Where(s => PrintData.FindColumn(rows, s) == null);

    // The general parser also reads a running total named Entry.Amount as column Amount of table #Entry.
    private static IEnumerable<DatabaseField> Columns(ReportDefinition report)
    {
        var totals = report.Fields.OfType<RunningTotalField>().Select(f => "#" + f.Name.TrimStart('#')).ToHashSet(Names);
        return report.Fields.OfType<DatabaseField>().Where(f => f.TableName.Length > 0 && !totals.Contains(Source(f)));
    }

    // Follows the report from what it prints and selects by to the database fields behind that.
    // A formula that nothing uses reads nothing.
    private sealed class Reader(ReportDefinition report, ReportLayout layout, DataTable[] rows)
    {
        // Fields that choose lines or make totals, and fields that are only printed.
        private readonly HashSet<string> deciding = new(Names), printed = new(Names);
        private List<(ReportFormula Formula, bool Decides)> pending = [];

        internal IReadOnlySet<string> Fields(bool all)
        {
            var totals = report.Fields.OfType<RunningTotalField>().ToLookup(f => "#" + f.Name.TrimStart('#'), Names);
            foreach (string? selection in new[] { layout.Selections.Record, layout.Selections.Group }) Formula(new(selection ?? ""), true);
            foreach (var group in report.Groups) Field(Qualified(group.TableName, group.FieldName), true);
            foreach (var sort in report.SortFields) Field(Qualified(sort.TableName, sort.FieldName), false);
            foreach (var item in report.Sections.SelectMany(s => s.Objects))
            {
                IEnumerable<string> names = item switch
                {
                    SubreportObject sub => sub.Links.Values,
                    CrossTabObject grid => grid.RowGroupFields.Concat(grid.ColumnGroupFields).Concat(grid.Cells.Select(c => c.FieldName)),
                    ChartObject chart => chart.CategoryFields.Append(chart.SeriesField),
                    _ => []
                };
                foreach (string name in names) Field(name, true);
            }
            foreach (var section in layout.Sections)
            {
                foreach (var rule in section.StoredFormatRules ?? []) Formula(rule.Expression, rule.Property == "SectionSuppress");
                foreach (var item in section.Objects)
                {
                    // A placement keeps the table name that the converted model drops.
                    if (item.PlacedSummary is { } summary) Field(summary.Source, true);
                    else if (item.Kind == "Field") Field(item.Binding, false);
                    foreach (var rule in item.AppliedFormatRules) Formula(rule.Expression, false);
                    foreach (var element in item.TextElements ?? [])
                    {
                        if (element.IsField) Formula(new(element.Text), false);
                        foreach (var rule in element.FontRules) Formula(rule.Expression, false);
                    }
                }
            }

            var followed = new HashSet<(ReportFormula, bool)>();
            while (pending.Count > 0)
            {
                var batch = pending.Distinct().Where(followed.Add).ToArray();
                pending = [];
                var checks = FormulaEngine.CheckFormulas(batch.Select(b => b.Formula).ToArray(), layout.Inputs?.Types ?? new Dictionary<string, int>(), layout.Functions);
                for (int i = 0; i < batch.Length; i++)
                    foreach (var reference in checks[i].References) Field(reference.Name, batch[i].Decides || reference.Summary != null);
            }
            if (all) deciding.UnionWith(printed);
            return deciding;

            void Field(string? name, bool decides)
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                name = name.Trim('{', '}');
                // "Sum of invoice.amount" and "Nth largest (N = 2) of invoice.amount" total the last field.
                int of = name[0] is '@' or '#' or '?' ? -1 : name.LastIndexOf(" of ", StringComparison.Ordinal);
                if (of >= 0) name = name[(of + 4)..];
                if (of >= 0 || name[0] == '#') decides = true;
                if (!(decides ? deciding : printed).Add(name)) return;
                // Rows can supply the value of a formula, which then reads no column.
                if (rows.All(r => r.Columns.Contains(name))) return;
                if (name[0] == '@' && layout.Formulas.TryGetValue(name[1..], out var formula)) Formula(formula, decides);
                foreach (var total in totals[name])
                {
                    Field(total.SummarizedFieldName, true);
                    foreach (string? condition in new[] { total.EvaluateCondition, total.ResetCondition })
                        if (condition?.Contains('{') == true) Formula(new(condition), true);
                        else Field(condition, true);
                }
            }

            void Formula(ReportFormula formula, bool decides)
            {
                if (formula.Text.Contains('{')) pending.Add((formula, decides));
            }
        }

        private static string Qualified(string table, string field) => table.Length > 0 ? table + "." + field : field;
    }
}
