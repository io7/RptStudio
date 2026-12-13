using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// A left-aligned number in a Crystal detail has space for a leading minus. The SP40
// SharedStore export starts the invoice field at 276 pt and prints a Tahoma space
// there before the first digit at 278.066 pt. Let the current font set the advance.
internal static class PrintNumberSpacing
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        foreach (var band in layout.Sections)
        {
            if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
            var section = report.Sections[band.FileIndex];
            if (section.Type != SectionType.Details) continue;
            foreach (var field in section.Objects.OfType<FieldObject>())
            {
                if (field.SummaryFunction != null || field.Format.HAlign != HorizontalAlignment.Left ||
                    field.Format.FormatString is not { } pattern ||
                    !Regex.IsMatch(pattern, @"\A(?:#,##)?0(?:\.0{1,9})?\z", RegexOptions.CultureInvariant)) continue;
                var controls = band.Objects.Where(o => o.Kind == "Field" && o.Name == field.Name && o.Bounds == field.Bounds)
                    .Take(2).ToArray();
                if (controls is not [var placed] || placed.GridId != null || placed.NumberDisplay != null ||
                    placed.StoredFormatRules is { Count: > 0 } ||
                    placed.BindingType is not ("Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Currency" or "Decimal")) continue;

                // A plain, single-section numeric pattern puts a minus before negatives.
                // Keep that form and give positives and zero one leading space.
                field.Format = field.Format with { FormatString = "\" \"" + pattern + ";-" + pattern };
            }
        }
    }
}
