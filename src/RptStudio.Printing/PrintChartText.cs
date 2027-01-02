using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintChartText
{
    // RDL charts have one heading and no footnote. Keep the data region and its native
    // axes, legend and series together inside the chart's original placement.
    internal static string Apply(ReportLayout? layout, string rdl)
    {
        if (layout == null) return rdl;
        var charts = layout.Sections.SelectMany(section => section.Objects).Where(obj => obj.Chart != null).ToArray();
        if (!charts.Any(obj => obj.Chart is { } c && (ChartTypes.NotPrinted.Contains(c.Family) || c.Subtitle.Length > 0 || c.Footnote.Length > 0 ||
            c.Title.StartsWith('=') || c.CategoryAxis.StartsWith('=') || c.ValueAxis.StartsWith('=')))) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var names = doc.Descendants().Attributes("Name").Select(attr => attr.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int sequence = 0;
        string NewName()
        {
            string next;
            do { next = "RptStudioChartText" + (++sequence).ToString(CultureInfo.InvariantCulture); } while (!names.Add(next));
            return next;
        }

        var byName = charts.ToLookup(obj => obj.Name.Length == 0 ? "" : RdlConverter.SubreportRdlName("", obj.Name));
        bool changed = false;
        foreach (var region in doc.Descendants(ns + "Chart").ToArray())
        {
            string name = (string?)region.Attribute("Name") ?? "";
            // Only a generated empty-result copy loses the suffix. A native
            // chart can itself have a name that ends in the same text.
            if (PrintTextElements.IsForEmptyResult(region)) name = name[..^PrintTextElements.NoRows.Length];
            var candidates = byName[name].ToArray();
            if (candidates.Length == 0 && name.StartsWith("chart_", StringComparison.Ordinal)) candidates = byName[""].ToArray();
            var heading = region.Element(ns + "Title");
            if (candidates.Length > 1)
                candidates = candidates.Where(obj => obj.Chart!.Title == (heading?.Element(ns + "Caption")?.Value ?? "")).ToArray();
            if (candidates is not [var obj] || obj.Chart is not { } chart) continue;
            string title = heading?.Element(ns + "Caption")?.Value ?? "";
            foreach (var caption in region.Descendants(ns + "Title").Elements(ns + "Caption"))
            {
                if (!caption.Value.StartsWith('=')) continue;
                caption.Value = Literal(caption.Value);
                changed = true;
            }
            bool omit = ChartTypes.NotPrinted.Contains(chart.Family);
            if (!omit && (chart.Subtitle.Length == 0 && chart.Footnote.Length == 0 || obj.Bounds.Width <= 0 || obj.Bounds.Height <= 0)) continue;

            var items = new XElement(ns + "ReportItems");
            var frame = new XElement(ns + (omit ? "Textbox" : "Rectangle"), new XAttribute("Name", NewName()));
            // A table cell supplies its own outer rectangle. Free placements carry their
            // position, dimensions, layer and visibility on the new frame.
            foreach (var attr in region.Elements().Where(e => e.Name.LocalName is "Left" or "Top" or "Width" or "Height" or "ZIndex" or "Visibility").ToArray())
            {
                attr.Remove();
                frame.Add(attr);
            }
            region.ReplaceWith(frame);
            // Leave a blank box instead of drawing substitute columns. Keeping the chart
            // through conversion preserves its table dependencies and section height.
            if (omit)
            {
                frame.Add(new XElement(ns + "CanGrow", "false"), new XElement(ns + "Value", "=\"\""));
                changed = true;
                continue;
            }
            frame.Add(items);
            string width = frame.Element(ns + "Width")?.Value ?? Points(obj.Bounds.Width / 20d);
            double height = obj.Bounds.Height / 20d, top = 0, bottom = height;
            bool showHeading = chart.Subtitle.Length > 0 && title.Length > 0;
            int lines = (showHeading ? 1 : 0) + (chart.Subtitle.Length > 0 ? 1 : 0) + (chart.Footnote.Length > 0 ? 1 : 0);
            double maxLine = height / (2 * lines);
            var titleStyle = heading?.Element(ns + "Style");
            if (showHeading)
            {
                string? nativeSize = titleStyle?.Element(ns + "FontSize")?.Value;
                double size = nativeSize?.EndsWith("pt", StringComparison.OrdinalIgnoreCase) == true &&
                    double.TryParse(nativeSize[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double points) ? points : 12;
                top += AddLine(title, size, titleStyle, top);
                heading!.Remove();
            }
            double CaptionLine(string value, ReportFont font, double edge, bool fromBottom = false)
            {
                // Crystal scales chart lettering with the original chart height. At
                // 4,480 twips its nominal sizes are 10 pt for a subtitle, 8 for a footnote.
                double size = Math.Max(1, Math.Floor(font.Size * 4 * obj.Bounds.Height / (3 * 4480d))) * 0.75;
                var style = new XElement(ns + "Style", new XElement(ns + "FontFamily", font.Family),
                    new XElement(ns + "FontWeight", font.Bold ? "Bold" : "Normal"),
                    new XElement(ns + "FontStyle", font.Italic ? "Italic" : "Normal"));
                return AddLine(value, size, style, edge, fromBottom);
            }
            if (chart.Subtitle.Length > 0) top += CaptionLine(chart.Subtitle, chart.SubtitleFont, top);
            if (chart.Footnote.Length > 0) bottom -= CaptionLine(chart.Footnote, chart.FootnoteFont, bottom, fromBottom: true);
            region.AddFirst(new XElement(ns + "Top", Points(top)), new XElement(ns + "Left", "0pt"),
                new XElement(ns + "Width", width), new XElement(ns + "Height", Points(bottom - top)));
            items.Add(region);
            changed = true;

            double AddLine(string text, double size, XElement? native, double edge, bool fromBottom = false)
            {
                double line = Math.Min(maxLine, size * 1.35 + 2);
                var style = native == null ? new XElement(ns + "Style") : new XElement(native);
                style.SetElementValue(ns + "FontSize", Points(Math.Min(size, line / 1.35)));
                style.SetElementValue(ns + "TextAlign", "Center");
                style.SetElementValue(ns + "VerticalAlign", "Middle");
                items.Add(new XElement(ns + "Textbox", new XAttribute("Name", NewName()),
                    new XElement(ns + "Top", Points(fromBottom ? edge - line : edge)), new XElement(ns + "Left", "0pt"),
                    new XElement(ns + "Width", width), new XElement(ns + "Height", Points(line)),
                    new XElement(ns + "CanGrow", "false"), new XElement(ns + "Value", Literal(text)), style));
                return line;
            }
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    internal static string Literal(string text) => text.StartsWith('=') ? "=\"" + text.Replace("\"", "\"\"") + "\"" : text;
    private static string Points(double value) => value.ToString("0.###", CultureInfo.InvariantCulture) + "pt";
}
