using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;

namespace RptStudio.Printing;

// Whether a formula calculates with a text, which a file has where its column was a number once: {text} * 2, Sum({text}) or an If
// that gives the text beside a number. Crystal does not take such a formula. The print has a number for it (PrintNullGuards).
internal sealed class TextAsNumber(Func<string, TextAsNumber.Kind> type)
{
    internal enum Kind { Unknown, Number, Text }

    // These need a number.
    private static readonly HashSet<string> Calculations = new(StringComparer.OrdinalIgnoreCase)
        { "Abs", "Average", "Ceiling", "Fix", "Floor", "Int", "Remainder", "Round", "Sgn", "Sqr", "Sum", "Truncate" };
    // These have the type of what they read.
    private static readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase) { "Maximum", "Minimum", "Next", "NextValue", "Previous", "PreviousValue" };
    private static readonly HashSet<string> Numbers = new(StringComparer.OrdinalIgnoreCase)
        { "Asc", "AscW", "CCur", "CDbl", "Count", "DateDiff", "DatePart", "Day", "DistinctCount", "Hour", "InStr", "InStrRev", "Len", "Length", "Minute", "Month", "Second", "ToNumber", "Val", "WeekDay", "Year" };

    /// <summary>Whether the formula, or a part of it, has a text where it needs a number.</summary>
    internal bool Calculates(ParseTreeNode formula, bool number) => number && Of(formula) == Kind.Text || Calculates(formula);

    private bool Calculates(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        var children = node.ChildNodes;
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "-" or "*" or "/" or "\\" or "^" or "mod" => children.Any(child => Of(child) == Kind.Text),
                "and" or "or" or "not" or "xor" or "eqv" or "imp" or "&" => false,
                _ => Mixed(children)
            },
            CrystalFormulaGrammar.SelectExprRule => Mixed([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1))]),
            CrystalFormulaGrammar.FuncCallRule => Calculations.Contains(Function(node)) && Of(children[^1]) == Kind.Text,
            _ => false
        } || Mixed(WholeNumbers.Values(node)) || children.Any(Calculates);
    }

    private bool Mixed(IEnumerable<ParseTreeNode> values)
    {
        var kinds = values.Select(Of).ToHashSet();
        return kinds.Contains(Kind.Text) && kinds.Contains(Kind.Number);
    }

    private static string Function(ParseTreeNode call) => call.ChildNodes[0].FindTokenAndGetText() ?? "";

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
                : Reading.Contains(Function(node)) ? Of(node.ChildNodes[^1]) : Kind.Unknown,
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "-" or "*" or "/" or "\\" or "^" or "mod" => Kind.Number,
                "+" => First(node.ChildNodes),
                _ => Kind.Unknown
            },
            // The arguments of a call, a list or a range.
            _ => First(node.ChildNodes)
        };
    }

    private Kind First(IEnumerable<ParseTreeNode> nodes) => nodes.Select(Of).FirstOrDefault(kind => kind != Kind.Unknown);
}
