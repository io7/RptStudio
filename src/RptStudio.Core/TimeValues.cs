using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

/// <summary>
/// A Crystal Time has no date. The report engine has no type for it: there a time is a date and time.
/// In its records, its parameters and its expressions every time therefore has one date, <see cref="Day"/>, or a comparison
/// of two times compares their dates. The formula engine has a type for a time. It gets the time alone, and answers with
/// that date. A null has no time, so the date is not the first day of year 1, which the report engine makes of a null.
/// </summary>
internal static class TimeValues
{
    // ReportScripts.ResultKind of a Time.
    internal const int Kind = 5;

    // Crystal's own first day, that of a date and time made from a time alone.
    internal static readonly DateTime Day = new(1899, 12, 30);

    internal static DateTime OnDay(DateTime moment) => Day + moment.TimeOfDay;

    internal static DateTime OnDay(TimeOnly time) => Day + time.ToTimeSpan();

    /// <summary>Reads the time of what the formula engine takes as a date, a time or both: the text itself, or an object with a date.</summary>
    internal static bool TryRead(JsonElement value, out TimeOnly time)
    {
        if (value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == 1 && value.TryGetProperty("date", out var tagged)) value = tagged;
        time = default;
        if (value.ValueKind != JsonValueKind.String || !DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.NoCurrentDateDefault, out var moment)) return false;
        time = TimeOnly.FromDateTime(moment);
        return true;
    }
}
