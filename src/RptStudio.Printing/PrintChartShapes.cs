using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

// Chart labels and shapes drawn as report items, so that they stay searchable and
// sharp. Lengths are points inside the chart's own frame.
internal sealed class PrintChartShapes
{
    internal const string NamePrefix = "RptStudioPlot";
    private readonly XNamespace ns;
    private readonly HashSet<string> names;
    private int number;

    internal PrintChartShapes(XElement plot)
    {
        ns = plot.Name.Namespace;
        names = plot.Document!.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Items = new XElement(ns + "ReportItems");
        Frame = new XElement(ns + "Rectangle", plot.Attributes(), plot.Elements().Where(e =>
            e.Name.LocalName is "Left" or "Top" or "Width" or "Height" or "Visibility" or "ZIndex" or "ToolTip" or "Bookmark"), Items);
    }

    // Takes the chart's place in the report.
    internal XElement Frame { get; }
    // Where the next shape goes.
    internal XElement Items { get; set; }

    internal XElement Fill(string color) => new(ns + "Style", new XElement(ns + "BackgroundColor", color));

    // Without sides the whole outline is drawn.
    internal XElement Stroke(double size, params string[] sides) => new(ns + "Style",
        new XElement(ns + "BorderStyle", new XElement(ns + "Default", sides.Length == 0 ? "Solid" : "None"),
            sides.Select(side => new XElement(ns + side, "Solid"))),
        new XElement(ns + "BorderColor", new XElement(ns + "Default", "Black")),
        new XElement(ns + "BorderWidth", new XElement(ns + "Default", Points(size))));

    // The axis sits on the ends of the grid lines. Use a frame edge so the
    // half-stroke inset of a report's vertical line cannot move it.
    internal void VerticalAxis(double left, double top, double right, double bottom, double weight) =>
        Draw("Rectangle", left, top, right - left, bottom - top, Stroke(weight, "Left"));

    internal XElement Draw(string kind, double x, double y, double w, double h, XElement style, string? text = null)
    {
        string name;
        do { name = NamePrefix + (++number).ToString(CultureInfo.InvariantCulture); } while (!names.Add(name));
        var item = new XElement(ns + kind, new XAttribute("Name", name),
            new XElement(ns + "Left", Points(x)), new XElement(ns + "Top", Points(y)),
            new XElement(ns + "Width", Points(w)), new XElement(ns + "Height", Points(h)),
            text == null ? null : new XElement(ns + "CanGrow", "false"),
            text == null ? null : new XElement(ns + "Value", PrintChartText.Literal(text)),
            style);
        Items.Add(item);
        return item;
    }

    internal void Text(string text, ChartFont font, double size, double x, double y, double w, double h,
        string align = "Center", string vertical = "Middle", bool turned = false)
    {
        var style = new XElement(ns + "Style", new XElement(ns + "FontFamily", font.Name),
            new XElement(ns + "FontSize", Points(size)), new XElement(ns + "TextAlign", align),
            new XElement(ns + "VerticalAlign", vertical));
        if (font.Bold) style.Add(new XElement(ns + "FontWeight", "Bold"));
        if (turned) style.Add(new XElement(ns + "WritingMode", "tb-lr"));
        Draw("Textbox", x, y, w, h, style, text);
    }

    internal static string Points(double number) => number.ToString("0.###", CultureInfo.InvariantCulture) + "pt";
}
