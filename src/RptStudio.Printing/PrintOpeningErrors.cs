using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// A formula that reads a parameter of a subreport can fail with the value of one opening only. The report engine has no
/// error for a division by zero: it takes infinity, and selects, groups, sorts and adds up with that. Where such a formula is
/// needed for each record, the formula engine evaluates it too when the subreport opens, and the first failure stops the print.
/// </summary>
internal static partial class PrintOpeningErrors
{
    [GeneratedRegex(@"&|\b(?:ToText|CStr|Str|ToWords)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Text();

    internal static void Add(ReportDefinition root, ReportLayout layout, RuntimeOverrides data, PrintClock clock,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, bool savedSelection, IReadOnlyDictionary<DataRow, JsonElement>? originals,
        Dictionary<ReportDefinition, PrintRecordFormulas.Opening> openings)
    {
        foreach (var (definition, scope) in PrintData.Scopes(root, layout, data))
        {
            if (!ReadTimeFormulas.ReadsPerChildInvocation(root, definition) || !scope.Tables.Any(t => t.Rows.Count > 0)) continue;
            var stored = scope.Layout;
            var own = stored;
            var pass = reading?.GetValueOrDefault(stored);
            // The print has HasValue of a link to a field as true, also when the field is empty.
            var placements = PrintData.Descendants(root).Where(s => s.Report == definition).ToArray();
            var linkedToFields = definition.Fields.OfType<ParameterField>().DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Where(p => placements.All(s => s.Links.GetValueOrDefault(p.Name) is { } link && !link.StartsWith('?'))).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            string Folded(string text) => PrintParameters.FoldOptional(text, linkedToFields, _ => true);
            if (linkedToFields.Count > 0) own = own with { Formulas = own.Formulas.ToDictionary(f => f.Key, f => f.Value.Basic ? f.Value : f.Value with { Text = Folded(f.Value.Text) }, StringComparer.OrdinalIgnoreCase) };
            string[] selections = [.. new[] { PrintScripts.RecordSelection(own), savedSelection ? own.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text : null }
                .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!)];
            string? Together(Func<string, string> written) => selections.Length == 0 ? null
                : string.Join(" And ", selections.Select(s => ConvertedSelection.Operand(written(s))).Select(s => selections.Length == 1 ? s : $"({s})"));
            string? selection = Together(text => text), evaluated = Together(Folded);
            var formulas = PrintRecordFormulas.ReadForEveryRecord(definition, own).Where(name => own.Formulas.ContainsKey(name[1..]) && pass?.Columns.ContainsKey(name) != true)
                .Select(name => new FormulaEngine.Rule(name, new("{" + name + "}"))).Where(rule => CanFail(rule.Formula, rule.Formula)).ToList();
            // The print checks a selection before it opens the subreport when only the link reads a parameter.
            string? unlinked = selection == null ? null : PrintSubreportParameters.SeparateLink(selection,
                placements.SelectMany(s => s.Links.Keys))?.Other ?? selection;
            // A record that one part leaves out is not in the subreport, whatever the other parts are: it can belong to another parent.
            FormulaEngine.Rule[] conditions = unlinked != null && CanFail(new(unlinked), new(evaluated!))
                ? [.. PrintSubreportParameters.Conditions(evaluated!).Select((text, i) => new FormulaEngine.Rule("condition" + i, new(text)))] : [];
            // The report engine decides about a part that makes a text, because the two engines can write a number or a date in different ways.
            var onText = conditions.Where(c => MakesText(c.Formula)).ToArray();
            // They are needed only beside a part that fails, so a long text that only they read stays out of the first request.
            var onlyLinks = onText.Where(c => !PrintGroupSelection.Dependencies(c.Formula, own.Formulas, own.Functions).Any(check => Divides(check) || check.ArrayOperation)).ToList();
            List<FormulaEngine.Rule> rules = [.. formulas, .. conditions.Except(onlyLinks)];
            if (rules.Count == 0) continue;
            var asked = pass?.Source ?? own;
            var tables = scope.Tables;
            // The columns that the formulas read, before the print adds columns of its own. A long text that none of them reads stays out.
            string[] Read(List<FormulaEngine.Rule> of) => [.. of
                .SelectMany(rule => PrintGroupSelection.Dependencies(rule.Formula, own.Formulas, own.Functions)).SelectMany(c => c.References).Select(r => r.Name)
                .Where(name => name[0] != '#').Distinct(StringComparer.OrdinalIgnoreCase)];
            string[] read = Read(rules), readByLinks = Read(onlyLinks);
            var names = tables.ToDictionary(t => t, Names);
            // The print opens the subreport again for each pass, and often with the same answers.
            var checkedBefore = new SubreportAnswers.Openings<(int Row, string Error)>();
            PrintRecordFormulas.AddOpening(openings, definition, (source, opened, answers) =>
            {
                var origin = tables.Contains(source) || tables.Count > 1 ? source : tables.Single();
                var table = opened;
                var supplied = names.GetValueOrDefault(origin) ?? Names(source);
                var values = SubreportAnswers.Bind(definition, asked, answers);
                string key = SubreportAnswers.Key(definition, values, answers);
                if (!checkedBefore.TryGet(origin, key, out var errors))
                {
                    errors = [];
                    var linked = SubreportAnswers.MayBeLinked(definition, own, opened, answers);
                    var undecided = new Dictionary<int, (string Error, Dictionary<string, FormulaEngine.Answer> Result)>();
                    foreach (var batch in SubreportAnswers.Batches(Enumerable.Range(0, opened.Rows.Count).Where(i => linked(opened.Rows[i])), Records(read)))
                        foreach (var ((index, _), result) in batch.Zip(Evaluate(batch, rules)))
                        {
                            if (conditions.FirstOrDefault(c => Fails(result, c)) is { } failed && !conditions.Except(onText).Any(c => result[c.Id] is { Error: null, Value.ValueKind: not JsonValueKind.True }))
                            {
                                string message = $"Record selection on row {index + 1}: {result[failed.Id].Error}";
                                // The formula engine can have no answer for a part, such as one that compares a time with a date and time.
                                if (onText.Length == 0 && conditions.All(c => Fits(result, c))) throw new ArgumentException(message);
                                undecided.Add(index, (message, result));
                            }
                            else if (formulas.FirstOrDefault(f => Fails(result, f)) is { } formula) errors.Add((index, $"{formula.Id} on row {index + 1}: {result[formula.Id].Error}"));
                        }
                    if (onlyLinks.Count > 0)
                        foreach (var batch in SubreportAnswers.Batches(undecided.Keys, Records(readByLinks)))
                            foreach (var ((index, _), result) in batch.Zip(Evaluate(batch, onlyLinks)))
                                foreach (var (id, answer) in result) undecided[index].Result[id] = answer;
                    errors.AddRange(undecided.Select(u => (u.Key, (conditions.All(c => Fits(u.Value.Result, c)) ? PrintGroupSelection.LinkMark : "") + u.Value.Error)));
                    checkedBefore.Add(origin, key, errors);

                    Dictionary<string, FormulaEngine.Answer>[] Evaluate(List<(int Row, JsonElement Values)> records, List<FormulaEngine.Rule> of)
                    {
                        try
                        {
                            return FormulaEngine.EvaluateRows([.. records.Select(r => r.Values)], own.Formulas, of, clock, true, own.Parameters.Select(p => p.Name).ToArray(), own.Functions,
                                selections: own.Selections, inputs: own.Inputs);
                        }
                        catch (Exception error) when (FormulaEngine.ReachedLimit(error))
                        {
                            // A record that is too much for the formula engine on its own stops nothing. The report engine prints it.
                            int half = records.Count / 2;
                            return half == 0 ? [[]] : [.. Evaluate(records[..half], of), .. Evaluate(records[half..], of)];
                        }
                    }

                    // The values of a record for these names. A column that a record or the whole data leaves out has no value, as in the report engine.
                    Func<int, JsonElement> Records(string[] of)
                    {
                        var columns = of.Where(name => name[0] != '@').Select(name => (Name: name, Column: PrintData.FindColumn(opened, name)))
                            .Where(c => c.Column?.DataType != typeof(byte[]))
                            .Select(c => pass?.IsColumn(c.Name) == true || supplied.Any(s => Same(s, c.Name)) ? c : (c.Name, null)).ToArray();
                        // The data can give the value of a formula for a record, also no value, and the print takes that one.
                        string[] given = [.. of.Where(name => name[0] == '@' && opened.Columns.Contains(name) && supplied.Contains(name, StringComparer.OrdinalIgnoreCase))];
                        return i => Inputs(opened.Rows[i], [.. columns, .. given.Where(name => Gives(origin.Rows[i], name)).Select(name => (name, opened.Columns[name]))], values);
                    }
                }
                foreach (var (index, error) in errors)
                {
                    // A record that is left out would lose this message behind one from before the opening.
                    if (table.Rows[index].HasErrors && !error.StartsWith(PrintGroupSelection.LinkMark, StringComparison.Ordinal)) continue;
                    if (ReferenceEquals(table, source)) table = source.Copy();
                    // Only a record that this opening selects reports it.
                    table.Rows[index].RowError = error;
                }
                return table;
            });

            // Whether a formula, or one that it reads, has a text as its result or on the way to it.
            bool MakesText(ReportFormula formula) => Converts(formula) || PrintGroupSelection.Dependencies(formula, own.Formulas, own.Functions).SelectMany(c => c.References)
                .Where(r => r.Name.StartsWith('@')).Any(r => own.Formulas.GetValueOrDefault(r.Name[1..]) is { } read && (read.ResultKind is 0 or 7 || Converts(read)));

            // Only a record that leaves out a column has its own list of names. Two places with rows of their own can have copies.
            bool Gives(DataRow row, string name) => originals == null || !tables.Contains(row.Table) ? !row.IsNull(name) : !originals.TryGetValue(row, out var record) ||
                record.EnumerateObject().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

            // Crystal evaluates it for each record, so it must not need the printed order, a total or a page. The check before the print
            // leaves out a formula that reads a parameter as it is stored, also when HasValue is all that reads one. The division can be in the
            // branch that HasValue closes, and then there is nothing to evaluate.
            bool CanFail(ReportFormula formula, ReportFormula folded)
            {
                var checks = PrintGroupSelection.Dependencies(formula, stored.Formulas, stored.Functions).ToArray();
                return checks.Any(c => c.References.Any(r => r.Name.StartsWith('?') || pass?.IsColumn(r.Name) == true)) && checks.Any(Divides) &&
                    checks.All(PrintConditionalFormats.HasRecordInputs) && PrintGroupSelection.Dependencies(folded, own.Formulas, own.Functions).Any(Divides);
            }

            JsonElement Inputs(DataRow row, (string Name, DataColumn? Column)[] columns, JsonElement answers)
            {
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (name, column) in columns)
                {
                    bool empty = column == null || row.IsNull(column);
                    // A record can have its own answer to a parameter. Without one, it has the answer of this opening.
                    if (name[0] == '?' && empty) continue;
                    values[column?.ColumnName ?? name] = empty ? null : row[column!];
                }
                var raw = JsonSerializer.SerializeToElement(values);
                return own.Inputs?.Bind(raw, answers) ?? raw;
            }
        }

        static bool Converts(ReportFormula formula) => Text().IsMatch(FormulaCalls.Words(formula.Text, formula.Basic));
        static bool Divides(FormulaEngine.Check check) => check.ZeroDivisor || check.ComputedPosition;
        static bool Fails(Dictionary<string, FormulaEngine.Answer> result, FormulaEngine.Rule rule) => result.TryGetValue(rule.Id, out var answer) && answer.NativeError;
        static bool Fits(Dictionary<string, FormulaEngine.Answer> result, FormulaEngine.Rule rule) => result.TryGetValue(rule.Id, out var answer) &&
            answer is { NativeError: true } or { Error: null, Value.ValueKind: JsonValueKind.True };
        // One of the two can be without the name of its table.
        static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase) || left.Contains('.') != right.Contains('.') && Short(left).Equals(Short(right), StringComparison.OrdinalIgnoreCase);
        static string Short(string name) => name[(name.LastIndexOf('.') + 1)..];
        static string[] Names(DataTable table) => [.. table.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName)];
    }
}
