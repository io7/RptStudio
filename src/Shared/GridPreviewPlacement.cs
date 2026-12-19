using RptStudio.Core;

namespace RptStudio;

// Native paragraph records can move every later object when the pending
// design is materialized. Its placement within its own report stays fixed.
internal static class GridPreviewPlacement
{
    private const string Missing = "Choose a cross-tab to preview.";

    internal static int? IndexOf(ReportDocument original, string id)
    {
        var grid = Grids(original.Layout, id).FirstOrDefault(o => o.Id == id)
            ?? throw new ArgumentException(Missing);
        return grid.FormatIndex;
    }

    internal static string Resolve(ReportDocument effective, string id, int? index)
    {
        // Older desktop clients send only an ID on the effective revision.
        if (index == null) return id;
        return Grids(effective.Layout, id).FirstOrDefault(o => o.FormatIndex == index)?.Id
            ?? throw new ArgumentException(Missing);
    }

    private static IEnumerable<LayoutObject> Grids(ReportLayout layout, string id)
    {
        if (id == null) throw new ArgumentException(Missing);
        int separator = id.LastIndexOf(':');
        if (separator < 0) throw new ArgumentException(Missing);
        string scope = id[..separator], path = "";
        foreach (var node in scope.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path += "/" + node;
            layout = layout.Subreports.FirstOrDefault(s => s.Id == path)?.Layout
                ?? throw new ArgumentException(Missing);
        }
        if (scope != path) throw new ArgumentException(Missing);
        return layout.Sections.SelectMany(s => s.Objects).Where(o => o.CrossTab != null);
    }
}
