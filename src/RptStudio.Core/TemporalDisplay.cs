using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed class TemporalFormatOverrides
{
    internal int? DateOrder { get; set; }
    internal int? Year { get; set; }
    internal int? Month { get; set; }
    internal int? Day { get; set; }
    internal int? DayOfWeek { get; set; }
    internal int? DateWindowsDefault { get; set; }
    internal string? DatePrefix { get; set; }
    internal string? FirstDateSeparator { get; set; }
    internal string? SecondDateSeparator { get; set; }
    internal string? DateSuffix { get; set; }
    internal string? DayOfWeekSeparator { get; set; }
    internal int? DayOfWeekPosition { get; set; }

    internal int? TimeBase { get; set; }
    internal int? AmPmPosition { get; set; }
    internal int? Hour { get; set; }
    internal int? Minute { get; set; }
    internal int? Second { get; set; }
    internal string? AM { get; set; }
    internal string? PM { get; set; }
    internal string? HourSeparator { get; set; }
    internal string? MinuteSeparator { get; set; }

    internal int? DateTimeOrder { get; set; }
    internal string? DateTimeSeparator { get; set; }

    internal bool HasAnyValue =>
        DateOrder.HasValue || Year.HasValue || Month.HasValue || Day.HasValue ||
        DayOfWeek.HasValue || DateWindowsDefault.HasValue ||
        DatePrefix != null || FirstDateSeparator != null || SecondDateSeparator != null ||
        DateSuffix != null || DayOfWeekSeparator != null || DayOfWeekPosition.HasValue ||
        TimeBase.HasValue || AmPmPosition.HasValue || Hour.HasValue || Minute.HasValue || Second.HasValue ||
        AM != null || PM != null || HourSeparator != null || MinuteSeparator != null ||
        DateTimeOrder.HasValue || DateTimeSeparator != null;

    internal void ApplyDecoded(string property, string decoded)
    {
        switch (property)
        {
            case "DateOrder": DateOrder = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Year": Year = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Month": Month = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Day": Day = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "DayOfWeek": DayOfWeek = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "DateWindowsDefault": DateWindowsDefault = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "DatePrefix": DatePrefix = decoded; break;
            case "FirstDateSeparator": FirstDateSeparator = decoded; break;
            case "SecondDateSeparator": SecondDateSeparator = decoded; break;
            case "DateSuffix": DateSuffix = decoded; break;
            case "DayOfWeekSeparator": DayOfWeekSeparator = decoded; break;
            case "DayOfWeekPosition": DayOfWeekPosition = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "TimeBase": TimeBase = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "AmPmPosition": AmPmPosition = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Hour": Hour = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Minute": Minute = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "Second": Second = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "AM": AM = decoded; break;
            case "PM": PM = decoded; break;
            case "HourSeparator": HourSeparator = decoded; break;
            case "MinuteSeparator": MinuteSeparator = decoded; break;
            case "DateTimeOrder": DateTimeOrder = int.Parse(decoded, CultureInfo.InvariantCulture); break;
            case "DateTimeSeparator": DateTimeSeparator = decoded; break;
            default: throw new ArgumentException($"Unsupported temporal formatting property {property}.");
        }
    }
}

internal sealed record DateFormatTemplate(
    int Order, int Year, int Month, int Day, int DayOfWeek, int WindowsDefault,
    string Prefix, string FirstSep, string SecondSep, string Suffix, string DowSep, int DowPos);

internal sealed record TimeFormatTemplate(
    int TimeBase, int AmPmPosition, int Hour, int Minute, int Second,
    string AM, string PM, string HourSep, string MinuteSep);

internal sealed record DateTimeJoinTemplate(int Order, string Separator);

