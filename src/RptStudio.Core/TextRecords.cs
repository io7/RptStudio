using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record TextRecord(string Name, string Text, int Offset, int Size, int StringSize)
{
    private const int HeaderSize = 8;
    private const byte StaticText = 194;

    // Walk the whole stream before using the upstream best-effort reader. Only complete
    // top-level frames may participate in a native save.
    internal static void ValidateFrames(ReadOnlySpan<byte> data)
    {
        if (!data.StartsWith(new byte[] { 0xf8, 100 }))
            throw new InvalidDataException("The Contents stream does not start with a supported report definition.");

        var count = 0;
        while (!data.IsEmpty)
        {
            if (++count > 100_000 || data.Length < 2)
                throw new InvalidDataException("Invalid report record sequence.");
            byte flags = data[0];
            int sizeBytes = (flags >> 6) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
            int sizeAt = 2 + ((flags & 4) != 0 ? 2 : 0) + ((flags & 32) != 0 ? 2 : 0);
            int header = sizeAt + sizeBytes;
            if (header > data.Length)
                throw new InvalidDataException("Incomplete report record header.");
            uint size = 0;
            foreach (byte value in data.Slice(sizeAt, sizeBytes))
                size = (size << 8) | value;
            if (size > data.Length - header)
                throw new InvalidDataException("Incomplete report record.");
            data = data[(header + (int)size)..];
        }
    }

    internal static TextRecord? SingleRun(byte[] payload, List<TslvRecord> chunks, int start, int end, string key)
    {
        TslvRecord? run = null;
        int paragraphs = 0;
        for (int i = start + 1; i < end; i++)
        {
            var item = chunks[i];
            if (item.Tag == 192) paragraphs++;
            if (item.Tag == 196) return null;
            if (item.Tag != StaticText) continue;
            if (run != null) return null;
            run = item;
        }
        if (paragraphs != 1 || run is null || payload[run.StreamOffset] != 0xf8 || run.Data.Length < 5) return null;
        int size = BinaryPrimitives.ReadInt32BigEndian(run.Data);
        if (size < 1 || size > run.Data.Length - 4 || run.Data[3 + size] != 0) return null;
        string? text = run.ReadMutf8String(0, out _);
        if (text is null || !IsSupported(text) || !EncodeText(text).AsSpan().SequenceEqual(run.Data.AsSpan(4, size - 1))) return null;
        return new(key, text, run.StreamOffset, run.Data.Length, size);
    }

    internal static bool IsSupported(string text) =>
        text.Length <= ReportDocument.MaxLabelLength &&
        text.All(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not '\u2028' and not '\u2029');

    // For the supported single-line BMP characters, MUTF-8 and UTF-8 have identical bytes.
    private static byte[] EncodeText(string text) => Encoding.UTF8.GetBytes(text);

    internal int End => Offset + HeaderSize + Size;

    internal void Write(Stream output, byte[] payload, string value)
    {
        byte[] text = EncodeText(value);
        int newSize = Size - StringSize + text.Length + 1;
        output.Write(payload, Offset, 4); // keep tag, flags and schema
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, newSize);
        output.Write(length);
        BinaryPrimitives.WriteInt32BigEndian(length, text.Length + 1);
        foreach (byte b in length) output.WriteByte((byte)(b ^ StaticText));
        foreach (byte b in text) output.WriteByte((byte)(b ^ StaticText));
        output.WriteByte(StaticText); // masked NUL terminator
        int tail = Offset + HeaderSize + 4 + StringSize;
        output.Write(payload, tail, End - tail);
    }
}
