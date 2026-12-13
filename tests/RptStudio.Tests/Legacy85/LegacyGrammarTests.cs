using System.Buffers.Binary;
using System.Text;
using RptStudio.Core;
using RptStudio.Core.Legacy85;
using Xunit;

namespace RptStudio.Tests.Legacy85;

public sealed class LegacyGrammarTests
{
    private static LegacyModel Read(byte[] data) => LegacyGrammar.Read(data, Encoding.ASCII);

    [Theory]
    [InlineData(false, false, false, 5, 6)]
    [InlineData(true, false, false, 7, 8)]
    [InlineData(true, true, false, 7, 9)]
    [InlineData(true, true, true, 7, 9)]
    public void GeneratedDesignRoundTrips(bool grouped, bool second, bool wide, int sections, int objects)
    {
        var writer = new LegacyArchiveWriter(grouped, second, wide);
        var model = Read(writer.Contents());
        Assert.Equal(sections, model.Sections.Count);
        Assert.Equal(sections, model.Areas.Count);
        Assert.Equal(objects, model.Objects.Count);
        Assert.Equal(grouped ? 1 : 0, model.Groups.Count);
        Assert.Equal("OrderCount", Assert.Single(model.Variables).Name);
        Assert.Equal(120, Assert.Single(model.Guides).Position);
        var field = Assert.Single(model.Objects, o => o.Field != 0 && model.Fields[o.Field].Name == "Gross");
        Assert.Equal("{Orders.Amount} * 1.25", model.Fields[field.Field].Source);
        Assert.Equal(2080, field.Placement.Left);
        Assert.Equal(20, field.Placement.Top);
        Assert.Equal(1800, field.Placement.Width);
        Assert.Equal(245, field.Placement.Height);
        Assert.Equal("Arial", field.Font!.Face);
        Assert.Equal(200, field.Font.Twips);
        Assert.Equal(400, field.Font.Weight);
        Assert.True(field.FieldFormat!.SystemDefaults);
        Assert.Equal(14, field.FieldFormat.Separators.Length);
        Assert.All(model.Unmapped, item => Assert.InRange(item.Offset + item.Length, 0, model.EndOffset));
        Assert.Equal(new[] {360, 360, 360, 360}, model.Margins);
        byte[] original = writer.Report();
        var doc = ReportDocument.Open(original);
        var layout = doc.Layout.LegacyArchive!.Layout!;
        Assert.Null(layout.Problem);
        Assert.Equal((sections, sections, objects), (layout.Areas, layout.Sections, layout.Objects));
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    [Fact]
    public void TheDesktopFixtureIsGeneratedFromInventedOrders()
    {
        byte[] file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Legacy85Layout.rpt"));
        Assert.Equal(new LegacyArchiveWriter(grouped: true).Report(), file);
        var archive = ReportDocument.Open(file).Layout.LegacyArchive!;
        Assert.Null(archive.Layout!.Problem);
        Assert.Equal((7, 7, 8), (archive.Layout.Areas, archive.Layout.Sections, archive.Layout.Objects));
        Assert.Equal(2, archive.Fields!.Database.Count);
        Assert.Equal("Gross", Assert.Single(archive.Fields.Formulas!).Name);
    }

    [Fact]
    public void APartialFieldArchiveKeepsItsFieldsButDoesNotOfferCounts()
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "LegacyFields.rpt"));
        var archive = ReportDocument.Open(bytes).Layout.LegacyArchive!;
        Assert.NotNull(archive.Layout!.Problem);
        Assert.Equal(2, archive.Fields!.Database.Count);
        Assert.Equal(2, archive.Fields.Formulas!.Count);
    }

    [Fact]
    public void ASectionStreamWithUnknownDataProducesANotice()
    {
        var bytes = new LegacyArchiveWriter().Report(extraData: true);
        var doc = ReportDocument.Open(bytes);
        Assert.Contains("additional section", doc.Layout.LegacyArchive!.Layout!.Problem);
        Assert.Equal(bytes, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData("ReportHeaderSection", 18, 625)]
    [InlineData("title bounds", 4, 960)]
    [InlineData("title bounds", 8, 65)]
    [InlineData("title bounds", 20, 412)]
    [InlineData("title bounds", 24, 177)]
    [InlineData("title format", 4, 0)]
    [InlineData("title border", 6, 1)]
    [InlineData("title font", 17, 265)]
    [InlineData("value display", 12, 0)]
    [InlineData("value display", 92, 2)]
    [InlineData("DetailSection", 44, 1)]
    public void EachWordChangesTheCorrespondingProperty(string name, int offset, int value)
    {
        var writer = new LegacyArchiveWriter();
        var data = writer.Contents();
        var original = Read(data);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(writer.Positions[name] + offset), (ushort)value);
        int Property(LegacyModel m)
        {
            var title = m.Objects.Single(o => o.Paragraphs.FirstOrDefault()?.Elements[0].Text == "Open orders");
            var amount = m.Objects.Single(o => o.Field != 0 && m.Fields[o.Field].Name == "Amount");
            return (name, offset) switch
            {
                ("ReportHeaderSection", _) => m.Sections.Single(s => s.Kind == 2 && s.Header).Height,
                ("title bounds", 4) => title.Placement.Left,
                ("title bounds", 8) => title.Placement.Top,
                ("title bounds", 20) => title.Placement.Width,
                ("title bounds", 24) => title.Placement.Height,
                ("title format", _) => title.Format.Suppressed ? 0 : 1,
                ("title border", _) => title.Border.Top,
                ("title font", _) => title.Paragraphs[0].Elements[0].Font.Twips,
                ("value display", 12) => amount.FieldFormat!.SystemDefaults ? 1 : 0,
                ("value display", 92) => amount.FieldFormat!.Currency,
                ("DetailSection", _) => m.Sections.Single(s => s.Kind == 4).Format.Options[7],
                _ => throw new InvalidOperationException()
            };
        }
        Assert.NotEqual(value, Property(original));
        Assert.Equal(value, Property(Read(data)));
    }

    [Theory]
    [InlineData("column count", 0, 65535)]
    [InlineData("title bounds", 2, 2)] // report instead of section
    [InlineData("title bounds", 12, 4097)]
    [InlineData("title bounds", 28, 1)] // unexpected tail
    [InlineData("title format", 0, 1283)]
    [InlineData("section index", 4, 2)]
    [InlineData("DetailSection", 2, 0)]
    [InlineData("DetailSection", 12, 0)]
    [InlineData("DetailSection", 16, 2)]
    [InlineData("DetailSection", 80, 9999)]
    [InlineData("ReportA", 62, 1)]
    public void BadRecordsLeaveTheOriginalAndFieldsAvailable(string name, int offset, int value)
    {
        var writer = new LegacyArchiveWriter();
        byte[] bytes = NativeReportFixture.ReplaceContents(writer.Report(), "", data =>
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(writer.Positions[name] + offset), (ushort)value);
            Assert.Throws<InvalidDataException>(() => Read(data));
            return data;
        });
        var report = ReportDocument.Open(bytes);
        var archive = report.Layout.LegacyArchive!;
        Assert.NotNull(archive.Layout!.Problem);
        Assert.Equal(0, archive.Layout.Objects);
        if (name != "column count") Assert.Equal(2, archive.Fields!.Database.Count);
        Assert.Equal(bytes, report.SaveDesign(new()));
    }

    [Fact]
    public void ExcessiveInlineDepthStopsBeforeTheNextChild()
    {
        var writer = new LegacyArchiveWriter();
        byte[] content = writer.Contents();
        int position = writer.Positions["logical"] + 2;
        using var stream = new MemoryStream();
        stream.Write(content.AsSpan(0, position));
        // Within each logical font replace its typeface reference with a
        // fresh typeface (class 7) and another logical font (class 9).
        for (int i = 0; i < 40; i++)
            stream.Write([7, 128, 0, 5, 1, 65, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 9, 128, 0, 5]);
        var error = Assert.Throws<InvalidDataException>(() => Read(stream.ToArray()));
        Assert.Contains("nested too deeply", error.Message);
    }

    [Fact]
    public void RejectTruncationAndTrailingObjects()
    {
        var writer = new LegacyArchiveWriter(true, true);
        var stream = writer.Contents();
        foreach (int length in writer.Positions.Values.Append(0).Append(stream.Length - 1))
            Assert.Throws<InvalidDataException>(() => Read(stream[..length]));
        Assert.Throws<InvalidDataException>(() => Read([.. stream, 0, 0]));
    }
}
