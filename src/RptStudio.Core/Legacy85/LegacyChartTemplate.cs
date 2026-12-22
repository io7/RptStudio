using System.Buffers.Binary;
using System.Text;

namespace RptStudio.Core.Legacy85;

// The drawing template of a chart. Version 8.5 stores one fixed structure
// ("TDIGRAPH"); Schema-7 reports store a list of records ("TIFFGRAPH"). Only the
// graph type is read from the old structure. The new list is written from the
// values below and holds the default appearance of a bar chart, not a
// translation of every old drawing option.
internal static class LegacyChartTemplate
{
    internal const int MaxSize = 1 << 20;
    private const int HeaderSize = 0x100;
    private const int VerticalBars = 18;

    // Series colours Crystal draws by default, in order.
    private static readonly int[] Palette =
    [
        0x3A6598, 0xEFA252, 0x009470, 0xDD581F, 0xA22D62, 0xFECE60, 0x27758B, 0xDA7062,
        0x447711, 0xC82759, 0x5D079C, 0xE3D63C, 0xDAA4C8, 0x3381CC, 0xF1C283, 0xA47734, 0x92BAE3
    ];

    // Text object and height, in 1/32767ths of the chart height.
    private static readonly (ushort Object, ushort Height)[] Text =
    [
        (0x07DF, 1820), // title
        (0x07E2, 910),  // category labels
        (0x07E3, 900),  // value labels
        (0x07E4, 1031), // legend
        (0x07E5, 1016), // category axis title
        (0x07E6, 1016)  // value axis title
    ];

    // True for an 8.5 template whose graph type is a plain vertical bar chart.
    internal static bool IsVerticalBar(ReadOnlySpan<byte> compressed)
    {
        byte[] data;
        try { data = LegacyChartImplode.Expand(compressed, MaxSize); }
        catch (InvalidDataException) { return false; }
        return data.Length >= 46 && data.AsSpan(0, 10).SequenceEqual("TDIGRAPH\u0001\u0002"u8) &&
            BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28)) == VerticalBars &&
            data.AsSpan(30, 5).SequenceEqual("Bars\0"u8);
    }

    // Uncompressed Schema-7 template. Records are a little-endian id, length and payload.
    internal static byte[] BuildVerticalBar()
    {
        using var output = new MemoryStream();
        var header = new byte[HeaderSize];
        "TIFFGRAPH"u8.CopyTo(header);
        output.Write(header);

        Record(0x07D0, Word(2));
        Record(0x07D1, Word(VerticalBars));
        var name = new byte[32];
        Encoding.Unicode.GetBytes("Bars", name);
        Record(0x07D2, name);

        foreach (var (id, height) in Text)
        {
            // 0xFFFF marks a text style; the object and its height follow.
            byte[] style = new byte[10];
            BinaryPrimitives.WriteUInt16LittleEndian(style, ushort.MaxValue);
            BinaryPrimitives.WriteUInt16LittleEndian(style.AsSpan(2), id);
            BinaryPrimitives.WriteUInt16LittleEndian(style.AsSpan(8), height);
            Record(0x2339, style);
        }
        for (int i = 0; i < Palette.Length; i++)
        {
            // Index, series object 0x0854, then red, green and blue in the high byte of three words.
            byte[] fill = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(fill, (ushort)i);
            BinaryPrimitives.WriteUInt16LittleEndian(fill.AsSpan(2), 0x0854);
            fill[6] = 1;
            fill[11] = (byte)(Palette[i] >> 16);
            fill[13] = (byte)(Palette[i] >> 8);
            fill[15] = (byte)Palette[i];
            Record(0x2329, fill);
        }
        return output.ToArray();

        static byte[] Word(int value) => [(byte)value, (byte)(value >> 8)];

        void Record(int id, byte[] payload)
        {
            output.Write(Word(id));
            output.Write(Word(payload.Length));
            output.Write(payload);
        }
    }
}
