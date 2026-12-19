using System.Data;
using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Runtime;

namespace RptStudio.Printing;

// RDL compares strings in the process culture. For a direct database field,
// compute interval membership with the same comparison as bound validation.
// Leave the surrounding predicate and selection order to the report engine.
internal sealed class TextRangeSelection(ReportDefinition report, RuntimeOverrides overrides)
{
    private readonly Dictionary<(DataColumn, ParameterField), string> selected = [];
    private int next;

    internal string Bind(string token, ParameterField field, IReadOnlyList<ParameterInterval> intervals, string original)
    {
        if (token.Length < 3 || token[1] is '@' or '#' or '?' || overrides.Data is not { Rows.Count: > 0 } data ||
            intervals.All(r => r.Lower == null && r.Upper == null)) return original;
        var source = PrintData.FindColumn(data, token[1..^1]);
        if (source == null || source.DataType != typeof(string)) return original;
        if (selected.TryGetValue((source, field), out var predicate)) return predicate;
        if (PrintData.AvailableCells(overrides) < data.Rows.Count)
            throw new ArgumentException("Choose fewer rows or calculated fields. Print preview can contain up to two million cells.");

        string name;
        do { name = "RptStudioTextRange" + (++next).ToString(CultureInfo.InvariantCulture); }
        while (data.Columns.Contains(name) || report.Fields.Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        var flag = data.Columns.Add(name, typeof(bool));
        bool hasNull = false;
        foreach (DataRow row in data.Rows)
        {
            if (row[source] is not string value)
            {
                row[flag] = false;
                hasNull = true;
                continue;
            }
            row[flag] = Matches(value);
        }
        report.Fields.Add(new DatabaseField { Name = name, ColumnName = name, DataType = "Boolean" });
        predicate = $"({{{name}}} = True)";
        // Preserve the report's own handling of missing database values.
        if (hasNull) predicate = $"({predicate} Or (IsNull({token}) And {original}))";
        selected.Add((source, field), predicate);
        return predicate;

        bool Matches(string value)
        {
            for (int i = 0; i < intervals.Count; i++)
                if (intervals[i].ContainsText(value, report.CaseInsensitiveStrings)) return true;
            return false;
        }
    }
}
