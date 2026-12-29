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

    /// <summary>The formula with Crystal's own words again in place of the functions that <see cref="Write"/> puts in. The formula engine
    /// does not know them.</summary>
    internal static string ForFormulaEngine(string formula, bool basic) => !basic && !formula.Contains("RptStudio", StringComparison.Ordinal) ? formula :
        FormulaCalls.Replace(formula, basic, call =>
        {
            if (PrintEngineCalls.Authored(call.Text) is { } own)
            {
                own = BasicFormulas.ForConverter(own, own.ResultKind switch { 1 => "Number", 2 => "Currency", 3 => "Boolean", 7 => "String", _ => null });
                return own.Basic ? null : call.Text.Length == formula.Trim().Length ? own.Text : $"({own.Text})";
            }
            if (call.Name is not (PrintText.Key or PrintText.Start or PrintText.Range)) return ReportEngineTimes.Authored(call, basic);
            var parts = call.Arguments.Select(part => ForFormulaEngine(part.Trim(), basic)).ToArray();
            return (call.Name, parts.Length) switch
            {
                (PrintText.Key, 2) => $"({parts[0]})",
                (PrintText.Start, 3) => $"(({parts[0]}) StartsWith ({parts[1]}))",
                (PrintText.Range, 6) => $"(({parts[0]}) In ({parts[1]}) {(parts[3] == "True" ? "To" : "_To")}{(parts[4] == "True" ? "" : "_")} ({parts[2]}))",
                _ => null
            };
        });

    /// <summary>The formula of a field for the formula engine: the author's own where only <see cref="Write"/> has changed it. A range
    /// without one of its ends and a list of ranges have no way back.</summary>
    internal static ReportFormula ForFormulaEngine(FormulaField field, ReportLayout? layout)
    {
        if (PrintEngineCalls.Authored(field.FormulaText) is { } called) return called with { DefaultValuesForNulls = field.DefaultValuesForNulls, ResultKind = 0 };
        bool basic = field.Syntax == FormulaSyntax.Basic;
        var formula = new ReportFormula(ForFormulaEngine(field.FormulaText, basic), basic);
        if (layout?.Formulas.GetValueOrDefault(field.Name) is { } own)
        {
            var read = BasicFormulas.ForConverter(own, layout, field.Name);
            if (read.Basic == basic && field.FormulaText == (basic ? WriteBasic(read.Text, layout.Inputs) : Write(read.Text, layout.Inputs))) formula = own.Basic ? new(own.Text, true) { ResultKind = own.ResultKind } : new(own.Text);
        }
        return formula with { DefaultValuesForNulls = field.DefaultValuesForNulls };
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

    internal static bool CanRead(string formula) => !Parse(formula, out var lacking).HasErrors() && lacking.Values.All(word => word == "%");

    /// <summary>Whether the report engine cannot read the dates and times of a condition as the author wrote them.</summary>
    internal static bool CalculatesWithDates(ReportFormula formula, FormulaInputs? inputs) =>
        PrintTimeFunctions.HasDateLiteral(formula.Text, formula.Basic) || CalculatesTime(formula.Basic ? BasicFormulas.Condition(formula.Text) : formula.Text, inputs);

    // Whether the text adds to a date or a time, or subtracts from one. The report engine cannot do it as written.
    private static bool CalculatesTime(string formula, FormulaInputs? inputs) =>
        inputs != null && ReportEngineTimes.MayCalculate(formula, inputs) && Parse(formula, out _) is { Root: { } root } tree && !tree.HasErrors() && ReportEngineTimes.Calculates(root, inputs);

    /// <summary>The formula as the formula engine can read it: also with a list after Like or StartsWith, which is a list after In here.</summary>
    internal static ParseTree ParseForEither(string formula) =>
        Parse(ListedText().Replace(formula, m => m.Groups[1].Success ? "In".PadRight(m.Length) : m.Value), out _);

    // The converter's grammar has no percent operator, no StartsWith and no range without one of its ends. They bind as tightly
    // as a quotient, Like and To, so parse each as that one, in the same place. UpTo and UpFrom have one end, which a plain In
    // reads. A range that begins with a bracket is a list there, so parse it without the brackets.
    private static ParseTree Parse(string formula, out Dictionary<int, string> lacking)
    {
        lacking = LackingWord().Matches(formula).Where(m => m.Groups[1].Success).ToDictionary(m => m.Index, m => m.Value.ToLowerInvariant());
        var text = new StringBuilder(formula);
        foreach (var (at, word) in lacking)
            text.Remove(at, word.Length).Insert(at, word[0] == 'u' ? new(' ', word.Length)
                : word switch { "%" => "/", "startswith" => "Like      ", _ => word.Replace('_', ' ') });
        foreach (var open in OpenedRange().Matches(formula).Select(m => m.Groups[1]).Where(g => g.Success))
        {
            int close = Close(formula, open.Index);
            if (close < 0 || RangeWord().Match(formula, close + 1) is not { Success: true } range) continue;
            lacking.TryAdd(range.Groups[1].Index, range.Groups[1].Value.ToLowerInvariant());
            text[open.Index] = text[close] = ' ';
        }
        return CrystalExpressions.Parse(text.ToString());
    }

    // The bracket that closes the one at a position, or -1.
    private static int Close(string formula, int open)
    {
        int depth = 0;
        foreach (Match bracket in Bracket().Matches(formula, open))
            if (bracket.Value is "(" or "[") depth++;
            else if (bracket.Value is ")" or "]" && --depth == 0) return bracket.Index;
        return -1;
    }

    /// <summary>Whether a formula has a word that the converter cannot read, so that only the text from Write prints.</summary>
    internal static bool Lacks(ReportFormula formula) =>
        LackingWord().Matches(formula.Basic ? FormulaCalls.WithoutComments(formula.Text, basic: true) : formula.Text)
            .Any(m => m.Groups[1].Success && (!formula.Basic || m.Value != "%"));

    // The functions that the report engine calculates as Crystal does, or for which it gets a call of its own (PrintText,
    // PrintTimeFunctions). Each was measured with nulls, negative numbers and dates. A function that is not here goes to the
    // formula engine, so a new one in the editor prints right from the start.
    private static readonly HashSet<string> Alike = new(StringComparer.OrdinalIgnoreCase)
    {
        "Abs", "Asc", "AscW", "Ceiling", "Fix", "Floor", "Int", "Remainder", "Round", "Sgn", "Truncate",
        "CBool", "CCur", "CDbl", "CInt", "CLng", "CStr", "ToNumber", "ToText", "ToWords", "Val",
        "Chr", "ChrW", "InStr", "InStrRev", "LCase", "Left", "Len", "Length", "LowerCase", "LTrim", "Mid", "Picture", "ProperCase", "Replace", "ReplicateString", "Right", "RTrim",
        "Space", "StrCmp", "StrReverse", "Trim", "TrimLeft", "TrimRight", "UCase", "UpperCase",
        "CDate", "CDateTime", "CTime", "Date", "DateAdd", "DateDiff", "DatePart", "DateTime", "DateValue", "Day", "DayOfWeek", "Hour", "Minute",
        "Month", "MonthName", "Second", "Time", "TimeSerial", "TimeValue", "WeekDay", "WeekdayName", "Year",
        "Choose", "IIf", "Switch", "HasValue", "IsDate", "IsDateTime", "IsNull", "IsNumeric", "NumericText",
        "EvaluateAfter", "GroupName", "Next", "NextIsNull", "Previous", "PreviousIsNull",
        "Array"
    };
    // Words that can stand before a bracket.
    private static readonly HashSet<string> Joining = new(StringComparer.OrdinalIgnoreCase)
    {
        "And", "Case", "Default", "Else", "ElseIf", "Formula", "If", "In", "Like", "Mod", "Not", "Or", "Select", "StartsWith", "Then", "To", "To_", "UpFrom", "UpFrom_", "UpTo", "UpTo_", "_To", "_To_"
    };
    private static readonly HashSet<string> Whole = new(WholeNumbers.Functions.Concat(["Choose", "IIf", "Switch"]), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Summaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Average", "Count", "DistinctCount", "Maximum", "Median", "Minimum", "Mode", "NthLargest", "NthMostFrequent", "NthSmallest", "PercentOfAverage", "PercentOfCount", "PercentOfDistinctCount",
        "PercentOfMaximum", "PercentOfMinimum", "PercentOfSum", "PopulationStdDev", "PopulationVariance", "StdDev", "Sum", "Variance"
    };
    private static readonly HashSet<string> Steps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Do", "Exit", "For", "ReDim", "While",
        "BooleanVar", "CurrencyVar", "DateTimeVar", "DateVar", "Dim", "Global", "Local", "NumberVar", "Shared", "StringVar", "TimeVar"
    };

    // The converter leaves these as they are, and the report engine does not know them.
    private static readonly HashSet<string> Foreign = new(StringComparer.OrdinalIgnoreCase) { "Eqv", "Imp", "Is", "Xor" };

    internal static bool HasStatements(ReportFormula formula)
    {
        bool found = false;
        FormulaCalls.Replace(formula.Text, formula.Basic, _ => null, word: word =>
        {
            found |= Steps.Contains(word);
            return null;
        });
        return found;
    }

    /// <summary>Whether the report engine can compile a formula with variables, which the converter restates.</summary>
    internal static bool Compiles(ReportFormula formula) => Known(formula, steps: true) && !Lacks(formula);

    /// <summary>Whether the formula asks if text is a date. The report engine accepts more date formats.</summary>
    internal static bool AsksForADate(ReportFormula formula) => DateTest().IsMatch(FormulaCalls.Words(formula.Text, formula.Basic));

    [GeneratedRegex(@"\bisdate(?:time)?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DateTest();

    /// <summary>Whether the report engine is known to calculate the formula as Crystal does. The converter restates a formula
    /// with variables by rules of its own, which know no null, percentage or part of a text.</summary>
    internal static bool Knows(ReportFormula formula, WholeNumbers numbers)
    {
        if (AsksForADate(formula)) return Compiles(formula);
        if (!Known(formula, steps: false) || RoundsComparison(formula.Text, formula.Basic, numbers) || numbers.Rounds(formula) || formula.Basic && BasicFormulas.LeavesOutARead(formula)) return false;
        string words = FormulaCalls.Words(formula.Text, formula.Basic);
        // In Basic, only a statement can leave out the Else, and BasicFormulas writes it.
        return formula.Basic || !OpenChoice().IsMatch(words) || !PrintNullGuards.LeavesOpen(formula.Text);
    }

    /// <summary>The formula with each number rounded before ToText writes it with a number of places. The report engine writes 2.5 as 2.
    /// The commas of a Select are no arguments.</summary>
    internal static string RoundedTexts(string formula, bool basic) => FormulaCalls.Replace(formula, basic, call =>
        call.Name.ToLowerInvariant() is "totext" or "cstr" && call.Arguments is [var value, var places, ..] && places.All(char.IsAsciiDigit) && !Select().IsMatch(value)
            ? $"{call.Name}(Round({RoundedTexts(value, basic)}, {places}), {string.Join(", ", call.Arguments.Skip(1))})" : null);

    /// <summary>The formula with 0 for each number that is null. One with default values for nulls stays here only where the formula engine
    /// cannot take it, and the report engine has a number of 29 digits for a null amount.</summary>
    internal static string WithZeros(string formula, bool basic, FormulaInputs? inputs)
    {
        return FormulaCalls.Replace(formula, basic, OnCall, field => IsNumber(field) ? $"CDbl(IIf(IsNull({field}), 0, {field}))" : null);

        bool IsNumber(string field) => field[1] is not ('@' or '?' or '#') && inputs?.Types.GetValueOrDefault(field[1..^1].Trim().ToLowerInvariant()) is 1 or 2;

        string? OnCall(FormulaCalls.Call call)
        {
            if (Summaries.Contains(call.Name) || Neighbors.Contains(call.Name)) return call.Text;
            // The converter gives the text of a column two places, and of a product of columns. It does not know the type of a call.
            return call.Name.ToLowerInvariant() is "totext" or "cstr" && call.Arguments is [var value] && value.Contains('{') &&
                Arithmetic().IsMatch(FormulaCalls.Replace(value, basic, _ => null, field => IsNumber(field) ? "0" : null))
                ? $"{call.Name}({WithZeros(value, basic, inputs)}, 2, \",\")" : null;
        }
    }

    [GeneratedRegex(@"^[\d\s.+\-*/()]*$")]
    private static partial Regex Arithmetic();

    // These take the field itself.
    private static readonly HashSet<string> Neighbors = new(StringComparer.OrdinalIgnoreCase) { "GroupName", "IsNull", "Next", "NextIsNull", "NextValue", "Previous", "PreviousIsNull", "PreviousValue" };

    /// <summary>
    /// Whether the print can leave out a field that the formula reads. It takes HasValue out once it has the answers, and what
    /// stands beside it with And or Or goes with it. A null there ends the formula. In a selection it ends only its own part.
    /// </summary>
    internal static bool LosesARead(ReportFormula formula) => FormulaCalls.Words(formula.Text, formula.Basic) is var words &&
        words.Contains("HasValue", StringComparison.OrdinalIgnoreCase) && AndOr().IsMatch(words);

    [GeneratedRegex(@"\bselect\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Select();

    [GeneratedRegex(@"\b(?:and|or)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AndOr();

    /// <summary>The same for a record selection. A parameter beside a whole number, as in Year({date}) = {?Year}, is a whole number there. The
    /// formula engine needs a column for it, and takes long where each parent has a subreport.</summary>
    internal static bool KnowsSelection(string selection, WholeNumbers numbers) => Knows(new(LoneParameter().Replace(selection, "0")), numbers);

    [GeneratedRegex(@"(?<=(?:[=<>]|\b(?:in|to)\b)[\s(]*)\{\?[^{}]+\}(?!\s*[-+*/\\^%&\[])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LoneParameter();

    // Whether the report engine has every function and word of the formula.
    private static bool Known(ReportFormula formula, bool steps)
    {
        bool known = true;
        FormulaCalls.Replace(formula.Text, formula.Basic, call =>
        {
            // NthLargest(2, {field}) has its field in the second place.
            known &= Summaries.Contains(call.Name) ? call.Arguments.Take(call.Name.StartsWith("Nth", StringComparison.OrdinalIgnoreCase) ? 2 : 1).Any(a => FormulaCalls.Field(a) is { } field && !field.StartsWith('?'))
                : Joining.Contains(call.Name) || Alike.Contains(call.Name) && call.Name.ToLowerInvariant() switch
                {
                    "weekdayname" => call.Arguments.Length < 3,
                    // A date and a time.
                    "datetime" or "cdatetime" => call.Arguments.Length != 2,
                    "timevalue" => call.Arguments.Length == 1,
                    // The report engine has the days between two dates for their weeks.
                    "datediff" or "datepart" => call.Arguments[0].Trim().Trim('"', '\'').ToLowerInvariant() is "yyyy" or "q" or "m" or "y" or "d" or "h" or "n" or "s",
                    _ => true
                };
            return null;
        }, word: word =>
        {
            known &= !Foreign.Contains(word) && (steps || !Steps.Contains(word));
            return null;
        });
        return known && !Literal().IsMatch(FormulaCalls.Words(formula.Text, formula.Basic));
    }

    /// <summary>Whether the formula engine must not get the current value in place of a summary that no argument of a call has.</summary>
    internal static bool Summarizes(string function) => Summaries.Contains(function);

    // With a whole number on the left, the report engine rounds the other side: 2 = 2.4 is true there, and 2 < 10000000000 fails.
    private static bool RoundsComparison(string text, bool basic, WholeNumbers formulas)
    {
        bool rounds = false;
        string numbers = FormulaCalls.Replace(text, basic, call =>
        {
            if (Joining.Contains(call.Name)) return null;
            rounds |= call.Arguments.Any(argument => RoundsComparison(argument, basic, formulas));
            return Whole.Contains(call.Name) ? "0" : "{}";
        }, field => formulas.Has(field[1..^1].Trim()) ? "0" : null, word => Whole.Contains(word) ? "0" : null);
        return rounds || WholeCompared().IsMatch(FormulaCalls.Words(numbers, basic));
    }

    private const string WholeNumber = @"-?\s*\d{1,9}(?![\d.])";

    // A whole number, alone or calculated from others, before a comparison with anything but whole numbers.
    [GeneratedRegex(@"(?:^|[^\w\s.}\])+\-*/%^&]|\b(?:if|then|else|elseif|and|or|not|xor|eqv|imp|case|select|formula)\b)[\s(]*" + WholeNumber + @"(?:\s*[-+*\\]\s*" + WholeNumber + @")*[\s)]*" +
        @"(?:(?><>|<=|>=|[<>=]|\bin\b)(?![\s\[(]*" + WholeNumber + @"(?:\s*(?:,|\bto\b|[-+*])\s*" + WholeNumber + @")*(?>[\s\])]*)(?![-+*/\\%^.,\d{\[(]|\b(?:mod|to)\b))|\bcase\b.*\d\.\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex WholeCompared();

    // The converter reads no $5 and no list after Like.
    [GeneratedRegex(@"\$|\b(?:like|startswith)\s*[\[(]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Literal();

    [GeneratedRegex(@"\b(?:if|select)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenChoice();

    // Skip quoted literals, comments and field references.
    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|(%|\b(?:startswith|_to_?|to_|upto_?|upfrom_?)\b)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LackingWord();

    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|\b(like|startswith)\b(?=\s*\[)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ListedText();

    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|\bin\s*(\()""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenedRange();

    [GeneratedRegex("""\G\s*(_?to_?)\b""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RangeWord();

    [GeneratedRegex("""//[^\r\n]*|"(?:""|[^"])*"|'(?:''|[^'])*'|\{[^}]*\}|[()\[\],]""", RegexOptions.CultureInvariant)]
    private static partial Regex Bracket();

    // Functions with a text for an answer.
    private static readonly HashSet<string> TextFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "UCase", "UpperCase", "LCase", "LowerCase", "ProperCase", "Trim", "TrimLeft", "TrimRight", "LTrim", "RTrim", "Left", "Right", "Mid", "ToText", "CStr",
        "Replace", "StrReverse", "ReplicateString", "Space", "Chr", "ChrW", "Join", "MonthName", "WeekdayName", "GroupName"
    };

    // A node starts after its own opening brackets and ends before its closing ones. Take in those that the part lacks.
    private static (int Start, int End) Balanced(string formula, int start, int end)
    {
        int open = 0;
        foreach (var bracket in Bracket().Matches(formula[start..end]).Where(m => m.Value is "(" or ")"))
            if (bracket.Value == "(") open++;
            else if (open > 0) open--;
            else if (start > 0) start = Math.Max(0, formula.LastIndexOf('(', start - 1));
        for (; open > 0 && formula.IndexOf(')', end) is >= 0 and var close; open--) end = close + 1;
        return (start, end);
    }

    // The converter joins lists without their final line break. Both the separator
    // and the absence of an & in the accumulated text matter for that conversion.
    [GeneratedRegex(@"\b(\w+)\s*:?=\s*\1\s*\+[^;]*\+\s*chr\s*\(\s*10\s*\)\s*(?:;|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineList();

    /// <summary>The formula as the report engine reads it. Without dates, those and their calculations stay as the author wrote them.</summary>
    internal static string Write(string formula, FormulaInputs? inputs, bool dates = true)
    {
        if (dates) formula = PrintTimeFunctions.WithDates(formula);
        // Crystal's Chr returns text. The report engine adds two characters as numbers and
        // converts the other arm of an If to a single character. Make the call itself text.
        if ((formula.Contains('+') || formula.Contains('&')) && formula.Contains("chr", StringComparison.OrdinalIgnoreCase)
            && !(formula.Contains('=') && LineList().IsMatch(FormulaCalls.Words(formula, false))))
            formula = FormulaCalls.Replace(formula, false, call => call.Name.ToLowerInvariant() is "chr" or "chrw" ? $"({call.Text} & \"\")" : null);
        if (inputs == null || !PrintScripts.MayNeedOperations(formula) && !(dates && ReportEngineTimes.MayCalculate(formula, inputs))) return formula;
        var tree = Parse(formula, out var lacking);
        if (tree.Root == null || tree.HasErrors()) return formula;
        string ignoresCase = inputs.IgnoreTextCase ? "True" : "False";
        var before = new SortedDictionary<int, string>();
        var after = new SortedDictionary<int, string>();
        var replaced = new Dictionary<int, (int Length, string Text)>();
        bool calculates = false;
        Visit(tree.Root);
        if (before.Count + replaced.Count == 0) return formula;
        var result = new StringBuilder();
        for (int i = 0; i <= formula.Length; i++)
        {
            result.Append(after.GetValueOrDefault(i)).Append(before.GetValueOrDefault(i));
            if (replaced.TryGetValue(i, out var other)) { result.Append(other.Text); i += other.Length - 1; }
            else if (i < formula.Length) result.Append(formula[i]);
        }
        // A bracket in a comment can stand where the end of a side is looked for.
        return !calculates || CanRead(result.ToString()) ? result.ToString() : formula;

        // Outer brackets open before inner ones and close after them.
        void Visit(ParseTreeNode node)
        {
            if (OpenList(node) is var (start, end, tests))
            {
                replaced[start] = (end - start, tests);
                return;
            }
            var closing = new List<(int At, string Text)>();
            Edit(node, (from, open, to, close) =>
            {
                before[from] = before.GetValueOrDefault(from) + open;
                closing.Add((to, close));
            });
            foreach (var child in node.ChildNodes) Visit(child);
            foreach (var (at, text) in Enumerable.Reverse(closing)) after[at] = after.GetValueOrDefault(at) + text;
        }

        // The converter reads no open range in a list either. Test the value for each part of such a list on its own.
        (int Start, int End, string Tests)? OpenList(ParseTreeNode node)
        {
            var children = node.ChildNodes;
            if (node.Term.Name != CrystalFormulaGrammar.ExprRule || children.Count != 3 || children[2].Term.Name != CrystalFormulaGrammar.CaseValueListRule) return null;
            int sign = children[1].Span.Location.Position, open = formula.IndexOfAny(['[', '('], sign), close = open < 0 ? -1 : Close(formula, open);
            if (close < 0 || !lacking.Any(word => word.Key > open && word.Key < close && word.Value is not ("%" or "startswith"))) return null;
            int start = Balanced(children[0].Span.Location.Position, sign).Start, from = open + 1, depth = 0;
            var tests = new List<string>();
            foreach (var mark in Bracket().Matches(formula[..(close + 1)], open).ToArray())
            {
                if (mark.Value is "(" or "[") depth++;
                else if (mark.Value is ")" or "]") depth--;
                if (depth > 1 || mark.Index < close && (depth != 1 || mark.Value != ",")) continue;
                string part = formula[from..mark.Index];
                bool range = lacking.Keys.Any(at => at >= from && at < mark.Index && lacking[at] is not ("%" or "startswith"));
                tests.Add(Write($"{formula[start..sign]} In {(range ? part : $"[{part}]")}", inputs, dates));
                from = mark.Index + 1;
            }
            return (start, close + 1, $"({string.Join(" Or ", tests)})");
        }

        void Edit(ParseTreeNode node, Action<int, string, int, string> enclose)
        {
            var children = node.ChildNodes;
            if (node.Term.Name == CrystalFormulaGrammar.ExprRule && children.Count >= 3)
            {
                string op = children[1].FindTokenAndGetText()?.ToLowerInvariant() ?? "";
                int sign = children[1].Span.Location.Position;
                string? word = lacking.GetValueOrDefault(sign);
                if (word == "%")
                {
                    Around(sign, "(100 * (", sign + 1, "))");
                    replaced[sign] = (1, ") / (");
                }
                else if (word != null)
                {
                    Around(sign, PrintText.Start + "(", sign + word.Length, $" & \"\", {ignoresCase})");
                    replaced[sign] = (word.Length, " & \"\", ");
                }
                else if (dates && ReportEngineTimes.Calculation(children[0], op, children[2], inputs) is { } function)
                {
                    calculates = true;
                    Around(sign, function + "((", sign + 1, "))");
                    replaced[sign] = (1, "), (");
                }
                else if (op is "<" or ">" or "<=" or ">=") Order([children[0], children[2]]);
                else if (op is "=" or "<>" && !IsLiteral(children[0]) && !IsLiteral(children[2])) Compare([children[0], children[2]]);
                else if (op == "in" && children.Count > 3)
                {
                    int to = Lacking(children[2].Span.EndPosition, children[3].Span.Location.Position);
                    if (to < 0) Order([children[0], children[2], children[3]]);
                    else
                    {
                        string range = lacking[to];
                        Around(sign, PrintText.Range + "(", to + range.Length, $", {!range.StartsWith('_')}, {!range.EndsWith('_')}, {ignoresCase})");
                        replaced[sign] = (2, ", ");
                        replaced[to] = (range.Length, ", ");
                    }
                }
                else if (op == "in" && Lacking(sign, children[2].Span.Location.Position) is >= 0 and var from)
                {
                    string end = lacking[from];
                    Around(sign, "(", from + end.Length, ")");
                    replaced[sign] = (2, (end[2] == 't' ? "<" : ">") + (end.EndsWith('_') ? "" : "="));
                    replaced[from] = (end.Length, "");
                    Order([children[0], children[2]]);
                }
                // Text In text looks for a part of it, and there a space counts.
                else if (op == "in" && (children[2].Term.Name == CrystalFormulaGrammar.CaseValueListRule || Unwrap(children[2]).Term.Name == CrystalFormulaGrammar.ArrayLitRule))
                    Values([children[0], children[2]]);
            }
            else if (node.Term.Name == CrystalFormulaGrammar.SelectExprRule && children.Count >= 2)
                Values([children[0], .. children[1].ChildNodes.SelectMany(clause => clause.ChildNodes.SkipLast(1))]);
            // It counts the spaces at the end of a text.
            else if (node.Term.Name == CrystalFormulaGrammar.FuncCallRule && children.Count == 2 && children[0].Token?.Text.Equals("StrCmp", StringComparison.OrdinalIgnoreCase) == true)
                foreach (var argument in children[1].ChildNodes.Select(Unwrap).Where(IsText))
                    enclose(argument.Span.Location.Position, "(", argument.Span.EndPosition, " & \"\")");
            if (dates)
                foreach (var (value, function) in ReportEngineTimes.Texts(node, inputs))
                {
                    // The text of a side starts after the sign or the opening bracket of the call, and on the left where its own brackets open.
                    int start = value == children[0] ? Balanced(value.Span.Location.Position, children[1].Span.Location.Position).Start
                        : children.Count == 3 ? children[1].Span.EndPosition : formula.IndexOf('(', children[0].Span.EndPosition) + 1;
                    calculates = true;
                    enclose(start, function + "(", Balanced(start, value.Span.EndPosition).End, ")");
                }

            int Lacking(int from, int to) => lacking.Keys.Where(at => at >= from && at < to).DefaultIfEmpty(-1).Min();

            // The brackets of the first and the last operand belong inside.
            void Around(int firstEnd, string open, int lastStart, string close) =>
                enclose(Balanced(children[0].Span.Location.Position, firstEnd).Start, open, Balanced(lastStart, children[^1].Span.EndPosition).End, close);

            void Values(ParseTreeNode[] operands)
            {
                var values = operands.SelectMany(Single).ToArray();
                if (operands.Any(HasRange)) Order(values);
                else Compare(values);
            }

            // The report engine orders text in the computer's language.
            void Order(ParseTreeNode[] operands)
            {
                if (!operands.Select(Unwrap).Any(IsText) || IsBoundLater(operands)) return;
                foreach (var (start, end) in operands.Select(o => Balanced(o.Span.Location.Position, o.Span.EndPosition))) enclose(start, PrintText.Key + "(", end, $" & \"\", {ignoresCase})");
            }

            // The converter ignores case and trailing spaces once it knows that a side is text. It cannot tell that a field
            // or a parameter is, and RTrim shows it. In a formula that calculates, it reads every text field as a number unless
            // the formula joins a text. It handles equality with a literal, and its rule for a null, itself.
            void Compare(ParseTreeNode[] operands)
            {
                if (IsBoundLater(operands)) return;
                foreach (var token in operands.Select(Unwrap).Where(s => Kind(s) == 7).Select(s => s.Token))
                    enclose(token.Location.Position, "RTrim(", token.Location.Position + token.Length, " & \"\")");
            }
        }

        static IEnumerable<ParseTreeNode> Single(ParseTreeNode node) =>
            node.Term.Name is CrystalFormulaGrammar.CaseValueListRule or CrystalFormulaGrammar.CaseValueRule ? node.ChildNodes.SelectMany(Single) : [node];

        static bool HasRange(ParseTreeNode node) => node.Term.Name == CrystalFormulaGrammar.CaseValueRule ? node.ChildNodes.Count > 1
            : node.Term.Name == CrystalFormulaGrammar.CaseValueListRule && node.ChildNodes.Any(HasRange);

        // A list or a range parameter is bound later, and its comparison is written then.
        bool IsBoundLater(ParseTreeNode[] operands) => operands.Select(Unwrap).Any(s => s.Token?.Text.StartsWith("{?", StringComparison.Ordinal) == true && Kind(s) is not (0 or 7));

        int Kind(ParseTreeNode node) => node.Token?.Terminal.Name == CrystalFormulaGrammar.FieldRefTerm ? inputs.Types.GetValueOrDefault(node.Token.Text[1..^1].ToLowerInvariant()) : 0;

        bool IsText(ParseTreeNode node) => Kind(node) == 7 || IsLiteral(node) ||
            node.Term.Name == CrystalFormulaGrammar.FuncCallRule && TextFunctions.Contains(node.ChildNodes[0].Token?.Text ?? "") ||
            node.Term.Name == CrystalFormulaGrammar.ExprRule && node.ChildNodes.Count == 3 && node.ChildNodes[1].FindTokenAndGetText() == "&";

        (int Start, int End) Balanced(int start, int end) => ReportEngineFormulas.Balanced(formula, start, end);

        static bool IsLiteral(ParseTreeNode node) => Unwrap(node).Token?.Terminal.Name is CrystalFormulaGrammar.StringDqTerm or CrystalFormulaGrammar.StringSqTerm;
    }

    internal static ParseTreeNode Unwrap(ParseTreeNode node)
    {
        while (node.Token == null && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
        return node;
    }
}
