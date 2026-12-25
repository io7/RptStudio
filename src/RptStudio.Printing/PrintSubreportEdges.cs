using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A child table can retain its original columns inside a narrower placement. Reflowing
// the last column would move right-aligned amounts and change wrapping and pagination.
internal sealed partial class PrintSubreportEdges(PageLayout paper)
{
    // A child can mark the frame, the amounts to be clipped and the final row
    // the converter reserves for the bottom border. Keep those last rows distinct.
    private enum Part { Frame, RightAligned, Room, Content }
    private readonly string prefix = "RptStudioChildEdge" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, (string Child, Part Part)> marks = [];
    private readonly Dictionary<PageItem, (string Child, Part Part, PageItem? Owner)> items = [];
    private readonly HashSet<string> stripPlaceholders = new(StringComparer.Ordinal);
    internal bool Active => marks.Count != 0;

    internal void RecordStripPlaceholder(string name) => stripPlaceholders.Add(name);

    internal void CopyMark(PageItem source, params PageItem[] derived)
    {
        if (!items.TryGetValue(source, out var mark)) return;
        var owner = mark.Owner ?? source;
        foreach (var item in derived) items[item] = (mark.Child, mark.Part, owner);
    }

    internal void Mark(ReportDefinition report, ref string main, Dictionary<string, string> children)
    {
        if (children.Count == 0) return;
        // In SapGroupedSub and SapSubFooters the grouped child already retains
        // its design width. SP40 clips the header and the right-aligned amounts
        // at each linked detail frame. Do not reflow the child to make them fit.
        // Repeated placements get separate RDL aliases, even when both refer
        // to the same native child. There is no clipping measurement for them.
        var childrenByIndex = PrintReportFooterBreaks.Placements(report, null)
            .ToLookup(p => p.Placement.SubdocumentIndex);
        var linked = childrenByIndex.SelectMany(g => g).Where(p => p.Placement.Links.Count != 0)
            .ToLookup(p => RdlConverter.SubreportRdlName("Report_", p.Placement.SubreportName), StringComparer.Ordinal);
        var parent = XDocument.Parse(main, LoadOptions.PreserveWhitespace);
        XNamespace ns = parent.Root!.Name.Namespace;
        foreach (var placements in parent.Descendants(ns + "Subreport")
            .GroupBy(x => x.Element(ns + "ReportName")?.Value))
        {
            if (placements.Key is not { } name || !children.TryGetValue(name, out var rdl)) continue;
            bool sidePage = sideChildren.Contains(name);
            bool linkedGroup = linked[name].ToArray() is [var link]
                && link.Placement.Links.Count == 1 && link.Child.Groups.Count == 1
                && childrenByIndex[link.Placement.SubdocumentIndex].Count() == 1
                && link.Child.Sections.Any(s => s.Type == SectionType.GroupHeader && s.RepeatGroupHeader)
                && PrintVisibleRecords.GroupedLimit(link.Child, link.Child.Sections.Where(s => s.Type == SectionType.Details).ToArray()) > 0
                && report.Sections.Any(s => s.Type == SectionType.Details && s.Objects.Contains(link.Placement))
                && link.Child.Sections.SelectMany(s => s.Objects)
                    .Any(o => (long)o.Bounds.Left + o.Bounds.Width > link.Placement.Bounds.Width);
            bool fullContent = sidePage || clippedChildren.Contains(name) || linkedGroup;
            var frames = placements.Select(x => x.Parent?.Parent).OfType<XElement>()
                .Where(x => x.Name == ns + "Rectangle" && (fullContent || x.Element(ns + "ToolTip")?.Value is not { } tooltip || PrintVariables.IsMarked(tooltip))
                    && PrintLineLimits.FrameWidth(x) > 0)
                .ToArray();
            if (frames.Length == 0) continue;
            var child = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            double width = frames.Min(PrintLineLimits.FrameWidth);
            var rightAligned = linked.Contains(name) || fullContent ? [] : child.Descendants(ns + "Table")
                .SelectMany(table =>
                {
                    bool wider = PrintLineLimits.FrameWidth(table) > width + 0.001;
                    bool header = (string?)table.Attribute("Name") == "TableReportHeader";
                    return table.Descendants(ns + "Textbox").Where(b =>
                        b.Element(ns + "ToolTip") == null && b.Element(ns + "Style") is { } style &&
                        style.Element(ns + "TextAlign")?.Value == "Right" &&
                        (wider && style.Element(ns + "Format")?.Value is ['#' or '0', ..] ||
                         header && b.Element(ns + "Left") is { } left &&
                         PrintLineLimits.Points(left.Value) + PrintLineLimits.FrameWidth(b) > width + 0.001));
                }).ToArray();
            // The bordered child ends with a 2 pt spacer. Only adjust a frame when
            // we actually find that spacer at its foot on the printed page.
            bool bordered = frames.Any(f => f.Element(ns + "Style")?.Element(ns + "BorderStyle") != null);
            var rooms = !bordered ? [] : child.Descendants(ns + "Textbox")
                .Where(t => t.Element(ns + "ToolTip") == null && t.Element(ns + "Value")?.Value == "" &&
                    ((string?)t.Attribute("Name"))?.EndsWith("_Room", StringComparison.Ordinal) == true &&
                    t.Ancestors(ns + "Footer").Any())
                .ToArray();
            if (rightAligned.Length == 0 && rooms.Length == 0 && !fullContent) continue;

            // Each child has its own tokens. Keep a previously tagged bottom
            // spacer out of the content so it cannot generate a second sheet.
            Tag(frames, Part.Frame);
            Tag(rooms, Part.Room);
            if (fullContent)
                Tag(child.Descendants().Where(x => x.Name == ns + "Textbox" || x.Name == ns + "Rectangle")
                    .Except(rooms), Part.Content);
            else
                Tag(rightAligned, Part.RightAligned);

            void Tag(IEnumerable<XElement> boxes, Part part)
            {
                var token = prefix + marks.Count;
                marks.Add(token, (name, part));
                foreach (var box in boxes.ToArray())
                {
                    if (box.Element(ns + "ToolTip") == null) box.SetElementValue(ns + "ToolTip", token);
                    else PrintItemMarks.Append(box, $"\"{token}\"");
                }
            }
            children[name] = child.ToString(SaveOptions.DisableFormatting);
        }
        // Clip only the fixed-height header-strip placeholders created by PrintFixedSubreports.
        if (stripPlaceholders.Count > 0)
        {
            int stripIndex = 0;
            foreach (var frame in parent.Descendants(ns + "Rectangle").Where(r => PrintLineLimits.FrameWidth(r) > 0))
            {
                double frameWidth = PrintLineLimits.FrameWidth(frame);
                var strips = frame.Element(ns + "ReportItems")?.Elements(ns + "Textbox")
                    .Where(t => (string?)t.Attribute("Name") is { } stripName && stripPlaceholders.Contains(stripName) &&
                        PrintLineLimits.FrameWidth(t) > frameWidth + 0.001).ToArray() ?? [];
                if (strips.Length == 0) continue;
                string stripKey = "Strip" + (++stripIndex).ToString(System.Globalization.CultureInfo.InvariantCulture);
                void TagStrip(IEnumerable<XElement> boxes, Part part)
                {
                    var token = prefix + marks.Count;
                    marks.Add(token, (stripKey, part));
                    foreach (var box in boxes)
                    {
                        if (box.Element(ns + "ToolTip") == null) box.SetElementValue(ns + "ToolTip", token);
                        else PrintItemMarks.Append(box, $"\"{token}\"");
                    }
                }
                TagStrip([frame], Part.Frame);
                TagStrip(strips, Part.Content);
            }
        }
        if (Active) main = parent.ToString(SaveOptions.DisableFormatting);
    }

