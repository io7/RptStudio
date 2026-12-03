using System.Text.Json;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.RptEngine;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Rendering.Skia;

namespace RptStudio.Printing;

public sealed record PrintedReport(byte[] Pdf, IReadOnlyList<string> Warnings)
{
    public const int MaxPdfSize = 32 * 1024 * 1024;
    private static readonly Lazy<ReportEngine> Engine = new(() => { ReportEngine.Init(); return new ReportEngine(); });

    public static async Task<PrintedReport> RenderAsync(byte[] template, JsonElement data)
    {
        using var input = new MemoryStream(template, writable: false);
        var parsed = RptParser.Parse(input);
        if (!parsed.Success || parsed.Report == null) throw new InvalidDataException("This template cannot be printed.");
        var overrides = PrintData.Read(data, parsed.Report);
        input.Position = 0;
        var result = await Engine.Value.ExportWithWarningsAsync(input, overrides, ExportFormat.Pdf);
        if (result.Bytes.Length > MaxPdfSize) throw new InvalidDataException("The printed PDF exceeds 32 MiB. Choose fewer preview rows.");
        return new(result.Bytes, result.Warnings);
    }

    public static PrintedPage ReadPage(byte[] pdf, int number)
    {
        using var document = PdfDocument.Open(pdf, SkiaRenderingParsingOptions.Instance);
        if (number < 1 || number > document.NumberOfPages) throw new ArgumentException("Choose a page in the printed report.");
        document.AddSkiaPageFactory();
        var page = document.GetPage(number);
        double longest = Math.Max(page.Width, page.Height);
        if (!double.IsFinite(longest) || Math.Min(page.Width, page.Height) < 1)
            throw new InvalidDataException("The printed page has invalid dimensions.");
        float scale = (float)Math.Min(1.75, 1800 / longest);
        using var bitmap = document.GetPageAsSKBitmap(number, scale, SKColors.White);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return new(number, document.NumberOfPages, png.ToArray(), ContentOrderTextExtractor.GetText(page));
    }
}

public sealed record PrintedPage(int Number, int Count, byte[] Image, string Text);
