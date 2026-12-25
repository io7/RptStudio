using System.Text;
using System.Text.RegularExpressions;
using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine still evaluates a formula that reads a summary, a parent link or an unanswered parameter.
// Write its text comparisons, percentages and calculations with times so that they mean there what they mean in the formula engine.
internal static partial class ReportEngineFormulas
{
    // A record selection that only its comparisons, divisions or text positions send to the formula engine.
    internal const string ComparedSelection = "RptStudioComparedSelection";
    // One that the report engine cannot apply (ConvertedSelection).
    internal const string LostSelection = "RptStudioLostSelection";
    // One that the report engine applies. The formula engine looks for a division by zero in it.
    internal const string DividedSelection = "RptStudioDividedSelection";

    // An unanswered parameter lets every record through, as the converter's own filter does. The formula engine would
    // select none, so give the comparisons that read one back to the report engine. It then divides for no record.
    internal static void RestoreUnanswered(ReportDefinition report, ReportLayout layout, PrintScripts.RecordFormulaNames? names, Func<ParameterField, bool> answered)
    {
        if (names == null || names.Compared.Count + names.Divided.Count == 0) return;
        var open = report.Fields.OfType<ParameterField>().Where(p => !answered(p)).Select(p => "?" + p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (open.Count == 0) return;
        foreach (var field in report.Fields.OfType<FormulaField>().Where(f => names.Compared.Contains(f.Name) ||
            names.Divided.Contains(f.Name) && !layout.Formulas.ContainsKey(f.Name)).ToArray())
        {
            var source = layout.Formulas.GetValueOrDefault(field.Name) ?? new(field.FormulaText);
            if (!PrintGroupSelection.Dependencies(source, layout.Formulas, layout.Functions).Any(check => check.References.Any(r => open.Contains(r.Name)))) continue;
            if (names.Divided.Remove(field.Name))
            {
                report.Fields.Remove(field);
                continue;
            }
            names.Remove(field.Name);
            // The report engine cannot apply it, so it lets every record through without a filter.
            if (field.Name == names.LostSelection)
            {
                report.Fields.Remove(field);
                report.RecordSelectionFormula = null;
                continue;
            }
            field.FormulaText = field.Syntax == FormulaSyntax.Basic ? WriteBasic(field.FormulaText, layout.Inputs) : Write(field.FormulaText, layout.Inputs);
            if (field.Name != names.ComparedSelection) continue;
            report.Fields.Remove(field);
            // A comment can end the text.
            report.RecordSelectionFormula = report.RecordSelectionFormula!.Replace("{@" + field.Name + "}", "(" + field.FormulaText + "\n)", StringComparison.Ordinal);
        }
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

    // Skip quoted literals, field references and dates. A comment runs to the end of its line.
    [GeneratedRegex("""
        "(?:""|[^"])*"|\{[^}]*\}|\#[^#\r\n]*\#|('[^\r\n]*|[\r\n:]+|\b(?:rem\b[^\r\n]*|formula\s*=|(?:(?:else|end)?\s*if|then|else|select\s+case|end\s+select|case)\b))
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex BasicStatement();

    internal static bool CanRead(string formula) => !Parse(formula, out _).HasErrors();

    /// <summary>Whether the text adds to a date or a time, or subtracts from one. The report engine cannot do it as written.</summary>
    internal static bool CalculatesTime(string formula, FormulaInputs? inputs)
    {
        return inputs != null && ReportEngineTimes.MayCalculate(formula, inputs) && Parse(formula, out _) is { Root: { } root } tree && !tree.HasErrors() && ReportEngineTimes.Calculates(root, inputs);
    }

    // The converter's grammar has no percent operator. It binds as tightly as a product, so parse it as one.
    private static ParseTree Parse(string formula, out HashSet<int> percents)
    {
        var signs = percents = PrintScripts.PercentSigns(formula).ToHashSet();
        return CrystalExpressions.Parse(signs.Count == 0 ? formula : string.Concat(formula.Select((c, i) => signs.Contains(i) ? '*' : c)));
    }

    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'\r\n])*'|\{[^}]*\}|[()]""", RegexOptions.CultureInvariant)]
    private static partial Regex Bracket();

    // A node starts after its own opening brackets and ends before its closing ones. Take in those that the part lacks.
    private static (int Start, int End) Balanced(string formula, int start, int end)
    {
        int open = 0;
        foreach (var bracket in Bracket().Matches(formula[start..end]).Where(m => m.Value is "(" or ")"))
            if (bracket.Value == "(") open++;
            else if (open > 0) open--;
            else start = formula.LastIndexOf('(', start - 1);
        for (; open > 0; open--) end = formula.IndexOf(')', end) + 1;
        return (start, end);
    }

    /// <summary>A condition that a null does not meet. The report engine takes a null as less than any value, and Crystal ends the
    /// formula at the first null that it reads, from left to right.</summary>
    internal static string WithoutNulls(string condition)
    {
        var tree = Parse(condition, out _);
        if (tree.Root == null || tree.HasErrors()) return condition;
        bool guarded = false;
        string written = When(tree.Root, true);
        return guarded ? written : condition;

        // The part has this answer, and no null came before it.
        string When(ParseTreeNode node, bool answer)
        {
            node = Unwrap(node);
            var parts = node.ChildNodes;
            string name = node.Term.Name == CrystalFormulaGrammar.ExprRule && parts.Count > 1 ? parts[^2].FindTokenAndGetText()?.ToLowerInvariant() ?? "" : "";
            if (parts.Count == 2 && name == "not") return When(parts[1], !answer);
            if (parts.Count == 3 && name is "and" or "or")
                return name == "and" == answer ? $"({When(parts[0], answer)} And {When(parts[2], answer)})"
                    : $"({When(parts[0], answer)} Or ({When(parts[0], !answer)} And {When(parts[2], answer)}))";
            if (node.Term.Name == CrystalFormulaGrammar.IfExprRule && parts.Count is 2 or 3)
                return $"(({When(parts[0], true)} And {When(parts[1], answer)}) Or ({When(parts[0], false)} And {(parts.Count == 3 ? When(parts[2], answer) : answer ? "False" : "True")}))";
            var reads = Reads(node).Distinct().ToArray();
            guarded |= reads.Length > 0;
            return $"({string.Concat(reads.Select(read => $"Not IsNull({read}) And "))}{(answer ? "" : "Not ")}({Text(node)}))";
        }

        string Text(ParseTreeNode node)
        {
            var (start, end) = Balanced(condition, node.Span.Location.Position, node.Span.EndPosition);
            return condition[start..end];
        }

        // What the part reads of its own record, and the summaries that have no value when every record has a null.
        IEnumerable<string> Reads(ParseTreeNode node)
        {
            if (node.Term.Name == CrystalFormulaGrammar.FieldRefTerm)
                return node.Token!.Text is var field && !field.StartsWith("{?", StringComparison.Ordinal) && !field.StartsWith("{#", StringComparison.Ordinal) ? [field] : [];
            if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule)
            {
                string name = node.ChildNodes[0].FindTokenAndGetText() ?? "";
                if (OtherRecords().IsMatch(name)) return [];
                if (ValueOfRecords().IsMatch(name) && node.ChildNodes[^1].ChildNodes is [var first, ..] && Unwrap(first).Term.Name == CrystalFormulaGrammar.FieldRefTerm) return [Text(node)];
            }
            return node.ChildNodes.SelectMany(Reads);
        }
    }

    // These ask for a null themselves, or read other records. A count is 0 when there is nothing to count.
    [GeneratedRegex("^(?:isnull|hasvalue|(?:previous|next)(?:isnull)?|(?:distinct)?count|(?:population)?(?:stddev|variance)|median|mode|nth.*|pthpercentile|correlation|covariance|weightedaverage|percentof.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherRecords();

    [GeneratedRegex("^(?:minimum|maximum|sum|average)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ValueOfRecords();

    internal static string Write(string formula, FormulaInputs? inputs)
    {
        formula = PrintTimeFunctions.WithDates(formula);
        if (inputs == null || !PrintScripts.MayNeedOperations(formula) && !ReportEngineTimes.MayCalculate(formula, inputs)) return formula;
        var tree = Parse(formula, out var percents);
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
                if (op is "<" or ">" or "<=" or ">=" || op is "=" or "<>" && !IsLiteral(children[0]) && !IsLiteral(children[2])) Compare([children[0], children[2]]);
                // Text In text looks for a part of it, and there a space counts.
                else if (op == "in" && (children.Count > 3 || children[2].Term.Name == CrystalFormulaGrammar.CaseValueListRule || Unwrap(children[2]).Term.Name == CrystalFormulaGrammar.ArrayLitRule))
                    Compare([children[0], .. children.Skip(2).SelectMany(Values)]);
                else if (op == "*" && percents.Contains(children[1].Span.Location.Position))
                {
                    // Outer brackets open before inner ones and close after them.
                    int start = Balanced(children[0].Span.Location.Position, children[1].Span.Location.Position).Start, end = children[2].Span.EndPosition;
                    before[start] = before.GetValueOrDefault(start) + "(100 * (";
                    replaced[children[1].Span.Location.Position] = (children[1].Span.Length, ") / (");
                    foreach (var child in children) Visit(child);
                    after[end] = after.GetValueOrDefault(end) + "))";
                    return;
                }
                else if (ReportEngineTimes.Calculation(children[0], op, children[2], inputs) is { } function)
                {
                    int sign = children[1].Span.Location.Position, start = Balanced(children[0].Span.Location.Position, sign).Start,
                        end = Balanced(children[1].Span.EndPosition, children[2].Span.EndPosition).End;
                    before[start] = before.GetValueOrDefault(start) + function + "((";
                    replaced[sign] = (children[1].Span.Length, "), (");
                    foreach (var child in children) Visit(child);
                    after[end] = after.GetValueOrDefault(end) + "))";
                    return;
                }
            }
            else if (node.Term.Name == CrystalFormulaGrammar.SelectExprRule && children.Count >= 2)
                Compare([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1)).SelectMany(Values)]);
            var ends = new List<int>();
            foreach (var (value, function) in ReportEngineTimes.Texts(node, inputs))
            {
                // The text of a side starts after the sign or the opening bracket of the call, and on the left where its own brackets open.
                int start = value == children[0] ? Balanced(value.Span.Location.Position, children[1].Span.Location.Position).Start
                    : children.Count == 3 ? children[1].Span.EndPosition : formula.IndexOf('(', children[0].Span.EndPosition) + 1;
                before[start] = before.GetValueOrDefault(start) + function + "(";
                ends.Add(Balanced(start, value.Span.EndPosition).End);
            }
            foreach (var child in children) Visit(child);
            foreach (int end in ends) after[end] = after.GetValueOrDefault(end) + ")";
        }

        static IEnumerable<ParseTreeNode> Values(ParseTreeNode node) =>
            node.Term.Name is CrystalFormulaGrammar.CaseValueListRule or CrystalFormulaGrammar.CaseValueRule ? node.ChildNodes.SelectMany(Values) : [node];

        // The converter ignores case and trailing spaces once it knows that a side is text. It cannot tell that a field
        // or a parameter is, and RTrim shows it. In a formula that calculates, it reads every text field as a number unless
        // the formula joins a text. It handles equality with a literal, and its rule for a null, itself.
        void Compare(ParseTreeNode[] operands)
        {
            var sides = operands.Select(Unwrap).ToArray();
            var references = sides.Where(s => s.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm).Select(s => s.Token)
                .Select(t => (Token: t, Kind: inputs.Types.GetValueOrDefault(t.Text[1..^1].ToLowerInvariant()))).ToArray();
            // A list or a range parameter is bound later, and its comparison is written then.
            if (references.Any(r => r.Token.Text.StartsWith("{?", StringComparison.Ordinal) && r.Kind is not (0 or 7))) return;
            foreach (var (token, _) in references.Where(r => r.Kind == 7))
            {
                int start = token.Location.Position, end = start + token.Length;
                before[start] = before.GetValueOrDefault(start) + "RTrim(";
                after[end] = " & \"\")" + after.GetValueOrDefault(end);
            }
        }

        (int Start, int End) Balanced(int start, int end) => ReportEngineFormulas.Balanced(formula, start, end);

        static bool IsLiteral(ParseTreeNode node) => Unwrap(node).Token?.Terminal.Name is CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm;
    }

    internal static ParseTreeNode Unwrap(ParseTreeNode node)
    {
        while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
        return node;
    }
}
