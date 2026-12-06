using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;
using UglyToad.PdfPig;

namespace RptStudio.Printing;

internal sealed class PrintCaptionDecorations
{
    private readonly string prefix = "RptStudioStrike" + Guid.NewGuid().ToString("N");
    internal bool HasCaptions { get; private set; }

    internal string Mark(ReportLayout? layout, string rdl)
    {
        if (layout == null) return rdl;
        var names = layout.Sections.SelectMany(section => section.Objects)
            .Where(obj => obj.CanEditParagraphs && obj.Font?.Strikeout == true && obj.Name.Length > 0)
            .Select(obj => RdlConverter.SubreportRdlName("", obj.Name)).ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var box in doc.Descendants(ns + "Textbox").Where(box => names.Contains((string?)box.Attribute("Name") ?? "")))
        {
            var bookmark = box.Element(ns + "Bookmark")?.Value;
            var original = bookmark?.StartsWith('=') == true ? bookmark[1..] : "\"" + bookmark?.Replace("\"", "\"\"") + "\"";
            box.SetElementValue(ns + "Bookmark", $"=\"{prefix}\" & ({original})");
            HasCaptions = true;
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    internal async Task Apply(Report report, Pages pages)
    {
        // The RDL text style has a single decoration. A caption with both marks keeps its
        // underline and takes only the strike vectors from the same PDF renderer and layout.
        using var strokes = new StrokePages(report);
        var owners = new List<PageText>();
        foreach (Page page in pages)
        foreach (var box in page.OfType<PageText>())
        {
            if (box.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
            box.Bookmark = box.Bookmark.Length == prefix.Length ? null! : box.Bookmark[prefix.Length..];
            IEnumerable<PageText> runs = [box];
            if (box is PageTextHtml html)
            {
                await html.Build(pages.G);
                runs = html.OfType<PageText>();
            }
            Page? strike = null;
            foreach (var text in runs.Where(text => !string.IsNullOrEmpty(text.Text)))
            {
                var style = (StyleInfo)text.SI.Clone();
                bool both = style.TextDecoration == TextDecorationEnum.Underline;
                style.TextDecoration = TextDecorationEnum.LineThrough;
                if (!both)
                {
                    text.SI = style;
                    continue;
                }

                if (strike == null)
                {
                    strike = new Page(strokes.Count + 1);
                    strokes.AddPage(strike);
                    owners.Add(box);
                }
                var copy = (PageText)text.Clone();
                style.BStyleLeft = style.BStyleRight = style.BStyleTop = style.BStyleBottom = BorderStyleEnum.None;
                style.BackgroundImage = null!;
                copy.SI = style;
                copy.HyperLink = copy.Tooltip = null!;
                strike.AddObject(copy);
            }
        }
        if (owners.Count == 0) return;
        using var buffer = new MemoryStreamGen();
        await report.RunRenderPdf(buffer, strokes);
        var stream = buffer.GetStream();
        stream.Position = 0;
        using var pdf = PdfDocument.Open(stream, new ParsingOptions { ClipPaths = true });
        foreach (var page in pdf.GetPages())
        {
            var box = owners[page.Number - 1];
            var lines = new List<PageItem>();
            foreach (var path in page.Paths)
            {
                if (!path.IsStroked || path.StrokeColor == null || path.GetBoundingRectangle() is not { } rect) continue;
                var (red, green, blue) = path.StrokeColor.ToRGBValues();
                var ink = System.Drawing.Color.FromArgb((int)Math.Round(red * 255), (int)Math.Round(green * 255), (int)Math.Round(blue * 255));
                lines.Add(new PageLine
                {
                    Page = box.Page, ZIndex = box.ZIndex, X = (float)rect.Left, X2 = (float)rect.Right,
                    Y = (float)(page.Height - rect.Top), Y2 = (float)(page.Height - rect.Bottom),
                    SI = new StyleInfo { BColorTop = ink, BStyleTop = BorderStyleEnum.Solid, BWidthTop = (float)path.LineWidth }
                });
            }
            var items = Items(box.Page);
            items.InsertRange(items.IndexOf(box) + 1, lines);
        }
    }

    // Pages.Dispose also closes its Report. The real pages still own and use that report.
    private sealed class StrokePages(Report report) : Pages(report), IDisposable
    {
        public new void Dispose()
        {
            foreach (Page page in this) page.Dispose();
            CleanUp();
        }
    }

    // Insert after the owning caption in the final paint order so overlapping objects retain their stacking.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
