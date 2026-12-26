using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// Keep a row's style independent of every other placement that uses the same RDL style.
// Commit the prepared changes only after every formula in the print job has succeeded.
internal sealed class PrintedCellFormat(PageItem cell, bool suppressed, float? emptyFillHeight)
{
    private StyleInfo? style;
    private bool suppress = suppressed;
    private string? hyperlink;
    private double? fontPoints;
    private bool? underline, strikeout, dropShadow;
    private int? deltaX, deltaWidth;

    private bool? grow, keep;
    private bool number;
    private sealed class ElementChange
    {
        internal string? Text { get; set; }
        internal Dictionary<string, FormulaEngine.Answer> Font { get; } = [];
    }
    private Dictionary<PrintTextElements.ElementStyle, ElementChange>? elementStyles;
    internal string? Text { get; set; }

    // The placed value is a number. RDL's General alignment places a value by the type the
    // engine is handed, a number at the right, as Crystal's default alignment prints one; the
    // engine laid this cell out around its marker string, so Apply puts the number where General
    // puts a number. An alignment the field or its formula chooses is kept.
    internal void PlaceAsNumber() => number = true;
    private string? numberText, booleanText, temporalText, displayString;
    private LayoutObject? numberField, booleanField, temporalField;
    private decimal? numberAmount;
    private bool? booleanValue;
    private DateTime? temporalValue;
    private int? booleanOutputOverride;
    private bool? oneSymbolPerPageOverride;
    private readonly NumberFormatOverrides numberOverrides = new();
    private readonly TemporalFormatOverrides temporalOverrides = new();
    private bool hasDynamicNumberRule;

