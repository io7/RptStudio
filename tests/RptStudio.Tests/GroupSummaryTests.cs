using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task EachDistinctCountUsesTheTableChosenForThatSummary()
    {
        byte[] saved = Sample("ProductCatalog.rpt");
        var group = ReportDocument.Open(saved).Layout.Groups.Single(g => g.Field == "cat_class.name");
        foreach (var source in new[] { "product.name", "supplier.name", "cat_class.name" })
            saved = ReportDocument.Open(saved).InsertGroupSummary(new(group.Id, source, "DistinctCount"));
        var data = JsonNode.Parse(Sample("LinkedProducts.json"))!;
        async Task<string> Print()
        {
            var result = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(data));
            return PrintedReport.ReadPage(result.Pdf, 1).Text;
        }
        // Two products from different suppliers in the same class. An unmatched product drops out.
        Assert.Matches(@"(?m)^2\r?\n2\r?\n1\r?$", await Print());
        data["tables"]!["product"]![1]!["supplier_id"] = 20;
        var page = await Print();
        Assert.Contains("Linen Chair CHAIR-B Birch Works", page);
        Assert.Matches(@"(?m)^2\r?\n1\r?\n1\r?$", page);
    }

    [Fact]
    public async Task NumericSummariesKeepTheSourceTableAndAggregateAfterReopening()
    {
        byte[] saved = Sample("ProductCatalog.rpt");
        var layout = ReportDocument.Open(saved).Layout;
        var group = layout.Groups.Single(g => g.Field == "cat_class.name");
        int details = layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        // Place each unused column once to register it, then remove the temporary controls.
        foreach (var table in new[] { "cat_class", "cat_group" })
        {
            var doc = ReportDocument.Open(saved);
            saved = doc.InsertControl(new("", details, "Field", table + "Id", new(0, 500, 1400, 240)) { Binding = table + ".parent_id" });
            var reopened = ReportDocument.Open(saved);
            saved = reopened.DeleteControl(reopened.Layout.Sections[details].Objects.Single(o => o.Name == table + "Id").Id);
        }
        foreach (var source in new[] { "cat_class.parent_id", "cat_group.parent_id" })
            foreach (var function in new[] { "Sum", "Average" })
                saved = ReportDocument.Open(saved).InsertGroupSummary(new(group.Id, source, function));
        using var data = JsonDocument.Parse(Sample("LinkedProducts.json"));
        var result = await PrintedReport.RenderAsync(saved, data.RootElement);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Matches(@"60\.00\s+30\.00\s+50\.00\s+25\.00", page.Text);
    }

    [Fact]
    public async Task RankedSummariesReadTheColumnOfTheirOwnTable()
    {
        byte[] saved = Sample("ProductCatalog.rpt");
        var layout = ReportDocument.Open(saved).Layout;
        var group = layout.Groups.Single(g => g.Field == "cat_class.name");
        int details = layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        // Place each unused column once to register it, then remove the temporary controls.
        foreach (var table in new[] { "cat_class", "cat_group" })
        {
            saved = ReportDocument.Open(saved).InsertControl(new("", details, "Field", table + "Id", new(0, 500, 1400, 240)) { Binding = table + ".parent_id" });
            var reopened = ReportDocument.Open(saved);
            saved = reopened.DeleteControl(reopened.Layout.Sections[details].Objects.Single(o => o.Name == table + "Id").Id);
        }
        foreach (var source in new[] { "cat_class.parent_id", "cat_group.parent_id" })
            saved = ReportDocument.Open(saved).InsertGroupSummary(new(group.Id, source, "Median"));
        using var data = JsonDocument.Parse(Sample("LinkedProducts.json"));
        var result = await PrintedReport.RenderAsync(saved, data.RootElement);
        // The same rows give the averages 30 and 25 in NumericSummariesKeepTheSourceTableAndAggregateAfterReopening.
        Assert.Matches(@"30\.00\s+25\.00", PrintedReport.ReadPage(result.Pdf, 1).Text);
    }

    [Fact]
    public async Task SampleVarianceUsesTheNumericSourceAndResetsBetweenGroups()
    {
        var original = Sample("GroupDrawings.rpt");
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        var function = Assert.Single(doc.Layout.SummaryFunctions, f => f.Name == "Variance");
        Assert.True(function.NumericOnly);
        Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(group.Id, "customer.name", function.Name)));

        var request = new NewGroupSummary(group.Id, "customer.credit_limit", function.Name);
        var saved = doc.InsertGroupSummary(request);
        var reopened = ReportDocument.Open(saved);
        var placed = reopened.Layout.Sections.Single(s => s.Name == "Group footer 0").Objects.Single(o => o.Name == "GroupSummary1");
        Assert.Equal("Variance of customer.credit_limit", placed.Detail);
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(saved, name: "QESession"));
        var summaries = Summaries(saved);
        Assert.Equal(Summaries(original).Length + 1, summaries.Length);
        Assert.True(NativeDatabaseFields.Nested(summaries[^1].Data, 126, out var value));
        var definition = Assert.IsType<NativeSummaryDefinition>(NativeSummaryDefinition.Read(value));
        Assert.Equal(2, definition.Operation);
        Assert.Equal(request.Field, definition.Summarized.Name);
        Assert.Equal(new byte[] { 0, 1, 0, 1 }, summaries[^1].Data[^4..]);
        Assert.Equal(summaries.Select(s => s.Data), Summaries(reopened.InsertGroupSummary(request)).Select(s => s.Data));

        using var rows = JsonDocument.Parse(Sample("SummaryCustomers.json"));
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(print.Warnings);
        string page = PrintedReport.ReadPage(print.Pdf, 1).Text;
        Assert.Matches(@"(?s)North.*?30\.00\s+400\.00\s+South.*?16\.00\s+0\.00\s*$", page);
    }

    [Fact]
    public async Task PopulationStatisticsUseTheNumericSourceResetBetweenGroupsAndReuseDefinitions()
    {
        var original = Sample("GroupDrawings.rpt");
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        var expected = new[] {
            ("PopulationStandardDeviation", "Population standard deviation", "PopStdDev", (byte)8),
            ("PopulationVariance", "Population variance", "PopVar", (byte)7)
        };
        byte[] saved = original;
        foreach (var (name, label, prefix, operation) in expected)
        {
            var current = ReportDocument.Open(saved);
            var function = Assert.Single(current.Layout.SummaryFunctions, f => f.Name == name);
            Assert.Equal(label, function.Label);
            Assert.True(function.NumericOnly);
            Assert.Throws<ArgumentException>(() => current.InsertGroupSummary(new(group.Id, "customer.name", name)));

            var request = new NewGroupSummary(group.Id, "customer.credit_limit", name);
            int beforeCount = Summaries(saved).Length;
            saved = current.InsertGroupSummary(request);
            var reopened = ReportDocument.Open(saved);
            var summaries = Summaries(saved);
            Assert.Equal(beforeCount + 1, summaries.Length);
            Assert.True(NativeDatabaseFields.Nested(summaries[^1].Data, 126, out var value));
            var definition = Assert.IsType<NativeSummaryDefinition>(NativeSummaryDefinition.Read(value));
            Assert.Equal(operation, definition.Operation);
            Assert.Equal(request.Field, definition.Summarized.Name);
            Assert.Equal(new byte[] { 0, 1, 0, 1 }, summaries[^1].Data[^4..]);
            Assert.Equal(summaries.Select(s => s.Data), Summaries(reopened.InsertGroupSummary(request)).Select(s => s.Data));
            var placed = reopened.Layout.Sections.Single(s => s.Name == "Group footer 0").Objects
                .Last(o => o.Name.StartsWith("GroupSummary", StringComparison.Ordinal));
            Assert.Equal(prefix + " of customer.credit_limit", placed.Detail);
        }
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(saved, name: "QESession"));

        using var rows = JsonDocument.Parse(Sample("SummaryCustomers.json"));
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(print.Warnings);
        var page = PrintedReport.ReadPage(print.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Matches(@"(?s)North.*?30\.00\s+16\.33\s+266\.67\s+South.*?16\.00\s+0\.00\s+0\.00\s*$", page.Text);
    }

    [Fact]
    public async Task PopulationSummariesResolveSharedColumnsWithoutDetailPlacements()
    {
        byte[] saved = Sample("ProductCatalog.rpt");
        var layout = ReportDocument.Open(saved).Layout;
        var group = layout.Groups.Single(g => g.Field == "cat_class.name");
        int details = layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        foreach (var table in new[] { "cat_class", "cat_group" })
        {
            var doc = ReportDocument.Open(saved);
            saved = doc.InsertControl(new("", details, "Field", table + "Id", new(0, 500, 1400, 240)) { Binding = table + ".parent_id" });
            var reopened = ReportDocument.Open(saved);
            saved = reopened.DeleteControl(reopened.Layout.Sections[details].Objects.Single(o => o.Name == table + "Id").Id);
        }
        foreach (var source in new[] { "cat_class.parent_id", "cat_group.parent_id" })
            foreach (var function in new[] { "PopulationVariance", "PopulationStandardDeviation" })
                saved = ReportDocument.Open(saved).InsertGroupSummary(new(group.Id, source, function));
        var data = JsonNode.Parse(Sample("LinkedProducts.json"))!;
        data["tables"]!["product"]![1]!["category_id"] = 41;
        data["tables"]!["cat_class"]!.AsArray().Add(new JsonObject { ["category_id"] = 41, ["parent_id"] = 50, ["name"] = "Furniture" });
        data["tables"]!["cat_group"]!.AsArray().Add(new JsonObject { ["category_id"] = 50, ["parent_id"] = 29, ["name"] = "Interior" });
        data["tables"]!["cat_division"]!.AsArray().Add(new JsonObject { ["category_id"] = 29, ["name"] = "Home" });
        var result = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(data));
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Matches(@"100\.00\s+10\.00\s+4\.00\s+2\.00", page.Text);
    }

    [Fact]
    public async Task SingleObservationGroupPrintsZeroForPopulationAndBlankForSample()
    {
        byte[] saved = Sample("GroupDrawings.rpt");
        string group = Assert.Single(ReportDocument.Open(saved).Layout.Groups).Id;
        foreach (string func in new[] { "StandardDeviation", "Variance", "PopulationStandardDeviation", "PopulationVariance" })
            saved = ReportDocument.Open(saved).InsertGroupSummary(new(group, "customer.credit_limit", func));
        using var rows = JsonDocument.Parse(Sample("CustomerGroups.json"));
        var result = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Matches(@"(?s)Key\s+Birch.*?50\.00\s+0\.00\s+0\.00\s+Strategic", page.Text);
    }

    [Fact]
    public async Task ASingleObservationLeavesSampleVarianceBlank()
    {
        var doc = ReportDocument.Open(Sample("GroupDrawings.rpt"));
        var saved = doc.InsertGroupSummary(new(Assert.Single(doc.Layout.Groups).Id, "customer.credit_limit", "Variance"));
        using var rows = JsonDocument.Parse(Sample("CustomerGroups.json"));
        var print = await PrintedReport.RenderAsync(saved, rows.RootElement);
        Assert.Empty(print.Warnings);
        Assert.Matches(@"(?s)Key.*?50\.00\s+Strategic.*?75\.00\s+7,812\.50\s*$",
            PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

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
    public void FourSummaryOperationsReuseTheExactDefinitionsFromTheNativeReference()
    {
        byte[] original = Sample("SummaryFunctions.rpt");
        byte[] saved = original;
        var expected = new[] {
            ("Minimum", "shipment.weight_kg", "Min"),
            ("Maximum", "shipment.weight_kg", "Max"),
            ("DistinctCount", "shipment.carrier_id", "DistinctCount"),
            ("StandardDeviation", "shipment.freight_cost", "StdDev")
        };
        string id = Assert.Single(ReportDocument.Open(original).Layout.Groups).Id;
        foreach (var (function, field, _) in expected)
            saved = ReportDocument.Open(saved).InsertGroupSummary(new(id, field, function));
        var group = ReportDocument.Open(saved).Layout.Sections.Single(s => s.Name == "Group footer 0");
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i].Item3 + " of " + expected[i].Item2, group.Objects.Single(o => o.Name == $"GroupSummary{i + 1}").Detail);
        Assert.Equal(Summaries(original).Select(r => r.Data), Summaries(saved).Select(r => r.Data));
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(saved, name: "QESession"));
    }

    [Fact]
    public async Task NumericExtremaDistinctNamesAndSampleDeviationFollowEachGroup()
    {
        byte[] saved = Sample("GroupDrawings.rpt");
        var doc = ReportDocument.Open(saved);
        string group = Assert.Single(doc.Layout.Groups).Id;
        foreach (string func in new[] { "Minimum", "Maximum", "StandardDeviation" })
            Assert.Throws<ArgumentException>(() => doc.InsertGroupSummary(new(group, "customer.name", func)));
        foreach (string func in new[] { "Minimum", "Maximum", "DistinctCount", "StandardDeviation" })
            saved = ReportDocument.Open(saved).InsertGroupSummary(new(group, func == "DistinctCount" ? "customer.name" : "customer.credit_limit", func));
        using var rows = JsonDocument.Parse(Sample("SummaryCustomers.json"));
        var result = await PrintedReport.RenderAsync(saved, rows.RootElement);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Matches(@"(?s)North.*?30\.00\s+-10\.00\s+30\.00\s+2(?:\.00)?\s+20\.00\s+South", page.Text);
        Assert.Matches(@"(?s)South.*?16\.00\s+8\.00\s+8\.00\s+1(?:\.00)?\s+0\.00\s*$", page.Text);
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
        byte[] distinct = ReportDocument.Open(saved).InsertGroupSummary(new(group.Id, country, "DistinctCount"));
        Assert.Equal(StreamBytes(saved), StreamBytes(distinct));
        var scoped = Assert.Single(ReportDocument.Open(distinct).Layout.Subreports);
        Assert.Contains(scoped.Layout.Sections.SelectMany(s => s.Objects),
            o => o.Name == "GroupSummary2" && o.Detail == "DistinctCount of " + country);
    }
}
