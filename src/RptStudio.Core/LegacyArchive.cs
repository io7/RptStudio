using System.Buffers.Binary;
using System.Text;
using OpenMcdf;

namespace RptStudio.Core;

public sealed record LegacyArchive(IReadOnlyList<string> DeclaredControls)
{
    // Pre-Unicode MFC archive header, including the serialized root class declaration.
    private static readonly byte[] Header = [1,5,5,0,0,0,0,0,0,255,255,0,0,18,0, .. "RDReportDefinition"u8];

    internal static LegacyArchive? Read(Storage root)
    {
        if (!root.TryOpenStream("Contents", out var contents)) return null;
        using (contents)
        {
            if (contents.Length < Header.Length || contents.Length > ReportDocument.MaxFileSize) return null;
            Span<byte> prefix = stackalloc byte[Header.Length];
            contents.ReadExactly(prefix);
            if (!prefix.SequenceEqual(Header)) return null;
            var bytes = new byte[(int)(contents.Length - Header.Length)];
            contents.ReadExactly(bytes);
            var names = new SortedSet<string>(StringComparer.Ordinal);
            ReadOnlySpan<byte> tail = bytes;
            while (tail.Length >= 6)
            {
                int at = tail.IndexOf((byte)255);
                if (at < 0 || tail.Length - at < 6) break;
                var record = tail[at..];
                tail = record[1..];
                if (record[1] != 255) continue;
                int size = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
                if (size is < 8 or > 64 || size > record.Length - 6) continue;
                var name = record.Slice(6, size);
                if (!name.StartsWith("RD"u8) || !(name.EndsWith("Object"u8) || name.EndsWith("ObjectInCrossTab"u8))) continue;
                string className = Encoding.ASCII.GetString(name);
                if (className.All(char.IsAsciiLetter)) names.Add(className);
                tail = record[(6 + size)..];
            }
            return new(names.ToArray());
        }
    }
}
