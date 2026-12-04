using System.Buffers.Binary;
using System.Globalization;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

public sealed record DatabasePictureBinding(string Scope, int PictureIndex, string Source);

// The database field handle, the image's natural size in twips and the cache-stream
// ordinals belong to tag 177. Its nested picture header contains the size on the page.
internal sealed record NativeDatabasePicture(string Source, int Slot, int Width, int Height, uint Cache, uint CompressedCache)
{
    internal const string FieldKind = "Database picture";
    internal const int InitialSize = 1440;

    public static NativeDatabasePicture? Read(TslvRecord wrapper) => Read(wrapper, out _, out _);

    private static NativeDatabasePicture? Read(TslvRecord wrapper, out Range handle, out int cacheAt)
    {
        handle = default;
        cacheAt = 0;
        if (wrapper.Tag != 177 || wrapper.Schema != 0x0700 || !NativeDatabaseFields.Nested(wrapper.Data, 174, out var inner)) return null;
        var bytes = wrapper.Data;
        int at = inner.Length + 8;
        if (at > bytes.Length - 4) return null;
        int nameLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
        if (nameLength < 2 || nameLength > bytes.Length - at - 4 || bytes[at + 3 + nameLength] != 0 ||
            wrapper.ReadMutf8String(at, out int size) is not { Length: > 0 } source) return null;
        at += size;
        if (at > bytes.Length - 3 || bytes[at] != 0) return null;
        int slot = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 1));
        handle = (at - size)..(at + 3);
        at += 3;
        if (slot == ushort.MaxValue || !NativeShapeGeometry.TryCoordinate(bytes, ref at, out int width) ||
            !NativeShapeGeometry.TryCoordinate(bytes, ref at, out int height) ||
            bytes.Length - at is not (4 or 10)) return null;
        cacheAt = at;
        uint cache = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
        if (bytes.Length - at == 4) return new(source, slot, width, height, cache, cache);
        return new(source, slot, width, height, cache, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 6)));
    }

    internal static byte[] Rebind(ReportDefinitionPart part, ControlRecord control, NativeDatabaseFields.Field field, int cache)
    {
        var record = part.Records[control.Start];
        if (Read(record, out var handle, out int cacheAt) == null)
            throw new ArgumentException("Choose a supported database picture.");
        var body = (byte[])record.Data.Clone();
        // The saved pixels belong to the previous source. Give this placement an empty
        // cache reference, leaving any shared streams and other placements intact.
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(cacheAt), cache);
        if (body.Length - cacheAt == 10) BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(cacheAt + 6), cache);
        byte[] replacement = NativeControlWriter.Frame(177, [..body.AsSpan(..handle.Start), ..NativeControlWriter.String(field.Source),
            0, ..NativeControlWriter.UInt16(field.Slot), ..body.AsSpan(handle.End..)]);
        byte[]? declaration = field.Declaration == null ? null : NativeControlWriter.DatabaseDeclaration(field.Declaration);
        int start = record.StreamOffset, end = start + 8 + body.Length;
        if ((long)part.Payload.Length - (end - start) + replacement.Length + (declaration?.Length ?? 0) > ContentsCodec.MaxPayloadSize)
            throw new InvalidDataException("The edited report exceeds the supported layout size.");
        byte[] payload = [..part.Payload.AsSpan(0, start), ..replacement, ..part.Payload.AsSpan(end)];
        if (declaration != null) payload = part.DatabaseFields.AppendDeclaration(payload, field.Slot, declaration, start);
        TextRecord.ValidateFrames(payload);
        return ContentsCodec.Encode(payload, part.Envelope);
    }

    public static int UnusedCache(ReportDefinitionPart part, Storage storage)
    {
        var reserved = new HashSet<uint>();
        foreach (var wrapper in part.Records.Where(r => r.Tag == 177))
        {
            var reference = Read(wrapper) ?? throw new ArgumentException("This report has an unrecognized database-picture cache reference.");
            reserved.Add(reference.Cache);
            reserved.Add(reference.CompressedCache);
        }
        foreach (var entry in storage.EnumerateEntries())
        {
            var name = entry.Name;
            int prefix = name.StartsWith("zlibBLOB ", StringComparison.OrdinalIgnoreCase) ? 9 :
                name.StartsWith("BLOB ", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
            if (prefix > 0 && uint.TryParse(name.AsSpan(prefix).TrimEnd("lL"), NumberStyles.None, CultureInfo.InvariantCulture, out uint ordinal))
                reserved.Add(ordinal);
        }
        int result = 1;
        while (reserved.Contains((uint)result)) result++;
        return result;
    }
}
