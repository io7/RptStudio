using System.Text.Json;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;
using static RptStudio.Tests.OleObjectFixture;

namespace RptStudio.Tests;

// Invented metafiles built from the record layouts in [MS-WMF].
public sealed class MetafilePictureTests
{
    private static readonly (byte, byte, byte) Red = (216, 31, 40), Green = (24, 151, 64), Blue = (20, 60, 200);

    private static byte[] Record(ushort function, params byte[] data) => [..I32(3 + data.Length / 2), ..BitConverter.GetBytes(function), ..data];
    private static byte[] Words(params int[] values) => values.SelectMany(v => BitConverter.GetBytes((short)v)).ToArray();

    // The extent can be below zero, as in a window with its first row at the top and an upward axis.
    private static byte[] Window(int width, int height, int left = 0, int top = 0) =>
        [..Record(0x0103, Words(8)), ..Record(0x020b, Words(top, left)), ..Record(0x020c, Words(height, width))];

    private static byte[] Draw(byte[] dib, int x, int y, int width, int height, bool device = false, int operation = 0x00cc0020)
    {
        int columns = BitConverter.ToInt32(dib, 4), rows = Math.Abs(BitConverter.ToInt32(dib, 8));
        byte[] place = [..Words(rows, columns, 0, 0, height, width, y, x), ..dib];
        return device ? Record(0x0f43, [..I32(operation), 0, 0, ..place]) : Record(0x0b41, [..I32(operation), ..place]);
    }

    private static byte[] Metafile(params byte[][] records)
    {
        byte[] body = [..records.SelectMany(r => r), ..Record(0)];
        return [1, 0, 9, 0, 0, 3, ..I32(9 + body.Length / 2), 0, 0, ..I32(records.Max(r => r.Length) / 2), 0, 0, ..body];
    }

    // Every pixel has its own color, so a turned, mirrored or moved bitmap shows.
    private static SKColor Mark(int x, int y) => new((byte)(x * 20 + 10), (byte)(y * 20 + 10), 90);

