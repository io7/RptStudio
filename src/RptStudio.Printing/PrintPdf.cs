using System.Collections;
using System.Reflection;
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
    internal static async Task WriteClipped(Report report, MemoryStreamGen output, Pages pages, Dictionary<PageItem, float> clips)
    {
        using var writer = Create(report, output);
        using var wrapped = new BorrowedPages(report);
        foreach (Page page in pages)
            wrapped.AddPage(new ClippedPage(page, pages.PageHeight, writer, clips));
        Renderer.GetMethod("Start")!.CreateDelegate<Action>(writer)();
        await Renderer.GetMethod("RunPages")!.CreateDelegate<Func<Pages, Task>>(writer)(wrapped);
        await Renderer.GetMethod("End")!.CreateDelegate<Func<Task>>(writer)();
    }

    // The pinned PDF writer visits each page through IEnumerable. Keep its canvas
    // clipped for precisely one item, including any text decoration it paints.
    private sealed class ClippedPage(Page source, float height, IDisposable writer, Dictionary<PageItem, float> clips)
        : Page(source.PageNumber), IEnumerable
    {
        private static readonly FieldInfo CurrentPage = Renderer.GetField("_currentPage", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException(Renderer.FullName, "_currentPage");

        IEnumerator IEnumerable.GetEnumerator()
        {
            var canvas = (PdfCanvas)CurrentPage.GetValue(writer)!;
            foreach (PageItem item in source)
            {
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
