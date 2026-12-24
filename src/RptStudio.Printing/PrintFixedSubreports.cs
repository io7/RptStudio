using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// Crystal gives a fixed placement a page as high as the box and prints only that page.
// Each placement has its own companion even when two boxes share the same child design.
internal static class PrintFixedSubreports
{
    internal static string Apply(ReportDefinition report, ReportLayout? layout, string rdl,
        Dictionary<string, string> children, Func<ReportDefinition, ReportLayout?> scopeFor,
        PrintSubreportEdges? edges = null, Dictionary<string, string>? whole = null)
    {
        if (layout == null || children.Count == 0) return rdl;
        XDocument? parent = null;
        foreach (var (placement, child, design) in PrintReportFooterBreaks.Placements(report, layout))
        {
            if (design?.SubreportFormat is not { FixedHeight: true } || design.Bounds != placement.Bounds ||
                design.StoredFormatRules?.Any(r => r.Property is "CanGrow" or "Height") == true ||
                placement.Bounds.Height <= 0 || scopeFor(child) is not { } childLayout) continue;
            var stem = RdlConverter.SubreportRdlName("Report_", placement.SubreportName);
            if (!children.TryGetValue(stem, out var content)) continue;
            if (MeasureHeaders(child, childLayout, placement.Bounds.Height) is not { } page) continue;
            if (page.Empty)
            {
                // Keep the frame, including its border and height. An empty ReportItems
                // list would invalidate the rectangle and lose the parent rows too.
                parent ??= XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
                XNamespace ns = parent.Root!.Name.Namespace;
                foreach (var sub in parent.Descendants(ns + "Subreport").Where(s =>
                    (string?)s.Element(ns + "ReportName") == stem && s.Parent?.Parent?.Name == ns + "Rectangle").ToArray())
                {
                    var placeholder = new XElement(ns + "Textbox", sub.Attribute("Name"),
                        sub.Element(ns + "Width"), sub.Element(ns + "Height"), new XElement(ns + "Value", ""));
                    if (page.Strip is { } strip && placement.Bounds.Width > 0)
                    {
                        placeholder.SetElementValue(ns + "Top", FormattableString.Invariant($"{strip.Top / 20m}pt"));
                        placeholder.SetElementValue(ns + "Height", FormattableString.Invariant($"{strip.Height / 20m}pt"));
                        long stripEnd = (long)report.Page.LeftMarginTwips + placement.Bounds.Left + strip.Width;
                        int width = placement.Links.Count == 0 && report.Page.WidthTwips > 0 && stripEnd <= report.Page.WidthTwips
                            ? strip.Width : Math.Min(strip.Width, placement.Bounds.Width);
                        placeholder.SetElementValue(ns + "Width", FormattableString.Invariant($"{width / 20m}pt"));
                        placeholder.Add(new XElement(ns + "Style", new XElement(ns + "BackgroundColor", strip.Color)));
                        if (width > placement.Bounds.Width && (string?)placeholder.Attribute("Name") is { Length: > 0 } stripName)
                            edges?.RecordStripPlaceholder(stripName);
                    }
                    sub.ReplaceWith(placeholder);
                }
            }
            else if (page.CutAt is int top)
            {
                children[stem] = KeepOpeningHeaders(content, top);
                whole?.Add(stem, content);
            }
            else if (placement.Links.Count == 0)
                children[stem] = ClipRows(child, childLayout, content, page.Remaining);
        }
        return parent?.ToString(SaveOptions.DisableFormatting) ?? rdl;
    }

    // A section kept together needs its full height. When splitting is allowed,
    // the last line fits as soon as the bottom of its last object fits.
    private static int Required(Section band) => band.KeepTogether || band.Objects.Count == 0
        ? band.HeightTwips : band.Objects.Max(o => o.Bounds.Top + o.Bounds.Height);

    private static bool HasFixedLayout(Section band) => !band.Underlay && !band.SuppressBlank && band.SuppressFormula == null &&
        !band.PrintAtBottomOfPage && band.NewPageBeforeFormula == null && band.NewPageAfterFormula == null;

    private readonly record struct HeaderStrip(int Top, int Width, int Height, string Color);
    private readonly record struct FirstPage(int Remaining, bool Empty = false, int? CutAt = null, HeaderStrip? Strip = null);

    // SP40 clip2-C4-700: when a header can split, the solid box behind its
    // captions reaches the top of the first unprinted line. No text fits.
    private static HeaderStrip? LeadingFill(Section header, LayoutSection band, int top, int room)
    {
        if (header.KeepTogether || header.BackColorFormula != null ||
            band.Objects.Any(o => o.Suppressed || o.SuppressFormula != null || o.StoredFormatRules?.Count > 0) ||
            header.Objects.OfType<BoxObject>().ToArray() is not [var box] ||
            box.EndSection != null || box.ExtendToBottomOfSection || box.SuppressOverride == true || box.SuppressFormula != null ||
            box.Bounds is not { Left: 0, Top: 0, Width: > 0 } ||
            box.Format is not { BackColor: { Length: 7 } color, BorderLeft: 0, BorderRight: 0,
                BorderTop: 0, BorderBottom: 0, DropShadow: false } || color[0] != '#')
            return null;
        var lines = header.Objects.Where(o => o != box).ToList();
        if (lines.Count == 0 || lines.Any(o => o is not (FieldObject or TextObject))) return null;
        int first = lines.Min(o => o.Bounds.Top);
        return first > 0 && first <= room && first < box.Bounds.Height ? new(top, box.Bounds.Width, first, color) : null;
    }

