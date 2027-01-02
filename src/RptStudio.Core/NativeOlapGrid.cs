using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record OlapGridFilter(string Dimension, string? Member);
public sealed record OlapGridDefinition(IReadOnlyList<string> Rows, IReadOnlyList<string> Columns,
    IReadOnlyList<OlapGridFilter> Filters, int DataCells)
{
    internal string FilterDescription => string.Join("\n", Filters.Select(f =>
        f.Member == null ? f.Dimension + " (member unavailable or ambiguous)" : f.Dimension + " = " + f.Member));
}

// A cube grid owns its cell and caption object records until the matching 0x162.
// These internal objects must never be interpreted as independent section controls.
internal sealed record NativeOlapGrid(int Section, int Start, int End, string Name, ObjectBounds Bounds,
    OlapGridDefinition? Definition)
{
    internal NativeObjectName? ObjectName { get; init; }
    private bool MissingEnd { get; init; }
    internal string Id(string scope) => FormattableString.Invariant($"{scope}:{Start}");

    internal string Description => MissingEnd ?
        "The grid has no end marker. The layout omits all following objects in this section because they may belong to the grid." :
        Definition is not { } d ? "The stored cube grid layout is unavailable." :
        string.Join("\n", new[] {
            d.Rows.Count == 0 ? null : "Rows · " + string.Join(" → ", d.Rows),
            d.Columns.Count == 0 ? null : "Columns · " + string.Join(" → ", d.Columns),
            d.Filters.Count == 0 ? null : "Filters · " + d.FilterDescription,
            FormattableString.Invariant($"Data cell definitions · {d.DataCells}"), "Cube values are unavailable in print preview."
        }.Where(line => line != null));

    internal static List<NativeOlapGrid> Read(byte[] payload, List<TslvRecord> records)
    {
        var grids = new List<NativeOlapGrid>();
        int section = -1;
        bool inside = false;
        for (int i = 0; i < records.Count; i++)
        {
            if (TslvRecord.IsSectionStart(records[i].Tag)) { section++; inside = true; }
            else if (TslvRecord.IsSectionEnd(records[i].Tag)) inside = false;
            if (!inside || records[i].Tag != 353) continue;
            int end = i + 1;
            while (end < records.Count && records[end].Tag != 354 &&
                !TslvRecord.IsSectionStart(records[end].Tag) && !TslvRecord.IsSectionEnd(records[end].Tag)) end++;
            bool closed = end < records.Count && records[end].Tag == 354;
            string name = "";
            var bounds = new ObjectBounds(0, 0, 0, 0);
            OlapGridDefinition? definition = null;
            var wrapper = records[i];
            NativeObjectName? objectName = null;
            if (wrapper.Schema == 0x700 && i + 1 < end && records[i + 1] is { Tag: 190, Data.Length: 4 } position &&
                NativeDatabaseFields.Nested(wrapper.Data, 184, out var grid) &&
                NativeDatabaseFields.Nested(grid, 158, out var header) && header.Length >= 20)
            {
                var record = new TslvRecord { Tag = 158, Data = header };
                if (closed && payload[wrapper.StreamOffset] == 0xf9) objectName = NativeObjectName.Read(record);
                name = objectName?.Value ?? StoredName(record, 16, out _) ?? "";
                int width = record.ReadInt32BE(0), height = record.ReadInt32BE(4);
                if (width >= 0 && height >= 0)
                    bounds = new(position.ReadInt16BE(0), position.ReadInt16BE(2), width, height);
                if (closed) definition = ReadDimensions(records, i + 2, end);
            }
            int after = closed ? end + 1 : end;
            grids.Add(new(section, i, after, name, bounds, definition) { ObjectName = objectName, MissingEnd = !closed });
            i = after - 1;
        }
        return grids;
    }

    private static OlapGridDefinition? ReadDimensions(List<TslvRecord> records, int start, int end)
    {
        List<string> rows = [], columns = [], filters = [];
        var members = new Dictionary<string, string?>(StringComparer.Ordinal);
        int area = 0, cells = 0;
        bool inHeader = false;
        string? level = null;
        for (int i = start; i < end; i++)
        {
            var record = records[i];
            switch (record.Tag)
            {
                case 353 or 354: return null;
                case 208 or 212 or 217:
                    if (area != 0) return null;
                    area = record.Tag;
                    level = null;
                    break;
                case 221 when area is 208 or 212:
                    if (level != null || StoredName(record, 0, out int size) is not { } field ||
                        size + 3 != record.Data.Length || record.Data[size] != 7 ||
                        i + 1 >= end || records[i + 1].Tag != 222) return null;
                    level = field;
                    break;
                case 209 or 213 or 218:
                    if (record.Tag != area + 1) return null;
                    if (area == 217) cells++;
                    else if (level != null) (area == 208 ? rows : columns).Add(level);
                    else return null;
                    area = 0;
                    break;
                case 326: inHeader = true; break;
                case 327: inHeader = false; break;
                case 228:
                    // QueryDimensionCondition stores the dimension, its OLAP field reference and its selected member.
                    if (StoredName(record, 0, out int n) is not { } dimension) break;
                    // Even an unreadable condition prevents treating another as the only selection.
                    string? member = n + 5 <= record.Data.Length && record.Data[n] == 6 &&
                        StoredName(record, n + 5, out int m) is { Length: > 0 } value &&
                        n + 5 + m + 14 == record.Data.Length ? value : null;
                    if (!members.TryAdd(dimension, member)) members[dimension] = null;
                    break;
                case 333 when inHeader:
                    if (StoredName(record, 0, out int length) is not { } filter || length + 4 != record.Data.Length)
                        return null;
                    filters.Add(filter);
                    break;
            }
        }
        return area == 0 && !inHeader ? new(rows, columns,
            filters.Select(f => new OlapGridFilter(f, members.GetValueOrDefault(f))).ToArray(), cells) : null;
    }

    private static string? StoredName(TslvRecord record, int offset, out int size)
    {
        size = 0;
        int length = record.ReadInt32BE(offset);
        if (length is < 2 or > 4096 || length > record.Data.Length - offset - 4 ||
            record.Data[offset + 3 + length] != 0) return null;
        return record.ReadMutf8String(offset, out size);
    }

    internal static void WriteProjection(Stream stream, byte[] payload, List<TslvRecord> records,
        List<NativeOlapGrid> grids)
    {
        int cursor = 0;
        foreach (var grid in grids)
        {
            int start = records[grid.Start].StreamOffset;
            stream.Write(payload, cursor, start - cursor);
            cursor = grid.End == records.Count ? payload.Length : records[grid.End].StreamOffset;
        }
        stream.Write(payload, cursor, payload.Length - cursor);
    }
}
