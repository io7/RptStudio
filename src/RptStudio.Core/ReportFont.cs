using System.Buffers.Binary;
using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

public sealed record ReportFont(string Family, double Size, bool Bold, bool Italic, bool Underline, bool Strikeout)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Family) || Family.Length > 128 || !TextRecord.IsSupported(Family))
            throw new ArgumentException("Choose a font family of up to 128 characters.");
        if (!double.IsFinite(Size) || Size is < 1 or > 255 || Math.Abs(Size * 20 - Math.Round(Size * 20)) > 0.000001)
            throw new ArgumentException("Use a font size from 1 to 255 points in steps of 0.05.");
    }
}

internal sealed record FontRecord(TextRecord Face, ReportFont Format, int SizeOffset, bool HasTwips)
{
    internal static FontRecord? Read(byte[] payload, TslvRecord record, string id)
    {
        var face = TextRecord.AtString(payload, record, 0, id);
        if (face is null || face.Text.Length == 0) return null;
        int offset = 4 + face.StringSize;
        for (int i = 0; i < 3; i++) if (record.ReadOrdinal(ref offset) < 0) return null;
        var tail = record.Data.AsSpan(offset);
        if (tail.Length is not (10 or 14)) return null;
        bool hasTwips = tail.Length == 14;
        double size = hasTwips ? BinaryPrimitives.ReadInt32BigEndian(tail[10..]) / 20d : BinaryPrimitives.ReadUInt16BigEndian(tail);
        return new(face, new(face.Text, size, BinaryPrimitives.ReadUInt16BigEndian(tail[8..]) >= 700,
            BinaryPrimitives.ReadInt16BigEndian(tail[2..]) != 0, BinaryPrimitives.ReadInt16BigEndian(tail[4..]) != 0,
            BinaryPrimitives.ReadInt16BigEndian(tail[6..]) != 0), offset, hasTwips);
    }

    internal void Write(Stream output, byte[] payload, ReportFont font)
    {
        int tail = Face.Offset + 8 + SizeOffset;
        void Set16(int index, int value)
        {
            payload[tail + index] = (byte)((value >> 8) ^ 8);
            payload[tail + index + 1] = (byte)(value ^ 8);
        }
        if (font.Size != Format.Size)
        {
            if (!HasTwips && font.Size != Math.Truncate(font.Size))
                throw new ArgumentException("This font record stores only whole point sizes.");
            Set16(0, (int)Math.Round(font.Size, MidpointRounding.AwayFromZero));
            if (HasTwips)
            {
                int twips = (int)Math.Round(font.Size * 20);
                Set16(10, twips >> 16);
                Set16(12, twips);
            }
        }
        if (font.Italic != Format.Italic) Set16(2, font.Italic ? 1 : 0);
        if (font.Underline != Format.Underline) Set16(4, font.Underline ? 1 : 0);
        if (font.Strikeout != Format.Strikeout) Set16(6, font.Strikeout ? 1 : 0);
        if (font.Bold != Format.Bold) Set16(8, font.Bold ? 700 : 400);
        Face.Write(output, payload, font.Family);
    }
}
