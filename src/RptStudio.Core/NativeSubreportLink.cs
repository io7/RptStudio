using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public sealed record SubreportLinkChange(string Id, string Parameter, string Source);
public sealed record SubreportLinkField(string Source, byte Type);
public sealed record SubreportFieldLink(string Parameter, string Source, byte Type)
{
    internal int RecordIndex { get; init; }
}

internal static class NativeSubreportLink
{
    internal static IReadOnlyList<SubreportFieldLink>? Read(ReportDefinitionPart part, ControlRecord placement,
        ReportDefinitionPart child, IReadOnlyDictionary<string, string> links)
    {
        if (links.Count == 0 || !part.WritableSections.ContainsKey(placement.Section)) return null;
        var records = part.Records;
        int start = records.FindIndex(placement.Start + 1, placement.End - placement.Start - 1, r => r.Tag == 260);
        if (start < 0 || records[start] is not { Schema: 0x0700, Data.Length: 10 } manager ||
            manager.ParseChildren().FirstOrDefault() is not { Tag: 259, Schema: 0x0700, Data.Length: 2 } count) return null;
        int length = BinaryPrimitives.ReadUInt16BigEndian(count.Data);
        int end = start + length + 1;
        if (length != links.Count || end >= placement.End || records[end] is not { Tag: 261, Data.Length: 0 }) return null;
        var parameters = child.Records.Where(r => r.Tag == 122).Select(Parameter).OfType<(int Id, string Name)>().ToLookup(p => p.Id);
        var found = new List<SubreportFieldLink>();
        for (int i = start + 1; i < end; i++)
        {
            var r = records[i];
            if (r.Tag != 262) return null;
            if (r.Schema != 0x0700 || part.Payload[r.StreamOffset] != 0xf9 || r.Data.Length < 12) continue;
            string? name = r.ReadMutf8String(2, out int used);
            if (name == null || used < 1 || used > r.Data.Length - 7) continue;
            var tail = r.Data.AsSpan(2 + used);
            // Kind zero references a database field. A zero flag adds a child field handle,
            // while a direct link to the child parameter ends at the flag.
            bool direct = tail.Length == 5 && tail[3] == 0 && tail[4] == 1;
            bool filtered = tail.Length == 8 && tail[3] == 0 && tail[4] == 0 && tail[5] is 0 or 1 or 5;
            if (tail[0] != 0 || !(direct || filtered)) continue;
            var field = part.DatabaseFields.FindDeclared(name);
            if (field?.NativeType == null || field.Slot != BinaryPrimitives.ReadUInt16BigEndian(tail[1..])) continue;
            var matches = parameters[BinaryPrimitives.ReadUInt16BigEndian(r.Data)].Take(2).ToArray();
            if (matches.Length != 1 || !links.TryGetValue(matches[0].Name, out var parent) ||
                !string.Equals(parent, name, StringComparison.OrdinalIgnoreCase)) continue;
            found.Add(new(matches[0].Name, field.Source, field.NativeType.Type) { RecordIndex = i });
        }
        var unique = found.GroupBy(link => link.Parameter, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        return unique.Length > 0 ? unique : null;
    }

    private static (int Id, string Name)? Parameter(TslvRecord record)
    {
        if (record.ParseChildren().FirstOrDefault() is not { Tag: 113 } header ||
            header.ReadMutf8String(0, out _) is not { Length: > 0 } name || record.Data.Length < header.Data.Length + 10) return null;
        return (BinaryPrimitives.ReadUInt16BigEndian(record.Data.AsSpan(8 + header.Data.Length)), name.TrimStart('?'));
    }

    internal static byte[] Replace(ReportDefinitionPart part, SubreportFieldLink link, NativeDatabaseFields.Field field)
    {
        var record = part.Records[link.RecordIndex];
        record.ReadMutf8String(2, out int used);
        var name = String(field.Source);
        byte[] body = [..record.Data.AsSpan(0, 2), ..name, ..record.Data.AsSpan(2 + used)];
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(3 + name.Length), checked((ushort)field.Slot));
        var replacement = Frame(262, body);
        int start = record.StreamOffset;
        byte[] payload = [..part.Payload.AsSpan(0, start), ..replacement, ..part.Payload.AsSpan(start + 8 + record.Data.Length)];
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
