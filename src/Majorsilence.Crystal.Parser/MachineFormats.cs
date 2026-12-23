using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Majorsilence.Crystal.Parser;

/// <summary>
/// The date and time an object on "use system default" prints: the printing machine's short or
/// long date, and its time as Crystal composes it. Crystal builds that time from the locale's
/// settings (a 12- or 24-hour clock, a leading zero or not, the separator, the AM and PM strings),
/// puts no space before AM or PM, and pads an hour without a leading zero to two places with a
/// space: an en-US machine prints "12:05:07AM" and " 9:41:30AM", an nb-NO one "00:05:07". SP40
/// printed the same report so under the en-US, nb-NO, de-DE and en-GB thread locales.
///
/// On Windows the patterns and AM/PM strings are the Windows regional settings, which Crystal
/// reads. .NET's culture data differs from them for some locales: en-GB's long date is
/// "dd MMMM yyyy" in Windows and "dddd, d MMMM yyyy" in .NET. Other systems use .NET's data.
/// Month and day names are .NET's everywhere, because the report engine prints explicit formats
/// with them. An invariant culture (a container, the C locale) prints en-US's formats.
/// </summary>
public sealed class MachineFormats
{
    private static readonly ConditionalWeakTable<CultureInfo, MachineFormats> Cache = new();

    private static readonly MachineFormats English = new(CultureInfo.InvariantCulture.DateTimeFormat,
        "M/d/yyyy", "dddd, MMMM d, yyyy", "h:mm:ss tt", "AM", "PM");

    private MachineFormats(DateTimeFormatInfo names, string shortDate, string longDate, string time, string am, string pm)
    {
        Names = names;
        ShortDatePattern = shortDate;
        LongDatePattern = longDate;
        (TwelveHour, HourLeadingZero, TimeSeparator, DesignatorFirst) = ReadClock(time);
        AM = am;
        PM = pm;
        string hour = TwelveHour ? "h" : "H";
        if (HourLeadingZero) hour += hour;
        string separator = Literal(TimeSeparator);
        TimePattern = hour + separator + "mm" + separator + "ss";
        if (TwelveHour && DesignatorFirst) TimePattern = "tt" + TimePattern;
        else if (TwelveHour) TimePattern += "tt";
    }

    public static MachineFormats Current => For(CultureInfo.CurrentCulture);

    public static MachineFormats For(CultureInfo culture)
    {
        if (culture.Name.Length == 0) return English;
        return Cache.GetValue(culture, FromCulture);
    }

    /// <summary>The month and day names, for the date patterns and for explicit formats.</summary>
    public DateTimeFormatInfo Names { get; }
    public string ShortDatePattern { get; }
    public string LongDatePattern { get; }
    public bool TwelveHour { get; }
    public bool HourLeadingZero { get; }
    public string TimeSeparator { get; }
    public bool DesignatorFirst { get; }
    public string AM { get; }
    public string PM { get; }

    /// <summary>
    /// The time as a .NET pattern, for a caller that hands the report engine a pattern. It prints
    /// the composed time except where the hour has no leading zero, which Crystal pads with a
    /// space and no pattern can, and its AM and PM come from the formatting culture.
    /// </summary>
    public string TimePattern { get; }

    public string ShortDate(DateTime value) => Format(value, ShortDatePattern);

    public string LongDate(DateTime value) => Format(value, LongDatePattern);

    public string Time(DateTime value) =>
        ComposeTime(value, TwelveHour, DesignatorFirst, HourLeadingZero ? 0 : 1, 0, 0, AM, PM, TimeSeparator, TimeSeparator);

    /// <summary>
    /// The time in the machine's own time format, the text that Crystal's Now returns: "6:41:47 AM"
    /// on an en-US machine, where a placed time prints " 6:41:47AM". SP40 was measured in en-US only.
    /// Outside Windows .NET puts a narrow no-break space before AM and PM; Windows and SP40 a space.
    /// </summary>
    public string ClockText(DateTime value) =>
        value.ToString(this == English ? "h:mm:ss tt" : "T", Names).Replace('\u202F', ' ');

    /// <summary>A Date prints the short date, a Time the time, and a DateTime both, in the order
    /// and with the separator of its date-time record.</summary>
    public string Text(byte type, DateTime value, int order, string separator)
    {
        if (type == 9) return ShortDate(value);
        if (type == 10) return Time(value);
        return Join(order, separator, ShortDate(value), Time(value));
    }

    /// <summary>The date-time record's join: 0 the date first, 1 the time first, 2 the date
    /// alone, 3 the time alone.</summary>
    public static string Join(int order, string separator, string date, string time) => order switch
    {
        0 => date + separator + time,
        1 => time + separator + date,
        3 => time,
        _ => date
    };

    /// <summary>
    /// A time as Crystal composes it from its parts. The hour, minute and second print with a
    /// leading zero (mode 0), without one (1) or not at all (2). A part without a leading zero
    /// still takes two places, padded with a space (" 9:41:30", " 0: 5: 7"). A 12-hour clock adds
    /// the AM or PM string as it is, with no space, before or after the time.
    /// </summary>
    public static string ComposeTime(DateTime value, bool twelveHour, bool designatorFirst, int hourMode, int minuteMode,
        int secondMode, string am, string pm, string hourSeparator, string minuteSeparator)
    {
        int clockHour = value.Hour;
        if (twelveHour && clockHour == 0) clockHour = 12;
        else if (twelveHour && clockHour > 12) clockHour -= 12;
        string? hour = Part(clockHour, hourMode), minute = Part(value.Minute, minuteMode), second = Part(value.Second, secondMode);
        var text = new StringBuilder();
        if (hour != null) text.Append(hour);
        if (minute != null)
        {
            if (text.Length > 0) text.Append(hourSeparator);
            text.Append(minute);
        }
        if (second != null)
        {
            if (text.Length > 0) text.Append(minute != null ? minuteSeparator : hourSeparator);
            text.Append(second);
        }
        string body = text.ToString();
        if (!twelveHour) return body;
        string designator = value.Hour < 12 ? am : pm;
        if (designatorFirst) return designator + body;
        return body + designator;
    }

