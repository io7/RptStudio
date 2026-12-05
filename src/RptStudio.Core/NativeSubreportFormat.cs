using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Each embedded design can have several placements. These switches belong to the placement.
internal sealed record NativeSubreportFormat(TslvRecord Wrapper, int DemandOffset, int? BlankOffset)
{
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
        int? blank = SkipReference(record, ref cursor) && SkipReference(record, ref cursor) &&
            record.Data.Length - cursor == 2 && record.ReadInt16BE(cursor) <= 1 ? cursor : null;
        return new(record, slot + 6, blank);
    }

    private static bool SkipReference(TslvRecord record, ref int cursor)
    {
        int remaining = record.Data.Length - cursor;
        if (remaining < 7) return false;
        int size = record.ReadInt32BE(cursor);
        if (size < 0 || size > remaining - 7 || size > 0 && record.Data[cursor + 3 + size] != 0) return false;
        cursor += 4 + size;
        if (record.ReadOrdinal(ref cursor) < 0 || record.Data.Length - cursor < 2) return false;
        cursor += 2;
        return true;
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
