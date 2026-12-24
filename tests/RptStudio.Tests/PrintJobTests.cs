using System.Text;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.EditorHost;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Rendering.Skia;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintJobTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheAcceptanceReportHasFourA4PagesWithMarksFiveMillimetresFromEveryEdge(bool landscape)
    {
        // The stored reports come from PaperEdgeReport.Create. A new report has its own time of creation.
        byte[] created = PaperEdgeReport.Create(landscape), stored = PaperEdgeReport.Fixture(landscape);
        static string Design(byte[] file) => JsonSerializer.Serialize(ReportDocument.Open(file).Layout.Sections);
        Assert.Equal(Design(created), Design(stored));

        byte[] pdf = await PaperEdgeReport.Print(landscape);
        using var pages = new PrintPages(pdf, new("Any", "Edges"));
        Assert.Equal([1, 2, 3, 4], pages.Numbers);
        Assert.Equal(landscape, pages.Landscape);
        Assert.Equal("A4", pages.Paper.Name);
        foreach (int number in pages.Numbers)
        {
            var ink = Ink(Reference(pdf, number, 600));
            double Millimetres(int dots) => dots * 25.4 / 600;
            Assert.InRange(Millimetres(ink.Left), 4.8, 5.2);
            // The exported page drops the fraction of its height (841 of 841.89 points), which takes 0.3 mm off the top.
            Assert.InRange(Millimetres(ink.Top), 4.6, 5.2);
            Assert.InRange((landscape ? 297 : 210) - Millimetres(ink.Right), 4.7, 5.3);
            Assert.InRange((landscape ? 210 : 297) - Millimetres(ink.Bottom), 4.7, 5.3);
        }
    }

    [Theory]
    [InlineData(null, 4, "1-4")]
    [InlineData(" ", 1, "1")]
    [InlineData("2-3", 4, "2-3")]
    [InlineData("4, 1 - 2,2", 4, "1-2,4")]
    [InlineData("1,3", 4, "1,3")]
    public async Task PagesPrintOnceAndInAscendingOrder(string? list, int count, string expected)
    {
        Assert.Equal(expected, Ranges(PrintPages.Select(list, count)));
        if (count != 4) return;
        using var pages = new PrintPages(await PaperEdgeReport.Print(false), new("Any", "Edges", list));
        Assert.Equal(expected, pages.Ranges());
        static string Ranges(int[] numbers) => string.Join(',', numbers.Select((n, i) => (n, n - i)).GroupBy(p => p.Item2)
            .Select(g => g.Count() == 1 ? $"{g.First().n}" : $"{g.First().n}-{g.Last().n}"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("5")]
    [InlineData("3-2")]
    [InlineData("1-2-3")]
    [InlineData("1,,2")]
    [InlineData("-2")]
    [InlineData("first")]
    [InlineData("1-99999999999")]
    public void APageListThatTheReportDoesNotHaveIsRefused(string list) =>
        Assert.Contains("from 1 to 4", Assert.Throws<ArgumentException>(() => PrintPages.Select(list, 4)).Message);

    [Theory]
    [InlineData(595, 841, "A4", 210, 297)]
    [InlineData(841, 595, "A4", 210, 297)]
    [InlineData(612, 792, "Letter", 215.9, 279.4)]
    [InlineData(842, 1191, "A3", 297, 420)]
    [InlineData(300, 500, null, 105.8, 176.4)]
    public void APaperIsKnownByItsSizeInEitherOrientation(double width, double height, string? name, double shortSide, double longSide)
    {
        var paper = Paper.Of(width, height);
        Assert.Equal(name, paper.Name);
        Assert.Equal(shortSide, paper.ShortSide, 1);
        Assert.Equal(longSide, paper.LongSide, 1);
    }

    // The area that a printer reaches, at its own resolution: a 600 dpi laser printer with 4 mm margins, a 300 dpi one
    // with wide and uneven margins, a 1200 dpi one that gets strips at 600 dpi, and one that prints to the edge.
    [Theory]
    [InlineData(false, 600, 100, 100)]
    [InlineData(true, 600, 100, 100)]
    [InlineData(false, 300, 35, 50)]
    [InlineData(true, 300, 35, 50)]
    [InlineData(false, 1200, 200, 200)]
    [InlineData(true, 600, 0, 0)]
    public async Task ActualSizePutsEveryMarkWhereTheExportedPdfHasIt(bool landscape, int dpi, int offsetX, int offsetY)
    {
        byte[] pdf = await PaperEdgeReport.Print(landscape);
        using var pages = new PrintPages(pdf, new("Any", "Edges"));
        int paperWidth = (landscape ? 297 : 210) * dpi * 10 / 254, paperHeight = (landscape ? 210 : 297) * dpi * 10 / 254;
        var sheet = new Sheet(dpi, dpi, paperWidth - 2 * offsetX, paperHeight - 2 * offsetY, offsetX, offsetY);
        foreach (int number in new[] { 1, 4 })
        {
            var expected = Ink(Reference(pdf, number, dpi));
            var printed = Ink(Printed(sheet, pages, number, fit: false));
            int slack = Math.Max(1, dpi / 600) + 1;
            Assert.InRange(printed.Left + offsetX, expected.Left - slack, expected.Left + slack);
            Assert.InRange(printed.Top + offsetY, expected.Top - slack, expected.Top + slack);
            Assert.InRange(printed.Right + offsetX, expected.Right - slack, expected.Right + slack);
            Assert.InRange(printed.Bottom + offsetY, expected.Bottom - slack, expected.Bottom + slack);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FitToPageKeepsTheProportionsAndTheWholePageOnSmallerPaper(bool landscape)
    {
        byte[] pdf = await PaperEdgeReport.Print(landscape);
        using var pages = new PrintPages(pdf, new("Any", "Edges", FitToPage: true));
        // A5 at 300 dpi with margins of 100 dots.
        var (width, height) = landscape ? (2480 - 200, 1748 - 200) : (1748 - 200, 2480 - 200);
        var printed = Ink(Printed(new(300, 300, width, height, 100, 100), pages, 1, fit: true));
        var full = Ink(Reference(pdf, 1, 300));
        double scale = Math.Min(width / (pages.Width * 300 / 72), height / (pages.Height * 300 / 72));
        Assert.InRange(scale, 0.6, 0.7);
        Assert.InRange(printed.Width, full.Width * scale - 2, full.Width * scale + 2);
        Assert.InRange(printed.Height, full.Height * scale - 2, full.Height * scale + 2);
        Assert.InRange(printed.Left - (width - printed.Right), -3, 3);
        Assert.True(printed.Left > 0 && printed.Top > 0 && printed.Right < width && printed.Bottom < height);
    }

    [Fact]
    public async Task APageWithMarksOutsideThePrintableAreaIsNamed()
    {
        using var pages = new PrintPages(await PaperEdgeReport.Print(false), new("Any", "Edges", "2-3"));
        const double millimetre = 72 / 25.4;
        int? Outside(double margin) => pages.FirstPageOutside(margin * millimetre, margin * millimetre,
            pages.Width - margin * millimetre, pages.Height - margin * millimetre);
        Assert.Null(Outside(4));
        Assert.Equal(2, Outside(6));
    }

    [PrintServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePrintServiceGetsThePreviewedPdfAtActualSizeOnTheReportsPaper(bool landscape)
    {
        using var service = new PrintService();
        byte[] pdf = await PaperEdgeReport.Print(landscape);
        var outcome = await service.Print(pdf, new("Office", "Kantmerker på A4", Copies: 2));
        Assert.Equal("completed", outcome.State);
        Assert.Contains($"4 pages, 2 copies, A4 {(landscape ? "landscape" : "portrait")} at actual size", outcome.Message);
        Assert.Contains("Office-1", outcome.Message);
        Assert.Equal(["-d", "Office", "-t", "Kantmerker på A4", "-n", "2", "-o", "collate=true", "-o", "media=A4", "-o", "print-scaling=none"],
            service.Arguments(1));
        Assert.Equal(pdf, service.Input(1));
    }

    [PrintServiceFact]
    public async Task PagesUncollatedCopiesAndFitToPageReachThePrintService()
    {
        using var service = new PrintService();
        byte[] pdf = await PaperEdgeReport.Print(false);
        var outcome = await service.Print(pdf, new("Office", "Edges", "1,3-4", 3, Collate: false, FitToPage: true));
        Assert.Equal("completed", outcome.State);
        Assert.Contains("3 pages, 3 copies, fitted to the printer's paper", outcome.Message);
        Assert.Equal(["-d", "Office", "-t", "Edges", "-n", "3", "-o", "collate=false", "-P", "1,3-4", "-o", "print-scaling=fit", "-o", "fit-to-page"],
            service.Arguments(1));
        // The service picks the pages. It receives the whole report.
        Assert.Equal(pdf, service.Input(1));
    }

    [PrintServiceFact]
    public async Task PaperThatTheQueueDoesNotOfferStopsTheJobBeforeItIsSent()
    {
        using var service = new PrintService();
        service.Set("sizes", "*Letter Letter.Fullbleed Legal");
        byte[] pdf = await PaperEdgeReport.Print(false);
        var error = await Assert.ThrowsAsync<NotPrintedException>(() => service.Print(pdf, new("Office", "Edges")));
        Assert.Contains("does not offer A4 (210 × 297 mm) paper", error.Message);
        Assert.Contains("Nothing was printed", error.Message);
        Assert.Contains("Save PDF…", error.Message);
        Assert.Equal(0, service.Jobs);
        // Fitted to the printer's own paper it prints.
        Assert.Equal("completed", (await service.Print(pdf, new("Office", "Edges", FitToPage: true))).State);
        // A queue with custom sizes, and one that does not list its paper, take any size.
        service.Set("sizes", "*Letter Custom.WIDTHxHEIGHT");
        // The queue's word is missing then, and the message says so.
        var custom = await service.Print(pdf, new("Office", "Edges"));
        Assert.Contains("media=Custom.210x297mm", service.Arguments(2));
        Assert.Contains("does not list A4 (210 × 297 mm) among its papers", custom.Message);
        service.Remove("sizes");
        var unknown = await service.Print(pdf, new("Office", "Edges"));
        Assert.Contains("media=A4", service.Arguments(3));
        Assert.Contains("does not list A4 (210 × 297 mm) among its papers", unknown.Message);
        service.Set("sizes", "*Letter A4");
        Assert.DoesNotContain("does not list", (await service.Print(pdf, new("Office", "Edges"))).Message);
    }

    // Status flags from winspool.h. Seconds is how long the job has been in the queue.
    [Theory]
    [InlineData(0x40, 1, 0, false, 0, "is out of paper")] // The job itself says so.
    [InlineData(0x12, 1, 0, false, 0, "reports an error")]
    [InlineData(0, 3, 0x1, false, 2, "is paused")]
    [InlineData(0, 3, 0x80, false, 2, "is offline")]
    [InlineData(0, 1, 0, true, 2, "is offline")]
    [InlineData(0, 1, 0x1, false, 0, null)] // A new job gets a moment.
    [InlineData(0x10, 1, 0x10, false, 20, null)] // It prints, from another tray than the empty one.
    [InlineData(0, 2, 0x10, false, 20, null)] // It waits for the job before it.
    [InlineData(0, 1, 0x10010, false, 20, null)] // The printer warms up.
    [InlineData(0, 1, 0x40000, false, 3, null)]
    [InlineData(0, 1, 0x40000, false, 6, "needs attention")]
    [InlineData(0, 1, 0x20000, false, 20, null)] // Low toner prints.
    public void APrintersFlagIsAFailureOnlyWhenItStopsThisJob(int job, int position, int printer, bool useOffline, int seconds, string? expected)
    {
        var state = new PrinterState();
        if (seconds > 0) Assert.Null(state.Trouble(job, position, printer, useOffline, TimeSpan.Zero));
        Assert.Equal(expected, state.Trouble(job, position, printer, useOffline, TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void AJobThatHasJustReachedTheFrontGetsTimeToStart()
    {
        const int paperOut = 0x10, printing = 0x400;
        var state = new PrinterState();
        Assert.Null(state.Trouble(0, 2, paperOut | printing, false, TimeSpan.FromSeconds(9)));
        Assert.Null(state.Trouble(0, 1, paperOut, false, TimeSpan.FromSeconds(10)));
        Assert.Null(state.Trouble(0, 1, paperOut, false, TimeSpan.FromSeconds(14)));
        Assert.Equal("is out of paper", state.Trouble(0, 1, paperOut, false, TimeSpan.FromSeconds(15)));
        // A short pause between two jobs starts the clock again.
        Assert.Null(state.Trouble(0, 1, paperOut | printing, false, TimeSpan.FromSeconds(16)));
        Assert.Null(state.Trouble(0, 1, paperOut, false, TimeSpan.FromSeconds(17)));
    }

    // 0 is an empty side.
    [Theory]
    [InlineData("1,2,3", 2, true, false, "1,2,3,1,2,3")]
    [InlineData("1,2,3", 2, false, false, "1,1,2,2,3,3")]
    [InlineData("1,2,3", 2, true, true, "1,2,3,0,1,2,3,0")]
    [InlineData("1,2,3", 2, false, true, "1,2,1,2,3,0,3,0")]
    [InlineData("2,4", 3, true, true, "2,4,2,4,2,4")]
    [InlineData("1", 1, true, true, "1,0")]
    public void EveryCopyStartsOnItsOwnSheetAndASheetKeepsItsPages(string pages, int copies, bool collate, bool twoSided, string expected) =>
        Assert.Equal(expected, string.Join(',', PrintPages.Order(pages.Split(',').Select(int.Parse).ToArray(), copies, collate, twoSided)));

    [PrintServiceTheory]
    [InlineData("job-completed-successfully|", "completed", "completed")]
    [InlineData("job-printing|\njob-printing|\njob-completed-successfully|", "completed", "completed")]
    [InlineData("job-completed-with-errors|Paper jam", "problem", "with errors. The queue says: “Paper jam”")]
    [InlineData("job-canceled-by-user|", "cancelled", "cancelled in the print queue")]
    [InlineData("aborted-by-system|Filter failed", "problem", "gave up job Office-1 on Office. The queue says: “Filter failed”")]
    [InlineData("printer-stopped|", "problem", "Not printed: the print queue of Office is stopped")]
    [InlineData("job-printing|The printer is not responding.", "waiting", "has not finished. The queue says: “The printer is not responding”.")]
    [InlineData("gone", "left", "does not say how it ended")]
    [InlineData("job-canceled-by-user|job-completed-successfully", "cancelled", "cancelled in the print queue")]
    public async Task OnlyACompletedJobIsReportedAsPrinted(string states, string expected, string message)
    {
        using var service = new PrintService();
        service.Set("states", states);
        // Only a job that never ends takes all of the time. A busy machine needs more than a second for the others.
        var outcome = await service.Print(await PaperEdgeReport.Print(false), new("Office", "Edges"), seconds: expected == "waiting" ? 1 : 30);
        Assert.Equal(expected, outcome.State);
        Assert.Contains(message, outcome.Message);
        Assert.Equal(expected == "completed", outcome.Message.StartsWith("Printed on ", StringComparison.Ordinal));
    }

    [PrintServiceFact]
    public async Task APausedQueueARefusalAndAMissingServiceAreFailures()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        using var service = new PrintService();
        service.Set("states", "none|");
        service.Set("paused", "");
        var paused = await service.Print(pdf, new("Office", "Edges"));
        Assert.Equal("problem", paused.State);
        Assert.Contains("is stopped", paused.Message);

        service.Set("refuse", "lp: Error - The printer or class does not exist.");
        var refused = await Assert.ThrowsAsync<NotPrintedException>(() => service.Print(pdf, new("Gone", "Edges")));
        Assert.Contains("The printer or class does not exist. Nothing was printed.", refused.Message);
        Assert.Equal(1, service.Jobs);

        var missing = new CupsQueue(Path.Combine(service.Folder, "empty"));
        Assert.Contains("no print service", Assert.Throws<NotPrintedException>(() => missing.List()).Message);
        await Assert.ThrowsAsync<NotPrintedException>(() => missing.PrintAsync(new("Office", "Edges"), pdf, default));
    }

    [PrintServiceFact]
    public async Task CancelRemovesTheJobOrSaysThatItCanStillPrint()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        using var service = new PrintService();
        using var before = new CancellationTokenSource();
        before.Cancel();
        var nothing = await service.Print(pdf, new("Office", "Edges"), before.Token);
        Assert.Equal(("cancelled", 0), (nothing.State, service.Jobs));
        Assert.Contains("Nothing was sent", nothing.Message);

        async Task<PrintOutcome> CancelLater(string states = "job-printing|")
        {
            service.Set("states", states);
            int jobs = service.Jobs;
            using var stop = new CancellationTokenSource();
            var printing = service.Print(pdf, new("Office", "Edges"), stop.Token, seconds: 30);
            while (service.Jobs == jobs || !service.Log.Contains("-l -W all")) await Task.Delay(20);
            stop.Cancel();
            return await printing;
        }
        var cancelled = await CancelLater();
        Assert.Equal("cancelled", cancelled.State);
        Assert.Contains("removed from the print queue", cancelled.Message);
        Assert.Contains("cancel Office-1", service.Log);

        service.Set("cannot-cancel", "");
        var kept = await CancelLater();
        Assert.Equal("problem", kept.State);
        Assert.Contains("can still print: cancel: cancel-job failed: Forbidden", kept.Message);
        service.Remove("cannot-cancel");
        service.Remove("cancel");
        var unreachable = await CancelLater();
        Assert.Equal("problem", unreachable.State);
        Assert.Contains("can still print: the command cancel is missing", unreachable.Message);
        Assert.DoesNotContain("Nothing was printed", unreachable.Message);
    }

    [PrintServiceFact]
    public async Task AMissingCommandNeverHidesWhereTheJobIs()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        using var service = new PrintService();
        service.Remove("lpstat");
        var untold = await service.Print(pdf, new("Office", "Edges"));
        Assert.Equal("left", untold.State);
        Assert.Contains("as job Office-1. RptStudio cannot tell how it ended", untold.Message);
        Assert.Contains("Look in the print queue before you print again", untold.Message);
        // Without the list of papers nothing is sent.
        service.Remove("lpoptions");
        await Assert.ThrowsAsync<NotPrintedException>(() => service.Print(pdf, new("Office", "Edges")));
        Assert.Equal(1, service.Jobs);
    }

    [PrintServiceFact]
    public async Task CancelAlsoRemovesAJobFromAStoppedQueue()
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        using var service = new PrintService();
        service.Set("states", "none|");
        service.Set("paused", "");
        service.Set("slow", "");
        using var stop = new CancellationTokenSource();
        var printing = Task.Run(() => service.Print(pdf, new("Office", "Edges"), stop.Token));
        while (service.Jobs == 0) await Task.Delay(20);
        stop.Cancel();
        Assert.Equal("cancelled", (await printing).State);
        Assert.Contains("cancel Office-1", service.Log);
    }

    [PrintServiceFact]
    public void TheQueuesAreListedWithTheSystemsDefault()
    {
        using var service = new PrintService();
        Assert.Equal(["Office", "Labels"], service.Queue().List().Names);
        Assert.Null(service.Queue().List().Default);
        service.Set("default", "Labels");
        Assert.Equal("Labels", service.Queue().List().Default);
        service.Remove("printers");
        Assert.Empty(service.Queue().List().Names);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task ACountOfCopiesOutsideTheLimitIsRefused(int copies)
    {
        byte[] pdf = await PaperEdgeReport.Print(false);
        Assert.Contains("999 copies", Assert.Throws<ArgumentException>(() => new PrintPages(pdf, new("Office", "Edges", Copies: copies))).Message);
    }

    private static SKBitmap Reference(byte[] pdf, int number, int dpi)
    {
        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        document.AddSkiaPageFactory();
        return document.GetPageAsSKBitmap(number, dpi / 72f, SKColors.White);
    }

    // What the strips leave on a sheet. Strips at a lower resolution are stretched, as the printer's driver does.
    private static SKBitmap Printed(Sheet sheet, PrintPages pages, int number, bool fit)
    {
        var paper = new SKBitmap(new SKImageInfo(sheet.Width, sheet.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(paper);
        canvas.Clear(SKColors.White);
        using var picture = pages.Picture(number);
        var (width, height) = pages.Size(number);
        int last = 0;
        sheet.Draw(picture, width, height, fit, (strip, top, rows) =>
        {
            Assert.True(top >= last && top + rows <= sheet.Height, "Strips must not overlap or leave the sheet.");
            last = top + rows;
            canvas.DrawBitmap(strip, new SKRect(0, top, sheet.Width, top + rows));
        });
        return paper;
    }

    internal static SKRectI Ink(SKBitmap bitmap)
    {
        using (bitmap)
        {
            var found = new SKRectI(int.MaxValue, int.MaxValue, 0, 0);
            for (int y = 0; y < bitmap.Height; y++)
            {
                var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan().Slice(y * bitmap.RowBytes, bitmap.Width * 4));
                int first = row.IndexOfAnyExcept(uint.MaxValue);
                if (first < 0) continue;
                found = new(Math.Min(found.Left, first), Math.Min(found.Top, y),
                    Math.Max(found.Right, row.LastIndexOfAnyExcept(uint.MaxValue) + 1), y + 1);
            }
            return found;
        }
    }

    private const string UnixOnly = "The print service commands exist on Linux and macOS.";
    private sealed class PrintServiceFactAttribute : FactAttribute
    {
        public PrintServiceFactAttribute() { if (OperatingSystem.IsWindows()) Skip = UnixOnly; }
    }
    private sealed class PrintServiceTheoryAttribute : TheoryAttribute
    {
        public PrintServiceTheoryAttribute() { if (OperatingSystem.IsWindows()) Skip = UnixOnly; }
    }

    // The stand-in commands in a folder of their own. The queue is given that folder, so the system's commands never run.
    private sealed class PrintService : IDisposable
    {
        internal PrintService()
        {
            Folder = Directory.CreateTempSubdirectory("rptstudio-print-service-").FullName;
            Directory.CreateDirectory(Path.Combine(Folder, "empty"));
            foreach (string name in new[] { "lp", "lpstat", "lpoptions", "cancel" })
            {
                string command = Path.Combine(Folder, name);
                File.Copy(Path.Combine(AppContext.BaseDirectory, "print-service.sh"), command);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Set("printers", "Office\nLabels");
            Set("sizes", "*Letter A4 A4.Fullbleed A5");
            Set("states", "job-completed-successfully|");
        }

        internal string Folder { get; }
        internal int Jobs => File.Exists(At("jobs")) ? int.Parse(File.ReadAllText(At("jobs"))) : 0;
        internal string Log => File.Exists(At("log")) ? File.ReadAllText(At("log")) : "";
        internal string[] Arguments(int job) => File.ReadAllLines(At($"job-{job}.arguments"));
        internal byte[] Input(int job) => File.ReadAllBytes(At($"job-{job}.pdf"));
        internal void Set(string file, string text) => File.WriteAllText(At(file), text + "\n", new UTF8Encoding(false));
        internal void Remove(string file) => File.Delete(At(file));
        internal CupsQueue Queue(double seconds = 1) => new(Folder, TimeSpan.FromSeconds(seconds));
        internal Task<PrintOutcome> Print(byte[] pdf, PrintJob job, CancellationToken stop = default, double seconds = 1) =>
            Queue(seconds).PrintAsync(job, pdf, stop);
        private string At(string file) => Path.Combine(Folder, file);
        public void Dispose() => Directory.Delete(Folder, true);
    }
}
