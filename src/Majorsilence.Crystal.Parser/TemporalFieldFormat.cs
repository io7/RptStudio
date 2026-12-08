using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    public static string? ParameterFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type, string? parsed)
    {
        // How SP40 joins a DateTime parameter's date and time on the machine's formats is not
        // observed yet; a parameter keeps one space there.
        if (type is 9 or 10 or 15) return TemporalFieldFormat(records, start, end, type, machineJoin: false);
        if (type != 7) return parsed;
        // A Currency parameter uses the first of the two numeric records at its placement.
        var placement = records.Skip(start + 1).Take(end - start - 1);
        var currency = placement.Where(r => r.Tag == TagNumericFormat).Select(ExtractNumericFormat).FirstOrDefault(f => f.HasValue);
        bool system = placement.Any(r => r.Tag == TagCommonFormat && ExtractUsesMachineFormats(r));
        return currency is { } number ? BuildNumericFormat(number, system) ?? parsed : parsed;
    }

    // Formula declarations distinguish Date, Time and DateTime even though the RDL model
    // stores all three as DateTime. Each placement carries its own display records.
    public static string? TemporalFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type, bool machineJoin = true)
    {
        if (type is not (9 or 10 or 15)) return null;
        string? date = null, time = null;
        (int Order, string Separator)? join = null;
        bool system = false;
        for (int i = start + 1; i < end; i++)
        {
            var record = records[i];
            if (record.Tag == TagCommonFormat) system |= ExtractUsesMachineFormats(record);
            else if (record.Tag == TagDateFormat) date ??= ExtractDateFormat(record);
            else if (record.Tag == TagTimeFormat) time ??= ExtractTimeFormat(record);
            else if (record.Tag == TagDateTimeFormat) join ??= ExtractDateTimeJoin(record);
        }
        // The print worker uses Crystal's English system display for scalar formula results.
        if (system || date == null) date = "M/d/yyyy";
        if (system || time == null) time = "h:mm:sstt";
        if (type == 9) return date;
        if (type == 10) return time;
        // The date-time record's order and separator apply on the machine's formats too.
        if (join == null || system && !machineJoin) return date + " " + time;
        return Joined(join.Value.Order, join.Value.Separator, date, time);
    }

    private static string Joined(int order, string separator, string date, string time) => order switch
    {
        0 => date + FormatLiteral(separator) + time,
        1 => time + FormatLiteral(separator) + date,
        3 => time,
        _ => date
    };

    // On the machine's formats Crystal prints a Time field's time alone, and a DateTime field's
    // date and time in its date-time record's order with that record's separator (two spaces
    // unless the report changed it): "3/4/2019  12:05:07AM", "12:05:07AM on 3/4/2019". The
    // date and the time themselves stay the printing machine's short date and long time. The
    // parser leaves such an object unformatted, which printed the engine's general date and
    // time, and a Time formula its date as well.
    public static string? MachineTemporalFormat(byte type, int order, string separator, string shortDate, string longTime) =>
        type switch
        {
            10 => "T",
            15 => order switch { 2 => "d", 3 => "T", _ => Joined(order, separator, shortDate, longTime) },
            _ => null
        };
}
