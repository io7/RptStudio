using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record DrawingDestination(string Id, int Section, int BottomTwips);

// The nested DrawingObject starts with ObjectName (including signed width and height).
// Its tail is a signed section index, two independently narrowing unsigned twips, and a flag.
internal sealed record NativeShapeGeometry(int Section, int Right, int Bottom, int SignedWidth, int SignedHeight,
    int SectionOffset, int RightSize, int BottomSize, int DrawingLength)
{
    internal static NativeShapeGeometry? Read(TslvRecord wrapper)
    {
        if (wrapper.Tag is not (170 or 172) || wrapper.Schema != 0x700 ||
            !NativeDatabaseFields.Nested(wrapper.Data, 169, out var drawing) ||
            !NativeDatabaseFields.Nested(drawing, 158, out var name) || name.Length < 20) return null;
        int start = 8 + name.Length;
        if (start > drawing.Length - 8) return null;
        int section = BinaryPrimitives.ReadInt16BigEndian(drawing.AsSpan(start));
        int pos = start + 2;
        if (!TryCoordinate(drawing, ref pos, out int right)) return null;
        int split = pos;
        if (!TryCoordinate(drawing, ref pos, out int bottom) || pos + 2 != drawing.Length) return null;
        int w = BinaryPrimitives.ReadInt32BigEndian(name), h = BinaryPrimitives.ReadInt32BigEndian(name.AsSpan(4));
        if (w == int.MinValue || h == int.MinValue) return null;
        // Offset from the start of the outer record's full 8-byte frame, for writes only.
        return new(section, right, bottom, w, h, 16 + start, split - start - 2, pos - split, drawing.Length);
    }

    internal static bool TryCoordinate(byte[] data, ref int pos, out int value)
    {
        value = 0;
        if (pos < 0 || pos > data.Length - 2) return false;
        int size = data[pos] < 0x80 ? 2 : 4;
        if (pos > data.Length - size) return false;
        value = size == 2 ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos)) :
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos)) & int.MaxValue;
        pos += size;
        return true;
    }

    internal static byte[] Coordinate(int value, bool keepWide = false)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        return value <= short.MaxValue && !keepWide ? NativeControlWriter.UInt16(value) :
            NativeControlWriter.Int32(value | int.MinValue);
    }

    // The common bounds header has already been updated in payload. Keep the native strings,
    // format extensions and frame flags verbatim. An explicit destination changes the section index. A coordinate may grow or
    // shrink by two bytes; in that case both enclosing record lengths change as well.
    internal byte[]? Move(byte[] payload, TslvRecord wrapper, long right, long bottom, int? endSection = null)
    {
        if (right < 0 || right > int.MaxValue || bottom < 0 || bottom > int.MaxValue)
            throw new ArgumentException("The shape endpoint must be between 0 and 2,147,483,647 twips.");
        byte mask = (byte)(wrapper.Tag ^ 169);
        if (endSection is int section && section != Section)
        {
            int atSection = wrapper.StreamOffset + SectionOffset;
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(atSection), (ushort)(section ^ (mask * 0x0101)));
        }
        if (right == Right && bottom == Bottom) return null;
        byte[] coords = [..Coordinate((int)right, right == Right && RightSize == 4),
                         ..Coordinate((int)bottom, bottom == Bottom && BottomSize == 4)];
        for (int i = 0; i < coords.Length; i++) coords[i] ^= mask;
        int at = wrapper.StreamOffset + SectionOffset + 2, oldSize = RightSize + BottomSize;
        int delta = coords.Length - oldSize;
        if (delta == 0)
        {
            coords.CopyTo(payload, at);
            return null;
        }
        byte[] frame = [..payload.AsSpan(wrapper.StreamOffset, SectionOffset + 2), ..coords,
            ..payload.AsSpan(at + oldSize, wrapper.Data.Length + 8 - SectionOffset - 2 - oldSize)];
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), wrapper.Data.Length + delta);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12), DrawingLength + delta);
        for (int i = 12; i < 16; i++) frame[i] ^= (byte)wrapper.Tag;
        return frame;
    }
}
