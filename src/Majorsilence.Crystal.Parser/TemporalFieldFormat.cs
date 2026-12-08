using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    public static string? ParameterFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type, string? parsed)
    {
        if (type is 9 or 10 or 15) return TemporalFieldFormat(records, start, end, type);
        if (type != 7) return parsed;
        // A Currency parameter uses the first of the two numeric records at its placement.
        var placement = records.Skip(start + 1).Take(end - start - 1);
        var currency = placement.Where(r => r.Tag == TagNumericFormat).Select(ExtractNumericFormat).FirstOrDefault(f => f.HasValue);
        bool system = placement.Any(r => r.Tag == TagCommonFormat && ExtractUsesMachineFormats(r));
        return currency is { } number ? BuildNumericFormat(number, system) ?? parsed : parsed;
    }

    /// <summary>Whether the placement between start and end is on the machine's formats ("use
    /// system default").</summary>
    public static bool PlacementUsesMachineFormats(IReadOnlyList<TslvRecord> records, int start, int end) =>
        records.Skip(start + 1).Take(end - start - 1).Any(r => r.Tag == TagCommonFormat && ExtractUsesMachineFormats(r));

    /// <summary>The order (0 date then time, 1 time then date, 2 date only, 3 time only) and the
    /// separator of the placement's date-time record; date, one space and time without one.</summary>
    public static (int Order, string Separator) PlacementDateTimeJoin(IReadOnlyList<TslvRecord> records, int start, int end)
    {
        for (int i = start + 1; i < end; i++)
            if (records[i].Tag == TagDateTimeFormat && ExtractDateTimeJoin(records[i]) is { } join) return join;
        return (0, " ");
    }

    // Formula declarations distinguish Date, Time and DateTime even though the RDL model
    // stores all three as DateTime. Each placement carries its own display records.
    public static string? TemporalFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type)
    {
        if (type is not (9 or 10 or 15)) return null;
        string? date = null, time = null;
        (int Order, string Separator)? join = null;
        bool system = false, longDate = false, dated = false;
        for (int i = start + 1; i < end; i++)
        {
            var record = records[i];
            if (record.Tag == TagCommonFormat) system |= ExtractUsesMachineFormats(record);
            else if (record.Tag == TagDateFormat)
            {
                date ??= ExtractDateFormat(record);
                if (!dated) (dated, longDate) = (true, ChoosesWindowsLongDate(record));
            }
            else if (record.Tag == TagTimeFormat) time ??= ExtractTimeFormat(record);
            else if (record.Tag == TagDateTimeFormat) join ??= ExtractDateTimeJoin(record);
        }
        // On the machine's formats a placement prints the printing machine's date (its long date
        // where the record chooses the Windows long date) and time; see MachineFormats.
        var machine = MachineFormats.Current;
        if (system || date == null) date = system && longDate ? machine.LongDatePattern : machine.ShortDatePattern;
        if (system || time == null) time = machine.TimePattern;
        if (type == 9) return date;
        if (type == 10) return time;
        // The date-time record's order and separator apply on the machine's formats too.
        if (join == null) return date + " " + time;
        return Joined(join.Value.Order, join.Value.Separator, date, time);
    }

    private static string Joined(int order, string separator, string date, string time) => order switch
    {
        0 => date + FormatLiteral(separator) + time,
        1 => time + FormatLiteral(separator) + date,
        3 => time,
        _ => date
    };

    // Byte 5 of the date record's tag-242 payload: 0 the Windows long date, 1 the short date.
    private static bool ChoosesWindowsLongDate(TslvRecord dateFormat) =>
        dateFormat.ParseChildren().FirstOrDefault(c => c.Tag == TagDateFormatInner && c.Data.Length >= 8) is { } ch && ch.Data[5] == 0;
}
