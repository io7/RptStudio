using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal shifts continuation-page body origins in these measured page-break cases:
// 1. RM-8129 (R-153/R-156, Growing): a KeepTogether Details row that grew via CanGrow and
//    overflowed whole onto a new page prints without its measured 20-twip (1 pt) top object offset.
// 2. RM-8130 (R-134, SharedStore): a whole single-black-bordered subreport frame in Details whose
//    design height fit at the foot of the previous page while its grown height overflowed whole
//    onto the next page shifts down by the 2 pt border room together with the rest of that page.
// 3. A kept linked child with an explicit break before its report footer reserves the same
//    2 pt when its opening and closing pieces both start on fresh sheets.
internal sealed class PrintPageBreakOffsets(PageLayout paper)
{
    private readonly string prefix = "RptStudioPageBreak" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<PageItem, int> growItems = [];
    private readonly Dictionary<PageItem, int> detailFrames = [];
    private float bodyTop;
    private float bodyBottom;
    private float detailDesignHeight;
    private float growingLift;
    private bool borderedDetailSubreport;
    private float splitFooterHeight;

    internal bool Active => growingLift > 0 || borderedDetailSubreport;

    internal void Mark(ReportDefinition report, ref string mainRdl)
    {
        bodyTop = bodyBottom = detailDesignHeight = growingLift = splitFooterHeight = 0;
        borderedDetailSubreport = false;
        growItems.Clear();
        detailFrames.Clear();

        // Exclude multi-column layouts and bottom-anchored body sections whose geometry does not match the measured rules.
        if (report.DetailColumns != null) return;
        if (report.Sections.Any(s => s.Type != SectionType.PageFooter && !s.Suppress && s.PrintAtBottomOfPage)) return;

        var details = report.Sections.Where(s => s.Type == SectionType.Details && !s.Suppress).ToArray();
        if (details.Length != 1 || details[0].HeightTwips <= 0) return;
        var detail = details[0];
        if (detail.NewPageBefore || detail.NewPageAfter) return;

        var doc = XDocument.Parse(mainRdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        if (table == null) return;
        if (table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage") != null) return;

        float pageHeight = Points(doc.Root.Element(ns + "PageHeight"), paper.HeightTwips / 20f);
        float topMargin = Points(doc.Root.Element(ns + "TopMargin"), paper.TopMarginTwips / 20f);
        float bottomMargin = Points(doc.Root.Element(ns + "BottomMargin"), paper.BottomMarginTwips / 20f);
        float pageHeader = Points(doc.Root.Element(ns + "PageHeader")?.Element(ns + "Height"), 0f);
        float pageFooter = Points(doc.Root.Element(ns + "PageFooter")?.Element(ns + "Height"), 0f);
        float repeatedHeaders = 0f;
        foreach (var header in table.Descendants(ns + "Header").Where(h => h.Element(ns + "RepeatOnNewPage")?.Value == "true"))
        {
            repeatedHeaders += header.Element(ns + "TableRows")?.Elements(ns + "TableRow")
                .Where(r => !string.Equals(r.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                .Sum(r => Points(r.Element(ns + "Height"), 0f)) ?? 0f;
        }
        bodyTop = topMargin + pageHeader + repeatedHeaders;
        bodyBottom = pageHeight - bottomMargin - pageFooter;
        if (bodyBottom <= bodyTop) return;

        detailDesignHeight = detail.HeightTwips / 20f;
        var detailsEl = table.Element(ns + "Details");
        if (detailsEl == null) return;

        bool modified = false;

        // RM-8129: KeepTogether Details with a CanGrow field/text and the measured 20-twip (1 pt) top offset.
        // Other offsets remain unmeasured on disk (R-156) and are not shifted.
        if (detail.KeepTogether && detail.Objects.Count > 0 &&
            detail.Objects.Any(o => o is (FieldObject or TextObject) && o.Format.CanGrow) &&
            !detail.Objects.Any(o => o is SubreportObject))
        {
            int minTop = detail.Objects.Min(o => o.Bounds.Top);
            if (minTop == 20 && minTop < detail.HeightTwips)
            {
                var growBoxes = detailsEl.Descendants(ns + "Textbox")
                    .Where(t => string.Equals(t.Element(ns + "CanGrow")?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (growBoxes.Length > 0)
                {
                    growingLift = minTop / 20f;
                    string tagExpr = $"\"{prefix}G|\" & CStr(RowNumber(Nothing)) & \"|\"";
                    foreach (var box in growBoxes)
                    {
                        if (box.Element(ns + "ToolTip") == null) box.SetElementValue(ns + "ToolTip", "=" + tagExpr);
                        else PrintItemMarks.Append(box, tagExpr);
                    }
                    modified = true;
                }
            }
        }

        // RM-8130: Details section containing a single-bordered subreport that can grow and overflow whole.
        // A formula can give or take a line, so read them from the frame and not from the design. The printed frame tells which records have all four.
        bool HasFourLines(XElement frame) => frame.Element(ns + "Style")!.Element(ns + "BorderStyle")!.Elements().Count(line => line.Value != "None") == 4;
        if (detail.Objects.OfType<SubreportObject>().Any())
        {
            var subFrames = detailsEl.Descendants(ns + "Subreport")
                .Select(s => s.Parent?.Parent)
                .OfType<XElement>()
                .Where(r => r.Name == ns + "Rectangle" && r.Element(ns + "Style")?.Element(ns + "BorderStyle") != null)
                .Distinct()
                .ToArray();
            if (subFrames.Any(HasFourLines))
            {
                borderedDetailSubreport = true;
                if (subFrames is [var only] &&
                    only.Ancestors(ns + "Rectangle").Any(r => r.Element(ns + "KeepTogether")?.Value == "true") &&
                    detail.Objects.OfType<SubreportObject>().ToArray() is [{ Bounds.Top: 0, Links.Count: > 0, Report: { } child }])
                {
                    var footers = child.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray();
                    if (footers.Length > 0 && (footers[0].NewPageBefore || footers[0].NewPageBeforeFormula != null) &&
                        footers.All(s => !s.Suppress && s.SuppressFormula == null && !s.SuppressBlank))
                        splitFooterHeight = footers.Sum(s => s.HeightTwips / 20f) + 2f;
                }
                string tagExpr = $"\"{prefix}S|\" & CStr(RowNumber(Nothing)) & \"|\"";
                foreach (var frame in subFrames)
                {
                    if (frame.Element(ns + "ToolTip") == null) frame.SetElementValue(ns + "ToolTip", "=" + tagExpr);
                    else PrintItemMarks.Append(frame, tagExpr);
                }
                modified = true;
            }
        }

        if (modified) mainRdl = doc.ToString(SaveOptions.DisableFormatting);
    }

    internal void ReadMarks(Pages pages)
    {
        growItems.Clear();
        detailFrames.Clear();
        if (!Active) return;
        foreach (Page page in pages)
        {
            foreach (PageItem item in page)
            {
                if (item.Tooltip is not { } tip) continue;
                int at = tip.IndexOf(prefix, StringComparison.Ordinal);
                if (at < 0) continue;
                var rest = tip.AsSpan(at + prefix.Length);
                if (rest.Length >= 3 && rest[1] == '|')
                {
                    char kind = rest[0];
                    var numSpan = rest[2..];
                    int end = numSpan.IndexOf('|');
                    if (end > 0 && int.TryParse(numSpan[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int row))
                    {
                        if (kind == 'G') growItems[item] = row;
                        else if (kind == 'S') detailFrames[item] = row;
                    }
                }
                item.Tooltip = at == 0 ? null! : tip[..at];
            }
        }
    }

    internal void Apply(Pages pages, PrintSubreportEdges edges)
    {
        if (!Active || pages.Count < 2) return;

        // Compute every page's shift against the unshifted layout so shifting page N cannot distort page N+1.
        var shifts = new float[pages.Count];
        var bodies = new PageItem[pages.Count][];
        for (int p = 0; p < pages.Count; p++) bodies[p] = BodyItems(pages[p]);
        List<PageRectangle>? continued = null;

        PageRectangle? AtTop(PageItem[] body) =>
            body.OfType<PageRectangle>().Where(detailFrames.ContainsKey).Take(2).ToArray() is [var frame] &&
            Math.Abs(frame.Y - bodyTop) < 0.05f && body.Max(Bottom) + 2f <= bodyBottom + 0.05f ? frame : null;

        for (int p = 1; p < pages.Count; p++)
        {
            var prevBody = bodies[p - 1];
            var currBody = bodies[p];
            if (prevBody.Length == 0 || currBody.Length == 0) continue;

            float firstY = currBody.Min(Top);
            if (MathF.Abs(firstY - bodyTop) > 2.0f) continue;

            float prevBottom = prevBody.Max(Bottom);

            // A kept linked child that splits before its own footer leaves 2 pt of
            // border room on both sheets. Identify a two-piece frame by its printed
            // row and actual footer height. Leave natural multi-page splits alone.
            if (splitFooterHeight > 0 && p + 1 < pages.Count &&
                AtTop(currBody) is { } opening && AtTop(bodies[p + 1]) is { } closing &&
                detailFrames[opening] == detailFrames[closing] && Math.Abs(closing.H - splitFooterHeight) < 0.05f &&
                edges.IsSplitPair(pages[p + 1], opening, closing))
            {
                shifts[p] = shifts[p + 1] = 2f;
                (continued ??= []).Add(closing);
                p++;
                continue;
            }

            if (borderedDetailSubreport)
            {
                var openingFrame = currBody.OfType<PageRectangle>()
                    .Where(f => detailFrames.ContainsKey(f) && Top(f) >= firstY - 0.5f && Top(f) <= firstY + detailDesignHeight &&
                        edges.IsWholeBlackFrame(pages[p], f))
                    .OrderBy(Top)
                    .FirstOrDefault();
                if (openingFrame != null)
                {
                    // Require both: Details design height fit on the previous page AND the grown frame height overflowed it.
                    if (prevBottom + detailDesignHeight <= bodyBottom + 0.5f &&
                        prevBottom + openingFrame.H > bodyBottom - 0.5f)
                    {
                        float maxBottom = currBody.Max(Bottom);
                        if (maxBottom + 2.0f <= bodyBottom + 0.05f)
                        {
                            shifts[p] = 2.0f;
                            continue;
                        }
                    }
                }
            }

            if (growingLift > 0)
            {
                var openingGrow = currBody
                    .Where(i => growItems.ContainsKey(i) && Top(i) >= firstY - 0.5f && Top(i) <= firstY + growingLift + 0.5f)
                    .ToArray();
                if (openingGrow.Length == 0) continue;
                int openingRow = growItems[openingGrow[0]];
                var rowItems = currBody.Where(i => growItems.TryGetValue(i, out int r) && r == openingRow).ToArray();
                float rowTop = rowItems.Min(Top);
                // Works for both TableCell (top offset stored as PaddingTop, rowTop == bodyTop)
                // and Rectangle-wrapped rows (top offset above textbox, rowTop == bodyTop + growingLift).
                float openingHeight = rowItems.Max(Bottom) - bodyTop;
                if (openingHeight <= detailDesignHeight + 0.5f) continue;
                if (prevBottom + openingHeight > bodyBottom - 0.5f && rowTop >= bodyTop - 0.5f)
                    shifts[p] = -growingLift;
            }
        }

        for (int p = 1; p < pages.Count; p++)
        {
            if (shifts[p] == 0) continue;
            foreach (var item in bodies[p]) Shift(item, shifts[p]);
        }
        // The continuation already draws its top stroke inside the page. Keep
        // that edge in place while its content and bottom stroke move down.
        if (continued == null) return;
        foreach (var frame in continued)
        {
            frame.Y -= 2f;
            frame.H += 2f;
        }
    }

    private PageItem[] BodyItems(Page page) =>
        page.Cast<PageItem>()
            .Where(i => Top(i) >= bodyTop - 0.5f && Bottom(i) <= bodyBottom + 0.5f)
            .ToArray();

    private static float Top(PageItem item) =>
        item is PageLine line ? MathF.Min(line.Y, line.Y2) : item.Y;

    private static float Bottom(PageItem item) =>
        item is PageLine line ? MathF.Max(line.Y, line.Y2) : item.Y + item.H;

    private static void Shift(PageItem item, float dy)
    {
        item.Y += dy;
        switch (item)
        {
            case PageLine line: line.Y2 += dy; break;
            case PagePolygon polygon: polygon.Points = polygon.Points.Select(p => new System.Drawing.PointF(p.X, p.Y + dy)).ToArray(); break;
            case PageCurve curve: curve.Points = curve.Points.Select(p => new System.Drawing.PointF(p.X, p.Y + dy)).ToArray(); break;
        }
    }

    private static float Points(XElement? element, float fallback)
    {
        string? raw = element?.Value?.Trim();
        if (string.IsNullOrEmpty(raw)) return fallback;
        if (raw.EndsWith("pt", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(raw[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pt))
            return pt;
        if (raw.EndsWith("in", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(raw[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float inches))
            return inches * 72f;
        if (raw.EndsWith("cm", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(raw[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float cm))
            return cm * 72f / 2.54f;
        if (raw.EndsWith("mm", StringComparison.OrdinalIgnoreCase) &&
            float.TryParse(raw[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float mm))
            return mm * 72f / 25.4f;
        return fallback;
    }
}