internal sealed record TemporalDisplay(
    byte FieldType,
    bool SystemDefaults,
    DateFormatTemplate? Date,
    TimeFormatTemplate? Time,
    DateTimeJoinTemplate? Join,
    IReadOnlyList<(string Property, string Label, ReportFormula Formula)> Formulas,
    bool IsFormula = false)
{
    internal bool HasFormulas => Formulas.Count > 0;
    internal bool HasCustomAmPm => !SystemDefaults && Time is { TimeBase: 0 } t &&
        (t.AM.Trim() != "AM" || t.PM.Trim() != "PM");
    internal bool HasStaticWindowsLong => SystemDefaults && Date is { WindowsDefault: 0 };
    // Crystal pads an hour, minute or second set to print without a leading zero to two places
    // with a space (" 9:41:30", " 0: 5: 7"), which no .NET pattern can say. A Time or DateTime
    // formula prints its time record, and its date-time record joins the date and the time, as
    // a database field's do; the parser gives a formula's object its date record alone.
    internal bool NeedsComposition => !SystemDefaults && FieldType is 10 or 15 &&
        (IsFormula || Time is { } t && (t.Hour == 1 || t.Minute == 1 || t.Second == 1));
    // On the machine's formats Crystal composes the time from the locale's settings, with no space
    // before AM/PM and a one-digit hour padded with a space (" 9:41:30AM"); see MachineFormats.
    internal bool HasMachineTime => SystemDefaults && FieldType is 10 or 15;
    internal bool NeedsFormatting => HasFormulas || HasCustomAmPm || HasStaticWindowsLong || NeedsComposition || HasMachineTime;

    internal static TemporalDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType,
        IReadOnlyList<NativeFormula?>? formulas = null)
    {
        if (fieldType is not (9 or 10 or 15)) return null;
        var blocks = control.FormatRecords(records).ToLookup(r => r.Tag);
        var common = blocks[241].FirstOrDefault()?.ParseChildren().FirstOrDefault(r => r.Tag == 240);
        bool system = common is { Data.Length: >= 4 } && common.ReadInt16BE(2) != 0;

        var dateRec = fieldType is 9 or 15 ? blocks[243].FirstOrDefault() : null;
        var timeRec = fieldType is 10 or 15 ? blocks[247].FirstOrDefault() : null;
        var joinRec = fieldType == 15 ? blocks[245].FirstOrDefault() : null;
        if (dateRec == null && timeRec == null && joinRec == null) return null;

        var dateTemplate = dateRec != null ? ReadDateTemplate(dateRec) : null;
        var timeTemplate = timeRec != null ? ReadTimeTemplate(timeRec) : null;
        var joinTemplate = joinRec != null ? ReadJoinTemplate(joinRec) : null;

        var list = new List<(string Property, string Label, ReportFormula Formula)>();
        void AddHook(TslvRecord? rec, int innerTag, int slot, string hookName, string property, string label)
        {
            if (rec == null || formulas == null) return;
            var hook = NativeConditions.Hooks(rec, innerTag, formulaPoolOnly: true).FirstOrDefault(h => h.Entry == slot);
            if (hook.Name == null || !hook.Name.Equals(hookName, StringComparison.OrdinalIgnoreCase)) return;
            if ((uint)hook.Ordinal >= (uint)formulas.Count || formulas[hook.Ordinal] is not { } stored ||
                !stored.Name.Equals(hook.Name, StringComparison.OrdinalIgnoreCase) ||
                NativeFormula.IsCommentsOnly(stored.Text, stored.Basic)) return;
            list.Add((property, label, stored.Expression));
        }

        if (dateRec != null)
        {
            AddHook(dateRec, 242, 0, "Date_Order", "DateOrder", "Date order");
            AddHook(dateRec, 242, 1, "Year_Type", "Year", "Year");
            AddHook(dateRec, 242, 2, "Month_Type", "Month", "Month");
            AddHook(dateRec, 242, 3, "Day_Type", "Day", "Day");
            AddHook(dateRec, 242, 4, "Day_Of_Week_Type", "DayOfWeek", "Day of week");
            AddHook(dateRec, 242, 5, "Date_Windows_Default_Type", "DateWindowsDefault", "Windows default");
            AddHook(dateRec, 242, 8, "Date_Zero_Separator", "DatePrefix", "Prefix");
            AddHook(dateRec, 242, 9, "Date_First_Separator", "FirstDateSeparator", "First separator");
            AddHook(dateRec, 242, 10, "Date_Second_Separator", "SecondDateSeparator", "Second separator");
            AddHook(dateRec, 242, 11, "Date_Third_Separator", "DateSuffix", "Suffix");
            AddHook(dateRec, 242, 12, "Day_Of_Week_Separator", "DayOfWeekSeparator", "Day of week separator");
            AddHook(dateRec, 242, 13, "Day_Of_Week_Position", "DayOfWeekPosition", "Day of week position");
        }
        if (timeRec != null)
        {
            AddHook(timeRec, 246, 0, "Time_Base", "TimeBase", "Clock");
            AddHook(timeRec, 246, 1, "AM_PM_Type", "AmPmPosition", "AM/PM position");
            AddHook(timeRec, 246, 2, "Hour_Type", "Hour", "Hour");
            AddHook(timeRec, 246, 3, "Minute_Type", "Minute", "Minute");
            AddHook(timeRec, 246, 4, "Second_Type", "Second", "Second");
            AddHook(timeRec, 246, 5, "Hour_Minute_Separator", "HourSeparator", "Hour separator");
            AddHook(timeRec, 246, 6, "Minute_Second_Separator", "MinuteSeparator", "Minute separator");
            AddHook(timeRec, 246, 7, "AM_String", "AM", "AM text");
            AddHook(timeRec, 246, 8, "PM_String", "PM", "PM text");
        }
        if (joinRec != null)
        {
            AddHook(joinRec, 244, 0, "Date_Time_Order", "DateTimeOrder", "Date and time order");
            AddHook(joinRec, 244, 1, "Date_Time_Separator_String", "DateTimeSeparator", "Separator");
        }

        return new(fieldType.Value, system, dateTemplate, timeTemplate, joinTemplate, list,
            control.Reference?.StartsWith('@') == true);
    }

    private static DateFormatTemplate? ReadDateTemplate(TslvRecord record)
    {
        var ch = record.ParseChildren().FirstOrDefault(c => c.Tag == 242 && c.Data.Length >= 8);
        if (ch == null) return null;
        var d = ch.Data;
        var strings = new List<string>(5);
        int pos = 8;
        while (strings.Count < 5 && pos < d.Length)
        {
            string? s = ch.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || s == null) break;
            strings.Add(s);
            pos += consumed;
        }
        if (strings.Count < 4) return null;
        string dowSep = strings.Count >= 5 ? strings[4] : "";
        int dowPos = strings.Count >= 5 && pos < d.Length ? d[pos] : 0;
        return new(d[0], d[1], d[2], d[3], d[4], d[5], strings[0], strings[1], strings[2], strings[3], dowSep, dowPos);
    }

    private static TimeFormatTemplate? ReadTimeTemplate(TslvRecord record)
    {
        var ch = record.ParseChildren().FirstOrDefault(c => c.Tag == 246 && c.Data.Length >= 5);
        if (ch == null) return null;
        var d = ch.Data;
        var strings = new List<string>(4);
        int pos = 5;
        while (strings.Count < 4 && pos < d.Length)
        {
            string? s = ch.ReadMutf8String(pos, out int consumed);
            if (consumed <= 0 || s == null) break;
            strings.Add(s);
            pos += consumed;
        }
        if (strings.Count < 4) return null;
        return new(d[0], d[1], d[2], d[3], d[4], strings[0], strings[1], strings[2], strings[3]);
    }

    private static DateTimeJoinTemplate? ReadJoinTemplate(TslvRecord record)
    {
        var ch = record.ParseChildren().FirstOrDefault(c => c.Tag == 244 && c.Data.Length >= 2);
        if (ch == null) return null;
        string? sep = ch.ReadMutf8String(1, out int consumed);
        return consumed > 0 && sep != null ? new(ch.Data[0], sep) : null;
    }

    internal static bool TryParseTemporal(string? raw, out DateTime value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (DateTime.TryParseExact(trimmed,
                ["yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd", "HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out value))
            return true;
        if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var ts))
        {
            value = new DateTime(1900, 1, 1).Add(ts);
            return true;
        }
        return DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out value) ||
               DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.None, out value);
    }

    internal static bool TryExtract(FormulaEngine.Answer answer, out DateTime value)
    {
        value = default;
        if (answer.Error != null) return false;
        if (!string.IsNullOrEmpty(answer.Iso) && TryParseTemporal(answer.Iso, out value)) return true;
        if (answer.Value.ValueKind == JsonValueKind.Object && answer.Value.TryGetProperty("iso", out var iso) &&
            iso.ValueKind == JsonValueKind.String && TryParseTemporal(iso.GetString(), out value)) return true;
        if (answer.Value.ValueKind == JsonValueKind.String && TryParseTemporal(answer.Value.GetString(), out value)) return true;
        return false;
    }

    internal string Format(DateTime value, TemporalFormatOverrides overrides, string? language)
    {
        // The machine's formats and the month and day names are the printing machine's, as they
        // are Crystal's (MachineFormats). Report.Language only carries number separators (de-DE
        // for '.' thousands and ',' decimals), so it does not choose them.
        var machine = MachineFormats.Current;
        string dateText = FieldType is 9 or 15 ? FormatDate(value, overrides, machine) : "";
        string timeText = FieldType is 10 or 15 ? FormatTime(value, overrides, machine) : "";
        if (FieldType == 9) return dateText;
        if (FieldType == 10) return timeText;
        // The date-time record's order and separator apply on the machine's formats too: SP40
        // prints "3/4/2019  12:05:07AM" with the record's default two spaces.
        return MachineFormats.Join(overrides.DateTimeOrder ?? Join?.Order ?? 0, overrides.DateTimeSeparator ?? Join?.Separator ?? " ",
            dateText, timeText);
    }

    private string FormatDate(DateTime value, TemporalFormatOverrides o, MachineFormats machine)
    {
        var culture = CultureInfo.InvariantCulture;
        var names = machine.Names;
        var d = Date;
        bool useSys = SystemDefaults || d == null;
        bool hasWinDefFormula = Formulas.Any(f => f.Property == "DateWindowsDefault");
        bool hasComponentOverride = o.DateOrder.HasValue || o.Year.HasValue || o.Month.HasValue || o.Day.HasValue ||
            o.DayOfWeek.HasValue || o.DatePrefix != null || o.FirstDateSeparator != null ||
            o.SecondDateSeparator != null || o.DateSuffix != null || o.DayOfWeekSeparator != null || o.DayOfWeekPosition.HasValue;
        if (hasWinDefFormula)
        {
            int effectiveWinDef = o.DateWindowsDefault ?? (d?.WindowsDefault ?? 1);
            if (effectiveWinDef == 0) return machine.LongDate(value);
            if (effectiveWinDef == 1) return machine.ShortDate(value);
            if (useSys && !hasComponentOverride) return MachineDate(value, machine, d);
        }
        else if (useSys && !hasComponentOverride) return MachineDate(value, machine, d);

        int order = o.DateOrder ?? (useSys ? 2 : d!.Order);
        int yearMode = o.Year ?? (useSys ? 1 : d!.Year);
        int monthMode = o.Month ?? (useSys ? 0 : d!.Month);
        int dayMode = o.Day ?? (useSys ? 0 : d!.Day);
        int dowMode = o.DayOfWeek ?? (useSys ? 2 : d!.DayOfWeek);
        string prefix = o.DatePrefix ?? (useSys ? "" : d!.Prefix);
        string firstSep = o.FirstDateSeparator ?? (useSys ? "/" : d!.FirstSep);
        string secondSep = o.SecondDateSeparator ?? (useSys ? "/" : d!.SecondSep);
        string suffix = o.DateSuffix ?? (useSys ? "" : d!.Suffix);
        string dowSep = o.DayOfWeekSeparator ?? (useSys ? "" : d!.DowSep);
        int dowPos = o.DayOfWeekPosition ?? (useSys ? 0 : d!.DowPos);

        string? year = yearMode switch
        {
            0 => value.ToString("yy", culture),
            1 => value.ToString("yyyy", culture),
            _ => null
        };
        string? day = DayText(value, dayMode);
        string? month = MonthText(value, monthMode, names, genitive: day != null);

        string?[] ordered = order switch
        {
            0 => [year, month, day],
            1 => [day, month, year],
            _ => [month, day, year]
        };
        var parts = ordered.Where(p => p != null).ToList();
        string body = parts.Count switch
        {
            3 => parts[0] + firstSep + parts[1] + secondSep + parts[2],
            2 => parts[0] + (ordered[0] == null ? secondSep : firstSep) + parts[1],
            1 => parts[0]!,
            _ => ""
        };
        string result = prefix + body + suffix;
        string? dow = DayOfWeekText(value, dowMode, names);
        if (dow != null)
            result = dowPos == 1 ? result + dowSep + dow : dow + dowSep + result;
        return result;
    }

    // On the machine's formats each part starts from the machine's clock; a formula can still change it.
    private string FormatTime(DateTime value, TemporalFormatOverrides o, MachineFormats machine)
    {
        var t = Time;
        if (SystemDefaults || t == null) t = MachineClock(machine);
        return MachineFormats.ComposeTime(value, (o.TimeBase ?? t.TimeBase) == 0, (o.AmPmPosition ?? t.AmPmPosition) != 1,
            o.Hour ?? t.Hour, o.Minute ?? t.Minute, o.Second ?? t.Second, o.AM ?? t.AM, o.PM ?? t.PM,
            o.HourSeparator ?? t.HourSep, o.MinuteSeparator ?? t.MinuteSep);
    }

    // The machine's clock as a time record, the parts Crystal composes the machine's time from.
    private static TimeFormatTemplate MachineClock(MachineFormats machine) => new(machine.TwelveHour ? 0 : 1,
        machine.DesignatorFirst ? 0 : 1, machine.HourLeadingZero ? 0 : 1, 0, 0, machine.AM, machine.PM, machine.TimeSeparator, machine.TimeSeparator);

    // On the machine's formats a date prints the machine's long date where its record chooses the
    // Windows long date, and its short date otherwise.
    private static string MachineDate(DateTime value, MachineFormats machine, DateFormatTemplate? record)
    {
        if (record?.WindowsDefault == 0) return machine.LongDate(value);
        return machine.ShortDate(value);
    }

    private static string? DayText(DateTime value, int mode)
    {
        if (mode == 0) return value.Day.ToString(CultureInfo.InvariantCulture);
        if (mode == 1) return value.Day.ToString("00", CultureInfo.InvariantCulture);
        return null;
    }

    // A month name next to the day's number takes its genitive form, as .NET gives it to the report
    // engine for the same format; the two forms differ in a few languages only.
    private static string? MonthText(DateTime value, int mode, DateTimeFormatInfo names, bool genitive)
    {
        if (mode == 0) return value.Month.ToString(CultureInfo.InvariantCulture);
        if (mode == 1) return value.Month.ToString("00", CultureInfo.InvariantCulture);
        if (mode == 2) return genitive ? names.AbbreviatedMonthGenitiveNames[value.Month - 1] : names.AbbreviatedMonthNames[value.Month - 1];
        if (mode == 3) return genitive ? names.MonthGenitiveNames[value.Month - 1] : names.MonthNames[value.Month - 1];
        return null;
    }

    private static string? DayOfWeekText(DateTime value, int mode, DateTimeFormatInfo names)
    {
        if (mode == 0) return names.GetAbbreviatedDayName(value.DayOfWeek);
        if (mode == 1) return names.GetDayName(value.DayOfWeek);
        return null;
    }
}