    private static byte[] Marked(int width, int height, bool topDown = false)
    {
        byte[] dib = Dib(width, height, (0, 0, 0));
        int stride = (width * 3 + 3) & ~3;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int at = 40 + (topDown ? y : height - 1 - y) * stride + x * 3;
                (dib[at], dib[at + 1], dib[at + 2]) = (Mark(x, y).Blue, Mark(x, y).Green, Mark(x, y).Red);
            }
        if (topDown) I32(-height).CopyTo(dib, 8);
        return dib;
    }

    private static byte[] Report(byte[] metafile) => Create(("Sheet", s => Embedded(s, "Invented drawing", Presentation(3, metafile))));
    private static PictureResource Picture(byte[] metafile) => ReportDocument.Open(Report(metafile)).Layout.Pictures["1"];

    private static SKBitmap Composed(byte[] metafile)
    {
        var picture = Picture(metafile);
        Assert.Null(picture.Problem);
        Assert.Equal("image/png", picture.StoredMimeType);
        Assert.StartsWith("data:image/png;base64,", picture.DataUrl);
        return SKBitmap.Decode(picture.Bytes!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APictureStoredInStripsPrintsWhole(bool device)
    {
        byte[] metafile = Metafile(Window(40, -20), Draw(Dib(40, 10, Red), 0, 0, 40, -10, device), Draw(Dib(40, 10, Green), 0, -10, 40, -10, device));
        using (var image = Composed(metafile))
        {
            Assert.Equal((40, 20), (image.Width, image.Height));
            Assert.All(Enumerable.Range(0, 800), i => Assert.Equal(i / 40 < 10 ? new SKColor(216, 31, 40) : new SKColor(24, 151, 64), image.GetPixel(i % 40, i / 40)));
        }

        var result = await PrintedReport.RenderAsync(Report(metafile), JsonSerializer.SerializeToElement(new { rows = new[] { new { } } }));
        Assert.Empty(result.Warnings);
        using var page = SKBitmap.Decode(PrintedReport.ReadPage(result.Pdf, 1).Image);
        // The picture is 2880 x 1440 twips at 360, 240. The margins are 18 pt and a point has 1.75 pixels.
        SKColor At(double x, double y) => page.GetPixel((int)((18 + x / 20) * 1.75), (int)((18 + y / 20) * 1.75));
        Assert.Equal(new SKColor(216, 31, 40), At(360 + 1440, 240 + 360));
        Assert.Equal(new SKColor(24, 151, 64), At(360 + 1440, 240 + 1080));
    }

    [Fact]
    public void ASingleBitmapAtTheOriginLeavesTheRestOfTheWindowTransparent()
    {
        using var image = Composed(Metafile(Window(20, 10), Draw(Dib(10, 10, Red), 0, 0, 10, 10)));
        Assert.Equal((20, 10), (image.Width, image.Height));
        for (int y = 0; y < 10; y++)
            for (int x = 0; x < 20; x++)
                Assert.Equal(x < 10 ? new SKColor(216, 31, 40) : new SKColor(0, 0, 0, 0), image.GetPixel(x, y));
    }

    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, -1, -1)]
    public void ASingleInsetBitmapKeepsItsOffsetAndEveryPixel(bool device, int right, int down)
    {
        using var image = Composed(Metafile(Window(19 * right, 13 * down, left: -7, top: 5),
            Draw(Marked(9, 6, topDown: device), -7 + 3 * right, 5 + 4 * down, 9 * right, 6 * down, device)));
        Assert.Equal((19, 13), (image.Width, image.Height));
        for (int y = 0; y < 13; y++)
            for (int x = 0; x < 19; x++)
            {
                var color = image.GetPixel(x, y);
                if (x is >= 3 and < 12 && y is >= 4 and < 10) Assert.Equal(Mark(x - 3, y - 4), color);
                else Assert.Equal(0, color.Alpha);
            }
    }

    [Theory]
    [InlineData(5, 10)]
    [InlineData(10, 12)]
    [InlineData(20, 20)]
    public void ASingleInsetBitmapCannotBeScaled(int width, int height)
    {
        var picture = Picture(Metafile(Window(24, 24), Draw(Dib(10, 10, Red), 2, 2, width, height)));
        Assert.Null(picture.DataUrl);
        Assert.Equal(PictureResource.Metafile, picture.Problem);
    }

    [Fact]
    public void ASingleBitmapCannotAskForALargeEmptyWindow() => Assert.Equal(PictureResource.Metafile,
        Picture(Metafile(Window(100, 100), Draw(Dib(1, 1, Red), 50, 50, 1, 1))).Problem);

    [Fact]
    public void BitmapsOfDifferentResolutionKeepTheirPlacesAndEveryPixel()
    {
        // The left bitmap has one pixel in a unit and the right one half a pixel. Nothing is drawn between them.
        using var image = Composed(Metafile(Window(30, 10, left: -7, top: 5),
            Draw(Marked(10, 10), -7, 5, 10, 10), Draw(Marked(5, 5, topDown: true), 13, 5, 10, 10)));
        Assert.Equal((30, 10), (image.Width, image.Height));
        for (int y = 0; y < 10; y++)
            for (int x = 0; x < 30; x++)
            {
                var color = image.GetPixel(x, y);
                if (x is >= 10 and < 20) Assert.Equal(0, color.Alpha);
                else Assert.Equal(x < 10 ? Mark(x, y) : Mark((x - 20) / 2, y / 2), color);
            }
    }

    [Fact]
    public void AWindowInCoarseUnitsLosesNoPixels()
    {
        using var image = Composed(Metafile(Window(4, 2), Draw(Marked(8, 8), 0, 0, 2, 2), Draw(Marked(8, 8), 2, 0, 2, 2)));
        Assert.Equal((16, 8), (image.Width, image.Height));
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 16; x++) Assert.Equal(Mark(x % 8, y), image.GetPixel(x, y));
    }

    [Fact]
    public void ALaterBitmapCoversAnEarlierOne()
    {
        using var image = Composed(Metafile(Window(20, 20), Draw(Dib(20, 20, Red), 0, 0, 20, 20), Draw(Dib(10, 10, Blue), 5, 5, 10, 10)));
        Assert.Equal(new SKColor(216, 31, 40), image.GetPixel(4, 4));
        Assert.Equal(new SKColor(20, 60, 200), image.GetPixel(5, 5));
        Assert.Equal(new SKColor(20, 60, 200), image.GetPixel(14, 14));
        Assert.Equal(new SKColor(216, 31, 40), image.GetPixel(15, 15));
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("text color", true)]
    [InlineData("rectangle")]
    [InlineData("window moved")]
    [InlineData("window resized")]
    [InlineData("mapping mode")]
    [InlineData("mask")]
    [InlineData("outside")]
    [InlineData("before the window")]
    [InlineData("mirrored")]
    [InlineData("upside down")]
    [InlineData("compressed")]
    [InlineData("cut off")]
    [InlineData("no pixels")]
    public void AMetafileThatNeedsMoreThanCopyingIsRefusedWhole(string change, bool drawn = false)
    {
        byte[] first = Draw(Dib(10, 10, Red), 0, 0, 10, 10), dib = Dib(10, 10, Green), second = Draw(dib, 10, 0, 10, 10), between = [];
        byte[] compressed = (byte[])dib.Clone(), empty = (byte[])dib.Clone();
        compressed[16] = 1;
        I32(0).CopyTo(empty, 4);
        switch (change)
        {
            case "text color": between = Record(0x0209, 0, 0, 0, 0); break;
            case "rectangle": between = Record(0x041b, Words(5, 5, 0, 0)); break;
            case "window moved": between = Record(0x020b, Words(0, 1)); break;
            case "window resized": between = Record(0x020c, Words(10, 40)); break;
            case "mapping mode": between = Record(0x0103, Words(1)); break;
            case "mask": second = Draw(dib, 10, 0, 10, 10, operation: 0x008800c6); break;
            case "outside": second = Draw(dib, 11, 0, 10, 10); break;
            case "before the window": second = Draw(dib, -1, 0, 10, 10); break;
            case "mirrored": second = Draw(dib, 20, 0, -10, 10); break;
            case "upside down": second = Draw(dib, 10, 10, 10, -10); break;
            case "compressed": second = Draw(compressed, 10, 0, 10, 10); break;
            case "cut off": second = Draw(dib[..^40], 10, 0, 10, 10); break;
            case "no pixels": second = Draw(empty, 10, 0, 10, 10); break;
        }
        var picture = Picture(Metafile(Window(20, 10), first, between, second));
        Assert.Equal(drawn, picture.DataUrl != null);
        Assert.Equal(drawn ? null : PictureResource.Metafile, picture.Problem);
    }

    // The places in this window need a grid of 900 million pixels.
    [Fact]
    public void AFewBytesCannotAskForALargePicture() => Assert.Equal(PictureResource.Metafile,
        Picture(Metafile(Window(30011, 30011), Draw(Dib(1, 1, Red), 0, 0, 1, 1), Draw(Dib(1, 1, Green), 1, 1, 1, 1))).Problem);

    // Every cover paints the whole grid again, which costs time and no memory.
    [Fact]
    public void AFewBytesCannotPaintALargeAreaManyTimes()
    {
        byte[] cover = Draw(Dib(1, 1, Red), 0, 0, 36, 36), dot = Draw(Dib(1, 1, Green), 1, 1, 1, 1);
        using (var image = Composed(Metafile(Window(36, 36), cover, dot)))
            Assert.Equal((36, 36, new SKColor(24, 151, 64), new SKColor(216, 31, 40)), (image.Width, image.Height, image.GetPixel(1, 1), image.GetPixel(35, 35)));
        Assert.Equal(PictureResource.Metafile, Picture(Metafile(Window(36, 36), cover, cover, cover, dot)).Problem);
    }

    // Two strips, one above the other. Each color byte is one of this many values, the same ones in every run.
    private static byte[] Strips(int width, int height, int values)
    {
        var random = new Random(8235);
        byte[] Strip()
        {
            byte[] dib = Dib(width, height, (0, 0, 0));
            for (int at = 40; at < dib.Length; at++) dib[at] = (byte)random.Next(values);
            return dib;
        }
        return Metafile(Window(width, height * 2), Draw(Strip(), 0, 0, width, height), Draw(Strip(), 0, height, width, height));
    }

    // Noise does not compress, and a data URL is a third longer than its picture.
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(256, false)]
    public void AComposedPictureCostsNoMoreThanTheBytesReadForIt(int values, bool drawn)
    {
        byte[] presentation = Presentation(3, Strips(200, 100, values));
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        Add(root, "\u0002OlePres000", presentation);
        var picture = PictureResource.Read(root, 1 << 20);
        Assert.Equal((drawn, drawn ? null : PictureResource.Metafile), (picture.DataUrl != null, picture.Problem));
        Assert.Equal(presentation.Length, picture.BudgetLength);
        Assert.InRange(picture.DataUrl?.Length ?? 0, 0, presentation.Length);
    }

    // Entries of a damaged file can name the same sectors, so its pictures can be larger together than the file.
    // These four need 23 MB of the 32 MiB as metafiles, and their data URLs would need about 35 MB.
    [Fact]
    public void NoisyMetafilesDoNotStopAReportFromOpening()
    {
        const string name = "\u0002OlePres000";
        byte[] noisy = Presentation(3, Strips(1300, 744, 256)), small = Presentation(8, Dib(60, 60, Red));
        byte[] report = Create([.. Enumerable.Range(0, 4).Select(i =>
            ("Sheet " + i, (Action<Storage>)(s => Embedded(s, "Invented drawing", i == 0 ? noisy : small))))]);
        var (start, length) = (0, 0);
        for (int i = 0; i < 4; i++)
            ChangeEntry(report, name, i, (file, at) =>
            {
                if (BitConverter.ToInt32(file, at + 120) is var size && size > length) (start, length) = (BitConverter.ToInt32(file, at + 116), size);
            });
        Assert.Equal(noisy.Length, length);
        for (int i = 0; i < 4; i++)
            report = ChangeEntry(report, name, i, (file, at) =>
            {
                I32(start).CopyTo(file, at + 116);
                I32(length).CopyTo(file, at + 120);
            });

        var pictures = ReportDocument.Open(report).Layout.Pictures;
        Assert.Equal(4, pictures.Count);
        Assert.All(pictures.Values, p => Assert.Equal((null, PictureResource.Metafile), (p.DataUrl, p.Problem)));
    }
}
