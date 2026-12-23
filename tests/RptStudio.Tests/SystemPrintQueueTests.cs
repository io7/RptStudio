using RptStudio.EditorHost;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Rendering.Skia;
using UglyToad.PdfPig.Writer;
using Xunit;
using Xunit.Abstractions;

namespace RptStudio.Tests;

// Real jobs through CUPS and the Windows spooler, to the queues that tools/new-print-queues.sh and tools/New-PrintQueues.ps1
// make on a disposable runner. The queue writes to a file. Everywhere else these tests are skipped, so none can reach a printer.
public sealed class SystemPrintQueueTests(ITestOutputHelper log)
{
    private const int Dpi = 300;
    private static string Setting(string name) => Environment.GetEnvironmentVariable("RPTSTUDIO_TEST_QUEUE" + name) ?? "";
    private static string QueueName => Setting("");
    private static IPrintQueue Queue(int seconds = 60) =>
        OperatingSystem.IsWindows() ? new WindowsQueue(TimeSpan.FromSeconds(seconds)) : new CupsQueue("", TimeSpan.FromSeconds(seconds));

    [SystemQueueTheory]
    [InlineData(false, null, 1)]
    [InlineData(true, null, 1)]
    [InlineData(false, "2-3", 2)]
    [InlineData(true, "1,3-4", 2)]
    public async Task ActualSizeKeepsPaperScalePagesAndTheOrderOfCopies(bool landscape, string? pages, int copies)
    {
        byte[] exported = await PaperEdgeReport.Print(landscape);
        byte[] output = await Print(exported, new(QueueName, "Paper edges Ø", pages, copies));
        int[] once = PrintPages.Select(pages, 4);
        int[] expected = Enumerable.Repeat(once, copies).SelectMany(n => n).ToArray();

        using var sheets = PdfDocument.Open(output);
        Assert.Equal(expected.Length, sheets.NumberOfPages);
        var originals = Enumerable.Range(1, 4).Select(n => Page(exported, n)).ToArray();
        for (int i = 0; i < expected.Length; i++)
        {
            var sheet = sheets.GetPage(i + 1);
            Assert.Equal(595.3, Math.Min(sheet.Width, sheet.Height), 0);
            Assert.Equal(841.9, Math.Max(sheet.Width, sheet.Height), 0);
            using var printed = Upright(Page(output, i + 1), landscape);
            var ink = Margins(printed);
            var wanted = Margins(originals[expected[i] - 1]);
            log.WriteLine($"sheet {i + 1}: page {expected[i]}, marks at left, top, right, bottom {Show(ink)} mm; exported PDF {Show(wanted)} mm");
            for (int side = 0; side < 4; side++) Assert.InRange(ink[side] - wanted[side], -0.5, 0.5);
            // The pages differ in the number of their row. The right one is the closest in every pixel.
            Assert.Equal(expected[i], originals.Select((page, n) => (Difference: Difference(printed, page), Number: n + 1)).Min().Number);
        }
        foreach (var page in originals) page.Dispose();
    }