    private static FirstPage? MeasureHeaders(ReportDefinition child, ReportLayout layout, int height)
    {
        // A child's original page header becomes a second report header. A visible
        // blank section still uses its height, even when the data set is empty.
        int room = height;
        bool empty = true;
        foreach (var header in child.Sections.Where(s => s.Type == SectionType.ReportHeader))
        {
            var band = layout.Sections.FirstOrDefault(s => child.Sections.ElementAtOrDefault(s.FileIndex) == header);
            if (band == null || band.SuppressFormula != null || band.StoredFormatRules?.Count > 0 ||
                !HasFixedLayout(header) || (room < height && header.NewPageBefore) || header.NewPageAfter) return null;
            if (header.Suppress) continue;
            if (Required(header) > room)
            {
                if (!header.KeepTogether && header.Objects.Any(o => o.Bounds.Top + o.Bounds.Height <= room)) return null;
                return new(0, empty, height - room, empty ? LeadingFill(header, band, height - room, room) : null);
            }
            if (header.Objects.Count != 0) empty = false;
            room -= header.HeightTwips;
            if (room <= 0) return new(0, empty, height - room);
        }
        return new(room);
    }

    // The converter places each report header independently above the detail table.
    // When the next one does not fit, keep the earlier ones in their original positions.
    private static string KeepOpeningHeaders(string content, int cutoff)
    {
        var doc = XDocument.Parse(content, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var items = doc.Root.Element(ns + "Body")?.Element(ns + "ReportItems");
        if (items == null) return content;
        foreach (var item in items.Elements().ToArray())
            if (Twips(item, "Top") >= cutoff) item.Remove();
        return items.HasElements ? doc.ToString(SaveOptions.DisableFormatting) : content;
    }

    private static decimal? Twips(XElement item, string name)
    {
        var text = item.Element(item.Name.Namespace + name)?.Value;
        return text != null && text.EndsWith("pt", StringComparison.Ordinal) &&
            decimal.TryParse(text.AsSpan(0, text.Length - 2), NumberStyles.Number, CultureInfo.InvariantCulture, out var pt)
            ? pt * 20 : null;
    }

    // A flat table with fixed rows has a known first-page capacity. Hide the rows
    // outside it in the rendered table, leaving the data used by aggregates intact.
    private static string ClipRows(ReportDefinition child, ReportLayout layout, string content, int room)
    {
        if (child.Groups.Count != 0 || child.Sections.Where(s => s.Type == SectionType.Details).ToArray() is not [var detail] ||
            detail.HeightTwips <= 0 || detail.Suppress || detail.NewPageBefore || !HasFixedLayout(detail) ||
            detail.Objects.Any(o => o is not (FieldObject or TextObject) || o.Format.CanGrow) ||
            layout.Sections.Any(s => s.SuppressFormula != null || s.StoredFormatRules?.Count > 0 ||
                s.Objects.Any(o => o.StoredFormatRules?.Any(r => r.Property is "CanGrow" or "Height" or "Top") == true))) return content;
        var doc = XDocument.Parse(content, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var body = doc.Root.Element(ns + "Body")?.Element(ns + "ReportItems");
        var table = body?.Elements(ns + "Table").LastOrDefault();
        var details = table?.Element(ns + "Details");
        if (table == null || details?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() is not [var row] ||
            row.Element(ns + "Visibility") != null || table.Element(ns + "TableGroups") != null ||
            row.Descendants(ns + "CanGrow").Any(g => g.Value == "true") ||
            Twips(row, "Height") != detail.HeightTwips || table.Element(ns + "Filters") != null ||
            table.Element(ns + "DataSetName")?.Value != "DataSet1") return content;
        var footers = child.Sections.Where(s => s.Type == SectionType.ReportFooter && !s.Suppress && s.HeightTwips > 0).ToArray();
        var ends = table.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow")
            .Where(r => r.Element(ns + "Visibility") == null).ToArray() ?? [];
        if (ends.Length != footers.Length || footers.Any(s => !HasFixedLayout(s) || s.NewPageBefore) ||
            ends.Where((row, index) => Twips(row, "Height") != footers[index].HeightTwips).Any()) return content;

        int required = Required(detail);
        int count = room < required ? 0 : 1 + (room - required) / detail.HeightTwips;
        if (detail.NewPageAfter)
        {
            count = Math.Min(1, count);
            details.Element(ns + "Grouping")?.Element(ns + "PageBreakAtEnd")?.Remove();
        }
        row.Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden",
            FormattableString.Invariant($"=RowNumber(Nothing) > {count}"))));
        for (int i = 0; i < ends.Length; i++)
        {
            // A footer can print only after the final detail row and all prior footers.
            int left = room - Required(footers[i]);
            int limit = detail.NewPageAfter ? 0 : left / detail.HeightTwips;
            string hidden = left < 0 ? "true" : FormattableString.Invariant($"=CountRows(\"DataSet1\") > {limit}");
            ends[i].Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden", hidden)));
            room = footers[i].NewPageAfter ? 0 : room - footers[i].HeightTwips;
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }
}
