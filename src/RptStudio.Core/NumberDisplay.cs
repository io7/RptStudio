using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

internal sealed class NumberFormatOverrides
{
    internal int? Decimals { get; set; }
    internal int? RoundPlaces { get; set; }
    internal bool? SuppressZero { get; set; }
    internal int? Negative { get; set; }
    internal bool? Thousands { get; set; }
    internal bool? LeadingZero { get; set; }
    internal string? ThousandsSymbol { get; set; }
    internal string? DecimalSymbol { get; set; }
    internal int? CurrencySymbolType { get; set; }
    internal int? CurrencyPosition { get; set; }
    internal string? CurrencySymbol { get; set; }
    internal bool? ReverseSign { get; set; }

    internal bool HasDynamicStyleOverride =>
        SuppressZero.HasValue || Negative.HasValue || Thousands.HasValue ||
        LeadingZero.HasValue || ThousandsSymbol != null || DecimalSymbol != null ||
        ReverseSign.HasValue;

    internal bool HasAnyValue =>
        Decimals.HasValue || RoundPlaces.HasValue || CurrencySymbol != null ||
        CurrencySymbolType.HasValue || CurrencyPosition.HasValue || HasDynamicStyleOverride;
}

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
    private const string EmptyDecimalSentinel = "\uE000";
    private string? GroupSeparator { get; init; }
    private string? DecimalSeparator { get; init; }
    private string? StoredCurrencySymbol { get; init; }
    private string? DefaultPattern { get; init; }
    private NumericFormatTemplate? Template { get; init; }
    private bool SystemDefaults { get; init; }
    private bool ReserveRoom { get; init; }
    private bool HasNegativeFormula { get; init; }
    private bool HasSuppressZeroFormula { get; init; }
    private bool HasThousandsSymbolFormula { get; init; }
    internal bool HasExtendedFormulas { get; init; }
    internal IReadOnlyList<(string Property, string Label, ReportFormula Formula)> ExtendedFormulas { get; init; } = [];
    internal CurrencyDisplay? Currency { get; init; }
    internal bool OneSymbolPerPage { get; init; }
    internal bool HasStaticReverseSign => !SystemDefaults && Template is { ReverseSign: true };
    internal bool HasStaticZeroAdjustment => Template is { ZeroText: not null } &&
        (SystemDefaults || !Template.SuppressZero &&
            (Template.Symbol != 0 && Template.Currency.Length > 0 || Currency is { SymbolTypeFormula: not null }));
    internal bool HasStaticOneSymbolPerPage => OneSymbolPerPage &&
        (Template is { Symbol: not 0 } || Currency is { SymbolTypeFormula: not null });
    internal bool HasCustomSeparators { get; private init; }
    internal bool NeedsStaticOverride => HasStaticReverseSign || HasStaticZeroAdjustment || HasStaticOneSymbolPerPage || HasCustomSeparators;
    // A pattern describes the decimal places, but cannot round to tens or
    // hundreds. Cross-tabs apply their rounding step separately.
    internal bool HasStaticRounding => DefaultRoundPlaces < DefaultDecimals;
    internal bool NeedsPrintOverride => NeedsStaticOverride || HasStaticRounding ||
        ReserveRoom && !SystemDefaults && !HasDynamicFormulas &&
        Template is { Symbol: 1, SymbolPosition: 0, Negative: 1, Currency.Length: > 0 };

    // The measured case is a scalar with the symbol outside a leading minus.
    internal string? FixedPrefix(NumberFormatOverrides overrides)
    {
        if (!ReserveRoom || SystemDefaults || Template is not { } template ||
            (overrides.CurrencySymbolType ?? template.Symbol) != 1 ||
            (overrides.Negative ?? template.Negative) != 1 ||
            (overrides.CurrencyPosition ?? template.SymbolPosition) != 0) return null;
        return (overrides.CurrencySymbol ?? template.Currency).Replace("\"", "", StringComparison.Ordinal);
    }

    internal bool HasDynamicFormulas => Currency is { HasFormulas: true } || HasExtendedFormulas;
    internal int DefaultDecimals => SystemDecimals ?? Decimals;

    internal static NumberDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType,
        IReadOnlyList<NativeFormula?>? formulas = null, ObjectFormat? format = null, bool reserveRoom = true,
        NumberFormatInfo? reportNumbers = null)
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
        var extended = ReadExtendedFormulas(field, formulas);
        var template = RptParser.ExtractNumericTemplate(field);
        // Row preview uses invariant punctuation. The converter picks one language
        // for all fields and only emits a grouping placeholder for a stored comma.
        // A field needs its template if either path would lose a saved separator.
        bool customSeparators = !system && reportNumbers != null && template is { } t &&
            (t.Grouping && (t.Thousands != "," || t.Thousands != reportNumbers.NumberGroupSeparator) ||
             t.Decimals > 0 && (t.DecimalSep != "." || t.DecimalSep != reportNumbers.NumberDecimalSeparator));
        string? defaultPattern = format?.FormatString == null &&
            RptParser.CurrencyFormats(field, system, hasSymbolFormula: false, hasPositionFormula: false, reserveRoom) is { } fallback
            ? fallback.Formats[fallback.SymbolType is >= 0 and <= 2 ? fallback.SymbolType : 0][fallback.SymbolPosition is >= 0 and <= 3 ? fallback.SymbolPosition : 0] : null;
        return new(numeric.Data[8], system ? type <= 5 || count ? 0 : 2 : null, 11 - numeric.Data[9])
        {
            GroupSeparator = !system && numeric.Data[4] != 0 ? thousands : null,
            DecimalSeparator = !system ? decimalSymbol : null,
            StoredCurrencySymbol = storedSymbol,
            DefaultPattern = defaultPattern,
            Template = template,
            HasCustomSeparators = customSeparators,
            SystemDefaults = system,
            ReserveRoom = reserveRoom,
            HasNegativeFormula = extended.Any(e => e.Property == "Negative"),
            HasSuppressZeroFormula = extended.Any(e => e.Property == "Zero"),
            HasThousandsSymbolFormula = extended.Any(e => e.Property == "ThousandsSymbol"),
            HasExtendedFormulas = extended.Count > 0,
            ExtendedFormulas = extended,
            Currency = currency,
            OneSymbolPerPage = numeric.Data.Length >= 13 && (numeric.Data[11] != 0 || numeric.Data[12] != 0)
        };
    }

    private static ReportFormula? ResolveHook(TslvRecord field, IReadOnlyList<NativeFormula?>? formulas, int slot, string name)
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

    private static List<(string Property, string Label, ReportFormula Formula)> ReadExtendedFormulas(
        TslvRecord field, IReadOnlyList<NativeFormula?>? formulas)
    {
        var list = new List<(string, string, ReportFormula)>();
        void Add(int slot, string hookName, string property, string label)
        {
            if (ResolveHook(field, formulas, slot, hookName) is { } expr)
                list.Add((property, label, expr));
        }
        Add(0, "Suppress_If_Zero", "Zero", "Suppress if zero");
        Add(1, "Negative_Type", "Negative", "Negative numbers");
        Add(2, "Use_Thousands_Separators", "Thousands", "Thousands separator");
        Add(3, "Use_Leading_Zero", "LeadingZero", "Leading zero");
        Add(7, "Use_One_Currency_Symbol_Per_Page", "OneCurrencySymbolPerPage", "One symbol per page");
        Add(9, "Thousand_Symbol", "ThousandsSymbol", "Thousands symbol");
        Add(10, "Decimal_Symbol", "DecimalSymbol", "Decimal symbol");
        Add(13, "Use_Reverse_Sign_For_Display", "DisplayReverseSign", "Reverse sign for display");
        return list;
    }

    private static CurrencyDisplay? ReadCurrency(TslvRecord field, bool system, bool reserveRoom,
        IReadOnlyList<NativeFormula?>? formulas, ObjectFormat? format, string? storedSymbol)
    {
        var symbolFormula = ResolveHook(field, formulas, 11, "Currency_Symbol")
            ?? (format?.CurrencySymbolFormula is { } sf ? new ReportFormula(sf) : null);
        var typeFormula = ResolveHook(field, formulas, 6, "Currency_Symbol_Type")
            ?? (format?.CurrencySymbolTypeFormula is { } tf ? new ReportFormula(tf) : null);
        var positionFormula = ResolveHook(field, formulas, 8, "Currency_Position_Type");
        if (symbolFormula == null && typeFormula == null && positionFormula == null) return null;

        if (positionFormula == null && format?.FormatsBySymbolType is { Count: 3 } existing &&
            (symbolFormula == null || existing[1].Contains(ObjectFormat.CurrencySymbolStandIn, StringComparison.Ordinal) ||
             existing[2].Contains(ObjectFormat.CurrencySymbolStandIn, StringComparison.Ordinal)))
            return new(existing.Select(f => (IReadOnlyList<string>)[f]).ToArray(), format.CurrencySymbolType, 0, storedSymbol ?? "", symbolFormula, typeFormula, null);

        if (RptParser.CurrencyFormats(field, system, symbolFormula != null, positionFormula != null, reserveRoom) is not { } built)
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

    internal string? StoredPattern(ObjectFormat format) => Apply(format with { FormatString = format.FormatString ?? DefaultPattern }).FormatString;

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

    internal string Format(decimal value, NumberFormatOverrides overrides, string? fallbackPattern, string? language, CurrencyDisplay? currencyOverride = null)
    {
        var activeCurrency = currencyOverride ?? Currency;
        if (!HasExtendedFormulas && !NeedsStaticOverride && !overrides.HasDynamicStyleOverride)
        {
            string? resolved = activeCurrency is { HasFormulas: true }
                ? activeCurrency.ResolvePattern(overrides.CurrencySymbolType, overrides.CurrencySymbol, overrides.CurrencyPosition)
                : fallbackPattern ?? DefaultPattern;
            return Format(value, overrides.Decimals, overrides.RoundPlaces, resolved, language);
        }
        int displayDecimals = overrides.Decimals ?? DefaultDecimals;
        int effectiveRounding = overrides.RoundPlaces ?? DefaultRoundPlaces;
        var culture = string.IsNullOrEmpty(language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language);
        value = CrossTabDefinition.RoundSummary(value, Math.Min(displayDecimals, effectiveRounding));
        if (Template is not { } tmpl)
        {
            string? resolved = activeCurrency is { HasFormulas: true }
                ? activeCurrency.ResolvePattern(overrides.CurrencySymbolType, overrides.CurrencySymbol, overrides.CurrencyPosition)
                : fallbackPattern ?? DefaultPattern;
            return Format(value, overrides.Decimals, overrides.RoundPlaces, resolved, language);
        }
        bool effectiveSuppressZero = overrides.SuppressZero ?? (!SystemDefaults || HasSuppressZeroFormula ? tmpl.SuppressZero : false);
        if (effectiveSuppressZero && value == 0) return "";
        // SAP SP40 honors explicit DisplayReverseSign formulas under System Defaults, while DefaultAttribute falls back to false.
        bool effectiveReverseSign = overrides.ReverseSign ?? (!SystemDefaults && tmpl.ReverseSign);
        if (effectiveReverseSign && value != 0) value = -value;

        string effectiveThousandsSym = overrides.ThousandsSymbol
            ?? (!SystemDefaults || HasThousandsSymbolFormula ? tmpl.Thousands : culture.NumberFormat.NumberGroupSeparator);
        bool effectiveGrouping = (overrides.Thousands ?? (SystemDefaults || tmpl.Grouping)) && effectiveThousandsSym.Length > 0;
        string effectiveDecimalSym = overrides.DecimalSymbol
            ?? (!SystemDefaults ? tmpl.DecimalSep : culture.NumberFormat.NumberDecimalSeparator);

        string? dynamicPattern = RptParser.BuildDynamicNumericFormat(
            tmpl,
            machineFormats: SystemDefaults,
            reserveRoom: ReserveRoom,
            displayDecimals: displayDecimals,
            suppressZero: effectiveSuppressZero,
            negative: overrides.Negative,
            grouping: effectiveGrouping,
            leadingZero: overrides.LeadingZero,
            symbolType: overrides.CurrencySymbolType,
            symbolPosition: overrides.CurrencyPosition,
            currencySymbol: overrides.CurrencySymbol,
            hasPositionFormula: Currency?.SymbolPositionFormula != null,
            hasNegativeFormula: HasNegativeFormula,
            hasSuppressZeroFormula: HasSuppressZeroFormula);

        var format = (NumberFormatInfo)culture.NumberFormat.Clone();
        if (effectiveGrouping) format.NumberGroupSeparator = effectiveThousandsSym;
        bool emptyDecimal = effectiveDecimalSym.Length == 0;
        format.NumberDecimalSeparator = emptyDecimal ? EmptyDecimalSentinel : effectiveDecimalSym;
        string rendered = value.ToString(WithDecimals(dynamicPattern ?? fallbackPattern ?? DefaultPattern, displayDecimals, groupDigits: false), format);
        return emptyDecimal ? rendered.Replace(EmptyDecimalSentinel, "", StringComparison.Ordinal) : rendered;
    }
}
