using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class InsertedFormatRecordTests
{
    private static readonly byte[] Default252 =
    [
        0, 1, 0, 6, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0,
        0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
        0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0,
        0, 0, 1, 0, 0, 0, 11, (byte)'F', (byte)'i', (byte)'t', (byte)' ', (byte)'t', (byte)'o', (byte)' ', (byte)'b', (byte)'o', (byte)'x', 0
    ];

    private static readonly byte[] Subreport252 =
    [
        0, 1, 1, 6, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0,
        0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0,
        0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0,
        0, 0, 1, 0, 0, 0, 11, (byte)'F', (byte)'i', (byte)'t', (byte)' ', (byte)'t', (byte)'o', (byte)' ', (byte)'b', (byte)'o', (byte)'x', 0
    ];

    private static readonly byte[] EmptyHooks =
        [.. Enumerable.Range(0, 14).SelectMany(_ => new byte[] { 0, 0, 0, 1, 0, 0, 255, 255 })];

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    private static TslvRecord FormatRecordOf(byte[] report, string name)
    {
        byte[] payload = Payload(report);
        var records = TslvReader.ReadAll(payload);
        var control = ControlRecord.Read(payload, records, "").Single(c => c.Name == name);
        return records.Skip(control.Start + 1).Take(control.End - control.Start - 1).Single(r => r.Tag == 253);
    }

    private static void AssertSapFormat(TslvRecord format, byte[] expected252)
    {
        Assert.Equal(186, format.Data.Length);
        var inner = format.ParseChildren().Single(r => r.Tag == 252);
        Assert.Equal(expected252, inner.Data);
        Assert.Equal(EmptyHooks, format.Data[(8 + expected252.Length)..]);
    }

    [Fact]
    public void InsertedControlsWriteSapMatchingTag253FormatRecords()
    {
        byte[] blank = ReportDocument.CreateBlank();
        byte[] withLine = ReportDocument.Open(blank).InsertControl(new("", 0, "Line", "SapLine", new(120, 60, 1440, 0)));
        byte[] withBox = ReportDocument.Open(blank).InsertControl(new("", 0, "Box", "SapBox", new(120, 60, 1440, 360)));
        byte[] withText = ReportDocument.Open(blank).InsertControl(new("", 0, "Text", "SapText", new(120, 60, 1440, 240), "Hello"));
        byte[] withField = ReportDocument.Open(Read("BasicSyntax.rpt")).InsertControl(
            new("", 2, "Field", "SapField", new(120, 60, 1440, 240)) { Binding = "customer.name" });
        byte[] withPicture = ReportDocument.Open(blank).InsertControl(
            new("", 0, "Picture", "SapPicture", new(120, 60, 0, 0)) { Image = Read("PictureMark.png") });
        byte[] withDbPicture = ReportDocument.Open(Read("ProductCatalog.rpt")).InsertControl(
            new("", 2, "Field", "SapBlob", new(120, 60, 1440, 720)) { Binding = "product.image", BindingKind = NativeDatabasePicture.FieldKind });
        byte[] withSubreport = ReportDocument.Open(blank).InsertControl(
            new("", 0, "Subreport", "SapSubreport", new(120, 60, 2400, 600)) { Report = blank });

        AssertSapFormat(FormatRecordOf(withLine, "SapLine"), Default252);
        AssertSapFormat(FormatRecordOf(withBox, "SapBox"), Default252);
        AssertSapFormat(FormatRecordOf(withText, "SapText"), Default252);
        AssertSapFormat(FormatRecordOf(withField, "SapField"), Default252);
        AssertSapFormat(FormatRecordOf(withPicture, "SapPicture"), Default252);
        AssertSapFormat(FormatRecordOf(withDbPicture, "SapBlob"), Default252);
        AssertSapFormat(FormatRecordOf(withSubreport, "SapSubreport"), Subreport252);
    }

    [Fact]
    public void MaterializedPictureFormatUsesSapMatchingTag253()
    {
        var doc = ReportDocument.Open(Read("ComponentGallery.rpt"));
        var photo = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "CustomerPhoto");
        byte[] bytes = doc.SetObjectFormat(new(new("", photo.FormatIndex!.Value), [new("KeepTogether", "false")]));
        var format = FormatRecordOf(bytes, "CustomerPhoto");
        byte[] expected = [.. Default252];
        expected[5] = 0; // Keep_Object_Together = false
        AssertSapFormat(format, expected);
    }
}