    // A conditional currency format uses the same tooltip to evaluate its
    // expression. Keep the association even when that pass consumes its text.
    internal void ReadMarks(Pages pages)
    {
        if (!Active) return;
        items.Clear();
        foreach (Page page in pages)
            foreach (PageItem item in page)
            {
                if (item.Tooltip is not { } tip || tip.IndexOf(prefix, StringComparison.Ordinal) is not (>= 0 and var at)
                    || !marks.TryGetValue(tip[at..], out var mark)) continue;
                items[item] = (mark.Child, mark.Part, null);
                item.Tooltip = at == 0 ? null! : tip[..at];
            }
    }

    internal Task Render(Report report, MemoryStreamGen output, Pages pages, PrintObjectLooks? looks = null)
    {
        var ink = new PrintPdf.SubreportInk(paper, looks);
        if (!Active) return PrintPdf.WritePages(report, output, pages, ink);
        var split = new SplitFrames(ink);
        int number = 0;
        foreach (Page page in pages)
        {
            number++;
            var groups = page.Cast<PageItem>().Where(items.ContainsKey).GroupBy(x => items[x].Child);
            foreach (var group in groups)
            {
                var frames = group.OfType<PageRectangle>().Where(f => items[f].Part == Part.Frame).ToArray();
                var rooms = new HashSet<PageRectangle>();
                foreach (var item in group)
                {
                    var mark = items[item];
                    var part = mark.Part;
                    var anchor = mark.Owner ?? item;
                    if (part == Part.Content)
                    {
                        if (sideChildren.Contains(group.Key) && anchor is PageText t && anchor.X >= ink.SheetWidth - 0.01f)
                        {
                            if (item == anchor && item.W > 0 && !string.IsNullOrWhiteSpace(t.Text)) ink.OnNextSheet.Add(item);
                            else if (item != anchor) ink.Clips.Add(item, 0);
                            continue;
                        }
                        float anchorLeft = anchor is PageLine al ? MathF.Min(al.X, al.X2) : anchor.X;
                        var parent = frames
                            .Where(f => anchor.Y >= f.Y - 0.01f && anchor.Y < f.Y + f.H && anchorLeft >= f.X - 0.01f)
                            .OrderByDescending(f => f.X)
                            .FirstOrDefault();
                        float rightEdge = item is PageLine line ? MathF.Max(line.X, line.X2) : item.X + item.W;
                        if (parent != null && rightEdge > parent.X + parent.W + 0.001f)
                            ink.Clips.Add(item, parent.X + parent.W);
                        continue;
                    }
                    if (part == Part.Room)
                    {
                        if (item is not PageText roomText || roomText.W <= 0) continue;
                        // Text and rectangle coordinates can differ by a fraction of a twip.
                        var box = frames.FirstOrDefault(f => f.H > roomText.H && Math.Abs(roomText.X - f.X) < 0.05f &&
                            Math.Abs(roomText.Y + roomText.H - f.Y - f.H) < 0.05f);
                        if (box != null && roomText.H == 2) rooms.Add(box);
                        continue;
                    }
                    if (anchor is not PageText text || text.W <= 0) continue;
                    // Repeated placements have the same token. Resolve them on each final
                    // page, after conditional geometry and all page-break decisions.
                    var frame = frames.FirstOrDefault(f => text.Y >= f.Y && text.Y < f.Y + f.H &&
                        text.X >= f.X && text.X < f.X + f.W);
                    float itemRight = item is PageLine rightLine ? MathF.Max(rightLine.X, rightLine.X2) : item.X + item.W;
                    if (frame != null && itemRight > frame.X + frame.W + 0.001f)
                        ink.Clips.Add(item, frame.X + frame.W);
                }
                foreach (var frame in frames)
                {
                    if (rooms.Contains(frame) && HasSingleBlackBorder(frame.SI)) ink.Borders[frame] = Whole;
                    else split.Visit(group.Key, number, frame, rooms.Contains(frame));
                }
            }
        }
        return PrintPdf.WritePages(report, output, pages, ink);
    }

