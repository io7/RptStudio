using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// A column chart in Crystal's user-defined style, as an upgraded report keeps it: one
// colour per category, value gridlines and a key at the right. The proportions below
// follow the chart's box and lettering as Crystal prints them: read from two charts of
// 798 x 390 points, and within 0.5 points on a third of 789 x 274. The side margins and
// the one above the title also fit a chart of 360 x 217 in another style, to one of its
// pixels of 0.75 points.
internal static class PrintUserColumnChart
{
    // Crystal draws the chart in pixels of 1/600 inch and places that drawing, lettering
    // included, a little smaller than the object.
    private const double Pixel = 0.12, Across = 0.99658, Down = 0.99517;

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

        // The category labels take the size of the key. Their own height in the drawing
        // template is not used in this style.
        double title = Size(chart.TitleFont) * Down, key = Size(chart.LegendFont) * Down, value = Size(chart.ValueLabelFont) * Down;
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

        double width = frameWidth * Across, height = frameHeight * Down;
        // Free space beside the key, above and below the lettering, and between an axis and its labels.
        double side = width * 0.0117, edge = height * 0.027, gap = width * 0.0095;
        double labelWidth = columns.Max(c => Width(c.Label, key));
        double swatch = key * 0.93, space = key * 0.607, inset = side + key * 0.22;
        double legendWidth = Math.Max(inset + swatch + space + labelWidth + side + key * 0.89, width * 0.0835);
        double legendLeft = width - side - legendWidth;
        double left = width * 0.0179 + ticks.Max(t => Width(t, value)) + gap, right = legendLeft - width * 0.0075 - key * 0.4;
        // The title has a margin on both sides. The room under the axis fits a label turned by 45 degrees.
        double top = edge * 2 + title * 1.149, bottom = height - edge - key - labelWidth * 0.707 - gap;
        double pitch = key * 1.207, legendHeight = columns.Count * key * 1.1765 + width * 0.0227;
        double slot = (right - left) / columns.Count;
        double titleWidth = PrintNumberSpacing.Points("Arial", title, chart.TitleFont.Bold, false, chart.Title) ?? Width(chart.Title, title);
        // Longer labels are turned or staggered by Crystal. Leave those to the engine, with any
        // lettering that has no room. The key may reach into the margins above and below the plot.
        if (slot < labelWidth + 2 || titleWidth > width || legendHeight < (columns.Count - 1) * pitch + swatch ||
            bottom - top + edge * 2 < legendHeight || bottom - top < divisions * value ||
            height - bottom < value * 0.655) return false;

        var shapes = new PrintChartShapes(plot);
        var foreground = shapes.Items;
        // The grid stays in one rectangle, behind every column.
        var background = shapes.Draw("Rectangle", 0, 0, width, height, shapes.Fill("White"));
        shapes.Items = new XElement(ns + "ReportItems");
        background.Add(shapes.Items);
        double rule = Pen(50);
        Text(chart.Title, chart.TitleFont, title, 0, edge + title * 0.905, width, "Center");
        shapes.Draw("Rectangle", left, top, right - left, bottom - top, shapes.Stroke(rule));
        for (int i = 0; i <= divisions; i++)
        {
            double y = bottom - (bottom - top) * i / divisions;
            // This drawing style prints a rule at every tick even when the
            // standard chart's value-axis grid flag is clear.
            if (i > 0) shapes.Draw("Line", left, y, right - left, 0, shapes.Stroke(rule));
            Text(ticks[i], chart.ValueLabelFont, value, 0, y + value * 0.36, left - gap, "Right");
        }
        shapes.Draw("Rectangle", left, top, right - left, bottom - top, shapes.Stroke(Pen(100), "Left", "Bottom"));
        shapes.Items = foreground;

        double legendTop = (top + bottom - legendHeight) / 2;
        double first = legendTop + (legendHeight - (columns.Count - 1) * pitch - swatch) / 2;
        shapes.Draw("Rectangle", legendLeft, legendTop, legendWidth, legendHeight, shapes.Stroke(Pen(0)));
        for (int i = 0; i < columns.Count; i++)
        {
            var (label, amount) = columns[i];
            double bar = (double)(amount / (step * divisions)) * (bottom - top);
            string color = chart.Palette[i];
            if (bar > 0) shapes.Draw("Rectangle", left + slot * (i + 0.095), bottom - bar, slot * 0.81, bar, shapes.Fill(color));
            if (label.Length == 0) continue;
            Text(label, chart.CategoryLabelFont, key, left + slot * i, bottom + gap + key * 0.905, slot, "Center");
        }
        for (int i = 0; i < columns.Count; i++)
        {
            double y = first + i * pitch;
            shapes.Draw("Rectangle", legendLeft + inset, y, swatch, swatch, shapes.Fill(chart.Palette[i]));
            if (columns[i].Label.Length == 0) continue;
            double x = legendLeft + inset + swatch + space;
            Text(columns[i].Label, chart.LegendFont, key, x, y + key * 0.8, legendLeft + legendWidth - x, "Left");
        }
        plot.ReplaceWith(shapes.Frame);
        return true;

        // A pen is stored in 1/32767ths of the chart's height and is at least one pixel wide.
        double Pen(int units) => Math.Max(1, Math.Round(frameHeight / Pixel * units / 32767)) * Pixel * Down;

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