    [SystemQueueTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FitToPagePrintsTheWholePageOnThePrintersPaper(bool landscape)
    {
        // Both queues hold Letter by default.
        byte[] exported = await PaperEdgeReport.Print(landscape);
        byte[] output = await Print(exported, new(QueueName, "Fitted", "1", FitToPage: true));
        using var sheets = PdfDocument.Open(output);
        Assert.Equal(1, sheets.NumberOfPages);
        var sheet = sheets.GetPage(1);
        Assert.Equal((612, 792), (Math.Round(Math.Min(sheet.Width, sheet.Height)), Math.Round(Math.Max(sheet.Width, sheet.Height))));
        using var printed = Upright(Page(output, 1), landscape);
        using var original = Page(exported, 1);
        var (fitted, full) = (Ink(printed), Ink(original));
        double across = (double)fitted.Width / full.Width, down = (double)fitted.Height / full.Height;
        log.WriteLine($"scale {across:0.0000} across, {down:0.0000} down; marks {Show(Margins(printed))} mm from the edges");
        Assert.InRange(across, 0.8, 0.95);
        Assert.InRange(down - across, -0.005, 0.005);
    }

    [SystemQueueFact]
    public async Task PaperThatThePrinterDoesNotOfferIsRefused()
    {
        var builder = new PdfDocumentBuilder();
        builder.AddPage(300, 517).DrawRectangle(new(50, 50), 100, 100);
        byte[] pdf = builder.Build();
        var error = await Assert.ThrowsAsync<NotPrintedException>(() => Queue().PrintAsync(new(QueueName, "Odd paper"), pdf, default));
        log.WriteLine(error.Message);
        Assert.Contains("does not offer 105.8 × 182.4 mm paper", error.Message);
        Assert.Equal("completed", (await Queue().PrintAsync(new(QueueName, "Odd paper", FitToPage: true), pdf, default)).State);
    }

    [SystemQueueFact]
    public async Task AnUnknownPrinterAndAPausedQueueAreFailures()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        var unknown = await Assert.ThrowsAsync<NotPrintedException>(() => Queue().PrintAsync(new("RptStudio nowhere", "Edges"), pdf, default));
        log.WriteLine(unknown.Message);
        Assert.Contains("Nothing was printed", unknown.Message);
        var paused = await Queue().PrintAsync(new(Setting("_PAUSED"), "Edges"), pdf, default);
        log.WriteLine(paused.Message);
        Assert.Equal("problem", paused.State);
        Assert.StartsWith("Not printed: ", paused.Message);
    }

