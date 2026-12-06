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

    // Formula declarations distinguish Date, Time and DateTime even though the RDL model
    // stores all three as DateTime. Each placement carries its own display records.
    public static string? TemporalFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type)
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
        if (system || join == null) return date + " " + time;
        string separator = FormatLiteral(join.Value.Separator);
        return join.Value.Order switch { 0 => date + separator + time, 1 => time + separator + date, 3 => time, _ => date };
    }
}
