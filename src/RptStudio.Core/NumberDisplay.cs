using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

internal sealed record CurrencyDisplay(
    IReadOnlyList<IReadOnlyList<string>> FormatsBySymbolTypeAndPosition,
    int SymbolType,
    int SymbolPosition,
    string StoredSymbol,
    ReportFormula? SymbolFormula,
    ReportFormula? SymbolTypeFormula,
    ReportFormula? SymbolPositionFormula)
{
    internal bool HasFormulas => SymbolFormula != null || SymbolTypeFormula != null || SymbolPositionFormula != null;

    internal string ResolvePattern(int? symbolType, string? symbol, int? symbolPosition = null)
    {
        int typeIndex = symbolType is >= 0 and <= 2 ? symbolType.Value : SymbolType;
        if (typeIndex is < 0 or > 2) typeIndex = 0;
        var byPosition = FormatsBySymbolTypeAndPosition[typeIndex];
        int posIndex = symbolPosition is >= 0 and <= 3 ? symbolPosition.Value : SymbolPosition;
        if ((uint)posIndex >= (uint)byPosition.Count) posIndex = 0;
        string pattern = byPosition[posIndex];
        if (!pattern.Contains(ObjectFormat.CurrencySymbolStandIn, StringComparison.Ordinal))
            return pattern;
        string actual = (symbol ?? StoredSymbol).Replace("\"", "", StringComparison.Ordinal);
        return pattern.Replace(ObjectFormat.CurrencySymbolStandIn, actual, StringComparison.Ordinal);
    }
}

internal sealed record NumberDisplay(int Decimals, int? SystemDecimals, int RoundPlaces)
{
    private string? GroupSeparator { get; init; }
    private string? DecimalSeparator { get; init; }
    private string? StoredCurrencySymbol { get; init; }
    private string? DefaultPattern { get; init; }
    internal CurrencyDisplay? Currency { get; init; }
    internal int DefaultDecimals => SystemDecimals ?? Decimals;

