using System.Collections;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// The groups with a top or bottom N. Each instance of such a group gets a rank by its summary, among the instances in
/// the same group above it, and the converted report sorts and filters on that rank. The instances are those that the
/// report prints, so a group on a formula, on a date interval or in specified order ranks like one on a column.
/// </summary>
internal static class PrintTopN
{
    /// <summary>What ranks the instances: a summary by its stored code, and the names of the values it reads.</summary>
    private sealed record Measure(byte Operation, int Parameter, string Source, string Second);

    private static readonly ConditionalWeakTable<GroupTopN, Measure> Measures = new();

    private static string Qualified(string table, string field) => table.Length == 0 ? field : table + "." + field;

    // The parsed model has a function for some of the summaries. A stored definition replaces it.
    private static Measure? Of(GroupTopN top)
    {
        if (Measures.TryGetValue(top, out var measure)) return measure;
        byte? operation = top.Function switch
        {
            AggregateFunction.Sum => 0, AggregateFunction.Average => 1, AggregateFunction.Variance => 2, AggregateFunction.StandardDeviation => 3,
            AggregateFunction.Maximum => 4, AggregateFunction.Minimum => 5, AggregateFunction.Count => 6, AggregateFunction.DistinctCount => 9, _ => null
        };
        return operation is byte code ? new(code, 0, Qualified(top.TableName, top.FieldName), "") : null;
    }

    internal static bool RanksByFormula(ReportLayout layout) =>
        layout.Groups.Any(g => g.Ranking?.Summary is { } s && (s.Summarized.Pool == 1 || s.Secondary.Pool == 1)) || layout.Subreports.Any(s => RanksByFormula(s.Layout));

