using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Majorsilence.Pdf;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The PDF writer moves the letters of every pair in the font's kern table together. The archived SP40
// pages have no such pair in Tahoma. In Arial and Times New Roman they have them only inside a run of
// letters or of digits, and a space belongs to the run before it: "Invoice Aging" has a narrow space,
// "6:41:47 AM" and "28 April" a full one. Other fonts, and pairs with other signs, are not in those pages
// and stay as they are.
//
// The finished lines are corrected here, after the engine has measured and broken the text, so a line
// can't wrap in another place and a field can't grow by it.
internal sealed partial class PrintLetterPairs(PdfCanvas canvas)
{
    // A run of other signs has no measured border.
    private enum Run { Signs, Letters, Digits, Point }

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
        bool never = Is("Tahoma");
        if (!never && !Is("Arial") && !Is("Times New Roman")) return;
        var key = (style.FontFamily, style.IsFontBold(), style.FontStyle == FontStyleEnum.Italic);
        if (!fonts.TryGetValue(key, out var font)) fonts.Add(key, font = DrawnFont(key.FontFamily, key.Item2, key.Item3));
        // A sign that the font lacks comes from another font, with other glyph numbers.
        if (font == null || text.Text.Any(c => !char.IsControl(c) && font.GetGlyphId(c) == 0)) return;
        string drawn = content.ToString(start, content.Length - start);
        if (!drawn.Contains("] TJ\n", StringComparison.Ordinal)) return;

        float before = style.TextAlign switch { TextAlignEnum.Right => 1, TextAlignEnum.Center => 0.5f, _ => 0 };
        bool level = style.WritingMode == WritingModeEnum.lr_tb;
        bool decorated = style.TextDecoration != TextDecorationEnum.None && level;
        float room = text.W - style.PaddingLeft - style.PaddingRight;
        // The writer cuts a field of one line at its sides, but it measured the line before the correction. A line
        // of a wrapped text stays whole: the cut would take a part of its last letter.
        bool cut = level && room > 0 && NoWrap(text) && ClipSides(text);
        float left = text.X + style.PaddingLeft, wider = 0;
        bool trimmed = false;
        string corrected = Marks().Replace(drawn, mark =>
        {
            if (mark.Groups["runs"].Success)
            {
                wider = 0;
                trimmed = false;
                float width = 0;
                var run = Run.Signs;
                string runs = Pairs().Replace(mark.Groups["runs"].Value, line =>
                {
                    float size = Number(line.Groups["size"]);
                    string array = Loosen(line.Groups["array"].Value, font, never, ref run, out float gained, out float em);
                    wider += gained * size;
                    width += em * size;
                    return $"{line.Groups["font"].Value} {line.Groups["size"].Value} Tf\n[<{array}>] TJ\n";
                });
                if (wider == 0) return mark.Value;
                float baseline = Number(mark.Groups["y"]);
                string moved = $"BT\n{Text(Number(mark.Groups["x"]) - before * wider)} {mark.Groups["y"].Value} Td\n{runs}ET\n";
                // If the writer has cut this line itself, a second cut at the same sides changes nothing.
                if (!cut || width <= room) return moved;
                trimmed = true;
                string sides = $"{Text(left)} {Text(baseline - style.FontSize)} {Text(room)} {Text(3 * style.FontSize)}";
                return $"q\n{sides} re W n\n{moved}Q\n";
            }
            // The first stroke after a line is its decoration, which the writer ends at the edge of the field.
            // The strokes after that are the borders of the field.
            if (!decorated || wider == 0) return mark.Value;
            float start = Number(mark.Groups["from"]) - before * wider, end = Number(mark.Groups["to"]) + (1 - before) * wider;
            wider = 0;
            if (text.W > 0) end = Math.Min(end, text.X + text.W);
            if (trimmed) (start, end) = (Math.Max(start, left), Math.Min(end, left + room));
            return $"{Text(start)} {mark.Groups["height"].Value} m {Text(end)} {mark.Groups["height2"].Value} l S\n";
        });
        if (corrected == drawn) return;
        content.Length = start;
        content.Append(corrected);

        bool Is(string family) => string.Equals(style.FontFamily, family, StringComparison.OrdinalIgnoreCase);
    }

    // Leaves out the moves that SP40 doesn't make. Adds up the width that the line gains by it, and its new width, in em.
    private static string Loosen(string array, TrueTypeFont font, bool never, ref Run run, out float wider, out float width)
    {
        wider = width = 0;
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
                var glyph = ushort.Parse(part.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var next = RunOf(font, glyph, run);
                if (move != null)
                {
                    float em = float.Parse(move, CultureInfo.InvariantCulture) / 1000;
                    if (never || next != run && next != Run.Signs && run != Run.Signs) wider += em;
                    else
                    {
                        result.Append('>').Append(move).Append('<');
                        width -= em;
                    }
                    move = null;
                }
                width += (float)font.GetAdvanceWidth(glyph) / font.UnitsPerEm;
                run = next;
                result.Append(part, i, 4);
            }
        }
        return result.ToString();
    }

    private static Run RunOf(TrueTypeFont font, ushort glyph, Run before)
    {
        if (!font.TryGetCharacterFor(glyph, out int code) || code > char.MaxValue) return Run.Signs;
        return (char)code switch
        {
            ' ' => before,
            '.' or ',' => Run.Point,
            >= '0' and <= '9' => Run.Digits,
            var c when char.IsLetter(c) => Run.Letters,
            _ => Run.Signs
        };
    }

    // Text in other scripts, and text with direction marks or combining marks, takes another way through the writer.
    private static bool IsPlain(char c) => c is < '\u0300' or >= '\u0370' and <= '\u0482' or >= '\u048A' and < '\u0590'
        or >= '\u1E00' and < '\u200B' or >= '\u2010' and < '\u2028' or >= '\u202F' and < '\u2060'
        or >= '\u2070' and < '\u20D0' or >= '\u2100' and < '\u2E80';

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_NoWrap")]
    private static extern bool NoWrap(PageText text);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ClipSides")]
    private static extern bool ClipSides(PageText text);

    private static float Number(Group value) => float.Parse(value.ValueSpan, CultureInfo.InvariantCulture);
    private static string Text(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    // A line of text, or the stroke of a decoration.
    [GeneratedRegex(@"BT\n(?<x>-?[\d.]+) (?<y>-?[\d.]+) Td\n(?<runs>(?:/F\d+ [\d.]+ Tf\n[^\n]* T[Jj]\n)+)ET\n|(?<from>-?[\d.]+) (?<height>-?[\d.]+) m (?<to>-?[\d.]+) (?<height2>-?[\d.]+) l S\n")]
    private static partial Regex Marks();

    [GeneratedRegex(@"(?<font>/F\d+) (?<size>[\d.]+) Tf\n\[<(?<array>[^\n]*)>\] TJ\n")]
    private static partial Regex Pairs();
}
