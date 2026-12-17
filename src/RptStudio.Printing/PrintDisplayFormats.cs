using System.Text.Json;
using RptStudio.Core;

namespace RptStudio.Printing;

internal enum PrintDisplayKind { Number, Boolean, Temporal }

internal sealed record PrintDisplayTarget(PrintDisplayKind Kind, LayoutObject Object);

// Typed display formatting (number, boolean, temporal) spans conditional format binding
// and the print-time pass. Keep property classification, rule extraction, placed-value
// binding and application in one place so both passes agree on every display family.
internal static class PrintDisplayFormats
{
    internal const string PlacedNumber = "\u0002PlacedNumber";
    private const string PlacedBoolean = "\u0002PlacedBoolean";
    private const string PlacedTemporal = "\u0002PlacedTemporal";

    internal sealed record DateInput(string date);

    internal sealed record ExtraRule(string Property, string Label, ReportFormula Formula, bool Static);

    internal static PrintDisplayKind? PropertyKind(string property)
    {
        if (FormatProperties.IsNumericFormatProperty(property)) return PrintDisplayKind.Number;
        if (property == "BooleanOutput") return PrintDisplayKind.Boolean;
        if (FormatProperties.IsTemporalFormatProperty(property)) return PrintDisplayKind.Temporal;
        return null;
    }

    internal static bool IsFormatProperty(string property) => PropertyKind(property) != null;

    internal static bool NeedsFormatting(LayoutObject obj) =>
        obj.NumberDisplay is { HasDynamicFormulas: true } or { NeedsStaticOverride: true } ||
        obj.BooleanDisplay is { NeedsFormatting: true } ||
        obj.TemporalDisplay is { NeedsFormatting: true };

    internal static PrintDisplayTarget? TargetFor(LayoutObject obj)
    {
        if (obj.NumberDisplay != null) return new(PrintDisplayKind.Number, obj);
        if (obj.BooleanDisplay != null) return new(PrintDisplayKind.Boolean, obj);
        if (obj.TemporalDisplay is { NeedsFormatting: true }) return new(PrintDisplayKind.Temporal, obj);
        return null;
    }

    internal static bool SupportsProperty(LayoutObject obj, string property) => PropertyKind(property) switch
    {
        PrintDisplayKind.Number => obj.NumberDisplay != null,
        PrintDisplayKind.Boolean => obj.BooleanDisplay != null,
        PrintDisplayKind.Temporal => obj.TemporalDisplay != null,
        _ => true
    };

    internal static PrintDisplayTarget? MatchRule(PrintDisplayTarget? target, string property) =>
        target != null && (property == "DisplayString" || PropertyKind(property) == target.Kind) ? target : null;

    internal static bool IsDisplayRule(string property, PrintDisplayTarget? target) =>
        IsFormatProperty(property) || property == "DisplayString" && target != null;

    internal static bool SameFamily(string firstProperty, string secondProperty) =>
        PropertyKind(firstProperty) is { } kind && kind == PropertyKind(secondProperty);

    internal static bool UsesOneSymbolPerPage(PrintDisplayTarget? target, string property) =>
        target is { Kind: PrintDisplayKind.Number, Object: var number } &&
        (property == "OneCurrencySymbolPerPage" || number.NumberDisplay?.OneSymbolPerPage == true);

