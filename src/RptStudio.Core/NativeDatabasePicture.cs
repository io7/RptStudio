using System.Buffers.Binary;
using System.Globalization;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;

namespace RptStudio.Core;

// The database field handle, the image's natural size in twips and the cache-stream
// ordinals belong to tag 177. Its nested picture header contains the size on the page.
internal sealed record NativeDatabasePicture(string Source, int Slot, int Width, int Height, uint Cache, uint CompressedCache)
{
    internal const string FieldKind = "Database picture";
    internal const int InitialSize = 1440;

    public static NativeDatabasePicture? Read(TslvRecord wrapper)
    {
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
        at += 3;
        if (slot == ushort.MaxValue || !NativeShapeGeometry.TryCoordinate(bytes, ref at, out int width) ||
            !NativeShapeGeometry.TryCoordinate(bytes, ref at, out int height) ||
            bytes.Length - at is not (4 or 10)) return null;
        uint cache = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
        if (bytes.Length - at == 4) return new(source, slot, width, height, cache, cache);
        return new(source, slot, width, height, cache, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 6)));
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
