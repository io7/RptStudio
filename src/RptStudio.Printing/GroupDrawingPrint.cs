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
internal sealed class GroupDrawingPrint
{
    private readonly string prefix = Guid.NewGuid().ToString("N");
    private readonly List<ScopePlan> scopes = [];

    private sealed class ScopePlan(int footerHeightTwips, bool embedded)
    {
        internal int FooterHeightTwips { get; } = footerHeightTwips;
        internal bool Embedded { get; } = embedded;
        internal List<int> FooterOffsets { get; } = [];
    }

    internal static GroupDrawingPrint? Mark(ReportDefinition report, ref string rdl, Dictionary<string, string>? subreportRdls = null)
    {
        var mainCandidates = FindCandidates(report, clipWidth: 0);
        var embeddedCandidates = new List<(SubreportObject Sub, string Stem, Section Footer, ShapeObject[] Candidates)>();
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
                    if (FindCandidates(child, sub.Bounds.Width) is var (footer, candidates))
                        embeddedCandidates.Add((sub, stem, footer, candidates));
                }
            }
        }
        if (mainCandidates is null && embeddedCandidates.Count == 0) return null;

        var mainDoc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace mainNs = mainDoc.Root!.Name.Namespace;
        var plan = new GroupDrawingPrint();
        bool mainChanged = false;

        if (mainCandidates is var (mainFooter, mainShapes)
            && plan.MarkScope(mainDoc, mainFooter, mainShapes, embedded: false, clipWidth: 0, rowParam: null) is not null)
        {
            mainChanged = true;
        }

        string rowParam = "RptStudioRow_" + plan.prefix;
        foreach (var (sub, stem, childFooter, childShapes) in embeddedCandidates)
        {
            var subElement = Only(mainDoc.Descendants(mainNs + "Details")
                .Descendants(mainNs + "Subreport")
                .Where(e => e.Element(mainNs + "ReportName")?.Value == stem));
            if (subElement is null || subElement.Ancestors(mainNs + "Table").Count() != 1) continue;
            var wrapper = subElement.Parent?.Name == mainNs + "ReportItems" ? subElement.Parent.Parent : null;
            if (wrapper is null || wrapper.Name != mainNs + "Rectangle" || wrapper.Element(mainNs + "ToolTip") != null)
                continue;

            var childDoc = XDocument.Parse(subreportRdls![stem], LoadOptions.PreserveWhitespace);
            if (plan.MarkScope(childDoc, childFooter, childShapes, embedded: true, clipWidth: sub.Bounds.Width, rowParam) is not int scopeId)
                continue;

            subreportRdls[stem] = childDoc.ToString(SaveOptions.DisableFormatting);
            wrapper.Add(new XElement(mainNs + "ToolTip",
                $"=\"{plan.prefix}W|{scopeId.ToString(CultureInfo.InvariantCulture)}|\" & RowNumber(Nothing)"));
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

    private static (Section Footer, ShapeObject[] Candidates)? FindCandidates(ReportDefinition report, int clipWidth)
    {
        if (report.Groups is not [{ Level: 0, Condition: GroupCondition.EachValue, RepeatGroupHeader: false,
                TopN: null, SortOrder: GroupSortOrder.Ascending or GroupSortOrder.Descending } group]
            || !string.IsNullOrWhiteSpace(group.SortOrderFormula) || report.DetailColumns is not null)
            return null;

        var bands = report.Sections.Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details).ToList();
        if (bands.Where(s => s.Type == SectionType.GroupHeader).ToArray() is not [{ GroupLevel: 0 } header]
            || bands.Where(s => s.Type == SectionType.GroupFooter).ToArray() is not [{ GroupLevel: 0 } footer]
            || bands.Any(s => s.Underlay || s.PrintAtBottomOfPage || s.SuppressBlank || s.RepeatGroupHeader ||
                (s.NewPageBefore && s != header) || s.NewPageAfter || s.NewPageAfterRecords > 0 || s.NewPageBeforeFormula != null ||
                s.NewPageAfterFormula != null || s.NewPageAfterRecordsFormula != null)
            || header.Suppress || footer.Suppress || header.SuppressFormula != null || footer.SuppressFormula != null)
            return null;

        var shapes = header.Objects.OfType<ShapeObject>()
            .Where(s => clipWidth <= 0 || s.Bounds.Left < clipWidth)
            .ToLookup(s => Placement(s, clipWidth));
        var candidates = shapes.Where(g => g.Count() == 1).Select(g => g.First()).Where(s =>
            s.EndSection == footer && !s.ExtendToBottomOfSection && s.EndBottomTwips >= 0 &&
            s.EndBottomTwips <= footer.HeightTwips && s.Bounds.Height > 0 &&
            (s is LineObject && s.Bounds.Width == 0 || s is BoxObject && ClippedWidth(s, clipWidth) > 0)).ToArray();
        return candidates.Length > 0 ? (footer, candidates) : null;
    }

    private int? MarkScope(XDocument doc, Section footer, ShapeObject[] candidates, bool embedded, int clipWidth, string? rowParam)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var tableGroup = Only(doc.Descendants(ns + "TableGroup"));
        var expressions = tableGroup?.Element(ns + "Grouping")?.Element(ns + "GroupExpressions");
        string? key = Only(expressions?.Elements(ns + "GroupExpression"))?.Value;
        if (key is null || !key.StartsWith("=Fields!", StringComparison.Ordinal) || !key.EndsWith(".Value", StringComparison.Ordinal)
            || key.Length <= 14 || !key[8..^6].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return null;

        var startBand = PositionedBand(tableGroup!.Element(ns + "Header"), ns);
        var endBand = FooterBand(tableGroup.Element(ns + "Footer"), ns, footer.HeightTwips);
        if (startBand == null || endBand == null || endBand.Element(ns + "ToolTip") != null ||
            endBand.Element(ns + "ZIndex") != null ||
            (endBand.Name == ns + "Rectangle" && endBand.Element(ns + "Style") != null) ||
            endBand.DescendantsAndSelf().Any(n => n.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix" ||
                n.Name.LocalName == "CanGrow" && n.Value.Equals("true", StringComparison.OrdinalIgnoreCase)))
            return null;

        if (rowParam is not null
            && doc.Root.Element(ns + "ReportParameters")?.Elements(ns + "ReportParameter")
                .Any(p => (string?)p.Attribute("Name") == rowParam) == true)
            return null;

        var sources = startBand.Element(ns + "ReportItems")!.Elements()
            .Where(e => e.Name.LocalName is "Line" or "Rectangle" && e.Element(ns + "ReportItems") == null)
            .ToLookup(e => (e.Name.LocalName, Twips(e, "Left"), Twips(e, "Top"), Twips(e, "Width"), Twips(e, "Height")));

        int scopeId = scopes.Count;
        var scope = new ScopePlan(footer.HeightTwips, embedded);
        var matched = new List<(XElement Source, int Offset)>();
        foreach (var shape in candidates)
        {
            var source = Only(sources[Placement(shape, clipWidth)]);
            if (source == null || source.Element(ns + "ToolTip") != null || source.Element(ns + "ZIndex") != null)
                continue;
            matched.Add((source, shape.EndBottomTwips));
        }
        if (matched.Count == 0) return null;

        foreach (var (source, offset) in matched)
        {
            Tag(source, "S" + scope.FooterOffsets.Count.ToString(CultureInfo.InvariantCulture), scopeId, rowParam, key);
            scope.FooterOffsets.Add(offset);
        }

        if (rowParam is not null)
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

        Tag(endBand, "F", scopeId, rowParam, key);
        // This styleless container paints nothing. Its temporary layer enables the page
        // engine to reorder a successfully extended shape behind overlapping header text.
        endBand.Add(new XElement(ns + "ZIndex", 1));
        scopes.Add(scope);
        return scopeId;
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
    // spanning the full TableRow height rather than wrapping it in a band Rectangle.
    private static XElement? FooterBand(XElement? band, XNamespace ns, int footerHeightTwips)
    {
        if (PositionedBand(band, ns) is { } rectangle) return rectangle;
        var row = Only(band?.Element(ns + "TableRows")?.Elements(ns + "TableRow"));
        if (row is null || Twips(row, "Height") != footerHeightTwips) return null;
        var cell = Only(row.Element(ns + "TableCells")?.Elements(ns + "TableCell"));
        var item = Only(cell?.Element(ns + "ReportItems")?.Elements());
        return item?.Name == ns + "Textbox" && item.Element(ns + "Top") == null && item.Element(ns + "Height") == null
            ? item : null;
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
            ? $"=\"{prefix}{role}|{scopeText}|0|\" & {key[1..]}"
            : $"=\"{prefix}{role}|{scopeText}|\" & Parameters!{rowParam}.Value & \"|\" & {key[1..]}";
        item.Add(new XElement(item.Name.Namespace + "ToolTip", expression));
    }

    private readonly record struct ScopeRow(int ScopeId, int ParentRow);
    private readonly record struct GroupKey(int ScopeId, int ParentRow, string Key);
    private sealed record Anchor(Page Page, PageItem Item, int Shape);

    internal void ExtendOnSamePage(Pages pages)
    {
        var wrappers = new Dictionary<ScopeRow, List<(Page Page, PageRectangle Item)>>();
        var groups = new Dictionary<GroupKey, List<Anchor>>();
        var markedPages = new HashSet<Page>();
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
                        frames.Add((page, frame));
                    }
                    continue;
                }

                int shape = -1;
                if (role.SequenceEqual("F"))
                {
                    item.ZIndex = 0;
                    markedPages.Add(page);
                }
                else if (role.Length < 2 || role[0] != 'S'
                    || !int.TryParse(role[1..], NumberStyles.None, CultureInfo.InvariantCulture, out shape)
                    || (uint)shape >= (uint)scope.FooterOffsets.Count)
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
                anchors.Add(new(page, item, shape));
            }
        }

        // RDL sizes are quantized to 1/2540 inch. A native endpoint on the footer edge or
        // placement frame edge belongs on the actual edge even when rounding nudges it.
        const float rdlUnit = 72f / 2540;
        const float frameTolerance = rdlUnit * 1.5f;
        var extended = new Dictionary<Page, HashSet<PageItem>>();
        foreach (var (groupKey, group) in groups)
        {
            var scope = scopes[groupKey.ScopeId];
            (Page Page, PageRectangle Item)? frame = null;
            if (scope.Embedded)
            {
                if (!wrappers.TryGetValue(new ScopeRow(groupKey.ScopeId, groupKey.ParentRow), out var frames)
                    || frames.Count != 1)
                    continue;
                frame = frames[0];
            }
            if (group.Where(a => a.Shape < 0).Take(2).ToArray() is not [{ Item: PageRectangle or PageText } footer]) continue;
            if (frame is { } placement && footer.Page != placement.Page) continue;
            foreach (var matching in group.Where(a => a.Shape >= 0).GroupBy(a => a.Shape))
            {
                if (matching.Take(2).ToArray() is not [var start] || start.Page != footer.Page) continue;
                var item = start.Item;
                int offsetTwips = scope.FooterOffsets[start.Shape];
                float offset = offsetTwips / 20f;
                if (offsetTwips == scope.FooterHeightTwips && Math.Abs(offset - footer.Item.H) <= rdlUnit)
                    offset = footer.Item.H;
                float bottom = footer.Item.Y + offset;
                if (offset > footer.Item.H || bottom <= item.Y || !float.IsFinite(bottom)) continue;
                if (frame is { Item: var box })
                {
                    float right = item is PageLine l ? l.X2 : item.X + item.W;
                    if (item.Y < box.Y - frameTolerance || item.X < box.X - frameTolerance
                        || right > box.X + box.W + frameTolerance || bottom > box.Y + box.H + frameTolerance)
                        continue;
                }
                if (item is PageLine line && line.X == line.X2) line.Y2 = bottom;
                else if (item is PageRectangle) item.H = bottom - item.Y;
                else continue;
                if (!extended.TryGetValue(start.Page, out var drawings)) extended.Add(start.Page, drawings = []);
                drawings.Add(item);
            }
        }

        foreach (var page in markedPages)
        {
            if (extended.TryGetValue(page, out var drawings)) PaintBehindText(page, drawings);
            page.SortPageItems();
        }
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
