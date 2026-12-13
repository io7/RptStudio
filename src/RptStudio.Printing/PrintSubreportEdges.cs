using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A child table can retain its original columns inside a narrower placement. Reflowing
// the last column would move right-aligned amounts and change wrapping and pagination.
internal sealed class PrintSubreportEdges(PageLayout paper)
{
    // A child can mark the frame, the amounts to be clipped and the final row
    // the converter reserves for the bottom border. Keep those last rows distinct.
    private readonly Dictionary<string, (string Child, bool IsRoom)> marks = [];
    internal bool Active => marks.Count != 0;

    internal void Mark(ReportDefinition report, ref string main, Dictionary<string, string> children)
    {
        if (children.Count == 0) return;
        // Only unlinked amounts have a verified clip. Linked placements may still
        // have the same outer border, as on the repeated invoice subreport.
        var linked = PrintReportFooterBreaks.Placements(report, null)
            .Where(p => p.Placement.Links.Count != 0)
            .Select(p => RdlConverter.SubreportRdlName("Report_", p.Placement.SubreportName))
            .ToHashSet(StringComparer.Ordinal);
        var parent = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        XNamespace ns = parent.Root!.Name.Namespace;
        foreach (var placements in parent.Descendants(ns + "Subreport")
            .GroupBy(x => x.Element(ns + "ReportName")?.Value))
        {
            if (placements.Key is not { } name || !children.TryGetValue(name, out var rdl)) continue;
            var frames = placements.Select(x => x.Parent?.Parent).OfType<XElement>()
                .Where(x => x.Name == ns + "Rectangle" && x.Element(ns + "ToolTip") == null && PrintLineLimits.FrameWidth(x) > 0)
                .ToArray();
            if (frames.Length == 0) continue;
            var child = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            double width = frames.Min(PrintLineLimits.FrameWidth);
            var amounts = linked.Contains(name) ? [] : child.Descendants(ns + "Table")
                .Where(t => PrintLineLimits.FrameWidth(t) > width + 0.001)
                .SelectMany(t => t.Descendants(ns + "Textbox"))
                .Where(b => b.Element(ns + "ToolTip") == null && b.Element(ns + "Style") is { } style &&
                    style.Element(ns + "TextAlign")?.Value == "Right" &&
                    style.Element(ns + "Format")?.Value is ['#' or '0', ..])
                .ToArray();
            // The bordered child ends with a 2 pt spacer. Only adjust a frame when
            // we actually find that spacer at its foot on the printed page.
            bool bordered = frames.Any(f => f.Element(ns + "Style")?.Element(ns + "BorderStyle") != null);
            var rooms = !bordered ? [] : child.Descendants(ns + "Textbox")
                .Where(t => t.Element(ns + "ToolTip") == null && t.Element(ns + "Value")?.Value == "" &&
                    ((string?)t.Attribute("Name"))?.EndsWith("_Room", StringComparison.Ordinal) == true &&
                    t.Ancestors(ns + "Footer").Any())
                .ToArray();
            if (amounts.Length == 0 && rooms.Length == 0) continue;

            // Each child has its own token. Other print passes own any existing tooltips.
            var mark = "RptStudioChildEdge" + Guid.NewGuid().ToString("N");
            marks.Add(mark, (name, false));
            if (rooms.Length != 0)
            {
                string roomMark = mark + "Room";
                marks.Add(roomMark, (name, true));
                foreach (var room in rooms) room.SetElementValue(ns + "ToolTip", roomMark);
            }
            foreach (var frame in frames) frame.SetElementValue(ns + "ToolTip", mark);
            foreach (var box in amounts) box.SetElementValue(ns + "ToolTip", mark);
            children[name] = child.ToString(SaveOptions.DisableFormatting);
        }
        if (Active) main = parent.ToString(SaveOptions.DisableFormatting);
    }

    internal Task Render(Report report, MemoryStreamGen output, Pages pages)
    {
        if (!Active) return report.RunRenderPdf(output, pages);
        var clips = new Dictionary<PageItem, float>();
        var borders = new HashSet<PageItem>();
        foreach (Page page in pages)
        {
            var groups = page.Cast<PageItem>().Where(x => x.Tooltip != null && marks.ContainsKey(x.Tooltip))
                .GroupBy(x => marks[x.Tooltip].Child);
            foreach (var group in groups)
            {
                var frames = group.OfType<PageRectangle>().ToArray();
                foreach (var item in group)
                {
                    bool room = marks[item.Tooltip].IsRoom;
                    item.Tooltip = null!;
                    if (item is not PageText text || text.W <= 0) continue;
                    if (room)
                    {
                        // Text and rectangle coordinates can differ by a fraction of a twip.
                        var box = frames.FirstOrDefault(f => f.H > text.H && Math.Abs(text.X - f.X) < 0.05f &&
                            Math.Abs(text.Y + text.H - f.Y - f.H) < 0.05f);
                        if (box != null && text.H == 2 && HasSingleBlackBorder(box.SI)) borders.Add(box);
                        continue;
                    }
                    // Repeated placements have the same token. Resolve them on each final
                    // page, after conditional geometry and all page-break decisions.
                    var frame = frames.FirstOrDefault(f => text.Y >= f.Y && text.Y < f.Y + f.H &&
                        text.X >= f.X && text.X < f.X + f.W);
                    if (frame != null && text.X + text.W > frame.X + frame.W + 0.001f)
                        clips.Add(text, frame.X + frame.W);
                }
            }
        }
        return clips.Count == 0 && borders.Count == 0 ? report.RunRenderPdf(output, pages)
            : PrintPdf.WriteSubreportEdges(report, output, pages, clips, borders, paper);
    }

    // Only complete single black frames have a measured reference. A split frame
    // has an open side. Leave it, colored borders and other patterns to the writer.
    private static bool HasSingleBlackBorder(StyleInfo style)
    {
        static bool Single(BorderStyleEnum line, float width, System.Drawing.Color color) =>
            line == BorderStyleEnum.Solid && width == 1 && color.ToArgb() == System.Drawing.Color.Black.ToArgb();
        return Single(style.BStyleTop, style.BWidthTop, style.BColorTop)
            && Single(style.BStyleLeft, style.BWidthLeft, style.BColorLeft)
            && Single(style.BStyleRight, style.BWidthRight, style.BColorRight)
            && Single(style.BStyleBottom, style.BWidthBottom, style.BColorBottom);
    }
}
