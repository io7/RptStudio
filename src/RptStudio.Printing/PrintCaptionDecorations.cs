using System.Drawing;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
using UglyToad.PdfPig;
using ReportDefinition = Majorsilence.Crystal.Model.ReportDefinition;

namespace RptStudio.Printing;

internal sealed partial class PrintCaptionDecorations
{
    [GeneratedRegex(@"^(.+)_Line\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex LineOfText();
    private const string Tag = "RptStudioStrike";
    internal const string MarkStart = "=\"" + Tag;
    private readonly string prefix = Tag + Guid.NewGuid().ToString("N");
    internal bool HasCaptions { get; private set; }

    internal string Mark(ReportDefinition report, ReportLayout? layout, string rdl)
    {
        if (layout == null) return rdl;
        var labels = layout.Sections.SelectMany(section => section.Objects).Where(o => o.Name.Length > 0).ToArray();
        string PrintName(LayoutObject obj) => PrintBandPlaces.PrintName(report, obj.Name, obj.Bounds);
        var names = labels.Where(obj => obj.CanEditParagraphs && obj.Font?.Strikeout == true).Select(PrintName).ToHashSet(StringComparer.Ordinal);
        var mixed = labels.Where(o => o.PrintedElements?.Any(e => (e.Font.Underline || e.FontRules.Any(r => r.Property == "Underline")) &&
                (e.Font.Strikeout || e.FontRules.Any(r => r.Property == "Strikeout"))) == true)
            .Select(PrintName).ToHashSet(StringComparer.Ordinal);
        // PrintTextElements writes this for a run with both decorations.
        const string both = "text-decoration:overline";
        if (names.Count == 0 && mixed.Count == 0 && !rdl.Contains(both, StringComparison.Ordinal)) return rdl;
        var own = labels.Where(obj => obj.Kind is "Text" or "Field" or "Field heading").Select(obj => RdlConverter.SubreportRdlName("", obj.Name)).ToHashSet(StringComparer.Ordinal);
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var box in doc.Descendants(ns + "Textbox"))
        {
            string name = (string?)box.Attribute("Name") ?? "";
            // The converter divides a text with lines in several fonts and copies each text for an empty result: Text1_Line2_NoRows.
            string text = PrintTextElements.IsForEmptyResult(box) ? name[..^PrintTextElements.NoRows.Length] : name;
            if (!own.Contains(text) && LineOfText().Match(text) is { Success: true } line) text = line.Groups[1].Value;
            bool perRun = mixed.Contains(text) || box.Element(ns + "Value")?.Value.Contains(both, StringComparison.Ordinal) == true;
            if (!perRun && !names.Contains(text)) continue;
            var bookmark = box.Element(ns + "Bookmark")?.Value;
            var original = bookmark?.StartsWith('=') == true ? bookmark[1..] : "\"" + bookmark?.Replace("\"", "\"\"") + "\"";
            box.SetElementValue(ns + "Bookmark", $"=\"{prefix}{(perRun ? 'R' : 'T')}\" & ({original})");
            HasCaptions = true;
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    internal async Task Apply(Report report, Pages pages, PrintSubreportEdges? edges = null, PrintObjectLooks? looks = null)
    {
        // The RDL text style has a single decoration. A caption with both marks keeps its
        // underline and takes only the strike vectors from the same PDF renderer and layout.
        const int batchSize = 16;
        for (int first = 0; first < pages.Count; first += batchSize)
        {
            using var strokes = new PrintPdf.BorrowedPages(report);
            var owners = new List<List<Ink>>();
            for (int i = first; i < Math.Min(pages.Count, first + batchSize); i++)
            {
                var page = new Page(strokes.Count + 1);
                var ink = new List<Ink>();
                foreach (var box in pages[i].OfType<PageText>())
                {
                    if (box.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                    bool perRun = box.Bookmark[prefix.Length] == 'R';
                    box.Bookmark = box.Bookmark.Length == prefix.Length + 1 ? null! : box.Bookmark[(prefix.Length + 1)..];
                    var text = looks?.TurnOf(box)?.Text as PageText ?? box;
                    if (text is PageTextHtml html)
                    {
                        await html.Build(pages.G);
                        foreach (var run in html.OfType<PageText>())
                        {
                            if (perRun)
                            {
                                if (run.SI.TextDecoration != TextDecorationEnum.Overline) continue;
                                run.SI = (StyleInfo)run.SI.Clone();
                                run.SI.TextDecoration = TextDecorationEnum.Underline;
                            }
                            Decorate(box, run, page, ink);
                        }
                    }
                    else if (!perRun) Decorate(box, text, page, ink);
                }
                if (ink.Count == 0) continue;
                strokes.AddPage(page);
                owners.Add(ink);
            }
            if (owners.Count > 0) await AddStrokes(report, strokes, owners, edges, looks);
        }
    }

    private sealed record Ink(PageText Box, Color Color);

    private static void Decorate(PageText box, PageText text, Page page, List<Ink> ink)
    {
        if (string.IsNullOrEmpty(text.Text)) return;
        var style = (StyleInfo)text.SI.Clone();
        bool both = style.TextDecoration == TextDecorationEnum.Underline;
        style.TextDecoration = TextDecorationEnum.LineThrough;
        if (!both)
        {
            text.SI = style;
            return;
        }

        // A private RGB index identifies the owner even when captions overlap on the same
        // page. The final line uses the original ink. The scratch PDF never leaves this call.
        style.Color = Color.FromArgb(unchecked((int)0xff000000) | ink.Count);
        ink.Add(new(box, text.SI.Color));
        style.BStyleLeft = style.BStyleRight = style.BStyleTop = style.BStyleBottom = BorderStyleEnum.None;
        style.BackgroundImage = null!;
        var copy = (PageText)text.Clone();
        copy.SI = style;
        copy.HyperLink = copy.Tooltip = null!;
        page.AddObject(copy);
    }

    private static async Task AddStrokes(Report report, Pages strokes, List<List<Ink>> owners, PrintSubreportEdges? edges, PrintObjectLooks? looks)
    {
        using var buffer = new MemoryStreamGen();
        await PdfCulture.Write(() => PrintPdf.WritePages(report, buffer, strokes));
        var stream = buffer.GetStream();
        stream.Position = 0;
        using var pdf = PdfDocument.Open(stream, new ParsingOptions { ClipPaths = true });
        foreach (var page in pdf.GetPages())
        {
            var ink = owners[page.Number - 1];
            var lines = new Dictionary<PageText, List<PageItem>>();
            foreach (var path in page.Paths)
            {
                if (!path.IsStroked || path.StrokeColor == null || path.GetBoundingRectangle() is not { } rect) continue;
                var (red, green, blue) = path.StrokeColor.ToRGBValues();
                int index = ((int)Math.Round(red * 255) << 16) | ((int)Math.Round(green * 255) << 8) | (int)Math.Round(blue * 255);
                var owner = ink[index];
                if (!lines.TryGetValue(owner.Box, out var after)) lines.Add(owner.Box, after = []);
                after.Add(new PageLine
                {
                    Page = owner.Box.Page, ZIndex = owner.Box.ZIndex, X = (float)rect.Left, X2 = (float)rect.Right,
                    Y = (float)(page.Height - rect.Top), Y2 = (float)(page.Height - rect.Bottom),
                    SI = new StyleInfo { BColorTop = owner.Color, BStyleTop = BorderStyleEnum.Solid, BWidthTop = (float)path.LineWidth }
                });
            }
            foreach (var (box, after) in lines)
            {
                var items = Items(box.Page);
                items.InsertRange(items.IndexOf(box) + 1, after);
                if (edges != null)
                    foreach (var line in after) edges.CopyMark(box, line);
                foreach (var line in after) looks?.TurnWith(box, line);
            }
        }
    }

    // Insert after the owning caption in the final paint order so overlapping objects retain their stacking.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
