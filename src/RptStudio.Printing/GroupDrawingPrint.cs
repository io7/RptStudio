using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The converter draws a cross-group shape at its local height. Once the table is paginated
// its actual footer and source have absolute positions. Tag existing items only: adding a
// box to the Crystal model can change a section's layout and whether a blank band prints.
//
// A group that runs over a page break prints one piece of each drawing per page, as SAP
// Crystal Reports SP40 does: from the shape to the bottom of the body (the top of the page
// footer) on the page where the group starts, over the whole body of every page between,
// and from the top of the body to the footer offset on the page where the group ends. A
// group header repeated on a page starts that page's piece at the repeated shape. Inside an
// embedded subreport, the placement's extent on each page takes the place of the body.
// Every piece of a box is closed, whatever its Close Border on Page Break setting.
internal sealed class GroupDrawingPrint
{
    private readonly string prefix = Guid.NewGuid().ToString("N");
    private readonly List<ScopePlan> scopes = [];
    // The body top of a main report page without a tagged page header band. Null when the
    // body top is not known, which keeps a main report drawing on its own page.
    private float? fixedBodyTop;

    private sealed class ScopePlan(int footerHeightTwips, bool embedded, int frame)
    {
        internal int FooterHeightTwips { get; } = footerHeightTwips;
        internal bool Embedded { get; } = embedded;
        // The scope whose wrapper tag frames this scope: the first scope of the placement.
        internal int Frame { get; } = frame;
        internal List<int> FooterOffsets { get; } = [];
    }

    private sealed record Level(int Index, Section Footer, ShapeObject[] Candidates);