    internal bool IsWholeBlackFrame(Page page, PageRectangle frame) =>
        HasSingleBlackBorder(frame.SI) && HasBorderRoom(page, frame);

    internal bool IsSplitPair(Page page, PageRectangle first, PageRectangle last) =>
        items.TryGetValue(first, out var start) && start.Part == Part.Frame &&
        items.TryGetValue(last, out var end) && start.Child == end.Child &&
        Math.Abs(first.X - last.X) < 0.01f && Math.Abs(first.W - last.W) < 0.01f &&
        HasSingleBlackBorder(first.SI, openBottom: true) && HasSingleBlackBorder(last.SI, openTop: true) &&
        HasBorderRoom(page, last);

    private bool HasBorderRoom(Page page, PageRectangle frame)
    {
        if (!Active || !items.TryGetValue(frame, out var mark) || mark.Part != Part.Frame)
            return false;
        foreach (PageItem item in page)
        {
            if (item is not PageText text || text.W <= 0 || text.H != 2) continue;
            if (!items.TryGetValue(text, out var other) || other.Child != mark.Child || other.Part != Part.Room) continue;
            if (frame.H > text.H && Math.Abs(text.X - frame.X) < 0.05f &&
                Math.Abs(text.Y + text.H - frame.Y - frame.H) < 0.05f)
                return true;
        }
        return false;
    }

    // Only single black frames have a measured reference. A frame split across
    // pages has open sides and is resolved as a chain. Leave colored borders and
    // other patterns to the writer.
    private static bool HasSingleBlackBorder(StyleInfo style, bool openTop = false, bool openBottom = false) =>
        (openTop ? style.BStyleTop == BorderStyleEnum.None : Single(style.BStyleTop, style.BWidthTop, style.BColorTop))
        && Single(style.BStyleLeft, style.BWidthLeft, style.BColorLeft)
        && Single(style.BStyleRight, style.BWidthRight, style.BColorRight)
        && (openBottom ? style.BStyleBottom == BorderStyleEnum.None : Single(style.BStyleBottom, style.BWidthBottom, style.BColorBottom));

    private static bool Single(BorderStyleEnum line, float width, System.Drawing.Color color) =>
        line == BorderStyleEnum.Solid && width == 1 && color.ToArgb() == System.Drawing.Color.Black.ToArgb();
}
