using System.Data;
using System.Text.Json;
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
internal static class PrintOpeningErrors
{
    internal static void Add(ReportDefinition root, ReportLayout layout, RuntimeOverrides data, PrintClock clock,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, bool savedSelection, IReadOnlyDictionary<DataRow, JsonElement>? originals,
        Dictionary<ReportDefinition, PrintRecordFormulas.Opening> openings)
    {
        foreach (var (definition, scope) in PrintData.Scopes(root, layout, data))
        {
            if (!ReadTimeFormulas.ReadsPerChildInvocation(root, definition) || !scope.Tables.Any(t => t.Rows.Count > 0)) continue;
            var own = scope.Layout;
            var pass = reading?.GetValueOrDefault(own);
            string[] selections = [.. new[] { PrintScripts.RecordSelection(own), savedSelection ? own.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text : null }
                .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => ConvertedSelection.Operand(text!))];
            string? selection = selections.Length == 0 ? null : string.Join(" And ", selections.Select(s => selections.Length == 1 ? s : $"({s})"));
            var formulas = PrintRecordFormulas.ReadForEveryRecord(definition, own).Where(name => own.Formulas.ContainsKey(name[1..]) && pass?.Columns.ContainsKey(name) != true)
                .Select(name => new FormulaEngine.Rule(name, new("{" + name + "}"))).Where(rule => CanFail(rule.Formula)).ToList();
            // The print checks a selection before it opens the subreport when only the link reads a parameter.
            string? unlinked = selection == null ? null : PrintSubreportParameters.SeparateLink(selection,
                PrintData.Descendants(root).Where(s => s.Report == definition).SelectMany(s => s.Links.Keys))?.Other ?? selection;
            // A record that one part leaves out is not in the subreport, whatever the other parts are: it can belong to another parent.
            FormulaEngine.Rule[] conditions = unlinked != null && CanFail(new(unlinked))
                ? [.. PrintSubreportParameters.Conditions(selection!).Select((text, i) => new FormulaEngine.Rule("condition" + i, new(text)))] : [];
            List<FormulaEngine.Rule> rules = [.. formulas, .. conditions];
            if (rules.Count == 0) continue;
            var asked = pass?.Source ?? own;
            var prompts = definition.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
            var tables = scope.Tables;
            // The columns that the formulas read, before the print adds columns of its own. A long text that none of them reads stays out.
            string[] read = [.. rules
                .SelectMany(rule => PrintGroupSelection.Dependencies(rule.Formula, own.Formulas, own.Functions)).SelectMany(c => c.References).Select(r => r.Name)
                .Where(name => name[0] != '#').Distinct(StringComparer.OrdinalIgnoreCase)];
            var names = tables.ToDictionary(t => t, Names);
            // The print opens the subreport again for each pass, and often with the same answers.
            var checkedBefore = new Dictionary<(DataTable Rows, string Answers), List<(int Row, string Error)>>();
            PrintRecordFormulas.AddOpening(openings, definition, (source, opened, answers) =>
            {
                var origin = tables.Contains(source) || tables.Count > 1 ? source : tables.Single();
                var table = opened;
                FormulaEngine.Rule[]? linkedFormulas = null;
                var supplied = names.GetValueOrDefault(origin) ?? Names(source);
                var values = SubreportAnswers.Bind(definition, asked, answers);
                if (!checkedBefore.TryGetValue((origin, values.GetRawText()), out var errors))
                {
                    errors = [];
                    // A column that a record or the whole data leaves out has no value, as in the report engine.
                    var columns = read.Where(name => name[0] != '@').Select(name => (Name: name, Column: PrintData.FindColumn(opened, name)))
                        .Where(c => c.Column?.DataType != typeof(byte[]))
                        .Select(c => pass?.IsColumn(c.Name) == true || supplied.Any(s => Same(s, c.Name)) ? c : (c.Name, null)).ToArray();
                    // The data can give the value of a formula for a record, also no value, and the print takes that one.
                    string[] given = [.. read.Where(name => name[0] == '@' && opened.Columns.Contains(name) && supplied.Contains(name, StringComparer.OrdinalIgnoreCase))];
                    var linked = SubreportAnswers.MayBeLinked(definition, own, opened, answers);
                    foreach (var batch in SubreportAnswers.Batches(Enumerable.Range(0, opened.Rows.Count).Where(i => linked(opened.Rows[i])),
                        i => Inputs(opened.Rows[i], [.. columns, .. given.Where(name => Gives(origin.Rows[i], name)).Select(name => (name, opened.Columns[name]))], values)))
                    {
                        var results = FormulaEngine.EvaluateRows(batch.Select(r => r.Values).ToArray(), own.Formulas, rules, clock, given.Length > 0, own.Parameters.Select(p => p.Name).ToArray(), own.Functions,
                            selections: own.Selections, inputs: own.Inputs);
                        foreach (var ((index, _), result) in batch.Zip(results))
                        {
                            if (conditions.FirstOrDefault(c => result[c.Id].NativeError) is { } failed && conditions.Except(OnFormula()).All(Fits))
                            {
                                string message = $"Record selection on row {index + 1}: {result[failed.Id].Error}";
                                var links = OnFormula().Where(c => !result[c.Id].NativeError).ToArray();
                                if (links.Length == 0) throw new ArgumentException(message);
                                errors.Add((index, (links.All(Fits) ? PrintGroupSelection.LinkMark : "") + message));
                            }
                            else if (formulas.FirstOrDefault(f => result[f.Id].NativeError) is { } formula) errors.Add((index, $"{formula.Id} on row {index + 1}: {result[formula.Id].Error}"));

                            bool Fits(FormulaEngine.Rule condition) => result[condition.Id] is { NativeError: true } or { Error: null, Value.ValueKind: JsonValueKind.True };
                        }
                    }
                    if (checkedBefore.Values.Sum(e => e.Count) + errors.Count > 20_000) checkedBefore.Clear();
                    checkedBefore[(origin, values.GetRawText())] = errors;
                }
                foreach (var (index, error) in errors)
                {
                    if (table.Rows[index].HasErrors) continue;
                    if (ReferenceEquals(table, source)) table = source.Copy();
                    // Only a record that this opening selects reports it.
                    table.Rows[index].RowError = error;
                }
                return table;

                // The report engine decides about a link on a formula, because the two engines can write its text in different ways.
                FormulaEngine.Rule[] OnFormula() => linkedFormulas ??= [.. conditions.Where(c => PrintSubreportParameters.LinkFields(
                    PrintParameters.FoldOptional(c.Formula.Text, prompts, name => answers.GetValueOrDefault(name) != null), prompts.Keys).Any(l => l.Field[0] == '@'))];
            });

            // Only a record that leaves out a column has its own list of names.
            bool Gives(DataRow row, string name) => originals == null || !originals.TryGetValue(row, out var record) ||
                record.EnumerateObject().Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

            // Crystal evaluates it for each record, so it must not need the printed order, a total or a page.
            bool CanFail(ReportFormula formula)
            {
                var checks = PrintGroupSelection.Dependencies(formula, own.Formulas, own.Functions).ToArray();
                return checks.Any(c => c.References.Any(r => r.Name.StartsWith('?') || pass?.IsColumn(r.Name) == true)) && checks.Any(c => c.ZeroDivisor || c.ComputedPosition) &&
                    checks.All(PrintConditionalFormats.HasRecordInputs);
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

        // One of the two can be without the name of its table.
        static bool Same(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase) || left.Contains('.') != right.Contains('.') && Short(left).Equals(Short(right), StringComparison.OrdinalIgnoreCase);
        static string Short(string name) => name[(name.LastIndexOf('.') + 1)..];
        static string[] Names(DataTable table) => [.. table.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName)];
    }
}
