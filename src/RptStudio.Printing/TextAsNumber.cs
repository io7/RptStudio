using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;

namespace RptStudio.Printing;

// Finds the text columns that stand where a formula needs a number: {text} * 2, Sum({text}) or an If that gives the text beside a
// number. Crystal does not take such a formula. A file has one where the column was a number once.
internal sealed class TextAsNumber(Func<string, TextAsNumber.Kind> type)
{
    internal enum Kind { Unknown, Number, Text }

    // These need a number.
    private static readonly HashSet<string> Calculations = new(StringComparer.OrdinalIgnoreCase)
        { "Abs", "Average", "Ceiling", "Fix", "Floor", "Int", "MRound", "Remainder", "Round", "RoundUp", "Sgn", "Sqr", "Sum", "Truncate" };
    private static readonly HashSet<string> Texts = new(StringComparer.OrdinalIgnoreCase) { "Chr", "ChrW", "MonthName", "Space", "ToWords", "WeekdayName" };
    // These have the type of what they read.
    private static readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase) { "Maximum", "Minimum", "Next", "NextValue", "Previous", "PreviousValue" };
    private static readonly HashSet<string> Numbers = new(StringComparer.OrdinalIgnoreCase)
        { "Asc", "AscW", "CCur", "CDbl", "Count", "DateDiff", "DatePart", "Day", "DistinctCount", "Hour", "InStr", "InStrRev", "Len", "Length", "Minute", "Month", "Second", "ToNumber", "Val", "WeekDay", "Year" };

    /// <summary>The columns, or parts of them. With <paramref name="number"/>, the formula itself is a number.</summary>
    internal ParseTreeNode[] Find(ParseTreeNode formula, bool number) => [.. (number ? Columns(formula) : []).Concat(Find(formula)).Distinct()];

    private IEnumerable<ParseTreeNode> Find(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        var children = node.ChildNodes;
        IEnumerable<ParseTreeNode> found = node.Term.Name switch
        {
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "-" or "*" or "/" or "\\" or "^" or "mod" => children.SelectMany(Columns),
                "and" or "or" or "not" or "xor" or "eqv" or "imp" or "&" => [],
                _ => Mixed(children)
            },
            CrystalFormulaGrammar.SelectExprRule => Mixed([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1))]),
            CrystalFormulaGrammar.FuncCallRule when Calculations.Contains(Function(node)) || Texts.Contains(Function(node)) => Columns(Argument(node)),
            _ => []
        };
        return found.Concat(Mixed(WholeNumbers.Values(node))).Concat(children.SelectMany(Find));
    }

    private IEnumerable<ParseTreeNode> Mixed(IReadOnlyCollection<ParseTreeNode> values) => values.Any(value => Of(value) == Kind.Number) ? values.SelectMany(Columns) : [];

    private static string Function(ParseTreeNode call) => call.ChildNodes[0].FindTokenAndGetText() ?? "";

    // The first argument, or the call itself where it has none.
    private static ParseTreeNode Argument(ParseTreeNode call) =>
        call.ChildNodes[^1] is { Term.Name: CrystalFormulaGrammar.ArgListRule, ChildNodes: [var first, ..] } ? first : call.ChildNodes[^1];

    // The text columns that give a node its value.
    private IEnumerable<ParseTreeNode> Columns(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        if (PrintNullGuards.Reference(node) is { } name) return name[0] is not ('@' or '?' or '#') && type(name) == Kind.Text ? [node] : [];
        if (WholeNumbers.Values(node) is { Count: > 0 } values) return values.SelectMany(Columns);
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.StmtListRule => Columns(node.ChildNodes[^1]),
            CrystalFormulaGrammar.SliceExprRule or CrystalFormulaGrammar.ArrayIndexExprRule => Columns(node.ChildNodes[0]).Any() ? [node] : [],
            CrystalFormulaGrammar.FuncCallRule => Reading.Contains(Function(node)) ? Columns(Argument(node)) : [],
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) == "+" ? node.ChildNodes.SelectMany(Columns) : [],
            // A list or a range.
            _ => node.ChildNodes.SelectMany(Columns)
        };
    }

    private Kind Of(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        if (PrintNullGuards.Reference(node) is { } name) return type(name);
        if (WholeNumbers.Values(node) is { Count: > 0 } values) return First(values);
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.NumberTerm => Kind.Number,
            CrystalFormulaGrammar.StmtListRule => Of(node.ChildNodes[^1]),
            CrystalFormulaGrammar.FuncCallRule => Numbers.Contains(Function(node)) || Calculations.Contains(Function(node)) ? Kind.Number
                : Reading.Contains(Function(node)) ? Of(Argument(node)) : Kind.Unknown,
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "-" or "*" or "/" or "\\" or "^" or "mod" => Kind.Number,
                "+" => First(node.ChildNodes),
                _ => Kind.Unknown
            },
            _ => First(node.ChildNodes)
        };
    }

    private Kind First(IEnumerable<ParseTreeNode> nodes) => nodes.Select(Of).FirstOrDefault(kind => kind != Kind.Unknown);
}
