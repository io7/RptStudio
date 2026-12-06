using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static partial class PrintScripts
{
    // The RDL converter evaluates these names at print time. A saved clock belongs to the
    // current report, including when the condition reaches it through a named formula.
    internal static bool UsesSavedClock(ReportFormula source, ReportLayout layout) =>
        PrintGroupSelection.Dependencies(source, layout.Formulas, layout.Functions).Any(check =>
            check.Identifiers.Any(IsSavedClock) || check.Calls.Any(IsSavedClock));

    private static bool IsSavedClock(string name) => name is "modificationdate" or "modificationtime";

    // Use the row-preview interpreter when Crystal types or record-level scripts affect the result.
    // The print engine supplies values that depend on a page, summary or linked subreport.
    internal static Dictionary<ReportDefinition, HashSet<string>> Configure(ReportDefinition report, ReportLayout layout, bool savedRows)
    {
        var needsInterpreter = new Dictionary<ReportDefinition, HashSet<string>>();
        var visited = new HashSet<ReportDefinition>();
        Visit(report, layout);
        return needsInterpreter;

        void Visit(ReportDefinition definition, ReportLayout scope)
        {
            if (!visited.Add(definition)) return;
            definition.RecordSelectionFormula = scope.Selections.Record;
            definition.GroupSelectionFormula = scope.Selections.Group;
            var savedFilter = scope.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text;
            if (savedRows && !string.IsNullOrWhiteSpace(savedFilter))
                definition.RecordSelectionFormula = string.IsNullOrWhiteSpace(definition.RecordSelectionFormula)
                    ? savedFilter : $"({definition.RecordSelectionFormula}) And ({savedFilter})";
            var fields = definition.Fields.OfType<FormulaField>().Where(f => scope.Formulas.ContainsKey(f.Name)).ToArray();
            var scripts = scope.Scripts.Where(s => s.Kind == "Formula field").ToLookup(s => s.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields)
            {
                field.Syntax = scope.Formulas[field.Name].Basic ? FormulaSyntax.Basic : FormulaSyntax.Crystal;
                if (scripts[field.Name].FirstOrDefault() is { } script)
                {
                    field.ResultType = script.ResultType switch {
                        "Number" => "Float64", "Currency" => "Currency", "Boolean" => "Boolean", "String" => "String",
                        "Date" or "Time" or "DateTime" => "DateTime", _ => field.ResultType };
                    field.DateOnly = script.ResultType == "Date";
                }
            }
            bool NeedsRecordInterpreter(FormulaEngine.Check check, bool convertNulls = false, bool currencyResult = false)
            {
                if (PrintVariables.UsesRecord(check) || definition == report && PrintVariables.UsesPage(check)) return false;
                if (PrintVariables.UsesSelectionText(check) && definition != report && check.References.Any(r => r.Name.StartsWith('?'))) return false;
                if (PrintVariables.UsesSelectionText(check) || check.Identifiers.Any(t => t is "for" or "while" or "do" or "select" or "modificationdate" or "modificationtime") || check.Calls.Any(scope.Functions.ContainsKey)) return true;
                bool currency = currencyResult || check.Calls.Contains("ccur") || check.Identifiers.Any(t => t is "currency" or "currencyvar") ||
                    check.References.Any(r => r.Name.StartsWith('@') ? scope.Formulas.GetValueOrDefault(r.Name[1..])?.ResultKind == 2
                        : scope.Inputs?.Nulls?.Fields.GetValueOrDefault(r.Name.ToLowerInvariant()) == 2);
                // Linked parameters, summaries and page state acquire their values later.
                return check.Variables.Count == 0 &&
                    (currency || check.NumericPicture || check.ArrayOperation || convertNulls || check.Calls.Any(PrintParameters.IsBoundFunction) || check.Calls.Any(t => t is "date" or "time" or "datetime" or "cdate" or "ctime" or "cdatetime" or "datevalue" or "timevalue" or "datetimevalue")) &&
                    !check.Identifiers.Any(t => t is "whileprintingrecords" or "pagenumber" or "totalpagecount" or "pagenofm") &&
                    !check.References.Any(r => r.Summary != null || r.Name.StartsWith('#') || definition != report && r.Name.StartsWith('?'));
            }
            string selection = definition.RecordSelectionFormula ?? "";
            bool ConvertsNulls(FormulaField field) => !definition.ConvertDatabaseNulls && scope.Formulas[field.Name].DefaultValuesForNulls;
            if (scope.Functions.Count != 0 || fields.Any(f => ConvertsNulls(f) || f.ResultType == "Currency") || fields.Select(f => f.FormulaText).Append(selection).Any(text => InterpreterToken().Matches(text).Any(m => m.Groups[1].Success)))
            {
                var checks = FormulaEngine.CheckFormulas(fields.Select(f => scope.Formulas[f.Name]).ToArray(), functions: scope.Functions);
                var callers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                var interpret = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (checks[i].Variables.Count == 0 && NeedsRecordInterpreter(checks[i], ConvertsNulls(fields[i]), fields[i].ResultType == "Currency"))
                        interpret.Add(fields[i].Name);
                    foreach (var reference in checks[i].References.Where(r => r.Name.StartsWith('@')))
                    {
                        if (!callers.TryGetValue(reference.Name[1..], out var names)) callers.Add(reference.Name[1..], names = []);
                        names.Add(fields[i].Name);
                    }
                }
                var queue = new Queue<string>(interpret);
                while (queue.TryDequeue(out var name))
                    if (callers.TryGetValue(name, out var names))
                        foreach (string caller in names)
                            if (interpret.Add(caller)) queue.Enqueue(caller);
                if (selection.Length != 0)
                {
                    var filter = FormulaEngine.CheckFormulas([new(selection)], functions: scope.Functions)[0];
                    if (NeedsRecordInterpreter(filter))
                    {
                        string name = "RptStudioRecordSelection";
                        while (definition.Fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) name += "_";
                        definition.Fields.Add(new FormulaField { Name = name, FormulaText = selection, ResultType = "Boolean" });
                        definition.RecordSelectionFormula = "{@" + name + "}";
                        interpret.Add(name);
                    }
                }
                if (interpret.Count > 0) needsInterpreter.Add(definition, interpret);
            }
            foreach (var sub in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
                if (sub.Report != null && scope.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] ==
                    sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child) Visit(sub.Report, child.Layout);
        }
    }

    // Skip quoted literals, comments and field references before starting a WASM parser for print.
    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'\r\n])*'|\{[^}]*\}|(\[|\b(?:dim|redim|array|for|while|do|select|recordselection|groupselection|modificationdate|modificationtime|currencyvar|currency|(?:(?:has|includes)(?:lower|upper)bound|ccur|totext|cstr|c?date(?:time)?|c?time|date(?:time)?value|timevalue)(?=\s*\())\b)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InterpreterToken();

    internal static void FoldConstants(ReportDefinition report, ReportLayout layout, HashSet<string> names, DateOnly date,
        IReadOnlyDictionary<string, object?> parameters, bool selectionOnly = false)
    {
        if (names.Count == 0) return;
        var fields = report.Fields.OfType<FormulaField>().Where(f => names.Contains(f.Name)).ToArray();
        if (selectionOnly)
        {
            fields = fields.Where(f => PrintVariables.MayUseSelectionText(f.FormulaText)).ToArray();
            if (fields.Length == 0) return;
            var checks = FormulaEngine.CheckFormulas(fields.Select(f => layout.Formulas[f.Name]).ToArray(), functions: layout.Functions);
            fields = fields.Where((field, i) => PrintVariables.UsesSelectionText(checks[i]) && checks[i].References.Count == 0 &&
                checks[i].Variables.Count == 0 && !PrintVariables.UsesRecord(checks[i]) && !PrintVariables.UsesPage(checks[i]) &&
                !checks[i].Calls.Any(layout.Functions.ContainsKey)).ToArray();
        }
        if (fields.Length == 0) return;
        var row = JsonSerializer.SerializeToElement(parameters.ToDictionary(p => "?" + p.Key.TrimStart('?'), p => p.Value));
        var rules = fields.Select(f => new FormulaEngine.Rule(f.Name, layout.Formulas[f.Name])).ToList();
        var answers = FormulaEngine.EvaluateRows([row], layout.Formulas, rules, date, false, functions: layout.Functions, selections: layout.Selections, inputs: layout.Inputs)[0];
        foreach (var field in fields)
        {
            var answer = answers[field.Name];
            if (answer.Error != null) continue;
            string? literal = answer.Value.ValueKind switch {
                JsonValueKind.True => "True", JsonValueKind.False => "False", JsonValueKind.Number => answer.Value.GetRawText(),
                JsonValueKind.String when field.ResultType == "String" => "\"" + answer.Value.GetString()!.Replace("\"", "\"\"") + "\"",
                _ => null };
            if (literal == null) continue;
            field.FormulaText = literal;
            field.Syntax = FormulaSyntax.Crystal;
            if (selectionOnly) names.Remove(field.Name);
        }
    }
}
