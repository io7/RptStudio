using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed partial class RptParser
{
    // Build the 3x4 matrix of (symbolType 0..2) x (symbolPosition 0..3) numeric patterns directly
    // from the active native tag-249 block, reusing the parser's own format builder.
    public static (string[][] Formats, int SymbolType, int SymbolPosition, string StoredSymbol)? CurrencyFormats(
        TslvRecord numericFormat, bool machineFormats, bool hasSymbolFormula, bool hasPositionFormula, bool reserveRoom)
    {
        if (ExtractNumericFormat(numericFormat) is not { } nf) return null;
        var template = nf.Decimals == 10 ? nf with { Decimals = 0 } : nf;
        var symbolRecord = !hasSymbolFormula ? template : template with { Currency = ObjectFormat.CurrencySymbolStandIn };
        // When System Defaults is enabled with a Currency_Position_Type formula, SAP SP40 keeps
        // the system leading-minus negative format (1) while honoring the formula's position 0..3
        // and falling back to stored nf.SymbolPosition on DefaultAttribute / Null.
        var positionedRecord = machineFormats && hasPositionFormula ? symbolRecord with { Negative = 1 } : symbolRecord;
        bool effectiveMachine = machineFormats && !hasPositionFormula;
        var formats = new string[3][];
        for (int type = 0; type < 3; type++)
        {
            formats[type] = new string[4];
            for (int pos = 0; pos < 4; pos++)
            {
                string? built = BuildNumericFormat(positionedRecord with { Symbol = type, SymbolPosition = pos }, effectiveMachine, reserveRoom);
                if (built is null) return null;
                formats[type][pos] = built;
            }
        }
        int defaultPosition = effectiveMachine ? 1 : nf.SymbolPosition;
        return (formats, nf.Symbol, defaultPosition, nf.Currency);
    }
}
