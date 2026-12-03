using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The converter draws a cross-group shape at its local height. Once the table is paginated
// its actual footer and source have absolute positions. Tag existing items only: adding a
// box to the Crystal model can change a section's layout and whether a blank band prints.
internal sealed class GroupDrawingPrint(int footerHeightTwips)
{
    private readonly string prefix = Guid.NewGuid().ToString("N");
    private readonly List<int> footerOffsets = [];

    internal static GroupDrawingPrint? Mark(ReportDefinition report, ref string rdl)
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

        var shapes = header.Objects.OfType<ShapeObject>().ToLookup(Placement);
        var candidates = shapes.Where(g => g.Count() == 1).Select(g => g.First()).Where(s =>
            s.EndSection == footer && !s.ExtendToBottomOfSection && s.EndBottomTwips >= 0 &&
            s.EndBottomTwips <= footer.HeightTwips && s.Bounds.Height > 0 &&
            (s is LineObject && s.Bounds.Width == 0 || s is BoxObject && s.Bounds.Width > 0)).ToArray();
        if (candidates.Length == 0) return null;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var tableGroup = Only(doc.Descendants(ns + "TableGroup"));
        var expressions = tableGroup?.Element(ns + "Grouping")?.Element(ns + "GroupExpressions");
        string? key = Only(expressions?.Elements(ns + "GroupExpression"))?.Value;
        if (key is null || !key.StartsWith("=Fields!", StringComparison.Ordinal) || !key.EndsWith(".Value", StringComparison.Ordinal)
            || key.Length <= 14 || !key[8..^6].All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return null;

        var startBand = PositionedBand(tableGroup!.Element(ns + "Header"), ns);
        var endBand = PositionedBand(tableGroup.Element(ns + "Footer"), ns);
        if (startBand == null || endBand == null || endBand.Element(ns + "ToolTip") != null ||
            endBand.Element(ns + "Style") != null || endBand.Element(ns + "ZIndex") != null ||
            endBand.Descendants().Any(n => n.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix" ||
                n.Name.LocalName == "CanGrow" && n.Value.Equals("true", StringComparison.OrdinalIgnoreCase)))
            return null;

        var sources = startBand.Element(ns + "ReportItems")!.Elements()
            .Where(e => e.Name.LocalName is "Line" or "Rectangle" && e.Element(ns + "ReportItems") == null)
            .ToLookup(e => (e.Name.LocalName, Twips(e, "Left"), Twips(e, "Top"), Twips(e, "Width"), Twips(e, "Height")));
        var plan = new GroupDrawingPrint(footer.HeightTwips);
        foreach (var shape in candidates)
        {
            var source = Only(sources[Placement(shape)]);
            if (source == null || source.Element(ns + "ToolTip") != null || source.Element(ns + "ZIndex") != null)
                continue;
            plan.Tag(source, "S" + plan.footerOffsets.Count.ToString(CultureInfo.InvariantCulture), key);
            plan.footerOffsets.Add(shape.EndBottomTwips);
        }
        if (plan.footerOffsets.Count == 0) return null;

        plan.Tag(endBand, "F", key);
        // This styleless container paints nothing. Its temporary layer enables the page
        // engine to reorder a successfully extended shape behind overlapping header text.
        endBand.Add(new XElement(ns + "ZIndex", 1));
        rdl = doc.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    private static (string, decimal?, decimal?, decimal?, decimal?) Placement(ShapeObject s) =>
        (s is LineObject ? "Line" : "Rectangle", s.Bounds.Left, s.Bounds.Top,
            s is LineObject && s.Bounds.Height > s.Bounds.Width ? 0 : s.Bounds.Width, s.Bounds.Height);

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

    private static decimal? Twips(XElement item, string name)
    {
        var value = item.Element(item.Name.Namespace + name)?.Value;
        return value != null && value.EndsWith("pt", StringComparison.Ordinal) &&
            decimal.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var points) ? points * 20 : null;
    }

    private static XElement? Only(IEnumerable<XElement>? items) => items?.Take(2).ToArray() is [var single] ? single : null;

    private void Tag(XElement item, string role, string key) =>
        item.Add(new XElement(item.Name.Namespace + "ToolTip", $"=\"{prefix}{role}|\" & {key[1..]}"));

    private sealed record Anchor(Page Page, PageItem Item, int Shape);

    internal void ExtendOnSamePage(Pages pages)
    {
        var groups = new Dictionary<string, List<Anchor>>(StringComparer.Ordinal);
        var markedPages = new HashSet<Page>();
        for (int n = 0; n < pages.Count; n++)
        {
            var page = pages[n];
            foreach (PageItem item in page)
            {
                string? tip = item.Tooltip;
                if (tip?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                item.Tooltip = string.Empty;
                int separator = tip.IndexOf('|', prefix.Length);
                if (separator < 0) continue;
                string role = tip[prefix.Length..separator];
                int shape = -1;
                if (role == "F")
                {
                    item.ZIndex = 0;
                    markedPages.Add(page);
                }
                else
                {
                    if (!role.StartsWith('S') || !int.TryParse(role.AsSpan(1), out shape) ||
                        (uint)shape >= (uint)footerOffsets.Count) continue;
                }
                string key = tip[(separator + 1)..];
                if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = []);
                group.Add(new(page, item, shape));
            }
        }

        var extended = new Dictionary<Page, HashSet<PageItem>>();
        foreach (var group in groups.Values)
        {
            if (group.Where(a => a.Shape < 0).Take(2).ToArray() is not [{ Item: PageRectangle } footer]) continue;
            foreach (var matching in group.Where(a => a.Shape >= 0).GroupBy(a => a.Shape))
            {
                if (matching.Take(2).ToArray() is not [var start] || start.Page != footer.Page) continue;
                var item = start.Item;
                float offset = footerOffsets[start.Shape] / 20f;
                // RDL sizes are quantized to 1/2540 inch. A native endpoint on the
                // footer edge belongs on the actual edge even when it rounds down.
                const float rdlUnit = 72f / 2540;
                if (footerOffsets[start.Shape] == footerHeightTwips && Math.Abs(offset - footer.Item.H) <= rdlUnit)
                    offset = footer.Item.H;
                float bottom = footer.Item.Y + offset;
                if (offset > footer.Item.H || bottom <= item.Y || !float.IsFinite(bottom)) continue;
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
