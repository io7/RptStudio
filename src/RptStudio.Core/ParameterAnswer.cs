using System.Globalization;

namespace RptStudio.Core;

/// <summary>
/// Reads the text that answers a parameter once, by the parameter's type, for the report engine and the formula engine alike.
/// Each read it for itself before. "1,234.50" for a currency kept its format in one and lost it in the other, and
/// 08:30Z was 08:30 in one formula and 09:30, the time of this computer, in the next.
/// </summary>
internal static class ParameterAnswer
{
    /// <summary>The value, or the text itself where it is not of the type. The report engine then has a warning for it.</summary>
    internal static object Read(string dataType, string text) => dataType switch
    {
        "Boolean" => bool.TryParse(text, out bool truth) ? truth : text,
        "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Decimal" or "Currency" =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int whole) ? whole : Number(text) ?? (object)text,
        "Date" or "DateTime" or "Time" => Moment(text) ?? (object)text,
        _ => text
    };

    // "1,5" is not 15: only the computer's own culture has separators between the thousands.
    internal static decimal? Number(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) ||
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out number) ? number : null;

    // A time with Z stays as stated, as in the rows of the data. One with an offset is moved to local time there too.
    // A time alone is not a time of today. Without a date, only one of the two styles gives the first day of year 1.
    private static DateTime? Moment(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var culture in new[] { CultureInfo.InvariantCulture, CultureInfo.CurrentCulture })
            if (DateTime.TryParse(text, culture, DateTimeStyles.RoundtripKind, out var today) && DateTime.TryParse(text, culture, DateTimeStyles.RoundtripKind | DateTimeStyles.NoCurrentDateDefault, out var moment))
                return DateTime.SpecifyKind(moment.Date == default && today.Date != default ? TimeValues.OnDay(moment) : moment, DateTimeKind.Unspecified);
        return null;
    }
}
