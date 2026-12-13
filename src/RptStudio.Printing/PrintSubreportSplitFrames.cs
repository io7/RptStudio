using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

internal sealed partial class PrintSubreportEdges
{
    // Crystal closes the frame of a bordered child on every sheet it prints on. Each sheet
    // gets one rectangle 1.5 pt outside that sheet's part of the content, clipped to the
    // printable area like a complete frame. Where the child continues, the foot is 1.5 pt
    // below its last row on the sheet. On the sheet it continues onto, the top stays
    // half a point inside the part, so the printable area does not clip it.
    private static readonly (float Top, float Bottom) Whole = (-1.5f, -0.5f);
    private static readonly (float Top, float Bottom) Opening = (-1.5f, 1.5f);
    private static readonly (float Top, float Bottom) Continued = (0.5f, 1.5f);
    private static readonly (float Top, float Bottom) Closing = (0.5f, -0.5f);

    // The engine splits a frame into one rectangle per page: the first keeps its top,
    // the last its bottom, and each continuation has the same left edge and width.
    // Only a chain whose four sides are single black strokes and that ends in the
    // border room has a stored reference. Leave other chains to the writer.
    private sealed class SplitFrames(PrintPdf.SubreportInk ink)
    {
        private sealed record Chain(string Child, PageRectangle First, int Page, List<PageRectangle> Pieces);
        private readonly List<Chain> open = [];

        internal void Visit(string child, int page, PageRectangle frame, bool room)
        {
            var style = frame.SI;
            if (!Single(style.BStyleLeft, style.BWidthLeft, style.BColorLeft) ||
                !Single(style.BStyleRight, style.BWidthRight, style.BColorRight)) return;
            bool openTop = style.BStyleTop == BorderStyleEnum.None, openBottom = style.BStyleBottom == BorderStyleEnum.None;
            if (!openTop && Single(style.BStyleTop, style.BWidthTop, style.BColorTop) && openBottom && !room)
            {
                open.Add(new(child, frame, page, [frame]));
                return;
            }
            if (!openTop) return;
            var chains = open.Where(c => c.Child == child && c.Page == page - 1 &&
                Math.Abs(c.First.X - frame.X) < 0.01f && Math.Abs(c.First.W - frame.W) < 0.01f).ToArray();
            if (chains.Length != 1) return;
            var chain = chains[0];
            open.Remove(chain);
            chain.Pieces.Add(frame);
            if (openBottom && !room)
            {
                open.Add(chain with { Page = page });
                return;
            }
            if (!room || !Single(style.BStyleBottom, style.BWidthBottom, style.BColorBottom)) return;
            ink.Borders[chain.First] = Opening;
            foreach (var middle in chain.Pieces.Skip(1).SkipLast(1)) ink.Borders[middle] = Continued;
            ink.Borders[frame] = Closing;
        }
    }
}
