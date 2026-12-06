using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser.Chunks;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RptStudio.Core;

public sealed record CrossTabAxis(string Field, string? Period);
public sealed record CrossTabMeasure(string Field, string Function)
{
    public string Label => (Function == "DistinctCount" ? "Distinct count" : Function) + " of " + Field;
}
public sealed record CrossTabOptions(bool ShowGrid, bool RowGrandTotals, bool ColumnGrandTotals);
public sealed record CrossTabDefinition(IReadOnlyList<CrossTabAxis> Rows, IReadOnlyList<CrossTabAxis> Columns,
    IReadOnlyList<CrossTabMeasure> Measures, CrossTabOptions Options)
{
    public bool CanEditOptions { get; init; } = true;
    internal IReadOnlyList<CrossTabCellLayout> CellLayouts { get; init; } = [];
    internal string? NumberLanguage { get; init; }
    private sealed record SummaryPlacement(string? Reference, int? FormatIndex, NumberDisplay? Number);
    private sealed record NumberDisplay(int Decimals, int? SystemDecimals, int RoundPlaces)
    {
        internal static NumberDisplay? Read(List<TslvRecord> records, ControlRecord control, byte? fieldType)
        {
            if (fieldType is not { } type || type > 7) return null;
            var blocks = records.GetRange(control.Start + 1, control.End - control.Start - 1);
            var formats = blocks.Where(r => r.Tag == 249).ToArray();
            var field = formats.Length switch { 1 => formats[0], 2 => formats[type == 7 ? 0 : 1], _ => null };
            if (field?.ParseChildren().FirstOrDefault(r => r.Tag == 248) is not { Data.Length: >= 10 } numeric ||
                numeric.Data[8] > 10 || numeric.Data[9] > 22) return null;
            var common = blocks.FirstOrDefault(r => r.Tag == 241)?.ParseChildren().FirstOrDefault(r => r.Tag == 240);
            bool system = common is { Data.Length: >= 4 } && common.ReadInt16BE(2) == 1;
            bool count = control.Reference?.StartsWith("Count of ", StringComparison.OrdinalIgnoreCase) == true ||
                control.Reference?.StartsWith("DistinctCount of ", StringComparison.OrdinalIgnoreCase) == true;
            return new(numeric.Data[8], system ? type <= 5 || count ? 0 : 2 : null, 11 - numeric.Data[9]);
        }

        internal ObjectFormat Apply(ObjectFormat format)
        {
            if (SystemDecimals is not { } decimals || decimals == Decimals || format.FormatString == null) return format;
            // Keep quoted literals, currency, negative and zero sections while selecting the
            // machine's displayed precision instead of a dormant custom decimal setting.
            string fraction = decimals == 0 ? "" : "." + new string('0', decimals);
            string pattern = Regex.Replace(format.FormatString, @"""[^""]*""|'[^']*'|(?<integer>[#,0]+)(?:\.[0#]+)?",
                match => match.Groups["integer"] is { Success: true } group ? group.Value + fraction : match.Value);
            return format with { FormatString = pattern };
        }
    }
    private IReadOnlyDictionary<(int Row, int Column), List<SummaryPlacement>> SummaryPlacements { get; init; }
        = new Dictionary<(int, int), List<SummaryPlacement>>();
    private IReadOnlyList<SummaryPlacement> SummaryOrder { get; init; } = [];

    internal (ObjectFormat? Format, int? FormatIndex, int? RoundPlaces) SummaryCell(CrossTabCellLayout cell, int index)
    {
        // Repeated native summary definitions may collapse to one measure in the model. Keep
        // the display format and its editable placement together, even when that shifts a slot.
        var positions = SummaryPlacements.GetValueOrDefault((cell.RowLevel, cell.ColumnLevel));
        var order = positions ?? SummaryOrder;
        int slot = -1;
        if (order.Count == cell.SummaryFormats.Count)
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
        var format = cell.SummaryFormats[slot];
        var number = placement?.Number;
        return (number?.Apply(format) ?? format, placement?.FormatIndex,
            number is { SystemDecimals: null } && number.RoundPlaces < number.Decimals ? number.RoundPlaces : null);
    }

    internal static decimal RoundSummary(decimal amount, int places)
    {
        if (places >= 0) return decimal.Round(amount, places, MidpointRounding.AwayFromZero);
        decimal scale = (decimal)Math.Pow(10, -places);
        try { return decimal.Round(amount / scale, 0, MidpointRounding.AwayFromZero) * scale; }
        catch (OverflowException) { return amount; }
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
        "Values: " + string.Join(", ", Measures.Select(m => m.Function + "(" + m.Field + ")"))
    });

    private static string AxisName(CrossTabAxis axis) => axis.Period == null ? axis.Field : axis.Field + " (" + axis.Period + ")";

    internal static CrossTabDefinition Read(List<TslvRecord> records, ControlRecord control, CrossTabObject grid, ControlRecord[] cells, string? language,
        NativeReportFields? reportFields = null)
    {
        var rows = new List<CrossTabAxis>();
        var columns = new List<CrossTabAxis>();
        List<CrossTabAxis>? axis = null;
        var fieldsByStart = cells.ToDictionary(c => c.Start);
        List<SummaryPlacement>? currentSummaries = null;
        var placements = new Dictionary<(int Row, int Column), List<SummaryPlacement>>();
        (int Row, int Column)? levels = null;
        List<SummaryPlacement> summaryOrder = [];
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var rec = records[i];
            if (rec.Tag == 215)
            {
                currentSummaries = [];
                var box = rec.ParseChildren().FirstOrDefault(child => child.Tag == 214 && child.Data.Length >= 20);
                levels = box == null ? null : (box.ReadInt16BE(16), box.ReadInt16BE(18));
            }
            if (rec.Tag == 161 && currentSummaries != null)
            {
                var placement = fieldsByStart.GetValueOrDefault(i);
                currentSummaries.Add(new(placement?.Reference, placement?.FormatIndex, placement == null ? null : NumberDisplay.Read(records, placement, reportFields?.GridType(placement.GridField))));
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
        return new(rows, columns, measures, new(control.GridLines ?? grid.ShowGrid, !grid.SuppressRowGrandTotals, !grid.SuppressColumnGrandTotals))
            { CanEditOptions = control.SupportsGridOptions, CellLayouts = grid.CellLayouts, NumberLanguage = language, SummaryOrder = summaryOrder, SummaryPlacements = placements };
    }
}
