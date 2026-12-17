using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal shifts continuation-page body origins in two measured page-break cases:
// 1. RM-8129 (R-153/R-156, Growing): a KeepTogether Details row that grew via CanGrow and
//    overflowed whole onto a new page prints without its top object offset (20 twips = 1 pt).
// 2. RM-8130 (R-134, SharedStore): a whole single-black-bordered subreport frame whose Details
//    design height fit at the foot of the previous page while its grown height overflowed whole
//    onto the next page shifts down by the 2 pt border room together with the rest of that page.
internal sealed class PrintPageBreakOffsets(PageLayout paper)
{
    private float bodyTop;
    private float bodyBottom;
    private float detailDesignHeight;
    private float growingLift;
    private float fixedColumnX = -1f;
    private bool borderedDetailSubreport;

    internal bool Active => growingLift > 0 || borderedDetailSubreport;

    internal void Configure(ReportDefinition report, string mainRdl)
    {
        bodyTop = bodyBottom = detailDesignHeight = growingLift = 0;
        fixedColumnX = -1f;
        borderedDetailSubreport = false;

        var details = report.Sections.Where(s => s.Type == SectionType.Details && !s.Suppress).ToArray();
        if (details.Length != 1 || details[0].HeightTwips <= 0) return;
        var detail = details[0];
        if (detail.NewPageBefore || detail.NewPageAfter) return;

        var doc = XDocument.Parse(mainRdl);
        XNamespace ns = doc.Root!.Name.Namespace;
        float pageHeight = Points(doc.Root.Element(ns + "PageHeight"), paper.HeightTwips / 20f);
        float topMargin = Points(doc.Root.Element(ns + "TopMargin"), paper.TopMarginTwips / 20f);
        float bottomMargin = Points(doc.Root.Element(ns + "BottomMargin"), paper.BottomMarginTwips / 20f);
        float leftMargin = Points(doc.Root.Element(ns + "LeftMargin"), paper.LeftMarginTwips / 20f);
        float pageHeader = Points(doc.Root.Element(ns + "PageHeader")?.Element(ns + "Height"), 0f);
        float pageFooter = Points(doc.Root.Element(ns + "PageFooter")?.Element(ns + "Height"), 0f);
        float repeatedHeaders = 0f;
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        if (table != null)
        {
            foreach (var header in table.Descendants(ns + "Header").Where(h => h.Element(ns + "RepeatOnNewPage")?.Value == "true"))
                repeatedHeaders += header.Element(ns + "TableRows")?.Elements(ns + "TableRow").Sum(r => Points(r.Element(ns + "Height"), 0f)) ?? 0f;
        }
        bodyTop = topMargin + pageHeader + repeatedHeaders;
        bodyBottom = pageHeight - bottomMargin - pageFooter;
        if (bodyBottom <= bodyTop) return;

        detailDesignHeight = detail.HeightTwips / 20f;

        // RM-8129: KeepTogether Details with a CanGrow field/text and positive top object offset.
        if (detail.KeepTogether && detail.Objects.Count > 0 &&
            detail.Objects.Any(o => o is (FieldObject or TextObject) && o.Format.CanGrow) &&
            !detail.Objects.Any(o => o is SubreportObject))
        {
            int minTop = detail.Objects.Min(o => o.Bounds.Top);
            if (minTop > 0 && minTop < detail.HeightTwips)
            {
                growingLift = minTop / 20f;
                var fixedObj = detail.Objects
                    .Where(o => o is (FieldObject or TextObject) && !o.Format.CanGrow && o.Bounds.Top == minTop)
                    .OrderBy(o => o.Bounds.Left)
                    .FirstOrDefault();
                if (fixedObj != null) fixedColumnX = leftMargin + fixedObj.Bounds.Left / 20f;
            }
        }

        // RM-8130: Details section containing a single-bordered subreport that can grow and overflow whole.
        if (detail.Objects.OfType<SubreportObject>().Any(s =>
            s.Format is { BorderLeft: not 0, BorderRight: not 0, BorderTop: not 0, BorderBottom: not 0 }))
        {
            borderedDetailSubreport = true;
        }
    }

    internal void Apply(Pages pages, PrintSubreportEdges edges)
    {
        if (!Active || pages.Count < 2) return;

        for (int p = 1; p < pages.Count; p++)
        {
            var prevBody = BodyItems(pages[p - 1]);
            var currBody = BodyItems(pages[p]);
            if (prevBody.Length == 0 || currBody.Length == 0) continue;

            float firstY = currBody.Min(i => i.Y);
            if (MathF.Abs(firstY - bodyTop) > 2.0f) continue;

            float prevBottom = prevBody.Max(i => i.Y + i.H);

            if (borderedDetailSubreport && edges.HasWholeBlackFrameAt(pages[p], firstY))
            {
                // Design height fit on the previous page, while the grown height overflowed whole.
                if (prevBottom + detailDesignHeight <= bodyBottom + 0.5f)
                {
                    float maxBottom = currBody.Max(i => i.Y + i.H);
                    if (maxBottom + 2.0f <= bodyBottom + 1.0f)
                    {
                        foreach (var item in currBody) item.Y += 2.0f;
                        continue;
                    }
                }
            }

            if (growingLift > 0)
            {
                float openingHeight = MeasureOpeningRowHeight(currBody, firstY);
                if (openingHeight <= detailDesignHeight + 0.5f) continue;
                // Confirm the grown row overflowed from the previous page rather than following an explicit break.
                if (prevBottom + openingHeight > bodyBottom - 0.5f)
                {
                    foreach (var item in currBody) item.Y -= growingLift;
                }
            }
        }
    }

    private float MeasureOpeningRowHeight(PageItem[] currBody, float firstY)
    {
        var texts = currBody.OfType<PageText>().Where(t => !string.IsNullOrEmpty(t.Text)).ToArray();
        if (texts.Length == 0) return 0f;

        // If a single text item itself grew taller than design height, use it directly.
        float direct = texts.Where(t => MathF.Abs(t.Y - firstY) < 0.5f).Select(t => t.H).DefaultIfEmpty(0f).Max();
        if (direct > detailDesignHeight + 0.5f) return direct;

        // Wrapped lines of a CanGrow field are split into separate one-line PageText items.
        // Measure the vertical stride to the next row at the fixed-height anchor column.
        if (fixedColumnX >= 0)
        {
            var anchorRows = texts
                .Where(t => MathF.Abs(t.X - fixedColumnX) < 1.0f)
                .Select(t => t.Y)
                .OrderBy(y => y)
                .ToArray();
            if (anchorRows.Length >= 2 && MathF.Abs(anchorRows[0] - firstY) < 1.0f)
                return anchorRows[1] - anchorRows[0];
        }

        return 0f;
    }

    private PageItem[] BodyItems(Page page) =>
        page.Cast<PageItem>()
            .Where(i => i.Y >= bodyTop - 0.5f && i.Y < bodyBottom - 0.5f)
            .ToArray();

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
