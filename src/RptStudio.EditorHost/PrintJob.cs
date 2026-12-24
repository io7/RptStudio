using System.Globalization;
using RptStudio.Printing;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Rendering.Skia;

namespace RptStudio.EditorHost;

// Which pages of the previewed PDF go to which printer. Settings is a Windows DEVMODE from the system's print dialog.
internal sealed record PrintJob(string Printer, string Title, string? Pages = null, int Copies = 1, bool Collate = true,
    bool FitToPage = false, byte[]? Settings = null);

internal sealed record PrintQueues(string[] Names, string? Default);

// State is completed, left, waiting, problem or cancelled. Only "completed" comes from a queue that says so.
internal sealed record PrintOutcome(string State, string Message)
{
    internal static readonly PrintOutcome NothingSent = new("cancelled", "Printing was cancelled. Nothing was sent to the printer.");
}

internal interface IPrintQueue
{
    PrintQueues List();
    Task<PrintOutcome> PrintAsync(PrintJob job, byte[] pdf, CancellationToken stop);
}

// A job that never reached the printer. Both editors show the message beside their Save PDF… button.
internal sealed class NotPrintedException(string message) : IOException(message + " Nothing was printed. " +
    "You can choose Save PDF… and print the file from another program or computer.");

internal sealed record Paper(string? Name, double ShortSide, double LongSide)
{
    // The names that CUPS documents for lp -o media, in millimetres.
    private static readonly Paper[] Known =
    [
        new("A3", 297, 420), new("A4", 210, 297), new("A5", 148, 210), new("A6", 105, 148),
        new("Letter", 215.9, 279.4), new("Legal", 215.9, 355.6), new("Tabloid", 279.4, 431.8),
        new("Executive", 184.15, 266.7), new("Statement", 139.7, 215.9)
    ];

    internal const double Tolerance = 1.5;

    internal static Paper Of(double widthPoints, double heightPoints)
    {
        double width = widthPoints * 25.4 / 72, height = heightPoints * 25.4 / 72;
        var (shortSide, longSide) = (Math.Min(width, height), Math.Max(width, height));
        return Known.FirstOrDefault(p => p.Matches(shortSide, longSide)) ?? new(null, shortSide, longSide);
    }

    internal bool Matches(double shortSide, double longSide) =>
        Math.Abs(ShortSide - shortSide) <= Tolerance && Math.Abs(LongSide - longSide) <= Tolerance;

    public override string ToString()
    {
        string size = string.Create(CultureInfo.InvariantCulture, $"{ShortSide:0.#} × {LongSide:0.#} mm");
        return Name == null ? size : $"{Name} ({size})";
    }
}

// The pages of one job, drawn from the same PDF and by the same renderer as the preview.
internal sealed class PrintPages : IDisposable
{
    private readonly PdfDocument document;

    internal PrintPages(byte[] pdf, PrintJob job)
    {
        if (job.Copies is < 1 or > 999) throw new ArgumentException("Choose from 1 to 999 copies.");
        if (string.IsNullOrWhiteSpace(job.Printer)) throw new ArgumentException("Choose a printer.");
        document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        try
        {
            Numbers = Select(job.Pages, document.NumberOfPages);
            document.AddSkiaPageFactory();
            var first = document.GetPage(Numbers[0]);
            (Width, Height) = (first.Width, first.Height);
            if (!job.FitToPage && Numbers.Any(n => document.GetPage(n) is var page &&
                (Math.Abs(page.Width - Width) > 1 || Math.Abs(page.Height - Height) > 1)))
                throw new ArgumentException("The pages have different sizes. Print them separately, or choose Fit to page.");
        }
        catch
        {
            document.Dispose();
            throw;
        }
        Paper = Paper.Of(Width, Height);
        string count = Numbers.Length == 1 ? "1 page" : $"{Numbers.Length} pages";
        string copies = job.Copies == 1 ? "" : $", {job.Copies} copies";
        string orientation = Landscape ? "landscape" : "portrait";
        string place = job.FitToPage ? "fitted to the printer's paper"
            : $"{Paper.Name ?? Paper.ToString()} {orientation} at actual size";
        Summary = $"{count}{copies}, {place}";
    }

    internal int[] Numbers { get; }
    internal double Width { get; }
    internal double Height { get; }
    internal bool Landscape => Width > Height;
    internal Paper Paper { get; }
    internal string Summary { get; }
    internal bool AllPages => Numbers.Length == document.NumberOfPages;

    // The sides of a job that holds every copy itself. On two-sided paper each copy starts on a new sheet, and a sheet
    // keeps its two pages when the copies are not collated. 0 is an empty side.
    internal static int[] Order(int[] pages, int copies, bool collate, bool twoSided)
    {
        int sides = twoSided ? 2 : 1;
        var sheets = pages.Chunk(sides).Select(s => s.Length == sides ? s : [.. s, 0]).ToArray();
        var order = collate ? Enumerable.Repeat(sheets, copies).SelectMany(s => s) : sheets.SelectMany(s => Enumerable.Repeat(s, copies));
        return order.SelectMany(s => s).ToArray();
    }