    internal void SetNumericFormat(LayoutObject field, string property, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        bool isDefault = FormatResult.IsDefault(value);
        switch (property)
        {
            case "DecimalPlaces":
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.Decimals = null; return; }
                if (FormatResult.DecimalPlaces(value) is not { } digits)
                    throw new InvalidOperationException($"{field.Name}: the Decimal places formula must return a whole number from 0 to 10 (N_Decimal_Places).");
                numberOverrides.Decimals = digits;
                return;
            case "Rounding":
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.RoundPlaces = null; return; }
                if (FormatResult.RoundingPlaces(value) is not { } places)
                    throw new InvalidOperationException($"{field.Name}: the Rounding formula must return a whole number from -6 to 10 (Rounding_Type).");
                numberOverrides.RoundPlaces = places;
                return;
            case "Zero":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.SuppressZero = null; return; }
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"{field.Name}: the Suppress if zero formula must return True or False (Suppress_If_Zero).");
                numberOverrides.SuppressZero = value.GetBoolean();
                return;
            case "Negative":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.Negative = null; return; }
                if (FormatResult.NegativeFormat(value) is not { } neg)
                    throw new InvalidOperationException($"{field.Name}: the Negative numbers formula must return 0, 1, 2, or 3 (Negative_Type).");
                numberOverrides.Negative = neg;
                return;
            case "Thousands":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.Thousands = null; return; }
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"{field.Name}: the Thousands separator formula must return True or False (Use_Thousands_Separators).");
                numberOverrides.Thousands = value.GetBoolean();
                return;
            case "LeadingZero":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.LeadingZero = null; return; }
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"{field.Name}: the Leading zero formula must return True or False (Use_Leading_Zero).");
                numberOverrides.LeadingZero = value.GetBoolean();
                return;
            case "ThousandsSymbol":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.ThousandsSymbol = null; return; }
                if (value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"{field.Name}: the Thousands symbol formula must return a string (Thousand_Symbol).");
                numberOverrides.ThousandsSymbol = value.GetString();
                return;
            case "DecimalSymbol":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.DecimalSymbol = null; return; }
                if (value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"{field.Name}: the Decimal symbol formula must return a string (Decimal_Symbol).");
                numberOverrides.DecimalSymbol = value.GetString();
                return;
            case "CurrencySymbol":
                hasDynamicNumberRule = true;
                // Under Exceptions for Nulls a null column falls back to the stored symbol in SAP SP40.
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.CurrencySymbol = null; return; }
                if (value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"{field.Name}: the Currency symbol formula must return a string (Currency_Symbol).");
                numberOverrides.CurrencySymbol = value.GetString();
                return;
            case "CurrencySymbolType":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.CurrencySymbolType = null; return; }
                // SAP SP40 PDF export rejects values outside 0..2 (including fractions and 99) with RDFDBadEnumFormulaResult.
                if (FormatResult.CurrencySymbolType(value) is not { } type)
                    throw new InvalidOperationException($"{field.Name}: the Currency symbol type formula must return 0, 1, or 2 (Currency_Symbol_Type).");
                numberOverrides.CurrencySymbolType = type;
                return;
            case "CurrencyPosition":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.CurrencyPosition = null; return; }
                // SAP SP40 PDF export rejects values outside 0..3 (including fractions and -1/4) with RDFDBadEnumFormulaResult.
                if (FormatResult.CurrencyPosition(value) is not { } pos)
                    throw new InvalidOperationException($"{field.Name}: the Currency symbol position formula must return 0, 1, 2, or 3 (Currency_Position_Type).");
                numberOverrides.CurrencyPosition = pos;
                return;
            case "DisplayReverseSign":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { numberOverrides.ReverseSign = null; return; }
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"{field.Name}: the Reverse sign for display formula must return True or False (Use_Reverse_Sign_For_Display).");
                numberOverrides.ReverseSign = value.GetBoolean();
                return;
            case "OneCurrencySymbolPerPage":
                hasDynamicNumberRule = true;
                if (isDefault || value.ValueKind == JsonValueKind.Null) { oneSymbolPerPageOverride = null; return; }
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"{field.Name}: the One symbol per page formula must return True or False (Use_One_Currency_Symbol_Per_Page).");
                oneSymbolPerPageOverride = value.GetBoolean();
                return;
            default:
                throw new ArgumentException($"Unsupported numeric formatting property {property}.");
        }
    }

    internal void SetBooleanFormat(LayoutObject field, JsonElement value, bool? rawValue)
    {
        booleanField = field;
        booleanValue = rawValue;
        if (FormatResult.IsDefault(value) || value.ValueKind == JsonValueKind.Null)
        {
            booleanOutputOverride = null;
            return;
        }
        // SAP SP40 PDF export rejects values outside 0..4 (including fractions and -1/5) with RDFDBadEnumFormulaResult.
        if (FormatResult.BooleanOutput(value) is not { } mode)
            throw new InvalidOperationException($"{field.Name}: the Display formula must return 0, 1, 2, 3, or 4 (Boolean_Output_Type).");
        booleanOutputOverride = mode;
    }

    internal void SetTemporalFormat(LayoutObject field, string property, JsonElement value, DateTime? rawValue)
    {
        temporalField = field;
        temporalValue = rawValue;
        if (FormatResult.IsDefault(value) || value.ValueKind == JsonValueKind.Null) return;
        if (FormatResult.TemporalEnumRange(property) is { } range)
        {
            if (FormatResult.EnumInRange(value, range.Max) is not { } ordinal)
                throw new InvalidOperationException($"{field.Name}: the {property} formula must return a whole number from 0 to {range.Max} ({range.Hook}).");
            temporalOverrides.ApplyDecoded(property, ordinal.ToString(CultureInfo.InvariantCulture));
            return;
        }
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"{field.Name}: the {property} formula must return a string.");
        temporalOverrides.ApplyDecoded(property, value.GetString()!);
    }

    // With one symbol per page, an earlier value of this field in this instance
    // uses the symbol even when it hides it. For a main group or report footer
    // or a group header, a preceding Details row also uses the symbol.
    internal void FinishNumber(bool laterOnPage)
    {
        if (numberField != null && numberAmount is decimal number)
        {
            var display = numberField.NumberDisplay!;
            if (laterOnPage && (oneSymbolPerPageOverride ?? display.OneSymbolPerPage))
                numberOverrides.CurrencySymbolType = 0;
            if (numberOverrides.HasAnyValue || hasDynamicNumberRule || display.NeedsPrintOverride ||
                display.DefaultRoundPlaces < display.DefaultDecimals)
                numberText = display.Format(number, numberOverrides, numberField.NumberPattern, numberField.NumberLanguage);
        }
        if (booleanField?.BooleanDisplay is { } boolDisplay && booleanValue is bool flag)
            booleanText = boolDisplay.Format(flag, booleanOutputOverride);
        if (temporalField?.TemporalDisplay is { } tempDisplay && temporalValue is DateTime dt)
            temporalText = tempDisplay.Format(dt, temporalOverrides, temporalField.NumberLanguage);
    }

    internal void SetElement(PrintTextElements.ElementStyle element, string? property, JsonElement value)
    {
        elementStyles ??= [];
        if (!elementStyles.TryGetValue(element, out var changes)) elementStyles.Add(element, changes = new());
        if (property == null) changes.Text = PrintVariableValues.Format(value, element.ValueFormat, cell.SI.Language);
        else changes.Font[property] = new(value, null, value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _));
    }

    internal void SuppressDuplicate(JsonElement value, bool fallback)
    {
        // Without a value to compare, the condition has no result, and the stored setting stays. A value of another type hides nothing.
        suppress |= value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _) ? fallback : value.ValueKind == JsonValueKind.True;
    }

    internal void Set(string property, JsonElement value, ObjectLinkFormat? link = null, bool dropShadowDefault = false)
    {
        // A formula without a value keeps the stored setting. An error here would take every formula of the print pass with it.
        bool none = value.ValueKind == JsonValueKind.Null;
        if (none || value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _))
        {
            if (property == "DisplayString" && !none) displayString = "";
            else if (property == "DropShadow") dropShadow = dropShadowDefault;
            else if (property == "DeltaX") { deltaX = 0; if (dropShadowDefault && dropShadow == null) dropShadow = true; }
            else if (property == "DeltaWidth") { deltaWidth = 0; if (dropShadowDefault && dropShadow == null) dropShadow = true; }
            return;
        }
        var answer = new FormulaEngine.Answer(value, null);
        var format = style ??= (StyleInfo)cell.SI.Clone();
        if (property == "FontStyle")
        {
            if (!FormulaEngine.TryDecodeFontStyle(answer, out bool? bold, out bool? italic, out var error))
                throw new ArgumentException(error);
            format.FontWeight = bold == true ? FontWeightEnum.Bold : FontWeightEnum.Normal;
            format.FontStyle = italic == true ? FontStyleEnum.Italic : FontStyleEnum.Normal;
            return;
        }
        string? result = FormatResult.Value(property, answer);
        if (result == null) return;
        switch (property)
        {
            case "CanGrow": grow = result == "true"; break;
            case "KeepTogether": keep = result == "true"; break;
            case "Suppress": suppress |= result == "true"; break;
            case "FontSize": fontPoints = double.Parse(result, CultureInfo.InvariantCulture); break;
            case "DisplayString": displayString = result; break;
            case "Hyperlink": hyperlink = link?.Address(result) ?? ""; break;
            case "FontName": format.FontFamily = result; break;
            case "Underline": underline = result == "true"; break;
            case "Strikeout": strikeout = result == "true"; break;
            case "Alignment": format.TextAlign = StyleInfo.GetTextAlign(result, format.TextAlign); break;
            case "VerticalAlignment": format.VerticalAlign = StyleInfo.GetVerticalAlign(result, format.VerticalAlign); break;
            case "FontColor": format.Color = ToColor(result); format.ColorText = result; break;
            case "BackColor": format.BackgroundColor = ToColor(result); format.BackgroundColorText = result; hasObjectBackColor = true; break;
            case "BorderColor": format.BColorLeft = format.BColorRight = format.BColorTop = format.BColorBottom = ToColor(result); break;
            case "LeftLine": format.BStyleLeft = Enum.Parse<BorderStyleEnum>(result); break;
            case "RightLine": format.BStyleRight = Enum.Parse<BorderStyleEnum>(result); break;
            case "TopLine": format.BStyleTop = Enum.Parse<BorderStyleEnum>(result); break;
            case "BottomLine": format.BStyleBottom = Enum.Parse<BorderStyleEnum>(result); break;
            case "DeltaX": deltaX = int.Parse(result, CultureInfo.InvariantCulture); if (dropShadowDefault && dropShadow == null) dropShadow = true; break;
            case "DeltaWidth": deltaWidth = int.Parse(result, CultureInfo.InvariantCulture); if (dropShadowDefault && dropShadow == null) dropShadow = true; break;
            case "DropShadow": dropShadow = result == "true"; break;
            case "TightHorizontal": case "CloseAtPageBreak": break;
            default: throw new ArgumentException($"Unsupported shared formatting property {property}.");
        }
    }

    private static Color ToColor(string value) => value == "transparent" ? Color.Transparent :
        Color.FromArgb(255, Color.FromArgb(int.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));

    private bool hasObjectBackColor;
    internal void Apply(PrintObjectFlow flow, PrintLineLimits? metrics, bool measuring, PrintSubreportEdges? edges = null,
        PrintPaintOrder? paintOrder = null, PrintObjectLooks? looks = null)
    {
        if (measuring) flow.RecordLayout(cell, grow, keep, suppress);
        else
        {
            flow.CheckVisibility(cell, suppress);
            if (suppress) { RemoveObject(cell.Page, cell); return; }
        }
        var text = displayString ?? numberText ?? booleanText ?? temporalText ?? Text;
        if (cell is PageText field && text != null) field.Text = looks?.FieldText(cell, text, Sized(style ?? cell.SI), deltaWidth ?? 0, metrics) ?? text;
        if (text != null || style != null) looks?.Rebuild(cell);
        if (cell is PageTextHtml html && elementStyles != null)
        {
            foreach (var (element, changes) in elementStyles) html.Text = element.ApplyPrinted(html.Text, changes.Font, text: changes.Text);
            html.Reset();
        }
        if (hyperlink != null) cell.HyperLink = hyperlink;
        if (number && (style ?? cell.SI).TextAlign == TextAlignEnum.General)
            (style ??= (StyleInfo)cell.SI.Clone()).TextAlign = TextAlignEnum.Right;
        if (style != null) ApplyStyle(style);
        if (hasObjectBackColor) paintOrder?.ClearSectionFill(cell);
        if (!measuring)
        {
            if (emptyFillHeight is float height && cell is PageText)
                cell.H = Math.Min(cell.H, height);
            if (deltaX is int dx and not 0)
            {
                float shift = dx / 20f;
                cell.X = Math.Max(0f, cell.X + shift);
                if (cell is PageLine ln) ln.X2 = Math.Max(0f, ln.X2 + shift);
            }
            if (deltaWidth is int dw and not 0)
            {
                float delta = dw / 20f;
                if (cell is PageLine ln) ln.X2 = Math.Max(ln.X + 0.5f, ln.X2 + delta);
                else cell.W = Math.Max(0.5f, cell.W + delta);
            }
            if (looks?.SetShadow(cell, dropShadow) != true && dropShadow == true) PrintConditionalFormats.Plan.InsertDropShadow(cell.Page, cell, edges, paintOrder);
        }
        if (displayString == null && numberText is { Length: > 0 } amount && cell is PageText numeric &&
            numberField?.NumberDisplay?.FixedPrefix(numberOverrides) is { Length: > 0 } prefix)
            numeric.Text = PrintNumberSpacing.PadFixed(numeric, amount, prefix, looks?.LineRoom(cell));
        if (!measuring && cell is PageText changed && text != null && metrics != null) flow.FitText(changed, metrics);
    }

    private StyleInfo Sized(StyleInfo style)
    {
        if (fontPoints is not double points) return style;
        var sized = (StyleInfo)style.Clone();
        sized.FontSize = (float)PrintConditionalFormats.FontEmPoints(style.FontFamily, points, style.IsFontBold(), style.FontStyle == FontStyleEnum.Italic);
        return sized;
    }

    private void ApplyStyle(StyleInfo style)
    {
        style.FontSize = Sized(style).FontSize;
        if (underline.HasValue || strikeout.HasValue)
            style.TextDecoration = (strikeout ?? style.TextDecoration == TextDecorationEnum.LineThrough) ? TextDecorationEnum.LineThrough :
                (underline ?? style.TextDecoration == TextDecorationEnum.Underline) ? TextDecorationEnum.Underline : TextDecorationEnum.None;
        cell.SI = style;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveObject")]
    internal static extern void RemoveObject(Page page, PageItem item);
}
