using System.Drawing;
using System.Runtime.CompilerServices;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// SP40 strokes upright lines (vertical lines and zero-length vertical points) half their
// printed width to the right of their bounds, and strokes BoxObjects half their printed
// width inside each stroked edge (R-020 / R-064). Horizontal lines are already offset by
// the converter, diagonal lines and 0-width hairline dashed/dotted lines are unshifted,
// and box fills and drop shadows keep the original un-inset box bounds.
internal static class PrintDrawingStrokes
{
    // PrintLinePatterns marks hairline dashed/dotted lines with 0.01mm (~0.0283 pt) before
    // rewriting them to 0 w in the PDF stream. SP40 does not shift 0-width hairline strokes.
    private const float HairlineThresholdPoints = 0.03f;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> PageItems(Page page);

    internal static void Apply(Pages pages, PrintPaintOrder paintOrder, PrintSubreportEdges? edges = null)
    {
        if (!paintOrder.Active) return;
        foreach (Page page in pages)
        {
            var items = PageItems(page);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item is PageLine line)
                {
                    OffsetUprightLine(line);
                    continue;
                }
                if (item is PageRectangle box && paintOrder.IsBox(box))
                {
                    i += OffsetBoxStroke(page, items, i, box, edges);
                }
            }
            for (int i = 0; i < items.Count; i++)
                items[i].ItemNumber = i;
        }
    }

    private static void OffsetUprightLine(PageLine line)
    {
        if (MathF.Abs(line.X - line.X2) >= 0.001f) return;
        // RenderPdf_Raw.AddLine draws any PageLine whose BWidthTop > 0 even when RdlConverter
        // wrote BorderStyle Default = None (vertical Crystal lines carry their style on BorderLeft).
        if (line.SI is not { } si || si.BWidthTop <= HairlineThresholdPoints)
            return;
        float half = si.BWidthTop / 2f;
        line.X += half;
        line.X2 += half;
    }

    private static int OffsetBoxStroke(Page page, List<PageItem> items, int index, PageRectangle box, PrintSubreportEdges? edges)
    {
        if (box.W <= 0f || box.H <= 0f || box.SI is not { } si) return 0;
        bool top = si.BStyleTop != BorderStyleEnum.None && si.BWidthTop > 0f;
        bool bottom = si.BStyleBottom != BorderStyleEnum.None && si.BWidthBottom > 0f;
        bool left = si.BStyleLeft != BorderStyleEnum.None && si.BWidthLeft > 0f;
        bool right = si.BStyleRight != BorderStyleEnum.None && si.BWidthRight > 0f;
        if (!top && !bottom && !left && !right) return 0;

        float insetLeft = Inset(left, si.BWidthLeft);
        float insetRight = Inset(right, si.BWidthRight);
        float insetTop = Inset(top, si.BWidthTop);
        float insetBottom = Inset(bottom, si.BWidthBottom);
        if (insetLeft == 0f && insetRight == 0f && insetTop == 0f && insetBottom == 0f) return 0;

        float xl = box.X + insetLeft;
        float xr = box.X + box.W - insetRight;
        float yt = box.Y + insetTop;
        float yb = box.Y + box.H - insetBottom;
        if (xr < xl) xl = xr = box.X + box.W / 2f;
        if (yb < yt) yt = yb = box.Y + box.H / 2f;

        bool keepOriginalBox = !si.BackgroundColor.IsEmpty || !string.IsNullOrEmpty(box.HyperLink);
        if (!keepOriginalBox && xr > xl && yb > yt)
        {
            box.X = xl;
            box.Y = yt;
            box.W = xr - xl;
            box.H = yb - yt;
            return 0;
        }

        var strokeStyle = (StyleInfo)si.Clone();
        strokeStyle.BackgroundColor = Color.Empty;
        List<PageItem> strokes = xr > xl && yb > yt
            ? [new PageRectangle
                {
                    Page = page,
                    X = xl,
                    Y = yt,
                    W = xr - xl,
                    H = yb - yt,
                    ZIndex = box.ZIndex,
                    SI = strokeStyle
                }]
            : DegenerateEdges(page, box.ZIndex, si, top, bottom, left, right, xl, xr, yt, yb);

        if (keepOriginalBox)
        {
            var fillStyle = (StyleInfo)si.Clone();
            fillStyle.BStyleTop = fillStyle.BStyleBottom = fillStyle.BStyleLeft = fillStyle.BStyleRight = BorderStyleEnum.None;
            box.SI = fillStyle;
            for (int k = 0; k < strokes.Count; k++)
                items.Insert(index + 1 + k, strokes[k]);
            edges?.CopyMark(box, [.. strokes]);
            return strokes.Count;
        }

        items.RemoveAt(index);
        for (int k = 0; k < strokes.Count; k++)
            items.Insert(index + k, strokes[k]);
        edges?.CopyMark(box, [.. strokes]);
        return strokes.Count - 1;
    }

    private static float Inset(bool stroked, float width) =>
        stroked && width > HairlineThresholdPoints ? width / 2f : 0f;

    private static List<PageItem> DegenerateEdges(Page page, int zIndex, StyleInfo si,
        bool top, bool bottom, bool left, bool right, float xl, float xr, float yt, float yb)
    {
        var result = new List<PageItem>();
        void AddEdge(float x1, float y1, float x2, float y2, BorderStyleEnum style, float width, Color color)
        {
            var edgeStyle = new StyleInfo
            {
                BStyleTop = style,
                BWidthTop = width,
                BColorTop = color
            };
            result.Add(new PageLine
            {
                Page = page,
                X = x1,
                Y = y1,
                X2 = x2,
                Y2 = y2,
                ZIndex = zIndex,
                SI = edgeStyle
            });
        }

        if (xr == xl && yb > yt)
        {
            if (left) AddEdge(xl, yt, xl, yb, si.BStyleLeft, si.BWidthLeft, si.BColorLeft);
            else if (right) AddEdge(xr, yt, xr, yb, si.BStyleRight, si.BWidthRight, si.BColorRight);
        }
        else if (yb == yt && xr > xl)
        {
            if (top) AddEdge(xl, yt, xr, yt, si.BStyleTop, si.BWidthTop, si.BColorTop);
            else if (bottom) AddEdge(xl, yb, xr, yb, si.BStyleBottom, si.BWidthBottom, si.BColorBottom);
        }
        else
        {
            if (top) AddEdge(xl, yt, xr, yt, si.BStyleTop, si.BWidthTop, si.BColorTop);
            else if (left) AddEdge(xl, yt, xl, yb, si.BStyleLeft, si.BWidthLeft, si.BColorLeft);
            else if (right) AddEdge(xr, yt, xr, yb, si.BStyleRight, si.BWidthRight, si.BColorRight);
            else if (bottom) AddEdge(xl, yb, xr, yb, si.BStyleBottom, si.BWidthBottom, si.BColorBottom);
        }
        return result;
    }
}
