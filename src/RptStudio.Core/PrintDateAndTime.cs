using System.Globalization;

namespace RptStudio.Core;

public sealed record PrintDateAndTime(bool Current, string? Date = null, string? Time = null)
{
    private const int JulianDayOffset = 1_721_425;
    // The native Windows date picker accepts Gregorian dates from 1601.
    private static readonly DateOnly Earliest = new(1601, 1, 1);

    internal static PrintDateAndTime From(SavedReportClock? clock)
    {
        if (clock == null) return new(true);
        string? date = clock.Day >= Earliest.DayNumber + JulianDayOffset && clock.Day <= DateOnly.MaxValue.DayNumber + JulianDayOffset
            ? DateOnly.FromDayNumber(clock.Day - JulianDayOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        string? time = clock.Seconds is >= 0 and < 86_400
            ? TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(clock.Seconds)).ToString("HH:mm:ss", CultureInfo.InvariantCulture) : null;
        return new(false, date, time);
    }

    internal SavedReportClock? NativeValue()
    {
        if (Current) return null;
        if (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day < Earliest)
            throw new ArgumentException("Choose a print date between 1 January 1601 and 31 December 9999.");
        if (!TimeOnly.TryParseExact(Time, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw new ArgumentException("Choose a print time with hours, minutes and seconds.");
        return new(day.DayNumber + JulianDayOffset, time.Hour * 3600 + time.Minute * 60 + time.Second);
    }
}