    internal static GroupDrawingPrint? Mark(ReportDefinition report, ref string rdl, Dictionary<string, string>? subreportRdls = null)
    {
        var mainLevels = FindCandidates(report, clipWidth: 0);
        var embeddedCandidates = new List<(SubreportObject Sub, string Stem, int Groups, List<Level> Levels)>();
        if (report.DetailColumns is null && subreportRdls is { Count: > 0 })
        {
            foreach (var section in report.Sections.Where(s => s.Type == SectionType.Details && !s.Underlay))
            {
                foreach (var sub in section.Objects.OfType<SubreportObject>())
                {
                    if (sub.Report is not { } child || sub.OnDemand || (sub.SuppressOverride == true && sub.SuppressFormula is null))
                        continue;
                    string stem = RdlConverter.SubreportRdlName("Report_", sub.SubreportName);
                    if (!subreportRdls.ContainsKey(stem)) continue;
                    if (FindCandidates(child, sub.Bounds.Width) is { Count: > 0 } levels)
                        embeddedCandidates.Add((sub, stem, child.Groups.Count, levels));
                }
            }
        }
        if (mainLevels.Count == 0 && embeddedCandidates.Count == 0) return null;

        var mainDoc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace mainNs = mainDoc.Root!.Name.Namespace;
        var plan = new GroupDrawingPrint();
        bool mainChanged = false;

        if (mainLevels.Count > 0
            && plan.MarkScopes(mainDoc, report.Groups.Count, mainLevels, embedded: false, clipWidth: 0, rowParam: null) is { Count: > 0 })
        {
            mainChanged = true;
            plan.MarkBody(mainDoc);
        }

        string rowParam = "RptStudioRow_" + plan.prefix;
        foreach (var (sub, stem, groups, childLevels) in embeddedCandidates)
        {
            var subElement = Only(mainDoc.Descendants(mainNs + "Details")
                .Descendants(mainNs + "Subreport")
                .Where(e => e.Element(mainNs + "ReportName")?.Value == stem));
            if (subElement is null || subElement.Ancestors(mainNs + "Table").Count() != 1) continue;
            var wrapper = subElement.Parent?.Name == mainNs + "ReportItems" ? subElement.Parent.Parent : null;
            if (wrapper is null || wrapper.Name != mainNs + "Rectangle" || wrapper.Element(mainNs + "ToolTip") != null)
                continue;

            var childDoc = XDocument.Parse(subreportRdls![stem], LoadOptions.PreserveWhitespace);
            if (plan.MarkScopes(childDoc, groups, childLevels, embedded: true, clipWidth: sub.Bounds.Width, rowParam) is not [var frame, ..])
                continue;

            subreportRdls[stem] = childDoc.ToString(SaveOptions.DisableFormatting);
            wrapper.Add(new XElement(mainNs + "ToolTip",
                $"=\"{plan.prefix}W|{frame.ToString(CultureInfo.InvariantCulture)}|\" & RowNumber(Nothing)"));
            var parameters = subElement.Element(mainNs + "Parameters");
            if (parameters is null)
            {
                parameters = new XElement(mainNs + "Parameters");
                subElement.Element(mainNs + "ReportName")!.AddAfterSelf(parameters);
            }
            parameters.Add(new XElement(mainNs + "Parameter",
                new XAttribute("Name", rowParam),
                new XElement(mainNs + "Value", "=RowNumber(Nothing)")));
            mainChanged = true;
        }

        if (!mainChanged) return null;
        rdl = mainDoc.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    // Each group level whose header and footer are single sections can carry drawings. A
    // drawing spans from its group header to the footer of the same group.
    private static List<Level> FindCandidates(ReportDefinition report, int clipWidth)
    {
        if (report.Groups.Count == 0 || report.DetailColumns is not null) return [];
        for (int i = 0; i < report.Groups.Count; i++)
        {
            if (report.Groups[i] is not { Condition: GroupCondition.EachValue, TopN: null,
                    SortOrder: GroupSortOrder.Ascending or GroupSortOrder.Descending } group
                || group.Level != i || !string.IsNullOrWhiteSpace(group.SortOrderFormula))
                return [];
        }

        var bands = report.Sections.Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details).ToList();
        if (bands.Any(s => s.Underlay || s.PrintAtBottomOfPage || s.SuppressBlank ||
                (s.NewPageBefore && s.Type != SectionType.GroupHeader) || s.NewPageAfter || s.NewPageAfterRecords > 0 ||
                s.NewPageBeforeFormula != null || s.NewPageAfterFormula != null || s.NewPageAfterRecordsFormula != null))
            return [];

        var levels = new List<Level>();
        for (int level = 0; level < report.Groups.Count; level++)
        {
            if (bands.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == level).ToArray() is not [var header]
                || bands.Where(s => s.Type == SectionType.GroupFooter && s.GroupLevel == level).ToArray() is not [var footer]
                || header.Suppress || footer.Suppress || header.SuppressFormula != null || footer.SuppressFormula != null)
                continue;

            var shapes = header.Objects.OfType<ShapeObject>()
                .Where(s => clipWidth <= 0 || s.Bounds.Left < clipWidth)
                .ToLookup(s => Placement(s, clipWidth));
            var candidates = shapes.Where(g => g.Count() == 1).Select(g => g.First()).Where(s =>
                s.EndSection == footer && s.EndBottomTwips >= 0 &&
                s.EndBottomTwips <= footer.HeightTwips && s.Bounds.Height > 0 &&
                (s is LineObject && s.Bounds.Width == 0 || s is BoxObject && ClippedWidth(s, clipWidth) > 0)).ToArray();
            if (candidates.Length > 0) levels.Add(new(level, footer, candidates));
        }
        return levels;
    }

    private List<int> MarkScopes(XDocument doc, int groupCount, List<Level> levels, bool embedded, int clipWidth, string? rowParam)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var marked = new List<int>();
        var tableGroups = doc.Descendants(ns + "TableGroup").ToList();
        if (tableGroups.Count != groupCount || tableGroups.Select(g => g.Parent).Distinct().Count() != 1)
            return marked;

        if (rowParam is not null
            && doc.Root.Element(ns + "ReportParameters")?.Elements(ns + "ReportParameter")
                .Any(p => (string?)p.Attribute("Name") == rowParam) == true)
            return marked;

        // A nested group's value repeats under other outer values, so its key includes them.
        var keys = new List<string>();
        foreach (var tableGroup in tableGroups)
        {
            var expressions = tableGroup.Element(ns + "Grouping")?.Element(ns + "GroupExpressions");
            string? key = Only(expressions?.Elements(ns + "GroupExpression"))?.Value;
            if (key is null || !key.StartsWith("=Fields!", StringComparison.Ordinal) || !key.EndsWith(".Value", StringComparison.Ordinal)
                || key.Length <= 14 || !key[8..^6].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                break;
            keys.Add(key[1..]);
        }

        foreach (var level in levels)
        {
            if (level.Index >= keys.Count) continue;
            string key = string.Join(" & \"|\" & ", keys.Take(level.Index + 1));
            var tableGroup = tableGroups[level.Index];
            var startBand = PositionedBand(tableGroup.Element(ns + "Header"), ns);
            var endBand = FooterBand(tableGroup.Element(ns + "Footer"), ns, level.Footer.HeightTwips);
            if (startBand == null || endBand == null || endBand.Element(ns + "ToolTip") != null ||
                endBand.Element(ns + "ZIndex") != null ||
                (endBand.Name == ns + "Rectangle" && endBand.Element(ns + "Style") != null) ||
                endBand.DescendantsAndSelf().Any(n => n.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix" ||
                    n.Name.LocalName == "CanGrow" && n.Value.Equals("true", StringComparison.OrdinalIgnoreCase)))
                continue;

            var sources = startBand.Element(ns + "ReportItems")!.Elements()
                .Where(e => e.Name.LocalName is "Line" or "Rectangle" && e.Element(ns + "ReportItems") == null)
                .ToLookup(e => (e.Name.LocalName, Twips(e, "Left"), Twips(e, "Top"), Twips(e, "Width"), Twips(e, "Height")));

            int scopeId = scopes.Count;
            var scope = new ScopePlan(level.Footer.HeightTwips, embedded, marked.Count > 0 ? marked[0] : scopeId);
            var matched = new List<(XElement Source, int Offset)>();
            foreach (var shape in level.Candidates)
            {
                var source = Only(sources[Placement(shape, clipWidth)]);
                if (source == null || source.Element(ns + "ToolTip") != null || source.Element(ns + "ZIndex") != null)
                    continue;
                // Extend to Bottom of Section ends the drawing at the bottom of its footer.
                matched.Add((source, shape.ExtendToBottomOfSection ? level.Footer.HeightTwips : shape.EndBottomTwips));
            }
            if (matched.Count == 0) continue;

            foreach (var (source, offset) in matched)
            {
                Tag(source, "S" + scope.FooterOffsets.Count.ToString(CultureInfo.InvariantCulture), scopeId, rowParam, key);
                // As for the footer band below: a temporary layer makes every page with a
                // drawing sort its items, so an extended drawing can move behind text.
                source.Add(new XElement(ns + "ZIndex", 1));
                scope.FooterOffsets.Add(offset);
            }

            Tag(endBand, "F", scopeId, rowParam, key);
            // This styleless container paints nothing. Its temporary layer enables the page
            // engine to reorder a successfully extended shape behind overlapping header text.
            endBand.Add(new XElement(ns + "ZIndex", 1));
            scopes.Add(scope);
            marked.Add(scopeId);
        }

        if (marked.Count > 0 && rowParam is not null)
        {
            var reportParams = doc.Root.Element(ns + "ReportParameters");
            if (reportParams is null)
            {
                reportParams = new XElement(ns + "ReportParameters");
                var anchor = doc.Root.Element(ns + "DataSets") ?? doc.Root.Element(ns + "DataSources");
                if (anchor is not null) anchor.AddAfterSelf(reportParams);
                else doc.Root.AddFirst(reportParams);
            }
            reportParams.Add(new XElement(ns + "ReportParameter",
                new XAttribute("Name", rowParam),
                new XElement(ns + "DataType", "Integer"),
                new XElement(ns + "Nullable", "true")));
        }
        return marked;
    }

    // The main report's body starts below the page header band that its table repeats on
    // every page, or at the top of the page when the table has no header. Rows kept at the
    // bottom of each page move the body bottom, so such a report keeps drawings on one page.
    private void MarkBody(XDocument doc)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        if (doc.Descendants(ns + "TableGroup").FirstOrDefault()?.Parent?.Parent is not { } table || table.Name != ns + "Table"
            || table.Element(ns + "Custom")?.Elements().Any(e => e.Name.LocalName == "FooterRowsAtBottomOfPage") == true)
            return;
        var header = table.Element(ns + "Header");
        if (header is null)
        {
            var pageHeader = doc.Root.Element(ns + "PageHeader");
            if (Twips(doc.Root, "TopMargin") is { } top && (pageHeader is null ? 0 : Twips(pageHeader, "Height")) is { } height)
                fixedBodyTop = (float)((top + height) / 20);
            return;
        }
        if (string.Equals(header.Element(ns + "RepeatOnNewPage")?.Value, "true", StringComparison.OrdinalIgnoreCase)
            && PositionedBand(header, ns) is { } band && band.Element(ns + "ToolTip") == null)
            band.Add(new XElement(ns + "ToolTip", prefix + "P|"));
    }

    private static int ClippedWidth(ShapeObject s, int clipWidth) =>
        clipWidth > 0 && s.Bounds.Left + s.Bounds.Width > clipWidth
            ? Math.Max(0, clipWidth - s.Bounds.Left)
            : s.Bounds.Width;

    private static (string, decimal?, decimal?, decimal?, decimal?) Placement(ShapeObject s, int clipWidth)
    {
        int width = ClippedWidth(s, clipWidth);
        return (s is LineObject ? "Line" : "Rectangle", s.Bounds.Left, s.Bounds.Top,
            s is LineObject && s.Bounds.Height > width ? 0 : width, s.Bounds.Height);
    }

    // A single positioned table row maps its sole inner rectangle to the section origin.
    // Grid cells, split bands and different converter layouts retain their native fallback.
    private static XElement? PositionedBand(XElement? band, XNamespace ns)
    {
        var row = Only(band?.Element(ns + "TableRows")?.Elements(ns + "TableRow"));
        var cell = Only(row?.Element(ns + "TableCells")?.Elements(ns + "TableCell"));
        var item = Only(cell?.Element(ns + "ReportItems")?.Elements());
        return item?.Name == ns + "Rectangle" && item.Element(ns + "ReportItems") != null &&
            (item.Element(ns + "Top") == null || Twips(item, "Top") == 0) ? item : null;
    }

    // A narrow single-column subreport emits a one-cell group footer directly as a Textbox
    // spanning the full TableRow height rather than wrapping it in a band Rectangle. A
    // footer laid out as a grid, such as an empty one, puts a Textbox in every cell; the
    // first of them spans the row as well.
    private static XElement? FooterBand(XElement? band, XNamespace ns, int footerHeightTwips)
    {
        if (PositionedBand(band, ns) is { } rectangle) return rectangle;
        var row = Only(band?.Element(ns + "TableRows")?.Elements(ns + "TableRow"));
        if (row is null || Twips(row, "Height") != footerHeightTwips) return null;
        var items = row.Element(ns + "TableCells")?.Elements(ns + "TableCell")
            .Select(cell => Only(cell.Element(ns + "ReportItems")?.Elements())).ToArray();
        if (items is not [var item, ..] || items.Any(i => i?.Name != ns + "Textbox"
                || i.Element(ns + "Top") != null || i.Element(ns + "Height") != null))
            return null;
        return items.Length == 1 || row.Descendants(ns + "CanGrow")
            .All(n => !n.Value.Equals("true", StringComparison.OrdinalIgnoreCase)) ? item : null;
    }

    private static decimal? Twips(XElement item, string name)
    {
        var value = item.Element(item.Name.Namespace + name)?.Value;
        return value != null && value.EndsWith("pt", StringComparison.Ordinal) &&
            decimal.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var points) ? points * 20 : null;
    }

    private static XElement? Only(IEnumerable<XElement>? items) => items?.Take(2).ToArray() is [var single] ? single : null;

    private void Tag(XElement item, string role, int scopeId, string? rowParam, string key)
    {
        string scopeText = scopeId.ToString(CultureInfo.InvariantCulture);
        string expression = rowParam is null
            ? $"=\"{prefix}{role}|{scopeText}|0|\" & {key}"
            : $"=\"{prefix}{role}|{scopeText}|\" & Parameters!{rowParam}.Value & \"|\" & {key}";
        item.Add(new XElement(item.Name.Namespace + "ToolTip", expression));
    }

    private readonly record struct ScopeRow(int Frame, int ParentRow);
    private readonly record struct GroupKey(int ScopeId, int ParentRow, string Key);
    private sealed record Anchor(Page Page, int PageIndex, PageItem Item, int Shape);

    internal void Extend(Pages pages)
    {
        var wrappers = new Dictionary<ScopeRow, List<(int PageIndex, PageRectangle Item)>>();
        var groups = new Dictionary<GroupKey, List<Anchor>>();
        var bodyTops = new Dictionary<int, float>();
        var sortedPages = new HashSet<Page>();
        for (int n = 0; n < pages.Count; n++)
        {
            var page = pages[n];
            foreach (PageItem item in page)
            {
                string? tip = item.Tooltip;
                if (tip?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                item.Tooltip = string.Empty;
                var rest = tip.AsSpan(prefix.Length);
                int first = rest.IndexOf('|');
                if (first <= 0) continue;
                var role = rest[..first];
                rest = rest[(first + 1)..];
                if (role.SequenceEqual("P"))
                {
                    if (item is PageRectangle band && float.IsFinite(band.Y + band.H)) bodyTops.TryAdd(n, band.Y + band.H);
                    continue;
                }
                if (role[0] is 'S' or 'F')
                {
                    // Every drawing and footer band leaves its temporary layer, sorted below.
                    item.ZIndex = 0;
                    sortedPages.Add(page);
                }

                int second = rest.IndexOf('|');
                if (second <= 0 || !int.TryParse(rest[..second], NumberStyles.None, CultureInfo.InvariantCulture, out int scopeId)
                    || (uint)scopeId >= (uint)scopes.Count)
                    continue;
                rest = rest[(second + 1)..];

                var scope = scopes[scopeId];
                if (role.SequenceEqual("W"))
                {
                    if (scope.Embedded && item is PageRectangle frame
                        && int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int wrapperRow) && wrapperRow > 0)
                    {
                        var rowKey = new ScopeRow(scopeId, wrapperRow);
                        if (!wrappers.TryGetValue(rowKey, out var frames)) wrappers.Add(rowKey, frames = []);
                        frames.Add((n, frame));
                    }
                    continue;
                }

                int shape = -1;
                if (!role.SequenceEqual("F")
                    && (role.Length < 2 || role[0] != 'S'
                        || !int.TryParse(role[1..], NumberStyles.None, CultureInfo.InvariantCulture, out shape)
                        || (uint)shape >= (uint)scope.FooterOffsets.Count))
                {
                    continue;
                }

                int third = rest.IndexOf('|');
                if (third < 0) continue;
                var rowSpan = rest[..third];
                int parentRow = 0;
                if (scope.Embedded)
                {
                    if (!int.TryParse(rowSpan, NumberStyles.None, CultureInfo.InvariantCulture, out parentRow) || parentRow <= 0)
                        continue;
                }
                string key = rest[(third + 1)..].ToString();
                var groupKey = new GroupKey(scopeId, parentRow, key);
                if (!groups.TryGetValue(groupKey, out var anchors)) groups.Add(groupKey, anchors = []);
                anchors.Add(new(page, n, item, shape));
            }
        }

        // RDL sizes are quantized to 1/2540 inch. A native endpoint on the footer edge or
        // placement frame edge belongs on the actual edge even when rounding nudges it.
        const float rdlUnit = 72f / 2540;
        const float frameTolerance = rdlUnit * 1.5f;
        var extended = new Dictionary<Page, HashSet<PageItem>>();
        void Extended(Page page, PageItem item)
        {
            if (!extended.TryGetValue(page, out var drawings)) extended.Add(page, drawings = []);
            drawings.Add(item);
        }

        foreach (var (groupKey, group) in groups)
        {
            var scope = scopes[groupKey.ScopeId];
            List<(int PageIndex, PageRectangle Item)>? frames = null;
            if (scope.Embedded && !wrappers.TryGetValue(new ScopeRow(scope.Frame, groupKey.ParentRow), out frames)) continue;
            if (group.Where(a => a.Shape < 0).Take(2).ToArray() is not [{ Item: PageRectangle or PageText } footer]) continue;

            // The placement frame on a page: the parent row's subreport piece printed there.
            PageRectangle? FrameOn(int pageIndex) =>
                frames?.Where(f => f.PageIndex == pageIndex).Take(2).ToArray() is [var only] ? only.Item : null;
            bool Inside(PageItem item, PageRectangle box, float top, float bottom)
            {
                float right = item is PageLine l ? l.X2 : item.X + item.W;
                return top >= box.Y - frameTolerance && item.X >= box.X - frameTolerance
                    && right <= box.X + box.W + frameTolerance && bottom <= box.Y + box.H + frameTolerance;
            }

            foreach (var matching in group.Where(a => a.Shape >= 0).GroupBy(a => a.Shape))
            {
                var starts = matching.OrderBy(a => a.PageIndex).ToArray();
                var start = starts[0];
                int offsetTwips = scope.FooterOffsets[start.Shape];
                float offset = offsetTwips / 20f;
                if (offsetTwips == scope.FooterHeightTwips && Math.Abs(offset - footer.Item.H) <= rdlUnit)
                    offset = footer.Item.H;
                float bottom = footer.Item.Y + offset;
                if (offset > footer.Item.H || !float.IsFinite(bottom)) continue;

                if (starts.Length == 1 && start.PageIndex == footer.PageIndex)
                {
                    var item = start.Item;
                    if (bottom <= item.Y) continue;
                    if (scope.Embedded && (FrameOn(footer.PageIndex) is not { } box || !Inside(item, box, item.Y, bottom)))
                        continue;
                    if (item is PageLine line && line.X == line.X2) line.Y2 = bottom;
                    else if (item is PageRectangle) item.H = bottom - item.Y;
                    else continue;
                    Extended(start.Page, item);
                    continue;
                }

                if (start.PageIndex >= footer.PageIndex || starts[^1].PageIndex > footer.PageIndex
                    || starts.Select(a => a.PageIndex).Distinct().Count() != starts.Length
                    || start.Item is not (PageRectangle or PageLine) || start.Item is PageLine { } upright && upright.X != upright.X2)
                    continue;
                var pieces = new List<(int PageIndex, PageItem? Item, float Top, float Bottom)>();
                for (int n = start.PageIndex; n <= footer.PageIndex; n++)
                {
                    var anchor = starts.FirstOrDefault(a => a.PageIndex == n);
                    float top, pieceBottom;
                    if (scope.Embedded)
                    {
                        if (FrameOn(n) is not { } box) break;
                        top = anchor?.Item.Y ?? box.Y;
                        pieceBottom = n == footer.PageIndex ? bottom : box.Y + box.H;
                        if (!Inside(start.Item, box, top, pieceBottom)) break;
                    }
                    else
                    {
                        if (anchor is not null) top = anchor.Item.Y;
                        else if (bodyTops.TryGetValue(n, out float bodyTop)) top = bodyTop;
                        else if (fixedBodyTop is { } fixedTop) top = fixedTop;
                        else break;
                        pieceBottom = n == footer.PageIndex ? bottom : pages.BottomOfPage;
                    }
                    if (!float.IsFinite(top) || !float.IsFinite(pieceBottom) || pieceBottom <= top) break;
                    pieces.Add((n, anchor?.Item, top, pieceBottom));
                }
                if (pieces.Count != footer.PageIndex - start.PageIndex + 1) continue;

                foreach (var (n, existing, top, pieceBottom) in pieces)
                {
                    var page = pages[n];
                    var item = existing ?? AddPiece(page, start.Item);
                    if (item is PageLine line)
                    {
                        line.Y = top;
                        line.Y2 = pieceBottom;
                    }
                    else
                    {
                        item.Y = top;
                        item.H = pieceBottom - top;
                    }
                    Extended(page, item);
                }
            }
        }

        foreach (var page in sortedPages.Union(extended.Keys))
        {
            if (extended.TryGetValue(page, out var drawings)) PaintBehindText(page, drawings);
            page.SortPageItems();
        }
    }

    // A copy of the drawing for a page that holds none of its own. Its passing layer makes
    // the page sort its items, so the copy can move behind the text it overlaps.
    private static PageItem AddPiece(Page page, PageItem source)
    {
        var piece = (PageItem)source.Clone();
        int layer = piece.ZIndex;
        piece.ZIndex = layer == int.MaxValue ? int.MinValue : int.MaxValue;
        page.AddObject(piece);
        piece.ZIndex = layer;
        piece.X = source.X;
        if (piece is PageLine line && source is PageLine sourceLine) line.X2 = sourceLine.X2;
        return piece;
    }

    private static void PaintBehindText(Page page, HashSet<PageItem> drawings)
    {
        // Preserve the renderer's existing paint order, except where the new extent
        // overlaps earlier text. Keep page backgrounds beneath the drawings.
        var original = page.Cast<PageItem>().OrderBy(p => p.ZIndex).ThenBy(p => p.ItemNumber).ToList();
        var insertBefore = new Dictionary<PageItem, List<PageItem>>();
        var moved = new HashSet<PageItem>();
        for (int i = 0; i < original.Count; i++)
        {
            var item = original[i];
            if (!drawings.Contains(item)) continue;
            float right = item is PageLine line ? line.X2 : item.X + item.W;
            float bottom = item is PageLine upright ? upright.Y2 : item.Y + item.H;
            var earlier = original.FindIndex(0, i, p => p is PageText && p.ZIndex == item.ZIndex &&
                p.X <= right && p.X + p.W >= item.X && p.Y <= bottom && p.Y + p.H >= item.Y);
            if (earlier < 0) continue;
            var text = original[earlier];
            if (!insertBefore.TryGetValue(text, out var before)) insertBefore.Add(text, before = []);
            before.Add(item);
            moved.Add(item);
        }
        if (moved.Count == 0) return;
        int index = 0;
        foreach (var item in original)
        {
            if (insertBefore.TryGetValue(item, out var before))
                foreach (var shape in before) shape.ItemNumber = index++;
            if (!moved.Contains(item)) item.ItemNumber = index++;
        }
    }
}