    internal static IEnumerable<ExtraRule> ExtraRules(LayoutObject obj)
    {
        if (obj.NumberDisplay is { } numDisplay && (numDisplay.HasDynamicFormulas || numDisplay.NeedsStaticOverride))
        {
            if (numDisplay.Currency is { } currency)
            {
                if (currency.SymbolFormula is { } symbol)
                    yield return new("CurrencySymbol", "Currency symbol", symbol, false);
                if (currency.SymbolTypeFormula is { } symbolType)
                    yield return new("CurrencySymbolType", "Currency symbol type", symbolType, false);
                if (currency.SymbolPositionFormula is { } position)
                    yield return new("CurrencyPosition", "Currency symbol position", position, false);
            }
            foreach (var ext in numDisplay.ExtendedFormulas)
                yield return new(ext.Property, ext.Label, ext.Formula, false);
            // The stored settings print through a DefaultAttribute rule, which the print pass applies itself.
            if (numDisplay.NeedsStaticOverride)
                yield return new("DisplayReverseSign", "Reverse sign for display", new ReportFormula("DefaultAttribute"), true);
        }
        if (obj.BooleanDisplay is { NeedsFormatting: true } boolDisplay)
        {
            var formula = boolDisplay.OutputFormatFormula ?? new ReportFormula("DefaultAttribute");
            yield return new("BooleanOutput", "Display", formula, !boolDisplay.HasFormula);
        }
        if (obj.TemporalDisplay is { NeedsFormatting: true } tempDisplay)
        {
            foreach (var tf in tempDisplay.Formulas)
                yield return new(tf.Property, tf.Label, tf.Formula, !tempDisplay.HasFormulas);
            if (!tempDisplay.HasFormulas)
                yield return new(tempDisplay.HasStaticWindowsLong ? "DateWindowsDefault" : "TimeBase",
                    tempDisplay.HasStaticWindowsLong ? "Windows default" : "Clock", new ReportFormula("DefaultAttribute"), true);
        }
    }

    internal static (string Key, string RdlType) PlacedValueBinding(PrintDisplayKind kind) => kind switch
    {
        PrintDisplayKind.Number => (PlacedNumber, "Decimal"),
        PrintDisplayKind.Boolean => (PlacedBoolean, "Boolean"),
        PrintDisplayKind.Temporal => (PlacedTemporal, "DateTime"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string? UnsupportedPhase(FormulaEngine.Check check, bool isCondition)
    {
        if (check.Error != null) return check.Error;
        if (check.References.Any(r => r.Summary != null) || check.Identifiers.Contains("whilereadingrecords"))
            return "this script needs a record or summary evaluation phase before printing.";
        if (isCondition && check.Identifiers.Contains("beforereadingrecords"))
            return "BeforeReadingRecords needs a named formula field.";
        return null;
    }

    internal static void Apply(PrintDisplayTarget target, string property, PrintedCellFormat format,
        JsonElement ruleResult, bool fromFormula, JsonElement formulaValue, IReadOnlyDictionary<string, object?> values)
    {
        switch (target.Kind)
        {
            case PrintDisplayKind.Number:
                decimal? amount = fromFormula
                    ? formulaValue is { ValueKind: JsonValueKind.Number } rawNumber && rawNumber.TryGetDecimal(out decimal value) ? value : null
                    : values.GetValueOrDefault(PlacedNumber) as decimal?;
                format.SetNumericFormat(target.Object, property, ruleResult, amount);
                break;
            case PrintDisplayKind.Boolean:
                bool? flag = fromFormula
                    ? formulaValue.ValueKind is JsonValueKind.True or JsonValueKind.False ? formulaValue.GetBoolean() : null
                    : values.GetValueOrDefault(PlacedBoolean) as bool?;
                format.SetBooleanFormat(target.Object, ruleResult, flag);
                break;
            case PrintDisplayKind.Temporal:
                DateTime? dt = null;
                if (fromFormula)
                {
                    if (formulaValue.ValueKind == JsonValueKind.Object && formulaValue.TryGetProperty("iso", out var iso) &&
                        iso.ValueKind == JsonValueKind.String && TemporalDisplay.TryParseTemporal(iso.GetString(), out var parsed))
                        dt = parsed;
                    else if (formulaValue.ValueKind == JsonValueKind.String && TemporalDisplay.TryParseTemporal(formulaValue.GetString(), out var parsedStr))
                        dt = parsedStr;
                }
                else if (values.GetValueOrDefault(PlacedTemporal) is DateInput di &&
                    TemporalDisplay.TryParseTemporal(di.date, out var parsedInput))
                {
                    dt = parsedInput;
                }
                format.SetTemporalFormat(target.Object, property, ruleResult, dt);
                break;
        }
    }
}
