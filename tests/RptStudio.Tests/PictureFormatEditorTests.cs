using System.Buffers.Binary;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using SkiaSharp;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class PictureFormatEditorTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static FormatTarget Target(ReportLayout layout, string name, string scope = "") =>
        new(scope, layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);
    private static FormatProperty Get(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    [Fact]
    public void GalleryPictureAcquiresOnlyEditedNativeFormatsAndEvaluatesItsVisibilityCondition()
    {
        var original = Read("ComponentGallery.rpt");
        var doc = ReportDocument.Open(original);
        var target = Target(doc.Layout, "CustomerPhoto");
        Assert.Equal(("Picture", "number"), (Get(doc, target, "Width").Tab, Get(doc,target,"Width").Input));
        Assert.DoesNotContain(doc.InspectFormat(target).Properties, p => p.Key == "ScaleWidth");
        Assert.Equal("Boolean", Get(doc, target, "Suppress").ResultType);
        Assert.Equal(original, doc.SetObjectFormat(new(target, [new("Suppress", "false")])));
        var bytes = doc.SetObjectFormat(new(target, [new("TopLine", "1"), new("Suppress", Formula:"True", Syntax:"Crystal"), new("Width", "2100")]));
        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(("True", "Crystal"), (Get(reopened,target,"Suppress").Formula, Get(reopened,target,"Suppress").Syntax));
        Assert.Equal("1", Get(reopened, target, "TopLine").Value);
        Assert.Equal("Customer.Photo", Get(reopened, target, "SourceField").Value);
        Assert.Equal("2100", Get(reopened,target,"Width").Value);
        var payload = Payload(bytes);
        var records = TslvReader.ReadAll(payload);
        var graphic = ControlRecord.Read(payload, records, "").Single(c => c.Name == "CustomerPhoto");
        Assert.Equal([190,253,237], records.Skip(graphic.Start + 1).Take(graphic.End - graphic.Start - 1).Select(r => r.Tag));
        var band = reopened.Layout.Sections.Select((s,i) => (s,i)).Single(t => t.s.Objects.Any(c => c.Name == "CustomerPhoto"));
        int index = band.s.Objects.ToList().FindIndex(c => c.Name == "CustomerPhoto");
        Assert.True(reopened.PreviewRow("", "{}").Sections[band.i].Objects[index].Hidden);
        Assert.Equal(StreamBytes(original, "Embedding 9", "CONTENTS"), StreamBytes(bytes, "Embedding 9", "CONTENTS"));
        var cleared = ReportDocument.Open(reopened.SetObjectFormat(new(target, [new("Suppress", Formula:"")])));
        Assert.Null(Get(cleared, target, "Suppress").Formula);
        Assert.False(cleared.PreviewRow("", "{}").Sections[band.i].Objects[index].Hidden);
    }

    [Fact]
    public async Task PictureVisibilityCanCountPrintedImagesInASingleReport()
    {
        var doc = ReportDocument.Open(Read("ProductCatalog.rpt"));
        var target = Target(doc.Layout, "image1");
        var saved = doc.SetObjectFormat(new(target, [new("Suppress",
            Formula:"WhilePrintingRecords; Shared NumberVar images; images := images + 1; images = 1", Syntax:"Crystal")]));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var print = await PrintedReport.RenderAsync(saved, data.RootElement);
        Assert.Empty(print.Warnings);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Contains("Fir Desk", page.Text);
        Assert.Contains("Linen Chair", page.Text);
        using var image = SKBitmap.Decode(page.Image);
        Assert.DoesNotContain(new SKColor(213, 31, 69), image.Pixels);
        Assert.Contains(new SKColor(7, 154, 115), image.Pixels);
    }

    [Fact]
    public async Task ProductPictureKeepsItsExactScaleAndPrintsOnlyTheVisibleRows()
    {
        var original = Read("ProductCatalog.rpt");
        var doc = ReportDocument.Open(original);
        var target = Target(doc.Layout, "image1");
        Assert.Equal(("825", "500", 60m), (Get(doc,target,"ScaleWidth").Value, Get(doc,target,"ScaleHeight").Value, Get(doc,target,"ScaleWidth").UnscaledTwips));
        var saved = doc.SetObjectFormat(new(target, [new("ScaleWidth","1100.1"), new("ScaleHeight","500"), new("Suppress", Formula:"{product.name} = \"Fir Desk\"", Syntax:"Crystal")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal("660", Get(reopened,target,"Width").Value);
        Assert.Equal("1100.1", Get(reopened,target,"ScaleWidth").Value);
        Assert.Equal("500", Get(reopened,target,"ScaleHeight").Value);
        Assert.Equal(StreamBytes(original, name:"zlibBLOB 273l"), StreamBytes(saved, name:"zlibBLOB 273l"));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedProducts.json")));
        var printed = await PrintedReport.RenderAsync(saved, data.RootElement);
        var page = PrintedReport.ReadPage(printed.Pdf, 1);
        Assert.Contains("Fir Desk", page.Text); Assert.Contains("Linen Chair", page.Text);
        using var image = SKBitmap.Decode(page.Image);
        Assert.DoesNotContain(new SKColor(213, 31, 69), image.Pixels);
        Assert.Contains(new SKColor(7, 154, 115), image.Pixels);
        var resized = ReportDocument.Open(reopened.SetObjectFormat(new(target, [new("Width","300")])));
        Assert.Equal("500", Get(resized,target,"ScaleWidth").Value);
        foreach (string percent in new[]{"0","-1","0.01","1000000000","NaN"})
            Assert.Throws<ArgumentException>(()=>doc.SetObjectFormat(new(target,[new("ScaleWidth",percent)])));
        Assert.Throws<ArgumentException>(()=>doc.SetObjectFormat(new(target,[new("ScaleWidth","600"),new("Width","500")])));
    }

    [Fact]
    public void GalleryBitmapSavesAFirstScaleRecordAndLeavesOleAndChildStreamsIntact()
    {
        var original = Read("ComponentGallery.rpt");
        var host = ReportDocument.Open(original);
        var logo = Target(host.Layout, "Logo");
        var ole = Target(host.Layout, "EmbeddedSheet");
        Assert.DoesNotContain(host.InspectFormat(ole).Properties, p => p.Key == "ScaleWidth");
        Assert.Equal("6000", Get(host,logo,"ScaleWidth").Value);
        var saved = host.SetObjectFormat(new(logo,[new("ScaleWidth","150"),new("ScaleHeight","200")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(("45","30","150","200"), (Get(reopened,logo,"Width").Value,Get(reopened,logo,"Height").Value,Get(reopened,logo,"ScaleWidth").Value,Get(reopened,logo,"ScaleHeight").Value));
        Assert.Equal(StreamBytes(original, "Subdocument 7"), StreamBytes(saved, "Subdocument 7"));
        Assert.Equal(StreamBytes(original, "Embedding 9", "CONTENTS"), StreamBytes(saved, "Embedding 9", "CONTENTS"));
    }

    [Fact]
    public void ScalingAnEmbeddedCatalogChangesOnlyTheChild()
    {
        var blank = ReportDocument.Open(ReportDocument.CreateBlank());
        var original = blank.InsertControl(new("", 0, "Subreport", "Products", new(0, 0, 5000, 1000)) {
            ReportName = "Catalog.rpt", Report = Read("ProductCatalog.rpt") });
        var doc = ReportDocument.Open(original);
        var child = Assert.Single(doc.Layout.Subreports);
        var target = Target(child.Layout, "image1", child.Id);
        var saved = doc.SetObjectFormat(new(target, [new("ScaleWidth", "900"), new("SourceField", "supplier.logo")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal(("540", "supplier.logo"), (Get(reopened, target, "Width").Value, Get(reopened, target, "SourceField").Value));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
    }

    [Fact]
    public void UnknownGraphicTransformsSurviveGeometryEditsWithoutOfferingAPercentageWriter()
    {
        var source = Read("ProductCatalog.rpt");
        var changed = ReplaceContents(source,"", contents => {
            var part = ContentsCodec.Decode(contents);
            var records = TslvReader.ReadAll(part);
            var picture = ControlRecord.Read(part,records,"").Single(c=>c.Name=="image1");
            var scale = records.Skip(picture.Start+1).Take(picture.End-picture.Start-1).Single(r=>r.Tag==9);
            BinaryPrimitives.WriteInt32BigEndian(part.AsSpan(scale.StreamOffset+8+16),90 ^ 0x09090909);
            return ContentsCodec.Encode(part, contents);
        });
        var doc = ReportDocument.Open(changed); var target = Target(doc.Layout,"image1");
        Assert.DoesNotContain(doc.InspectFormat(target).Properties, p=>p.Input=="percent");
        var saved = doc.SetObjectFormat(new(target,[new("Width","700")]));
        Assert.Equal(TslvReader.ReadAll(Payload(changed)).Last(r=>r.Tag==9).Data,TslvReader.ReadAll(Payload(saved)).Last(r=>r.Tag==9).Data);
    }
}
