using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The chart's captions can still name the previous database field after a formula is
// chosen in Crystal. Use the saved detail-grid source for the chart's actual data.
// A definition with a two-byte style or subtype also needs its captions and
// appearance from the reader that follows those widths.
internal static class PrintChartFields
{
    internal static void Apply(ReportDefinition report, ReportLayout layout)
    {
        foreach (var section in layout.Sections)
        {
            if (section.FileIndex < 0 || section.FileIndex >= report.Sections.Count) continue;
            var objects = report.Sections[section.FileIndex].Objects;
            foreach (var site in section.Objects)
            {
                if (site.Chart is not { } sources) continue;
                bool unsupported = ChartTypes.NotPrinted.Contains(sources.Family);
                if (!unsupported && !sources.FormulaInputs.Any() && !sources.WideStyle) continue;
                var matches = objects.OfType<ChartObject>().Where(chart => chart.Name == site.Name && chart.Bounds == site.Bounds).Take(2).ToArray();
                if (matches is not [var chart]) continue;
                // The parser substitutes columns when it can bind an unsupported chart's data.
                // Keep the native placement for PrintGraphicWarnings, but omit the substitute.
                if (unsupported)
                {
                    // A second native chart at the same placement may be the only one the parser bound.
                    if (section.Objects.Count(o => o.Chart != null && o.Name == site.Name && o.Bounds == site.Bounds) == 1)
                        objects.Remove(chart);
                    continue;
                }
                // A formula keeps its mark, which the converter drops: PrintFieldNames tells it from a column by that.
                var categories = sources.CategoryFields.Any(f => f.StartsWith('@'))
                    ? sources.CategoryFields.Select(field => field.StartsWith('@') ? field : field[(field.IndexOf('.') + 1)..]).ToList()
                    : chart.CategoryFields;
                // A saved report group takes precedence over a field name the
                // reader happened to recognize in the chart's axis captions.
                if (sources.UserDefined && sources.ReportGroupIndex is { } index &&
                    index < report.Groups.Count && report.Groups[index].FieldName is { Length: > 0 } group)
                    categories = [group];
                bool wide = sources.WideStyle;
                var appearance = wide ? sources.Appearance : null;
                // The sizes were already read from the drawing template.
                static ChartFont Face(ChartFont size, ReportFont? face) => face == null ? size
                    : new() { Name = face.Family, SizePt = size.SizePt, Bold = face.Bold, Italic = face.Italic };
                objects[objects.IndexOf(chart)] = new ChartObject
                {
                    Name = chart.Name, Bounds = chart.Bounds, Format = chart.Format, SuppressOverride = chart.SuppressOverride,
                    SuppressFormula = chart.SuppressFormula, Title = wide ? sources.Title : chart.Title, Kind = chart.Kind, Stacking = chart.Stacking,
                    CategoryFields = categories, CategoryConditions = chart.CategoryConditions,
                    SeriesField = sources.FormulaSeries ?? chart.SeriesField, SeriesFunction = chart.SeriesFunction,
                    CategoryAxisTitle = wide ? sources.CategoryAxis : chart.CategoryAxisTitle,
                    ValueAxisTitle = wide ? sources.ValueAxis : chart.ValueAxisTitle,
                    ShowLegend = appearance?.ShowLegend ?? chart.ShowLegend,
                    LegendPosition = appearance?.LegendPosition switch
                    {
                        null => chart.LegendPosition,
                        1 => ChartLegendPosition.Left,
                        2 => ChartLegendPosition.Bottom,
                        _ => ChartLegendPosition.Right
                    },
                    ValueAxisGridLines = appearance?.ValueGrid ?? chart.ValueAxisGridLines,
                    CategoryAxisGridLines = appearance?.CategoryGrid ?? chart.CategoryAxisGridLines,
                    TitleFont = Face(chart.TitleFont, appearance?.Title),
                    CategoryAxisTitleFont = Face(chart.CategoryAxisTitleFont, appearance?.CategoryTitle),
                    ValueAxisTitleFont = Face(chart.ValueAxisTitleFont, appearance?.ValueTitle),
                    LegendFont = Face(chart.LegendFont, appearance?.Legend),
                    CategoryLabelFont = Face(chart.CategoryLabelFont, appearance?.Labels),
                    ValueLabelFont = Face(chart.ValueLabelFont, appearance?.Labels),
                    Palette = chart.Palette, ColorByCategory = chart.ColorByCategory, ChartIndex = chart.ChartIndex
                };
            }
        }
    }
}
