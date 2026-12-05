using System.Xml.Linq;

namespace RptStudio.Printing;

internal static class PrintGroupNumbers
{
    internal const string Input = "\u0001groupnumber";

    internal static string At(XElement cell)
    {
        XNamespace ns = cell.Name.Namespace;
        var table = cell.Ancestors(ns + "Table").FirstOrDefault();
        var groups = table?.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        if (groups.Length == 0) return "0";
        var current = cell.Ancestors().TakeWhile(e => e != table).FirstOrDefault(e => e.Name == ns + "TableGroup");
        int level = current == null ? groups.Length - 1 : Array.IndexOf(groups, current);
        return Expression(groups, level, table!.Attribute("Name")!.Value);
    }

    // Count complete native group keys up to this row in the sorted table. Original-order
    // runs and date intervals are already part of the converter's grouping expressions.
    internal static string Expression(XElement[] groups, int level, string tableName)
    {
        XNamespace ns = groups[level].Name.Namespace;
        var keys = groups.Take(level + 1)
            .SelectMany(g => g.Element(ns + "Grouping")!.Element(ns + "GroupExpressions")!.Elements(ns + "GroupExpression"))
            .Select(e => e.Value.TrimStart('='))
            .Select(key => $"IIf(IsNothing({key}), \"-1:\", CStr(Len(CStr({key}))) & \":\" & CStr({key}))");
        return $"RunningValue({string.Join(" & ", keys)}, CountDistinct, \"{tableName}\")";
    }
}
