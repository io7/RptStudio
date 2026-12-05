using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintGroupNames
{
    // Read the same key the converted table groups on. For dates this is the start of the
    // interval, for a formula group it is the evaluated formula column of this report.
    internal static string Expression(FormulaEngine.GroupField field, IReadOnlyList<GroupDefinition> definitions, XElement table)
    {
        XNamespace ns = table.Name.Namespace;
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        var matching = definitions.Select((group, index) => (group, index)).Where(pair =>
        {
            var g = pair.group;
            string qualified = g.TableName.Length == 0 ? g.FieldName : g.TableName + "." + g.FieldName;
            return (field.Name.Equals(qualified, StringComparison.OrdinalIgnoreCase) || field.Name.Equals(g.FieldName, StringComparison.OrdinalIgnoreCase)) &&
                (field.Period.Length == 0 || g.Condition.ToString().Equals(field.Period, StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        if (matching.Length != 1 || matching[0].index >= groups.Length)
            throw new NotSupportedException($"GroupName needs one report group matching {{{field.Name}}}" +
                (field.Period.Length == 0 ? "." : $" with the '{field.Period}' interval."));
        var (definition, level) = matching[0];
        var expression = groups[level].Element(ns + "Grouping")?.Element(ns + "GroupExpressions")?
            .Elements(ns + "GroupExpression").LastOrDefault()?.Value.TrimStart('=');
        if (string.IsNullOrEmpty(expression)) throw new NotSupportedException($"Cannot read the group key for {{{field.Name}}}.");
        string value = definition.Condition switch
        {
            GroupCondition.Monthly => $"Format({expression}, \"MMMM - yyyy\")",
            GroupCondition.Quarterly or GroupCondition.Semiannually or GroupCondition.Daily or GroupCondition.Weekly or
                GroupCondition.Biweekly or GroupCondition.Semimonthly => $"Format({expression}, \"yyyy-MM-dd\")",
            GroupCondition.Annually => $"Format({expression}, \"yyyy\")",
            GroupCondition.ByHour or GroupCondition.ByMinute or GroupCondition.ByAmPm => $"Format({expression}, \"yyyy-MM-dd h:mmtt\")",
            GroupCondition.BySecond => $"Format({expression}, \"yyyy-MM-dd h:mm:sstt\")",
            _ => $"CStr({expression})"
        };
        value = $"IIf(IsNothing({expression}), \"\", {value})";
        if (definition.TopN is { DiscardOthers: false } top)
        {
            string rank = "Fields!" + RdlConverter.TopNRankField(definition.Level) + ".Value";
            value = $"IIf({rank} > {top.Count}, \"{top.OthersName.Replace("\"", "\"\"")}\", {value})";
        }
        return value;
    }
}
