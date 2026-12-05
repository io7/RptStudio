using Majorsilence.Crystal.Parser.Chunks;
using static RptStudio.Core.NativeControlWriter;

namespace RptStudio.Core;

// The placement name is in the first child at every level. Each enclosing record
// has its own length and XOR mask. Bytes after that child belong to the object.
internal sealed record NativeObjectName(string Value, int Prefix, int StoredSize)
{
    internal static ReadOnlySpan<byte> Children(int tag) => tag switch
    {
        159 or 163 or 165 => [158],
        161 => [159, 158], 167 => [165, 158],
        170 or 172 => [169, 158], 175 or 177 => [174, 158],
        180 or 182 => [179, 174, 158], 185 or 353 => [184, 158],
        _ => []
    };

    internal static NativeObjectName? Read(TslvRecord header)
    {
        byte[] data = header.Data;
        int offset = 8;
        for (int i = 0; i < 4; i++)
            if (!NativeShapeGeometry.TryCoordinate(data, ref offset, out _)) return null;
        if (data.Length - offset < 4) return null;
        int size = header.ReadInt32BE(offset);
        if (size < 0 || size > data.Length - offset - 4) return null;
        if (size == 0) return new("", offset, 4);
        string name = header.ReadMutf8String(offset, out _) ?? "";
        return TextRecord.IsSupported(name) && data.AsSpan(offset, 4 + size).SequenceEqual(String(name))
            ? new(name, offset, 4 + size) : null;
    }

    private byte[] WithName(int tag, byte[] data, ReadOnlySpan<byte> children, byte[] name)
    {
        if (children.IsEmpty)
            return Frame(tag, [..data.AsSpan(0, Prefix), ..name, ..data.AsSpan(Prefix + StoredSize)]);
        byte childTag = children[0];
        if (!NativeDatabaseFields.Nested(data, childTag, out var child))
            throw new InvalidDataException("The object name record is incomplete.");
        return Frame(tag, [..WithName(childTag, child, children[1..], name), ..data.AsSpan(8 + child.Length)]);
    }

    internal byte[] Rename(ReportDefinitionPart part, int start, string name, bool field)
    {
        var wrapper = part.Records[start];
        byte[] text = String(name);
        var replacements = new SortedDictionary<int, byte[]> { [start] = WithName(wrapper.Tag, wrapper.Data, Children(wrapper.Tag), text) };
        // A field heading points at the placed field by object name. Its printed caption
        // and the field's actual database or formula binding are independent strings.
        if (field && Value.Length > 0)
        {
            var headings = part.Controls.Where(c => c.Kind == "Field heading" && string.Equals(c.Reference, Value, StringComparison.OrdinalIgnoreCase));
            foreach (var heading in headings)
            {
                if (part.Controls.Any(c => c.Start != start && c.Kind == "Field" && string.Equals(c.Name, Value, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("This field name identifies more than one field for the same heading.");
                for (int i = heading.Start + 1; i < heading.End; i++)
                {
                    var link = part.Records[i];
                    if (link.Tag != 358 || !string.Equals(link.ReadMutf8String(0, out _), Value, StringComparison.OrdinalIgnoreCase)) continue;
                    if (link.Schema != 0x700 || TextRecord.AtString(part.Payload, link, 0, "") is not { } stored)
                        throw new ArgumentException("The linked field heading cannot be renamed in this report.");
                    replacements[i] = Frame(358, [..text, ..link.Data.AsSpan(4 + stored.StringSize)]);
                }
            }
        }
        using var output = new MemoryStream();
        int from = 0;
        foreach (var (index, frame) in replacements)
        {
            var old = part.Records[index];
            output.Write(part.Payload.AsSpan(from, old.StreamOffset - from));
            output.Write(frame);
            from = old.StreamOffset + 8 + old.Data.Length;
        }
        output.Write(part.Payload.AsSpan(from));
        byte[] bytes = output.ToArray();
        TextRecord.ValidateFrames(bytes);
        return ContentsCodec.Encode(bytes, part.Envelope);
    }
}
