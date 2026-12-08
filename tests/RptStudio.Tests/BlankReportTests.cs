using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using OpenMcdf;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public class BlankReportTests
{
    [Fact]
    public void StartsWithFiveEmptyWritableBandsAndAnEmptyNativeDatabase()
    {
        var bytes = ReportDocument.CreateBlank();
        var report = ReportDocument.Open(bytes);
        Assert.Equal(new[] {"Report header", "Page header", "Details", "Report footer", "Page footer"},
            report.Layout.Sections.Select(section => section.Name));
        Assert.All(report.Layout.Sections, section =>
        {
            Assert.Empty(section.Objects);
            Assert.True(section.CanInsert);
            Assert.False(section.Suppressed);
        });
        var connector = TslvReader.ReadAll(NativeReportFixture.Payload(bytes)).Single(record => record.Tag == 351);
        Assert.Equal(0, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(connector.Data));
        Assert.Empty(report.Layout.DatabaseFields);
        Assert.Empty(report.Layout.Parameters);
        Assert.Empty(report.Layout.Groups);
        Assert.Empty(report.Layout.Subreports);
        Assert.Equal(bytes, report.SaveDesign(new()));

        using var root = RootStorage.Open(new MemoryStream(bytes));
        Assert.Equal(new[] {"Contents", "CrystalReportDesignerStream", "QESession", "ReportInfo"},
            root.EnumerateEntries().Select(entry => entry.Name).Order(StringComparer.Ordinal));
        using var schema = root.OpenStream("QESession");
        byte[] envelope = new byte[schema.Length];
        schema.ReadExactly(envelope);
        int budget = ContentsCodec.MaxPayloadSize;
        var records = TslvReader.ReadAll(ContentsCodec.DecodeQuerySession(envelope, ref budget));
        Assert.Equal(new[] {1, 30}, records.Select(r => r.Tag));
        Assert.All(records.SelectMany(r => r.Data), value => Assert.Equal((byte)0, value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EditingAnOlderBlankRepairsOnlyRptStudiosConnector(bool rptStudioEnvelope)
    {
        var template = ReportDocument.Open(ReportDocument.CreateBlank());
        var placed = template.InsertControl(new("", 0, "Text", "Heading", new(0, 0, 2000, 240), "Before"));
        var previous = NativeReportFixture.ReplaceContents(placed, "", envelope =>
        {
            var layout = ContentsCodec.Decode(envelope);
            var connector = TslvReader.ReadAll(layout).Single(r => r.Tag == 351);
            var stale = NativeControlWriter.Frame(351, [0, 1, 0, 0, 0, 47, .. connector.Data.AsSpan(2)]);
            if (!rptStudioEnvelope) envelope[16] ^= 1;
            int start = connector.StreamOffset;
            return ContentsCodec.Encode([.. layout.AsSpan(0, start), .. stale, .. layout.AsSpan(start + 8 + connector.Data.Length)], envelope);
        });

        var old = ReportDocument.Open(previous);
        Assert.Equal(previous, old.SaveDesign(new()));
        var saved = old.SaveCopy(new Dictionary<string, string> { ["Heading"] = "After" });
        var definition = TslvReader.ReadAll(NativeReportFixture.Payload(saved)).Single(r => r.Tag == 351);
        Assert.Equal(rptStudioEnvelope ? 0 : 1, System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(definition.Data));
        Assert.Equal("After", Assert.Single(ReportDocument.Open(saved).Layout.Sections[0].Objects).Text);
        Assert.Equal(NativeReportFixture.StreamBytes(previous, name: "QESession"), NativeReportFixture.StreamBytes(saved, name: "QESession"));
    }

    [Fact]
    public async Task CreatesANamedBlankSubreportAndPrintsItsHeadingWithoutADataSource()
    {
        var template = ReportDocument.CreateBlank();
        var parent = ReportDocument.Open(template);
        var childRequest = new NewControl("", 0, "Subreport", "Subreport1", new(0, 320, 7200, 600))
            { CreateSubreport = true, ReportName = "Packing slip" };
        var withChild = new NativeEdit(parent.Layout.Revision!, Insert: childRequest).Apply(parent);
        var opened = ReportDocument.Open(withChild);
        var child = Assert.Single(opened.Layout.Subreports);
        Assert.Equal(("/1", "Packing slip"), (child.Id, child.Name));
        Assert.Equal(new[] { "Report header", "Details", "Report footer" }, child.Layout.Sections.Select(s => s.Name));
        Assert.All(child.Layout.Sections, s => { Assert.True(s.CanInsert); Assert.Empty(s.Objects); Assert.False(s.Suppressed); });
        Assert.Empty(child.Layout.DatabaseFields);
        Assert.Empty(child.Layout.Parameters);
        Assert.Equal(withChild, opened.SaveDesign(new()));

        var text = new NewControl("", 0, "Text", "Heading", new(0, 0, 4800, 300), "Parent title");
        var edited = ReportDocument.Open(opened.InsertControl(text)).InsertControl(text with { Scope = child.Id, Text = "Packing instructions" });
        var reopened = ReportDocument.Open(edited);
        Assert.Equal("Parent title", reopened.Layout.Sections[0].Objects.Single(o => o.Name == "Heading").Text);
        Assert.Equal("Packing instructions", Assert.Single(Assert.Single(reopened.Layout.Subreports).Layout.Sections[0].Objects).Text);
        using var data = JsonDocument.Parse("{}");
        var pdf = await PrintedReport.RenderAsync(edited, data.RootElement);
        var page = PrintedReport.ReadPage(pdf.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Contains("Parent title", page.Text);
        Assert.Contains("Packing instructions", page.Text);
        Assert.Equal(template, parent.SaveDesign(new()));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ANewBlankSubreportCanGrowAndTurnsReimportWhenOpeningOff(int section)
    {
        // SAP SP40 reads RptStudio's new blank subreport, in Details and in the report footer, with
        // EnableCanGrow=True and EnableReimport=False, as it reads its own insert (R-003)
        // (evidence/review-139-5264b2a/sap-parity/sap/read.log, head-newdet, head-newrf and r003).
        // SAP writes the child's 322 setting 1 for Re-import When Opening off and 0 for on
        // (evidence/review-139-5264b2a/sap-parity/sap/t-newrf-resave.rpt and t-newrf-on.rpt).
        var request = new NewControl("", section, "Subreport", "Subreport1", new(0, 0, 7200, 600)) { CreateSubreport = true };
        byte[] created = ReportDocument.Open(ReportDocument.CreateBlank()).InsertControl(request);
        var reimport = TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(created, "Subdocument 1")))
            .Single(r => r.Tag == 322);
        Assert.Equal("", reimport.ReadMutf8String(0, out int pathSize));
        Assert.Equal(1, reimport.Data[pathSize + 8]);
        Assert.True(Assert.Single(ReportDocument.Open(created).Layout.Sections[section].Objects).SubreportFormat!.CanGrow);
    }

    [Fact]
    public void BlankSubreportUsesThePlacementNameByDefaultAndRejectsMixedSourcesAndNestedCreation()
    {
        var blank = ReportDocument.CreateBlank();
        var parent = ReportDocument.Open(blank);
        var request = new NewControl("", 0, "Subreport", "Subreport1", new(0, 0, 7200, 540)) { CreateSubreport = true };
        var copy = ReportDocument.Open(parent.InsertControl(request));
        Assert.Equal("Subreport1", Assert.Single(copy.Layout.Subreports).Name);
        Assert.Throws<ArgumentException>(() => copy.InsertControl(request with { Scope = "/1" }));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { Kind = "Text" }));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { Report = blank }));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { ReportName = "../another.rpt" }));
        Assert.Throws<ArgumentException>(() => parent.InsertControl(request with { CreateSubreport = false }));
        var second = ReportDocument.Open(copy.InsertControl(request with { Name = "Subreport2" }));
        Assert.Equal(new[] { ("/1", "Subreport1"), ("/2", "Subreport2") }, second.Layout.Subreports.Select(s => (s.Id, s.Name)));
    }

    [Fact]
    public async Task PrintsOneEmptyPageAndReopensAnInsertedHeadingAndPageNumber()
    {
        byte[] blank = ReportDocument.CreateBlank();
        using var data = JsonDocument.Parse("{}");
        async Task<PrintedPage> FirstPage(byte[] bytes)
        {
            var printed = await PrintedReport.RenderAsync(bytes, data.RootElement);
            Assert.Empty(printed.Warnings);
            var page = PrintedReport.ReadPage(printed.Pdf, 1);
            Assert.Equal(1, page.Count);
            return page;
        }

        Assert.Equal("", (await FirstPage(blank)).Text);
        var report = ReportDocument.Open(blank);
        byte[] updated = report.InsertControl(new("", 0, "Text", "Heading", new(120, 24, 2700, 300), "Quarterly totals"));
        updated = ReportDocument.Open(updated).InsertControl(new("", 4, "Field", "Page", new(120, 24, 2700, 300))
            { BindingKind = "Special", Binding = "Page N of M" });
        var reopened = ReportDocument.Open(updated);
        Assert.Equal("Quarterly totals", Assert.Single(reopened.Layout.Sections[0].Objects).Text);
        Assert.Equal("Page N of M", Assert.Single(reopened.Layout.Sections[4].Objects).Binding);
        string text = (await FirstPage(updated)).Text;
        Assert.Contains("Quarterly totals", text);
        Assert.Contains("Page 1 of 1", text);
        Assert.Equal(blank, ReportDocument.CreateBlank());
    }
}
