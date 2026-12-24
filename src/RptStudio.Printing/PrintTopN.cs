using System.Collections;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// The groups with a top or bottom N. Each instance of such a group gets a rank by its summary, among the instances in
/// the same group above it, and the converted report sorts and filters on that rank. The instances are those that the
/// report prints, so a group on a formula, on a date interval or in specified order ranks like one on a column.
/// </summary>
internal static partial class PrintTopN
{
    /// <summary>What ranks the instances: a summary by its stored code, and the names of the values it reads. A formula
    /// that is calculated for it has a helper with the values.</summary>
    private sealed record Measure(byte Operation, int Parameter, string Source, string Second, string? SourceHelper = null, string? SecondHelper = null);

    private static readonly Measure Unknown = new(byte.MaxValue, 0, "", "");

    private static readonly ConditionalWeakTable<GroupTopN, Measure> Measures = new();

    private static string Qualified(string table, string field) => table.Length == 0 ? field : table + "." + field;

    /// <summary>The second field of the summary that ranks the groups, or an empty text.</summary>
    internal static string Weight(GroupTopN top) => Of(top)?.Second ?? "";

    // The parsed model has a function for some of the summaries. A stored definition replaces it.
    private static Measure? Of(GroupTopN top)
    {
        if (Measures.TryGetValue(top, out var measure)) return measure;
        foreach (var (code, function) in Functions)
            if (function == top.Function) return new(code, 0, Qualified(top.TableName, top.FieldName), "");
        return null;
    }

    private static readonly Dictionary<byte, AggregateFunction> Functions = new()
    {
        [0] = AggregateFunction.Sum, [1] = AggregateFunction.Average, [2] = AggregateFunction.Variance, [3] = AggregateFunction.StandardDeviation,
        [4] = AggregateFunction.Maximum, [5] = AggregateFunction.Minimum, [6] = AggregateFunction.Count, [9] = AggregateFunction.DistinctCount
    };

    /// <summary>What the summaries that rank the groups read.</summary>
    internal static IEnumerable<string> Sources(ReportDefinition report) =>
        report.Groups.Select(g => g.TopN).OfType<GroupTopN>().Select(Of).OfType<Measure>().SelectMany(m => new[] { m.Source, m.Second });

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
                    // The parser can give this group the sort of another one.
                    if (stored.Source == GroupRanking.Origin.None) definition.Groups[i].TopN = null;
                    else if (stored.Source == GroupRanking.Origin.Unclear || definition.Groups[i].TopN == null)
                        Measures.Add(definition.Groups[i].TopN = new() { Count = stored.Count, DiscardOthers = stored.Discard, OthersName = stored.OthersName, Bottom = stored.Bottom }, Unknown);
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
                var computed = measure with { SourceHelper = Helper(measure.Source, "Rank"), SecondHelper = Helper(measure.Second, "Weight") };
                if (computed != measure) Measures.AddOrUpdate(top, computed);

