using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using System.Text.Json.Serialization;

namespace RptStudio.Core;

public sealed record CrossTabAxis(string Field, string? Period);
public sealed record CrossTabMeasure(string Field, string Function);
public sealed record CrossTabOptions(bool ShowGrid, bool RowGrandTotals, bool ColumnGrandTotals);
public sealed record CrossTabDefinition(IReadOnlyList<CrossTabAxis> Rows, IReadOnlyList<CrossTabAxis> Columns,
    IReadOnlyList<CrossTabMeasure> Measures, CrossTabOptions Options)
{
    public bool CanEditOptions { get; init; } = true;
    internal IReadOnlyList<CrossTabCellLayout> CellLayouts { get; init; } = [];
    internal string? NumberLanguage { get; init; }

    [JsonIgnore]
    public string Description => string.Join("\n", new[] {
        "Rows: " + string.Join(", ", Rows.Select(AxisName)), "Columns: " + string.Join(", ", Columns.Select(AxisName)),
        "Values: " + string.Join(", ", Measures.Select(m => m.Function + "(" + m.Field + ")"))
    });

    private static string AxisName(CrossTabAxis axis) => axis.Period == null ? axis.Field : axis.Field + " (" + axis.Period + ")";

    internal static CrossTabDefinition Read(List<TslvRecord> records, ControlRecord control, CrossTabObject grid, ControlRecord[] cells, string? language)
    {
        var rows = new List<CrossTabAxis>();
        var columns = new List<CrossTabAxis>();
        List<CrossTabAxis>? axis = null;
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var rec = records[i];
            if (rec.Tag == 206) axis = columns;
            if (rec.Tag == 210) axis = rows;
            if (rec.Tag is 207 or 211) axis = null;
            if (rec.Tag == 229 && axis is not null && rec.ReadMutf8String(0, out int end) is { Length: > 0 } field)
            {
                string? period = rec.Data.Length >= end + 4 && rec.Data[end + 3] == 4 ? "Monthly" : null;
                axis.Add(new(field, period));
            }
        }
        var measures = grid.Cells.Select(s =>
        {
            string fn = s.Function.ToString();
            string prefix = fn + " of ";
            string? reference = cells.Select(c => c.Reference).FirstOrDefault(r =>
                r?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true &&
                (r.EndsWith("." + s.FieldName, StringComparison.OrdinalIgnoreCase) || r[prefix.Length..] == s.FieldName));
            return new CrossTabMeasure(reference?[prefix.Length..] ?? s.FieldName, fn);
        }).Distinct().ToArray();
        return new(rows, columns, measures, new(grid.ShowGrid, !grid.SuppressRowGrandTotals, !grid.SuppressColumnGrandTotals))
            { CanEditOptions = control.SupportsGridOptions, CellLayouts = grid.CellLayouts, NumberLanguage = language };
    }
}
