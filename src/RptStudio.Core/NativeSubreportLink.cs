using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

public sealed record SubreportLinkChange(string Id, string Parameter, string? Source, string Action = "Change")
{
    public bool? SelectData { get; init; }
    public string? SelectionField { get; init; }
}
public sealed record SubreportLinkField(string Source, byte Type)
{
    public byte ParameterType => NativeSubreportLink.ParameterType(Type);
    /// <summary>Whether a link from this source can create the parameter that it feeds.</summary>
    public bool CreatesParameter => NativeSubreportLink.NewParameterType(ParameterType) != null;
    internal byte Pool { get; init; }
    internal int Slot { get; init; }
    // A parameter that takes a range. Stored links keep it as a source, and no new link takes it.
    internal bool Range { get; init; }
}
public sealed record SubreportLinkParameter(string Parameter, byte Type)
{
    internal int EngineId { get; init; }
    public bool CanSetSelection { get; init; }
}
public sealed record SubreportFieldLink(string Parameter, string Source, byte Type)
{
    public bool CanRemove { get; init; }
    public bool CanSetSelection { get; init; }
    public bool? SelectData { get; init; }
    public string? SelectionField { get; init; }
    internal int RecordIndex { get; init; }
    // The child field handle that a filtered link stores. It can name a field that no new selection offers.
    internal SubreportLinkField? Selection { get; init; }
}

internal static class NativeSubreportLink
{
    internal sealed record Table(int Start, int End, IReadOnlyList<SubreportFieldLink> Existing, IReadOnlyList<SubreportLinkParameter> Available,
        IReadOnlyList<string> UnlinkedParameters);

    /// <summary>SP40's name for the parameter a link creates: <c>Pm-Table.Column</c>, <c>Pm-@Formula</c> or <c>Pm-?Parameter</c>.</summary>
    internal static string NewParameterName(string source) => "Pm-" + source;

    /// <summary>
    /// The type of the parameter a link can create for a source value, or null. No report with a Currency or Time
    /// parameter that a link created is known, so its stored form is unknown.
    /// </summary>
    internal static string? NewParameterType(byte parameterType) =>
        parameterType switch { 6 => "Number", 8 => "Boolean", 9 => "Date", 11 => "String", 15 => "DateTime", _ => null };

    // Crystal stores an Int32 source field feeding a Number child parameter in the Boyum reports.
    internal static byte ParameterType(byte fieldType) => fieldType == 4 ? (byte)6 : fieldType;

