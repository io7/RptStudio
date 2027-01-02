using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

/// <summary>Add a database key last, remove it or change its priority within this report's record sorts.</summary>
public sealed record RecordSortChange(string Scope, string Action, string Field, string? Id = null);

// The two adjacent counts in PageSetup cover detail sorts and summary sorts separately.
// The detail keys precede the summary keys between the selection formulas and the first band.
// Moving a complete frame keeps its field-manager slot and direction together.
internal sealed class NativeRecordSorts
{
    private readonly int countOffset, start, end;
    private readonly LayoutRecordSort[] keys;
    private readonly int[] offsets;
    internal string[] Fields { get; }

    private NativeRecordSorts(int countOffset, int[] offsets, LayoutRecordSort[] keys, string[] fields)
    {
        this.countOffset = countOffset;
        this.offsets = offsets;
        start = offsets[0];
        end = offsets[^1];
        this.keys = keys;
        Fields = fields;
    }

    internal readonly record struct Block(int CountOffset, int First, int DetailCount, int SummaryCount);

    internal static Block? ReadBlock(ReportDefinitionPart part, RecordSortList? list, IReadOnlyList<LayoutGroup> groups)
    {
        var records = part.Records;
        if (part.HasSavedRecords || list is { Unreadable: > 0 } || records.Count(r => r.Tag == 102) != 1 ||
            records.Count(r => r.Tag == 112) != 1 || records.Count(r => r.Tag == 130) != 1 ||
            records.Count(r => r.Tag == 132) > 1) return null;
        var setup = records.First(r => r.Tag == 102);
        // Validate the area count before trusting either of the two preceding words.
        // A variable-width setup enum can otherwise shift both counts into padding.
        int areas = records.Count(r => r.Tag is 130 or 132 or 134 or 136);
        int area = NativeSection.AreaCountOffset(setup, areas);
        if (area < 4 || setup.Schema != 0x700 || part.Payload[setup.StreamOffset] != 0xf8) return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(setup.Data.AsSpan(area - 4));
        int ranked = BinaryPrimitives.ReadUInt16BigEndian(setup.Data.AsSpan(area - 2));
        int first = records.FindIndex(r => r.Tag == 112) + 4;
        // An embedded report can omit the page bands and start with its report header.
        int firstBand = records.FindIndex(r => r.Tag is 130 or 132);
        if (count == ushort.MaxValue || records.Count(r => r.Tag == 41) != count + ranked ||
            first + count + ranked != firstBand ||
            records[first - 3].Tag != 108 || records[first - 2].Tag != 119 || records[first - 1].Tag != 119 ||
            groups.Count(g => g.Ranking?.Source == GroupRanking.Origin.Definition) != ranked) return null;

        for (int i = 0; i < count + ranked; i++)
        {
            var record = records[first + i];
            if (record.Tag != 41 || record.Schema != 0x701 || part.Payload[record.StreamOffset] != 0xf8 ||
                record.ReadMutf8String(0, out int size) is not { Length: > 0 } name || size + 4 != record.Data.Length ||
                record.Data[^1] > 1 || record.Data[size] != (i < count ? 0 : GroupRanking.SummarySort)) return null;
            if (record.Data[size - 1] != 0 || i < count && part.DatabaseFields.FindDeclared(name)?.Slot != record.ReadInt16BE(size + 1)) return null;
        }
        return new(setup.StreamOffset + 8 + area - 4, first, count, ranked);
    }

    internal static NativeRecordSorts? Read(ReportDefinitionPart part, RecordSortList? list, IReadOnlyList<LayoutGroup> groups, Block block)
    {
        var records = part.Records;
        var (countOffset, first, count, _) = block;
        var keys = list?.Keys.Where(k => k.Kind == "Database").ToArray() ?? [];
        if (keys.Length != count || keys.Any(k => !k.CanEditDirection || k.Id == null)) return null;
        var offsets = new int[count + 1];
        var taken = groups.Select(g => g.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            var record = records[first + i];
            if (record.ReadMutf8String(0, out _) != keys[i].Field || !taken.Add(keys[i].Field)) return null;
            offsets[i] = record.StreamOffset;
        }
        offsets[count] = records[first + count].StreamOffset;
        var fields = part.DatabaseFields.Declared.Where(f => f.NativeType is { Scalar: true } && !taken.Contains(f.Source) &&
            f.Source.IndexOf('.') > 0 && f.Source.IndexOf('.') == f.Source.LastIndexOf('.') && !f.Source.StartsWith('@') &&
            f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0 && TextRecord.IsSupported(f.Source))
            .Select(f => f.Source).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (fields.Length == 0 && count == 0) return null;
        return new(countOffset, offsets, keys, fields);
    }

    internal byte[] Write(ReportDefinitionPart part, RecordSortChange change)
    {
        var frames = new List<byte[]>(keys.Length);
        for (int i = 0; i < keys.Length; i++) frames.Add(part.Payload[offsets[i]..offsets[i + 1]]);
        if (change.Action == "Add")
        {
            if (change.Id != null || !Fields.Contains(change.Field, StringComparer.Ordinal))
                throw new ArgumentException("Choose an unused database field in this report.");
            int slot = part.DatabaseFields.Resolve(change.Field).Slot;
            frames.Add(NativeFieldPool.Frame(41, 0x701, [.. String(change.Field), 0, .. UInt16(slot), 0]));
        }
        else
        {
            int index = Array.FindIndex(keys, k => k.Id == change.Id && k.Field == change.Field);
            if (index < 0) throw new ArgumentException("Choose a record sort in this report.");
            switch (change.Action)
            {
                case "Remove": frames.RemoveAt(index); break;
                case "Up" when index > 0: (frames[index - 1], frames[index]) = (frames[index], frames[index - 1]); break;
                case "Down" when index + 1 < keys.Length: (frames[index + 1], frames[index]) = (frames[index], frames[index + 1]); break;
                default: throw new ArgumentException("Choose a valid record sort action.");
            }
        }
        return NativeFieldPool.Splice(part.Payload, [
            (countOffset, countOffset + 2, UInt16(frames.Count ^ 0x6666)),
            (start, end, frames.SelectMany(frame => frame).ToArray())]);
    }
}
