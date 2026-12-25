using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using RptStudio.Core;

namespace RptStudio.Printing;

// Crystal's Time(h, m, s) is a time of day and Time(x) is the time of a date-time or a text;
// Basic writes them CTime(h, m, s), TimeSerial(h, m, s) and CTime(x). The converter passes these
// calls to the RDL as written, and the print engine has none of them, so an expression that calls
// one does not compile: "Function Time is not known." In the main report that message then prints
// in the field. In a subreport the engine drops the whole subreport, because it compiles every
// calculated field of a dataset whether or not anything prints it, and printing the subreport
// then throws. Rewrite each call with functions the engine has, on the date that every time has
// there: TimeValues.Day. The engine's own TimeValue returns a time in the first day of year 1.
internal static partial class PrintTimeFunctions
{
    internal static string Rewrite(string rdl)
    {
        if (!Candidate().IsMatch(rdl)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        bool changed = false;
        foreach (var text in doc.DescendantNodes().OfType<XText>().ToList())
        {
            // An RDL value is an expression when it starts with "=": anything else prints as written.
            if (!text.Value.TrimStart().StartsWith('=') || !Candidate().IsMatch(text.Value)) continue;
            string rewritten = Expression(text.Value);
            if (rewritten == text.Value) continue;
            text.Value = rewritten;
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // The expression with every Time, CTime and TimeSerial call that has an engine equivalent
    // rewritten, inside string literals left alone.
    internal static string Expression(string text)
    {
        var output = new StringBuilder(text.Length + 64);
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (c == '"')
            {
                int end = StringEnd(text, i);
                output.Append(text, i, end - i);
                i = end;
                continue;
            }
            if (!char.IsLetter(c) && c != '_')
            {
                output.Append(c);
                i++;
                continue;
            }
            int start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
            string name = text[start..i];
            // Fields!Time.Value and Code.Time(...) name something else.
            int before = start - 1;
            while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
            bool member = before >= 0 && text[before] is '.' or '!';
            // The report text is written more than once, so a call that already has its date stays.
            // Only the arguments of a call that has a replacement are read here. Those of the others follow, and reading both doubles the work with each IIf.
            if (!member && Replaced().IsMatch(name) && !Dated(output) && Call(text, i) is { } call &&
                Replacement(name, call.Arguments.Select(a => Expression(a.Trim())).ToArray()) is { } replacement)
            {
                output.Append(replacement);
                i = call.End;
                continue;
            }
            output.Append(name);
        }
        return output.ToString();
    }

    // The days from the first of year 1 to TimeValues.Day.
    private const string OnDay = "DateAdd(\"d\", 693593, ";

    internal static string TimeOf(string value) => $"{OnDay}TimeValue({value}))";

    private static bool Dated(StringBuilder output) => output.Length >= OnDay.Length &&
        output.ToString(output.Length - OnDay.Length, OnDay.Length) == OnDay;

    private static string? Replacement(string name, string[] arguments) => (name.ToLowerInvariant(), arguments.Length) switch
    {
        ("time" or "ctime" or "timeserial", 3) =>
            $"DateAdd(\"s\", ({arguments[0]}) * 3600 + ({arguments[1]}) * 60 + ({arguments[2]}), DateSerial(1899, 12, 30))",
        ("time" or "ctime" or "timevalue", 1) => TimeOf(arguments[0]),
        _ => ReportEngineTimes.Expression(name, arguments),
    };

    /// <summary>Writes the print's own date and time in a Crystal formula that the report engine evaluates. It has the
    /// computer's date, and no function for the time.</summary>
    internal static string WithClock(string formula, PrintClock clock) => Outside(formula, false, Clock(), match =>
    {
        var now = clock.Moment;
        string date = $"{now.Year}, {now.Month}, {now.Day}", time = $"{now.Hour}, {now.Minute}, {now.Second}";
        return match.Groups[1].Value.ToLowerInvariant() switch
        {
            "currenttime" or "printtime" => $"Time({time})",
            "currentdatetime" => $"DateTime({date}, {time})",
            _ => $"Date({date})"
        };
    });

    /// <summary>Whether the formula reads the time of the print. The report engine has no function for it, and a condition with it never holds there.</summary>
    internal static bool ReadsTimeOfDay(string formula, bool basic) => TimeOfDay().IsMatch(formula) && TimeOfDay().IsMatch(FormulaCalls.Blanked(formula, basic));

    internal static bool HasDateLiteral(string formula, bool basic) => formula.Contains('#') && DateLiteral().IsMatch(FormulaCalls.Blanked(formula, basic));

    /// <summary>Writes each date literal, such as #1/2/2026 10:30 AM#, as the function that makes the same value. The report
    /// engine has no literal for a date.</summary>
    internal static string WithDates(string formula)
    {
        if (!HasDateLiteral(formula, false)) return formula;
        var written = new Dictionary<string, string>();
        return Outside(formula, false, DateLiteral(), match =>
        {
            string literal = formula.Substring(match.Index, match.Length);
            if (!written.TryGetValue(literal, out var function)) written.Add(literal, function = Function(literal));
            return function;
        });
    }

    private static string Function(string literal)
    {
        var source = new ReportFormula(literal);
        var answer = FormulaEngine.EvaluateRows([JsonSerializer.SerializeToElement(new { })], new Dictionary<string, ReportFormula>(), [new(literal, source)], default(DateOnly), false)[0][literal];
        if (answer is not { Error: null, Iso: { } iso } || !DateTime.TryParseExact(iso, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)) return literal;
        string date = $"{value.Year}, {value.Month}, {value.Day}", time = $"{value.Hour}, {value.Minute}, {value.Second}";
        // The kind does not see a month by its name: the value has the date.
        return FormulaEngine.CheckFormulas([source])[0].ResultKind switch
        {
            4 when value.TimeOfDay == default => $"Date({date})",
            TimeValues.Kind when value.Date == TimeValues.Day => $"Time({time})",
            _ => $"DateTime({date}, {time})"
        };
    }

    private static string Outside(string formula, bool basic, Regex pattern, Func<Match, string> change)
    {
        if (!pattern.IsMatch(formula)) return formula;
        var result = new StringBuilder(formula.Length + 32);
        int from = 0;
        foreach (Match match in pattern.Matches(FormulaCalls.Blanked(formula, basic)))
        {
            result.Append(formula, from, match.Index - from).Append(change(match));
            from = match.Index + match.Length;
        }
        return from == 0 ? formula : result.Append(formula, from, formula.Length - from).ToString();
    }

    // The arguments of a call whose opening parenthesis follows position at, and the position
    // after its closing parenthesis; null when no parenthesis follows or it is never closed.
    private static (string[] Arguments, int End)? Call(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        if (at >= text.Length || text[at] != '(') return null;
        var arguments = new List<string>();
        int depth = 0, start = at + 1;
        for (int i = at + 1; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '"':
                    i = StringEnd(text, i) - 1;
                    break;
                case '(':
                    depth++;
                    break;
                case ')' when depth > 0:
                    depth--;
                    break;
                case ')':
                    string last = text[start..i];
                    if (arguments.Count > 0 || last.Trim().Length > 0) arguments.Add(last);
                    return (arguments.ToArray(), i + 1);
                case ',' when depth == 0:
                    arguments.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }
        return null;
    }

    // The position after the string literal that opens at position at; a doubled quote is a quote.
    private static int StringEnd(string text, int at)
    {
        for (int i = at + 1; i < text.Length; i++)
        {
            if (text[i] != '"') continue;
            if (i + 1 < text.Length && text[i + 1] == '"') i++;
            else return i + 1;
        }
        return text.Length;
    }

    [GeneratedRegex(@"\b(?:c?time|timeserial|timevalue|RptStudio(?:Text|Date)\d\w*)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Candidate();

    [GeneratedRegex(@"^(?:c?time|timeserial|timevalue|RptStudio(?:Text|Date)\d\w*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Replaced();

    // A field can stand without its braces: Today.Units, @Today.
    [GeneratedRegex(@"(?<![.@#])\b(current(?:datetime|date|time)|print(?:date|time)|today)\b(?!\s*\.)(?:\s*\(\s*\))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Clock();

    [GeneratedRegex(@"(?<![.@#])\b(?:current|print)time\b(?!\s*\.)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TimeOfDay();

    [GeneratedRegex(@"#[^#\r\n]+#", RegexOptions.CultureInvariant)]
    private static partial Regex DateLiteral();
}
