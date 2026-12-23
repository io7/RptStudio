using System.Buffers.Binary;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record DrawingDestination(string Id, int Section, int BottomTwips)
{
    /// <summary>Extended mode: a line with a width may end in a later section, as a diagonal. Never stored in the file.</summary>
    public bool AllowDiagonalLines { get; init; }
}

// The nested DrawingObject starts with ObjectName (including signed width and height).
// Its tail is a signed section index, two independently narrowing unsigned twips, and a flag.
// The kind word follows the nested record in the wrapper; it is null when the wrapper holds no word.
internal sealed record NativeShapeGeometry(int Section, int Right, int Bottom, int SignedWidth, int SignedHeight,
    int SectionOffset, int RightSize, int BottomSize, int DrawingLength, int? Word = null, bool ExtendedEnd = false)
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
        int? word = wrapper.Data.Length == 8 + drawing.Length + 2
            ? BinaryPrimitives.ReadUInt16BigEndian(wrapper.Data.AsSpan(8 + drawing.Length)) : null;
        // Offset from the start of the outer record's full 8-byte frame, for writes only.
        return new(section, right, bottom, w, h, 16 + start, split - start - 2, pos - split, drawing.Length, word,
            drawing[pos] != 0 || drawing[pos + 1] != 0);
    }

    // SP40 reads a drawing that ends in its own section as follows (R-019 round 3 and the review of
    // f71025b, M1):
    // - a box from its placement to the stored right and bottom, whatever the stored width and height,
    //   with the ends swapped when the bottom lies above the top or the right lies left of the left;
    // - a line by its kind word. Word 1 runs from its placement to the stored right, at its top,
    //   whatever its stored height and bottom (GuideTail200-x3 prints a word-1 guide with no length).
    //   Word 0 runs from its placement by its stored width, whatever its sign, to the stored bottom,
    //   whatever its stored right (M1-Word0WidthVsRight prints header width 600 with right = left + 1000
    //   as 600 twips; L2-GuideTail200-Word0 prints a guide to its stored bottom 200, below a stored height
    //   of 60; R-042's probe V2, V2b and V4 print a width of -800 from the placement to the right).
    // A line with another word (none, 0002 or FFFF) keeps its stored reading when it has both a width
    // and a height. SP40 stores the drawings it saves with positive sizes from the placement.
    internal ObjectBounds? OwnSectionBounds(int left, int top, bool box)
    {
        if (box) return new(Math.Min(left, Right), Math.Min(top, Bottom), Math.Abs(Right - left), Math.Abs(Bottom - top));
        if (Word == 1) return new(Math.Min(left, Right), top, Math.Abs(Right - left), 0);
        if (Word == 0) return new(left, Math.Min(top, Bottom), Math.Abs(SignedWidth), Math.Abs(Bottom - top));
        if (SignedWidth != 0 && SignedHeight != 0) return null;
        return new(Math.Min(left, Right), Math.Min(top, Bottom), Math.Abs(Right - left), Math.Abs(Bottom - top));
    }

    // After the nested drawing record the wrapper holds one word: 0 for a vertical or diagonal line or a
    // line that ends in another section, 1 for a horizontal line, FFFF for a box. SP40 reads a line
    // stored with 1 as horizontal and ends it in its own section at its top, whatever its tail says;
    // RptStudio still reads a word-1 line whose tail names a later section as ending there.
    internal void WriteKind(byte[] payload, TslvRecord wrapper, bool box, bool vertical)
    {
        if (wrapper.Data.Length != 8 + DrawingLength + 2) return;
        int word = Kind(box, vertical);
        int at = wrapper.StreamOffset + 16 + DrawingLength;
        payload[at] = (byte)((word >> 8) ^ wrapper.Tag);
        payload[at + 1] = (byte)(word ^ wrapper.Tag);
    }

    internal static int Kind(bool box, bool vertical)
    {
        if (box) return 0xffff;
        return vertical ? 0 : 1;
    }

    // SP40's designer draws only vertical and horizontal lines, and RAS refuses a line with both a width
    // and a height: "The line object's coordinates are not valid. Only vertical or horizontal lines are
    // supported." SP40 prints a horizontal line whose end lies in another section as a diagonal.
    internal const string StraightLinesOnly = "Only vertical or horizontal lines are supported.";

    internal const string DownwardOnly = "Draw the line from top left to bottom right. Upward diagonals are not supported.";
    internal const string LaterSectionOnly = "Give the diagonal a width, start it in the first section of a main report group header and end it in that group’s footer, below and to the right of its start.";
    internal const string CannotResize = "This line cannot be made diagonal. Insert a new diagonal in the same section.";

    internal static bool Diagonal(int width, int height, bool endsInAnotherSection) =>
        width != 0 && (height != 0 || endsInAnotherSection);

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
