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
        var keys = groups.Take(level + 1)
            .SelectMany(g => g.Element(ns + "Grouping")!.Element(ns + "GroupExpressions")!.Elements(ns + "GroupExpression"))
            .Select(e => e.Value.TrimStart('='))
            .Select(key => $"{RdlType}.{nameof(Key)}({key})");
        return $"RunningValue({string.Join(" & ", keys)}, CountDistinct, \"{tableName}\")";
    }

    /// <summary>The value of a group as a text that no other value has. The table groups 2.0 and 2.00 as one number.</summary>
    public static string Key(object? value)
    {
        if (value is null or DBNull) return "-1:";
        string text = Convert.ToString(value is decimal number ? number / 1.0000000000000000000000000000m : value, CultureInfo.InvariantCulture) ?? "";
        return FormattableString.Invariant($"{text.Length}:{text}");
    }
}
