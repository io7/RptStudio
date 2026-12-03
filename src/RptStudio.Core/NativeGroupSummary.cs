using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record NewGroupSummary(string GroupId, string Field, string Function);
public sealed record SummarySource(string Source, bool Numeric);

// Native groups refer to summary definitions through field pool 2. Append new
// definitions after its final slot to preserve every existing field reference.
internal sealed class NativeGroupSummary(int countOffset, int appendOffset, TslvRecord[] definitions, SummarySource[] sources)
{
    internal SummarySource[] Sources { get; } = sources;

    internal static NativeGroupSummary? Read(ReportDefinitionPart part)
    {
        var records = part.Records;
        int at = records.FindIndex(r => r.Tag == 111);
        if (at < 0 || records.Count(r => r.Tag == 111) != 1) return null;
        var manager = records[at];
        if (manager.Schema != 0x700 || part.Payload[manager.StreamOffset] != 0xf8 ||
            !NativeDatabaseFields.Nested(manager.Data, 110, out var census) || census.Length != 20) return null;
        int Word(int offset) => BinaryPrimitives.ReadUInt16BigEndian(census.AsSpan(offset));
        int first = at + 1;
        foreach (var (tag, count) in new[] { (115, Word(2)), (119, Word(4)), (120, Word(6)) })
        {
            if (first + count >= records.Count || records.GetRange(first, count).Any(r => r.Tag != tag)) return null;
            first += count;
        }
        int countSummaries = Word(8), end = first + countSummaries;
        if (end >= records.Count) return null;
        var definitions = records.GetRange(first, countSummaries).ToArray();
        int managerEnd = records.FindIndex(end, r => r.Tag == 112);
        if (managerEnd < 0 || definitions.Any(r => r.Tag != 127 || r.Schema != 0x700 || part.Payload[r.StreamOffset] != 0xf8) ||
            records.GetRange(end, managerEnd - end).Any(r => r.Tag == 127)) return null;
        var sources = part.DatabaseFields.Declared.Where(f => f.Source.IndexOfAny(['{', '}', '\r', '\n']) < 0)
            .Select(f => new SummarySource(f.Source, f.NativeType is { Type: 4, Width: 4, ByteLength: 4 } or { Type: 6, Width: 8, ByteLength: 8 }))
            .OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase).ToArray();
        return sources.Length == 0 ? null : new(manager.StreamOffset + 24, records[end].StreamOffset, definitions, sources);
    }

    internal bool CanPlace(NativeSection section) => appendOffset < section.Header;

    internal byte[] Insert(ReportDefinitionPart part, ReportLayout layout, (int Level, int FooterSection) group, NewGroupSummary request)
    {
        var source = Sources.SingleOrDefault(s => s.Source == request.Field);
        if (source == null || (!source.Numeric && request.Function != "Count"))
            throw new ArgumentException("Choose a declared field for Count or a numeric field for Sum and Average.");
        var measure = part.DatabaseFields.Resolve(source.Source);
        var definition = NativeGroupRecords.Summary(measure, group.Level, request.Function);
        int slot = Array.FindIndex(definitions, r => part.Payload.AsSpan(r.StreamOffset, 8 + r.Data.Length).SequenceEqual(definition));
        bool append = slot < 0;
        if (append && definitions.Length == ushort.MaxValue) throw new ArgumentException("The summary field pool is full.");
        if (append) slot = definitions.Length;
        var footer = layout.Sections[group.FooterSection];
        var section = part.WritableSections[footer.FileIndex];
        var objects = footer.Objects.Where(o => o.GridId == null).ToArray();
        long top = objects.Length == 0 ? 0 : objects.Max(o => (long)o.Bounds.Top + o.Bounds.Height) + 60;
        if (top > short.MaxValue) throw new ArgumentException("Move a control upwards to make room for the summary in this footer.");
        var names = layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int n = 1;
        string name;
        do { name = FormattableString.Invariant($"GroupSummary{n++}"); } while (names.Contains(name));
        var placement = new NewControl(part.Scope, group.FooterSection, "Field", name,
            new(0, (int)top, Math.Clamp(layout.WidthTwips, 1, 3600), 240));
        // Crystal's placement spelling is "Avg of" in CarrierScorecard.rpt.
        var prefix = request.Function == "Average" ? "Avg" : request.Function;
        var bytes = section.InsertPayload(part, placement, new(prefix + " of " + source.Source, slot), 2);
        if (append)
        {
            if ((long)bytes.Length + definition.Length > ContentsCodec.MaxPayloadSize)
                throw new InvalidDataException("The summary exceeds the report design size limit.");
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(countOffset), (ushort)((definitions.Length + 1) ^ 0x0101));
            bytes = [..bytes.AsSpan(0, appendOffset), ..definition, ..bytes.AsSpan(appendOffset)];
        }
        return ContentsCodec.Encode(bytes, part.Envelope);
    }
}
