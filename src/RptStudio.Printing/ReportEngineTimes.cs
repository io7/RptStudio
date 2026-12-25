using System.Globalization;
using System.Text.RegularExpressions;
using Irony.Parsing;
using Majorsilence.Crystal.Converter.Formula;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine subtracts and adds numbers only. To it, a date and a time are both a date and time. In Crystal two times
// differ by seconds and two dates by days, and a date or a time with a number of them is another one.
internal static partial class ReportEngineTimes
{
    private const int Number = 1, Date = 4, Time = TimeValues.Kind, DateTime = 6;

    internal static bool MayCalculate(string formula, FormulaInputs inputs) =>
        (formula.AsSpan().ContainsAny('+', '-', '&') || formula.Contains("ToText", StringComparison.OrdinalIgnoreCase) || formula.Contains("CStr", StringComparison.OrdinalIgnoreCase)) &&
        (inputs.Types.Values.Any(kind => kind is Date or Time or DateTime) || formula.Contains("time", StringComparison.OrdinalIgnoreCase) || formula.Contains("date", StringComparison.OrdinalIgnoreCase));

    /// <summary>The dates and times in this step that become a text without a format, and the numbers between two of them, each with the
    /// function that writes it. The report engine would write a date before a time and midnight after a date. It writes a date with its time itself.</summary>
    internal static (ParseTreeNode Value, string Function)[] Texts(ParseTreeNode node, FormulaInputs inputs)
    {
        ParseTreeNode[] values = (node.Term.Name, node.ChildNodes) switch
        {
            (CrystalFormulaGrammar.ExprRule, [var left, var sign, var right]) when sign.FindTokenAndGetText() == "&" => [left, right],
            (CrystalFormulaGrammar.FuncCallRule, [var name, { ChildNodes: [var only] }]) when name.FindTokenAndGetText()?.ToLowerInvariant() is "totext" or "cstr" => [only],
            _ => []
        };
        // The converter writes ToText of a date field, and of a date that a function makes, itself.
        bool written = values is [var one] && ReportEngineFormulas.Unwrap(one) is var single && (single.Term.Name == CrystalFormulaGrammar.FieldRefTerm ||
            single.Term.Name == CrystalFormulaGrammar.FuncCallRule && single.ChildNodes[0].FindTokenAndGetText()?.ToLowerInvariant() is not ("minimum" or "maximum"));
        return [.. values.Select(value => (Value: value, Kind: Kind(value, inputs))).Where(v => v.Kind == Date && !written || v.Kind == Time || v.Kind == Number && Calculates(v.Value, inputs))
            .Select(v => (v.Value, $"RptStudioText{v.Kind}"))];
    }

    /// <summary>Whether a sum or a difference in the text has a date or a time.</summary>
    internal static bool Calculates(ParseTreeNode node, FormulaInputs inputs) => node.Term.Name == CrystalFormulaGrammar.ExprRule &&
        node.ChildNodes is [var left, var sign, var right] && Calculation(left, sign.FindTokenAndGetText() ?? "", right, inputs) != null || node.ChildNodes.Any(child => Calculates(child, inputs));

    /// <summary>The function that adds or subtracts these two, or null when neither is a date or a time. Its name has their kinds.</summary>
    internal static string? Calculation(ParseTreeNode left, string sign, ParseTreeNode right, FormulaInputs inputs)
    {
        if (sign is not ("+" or "-")) return null;
        int first = Kind(left, inputs), second = Kind(right, inputs);
        bool moment = first is Date or Time or DateTime, other = second is Date or Time or DateTime;
        return moment && second == Number || first == Number && other && sign == "+" || moment && other && sign == "-" && (first == Time) == (second == Time)
            ? $"RptStudioDate{first}{(sign == "+" ? "Plus" : "Minus")}{second}" : null;
    }

    [GeneratedRegex(@"^RptStudio(?:Text(\d)|Date(\d)(Plus|Minus)(\d))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Written();

    /// <summary>What the report engine calculates for one of these functions, or null when the name is another.</summary>
    internal static string? Expression(string name, string[] arguments)
    {
        if (Written().Match(name) is not { Success: true } match || arguments.Length != (match.Groups[1].Success ? 1 : 2)) return null;
        string first = arguments[0];
        if (match.Groups[1].Success)
        {
            // The form that a field has on this computer.
            string format = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) switch { Date => MachineFormats.Current.ShortDatePattern, Time => MachineFormats.Current.TimePattern, _ => "N2" };
            return $"IIf(IsNothing({first}), \"\", Format({first}, \"{format.Replace("\"", "\"\"", StringComparison.Ordinal)}\"))";
        }
        string second = arguments[1], sign = match.Groups[3].Value.Equals("Plus", StringComparison.OrdinalIgnoreCase) ? "+" : "-";
        int kind = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), other = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        if (kind == Number) (kind, other, first, second) = (other, kind, second, first);
        return (kind, other) switch
        {
            // DateDiff counts from its first date to its second.
            (Time, Time) => $"(-DateDiff(\"s\", {first}, {second}))",
            (Date, Date) => $"(-DateDiff(\"d\", {first}, {second}))",
            (_, not Number) => $"(-DateDiff(\"s\", {first}, {second}) / 86400)",
            // Both engines leave out a part of a second, and of a day in a date.
            (Time, _) => PrintTimeFunctions.TimeOf($"DateAddSeconds({first}, {sign}Fix({second}))"),
            (Date, _) => $"DateAddDays({first}, {sign}Fix({second}))",
            _ => $"DateAddSeconds({first}, {sign}Round(86400 * ({second})))"
        };
    }

    /// <summary>The formula with the author's signs and texts again in place of these functions. The formula engine calculates with dates and times itself.</summary>
    internal static string ForFormulaEngine(string formula, bool basic) => !basic && !formula.Contains("RptStudio", StringComparison.OrdinalIgnoreCase) ? formula :
        FormulaCalls.Replace(formula, basic, call => basic && IsLiteral(call) ? "C" + call.Text
            : Written().Match(call.Name) is not { Success: true } match || call.Arguments.Length != (match.Groups[1].Success ? 1 : 2) ? null
            : match.Groups[1].Success ? $"({ForFormulaEngine(call.Arguments[0], basic)})"
            : $"({ForFormulaEngine(call.Arguments[0], basic)} {(match.Groups[3].Value.Equals("Plus", StringComparison.OrdinalIgnoreCase) ? "+" : "-")} {ForFormulaEngine(call.Arguments[1], basic)})");

    // Basic has other names for the functions that a date literal is written as. Time(1) can be a part of a text named Time.
    private static bool IsLiteral(FormulaCalls.Call call) => (call.Name, call.Arguments.Length) is ("Date" or "Time", 3) or ("DateTime", 6) &&
        call.Arguments.All(argument => argument.Length > 0 && argument.All(char.IsAsciiDigit));

    // The kind of a value as ReportScripts.ResultKind has it, and 0 when the text does not show it.
    private static int Kind(ParseTreeNode node, FormulaInputs inputs)
    {
        node = ReportEngineFormulas.Unwrap(node);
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
