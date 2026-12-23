using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Forms.Drawing;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Apply Crystal's cap to the displayed value before the engine measures a detail row.
// Each placement keeps its own cap, while grouping, sorting and other controls see the full value.
internal sealed class PrintLineLimits : IDisposable
{
    private const string RdlType = "RptStudio.Printing.PrintLineLimits";
    private delegate string[] MeasureText(PageText text, Graphics graphics, out float[] widths, out bool[] broken);
    private static readonly MethodInfo Measure = PrintPdf.Renderer.BaseType!.GetMethod("MeasureString", BindingFlags.NonPublic | BindingFlags.Instance,
        [typeof(PageText), typeof(Graphics), typeof(float[]).MakeByRefType(), typeof(bool[]).MakeByRefType()])!;

    // Embedded placements instantiate their own RDL Report but share the parent's print job.
    private static readonly AsyncLocal<PrintLineLimits?> Active = new();
    private readonly PrintLineLimits? previous;
    private readonly Bitmap bitmap = new(10, 10);
    private readonly Graphics graphics;
    private readonly MemoryStreamGen output = new();
    private readonly IDisposable renderer;
    private readonly MeasureText measure;

    static PrintLineLimits() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintLineLimits));

    internal PrintLineLimits(Report report)
    {
        previous = Active.Value;
        graphics = Graphics.FromImage(bitmap);
        // Use the pinned PDF renderer's own word, glyph and font-fallback measurements.
        renderer = PrintPdf.Create(report, output);
        measure = Measure.CreateDelegate<MeasureText>(renderer);
        Active.Value = this;
    }

    internal string[] Lines(PageText text) => measure(text, graphics, out _, out _);

    public void Dispose()
    {
        Active.Value = previous;
        renderer.Dispose();
        output.Dispose();
        graphics.Dispose();
        bitmap.Dispose();
    }

    internal static void Mark(ReportDefinition report, ref PrintConditionalFormats.Plan? plan)
    {
        foreach (var obj in report.Sections.SelectMany(s => s.Objects))
        {
            if (obj is SubreportObject { Report: { } child }) Mark(child, ref plan);
            if (obj is not (TextObject or FieldObject) || obj.Format is not { CanGrow: true, MaxLines: > 0 }) continue;
            (plan ??= new()).Target(obj).MaxLines = obj.Format.MaxLines;
        }
    }

    internal static void Apply(XElement box, XElement style, int count)
    {
        XNamespace ns = box.Name.Namespace;
        if (box.Element(ns + "Value") is not { } value || style.Element(ns + "Format")?.Value == "html") return;
        double width = FrameWidth(box);
        if (width <= 0) return;
        string left = style.Element(ns + "PaddingLeft")?.Value ?? "0pt";
        string right = style.Element(ns + "PaddingRight")?.Value ?? "0pt";
        string wrap = box.Element(ns + "Custom")?.Element(ns + "WrapInset")?.Value ?? "0pt";
        string usable = left.StartsWith('=') || right.StartsWith('=') || wrap.StartsWith('=')
            ? FormattableString.Invariant($"{RdlType}.ContentWidth({width:R}, {Expression(left)}, {Expression(right)}, {Expression(wrap)})")
            : ContentWidth(width, left, right, wrap).ToString("R", CultureInfo.InvariantCulture);
        string Argument(string name, string fallback) => Expression(style.Element(ns + name)?.Value ?? fallback);
        string args = string.Join(", ", Expression(value.Value), count.ToString(CultureInfo.InvariantCulture),
            usable, Argument("FontFamily", "Arial"),
            Argument("FontSize", "10pt"), Argument("FontWeight", "Normal"), Argument("FontStyle", "Normal"));
        value.Value = "=" + RdlType + ".Limit(" + args + ")";
    }

    internal static double FrameWidth(XElement box)
    {
        XNamespace ns = box.Name.Namespace;
        if (box.Element(ns + "Width") is { } size) return Points(size.Value);
        if (box.Parent?.Parent is { Name.LocalName: "TableCell" } cell && cell.Ancestors(ns + "Table").FirstOrDefault() is { } table)
        {
            int Span(XElement c) => (int?)c.Element(ns + "ColSpan") ?? 1;
            int first = cell.ElementsBeforeSelf(ns + "TableCell").Sum(Span);
            return table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Skip(first).Take(Span(cell))
                .Sum(column => Points(column.Element(ns + "Width")!.Value));
        }
        return 0;
    }

    public static double ContentWidth(double width, string left, string right, string wrap) =>
        Math.Max(1, width - Points(left) - Points(right) - Points(wrap));

    private static string Expression(string value) => value.StartsWith('=') ? value[1..] : "\"" + value.Replace("\"", "\"\"") + "\"";
    internal static double Points(string? value) => value is { Length: > 2 } &&
        double.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var points) ? points : 0;

    // The same cap for a text with first-line indents, which the engine lays out as html: count the lines it makes
    // of the markup, and cut the text after the last letter of the last line that fits.
    internal static string LimitIndented(string text, string markup, int count, double width, string tabs, string family, string size, string weight, string fontStyle)
    {
        var active = Active.Value ?? throw new InvalidOperationException("Missing print layout for the line limit.");
        var html = new PageTextHtml(markup) { W = (float)width, SI = Style(family, size, weight, fontStyle) };
        SetTabStops(html, (float)Points(tabs));
        return active.LimitIndented(text, count, html);
    }

    // For a value that replaces the text of an item on the page.
    internal string LimitIndented(string text, string markup, int count, PageText item, float width, StyleInfo style)
    {
        var html = new PageTextHtml(markup) { W = width, SI = style };
        SetWrapInset(html, WrapInset(item));
        if (item is PageTextHtml replaced) SetTabStops(html, TabStops(replaced));
        return LimitIndented(text, count, html);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_WrapInset")]
    private static extern float WrapInset(PageText text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_WrapInset")]
    private static extern void SetWrapInset(PageText text, float points);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_TabStopInterval")]
    private static extern float TabStops(PageTextHtml text);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_TabStopInterval")]
    private static extern void SetTabStops(PageTextHtml text, float points);

    private string LimitIndented(string text, int count, PageTextHtml html)
    {
        html.Build(graphics).GetAwaiter().GetResult();
        var lines = html.OfType<PageText>().Where(run => run.Text.Length > 0).GroupBy(run => run.Y).OrderBy(line => line.Key)
            .Select(line => line.Sum(run => run.Text.Count(c => !char.IsWhiteSpace(c)))).ToArray();
        if (lines.Length <= count) return text;
        int letters = lines.Take(count).Sum(), end = 0;
        for (; letters > 0 && end < text.Length; end++)
            if (!char.IsWhiteSpace(text[end])) letters--;
        // Blank lines count too. Without a line of text before them, the first one needs no line break.
        int blank = lines.Take(count).Reverse().TakeWhile(line => line == 0).Count();
        return text[..end] + new string('\n', end == 0 ? blank - 1 : blank);
    }

    private static StyleInfo Style(string family, string size, string weight, string fontStyle) => new()
    {
        FontFamily = family,
        FontSize = (float)Points(size),
        FontWeight = StyleInfo.GetFontWeight(weight, FontWeightEnum.Normal),
        FontStyle = StyleInfo.GetFontStyle(fontStyle, FontStyleEnum.Normal)
    };

    // The RDL expression parser binds registered static methods by their public signatures.
    public static object? Limit(object? value, int count, double width, string family, string size, string weight, string fontStyle)
    {
        if (value is not string { Length: > 0 } text) return value;
        var active = Active.Value ?? throw new InvalidOperationException("Missing print layout for the line limit.");
        var item = new PageText(text)
        {
            W = (float)width,
            SI = Style(family, size, weight, fontStyle)
        };
        var lines = active.measure(item, active.graphics, out _, out _);
        return lines.Length <= count ? text : string.Join("\n", lines.Take(count).Select(line => line.TrimEnd(' ')));
    }
}
