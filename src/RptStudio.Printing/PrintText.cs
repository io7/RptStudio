using System.Globalization;
using System.Text;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// What the report engine lacks to compare text as the formula engine does. It orders text in the computer's language, so
// that Aardal came after Oslo with Norwegian settings, and it has no StartsWith, StrCmp, Sgn or range without its ends.
// ReportEngineFormulas writes these calls into a formula, and PrintTimeFunctions gives them the name of this class.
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
