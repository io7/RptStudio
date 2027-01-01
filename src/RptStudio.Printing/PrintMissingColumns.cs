using System.Data;
using System.Text.RegularExpressions;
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
internal static partial class PrintMissingColumns
{
    private const string Property = "RptStudioMissingColumns";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    // A join adds placeholders for some absent columns, so note what the supplied tables lack before it.
    internal static HashSet<string> In(IReadOnlyDictionary<string, DataTable> tables, ReportDefinition report) =>
        Columns(report).Where(f => tables.TryGetValue(f.TableName, out var table) && table.Rows.Count > 0 && !table.Columns.Contains(f.ColumnName))
            .Select(Source).ToHashSet(Names);

    internal static void Note(DataTable joined, HashSet<string> missing) => joined.ExtendedProperties[Property] = missing;

    internal static IEnumerable<string> Warnings(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, bool declared, bool savedSelection)
    {
        foreach (var (definition, scope, owner, rows) in Read(report, layout, data))
        {
            if (Missing(definition, rows).ToHashSet(Names) is not { Count: > 0 } missing) continue;
            missing.IntersectWith(new Reader(definition, scope, rows).Fields(declared, savedSelection));
            if (missing.Count > 0)
                yield return $"{owner}The rows have no column for {string.Join(", ", missing.Order(Names))}. " +
                    "Lines, totals or fields can be missing from this print. Add the column, with null where a row has no value.";
        }
    }

    /// <summary>The formulas in the print that read a table which is no longer in the report. No source has rows for it.</summary>
    internal static IEnumerable<string> WithoutTable(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, bool savedSelection)
    {
        foreach (var (definition, scope, owner, rows) in Read(report, layout, data))
        {
            var tables = definition.DataSources.SelectMany(s => s.Tables).SelectMany(t => new[] { t.Alias, t.Name }).Where(n => n.Length > 0).ToHashSet(Names);
            if (tables.Count == 0) continue;
            var gone = Columns(definition).Where(f => !tables.Contains(f.TableName) &&
                !rows.Columns.Contains(Source(f)) && !rows.Columns.Contains(f.ColumnName)).ToLookup(f => f.TableName, Source, Names);
            if (gone.Count == 0) continue;
            var read = new Reader(definition, scope, rows).Fields(all: true, savedSelection);
            foreach (var formula in scope.Formulas.Where(f => read.Contains("@" + f.Key)).OrderBy(f => f.Key, Names))
                foreach (var table in gone)
                    if (table.Where(f => formula.Value.Text.Contains("{" + f + "}", StringComparison.OrdinalIgnoreCase)).Distinct(Names).Order(Names).ToArray() is { Length: > 0 } fields)
                        yield return $"{owner}{{@{formula.Key}}} reads the table {table.Key}, which is not in the report. It has no value for {string.Join(", ", fields)}.";
        }
    }

    // Every design in the print, with its rows. A subreport that is always hidden prints nothing.
    private static IEnumerable<(ReportDefinition Definition, ReportLayout Layout, string Owner, DataTable Rows)> Read(ReportDefinition report, ReportLayout layout, RuntimeOverrides data)
    {
        var visited = new HashSet<(ReportDefinition, DataTable)>();
        return Visit(report, layout, "", "", data.Data);

        // One design can have several placements, each with its own rows.
        IEnumerable<(ReportDefinition, ReportLayout, string, DataTable)> Visit(ReportDefinition definition, ReportLayout scope, string path, string owner, DataTable? rows)
        {
            if (rows is { Rows.Count: > 0 } && visited.Add((definition, rows))) yield return (definition, scope, owner, rows);
            foreach (var sub in Printed(definition).OfType<SubreportObject>())
            {
                // The page has only the link. The preview that it opens gives its own warnings.
                if (sub.OnDemand) continue;
                string childPath = PrintData.ChildScope(path, sub);
                if (sub.Report == null || scope.Subreports.FirstOrDefault(s => s.Id == childPath) is not { } child) continue;
                string? key = data.SubreportData.Keys.FirstOrDefault(k => PrintData.Matches(sub, childPath, k));
                foreach (var inner in Visit(sub.Report, child.Layout, childPath,
                    $"Subreport {(sub.SubreportName.Length > 0 ? sub.SubreportName : sub.ReportName)} ({childPath}): ", key == null ? null : data.SubreportData[key]))
                    yield return inner;
            }
        }
    }

    private static IEnumerable<ReportObject> Printed(ReportDefinition report) =>
        report.Sections.Where(s => !Hidden(s)).SelectMany(s => s.Objects).Where(o => !Hidden(o));

