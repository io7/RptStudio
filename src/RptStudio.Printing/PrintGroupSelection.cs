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
        IReadOnlyDictionary<string, object?> Supplied, PrintClock Clock, ReportLayout? Layout, PrintOrderedFormats? Formats,
        long AvailableCells, ReadTimeFormulas? Reading = null, Action<string>? RecordError = null,
        PrintRunningTotals? RunningTotals = null, List<string>? Warnings = null, string? Cut = null,
        PrintRecordFormulas.Opening? Opening = null, PrintAllRecords? Counts = null, string Subreport = "", string? Missing = null,
        IReadOnlyDictionary<string, string>? MissingInFormula = null, IReadOnlyDictionary<string, bool>? LinkedAnswers = null, string? ReadOrder = null,
        bool LinkedToParent = false)
    {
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
            var fields = Definition.Fields.OfType<ParameterField>().ToDictionary(RdlConverter.ParameterRdlName, StringComparer.OrdinalIgnoreCase);
            foreach (UserReportParameter parameter in instance.UserReportParameters)
            {
                if (!fields.TryGetValue(parameter.Name, out var field)) continue;
                var value = await parameter.GetValueAsync().ConfigureAwait(false);
                // The report engine has no value for a list or a range. The answer of the main report stays.
                if (value == null && prompts?.GetValueOrDefault(field.Name) is { } prompt && (prompt.Multiple || prompt.Range))
                {
                    bool answered = SubreportAnswers.Takes(prompt, Supplied.GetValueOrDefault(field.Name));
                    if (!answered)
                    {
                        unanswered.Add(field.Name);
                        native.Remove(field.Name);
                    }
                    // The read pass takes no value for these. A required list gets an empty one there.
                    bool required = !answered && prompt is { Multiple: true, Range: false, Optional: false };
                    if (!required) kept.Add(field.Name);
                    if (!required || Reading == null) continue;
                }
                bound[parameter.Name] = value;
                // The formula engine takes one date of the main report as an item of a list. After a read pass the layout has no prompts, and a date stays one.
                native[field.Name] = SubreportAnswers.Item(Layout?.Inputs?.Prompts.GetValueOrDefault(field.Name), value);
            }
            try
            {
                if (Missing != null) throw new ArgumentException(Missing);
                if (asked != null && unanswered.Count > 0) RequireLists(asked);
                var (rows, pass) = Reading == null ? (Source, null) :
                    await Reading.ChildRowsAsync(Source, native, kept, Clock, invocation, Rdl, MissingInFormula != null, LinkedAnswers, ReadOrder, bound).ConfigureAwait(false);
                if (Opening != null) rows = Opening(Source, rows, native);
                if (Reading != null && warnings != null)
                    await Reading.WarnBeforeSelectionAsync(Rdl, rows, bound, warnings, LinkedToParent).ConfigureAwait(false);
                if (MissingInFormula != null && rows.Rows.Count > 0 &&
                    (Warnings == null || !MissingInFormula.Values.All(message => Warnings.Contains(SubreportMessages.Add(Subreport, message)))) &&
                    await SelectionProbe.SelectedIndicesAsync(Rdl, rows, bound).ConfigureAwait(false) is { Count: 0 })
                {
                    // A blank-section probe only asks whether to open this child when the parent
                    // prints. A diagnostic makes it present, just like a directly missing answer.
                    void ReportMissing(string message)
                    {
                        if (warnings == null) RecordError?.Invoke(message);
                        else warnings.Add(message);
                    }
                    try
                    {
                        var message = asked == null ? MissingInFormula.Values.First() :
                            PrintSubreportParameters.MissingSelectionMessage(Definition, asked, rows, native, Clock, MissingInFormula, pass);
                        if (message != null) ReportMissing(message);
                    }
                    catch (Exception error) when (FormulaEngine.ReachedLimit(error))
                    {
                        ReportMissing($"The record selection returned no rows. Print preview could not check for missing answers. {error.Message}");
                    }
                }
                PrintCrossTabFormats.Open(Definition, Layout, asked, native, Subreport, Reading == null ? null : rows);
                var prepared = await PrepareRowsAsync(Definition, Rdl, rows, bound, native, Clock, Layout, RecordError, AvailableCells, warnings, Cut, Counts).ConfigureAwait(false);
                // The instance's running totals start from nothing and read only the records it prints.
                if (RunningTotals != null) prepared = await RunningTotals.FillAsync(Definition, Cut ?? Rdl, prepared, bound, native, Clock, warnings ?? []).ConfigureAwait(false);
                return Formats == null ? prepared :
                    await Formats.ApplyAsync(Definition, RunningTotals?.WithColumns(Rdl) ?? Rdl, prepared, bound, native, Clock, warnings ?? [], printedOnly: true).ConfigureAwait(false);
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
        IReadOnlyDictionary<string, object?> supplied, PrintClock clock, ReportLayout? layout,
        Action<string>? recordError = null, long? availableCells = null, List<string>? warnings = null, string? cut = null, PrintAllRecords? counts = null)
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
        if (counts != null) data = await counts.CountAsync(data, bound);
        var filtered = await FilterAsync(report, rdl, data, bound, supplied, clock, layout, availableCells);
        var ranked = await SelectionProbe.RankAsync(report, rdl, filtered, bound, warnings, cut);
        if (counts != null) ranked = await counts.BindAsync(ranked, bound, warnings);
        return await PrintCrossTabFormats.PrepareRowsAsync(report, layout, rdl, ranked, bound);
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
            // A formula that the selection reads names it by its column.
            GroupSelection.Name(groupLevelByField, "", g.FieldName, i);
            rankColumns[i] = data.Columns[named.Rank];
            // Two numbers can print the same name.
            if (named.Value != null) groupColumns[i] = data.Columns[named.Value];
        }
        var functions = layout?.Functions;
        var definitions = report.Fields.OfType<FormulaField>()
            .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => ReportEngineFormulas.ForFormulaEngine(g.First(), layout), StringComparer.OrdinalIgnoreCase);
        if (GroupSelection.Read(report.GroupSelectionFormula, groupLevelByField, definitions, functions) is not { } selection) return data;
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
            // The selection names each group, and N counts those that it keeps.
            string unranked = PrintTopN.Ungathered(report, PrintTopN.WithoutFilters(report, rdl));
            groupNumbers = await SelectionProbe.GroupRowsAsync(report, unranked, ranked, parms, groupInputs?.Names ?? [], everyGroup: groupInputs == null);
            if (groupInputs != null) selection.TargetLevel = report.Groups.Count - 1;
            // A specified order can leave records without a printed group. The summaries of the groups above and of the report count them.
            if (groupInputs != null && selection.HasSummaries && Array.IndexOf(groupNumbers, null) >= 0)
                everyGroup = await SelectionProbe.GroupRowsAsync(report, unranked, ranked, parms, [], everyGroup: true);
        }
        else if (!hasUnboundLinkParam)
            selected = await SelectionProbe.SelectedIndicesAsync(rdl, data, parms);

        int targetLevel = selection.TargetLevel;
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
                    // The rows can leave out a column without values.
                    object? cell = groupColumns[lvl] is { } column && data.Rows[r][column] is var stored and not DBNull ? stored : GroupSelection.Empty(PrintGroupOrders.Qualified(report.Groups[lvl]), layout?.Inputs?.Nulls);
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
