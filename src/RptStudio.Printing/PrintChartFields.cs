using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The chart's captions can still name the previous database field after a formula is
// chosen in Crystal. Use the saved detail-grid source for the chart's actual data.
internal static class PrintChartFields
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        foreach (var section in layout.Sections)
        {
            if (section.FileIndex < 0 || section.FileIndex >= report.Sections.Count) continue;
            var objects = report.Sections[section.FileIndex].Objects;
            foreach (var site in section.Objects.Where(o => o.Chart?.FormulaInputs.Any() == true))
            {
                var sources = site.Chart!;
                var matches = objects.OfType<ChartObject>().Where(chart => chart.Name == site.Name && chart.Bounds == site.Bounds).Take(2).ToArray();
                if (matches is not [var chart]) continue;
                // The converter takes bare calculated dataset field names on a chart axis.
                var categories = sources.CategoryFields.Any(f => f.StartsWith('@'))
                    ? sources.CategoryFields.Select(field => field.StartsWith('@') ? field[1..] : field[(field.IndexOf('.') + 1)..]).ToList()
                    : chart.CategoryFields;
                objects[objects.IndexOf(chart)] = new ChartObject
                {
                    Name = chart.Name, Bounds = chart.Bounds, Format = chart.Format, SuppressOverride = chart.SuppressOverride,
                    SuppressFormula = chart.SuppressFormula, Title = chart.Title, Kind = chart.Kind, Stacking = chart.Stacking,
                    CategoryFields = categories, CategoryConditions = chart.CategoryConditions,
                    SeriesField = sources.FormulaSeries?[1..] ?? chart.SeriesField, SeriesFunction = chart.SeriesFunction,
                    CategoryAxisTitle = chart.CategoryAxisTitle, ValueAxisTitle = chart.ValueAxisTitle,
                    ShowLegend = chart.ShowLegend, LegendPosition = chart.LegendPosition,
                    ValueAxisGridLines = chart.ValueAxisGridLines, CategoryAxisGridLines = chart.CategoryAxisGridLines,
                    TitleFont = chart.TitleFont, CategoryAxisTitleFont = chart.CategoryAxisTitleFont, ValueAxisTitleFont = chart.ValueAxisTitleFont,
                    LegendFont = chart.LegendFont, CategoryLabelFont = chart.CategoryLabelFont, ValueLabelFont = chart.ValueLabelFont,
                    Palette = chart.Palette, ColorByCategory = chart.ColorByCategory, ChartIndex = chart.ChartIndex
                };
            }
        }
    }
}
