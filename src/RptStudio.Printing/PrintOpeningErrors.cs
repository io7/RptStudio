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
            string? link = null, selection = selections.Length == 0 ? null : string.Join(" And ", selections.Select(s => selections.Length == 1 ? s : $"({s})"));
            // Crystal compares the link first. A record of another parent does not fail.
            if (selection != null && PrintSubreportParameters.SeparateLink(selection, definition.Fields.OfType<ParameterField>().Select(p => p.Name)) is { } parts) (link, selection) = parts;
            var formulas = PrintRecordFormulas.ReadForEveryRecord(definition, own).Where(name => own.Formulas.ContainsKey(name[1..]) && pass?.Columns.ContainsKey(name) != true)
                .Select(name => new FormulaEngine.Rule(name, new("{" + name + "}"))).Where(rule => CanFail(rule.Formula)).ToList();
            var rules = new List<FormulaEngine.Rule>(formulas);
            if (selection != null && CanFail(new(selection))) rules.Add(new("", new(selection)));
            if (rules.Count == 0) continue;
            if (link != null) rules.Add(new("link", new(link)));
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
                foreach (var batch in Enumerable.Range(0, table.Rows.Count).Where(i => linked(table.Rows[i])).Chunk(64))
                {
                    var inputs = batch.Select(i => Inputs(table.Rows[i], origin.Rows[i], supplied, values)).ToArray();
                    var results = FormulaEngine.EvaluateRows(inputs, own.Formulas, rules, clock, false, own.Parameters.Select(p => p.Name).ToArray(), own.Functions,
                        selections: own.Selections, inputs: own.Inputs);
                    foreach (var (index, result) in batch.Zip(results))
                    {
                        if (link != null && result["link"] is { Error: null, Value.ValueKind: not JsonValueKind.True }) continue;
                        if (result.GetValueOrDefault("") is { NativeError: true } failed) throw new ArgumentException($"Record selection on row {index + 1}: {failed.Error}");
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
