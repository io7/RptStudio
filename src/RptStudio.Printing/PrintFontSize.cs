using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The report engine asks for size, pitch and baseline while measuring each record.
// Keep the original object and its printer context with this render, including child reports.
internal sealed class PrintFontSize : IDisposable
{
    private const string RdlType = "RptStudio.Printing.PrintFontSize";
    private static readonly AsyncLocal<PrintFontSize?> Active = new();
    private readonly PrintFontSize? previous = Active.Value;
    private readonly RdlConverter converter = new();
    private sealed record Placement(ObjectFormat Font, int Width, int Room, int Left, int Right);
    private static readonly MethodInfo LineBreakInset = typeof(RdlConverter).GetMethod("LineBreakInset", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo InsetLeft = LineBreakInset.ReturnType.GetProperty("Left")!;
    private static readonly PropertyInfo InsetRight = LineBreakInset.ReturnType.GetProperty("Right")!;
    private readonly List<Placement> fonts = [];
    private readonly List<PrintTextElements.ElementStyle> elements = [];
    private readonly string bookmarkPrefix = "RptStudioJustify" + Guid.NewGuid().ToString("N");
    private readonly Dictionary<string, float> justified = new(StringComparer.Ordinal);
    internal bool HasJustifiedFields => justified.Count > 0;

    static PrintFontSize() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintFontSize));

    internal PrintFontSize(bool usesPrinter)
    {
        PrinterBound(converter) = usesPrinter;
        Active.Value = this;
    }

    public void Dispose() => Active.Value = previous;

    internal static void ApplyElementSize(XElement box, PrintTextElements.ElementStyle element, string points)
    {
        var job = Active.Value ?? throw new InvalidOperationException("Missing report font layout.");
        if (box.Element(box.Name.Namespace + "Value") is not { } value || !value.Value.StartsWith('=')) return;
        int index = job.elements.Count;
        job.elements.Add(element);
        value.Value = FormattableString.Invariant($"={RdlType}.ElementSize({index}, {points}, ({value.Value[1..]}))");
    }

    public static string? ElementSize(int index, double points, string? html) =>
        html == null ? null : Active.Value!.elements[index].ApplyPrinted(html, measuredPoints: points);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_printerBound")]
    private static extern ref bool PrinterBound(RdlConverter converter);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LinePitchPoints")]
    private static extern double? LinePitch(RdlConverter converter, ObjectFormat font, double size);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BaselineDropTwips")]
    private static extern int Baseline(RdlConverter converter, ObjectFormat font);

    // A rich text object's paragraphs can each have their own alignment, indents and spacing.
    internal static string ParagraphTag(TextParagraph paragraph, ObjectFormat font)
    {
        var job = Active.Value ?? throw new InvalidOperationException("Missing report font layout.");
        return "<div style=\"text-align:" + HtmlTextAlign(null, paragraph.Alignment) + HtmlIndents(null, paragraph) +
            ParagraphLineHeight(job.converter, paragraph, font) + "\">";
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlTextAlign")]
    private static extern string HtmlTextAlign(RdlConverter? _, HorizontalAlignment alignment);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "HtmlIndents")]
    private static extern string HtmlIndents(RdlConverter? _, TextParagraph paragraph);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ParagraphLineHeight")]
    private static extern string ParagraphLineHeight(RdlConverter converter, TextParagraph paragraph, ObjectFormat font);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "CrystalLinesIn")]
    private static extern int CrystalLinesIn(RdlConverter? _, int height, double pitch);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EngineLineTwips")]
    private static extern double EngineLine(RdlConverter? _, ObjectFormat font, double points);

    // The measures the converter sets a box by, in points, for a box that is laid out after conversion.
    internal static int LinesIn(double height, double pitch) => CrystalLinesIn(null, (int)Math.Round(height * 20), pitch * 20);

    internal static double BaselineDrop(ObjectFormat font) =>
        Baseline(Active.Value!.converter, font.InterpretsHtml ? font with { IsTextObject = true } : font) / 20d;

    // The pitch of lines in this font for each point of its em, for a box whose stored pitch is that of another font.
    internal static double? PitchPerEm(ObjectFormat font) => LinePitch(Active.Value!.converter, font, font.FontSize ?? 10) is { } pitch &&
        PrintConditionalFormats.FontEmPoints(font.FontName, font.FontSize ?? 10, font.Bold, font.Italic) is > 0 and var em ? pitch * font.LineSpacing / em : null;

    internal static (int Left, int Right) LineRoom(ObjectFormat font, int width) => Active.Value!.BreakInset(font, width, width);

    // The room that lets the renderer draw the lines Crystal fits in a box that may not grow, and no more.
    internal static double LinesHeight(ObjectFormat font, double height, double pitch, double em)
    {
        double points = font.FontSize ?? 10, stored = PrintConditionalFormats.FontEmPoints(font.FontName, points, font.Bold, font.Italic);
        double letters = EngineLine(null, font, points) / 20 * (stored > 0 ? em / stored : 1);
        return (LinesIn(height, pitch) - 1) * pitch + letters + 0.1;
    }

    // The pinned converter returns its private CellInset type, in twentieths of a point.
    private (int Left, int Right) BreakInset(ObjectFormat font, int width, int room)
    {
        var inset = LineBreakInset.Invoke(converter, [font, width, room])!;
        return ((int)InsetLeft.GetValue(inset)!, (int)InsetRight.GetValue(inset)!);
    }

    internal static void Apply(XElement style, ReportObject obj, string size)
    {
        var job = Active.Value ?? throw new InvalidOperationException("Missing report font layout.");
        int index = job.fonts.Count;
        var font = obj.Format;
        XNamespace ns = style.Name.Namespace;
        var box = style.Parent!;
        int width = obj.Bounds.Width;
        int room = Math.Min(width, (int)Math.Round(PrintLineLimits.FrameWidth(box) * 20));
        var inset = job.BreakInset(font, width, room);
        job.fonts.Add(new(font, width, room, inset.Left, inset.Right));
        string FontValue(string key) => style.Element(ns + key)?.Value is { } value && value.StartsWith('=')
            ? value[1..] : "\"\"";
        string face = FontValue("FontFamily") + ", " + FontValue("FontWeight") + ", " + FontValue("FontStyle");
        string Measure(string metric, double initial) => FormattableString.Invariant(
            $"{RdlType}.Measure({index}, {size}, {face}, \"{metric}\", {initial:R})");
        style.SetElementValue(ns + "FontSize", "=" + Measure("FontSize", 0));
        if (Points(style.Element(ns + "LineHeight")?.Value, out var height))
            style.SetElementValue(ns + "LineHeight", "=" + Measure("LineHeight", height));
        Padding("PaddingTop");
        Padding("PaddingBottom");
        // In a table the cell can be narrower than the field. Preserve the remaining
        // geometric padding and replace only the font-dependent allowance for wrapping.
        if (font.CanGrow && room > 0 && box.Element(ns + "Custom")?.Element(ns + "NoWrap") == null &&
            style.Element(ns + "Format")?.Value != "html")
        {
            if (font.HAlign == HorizontalAlignment.Justify)
            {
                var wrap = box.Element(ns + "Custom")?.Element(ns + "WrapInset");
                if (Points(style.Element(ns + "PaddingRight")?.Value ?? "0pt", out var right) &&
                    Points(wrap?.Value ?? "0pt", out var allowance))
                {
                    // The renderer only accepts a literal WrapInset. Reserve its row-specific
                    // width during pagination, then use those same points to justify the line.
                    wrap?.Remove();
                    style.SetElementValue(ns + "PaddingRight", "=" + Measure("PaddingRight", right + allowance));
                    string tag = job.bookmarkPrefix + index.ToString(CultureInfo.InvariantCulture);
                    job.justified.Add(tag, (float)right);
                    var bookmark = box.Element(ns + "Bookmark")?.Value;
                    string original = bookmark?.StartsWith('=') == true ? bookmark[1..] : "\"" + bookmark?.Replace("\"", "\"\"") + "\"";
                    box.SetElementValue(ns + "Bookmark", $"=\"{tag}|\" & ({original})");
                }
            }
            else
            {
                if (font.HAlign is HorizontalAlignment.Right or HorizontalAlignment.Center) Padding("PaddingLeft");
                if (font.HAlign != HorizontalAlignment.Right) Padding("PaddingRight");
            }
        }

        void Padding(string key)
        {
            string original = style.Element(ns + key)?.Value ?? "0pt";
            if (Points(original, out var points))
                style.SetElementValue(ns + key, "=" + Measure(key, points));
            else
            {
                // The converter distinguishes field and textbox baselines for a multiline formula.
                var lengths = Regex.Match(original, """^=IIf\((.+), "(-?[\d.]+)pt", "(-?[\d.]+)pt"\)$""", RegexOptions.Singleline);
                if (!lengths.Success) return;
                string multi = Measure(key + "Multiline", double.Parse(lengths.Groups[2].Value, CultureInfo.InvariantCulture));
                string single = Measure(key, double.Parse(lengths.Groups[3].Value, CultureInfo.InvariantCulture));
                style.SetElementValue(ns + key, $"=IIf({lengths.Groups[1].Value}, {multi}, {single})");
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_WrapInset")]
    private static extern void SetWrapInset(PageText text, float points);

    internal void Justify(Pages pages)
    {
        for (int page = 0; page < pages.Count; page++)
            foreach (PageItem item in pages[page])
            {
                if (item is not PageText text || text.Bookmark?.StartsWith(bookmarkPrefix, StringComparison.Ordinal) != true) continue;
                string bookmark = text.Bookmark;
                int end = bookmark.IndexOf('|');
                if (end < 0 || !justified.TryGetValue(bookmark[..end], out float right)) continue;
                text.Bookmark = end == bookmark.Length - 1 ? null! : bookmark[(end + 1)..];
                var style = (StyleInfo)text.SI.Clone();
                SetWrapInset(text, Math.Max(0, style.PaddingRight - right));
                style.PaddingRight = right;
                text.SI = style;
            }
    }

    internal static bool Points(string? value, out double points)
    {
        points = 0;
        return value?.EndsWith("pt", StringComparison.Ordinal) == true &&
            double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out points);
    }

    // A public signature lets the RDL evaluator bind this expression in the current print job.
    public static string Measure(int index, double size, string family, string weight, string italic, string metric, double initial)
    {
        var job = Active.Value ?? throw new InvalidOperationException("Missing report font layout.");
        var placement = job.fonts[index];
        var original = placement.Font;
        if (!(size is >= 1 and <= 255)) size = original.FontSize ?? 10;
        var font = original with
        {
            FontSize = size,
            FontName = string.IsNullOrEmpty(family) ? original.FontName : family,
            Bold = string.IsNullOrEmpty(weight) ? original.Bold : weight == "Bold",
            Italic = string.IsNullOrEmpty(italic) ? original.Italic : italic == "Italic"
        };
        double points = metric switch
        {
            "FontSize" => PrintConditionalFormats.FontEmPoints(font.FontName, size, font.Bold, font.Italic),
            "LineHeight" => LinePitch(job.converter, font, size) is { } pitch ? pitch * font.LineSpacing : initial,
            "PaddingLeft" => Math.Max(0, initial + (job.BreakInset(font, placement.Width, placement.Room).Left - placement.Left) / 20d),
            "PaddingRight" => Math.Max(0, initial + (job.BreakInset(font, placement.Width, placement.Room).Right - placement.Right) / 20d),
            "PaddingTop" => initial + Offset(false),
            "PaddingBottom" => initial - Offset(false),
            "PaddingTopMultiline" => initial + Offset(true),
            "PaddingBottomMultiline" => initial - Offset(true),
            _ => throw new ArgumentException("Unknown report font measurement.")
        };
        return points.ToString("0.###", CultureInfo.InvariantCulture) + "pt";

        double Offset(bool multiline)
        {
            bool text = multiline || original.IsTextObject || original.InterpretsHtml;
            return (Baseline(job.converter, font with { IsTextObject = text }) -
                Baseline(job.converter, original with { IsTextObject = text })) / 20d;
        }
    }
}
