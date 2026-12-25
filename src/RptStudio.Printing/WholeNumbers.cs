using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine has a whole number for some functions and a decimal for the rest. An If gets the type of its first value
// there, and a comparison that of its left side, and each rounds a fraction on the other side: with b = 2.6,
// "If {a} > 0 Then Length({s}) Else {b}" was 3, and "Length({s}) < {b}" compared with 3. The converter knows this of a number
// that stands alone. The formula engine calculates the others.
internal sealed class WholeNumbers(IReadOnlyDictionary<string, ReportFormula> formulas)
{
    // Measured. Beside a total, the parts of a date are whole too.
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Asc", "AscW", "CInt", "CLng", "Count", "DateDiff", "DatePart", "Day", "DayOfWeek", "DistinctCount", "Hour", "InStr", "InStrRev", "Len", "Length", "Minute", "Month",
        "PageNumber", "RecordNumber", "Second", "TotalPageCount", "WeekDay", "Year"
    };

    private readonly Dictionary<string, bool> known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the report engine has a whole number for a formula with this name.</summary>
    internal bool Has(string name)
    {
        if (known.TryGetValue(name, out bool whole)) return whole;
        // A formula that reads itself is none.
        known[name] = false;
        return known[name] = formulas.TryGetValue(name, out var formula) && Parse(formula) is { } root && IsWhole(root);
    }

    /// <summary>Whether an If, IIf, Switch, Choose or Select rounds a value because its first one is whole.</summary>
    internal bool Rounds(ReportFormula formula) => Parse(formula) is { } root && Rounds(root);

    // The converter gets a Basic formula in Crystal syntax. One with variables goes to the formula engine.
    private static ParseTreeNode? Parse(ReportFormula formula) =>
        BasicFormulas.ForConverter(formula) is { Basic: false } written && ReportEngineFormulas.ParseForEither(written.Text) is { Root: { } root } tree && !tree.HasErrors() ? root : null;

    private bool Rounds(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        var values = Values(node);
        return values.Count > 1 && IsWhole(values[0]) && !IsNumber(values[0]) && !values.All(HasNoFraction) || node.ChildNodes.Any(Rounds);
    }

    // The values that a choice can give. An Else If is a value with values of its own.
    private static List<ParseTreeNode> Values(ParseTreeNode node)
    {
        var children = node.ChildNodes;
        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.IfExprRule: return [.. children.Skip(1)];
            case CrystalFormulaGrammar.SelectExprRule: return [.. children[1].ChildNodes.Select(clause => clause.ChildNodes[^1]), .. children.Skip(2)];
            case CrystalFormulaGrammar.FuncCallRule when children.Count == 2 && children[1].Term.Name == CrystalFormulaGrammar.ArgListRule:
                var arguments = children[1].ChildNodes;
                return children[0].FindTokenAndGetText()?.ToLowerInvariant() switch
                {
                    "iif" or "choose" => [.. arguments.Skip(1)],
                    "switch" => [.. arguments.Where((_, i) => i % 2 == 1)],
                    _ => []
                };
            default: return [];
        }
    }

    private bool IsWhole(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        var children = node.ChildNodes;
        if (PrintNullGuards.Reference(node) is { } name) return name[0] == '@' && Has(name[1..]);
        if (Values(node) is { Count: > 0 } values) return IsWhole(values[0]) && (!IsNumber(values[0]) || values.All(HasNoFraction));
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.NumberTerm => !node.Token.Text.Contains('.'),
            CrystalFormulaGrammar.StmtListRule => IsWhole(children[^1]),
            CrystalFormulaGrammar.FuncCallRule => Functions.Contains(children[0].FindTokenAndGetText() ?? ""),
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "\\" => true,
                "+" or "-" => children.Where(child => child.Token?.Terminal is not KeyTerm).All(IsWhole),
                _ => false
            },
            _ => children.Count == 0 && Functions.Contains(node.Token?.Text ?? "")
        };
    }

    private bool HasNoFraction(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        return Values(node) is { Count: > 0 } values ? values.All(HasNoFraction)
            : PrintNullGuards.Operator(node) is "*" or "-" or "+" ? node.ChildNodes.Where(child => child.Token?.Terminal is not KeyTerm).All(HasNoFraction)
            : IsWhole(node);
    }

    // A number that stands alone, also with a sign.
    private static bool IsNumber(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        return node.Term.Name == CrystalFormulaGrammar.NumberTerm || node.ChildNodes.Count == 2 && PrintNullGuards.Operator(node) is "-" or "+" && IsNumber(node.ChildNodes[1]);
    }
}
