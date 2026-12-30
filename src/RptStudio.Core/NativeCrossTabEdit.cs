using System.Globalization;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// In a one-level grid the same field-manager slot is placed in four cells.
// Keep the slot, its source and each cell header, including the local format.
internal sealed class NativeCrossTabEdit
{
    internal int Index { get; }
    private readonly TslvRecord record;
    private readonly NativeSummaryDefinition summary;
    private readonly CrossTabCalculation current;
    private readonly List<(TslvRecord Record, byte[] Header, byte[] Tail)> cells = [];

    private NativeCrossTabEdit(int index, TslvRecord record, NativeSummaryDefinition summary, CrossTabCalculation current) =>
        (Index, this.record, this.summary, this.current) = (index, record, summary, current);

    private string Operation => "SummaryOperation" + Index.ToString(CultureInfo.InvariantCulture);
    private string Rank => "SummaryRank" + Index.ToString(CultureInfo.InvariantCulture);
    private string Percentile => "SummaryPercentile" + Index.ToString(CultureInfo.InvariantCulture);

    internal IEnumerable<FormatProperty> Properties()
    {
        yield return new(Operation, "Cross-Tab", "Summary of " + summary.Summarized.Name, current.Function, "choice",
            CrossTabCalculation.Choices, null, null, null);
        yield return new(Rank, "Cross-Tab", "Rank", current.UsesRank ? summary.Parameter.ToString(CultureInfo.InvariantCulture) : "1",
            "number", null, null, null, null);
        yield return new(Percentile, "Cross-Tab", "Percentile (0–100)", current.UsesPercentile ? summary.Parameter.ToString(CultureInfo.InvariantCulture) : "50",
            "number", null, null, null, null);
    }

