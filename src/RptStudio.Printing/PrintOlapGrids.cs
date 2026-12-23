using RptStudio.Core;

namespace RptStudio.Printing;

// An OLAP grid prints only from cube values. Until those can be read, a report with a grid
// makes no PDF, and the refusal names each grid, where it is and what is missing.
internal static class PrintOlapGrids
{
    internal static string? Refusal(ReportLayout layout)
    {
        var reasons = Reasons(layout, null).ToList();
        if (reasons.Count == 0) return null;
        return string.Join(" ", reasons) + " RptStudio made no PDF rather than print a grid without its values.";
    }

    private static IEnumerable<string> Reasons(ReportLayout layout, string? subreport)
    {
        foreach (var grid in layout.Sections.SelectMany(s => s.Objects).Where(o => o.Kind == "OLAP grid"))
        {
            string where = Where(grid.Name, subreport);
            yield return grid.OlapGrid is { } cube
                ? $"{where} was not printed: RptStudio cannot read the cube values for {Axes(cube)}."
                : $"{where} was not printed: its stored rows, columns and filters are incomplete.";
        }
        foreach (var child in layout.Subreports)
            foreach (var reason in Reasons(child.Layout, child.Name)) yield return reason;
    }

    private static string Where(string grid, string? subreport)
    {
        string where = grid.Length == 0 ? "An unnamed OLAP grid" : $"The OLAP grid \"{grid}\"";
        if (subreport == null) return where;
        return subreport.Length == 0 ? where + " in an unnamed subreport" : $"{where} in subreport \"{subreport}\"";
    }

    private static string Axes(OlapGridDefinition cube)
    {
        var parts = new List<string>();
        if (cube.Rows.Count != 0) parts.Add("rows " + string.Join(" → ", cube.Rows));
        if (cube.Columns.Count != 0) parts.Add("columns " + string.Join(" → ", cube.Columns));
        return parts.Count == 0 ? "it" : "its " + string.Join(" and ", parts);
    }
}
