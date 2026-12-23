using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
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
/// The groups in specified order and the groups whose order is a formula. The converter sorts both on the
/// group's field. Here a formula is evaluated once and becomes an ordinary order. A specified order gives each
/// record the name and the rank of its group before the conversion, so that the group breaks on them.
/// </summary>
internal static partial class PrintGroupOrders
{
    /// <summary>A group in specified order after its records have their names. The group definition names the name column.</summary>
    /// <param name="Field">The report's own group field, by which formulas refer to the group.</param>
    /// <param name="Rank">The column with 1 for the first named group. All other records have the rank after the last.</param>
    /// <param name="Value">The column with the field's value for a record that keeps its own group, or null.</param>
    /// <param name="OwnName">The converted name of a group on the field itself, for a number or a date that keeps its own group.</param>
    internal sealed record Named(string Field, string Rank, string? Value, int Count, bool Discard, string? OwnName);

    private static readonly ConditionalWeakTable<GroupDefinition, Named> Specified = new();

    internal static Named? For(GroupDefinition group) => Specified.TryGetValue(group, out var named) ? named : null;

    internal static bool HasNamedGroups(ReportLayout layout) =>
        layout.Groups.Any(g => g.OrderDetails?.Conditions != null) || layout.Subreports.Any(s => HasNamedGroups(s.Layout));

    private static string Qualified(GroupDefinition group) => group.TableName.Length == 0 ? group.FieldName : group.TableName + "." + group.FieldName;

