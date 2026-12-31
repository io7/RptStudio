using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using System.Text.Json.Serialization;

namespace RptStudio.Core;

public sealed record CrossTabAxis(string Field, string? Period)
{
    internal bool IsDate { get; init; }
    /// <summary>Whether the grid leaves out the subtotal of each group of this level. A grid has no such subtotal at its
    /// innermost level.</summary>
    internal bool SuppressSubtotal { get; init; }
}
public sealed record CrossTabMeasure(string Field, string Function)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Parameter { get; init; }
    internal bool ColumnPercentage { get; init; }
    internal string? UnsupportedLabel { get; init; }
    public string Label => UnsupportedLabel ?? (Function switch
    {
        "DistinctCount" => "Distinct count",
        "StandardDeviation" => "Standard deviation",
        "PopulationVariance" => "Population variance",
        "PopulationStandardDeviation" => "Population standard deviation",
        "Percentile" => $"Percentile {Parameter}",
        "NthLargest" => $"Nth largest ({Parameter})",
        "NthSmallest" => $"Nth smallest ({Parameter})",
        "NthMostFrequent" => $"Nth most frequent ({Parameter})",
        _ => Function
    }) + " of " + Field + (ColumnPercentage ? " as a percentage of the column total" : "");
}
public sealed record CrossTabOptions(bool ShowGrid, bool RowGrandTotals, bool ColumnGrandTotals);
public sealed record CrossTabDefinition(IReadOnlyList<CrossTabAxis> Rows, IReadOnlyList<CrossTabAxis> Columns,
    IReadOnlyList<CrossTabMeasure> Measures, CrossTabOptions Options)
{
    public bool CanEditOptions { get; init; } = true;
    internal IReadOnlyList<CrossTabCellLayout> CellLayouts { get; init; } = [];
    // The objects that hold the headings of each group level and the captions of its totals. Level 0 has only a caption.
    internal IReadOnlyDictionary<(bool Column, int Level, bool Total), int> Labels { get; init; } = new Dictionary<(bool, int, bool), int>();
    internal string? NumberLanguage { get; init; }
    internal bool HasStoredSummaries { get; init; }
    internal string? SummaryError { get; init; }
    private sealed record SummaryPlacement(string? Reference, int? FormatIndex, NumberDisplay? Number, NativeCrossTabSummary? Summary);
    private IReadOnlyDictionary<(int Row, int Column), List<SummaryPlacement>> SummaryPlacements { get; init; }
        = new Dictionary<(int, int), List<SummaryPlacement>>();
    private IReadOnlyList<SummaryPlacement> SummaryOrder { get; init; } = [];

    private (ObjectFormat? Format, SummaryPlacement? Placement) SummarySlot(CrossTabCellLayout cell, int index)
    {
        // Repeated native summary definitions may collapse to one measure in the model. Keep
        // the display format and its editable placement together, even when that shifts a slot.
        var positions = SummaryPlacements.GetValueOrDefault((cell.RowLevel, cell.ColumnLevel));
        var order = positions ?? SummaryOrder;
        int slot = -1;
        if (HasStoredSummaries && order.Count == Measures.Count && order.Count == cell.SummaryFormats.Count)
            slot = index;
        else if (order.Count == cell.SummaryFormats.Count)
        {
            string name = Measures[index].Function + " of " + Measures[index].Field;
            for (int i = 0; i < order.Count; i++)
            {
                if (!string.Equals(order[i].Reference, name, StringComparison.OrdinalIgnoreCase)) continue;
                slot = i;
                break;
            }
        }
        if (slot < 0 && cell.SummaryFormats.Count == Measures.Count) slot = index;
        if (slot < 0) return default;
        var placement = positions != null && positions.Count == cell.SummaryFormats.Count ? positions[slot] : null;
        return (cell.SummaryFormats[slot], placement);
    }

    internal (ObjectFormat? Format, int? FormatIndex, int? RoundPlaces) SummaryCell(CrossTabCellLayout cell, int index)
    {
        var (format, placement) = SummarySlot(cell, index);
        if (format == null) return default;
        var number = placement?.Number;
        // The caption can leave a style untyped or still describe an ordinary Sum. A
        // percentage takes its symbol and precision from the active numeric record.
        if (HasStoredSummaries && number?.ResolvePattern(null, null, null) is { } pattern &&
            (format.FormatString == null || Measures[index].ColumnPercentage && pattern.Contains('%')))
            format = format with { FormatString = pattern };
        return (number?.Apply(format) ?? format, placement?.FormatIndex,
            number is { SystemDecimals: null } && number.RoundPlaces < number.Decimals ? number.RoundPlaces : null);
    }

    internal NumberDisplay? SummaryNumber(CrossTabCellLayout cell, int index) => SummarySlot(cell, index).Placement?.Number;

    internal static decimal RoundSummary(decimal amount, int places)
    {
        decimal rounded;
        if (places >= 0) rounded = decimal.Round(amount, places, MidpointRounding.AwayFromZero);
        else
        {
            decimal scale = (decimal)Math.Pow(10, -places);
            try { rounded = decimal.Round(amount / scale, 0, MidpointRounding.AwayFromZero) * scale; }
            catch (OverflowException) { return amount; }
        }
        return rounded == 0m ? 0m : rounded;
    }

    internal (bool Stacked, bool TotalAbove, bool TotalLeft) PreviewArrangement()
    {
        if (CellLayouts.Count == 0) return default;
        int row = CellLayouts.Max(c => c.RowLevel), column = CellLayouts.Max(c => c.ColumnLevel);
        var data = CellLayouts.FirstOrDefault(c => c.RowLevel == row && c.ColumnLevel == column);
        if (data == null) return default;
        var top = CellLayouts.FirstOrDefault(c => c.RowLevel == 0 && c.ColumnLevel == column);
        var left = CellLayouts.FirstOrDefault(c => c.RowLevel == row && c.ColumnLevel == 0);
        // The print converter infers one summary per line from the innermost cell's height in twips.
        return (Measures.Count > 1 && data.Box.Width > 0 && data.Box.Height / Measures.Count >= 180,
            top != null && top.Box.Top < data.Box.Top, left != null && left.Box.Left < data.Box.Left);
    }

    [JsonIgnore]
    public string Description => string.Join("\n", new[] {
        "Rows: " + string.Join(", ", Rows.Select(AxisName)), "Columns: " + string.Join(", ", Columns.Select(AxisName)),
        "Values: " + (SummaryError ?? string.Join(", ", Measures.Select(m =>
            m.ColumnPercentage ? m.Label : m.Parameter is { } p ? $"{m.Function}({m.Field}, {p})" : $"{m.Function}({m.Field})")))
    });

    private static string AxisName(CrossTabAxis axis) => axis.Period == null ? axis.Field : axis.Field + " (" + axis.Period + ")";

    internal static CrossTabDefinition Read(List<TslvRecord> records, ControlRecord control, CrossTabObject grid, ControlRecord[] cells, string? language,
        NativeReportFields? reportFields = null, IReadOnlyList<NativeFormula?>? formulas = null, NativeDatabaseFields? database = null,
        System.Globalization.NumberFormatInfo? reportNumbers = null)
    {
        var rows = new List<CrossTabAxis>();
        var columns = new List<CrossTabAxis>();
        List<CrossTabAxis>? axis = null;
        var fieldsByStart = cells.ToDictionary(c => c.Start);
        List<SummaryPlacement>? currentSummaries = null;
        var placements = new Dictionary<(int Row, int Column), List<SummaryPlacement>>();
        (int Row, int Column)? levels = null;
        List<SummaryPlacement> summaryOrder = [];
        var labels = new Dictionary<(bool Column, int Level, bool Total), int>();
        int rowLevel = -1, columnLevel = -1;
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var rec = records[i];
            if (rec.Tag == 206) columnLevel++;
            if (rec.Tag == 210) rowLevel++;
            // As the parser reads the formats: the last field of a level is its heading, and the first text is the caption of its total.
            if (axis != null && currentSummaries == null && rec.Tag is 161 or 167 && fieldsByStart.GetValueOrDefault(i)?.FormatIndex is { } label)
            {
                var place = (axis == columns, axis == columns ? columnLevel : rowLevel, rec.Tag == 167);
                if (rec.Tag == 161) labels[place] = label;
                else labels.TryAdd(place, label);
            }
            if (rec.Tag == 215)
            {
                currentSummaries = [];
                var box = rec.ParseChildren().FirstOrDefault(child => child.Tag == 214 && child.Data.Length >= 20);
                levels = box == null ? null : (box.ReadInt16BE(16), box.ReadInt16BE(18));
            }
            if (rec.Tag == 161 && currentSummaries != null)
            {
                var placement = fieldsByStart.GetValueOrDefault(i);
                currentSummaries.Add(new(placement?.Reference, placement?.FormatIndex, placement == null ? null :
                    NumberDisplay.Read(records, placement, reportFields?.GridType(placement.GridField), formulas,
                        reserveRoom: false, reportNumbers: reportNumbers),
                    reportFields?.GridSummary(placement?.GridField)));
            }
            if (rec.Tag == 216 && currentSummaries != null)
            {
                if (currentSummaries.Count > summaryOrder.Count) summaryOrder = currentSummaries;
                if (levels is { } key) placements.TryAdd(key, currentSummaries);
                currentSummaries = null;
            }
            if (rec.Tag == 206) axis = columns;
            if (rec.Tag == 210) axis = rows;
            if (rec.Tag is 207 or 211) axis = null;
            if (rec.Tag == 229 && axis is not null && rec.ReadMutf8String(0, out int end) is { Length: > 0 } field)
            {
                // A full native date axis can have option 4 and still group by
                // day. Check the declared type and slot before using that option.
                bool date = false;
                string? period = null;
                if (rec.Schema == 0x700 && rec.Data.Length > end + 4)
                {
                    int slot = rec.ReadInt16BE(end + 1);
                    var column = rec.Data[end] == 0 ? database?.FindDeclared(field) : null;
                    if (column?.Slot == slot && column.NativeType?.Type == 15 && rec.Data[end + 3] is 5 or 7)
                        period = NativeGroupRecords.IntervalName(rec.Data[end + 3]);
                    date = rec.Data[end] switch
                    {
                        0 => column?.Slot == slot && column.NativeType?.Type == 9,
                        1 => field.StartsWith('@') && formulas?.ElementAtOrDefault(slot) is { Purpose: 0, ResultCode: 9 } formula &&
                            formula.Name.Equals(field[1..], StringComparison.OrdinalIgnoreCase),
                        _ => false
                    };
                }
                if (!date && rec.Data.Length >= end + 4 && rec.Data[end + 3] == 4) period = "Monthly";
                axis.Add(new(field, period) { IsDate = date, SuppressSubtotal = SuppressesSubtotal(rec) });
            }
        }
        bool stored = summaryOrder.Count > 0 && summaryOrder.All(p => p.Summary != null);
        string? error = summaryOrder.Select(p => p.Summary?.Error).FirstOrDefault(message => message != null);
        // A native summary cell must have an intact binding even if every caption
        // still looks valid. Older caption-only grids have no stored cell placements.
        if (!stored && reportFields != null && summaryOrder.Count > 0)
            error ??= NativeCrossTabSummary.Missing.Error;
        if (stored && placements.Values.Any(group => !group.Select(p => p.Summary).SequenceEqual(summaryOrder.Select(p => p.Summary))))
            error ??= "The stored cross-tab summary fields differ between cells.";
        if (stored)
        {
            int? owner = GridNumber(records[control.Start]);
            if (summaryOrder.Any(p => p.Summary!.Owner != owner))
                error ??= "A stored cross-tab summary belongs to another object.";
        }
        var measures = stored ? summaryOrder.Select(p => p.Summary!.Measure).ToArray() : grid.Cells.Select(s =>
        {
            string fn = s.Function.ToString();
            string prefix = fn + " of ";
            string? reference = cells.Select(c => c.Reference).FirstOrDefault(r =>
                r?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true &&
                (r.EndsWith("." + s.FieldName, StringComparison.OrdinalIgnoreCase) || r[prefix.Length..] == s.FieldName));
            return new CrossTabMeasure(reference?[prefix.Length..] ?? s.FieldName, fn);
        }).Distinct().ToArray();
        return new(rows, columns, measures, new(control.GridLines ?? grid.ShowGrid, !grid.SuppressRowGrandTotals, !grid.SuppressColumnGrandTotals))
            {
                CanEditOptions = control.SupportsGridOptions, CellLayouts = grid.CellLayouts, Labels = labels, NumberLanguage = language,
                SummaryOrder = summaryOrder, SummaryPlacements = placements, HasStoredSummaries = stored, SummaryError = error
            };
    }

    // Crystal's Suppress Subtotal is an Int16 after the two generated field names of a level. In the grids of public
    // reports saved by Crystal it is 1 on row and column levels that hold an inner level, and, in one report, on a level
    // whose inner level was removed. It is 0 on every other innermost level and on every group outside a grid.
    private static bool SuppressesSubtotal(TslvRecord level)
    {
        if (level.Schema != 0x700) return false;
        int at = 0;
        if (NativeSummaryDefinition.ReadReference(level.Data, ref at) == null) return false;
        at += 3;
        if (level.ReadMutf8String(at, out int size) == null) return false;
        at += size + 4;
        if (level.ReadMutf8String(at, out size) == null) return false;
        at += size;
        if (NativeSummaryDefinition.ReadReference(level.Data, ref at) == null ||
            NativeSummaryDefinition.ReadReference(level.Data, ref at) == null) return false;
        return at + 6 <= level.Data.Length && level.ReadInt16BE(at + 4) != 0;
    }

    // The grid object holds its own number after its name record and position. It is one byte, also above 127: in 29
    // grids of public reports saved by Crystal, with numbers from 8 to 246, it is the owner that their summaries name.
    private static int? GridNumber(TslvRecord grid)
    {
        if (!NativeDatabaseFields.Nested(grid.Data, 184, out var body) ||
            !NativeDatabaseFields.Nested(body, 158, out var header)) return null;
        var rest = body.AsSpan(8 + header.Length);
        // Each coordinate takes two bytes unless its high bit is set.
        return rest.Length > 20 && rest[16] < 0x80 && rest[18] < 0x80 && rest[20] > 0 ? rest[20] : null;
    }
}
