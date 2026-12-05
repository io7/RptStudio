using System.Text.Json;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class SectionExpertTests
{
    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"));
    private static FormatProperty Property(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    [Fact]
    public void SectionListUsesTheSelectedScopeAndDistinguishesSubsections()
    {
        var doc = ReportDocument.Open(Read("ConditionalFormatDialects"));
        var target = new FormatTarget("", Section: 4);
        var sheet = doc.InspectFormat(target with { IncludeSections = true });
        Assert.Null(doc.InspectFormat(target).Sections);
        Assert.Equal("Details", sheet.Name);
        Assert.Equal(new[] { "Common", "Paging", "Color" }, sheet.Properties.Select(p => p.Tab).Distinct());
        Assert.Equal(new[] { "Report header a", "Report header b" }, sheet.Sections!.Take(2).Select(s => s.Name));
        Assert.Equal("Basic", sheet.Sections!.Single(s => s.Section == 3).Properties.Single(p => p.Key == "SectionBackColor").Syntax);
        var parent = ReportDocument.Open(Read("LinkedSubreport"));
        var child = Assert.Single(parent.Layout.Subreports);
        var childTarget = new FormatTarget(child.Id, Section: 2);
        var changed = ReportDocument.Open(parent.SetObjectFormat(new(childTarget, [new("SuppressBlankSection", "true")])));
        Assert.Equal("true", Property(changed, childTarget, "SuppressBlankSection").Value);
        Assert.Equal("false", Property(changed, childTarget with { Scope = "" }, "SuppressBlankSection").Value);
    }

    [Fact]
    public void MultipleSectionsUseNativeDisplayOrderAndRestoreEveryUntouchedByte()
    {
        var bytes = Read("ReportCustomer");
        var doc = ReportDocument.Open(bytes);
        var header = new FormatTarget("", Section: 0);
        var detail = new FormatTarget("", Section: 2);
        var footer = new FormatTarget("", Section: 3);
        var changes = new (FormatTarget Target, PropertyEdit[] Edits)[] {
            (header, [new("SectionBackColor", "#123456"), new("Underlay", "true")]),
            (detail, [new("SuppressBlankSection", "true"), new("KeepSectionTogether", "false"), new("SectionSuppress", "true")]),
            (footer, [new("NewPageAfter", "true"), new("ResetPageNumberAfter", "true"), new("PrintAtBottom", "true")]) };
        ObjectFormatChange Batch(bool restore)
        {
            PropertyEdit[] Edits(FormatTarget target, PropertyEdit[] edits) => restore
                ? edits.Select(e => new PropertyEdit(e.Key, Property(doc, target, e.Key).Value)).ToArray() : edits;
            return new(header, Edits(header, changes[0].Edits)) { OtherSections = changes.Skip(1)
                .Select(c => new SectionPropertyChange(c.Target.Section!.Value, Edits(c.Target, c.Edits))).ToArray() };
        }
        var saved = doc.SetObjectFormat(Batch(false));
        var reopened = ReportDocument.Open(saved);
        var model = RptParser.Parse(new MemoryStream(saved)).Report!;
        var sections = doc.Layout.Sections.Select(s => model.Sections[s.FileIndex]).ToArray();
        Assert.Equal("#123456", sections[0].BackColor);
        Assert.True(sections[0].Underlay);
        Assert.True(sections[2].SuppressBlank);
        Assert.True(sections[2].Suppress);
        Assert.False(sections[2].KeepTogether);
        Assert.True(sections[3].NewPageAfter);
        Assert.True(sections[3].PrintAtBottomOfPage);
        Assert.True(sections[3].ResetPageNumber);
        Assert.Equal(saved, reopened.SetObjectFormat(Batch(false)));
        Assert.Equal(Payload(bytes), Payload(reopened.SetObjectFormat(Batch(true))));
        foreach (int invalid in new[] { 0, -1, 999 })
            Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(header, changes[0].Edits) {
                OtherSections = [new(invalid, [new("SectionSuppress", "true")])] }));
        Assert.Throws<ArgumentException>(() => doc.SetObjectFormat(new(detail, [new("SectionSuppress", "true"), new("Caption", "X")])));
        Assert.Equal(bytes, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData("Crystal", "{CReport_Models_Customer.CustomerName} = \"Alder Cycles\"")]
    [InlineData("Basic", "Formula = {CReport_Models_Customer.CustomerName} = \"Alder Cycles\"")]
    public async Task SectionFormulaReopensAndSuppressesOnlyTheMatchingPrintedDetail(string syntax, string source)
    {
        var doc = ReportDocument.Open(Read("ReportCustomer"));
        var target = new FormatTarget("", Section: 2);
        var saved = doc.SetObjectFormat(new(target, [new("SectionSuppress", Formula: source, Syntax: syntax),
            new("SectionBackColor", Formula: "Formula = RGB(5, 40, 70)", Syntax: "Basic")]));
        var reopened = ReportDocument.Open(saved);
        Assert.Equal((source, syntax), (Property(reopened, target, "SectionSuppress").Formula, Property(reopened, target, "SectionSuppress").Syntax));
        Assert.Equal("Basic", Property(reopened, target, "SectionBackColor").Syntax);
        var data = JsonSerializer.SerializeToElement(new[] { new { CustomerID = 1, CustomerName = "Alder Cycles" },
            new { CustomerID = 2, CustomerName = "Pine Leaf" } });
        async Task<string> Print(byte[] report)
        {
            var result = await PrintedReport.RenderAsync(report, data);
            Assert.Empty(result.Warnings);
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        var printed = await Print(saved);
        Assert.DoesNotContain("Alder Cycles", printed);
        Assert.Contains("Pine Leaf", printed);
        var cleared = reopened.SetObjectFormat(new(target, [new("SectionSuppress", Formula: "")]));
        Assert.Null(Property(ReportDocument.Open(cleared), target, "SectionSuppress").Formula);
        Assert.Contains("Alder Cycles", await Print(cleared));
    }
}
