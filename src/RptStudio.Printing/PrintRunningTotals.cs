using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Printing;

internal static class PrintRunningTotals
{
    internal static string Apply(ReportDefinition report, string rdl)
    {
        var sums = report.Fields.OfType<RunningTotalField>().Where(f => f.Function == AggregateFunction.Sum
            && f.SummarizedFieldName.StartsWith('@')).ToArray();
        if (sums.Length == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var fields = doc.Descendants(ns + "DataSet").FirstOrDefault(ds => (string?)ds.Attribute("Name") == "DataSet1")?
            .Element(ns + "Fields")?.Elements(ns + "Field").ToLookup(f => (string?)f.Attribute("Name"));
        if (fields == null) return rdl;
        bool changed = false;
        foreach (var sum in sums)
        {
            var value = fields[RdlConverter.SubreportRdlName("", sum.Name.TrimStart('#'))].SingleOrDefault()?.Element(ns + "Value");
            if (value?.Value.StartsWith("=RunningValue(", StringComparison.Ordinal) != true) continue;
            if (sum.EvaluateOn == RunningTotalCondition.OnFormula && string.Equals(sum.EvaluateCondition?.Trim(), "False", StringComparison.OrdinalIgnoreCase))
                value.Value = "=Nothing";
            else
            {
                // SP40 skips failed and null operands, and leaves Sum blank until a number
                // contributes. Reuse the converter's evaluate and reset expressions for the count.
                string expression = value.Value[1..];
                string operand = "Fields!" + RdlConverter.SubreportRdlName("", sum.SummarizedFieldName[1..]) + ".Value";
                int at = expression.LastIndexOf(operand, StringComparison.Ordinal);
                if (at < 0) continue;
                string count = expression[..at] + $"IIf(IsNothing({operand}), 0, 1)" + expression[(at + operand.Length)..];
                value.Value = $"=IIf({count} = 0, Nothing, {expression})";
            }
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }
}
