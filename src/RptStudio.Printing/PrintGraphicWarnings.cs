using RptStudio.Core;

namespace RptStudio.Printing;

// Maps and some chart families can survive in the native layout without a corresponding
// print object. Read the design so those omissions cannot pass as a complete PDF.
internal static class PrintGraphicWarnings
{
    internal static IEnumerable<string> Read(ReportLayout layout, IReadOnlySet<LayoutObject> drawnCharts, string owner = "")
    {
        var children = new HashSet<string>();
        foreach (var section in layout.Sections)
        {
            if (section.Suppressed && string.IsNullOrWhiteSpace(section.SuppressFormula)) continue;
            foreach (var item in section.Objects)
            {
                if (item.Suppressed && string.IsNullOrWhiteSpace(item.SuppressFormula)) continue;
                if (item.SubreportId is { } id && item.SubreportFormat?.OnDemand != true) children.Add(id);
                string name = item.Name.Length == 0 ? section.Name : item.Name;
                if (item.Kind == "Map")
                    yield return $"{owner}RptStudio cannot print the map \"{name}\".";
                else if (item.Chart is { } chart && ChartTypes.NotPrinted.Contains(chart.Family))
                    yield return $"{owner}RptStudio cannot print the {chart.Family} chart \"{name}\".";
                else if (item.Chart is { NestedSeries: true } && !drawnCharts.Contains(item))
                    yield return $"{owner}The chart \"{name}\" uses multiple group levels. It may be missing or incomplete in this PDF.";
            }
        }
        foreach (var child in layout.Subreports.Where(s => children.Contains(s.Id)))
            foreach (var warning in Read(child.Layout, drawnCharts, $"{owner}Subreport \"{child.Name}\". ")) yield return warning;
    }
}
