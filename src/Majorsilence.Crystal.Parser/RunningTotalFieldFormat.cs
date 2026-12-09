using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    // A running total prints in the type its operation gives (value types 4 Int32, 6 Number,
    // 7 Currency, 9 Date, 10 Time, 15 DateTime), whatever type its own record declares. On the
    // machine's formats Crystal prints a count without decimals, a number with two and a
    // currency value with the machine's symbol, not the symbol the object stores.
    public static string? RunningTotalFieldFormat(IReadOnlyList<TslvRecord> records, int start, int end, byte type, string machineCurrency)
    {
        if (type is 9 or 10 or 15) return TemporalFieldFormat(records, start, end, type);
        if (type is not (4 or 6 or 7)) return null;
        var placement = records.Skip(start + 1).Take(end - start - 1).ToArray();
        bool system = placement.Any(r => r.Tag == TagCommonFormat && ExtractUsesMachineFormats(r));
        var numbers = placement.Where(r => r.Tag == TagNumericFormat).Select(ExtractNumericFormat).Where(f => f.HasValue)
            .Select(f => f!.Value).ToArray();
        if (numbers.Length == 0) return null;
        // A scalar field stores its currency format first and its number format second.
        var stored = numbers.Length == 1 || type == 7 ? numbers[0] : numbers[1];
        if (!system) return BuildNumericFormat(stored, machineFormats: false);
        var machine = new NumericFormatRecord(Decimals: type == 4 ? 0 : 2, Negative: 1, Grouping: true, LeadingZero: true,
            SuppressZero: false, Symbol: type == 7 ? 2 : 0, SymbolPosition: 1, Thousands: ",", DecimalSep: ".",
            Currency: type == 7 ? machineCurrency : "", ZeroText: null);
        return BuildNumericFormat(machine, machineFormats: true);
    }
}