    /// <summary>Gives each group the N that the file stores for it, also where the parser knows no function for its summary.</summary>
    internal static void Restore(ReportDefinition report, ReportLayout layout)
    {
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, new()))
            for (int i = 0; i < definition.Groups.Count && i < scope.Layout.Groups.Count; i++)
            {
                if (scope.Layout.Groups[i].Ranking is not { } stored) continue;
                if (stored.Summary is not { } summary)
                {
                    // Without a definition the parser's reading of the caption stands. A caption that it cannot read ranks nothing.
                    if (definition.Groups[i].TopN == null)
                        Measures.Add(definition.Groups[i].TopN = new() { Count = stored.Count, DiscardOthers = stored.Discard, OthersName = stored.OthersName }, new(byte.MaxValue, 0, "", ""));
                    continue;
                }
                string source = Source(summary.Summarized), second = Source(summary.Secondary);
                int dot = source.StartsWith('@') ? -1 : source.IndexOf('.');
                var top = definition.Groups[i].TopN = new()
                {
                    Count = stored.Count, DiscardOthers = stored.Discard, OthersName = stored.OthersName, Bottom = stored.Bottom,
                    TableName = dot < 0 ? "" : source[..dot], FieldName = source[(dot + 1)..]
                };
                // The share of a total has no code of its own.
                Measures.Add(top, new(summary.ShareOf != null ? byte.MaxValue : summary.Operation, summary.Parameter, source, second));
            }

        static string Source(NativeSummaryDefinition.Reference reference) => reference.Pool == 1 ? "@" + reference.Name.TrimStart('@') : reference.Name;
    }

    /// <summary>Adds a record formula for each formula that a ranking summary reads. One that has no value for a record before
    /// the report prints gets none, and its group then says so.</summary>
    internal static void Compute(ReportDefinition report, ReportLayout layout, RuntimeOverrides data,
        Dictionary<ReportDefinition, PrintScripts.RecordFormulaNames> scripts, IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading)
    {
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
            for (int i = 0; i < definition.Groups.Count; i++)
            {
                if (definition.Groups[i].TopN is not { } top || Of(top) is not { } measure) continue;
                var computed = measure with { Source = Column(measure.Source, "Rank"), Second = Column(measure.Second, "Weight") };
                if (computed != measure) Measures.AddOrUpdate(top, computed);

                string Column(string source, string part)
                {
                    if (!source.StartsWith('@') || definition.Fields.OfType<FormulaField>().FirstOrDefault(f => Names(f, source)) is not { } formula) return source;
                    // A formula that is calculated while the records are read is a column by now.
                    var calculated = reading?.GetValueOrDefault(scope.Layout)?.Columns.Values;
                    if (calculated?.Contains(formula.FormulaText.Trim('{', '}'), StringComparer.OrdinalIgnoreCase) == true) return source;
                    // A subreport gets its parameters, and those columns, when it prints.
                    bool linked = ReadTimeFormulas.ReadsPerChildInvocation(report, definition);
                    if (!scope.Layout.Formulas.TryGetValue(source[1..], out var text) || PrintGroupSelection.Dependencies(text, scope.Layout.Formulas, scope.Layout.Functions)
                        .Any(c => !GroupSelection.HasRecordValue(c) || linked && c.References.Any(r => r.Name.StartsWith('?') || calculated?.Contains(r.Name, StringComparer.OrdinalIgnoreCase) == true)))
                        return source;
                    string helper = $"RptStudioGroup{i + 1}{part}";
                    while (definition.Fields.Any(f => Names(f, helper))) helper += "_";
                    definition.Fields.Add(new FormulaField { Name = helper, FormulaText = "{" + source + "}", ResultType = formula.ResultType });
                    if (!scripts.TryGetValue(definition, out var names)) scripts.Add(definition, names = []);
                    names.Add(helper);
                    return "@" + helper;
                }
            }
    }

    private static bool Names(ReportField field, string name) => field.Name.TrimStart('@').Equals(name.TrimStart('@'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The rows with the rank of each instance that the report prints, 1 first.</summary>
    internal static async Task<DataTable> AddRanksAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms, List<string> warnings)
    {
        // The instance of a record at each level, numbered in the order in which they would print without ranks.
        var rows = await SelectionProbe.GroupRowsAsync(report, rdl, data, parms, []).ConfigureAwait(false);
        var selected = Enumerable.Range(0, rows.Length).Where(r => rows[r] != null).ToArray();
        var ranked = data.Copy();
        for (int level = 0; level < report.Groups.Count; level++)
        {
            var group = report.Groups[level];
            string name = Name(level);
            if (group.TopN is not { } top)
            {
                if (group.SortOrder == GroupSortOrder.OriginalOrder)
                    warnings.Add($"{name} prints in ascending order: RptStudio cannot print the original order in a report with a top or bottom N.");
                continue;
            }
            string which = $"{(top.Bottom ? "bottom" : "top")} {top.Count.ToString(CultureInfo.InvariantCulture)}";
            if (Values(report, data, top) is not { } value)
            {
                warnings.Add($"{name} prints all its groups, not only the {which}: RptStudio cannot calculate the summary that ranks them.");
                continue;
            }
            var column = ranked.Columns.Add(RdlConverter.TopNRankField(group.Level), typeof(int));
            bool others = false;
            foreach (var outer in selected.GroupBy(r => level == 0 ? 0 : rows[r]!.Levels[level - 1]))
            {
                var instances = outer.GroupBy(r => rows[r]!.Levels[level]).Select(g => (Number: g.Key, Rows: g.ToArray(), Value: value(g))).ToArray();
                // An instance without a value comes last, and equal ones keep the ascending order of the group's field.
                var filled = instances.OrderBy(g => g.Value == null);
                var ordered = (top.Bottom ? filled.ThenBy(g => g.Value, Comparer) : filled.ThenByDescending(g => g.Value, Comparer))
                    .ThenBy(g => group.SortOrder == GroupSortOrder.Descending ? -g.Number : g.Number);
                int rank = 0;
                foreach (var instance in ordered)
                {
                    rank++;
                    foreach (int row in instance.Rows) ranked.Rows[row][column] = rank;
                }
                others |= rank > top.Count;
            }
            if (others && !top.DiscardOthers)
                warnings.Add($"{name} prints each group after the {which} by itself: RptStudio cannot gather them as \"{top.OthersName}\".");
            if (others && top.DiscardOthers)
                foreach (int above in TotalsAbove(rdl, level))
                    warnings.Add($"The totals of {Name(above)} count only the {which} of {Name(level)}: RptStudio cannot add the groups that are left out.");
        }
        return ranked;

        string Name(int level) => report.Groups[level] is var group ? $"Group {level + 1} ({{{PrintGroupOrders.For(group)?.Field ?? Qualified(group.TableName, group.FieldName)}}})" : "";
    }

    private static readonly RunningTotalAccumulator.ValueComparer Comparer = new(ignoreCase: true);

    // The summary over some of the rows, or null when it cannot be calculated.
    private static Func<IEnumerable<int>, object?>? Values(ReportDefinition report, DataTable data, GroupTopN top)
    {
        if (Of(top) is not { Operation: <= 18 } measure) return null;
        bool any = measure.Operation is 4 or 5 or 6 or 9 or 17 or 18, two = measure.Operation is 10 or 11 or 12;
        // A count of the records names no field.
        if (measure is { Operation: 6, Source.Length: 0 }) return rows => (double)rows.Count();
        if (Column(measure.Source) is not { } first) return null;
        var second = two ? Column(measure.Second) : null;
        if (two && second == null) return null;
        return rows =>
        {
            var total = new RunningTotalAccumulator(measure.Operation, measure.Parameter, RunningTotalAccumulator.Output.Value, new(report.CaseInsensitiveStrings));
            foreach (int row in rows) total.Add(Value(row, first), second == null ? null : Value(row, second));
            return total.Result() switch { null when measure.Operation == 0 => 0d, int count => (double)count, var result => result };
        };

        DataColumn? Column(string source)
        {
            if (!source.StartsWith('@')) return PrintData.FindColumn(data, source);
            // A formula is a column when its values were calculated before the print.
            return report.Fields.OfType<FormulaField>().FirstOrDefault(f => Names(f, source))?.FormulaText is ['{', .. var column, '}'] &&
                column.IndexOfAny(['{', '}', '@']) < 0 ? PrintData.FindColumn(data, column) : null;
        }

        object? Value(int row, DataColumn column)
        {
            object cell = data.Rows[row][column];
            // The converted report reads such a null as a value too. A date stays empty.
            if (cell is DBNull) return !report.ConvertDatabaseNulls || column.DataType == typeof(DateTime) ? null
                : !any || column.DataType != typeof(string) && column.DataType != typeof(bool) ? 0d : column.DataType == typeof(bool) ? false : "";
            if (any && cell is string or bool or DateTime) return cell;
            return double.TryParse(Convert.ToString(cell, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number
                : any ? Convert.ToString(cell, CultureInfo.InvariantCulture) : null;
        }
    }

    /// <summary>Leaves the groups past N out of a report without detail columns too. The converter writes the filter only for a table
    /// with them. A total outside the groups still counts every record, as Crystal's does (SAP Knowledge Base 1212705).</summary>
    internal static string Rewrite(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Where(g => g.TopN is { DiscardOthers: true }).ToArray();
        if (groups.Length == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        if (MainTable(document) is not { } table || table.Element(ns + "DataSetName") is not { } data) return rdl;
        var filters = table.Element(ns + "Filters");
        if (filters == null) data.AddAfterSelf(filters = new XElement(ns + "Filters"));
        foreach (var group in groups)
        {
            string rank = $"Fields!{RdlConverter.TopNRankField(group.Level)}.Value", expression = $"=IIf(IsNothing({rank}), 0, {rank})";
            if (filters.Descendants(ns + "FilterExpression").Any(e => e.Value == expression)) continue;
            filters.Add(new XElement(ns + "Filter", new XElement(ns + "FilterExpression", expression), new XElement(ns + "Operator", "LessThanOrEqual"),
                new XElement(ns + "FilterValues", new XElement(ns + "FilterValue", "=" + group.TopN!.Count.ToString(CultureInfo.InvariantCulture)))));
        }
        foreach (var text in table.Elements(ns + "Header").Concat(table.Elements(ns + "Footer")).SelectMany(Expressions).ToArray())
            text.Value = OverAllRecords(text.Value, data.Value);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static XElement? MainTable(XDocument document) =>
        document.Descendants(document.Root!.Name.Namespace + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");

    // The expressions of a row, without those of a chart or cross-tab in it, which has its own records.
    private static IEnumerable<XText> Expressions(XElement row) => row.DescendantNodes().OfType<XText>().Where(t => t.Value.TrimStart().StartsWith('=') &&
        !t.Ancestors().TakeWhile(e => e != row).Any(e => e.Name.LocalName is "Table" or "Matrix" or "Chart" or "List" or "Subreport"));

    private static readonly HashSet<string> Summaries = new(StringComparer.OrdinalIgnoreCase)
        { "Sum", "Avg", "Count", "CountDistinct", "Max", "Min", "StDev", "StDevP", "Var", "VarP", "Aggregate" };

    // Where each summary call in an expression ends, and the scope that it names.
    private static IEnumerable<(int End, string? Scope)> Calls(string expression)
    {
        // The start of the last argument of each open call, and whether the call is a summary.
        var open = new Stack<(bool Summary, int Argument)>();
        for (int i = 0; i < expression.Length; i++)
            switch (expression[i])
            {
                case '"':
                    i = expression.IndexOf('"', i + 1);
                    if (i < 0) yield break;
                    break;
                case '(':
                    int name = i;
                    while (name > 0 && (char.IsLetterOrDigit(expression[name - 1]) || expression[name - 1] is '_' or '.' or '!')) name--;
                    open.Push((Summaries.Contains(expression[name..i]), -1));
                    break;
                case ',' when open.TryPop(out var call):
                    open.Push(call with { Argument = i + 1 });
                    break;
                case ')' when open.TryPop(out var call) && call.Summary:
                    yield return (i, call.Argument < 0 ? null : expression[call.Argument..i].Trim().Trim('"'));
                    break;
            }
    }

    private static string OverAllRecords(string expression, string data)
    {
        foreach (var (end, _) in Calls(expression).Where(c => c.Scope == null).Reverse()) expression = expression.Insert(end, $", \"{data}\"");
        return expression;
    }

    // The groups above a level whose totals the converted report counts after the filter.
    private static IEnumerable<int> TotalsAbove(string rdl, int level)
    {
        if (level == 0 || MainTable(XDocument.Parse(rdl)) is not { } table) return [];
        XNamespace ns = table.Name.Namespace;
        var named = Enumerable.Range(0, level).ToDictionary(l => $"Group{l + 1}");
        return Expressions(table).SelectMany(text => Calls(text.Value).Select(c => c.Scope ??
                (string?)text.Ancestors(ns + "TableGroup").FirstOrDefault()?.Element(ns + "Grouping")?.Attribute("Name") ?? ""))
            .Where(named.ContainsKey).Select(scope => named[scope]).Distinct().Order();
    }
}
