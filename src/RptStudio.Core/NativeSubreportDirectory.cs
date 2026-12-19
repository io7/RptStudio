using System.Buffers.Binary;
using System.Security.Cryptography;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// Crystal enumerates embedded definitions from the document header. Placements refer
// to those storage numbers independently, and several placements can use one number.
internal sealed class NativeSubreportDirectory(TslvRecord root, int bodyAt, int bodyLength, int[] slots)
{
    internal IReadOnlyList<int> Slots => slots;
    internal SavedReportClock Modification => new(root.ReadInt32BE(bodyAt), root.ReadInt32BE(bodyAt + 4));

    internal SavedReportClock? FixedPrintClock
    {
        get
        {
            // The eight-byte date/time precedes the Current/Other flag. Current can retain
            // the previous date and time, so only the flag selects the stored clock.
            int at = bodyAt - 24;
            return root.ReadInt16BE(at + 8) == 1 ? new(root.ReadInt32BE(at), root.ReadInt32BE(at + 4)) : null;
        }
    }

    // ValidateFrames requires an eight-byte f8 64 07 00 header for this first record.
    private int ClockOffset => 8 + bodyAt;

    internal bool SameDesign(byte[] current, NativeSubreportDirectory previous, byte[] saved) =>
        ClockOffset == previous.ClockOffset && current.AsSpan(0, ClockOffset).SequenceEqual(saved.AsSpan(0, previous.ClockOffset)) &&
        current.AsSpan(ClockOffset + 8).SequenceEqual(saved.AsSpan(previous.ClockOffset + 8));

    // An unsaved new child has no corresponding stream in the previous file.
    internal string NewChildDesign(byte[] payload, byte[]? promptManager = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(payload.AsSpan(0, ClockOffset));
        hash.AppendData(payload.AsSpan(ClockOffset + 8));
        if (promptManager != null)
        {
            hash.AppendData([(byte)1]);
            hash.AppendData(promptManager);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal bool MatchesNewChildDesign(string design, byte[] payload, byte[]? promptManager)
    {
        if (design == NewChildDesign(payload, promptManager)) return true;
        // Backups from earlier editors tracked only the Contents stream.
        return promptManager != null && design == NewChildDesign(payload);
    }

    internal byte[] SetModification(byte[] payload, SavedReportClock value) => SetClock(payload, ClockOffset, value);

    internal byte[] SetPrintClock(byte[] payload, SavedReportClock? value) =>
        SetClock(payload, ClockOffset - 24, value ?? new(-1, -1), value == null ? (short)0 : (short)1);

    private static byte[] SetClock(byte[] payload, int offset, SavedReportClock value, short? printMode = null)
    {
        byte[] updated = (byte[])payload.Clone();
        var bytes = updated.AsSpan(offset, printMode.HasValue ? 10 : 8);
        BinaryPrimitives.WriteInt32BigEndian(bytes, value.Day);
        BinaryPrimitives.WriteInt32BigEndian(bytes[4..], value.Seconds);
        if (printMode is short mode) BinaryPrimitives.WriteInt16BigEndian(bytes[8..], mode);
        for (int i = 0; i < bytes.Length; i++) bytes[i] ^= 100;
        return updated;
    }

    internal static NativeSubreportDirectory? Read(TslvRecord? root)
    {
        if (root is not { Tag: 100, Schema: 0x700 }) return null;
        int nameLength = root.ReadInt32BE(7); // Modified UTF-8 length includes its terminator.
        if (nameLength < 1 || nameLength > root.Data.Length - 12) return null;
        int options = 11 + nameLength;
        // The variable-width enum, two timestamps and four words precede the document body.
        int frame = options + (root.Data[options] < 0x80 ? 1 : 2) + 16;
        if (frame > root.Data.Length - 26 || !root.Data.AsSpan(frame, 4).SequenceEqual(new byte[] { 0xf8, 0, 7, 0 })) return null;
        int length = root.ReadInt32BE(frame + 4), body = frame + 8;
        int count = BinaryPrimitives.ReadUInt16BigEndian(root.Data.AsSpan(body + 12));
        if (length != 18 + count * 4 || length > root.Data.Length - body) return null;
        var slots = new int[count];
        for (int i = 0; i < count; i++) slots[i] = root.ReadInt32BE(body + 14 + i * 4);
        return new(root, body, length, slots);
    }

    internal static NativeSubreportDirectory For(ReportDefinitionPart part) =>
        Read(part.Records[0]) ?? throw new ArgumentException("This report has no writable subreport directory.");

    internal byte[] Add(byte[] payload, int slot) =>
        slots.Contains(slot) ? payload : Write(payload, [..slots, slot]);

    internal byte[] Remove(byte[] payload, int slot) =>
        slots.Contains(slot) ? Write(payload, slots.Where(s => s != slot).ToArray()) : payload;

    private byte[] Write(byte[] payload, int[] selected)
    {
        if (selected.Length > ushort.MaxValue) throw new ArgumentException("This report's subreport directory is full.");
        var ids = new byte[selected.Length * 4];
        for (int i = 0; i < selected.Length; i++) BinaryPrimitives.WriteInt32BigEndian(ids.AsSpan(i * 4), selected[i]);
        var body = Frame(0, [..root.Data.AsSpan(bodyAt, 12), ..UInt16(selected.Length), ..ids,
            ..root.Data.AsSpan(bodyAt + bodyLength - 4, 4)]);
        var updated = Frame(100, [..root.Data.AsSpan(0, bodyAt - 8), ..body, ..root.Data.AsSpan(bodyAt + bodyLength)]);
        return [..updated, ..payload.AsSpan(8 + root.Data.Length)];
    }

    internal static byte[]? RepairPrevious(Storage storage, byte[] payload, List<TslvRecord> records)
    {
        if (records.Count == 0 || Read(records[0]) is not { } directory) return null;
        var registered = directory.Slots.ToList();
        using var output = new MemoryStream();
        int copied = 0;
        for (int i = 0; i + 4 < records.Count; i++)
        {
            // Earlier RptStudio insertions wrote a complete placement up to the border,
            // followed immediately by the link table, omitting its caption font.
            var placement = records[i];
            if (placement is not { Tag: 163, Schema: 0x700 } || records[i + 1].Tag != 190 ||
                records[i + 2].Tag != 253 || records[i + 3].Tag != 237 || records[i + 4].Tag != 260) continue;
            var header = placement.ParseChildren().FirstOrDefault();
            if (header?.Tag != 158 || header.Data.Length > placement.Data.Length - 12) continue;
            int slot = placement.ReadInt32BE(8 + header.Data.Length);
            if (slot < 1 || !storage.TryOpenStorage(FormattableString.Invariant($"Subdocument {slot}"), out _)) continue;
            int at = records[i + 4].StreamOffset;
            output.Write(payload.AsSpan(copied, at - copied));
            output.Write(SubreportFont);
            copied = at;
            if (!registered.Contains(slot)) registered.Add(slot);
        }
        if (copied == 0) return null;
        output.Write(payload.AsSpan(copied));
        var repaired = output.ToArray();
        return registered.Count == directory.Slots.Count ? repaired : directory.Write(repaired, registered.ToArray());
    }
}