                string? Helper(string source, string part)
                {
                    if (!source.StartsWith('@') || definition.Fields.OfType<FormulaField>().FirstOrDefault(f => Names(f, source)) is not { } formula) return null;
                    // A formula that is calculated while the records are read is a column by now.
                    var calculated = reading?.GetValueOrDefault(scope.Layout)?.Columns.Values;
                    if (calculated?.Contains(formula.FormulaText.Trim('{', '}'), StringComparer.OrdinalIgnoreCase) == true) return null;
                    // A subreport gets its parameters, and those columns, when it prints.
                    bool linked = ReadTimeFormulas.ReadsPerChildInvocation(report, definition);
                    if (!scope.Layout.Formulas.TryGetValue(source[1..], out var text) || PrintGroupSelection.Dependencies(text, scope.Layout.Formulas, scope.Layout.Functions)
                        .Any(c => !GroupSelection.HasRecordValue(c) || linked && c.References.Any(r => r.Name.StartsWith('?') || calculated?.Contains(r.Name, StringComparer.OrdinalIgnoreCase) == true)))
                        return null;
                    string helper = $"RptStudioGroup{i + 1}{part}";
                    while (definition.Fields.Any(f => Names(f, helper))) helper += "_";
                    definition.Fields.Add(new FormulaField { Name = helper, FormulaText = "{" + source + "}", ResultType = formula.ResultType });
                    if (!scripts.TryGetValue(definition, out var names)) scripts.Add(definition, names = []);
                    names.Add(helper);
                    return "@" + helper;
                }
            }
    }

    /// <summary>The helpers of a report with the formula that each has the values of.</summary>
    internal static Dictionary<string, string> Helpers(ReportDefinition report)
    {
        var helpers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var top in report.Groups.Select(g => g.TopN).OfType<GroupTopN>())
            if (Of(top) is { } measure)
            {
                if (measure.SourceHelper is { } source) helpers.TryAdd(source, measure.Source);
                if (measure.SecondHelper is { } second) helpers.TryAdd(second, measure.Second);
            }
        return helpers;
    }

    private static bool Names(ReportField field, string name) => field.Name.TrimStart('@').Equals(name.TrimStart('@'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The rows with the rank of each instance that the report prints, 1 first.</summary>
    internal static async Task<DataTable> AddRanksAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms, List<string> warnings)
    {
        // The instance of a record at each level, numbered in the order in which they would print without ranks.
        var rows = await SelectionProbe.GroupRowsAsync(report, rdl, data, parms, []).ConfigureAwait(false);
        var selected = Enumerable.Range(0, rows.Length).Where(r => rows[r] != null).ToArray();
        var ranked = data.Copy();
        var discarded = new HashSet<int>();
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
            string which = Which(top);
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
                bool prints = !discarded.Contains(outer.First());
                foreach (var instance in ordered)
                {
                    rank++;
                    foreach (int row in instance.Rows) ranked.Rows[row][column] = rank;
                    if (rank > top.Count && top.DiscardOthers) discarded.UnionWith(instance.Rows);
                }
                others |= prints && rank > top.Count;
            }
            if (others && !top.DiscardOthers)
                warnings.Add($"{name} prints each group after the {which} by itself: RptStudio cannot gather them as \"{top.OthersName}\".");
            if (others && top.DiscardOthers)
                foreach (string part in Partial(report, rdl, level, column.ColumnName, Name))
                    warnings.Add($"{part} only the {which} of {Name(level)}: RptStudio cannot add the groups that are left out.");
        }
        return ranked;

        string Name(int level) => $"Group {level + 1} ({{{Field(report.Groups[level])}}})";
    }

    /// <summary>The ranks for a chart of the groups in a report that does not print the groups themselves, from the columns of the data.</summary>
    internal static async Task<DataTable> AddChartRanksAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms, List<string> warnings)
    {
        var charted = report.Groups.Select((g, i) => (Group: g, Index: i, Top: g.TopN))
            .Where(g => g.Top != null && rdl.Contains($"Fields!{RdlConverter.TopNRankField(g.Group.Level)}.Value", StringComparison.Ordinal)).ToArray();
        if (charted.Length == 0) return data;
        bool known = true;
        foreach (var (_, _, top) in charted)
            if (Of(top!) is { } measure && Functions.TryGetValue(measure.Operation, out var function)) top!.Function = function;
            else known = false;
        var ranked = known ? TableJoiner.AddTopNRanks(report, data, await SelectionProbe.SelectedIndicesAsync(rdl, data, parms).ConfigureAwait(false)) : data;
        foreach (var (group, index, top) in charted)
            if (!ranked.Columns.Contains(RdlConverter.TopNRankField(group.Level)))
                warnings.Add($"Group {index + 1} ({{{Field(group)}}}) prints all its groups, not only the {Which(top!)}: RptStudio cannot calculate the summary that ranks them.");
        return ranked;
    }

    private static string Which(GroupTopN top) => $"{(top.Bottom ? "bottom" : "top")} {top.Count.ToString(CultureInfo.InvariantCulture)}";

    private static string Field(GroupDefinition group) => PrintGroupOrders.For(group)?.Field ?? Qualified(group.TableName, group.FieldName);

    private static readonly Comparer<object?> Comparer = Comparer<object?>.Create((a, b) =>
        a is decimal x && b is decimal y ? x.CompareTo(y) : a is decimal or double && b is decimal or double ? Convert.ToDouble(a).CompareTo(Convert.ToDouble(b)) : Texts.Compare(a, b));
    private static readonly RunningTotalAccumulator.ValueComparer Texts = new(ignoreCase: true);

    // A quotient or a product in a double has an error in its last digits. Two totals that agree in 15 digits are equal, so three times 1 / 3 is 1.
    private static object? Ranked(object? value) => value switch
    {
        decimal number when Math.Abs(number) < 1_000_000_000_000_000m => decimal.Parse(number.ToString("G15", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture),
        double number => double.Parse(number.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture),
        _ => value
    };

    // The summary over some of the rows, or null when it cannot be calculated. The statistics are those of the group footers, so a
    // group whose summary prints blank has no value here.
    private static Func<IEnumerable<int>, object?>? Values(ReportDefinition report, DataTable data, GroupTopN top)
    {
        if (Of(top) is not { Operation: <= 18 } measure) return null;
        byte operation = measure.Operation;
        // An Nth value starts at the first.
        int parameter = operation is 15 or 16 or 18 ? Math.Max(1, measure.Parameter) : measure.Parameter;
        // A count of the records names no field.
        if (operation == 6 && measure.Source.Length == 0) return rows => (decimal)rows.Count();
        if (Column(measure.SourceHelper ?? measure.Source) is not { } first) return null;
        var second = operation is 10 or 11 or 12 ? Column(measure.SecondHelper ?? measure.Second) : null;
        if (operation is 10 or 11 or 12 && second == null) return null;
        // The amounts of a column add up exactly. The variances, the correlation and the covariance are calculated with doubles.
        bool exact = operation is not (2 or 3 or 7 or 8 or 10 or 11) && !measure.Source.StartsWith('@') && !measure.Second.StartsWith('@');
        bool numeric = first.DataType != typeof(string) && first.DataType != typeof(bool) && first.DataType != typeof(DateTime);
        return rows =>
        {
            var cells = rows.Select(row => Cell(row, first)).ToList();
            var numbers = cells.Select(Number).ToList();
            var filled = numbers.OfType<object>().ToArray();
            object? value = operation switch
            {
                0 => Total(filled),
                1 => filled.Length == 0 ? null : Total(filled) is decimal sum ? sum / filled.Length : Convert.ToDouble(Total(filled)) / filled.Length,
                2 or 3 => PrintGroupStatistics.Calculate(operation == 3, numbers),
                7 or 8 => PrintGroupStatistics.CalculatePopulation(operation == 8, numbers),
                10 or 11 or 12 => PrintGroupStatistics.CalculatePair(operation, numbers, rows.Select(row => Number(Cell(row, second!))).ToList()),
                13 or 14 => PrintGroupStatistics.CalculateRanked(operation, parameter, numbers),
                >= 15 when numeric => PrintGroupStatistics.CalculateRanked(operation, parameter, numbers),
                4 when numeric => filled.Max(Comparer),
                5 when numeric => filled.Min(Comparer),
                // 2.0 and 2.00 are one number, and two numbers that a double cannot tell apart are not.
                9 when numeric => (decimal)filled.Select(n => n is decimal exact ? exact / 1.0000000000000000000000000000m : n).Distinct().Count(),
                _ => Accumulated(cells)
            };
            return value is int count ? (decimal)count : exact ? value : Ranked(value);
        };

        // Decimal amounts add up exactly, so 0.1 + 0.2 and 0.3 are equal.
        static object Total(object[] numbers)
        {
            try { if (numbers.All(n => n is decimal)) return numbers.Sum(n => (decimal)n); }
            catch (OverflowException) { }
            return numbers.Sum(Convert.ToDouble);
        }

        // Texts, dates and booleans.
        object? Accumulated(List<object?> cells)
        {
            var total = new RunningTotalAccumulator(operation, parameter, RunningTotalAccumulator.Output.Value, new(report.CaseInsensitiveStrings));
            foreach (object? cell in cells) total.Add(cell, null);
            return total.Result();
        }

        DataColumn? Column(string source)
        {
            if (!source.StartsWith('@')) return PrintData.FindColumn(data, source);
            // A formula is a column when its values were calculated before the print.
            return report.Fields.OfType<FormulaField>().FirstOrDefault(f => Names(f, source))?.FormulaText is ['{', .. var column, '}'] &&
                column.IndexOfAny(['{', '}', '@']) < 0 ? PrintData.FindColumn(data, column) : null;
        }

        object? Cell(int row, DataColumn column) => data.Rows[row][column] switch
        {
            // The converted report reads such a null as a value too. A date stays empty.
            DBNull => !report.ConvertDatabaseNulls || column.DataType == typeof(DateTime) ? null : column.DataType == typeof(string) ? "" : column.DataType == typeof(bool) ? false
                : column.DataType == typeof(double) || column.DataType == typeof(float) ? 0d : 0m,
            var cell => cell
        };

        static object? Number(object? cell) => cell switch
        {
            null or bool or DateTime => null,
            double or float => double.IsFinite(Convert.ToDouble(cell)) ? Convert.ToDouble(cell) : null,
            string text => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal exact) ? exact
                : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && double.IsFinite(number) ? number : null,
            _ => Convert.ToDecimal(cell, CultureInfo.InvariantCulture)
        };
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
        // A calculated field names the group of each total but that of the whole report. Beside the second dataset of a subreport,
        // the print engine would count only the records that the table prints.
        foreach (var value in document.Descendants(ns + "DataSet").Where(d => (string?)d.Attribute("Name") == data.Value).Descendants(ns + "Field").Elements(ns + "Value"))
            value.Value = OverAllRecords(value.Value, data.Value);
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

    // What the converted report counts after the filter: the totals of the groups above a level, and a chart or cross-tab in a row
    // of the table that is outside the level. The print engine gives that one the records of the row.
    private static IEnumerable<string> Partial(ReportDefinition report, string rdl, int level, string rank, Func<int, string> name)
    {
        if (MainTable(XDocument.Parse(rdl)) is not { } table) return [];
        XNamespace ns = table.Name.Namespace;
        table.Descendants().Where(e => e.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim() == "true").Remove();
        var above = Enumerable.Range(0, level).ToDictionary(l => $"Group{l + 1}");
        var totals = Expressions(table).SelectMany(text => Calls(text.Value).Select(c => c.Scope ??
                (string?)text.Ancestors(ns + "TableGroup").FirstOrDefault()?.Element(ns + "Grouping")?.Attribute("Name") ?? ""))
            .Concat(Calculated(table).SelectMany(Calls).Select(c => c.Scope ?? ""))
            .Where(above.ContainsKey).Select(scope => above[scope])
            .Concat(Carried(report).SelectMany(field => above.Values.Where(l => new[] { Field(report.Groups[l]), Qualified(report.Groups[l].TableName, report.Groups[l].FieldName) }
                .Contains(field, StringComparer.OrdinalIgnoreCase))))
            .Distinct().Order().Select(l => $"The totals of {name(l)} count");
        var bands = (table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup") ?? []).Take(level).Select((g, l) => (Band: g, Place: $"in {name(l)}"))
            .Prepend((Band: table, Place: "beside a field in the report header or footer"));
        return totals.Concat(bands.SelectMany(b => b.Band.Elements(ns + "Header").Concat(b.Band.Elements(ns + "Footer")).Descendants()
            // Crystal charts the printed groups in a chart on the group itself. The converter gives that one the filter of the group.
            .Where(e => e.Name.LocalName == "Matrix" || e.Name.LocalName == "Chart" && !e.Descendants(ns + "FilterExpression").Any(f => f.Value.Contains($"Fields!{rank}.Value", StringComparison.Ordinal)))
            .Select(e => $"The {(e.Name.LocalName == "Chart" ? "chart" : "cross-tab")} {b.Place} counts")).Distinct());
    }

    // The calculated fields of the dataset that the table and the page bands read, also through each other. A total in a formula is
    // in one of them, with the name of its group.
    private static IEnumerable<string> Calculated(XElement table)
    {
        XNamespace ns = table.Name.Namespace;
        var fields = table.Document!.Descendants(ns + "Field").Where(f => f.Element(ns + "Value") != null)
            .ToLookup(f => (string?)f.Attribute("Name") ?? "", f => f.Element(ns + "Value")!.Value, StringComparer.OrdinalIgnoreCase);
        var bands = table.Document.Root!.Elements().Where(e => e.Name.LocalName is "PageHeader" or "PageFooter");
        var written = bands.SelectMany(Expressions).Select(t => t.Value).ToArray();
        var pending = new Queue<string>(table.DescendantNodes().OfType<XText>().Select(t => t.Value).Where(t => t.TrimStart().StartsWith('=')).Concat(written));
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryDequeue(out string? expression))
            foreach (Match reference in FieldReference().Matches(expression).Where(m => m.Groups[1].Success))
                if (read.Add(reference.Groups[1].Value))
                    foreach (string value in fields[reference.Groups[1].Value]) pending.Enqueue(value);
        return read.SelectMany(name => fields[name]).Concat(written);
    }

    // Passes over the quoted texts.
    [GeneratedRegex("""
        "[^"]*"|\bFields!(\w+)\.Value\b
        """, RegexOptions.CultureInvariant)]
    private static partial Regex FieldReference();

    // The group of each total that a formula adds to a variable, also in a hidden section, which still calculates. The converted
    // report adds the records in its place, and no longer names the group.
    private static IEnumerable<string> Carried(ReportDefinition report)
    {
        var placed = report.Sections.SelectMany(s => s.Objects).OfType<FieldObject>().Select(o => o.FieldName.TrimStart('@')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return report.Fields.OfType<FormulaField>().Where(f => placed.Contains(f.Name.TrimStart('@')) && (f.Syntax == FormulaSyntax.Basic || f.FormulaText.Contains(":=", StringComparison.Ordinal)))
            .SelectMany(f => PrintGroupOrders.TotalledGroups(new(f.FormulaText, f.Syntax == FormulaSyntax.Basic)));
    }

    /// <summary>The report before a top or bottom N leaves groups out.</summary>
    internal static string WithoutFilters(ReportDefinition report, string rdl)
    {
        if (!report.Groups.Any(g => g.TopN is { DiscardOthers: true })) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        if (MainTable(document) is not { } table) return rdl;
        XNamespace ns = table.Name.Namespace;
        var ranks = report.Groups.Where(g => g.TopN != null).Select(g => $"Fields!{RdlConverter.TopNRankField(g.Level)}.Value").ToArray();
        var filters = table.Element(ns + "Filters");
        filters?.Elements(ns + "Filter").Where(f => ranks.Any(((string?)f.Element(ns + "FilterExpression") ?? "").Contains)).Remove();
        if (filters?.HasElements == false) filters.Remove();
        return document.ToString(SaveOptions.DisableFormatting);
    }
}
