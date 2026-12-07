using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;

namespace Majorsilence.Crystal.Parser;

public sealed record NumericFormatTemplate(
    int Decimals,
    int Negative,
    bool Grouping,
    bool LeadingZero,
    bool SuppressZero,
    int Symbol,
    int SymbolPosition,
    string Thousands,
    string DecimalSep,
    string Currency,
    string? ZeroText,
    bool ReverseSign = false);

public sealed partial class RptParser
{
    public static NumericFormatTemplate? ExtractNumericTemplate(TslvRecord numericFormat) =>
        ExtractNumericFormat(numericFormat) is { } nf
            ? new(nf.Decimals, nf.Negative, nf.Grouping, nf.LeadingZero, nf.SuppressZero,
                  nf.Symbol, nf.SymbolPosition, nf.Thousands, nf.DecimalSep, nf.Currency, nf.ZeroText,
                  ExtractReverseSign(numericFormat))
            : null;

    private static bool ExtractReverseSign(TslvRecord numericFormat)
    {
        var ch = numericFormat.ParseChildren()
            .FirstOrDefault(c => c.Tag == TagNumericFormatInner && c.Data.Length >= 20);
        if (ch is null) return false;
        var d = ch.Data;
        int pos = 14;
        for (int i = 0; i < 3; i++)
        {
            if (pos + 4 > d.Length) return false;
            int len = (d[pos] << 24) | (d[pos + 1] << 16) | (d[pos + 2] << 8) | d[pos + 3];
            if (len < 0 || pos + 4 + len > d.Length) return false;
            pos += 4 + len;
        }
        return pos + 6 <= d.Length && (d[pos + 4] != 0 || d[pos + 5] != 0);
    }

    // Build a single numeric format string for any runtime combination of tag-249 overrides,
    // reusing the parser's own format builder.
    public static string? BuildDynamicNumericFormat(
        NumericFormatTemplate template,
        bool machineFormats,
        bool reserveRoom,
        int displayDecimals,
        bool? suppressZero = null,
        int? negative = null,
        bool? grouping = null,
        bool? leadingZero = null,
        int? symbolType = null,
        int? symbolPosition = null,
        string? currencySymbol = null,
        bool hasPositionFormula = false,
        bool hasNegativeFormula = false,
        bool hasSuppressZeroFormula = false)
    {
        int effectiveNegative = negative ?? (machineFormats && !hasNegativeFormula ? 1 : template.Negative);
        int effectivePosition = symbolPosition ?? (machineFormats && !hasPositionFormula ? 1 : template.SymbolPosition);
        bool effectiveGrouping = grouping ?? (machineFormats || template.Grouping);
        // SAP SP40 prints "0" (not blank) when Decimals = 0 even with EnableUseLeadZero = false.
        bool effectiveLeadingZero = displayDecimals == 0 || (leadingZero ?? (machineFormats || template.LeadingZero));
        bool effectiveSuppressZero = suppressZero ?? (!machineFormats || hasSuppressZeroFormula ? template.SuppressZero : false);
        int effectiveSymbol = symbolType ?? template.Symbol;
        string effectiveCurrency = currencySymbol ?? template.Currency;
        bool showSymbol = effectiveSymbol != 0 && effectiveCurrency.Length > 0;
        bool leadingSymbol = effectivePosition is 0 or 1;
        string? effectiveZeroText = effectiveSuppressZero || machineFormats || template.ZeroText is null
            ? null
            : showSymbol
                ? (leadingSymbol ? effectiveCurrency + template.ZeroText : template.ZeroText + effectiveCurrency)
                : template.ZeroText;
        // Pass "," when grouping is active so BuildNumericFormat emits "#,##0" / "#,###";
        // NumberFormatInfo.NumberGroupSeparator supplies the actual separator text at Format time.
        var record = new NumericFormatRecord(
            Decimals: Math.Clamp(displayDecimals, 0, 9),
            Negative: effectiveNegative,
            Grouping: effectiveGrouping,
            LeadingZero: effectiveLeadingZero,
            SuppressZero: effectiveSuppressZero,
            Symbol: effectiveSymbol,
            SymbolPosition: effectivePosition,
            Thousands: effectiveGrouping ? "," : "",
            DecimalSep: ".",
            Currency: effectiveCurrency,
            ZeroText: effectiveZeroText);
        return BuildNumericFormat(record, machineFormats: false, reserveRoom: reserveRoom);
    }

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
                bool showSym = type != 0 && symbolRecord.Currency.Length > 0;
                string? zeroText = machineFormats || positionedRecord.SuppressZero || positionedRecord.ZeroText is null
                    ? null
                    : showSym
                        ? (pos is 0 or 1 ? symbolRecord.Currency + positionedRecord.ZeroText : positionedRecord.ZeroText + symbolRecord.Currency)
                        : positionedRecord.ZeroText;
                string? built = BuildNumericFormat(positionedRecord with { Symbol = type, SymbolPosition = pos, ZeroText = zeroText }, effectiveMachine, reserveRoom);
                if (built is null) return null;
                formats[type][pos] = built;
            }
        }
        int defaultPosition = effectiveMachine ? 1 : nf.SymbolPosition;
        return (formats, nf.Symbol, defaultPosition, nf.Currency);
    }
}
