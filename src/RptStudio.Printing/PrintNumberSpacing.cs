using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintNumberSpacing
{
    // The width of a text: family, size in points, bold, italic, text. Null when the
    // converter has no table for the family or a character.
    internal static readonly Func<string?, double, bool, bool, string, double?> Points =
        typeof(Majorsilence.Crystal.Converter.RdlConverter).Assembly
            .GetType("Majorsilence.Crystal.Converter.TextWidths", true)!
            .GetMethod("Points", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .CreateDelegate<Func<string?, double, bool, bool, string, double?>>();

    // SP40 uses 13 characters for a 55 pt field in Tahoma at 7.45 pt. Estimate the
    // capacity of other widths by how many digits fit, then right-align the run.
    // Count the sign, separators and stored spaces. Use the converter's font table so a
    // substitute face on the preview machine doesn't change the number of spaces.
    internal static string PadFixed(PageText cell, string amount, string prefix, double? turnedLength = null)
    {
        var style = cell.SI;
        if (style.TextAlign != TextAlignEnum.Right ||
            !amount.StartsWith(prefix, StringComparison.Ordinal) || amount.Length <= prefix.Length) return amount;
        double? Width(string text) => Points(style.FontFamily, style.FontSize, style.IsFontBold(),
            style.FontStyle == FontStyleEnum.Italic, text);
        if (Width("0") is not double digit || digit <= 0) return amount;
        double room = turnedLength ?? cell.W - style.PaddingLeft - style.PaddingRight;
        double capacity = Math.Floor(room / digit);
        // A damaged width or font size must not generate unbounded text for every row.
        if (capacity is not (> 0 and <= 1024) || capacity <= amount.Length) return amount;
        // A wide custom symbol can use more room than the same number of digits.
        string padded = amount.Insert(prefix.Length, new string(' ', (int)capacity - amount.Length));
        return Width(padded) <= room ? padded : amount;
    }

    // A left-aligned number in a Crystal detail has space for a leading minus. The SP40
    // SharedStore export starts the invoice field at 276 pt and prints a Tahoma space
    // there before the first digit at 278.066 pt. Let the current font set the advance.
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        foreach (var band in layout.Sections)
        {
            if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
            var section = report.Sections[band.FileIndex];
            if (section.Type != SectionType.Details) continue;
            foreach (var field in section.Objects.OfType<FieldObject>())
            {
                if (field.Format.HAlign != HorizontalAlignment.Left) continue;
                var controls = band.Objects.Where(o => o.Kind == "Field" && o.Name == field.Name && o.Bounds == field.Bounds)
                    .Take(2).ToArray();
                if (controls is [var placed] && placed.NumberDisplay == null && SignPattern(field, placed) is { } pattern)
                    field.Format = field.Format with { FormatString = pattern };
            }
        }
    }

    // A plain, single-section numeric pattern puts a minus before negatives.
    // Keep that form and give positives and zero one leading space, also when
    // a later print pass must apply a saved rounding step.
    internal static string? SignPattern(FieldObject field, LayoutObject placed) =>
        field.SummaryFunction == null && field.Format.HAlign == HorizontalAlignment.Left &&
        field.Format.FormatString is { } pattern && placed.GridId == null &&
        placed.StoredFormatRules is not { Count: > 0 } &&
        placed.BindingType is "Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal" &&
        Regex.IsMatch(pattern, @"\A(?:#,##)?0(?:\.0{1,9})?\z", RegexOptions.CultureInvariant)
            ? "\" \"" + pattern + ";-" + pattern : null;
}
