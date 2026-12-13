using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A child table can retain its original columns inside a narrower placement. Reflowing
// the last column would move right-aligned amounts and change wrapping and pagination.
internal sealed class PrintSubreportEdges
{
    private readonly HashSet<string> marks = [];
    internal bool Active => marks.Count != 0;

    internal void Mark(ReportDefinition report, ref string main, Dictionary<string, string> children)
    {
        if (children.Count == 0) return;
        // The verified placements are unlinked. Linked instances can share a design
        // while using different keys, frames and data. Preserve those as they print today.
        var linked = PrintReportFooterBreaks.Placements(report, null)
            .Where(p => p.Placement.Links.Count != 0)
            .Select(p => RdlConverter.SubreportRdlName("Report_", p.Placement.SubreportName))
            .ToHashSet(StringComparer.Ordinal);
        var parent = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        XNamespace ns = parent.Root!.Name.Namespace;
        foreach (var placements in parent.Descendants(ns + "Subreport")
            .GroupBy(x => x.Element(ns + "ReportName")?.Value))
        {
            if (placements.Key is not { } name || linked.Contains(name) || !children.TryGetValue(name, out var rdl)) continue;
            var frames = placements.Select(x => x.Parent?.Parent).OfType<XElement>()
                .Where(x => x.Name == ns + "Rectangle" && x.Element(ns + "ToolTip") == null && PrintLineLimits.FrameWidth(x) > 0)
                .ToArray();
            if (frames.Length == 0) continue;
            var child = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            double width = frames.Min(PrintLineLimits.FrameWidth);
            var amounts = child.Descendants(ns + "Table")
                .Where(t => PrintLineLimits.FrameWidth(t) > width + 0.001)
                .SelectMany(t => t.Descendants(ns + "Textbox"))
                .Where(b => b.Element(ns + "ToolTip") == null && b.Element(ns + "Style") is { } style &&
                    style.Element(ns + "TextAlign")?.Value == "Right" &&
                    style.Element(ns + "Format")?.Value is ['#' or '0', ..])
                .ToArray();
            if (amounts.Length == 0) continue;

            // Each child has its own token. Other print passes own any existing tooltips.
            var mark = "RptStudioChildEdge" + Guid.NewGuid().ToString("N");
            marks.Add(mark);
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
        foreach (Page page in pages)
        {
            var groups = page.Cast<PageItem>().Where(x => x.Tooltip != null && marks.Contains(x.Tooltip))
                .GroupBy(x => x.Tooltip);
            foreach (var group in groups)
            {
                var frames = group.OfType<PageRectangle>().ToArray();
                foreach (var item in group)
                {
                    item.Tooltip = null!;
                    if (item is not PageText text || text.W <= 0) continue;
                    // Repeated placements have the same token. Resolve them on each final
                    // page, after conditional geometry and all page-break decisions.
                    var frame = frames.FirstOrDefault(f => text.Y >= f.Y && text.Y < f.Y + f.H &&
                        text.X >= f.X && text.X < f.X + f.W);
                    if (frame != null && text.X + text.W > frame.X + frame.W + 0.001f)
                        clips.Add(text, frame.X + frame.W);
                }
            }
        }
        return clips.Count == 0 ? report.RunRenderPdf(output, pages) : PrintPdf.WriteClipped(report, output, pages, clips);
    }
}
