using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// A column chart in Crystal's user-defined style, as an upgraded report keeps it: one
// colour per category, value gridlines and a key at the right. The proportions below
// follow the chart's box and lettering as Crystal prints them.
internal static class PrintUserColumnChart
{
    internal static bool Replace(XElement plot, ChartObject chart, IReadOnlyList<(string Label, decimal Value)> columns)
    {
        XNamespace ns = plot.Name.Namespace;
        double frameWidth = chart.Bounds.Width / 20d, frameHeight = chart.Bounds.Height / 20d;
        // Subtitles and footnotes give the chart a smaller inner box. Axis titles, other
        // legend places and italic or other faces have no measured layout here.
        if ((string?)plot.Element(ns + "Height") != PrintChartShapes.Points(frameHeight) ||
            (string?)plot.Element(ns + "Width") != PrintChartShapes.Points(frameWidth) ||
            plot.Element(ns + "Action") != null || !chart.ShowLegend || chart.LegendPosition != ChartLegendPosition.Right ||
            chart.CategoryAxisGridLines || chart.CategoryAxisTitle.Length > 0 || chart.ValueAxisTitle.Length > 0 ||
            string.IsNullOrWhiteSpace(chart.Title) || chart.Title.IndexOfAny(['\r', '\n', '\t']) >= 0 ||
            columns.Count == 0 || columns.Any(c => c.Label.IndexOfAny(['\r', '\n', '\t']) >= 0)) return false;

        double title = Size(chart.TitleFont), key = Size(chart.LegendFont), value = Size(chart.ValueLabelFont);
        if (title <= 0 || key <= 0 || value <= 0) return false;

        decimal max = columns.Max(c => c.Value);
        if (max < 0.000001m || max > 1_000_000_000_000_000m) return false;
        // The value axis has up to eight equal steps of 1, 2, 4 or 5 times a power of ten.
        int exponent = (int)Math.Floor(Math.Log10((double)max / 8));
        decimal power = 1;
        for (int i = 0; i < Math.Abs(exponent); i++) power = exponent < 0 ? power / 10 : power * 10;
        decimal step = new[] { 1, 2, 4, 5, 10 }.Select(n => n * power).First(s => s * 8 >= max);
        int divisions = (int)Math.Ceiling(max / step);
        var ticks = Enumerable.Range(0, divisions + 1)
            .Select(i => (i * step).ToString("0.############", CultureInfo.InvariantCulture)).ToArray();

        // Crystal draws into a box a little smaller than the object.
        double width = frameWidth * 0.99658, height = frameHeight * 0.99515;
        double margin = width * 0.0117;
        double labelWidth = columns.Max(c => Width(c.Label, key));
        double swatch = key * 0.93, gap = key * 0.607, inset = margin + key * 0.22;
        double legendWidth = Math.Max(inset + swatch + gap + labelWidth + margin + key * 0.89, width * 0.0835);
        double legendLeft = width - margin - legendWidth;
        double left = ticks.Max(t => Width(t, value)) + width * 0.0273, right = legendLeft - 5.9 - key * 0.4;
        // The room under the axis grows with the length of a label turned by 45 degrees.
        double top = title * 2.12, bottom = height - labelWidth * 0.707 - key * 1.91 - 6.8;
        double pitch = key * 1.207, legendHeight = columns.Count * pitch + 17.2;
        double slot = (right - left) / columns.Count;
        // Longer labels are turned or staggered by Crystal. Leave those to the engine.
        if (slot < labelWidth + 2 || Width(chart.Title, title) > width ||
            bottom - top < Math.Max(legendHeight, divisions * value)) return false;

        var shapes = new PrintChartShapes(plot);
        var foreground = shapes.Items;
        // The grid stays in one rectangle, behind every column.
        var background = shapes.Draw("Rectangle", 0, 0, width, height, shapes.Fill("White"));
        shapes.Items = new XElement(ns + "ReportItems");
        background.Add(shapes.Items);
        double rule = height * 0.00064;
        Text(chart.Title, chart.TitleFont, title, 0, title * 1.393, width, "Center");
        shapes.Draw("Rectangle", left, top, right - left, bottom - top, shapes.Stroke(rule));
        shapes.Draw("Line", left, top, 0, bottom - top, shapes.Stroke(rule * 2));
        for (int i = 0; i <= divisions; i++)
        {
            double y = bottom - (bottom - top) * i / divisions;
            // This drawing style prints a rule at every tick even when the
            // standard chart's value-axis grid flag is clear.
            shapes.Draw("Line", left, y, right - left, 0, shapes.Stroke(i == 0 ? rule * 2 : rule));
            Text(ticks[i], chart.ValueLabelFont, value, 0, y + value * 0.36, left - width * 0.0095, "Right");
        }
        shapes.Items = foreground;

        double legendTop = (top + bottom - legendHeight) / 2;
        double first = legendTop + (legendHeight - (columns.Count - 1) * pitch - swatch) / 2;
        shapes.Draw("Rectangle", legendLeft, legendTop, legendWidth, legendHeight, shapes.Stroke(0.05));
        for (int i = 0; i < columns.Count; i++)
        {
            var (label, amount) = columns[i];
            double bar = (double)(amount / (step * divisions)) * (bottom - top);
            string color = chart.Palette[i];
            if (bar > 0) shapes.Draw("Rectangle", left + slot * (i + 0.095), bottom - bar, slot * 0.81, bar, shapes.Fill(color));
            if (label.Length == 0) continue;
            Text(label, chart.CategoryLabelFont, key, left + slot * i, bottom + key * 0.933 + 7.15, slot, "Center");
        }
        for (int i = 0; i < columns.Count; i++)
        {
            double y = first + i * pitch;
            shapes.Draw("Rectangle", legendLeft + inset, y, swatch, swatch, shapes.Fill(chart.Palette[i]));
            if (columns[i].Label.Length == 0) continue;
            double x = legendLeft + inset + swatch + gap;
            Text(columns[i].Label, chart.LegendFont, key, x, y + key * 0.8, legendLeft + legendWidth - x, "Left");
        }
        plot.ReplaceWith(shapes.Frame);
        return true;

        // A textbox sets its first baseline Arial's ascent below its top.
        void Text(string text, ChartFont font, double size, double x, double baseline, double room, string align) =>
            shapes.Text(text, font, size, x, baseline - size * 0.905, room, size * 1.2, align, vertical: "Top");
    }

    private static double Size(ChartFont font) =>
        font is { Name: "Arial", Italic: false, SizePt: > 0 } ? font.SizePt.Value : 0;

    // Arial's advance widths for the printable ASCII characters, in thousandths of an em.
    // Other letters are taken to be as wide as a digit. Bold lettering runs a little wider.
    private static readonly int[] Advances =
    [
        278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
        556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
        1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
        667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
        333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
        556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584
    ];

    internal static double Width(string text, double size) =>
        text.Sum(c => c is >= ' ' and <= '~' ? Advances[c - ' '] : 556) * size / 1000;
}
