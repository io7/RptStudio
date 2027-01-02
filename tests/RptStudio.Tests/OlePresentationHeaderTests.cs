using System.Buffers.Binary;
using OpenMcdf;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.OleObjectFixture;

namespace RptStudio.Tests;

// A stored presentation names its target device before its aspect and its extent: [MS-OLEDS] 2.3.4. The device can hold the
// whole setup of a printer. These devices are invented, and nothing reads what is in them.
public sealed class OlePresentationHeaderTests
{
    private const string First = "\u0002OlePres000", Second = "\u0002OlePres001", Third = "\u0002OlePres002";

    private static byte[] WithDevice(byte[] presentation, int length)
    {
        byte[] device = new byte[length];
        Array.Fill(device, (byte)'A');
        return [..presentation[..8], ..I32(length + 4), ..device, ..presentation[12..]];
    }

    private static NativeOleObject.Extent? Extents(byte[] presentation)
    {
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        Add(root, First, presentation);
        int read = 0;
        var extents = NativeOleObject.Read(root, InventedClass, ref read).Extents;
        Assert.Equal(0, read); // The picture budget is for pictures.
        return extents;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(476)]
    [InlineData(477)]
    [InlineData(5_000)]
    [InlineData(200_000)]
    public void TheExtentIsReadBehindATargetDeviceOfAnySize(int device)
    {
        byte[] presentation = WithDevice(Presentation(8, Dib(4, 2, (1, 2, 3)), width: 1234, height: 5678), device);
        Assert.Equal(new NativeOleObject.Extent(1234, 5678, null), Extents(presentation));
        // A registered format has the length of its name and the name itself in place of the marker and the number.
        byte[] named = [..I32(9), .."Invented\0"u8, ..presentation[8..]];
        Assert.Equal(new NativeOleObject.Extent(1234, 5678, null), Extents(named));
    }

    [Theory]
    [InlineData(int.MinValue)]
    [InlineData(0)]
    [InlineData(1_000)]
    [InlineData(int.MaxValue)]
    public void ATargetDeviceWithAnImpossibleSizeHasNoExtent(int claimed)
    {
        byte[] presentation = Presentation(8, Dib(4, 2, (1, 2, 3)));
        Assert.NotNull(Extents(presentation));
        BinaryPrimitives.WriteInt32LittleEndian(presentation.AsSpan(8), claimed);
        Assert.Null(Extents(presentation));
    }

    [Fact]
    public void ATargetDeviceLargerThanTheFormatAllowsIsNotFollowed() =>
        Assert.Null(Extents(WithDevice(Presentation(8, Dib(4, 2, (1, 2, 3))), 300_000)));

    [Fact]
    public void AResizeAndReturnRestoresTheScaleOfAnObjectWithAPrinterSetup()
    {
        byte[] dib = Dib(40, 20, (216, 31, 40));
        byte[] original = Create(("Object", s => Embedded(s, "Invented worksheet", WithDevice(Presentation(8, dib), 5_000))));
        Assert.Equal(dib, ReportDocument.Open(original).Layout.Pictures["1"].Bytes![14..]);

        byte[] resized = Resize(original, 7, 9999);
        Assert.NotEqual(NativeReportFixture.Payload(original), NativeReportFixture.Payload(resized));
        byte[] back = Resize(resized, 2880, 1440);
        Assert.Equal(NativeReportFixture.Payload(original), NativeReportFixture.Payload(back));
        Assert.Equal(Snapshot(original, "Embedding 1"), Snapshot(back, "Embedding 1"));
    }

    private static byte[] Resize(byte[] file, int width, int height)
    {
        var doc = ReportDocument.Open(file);
        var item = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects));
        return doc.SaveDesign(new() { Bounds = { [item.Id] = item.Bounds with { Width = width, Height = height } } });
    }

    // The first presentation says what the object shows, also when it is too large to draw itself.
    [Theory]
    [InlineData(0)]
    [InlineData(1_000)]
    public void ContentDoesNotStandInForAnIconThatIsTooLarge(int device)
    {
        byte[] icon = Dib(4, 2, (0, 0, 255));
        using var memory = new MemoryStream();
        using var root = RootStorage.Create(memory);
        Add(root, First, WithDevice(Presentation(8, Dib(40, 40, (0, 0, 255)), aspect: 4), device));
        Add(root, Second, Presentation(8, Dib(4, 2, (216, 31, 40))));
        var missing = PictureResource.Read(root, 4096);
        Assert.Equal((null, PictureResource.TooLarge), (missing.DataUrl, missing.Problem));

        Add(root, Third, Presentation(8, icon, aspect: 4));
        var found = PictureResource.Read(root, 4096);
        Assert.Null(found.Problem);
        Assert.Equal(icon, found.Bytes![14..]);
    }
}
