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
    internal static void Add(ReportDefinition root, ReportLayout layout, RuntimeOverrides data, IReadOnlyDictionary<DataRow, JsonElement>? originals, PrintClock clock,
        IReadOnlyDictionary<ReportLayout, ReadTimeFormulas>? reading, bool savedSelection, Dictionary<ReportDefinition, PrintRecordFormulas.Opening> openings)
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
            var tables = scope.Tables;
            // The names that the data gave, before the print adds columns of its own.
            var names = tables.ToDictionary(t => t, Names);
            PrintRecordFormulas.AddOpening(openings, definition, (source, opened, answers) =>
            {
                var origin = tables.Contains(source) || tables.Count > 1 ? source : tables.Single();
                var table = opened;
                var supplied = names.GetValueOrDefault(origin) ?? Names(source);
                var values = SubreportAnswers.Bind(definition, asked, answers);
                var linked = SubreportAnswers.MayBeLinked(definition, own, table, answers);
                foreach (var batch in SubreportAnswers.Batches(Enumerable.Range(0, table.Rows.Count).Where(i => linked(table.Rows[i])), i => Inputs(table.Rows[i], origin.Rows[i], supplied, values)))
                {
                    var results = FormulaEngine.EvaluateRows(batch.Select(r => r.Values).ToArray(), own.Formulas, rules, clock, false, own.Parameters.Select(p => p.Name).ToArray(), own.Functions,
                        selections: own.Selections, inputs: own.Inputs);
                    foreach (var ((index, _), result) in batch.Zip(results))
                    {
                        var failed = conditions.Select(c => result[c.Id]).FirstOrDefault(answer => answer.NativeError);
                        if (failed != null && conditions.All(c => result[c.Id] is { NativeError: true } or { Error: null, Value.ValueKind: JsonValueKind.True }))
                            throw new ArgumentException($"Record selection on row {index + 1}: {failed.Error}");
                        if (formulas.FirstOrDefault(f => result[f.Id].NativeError) is not { } formula || table.Rows[index].HasErrors) continue;
                        if (ReferenceEquals(table, source)) table = source.Copy();
                        // Only a record that this opening selects reports it.
                        table.Rows[index].RowError = $"{formula.Id} on row {index + 1}: {result[formula.Id].Error}";
                    }
                }
                return table;
            });

            // Crystal evaluates it for each record, so it must not need the printed order, a total or a page.
            bool CanFail(ReportFormula formula)
            {
                var checks = PrintGroupSelection.Dependencies(formula, own.Formulas, own.Functions).ToArray();
                return checks.Any(c => c.References.Any(r => r.Name.StartsWith('?'))) && checks.Any(c => c.ZeroDivisor || c.ComputedPosition) && checks.All(PrintConditionalFormats.HasRecordInputs);
            }

            JsonElement Inputs(DataRow row, DataRow given, IEnumerable<string> supplied, JsonElement answers)
            {
                var fields = originals != null && originals.TryGetValue(given, out var sparse) ? sparse.EnumerateObject().Select(f => f.Name) : supplied;
                var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in fields.Union(pass == null ? [] : pass.Columns.Values, StringComparer.OrdinalIgnoreCase))
                    if (row.Table.Columns[name] is { } column && column.DataType != typeof(byte[])) values[name] = row.IsNull(column) ? null : row[column];
                var raw = JsonSerializer.SerializeToElement(values);
                return own.Inputs?.Bind(raw, answers) ?? raw;
            }
        }

        static string[] Names(DataTable table) => [.. table.Columns.Cast<DataColumn>().Where(c => c.DataType != typeof(byte[])).Select(c => c.ColumnName)];
    }
}
