using System.Collections;
using System.Reflection;
using Majorsilence.Crystal.Model;
using Majorsilence.Pdf;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The pinned PDF writer is internal. Share the binding with the line measurement pass.
internal static class PrintPdf
{
    internal static readonly Type Renderer = typeof(Report).Assembly.GetType("Majorsilence.Reporting.Rdl.RenderPdf_Raw", true)!;
    internal static IDisposable Create(Report report, MemoryStreamGen output) =>
        (IDisposable)Activator.CreateInstance(Renderer, report, output, null, null)!;

    // Pages.Dispose also closes its Report. The real pages still own and use that report.
    internal sealed class BorrowedPages(Report report) : Pages(report), IDisposable
    {
        public new void Dispose()
        {
            foreach (Page page in this) page.Dispose();
            CleanUp();
        }
    }

    internal sealed class SubreportInk(PageLayout paper)
    {
        internal PageLayout Paper { get; } = paper;
        internal float SheetWidth { get; } = paper.WidthTwips / 20f;
        internal Dictionary<PageItem, float> Clips { get; } = [];
        // Where each frame's stroke runs, from the top and from the foot of its item.
        internal Dictionary<PageItem, (float Top, float Bottom)> Borders { get; } = [];
        internal HashSet<PageItem> OnNextSheet { get; } = [];
        internal bool Empty => Clips.Count == 0 && Borders.Count == 0 && OnNextSheet.Count == 0;
    }

    // Clip outside the writer's text measurement. Its own ClipSides uses the same
    // width for alignment, wrapping and clipping.
    internal static async Task WriteSubreportEdges(Report report, MemoryStreamGen output, Pages pages, SubreportInk ink)
    {
        using var writer = Create(report, output);
        using var wrapped = new BorrowedPages(report);
        foreach (Page page in pages)
        {
            int number = ink.OnNextSheet.Count == 0 ? page.PageNumber : wrapped.Count + 1;
            wrapped.AddPage(new SubreportPage(page, number, pages.PageHeight, writer, ink));
            if (ink.OnNextSheet.Count > 0 && page.Cast<PageItem>().Any(ink.OnNextSheet.Contains))
                wrapped.AddPage(new SubreportPage(page, number + 1, pages.PageHeight, writer, ink, side: true));
        }
        Renderer.GetMethod("Start")!.CreateDelegate<Action>(writer)();
        await Renderer.GetMethod("RunPages")!.CreateDelegate<Func<Pages, Task>>(writer)(wrapped);
        await Renderer.GetMethod("End")!.CreateDelegate<Func<Task>>(writer)();
    }

    // The pinned PDF writer visits each page through IEnumerable. Keep its canvas
    // clipped for precisely one item, including any text decoration it paints.
    private sealed class SubreportPage(Page source, int number, float height, IDisposable writer,
        SubreportInk ink, bool side = false)
        : Page(number), IEnumerable
    {
        private static readonly FieldInfo CurrentPage = Renderer.GetField("_currentPage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(Renderer.FullName, "_currentPage");

        private void ClipToMargins(PdfCanvas canvas)
        {
            // PDF page height is truncated to whole points. Measure the
            // top edge up from the bottom of that final page.
            var paper = ink.Paper;
            float top = (int)height - (paper.HeightTwips - paper.TopMarginTwips) / 20f;
            canvas.ClipRectangle(paper.LeftMarginTwips / 20f, top,
                (paper.WidthTwips - paper.LeftMarginTwips - paper.RightMarginTwips) / 20f,
                (paper.HeightTwips - paper.TopMarginTwips - paper.BottomMarginTwips) / 20f);
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            var canvas = (PdfCanvas)CurrentPage.GetValue(writer)!;
            if (side)
            {
                // Reuse the evaluated cells. A second pass over the data would
                // advance running variables and could select a different row.
                canvas.SaveState();
                try
                {
                    ClipToMargins(canvas);
                    foreach (PageItem item in source)
                    {
                        if (!ink.OnNextSheet.Contains(item)) continue;
                        var copy = (PageItem)item.Clone();
                        copy.Page = this;
                        // Accumulated column widths can drift by a fraction
                        // of a twip. Keep the stored paper width fractional too.
                        copy.X = MathF.Round(item.X * 20) / 20 - ink.SheetWidth;
                        canvas.SaveState();
                        try
                        {
                            canvas.ClipRectangle(copy.X, 0, copy.W, height);
                            yield return copy;
                        }
                        finally { canvas.RestoreState(); }
                    }
                }
                finally { canvas.RestoreState(); }
                yield break;
            }
            foreach (PageItem item in source)
            {
                if (ink.OnNextSheet.Contains(item)) continue;
                if (ink.Borders.TryGetValue(item, out var stroke))
                {
                    // Keep the original item for any background and link. Crystal draws the
                    // stroke 1.5 pt beyond the content, which can end above border room.
                    var original = item.SI;
                    var style = (StyleInfo)original.Clone();
                    style.BStyleTop = style.BStyleLeft = style.BStyleRight = style.BStyleBottom = BorderStyleEnum.None;
                    item.SI = style;
                    try { yield return item; }
                    finally { item.SI = original; }
                    // The archived paths include sides beyond the printable area.
                    // Crystal clips them at the margins without moving the frame.
                    canvas.SaveState();
                    try
                    {
                        ClipToMargins(canvas);
                        canvas.DrawRectangle(item.X - 1.5f, item.Y + stroke.Top, item.W + 3,
                            item.H + stroke.Bottom - stroke.Top, ShapeStyle.Stroked(PdfColor.Black, 1));
                    }
                    finally { canvas.RestoreState(); }
                    continue;
                }
                if (!ink.Clips.TryGetValue(item, out var right))
                {
                    yield return item;
                    continue;
                }
                canvas.SaveState();
                try
                {
                    canvas.ClipRectangle(0, 0, right, height);
                    yield return item;
                }
                finally { canvas.RestoreState(); }
            }
        }
    }
}
