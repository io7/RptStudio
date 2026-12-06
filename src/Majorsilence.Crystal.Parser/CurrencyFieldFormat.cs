using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    // Build the three symbol-type numeric patterns (0 none, 1 fixed, 2 floating) directly
    // from the active native tag-249 block, reusing the parser's own format builder.
    public static (string[] Formats, int SymbolType, string StoredSymbol)? CurrencyFormats(
        TslvRecord numericFormat, bool machineFormats, bool hasSymbolFormula, bool reserveRoom)
    {
        if (ExtractNumericFormat(numericFormat) is not { } nf) return null;
        var template = nf.Decimals == 10 ? nf with { Decimals = 0 } : nf;
        var symbolRecord = !hasSymbolFormula ? template : template with { Currency = ObjectFormat.CurrencySymbolStandIn };
        var formats = Enumerable.Range(0, 3)
            .Select(type => BuildNumericFormat(symbolRecord with { Symbol = type }, machineFormats, reserveRoom))
            .ToArray();
        return formats.All(f => f is not null) ? (formats.Select(f => f!).ToArray(), nf.Symbol, nf.Currency) : null;
    }
}
