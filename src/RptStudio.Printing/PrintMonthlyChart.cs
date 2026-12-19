using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// The measured monthly column chart has one color per month and a matching
// right-hand key. Keep its native position and visibility, and put the labels
// and shapes in the printed page so they remain searchable at any zoom.
internal static class PrintMonthlyChart
{
    internal static bool Replace(XElement plot, ChartObject chart, SortedDictionary<DateTime, decimal> months)
    {
        XNamespace ns = plot.Name.Namespace;
        double width = chart.Bounds.Width / 20d, height = chart.Bounds.Height / 20d;
        // The subtitle and footnote layout gives the chart a smaller inner box.
        // Keep that layout and any unsupported axis or data setting intact.
        if ((string?)plot.Element(ns + "Height") != Points(height) || (string?)plot.Element(ns + "Width") != Points(width) ||
            !chart.ShowLegend || chart.LegendPosition != ChartLegendPosition.Right ||
            !chart.ValueAxisGridLines || chart.CategoryAxisGridLines ||
            !SingleLine(chart.Title) || !SingleLine(chart.ValueAxisTitle) || !SingleLine(chart.CategoryAxisTitle) ||
            plot.Element(ns + "Action") != null || months.Count < 2) return false;

        double title = Size(chart.TitleFont), axis = Size(chart.CategoryAxisTitleFont), label = Size(chart.CategoryLabelFont);
        if (title <= 0 || axis <= 0 || label <= 0 || Size(chart.ValueAxisTitleFont) != axis ||
            Size(chart.LegendFont) != label || Size(chart.ValueLabelFont) != label) return false;

        var dates = months.Keys.Select(d => d.ToString(PrintGroupNames.MonthlyPattern, CultureInfo.InvariantCulture)).ToArray();
        // Aim for seven intervals using whole 1, 2, 5 steps. With the saved
        // 140-unit range the reference shows eight labels from 0 through 140.
        double max = (double)months.Values.Max();
        if (max == 0) return false;
        double power = Math.Pow(10, Math.Max(0, Math.Floor(Math.Log10(max / 7))));
        double step = new[] { 1, 2, 5, 10 }.First(n => n * power * 7 >= max) * power;
        int divisions = (int)Math.Ceiling(max / step);
        string Tick(int i) => (i * step).ToString("0", CultureInfo.InvariantCulture);

        // Margins and gaps follow the chart's 96 dpi lettering. The labels
        // use tabular Arial digits, including in the right-hand legend.
        double gap = label * 5 / 9, margin = label * 7 / 9, row = 1.4 * label;
        double dateWidth = (dates.Max(s => s.Length) - 0.5) * label * 0.556;
        double legendWidth = dateWidth + 3 * margin + label + gap;
        const double pixel = 0.75;
        double legendLeft = width - pixel - margin - legendWidth;
        double left = margin + axis + 4 * gap + Tick(divisions).Length * label * 0.556;
        double right = legendLeft - margin;
        double top = margin * 3 + title, bottom = height - margin - axis - label - gap * 3;
        double legendHeight = row * dates.Length + gap * 2;
        double legendTop = (top + bottom - legendHeight) / 2;
        double slot = (right - left) / dates.Length;
        if (bottom - top < Math.Max(legendHeight, divisions * row) || slot < dateWidth + 2 * gap ||
            chart.Title.Length * title > width || chart.CategoryAxisTitle.Length * axis > right - left ||
            chart.ValueAxisTitle.Length * axis > bottom - top) return false;

        var frame = new XElement(ns + "Rectangle", plot.Attributes(), plot.Elements().Where(e =>
            e.Name.LocalName is "Left" or "Top" or "Width" or "Height" or "Visibility" or "ZIndex" or "ToolTip" or "Bookmark"));
        var foreground = new XElement(ns + "ReportItems");
        frame.Add(foreground);
        var items = foreground;
        var names = plot.Document!.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int number = 0;

        // RDL lays out siblings from top to bottom. Keep the whole grid in
        // one rectangle, behind every bar. This also keeps the value ticks
        // together in the PDF reading order, separate from the legend.
        var background = Draw("Rectangle", 0, 0, width, height, Fill("White"));
        items = new XElement(ns + "ReportItems");
        background.Add(items);
        Text(chart.Title, chart.TitleFont, 0, margin, width - 2 * pixel, title * 1.2);
        Text(chart.ValueAxisTitle, chart.ValueAxisTitleFont, margin + gap, top, axis * 1.35, bottom - top, vertical: true);
        Draw("Rectangle", left, top, right - left, bottom - top, Stroke(0.05));
        Draw("Line", left, top, 0, bottom - top, Stroke(0.8));
        for (int i = 0; i <= divisions; i++)
        {
            double y = bottom - (bottom - top) * i / divisions;
            Draw("Line", left, y, right - left, 0, Stroke(0.8));
            Text(Tick(i), chart.ValueLabelFont, 0, y - row / 2 - pixel, left - gap, row, "Right");
        }
        items = foreground;
        Text(chart.CategoryAxisTitle, chart.CategoryAxisTitleFont, left - pixel, bottom + row + 2 * gap - 3 * pixel, right - left, axis * 1.35);
        Draw("Rectangle", legendLeft, legendTop, legendWidth, legendHeight, Stroke(0.05));
        int index = 0;
        foreach (var value in months.Values)
        {
            double x = left + slot * index, bar = (double)value / (step * divisions) * (bottom - top);
            string color = chart.Palette[index];
            if (bar > 0) Draw("Rectangle", x + slot * 0.1, bottom - bar, slot * 0.8, bar, Fill(color));
            Text(dates[index], chart.CategoryLabelFont, x - pixel, bottom + gap / 2 + pixel, slot, row);
            double y = legendTop + gap + index * row;
            Draw("Rectangle", legendLeft + margin + pixel, y + (row - label) / 2, label, label, Fill(color));
            Text(dates[index], chart.LegendFont, legendLeft + margin + pixel + label + gap, y - pixel, dateWidth + margin, row, "Left");
            index++;
        }
        plot.ReplaceWith(frame);
        return true;

        XElement Fill(string color) => new(ns + "Style", new XElement(ns + "BackgroundColor", color));

        XElement Stroke(double size) => new(ns + "Style",
            new XElement(ns + "BorderStyle", new XElement(ns + "Default", "Solid")),
            new XElement(ns + "BorderColor", new XElement(ns + "Default", "Black")),
            new XElement(ns + "BorderWidth", new XElement(ns + "Default", Points(size))));

        XElement Draw(string kind, double x, double y, double w, double h, XElement style, string? text = null)
        {
            string name;
            do { name = "RptStudioPlot" + (++number).ToString(CultureInfo.InvariantCulture); } while (!names.Add(name));
            var item = new XElement(ns + kind, new XAttribute("Name", name),
                new XElement(ns + "Left", Points(x)), new XElement(ns + "Top", Points(y)),
                new XElement(ns + "Width", Points(w)), new XElement(ns + "Height", Points(h)),
                text == null ? null : new XElement(ns + "CanGrow", "false"),
                text == null ? null : new XElement(ns + "Value", PrintChartText.Literal(text)),
                style);
            items.Add(item);
            return item;
        }

        void Text(string text, ChartFont font, double x, double y, double w, double h, string align = "Center", bool vertical = false)
        {
            var style = new XElement(ns + "Style", new XElement(ns + "FontFamily", font.Name),
                new XElement(ns + "FontSize", Points(Size(font))), new XElement(ns + "TextAlign", align),
                new XElement(ns + "VerticalAlign", "Middle"));
            if (font.Bold) style.Add(new XElement(ns + "FontWeight", "Bold"));
            if (vertical) style.Add(new XElement(ns + "WritingMode", "tb-lr"));
            Draw("Textbox", x, y, w, h, style, text);
        }
    }

    private static bool SingleLine(string text) => !string.IsNullOrWhiteSpace(text) && text.IndexOfAny(['\r', '\n', '\t']) < 0;
    private static double Size(ChartFont font) =>
        font is { Name: "Arial", Italic: false, SizePt: > 0 } ? Math.Round(font.SizePt.Value / 0.75) * 0.75 : 0;
    private static string Points(double number) => number.ToString("0.###", CultureInfo.InvariantCulture) + "pt";
}
