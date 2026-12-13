using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// A line in the report header, or in the header of the report's only group, can end in the
// report footer or the page footer, and a box in the report header can end in the report
// footer. The converter draws it at its local height. SP40 draws it from its place down to
// its stored offset in that footer. In a report printed on one page, the report header's line
// and box end 9pt into the report footer (R-019 SapReportSpan), and its lines end 9pt into
// the report footer and into the page footer (the review of PR #141 at f71025b, SapFooters
// and S-Footers). A group header's line is drawn once, from the first group's header: to the
// report footer (SapFooters) or the page footer (print-regression S4-head-x20). The headers
// of the later groups print none of it. SP40 was not measured for a box to the page footer
// or from a group header, so those keep their local size.
//
// The converter writes no row for a report footer that holds nothing, so the footer starts
// below the last printed footer of the group. The page footer starts at the foot of the body.
// A destination is a footer that always prints: one section of its kind, with no suppression,
// Suppress Blank, underlay or page break, and a page footer that no page condition hides.
// A report footer that holds objects, or one whose group footer carries a group drawing's
// mark, keeps the drawings at their local size; so does any print of more than one page.
// The measured reports have one group and rows. Keep the local size when a selection
// could remove the last group, when there are no rows or when the grouping differs.
internal sealed partial class GroupDrawingPrint
{
    private readonly string footerPrefix = Guid.NewGuid().ToString("N");
    private readonly List<FooterSpan> footerSpans = [];
    // The height of the report footer, in points. The footer must fit on the page for its
    // drawings to end in it.
    private float reportFooterHeight;

    private sealed record FooterSpan(bool PageFooter, int Offset);

