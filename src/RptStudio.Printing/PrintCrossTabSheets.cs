using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A matrix can grow past the physical page on the right. Lay out and calculate
// the whole matrix first, then carry complete columns to additional sheets.
// The ordinary page count and page-scoped calculations are vertical.
internal sealed partial class PrintCrossTabSheets(PageLayout paper)
{
    private sealed class Grid(string id, int across)
    {
        internal string Header { get; } = id + "H";
        internal string Label { get; } = id + "L";
        internal string Value { get; } = id + "V";
        internal int Across { get; } = across;
        internal int Depth { get; set; }
        internal float TotalWidth { get; init; }
    }

    private readonly Dictionary<string, Grid> marks = new(StringComparer.Ordinal);
    internal bool Active => marks.Count != 0;

    internal string Mark(string rdl, ReportDefinition? report = null)
    {
        if (!rdl.Contains("<Matrix ", StringComparison.Ordinal)) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        string prefix = "RptStudioGrid" + Guid.NewGuid().ToString("N");
        foreach (var matrix in document.Descendants(ns + "Matrix"))
        {
            // Only the column headings and the values move. The title and
            // row captions stay on the first sheet.
            var headings = matrix.Elements(ns + "ColumnGroupings").Descendants(ns + "Textbox").ToArray();
            var values = matrix.Elements(ns + "MatrixRows").Descendants(ns + "Textbox").ToArray();
            if (headings.Length + values.Length == 0 || headings.Concat(values).Any(b => b.Element(ns + "ToolTip") != null)) continue;
            string mark = prefix + marks.Count.ToString(CultureInfo.InvariantCulture);
            int across = matrix.Element(ns + "MatrixColumns")?.Elements(ns + "MatrixColumn").Count() ?? 1;
            var grid = new Grid(mark, Math.Max(1, across)) { TotalWidth = TrailingWidth(matrix, report) };
            MarkCells(grid.Header, headings);
            MarkCells(grid.Value, values);
            if (across == 1 && StackedLabels(matrix, out var labels, out int depth))
            {
                grid.Depth = depth;
                MarkCells(grid.Label, labels);
            }

            void MarkCells(string key, XElement[] boxes)
            {
                marks.Add(key, grid);
                foreach (var box in boxes) box.Add(new XElement(ns + "ToolTip", key));
            }
        }
        return Active ? document.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // The RDL matrix gives its subtotal the same width as a data column. A
    // report-footer grid can store a different width for its final column.
    private static float TrailingWidth(XElement matrix, ReportDefinition? report)
    {
        XNamespace ns = matrix.Name.Namespace;
        if (report == null || matrix.Element(ns + "ColumnGroupings")?.Descendants(ns + "Subtotal").ToArray()
            is not [var total] || (string?)total.Element(ns + "Position") == "Before") return 0;
        string? name = (string?)matrix.Attribute("Name");
        var matches = report.Sections.Where(s => s.Type == SectionType.ReportFooter)
            .SelectMany(s => s.Objects.OfType<CrossTabObject>())
            .Where(g => RdlConverter.SubreportRdlName("", g.Name) == name).Take(2).ToArray();
        if (matches is not [{ RowGroupFields.Count: 1, ColumnGroupFields.Count: 1, Cells.Count: 1 } grid]) return 0;
        var widths = grid.CellLayouts.Where(c => c.ColumnLevel == 0).Select(c => c.Box.Width).Distinct().ToArray();
        return widths is [> 0] && grid.CellLayouts.Any(c => c.ColumnLevel == 1 && c.Box.Width != widths[0])
            ? widths[0] / 20f : 0;
    }

    internal void Split(Pages pages)
    {
        if (!Active) return;
        float left = paper.LeftMarginTwips / 20f;
        float right = pages.PageWidth - paper.RightMarginTwips / 20f;
        var output = new List<List<PageItem>>();
        foreach (Page page in pages)
        {
            var items = Items(page);
            var destinations = new Dictionary<PageItem, int>();
            var frames = new Dictionary<PageItem, List<PageLine>>();
            foreach (var grid in items.Where(i => i.Tooltip != null && marks.ContainsKey(i.Tooltip)).GroupBy(i => marks[i.Tooltip]))
            {
                var moving = grid.Where(c => c.Tooltip != grid.Key.Label);
                if (grid.Key.TotalWidth > 0)
                {
                    float totalX = grid.Max(item => item.X);
                    foreach (var cell in moving.Where(item => item.X == totalX)) cell.W = grid.Key.TotalWidth;
                }
                if (moving.Any(c => c.X + c.W > right + 0.05f)) AssignColumns(moving, grid.Key.Across);
                if (grid.Key.Depth > 1)
                    foreach (var sheet in grid.GroupBy(item => destinations.GetValueOrDefault(item)))
                        FrameStacks(grid.Key, sheet, frames);
                foreach (var item in grid) item.Tooltip = null!;
            }

            void AssignColumns(IEnumerable<PageItem> moving, int across)
            {
                float shift = 0;
                int sheet = 0;
                // A single region may span several adjacent measures. The
                // matrix repeats its static columns once per dynamic group.
                foreach (var group in moving.GroupBy(c => c.X).OrderBy(g => g.Key).Chunk(across))
                {
                    float x = group[0].Key;
                    float width = group.Max(c => c.Key + c.Max(cell => cell.W)) - x;
                    if (x + width - shift > right + 0.05f)
                    {
                        if (width > right - left + 0.05f)
                            throw new ArgumentException("A cross-tab column is wider than the printable page. Choose a wider paper size.");
                        shift = x - left;
                        sheet++;
                    }
                    if (sheet == 0) continue;
                    foreach (var cell in group.SelectMany(c => c))
                    {
                        cell.X -= shift;
                        destinations.Add(cell, sheet);
                    }
                }
            }
            if (destinations.Count == 0 && frames.Count == 0) { output.Add(items); continue; }

            int start = output.Count;
            int last = destinations.Values.DefaultIfEmpty().Max();
            for (int i = 0; i <= last; i++) output.Add([]);
            foreach (var item in items)
            {
                var target = output[start + destinations.GetValueOrDefault(item)];
                target.Add(item);
                if (frames.TryGetValue(item, out var lines)) target.AddRange(lines);
            }
            HasHairlines |= frames.Count > 0;
        }

        // Retain paint order and position. Adding the objects to a page through
        // AddObject would apply that page's layout offsets a second time.
        if (!HasHairlines && output.Count == pages.Count) return;
        while (pages.Count < output.Count) pages.AddPage(new Page(pages.Count + 1));
        for (int i = 0; i < output.Count; i++)
        {
            var page = pages[i];
            if (ReferenceEquals(Items(page), output[i])) continue;
            Items(page) = output[i];
            foreach (var item in output[i]) item.Page = page;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
