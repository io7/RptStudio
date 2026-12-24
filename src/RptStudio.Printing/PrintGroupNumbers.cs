using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

internal static class PrintGroupNumbers
{
    private const string RdlType = "RptStudio.Printing.PrintGroupNumbers";
    static PrintGroupNumbers() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintGroupNumbers));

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
        return $"RunningValue({string.Join(" & ", groups.Take(level + 1).Select(g => Key(g.Element(ns + "Grouping")!)))}, CountDistinct, \"{tableName}\")";
    }

    // The part of the counted text that belongs to one group.
    internal static string Key(XElement grouping) => string.Join(" & ",
        grouping.Element(grouping.Name.Namespace + "GroupExpressions")!.Elements(grouping.Name.Namespace + "GroupExpression").Select(e => Key(e.Value.TrimStart('='))));

    internal static string Key(string key) => $"{RdlType}.{nameof(Counted)}({key})";

    /// <summary>The value of a group as a text that no other value has. The table groups 2.0 and 2.00 as one number.</summary>
    public static string Counted(object? value)
    {
        if (value is null or DBNull) return "-1:";
        string text = Convert.ToString(value is decimal number ? number / 1.0000000000000000000000000000m : value, CultureInfo.InvariantCulture) ?? "";
        return FormattableString.Invariant($"{text.Length}:{text}");
    }
}
