using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine subtracts and adds numbers only. To it, a date and a time are both a date and time. In Crystal two times
// differ by seconds and two dates by days, and a date or a time with a number of them is another one.
internal static class ReportEngineTimes
{
    private const int Number = 1, Date = 4, Time = TimeValues.Kind, DateTime = 6;

    internal static bool MayCalculate(string formula, FormulaInputs inputs) =>
        (formula.AsSpan().ContainsAny('+', '-', '&') || formula.Contains("ToText", StringComparison.OrdinalIgnoreCase) || formula.Contains("CStr", StringComparison.OrdinalIgnoreCase)) &&
        (inputs.Types.Values.Any(kind => kind is Date or Time or DateTime) || formula.Contains("time", StringComparison.OrdinalIgnoreCase) || formula.Contains("date", StringComparison.OrdinalIgnoreCase));

    /// <summary>The dates and times in this step that become a text without a format, each with the function that writes it as Crystal does.
    /// The report engine would write a date before a time and midnight after a date.</summary>
    internal static (ParseTreeNode Value, string Function)[] Texts(ParseTreeNode node, FormulaInputs inputs)
    {
        ParseTreeNode[] values = (node.Term.Name, node.ChildNodes) switch
        {
            (CrystalFormulaGrammar.ExprRule, [var left, var sign, var right]) when sign.FindTokenAndGetText() == "&" => [left, right],
            (CrystalFormulaGrammar.FuncCallRule, [var name, { ChildNodes: [var only] }]) when name.FindTokenAndGetText()?.ToLowerInvariant() is "totext" or "cstr" => [only],
            _ => []
        };
        return [.. values.Select(value => (value, Kind(value, inputs) switch { Date => "DateText", Time => "TimeText", DateTime => "DateTimeText", _ => "" })).Where(text => text.Item2 != "")];
    }

    /// <summary>What to write before, between and after the two sides of a sum or a difference. Null when neither is a date or a time.</summary>
    internal static (string Open, string Between, string Close)? Calculation(ParseTreeNode left, string sign, ParseTreeNode right, FormulaInputs inputs)
    {
        if (sign is not ("+" or "-")) return null;
        int from = Kind(left, inputs), other = Kind(right, inputs);
        // DateDiff counts from its first date to its second.
        if (sign == "-" && from is Date or Time or DateTime && other is Date or Time or DateTime && (from == Time) == (other == Time))
            return from == Time ? ("(-DateDiff(\"s\", (", "), (", ")))")
                : from == Date && other == Date ? ("(-DateDiff(\"d\", (", "), (", ")))")
                : ("(-DateDiff(\"s\", (", "), (", ")) / 86400)");
        if (from == Number && sign == "+") return other switch
        {
            Time => ("TimeValue(DateAdd(\"s\", Fix(", "), (", ")))"),
            Date => ("DateAdd(\"d\", Fix(", "), (", "))"),
            DateTime => ("DateAdd(\"s\", Round(86400 * (", ")), (", "))"),
            _ => null
        };
        if (other != Number) return null;
        // Both engines leave out a part of a second, and of a day in a date.
        return from switch
        {
            Time => ("TimeValue(DateAddSeconds((", $"), {sign}Fix(", ")))"),
            Date => ("DateAddDays((", $"), {sign}Fix(", "))"),
            DateTime => ("DateAddSeconds((", $"), {sign}Round(86400 * (", ")))"),
            _ => null
        };
    }

    // The kind of a value as ReportScripts.ResultKind has it, and 0 when the text does not show it.
    private static int Kind(ParseTreeNode node, FormulaInputs inputs)
    {
        while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
        var parts = node.ChildNodes;
        switch (node.Term.Name)
        {
            case CrystalFormulaGrammar.NumberTerm: return Number;
            case CrystalFormulaGrammar.FieldRefTerm:
                return inputs.Types.GetValueOrDefault(node.Token!.Text[1..^1].ToLowerInvariant()) is var kind && kind == 2 ? Number : kind;
            case CrystalFormulaGrammar.IdentTerm:
                return node.Token!.Text.ToLowerInvariant() switch
                {
                    "currentdate" or "today" or "printdate" or "datadate" or "modificationdate" => Date,
                    "currenttime" or "printtime" or "datatime" or "modificationtime" => Time,
                    "currentdatetime" => DateTime,
                    _ => 0
                };
            case CrystalFormulaGrammar.FuncCallRule:
                return parts[0].FindTokenAndGetText()?.ToLowerInvariant() switch
                {
                    "date" or "cdate" or "datevalue" or "dateserial" => Date,
                    "time" or "ctime" or "timevalue" or "timeserial" => Time,
                    "datetime" or "cdatetime" or "datetimevalue" => DateTime,
                    "minimum" or "maximum" when Fields(node).FirstOrDefault() is { } field => Kind(field, inputs),
                    "hour" or "minute" or "second" or "year" or "month" or "day" or "datediff" => Number,
                    _ => 0
                };
            case CrystalFormulaGrammar.ExprRule when parts.Count == 2: return parts[0].FindTokenAndGetText() == "-" ? Kind(parts[1], inputs) : 0;
            case CrystalFormulaGrammar.ExprRule when parts.Count == 3:
                string sign = parts[1].FindTokenAndGetText() ?? "";
                if (sign is "*" or "/") return Number;
                if (sign is not ("+" or "-")) return 0;
                int left = Kind(parts[0], inputs), right = Kind(parts[2], inputs);
                return right == Number ? left : sign == "+" && left == Number ? right : sign == "-" && left is Date or Time or DateTime && right is Date or Time or DateTime ? Number : 0;
            default: return 0;
        }
    }

    private static IEnumerable<ParseTreeNode> Fields(ParseTreeNode node) => node.Term.Name == CrystalFormulaGrammar.FieldRefTerm ? [node] : node.ChildNodes.SelectMany(Fields);
}
