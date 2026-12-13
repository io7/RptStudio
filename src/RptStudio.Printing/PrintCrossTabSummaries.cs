using System.Collections;
using System.Xml.Linq;

using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal sealed partial class PrintCrossTabFormats
{
    private readonly List<CrossTabMeasure> summaries = [];

    private static bool NeedsCalculation(CrossTabMeasure measure) =>
        measure.Function is not ("Sum" or "Count" or "DistinctCount");

    private static void BindSummaries(CrossTabObject model, CrossTabDefinition grid)
    {
        if (!grid.HasStoredSummaries) return;
        // The converter chooses the report's number separators while building
        // the textbox style. Restore the numeric pattern before that step when
        // an unfamiliar caption left the field untyped.
        foreach (var cell in model.CellLayouts)
            for (int i = 0; i < cell.SummaryFormats.Count && i < grid.Measures.Count; i++)
                if (cell.SummaryFormats[i] is { } format)
                {
                    var pattern = format.FormatString ?? grid.SummaryNumber(cell, i)?.ResolvePattern(null, null, null);
                    var alignment = format.HAlign == HorizontalAlignment.Default ? HorizontalAlignment.Right : format.HAlign;
                    cell.SummaryFormats[i] = format with { HAlign = alignment, FormatString = pattern };
                }
        model.Cells.Clear();
        foreach (var measure in grid.Measures)
        {
            string name = measure.Field[(measure.Field.IndexOf('.') + 1)..];
            // Request a numeric textbox for every native slot. The converter already
            // knows how to print sums and counts. Replace the other expressions
            // before the report engine loads the matrix.
            var function = measure.Function switch
            {
                "Count" => AggregateFunction.Count,
                "DistinctCount" => AggregateFunction.DistinctCount,
                "Sum" => AggregateFunction.Sum,
                _ => AggregateFunction.Average
            };
            model.Cells.Add(new CrossTabCell(name, function));
        }
    }

    // Two tables can have the same column name. The converter uses a shortened
    // name in the expression. Check its qualified source before accepting it.
    internal static void VerifySummarySource(XElement matrix, CrossTabMeasure measure, string expression)
    {
        XNamespace ns = matrix.Name.Namespace;
        string? fieldName = SourceName(expression);
        var dataSets = matrix.Document?.Root?.Element(ns + "DataSets")?.Elements(ns + "DataSet");
        var dataSet = dataSets?.FirstOrDefault(d => (string?)d.Attribute("Name") == (string?)matrix.Element(ns + "DataSetName"));
        var fields = dataSet?.Element(ns + "Fields")?.Elements(ns + "Field").ToLookup(
            f => (string?)f.Attribute("Name"), StringComparer.OrdinalIgnoreCase);
        XElement? Resolve(string? name) => name != null && fields?[name].Take(2).ToArray() is [var field] ? field : null;
        var input = Resolve(fieldName);
        // When the report converts database nulls, the visible field wraps a stored column.
        if (input?.Element(ns + "Value")?.Value is { } value && value.StartsWith("=IIf(Fields!", StringComparison.Ordinal))
            input = Resolve(SourceName(value));
        if (!string.Equals((string?)input?.Element(ns + "DataField"), measure.Field, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Cannot match the printed cross-tab to '{measure.Field}'.");

        static string? SourceName(string text)
        {
            int start = text.IndexOf("Fields!", StringComparison.Ordinal);
            int end = text.IndexOf(".Value", StringComparison.Ordinal);
            return start >= 0 && end > start + 7 ? text[(start + 7)..end] : null;
        }
    }

    private string SummaryExpression(CrossTabMeasure measure, string aggregate)
    {
        const string start = "=Avg(";
        if (!aggregate.StartsWith(start, StringComparison.Ordinal) || !aggregate.EndsWith(".Value)", StringComparison.Ordinal))
            throw new InvalidDataException("Cannot resolve the field in the printed cross-tab.");
        // Aggregate returns the values in the engine's current matrix scope.
        // Selection, subreport links, groups and totals therefore use the same
        // records as the matrix itself.
        int index = summaries.Count;
        summaries.Add(measure);
        return FormattableString.Invariant($"={RdlType}.Summary({index}, Aggregate({aggregate[start.Length..^1]}))");
    }

    public static object? Summary(int index, object? values)
    {
        var active = Active.Value ?? throw new InvalidOperationException("Missing cross-tab formatting context.");
        if (values is not IList cells)
        {
            active.fatalError = "Cannot read the source rows for a cross-tab summary.";
            return null;
        }
        if (cells.Count == 0) return 0m;
        var calculation = new CrossTabStatistics(active.summaries[index]);
        try
        {
            foreach (var value in cells)
            {
                // The matrix engine represents a database null in a numeric field as NaN.
                if (value is null or DBNull or double.NaN or float.NaN) continue;
                if (!TryGetDecimal(value, out var number))
                {
                    active.fatalError = "The cross-tab summary field must contain numbers.";
                    return null;
                }
                calculation.Add(number);
            }
            return calculation.Result();
        }
        catch (OverflowException)
        {
            active.fatalError = "The cross-tab summary exceeds the supported numeric range.";
            return null;
        }
    }
}
