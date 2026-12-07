using System.Drawing;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// Keep a row's style independent of every other placement that uses the same RDL style.
// Commit the prepared changes only after every formula in the print job has succeeded.
internal sealed class PrintedCellFormat(PageItem cell, bool suppressed)
{
    private StyleInfo? style;
    private bool suppress = suppressed;
    private string? hyperlink;
    private double? fontPoints;
    private bool? underline, strikeout;

    private bool? grow, keep;
    private sealed class ElementChange
    {
        internal string? Text { get; set; }
        internal Dictionary<string, FormulaEngine.Answer> Font { get; } = [];
    }
    private Dictionary<PrintTextElements.ElementStyle, ElementChange>? elementStyles;
    internal string? Text { get; set; }
    private string? numberText, displayString;
    private LayoutObject? numberField;
    private decimal? numberAmount;
    private int? decimalDigits, roundingPlaces;
    private bool hasCurrencySymbol, hasCurrencySymbolType, hasCurrencyPosition;
    private string? currencySymbol;
    private int? currencySymbolType, currencyPosition;

    internal void SetDecimalPlaces(LayoutObject field, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        if (FormatResult.IsDefault(value)) { decimalDigits = null; return; }
        if (FormatResult.DecimalPlaces(value) is not { } digits)
            throw new InvalidOperationException($"{field.Name}: the Decimal places formula must return a whole number from 0 to 10 (N_Decimal_Places).");
        decimalDigits = digits;
    }

    internal void SetRounding(LayoutObject field, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        if (FormatResult.IsDefault(value)) { roundingPlaces = null; return; }
        if (FormatResult.RoundingPlaces(value) is not { } places)
            throw new InvalidOperationException($"{field.Name}: the Rounding formula must return a whole number from -6 to 10 (Rounding_Type).");
        roundingPlaces = places;
    }

    internal void SetCurrencySymbol(LayoutObject field, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        hasCurrencySymbol = true;
        // Under Exceptions for Nulls a null column falls back to the stored symbol in SAP SP40.
        if (FormatResult.IsDefault(value) || value.ValueKind == JsonValueKind.Null) { currencySymbol = null; return; }
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"{field.Name}: the Currency symbol formula must return a string (Currency_Symbol).");
        currencySymbol = value.GetString();
    }

    internal void SetCurrencySymbolType(LayoutObject field, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        hasCurrencySymbolType = true;
        if (FormatResult.IsDefault(value) || value.ValueKind == JsonValueKind.Null) { currencySymbolType = null; return; }
        // SAP SP40 PDF export rejects values outside 0..2 (including fractions and 99) with RDFDBadEnumFormulaResult.
        if (FormatResult.CurrencySymbolType(value) is not { } type)
            throw new InvalidOperationException($"{field.Name}: the Currency symbol type formula must return 0, 1, or 2 (Currency_Symbol_Type).");
        currencySymbolType = type;
    }

    internal void SetCurrencyPosition(LayoutObject field, JsonElement value, decimal? amount)
    {
        numberField = field;
        numberAmount = amount;
        hasCurrencyPosition = true;
        if (FormatResult.IsDefault(value) || value.ValueKind == JsonValueKind.Null) { currencyPosition = null; return; }
        // SAP SP40 PDF export rejects values outside 0..3 (including fractions and -1/4) with RDFDBadEnumFormulaResult.
        if (FormatResult.CurrencyPosition(value) is not { } pos)
            throw new InvalidOperationException($"{field.Name}: the Currency symbol position formula must return 0, 1, 2, or 3 (Currency_Position_Type).");
        currencyPosition = pos;
    }

    internal void FinishNumber()
    {
        if (numberField == null || numberAmount is not decimal number) return;
        var display = numberField.NumberDisplay!;
        if (!decimalDigits.HasValue && !roundingPlaces.HasValue && !hasCurrencySymbol && !hasCurrencySymbolType && !hasCurrencyPosition &&
            display.DefaultRoundPlaces >= display.DefaultDecimals) return;
        string? pattern = display.ResolvePattern(numberField.NumberPattern, currencySymbolType, currencySymbol, currencyPosition);
        numberText = display.Format(number, decimalDigits, roundingPlaces, pattern, numberField.NumberLanguage);
    }

    internal void SetElement(PrintTextElements.ElementStyle element, string? property, JsonElement value)
    {
        elementStyles ??= [];
        if (!elementStyles.TryGetValue(element, out var changes)) elementStyles.Add(element, changes = new());
        if (property == null) changes.Text = PrintVariables.Format(value, element.ValueFormat, cell.SI.Language);
        else changes.Font[property] = new(value, null, value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _));
    }

    internal void SuppressDuplicate(JsonElement value, bool fallback)
    {
        suppress |= value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _) ? fallback : value.GetBoolean();
    }

    internal void Set(string property, JsonElement value, ObjectLinkFormat? link = null)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out _))
        {
            if (property == "DisplayString") displayString = "";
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
            case "BackColor": format.BackgroundColor = ToColor(result); format.BackgroundColorText = result; break;
            case "BorderColor": format.BColorLeft = format.BColorRight = format.BColorTop = format.BColorBottom = ToColor(result); break;
            case "LeftLine": format.BStyleLeft = Enum.Parse<BorderStyleEnum>(result); break;
            case "RightLine": format.BStyleRight = Enum.Parse<BorderStyleEnum>(result); break;
            case "TopLine": format.BStyleTop = Enum.Parse<BorderStyleEnum>(result); break;
            case "BottomLine": format.BStyleBottom = Enum.Parse<BorderStyleEnum>(result); break;
            default: throw new ArgumentException($"Unsupported shared formatting property {property}.");
        }
    }

    private static Color ToColor(string value) => value == "transparent" ? Color.Transparent :
        Color.FromArgb(255, Color.FromArgb(int.Parse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));

    internal void Apply(PrintObjectFlow flow, PrintLineLimits? metrics, bool measuring)
    {
        if (measuring) flow.RecordLayout(cell, grow, keep, suppress);
        else
        {
            flow.CheckVisibility(cell, suppress);
            if (suppress) { RemoveObject(cell.Page, cell); return; }
        }
        var text = displayString ?? numberText ?? Text;
        if (cell is PageText field && text != null) field.Text = text;
        if (cell is PageTextHtml html && elementStyles != null)
        {
            foreach (var (element, changes) in elementStyles) html.Text = element.ApplyPrinted(html.Text, changes.Font, text: changes.Text);
            html.Reset();
        }
        if (hyperlink != null) cell.HyperLink = hyperlink;
        if (style != null) ApplyStyle(style);
        if (!measuring && cell is PageText changed && text != null && metrics != null) flow.FitText(changed, metrics);
    }

    private void ApplyStyle(StyleInfo style)
    {
        if (fontPoints is double points)
            style.FontSize = (float)PrintConditionalFormats.FontEmPoints(style.FontFamily, points, style.IsFontBold(), style.FontStyle == FontStyleEnum.Italic);
        if (underline.HasValue || strikeout.HasValue)
            style.TextDecoration = (strikeout ?? style.TextDecoration == TextDecorationEnum.LineThrough) ? TextDecorationEnum.LineThrough :
                (underline ?? style.TextDecoration == TextDecorationEnum.Underline) ? TextDecorationEnum.Underline : TextDecorationEnum.None;
        cell.SI = style;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RemoveObject")]
    private static extern void RemoveObject(Page page, PageItem item);
}
