using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// A native text object stores each line as a paragraph, even an empty final line.
// Restrict whole-caption editing to consecutive, single-literal paragraphs. Embedded
// field sections and multiple styled runs have their own semantics and stay intact.
internal sealed class PlainCaption
{
    private sealed record Paragraph(int Start, int End, TextRecord Run, FontRecord? Font, int StyleEnd, byte[]? NewParagraphStyle);
    private static readonly int[] StyledParagraph = [192, 194, 257, 8, 258, 195, 193];
    private static readonly int[] UnstyledParagraph = [192, 194, 195, 193];
    private readonly List<Paragraph> paragraphs;
    internal string Text { get; }
    internal int Count => paragraphs.Count;
    internal int Start => paragraphs[0].Start;
    internal int End => paragraphs[^1].End;

    private PlainCaption(List<Paragraph> paragraphs, string text)
    {
        this.paragraphs = paragraphs;
        Text = text;
    }

    internal static string Normalize(string? value)
    {
        if (value is not null && value.Length <= 2 * ReportDocument.MaxLabelLength)
        {
            string text = value.Replace("\r\n", "\n").Replace('\r', '\n');
            if (text.Length <= ReportDocument.MaxLabelLength && text.Split('\n').All(line => IsLine(line))) return text;
        }
        throw new ArgumentException($"Use up to {ReportDocument.MaxLabelLength} characters of caption text, including line breaks.");
    }

    internal static bool IsLine(string line, int limit = ReportDocument.MaxLabelLength)
    {
        if (line.Length > limit) return false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (char.IsHighSurrogate(c) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1])) { i++; continue; }
            if (char.IsSurrogate(c) || char.IsControl(c) && c != '\t' || c is '\u2028' or '\u2029') return false;
        }
        return true;
    }

    internal static PlainCaption? Read(byte[] bytes, List<TslvRecord> records, int start, int end, string id, int declared)
    {
        var paragraphs = new List<Paragraph>();
        int total = 0;
        for (int i = start + 1; i < end; i++)
        {
            if (records[i].Tag is 194 or 196) return null;
            if (records[i].Tag != 192) continue;
            int at = records[i].StreamOffset;
            if (paragraphs.Count > 0 && paragraphs[^1].End != at) return null;
            bool styled = end - i > 2 && records[i + 2].Tag == 257;
            int[] tags = styled ? StyledParagraph : UnstyledParagraph;
            if (end - i < tags.Length) return null;
            for (int k = 0; k < tags.Length; k++)
                if (records[i + k].Tag != tags[k] || records[i + k].Schema != 0x700) return null;
            if (TextRecord.AtString(bytes, records[i + 1], 0, id, caption: true) is not { } run) return null;
            total += run.Text.Length + (paragraphs.Count > 0 ? 1 : 0);
            if (total > ReportDocument.MaxLabelLength) return null;
            byte[]? newStyle = null;
            if (styled)
            {
                var style = records[i + 2];
                if (bytes[style.StreamOffset] != (0xf8 | style.Tag >> 8)) return null;
                var block = FormatProperties.Block.Read(style, style.StreamOffset, 8 + style.Data.Length);
                if (block == null || (block.Slots.Count == 0 ? block.Prefix : block.Slots[^1].End) != style.Data.Length)
                    return null;
                newStyle = block.WithoutConditions();
            }
            var font = styled ? FontRecord.Read(bytes, records[i + 3], id) : null;
            paragraphs.Add(new(at, records[i + tags.Length].StreamOffset, run, font,
                styled ? records[i + 3].StreamOffset : run.End, newStyle));
            i += tags.Length - 1;
        }
        // Some early authored one-line headings leave their count at zero.
        if (paragraphs.Count == 0 || declared != paragraphs.Count && !(declared == 0 && paragraphs.Count == 1)) return null;
        return new(paragraphs, string.Join("\n", paragraphs.Select(p => p.Run.Text)));
    }

    internal void Write(Stream output, byte[] bytes, string[] lines, ReportFont? font = null)
    {
        // Keep the style of an unchanged suffix when paragraphs are inserted or removed before it.
        int prefix = 0;
        while (prefix < paragraphs.Count && prefix < lines.Length && paragraphs[prefix].Run.Text == lines[prefix]) prefix++;
        int suffix = 0;
        while (suffix < paragraphs.Count - prefix && suffix < lines.Length - prefix &&
            paragraphs[paragraphs.Count - 1 - suffix].Run.Text == lines[lines.Length - 1 - suffix]) suffix++;
        int lastChanged = Math.Max(0, paragraphs.Count - suffix - 1);
        for (int i = 0; i < lines.Length; i++)
        {
            int index = i >= lines.Length - suffix ? paragraphs.Count - (lines.Length - i) : Math.Min(i, lastChanged);
            var paragraph = paragraphs[index];
            var run = paragraph.Run;
            // Bound expansion before duplicating potentially large native format records.
            if (output.Length + paragraph.End - paragraph.Start > ContentsCodec.MaxPayloadSize)
                throw new InvalidDataException("The edited report exceeds the supported layout size.");
            output.Write(bytes, paragraph.Start, run.Offset - paragraph.Start);
            if (lines[i] == run.Text) output.Write(bytes, run.Offset, run.End - run.Offset);
            else run.Write(output, bytes, lines[i]);
            int tail = run.End;
            // A new paragraph inherits the literal font. A stored formula belongs to its original run.
            if (i >= paragraphs.Count - suffix && i < lines.Length - suffix && paragraph.NewParagraphStyle is { } style)
            {
                output.Write(style);
                tail = paragraph.StyleEnd;
            }
            if (font != null && paragraph.Font is { } record)
            {
                output.Write(bytes, tail, record.Face.Offset - tail);
                record.Write(output, bytes, font);
                tail = record.Face.End;
            }
            output.Write(bytes, tail, paragraph.End - tail);
        }
    }
}
