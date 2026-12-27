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

    internal sealed class SubreportInk(PageLayout paper, PrintObjectLooks? looks = null)
    {
        internal PrintObjectLooks.Turn? TurnOf(PageItem item) => looks?.TurnOf(item);
        internal PageLayout Paper { get; } = paper;
        internal float SheetWidth { get; } = paper.WidthTwips / 20f;
        internal Dictionary<PageItem, float> Clips { get; } = [];
        // Where each frame's stroke runs, from the top and from the foot of its item.
        internal Dictionary<PageItem, (float Top, float Bottom)> Borders { get; } = [];
        internal HashSet<PageItem> OnNextSheet { get; } = [];
    }

    // Clip outside the writer's text measurement. Its own ClipSides uses the same
    // width for alignment, wrapping and clipping. Without ink, nothing is clipped.
    internal static async Task WritePages(Report report, MemoryStreamGen output, Pages pages, SubreportInk? ink = null)
    {
        using var writer = Create(report, output);
        using var wrapped = new BorrowedPages(report);
        foreach (Page page in pages)
        {
            if (ink == null)
            {
                wrapped.AddPage(new UnclippedPage(page, writer));
                continue;
            }
            int number = ink.OnNextSheet.Count == 0 ? page.PageNumber : wrapped.Count + 1;
            wrapped.AddPage(new PrintablePage(page, number, pages.PageHeight, writer, ink));
            if (ink.OnNextSheet.Count > 0 && page.Cast<PageItem>().Any(ink.OnNextSheet.Contains))
                wrapped.AddPage(new PrintablePage(page, number + 1, pages.PageHeight, writer, ink, side: true));
        }
        Renderer.GetMethod("Start")!.CreateDelegate<Action>(writer)();
        await Renderer.GetMethod("RunPages")!.CreateDelegate<Func<Pages, Task>>(writer)(wrapped);
        await Renderer.GetMethod("End")!.CreateDelegate<Func<Task>>(writer)();
    }

    private static readonly FieldInfo CurrentPage = Renderer.GetField("_currentPage", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new MissingFieldException(Renderer.FullName, "_currentPage");

    // The writer draws an item before it asks for the next one.
    private static IEnumerable<PageItem> WithLetterPairs(IEnumerable items, IDisposable writer)
    {
        var pairs = new PrintLetterPairs((PdfCanvas)CurrentPage.GetValue(writer)!);
        foreach (PageItem item in items)
        {
            // The writer uses RGB alone for a text fill. crNoColor has white RGB
            // and zero alpha, whereas an explicit crWhite must cover ink beneath it.
            if (item is PageText text && text.SI is { BackgroundColor: { IsEmpty: false, A: 0 } } style)
            {
                text.SI = (StyleInfo)style.Clone();
                text.SI.BackgroundColor = System.Drawing.Color.Empty;
                if (text is PageTextHtml html) html.Reset();
            }
            int start = pairs.Position;
            yield return item;
            pairs.Correct(start, item);
        }
    }

    private sealed class UnclippedPage(Page source, IDisposable writer) : Page(source.PageNumber), IEnumerable
    {
        IEnumerator IEnumerable.GetEnumerator() => WithLetterPairs(source, writer).GetEnumerator();
    }

    // The pinned PDF writer visits each page through IEnumerable. Keep the side
    // margins for all rows, with narrower local clips for embedded report content.
    private sealed class PrintablePage(Page source, int number, float height, IDisposable writer,
        SubreportInk ink, bool side = false)
        : Page(number), IEnumerable
    {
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
            canvas.SaveState();
            try
            {
                if (side) ClipToMargins(canvas);
                else
                {
                    // The layout can place a group heading in the bottom margin.
                    // A vertical cut here would hide it without moving it to the next page.
                    var paper = ink.Paper;
                    canvas.ClipRectangle(paper.LeftMarginTwips / 20f, 0,
                        (paper.WidthTwips - paper.LeftMarginTwips - paper.RightMarginTwips) / 20f, height);
                }
                foreach (var item in WithLetterPairs(Items(canvas), writer)) yield return item;
            }
            finally { canvas.RestoreState(); }
        }

        // The writer places a turned object's text upright. Turn the page under it about the object's middle.
        private IEnumerable<PageItem> Drawn(PdfCanvas canvas, PageItem item, float shift = 0)
        {
            if (ink.TurnOf(item) is not { } turn) { yield return item; yield break; }
            if (turn.Frame != null) yield return Moved(turn.Frame);
            canvas.SaveState();
            try
            {
                canvas.Rotate(-turn.Degrees, turn.X + shift, turn.Y);
                yield return Moved(turn.Text);
            }
            finally { canvas.RestoreState(); }

            PageItem Moved(PageItem part)
            {
                if (shift == 0) return part;
                var copy = part is PageText text ? (PageText)((ICloneable)text).Clone() : (PageItem)part.Clone();
                copy.X += shift;
                if (copy is PageLine line) line.X2 += shift;
                if (copy is PageTextHtml html) html.Reset();
                return copy;
            }
        }

        private IEnumerable<PageItem> Items(PdfCanvas canvas)
        {
            if (side)
            {
                // Reuse the evaluated cells. A second pass over the data would
                // advance running variables and could select a different row.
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
                        if (ink.TurnOf(item) == null) yield return copy;
                        else foreach (var part in Drawn(canvas, item, copy.X - item.X)) yield return part;
                    }
                    finally { canvas.RestoreState(); }
                }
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
                    foreach (var part in Drawn(canvas, item)) yield return part;
                    continue;
                }
                canvas.SaveState();
                try
                {
                    canvas.ClipRectangle(0, 0, right, height);
                    foreach (var part in Drawn(canvas, item)) yield return part;
                }
                finally { canvas.RestoreState(); }
            }
        }
    }
}
