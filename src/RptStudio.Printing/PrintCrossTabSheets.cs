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
        // Column groupings with values, and all heading rows of one copy of the grid.
        internal int ColumnLevels { get; init; }
        internal int HeadingRows { get; init; }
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
            var groupings = matrix.Element(ns + "ColumnGroupings")?.Elements(ns + "ColumnGrouping").ToArray() ?? [];
            var grid = new Grid(mark, Math.Max(1, across))
            {
                TotalWidth = TrailingWidth(matrix, report),
                ColumnLevels = groupings.Count(g => g.Element(ns + "DynamicColumns") != null),
                HeadingRows = groupings.Length
            };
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
                if (moving.Any(c => c.X + c.W > right + 0.05f)) AssignColumns(moving.ToArray(), grid.Key);
                if (grid.Key.Depth > 1)
                    foreach (var sheet in grid.GroupBy(item => destinations.GetValueOrDefault(item)))
                        FrameStacks(grid.Key, sheet, frames);
                foreach (var item in grid) item.Tooltip = null!;
            }

            void AssignColumns(PageItem[] moving, Grid grid)
            {
                // A single region may span several adjacent measures. The
                // matrix repeats its static columns once per dynamic group.
                var chunks = moving.GroupBy(c => c.X).OrderBy(g => g.Key).Chunk(grid.Across)
                    .Select(g => (X: g[0].Key, End: g.Max(c => c.Key + c.Max(cell => cell.W)), Cells: g.SelectMany(c => c).ToArray()))
                    .ToArray();
                // Keep outer column groups together only for one copy of a grid with several column levels.
                // A grid in a group section can print several times on a page, each copy with its own columns.
                var blocks = grid.ColumnLevels > 1
                    ? Blocks(moving.Where(c => c.Tooltip == grid.Header), chunks.Select(c => c.X).ToArray(), grid.HeadingRows) : [];
                var origins = moving.ToDictionary(c => c, c => c.X);
                float shift = 0;
                int sheet = 0, first = 0;
                for (int i = 0; i < chunks.Length; i++)
                {
                    if (chunks[i].End - shift > right + 0.05f)
                    {
                        if (chunks[i].End - chunks[i].X > right - left + 0.05f)
                            throw new ArgumentException("A cross-tab column is wider than the printable page. Choose a wider paper size.");
                        // Start the sheet at the outermost group of this column that fits on one sheet,
                        // so that its heading stays above all of its columns.
                        int start = i;
                        foreach (var row in blocks)
                        {
                            var block = row.LastOrDefault(b => b.Start <= i);
                            if (block.End > i && block.Start > first &&
                                chunks[block.End - 1].End - chunks[block.Start].X <= right - left + 0.05f)
                            {
                                start = block.Start;
                                break;
                            }
                        }
                        shift = chunks[start].X - left;
                        sheet++;
                        first = start;
                        for (int j = start; j < i; j++) Place(j);
                    }
                    if (sheet > 0) Place(i);
                }

                void Place(int index)
                {
                    foreach (var cell in chunks[index].Cells)
                    {
                        cell.X = origins[cell] - shift;
                        destinations[cell] = sheet;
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

    // The column groups of each heading row above the innermost one, outermost first: a heading starts
    // a block of column chunks that runs to the next heading in its row. The matrix draws an outer
    // heading over its first column only, so the next heading marks where its group ends.
    private static List<(int Start, int End)[]> Blocks(IEnumerable<PageItem> headings, float[] columns, int headingRows)
    {
        var rows = headings.GroupBy(h => MathF.Round(h.Y * 2) / 2).OrderBy(g => g.Key).ToArray();
        var result = new List<(int Start, int End)[]>();
        if (rows.Length != headingRows) return result;
        for (int r = 0; r < rows.Length - 1; r++)
        {
            var starts = rows[r].Select(h => Array.FindLastIndex(columns, x => x <= h.X + 0.05f)).Where(i => i >= 0)
                .Distinct().Order().ToArray();
            if (starts.Length == 0) continue;
            result.Add(starts.Select((start, i) => (start, i + 1 < starts.Length ? starts[i + 1] : columns.Length)).ToArray());
        }
        return result;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
