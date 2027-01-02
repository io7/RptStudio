using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;
using Field = RptStudio.Core.NativeDatabaseFields.Field;

namespace RptStudio.Core;

// A saved Sum and its share of the column total have separate field-manager slots.
// Rebind the pair without regenerating the grid, its level headings or any cell formats.
internal sealed class NativeCrossTabPair
{
    private readonly Field source;
    private readonly Field[] choices;
    private readonly List<(TslvRecord Record, Func<Field, byte[]> Write)> records = [];

    private NativeCrossTabPair(Field source, Field[] choices) => (this.source, this.choices) = (source, choices);

    internal FormatProperty Property => new(NativeCrossTabLayout.FieldKey, "Cross-Tab", "Sum and column %", source.Source,
        "choice", choices.Select(c => new FormatChoice(c.Source, c.Source)).ToArray(), null, null, null);

    internal static bool Matches(CrossTabDefinition grid) =>
        grid.Measures is [{ Function: "Sum", ColumnPercentage: false } sum, { ColumnPercentage: true } percent] &&
        percent == (sum with { ColumnPercentage = true });

    internal static NativeCrossTabPair? Read(ReportDefinitionPart part, int index, CrossTabDefinition? grid)
    {
        if (grid is not { HasStoredSummaries: true, SummaryError: null, Rows.Count: > 0, Columns.Count: > 0 } ||
            !Matches(grid) || (uint)index >= part.Controls.Count ||
            part.DatabaseFields.FindDeclared(grid.Measures[0].Field) is not { NativeType: { } type } source ||
            type is not ({ Type: 4, Width: 4, ByteLength: 4 } or { Type: 6 or 7, Width: 8, ByteLength: 8 }) ||
            NativeFieldPool.Locate(part.Payload, part.Records) is not { } pool ||
            !pool.Consistent(NativeFieldPool.Database) || !pool.Consistent(NativeFieldPool.Summary)) return null;

        var choices = NativeCrossTabLayout.Printable(part, includeNew: true)
            .Where(f => (f.NativeType ?? f.Declaration?.Type) == type && PrintedSummary.PrintReads(f.Source) &&
                f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0).ToArray();
        if (choices.Length < 2 || !choices.Contains(source)) return null;
        var control = part.Controls[index];
        var cells = part.Controls.Where(c => c.GridId == control.Id && c.GridField is { Pool: 2 }).ToArray();
        int count = grid.CellLayouts.Count;
        if (count != (grid.Rows.Count + 1) * (grid.Columns.Count + 1) || cells.Length != 2 * count ||
            grid.CellLayouts.Any(c => c.SummaryFormats.Count != 2 || (uint)c.RowLevel > grid.Rows.Count ||
                (uint)c.ColumnLevel > grid.Columns.Count) ||
            grid.CellLayouts.Select(c => (c.RowLevel, c.ColumnLevel)).Distinct().Count() != count) return null;

        var result = new NativeCrossTabPair(source, choices);
        var entries = pool.Entries(NativeFieldPool.Summary);
        int[] slots = [cells[0].GridField!.Value.Slot, cells[1].GridField!.Value.Slot];
        if (slots[0] == slots[1]) return null;
        // Match NativeCrossTabLayout.SummaryEntry: an Int32 input keeps its database type
        // for field selection, but its Sum is stored as Number.
        var sumType = type.Type == 4 ? new NativeDatabaseFields.StorageType(6, 8, 8) : type;
        for (int i = 0; i < 2; i++)
        {
            int slot = slots[i];
            if ((uint)slot >= entries.Count || part.ReportFields.GridSummary((2, slot)) is not { Error: null } stored ||
                stored.Measure != grid.Measures[i]) return null;
            bool percentage = i == 1;
            if (!result.Add(part, entries[slot], field =>
            {
                var definition = new NativeSummaryDefinition("", 0, 0, NativeSummaryDefinition.Reference.Database(field),
                    new("", 0, ushort.MaxValue)) { ColumnPercentage = percentage };
                return Frame(127, [..definition.Encode(percentage ? new(7, 8, 8) : sumType), ..Int32(stored.Owner)]);
            })) return null;
        }

        int next = 0, position = -1;
        for (int i = control.Start + 1; i < control.End; i++)
        {
            var record = part.Records[i];
            if (record.Tag == 215)
            {
                if (position != -1) return null;
                position = 0;
            }
            else if (record.Tag == 216)
            {
                if (position != 2) return null;
                position = -1;
            }
            else if (record.Tag == 161 && position >= 0)
            {
                if (position >= 2 || next >= cells.Length || cells[next].Start != i ||
                    cells[next].GridField!.Value.Slot != slots[position] ||
                    !NativeDatabaseFields.Nested(record.Data, 159, out var inner) ||
                    !NativeDatabaseFields.Nested(inner, 158, out var header) || inner.Length < 12) return null;
                string prefix = position == 0 ? "Sum of " : "Percentage of Sum of ";
                var tail = inner[^12..];
                if (!result.Add(part, record, field => Frame(161, Frame(159,
                    [..Frame(158, header), ..String(prefix + field.Source), ..tail])))) return null;
                position++;
                next++;
            }
        }
        if (position != -1 || next != cells.Length || NativeCrossTabLayout.SharedOutside(part, control,
            new(source, CrossTabCalculation.Find("Sum")!, 0, slots[0], slots[1]))) return null;
        return result;
    }

    // Refuse unknown headers, calculation flags, extra inputs and custom captions.
    private bool Add(ReportDefinitionPart part, TslvRecord record, Func<Field, byte[]> write)
    {
        if (!part.Payload.AsSpan(record.StreamOffset, 8 + record.Data.Length).SequenceEqual(write(source))) return false;
        records.Add((record, write));
        return true;
    }

    internal Field Change(string name, SortedDictionary<int, (int Size, byte[] Data)> edits)
    {
        var field = choices.FirstOrDefault(f => f.Source == name)
            ?? throw new ArgumentException("Choose a compatible field for the Sum and its column percentage.");
        if (source != field)
            foreach (var (record, write) in records)
                edits.Add(record.StreamOffset, (record.Data.Length + 8, write(field)));
        return field;
    }
}
