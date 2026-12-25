using System.Collections;
using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Filters rows by Crystal's GroupSelectionFormula over the records surviving record selection.
/// GroupSelection has the rule, which the cross-tab preview shares.
/// </summary>
internal static class PrintGroupSelection
{
    // A child may have a different set of groups for every parent. The renderer installs
    // the actual parent link and inherited parameters just before its data-retrieval event.
    internal sealed record Linked(ReportDefinition Definition, string Rdl, DataTable Source,
        IReadOnlyDictionary<string, object?> Supplied, PrintClock Clock, ReportLayout? Layout, PrintGroupSectionFormats? Sections,
        long AvailableCells, ReadTimeFormulas? Reading = null, Action<string>? RecordError = null,
        PrintRunningTotals? RunningTotals = null, List<string>? Warnings = null, string? Cut = null,
        PrintRecordFormulas.Opening? Opening = null, string Subreport = "", string? Missing = null)
    {
        /// <summary>The parameters that the parent report links, each with its source.</summary>
        internal IReadOnlyDictionary<string, string> Links { get; init; } = new Dictionary<string, string>();

        internal async Task<DataTable> RowsAsync(Report instance, int invocation)
        {
            var warnings = Warnings == null ? null : new List<string>();
            var bound = new Hashtable(StringComparer.OrdinalIgnoreCase);
            var native = new Dictionary<string, object?>(Supplied, StringComparer.OrdinalIgnoreCase);
            // The layout has no prompts after a read pass.
            var asked = Reading?.Source ?? Layout;
            var prompts = asked?.Inputs?.Prompts;
            var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unanswered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // An older link can give one value to a parameter that takes only a range. The record selection compares with that value.
            var single = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool IsLink(string name) => Links.ContainsKey(name) || name.StartsWith("Pm-", StringComparison.OrdinalIgnoreCase);
            var fields = Definition.Fields.OfType<ParameterField>().ToDictionary(RdlConverter.ParameterRdlName, StringComparer.OrdinalIgnoreCase);
            foreach (UserReportParameter parameter in instance.UserReportParameters)
            {
                if (!fields.TryGetValue(parameter.Name, out var field)) continue;
                var value = await parameter.GetValueAsync().ConfigureAwait(false);
                // The report engine has no value for a list or a range. The answer of the main report stays.
                if (prompts?.GetValueOrDefault(field.Name) is { } prompt && (prompt.Multiple || prompt.Range) && !SubreportAnswers.Takes(prompt, value))
                {
                    bool answered = SubreportAnswers.Takes(prompt, Supplied.GetValueOrDefault(field.Name));
                    if (!answered) native.Remove(field.Name);
                    if (value != null && IsLink(field.Name))
                    {
                        bound[parameter.Name] = single[field.Name] = value;
                        continue;
                    }
                    value = null;
                    if (!answered) unanswered.Add(field.Name);
                    // The read pass takes no value for these. A required list gets an empty one there.
                    bool required = !answered && prompt is { Multiple: true, Range: false, Optional: false };
                    if (!required) kept.Add(field.Name);
                    if (!required || Reading == null) continue;
                }
                bound[parameter.Name] = value;
                // The formula engine takes one date of the main report as an item of a list. After a read pass the layout has no prompts, and a date stays one.
                native[field.Name] = SubreportAnswers.Item(Layout?.Inputs?.Prompts.GetValueOrDefault(field.Name), value);
                if (value == null && IsLink(field.Name)) empty.Add(field.Name);
            }
            var read = single.Count == 0 ? native : new(native, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in single) read[name] = value;
            try
            {
                if (Missing != null) throw new ArgumentException(Missing);
                if (asked != null && unanswered.Count > 0) RequireLists(asked);
                var rows = Reading == null ? Source : await Reading.ChildRowsAsync(Source, read, kept, empty, Clock, invocation, Rdl).ConfigureAwait(false);
                if (Opening != null) rows = Opening(Source, rows, native);
                PrintCrossTabFormats.Open(Definition, Layout, asked, native, Subreport, Reading == null ? null : rows);
                var prepared = await PrepareRowsAsync(Definition, Rdl, rows, bound, native, Clock, Layout, Sections, RecordError, AvailableCells, warnings, Cut).ConfigureAwait(false);
                // The instance's running totals start from nothing and read only the records it prints.
                return RunningTotals == null ? prepared :
                    await RunningTotals.FillAsync(Definition, Cut ?? Rdl, prepared, bound, native, Clock, warnings ?? []).ConfigureAwait(false);
            }
            catch (Exception error) when (RecordError != null)
            {
                // The report engine drops an error from here, and the subreport with it.
                RecordError(error.Message);
                return Source.Clone();
            }
            finally
            {
                if (warnings is { Count: > 0 })
                {
                    SubreportMessages.Name(warnings, 0, Subreport);
                    Warnings!.AddRange(warnings.Except(Warnings));
                }
            }

            void RequireLists(ReportLayout asked)
            {
                // A branch that the answers rule out asks for nothing. An optional list has no value.
                var formulas = asked.Formulas.ToDictionary(f => f.Key, f => f.Value.Basic ? f.Value : f.Value with { Text =
                    PrintParameters.FoldOptional(f.Value.Text, fields.Values.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase), name => native.GetValueOrDefault(name) != null) },
                    StringComparer.OrdinalIgnoreCase);
                NativeParameterPrompt.RequireAnswers(asked with { Formulas = formulas },
                    native.Keys.Except(unanswered, StringComparer.OrdinalIgnoreCase).Concat(prompts!.Values.Where(p => p.Optional).Select(p => p.Name)).Select(name => "?" + name),
                    [new(Definition.GroupSelectionFormula ?? "")]);
            }
        }
    }

    // The error of a record can be a warning: the print goes on, and only a selected record gives it.
    internal const string WarningMark = "\u0001";
    // The record selection of this record fails, and the report engine decides whether the record is in the subreport. It calculates
    // with infinity, so it can leave out a record that belongs there. Then the print gives a warning.
    internal const string LinkMark = "\u0002";
    internal static bool HasError(DataRow row) => row.HasErrors && !row.RowError.StartsWith(WarningMark, StringComparison.Ordinal);

    internal static async Task<DataTable> PrepareRowsAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? bound,
        IReadOnlyDictionary<string, object?> supplied, PrintClock clock, ReportLayout? layout, PrintGroupSectionFormats? sections,
        Action<string>? recordError = null, long? availableCells = null, List<string>? warnings = null, string? cut = null)
    {
        if (data.HasErrors)
        {
            var selected = await SelectionProbe.SelectedIndicesAsync(rdl, data, bound);
            bool reported = false;
            foreach (var row in data.GetErrors())
            {
                bool linked = row.RowError.StartsWith(LinkMark, StringComparison.Ordinal), leftOut = selected != null && !selected.Contains(data.Rows.IndexOf(row));
                if (leftOut && (!linked || reported)) continue;
                reported |= leftOut;
                // Without a list of warnings the caller asks only whether the subreport has something to say.
                if (leftOut && warnings != null || !HasError(row))
                {
                    string warning = row.RowError[WarningMark.Length..] + (leftOut ? " The print leaves this record out." : "");
                    if (warnings?.Contains(warning) == false) warnings.Add(warning);
                    continue;
                }
                string error = row.RowError.TrimStart(LinkMark[0]);
                if (recordError == null) throw new ArgumentException(error);
                recordError(error);
                break;
            }
        }
        var filtered = await FilterAsync(report, rdl, data, bound, supplied, clock, layout, availableCells);
        var ranked = await SelectionProbe.RankAsync(report, rdl, filtered, bound, warnings, cut);
        var formatted = sections == null ? ranked : await sections.ApplyAsync(report, rdl, ranked, bound, supplied, clock);
        return await PrintCrossTabFormats.PrepareRowsAsync(report, layout, rdl, formatted, bound);
    }

    internal static async Task<DataTable> FilterAsync(ReportDefinition report, string rdl, DataTable data, IDictionary? parms,
        IReadOnlyDictionary<string, object?>? rawParameters, PrintClock printClock, ReportLayout? layout = null, long? availableCells = null)
    {
        if (string.IsNullOrWhiteSpace(report.GroupSelectionFormula) || report.Groups.Count == 0 || data.Rows.Count == 0)
            return data;

        // Record selection runs before group selection. Skip probing when record selection depends
        // on per-instance parent-linked parameters that are not yet bound at table-prep time.
        ISet<int>? selected = null;
        bool hasUnboundLinkParam = parms == null && !string.IsNullOrWhiteSpace(report.RecordSelectionFormula) &&
            report.RecordSelectionFormula.Contains("{?", StringComparison.Ordinal);

        DataColumn?[] groupColumns = new DataColumn?[report.Groups.Count], rankColumns = new DataColumn?[report.Groups.Count];
        var groupLevelByField = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < report.Groups.Count; i++)
        {
            var g = report.Groups[i];
            // Formulas name a group in specified order by its own field.
            var named = PrintGroupOrders.For(g);
            GroupSelection.Name(groupLevelByField, named == null ? g.TableName : "", named?.Field ?? g.FieldName, i);
            // The rows can have a column with the name of the formula. It is another field.
            if (!g.FieldName.StartsWith('@'))
                groupColumns[i] = (g.TableName.Length == 0 ? null : PrintData.FindColumn(data, g.TableName + "." + g.FieldName)) ?? PrintData.FindColumn(data, g.FieldName);
            if (named == null) continue;
            rankColumns[i] = data.Columns[named.Rank];
            // Two numbers can print the same name.
            if (named.Value != null) groupColumns[i] = data.Columns[named.Value];
        }
        if (GroupSelection.Read(report.GroupSelectionFormula, groupLevelByField) is not { } selection) return data;

        var functions = layout?.Functions;
        var definitions = report.Fields.OfType<FormulaField>()
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new ReportFormula(g.First().FormulaText, g.First().Syntax == FormulaSyntax.Basic) { DefaultValuesForNulls = g.First().DefaultValuesForNulls }, StringComparer.OrdinalIgnoreCase);
        // The groups of each record in the printed order: for a formula that reads their numbers or names, and for a
        // group on a formula, which has no column of its own here. A value of a group in original order can have two groups.
        SelectionProbe.GroupRow?[]? groupNumbers = null, everyGroup = null;
        var groupInputs = GroupInputs(selection.Predicate, definitions, functions);
        bool calculated = report.Groups.Take(selection.TargetLevel + 1).Any(g => g.FieldName.StartsWith('@') || RdlConverter.GroupsByRun(report, g));
        if (groupInputs != null || calculated)
        {
            if (hasUnboundLinkParam)
                throw new NotSupportedException("Group selection needs the subreport's bound record-selection parameters.");
            // A top or bottom N ranks the groups that this selection keeps, so without the numbers it waits.
            var ranked = groupInputs == null && report.Groups.Any(g => g.TopN != null) ? data : await SelectionProbe.RankAsync(report, rdl, data, parms);
            // Two groups with one value stay two when the selection leaves out the group between them.
            if (SelectionProbe.HasRuns(report, ranked)) data = ranked;
            string unranked = PrintTopN.WithoutFilters(report, rdl);
            groupNumbers = await SelectionProbe.GroupRowsAsync(report, unranked, ranked, parms, groupInputs?.Names ?? [], everyGroup: groupInputs == null);
            if (groupInputs != null) selection.TargetLevel = report.Groups.Count - 1;
            // A specified order can leave records without a printed group. The summaries of the groups above and of the report count them.
            if (groupInputs != null && selection.HasSummaries && Array.IndexOf(groupNumbers, null) >= 0)
                everyGroup = await SelectionProbe.GroupRowsAsync(report, unranked, ranked, parms, [], everyGroup: true);
        }
        else if (!hasUnboundLinkParam)
            selected = await SelectionProbe.SelectedIndicesAsync(rdl, data, parms);

        int targetLevel = selection.TargetLevel;
        // If any group column up to targetLevel is missing from the table, we cannot partition safely.
        for (int i = 0; i <= targetLevel; i++)
            if (groupNumbers == null && groupColumns[i] == null)
                return data;

        // The key of a record's group at each level: its own value after those of the groups above it.
        var rowKeys = new string[data.Rows.Count][];
        for (int r = 0; r < data.Rows.Count; r++)
        {
            if (selected != null && !selected.Contains(r) || groupNumbers != null && groupNumbers[r] == null) continue;
            var keys = new string[targetLevel + 1];
            string prefix = "";
            for (int lvl = 0; lvl <= targetLevel; lvl++)
            {
                if (groupNumbers != null)
                    prefix = groupNumbers[r]!.Levels[lvl].ToString(CultureInfo.InvariantCulture);
                else
                {
                    object? cell = data.Rows[r][groupColumns[lvl]!] is var stored and not DBNull ? stored : GroupSelection.Empty(PrintGroupOrders.Qualified(report.Groups[lvl]), layout?.Inputs?.Nulls);
                    string part = GroupSelection.FormatKeyPart(cell, PrintGroupOrders.For(report.Groups[lvl])?.Condition ?? report.Groups[lvl].Condition);
                    // Another value can have the text of a named group's name.
                    if (rankColumns[lvl] is { } rank) part = data.Rows[r][rank] + "\u001e" + part;
                    prefix = lvl == 0 ? part : prefix + "\u001f" + part;
                }
                keys[lvl] = prefix;
            }
            rowKeys[r] = keys;
        }

        var tables = report.DataSources.SelectMany(s => s.Tables).ToList();
        var kept = selection.Keep(new(data, definitions)
        {
            Clock = printClock, Layout = layout, RecordSelection = report.RecordSelectionFormula ?? "", AvailableCells = availableCells,
            Counted = everyGroup?.Select(row => row?.Levels.Select(n => n.ToString(CultureInfo.InvariantCulture)).ToArray()).ToArray(),
            PrimaryTable = tables.Count == 1 ? string.IsNullOrEmpty(tables[0].Alias) ? tables[0].Name : tables[0].Alias : null,
            Parameters = report.Fields.OfType<ParameterField>().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            Answers = [.. parms?.Cast<DictionaryEntry>().Where(p => p.Key is string).Select(p => KeyValuePair.Create((string)p.Key, p.Value)) ?? [], .. rawParameters ?? new Dictionary<string, object?>()],
            Groups = groupNumbers == null || groupInputs == null ? null : r => groupNumbers[r]!.Names.Select(n => KeyValuePair.Create(n.Key, (object?)n.Value))
                .Prepend(KeyValuePair.Create(PrintGroupNumbers.Input, (object?)groupNumbers[r]!.Levels[targetLevel]))
        }, rowKeys);
        if (kept == null) return data;
        var filtered = data.Clone();
        for (int r = 0; r < data.Rows.Count; r++)
            if (kept.Contains(r)) filtered.ImportRow(data.Rows[r]);
        return filtered;
    }

    internal sealed record PrintedInputs(FormulaEngine.AdjacentField[] Neighbors, FormulaEngine.GroupField[] Names);

    internal static PrintedInputs? GroupInputs(ReportFormula selection, IReadOnlyDictionary<string, ReportFormula> definitions,
        IReadOnlyDictionary<string, ReportFormula>? functions)
    {
        static bool MayUseGroups(ReportFormula f) => f.Text.Contains("GroupNumber", StringComparison.OrdinalIgnoreCase) ||
            f.Text.Contains("GroupName", StringComparison.OrdinalIgnoreCase);
        if (!MayUseGroups(selection) && !definitions.Values.Any(MayUseGroups) && functions?.Values.Any(MayUseGroups) != true) return null;
        var checks = Dependencies(selection, definitions, functions).ToList();
        var names = checks.SelectMany(c => c.Groups).Distinct().ToArray();
        return names.Length > 0 || checks.Any(c => c.Identifiers.Contains("groupnumber")) ?
            new(checks.SelectMany(c => c.Adjacent).Distinct().ToArray(), names) : null;
    }

    internal static IEnumerable<FormulaEngine.Check> Dependencies(ReportFormula selection, IReadOnlyDictionary<string, ReportFormula> definitions,
        IReadOnlyDictionary<string, ReportFormula>? functions) => GroupSelection.Dependencies(selection, definitions, functions);
}
