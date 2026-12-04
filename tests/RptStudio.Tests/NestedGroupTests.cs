using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class NestedGroupTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static NewGroup AccountGroup(string scope = "") => new(scope, "customer.account_code", "Descending", "customer.credit_limit");

    [Fact]
    public async Task InnerAndOuterGroupsPrintTheirOwnNamesOrderAndSubtotals()
    {
        var source = ReportDocument.Open(Sample("GroupDrawings.rpt"));
        var saved = source.InsertGroup(AccountGroup());
        var layout = ReportDocument.Open(saved).Layout;
        Assert.Equal(new[] { "customer.tier", "customer.account_code" }, layout.Groups.Select(g => g.Field));
        Assert.Equal(new[] { "Ascending", "Descending" }, layout.Groups.Select(g => g.Order));
        Assert.Equal(new[] { "Group header 0", "Group header 1", "Details", "Group footer 1", "Group footer 0" },
            layout.Sections.Skip(2).Take(5).Select(s => s.Name));
        var frame = layout.Sections[2].Objects.Single(o => o.Name == "GroupFrame");
        Assert.Equal((6, 180), (frame.Stroke!.EndSection, frame.Endpoint!.Y));
        using var rows = JsonDocument.Parse(Sample("CustomerGroups.json"));
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Matches(@"(?s)Key\s+B02\s+Birch.*?50\.00\s+50\.00\s+Strategic\s+C03\s+Cedar.*?-25\.00\s+A01\s+Alpha.*?100\.00\s+75\.00\s*$",
            PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    [Fact]
    public void AppendingAFourthGroupPreservesTheCatalogsThreeGroupsAndEightSummarySlots()
    {
        var original = Sample("ProductCatalog.rpt");
        var doc = ReportDocument.Open(original);
        Assert.Equal(3, doc.Layout.Groups.Count);
        const string field = "product.name";
        Assert.Contains(field, doc.Layout.GroupFields);
        var saved = doc.InsertGroup(new("", field, "Ascending", doc.Layout.GroupSumFields.First()));
        var layout = ReportDocument.Open(saved).Layout;
        Assert.Equal(doc.Layout.Groups, layout.Groups.Take(3));
        Assert.Equal(field, layout.Groups[3].Field);
        var old = TslvReader.ReadAll(Payload(original));
        var current = TslvReader.ReadAll(Payload(saved));
        static IEnumerable<TslvRecord> Pool(List<TslvRecord> records) =>
            records.SkipWhile(r => r.Tag != 111).Skip(1).TakeWhile(r => r.Tag != 112);
        foreach (int tag in new[] { 41, 115, 119, 120, 121, 127, 229 })
        {
            bool global = tag is 41 or 229;
            var records = (global ? old : Pool(old)).Where(r => r.Tag == tag).Select(r => Convert.ToHexString(r.Data)).ToArray();
            Assert.Equal(records, (global ? current : Pool(current)).Where(r => r.Tag == tag).Take(records.Length).Select(r => Convert.ToHexString(r.Data)));
        }
        Assert.Equal(8, old.Count(r => r.Tag == 127));
        var sums = current.Where(r => r.Tag == 127).ToArray();
        Assert.Equal(9, sums.Length);
        Assert.Equal(new byte[] { 0, 1, 0, 4 }, sums[^1].Data[^4..]);
        var name = current.Last(r => r.Tag == 121);
        Assert.Equal(new byte[] { 0, 0, 3, 0, 0, 0, 1, 0 }, name.Data[^8..]);
        var links = current.Where(r => r.Tag == 159).Select(r => r.Data[^12..]).ToArray();
        Assert.Contains(links, tail => tail.SequenceEqual(new byte[] { 4, 0, 3, 0, 0, 0, 0, 0, 0, 0, 3, 4 }));
        Assert.Contains(links, tail => tail.SequenceEqual(new byte[] { 2, 0, 8, 0, 0, 0, 0, 0, 0, 0, 8, 2 }));
        Assert.Equal(StreamBytes(original, name:"QESession"), StreamBytes(saved, name:"QESession"));
    }

    [Fact]
    public void AddingAnInnerGroupToAPlacedChildLeavesTheMainReportUnchanged()
    {
        var original = ControlTests.Fixture();
        var doc = ReportDocument.Open(original);
        var child = Assert.Single(doc.Layout.Subreports);
        string city = child.Layout.GroupFields.Single(f => f.EndsWith(".CustomerCity"));
        string country = child.Layout.GroupFields.Single(f => f.EndsWith(".CustomerCountry"));
        var outer = doc.InsertGroup(new(child.Id, country, "Ascending"));
        var saved = ReportDocument.Open(outer).InsertGroup(new(child.Id, city, "Descending"));
        Assert.Equal(StreamBytes(original), StreamBytes(saved));
        var reopened = Assert.Single(ReportDocument.Open(saved).Layout.Subreports);
        Assert.Equal(child.Id, reopened.Id);
        Assert.Equal(new[] { country, city }, reopened.Layout.Groups.Select(g => g.Field));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(saved, "Subdocument 7", "Opaque"));
    }
}