    /// <summary>Gives each group with an order formula the order that the formula returns. One that cannot decide
    /// the order for the whole report is named, and its group keeps the stored order.</summary>
    internal static IReadOnlyList<string> ApplyFormulas(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, PrintClock clock)
    {
        var warnings = new List<string>();
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
            for (int i = 0; i < definition.Groups.Count && i < scope.Layout.Groups.Count; i++)
            {
                if (definition.Groups[i] is not { TopN: null } group || scope.Layout.Groups[i].OrderDetails is not { Formula: { } text } details) continue;
                var (order, problem) = Evaluate(new(text, details.Syntax == "Basic"), report, definition, scope.Layout, data.Parameters, clock);
                var stored = group.SortOrder == GroupSortOrder.Specified ? GroupSortOrder.Ascending : group.SortOrder;
                if (problem != null)
                    warnings.Add($"Group {i + 1} ({{{Qualified(group)}}}) prints in its stored order, {(stored switch { GroupSortOrder.Descending => "descending",
                        GroupSortOrder.OriginalOrder => "original order", _ => "ascending" })}: its order formula {problem}");
                definition.Groups[i] = Copy(group, group.TableName, group.FieldName, order ?? stored);
            }
        return warnings;
    }

    private static (GroupSortOrder? Order, string? Problem) Evaluate(ReportFormula formula, ReportDefinition report, ReportDefinition definition,
        ReportLayout layout, IReadOnlyDictionary<string, object?> parameters, PrintClock clock)
    {
        var checks = PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).ToArray();
        if (checks.FirstOrDefault(c => c.Error != null) is { Error: { } invalid }) return (null, $"is not valid: {invalid.TrimEnd('.')}.");
        if (checks.SelectMany(c => c.References).FirstOrDefault(r => r.Summary != null || r.After || !(r.Name.StartsWith('?') ||
                r.Name.StartsWith('@') && layout.Formulas.ContainsKey(r.Name[1..]))) is { } field)
            return (null, $"reads {{{field.Name}}}, which can differ from record to record.");
        if (checks.Any(c => FormulaDependencies.UsesRecord(c) || FormulaDependencies.UsesPage(c)) || checks.SelectMany(c => c.Variables).Any(v => v.Scope == 0))
            return (null, "reads a value that is not known before the report prints.");
        var linked = PrintData.Descendants(report).Where(s => s.Report == definition).SelectMany(s => s.Links.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (checks.SelectMany(c => c.References).FirstOrDefault(r => r.Name.StartsWith('?') && linked.Contains(r.Name[1..])) is { } link)
            return (null, $"reads {{{link.Name}}}, which the main report sets for each record.");

        var raw = JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key.TrimStart('?'), p => p.Value));
        var answer = FormulaEngine.EvaluateRows([layout.Inputs?.Bind(raw) ?? raw], layout.Formulas, [new("order", formula)], clock, false,
            parameters: layout.Parameters.Select(p => p.Name).ToArray(), functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0]["order"];
        const string choices = "It must return crAscendingOrder, crDescendingOrder or crOriginalOrder.";
        if (answer.Error is { } error) return (null, $"cannot be evaluated: {error.TrimEnd('.')}.");
        return answer.Value.ValueKind switch
        {
            JsonValueKind.Number => answer.Value.GetDouble() switch
            {
                0 => (GroupSortOrder.Ascending, null), 1 => (GroupSortOrder.Descending, null), 2 => (GroupSortOrder.OriginalOrder, null),
                var other => (null, $"returns {other.ToString(CultureInfo.InvariantCulture)}. {choices}")
            },
            JsonValueKind.Null or JsonValueKind.Undefined => (null, $"returns no value. {choices}"),
            JsonValueKind.String => (null, $"returns the text \"{answer.Value.GetString()}\". {choices}"),
            _ => (null, $"does not return a number. {choices}")
        };
    }

    private static GroupDefinition Copy(GroupDefinition group, string table, string field, GroupSortOrder order) => new()
    {
        Level = group.Level, TableName = table, FieldName = field, SortOrder = order, Condition = order == GroupSortOrder.Specified ? GroupCondition.EachValue : group.Condition,
        RepeatGroupHeader = group.RepeatGroupHeader, KeepTogether = group.KeepTogether, TopN = group.TopN
    };

    internal sealed record Pending(ReportDefinition Report, ReportLayout Layout, int Index, GroupDefinition Original, string Name, string Rank, string? Value, int Count, bool Discard, bool Separate);

    /// <summary>Adds the formulas that find each record's named group. The record formulas compute them with the others.</summary>
    internal static List<Pending> Begin(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, Dictionary<ReportDefinition, HashSet<string>> scripts)
    {
        var pending = new List<Pending>();
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            // A group without records does not print, so it needs no name.
            if (!scope.Tables.Any(t => t.Rows.Count > 0)) continue;
            for (int i = 0; i < definition.Groups.Count && i < scope.Layout.Groups.Count; i++)
            {
                if (definition.Groups[i] is not { TopN: null, SortOrder: GroupSortOrder.Specified } group ||
                    scope.Layout.Groups[i].OrderDetails is not { Conditions: { } conditions, Named: { } named } details) continue;
                string field = "{" + Qualified(group) + "}";
                int type = group.FieldName.StartsWith('@') ? Array.IndexOf(Kinds, definition.Fields.OfType<FormulaField>()
                        .FirstOrDefault(f => f.Name.TrimStart('@').Equals(group.FieldName[1..], StringComparison.OrdinalIgnoreCase))?.ResultType)
                    : scope.Layout.Inputs?.Nulls?.Fields.GetValueOrDefault(Qualified(group).ToLowerInvariant()) ?? 7;
                bool text = type is 7 or < 1, separate = details.Others == "Separate";
                // The first condition that is true takes the record. A null has no value to compare and goes with the others.
                string Choose(Func<int, string> take, string others) => $"If IsNull({field}) Then {others}\n" +
                    string.Concat(conditions.Select((c, n) => $"Else If ({c}\n) Then {take(n)}\n")) + $"Else {others}";
                string others = separate ? text ? field : $"ToText({field})" : Quote(details.OthersName ?? "");
                string name = Add("Name", "String", Choose(n => Quote(named[n].Name), others));
                string rank = Add("Rank", "Int32", Choose(n => (n + 1).ToString(CultureInfo.InvariantCulture), (conditions.Count + 1).ToString(CultureInfo.InvariantCulture)));
                string? value = separate && !text ? Add("Value", Kinds[type], $"If {{@{rank}}} > {conditions.Count} Then {field}") : null;
                pending.Add(new(definition, scope.Layout, i, group, name, rank, value, conditions.Count, details.Others == "Discard", separate));
                definition.Groups[i] = Copy(group, "", "@" + name, GroupSortOrder.Specified);

                string Add(string part, string result, string formula)
                {
                    string helper = $"RptStudioGroup{i + 1}{part}";
                    while (definition.Fields.Any(f => f.Name.TrimStart('@').Equals(helper, StringComparison.OrdinalIgnoreCase))) helper += "_";
                    definition.Fields.Add(new FormulaField { Name = helper, FormulaText = formula, ResultType = result });
                    if (!scripts.TryGetValue(definition, out var names)) scripts.Add(definition, names = new(StringComparer.OrdinalIgnoreCase));
                    names.Add(helper);
                    return helper;
                }
            }
        }
        return pending;
    }

    // The model's names of the engine's result kinds.
    private static readonly string[] Kinds = ["", "Float64", "Currency", "Boolean", "DateTime", "DateTime", "DateTime", "String"];

    private static string Quote(string text) => "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>Lets each group break on the computed columns.</summary>
    internal static IReadOnlyList<string> Finish(List<Pending> pending)
    {
        var warnings = new List<string>();
        foreach (var item in pending)
        {
            string? Column(string name) => item.Report.Fields.OfType<FormulaField>().First(f => f.Name == name).FormulaText is ['{', .. var column, '}'] &&
                column.IndexOfAny(['{', '}']) < 0 ? column : null;
            if (Column(item.Name) is not { } name || Column(item.Rank) is not { } rank || item.Value != null && Column(item.Value) == null)
            {
                item.Report.Groups[item.Index] = Copy(item.Original, item.Original.TableName, item.Original.FieldName, GroupSortOrder.Ascending);
                warnings.Add($"Group {item.Index + 1} ({{{Qualified(item.Original)}}}) prints in ascending order: RptStudio cannot evaluate the conditions of its named groups.");
                continue;
            }
            var group = Copy(item.Original, "", name, GroupSortOrder.Ascending);
            // A text that no group takes is its own name, so the name also separates and sorts those groups.
            string? value = item.Value != null ? Column(item.Value) : item.Separate ? name : null;
            Specified.Add(group, new(Qualified(item.Original), rank, value, item.Count, item.Discard,
                item.Value == null ? null : PrintGroupNames.Caption(null, Copy(item.Original, item.Original.TableName, item.Original.FieldName, GroupSortOrder.Specified))));
            item.Report.Groups[item.Index] = group;
            // A chart on this group has one point for each of its instances.
            foreach (var section in item.Layout.Sections.Where(s => (uint)s.FileIndex < item.Report.Sections.Count))
                foreach (var site in section.Objects.Where(o => o.Chart?.ReportGroupIndex == item.Index))
                    foreach (var chart in item.Report.Sections[section.FileIndex].Objects.OfType<ChartObject>()
                        .Where(c => c.Name == site.Name && c.Bounds == site.Bounds && c.CategoryFields.Count > 0)) chart.CategoryFields[0] = name;
        }
        return warnings;
    }

    // A formula names a group by its field: Sum({amount}, {region}) or GroupName({region}).
    [GeneratedRegex(@"//[^\r\n]*|""(?:""""|[^""])*""|'(?:''|[^'\r\n])*'|(?<call>\b(?:sum|count|distinctcount|average|avg|minimum|min|maximum|max|median|mode|stddev|variance|popstddev|popvariance|nthlargest|nthsmallest|nthmostfrequent|pthpercentile|percentofsum|percentofcount|percentofaverage|percentofmaximum|percentofminimum|percentofdistinctcount|weightedaverage|correlation|covariance|groupname)\s*\([^(){}]*(?:\{[^{}]*\}\s*,\s*(?:\{[^{}]*\}\s*,\s*)?)?)\{(?<group>[^{}]+)\}(?=\s*[,)])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GroupArgument();

    /// <summary>Lets the formulas that name a group by its field find it by the column it now breaks on.</summary>
    internal static void BindFormulas(ReportDefinition report)
    {
        foreach (var definition in PrintData.Descendants(report).Select(s => s.Report).OfType<ReportDefinition>().Prepend(report).Distinct().ToArray())
        {
            var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in definition.Groups)
                if (For(group) is { } named) columns.TryAdd(named.Field, group.FieldName);
            if (columns.Count == 0) continue;
            string? Bind(string? text) => text == null ? null : GroupArgument().Replace(text, match =>
                match.Groups["group"] is { Success: true } group && match.Groups["call"].Value is var call &&
                (call.Contains(',') || call.StartsWith("groupname", StringComparison.OrdinalIgnoreCase)) && columns.TryGetValue(group.Value.Trim(), out var column)
                    ? call + "{" + column + "}" : match.Value);
            foreach (var formula in definition.Fields.OfType<FormulaField>()) formula.FormulaText = Bind(formula.FormulaText)!;
            foreach (var section in definition.Sections)
            {
                if (section.SuppressFormula != null) SetSuppress(section, Bind(section.SuppressFormula));
                if (section.BackColorFormula != null) SetBackColor(section, Bind(section.BackColorFormula));
                if (section.NewPageBeforeFormula != null) SetNewPageBefore(section, Bind(section.NewPageBeforeFormula));
                if (section.NewPageAfterFormula != null) SetNewPageAfter(section, Bind(section.NewPageAfterFormula));
                foreach (var site in section.Objects) site.SuppressFormula = Bind(site.SuppressFormula);
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_SuppressFormula")]
    private static extern void SetSuppress(Section section, string? formula);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BackColorFormula")]
    private static extern void SetBackColor(Section section, string? formula);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NewPageBeforeFormula")]
    private static extern void SetNewPageBefore(Section section, string? formula);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_NewPageAfterFormula")]
    private static extern void SetNewPageAfter(Section section, string? formula);

    /// <summary>Breaks and sorts the converted groups on their ranks instead of their names.</summary>
    internal static string Rewrite(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Select((g, i) => (Group: g, Index: i, Named: For(g))).Where(g => g.Named != null).ToArray();
        if (groups.Length == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        foreach (var (group, index, named) in groups)
        {
            string name = $"Fields!{group.FieldName}.Value", rank = $"Fields!{named!.Rank}.Value";
            string[] keys = named.Value == null ? [rank] : [rank, $"Fields!{named.Value}.Value"];
            foreach (var grouping in document.Descendants(ns + "Grouping").Where(g => (string?)g.Attribute("Name") == $"Group{index + 1}").ToArray())
            {
                grouping.Element(ns + "GroupExpressions")!.ReplaceNodes(keys.Select(k => new XElement(ns + "GroupExpression", "=" + k)));
                grouping.Parent!.Element(ns + "Sorting")?.ReplaceNodes(keys.Select(k => new XElement(ns + "SortBy", new XElement(ns + "SortExpression", "=" + k))));
            }
            var charts = document.Descendants(ns + "Chart").Where(c => c.Descendants(ns + "GroupExpression").Any(e => e.Value == "=" + name)).ToArray();
            foreach (var grouping in charts.SelectMany(c => c.Descendants(ns + "Grouping")).Where(g => g.Descendants(ns + "GroupExpression").Any(e => e.Value == "=" + name)))
            {
                grouping.ElementsAfterSelf(ns + "Sorting").Remove();
                grouping.AddAfterSelf(new XElement(ns + "Sorting", keys.Select(k => new XElement(ns + "SortBy", new XElement(ns + "SortExpression", "=" + k)))));
            }
            // The rows stay in the dataset, as those past a top N do.
            var regions = document.Descendants(ns + "Table").Where(t => (string?)t.Attribute("Name") == "Table1").Concat(charts);
            foreach (var region in named.Discard ? regions.ToArray() : [])
            {
                var filters = region.Element(ns + "Filters");
                if (filters == null) region.Element(ns + "DataSetName")!.AddAfterSelf(filters = new XElement(ns + "Filters"));
                filters.Add(new XElement(ns + "Filter", new XElement(ns + "FilterExpression", "=" + rank), new XElement(ns + "Operator", "LessThanOrEqual"),
                    new XElement(ns + "FilterValues", new XElement(ns + "FilterValue", "=" + named.Count.ToString(CultureInfo.InvariantCulture)))));
            }
            if (named.OwnName is not { } own) continue;
            // A number or a date that keeps its own group prints in the format of the placed group name, like an ordinary group.
            foreach (var box in document.Descendants(ns + "Textbox").Where(b => b.Element(ns + "Value")?.Value == "=" + name))
            {
                string? format = box.Element(ns + "Style")?.Element(ns + "Format")?.Value;
                string text = string.IsNullOrEmpty(format) ? $"CStr({own})" : $"Format({own}, {(format[0] == '=' ? format[1..] : Quote(format))})";
                box.Element(ns + "Value")!.Value =
                    $"=IIf({rank} > {named.Count.ToString(CultureInfo.InvariantCulture)}, IIf(IsNothing({own}), \"\", {text}), {name})";
            }
        }
        return document.ToString(SaveOptions.DisableFormatting);
    }
}