    internal static GroupDrawingPrint? Mark(ReportDefinition report, ref string rdl, bool hasRows,
        Dictionary<string, string>? subreportRdls = null,
        IReadOnlyDictionary<string, List<PrintConditionalFormats.ConditionalCell>>? formatCells = null, string? hideFooter = null)
    {
        var plan = MarkGroups(report, ref rdl, subreportRdls, formatCells, hideFooter);
        if (!hasRows || report.Groups.Count != 1 || !string.IsNullOrWhiteSpace(report.RecordSelectionFormula)
            || !string.IsNullOrWhiteSpace(report.GroupSelectionFormula)
            || FooterCandidates(report, hideFooter) is not { Count: > 0 } candidates) return plan;
        var formatted = formatCells?.GetValueOrDefault("Report")?.Select(c => c.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        var footers = plan ?? new GroupDrawingPrint();
        if (!footers.MarkFooterSpans(doc, report, candidates, formatted)) return plan;
        rdl = doc.ToString(SaveOptions.DisableFormatting);
        return footers;
    }

    // The drawings of the report header and of the only group's header that end in a footer
    // that always prints, with their own section and that footer.
    private static List<(ShapeObject Shape, Section Start, Section Footer)> FooterCandidates(ReportDefinition report, string? hideFooter)
    {
        var found = new List<(ShapeObject, Section, Section)>();
        if (report.DetailColumns != null) return found;
        // Crystal stores a page footer as printed at the bottom of the page, a report header as
        // starting a page and a report footer as ending one. None of these moves anything.
        var reportFooter = Single(SectionType.ReportFooter) is { Objects.Count: 0, NewPageBefore: false, NewPageBeforeFormula: null,
            PrintAtBottomOfPage: false } emptyFooter && Prints(emptyFooter) ? emptyFooter : null;
        var pageFooter = hideFooter == null && Single(SectionType.PageFooter) is { } footer && Prints(footer) ? footer : null;
        if (reportFooter == null && pageFooter == null) return found;

        var starts = new List<Section>();
        if (Single(SectionType.ReportHeader) is { NewPageAfter: false, NewPageAfterFormula: null } reportHeader && Prints(reportHeader))
            starts.Add(reportHeader);
        if (report.Groups is [{ RepeatGroupHeader: false }]
            && report.Sections.Where(s => s.Type == SectionType.GroupHeader).ToArray() is [{ GroupLevel: 0, RepeatGroupHeader: false,
                NewPageBefore: false, NewPageBeforeFormula: null, NewPageAfter: false, NewPageAfterFormula: null } groupHeader]
            && Prints(groupHeader))
            starts.Add(groupHeader);

        foreach (var start in starts)
        {
            foreach (var shape in start.Objects.OfType<ShapeObject>())
            {
                if (shape.EndSection is not { } end || (end != reportFooter && end != pageFooter)
                    || shape.EndBottomTwips < 0 || shape.EndBottomTwips > end.HeightTwips || shape.Bounds.Height <= 0
                    || !(shape is LineObject && shape.Bounds.Width == 0
                        || shape is BoxObject && shape.Bounds.Width > 0 && start.Type == SectionType.ReportHeader && end == reportFooter)
                    || shape.ExtendToBottomOfSection || shape.SuppressOverride == true || shape.SuppressFormula != null
                    || shape.Format is { DropShadow: true } or { Conditions.Count: > 0 }
                    || NativeShapeModel.IsDiagonalInSap(shape) || NativeShapeModel.EndsAtItsTopInSap(shape)
                    || NativeShapeModel.HasNoStrokeInSap(shape))
                    continue;
                found.Add((shape, start, end));
            }
        }
        return found;

        Section? Single(SectionType type) => report.Sections.Where(s => s.Type == type).ToArray() is [var only] ? only : null;

        static bool Prints(Section section) => section.HeightTwips > 0 && !section.Suppress && section.SuppressFormula == null
            && !section.SuppressBlank && !section.Underlay;
    }

    // Tags each drawing and the band that the report footer starts below. False, with nothing
    // tagged, when no drawing has both its item and its footer in the converted report.
    private bool MarkFooterSpans(XDocument doc, ReportDefinition report, List<(ShapeObject Shape, Section Start, Section Footer)> candidates,
        HashSet<string> formatted)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var body = doc.Root.Element(ns + "Body")?.Element(ns + "ReportItems");
        var table = Only(body?.Elements(ns + "Table"));
        // Footer rows kept at the bottom of each page are a page footer printed in the table.
        if (table?.Element(ns + "Custom")?.Elements().Any(e => e.Name.LocalName == "FooterRowsAtBottomOfPage") == true)
            return false;
        var tableGroup = Only(table?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup"));

        // The page footer prints on the page as RDL's own page footer, at its section's height.
        bool pageFooterPrinted = doc.Root.Element(ns + "PageFooter") is { } pageFooter
            && candidates.Select(c => c.Footer).FirstOrDefault(s => s.Type == SectionType.PageFooter) is { } section
            && Twips(pageFooter, "Height") == section.HeightTwips
            && !string.Equals((string?)pageFooter.Element(ns + "PrintOnFirstPage"), "false", StringComparison.OrdinalIgnoreCase)
            && !string.Equals((string?)pageFooter.Element(ns + "PrintOnLastPage"), "false", StringComparison.OrdinalIgnoreCase);

        // The report footer starts below the group footer of the last group printed. The rows of
        // the table's own footer print only when their condition says so (the rows the converter
        // writes for a report without records); one that always prints would come between.
        XElement? groupEnd = null;
        string? groupEndHeight = null;
        if (report.Groups.Count == 1 && candidates.Any(c => c.Footer.Type == SectionType.ReportFooter)
            && table?.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow")
                .All(r => r.Element(ns + "Visibility")?.Element(ns + "Hidden") != null) != false
            && report.Sections.Where(s => s.Type == SectionType.GroupFooter).ToArray() is [{ GroupLevel: 0 } groupFooter]
            && !groupFooter.Suppress && groupFooter.SuppressFormula == null && !groupFooter.SuppressBlank && !groupFooter.Underlay
            && tableGroup?.Element(ns + "Footer") is { } footerBand
            && Only(footerBand.Element(ns + "TableRows")?.Elements(ns + "TableRow")) is { } row
            && !Unsized(row) && Twips(row, "Height") is { } rowTwips && rowTwips == groupFooter.HeightTwips
            && row.Element(ns + "Visibility") == null)
        {
            groupEnd = PositionedBand(footerBand, ns) ?? RowMark(row, ns, formatted);
            if (groupEnd?.Element(ns + "ToolTip") != null || formatted.Contains((string?)groupEnd?.Attribute("Name") ?? ""))
                groupEnd = null;
            groupEndHeight = (rowTwips / 20).ToString(CultureInfo.InvariantCulture);
        }

        var groupBand = PositionedBand(tableGroup?.Element(ns + "Header"), ns);
        var tagged = new List<(XElement Source, FooterSpan Span)>();
        foreach (var (shape, start, footer) in candidates)
        {
            bool toPageFooter = footer.Type == SectionType.PageFooter;
            if (toPageFooter ? !pageFooterPrinted : groupEnd == null) continue;
            // The report header prints in the body above the table, the group header as one band.
            var items = start.Type == SectionType.ReportHeader ? body : groupBand?.Element(ns + "ReportItems");
            var placement = Placement(shape, 0);
            var source = Only(items?.Elements().Where(e => e.Name.LocalName is "Line" or "Rectangle" && e.Element(ns + "ReportItems") == null
                && (e.Name.LocalName, Twips(e, "Left"), Twips(e, "Top"), Twips(e, "Width"), Twips(e, "Height")) == placement));
            if (source == null || source.Element(ns + "ToolTip") != null || source.Element(ns + "ZIndex") != null
                || source.Element(ns + "Visibility") != null || formatted.Contains((string?)source.Attribute("Name") ?? ""))
                continue;
            tagged.Add((source, new(toPageFooter, shape.EndBottomTwips)));
        }
        if (tagged.Count == 0) return false;

        foreach (var (source, span) in tagged)
        {
            source.Add(new XElement(ns + "ToolTip", footerPrefix + "S|" + footerSpans.Count.ToString(CultureInfo.InvariantCulture)));
            // As for the group drawings: a temporary layer makes the page sort its items, so
            // the extended drawing can move behind text.
            source.Add(new XElement(ns + "ZIndex", 1));
            footerSpans.Add(span);
        }
        if (tagged.Any(t => !t.Span.PageFooter))
        {
            groupEnd!.Add(new XElement(ns + "ToolTip", footerPrefix + "E|" + groupEndHeight));
            reportFooterHeight = report.Sections.Single(s => s.Type == SectionType.ReportFooter).HeightTwips / 20f;
        }
        return true;
    }

    // Draws each tagged drawing down into its footer where the report printed on one page:
    // the first one printed, and none of its copies in the headers of later groups.
    private void ExtendToFooters(Pages pages)
    {
        if (footerSpans.Count == 0) return;
        var starts = new List<(int Span, Page Page, PageItem Item)>();
        var sorted = new HashSet<Page>();
        float? reportFooterTop = null;
        for (int n = 0; n < pages.Count; n++)
        {
            foreach (PageItem item in pages[n])
            {
                if (item.Tooltip?.StartsWith(footerPrefix, StringComparison.Ordinal) != true) continue;
                var tip = item.Tooltip.AsSpan(footerPrefix.Length);
                item.Tooltip = string.Empty;
                if (tip.StartsWith("S|") && int.TryParse(tip[2..], NumberStyles.None, CultureInfo.InvariantCulture, out int span)
                    && (uint)span < (uint)footerSpans.Count)
                {
                    // Every drawing leaves its temporary layer, sorted below.
                    item.ZIndex = 0;
                    sorted.Add(pages[n]);
                    starts.Add((span, pages[n], item));
                }
                else if (tip.StartsWith("E|") && float.TryParse(tip[2..], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float height)
                    && item is PageRectangle or PageText && float.IsFinite(item.Y + height))
                {
                    reportFooterTop = Math.Max(reportFooterTop ?? float.NegativeInfinity, item.Y + height);
                }
            }
        }

        var extended = new HashSet<PageItem>();
        if (pages.Count == 1)
        {
            // An empty report footer that does not fit below the last group starts the next page.
            if (reportFooterTop + reportFooterHeight > pages.BottomOfPage + .01f) reportFooterTop = null;
            foreach (var drawings in starts.GroupBy(s => s.Span))
            {
                var span = footerSpans[drawings.Key];
                var ordered = drawings.OrderBy(d => d.Item.Y).ToArray();
                var first = ordered[0].Item;
                float bottom = (span.PageFooter ? pages.BottomOfPage : reportFooterTop ?? float.NaN) + span.Offset / 20f;
                if (!float.IsFinite(bottom) || bottom <= first.Y) continue;
                if (first is PageLine line && line.X == line.X2 && line.Y <= line.Y2) line.Y2 = bottom;
                else if (first is PageRectangle) first.H = bottom - first.Y;
                else continue;
                extended.Add(first);
                foreach (var (_, page, copy) in ordered.Skip(1)) PrintedCellFormat.RemoveObject(page, copy);
            }
        }

        foreach (var page in sorted)
        {
            PaintOverFills(page, extended);
            page.SortPageItems();
        }
    }

    // SP40 paints a line over the fills it crosses, a box under the fills that follow it, and
    // every word over both: in SapFooters and SapReportSpan the report header's lines run over
    // the page header's band, the band covers the report header's box, and the text prints over
    // all of them. The report header prints before the page header, so a line moves after the
    // last fill it crosses, and the text it crosses that would then be under it moves after it,
    // keeping its order.
    private static void PaintOverFills(Page page, HashSet<PageItem> drawings)
    {
        var order = page.Cast<PageItem>().OrderBy(p => p.ZIndex).ThenBy(p => p.ItemNumber).ToList();
        bool moved = false;
        foreach (var drawing in order.Where(drawings.Contains).ToArray())
        {
            float right = drawing is PageLine line ? line.X2 : drawing.X + drawing.W;
            float bottom = drawing is PageLine upright ? upright.Y2 : drawing.Y + drawing.H;
            bool Crosses(PageItem p) => p != drawing && p.ZIndex == drawing.ZIndex
                && p.X <= right && p.X + p.W >= drawing.X && p.Y <= bottom && p.Y + p.H >= drawing.Y;
            int at = order.IndexOf(drawing);
            int fill = drawing is PageLine ? order.FindLastIndex(p => p is PageRectangle { SI: { } style } && !drawings.Contains(p)
                && !style.BackgroundColor.IsEmpty && style.BackgroundColor.A > 0 && Crosses(p)) : -1;
            if (fill > at)
            {
                order.RemoveAt(at);
                order.Insert(fill, drawing);
                at = fill;
                moved = true;
            }
            var under = order.Take(at).Where(p => p is PageText && Crosses(p)).ToList();
            if (under.Count == 0) continue;
            order.RemoveAll(under.Contains);
            order.InsertRange(order.IndexOf(drawing) + 1, under);
            moved = true;
        }
        if (!moved) return;
        for (int i = 0; i < order.Count; i++) order[i].ItemNumber = i;
    }
}