    internal static bool Hidden(Section section) => section.Suppress && string.IsNullOrWhiteSpace(section.SuppressFormula);
    internal static bool Hidden(ReportObject item) => item.SuppressOverride == true && string.IsNullOrWhiteSpace(item.SuppressFormula);
    private static bool Hidden(LayoutObject item) => item.Suppressed && string.IsNullOrWhiteSpace(item.SuppressFormula);

    // A hidden formula can still set a variable that a printed one shows.
    [GeneratedRegex(@":=|\b(?:shared|global)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();
    [GeneratedRegex(@"\{@([^{}]+)\}")]
    private static partial Regex Called();

    private static string Source(DatabaseField field) => field.TableName + "." + field.ColumnName;

    private static IEnumerable<string> Missing(ReportDefinition report, DataTable rows) =>
        rows.ExtendedProperties[Property] as HashSet<string> ??
        Columns(report).Where(f => !rows.Columns.Contains(Source(f)) && !rows.Columns.Contains(f.ColumnName)).Select(Source);

    // The general parser also reads a running total named Entry.Amount as column Amount of table #Entry.
    private static IEnumerable<DatabaseField> Columns(ReportDefinition report)
    {
        var totals = report.Fields.OfType<RunningTotalField>().Select(f => "#" + f.Name.TrimStart('#')).ToHashSet(Names);
        return report.Fields.OfType<DatabaseField>().Where(f => f.TableName.Length > 0 && !totals.Contains(Source(f)));
    }

    // Follows the report from what it prints and selects by to the database fields behind that.
    // A formula that nothing uses reads nothing.
    private sealed class Reader(ReportDefinition report, ReportLayout layout, DataTable rows)
    {
        // Fields that choose lines or make totals, and fields that are only printed.
        private readonly HashSet<string> deciding = new(Names), printed = new(Names);
        private readonly ILookup<string, string> columns = Columns(report).ToLookup(f => f.ColumnName, Source, Names);
        private readonly HashSet<string> sources = Columns(report).Select(Source).ToHashSet(Names);
        private List<(ReportFormula Formula, bool Decides)> pending = [];

        internal IReadOnlySet<string> Fields(bool all, bool savedSelection)
        {
            var totals = report.Fields.OfType<RunningTotalField>().ToLookup(f => "#" + f.Name.TrimStart('#'), Names);
            var captions = layout.Groups.Where(g => g.CaptionField != null)
                .SelectMany(g => NativeGroupRecords.CaptionNames(g.Level).Select(name => KeyValuePair.Create(name, g.CaptionField!)))
                .ToDictionary(Names);
            // The general parser drops the table of a total's field, and the second field of a weighted average.
            var inputs = layout.RunningTotals.ToLookup(t => "#" + t.Name, Names);
            foreach (string? selection in new[] { layout.Selections.Record, layout.Selections.Group }) Formula(new(selection ?? ""), true);
            if (savedSelection)
                foreach (var script in layout.Scripts.Where(s => s.Kind == "Saved data selection")) Formula(new(script.Text), true);
            foreach (var group in report.Groups)
            {
                Field(Qualified(group.TableName, group.FieldName), true);
                if (group.TopN is { FieldName.Length: > 0 } ranking) Field(Qualified(ranking.TableName, ranking.FieldName), true);
                if (group.TopN is { } weighted && PrintTopN.Weight(weighted) is { Length: > 0 } weight) Field(weight, true);
            }
            foreach (var sort in report.SortFields) Field(Qualified(sort.TableName, sort.FieldName), false);
            // The parser names a chart's formula without its mark, like a column. PrintChartFields puts the mark back,
            // unless two charts have the same name and place. The layout always has it.
            var charted = layout.Sections.SelectMany(s => s.Objects)
                .SelectMany(o => (o.Chart?.FormulaInputs ?? []).Select(f => (Chart: (o.Name, o.Bounds), Formula: f[1..]))).ToLookup(f => f.Chart, f => f.Formula);
            foreach (var item in Printed(report))
            {
                IEnumerable<string> names = item switch
                {
                    SubreportObject sub => sub.Links.Values,
                    CrossTabObject grid => grid.RowGroupFields.Concat(grid.ColumnGroupFields).Concat(grid.Cells.Select(c => c.FieldName)),
                    ChartObject chart when chart.CategoryFields.Append(chart.SeriesField).Any(f => f.StartsWith('@')) => chart.CategoryFields.Append(chart.SeriesField),
                    ChartObject chart => chart.CategoryFields.Append(chart.SeriesField).Except(charted[(chart.Name, chart.Bounds)], Names),
                    _ => []
                };
                foreach (string name in names) Field(name, true);
            }
            foreach (var section in layout.Sections)
            {
                bool hidden = section.Suppressed && string.IsNullOrWhiteSpace(section.SuppressFormula);
                foreach (var rule in hidden ? [] : section.StoredFormatRules ?? []) Formula(rule.Expression, rule.Property == "SectionSuppress");
                var hiddenGrids = section.Objects.Where(Hidden).Select(o => o.Id).ToHashSet();
                foreach (var item in section.Objects)
                {
                    if (hidden || Hidden(item) || item.GridId != null && hiddenGrids.Contains(item.GridId))
                    {
                        if (item.Binding is ['@', .. var name] && Assigns(name, new(Names))) Field(item.Binding, false);
                        continue;
                    }
                    foreach (string formula in item.Chart?.FormulaInputs ?? []) Field(formula, true);
                    // A placement keeps the table name that the converted model drops.
                    if (item.PrintedSummary?.Definition.Second is { } second) Field(second, true);
                    if (item.PlacedSummary is { } summary) Field(summary.Source, true);
                    else if (item.PrintedSummary?.Definition is { Source: { } source, Problem: null } && source.StartsWith('@')) Field(source, true);
                    else if (item.Kind is "Field" or "BLOB field" && item.PlacedSpecial == null)
                        Field(item.Binding is { } binding ? captions.GetValueOrDefault(binding, binding) : null, false);
                    if (item.Kind == "Text" && item.TextElements == null && item.Text is { } text)
                        foreach (var (name, sourceName) in captions)
                            if (text.Contains("{" + name + "}", StringComparison.OrdinalIgnoreCase)) Field(sourceName, false);
                    foreach (var rule in item.AppliedFormatRules) Formula(rule.Expression, false);
                    if (item.StoredSuppression is { } suppression) Formula(suppression, false);
                    foreach (var element in item.TextElements ?? [])
                    {
                        if (element.IsField && captions.TryGetValue(element.Text.Trim('{', '}'), out var caption)) Field(caption, false);
                        else if (element.IsField && !PrintSpecialFields.IsName(element.Text.Trim('{', '}'))) Formula(new(element.Text), false);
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
                {
                    foreach (var reference in checks[i].References) Field(reference.Name, batch[i].Decides || reference.Summary != null);
                    foreach (var group in checks[i].Groups)
                        if (PrintGroupNames.Matching(group, report) is [(_, var level)] &&
                            layout.Groups.ElementAtOrDefault(level)?.CaptionField is { } caption)
                            Field(caption, batch[i].Decides);
                }
            }
            if (all) deciding.UnionWith(printed);
            return deciding;

            void Field(string? name, bool decides)
            {
                name = name?.Trim('{', '}');
                if (string.IsNullOrWhiteSpace(name)) return;
                // "Sum of invoice.amount" and "Nth largest (N = 2) of invoice.amount" total the last field.
                string totaled = Totaled(name);
                if (totaled != name || name[0] == '#') decides = true;
                name = totaled;
                if (!(decides ? deciding : printed).Add(name)) return;
                // Charts and cross-tabs name a column without its table. The print then reads the first table that has it.
                if (!name.Contains('.')) (decides ? deciding : printed).UnionWith(columns[name].Take(1));
                // Rows can supply the value of a formula, which then reads no column. A row without it evaluates the formula.
                if (rows.Columns.Contains(name) && !rows.Rows.Cast<DataRow>().Any(r => r.IsNull(name))) return;
                if (name[0] == '@' && layout.Formulas.TryGetValue(name[1..], out var formula)) Formula(formula, decides);
                foreach (var input in inputs[name])
                {
                    Field(input.Field, true);
                    Field(input.SecondaryField, true);
                }
                foreach (var total in totals[name])
                {
                    foreach (string? condition in new[] { total.EvaluateCondition, total.ResetCondition })
                        if (condition?.Contains('{') == true) Formula(new(condition, layout.BasicConditions.Contains(condition)), true);
                        else Field(condition, true);
                }
            }

            // A column can have " of " in its own name.
            string Totaled(string name)
            {
                while (name is not ['@' or '#' or '?', ..] && !sources.Contains(name) && !columns.Contains(name) &&
                    name.IndexOf(" of ", StringComparison.Ordinal) is >= 0 and var of && name.Length > of + 4) name = name[(of + 4)..];
                return name;
            }

            bool Assigns(string name, HashSet<string> seen) => seen.Add(name) && layout.Formulas.TryGetValue(name, out var formula) &&
                (Assignment().IsMatch(formula.Text) || Called().Matches(formula.Text).Any(m => Assigns(m.Groups[1].Value, seen)));

            void Formula(ReportFormula formula, bool decides)
            {
                if (formula.Text.Contains('{')) pending.Add((formula, decides));
            }
        }

        private static string Qualified(string table, string field) => table.Length > 0 ? table + "." + field : field;
    }
}
