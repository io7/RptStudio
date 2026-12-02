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

internal sealed record FontRecord(TextRecord Face, ReportFont Format)
{
    internal static FontRecord? Read(byte[] payload, TslvRecord record, string id)
    {
        var face = TextRecord.AtString(payload, record, 0, id);
        if (face is null || face.Text.Length == 0) return null;
        var tail = record.Data.AsSpan(4 + face.StringSize);
        if (tail.Length != 17 || tail[0] >= 128 || tail[1] >= 128 || tail[2] >= 128) return null;
        int twips = BinaryPrimitives.ReadInt32BigEndian(tail[13..]);
        int points = BinaryPrimitives.ReadUInt16BigEndian(tail[3..]);
        double size = twips > 0 && Math.Abs(twips / 20d - points) < 1 ? twips / 20d : points;
        return new(face, new(face.Text, size, BinaryPrimitives.ReadUInt16BigEndian(tail[11..]) >= 600,
            BinaryPrimitives.ReadInt16BigEndian(tail[5..]) != 0, BinaryPrimitives.ReadInt16BigEndian(tail[7..]) != 0,
            BinaryPrimitives.ReadInt16BigEndian(tail[9..]) != 0));
    }

    internal void Write(Stream output, byte[] payload, ReportFont font)
    {
        int tail = Face.Offset + 8 + 4 + Face.StringSize;
        void Set16(int index, int value)
        {
            payload[tail + index] = (byte)((value >> 8) ^ 8);
            payload[tail + index + 1] = (byte)(value ^ 8);
        }
        if (font.Size != Format.Size)
        {
            Set16(3, (int)Math.Round(font.Size, MidpointRounding.AwayFromZero));
            int twips = (int)Math.Round(font.Size * 20);
            Set16(13, twips >> 16);
            Set16(15, twips);
        }
        if (font.Italic != Format.Italic) Set16(5, font.Italic ? 1 : 0);
        if (font.Underline != Format.Underline) Set16(7, font.Underline ? 1 : 0);
        if (font.Strikeout != Format.Strikeout) Set16(9, font.Strikeout ? 1 : 0);
        if (font.Bold != Format.Bold) Set16(11, font.Bold ? 700 : 400);
        Face.Write(output, payload, font.Family);
    }
}
