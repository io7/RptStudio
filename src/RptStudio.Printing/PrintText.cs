using System.Globalization;
using System.Text;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// What the report engine lacks to compare text as the formula engine does. It orders text in the computer's language, so
// that Aardal came after Oslo with Norwegian settings, and it has no StartsWith, StrCmp, Sgn or range without its ends.
// ReportEngineFormulas writes these calls into a formula, and PrintTimeFunctions gives them the name of this class. It also
// has the functions that the report engine finds only with a whole number, for a fraction.
internal static class PrintText
{
    internal const string Key = "RptStudioTextKey", Start = "RptStudioTextStart", Range = "RptStudioRange";
    private const string RdlType = "RptStudio.Printing.PrintText";
    static PrintText() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintText));

    /// <summary>The call as the report engine finds it, or null for another function.</summary>
    internal static string? Call(string name, string[] arguments)
    {
        string? method = (name.ToLowerInvariant(), arguments.Length) switch
        {
            ("rptstudiotextkey", 2) => nameof(SortKey),
            ("rptstudiotextstart", 3) => nameof(StartsWith),
            ("rptstudiorange", 6) => nameof(InRange),
            ("strcmp", 2 or 3) => nameof(StrCmp),
            ("sgn", 1) => nameof(Sgn),
            _ => null
        };
        return method == null ? null : $"{RdlType}.{method}({string.Join(", ", arguments)})";
    }

    /// <summary>The call of a function that the report engine has only for a whole number, where the argument can be a fraction, such
    /// as the value of a formula. Null for another function.</summary>
    internal static string? WithWhole(string name, string[] arguments)
    {
        switch (name.ToLowerInvariant(), arguments.Length)
        {
            case ("chr" or "space", 1) or ("weekdayname", 1 or 2): return Wrapped(0);
            case ("instr", 4): return Wrapped(0, 3);
            case ("instrrev", 3 or 4): return Wrapped(2, 3);
            case ("replace", 4 or 5 or 6): return Wrapped(3, 4, 5);
            // The number is the start or, after two texts, the way to compare. A literal tells which.
            case ("instr", 3) when arguments[2].StartsWith('"'): return Wrapped(0);
            case ("instr", 3) when arguments[0].StartsWith('"'): return Wrapped(2);
            case ("instr", 3) when IsComputed(arguments[0]) && IsComputed(arguments[2]): return Own(nameof(InStr), arguments);
            // The converter writes the places of the author second, and after them the way to round.
            case ("round", 3) when IsComputed(arguments[1]): return Own(nameof(Round), arguments[..2]);
            default: return null;
        }

        string? Wrapped(params int[] whole)
        {
            whole = [.. whole.Where(i => i < arguments.Length && IsComputed(arguments[i]))];
            return whole.Length == 0 ? null : $"{name}({string.Join(", ", arguments.Select((a, i) => whole.Contains(i) ? Own(nameof(Whole), [a]) : a))})";
        }
        static string Own(string method, string[] arguments) => $"{RdlType}.{method}({string.Join(", ", arguments)})";
        // A field, a call or a number with decimals.
        static bool IsComputed(string argument) => !argument.StartsWith('"') && !argument.StartsWith($"{RdlType}.{nameof(Whole)}(", StringComparison.Ordinal) && argument.AsSpan().ContainsAny('!', '(', '.');
    }

    // The formula engine cuts the decimals off as well. A null number is NaN, and an expression that throws has no value.
    public static int Whole(object? value) => Convert.ToInt32(Math.Truncate(Convert.ToDouble(value, CultureInfo.InvariantCulture)));

    // Fewer than no places are tens, hundreds and so on.
    public static decimal Round(object? value, object? places)
    {
        decimal number = Convert.ToDecimal(value, CultureInfo.InvariantCulture), unit = 1;
        int count = Whole(places);
        if (count >= 0) return Math.Round(number, Math.Min(count, 28), MidpointRounding.AwayFromZero);
        for (int i = Math.Max(count, -28); i < 0; i++) unit *= 10;
        return Math.Round(number / unit, MidpointRounding.AwayFromZero) * unit;
    }

    // A null text is in no other one.
    public static int InStr(object? first, object? second, object? third) => first == null || second == null || third == null ? 0
        : first is string or char ? VBFunctions.InStr(Text(first), Text(second), Whole(third)) : VBFunctions.InStr(Whole(first), Text(second), Text(third));

    /// <summary>A text that the report engine orders as the formula engine orders the value. It has digits alone, which
    /// every language orders alike, after a letter, so that no two of them are compared as numbers.</summary>
    public static string SortKey(object? value, bool ignoreCase)
    {
        var bytes = CultureInfo.InvariantCulture.CompareInfo.GetSortKey(Text(value).TrimEnd(' '), ignoreCase ? CompareOptions.IgnoreCase : CompareOptions.None).KeyData;
        var key = new StringBuilder("K", bytes.Length * 3 + 1);
        foreach (byte part in bytes) key.Append(part.ToString("D3", CultureInfo.InvariantCulture));
        return key.ToString();
    }

    public static bool StartsWith(object? value, object? start, bool ignoreCase)
    {
        string text = Text(value), first = Text(start);
        return ignoreCase ? text.ToLowerInvariant().StartsWith(first.ToLowerInvariant(), StringComparison.Ordinal) : text.StartsWith(first, StringComparison.Ordinal);
    }

    // The order of the characters, where case and trailing spaces count.
    public static double StrCmp(object? left, object? right) => Order(Text(left), Text(right));

    public static double StrCmp(object? left, object? right, object? ignoreCase) => Convert.ToDouble(ignoreCase, CultureInfo.InvariantCulture) == 0
        ? StrCmp(left, right) : Order(Text(left).ToLowerInvariant(), Text(right).ToLowerInvariant());

    // The formula engine compares UTF-8, which has the characters above U+FFFF last.
    private static double Order(string left, string right) => Math.Sign(Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right)));

    // The report engine has a null number as NaN.
    public static double Sgn(object? value) => Convert.ToDouble(value, CultureInfo.InvariantCulture) is var number && double.IsNaN(number) ? number : Math.Sign(number);

    /// <summary>Whether a value is between two others. An end that is not in the range is false.</summary>
    public static bool InRange(object? value, object? from, object? to, bool withFrom, bool withTo, bool ignoreCase)
    {
        if (IsNull(value) || IsNull(from) || IsNull(to)) return false;
        int lower = Compare(value!, from!), upper = Compare(value!, to!);
        return (lower > 0 || withFrom && lower == 0) && (upper < 0 || withTo && upper == 0);

        int Compare(object left, object right) =>
            left is DateTime day ? day.CompareTo(Convert.ToDateTime(right, CultureInfo.InvariantCulture))
            : left is string || right is string ? FormulaEngine.CompareText(Text(left), Text(right), ignoreCase)
            : Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
    }

    private static bool IsNull(object? value) => value is null or DBNull or double.NaN;

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
}
