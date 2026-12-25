using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;

namespace RptStudio.Printing;

// Whether a formula may calculate with a text, which a file has where the column was a number once: {text} * 2, Sum({text}) or an If
// that gives the text beside a number. Crystal does not take such a formula, and the converter reads its texts as numbers. Where
// this class does not know what a function takes or gives, the answer is yes, and the formula prints as it did.
internal sealed class TextAsNumber(Func<string, TextAsNumber.Kind> type)
{
    internal enum Kind { Unknown, Number, Text }

    // These take a text and give one.
    private static readonly HashSet<string> Texts = new(StringComparer.OrdinalIgnoreCase)
    {
        "CStr", "GroupName", "LCase", "Left", "LowerCase", "LTrim", "Mid", "Picture", "ProperCase", "Replace", "ReplicateString", "Right", "RTrim", "StrReverse", "ToText", "Trim", "TrimLeft",
        "TrimRight", "UCase", "UpperCase"
    };
    // These take a text too, and give a number.
    private static readonly HashSet<string> Numbers = new(StringComparer.OrdinalIgnoreCase)
        { "Asc", "AscW", "CDbl", "Count", "DistinctCount", "InStr", "InStrRev", "Len", "Length", "StrCmp", "ToNumber", "Val" };
    // And these something else.
    private static readonly HashSet<string> Others = new(StringComparer.OrdinalIgnoreCase)
    {
        "CDate", "CDateTime", "CTime", "Date", "DateTime", "DateTimeValue", "DateValue", "HasValue", "IsDate", "IsDateTime", "IsNull", "IsNumeric", "IsTime", "NextIsNull", "NumericText",
        "PreviousIsNull", "Time", "TimeValue"
    };
    // These have the type of what they read.
    private static readonly HashSet<string> Reading = new(StringComparer.OrdinalIgnoreCase) { "Array", "Maximum", "Minimum", "Next", "NextValue", "Previous", "PreviousValue" };
    // These take a number, and give one or a text.
    private static readonly HashSet<string> Calculations = new(StringComparer.OrdinalIgnoreCase)
        { "Abs", "Average", "Ceiling", "Fix", "Floor", "Int", "Remainder", "Round", "RoundUp", "Sgn", "Sqr", "Sum", "Truncate" };
    private static readonly HashSet<string> Spelled = new(StringComparer.OrdinalIgnoreCase) { "Chr", "ChrW", "MonthName", "Space", "ToWords", "WeekdayName" };
    private static readonly HashSet<string> Choices = new(StringComparer.OrdinalIgnoreCase) { "Choose", "IIf", "Switch" };

    /// <summary>Whether the formula, or a part of it, may have a text where it needs a number.</summary>
    internal bool Calculates(ParseTreeNode formula, bool number) => number && Of(formula) == Kind.Text || Calculates(formula);

    /// <summary>Whether a part of the formula reads the number in a text.</summary>
    internal bool Reads(ParseTreeNode node) => node.Term.Name == CrystalFormulaGrammar.FuncCallRule &&
        Function(node).ToLowerInvariant() is "tonumber" or "cdbl" or "isnumeric" && Of(Argument(node)) == Kind.Text || node.ChildNodes.Any(Reads);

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
                _ => Mixed(children.Where(child => child.Token?.Terminal is not KeyTerm))
            },
            CrystalFormulaGrammar.SelectExprRule => Mixed([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1)).Where(test => test.Token?.Terminal is not KeyTerm)]),
            CrystalFormulaGrammar.FuncCallRule => !Texts.Contains(Function(node)) && !Numbers.Contains(Function(node)) && !Others.Contains(Function(node)) && !Reading.Contains(Function(node)) &&
                !Choices.Contains(Function(node)) && Of(Argument(node)) == Kind.Text,
            _ => false
        } || Mixed(WholeNumbers.Values(node)) || children.Any(Calculates);
    }

    // A text beside anything else.
    private bool Mixed(IEnumerable<ParseTreeNode> values) => values.Select(Of).Distinct().ToArray() is { Length: > 1 } kinds && kinds.Contains(Kind.Text);

    private static string Function(ParseTreeNode call) => call.ChildNodes[0].FindTokenAndGetText() ?? "";

    // The first argument, or the second of NthLargest(2, {field}).
    private static ParseTreeNode Argument(ParseTreeNode call)
    {
        if (call.ChildNodes[^1] is not { Term.Name: CrystalFormulaGrammar.ArgListRule, ChildNodes: [var first, ..] arguments }) return call.ChildNodes[^1];
        return arguments.Count > 1 && Function(call).StartsWith("Nth", StringComparison.OrdinalIgnoreCase) ? arguments[1] : first;
    }

    private Kind Of(ParseTreeNode node)
    {
        node = PrintNullGuards.Unwrap(node);
        if (PrintNullGuards.Reference(node) is { } name) return type(name);
        if (WholeNumbers.Values(node) is { Count: > 0 } values) return First(values);
        return node.Term.Name switch
        {
            CrystalFormulaGrammar.NumberTerm => Kind.Number,
            CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm => Kind.Text,
            CrystalFormulaGrammar.StmtListRule => Of(node.ChildNodes[^1]),
            CrystalFormulaGrammar.FuncCallRule => Function(node) is var function && (Texts.Contains(function) || Spelled.Contains(function)) ? Kind.Text
                : Numbers.Contains(function) || Calculations.Contains(function) ? Kind.Number
                : Reading.Contains(function) ? Of(Argument(node)) : Kind.Unknown,
            CrystalFormulaGrammar.ExprRule => PrintNullGuards.Operator(node) switch
            {
                "-" or "*" or "/" or "\\" or "^" or "mod" => Kind.Number,
                "&" => Kind.Text,
                "+" => First(node.ChildNodes),
                _ => Kind.Unknown
            },
            // A list, a range or a part of a text.
            _ => First(node.ChildNodes)
        };
    }

    private Kind First(IEnumerable<ParseTreeNode> nodes) => nodes.Select(Of).FirstOrDefault(kind => kind != Kind.Unknown);
}
