using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record DrawingStyle(int Pattern, int WidthTwips, string Color, string? Fill)
{
    internal DrawingStyle Validate(bool box)
    {
        if (Pattern is < 0 or > 4 || WidthTwips < 0)
            throw new ArgumentException("Choose a supported line pattern and a nonnegative width in twips.");
        if (!IsColor(Color) || (Fill != null && (!box || !IsColor(Fill))))
            throw new ArgumentException("Use #RRGGBB for drawing colors. Only boxes have a fill.");
        return this with { Color = Color.ToUpperInvariant(), Fill = Fill?.ToUpperInvariant() };
    }

    internal DrawingStyle ForDiagonal() => Pattern switch
    {
        1 => this,
        3 or 4 => this with { WidthTwips = 0 },
        _ => throw new ArgumentException("Choose Single, Dashed or Dotted for a diagonal line.")
    };

    private static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

// Tag 237 owns the border settings. Write only the known attributes in its tag-236 child.
// Conditional formula hooks and the drawing-type marker follow these bytes.
// A box repeats its pattern in all four edges. A line keeps it in one edge: SP40 writes and reads
// the left edge for a vertical or diagonal line and the top edge for a horizontal line. Earlier RptStudio
// versions wrote the top edge for every line. A style edit keeps the edge in use; a geometry edit
// moves the pattern to the edge for the line's orientation.
internal sealed record NativeDrawingStyle(int Offset, bool Box, DrawingStyle Original, int Edge = 2)
{
    private const byte Mask = 237 ^ 236;

    // A line's pattern as Read takes it: the left edge's, else the top edge's. The print reads a line by
    // this rule too (PrintLinePatterns, NativeShapeModel), so the designer and the print agree.
    internal static byte LinePattern(byte left, byte top) => left != 0 ? left : top;

    internal static NativeDrawingStyle? Read(byte[] payload, TslvRecord border, bool box, bool vertical = false)
    {
        if (payload[border.StreamOffset] != 0xf8 || border.Schema != 0x700 ||
            !NativeDatabaseFields.Nested(border.Data, 236, out var data) || data.Length < 22) return null;
        int edge = 2;
        if (!box && (data[0] != 0 || (data[2] == 0 && vertical))) edge = 0;
        int pattern = data[edge];
        if (pattern > 4 || (box ? data[0] != pattern || data[1] != pattern || data[3] != pattern :
            data[2 - edge] != 0 || data[1] != 0 || data[3] != 0)) return null;
        int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(18));
        if (width < 0) return null;

        string? ColorAt(int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)) == uint.MaxValue
            ? null : $"#{data[at + 3]:X2}{data[at + 2]:X2}{data[at + 1]:X2}";
        return new(border.StreamOffset + 16, box, new(pattern, width, ColorAt(10) ?? "#000000", box ? ColorAt(14) : null), edge);
    }

    // Put a line's pattern in the edge for its orientation, after a geometry edit.
    internal void MoveLineEdge(byte[] payload, bool vertical)
    {
        if (Box) return;
        int pattern = (payload[Offset] ^ Mask) | (payload[Offset + 2] ^ Mask);
        payload[Offset] = (byte)((vertical ? pattern : 0) ^ Mask);
        payload[Offset + 2] = (byte)((vertical ? 0 : pattern) ^ Mask);
    }

    internal void Write(byte[] payload, DrawingStyle style)
    {
        Span<byte> data = stackalloc byte[22];
        for (int i = 0; i < data.Length; i++) data[i] = (byte)(payload[Offset + i] ^ Mask);
        if (style.Pattern != Original.Pattern)
        {
            data[Edge] = (byte)style.Pattern;
            if (Box) data[0] = data[1] = data[3] = data[2];
        }
        BinaryPrimitives.WriteInt32BigEndian(data[18..], style.WidthTwips);
        if (style.Color != Original.Color) WriteColor(data[10..14], style.Color);
        if (style.Fill != Original.Fill) WriteColor(data[14..18], style.Fill);
        for (int i = 0; i < data.Length; i++) payload[Offset + i] = (byte)(data[i] ^ Mask);
    }

    private static void WriteColor(Span<byte> field, string? color)
    {
        if (color == null) { field.Fill(0xff); return; }
        byte[] rgb = Convert.FromHexString(color.AsSpan(1));
        // An all-FF color means transparent. Select the zero flag when giving it a color
        // or storing opaque white. Other edits preserve the original flag.
        if (BinaryPrimitives.ReadUInt32BigEndian(field) == uint.MaxValue || color == "#FFFFFF") field[0] = 0;
        field[1] = rgb[2];
        field[2] = rgb[1];
        field[3] = rgb[0];
    }
}
