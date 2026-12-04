using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class GroupSummaryTests
{
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static TslvRecord[] Summaries(byte[] bytes) => TslvReader.ReadAll(Payload(bytes)).Where(r => r.Tag == 127).ToArray();

    [Fact]
    public async Task CountAndAverageReopenBelowTheExistingSubtotalAndPrintPerGroup()
    {
        var original = Sample("GroupDrawings.rpt");
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.True(group.CanAddSummary);
        Assert.Contains(doc.Layout.SummarySources, s => s.Source == "customer.name" && !s.Numeric);
        Assert.Contains(doc.Layout.SummarySources, s => s.Source == "customer.credit_limit" && s.Numeric);
        var counted = doc.InsertGroupSummary(new(group.Id, "customer.name", "Count"));
        var saved = ReportDocument.Open(counted).InsertGroupSummary(new(group.Id, "customer.credit_limit", "Average"));
        var reopened = ReportDocument.Open(saved);
        var footer = reopened.Layout.Sections.Single(s => s.Name == "Group footer 0");
        var count = footer.Objects.Single(o => o.Name == "GroupSummary1");
        var average = footer.Objects.Single(o => o.Name == "GroupSummary2");
        Assert.Equal(("Count of customer.name", "Avg of customer.credit_limit"), (count.Detail, average.Detail));
        Assert.Equal(count.Bounds.Top + count.Bounds.Height + 60, average.Bounds.Top);
        Assert.True(footer.HeightTwips >= average.Bounds.Top + average.Bounds.Height);
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(saved, name: "QESession"));
        Assert.Equal(3, Summaries(saved).Length);
        using var rows = JsonDocument.Parse(Sample("CustomerGroups.json"));
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        string page = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Matches(@"(?s)Key\s+Birch.*?50\.00\s+1(?:\.00)?\s+50\.00\s+Strategic\s+Alpha.*?Cedar.*?75\.00\s+2(?:\.00)?\s+37\.50\s*$", page);
    }

    [Fact]
    public void IdenticalDefinitionsShareASlotButInnerAndOuterGroupsRetainTheirOwn()
    {
        var original = Sample("GroupDrawings.rpt");
        var nested = ReportDocument.Open(original).InsertGroup(new("", "customer.account_code", "Descending"));
        var doc = ReportDocument.Open(nested);
        byte[] added = doc.InsertGroupSummary(new(doc.Layout.Groups[1].Id, "customer.credit_limit", "Average"));
        var repeated = ReportDocument.Open(added).InsertGroupSummary(new(doc.Layout.Groups[1].Id, "customer.credit_limit", "Average"));
        var outer = ReportDocument.Open(repeated).InsertGroupSummary(new(doc.Layout.Groups[0].Id, "customer.credit_limit", "Average"));
        var initial = Summaries(nested);
        Assert.Equal(initial.Length + 1, Summaries(added).Length);
        Assert.Equal(Summaries(added).Select(r => r.Data), Summaries(repeated).Select(r => r.Data));
        var final = Summaries(outer);
        Assert.Equal(initial.Length + 2, final.Length);
        Assert.Equal(new byte[] { 0, 1, 0, 2 }, final[^2].Data[^4..]);
        Assert.Equal(new byte[] { 0, 1, 0, 1 }, final[^1].Data[^4..]);
        var layout = ReportDocument.Open(outer).Layout;
        Assert.Equal(2, layout.Sections.Single(s => s.Name == "Group footer 1").Objects.Count(o => o.Name.StartsWith("GroupSummary")));
        Assert.Single(layout.Sections.Single(s => s.Name == "Group footer 0").Objects, o => o.Name.StartsWith("GroupSummary"));
    }

    [Fact]
    public void CountInAChildScopePreservesParentAndRejectsUnsupportedRequests()
    {
        var original = ControlTests.Fixture();
        var doc = ReportDocument.Open(original);
        var child = Assert.Single(doc.Layout.Subreports);
        string country = child.Layout.GroupFields.Single(f => f.EndsWith(".CustomerCountry"));
        var grouped = doc.InsertGroup(new(child.Id, country, "Ascending"));
        var current = ReportDocument.Open(grouped);
        var group = Assert.Single(Assert.Single(current.Layout.Subreports).Layout.Groups);
        Assert.Throws<ArgumentException>(() => current.InsertGroupSummary(new(group.Id, country, "Average")));
        Assert.Throws<ArgumentException>(() => current.InsertGroupSummary(new(group.Id, country, "Median")));
        Assert.Throws<ArgumentException>(() => current.InsertGroupSummary(new(group.Id, "missing.field", "Count")));
        Assert.Throws<ArgumentException>(() => current.InsertGroupSummary(new(":g0", country, "Count")));
        var saved = current.InsertGroupSummary(new(group.Id, country, "Count"));
        Assert.Equal(StreamBytes(grouped), StreamBytes(saved));
        Assert.Equal(StreamBytes(original, "Subdocument 7", "Opaque"), StreamBytes(saved, "Subdocument 7", "Opaque"));
        var reopened = Assert.Single(ReportDocument.Open(saved).Layout.Subreports);
        Assert.Contains(reopened.Layout.Sections.SelectMany(s => s.Objects), o => o.Name == "GroupSummary1");
    }
}
