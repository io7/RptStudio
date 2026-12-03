using System.Text.Json;
using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;

namespace RptStudio.Printing;

internal static class PrintParameters
{
    private static readonly Lazy<LanguageData> Language = new(() => new LanguageData(new CrystalFormulaGrammar()));

    internal static IReadOnlyList<RangePrompt> Apply(ReportDefinition report, RuntimeOverrides overrides,
        Dictionary<string, List<ParameterInterval>> ranges, JsonElement data, JsonElement edits = default)
    {
        var fields = report.Fields.OfType<ParameterField>().ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("parameters", out var parameters)) Read(parameters);
        if (edits.ValueKind != JsonValueKind.Undefined) Read(edits);
        if (ranges.Count == 0) return [];
        if (!string.IsNullOrWhiteSpace(report.GroupSelectionFormula))
            report.GroupSelectionFormula = Rewrite(report.GroupSelectionFormula, fields, ranges);
        foreach (var formula in report.Fields.OfType<FormulaField>().Where(f => f.Syntax == FormulaSyntax.Crystal))
            formula.FormulaText = Rewrite(formula.FormulaText, fields, ranges);
        foreach (var obj in report.Sections.SelectMany(s => s.Objects).Where(o => o.SuppressFormula != null))
            obj.SuppressFormula = Rewrite(obj.SuppressFormula!, fields, ranges);
        if (!string.IsNullOrWhiteSpace(report.RecordSelectionFormula))
            report.RecordSelectionFormula = Rewrite(report.RecordSelectionFormula, fields, ranges, name =>
            {
                if (fields.TryGetValue(name, out var field) && !ranges.ContainsKey(field.Name) &&
                    !overrides.Parameters.ContainsKey(field.Name) && string.IsNullOrEmpty(field.DefaultValue))
                    throw new ArgumentException($"Supply '{field.Name}' in preview data to apply this record selection.");
            });
        return ranges.Select(pair => new RangePrompt(fields[pair.Key].Name, fields[pair.Key].PromptText,
            ParameterInterval.Kind(fields[pair.Key]), pair.Value)).ToArray();

        void Read(JsonElement values)
        {
            if (values.ValueKind != JsonValueKind.Object) throw new ArgumentException("Supply print parameters as a JSON object.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in values.EnumerateObject())
            {
                if (!fields.TryGetValue(property.Name, out var field)) throw new ArgumentException($"Unknown print parameter '{property.Name}'.");
                if (!seen.Add(field.Name)) throw new ArgumentException($"Duplicate print parameter '{field.Name}'.");
                var v = property.Value;
                if (v.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    var items = v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToArray() : [v];
                    if (items.Length is 0 or > 128 || items.Any(i => i.ValueKind != JsonValueKind.Object))
                        throw new ArgumentException($"Supply one to 128 ranges for '{field.Name}'.");
                    ranges[field.Name] = items.Select(i => ParameterInterval.FromJson(field, i)).ToList();
                    overrides.Parameters.Remove(field.Name);
                }
                else
                {
                    if (ranges.ContainsKey(field.Name)) throw new ArgumentException($"Supply lower and upper bounds for '{field.Name}'.");
                    overrides.Parameters[field.Name] = v.ValueKind switch
                    {
                        JsonValueKind.String => v.GetString(),
                        JsonValueKind.Number => v.GetDecimal(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new ArgumentException($"Supply a value for '{field.Name}'.")
                    };
                }
            }
        }
    }

    // Rewrite only real parameter expressions in the parsed Crystal formula. Text, comments,
    // surrounding Boolean operators and predicates belonging to other fields keep their meaning.
    internal static string Rewrite(string formula, IReadOnlyDictionary<string, ParameterField> fields,
        IReadOnlyDictionary<string, List<ParameterInterval>> ranges, Action<string>? requireParameter = null)
    {
        if (!ranges.Keys.Any(n => formula.Contains("{?" + n + "}", StringComparison.OrdinalIgnoreCase))) return formula;
        var tree = new Parser(Language.Value).Parse(formula);
        if (tree.Root == null || tree.HasErrors()) throw new ArgumentException("The formula using a range could not be parsed.");
        if (requireParameter != null)
            foreach (var token in tree.Tokens.Where(t => t.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && t.Text.StartsWith("{?", StringComparison.Ordinal)))
                requireParameter(token.Text[2..^1]);
        var changes = new List<(int Start, int Length, string Expression)>();
        Visit(tree.Root);
        foreach (var change in changes.OrderByDescending(c => c.Start))
            formula = formula.Remove(change.Start, change.Length).Insert(change.Start, change.Expression);
        return formula;

        void Visit(ParseTreeNode node)
        {
            var children = node.ChildNodes;
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && children.Count == 3)
            {
                var op = children[1].FindTokenAndGetText()?.ToLowerInvariant();
                var value = children[0];
                var param = Parameter(children[2]);
                if (param == null && op is "=" or "<>") { param = Parameter(children[0]); value = children[2]; }
                if (param != null && (op is "=" or "<>" or "in") && Parameter(value) == null)
                {
                    // Taking the operand's original span preserves function calls and parentheses.
                    var operand = "(" + formula.Substring(value.Span.Location.Position, value.Span.Length) + ")";
                    if (HasRange(value))
                        throw new ArgumentException("Comparing two print ranges is unsupported.");
                    string matches = "(" + string.Join(" Or ", ranges[param].Select(r => r.Contains(operand, fields[param]))) + ")";
                    Replace(node, op == "<>" ? "(Not " + matches + ")" : matches);
                    return;
                }
            }
            if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && children.Count == 2 &&
                Parameter(children[1]) is { } argument && ranges[argument] is [var range])
            {
                string function = children[0].FindTokenAndGetText().ToLowerInvariant();
                if (function is "minimum" or "maximum")
                {
                    string? endpoint = function == "minimum" ? range.Lower : range.Upper;
                    if (endpoint == null) throw new ArgumentException($"'{argument}' has no bound for {function}.");
                    Replace(node, ParameterInterval.Literal(fields[argument], endpoint));
                    return;
                }
            }
            if (node.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm && Parameter(node) is { } unhandled)
                throw new ArgumentException($"The formula uses '{unhandled}' outside a supported range comparison.");
            foreach (var child in children) Visit(child);
        }

        bool HasRange(ParseTreeNode node) => node.Token != null ? Parameter(node) != null : node.ChildNodes.Any(HasRange);

        string? Parameter(ParseTreeNode node)
        {
            while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
            var token = node.Token;
            if (token?.Terminal.Name != CrystalFormulaGrammar.FieldRefTerm ||
                !token.Text.StartsWith("{?", StringComparison.Ordinal)) return null;
            string name = token.Text[2..^1];
            return ranges.ContainsKey(name) ? name : null;
        }

        void Replace(ParseTreeNode n, string replacement) => changes.Add((n.Span.Location.Position, n.Span.Length, replacement));
    }
}
