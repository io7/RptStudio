using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

internal sealed record NumberDisplay(int Decimals, int? SystemDecimals, int RoundPlaces)
{
    private string? GroupSeparator { get; init; }
    private string? DecimalSeparator { get; init; }

    internal static NumberDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType)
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
        string? decimalSymbol = size > 0 ? numeric.ReadMutf8String(14 + size, out _) : null;
        return new(numeric.Data[8], system ? type <= 5 || count ? 0 : 2 : null, 11 - numeric.Data[9])
        {
            GroupSeparator = !system && numeric.Data[4] != 0 ? thousands : null,
            DecimalSeparator = !system ? decimalSymbol : null
        };
    }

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

    internal int EffectiveDecimals => SystemDecimals ?? Decimals;
    internal int EffectiveRoundPlaces => SystemDecimals ?? RoundPlaces;

    internal string Format(decimal value, int? decimals, int? roundPlaces, string? pattern, string? language)
    {
        int displayDecimals = decimals ?? EffectiveDecimals;
        int effectiveRounding = roundPlaces ?? EffectiveRoundPlaces;
        var culture = string.IsNullOrEmpty(language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(language);
        // Crystal rounds the original value once, even when reducing the displayed precision.
        value = CrossTabDefinition.RoundSummary(value, Math.Min(displayDecimals, effectiveRounding));
        var format = (NumberFormatInfo)culture.NumberFormat.Clone();
        if (GroupSeparator != null) format.NumberGroupSeparator = GroupSeparator;
        if (!string.IsNullOrEmpty(DecimalSeparator)) format.NumberDecimalSeparator = DecimalSeparator;
        return value.ToString(WithDecimals(pattern, displayDecimals, GroupSeparator != null), format);
    }
}
