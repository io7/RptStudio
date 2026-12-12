using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// Each embedded design can have several placements. These switches belong to the placement.
internal sealed record NativeSubreportFormat(TslvRecord Wrapper, int DemandOffset, int? BlankOffset, NativeSubreportFormat.Reference? Caption, NativeSubreportFormat.Reference? TabCaption)
{
    internal bool CanGrow { get; init; }
    internal bool FixedHeight { get; init; }

    internal static bool HasStaticCanGrow(FormatProperties.Block block) =>
        block.Cells.ElementAtOrDefault(5)?.Value is "0" or "1" &&
        block.Slots.ElementAtOrDefault(5) is { Name.Length: 0, Ordinal: -1 };

    internal bool OnDemand => Wrapper.ReadInt16BE(DemandOffset) == 1;
    internal bool? SuppressBlank => BlankOffset is int offset ? Wrapper.ReadInt16BE(offset) == 1 : null;

    internal static NativeSubreportFormat? Read(ReportDefinitionPart part, ControlRecord control)
    {
        var record = part.Records[control.Start];
        if (record.Tag != 163 || record.Schema != 0x700 || part.Payload[record.StreamOffset] != 0xf8 ||
            !NativeDatabaseFields.Nested(record.Data, 158, out var header)) return null;
        int slot = 8 + header.Length;
        if (record.Data.Length - slot < 8 || control.Subdocument != record.ReadInt32BE(slot) ||
            record.ReadInt16BE(slot + 4) > 1 || record.ReadInt16BE(slot + 6) > 1) return null;

        // Two variable-length field references separate On Demand from the optional
        // Suppress Blank word. A truncated reference or an unfamiliar tail has no writable blank flag.
        int cursor = slot + 8;
        var caption = ReadReference(record, ref cursor);
        var tab = caption == null ? null : ReadReference(record, ref cursor);
        int? blank = tab != null && record.Data.Length - cursor == 2 && record.ReadInt16BE(cursor) <= 1 ? cursor : null;
        var common = part.Records.Skip(control.Start + 1).Take(control.End - control.Start - 1).FirstOrDefault(r => r.Tag == 253);
        var block = common == null ? null : FormatProperties.Block.Read(part, common);
        bool grows = block?.Cells.ElementAtOrDefault(5)?.Value == "1";
        return new(record, slot + 6, blank, caption, tab)
        {
            CanGrow = grows,
            FixedHeight = !grows && block != null && HasStaticCanGrow(block)
        };
    }

    internal sealed record Reference(int Start, int End, string Name, int Pool, int Ordinal)
    {
        internal bool Empty => Name.Length == 0 && Pool == 0 && Ordinal == ushort.MaxValue;
        internal NativeFormula? Resolve(ReportDefinitionPart part) => Pool == 1 &&
            part.Formulas.ElementAtOrDefault(Ordinal) is { } found &&
            Name.Equals("@" + found.Name, StringComparison.OrdinalIgnoreCase) ? found : null;
    }

    private static Reference? ReadReference(TslvRecord record, ref int cursor)
    {
        int start = cursor, remaining = record.Data.Length - cursor;
        if (remaining < 7) return null;
        int size = record.ReadInt32BE(cursor);
        if (size < 0 || size > remaining - 7 || size > 0 && record.Data[cursor + 3 + size] != 0) return null;
        string name = record.ReadMutf8String(cursor, out _) ?? "";
        cursor += 4 + size;
        int pool = record.ReadOrdinal(ref cursor);
        if (pool < 0 || record.Data.Length - cursor < 2) return null;
        int ordinal = record.ReadInt16BE(cursor);
        cursor += 2;
        return new(start, cursor, name, pool, ordinal);
    }

    internal static IEnumerable<int> ReferencedFormulas(TslvRecord record)
    {
        if (record.Tag != 163 || record.Schema != 0x700 || !NativeDatabaseFields.Nested(record.Data, 158, out var header)) yield break;
        int cursor = 8 + header.Length + 8;
        for (int i = 0; i < 2; i++)
        {
            if (ReadReference(record, ref cursor) is not { } reference) yield break;
            if (reference.Pool == 1 && reference.Ordinal != ushort.MaxValue) yield return reference.Ordinal;
        }
    }

    internal byte[] WithReference(ReportDefinitionPart part, Reference site, string name, int ordinal)
    {
        byte[] link = FormatProperties.HookBytes(name, ordinal);
        byte[] wrapper = Frame(163, [..Wrapper.Data.AsSpan(0, site.Start), ..link, ..Wrapper.Data.AsSpan(site.End)]);
        byte[] payload = [..part.Payload.AsSpan(0, Wrapper.StreamOffset), ..wrapper,
            ..part.Payload.AsSpan(Wrapper.StreamOffset + 8 + Wrapper.Data.Length)];
        return ContentsCodec.Encode(payload, part.Envelope);
    }

    internal byte[] Write(ReportDefinitionPart part, bool? onDemand, bool? suppressBlank)
    {
        byte[] bytes = (byte[])part.Payload.Clone();
        // Both are validated BE words in the top-level tag-163 XOR scope.
        if (onDemand is bool demand) bytes[Wrapper.StreamOffset + 9 + DemandOffset] = (byte)(163 ^ (demand ? 1 : 0));
        if (suppressBlank is bool blank)
        {
            int offset = BlankOffset ?? throw new ArgumentException("The subreport has no writable blank flag.");
            bytes[Wrapper.StreamOffset + 9 + offset] = (byte)(163 ^ (blank ? 1 : 0));
        }
        return ContentsCodec.Encode(bytes, part.Envelope);
    }
}