    private static string? Part(int value, int mode)
    {
        if (mode == 0) return value.ToString("00", CultureInfo.InvariantCulture);
        if (mode == 1) return value.ToString(CultureInfo.InvariantCulture).PadLeft(2);
        return null;
    }

    // A one-letter .NET pattern is a standard format ("d" is the short date), so it is marked custom.
    private string Format(DateTime value, string pattern) => value.ToString(pattern.Length == 1 ? "%" + pattern : pattern, Names);

    private static MachineFormats FromCulture(CultureInfo culture)
    {
        var names = culture.DateTimeFormat;
        if (OperatingSystem.IsWindows() && WindowsSettings(culture.Name, culture.UseUserOverride) is { } windows)
            return new(names, windows.ShortDate, windows.LongDate, windows.Time, windows.AM, windows.PM);
        return new(names, names.ShortDatePattern, names.LongDatePattern, names.LongTimePattern, names.AMDesignator, names.PMDesignator);
    }

    /// <summary>
    /// The clock a time pattern describes, read as Windows reads its time format into its 12/24-hour,
    /// leading-zero, separator and AM/PM-position settings: the first hour field decides the clock
    /// and the leading zero, the text between it and the minutes is the separator, and a "t" before
    /// the hour puts AM/PM first. Crystal always prints the minutes and seconds with leading zeros.
    /// </summary>
    internal static (bool TwelveHour, bool LeadingZero, string Separator, bool DesignatorFirst) ReadClock(string pattern)
    {
        char hour = 'h';
        int hourAt = -1, hourLength = 0, designatorAt = -1;
        string separator = ":";
        var between = new StringBuilder();
        bool afterHour = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c is '\'' or '"')
            {
                int end = pattern.IndexOf(c, i + 1);
                if (end < 0) end = pattern.Length;
                if (afterHour) between.Append(pattern, i + 1, end - i - 1);
                i = end;
                continue;
            }
            if (c == '\\' && i + 1 < pattern.Length)
            {
                if (afterHour) between.Append(pattern[++i]);
                else i++;
                continue;
            }
            int run = 1;
            while (i + run < pattern.Length && pattern[i + run] == c) run++;
            if (c is 'h' or 'H')
            {
                if (hourAt < 0) (hourAt, hour, hourLength, afterHour) = (i, c, run, true);
            }
            else if (c == 'm')
            {
                if (afterHour) (separator, afterHour) = (between.ToString(), false);
            }
            else if (c == 't')
            {
                if (designatorAt < 0) designatorAt = i;
            }
            else if (c != 's' && afterHour) between.Append(pattern, i, run);
            i += run - 1;
        }
        return (hour == 'h', hourLength >= 2, separator, designatorAt >= 0 && designatorAt < hourAt);
    }

    /// <summary>
    /// A Windows date picture as a .NET pattern. Windows prints every character but the d, M, y
    /// and g fields as itself, and quoted text without its quotes. .NET reads more characters
    /// ("/" as the culture's date separator, ":" and the letters of its time fields), so
    /// everything but those fields is quoted.
    /// </summary>
    internal static string DatePattern(string picture)
    {
        var pattern = new StringBuilder();
        var literal = new StringBuilder();
        for (int i = 0; i < picture.Length; i++)
        {
            char c = picture[i];
            if (c == '\'')
            {
                int end = picture.IndexOf('\'', i + 1);
                if (end < 0) end = picture.Length;
                literal.Append(picture, i + 1, end - i - 1);
                i = end;
            }
            else if (c is 'd' or 'M' or 'y' or 'g')
            {
                pattern.Append(Literal(literal.ToString())).Append(c);
                literal.Clear();
            }
            else literal.Append(c);
        }
        return pattern.Append(Literal(literal.ToString())).ToString();
    }

    // Literal text in a .NET pattern: quoted, or each character escaped where the text holds a quote.
    private static string Literal(string text)
    {
        if (text.Length == 0) return "";
        if (text.Contains('\'')) return string.Concat(text.Select(c => "\\" + c));
        return "'" + text + "'";
    }

    private const uint NoUserOverride = 0x80000000, LocaleShortDate = 0x1F, LocaleLongDate = 0x20,
        LocaleTimeFormat = 0x1003, LocaleAM = 0x28, LocalePM = 0x29;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetLocaleInfoEx(string localeName, uint type, [Out] char[]? data, int size);

    // The regional settings of a Windows locale; the user's own changes apply to the user's locale
    // where the culture takes them, as .NET's CurrentCulture does.
    private static (string ShortDate, string LongDate, string Time, string AM, string PM)? WindowsSettings(string locale, bool userOverride)
    {
        string? Setting(uint type)
        {
            uint flags = type | (userOverride ? 0 : NoUserOverride);
            int size = GetLocaleInfoEx(locale, flags, null, 0);
            if (size <= 0) return null;
            var buffer = new char[size];
            int written = GetLocaleInfoEx(locale, flags, buffer, size);
            if (written <= 0) return null;
            return new string(buffer, 0, written - 1);
        }
        if (Setting(LocaleShortDate) is not { } shortDate || Setting(LocaleLongDate) is not { } longDate ||
            Setting(LocaleTimeFormat) is not { } time || Setting(LocaleAM) is not { } am || Setting(LocalePM) is not { } pm) return null;
        return (DatePattern(shortDate), DatePattern(longDate), time, am, pm);
    }
}
