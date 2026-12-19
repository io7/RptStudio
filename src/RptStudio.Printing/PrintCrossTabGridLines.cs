using System.Drawing;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

internal sealed partial class PrintCrossTabSheets
{
    internal bool HasHairlines { get; private set; }

    // A single-level grid stacks measures in static rows. The converter adds an
    // empty one-twip column beside the row caption for the static labels.
    private static bool StackedLabels(XElement matrix, out XElement[] boxes, out int depth)
    {
        boxes = [];
        depth = 0;
        XNamespace ns = matrix.Name.Namespace;
        var rows = matrix.Element(ns + "RowGroupings")?.Elements(ns + "RowGrouping").ToArray();
        if (rows is not [var captions, var stack] || captions.Element(ns + "DynamicRows") == null ||
            matrix.Element(ns + "ColumnGroupings")?.Elements(ns + "ColumnGrouping").Count() != 1 ||
            stack.Element(ns + "StaticRows") is not { } labels || stack.Element(ns + "Width")?.Value != "0.05pt") return false;
        depth = labels.Elements(ns + "StaticRow").Count();
        if (depth < 2 || matrix.Element(ns + "MatrixRows")?.Elements(ns + "MatrixRow").Count() != depth) return false;
        boxes = rows.Descendants(ns + "Textbox").ToArray();
        return boxes.All(b => b.Element(ns + "ToolTip") == null);
    }

    // Use the final positions so a header, a total and a repeated placement
    // share the same boundaries as their printed values. Leave partial grids
    // and custom borders to the renderer.
    private static void FrameStacks(Grid grid, IGrouping<int, PageItem> sheet, Dictionary<PageItem, List<PageLine>> frames)
    {
        // Every occurrence of a group footer has its own row of column headings.
        var order = sheet.Select((cell, index) => (cell, index)).ToDictionary(p => p.cell, p => p.index);
        var rows = sheet.GroupBy(c => c.Y).OrderBy(b => b.Key).Select(b => b.OrderBy(c => c.X).ToArray()).ToArray();
        int start = -1;
        for (int i = 0; i <= rows.Length; i++)
        {
            if (i < rows.Length && rows[i][0].Tooltip != grid.Header) continue;
            if (start >= 0) Frame(grid, rows[start..i], sheet.Key == 0, order, frames);
            start = i;
        }
    }

    private static void Frame(Grid grid, PageItem[][] bands, bool hasLabels, Dictionary<PageItem, int> order,
        Dictionary<PageItem, List<PageLine>> frames)
    {
        int depth = grid.Depth;
        if (bands.Length <= depth || (bands.Length - 1) % depth != 0) return;
        var group = bands.SelectMany(b => b).ToArray();
        if (!group.All(c => c is PageText && DefaultGrid(c.SI))) return;
        var header = bands[0];
        if (header.Any(c => c.Tooltip != grid.Header || c.W <= 0 || c.H != header[0].H)) return;
        for (int i = 1; i < header.Length; i++)
            if (Math.Abs(header[i - 1].X + header[i - 1].W - header[i].X) > 0.01f) return;
        var stub = bands[1][0];
        var y = new List<float>();
        for (int i = 1; i < bands.Length; i++)
        {
            var row = bands[i];
            bool first = (i - 1) % depth == 0;
            int skip = hasLabels ? first ? 2 : 1 : 0;
            var previous = bands[i - 1][0];
            if (row.Length != header.Length + skip || Math.Abs(previous.Y + previous.H - row[0].Y) > 0.01f) return;
            if (hasLabels)
            {
                var spacer = row[skip - 1];
                if (first && (row[0].Tooltip != grid.Label || row[0].X != stub.X || row[0].W != stub.W)) return;
                if (spacer.Tooltip != grid.Label || Math.Abs(spacer.W - 0.05f) > 0.001f ||
                    Math.Abs(spacer.X + spacer.W - row[skip].X) > 0.01f) return;
            }
            for (int j = 0; j < header.Length; j++)
            {
                var value = row[skip + j];
                if (value.Tooltip != grid.Value || value.X != header[j].X || value.W != header[j].W || value.H != row[0].H) return;
            }
            if (first) y.Add(row[0].Y);
        }
        y.Add(bands[^1][0].Y + bands[^1][0].H);
        var x = header.Select(c => c.X).Append(header[^1].X + header[^1].W).ToArray();
        float top = header[0].Y;
        // Paint after the last cell of this occurrence and before later objects.
        var owner = group.MaxBy(item => order[item])!;
        var lines = new List<PageLine>();
        foreach (var column in x)
        {
            Line(column, top, column, y[0]);
            Line(column, y[0], column, y[^1]);
        }
        if (hasLabels) Line(stub.X, y[0], stub.X, y[^1]);
        Line(x[0], top, x[^1], top);
        foreach (var row in y)
        {
            if (hasLabels) Line(stub.X, row, x[0], row);
            Line(x[0], row, x[^1], row);
        }
        foreach (var item in group)
        {
            var style = (StyleInfo)item.SI.Clone();
            style.BStyleTop = style.BStyleBottom = style.BStyleRight = style.BStyleLeft = BorderStyleEnum.None;
            item.SI = style;
        }
        frames.Add(owner, lines);

        void Line(float a, float b, float c, float d) => lines.Add(new PageLine
        {
            Page = owner.Page, ZIndex = owner.ZIndex, X = a, Y = b, X2 = c, Y2 = d,
            // Same marker as PrintLinePatterns. A literal zero would omit the line.
            SI = new StyleInfo { BColorTop = Color.Black, BStyleTop = BorderStyleEnum.Solid, BWidthTop = 0.028f }
        });
    }

    private static bool DefaultGrid(StyleInfo s) =>
        s.BStyleTop == BorderStyleEnum.Solid && s.BStyleBottom == s.BStyleTop &&
        s.BStyleLeft == s.BStyleTop && s.BStyleRight == s.BStyleTop &&
        s.BWidthTop == 0.25f && s.BWidthBottom == 0.25f && s.BWidthLeft == 0.25f && s.BWidthRight == 0.25f &&
        s.BColorTop.ToArgb() == Color.Black.ToArgb() && s.BColorBottom.ToArgb() == Color.Black.ToArgb() &&
        s.BColorLeft.ToArgb() == Color.Black.ToArgb() && s.BColorRight.ToArgb() == Color.Black.ToArgb();
}
