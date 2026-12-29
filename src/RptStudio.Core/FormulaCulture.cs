using System.Globalization;
using Majorsilence.Crystal.Parser;

namespace RptStudio.Core;

/// <summary>
/// The forms in which the current culture writes numbers, dates, month names and the AM/PM designators,
/// where they differ from the invariant culture's. The print writes some values as text in the
/// current culture. Under nb-NO, GroupName of a number group is "94,0" and of a monthly group
/// "januar - 2026". These settings let the formula engine read such text as well as invariant forms.
/// ToText and concatenation also use them when the formula supplies no format of its own.
/// A culture that uses the engine's defaults (en-US) needs no description.
/// </summary>
internal sealed record FormulaCulture(string? Decimal, string? Group, string? Negative, string[][]? Months, string? Am, string? Pm,
    string? ShortDate = null, string? Time = null)
{
    internal static FormulaCulture? Current => Of(CultureInfo.CurrentCulture);

    /// <summary>The same with the English separators where the current culture has those: "1,234.50". The report engine reads such a text,
    /// and a formula that cannot go back to it needs them.</summary>
    internal static FormulaCulture WithSeparators => Current is { Decimal: not null } current ? current
        : (Current ?? new(null, null, null, null, null, null)) with { Decimal = ".", Group = ",", Negative = "-" };

    internal static FormulaCulture? Of(CultureInfo culture)
    {
        var invariant = CultureInfo.InvariantCulture;
        var number = culture.NumberFormat;
        var plain = invariant.NumberFormat;
        bool numbers = number.NumberDecimalSeparator.Length > 0 && number.NumberDecimalSeparator != number.NumberGroupSeparator &&
            (number.NumberDecimalSeparator != plain.NumberDecimalSeparator || number.NumberGroupSeparator != plain.NumberGroupSeparator ||
             number.NegativeSign != plain.NegativeSign);
        var months = MonthNames(culture.DateTimeFormat);
        var english = MonthNames(invariant.DateTimeFormat);
        bool named = !months.Zip(english).All(pair => pair.First.SequenceEqual(pair.Second));
        var dates = culture.DateTimeFormat;
        bool designated = dates.AMDesignator.Length > 0 && dates.PMDesignator.Length > 0 &&
            (dates.AMDesignator != invariant.DateTimeFormat.AMDesignator || dates.PMDesignator != invariant.DateTimeFormat.PMDesignator);
        var formats = MachineFormats.For(culture);
        string date = Picture(formats.ShortDatePattern);
        string clock = Picture(formats.TimePattern);
        string? shortDate = date == "M/d/yyyy" ? null : date;
        string? time = clock == "h:mm:sstt" ? null : clock;
        if (!numbers && !named && !designated && shortDate == null && time == null) return null;
        return new(numbers ? number.NumberDecimalSeparator : null, numbers ? number.NumberGroupSeparator : null, numbers ? number.NegativeSign : null,
            named ? months : null, designated ? dates.AMDesignator : null, designated ? dates.PMDesignator : null, shortDate, time);
    }

    // MachineFormats quotes Windows separators for .NET. A formula picture takes them literally.
    private static string Picture(string pattern) => pattern.Replace("'/'", "/").Replace("'.'", ".").Replace("'-'", "-").Replace("':'", ":");

    // Each month's full, genitive and abbreviated names, January first, without repeats.
    private static string[][] MonthNames(DateTimeFormatInfo format) => Enumerable.Range(0, 12).Select(month =>
        new[] { format.MonthNames[month], format.MonthGenitiveNames[month], format.AbbreviatedMonthNames[month], format.AbbreviatedMonthGenitiveNames[month] }
            .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray()).ToArray();
}
