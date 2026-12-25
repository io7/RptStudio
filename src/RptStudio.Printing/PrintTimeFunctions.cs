using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RptStudio.Printing;

// Crystal's Time(h, m, s) is a time of day and Time(x) is the time of a date-time or a text;
// Basic writes them CTime(h, m, s), TimeSerial(h, m, s) and CTime(x). The converter passes these
// calls to the RDL as written, and the print engine has none of them, so an expression that calls
// one does not compile: "Function Time is not known." In the main report that message then prints
// in the field. In a subreport the engine drops the whole subreport, because it compiles every
// calculated field of a dataset whether or not anything prints it, and printing the subreport
// then throws. Rewrite each call with functions the engine has: the seconds of the day added to
// 0001-01-01, the day the row interpreter gives a time and the engine's own TimeValue returns.
// The calls of PrintText and PrintEngineCalls get their class here too, and a function that takes a whole number gets one.
internal static partial class PrintTimeFunctions
{
    internal static string Rewrite(string rdl)
    {
        rdl = PrintNullAverages.Rewrite(rdl);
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

    // The expression with every call that the engine lacks and that has an equivalent rewritten,
    // inside string literals left alone.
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
            // Rewrite the arguments of these calls alone. The scan reads those of another one next, and twice at each level would
            // double the work with each nested IIf.
            if (!member && Call(text, i) is { } call && Replacement(name, call.Arguments) != null)
            {
                output.Append(Replacement(name, call.Arguments.Select(a => Expression(a.Trim())).ToArray()));
                i = call.End;
                continue;
            }
            output.Append(name);
        }
        return output.ToString();
    }

    private static string? Replacement(string name, string[] arguments) => (name.ToLowerInvariant(), arguments.Length) switch
    {
        ("time" or "ctime" or "timeserial", 3) =>
            $"DateAdd(\"s\", ({arguments[0]}) * 3600 + ({arguments[1]}) * 60 + ({arguments[2]}), DateSerial(1, 1, 1))",
        ("time" or "ctime", 1) => $"TimeValue({arguments[0]})",
        ("round", 2 or 3) when !IsWhole(arguments[1]) => $"{name}({arguments[0]}, CInt({arguments[1]}){string.Concat(arguments.Skip(2).Select(a => ", " + a))})",
        ("chr" or "space" or "weekdayname", 1 or 2) when !IsWhole(arguments[0]) => $"{name}(CInt({arguments[0]}){string.Concat(arguments.Skip(1).Select(a => ", " + a))})",
        _ => PrintText.Call(name, arguments) ?? PrintEngineCalls.Call(name, arguments),
    };

    // The engine finds these functions only with a whole number, and the value of a formula can be a fraction.
    private static bool IsWhole(string argument) => argument.Trim() is var number && (number.All(char.IsAsciiDigit) || number.StartsWith("CInt(", StringComparison.Ordinal));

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

    [GeneratedRegex(@"\b(?:c?time|timeserial|round|chr|space|weekdayname|strcmp|sgn|rptstudio\w+)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Candidate();
}
