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

    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Basic", true)]
    public async Task PagingRulesSplitAtIndependentDetailBoundaries(string syntax, bool basic)
    {
        var doc = ReportDocument.Open(Read("ReportCustomer"));
        var detail = new FormatTarget("", Section: 2);
        string Rule(string suffix) => (basic ? "Formula = " : "") + "{CReport_Models_Customer.CustomerName} = \"" + suffix + "\"";
        string before = Rule("Cedar"), after = Rule("Alder");
        byte[] saved = doc.SetObjectFormat(new(detail, [
            new("NewPageBefore", Formula: before, Syntax: syntax), new("NewPageAfter", Formula: after, Syntax: syntax)]));
        var reopened = ReportDocument.Open(saved);
        var parsed = RptParser.Parse(new MemoryStream(saved)).Report!.Sections[doc.Layout.Sections[2].FileIndex];
        Assert.Equal((before, after), (parsed.NewPageBeforeFormula, parsed.NewPageAfterFormula));
        Assert.Equal(syntax, Property(reopened, detail, "NewPageAfter").Syntax);
        Assert.Equal(syntax, Property(reopened, detail, "NewPageBefore").Syntax);
        string[] labels = ["Alder", "Beech", "Cedar", "Dogwood"];
        async Task<string[][]> Pages(byte[] report)
        {
            var data = JsonSerializer.SerializeToElement(labels.Select((name, i) => new { CustomerID = i + 1, CustomerName = name }));
            var result = await PrintedReport.RenderAsync(report, data);
            Assert.Empty(result.Warnings);
            var first = PrintedReport.ReadPage(result.Pdf, 1);
            return Enumerable.Range(1, first.Count).Select(page =>
                labels.Where((page == 1 ? first : PrintedReport.ReadPage(result.Pdf, page)).Text.Contains).ToArray()).ToArray();
        }
        Assert.Equal(new[] { "Alder", "Beech", "Cedar/Dogwood" }, (await Pages(saved)).Select(p => string.Join("/", p)));
        var adjacent = reopened.SetObjectFormat(new(detail, [new("NewPageBefore", Formula: Rule("Beech"), Syntax: syntax)]));
        Assert.Equal(new[] { "Alder", "Beech/Cedar/Dogwood" }, (await Pages(adjacent)).Select(p => string.Join("/", p)));
        var suppressed = reopened.SetObjectFormat(new(detail, [new("SectionSuppress", Formula: Rule("Cedar"), Syntax: syntax)]));
        Assert.Equal(new[] { "Alder", "Beech/Dogwood" }, (await Pages(suppressed)).Select(p => string.Join("/", p)));
        byte[] cleared = reopened.SetObjectFormat(new(detail, [new("NewPageBefore", Formula: "")]));
        Assert.Null(Property(ReportDocument.Open(cleared), detail, "NewPageBefore").Formula);
        Assert.Equal(new[] { "Alder", "Beech/Cedar/Dogwood" }, (await Pages(cleared)).Select(p => string.Join("/", p)));
    }

    [Theory]
    [InlineData("Group header 0", "NewPageBefore", "Crystal", "GroupNumber = 3", "Dahlia/Birch|Ash/Cedar/Elm")]
    [InlineData("Group footer 0", "NewPageAfter", "Basic", "Formula = GroupNumber Mod 2 = 0 And Not OnLastRecord", "Dahlia/Birch|Ash/Cedar/Elm")]
    [InlineData("Details", "NewPageBefore", "Crystal", "GroupNumber = 3 And {customer.name} = \"Cedar\"", "Dahlia/Birch/Ash|Cedar/Elm")]
    [InlineData("Details", "NewPageAfter", "Basic", "Formula = GroupNumber = 3 And NextValue({customer.name}) = \"Cedar\"", "Dahlia/Birch/Ash|Cedar/Elm")]
    [InlineData("Details", "SectionSuppress", "Crystal", "GroupNumber = 3 And Not PreviousIsNull({customer.name})", "Dahlia/Birch/Elm")]
    public async Task SectionPagesUseThePrintedGroup(string section, string property, string syntax, string formula, string expected)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Read("BasicSyntax")).InsertGroup(new("", "customer.tier", "Descending")));
        var target = new FormatTarget("", Section: doc.Layout.Sections.ToList().FindIndex(s => s.Name == section));
        var saved = doc.SetObjectFormat(new(target, [new(property, Formula: formula, Syntax: syntax)]));
        Assert.Equal(formula, Property(ReportDocument.Open(saved), target, property).Formula);
        var rows = new[] { ("Ash", "Bronze"), ("Elm", (string?)null), ("Birch", "Gold"), ("Cedar", "Bronze"), ("Dahlia", "Silver") };
        var input = JsonSerializer.SerializeToElement(rows.Select(row => new { name = row.Item1, tier = row.Item2 }));
        var result = await PrintedReport.RenderAsync(saved, input);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(index =>
        {
            string text = index == 1 ? first.Text : PrintedReport.ReadPage(result.Pdf, index).Text;
            return string.Join("/", new[] { "Dahlia", "Birch", "Ash", "Cedar", "Elm" }.Where(text.Contains));
        });
        Assert.Equal(expected.Split('|'), pages);
    }

    [Theory]
    [InlineData("GroupNumber = 4", "Dahlia|Birch/Ash/Cedar|Elm")]
    [InlineData("GroupNumber = 2", "Dahlia|Birch/Ash/Cedar/Elm")]
    public async Task GroupHeaderAndFooterCanRequestDifferentBreaks(string before, string expected)
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Read("BasicSyntax")).InsertGroup(new("", "customer.tier", "Descending")));
        doc = ReportDocument.Open(doc.SetScript(new("", "FirstGroup", "Basic", "Boolean", "Formula = GroupNumber = 1")));
        FormatTarget Section(string name) => new("", Section: doc.Layout.Sections.ToList().FindIndex(s => s.Name == name));
        doc = ReportDocument.Open(doc.SetObjectFormat(new(Section("Group header 0"), [new("NewPageBefore", Formula: before)])));
        var saved = doc.SetObjectFormat(new(Section("Group footer 0"), [new("NewPageAfter", Formula: "{@FirstGroup}")]));
        var rows = JsonSerializer.SerializeToElement(new[] {
            new { name = "Ash", tier = "Bronze" }, new { name = "Birch", tier = "Gold" }, new { name = "Cedar", tier = "Bronze" },
            new { name = "Dahlia", tier = "Silver" }, new { name = "Elm", tier = "Amber" } });
        var result = await PrintedReport.RenderAsync(saved, rows);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        var pages = Enumerable.Range(1, first.Count).Select(page => string.Join("/", new[] { "Dahlia", "Birch", "Ash", "Cedar", "Elm" }
            .Where((page == 1 ? first : PrintedReport.ReadPage(result.Pdf, page)).Text.Contains)));
        Assert.Equal(expected.Split('|'), pages);
    }

    [Fact]
    public async Task UngroupedSectionHasGroupZeroAndRealRecordPositions()
    {
        var doc = ReportDocument.Open(Read("ReportCustomer"));
        var file = doc.SetObjectFormat(new(new("", Section: 2), [new("NewPageBefore", Formula: "GroupNumber = 0 And Not OnFirstRecord")]));
        string[] names = ["Alder", "Birch", "Cedar"];
        var input = JsonSerializer.SerializeToElement(names.Select(name => new { CustomerName = name }));
        var result = await PrintedReport.RenderAsync(file, input);
        for (int i = 0; i < names.Length; i++)
        {
            var page = PrintedReport.ReadPage(result.Pdf, i + 1);
            Assert.Equal(names.Length, page.Count);
            Assert.Equal([names[i]], names.Where(page.Text.Contains));
        }
    }

    [Fact]
    public async Task SectionSuppressionReadsAFormulaOnTheNextPrintedRecord()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Read("BasicSyntax")).InsertGroup(new("", "customer.tier", "Ascending")));
        doc = ReportDocument.Open(doc.SetScript(new("", "NextAmount", "Basic", "Number", "Formula = {customer.credit_limit} * 2")));
        var detail = new FormatTarget("", Section: doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"));
        var file = doc.SetObjectFormat(new(detail, [new("SectionSuppress", Formula: "GroupNumber = 1 And Next({@NextAmount}) = 40")]));
        var input = JsonSerializer.SerializeToElement(new[] { new { name = "Birch", tier = "West", credit_limit = 20 },
            new { name = "Alder", tier = "East", credit_limit = 10 } });
        var result = await PrintedReport.RenderAsync(file, input);
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("Birch", text);
        Assert.DoesNotContain("Alder", text);
    }

    [Fact]
    public async Task ConditionalPagingCountsTheSelectedRecordsInGroupSortOrder()
    {
        var doc = ReportDocument.Open(Read("BasicSyntax"));
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Descending", "customer.credit_limit")));
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", "{customer.name} <> \"Omitted\"")
            { Ordinal = selection.Ordinal, Kind = selection.Kind }));
        int detail = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var bytes = doc.SetObjectFormat(new(new("", Section: detail),
            [new("NewPageAfter", Formula: "RecordNumber = 2 And Not OnLastRecord", Syntax: "Crystal")]));
        var names = new[] { ("Omitted", "East"), ("Cedar", "East"), ("Dogwood", "West"), ("Elm", "East"), ("Birch", "West") };
        var rows = JsonSerializer.SerializeToElement(names.Select(row => new Dictionary<string, object> {
            ["customer.name"] = row.Item1, ["customer.tier"] = row.Item2, ["customer.credit_limit"] = 10, ["customer.account_code"] = row.Item1 }));
        var result = await PrintedReport.RenderAsync(bytes, rows);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(2, first.Count);
        var last = PrintedReport.ReadPage(result.Pdf, 2);
        Assert.Equal(["Dogwood", "Birch"], names.Select(row => row.Item1).Where(first.Text.Contains));
        Assert.Equal(["Cedar", "Elm"], names.Select(row => row.Item1).Where(last.Text.Contains));
    }

    [Theory]
    [InlineData("Crystal", "NewPageBefore", "Not OnFirstRecord")]
    [InlineData("Basic", "NewPageAfter", "Formula = Not OnLastRecord")]
    public async Task ConditionalPagingUsesThePrintedRecordPosition(string syntax, string property, string formula)
    {
        var doc = ReportDocument.Open(Read("ReportCustomer"));
        var bytes = doc.SetObjectFormat(new(new("", Section: 2), [new(property, Formula: formula, Syntax: syntax)]));
        string[] names = ["Alder", "Beech", "Cedar"];
        var data = JsonSerializer.SerializeToElement(names.Select((name, i) => new { CustomerID = i + 1, CustomerName = name }));
        var result = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(result.Warnings);
        var pages = names.Select((_, i) => PrintedReport.ReadPage(result.Pdf, i + 1)).ToArray();
        Assert.All(pages, p => Assert.Equal(names.Length, p.Count));
        for (int i = 0; i < pages.Length; ++i) Assert.Equal([names[i]], names.Where(pages[i].Text.Contains));
    }
}
