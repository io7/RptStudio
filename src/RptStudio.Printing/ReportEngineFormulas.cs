using System.Text;
using System.Text.RegularExpressions;
using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine still evaluates a formula that reads a summary, a parent link or an unanswered parameter.
// Write its text comparisons and percentages so that they mean there what they mean in the formula engine.
internal static partial class ReportEngineFormulas
{
    // A record selection that only its comparisons, divisions or text positions send to the formula engine.
    internal const string ComparedSelection = "RptStudioComparedSelection";

    // An unanswered parameter lets every record through, as the converter's own filter does. The formula engine
    // would select none, so give the selection back to the report engine.
    internal static void RestoreUnansweredSelection(ReportDefinition report, ReportLayout layout, IReadOnlySet<string>? interpreted, Func<ParameterField, bool> answered)
    {
        if (report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.StartsWith(ComparedSelection, StringComparison.Ordinal) &&
            interpreted?.Contains(f.Name) == true) is not { } helper || interpreted is not HashSet<string> names) return;
        var open = report.Fields.OfType<ParameterField>().Where(p => !answered(p)).Select(p => "?" + p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (open.Count == 0 || !PrintGroupSelection.Dependencies(new(helper.FormulaText), layout.Formulas, layout.Functions)
            .Any(check => check.References.Any(r => open.Contains(r.Name)))) return;
        report.Fields.Remove(helper);
        names.Remove(helper.Name);
        report.RecordSelectionFormula = report.RecordSelectionFormula!.Replace("{@" + helper.Name + "}",
            "(" + Write(helper.FormulaText, layout.Inputs) + ")", StringComparison.Ordinal);
    }

    // A Basic formula is a list of statements around expressions that both syntaxes write alike.
    internal static string WriteBasic(string formula, FormulaInputs? inputs)
    {
        var result = new StringBuilder();
        int from = 0;
        foreach (var mark in BasicStatement().Matches(formula).Where(m => m.Groups[1].Success))
        {
            result.Append(Write(formula[from..mark.Index], inputs)).Append(mark.Value);
            from = mark.Index + mark.Length;
        }
        return result.Append(Write(formula[from..], inputs)).ToString();
    }

    // Skip quoted literals and field references. A comment runs to the end of its line.
    [GeneratedRegex("""
        "(?:""|[^"])*"|\{[^}]*\}|('[^\r\n]*|[\r\n:]+|\b(?:rem\b[^\r\n]*|(?:else|end)?\s*if|then|else|select\s+case|end\s+select|case|formula\s*=))
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex BasicStatement();

    internal static string Write(string formula, FormulaInputs? inputs)
    {
        if (inputs == null || !PrintScripts.MayNeedOperations(formula)) return formula;
        // The converter's grammar has no percent operator. It binds as tightly as a product, so parse it as one.
        var percents = PrintScripts.PercentSigns(formula).ToHashSet();
        var tree = CrystalExpressions.Parse(percents.Count == 0 ? formula : string.Concat(formula.Select((c, i) => percents.Contains(i) ? '*' : c)));
        if (tree.Root == null || tree.HasErrors()) return formula;
        var before = new SortedDictionary<int, string>();
        var after = new SortedDictionary<int, string>();
        var replaced = new Dictionary<int, (int Length, string Text)>();
        Visit(tree.Root);
        if (before.Count == 0) return formula;
        var result = new StringBuilder();
        for (int i = 0; i <= formula.Length; i++)
        {
            result.Append(after.GetValueOrDefault(i)).Append(before.GetValueOrDefault(i));
            if (replaced.TryGetValue(i, out var other)) { result.Append(other.Text); i += other.Length - 1; }
            else if (i < formula.Length) result.Append(formula[i]);
        }
        return result.ToString();

        void Visit(ParseTreeNode node)
        {
            var children = node.ChildNodes;
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && children.Count >= 3)
            {
                string op = children[1].FindTokenAndGetText()?.ToLowerInvariant() ?? "";
                if (op is "=" or "<>" or "<" or ">" or "<=" or ">=" && children.Count == 3) Compare([children[0], children[2]]);
                else if (op == "in") Compare([children[0], .. children.Skip(2).SelectMany(Values)]);
                else if (op == "*" && percents.Contains(children[1].Span.Location.Position))
                {
                    // Outer brackets open before inner ones and close after them.
                    int start = children[0].Span.Location.Position, end = children[2].Span.EndPosition;
                    before[start] = before.GetValueOrDefault(start) + "(100 * (";
                    replaced[children[1].Span.Location.Position] = (children[1].Span.Length, ") / (");
                    foreach (var child in children) Visit(child);
                    after[end] = after.GetValueOrDefault(end) + "))";
                    return;
                }
            }
            else if (node.Term.Name == CrystalFormulaGrammar.SelectExprRule && children.Count >= 2)
                Compare([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1)).SelectMany(Values)]);
            foreach (var child in children) Visit(child);
        }

        static IEnumerable<ParseTreeNode> Values(ParseTreeNode node) =>
            node.Term.Name is CrystalFormulaGrammar.CaseValueListRule or CrystalFormulaGrammar.CaseValueRule ? node.ChildNodes.SelectMany(Values) : [node];

        // The converter ignores case and trailing spaces once it knows that a side is text. It cannot tell that a field
        // or a parameter is, and RTrim shows it. A bare field against "" keeps its own rule for a null.
        void Compare(ParseTreeNode[] operands)
        {
            var sides = operands.Select(Unwrap).ToArray();
            if (sides.Any(s => s.Token?.Terminal.Name is CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm && s.Token.ValueString.Length == 0)) return;
            var references = sides.Where(s => s.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm).Select(s => s.Token)
                .Select(t => (Token: t, Kind: inputs.Types.GetValueOrDefault(t.Text[1..^1].ToLowerInvariant()))).ToArray();
            // A list or a range parameter is bound later, and its comparison is written then.
            if (references.Any(r => r.Token.Text.StartsWith("{?", StringComparison.Ordinal) && r.Kind is not (0 or 7))) return;
            foreach (var (token, _) in references.Where(r => r.Kind == 7))
            {
                int start = token.Location.Position, end = start + token.Length;
                before[start] = before.GetValueOrDefault(start) + "RTrim(";
                after[end] = ")" + after.GetValueOrDefault(end);
            }
        }

        static ParseTreeNode Unwrap(ParseTreeNode node)
        {
            while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
            return node;
        }
    }
}
