using System.Globalization;
using System.Text.Json;

namespace RptStudio.Core;

// Per-row property values used by both designers and the print renderer. Null selects the stored setting.
internal static class FormatResult
{
    /// <summary>Why an answer is no value of the property, or null. A null takes the stored setting, as in Value.</summary>
    internal static string? Problem(string key, FormulaEngine.Answer answer)
    {
        if (answer.Error != null) return answer.Error;
        if (answer.Default || answer.Value.ValueKind == JsonValueKind.Null) return null;
        if (key == "FontStyle") return FormulaEngine.TryDecodeFontStyle(answer, out _, out _, out var error) ? null : error;
        string property = key switch { "SectionBackColor" => "BackColor", "SectionSuppress" or "NewPageBefore" or "NewPageAfter" => "Suppress", _ => key };
        try { Value(property, answer); return null; }
        catch (ArgumentException unusable) { return unusable.Message; }
    }

    internal static string? Value(string key, FormulaEngine.Answer answer)
    {
        if (answer.Default) return key == "DisplayString" ? "" : null;
        if (answer.Error != null) throw new ArgumentException(answer.Error);
        var v = answer.Value;
        if (key is "BorderColor" or "FontColor" or "BackColor")
        {
            if (FormulaEngine.TryDecodeColor(answer, out var color, out var error)) return color;
            throw new ArgumentException(error);
        }
        if (key is "Underline" or "Strikeout" or "Suppress" or "SuppressDuplicate" or "CanGrow" or "KeepTogether" or
            "CloseAtPageBreak" or "TightHorizontal" or "DropShadow" or
            "KeepSectionTogether" or "SuppressBlankSection" or "ResetPageNumberAfter" or "PrintAtBottom" or "Underlay")
            return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (v.GetBoolean() ? "true" : "false") : throw new ArgumentException("Expected True or False.");
        if (key is "Zero" or "Thousands" or "LeadingZero" or "DisplayReverseSign" or "OneCurrencySymbolPerPage")
            return v.ValueKind == JsonValueKind.Null ? null
                : v.ValueKind is JsonValueKind.True or JsonValueKind.False ? (v.GetBoolean() ? "true" : "false")
                : throw new ArgumentException("Expected True or False.");
        if (key is "CurrencySymbol" or "ThousandsSymbol" or "DecimalSymbol" or
            "DatePrefix" or "FirstDateSeparator" or "SecondDateSeparator" or "DateSuffix" or "DayOfWeekSeparator" or
            "AM" or "PM" or "HourSeparator" or "MinuteSeparator" or "DateTimeSeparator")
            return v.ValueKind == JsonValueKind.Null ? null
                : v.ValueKind == JsonValueKind.String ? v.GetString()
                : throw new ArgumentException("Expected a string.");
        if (key is "DisplayString" or "FontName" or "ToolTip" or "Hyperlink")
            return v.ValueKind == JsonValueKind.String ? v.GetString() : throw new ArgumentException("Expected a string.");
        if (key == "Negative")
            return v.ValueKind == JsonValueKind.Null ? null
                : NegativeFormat(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected 0 (Unsigned), 1 (Leading minus), 2 (Trailing minus), or 3 (Parentheses).");
        if (key == "DecimalPlaces")
            return DecimalPlaces(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected a whole number from 0 to 10.");
        if (key == "Rounding")
            return RoundingPlaces(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected a whole number from -6 to 10.");
        if (key == "CurrencySymbolType")
            return v.ValueKind == JsonValueKind.Null ? null
                : CurrencySymbolType(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected 0 (No currency symbol), 1 (Fixed), or 2 (Floating).");
        if (key == "CurrencyPosition")
            return v.ValueKind == JsonValueKind.Null ? null
                : CurrencyPosition(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected 0 ($-123), 1 (-$123), 2 (-123$ / (123)$), or 3 (-123$ / (123$)).");
        if (key == "BooleanOutput")
            return v.ValueKind == JsonValueKind.Null ? null
                : BooleanOutput(v)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException("Expected 0 (True / False), 1 (T / F), 2 (Yes / No), 3 (Y / N), or 4 (1 / 0).");
        if (TemporalEnumRange(key) is { } range)
            return v.ValueKind == JsonValueKind.Null ? null
                : EnumInRange(v, range.Max)?.ToString(CultureInfo.InvariantCulture) ?? throw new ArgumentException($"Expected a whole number from 0 to {range.Max}.");
        if (!v.TryGetDoubleSafe(out double n)) throw new ArgumentException("Expected a number.");
        if (key is "DeltaX" or "DeltaWidth")
        {
            if (n is < -100000 or > 100000) throw new ArgumentException("Enter an adjustment between -100,000 and 100,000 twips.");
            return ((int)Math.Round(n, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
        }
        if (key == "FontSize" && n is >= 1 and <= 255) return n.ToString("0.##", CultureInfo.InvariantCulture);
        int index = (int)n;
        string[] choices = key switch
        {
            "Alignment" => ["General", "Left", "Center", "Right", "Justify"],
            "VerticalAlignment" => ["Top", "Middle", "Bottom"],
            "LeftLine" or "RightLine" or "TopLine" or "BottomLine" => ["None", "Solid", "Double", "Dashed", "Dotted"],
            _ => []
        };
        if (key == "VerticalAlignment") index -= 6;
        if (Math.Truncate(n) == n && (uint)index < (uint)choices.Length) return choices[index];
        throw new ArgumentException("The result is outside this property's range.");
    }

    internal static int? DecimalPlaces(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n is >= 0 and <= 10 && decimal.Truncate(n) == n ? (int)n : null;

    internal static int? RoundingPlaces(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n is >= -6 and <= 10 && decimal.Truncate(n) == n ? (int)n : null;

    internal static int? CurrencySymbolType(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n is >= 0 and <= 2 && decimal.Truncate(n) == n ? (int)n : null;

    internal static int? CurrencyPosition(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n is >= 0 and <= 3 && decimal.Truncate(n) == n ? (int)n : null;

    internal static int? NegativeFormat(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n is >= 0 and <= 3 && decimal.Truncate(n) == n ? (int)n : null;

    internal static int? BooleanOutput(JsonElement value) =>
        EnumInRange(value, 4);

    internal static int? EnumInRange(JsonElement value, int max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out decimal n) &&
        n >= 0 && n <= max && decimal.Truncate(n) == n ? (int)n : null;

    internal static (int Max, string Hook)? TemporalEnumRange(string key) => key switch
    {
        "DateOrder" => (2, "Date_Order"),
        "Year" => (2, "Year_Type"),
        "Month" => (4, "Month_Type"),
        "Day" => (2, "Day_Type"),
        "DayOfWeek" => (2, "Day_Of_Week_Type"),
        "DateWindowsDefault" => (2, "Date_Windows_Default_Type"),
        "DayOfWeekPosition" => (1, "Day_Of_Week_Position"),
        "TimeBase" => (1, "Time_Base"),
        "AmPmPosition" => (1, "AM_PM_Type"),
        "Hour" => (2, "Hour_Type"),
        "Minute" => (2, "Minute_Type"),
        "Second" => (2, "Second_Type"),
        "DateTimeOrder" => (3, "Date_Time_Order"),
        _ => null
    };

    internal static bool? BooleanOrNull(JsonElement value, string propertyLabel) =>
        IsDefault(value) || value.ValueKind == JsonValueKind.Null ? null :
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() :
        throw new ArgumentException($"Expected True or False for {propertyLabel}.");

    internal static string? StringOrNull(JsonElement value, string propertyLabel) =>
        IsDefault(value) || value.ValueKind == JsonValueKind.Null ? null :
        value.ValueKind == JsonValueKind.String ? value.GetString() :
        throw new ArgumentException($"Expected a string for {propertyLabel}.");

    internal static bool IsDefault(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _);

    internal static string? CurrencySymbol(JsonElement value) =>
        IsDefault(value) || value.ValueKind == JsonValueKind.Null ? null :
        value.ValueKind == JsonValueKind.String ? value.GetString() :
        throw new ArgumentException("Expected a string for Currency symbol.");

    private static bool TryGetDoubleSafe(this JsonElement value, out double number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number) && double.IsFinite(number);
    }
}
