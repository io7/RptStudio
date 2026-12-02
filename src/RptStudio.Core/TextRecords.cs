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

    internal static Dictionary<string, TextRecord> Find(byte[] payload, List<TslvRecord> chunks)
    {
        var result = new Dictionary<string, TextRecord>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < chunks.Count; index++)
        {
            if (chunks[index].Tag != 165) continue;
            var header = chunks[index].ParseChildren().FirstOrDefault(child => child.Tag == 158);
            string? name = header?.ReadMutf8String(16, out _);
            if (string.IsNullOrEmpty(name)) continue;
            if (!usedNames.Add(name))
            {
                result.Remove(name);
                continue;
            }

            TslvRecord? run = null;
            int paragraphs = 0;
            bool complex = false;
            int end = index + 1;
            for (; end < chunks.Count && chunks[end].Tag != 166; end++)
            {
                var item = chunks[end];
                if (item.Tag == 165) break;
                if (item.Tag == 192) paragraphs++;
                if (item.Tag == 196) complex = true;
                if (item.Tag == StaticText)
                {
                    if (run != null) complex = true;
                    run = item;
                }
            }
            if (complex || paragraphs != 1 || end == chunks.Count || chunks[end].Tag != 166 || run is null)
                continue;
            if (payload[run.StreamOffset] != 0xf8 || run.Data.Length < 5) continue;
            int size = BinaryPrimitives.ReadInt32BigEndian(run.Data);
            if (size < 1 || size > run.Data.Length - 4 || run.Data[3 + size] != 0) continue;
            string? text = run.ReadMutf8String(0, out _);
            if (text is null || !IsSupported(text)) continue;
            // Refuse to reinterpret legacy encodings or modify a run with a lossy decode.
            if (!EncodeText(text).AsSpan().SequenceEqual(run.Data.AsSpan(4, size - 1))) continue;
            result.Add(name, new(name, text, run.StreamOffset, run.Data.Length, size));
        }
        return result;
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