    internal static IReadOnlyList<NativeCrossTabEdit> Read(ReportDefinitionPart part, ReportLayout layout, int controlIndex,
        out CrossTabDefinition? grid)
    {
        grid = null;
        if ((uint)controlIndex >= part.Controls.Count) return [];
        var placement = part.Controls[controlIndex];
        grid = layout.Sections.SelectMany(s => s.Objects).FirstOrDefault(o => o.Id == placement.Id)?.CrossTab;
        if (grid is not { HasStoredSummaries: true, SummaryError: null, Rows.Count: 1, Columns.Count: 1, CellLayouts.Count: 4 }
            || NativeCrossTabPair.Matches(grid) || NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.Summary))
            return [];
        var entries = pool.Entries(NativeFieldPool.Summary);
        var placements = part.Controls.Where(c => c.GridField is { Pool: 2 }).ToLookup(c => c.GridField!.Value.Slot);
        var bindings = part.Controls.Where(c => c.GridId == placement.Id && c.GridField is { Pool: 2 })
            .Select(c => c.GridField!.Value.Slot).ToArray();
        var slots = bindings.Take(grid.Measures.Count).ToArray();
        if (slots.Length == 0 || slots.Distinct().Count() != grid.Measures.Count ||
            grid.CellLayouts.Any(c => c.SummaryFormats.Count != slots.Length) ||
            !bindings.SequenceEqual(Enumerable.Repeat(slots, 4).SelectMany(s => s))) return [];
        // Preserve the order of the definitions. A shared or private cell layout can
        // still be displayed even if changing its caption would be unsafe.
        var result = new List<NativeCrossTabEdit>();
        for (int i = 0; i < slots.Length; i++)
        {
            int slot = slots[i];
            if ((uint)slot >= entries.Count ||
                part.ReportFields.GridSummary((2, slot))?.Measure != grid.Measures[i]) return [];
            var entry = entries[slot];
            // Limit edits to the observed Number source and result type,
            // with Int32 for Count and Distinct count.
            if (entry.Schema != 0x700 || part.Payload[entry.StreamOffset] != 0xf8 ||
                !NativeDatabaseFields.Nested(entry.Data, 126, out var body) ||
                NativeSummaryDefinition.Read(body) is not { GridShare: 0 } definition ||
                CrossTabCalculation.Find(definition.Operation) is not { } operation ||
                part.DatabaseFields.FindDeclared(definition.Summarized.Name)?.NativeType is not { Type: 6, Width: 8, ByteLength: 8 })
                continue;
            var edit = new NativeCrossTabEdit(i, entry, definition, operation);
            if (!entry.Data.AsSpan().SequenceEqual(edit.Body(operation, definition.Parameter))) continue;
            var targets = placements[slot].Take(5).ToArray();
            if (targets.Length != 4 || targets.Any(c => c.GridId != placement.Id ||
                part.Payload[part.Records[c.Start].StreamOffset] != 0xf8 || !edit.AddCell(part.Records[c.Start], c.Reference)))
                continue;
            result.Add(edit);
        }
        return result;
    }

    private bool AddCell(TslvRecord cell, string? reference)
    {
        // Some generators retain the original Sum caption until the first
        // save in Crystal. Leave unrecognized and custom captions untouched.
        string field = summary.Summarized.Name;
        if (reference != current.Caption(field, summary.Parameter) && reference != "Sum of " + field) return false;
        if (cell.Tag != 161 || cell.Schema != 0x700 ||
            !NativeDatabaseFields.Nested(cell.Data, 159, out var inner) || inner.Length < 12 ||
            !NativeDatabaseFields.Nested(inner, 158, out var header)) return false;
        var prefix = Frame(158, header);
        var tail = inner[^12..];
        if (!cell.Data.AsSpan().SequenceEqual(Frame(159, [..prefix, ..String(reference), ..tail]))) return false;
        cells.Add((cell, prefix, tail));
        return true;
    }

    private byte[] Body(CrossTabCalculation operation, int parameter)
    {
        var updated = summary with { Operation = operation.Code, Parameter = parameter };
        var result = operation.Counts ? new NativeDatabaseFields.StorageType(4, 4, 4) : new(6, 8, 8);
        // Keep the number of the owning grid.
        return [..updated.Encode(result), ..record.Data.AsSpan(record.Data.Length - 4)];
    }

    internal void Change(IReadOnlyDictionary<string, string> changes, SortedDictionary<int, (int Size, byte[] Data)> replacements)
    {
        string chosen = changes.GetValueOrDefault(Operation, current.Function);
        var next = CrossTabCalculation.Find(chosen)
            ?? throw new ArgumentException(CrossTabCalculation.Refusal(chosen, "Choose an available calculation for the cross-tab."));
        if (!next.UsesRank && changes.ContainsKey(Rank) || !next.UsesPercentile && changes.ContainsKey(Percentile))
            throw new ArgumentException("This calculation does not use the supplied rank or percentile.");
        int n = next.UsesRank ? Parameter(Rank, current.UsesRank ? summary.Parameter : 1, 1, ushort.MaxValue) :
            next.UsesPercentile ? Parameter(Percentile, current.UsesPercentile ? summary.Parameter : 50, 0, 100) : 0;
        if (next == current && (!next.UsesRank && !next.UsesPercentile || n == summary.Parameter)) return;

        Replace(record, Frame(127, Body(next, n)));
        var caption = String(next.Caption(summary.Summarized.Name, n));
        foreach (var (cell, prefix, tail) in cells)
            Replace(cell, Frame(161, Frame(159, [..prefix, ..caption, ..tail])));

        void Replace(TslvRecord old, byte[] data) => replacements.Add(old.StreamOffset, (8 + old.Data.Length, data));

        int Parameter(string key, int fallback, int minimum, int maximum)
        {
            if (!changes.TryGetValue(key, out string? text)) return fallback;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value < minimum || value > maximum)
                throw new ArgumentException(key == Rank ? "Enter a rank from 1 to 65,535." : "Enter a percentile from 0 to 100.");
            return value;
        }
    }
}
