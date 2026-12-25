using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal sealed partial class PrintSubreportEdges
{
    private readonly HashSet<string> sideChildren = new(StringComparer.Ordinal);
    private readonly HashSet<string> clippedChildren = new(StringComparer.Ordinal);

    // Normally the converter drops a child object that starts beyond its frame and
    // trims header fills at the frame edge. Retain the child's design width so
    // within-sheet overflow clips at the frame edge (matching Crystal) and columns
    // starting on the next physical sheet still print there.
    internal void RetainSideColumns(ReportDefinition report, ReportLayout? layout, Dictionary<string, string> children)
    {
        if (children.Count == 0 || paper.WidthTwips <= 0) return;
        // Drill-down links already have page numbers when the PDF writer runs.
        // Preserve the old layout for reports with interactive child links.
        bool hasOnDemand = report.Sections.Any(s => s.Objects.Any(o => o is SubreportObject { OnDemand: true }));
        long sheet = paper.WidthTwips;
        // Each conversion adds objects to the bands and takes them away again, so the walk has a list of its own.
        foreach (var (placement, child, design) in PrintReportFooterBreaks.Placements(report, layout).ToArray())
        {
            var name = RdlConverter.SubreportRdlName("Report_", placement.SubreportName);
            if (placement.Bounds.Width <= 0 || placement.Links.Count != 0 || !children.ContainsKey(name)) continue;
            long origin = (long)paper.LeftMarginTwips + placement.Bounds.Left;
            var objects = child.Sections.SelectMany(s => s.Objects).ToArray();
            if (objects.Length == 0 || child.Groups.Count != 0 ||
                objects.Any(o => o is not (FieldObject or TextObject or BoxObject))) continue;
            long end = objects.Max(o => (long)o.Bounds.Left + o.Bounds.Width);
            if (end <= placement.Bounds.Width || end > int.MaxValue) continue;
            bool spillsToSideSheet = !hasOnDemand && design?.SubreportFormat?.CanGrow == true &&
                objects.Any(o => o is (FieldObject or TextObject) && o.Bounds.Width > 0 &&
                    o.Bounds.Left >= placement.Bounds.Width && origin + o.Bounds.Left >= sheet);
            bool clippedWithinSheet = !spillsToSideSheet && origin + end <= sheet &&
                objects.OfType<BoxObject>().Any(b => (long)b.Bounds.Left + b.Bounds.Width > placement.Bounds.Width);
            if (!spillsToSideSheet && !clippedWithinSheet) continue;
            if (spillsToSideSheet && origin + end > 2 * sheet) continue;
            var original = child.Page;
            child.Page = new PageLayout
            {
                WidthTwips = (int)end,
                HeightTwips = original.HeightTwips, TopMarginTwips = original.TopMarginTwips,
                BottomMarginTwips = original.BottomMarginTwips, LeftMarginTwips = 0, RightMarginTwips = 0,
                Orientation = original.Orientation, PaperFromPrinter = original.PaperFromPrinter
            };
            try
            {
                var converter = new RdlConverter
                {
                    OmitConnections = true, Description = name, RowSentinel = true, Root = report,
                    BlankWithoutRows = placement.SuppressBlank, TrailingRoomTwips = placement.Format is { BorderBottom: not 0 } ? 40 : 0
                };
                children[name] = PrintFieldNames.ConvertReport(report, () => converter.Convert(child, name + "_"), child);
                if (spillsToSideSheet) sideChildren.Add(name);
                else clippedChildren.Add(name);
            }
            finally { child.Page = original; }
        }
    }
}
