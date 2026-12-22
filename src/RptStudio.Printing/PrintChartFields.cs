using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The chart's captions can still name the previous database field after a formula is
// chosen in Crystal. Use the saved detail-grid source for the chart's actual data.
// A definition with a two-byte style or subtype also needs its title, legend and
// lettering from the reader that follows those widths.
internal static class PrintChartFields
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        foreach (var section in layout.Sections)
        {
            if (section.FileIndex < 0 || section.FileIndex >= report.Sections.Count) continue;
            var objects = report.Sections[section.FileIndex].Objects;
            foreach (var site in section.Objects.Where(o => o.Chart is { } c && (c.FormulaInputs.Any() || c.WideStyle)))
            {
                var sources = site.Chart!;
                var matches = objects.OfType<ChartObject>().Where(chart => chart.Name == site.Name && chart.Bounds == site.Bounds).Take(2).ToArray();
                if (matches is not [var chart]) continue;
                // The converter takes bare calculated dataset field names on a chart axis.
                var categories = sources.CategoryFields.Any(f => f.StartsWith('@'))
                    ? sources.CategoryFields.Select(field => field.StartsWith('@') ? field[1..] : field[(field.IndexOf('.') + 1)..]).ToList()
                    : chart.CategoryFields;
                bool wide = sources.WideStyle;
                var lettering = wide ? sources.Lettering : null;
                // The sizes were already read from the drawing template.
                static ChartFont Face(ChartFont size, ReportFont? face) => face == null ? size
                    : new() { Name = face.Family, SizePt = size.SizePt, Bold = face.Bold, Italic = face.Italic };
                objects[objects.IndexOf(chart)] = new ChartObject
                {
                    Name = chart.Name, Bounds = chart.Bounds, Format = chart.Format, SuppressOverride = chart.SuppressOverride,
                    SuppressFormula = chart.SuppressFormula, Title = wide ? sources.Title : chart.Title, Kind = chart.Kind, Stacking = chart.Stacking,
                    CategoryFields = categories, CategoryConditions = chart.CategoryConditions,
                    SeriesField = sources.FormulaSeries?[1..] ?? chart.SeriesField, SeriesFunction = chart.SeriesFunction,
                    CategoryAxisTitle = wide ? sources.CategoryAxis : chart.CategoryAxisTitle,
                    ValueAxisTitle = wide ? sources.ValueAxis : chart.ValueAxisTitle,
                    ShowLegend = lettering?.ShowLegend ?? chart.ShowLegend,
                    LegendPosition = lettering?.LegendPosition switch
                    {
                        null => chart.LegendPosition,
                        1 => ChartLegendPosition.Left,
                        2 => ChartLegendPosition.Bottom,
                        _ => ChartLegendPosition.Right
                    },
                    ValueAxisGridLines = chart.ValueAxisGridLines, CategoryAxisGridLines = chart.CategoryAxisGridLines,
                    TitleFont = Face(chart.TitleFont, lettering?.Title),
                    CategoryAxisTitleFont = chart.CategoryAxisTitleFont, ValueAxisTitleFont = chart.ValueAxisTitleFont,
                    LegendFont = Face(chart.LegendFont, lettering?.Legend),
                    CategoryLabelFont = Face(chart.CategoryLabelFont, lettering?.Labels),
                    ValueLabelFont = Face(chart.ValueLabelFont, lettering?.Labels),
                    Palette = chart.Palette, ColorByCategory = chart.ColorByCategory, ChartIndex = chart.ChartIndex
                };
            }
        }
    }
}
