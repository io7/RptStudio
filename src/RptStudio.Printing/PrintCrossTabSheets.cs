using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A matrix can grow past the physical page on the right. Lay out and calculate
// the whole matrix first, then carry complete columns to additional sheets.
// The ordinary page count and page-scoped calculations are vertical.
internal sealed class PrintCrossTabSheets(PageLayout paper)
{
    private readonly Dictionary<string, int> marks = new(StringComparer.Ordinal);
    internal bool Active => marks.Count != 0;

    internal string Mark(string rdl)
    {
        if (!rdl.Contains("<Matrix ", StringComparison.Ordinal)) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        string prefix = "RptStudioGrid" + Guid.NewGuid().ToString("N");
        foreach (var matrix in document.Descendants(ns + "Matrix"))
        {
            // Only the column headings and the values move. The title and
            // row captions stay on the first sheet.
            var boxes = matrix.Elements().Where(x => x.Name == ns + "MatrixRows" || x.Name == ns + "ColumnGroupings")
                .Descendants(ns + "Textbox").ToList();
            if (boxes.Count == 0 || boxes.Any(b => b.Element(ns + "ToolTip") != null)) continue;
            string mark = prefix + marks.Count.ToString(CultureInfo.InvariantCulture);
            int across = matrix.Element(ns + "MatrixColumns")?.Elements(ns + "MatrixColumn").Count() ?? 1;
            marks.Add(mark, Math.Max(1, across));
            foreach (var box in boxes) box.Add(new XElement(ns + "ToolTip", mark));
        }
        return Active ? document.ToString(SaveOptions.DisableFormatting) : rdl;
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
            foreach (var grid in items.Where(i => i.Tooltip != null && marks.ContainsKey(i.Tooltip)).GroupBy(i => i.Tooltip))
            {
                foreach (var item in grid) item.Tooltip = null!;
                if (grid.All(c => c.X + c.W <= right + 0.05f)) continue;
                float shift = 0;
                int sheet = 0;
                // A single region may span several adjacent measures. The
                // matrix repeats its static columns once per dynamic group.
                foreach (var group in grid.GroupBy(c => c.X).OrderBy(g => g.Key).Chunk(marks[grid.Key]))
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
            if (destinations.Count == 0) { output.Add(items); continue; }

            int start = output.Count;
            int last = destinations.Values.Max();
            for (int i = 0; i <= last; i++) output.Add([]);
            foreach (var item in items) output[start + destinations.GetValueOrDefault(item)].Add(item);
        }

        // Retain paint order and position. Adding the objects to a page through
        // AddObject would apply that page's layout offsets a second time.
        if (output.Count == pages.Count) return;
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
