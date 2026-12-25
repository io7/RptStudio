using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine has a whole number for some functions and a decimal for the rest. An If gets the type of its first value
// there, and a comparison that of its left side, and each rounds a fraction on the other side: with b = 2.6,
// "If {a} > 0 Then Length({s}) Else {b}" was 3, and "Length({s}) < {b}" compared with 3. The converter knows this of a number
// that stands alone in an If. The formula engine calculates the others.
internal sealed class WholeNumbers(ReportLayout layout, ReportDefinition report)
{
    // Measured. Beside a total, the parts of a date are whole too.
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "Asc", "AscW", "CInt", "CLng", "Count", "DateDiff", "DatePart", "Day", "DayOfWeek", "DistinctCount", "Hour", "InStr", "InStrRev", "Len", "Length", "Minute", "Month",
        "PageNumber", "RecordNumber", "Second", "TotalPageCount", "WeekDay", "Year"
    };

    // These have the type of what they read.
    private static readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase) { "Maximum", "Minimum", "Next", "NextValue", "Previous", "PreviousValue" };

    private readonly Dictionary<string, bool> whole = new(StringComparer.OrdinalIgnoreCase), withoutFraction = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> columns = report.Fields.OfType<DatabaseField>().Where(f => f.DataType is "Int16" or "Int32").Select(f => f.TableName + "." + f.ColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the report engine has a whole number for {@formula} or {#running total}. A formula that would round there
    /// goes to the formula engine, and its value keeps the fraction.</summary>
    internal bool Has(string name) => name switch
    {
        ['@', .. var formula] => Ask(whole, formula, root => IsWhole(root) && !Rounds(root)),
        ['#', .. var total] => layout.RunningTotals.Any(t => t.Name.Equals(total, StringComparison.OrdinalIgnoreCase) && t.Function is "Count" or "DistinctCount"),
        _ => false
    };

    private bool Ask(Dictionary<string, bool> known, string name, Func<ParseTreeNode, bool> test)
    {
        if (known.TryGetValue(name, out bool answer)) return answer;
        // A formula that reads itself has no answer.
        known[name] = false;
        return known[name] = layout.Formulas.TryGetValue(name, out var formula) && Parse(formula) is { } root && test(root);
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
        return values.Count > 1 && TakesWhole(node, values) && !values.All(HasNoFraction) ||
            node.Term.Name == CrystalFormulaGrammar.SelectExprRule && IsWhole(node.ChildNodes[0]) && !node.ChildNodes[1].ChildNodes.All(ComparesWithoutFraction) || node.ChildNodes.Any(Rounds);
    }

    // Case 1, {field}, 5 To 7: each value beside the one that Select has, without the result at the end.
    private bool ComparesWithoutFraction(ParseTreeNode clause) => clause.ChildNodes.SkipLast(1).All(NoFraction);

    private bool NoFraction(ParseTreeNode test) => test.Token?.Terminal is KeyTerm ||
        (test.Term.Name is CrystalFormulaGrammar.CaseValueListRule or CrystalFormulaGrammar.CaseValueRule ? test.ChildNodes.All(NoFraction) : HasNoFraction(test));

    // Whether the first value makes the choice whole. The converter gives a number that stands alone the type of the others, but not in Choose.
    private bool TakesWhole(ParseTreeNode node, List<ParseTreeNode> values) =>
        IsWhole(values[0]) && (!IsNumber(values[0]) || node.Term.Name == CrystalFormulaGrammar.FuncCallRule && IsChoose(node) || values.All(HasNoFraction));

    private static bool IsChoose(ParseTreeNode node) => "Choose".Equals(node.ChildNodes[0].FindTokenAndGetText(), StringComparison.OrdinalIgnoreCase);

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
        if (PrintNullGuards.Reference(node) is { } name) return Has(name) || name[0] is not ('@' or '#' or '?') && columns.Contains(name);
        if (Values(node) is { Count: > 0 } values) return TakesWhole(node, values);
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.NumberTerm => !node.Token.Text.Contains('.'),
            CrystalFormulaGrammar.StmtListRule => IsWhole(children[^1]),
            CrystalFormulaGrammar.FuncCallRule => children[0].FindTokenAndGetText() is { } function &&
                (Functions.Contains(function) || Reading.Contains(function) && children[1].ChildNodes is [var read, ..] && IsWhole(read)),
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
        if (PrintNullGuards.Reference(node) is { } name) return name[0] == '@' ? Ask(withoutFraction, name[1..], HasNoFraction) : IsWhole(node);
        if (node.Term.Name == CrystalFormulaGrammar.StmtListRule) return HasNoFraction(node.ChildNodes[^1]);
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
