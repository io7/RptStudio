using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// How the lines of a text object with several styles lie in its box, by the converter's own measures of
// Crystal's fonts. A report set for a printer has other measures than one for the screen.
internal sealed class PrintTextLines
{
    private static readonly PrintTextLines Screen = new(false), Printer = new(true);
    private readonly RdlConverter converter = new();

    private PrintTextLines(bool usesPrinter) => PrinterBound(converter) = usesPrinter;

    /// <summary>The measures of a report. A subreport has those of its main report.</summary>
    internal static PrintTextLines For(ReportDefinition main) => main.PrinterName == null ? Screen : Printer;

    /// <summary>The text itself, or the texts that the converter prints in its place: one for each group of lines in one font.</summary>
    internal TextObject[] Pieces(TextObject text) => LinesByFont(converter, text).OfType<TextObject>().ToArray();

    // Text that may not grow, in a box as high as one line, prints on one line and is cut at the side of the box.
    internal bool OnOneLine(TextObject text) => HoldsOneLineOnly(converter, text);

    /// <summary>
    /// Whether the converter alone cannot print the runs of this text: it writes a text on one line in the
    /// font of the last run, and places and counts lines in several fonts as if all had one.
    /// </summary>
    internal bool LosesRuns(TextObject text) => text.Runs.Count > 1 &&
        Pieces(text).Any(piece => piece.Runs.Count > 1 && (OnOneLine(piece) || FirstLine(piece) != 0 || !piece.Format.CanGrow && MixesFonts(piece)));

    private static bool SameFont(string? name, double? size, string? otherName, double? otherSize) =>
        size == otherSize && string.Equals(name, otherName, StringComparison.OrdinalIgnoreCase);

    internal static bool MixesFonts(TextObject text) => text.Runs.Where(r => !string.IsNullOrWhiteSpace(r.Text)).ToArray() is { Length: > 1 } runs &&
        runs.Any(r => !SameFont(r.FontName, r.FontSize, runs[0].FontName, runs[0].FontSize));

    // The tallest font in a paragraph. An empty one has the font of its line break.
    private static ObjectFormat TallestFont(TextObject text, int paragraph)
    {
        int start = 0;
        while (paragraph-- > 0) start = text.Text.IndexOf('\n', start) + 1;
        int end = text.Text.IndexOf('\n', start);
        if (end < 0) end = text.Text.Length;
        int at = 0;
        TextRun? tallest = null, blank = null;
        foreach (var run in text.Runs)
        {
            int next = at + run.Text.Length;
            if (next > start) blank ??= run;
            if (at < end && next > start && !string.IsNullOrWhiteSpace(run.Text) && !(run.FontSize <= tallest?.FontSize)) tallest = run;
            at = next;
        }
        tallest ??= blank;
        return tallest == null ? text.Format : text.Format with { FontName = tallest.FontName, FontSize = tallest.FontSize, Bold = tallest.Bold, Italic = tallest.Italic };
    }

    // The font that the converter writes the box in: that of the first run, or of the last one for text on one line.
    private ObjectFormat BoxFont(TextObject text) => text.Runs.Count < 2 || OnOneLine(text) ? text.Format
        : (HtmlBaseFormat(null, text) ?? text.Format) with { Bold = false, Italic = false };

    // Twentieths of a point to add above the first line. The converter places it by the font that most of the
    // text has. Where that is another size or family, the line belongs where a text all in the font of the box stands.
    private int FirstLine(TextObject text) => text.Runs.Count > 1 && BoxFont(text) is { MainRun: { } main } box &&
        !SameFont(main.FontName ?? box.FontName, main.FontSize ?? box.FontSize, box.FontName, box.FontSize)
        ? Baseline(converter, box with { MainRun = null }) - Baseline(converter, box) : 0;

    /// <summary>The height of a line in this font where the box has another one, in points.</summary>
    internal double? LineHeight(TextObject text, int paragraph, ReportFont font)
    {
        var box = BoxFont(text);
        double spacing = text.Paragraphs.ElementAtOrDefault(paragraph)?.LineSpacing ?? box.LineSpacing;
        return Pitch(box with { FontName = font.Family, FontSize = font.Size, Bold = font.Bold, Italic = font.Italic }) is double pitch &&
            Pitch(box) is double normal && Math.Abs(pitch - normal) > 0.0005 ? pitch * spacing : null;
    }

    private double? Pitch(ObjectFormat font) => font.FontSize is double size ? LinePitch(converter, font, size) : null;

    // The engine breaks lines in HTML also in a box without wrapping. It also takes a smaller font on the
    // first line, which it draws lower, for a later line, and leaves it out of a box without room for that.
    // The converter wrote the box for text. The runs are those of styled, which is the same text or the one it stands for.
    internal void Fit(XElement box, TextObject text, TextObject styled)
    {
        XNamespace ns = box.Name.Namespace;
        if (box.Element(ns + "Style") is not { } style || styled.Runs.Count < 2) return;
        double top = FirstLine(text) / 20.0;
        if (top != 0)
        {
            Move("PaddingTop", top);
            Move("PaddingBottom", -top);
        }
        // The room that the converter leaves holds a whole number of lines in the font of the box. Lines in several
        // fonts have no such number: each one that fits in the box prints.
        if (!text.Format.CanGrow && MixesFonts(styled) && Points("PaddingBottom") > -Points("PaddingTop")) Set("PaddingBottom", -Points("PaddingTop"));
        if (text.Format.CanGrow || Pitch(TallestFont(styled, 0)) is not double pitch || !PrintFontSize.Points(box.Element(ns + "Height")?.Value, out var height)) return;
        double room = height - Points("PaddingTop") - pitch * text.Format.LineSpacing;
        // The converter measures the box by one of the fonts. Two lines in smaller ones can fit: the second one of a
        // first paragraph that wraps, or the next paragraph.
        double second = Math.Min(pitch, styled.Text.Contains('\n') && Pitch(TallestFont(styled, 1)) is double next ? next : pitch);
        bool oneLine = OnOneLine(text) && !(MixesFonts(styled) && second * text.Format.LineSpacing <= room);
        if (oneLine || Points("PaddingBottom") > room) Set("PaddingBottom", room);
        if (!oneLine) return;
        // As much more room on each side leaves the line where its alignment has it.
        if (text.Format.HAlign is HorizontalAlignment.Right or HorizontalAlignment.Center) Move("PaddingLeft", -2000);
        if (text.Format.HAlign != HorizontalAlignment.Right) Move("PaddingRight", -2000);

        double Points(string key) => PrintFontSize.Points(style.Element(ns + key)?.Value, out var points) ? points : 0;
        void Move(string key, double points)
        {
            if (style.Element(ns + key) == null || PrintFontSize.Points(style.Element(ns + key)!.Value, out _)) Set(key, Points(key) + points);
        }
        void Set(string key, double points) => style.SetElementValue(ns + key, points.ToString("0.###", CultureInfo.InvariantCulture) + "pt");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_printerBound")]
    private static extern ref bool PrinterBound(RdlConverter converter);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LinesByFont")]
    private static extern IEnumerable<ReportObject> LinesByFont(RdlConverter converter, ReportObject text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HoldsOneLineOnly")]
    private static extern bool HoldsOneLineOnly(RdlConverter converter, TextObject text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LinePitchPoints")]
    private static extern double? LinePitch(RdlConverter converter, ObjectFormat font, double size);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BaselineDropTwips")]
    private static extern int Baseline(RdlConverter converter, ObjectFormat font);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlBaseFormat")]
    private static extern ObjectFormat? HtmlBaseFormat(RdlConverter? _, TextObject source);
}
