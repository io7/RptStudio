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

    // The N of a group whose groups all print, in the order of a summary.
    private const int All = int.MaxValue;

    /// <summary>Whether a top or bottom N chooses some of the groups. A sort by a summary only gives their order.</summary>
    internal static bool Chooses(GroupDefinition group) => group.TopN is { Count: < All };

    /// <summary>Whether the groups past N print as one, with a name of its own.</summary>
    internal static bool Gathers(GroupDefinition group) => Chooses(group) && !group.TopN!.DiscardOthers;

    // Without the ranks no group is past N.
    private static string Own(GroupDefinition group)
    {
        string rank = $"Fields!{RdlConverter.TopNRankField(group.Level)}.Value";
        return $"IIf(IsNothing({rank}), 0, {rank}) <= {group.TopN!.Count.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string Past(GroupDefinition group) => $"=IIf({Own(group)}, 0, 1)";

    /// <summary>Whether a group of the converted report has those past N as one.</summary>
    internal static bool IsGathered(GroupDefinition group, XElement grouping) => Gathers(group) &&
        grouping.Element(grouping.Name.Namespace + "GroupExpressions")?.Elements().FirstOrDefault()?.Value == Past(group);

    /// <summary>The name of a group, or that of the one group past N.</summary>
    internal static string Named(GroupDefinition group, string name) => Gathers(group) ? $"IIf({Own(group)}, {name}, \"{group.TopN!.OthersName.Replace("\"", "\"\"")}\")" : name;

    // One key for every group past N: none. IIf cannot give that beside a number or a date.
    private static string Key(GroupDefinition group, string value) => $"Choose(IIf({Own(group)}, 1, 2), {value}, Nothing)";

    // The group past N comes after the first N.
    private static string Last(GroupDefinition group, string rank) => $"=IIf({Own(group)}, {rank.TrimStart('=')}, {(group.TopN!.Count + 1).ToString(CultureInfo.InvariantCulture)})";

    private static readonly ConditionalWeakTable<GroupTopN, Measure> Measures = new();

    private static string Qualified(string table, string field) => table.Length == 0 ? field : table + "." + field;

    /// <summary>The second field of the summary that ranks the groups, or an empty text.</summary>
    internal static string Weight(GroupTopN top) => Of(top)?.Second ?? "";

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
                if (scope.Layout.Groups[i].Ranking is not { } ranking) continue;
                var stored = ranking.Count > 0 ? ranking : ranking with { Count = All, Discard = false };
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

    /// <summary>Leaves out the sort by a summary in a report that prints a group in original order, and says so. The ranks need the
    /// groups of each value together.</summary>
    internal static IEnumerable<string> KeepOriginalOrder(ReportDefinition report, ReportLayout layout, RuntimeOverrides data)
    {
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            // Beside named groups no group prints in original order, and PrintGroupOrders says so.
            if (scope.Layout.Groups.Any(g => g.OrderDetails?.Conditions != null) || definition.Groups.Any(Chooses) || definition.Groups.All(g => g.SortOrder != GroupSortOrder.OriginalOrder)) continue;
            foreach (var (group, level) in definition.Groups.Select((g, i) => (g, i)).Where(g => g.g.TopN != null))
            {
                group.TopN = null;
                yield return $"{Name(group, level)} prints in its own order: RptStudio cannot sort it by a summary in a report with a group in original order.";
            }
        }
    }

    private static string Name(GroupDefinition group, int level) => $"Group {level + 1} ({{{Field(group)}}})";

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
                    if (!scope.Layout.Formulas.TryGetValue(source[1..], out var text) ||
                        PrintGroupSelection.Dependencies(text, scope.Layout.Formulas, scope.Layout.Functions).Any(c => !GroupSelection.HasRecordValue(c))) return null;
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

    /// <summary>The rows with the rank of each instance that the report prints, 1 first. The summary that ranks an instance counts the
    /// records that a group selection leaves out of it, as the total that it prints does.</summary>
    internal static async Task<DataTable> AddRanksAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms, List<string> warnings)
    {
        var all = PrintAllRecords.Everyone(data);
        var printed = all == data ? null : data.Rows.Cast<DataRow>().Select(PrintAllRecords.Index).ToHashSet();
        // The instance of a record at each level, numbered in the order in which they would print without ranks.
        var rows = await SelectionProbe.GroupRowsAsync(report, rdl, all, parms, []).ConfigureAwait(false);
        var selected = Enumerable.Range(0, rows.Length).Where(r => rows[r] != null).ToArray();
        var ranked = all.Copy();
        for (int level = 0; level < report.Groups.Count; level++)
        {
            var group = report.Groups[level];
            string name = Name(group, level);
            if (group.TopN is not { } top)
            {
                if (group.SortOrder == GroupSortOrder.OriginalOrder)
                    warnings.Add($"{name} prints in ascending order: RptStudio cannot print the original order in a report with a top or bottom N.");
                continue;
            }
            string which = $"{(top.Bottom ? "bottom" : "top")} {top.Count.ToString(CultureInfo.InvariantCulture)}";
            if (Values(report, all, top) is not { } value)
            {
                warnings.Add(Chooses(group) ? $"{name} prints all its groups, not only the {which}: RptStudio cannot calculate the summary that ranks them."
                    : $"{name} prints in its own order: RptStudio cannot calculate the summary that sorts it.");
                continue;
            }
            var column = ranked.Columns.Add(RdlConverter.TopNRankField(group.Level), typeof(int));
            bool others = false;
            foreach (var outer in selected.GroupBy(r => level == 0 ? 0 : rows[r]!.Levels[level - 1]))
            {
                var instances = outer.GroupBy(r => rows[r]!.Levels[level]).Where(g => printed == null || g.Any(printed.Contains)).Select(g => (Number: g.Key, Rows: g.ToArray(), Value: value(g))).ToArray();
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
            // The groups inside those past N are the same for all of them.
            if (others && !top.DiscardOthers && report.Groups.Skip(level + 1).Any(g => g.TopN != null))
                rows = await SelectionProbe.GroupRowsAsync(report, WithoutFilters(report, rdl), ranked, parms, []).ConfigureAwait(false);
        }
        PrintAllRecords.SetRanks(data, ranked);
        if (printed == null) return ranked;
        var result = data.Copy();
        foreach (var rank in report.Groups.Select(g => ranked.Columns[RdlConverter.TopNRankField(g.Level)]).OfType<DataColumn>())
        {
            result.Columns.Add(rank.ColumnName, typeof(int));
            foreach (DataRow row in result.Rows) row[rank.ColumnName] = ranked.Rows[PrintAllRecords.Index(row)][rank];
        }
        return result;
    }

    /// <summary>Whether something in the RDL has the filter of a ranked group.</summary>
    internal static bool IsRead(ReportDefinition report, string rdl) => report.Groups.Any(g => g.TopN != null &&
        rdl.Contains($"Fields!{RdlConverter.TopNRankField(g.Level)}.Value", StringComparison.Ordinal));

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

    /// <summary>Prints the groups past N as one. Its records keep the order of their groups, unless the report sorts the records.</summary>
    internal static string Gather(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Select((g, i) => (Group: g, Index: i)).Where(g => Gathers(g.Group)).ToArray();
        if (groups.Length == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        foreach (var (group, index) in groups)
        {
            string rank = $"=Fields!{RdlConverter.TopNRankField(group.Level)}.Value";
            // The converter gives a chart of this group its ranks.
            var charted = document.Descendants(ns + "Chart").Descendants(ns + "Grouping").Where(g => Sorts(g).FirstOrDefault()?.Value == rank).ToHashSet();
            foreach (var grouping in document.Descendants(ns + "Grouping").Where(g => (string?)g.Attribute("Name") == $"Group{index + 1}").Concat(charted).ToArray())
            {
                string old = PrintGroupNumbers.Key(grouping);
                foreach (var sort in Sorts(grouping))
                    sort.Value = sort.Value == rank ? Last(group, rank) : "=" + Key(group, sort.Value.TrimStart('='));
                var keys = grouping.Element(ns + "GroupExpressions")!;
                foreach (var key in keys.Elements(ns + "GroupExpression")) key.Value = "=" + Key(group, key.Value.TrimStart('='));
                keys.AddFirst(new XElement(ns + "GroupExpression", Past(group)));
                if (charted.Contains(grouping))
                    foreach (var label in grouping.Parent!.Elements(ns + "Label")) label.Value = "=" + Named(group, Text(label.Value.TrimStart('=')));
                else
                    // The number of a group in a text counts its keys.
                    foreach (var text in document.DescendantNodes().OfType<XText>().Where(t => t.Value.Contains("RunningValue(", StringComparison.Ordinal)))
                        text.Value = text.Value.Replace(old, PrintGroupNumbers.Key(grouping), StringComparison.Ordinal);
            }
            // The name of a group on a number or a date prints in the format of its box.
            // A text description already names the group, even if its key has a number format.
            if (PrintGroupNames.Description(group) != null || PrintGroupOrders.For(group) != null) continue;
            string name = PrintFieldNames.Convert(report, () => PrintGroupNames.Caption(null, group))!, placed = "=" + PrintFieldNames.Convert(report, () => PrintGroupOrders.Caption(group));
            foreach (var box in document.Descendants(ns + "Textbox").Where(b => b.Element(ns + "Value")?.Value == placed))
                if (box.Element(ns + "Style")?.Element(ns + "Format")?.Value is { Length: > 0 } format)
                    box.Element(ns + "Value")!.Value = "=" + Named(group, $"Format({name}, {(format[0] == '=' ? format[1..] : $"\"{format.Replace("\"", "\"\"")}\"")})");
        }
        if (report.SortFields.Count == 0 && MainTable(document)?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").LastOrDefault()?.Element(ns + "Sorting") is { } inner)
            inner.Add(Enumerable.Reverse(groups).Select(g => new XElement(ns + "SortBy", new XElement(ns + "SortExpression", $"=Fields!{RdlConverter.TopNRankField(g.Group.Level)}.Value"))));
        return document.ToString(SaveOptions.DisableFormatting);

        XElement[] Sorts(XElement grouping) => grouping.Parent!.Elements(ns + "Sorting").Elements(ns + "SortBy").Elements(ns + "SortExpression").ToArray();
    }

    /// <summary>A value as the name of a group.</summary>
    internal static string Text(string value) => $"IIf(IsNothing({value}), \"\", CStr({value}))";

    /// <summary>The report with a group of its own for each of those past N.</summary>
    internal static string Ungathered(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Select((g, i) => (Group: g, Index: i)).Where(g => Gathers(g.Group)).ToArray();
        if (groups.Length == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        foreach (var (group, index) in groups)
            foreach (var grouping in document.Descendants(ns + "Grouping").Where(g => (string?)g.Attribute("Name") == $"Group{index + 1}"))
            {
                string rank = $"=Fields!{RdlConverter.TopNRankField(group.Level)}.Value";
                string[] around = ("=" + Key(group, "\0")).Split('\0');
                grouping.Element(ns + "GroupExpressions")!.Elements(ns + "GroupExpression").First().Remove();
                foreach (var key in grouping.Element(ns + "GroupExpressions")!.Elements().Concat(grouping.Parent!.Elements(ns + "Sorting").Descendants(ns + "SortExpression")))
                    if (key.Value == Last(group, rank)) key.Value = rank;
                    else if (key.Value.StartsWith(around[0], StringComparison.Ordinal)) key.Value = "=" + key.Value[around[0].Length..^around[1].Length];
            }
        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Leaves the groups past N out of a report without detail columns too. The converter writes the filter only for a table
    /// with them. A total outside the groups still counts every record, as Crystal's does (SAP Knowledge Base 1212705).</summary>
    internal static string Rewrite(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Where(g => g.TopN is { DiscardOthers: true }).ToArray();
        // A specified order also filters Table1 without removing the rows from its dataset.
        // Its report totals need the same explicit scope as totals beside a Top N.
        if (groups.Length == 0 && !DiscardsByOrder(report)) return rdl;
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
        // A placed formula reads its summaries from the calculated fields below.
        // In its footer box the converter uses Sum or Join(Aggregate(...)) for
        // a variable accumulated by the details. Keep the specified-order filter
        // on that value, even when a summary sits beside it in the same row.
        var formulaBoxes = groups.Length == 0 ? report.Sections.Where(s => s.Type == SectionType.ReportFooter)
            .SelectMany(s => s.Objects.OfType<FieldObject>()).Where(o => o.SummaryFunction == null && o.FieldName.StartsWith('@') &&
                report.Fields.OfType<FormulaField>().Any(f => Names(f, o.FieldName) && PrintFormulaPlacements.UsesVariables(f)))
            .Select(o => PrintBandPlaces.PrintName(report, o.Name, o.Bounds)).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        foreach (var text in table.Elements(ns + "Header").Concat(table.Elements(ns + "Footer")).SelectMany(Expressions).ToArray())
        {
            if (text.Parent?.Name == ns + "Value" && text.Parent.Parent is { } box && box.Name == ns + "Textbox" &&
                (string?)box.Attribute("Name") is { } name && formulaBoxes.Contains(name)) continue;
            text.Value = OverAllRecords(text.Value, data.Value);
        }
        // A calculated field names the group of each total but that of the whole report. Beside the second dataset of a subreport,
        // the print engine would count only the records that the table prints.
        foreach (var value in document.Descendants(ns + "DataSet").Where(d => (string?)d.Attribute("Name") == data.Value).Descendants(ns + "Field").Elements(ns + "Value"))
            value.Value = OverAllRecords(value.Value, data.Value);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    internal static bool DiscardsByOrder(ReportDefinition report) =>
        !report.Groups.Any(g => g.TopN is { DiscardOthers: true }) && report.Groups.Any(g => PrintGroupOrders.For(g)?.Discard == true);

    private static XElement? MainTable(XDocument document) =>
        document.Descendants(document.Root!.Name.Namespace + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");

    /// <summary>The expressions of a row or a report, without those of a chart or cross-tab in it, which has its own groups.</summary>
    internal static IEnumerable<XText> Expressions(XElement row) => row.DescendantNodes().OfType<XText>().Where(t => t.Value.TrimStart().StartsWith('=') &&
        !t.Ancestors().TakeWhile(e => e != row).Any(e => e.Name.LocalName is "Matrix" or "Chart" or "List"));

    private static readonly HashSet<string> Summaries = new(StringComparer.OrdinalIgnoreCase)
        { "Sum", "Avg", "Count", "CountDistinct", "Max", "Min", "StDev", "StDevP", "Var", "VarP", "Aggregate" };

    /// <summary>Where each summary call in an expression starts and ends, where its second argument starts, and the scope that it names.</summary>
    internal static IEnumerable<(int Start, int End, int Second, string? Scope)> Calls(string expression, IReadOnlySet<string>? functions = null)
    {
        functions ??= Summaries;
        // The start of each open call and of its second and last arguments, and whether the call is a summary.
        var open = new Stack<(bool Summary, int Start, int Second, int Argument)>();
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
                    open.Push((functions.Contains(expression[name..i]), name, -1, -1));
                    break;
                case ',' when open.TryPop(out var call):
                    open.Push(call with { Second = call.Second < 0 ? i + 1 : call.Second, Argument = i + 1 });
                    break;
                case ')' when open.TryPop(out var call) && call.Summary:
                    yield return (call.Start, i + 1, call.Second, call.Argument < 0 ? null : expression[call.Argument..i].Trim().Trim('"'));
                    break;
            }
    }

    internal static string OverAllRecords(string expression, string data)
    {
        foreach (var (_, end, _, _) in Calls(expression).Where(c => c.Scope == null).Reverse()) expression = expression.Insert(end - 1, $", \"{data}\"");
        return expression;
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