    internal static NumberDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType,
        IReadOnlyList<NativeFormula?>? formulas = null, ObjectFormat? format = null, bool reserveRoom = true)
    {
        if (fieldType is not { } type || type > 7) return null;
        var blocks = control.FormatRecords(records).ToLookup(r => r.Tag);
        var field = Select(blocks[249], type);
        if (field?.ParseChildren().FirstOrDefault(r => r.Tag == 248) is not { Data.Length: >= 10 } numeric ||
            numeric.Data[8] > 10 || numeric.Data[9] > 22) return null;
        var common = blocks[241].FirstOrDefault()?.ParseChildren().FirstOrDefault(r => r.Tag == 240);
        bool system = common is { Data.Length: >= 4 } && common.ReadInt16BE(2) == 1;
        bool count = control.Reference?.StartsWith("Count of ", StringComparison.OrdinalIgnoreCase) == true ||
            control.Reference?.StartsWith("DistinctCount of ", StringComparison.OrdinalIgnoreCase) == true;
        string? thousands = numeric.ReadMutf8String(14, out int size);
        int decSize = 0;
        string? decimalSymbol = size > 0 ? numeric.ReadMutf8String(14 + size, out decSize) : null;
        string? storedSymbol = size > 0 && decSize > 0 ? numeric.ReadMutf8String(14 + size + decSize, out _) : null;
        var currency = ReadCurrency(field, system, reserveRoom, formulas, format, storedSymbol);
        string? defaultPattern = format?.FormatString == null &&
            Majorsilence.Crystal.Parser.RptParser.CurrencyFormats(field, system, hasSymbolFormula: false, hasPositionFormula: false, reserveRoom) is { } fallback
            ? fallback.Formats[fallback.SymbolType is >= 0 and <= 2 ? fallback.SymbolType : 0][fallback.SymbolPosition is >= 0 and <= 3 ? fallback.SymbolPosition : 0] : null;
        return new(numeric.Data[8], system ? type <= 5 || count ? 0 : 2 : null, 11 - numeric.Data[9])
        {
            GroupSeparator = !system && numeric.Data[4] != 0 ? thousands : null,
            DecimalSeparator = !system ? decimalSymbol : null,
            StoredCurrencySymbol = storedSymbol,
            DefaultPattern = defaultPattern,
            Currency = currency
        };
    }

    private static CurrencyDisplay? ReadCurrency(TslvRecord field, bool system, bool reserveRoom,
        IReadOnlyList<NativeFormula?>? formulas, ObjectFormat? format, string? storedSymbol)
    {
        ReportFormula? ResolveHook(int slot, string name)
        {
            if (formulas == null) return null;
            var hook = NativeConditions.Hooks(field, 248, formulaPoolOnly: true).FirstOrDefault(h => h.Entry == slot);
            if (hook.Name == null || !hook.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return null;
            if ((uint)hook.Ordinal >= (uint)formulas.Count || formulas[hook.Ordinal] is not { } formula ||
                !formula.Name.Equals(hook.Name, StringComparison.OrdinalIgnoreCase) ||
                NativeFormula.IsCommentsOnly(formula.Text, formula.Basic))
                return null;
            return formula.Expression;
        }
        var symbolFormula = ResolveHook(11, "Currency_Symbol")
            ?? (format?.CurrencySymbolFormula is { } sf ? new ReportFormula(sf) : null);
        var typeFormula = ResolveHook(6, "Currency_Symbol_Type")
            ?? (format?.CurrencySymbolTypeFormula is { } tf ? new ReportFormula(tf) : null);
        var positionFormula = ResolveHook(8, "Currency_Position_Type");
        if (symbolFormula == null && typeFormula == null && positionFormula == null) return null;

        if (positionFormula == null && format?.FormatsBySymbolType is { Count: 3 } existing &&
            (symbolFormula == null || existing[1].Contains(ObjectFormat.CurrencySymbolStandIn, StringComparison.Ordinal) ||
             existing[2].Contains(ObjectFormat.CurrencySymbolStandIn, StringComparison.Ordinal)))
            return new(existing.Select(f => (IReadOnlyList<string>)[f]).ToArray(), format.CurrencySymbolType, 0, storedSymbol ?? "", symbolFormula, typeFormula, null);

        if (Majorsilence.Crystal.Parser.RptParser.CurrencyFormats(field, system, symbolFormula != null, positionFormula != null, reserveRoom) is not { } built)
            return null;
        return new(built.Formats, built.SymbolType, built.SymbolPosition, built.StoredSymbol, symbolFormula, typeFormula, positionFormula);
    }

    internal CurrencyDisplay? ResolveCurrency(ObjectFormat? format)
    {
        if (Currency is { HasFormulas: true }) return Currency;
        if (format?.FormatsBySymbolType is not { Count: 3 } formats ||
            format.CurrencySymbolFormula == null && format.CurrencySymbolTypeFormula == null)
            return null;
        return new(formats.Select(f => (IReadOnlyList<string>)[f]).ToArray(), format.CurrencySymbolType, 0, StoredCurrencySymbol ?? "",
            format.CurrencySymbolFormula == null ? null : new ReportFormula(format.CurrencySymbolFormula),
            format.CurrencySymbolTypeFormula == null ? null : new ReportFormula(format.CurrencySymbolTypeFormula),
            null);
    }

    internal string? ResolvePattern(string? fallbackPattern, int? symbolType, string? symbol, int? symbolPosition = null) =>
        Currency is { HasFormulas: true } ? Currency.ResolvePattern(symbolType, symbol, symbolPosition) : fallbackPattern ?? DefaultPattern;

    internal static TslvRecord? Select(IEnumerable<TslvRecord> records, byte type)
    {
        var formats = records.ToArray();
        // A scalar field stores currency first and number second. A cross-tab cell stores its active format.
        return formats.Length switch { 1 => formats[0], 2 => formats[type == 7 ? 0 : 1], _ => null };
    }

    internal ObjectFormat Apply(ObjectFormat format)
    {
        if (SystemDecimals is not { } decimals || decimals == Decimals || format.FormatString == null) return format;
        // Keep quoted literals, currency, negative and zero sections while selecting the
        // machine's displayed precision instead of a dormant custom decimal setting.
        return format with { FormatString = WithDecimals(format.FormatString, decimals) };
    }

    private static string WithDecimals(string? format, int decimals, bool groupDigits = false)
    {
        string fraction = decimals == 0 ? "" : "." + new string('0', decimals);
        return Regex.Replace(format ?? "#,##0", @"""[^""]*""|'[^']*'|(?<integer>[#,0]+)(?:\.[0#]+)?",
            match =>
            {
                var integer = match.Groups["integer"];
                if (!integer.Success) return match.Value;
                string digits = groupDigits && !integer.Value.Contains(',') ? "#,##" + integer.Value : integer.Value;
                return digits + fraction;
            });
    }

    internal int DefaultRoundPlaces => SystemDecimals ?? RoundPlaces;

    internal string Format(decimal value, int? decimals, int? roundPlaces, string? pattern, string? language)
    {
        int displayDecimals = decimals ?? DefaultDecimals;
        int effectiveRounding = roundPlaces ?? DefaultRoundPlaces;
        var culture = string.IsNullOrEmpty(language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language);
        // Crystal rounds the original value once, even when reducing the displayed precision.
        value = CrossTabDefinition.RoundSummary(value, Math.Min(displayDecimals, effectiveRounding));
        var format = (NumberFormatInfo)culture.NumberFormat.Clone();
        if (GroupSeparator != null) format.NumberGroupSeparator = GroupSeparator;
        if (!string.IsNullOrEmpty(DecimalSeparator)) format.NumberDecimalSeparator = DecimalSeparator;
        return value.ToString(WithDecimals(pattern, displayDecimals, GroupSeparator != null), format);
    }
}
