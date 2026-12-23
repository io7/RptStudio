using System.Buffers.Binary;
using System.Text;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

internal sealed record TextRecord(string Name, string Text, int Offset, int Size, int StringSize, int Prefix = 0, byte Mask = 194)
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
        return paragraphs == 1 && run is not null ? AtString(payload, run, 0, key) : null;
    }

    internal static TextRecord? AtString(byte[] payload, TslvRecord record, int prefix, string key, bool caption = false,
        int limit = ReportDocument.MaxLabelLength)
    {
        if (payload[record.StreamOffset] != (0xf8 | record.Tag >> 8) || record.Data.Length - prefix < 4) return null;
        int size = record.ReadInt32BE(prefix);
        if (size < 0 || size > record.Data.Length - prefix - 4 || size > 3 * limit + 1) return null;
        string value = "";
        if (size > 0)
        {
            if (record.Data[prefix + 3 + size] != 0) return null;
            var encoded = record.Data.AsSpan(prefix + 4, size - 1);
            value = caption ? Encoding.UTF8.GetString(encoded) : record.ReadMutf8String(prefix, out _) ?? "";
            if (!(caption ? PlainCaption.IsLine(value, limit) : IsSupported(value)) || !EncodeText(value).AsSpan().SequenceEqual(encoded)) return null;
        }
        return new(key, value, record.StreamOffset, record.Data.Length, size, prefix, (byte)record.Tag);
    }

    internal static bool IsSupported(string text) =>
        text.Length <= ReportDocument.MaxLabelLength &&
        text.All(c => !char.IsControl(c) && !char.IsSurrogate(c) && c is not '\u2028' and not '\u2029');

    // Static captions use UTF-8. The supported subset of other MUTF-8 strings has identical bytes.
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
        output.Write(payload, Offset + HeaderSize, Prefix);
        BinaryPrimitives.WriteInt32BigEndian(length, text.Length + 1);
        foreach (byte b in length) output.WriteByte((byte)(b ^ Mask));
        foreach (byte b in text) output.WriteByte((byte)(b ^ Mask));
        output.WriteByte(Mask);
        int tail = Offset + HeaderSize + Prefix + 4 + StringSize;
        output.Write(payload, tail, End - tail);
    }
}