    internal static Dictionary<string, SubreportLinkField> Sources(ReportDefinitionPart part)
    {
        if (part.Children.Count == 0) return new(StringComparer.OrdinalIgnoreCase);
        var database = part.DatabaseFields.Declared.Select(f => new SubreportLinkField(f.Source, f.NativeType!.Type) { Slot = f.Slot });
        return database.Concat(part.ReportFields.LinkSources).GroupBy(f => f.Source, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
    }

    internal static Table? Read(ReportDefinitionPart part, ControlRecord placement, ReportDefinitionPart child,
        IReadOnlyDictionary<string, string> links, HashSet<int> uniqueIds, IReadOnlyDictionary<string, SubreportLinkField> sources)
    {
        if (!part.WritableSections.ContainsKey(placement.Section)) return null;
        var records = part.Records;
        int start = records.FindIndex(placement.Start + 1, placement.End - placement.Start - 1, r => r.Tag == 260);
        if (start < 0 || records[start] is not { Schema: 0x0700, Data.Length: 10 } manager ||
            manager.ParseChildren().FirstOrDefault() is not { Tag: 259, Schema: 0x0700, Data.Length: 2 } count) return null;
        int length = BinaryPrimitives.ReadUInt16BigEndian(count.Data);
        int end = start + length + 1;
        if (length != links.Count || end >= placement.End || records[end] is not { Tag: 261, Schema: 0x0700, Data.Length: 0 } ||
            part.Payload[manager.StreamOffset] != 0xf9 || !manager.Data.AsSpan().SequenceEqual(Frame(259, count.Data))) return null;
        var parameters = child.Records.Where(r => r.Tag == 122).Select(NativeLinkParameter.Read).OfType<NativeLinkParameter>().ToArray();
        var byId = parameters.ToLookup(p => p.Id);
        var scalarNames = child.ReportFields.Choices.Where(f => f.Kind == "Parameter").Select(f => f.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var named = parameters.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
            .Select(g => g.First()).Where(p => uniqueIds.Contains(p.Id) && scalarNames.Contains("?" + p.Name))
            .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var targets = named.Values.Where(p => (p.ScalarType ?? p.PmType).HasValue).ToArray();
        var selection = NativeSubreportSelection.Formula(child);
        var found = new List<SubreportFieldLink>();
        for (int i = start + 1; i < end; i++)
        {
            var r = records[i];
            if (r.Tag != 262) return null;
            if (r.Schema != 0x0700 || part.Payload[r.StreamOffset] != 0xf9 || r.Data.Length < 12) continue;
            string? name = r.ReadMutf8String(2, out int used);
            if (name == null || used < 1 || used > r.Data.Length - 7) continue;
            var tail = r.Data.AsSpan(2 + used);
            // A direct link ends at the flag. A filtered link also carries a child field handle.
            bool direct = tail.Length == 5 && tail[3] == 0 && tail[4] == 1;
            bool filtered = tail.Length == 8 && tail[3] == 0 && tail[4] == 0 && tail[5] is 0 or 1 or 5;
            if (!(direct || filtered)) continue;
            byte pool = tail[0];
            int slot = BinaryPrimitives.ReadUInt16BigEndian(tail[1..]);
            var field = sources.GetValueOrDefault(name);
            if (field == null || field.Pool != pool || field.Slot != slot)
                field = part.ReportFields.LinkedConditions.FirstOrDefault(f => f.Pool == pool && f.Slot == slot && f.Source.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (field == null) continue;
            var matches = byId[BinaryPrimitives.ReadUInt16BigEndian(r.Data)].Take(2).ToArray();
            if (matches.Length != 1 || !links.TryGetValue(matches[0].Name, out var parent) ||
                !string.Equals(parent, name, StringComparison.OrdinalIgnoreCase)) continue;
            string? selectionField = null;
            SubreportLinkField? selected = null;
            if (filtered)
            {
                (pool, slot) = (tail[5], BinaryPrimitives.ReadUInt16BigEndian(tail[6..]));
                selectionField = pool == 0 ? child.DatabaseFields.Declared.FirstOrDefault(f => f.Slot == slot)?.Source
                    : child.ReportFields.LinkSources.Concat(child.ReportFields.LinkedConditions).FirstOrDefault(f => f.Pool == pool && f.Slot == slot)?.Source;
                if (selectionField != null) selected = new(selectionField, field.Type) { Pool = pool, Slot = slot };
            }
            bool canSelect = selection != null && (direct || selectionField != null &&
                NativeSubreportSelection.Find(selection.Text, selectionField, matches[0].Name) != null);
            found.Add(new(matches[0].Name, field.Source, field.Type) { RecordIndex = i, SelectData = filtered, SelectionField = selectionField, Selection = selected,
                CanSetSelection = canSelect,
                CanRemove = (direct || canSelect) && named.TryGetValue(matches[0].Name, out var target) &&
                    (target.StoredType == field.ParameterType || target.HasKnownLinkDefinition && target.PmType == field.ParameterType) });
        }
        var unique = found.GroupBy(link => link.Parameter, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        var fieldTypes = sources.Values.Where(f => !f.Range).Select(f => f.ParameterType).ToHashSet();
        var available = targets.Where(p => length < ushort.MaxValue && !links.ContainsKey(p.Name) && fieldTypes.Contains((p.ScalarType ?? p.PmType)!.Value))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new SubreportLinkParameter(p.Name, (p.ScalarType ?? p.PmType)!.Value) { EngineId = p.Id, CanSetSelection = selection != null }).ToArray();
        // Removing a link leaves the declaration in the child for formulas, other placements and relinking.
        // Its absence here matters even if there is no longer a compatible source to offer in the dialog.
        var unlinked = targets.Where(p => p.HasKnownLinkDefinition && !links.ContainsKey(p.Name)).Select(p => p.Name).ToArray();
        return new(start, end, unique, available, unlinked);
    }

    internal static byte[] Add(ReportDefinitionPart part, Table table, SubreportLinkParameter target, SubreportLinkField field)
    {
        byte[] row = Frame(262, [..UInt16(target.EngineId), ..String(field.Source), field.Pool, ..UInt16(field.Slot), ..UInt16(1)]);
        return Resize(part, table, part.Records[table.End].StreamOffset, 0, row, 1);
    }

    internal static byte[] Remove(ReportDefinitionPart part, Table table, SubreportFieldLink link)
    {
        var record = part.Records[link.RecordIndex];
        return Resize(part, table, record.StreamOffset, 8 + record.Data.Length, [], -1);
    }

    private static byte[] Resize(ReportDefinitionPart part, Table table, int offset, int remove, byte[] insert, int delta)
    {
        var manager = part.Records[table.Start];
        int count = table.End - table.Start - 1 + delta;
        var header = Frame(260, Frame(259, UInt16(count)));
        int afterHeader = manager.StreamOffset + header.Length;
        byte[] payload = [..part.Payload.AsSpan(0, manager.StreamOffset), ..header, ..part.Payload.AsSpan(afterHeader, offset - afterHeader),
            ..insert, ..part.Payload.AsSpan(offset + remove)];
        if (payload.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The subreport link exceeds the report design size limit.");
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }

    internal static byte[] SetSelection(ReportDefinitionPart part, IEnumerable<SubreportFieldLink> links, SubreportLinkField? field)
    {
        using var stream = new MemoryStream();
        int position = 0;
        foreach (var link in links.OrderBy(l => l.RecordIndex))
        {
            var record = part.Records[link.RecordIndex];
            int suffix = link.SelectData == true ? 5 : 2;
            byte[] handle = field == null ? UInt16(1) : [..UInt16(0), field.Pool, ..UInt16(field.Slot)];
            stream.Write(part.Payload.AsSpan(position, record.StreamOffset - position));
            stream.Write(Frame(262, [..record.Data.AsSpan(0, record.Data.Length - suffix), ..handle]));
            position = record.StreamOffset + 8 + record.Data.Length;
        }
        stream.Write(part.Payload.AsSpan(position));
        var payload = stream.ToArray();
        if (payload.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The subreport link exceeds the report design size limit.");
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }

    /// <summary>A field of a subreport that a link in one of its placements selects on: a pool and a slot, without a name.
    /// <see cref="Link"/> is the link's record in the design of the placement.</summary>
    internal sealed record StoredSelection(ReportDefinitionPart Owner, TslvRecord Link, byte Pool, int Slot);

    internal static IEnumerable<StoredSelection> Selections(ReportDefinitionPart child, ReportDefinitionPart? root)
    {
        if (child.Scope.Length == 0 || root == null) yield break;
        foreach (var owner in root.Parts())
            foreach (var placement in owner.Controls)
            {
                if (placement.Subdocument is not int sub || owner.Scope + "/" + sub != child.Scope) continue;
                for (int i = placement.Start + 1; i < placement.End; i++)
                {
                    var r = owner.Records[i];
                    if (r.Tag != 262 || r.Data.Length < 11 || r.ReadMutf8String(2, out int used) == null ||
                        used < 1 || r.Data.Length != 2 + used + 8) continue;
                    var tail = r.Data.AsSpan(2 + used);
                    if (tail[3] == 0 && tail[4] == 0) yield return new(owner, r, tail[5], BinaryPrimitives.ReadUInt16BigEndian(tail[6..]));
                }
            }
    }

    /// <summary>The design of the placements with these links at another slot of the subreport's fields. No record changes its length.</summary>
    internal static byte[] MoveSelections(ReportDefinitionPart owner, IEnumerable<StoredSelection> links, Func<int, int> slot)
    {
        byte[] payload = (byte[])owner.Payload.Clone();
        foreach (var link in links)
        {
            int end = NativeFieldPool.EndOf(owner.Records, link.Link), moved = slot(link.Slot);
            payload[end - 2] = (byte)(moved >> 8 ^ 262);
            payload[end - 1] = (byte)(moved ^ 262);
        }
        return ContentsCodec.Encode(payload, owner.Envelope);
    }

    internal static byte[] Replace(ReportDefinitionPart part, SubreportFieldLink link, SubreportLinkField field)
    {
        var record = part.Records[link.RecordIndex];
        record.ReadMutf8String(2, out int used);
        var name = String(field.Source);
        byte[] body = [..record.Data.AsSpan(0, 2), ..name, ..record.Data.AsSpan(2 + used)];
        body[2 + name.Length] = field.Pool;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(3 + name.Length), checked((ushort)field.Slot));
        var replacement = Frame(262, body);
        int start = record.StreamOffset;
        byte[] payload = [..part.Payload.AsSpan(0, start), ..replacement, ..part.Payload.AsSpan(start + 8 + record.Data.Length)];
        if (payload.Length > ContentsCodec.MaxPayloadSize) throw new InvalidDataException("The subreport link exceeds the report design size limit.");
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }
}
