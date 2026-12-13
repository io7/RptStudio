using System.Buffers.Binary;
using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;

namespace RptStudio.Tests;

public sealed class PictureTransparencyTests
{
    private static byte[] Statement => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "CustomerStatement.rpt"));

    [Fact]
    public async Task TheWatermarkIsPaleAndTheHeaderLogoStaysDark()
    {
        using var rows = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "StatementFields.json")));
        var pdf = await PrintedReport.RenderAsync(Statement, rows.RootElement);
        Assert.Empty(pdf.Warnings);
        var page = PrintedReport.ReadPage(pdf.Pdf, 1);
        Assert.Contains("INV-000015", page.Text);
        using var image = SKBitmap.Decode(page.Image);
        SKColor At(int x, int y) => image.GetPixel((int)(x * 1.75), (int)(y * 1.75));
        Near(new SKColor(31, 58, 95), At(44, 71));
        // The same blue at opacity 21/255, on white, below the first two invoices.
        Near(new SKColor(237, 239, 242), At(223, 591));
        // The lower left corner is transparent. The upper corner overlaps an invoice date.
        Near(SKColors.White, At(201, 719));
    }

    [Fact]
    public void TheDesignPreviewRetainsTheTwoDifferentOpacities()
    {
        var doc = ReportDocument.Open(Statement);
        var header = doc.Layout.Pictures["1"];
        var watermark = doc.Layout.Pictures["2"];
        Assert.StartsWith("data:image/bmp;", header.DataUrl);
        Assert.StartsWith("data:image/png;", watermark.DataUrl);
        Assert.Equal("image/bmp", watermark.StoredMimeType);
        Assert.Equal((512, 512), (watermark.Size!.Value.Width, watermark.Size.Value.Height));
        var raw = NativeReportFixture.StreamBytes(Statement, "Embedding 2", "CONTENTS");
        Assert.Equal("data:image/bmp;base64,".Length + Convert.ToBase64String(raw).Length, watermark.BudgetLength);
        using var image = SKBitmap.Decode(Convert.FromBase64String(watermark.DataUrl!.Split(',')[1]));
        Assert.Equal(21, image.GetPixel(73, 178).Alpha);
        Assert.Equal(0, image.GetPixel(2, 2).Alpha);
        Assert.Equal(Statement, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(2)]
    public void PreserveTopAndBottomRowsAndStraightColorChannels(int height)
    {
        byte[] bmp = SmallBitmap(height);
        // A red top pixel with partial alpha, a solid green bottom pixel.
        int top = height < 0 ? 54 : 58, bottom = height < 0 ? 58 : 54;
        bmp[top + 2] = 255;
        bmp[top + 3] = 80;
        bmp[bottom + 1] = 255;
        bmp[bottom + 3] = 255;
        using var image = SKBitmap.Decode(PictureResource.TransparentBitmapPreview(bmp)!);
        Assert.Equal(new SKColor(255, 0, 0, 80), image.GetPixel(0, 0));
        Assert.Equal(new SKColor(0, 255, 0, 255), image.GetPixel(0, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(255)]
    public void KeepOrdinaryOpaqueBitmapsInTheirOriginalFormat(byte reserved)
    {
        var bmp = SmallBitmap(2);
        bmp[54] = 214;
        bmp[57] = bmp[61] = reserved;
        Assert.Null(PictureResource.TransparentBitmapPreview(bmp));
    }

    [Theory]
    [InlineData(10, 45)]
    [InlineData(10, 55)]
    [InlineData(14, 108)]
    [InlineData(18, -1)]
    [InlineData(18, int.MaxValue)]
    [InlineData(22, int.MinValue)]
    [InlineData(22, 0)]
    [InlineData(26, 24 * 65536 + 1)]
    [InlineData(26, 32 * 65536 + 2)]
    [InlineData(30, 3)]
    public void SkipUnsupportedOrTruncatedBitmaps(int offset, int value)
    {
        var bmp = SmallBitmap(2);
        bmp[57] = 21;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(offset), value);
        Assert.Null(PictureResource.TransparentBitmapPreview(bmp));
    }

    [Fact]
    public async Task ParentAndChildUseTheirOwnPicturesEvenWhenTheirEmbeddingNumbersMatch()
    {
        byte[] logo = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "PictureMark.png"));
        byte[] template = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(
            new("", 0, "Picture", "Logo", new(240, 120, 0, 0)) { Image = logo });
        byte[] bitmap = SmallBitmap(2);
        bitmap[56] = bitmap[60] = 255;
        bitmap[57] = bitmap[61] = 80;
        var child = NativeReportFixture.ReplaceContents(template, "Embedding 1", _ => bitmap);
        var both = ReportDocument.Open(template).InsertControl(new("", 0, "Subreport", "Child", new(2500, 0, 6000, 1200))
            { Report = child, ReportName = "Child.rpt" });
        var doc = ReportDocument.Open(both);
        Assert.Null(doc.Layout.Pictures["1"].TransparentPng);
        Assert.NotNull(Assert.Single(doc.Layout.Subreports).Layout.Pictures["1"].TransparentPng);
        var logoPlacement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Logo");
        var saved = doc.SaveDesign(new() { Bounds = { [logoPlacement.Id] = logoPlacement.Bounds with { Left = 300 } } });
        Assert.Equal(NativeReportFixture.StreamBytes(template, "Embedding 1", "CONTENTS"),
            NativeReportFixture.StreamBytes(saved, "Embedding 1", "CONTENTS"));
        var data = JsonSerializer.SerializeToElement(new { rows = new[] { new { } }, subreports = new { Child = new[] { new { } } } });
        var result = await PrintedReport.RenderAsync(saved, data);
        Assert.Empty(result.Warnings);
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(result.Pdf);
        var page = pdf.GetPage(1);
        var logos = page.GetImages().OrderBy(i => i.BoundingBox.Left).ToArray();
        Assert.Equal(2, logos.Length);
        using var raster = SKBitmap.Decode(PrintedReport.ReadPage(result.Pdf, 1).Image);
        SKColor Sample(int index)
        {
            var box = logos[index].BoundingBox;
            return raster.GetPixel((int)((box.Left + box.Width / 4) * 1.75), (int)((page.Height - box.Top + box.Height / 4) * 1.75));
        }
        Near(new SKColor(216, 31, 40), Sample(0));
        Near(new SKColor(255, 175, 175), Sample(1));
    }

    private static byte[] SmallBitmap(int height)
    {
        var bmp = new byte[62];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        bmp[2] = (byte)bmp.Length;
        bmp[10] = 54;
        bmp[14] = 40;
        bmp[18] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height);
        bmp[26] = 1;
        bmp[28] = 32;
        return bmp;
    }

    private static void Near(SKColor wanted, SKColor actual)
    {
        Assert.True(Math.Abs(wanted.Red - actual.Red) <= 3 && Math.Abs(wanted.Green - actual.Green) <= 3 &&
            Math.Abs(wanted.Blue - actual.Blue) <= 3 && actual.Alpha == 255, $"Expected {wanted}, found {actual}");
    }
}
