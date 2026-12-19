using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintGroupNames
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GroupNameExpression")]
    internal static extern string Caption(RdlConverter? _, GroupDefinition group);

    internal static string MonthlyPattern =>
        MachineFormats.Current.ShortDatePattern is "M/d/yyyy" or "M'/'d'/'yyyy" ? "M'/'yyyy" : "yyyy-MM";

    // The printer with a short date of M/d/yyyy prints January as 1/2024.
    // Change only the native monthly caption. The grouping and sorting keys,
    // chart labels and GroupName formulas have independent representations.
    internal static string MonthlyCaptions(ReportDefinition report, string rdl)
    {
        if (!report.Groups.Any(g => g.Condition == GroupCondition.Monthly)) return rdl;
        string pattern = MonthlyPattern;
        if (pattern == "yyyy-MM") return rdl;
        var captions = report.Groups.Where(g => g.Condition == GroupCondition.Monthly)
            .Select(g => "=" + Caption(null, g)).ToHashSet(StringComparer.Ordinal);
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        bool changed = false;
        foreach (var value in document.Descendants(ns + "Textbox").Elements(ns + "Value"))
        {
            if (!captions.Contains(value.Value)) continue;
            value.Value = value.Value.Replace("\"yyyy-MM\"", $"\"{pattern}\"", StringComparison.Ordinal);
            changed = true;
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;
    }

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
