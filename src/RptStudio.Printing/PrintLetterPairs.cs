using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Pdf;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The PDF writer moves the letters of every pair in the font's kern table together. The archived SP40
// pages have no such pair in Tahoma. In Arial and Times New Roman they have them only inside a run of
// letters or of digits, and a space belongs to the run before it: "Invoice Aging" has a narrow space,
// "6:41:47 AM" and "28 April" a full one. Other fonts and signs are not in those pages and stay as they are.
//
// The finished lines are corrected here, after the engine has measured and broken the text, so a line
// can't wrap in another place and a field can't grow by it.
internal sealed partial class PrintLetterPairs(PdfCanvas canvas)
{
    private enum Run { Letters, Digits, Point }

    private static readonly PropertyInfo Content = typeof(PdfCanvas).GetProperty("Content", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingMemberException(typeof(PdfCanvas).FullName, "Content");
    private static readonly Func<string, bool, bool, TrueTypeFont?> DrawnFont =
        (PrintPdf.Renderer.GetMethod("DrawnFont", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingMethodException(PrintPdf.Renderer.FullName, "DrawnFont"))
        .CreateDelegate<Func<string, bool, bool, TrueTypeFont?>>();

    private readonly StringBuilder content = (StringBuilder)Content.GetValue(canvas)!;
    private readonly Dictionary<(string Family, bool Bold, bool Italic), TrueTypeFont?> fonts = [];

    internal int Position => content.Length;

    // Corrects what the writer added for this item since the given position.
    internal void Correct(int start, PageItem item)
    {
        if (item is not PageText text || item is PageTextHtml || string.IsNullOrEmpty(text.Text) || content.Length == start) return;
        var style = text.SI;
        // The gaps of a justified line are already fitted to the words.
        if (style.TextAlign == TextAlignEnum.Justified || style.Direction == DirectionEnum.RTL || !text.Text.All(IsPlain)) return;
        TrueTypeFont? font = null;
        if (!Is("Tahoma"))
        {
            if (!Is("Arial") && !Is("Times New Roman")) return;
            var key = (style.FontFamily, style.IsFontBold(), style.FontStyle == FontStyleEnum.Italic);
            if (!fonts.TryGetValue(key, out font)) fonts.Add(key, font = DrawnFont(key.FontFamily, key.Item2, key.Item3));
            // A sign that the font lacks comes from another font, with other glyph numbers.
            if (font == null || text.Text.Any(c => !char.IsControl(c) && font.GetGlyphId(c) == 0)) return;
        }
        string drawn = content.ToString(start, content.Length - start);
        if (!drawn.Contains("] TJ\n", StringComparison.Ordinal)) return;

        float before = style.TextAlign switch { TextAlignEnum.Right => 1, TextAlignEnum.Center => 0.5f, _ => 0 };
        bool decorated = style.TextDecoration != TextDecorationEnum.None && style.WritingMode == WritingModeEnum.lr_tb;
        float wider = 0;
        string corrected = Marks().Replace(drawn, mark =>
        {
            if (mark.Groups["runs"].Success)
            {
                wider = 0;
                var run = Run.Letters;
                string runs = Pairs().Replace(mark.Groups["runs"].Value, line =>
                {
                    float size = Number(line.Groups["size"]);
                    string array = Loosen(line.Groups["array"].Value, font, ref run, out float em);
                    wider += em * size;
                    return $"{line.Groups["font"].Value} {line.Groups["size"].Value} Tf\n[<{array}>] TJ\n";
                });
                return wider == 0 ? mark.Value
                    : $"BT\n{Text(Number(mark.Groups["x"]) - before * wider)} {mark.Groups["y"].Value} Td\n{runs}ET\n";
            }
            // The decoration follows its line. The writer ends it at the edge of the field.
            if (!decorated || wider == 0) return mark.Value;
            float end = Number(mark.Groups["to"]) + (1 - before) * wider;
            if (text.W > 0) end = Math.Min(end, text.X + text.W);
            return $"{Text(Number(mark.Groups["from"]) - before * wider)} {mark.Groups["height"].Value} m " +
                $"{Text(end)} {mark.Groups["height2"].Value} l S\n";
        });
        if (corrected == drawn) return;
        content.Length = start;
        content.Append(corrected);

        bool Is(string family) => string.Equals(style.FontFamily, family, StringComparison.OrdinalIgnoreCase);
    }

    // Leaves out the moves that SP40 doesn't make, and adds up the width that the line gains, in em.
    private static string Loosen(string array, TrueTypeFont? font, ref Run run, out float wider)
    {
        wider = 0;
        var result = new StringBuilder(array.Length);
        string? move = null;
        foreach (var part in array.Split('<', '>'))
        {
            if (part.Length == 0) continue;
            if (part[0] == ' ')
            {
                move = part;
                continue;
            }
            for (int i = 0; i < part.Length; i += 4)
            {
                var glyph = part.AsSpan(i, 4);
                var next = font == null ? Run.Letters : RunOf(font, ushort.Parse(glyph, NumberStyles.HexNumber, CultureInfo.InvariantCulture), run);
                if (move != null && font != null && next == run) result.Append('>').Append(move).Append('<');
                else if (move != null) wider += float.Parse(move, CultureInfo.InvariantCulture) / 1000;
                move = null;
                run = next;
                result.Append(glyph);
            }
        }
        return result.ToString();
    }

    private static Run RunOf(TrueTypeFont font, ushort glyph, Run before)
    {
        if (glyph == font.GetGlyphId(' ')) return before;
        if (glyph == font.GetGlyphId('.') || glyph == font.GetGlyphId(',')) return Run.Point;
        for (char digit = '0'; digit <= '9'; digit++)
            if (glyph == font.GetGlyphId(digit)) return Run.Digits;
        return Run.Letters;
    }

    // Text in other scripts, and text with direction marks, takes another way through the writer.
    private static bool IsPlain(char c) => c < '\u0590' || c is >= '\u1E00' and < '\u2E80' and not (>= '\u200B' and <= '\u200F')
        and not (>= '\u2028' and <= '\u202E') and not (>= '\u2060' and <= '\u206F');

    private static float Number(Group value) => float.Parse(value.ValueSpan, CultureInfo.InvariantCulture);
    private static string Text(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // A line of text, or the stroke of a decoration.
    [GeneratedRegex(@"BT\n(?<x>-?[\d.]+) (?<y>-?[\d.]+) Td\n(?<runs>(?:/F\d+ [\d.]+ Tf\n[^\n]* T[Jj]\n)+)ET\n|(?<from>-?[\d.]+) (?<height>-?[\d.]+) m (?<to>-?[\d.]+) (?<height2>-?[\d.]+) l S\n")]
    private static partial Regex Marks();

    [GeneratedRegex(@"(?<font>/F\d+) (?<size>[\d.]+) Tf\n\[<(?<array>[^\n]*)>\] TJ\n")]
    private static partial Regex Pairs();
}
