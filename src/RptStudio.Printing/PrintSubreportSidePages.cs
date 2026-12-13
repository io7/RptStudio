using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal sealed partial class PrintSubreportEdges
{
    private readonly HashSet<string> sideChildren = new(StringComparer.Ordinal);

    // Normally the converter drops a child object that starts beyond its frame.
    // A column starting on the next physical sheet still prints there, at the
    // original vertical position. Keep its calculated cells in the same table.
    internal void RetainSideColumns(ReportDefinition report, ReportLayout? layout, Dictionary<string, string> children)
    {
        if (children.Count == 0 || paper.WidthTwips <= 0) return;
        // Drill-down links already have page numbers when the PDF writer runs.
        // Preserve the old layout for reports with interactive child links.
        if (report.Sections.Any(s => s.Objects.Any(o => o is SubreportObject { OnDemand: true }))) return;
        long sheet = paper.WidthTwips;
        foreach (var (placement, child, design) in PrintReportFooterBreaks.Placements(report, layout))
        {
            var name = RdlConverter.SubreportRdlName("Report_", placement.SubreportName);
            if (placement.Bounds.Width <= 0 || placement.Links.Count != 0 ||
                design?.SubreportFormat?.CanGrow != true || !children.ContainsKey(name)) continue;
            long origin = (long)paper.LeftMarginTwips + placement.Bounds.Left;
            var objects = child.Sections.SelectMany(s => s.Objects).ToArray();
            var far = objects.Where(o => o is (FieldObject or TextObject) && o.Bounds.Width > 0 &&
                o.Bounds.Left >= placement.Bounds.Width && origin + o.Bounds.Left >= sheet).ToArray();
            if (far.Length == 0) continue;
            // The measured case is one additional sheet of text from a flat table.
            // Preserve the old conversion for linked, nested and graphical layouts.
            long end = far.Max(o => (long)o.Bounds.Left + o.Bounds.Width);
            if (end > int.MaxValue || origin + end > 2 * sheet || child.Groups.Count != 0 ||
                objects.Any(o => o is not (FieldObject or TextObject or BoxObject))) continue;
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
                children[name] = RdlCulture.Convert(() => converter.Convert(child, name + "_"));
                sideChildren.Add(name);
            }
            finally { child.Page = original; }
        }
    }
}