    [SystemQueueFact]
    public async Task CancelTakesTheJobOutOfTheQueue()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        // On Windows the job is stopped while it is drawn. CUPS has it at once and holds it.
        string queue = OperatingSystem.IsWindows() ? QueueName : Setting("_HELD");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var outcome = await Queue().PrintAsync(new(queue, "Cancelled", Copies: OperatingSystem.IsWindows() ? 200 : 1), pdf, stop.Token);
        log.WriteLine(outcome.Message);
        Assert.Equal("cancelled", outcome.State);
        Assert.Contains("removed from the print queue", outcome.Message);
        // The queue still works.
        Assert.Equal("completed", (await Queue().PrintAsync(new(QueueName, "Next", "1"), pdf, default)).State);
    }

    [SystemQueueFact]
    public async Task AFinishedJobIsRecognizedAfterWindowsHasRemovedIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] pdf = await PaperEdgeReport.Print(false);
        for (int i = 0; i < 3; i++)
        {
            var outcome = await Queue().PrintAsync(new(Setting("_PLAIN"), "Plain", i == 0 ? null : "1"), pdf, default);
            log.WriteLine(outcome.Message);
            Assert.Equal("completed", outcome.State);
        }
    }

    [SystemQueueFact]
    public async Task AJobThatSomeoneRemovesIsNotAFinishedPrint()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] pdf = await PaperEdgeReport.Print(false);
        using var remover = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell",
            ["-NoProfile", "-Command", $"while (!(Get-PrintJob '{Setting("_PLAIN")}')) {{ }}; Get-PrintJob '{Setting("_PLAIN")}' | Remove-PrintJob"]))!;
        await Task.Delay(TimeSpan.FromSeconds(3)); // PowerShell needs a moment before it looks at the queue.
        var outcome = await Queue().PrintAsync(new(Setting("_PLAIN"), "Removed", Copies: 200), pdf, default);
        log.WriteLine(outcome.Message);
        Assert.Equal("cancelled", outcome.State);
        Assert.Contains("was removed from the print queue", outcome.Message);
        await remover.WaitForExitAsync();
    }

    [SystemQueueFact]
    public void TheTestQueueIsListedAsTheDefault()
    {
        var queues = Queue().List();
        log.WriteLine($"{string.Join(", ", queues.Names)}; default {queues.Default}");
        Assert.Contains(QueueName, queues.Names);
        Assert.Equal(QueueName, queues.Default);
        Assert.DoesNotContain("Microsoft Print to PDF", queues.Names);
    }

    private async Task<byte[]> Print(byte[] pdf, PrintJob job)
    {
        await File.WriteAllBytesAsync(Setting("_FILE"), []);
        var outcome = await Queue().PrintAsync(job, pdf, default);
        log.WriteLine(outcome.Message);
        Assert.Equal("completed", outcome.State);
        byte[] output = await File.ReadAllBytesAsync(Setting("_FILE"));
        // The generic CUPS driver writes a printer command before the PDF.
        int start = output.AsSpan().IndexOf("%PDF-"u8);
        Assert.True(start >= 0, "The queue wrote no PDF.");
        return output[start..];
    }

    private static SKBitmap Page(byte[] pdf, int number)
    {
        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        document.AddSkiaPageFactory();
        return document.GetPageAsSKBitmap(number, Dpi / 72f, SKColors.White);
    }

    // A queue turns a landscape page onto the sheet, which stands upright in the printer.
    private static SKBitmap Upright(SKBitmap sheet, bool landscape)
    {
        if (sheet.Width > sheet.Height == landscape) return sheet;
        using (sheet)
        {
            var turned = new SKBitmap(sheet.Height, sheet.Width, sheet.ColorType, sheet.AlphaType);
            using var canvas = new SKCanvas(turned);
            canvas.Translate(turned.Width, 0);
            canvas.RotateDegrees(90);
            canvas.DrawBitmap(sheet, 0, 0);
            return turned;
        }
    }

    // The marks of a page. Microsoft Print to PDF compresses pictures, which leaves a pale edge around each mark.
    private static SKRectI Ink(SKBitmap page)
    {
        var found = new SKRectI(int.MaxValue, int.MaxValue, 0, 0);
        for (int y = 0; y < page.Height; y++)
        {
            var row = Greens(page, y);
            for (int x = 0; x < row.Length; x += 4)
                if (row[x] < 160)
                    found = new(Math.Min(found.Left, x / 4), Math.Min(found.Top, y), Math.Max(found.Right, x / 4 + 1), y + 1);
        }
        return found;
    }

    // One byte in four is a green value, from the first pixel of the row.
    private static ReadOnlySpan<byte> Greens(SKBitmap page, int y) => page.GetPixelSpan().Slice(y * page.RowBytes + 1, page.Width * 4 - 1);

    // Millimetres from the left, top, right and bottom edge to the first mark.
    private static double[] Margins(SKBitmap page)
    {
        var ink = Ink(page);
        return [.. new[] { ink.Left, ink.Top, page.Width - ink.Right, page.Height - ink.Bottom }.Select(dots => dots * 25.4 / Dpi)];
    }

    private static string Show(double[] margins) => string.Join(", ", margins.Select(m => m.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)));

    // Compares the part of the page with the row number, at the place within half a millimetre where the two are most alike.
    private static long Difference(SKBitmap one, SKBitmap other)
    {
        const int reach = 6;
        var (a, b) = (Ink(one), Ink(other));
        long least = long.MaxValue;
        for (int down = -reach; down <= reach; down++)
            for (int across = -reach; across <= reach; across++)
            {
                long sum = 0;
                for (int y = reach; y < Dpi * 2 && sum < least; y += 2)
                {
                    var first = Greens(one, a.Top + y)[(4 * a.Left)..];
                    var second = Greens(other, b.Top + y + down)[(4 * (b.Left + across))..];
                    for (int x = 4 * reach; x < 4 * Dpi * 5 / 2; x += 8) sum += Math.Abs(first[x] - second[x]);
                }
                least = Math.Min(least, sum);
            }
        return least;
    }

    private static bool Disposable => Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" && QueueName.Length > 0;
    private const string NoQueue = "Requires the file queues of a disposable GitHub runner.";
    private sealed class SystemQueueFactAttribute : FactAttribute
    {
        public SystemQueueFactAttribute() { if (!Disposable) Skip = NoQueue; }
    }
    private sealed class SystemQueueTheoryAttribute : TheoryAttribute
    {
        public SystemQueueTheoryAttribute() { if (!Disposable) Skip = NoQueue; }
    }
}