    // "2-4, 7" becomes 2, 3, 4, 7. A print service prints a list of pages in ascending order, so both editors do.
    internal static int[] Select(string? list, int count)
    {
        if (string.IsNullOrWhiteSpace(list)) return Enumerable.Range(1, count).ToArray();
        var pages = new SortedSet<int>();
        foreach (var part in list.Split(','))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !Number(ends[0], out int from) || !Number(ends[^1], out int to) || from < 1 || to < from || to > count)
                throw new ArgumentException(count == 1 ? "The report has one page. Enter page 1 or print all pages."
                    : $"Enter pages from 1 to {count}, for example 1-2 or 1,{count}.");
            pages.UnionWith(Enumerable.Range(from, to - from + 1));
        }
        return pages.ToArray();
        static bool Number(string text, out int value) =>
            int.TryParse(text, NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out value);
    }

    // The same pages as ranges, "2-4,7".
    internal string Ranges()
    {
        var ranges = new List<string>();
        for (int i = 0; i < Numbers.Length; i++)
        {
            int start = i;
            while (i + 1 < Numbers.Length && Numbers[i + 1] == Numbers[i] + 1) i++;
            ranges.Add(start == i ? $"{Numbers[i]}" : $"{Numbers[start]}-{Numbers[i]}");
        }
        return string.Join(',', ranges);
    }

    internal SKPicture Picture(int number) => document.GetPage<SKPicture>(number);
    internal (double Width, double Height) Size(int number) => document.GetPage(number) is var page ? (page.Width, page.Height) : default;

    // The first page with a mark outside the given frame, in points from the page's top left corner.
    internal int? FirstPageOutside(double left, double top, double right, double bottom)
    {
        const float scale = 2;
        foreach (int number in Numbers)
        {
            using var bitmap = document.GetPageAsSKBitmap(number, scale, SKColors.White);
            var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan());
            int stride = bitmap.RowBytes / 4;
            int x0 = (int)Math.Ceiling(left * scale), x1 = (int)Math.Floor(right * scale);
            int y0 = (int)Math.Ceiling(top * scale), y1 = (int)Math.Floor(bottom * scale);
            for (int y = 0; y < bitmap.Height; y++)
            {
                var row = pixels.Slice(y * stride, bitmap.Width);
                bool outside = y < y0 || y >= y1;
                if (outside ? row.ContainsAnyExcept(uint.MaxValue)
                    : row[..Math.Clamp(x0, 0, row.Length)].ContainsAnyExcept(uint.MaxValue) ||
                      row[Math.Clamp(x1, 0, row.Length)..].ContainsAnyExcept(uint.MaxValue)) return number;
            }
        }
        return null;
    }

    public void Dispose() => document.Dispose();
}

// A printer's sheet in its own dots. Drawing starts at the corner of the area that the printer can reach.
internal readonly record struct Sheet(int DpiX, int DpiY, int Width, int Height, int OffsetX, int OffsetY)
{
    // Text edges are smooth above this, and a strip of a page stays within a few megabytes.
    private const double MaxDpi = 600;
    private const int StripRows = 512;

    // Draws one page in strips from the top. Strips without a mark are left out.
    internal void Draw(SKPicture page, double pageWidth, double pageHeight, bool fit, Action<SKBitmap, int, int> strip)
    {
        double perPointX = DpiX / 72.0, perPointY = DpiY / 72.0, left = -OffsetX, top = -OffsetY;
        if (fit)
        {
            double inches = Math.Min(Width / (pageWidth * perPointX), Height / (pageHeight * perPointY));
            perPointX *= inches;
            perPointY *= inches;
            left = (Width - pageWidth * perPointX) / 2;
            top = (Height - pageHeight * perPointY) / 2;
        }
        double reduceX = Math.Min(1, MaxDpi / DpiX), reduceY = Math.Min(1, MaxDpi / DpiY);
        int columns = (int)Math.Round(Width * reduceX), rows = (int)Math.Round(Height * reduceY);
        for (int y = 0; y < rows; y += StripRows)
        {
            int height = Math.Min(StripRows, rows - y);
            using var bitmap = new SKBitmap(new SKImageInfo(columns, height, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.White);
                canvas.Translate((float)(left * reduceX), (float)(top * reduceY - y));
                canvas.Scale((float)(perPointX * reduceX), (float)(perPointY * reduceY));
                canvas.ClipRect(new SKRect(0, 0, (float)pageWidth, (float)pageHeight));
                canvas.DrawPicture(page);
            }
            var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan());
            if (!pixels.ContainsAnyExcept(uint.MaxValue)) continue;
            int from = (int)Math.Round(y / reduceY), to = y + height == rows ? Height : (int)Math.Round((y + height) / reduceY);
            strip(bitmap, from, to - from);
        }
    }
}
