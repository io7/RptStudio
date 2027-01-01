using System.Data;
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
    /// <param name="Condition">The interval of a date or time group.</param>
    /// <param name="Own">An ordinary group on <paramref name="Value"/>, for a number or a date that keeps its own group.</param>
    internal sealed record Named(string Field, string Rank, string? Value, int Count, bool Discard, GroupCondition Condition, GroupDefinition? Own);

    private static readonly ConditionalWeakTable<GroupDefinition, Named> Specified = new();

    internal static Named? For(GroupDefinition group) => Specified.TryGetValue(group, out var named) ? named : null;

    internal static bool HasNamedGroups(ReportLayout layout) =>
        layout.Groups.Any(g => g.OrderDetails?.Conditions != null) || layout.Subreports.Any(s => HasNamedGroups(s.Layout));

    internal static string Qualified(GroupDefinition group) => group.TableName.Length == 0 ? group.FieldName : group.TableName + "." + group.FieldName;

    /// <summary>Gives each group with an order formula the order that the formula returns. One that cannot decide
    /// the order for the whole report is named, and its group keeps the stored order.</summary>
    internal static IReadOnlyList<string> ApplyFormulas(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, PrintClock clock)
    {
        var warnings = new List<string>();
        Dictionary<ReportDefinition, List<Placement>>? placements = null;
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
            for (int i = 0; i < definition.Groups.Count && i < scope.Layout.Groups.Count; i++)
            {
                var group = definition.Groups[i];
                if (PrintTopN.Chooses(group) || scope.Layout.Groups[i].OrderDetails is not { Formula: { } text } details) continue;
                placements ??= Placements(report, data.Parameters);
                var (order, problem) = Evaluate(new(text, details.Syntax == "Basic"), definition, placements[definition], scope.Layout, clock);
                var stored = group.SortOrder == GroupSortOrder.Specified ? GroupSortOrder.Ascending : group.SortOrder;
                // The sort by a summary decides the order.
                if (group.TopN != null && problem != null) continue;
                if (problem != null)
                    warnings.Add($"Group {i + 1} ({{{Qualified(group)}}}) prints in its stored order, {(stored switch { GroupSortOrder.Descending => "descending",
                        GroupSortOrder.OriginalOrder => "original order", _ => "ascending" })}: its order formula {problem}");
                var ordered = definition.Groups[i] = Copy(group, group.TableName, group.FieldName, order ?? stored);
                ordered.TopN = null;
                // The converter keeps the order of the records when every group is on each value, and of one table.
                bool kept = order != GroupSortOrder.OriginalOrder || RdlConverter.GroupsByRun(definition, ordered) &&
                    definition.Groups.All(g => g.Condition == GroupCondition.EachValue && !PrintTopN.Chooses(g));
                ordered.TopN = group.TopN;
                if (kept) continue;
                definition.Groups[i] = Copy(group, group.TableName, group.FieldName, GroupSortOrder.Ascending);
                warnings.Add($"Group {i + 1} ({{{Qualified(group)}}}) prints in {Fallback(group)}: its order formula returns crOriginalOrder, which RptStudio cannot print for this group.");
            }
        return warnings;
    }

    // How a group prints that cannot keep the order of the records.
    private static string Fallback(GroupDefinition group) => group.TopN == null || PrintTopN.Chooses(group) ? "ascending order" : "the order of its summary";

    // The parameter values of one placement of a report, and the parameters whose value changes from record to record.
    internal sealed record Placement(Dictionary<string, object?> Values, HashSet<string> Linked);

    internal static Dictionary<ReportDefinition, List<Placement>> Placements(ReportDefinition report, IReadOnlyDictionary<string, object?> answers)
    {
        var all = new Dictionary<ReportDefinition, List<Placement>>();
        Place(report, new(new(answers, StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase)), all);
        return all;
    }

    // A subreport takes a value of its own, and otherwise that of the same parameter in the report that holds it.
    private static void Place(ReportDefinition report, Placement placement, Dictionary<ReportDefinition, List<Placement>> all)
    {
        if (!all.TryGetValue(report, out var known)) all.Add(report, known = []);
        known.Add(placement);
        // A subreport takes over only the parameters of the report that holds it.
        var declared = report.Fields.OfType<ParameterField>().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inherited = placement.Values.Where(v => declared.Contains(v.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (sub.Report == null) continue;
            var child = new Placement(new(inherited, StringComparer.OrdinalIgnoreCase), new(placement.Linked.Where(declared.Contains), StringComparer.OrdinalIgnoreCase));
            foreach (var (link, source) in sub.Links)
            {
                string name = link.TrimStart('?');
                // A link to a parameter gives the subreport one value for the whole print.
                if (!source.StartsWith('?') || placement.Linked.Contains(source[1..])) child.Linked.Add(name);
                else Set(name, placement.Values.GetValueOrDefault(source[1..]));
            }
            foreach (var (name, value) in sub.ParameterValueOverrides) Set(name, value);
            Place(sub.Report, child, all);

            void Set(string name, object? value)
            {
                child.Values[name] = value;
                child.Linked.Remove(name);
            }
        }
    }

    private static (GroupSortOrder? Order, string? Problem) Evaluate(ReportFormula formula, ReportDefinition definition, List<Placement> placements, ReportLayout layout, PrintClock clock)
    {
        var checks = PrintGroupSelection.Dependencies(formula, layout.Formulas, layout.Functions).ToArray();
        if (checks.FirstOrDefault(c => c.Error != null) is { Error: { } invalid }) return (null, $"is not valid: {invalid.TrimEnd('.')}.");
        if (checks.SelectMany(c => c.References).FirstOrDefault(r => r.Summary != null || r.After || !(r.Name.StartsWith('?') ||
                r.Name.StartsWith('@') && layout.Formulas.ContainsKey(r.Name[1..]))) is { } field)
            return (null, $"reads {{{field.Name}}}, which can differ from record to record.");
        if (checks.Any(c => FormulaDependencies.UsesRecord(c) || FormulaDependencies.UsesPage(c)) || checks.SelectMany(c => c.Variables).Any(v => v.Scope == 0))
            return (null, "reads a value that is not known before the report prints.");
        var used = checks.SelectMany(c => c.References).Where(r => r.Name.StartsWith('?')).Select(r => r.Name[1..]).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (used.FirstOrDefault(name => placements.Any(p => p.Linked.Contains(name))) is { } link)
            return (null, $"reads {{?{link}}}, which the main report sets for each record.");

        // The print converts a single number, text or Boolean to the type of its parameter. Dates and times are bound as they
        // come, and a range and a list have their types already.
        object? Supplied(string name, object? value)
        {
            var field = definition.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (field == null || value is not IConvertible) return value;
            var typed = ParameterCoercion.Coerce(new ReportDefinition { Fields = [field] }, new Dictionary<string, object?> { [field.Name] = value }).Values?[RdlConverter.ParameterRdlName(field)];
            return typed is null or DateTime ? value : typed;
        }
        string[] supplied = placements.Select(p => JsonSerializer.Serialize(used.Where(p.Values.ContainsKey).ToDictionary(name => "?" + name, name => Supplied(name, p.Values[name])))).Distinct().ToArray();
        // One order holds for every placement of a subreport.
        if (supplied.Length > 1) return (null, "reads a parameter that has different values where the subreport is placed.");
        JsonElement raw;
        try
        {
            raw = JsonSerializer.Deserialize<JsonElement>(supplied[0]);
            raw = layout.Inputs?.Bind(raw) ?? raw;
        }
        catch (ArgumentException e)
        {
            return (null, $"cannot be evaluated: {e.Message.TrimEnd('.')}.");
        }
        var answer = FormulaEngine.EvaluateRows([raw], layout.Formulas, [new("order", formula)], clock, false,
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

    internal static GroupDefinition Copy(GroupDefinition group, string table, string field, GroupSortOrder order, GroupCondition? condition = null) => PrintGroupNames.Replacing(group, new()
    {
        Level = group.Level, TableName = table, FieldName = field, SortOrder = order, Condition = condition ?? group.Condition,
        RepeatGroupHeader = group.RepeatGroupHeader, KeepTogether = group.KeepTogether, TopN = group.TopN
    });

    internal sealed record Pending(ReportDefinition Report, ReportLayout Layout, IReadOnlyCollection<DataTable> Tables, int Index, GroupDefinition Original, string Name, string Rank, string? Value, int Count, bool Discard, bool Separate, string? Problem = null);

    /// <summary>Adds the formulas that find each record's named group. The record formulas compute them with the others.</summary>
    internal static List<Pending> Begin(ReportDefinition report, ReportLayout layout, RuntimeOverrides data, Dictionary<ReportDefinition, PrintScripts.RecordFormulaNames> scripts,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading = null)
    {
        var pending = new List<Pending>();
        foreach (var (definition, scope) in PrintData.Scopes(report, layout, data))
        {
            // A group without records does not print, so it needs no name.
            if (!scope.Tables.Any(t => t.Rows.Count > 0)) continue;
            for (int i = 0; i < definition.Groups.Count && i < scope.Layout.Groups.Count; i++)
            {
                // The layout knows a specified order. The parsed model can take a group's own name for the formula of the order.
                if (scope.Layout.Groups[i].OrderDetails is not { Conditions: { } conditions, Named: { } named } details) continue;
                var group = definition.Groups[i];
                string field = "{" + Qualified(group) + "}";
                int type = group.FieldName.StartsWith('@') ? Array.IndexOf(Kinds, definition.Fields.OfType<FormulaField>()
                        .FirstOrDefault(f => f.Name.TrimStart('@').Equals(group.FieldName[1..], StringComparison.OrdinalIgnoreCase))?.ResultType)
                    : scope.Layout.Inputs?.Nulls?.Fields.GetValueOrDefault(Qualified(group).ToLowerInvariant()) ?? 7;
                bool text = type is 7 or < 1, separate = details.Others == "Separate";
                // The first condition that is true takes the record. A null has no value to compare and goes with the others.
                string Choose(Func<int, string> take, string others) => $"If IsNull({field}) Then {others}\n" +
                    string.Concat(conditions.Select((c, n) => $"Else If ({c}\n) Then {take(n)}\n")) + $"Else {others}";
                string others = separate ? text ? field : $"ToText({field})" : Quote(details.OthersName ?? "");
                string names = Choose(n => Quote(named[n].Name), others);
                // A subreport gets its parameter values, and the formulas that read while it gets its records, when it prints.
                var whileReading = reading?.GetValueOrDefault(scope.Layout)?.Columns.Values;
                if (ReadTimeFormulas.ReadsPerChildInvocation(report, definition) && PrintGroupSelection.Dependencies(new(names), scope.Layout.Formulas, scope.Layout.Functions)
                    .SelectMany(c => c.References).Any(r => r.Name.StartsWith('?') || whileReading?.Contains(r.Name, StringComparer.OrdinalIgnoreCase) == true))
                {
                    pending.Add(new(definition, scope.Layout, scope.Tables, i, group, "", "", null, 0, false, false,
                        "its named groups need a value that the main report gives the subreport."));
                    definition.Groups[i] = Copy(group, group.TableName, group.FieldName, GroupSortOrder.Ascending);
                    continue;
                }
                string name = Add("Name", "String", names);
                string rank = Add("Rank", "Int32", Choose(n => (n + 1).ToString(CultureInfo.InvariantCulture), (conditions.Count + 1).ToString(CultureInfo.InvariantCulture)));
                string? value = separate && !text ? Add("Value", Kinds[type], $"If {{@{rank}}} > {conditions.Count} Then {field}") : null;
                pending.Add(new(definition, scope.Layout, scope.Tables, i, group, name, rank, value, conditions.Count, details.Others == "Discard", separate));
                // The group's formula can also be placed. It is computed for each record, as for an ordinary group.
                if (!definition.ConvertDatabaseNulls && definition.Fields.OfType<FormulaField>().FirstOrDefault(f => "@" + f.Name == group.FieldName) is { } source &&
                    scope.Layout.Formulas.GetValueOrDefault(source.Name) is { Basic: false } && CrystalExpressions.IsNumericRecordGroup(source)) scripts[definition].Add(source.Name);
                definition.Groups[i] = Copy(group, "", "@" + name, GroupSortOrder.Specified, GroupCondition.EachValue);

                string Add(string part, string result, string formula)
                {
                    string helper = $"RptStudioGroup{i + 1}{part}";
                    while (definition.Fields.Any(f => f.Name.TrimStart('@').Equals(helper, StringComparison.OrdinalIgnoreCase))) helper += "_";
                    definition.Fields.Add(new FormulaField { Name = helper, FormulaText = formula, ResultType = result });
                    if (!scripts.TryGetValue(definition, out var computed)) scripts.Add(definition, computed = []);
                    computed.Add(helper);
                    return helper;
                }
            }
            // The converter numbers the groups in the order of the records only where every group breaks on its value, and a sort by a
            // summary needs each value together.
            if (!pending.Any(p => p.Report == definition && p.Problem == null) &&
                (definition.Groups.All(g => g.TopN == null) || definition.Groups.Any(PrintTopN.Chooses) || !pending.Any(p => p.Report == definition))) continue;
            for (int i = 0; i < definition.Groups.Count; i++)
                if (definition.Groups[i] is { SortOrder: GroupSortOrder.OriginalOrder } group)
                    pending.Add(new(definition, scope.Layout, scope.Tables, i, group, "", "", null, 0, false, false,
                        "RptStudio cannot print the original order in a report with named groups."));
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
            string? problem = item.Problem;
            string? Column(string name) => item.Report.Fields.OfType<FormulaField>().First(f => f.Name == name).FormulaText is ['{', .. var column, '}'] &&
                column.IndexOfAny(['{', '}']) < 0 ? column : null;
            if (problem != null || Column(item.Name) is not { } name || Column(item.Rank) is not { } rank || item.Value != null && Column(item.Value) == null)
            {
                item.Report.Groups[item.Index] = Copy(item.Original, item.Original.TableName, item.Original.FieldName, GroupSortOrder.Ascending);
                warnings.Add($"Group {item.Index + 1} ({{{Qualified(item.Original)}}}) prints in {Fallback(item.Original)}: {problem ?? "RptStudio cannot evaluate the conditions of its named groups."}");
                continue;
            }
            var group = Copy(item.Original, "", name, GroupSortOrder.Ascending, GroupCondition.EachValue);
            // A text that no group takes is its own name, so the name also separates and sorts those groups.
            string? value = item.Value != null ? Column(item.Value) : item.Separate ? name : null;
            // The value prints as the field itself does. The formula engine gives a whole number a decimal.
            string? field = Qualified(item.Original);
            // A formula can have the name of a column. Only the column that holds its own values is its source.
            if (item.Value != null && field.StartsWith('@'))
                field = Column(item.Report.Fields.OfType<FormulaField>().First(f => ("@" + f.Name.TrimStart('@')).Equals(field, StringComparison.OrdinalIgnoreCase)).Name) is { } computed &&
                    !computed.StartsWith('@') ? computed : null;
            foreach (var table in item.Value == null ? [] : item.Tables)
            {
                if (table.Columns[value!] is not { } own) continue;
                var source = field == null ? null : PrintData.FindColumn(table, field);
                if (source?.DataType != own.DataType) source = null;
                foreach (DataRow row in table.Rows)
                    if (row.IsNull(own)) continue;
                    // The formula has no Else, so it gives 0 for a record of a named group.
                    else if (Convert.ToInt32(row[rank], CultureInfo.InvariantCulture) <= item.Count) row[own] = DBNull.Value;
                    else if (source != null && !row.IsNull(source)) row[own] = row[source];
                    else if (row[own] is decimal number) row[own] = number / 1.0000000000000000000000000000m;
            }
            Specified.Add(group, new(Qualified(item.Original), rank, value, item.Count, item.Discard, item.Original.Condition,
                item.Value == null ? null : Copy(item.Original, "", value!, GroupSortOrder.Ascending)));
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
    [GeneratedRegex(@"//[^\r\n]*|""(?:""""|[^""])*""|'(?:''|[^'\r\n])*'|\{[^{}]*\}|\b(?<name>[a-z]+)\s*\((?<arguments>(?:[^(){}""']|\{[^{}]*\}|""(?:""""|[^""])*""|'(?:''|[^'])*')*)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Call();
    [GeneratedRegex(@"(?<=^|,)(?<before>\s*\{)(?<field>[^{}]*)(?=\}\s*(?:,\s*(?:""(?<period>[^""]*)""|'(?<period>[^']*)')\s*)?(?:,|$))")]
    private static partial Regex FieldArgument();

    // The first argument that names a group. Two fields or a number and a field come before it in some summaries.
    private static int? FirstGroupArgument(string function) => function.ToLowerInvariant() switch
    {
        "groupname" => 0,
        "sum" or "count" or "distinctcount" or "average" or "avg" or "minimum" or "min" or "maximum" or "max" or "median" or "mode" or "stddev" or "variance" or
            "popstddev" or "popvariance" or "percentofsum" or "percentofcount" or "percentofaverage" or "percentofmaximum" or "percentofminimum" or "percentofdistinctcount" => 1,
        "nthlargest" or "nthsmallest" or "nthmostfrequent" or "pthpercentile" or "weightedaverage" or "correlation" or "covariance" => 2,
        _ => null
    };

    private static string Bind(string text, List<(string Field, GroupCondition Condition, string Column)> groups) => Call().Replace(text, call =>
    {
        if (FirstGroupArgument(call.Groups["name"].Value) is not int first) return call.Value;
        var arguments = call.Groups["arguments"];
        string bound = FieldArgument().Replace(arguments.Value, match =>
            // The commas of a field name are inside its braces, and those of a text inside its quotes.
            Position(arguments.Value[..match.Index]) >= first && groups.FirstOrDefault(g => g.Field.Equals(match.Groups["field"].Value.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    (!match.Groups["period"].Success || PrintGroupNames.IsPeriod(g.Condition, match.Groups["period"].Value))).Column is { } column
                ? match.Groups["before"].Value + column : match.Value);
        return call.Value[..(arguments.Index - call.Index)] + bound + ")";
    });

    /// <summary>The group fields that the totals in a formula name.</summary>
    internal static IEnumerable<string> TotalledGroups(ReportFormula formula)
    {
        string text = formula.Text.ReplaceLineEndings("\n");
        if (formula.Basic) text = ContinuedLine().Replace(text, " ");
        text = FieldInParentheses().Replace(FormulaEvaluationTime.WithoutLiterals(formula with { Text = text }), "$1");
        return Call().Matches(text).Where(call => FirstGroupArgument(call.Groups["name"].Value) > 0).SelectMany(call => FieldArgument().Matches(call.Groups["arguments"].Value)
            .Where(m => Position(call.Groups["arguments"].Value[..m.Index]) >= FirstGroupArgument(call.Groups["name"].Value)).Select(m => m.Groups["field"].Value.Trim()));
    }

    // Basic continues a line that ends in a space and an underscore.
    [GeneratedRegex(@"[ \t]_[ \t]*\n")]
    private static partial Regex ContinuedLine();

    // One pair or more.
    [GeneratedRegex(@"(?<=[(,]\s*)(?:(?<open>\()\s*)+(\{[^{}]*\})(?:\s*(?<-open>\)))+(?(open)(?!))")]
    private static partial Regex FieldInParentheses();

    private static int Position(string before) => Quoted().Replace(before, "").Count(c => c == ',');
    [GeneratedRegex(@"\{[^{}]*\}|""(?:""""|[^""])*""|'(?:''|[^'])*'")]
    private static partial Regex Quoted();

    private static List<(string Field, GroupCondition Condition, string Column)> Bindings(ReportDefinition report) =>
        report.Groups.Select(g => (Group: g, Named: For(g))).Where(g => g.Named != null).Select(g => (g.Named!.Field, g.Named.Condition, g.Group.FieldName)).ToList();

    /// <summary>The text of one formula that BindFormulas has not seen, with the columns that the groups now break on.</summary>
    internal static string Bind(ReportDefinition report, string text) => Bindings(report) is { Count: > 0 } groups ? Bind(text, groups) : text;

    /// <summary>Lets the formulas that name a group by its field find it by the column it now breaks on.</summary>
    internal static void BindFormulas(ReportDefinition report)
    {
        foreach (var definition in PrintData.Descendants(report).Select(s => s.Report).OfType<ReportDefinition>().Prepend(report).Distinct().ToArray())
        {
            var groups = Bindings(definition);
            if (groups.Count == 0) continue;
            string? Bound(string? text) => text == null ? null : Bind(text, groups);
            foreach (var formula in definition.Fields.OfType<FormulaField>()) formula.FormulaText = Bind(formula.FormulaText, groups);
            foreach (var section in definition.Sections)
            {
                if (section.SuppressFormula != null) SetSuppress(section, Bound(section.SuppressFormula));
                if (section.BackColorFormula != null) SetBackColor(section, Bound(section.BackColorFormula));
                if (section.NewPageBeforeFormula != null) SetNewPageBefore(section, Bound(section.NewPageBeforeFormula));
                if (section.NewPageAfterFormula != null) SetNewPageAfter(section, Bound(section.NewPageAfterFormula));
                foreach (var site in section.Objects) site.SuppressFormula = Bound(site.SuppressFormula);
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

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "IntervalStart")]
    private static extern string IntervalStart(RdlConverter? _, string field, GroupCondition condition);

    /// <summary>The name of a group in a text or a chart. A number or a date that keeps its own group is named as in an ordinary group.</summary>
    internal static string Caption(GroupDefinition group)
    {
        if (PrintGroupNames.Description(group) is { } description) return PrintTopN.Named(group, description);
        string name = PrintGroupNames.Caption(null, group);
        if (For(group) is not { Own: { } own } named)
            // The name of an interval is a text already.
            return PrintTopN.Named(group, PrintTopN.Gathers(group) && group.Condition == GroupCondition.EachValue ? PrintTopN.Text(name) : name);
        return PrintTopN.Named(group, $"IIf(Fields!{named.Rank}.Value > {named.Count.ToString(CultureInfo.InvariantCulture)}, IIf(IsNothing(Fields!{named.Value}.Value), \"\", CStr({PrintGroupNames.Caption(null, own)})), {name})");
    }

    /// <summary>Breaks and sorts the converted groups on their ranks instead of their names.</summary>
    internal static string Rewrite(ReportDefinition report, string rdl)
    {
        var groups = report.Groups.Select((g, i) => (Group: g, Index: i, Named: For(g))).Where(g => g.Named != null).ToArray();
        if (groups.Length == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var texts = report.Sections.SelectMany(s => s.Objects).OfType<TextObject>().Select(o => PrintBandPlaces.PrintName(report, o.Name, o.Bounds)).ToHashSet(StringComparer.Ordinal);
        foreach (var (group, index, named) in groups)
        {
            string name = $"Fields!{group.FieldName}.Value", rank = $"Fields!{named!.Rank}.Value", value = $"Fields!{named.Value}.Value";
            string[] keys = named.Value == null ? [rank] : [rank, named.Condition == GroupCondition.EachValue ? value : IntervalStart(null, value, named.Condition)];
            foreach (var grouping in document.Descendants(ns + "Grouping").Where(g => (string?)g.Attribute("Name") == $"Group{index + 1}").ToArray())
            {
                // The number of the group in a text counts its key already. Two groups can have one name.
                string old = PrintGroupNumbers.Key(grouping), now = string.Join(" & ", keys.Select(PrintGroupNumbers.Key));
                foreach (var text in document.Descendants(ns + "Value").Where(v => v.Value.StartsWith('=') && v.Value.Contains("RunningValue(", StringComparison.Ordinal)))
                    text.Value = text.Value.Replace(old, now, StringComparison.Ordinal);
                grouping.Element(ns + "GroupExpressions")!.ReplaceNodes(keys.Select(k => new XElement(ns + "GroupExpression", "=" + k)));
                Sort(grouping);
            }
            var charts = document.Descendants(ns + "Chart").Where(c => c.Descendants(ns + "GroupExpression").Any(e => e.Value == "=" + name)).ToArray();
            foreach (var grouping in charts.SelectMany(c => c.Descendants(ns + "Grouping")).Where(g => g.Descendants(ns + "GroupExpression").Any(e => e.Value == "=" + name)))
            {
                // Two bars can have one label: a value that keeps its own group can share it with a named group.
                foreach (var label in grouping.Parent!.Elements(ns + "Label").Where(l => l.Value == "=" + name)) label.Value = "=" + Caption(group);
                grouping.Element(ns + "GroupExpressions")!.ReplaceNodes(keys.Select(k => new XElement(ns + "GroupExpression", "=" + k)));
                if (!grouping.ElementsAfterSelf(ns + "Sorting").Any()) grouping.AddAfterSelf(new XElement(ns + "Sorting"));
                Sort(grouping);
            }

            // The rank of a group by a summary comes first.
            void Sort(XElement grouping) => grouping.Parent!.Element(ns + "Sorting")?.ReplaceNodes(grouping.Parent!.Elements(ns + "Sorting").Elements(ns + "SortBy")
                .Where(s => group.TopN != null && s.Element(ns + "SortExpression")!.Value == $"=Fields!{RdlConverter.TopNRankField(group.Level)}.Value").ToArray(),
                keys.Select(k => new XElement(ns + "SortBy", new XElement(ns + "SortExpression", "=" + k))));
            // The rows stay in the dataset, as those past a top N do.
            var regions = document.Descendants(ns + "Table").Where(t => (string?)t.Attribute("Name") == "Table1").Concat(charts);
            foreach (var region in named.Discard ? regions.ToArray() : [])
            {
                var filters = region.Element(ns + "Filters");
                if (filters == null) region.Element(ns + "DataSetName")!.AddAfterSelf(filters = new XElement(ns + "Filters"));
                filters.Add(new XElement(ns + "Filter", new XElement(ns + "FilterExpression", "=" + rank), new XElement(ns + "Operator", "LessThanOrEqual"),
                    new XElement(ns + "FilterValues", new XElement(ns + "FilterValue", "=" + named.Count.ToString(CultureInfo.InvariantCulture)))));
            }
            if (named.Own == null) continue;
            // PrintSpecialFields has named the groups in most texts already.
            string caption = Caption(group);
            foreach (var text in document.Descendants(ns + "Textbox").Where(IsText).Elements(ns + "Value"))
                if (text.Value.StartsWith('=') && text.Value != "=" + name)
                    text.Value = string.Join(caption, text.Value.Split(caption).Select(part => part.Replace(name, caption, StringComparison.Ordinal)));
            string own = PrintGroupNames.Caption(null, named.Own);
            // A number or a date that keeps its own group prints in the format of the placed group name, like an ordinary group.
            foreach (var box in document.Descendants(ns + "Textbox").Where(b => b.Element(ns + "Value")?.Value == "=" + name))
            {
                string? format = box.Element(ns + "Style")?.Element(ns + "Format")?.Value;
                // The name of an interval is a text already.
                string text = named.Condition != GroupCondition.EachValue ? own : string.IsNullOrEmpty(format) ? $"CStr({own})" : $"Format({own}, {(format[0] == '=' ? format[1..] : Quote(format))})";
                box.Element(ns + "Value")!.Value =
                    $"=IIf({rank} > {named.Count.ToString(CultureInfo.InvariantCulture)}, IIf(IsNothing({value}), \"\", {text}), {name})";
            }
        }
        return document.ToString(SaveOptions.DisableFormatting);

        // The converter gives a line in its own font, and the copy of a row for an empty result, the name of the text with an ending.
        bool IsText(XElement box) => (string?)box.Attribute("Name") is { } name && (texts.Contains(name) || texts.Contains(TextEnding().Replace(name, "")));
    }

    [GeneratedRegex(@"(_Line\d+)?(_NoRows)?$")]
    private static partial Regex TextEnding();
}
