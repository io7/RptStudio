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

    // Clip outside the writer's text measurement. Its own ClipSides uses the same
    // width for alignment, wrapping and clipping.
    internal static async Task WriteSubreportEdges(Report report, MemoryStreamGen output, Pages pages,
        Dictionary<PageItem, float> clips, HashSet<PageItem> borders, PageLayout paper)
    {
        using var writer = Create(report, output);
        using var wrapped = new BorrowedPages(report);
        foreach (Page page in pages)
            wrapped.AddPage(new SubreportPage(page, pages.PageHeight, writer, clips, borders, paper));
        Renderer.GetMethod("Start")!.CreateDelegate<Action>(writer)();
        await Renderer.GetMethod("RunPages")!.CreateDelegate<Func<Pages, Task>>(writer)(wrapped);
        await Renderer.GetMethod("End")!.CreateDelegate<Func<Task>>(writer)();
    }

    // The pinned PDF writer visits each page through IEnumerable. Keep its canvas
    // clipped for precisely one item, including any text decoration it paints.
    private sealed class SubreportPage(Page source, float height, IDisposable writer,
        Dictionary<PageItem, float> clips, HashSet<PageItem> borders, PageLayout paper)
        : Page(source.PageNumber), IEnumerable
    {
        private static readonly FieldInfo CurrentPage = Renderer.GetField("_currentPage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(Renderer.FullName, "_currentPage");

        IEnumerator IEnumerable.GetEnumerator()
        {
            var canvas = (PdfCanvas)CurrentPage.GetValue(writer)!;
            foreach (PageItem item in source)
            {
                if (borders.Contains(item))
                {
                    // Keep the original item for any background and link. Crystal draws the
                    // stroke 1.5 pt beyond the content. The last 2 pt in H are border room.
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
                        // PDF page height is truncated to whole points. Measure the
                        // top edge up from the bottom of that final page.
                        float top = (int)height - (paper.HeightTwips - paper.TopMarginTwips) / 20f;
                        canvas.ClipRectangle(paper.LeftMarginTwips / 20f, top,
                            (paper.WidthTwips - paper.LeftMarginTwips - paper.RightMarginTwips) / 20f,
                            (paper.HeightTwips - paper.TopMarginTwips - paper.BottomMarginTwips) / 20f);
                        canvas.DrawRectangle(item.X - 1.5f, item.Y - 1.5f, item.W + 3, item.H + 1,
                            ShapeStyle.Stroked(PdfColor.Black, 1));
                    }
                    finally { canvas.RestoreState(); }
                    continue;
                }
                if (!clips.TryGetValue(item, out var right))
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
