using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    [Fact]
    public void DialogAppliesBothPlacementsInOneRevisionAndRejectsIncompleteChanges()
    {
        byte[] original = CreateLinkedSubreportSample();
        var document = ReportDocument.Open(original);
        var first = Placement(document, "ByName");
        var second = Placement(document, "ByCity");
        string source = Assert.Single(first.SubreportLinks!).Source;
        var changes = new[] { new SubreportLinkChange(first.Id, ChildKey, null, "Remove"),
            new SubreportLinkChange(second.Id, ChildKey, source) };
        var edit = new NativeEdit(document.Layout.Revision!, SetSubreportLinks: changes);
        var result = ReportDocument.Open(edit.Apply(document));
        Assert.Null(Placement(result, "ByName").SubreportLinks);
        var updated = Placement(result, "ByCity");
        Assert.NotEqual(second.Id, updated.Id);
        Assert.Equal(source, Assert.Single(updated.SubreportLinks!).Source);
        Assert.Equal(original, document.SaveDesign(new()));
        Assert.Throws<InvalidDataException>(() => edit.Apply(result));
        var invalid = edit with { SetSubreportLinks = [changes[0], changes[1] with { Source = "missing" }] };
        Assert.Throws<ArgumentException>(() => invalid.Apply(document));
        Assert.Equal(source, Assert.Single(Placement(document, "ByName").SubreportLinks!).Source);
    }

    [Fact]
    public void RemovingAndRestoringADirectLinkRoundTripsTheOriginalNativeRecords()
    {
        byte[] original = CreateLinkedSubreportSample();
        var doc = ReportDocument.Open(original);
        var byName = Placement(doc, "ByName");
        var link = Assert.Single(byName.SubreportLinks!);
        Assert.True(link.CanRemove);
        Assert.Null(byName.SubreportLinkParameters);
        var remove = new NativeEdit(doc.Layout.Revision!, new(), SetSubreportLink: new(byName.Id, ChildKey, null, "Remove"));
        byte[] unlinked = remove.Apply(doc);
        var reopened = ReportDocument.Open(unlinked);
        var removed = Placement(reopened, "ByName");
        Assert.Null(removed.SubreportLinks);
        var target = Assert.Single(removed.SubreportLinkParameters!);
        Assert.Equal((ChildKey, (byte)11), (target.Parameter, target.Type));
        var sibling = Assert.Single(Placement(doc, "ByCity").SubreportLinks!);
        var savedSibling = Assert.Single(Placement(reopened, "ByCity").SubreportLinks!);
        Assert.Equal(sibling with { RecordIndex = sibling.RecordIndex - 1 }, savedSibling);
        foreach (string stream in new[] { "Contents", "PromptManager" })
            Assert.Equal(NativeReportFixture.StreamBytes(original, "Subdocument 7", stream), NativeReportFixture.StreamBytes(unlinked, "Subdocument 7", stream));
        Assert.Throws<InvalidDataException>(() => remove.Apply(reopened));
        var restore = new SubreportLinkChange(removed.Id, ChildKey, link.Source, "Add");
        Assert.Equal(NativeReportFixture.Payload(original), NativeReportFixture.Payload(reopened.SetSubreportLink(restore)));
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(restore));
        Assert.Throws<ArgumentException>(() => reopened.SetSubreportLink(restore with { Source = CustomerTable + ".CustomerID" }));
        Assert.Throws<ArgumentException>(() => reopened.SetSubreportLink(restore with { Parameter = "Missing" }));
        Assert.Throws<ArgumentException>(() => reopened.SetSubreportLink(restore with { Action = "Remove", Source = null }));
        var edit = new NativeEdit(reopened.Layout.Revision!, new DesignChanges { Labels = { [Placement(reopened, "Text1").Id] = "Parent orders" } },
            SetSubreportLink: restore with { Source = CustomerTable + ".CustomerCity" });
        var together = ReportDocument.Open(edit.Apply(reopened));
        Assert.Equal("Parent orders", Placement(together, "Text1").Text);
        Assert.Equal(CustomerTable + ".CustomerCity", Assert.Single(Placement(together, "ByName").SubreportLinks!).Source);
    }

    [Fact]
    public async Task GroupNumberSelectionRestartsForEachLinkedParentAndPlacement()
    {
        var report = RptParser.Parse(new MemoryStream(CreateLinkedSubreportSample())).Report!;
        var placements = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray();
        var child = placements[0].Report!;
        child.Groups.Add(new GroupDefinition { TableName = CustomerTable, FieldName = "CustomerID", SortOrder = GroupSortOrder.Descending });
        child.GroupSelectionFormula = "GroupNumber = 1";
        placements[1].Report = child;
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        data["subreports"]!["OrderLines"]!.AsArray().Add(JsonNode.Parse("""{"CustomerID":21,"CustomerName":"BirchFirst","CustomerCity":"ParentB"}"""));
        var json = JsonSerializer.SerializeToElement(data);
        var result = await ModelPrinter.RenderAsync(report, PrintData.Read(json, report), new HashSet<string>());
        var text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Contains("LineTwo", text);
        Assert.Contains("LineAlt", text);
        Assert.Contains("BirchFirst", text);
        Assert.DoesNotContain("LineOne", text);
        Assert.DoesNotContain("Orphan", text);
    }

    [Fact]
    public async Task SectionSuppressionUsesTheGroupsOfEachLinkedChild()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var child = Assert.Single(doc.Layout.Subreports);
        int detail = child.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var file = doc.SetObjectFormat(new(new(child.Id, Section: detail), [new("SectionSuppress", Formula: "Formula = GroupNumber > 1", Syntax: "Basic")]));
        var layout = ReportDocument.Open(file).Layout;
        var report = RptParser.Parse(new MemoryStream(file)).Report!;
        foreach (var model in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Select(s => s.Report!).Distinct())
            model.Groups.Add(new GroupDefinition { TableName = CustomerTable, FieldName = "CustomerID", SortOrder = GroupSortOrder.Descending });
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        data["subreports"]!["OrderLines"]!.AsArray().Add(JsonNode.Parse("""{"CustomerID":21,"CustomerName":"BirchFirst","CustomerCity":"ParentB"}"""));
        var input = PrintData.Read(JsonSerializer.SerializeToElement(data), report);
        var date = new DateOnly(2026, 1, 2);
        var formats = PrintConditionalFormats.Apply(report, layout, input, null, date);
        var result = await ModelPrinter.RenderAsync(report, input, new HashSet<string>(), formats, date, layout);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Contains("LineTwo", first.Text);
        Assert.Contains("LineAlt", first.Text);
        Assert.Contains("BirchFirst", first.Text);
        Assert.DoesNotContain("LineOne", first.Text);
        Assert.DoesNotContain("Orphan", first.Text);
    }

    [Fact]
    public async Task AnUnlinkedChildSelectionNeedsAValueOnlyForThePlacementWithRows()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        byte[] saved = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove"));
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(new { rows = Array.Empty<object>() }));
        var missing = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(data)));
        Assert.Contains("ByName", missing.Message);
        Assert.Contains(ChildKey, missing.Message);
        data["subreportParameters"] = JsonNode.Parse("""{"ByName":{"Child key":"ParentA"}}""");
        var result = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(data));
        string text = PrintedReport.ReadPage(result.Pdf, 1).Text;
        Assert.Equal(new[] { "2", "1", "2", "0" }, Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("Orphan", text);
        data["subreportParameters"] = JsonNode.Parse("""{"ByCity":{"Child key":"ParentA"}}""");
        var linked = await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(data)));
        Assert.Contains("parent link", linked.Message);
    }

    // The count in the footer of the child has the records of a group that does not print too.
    [Theory]
    [InlineData(23, 2)]
    [InlineData(24, 0)]
    public async Task AScopedParameterFiltersChildGroupsOverTheirSelectedRows(int threshold, int lines)
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        byte[] saved = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove"));
        using var file = new MemoryStream(saved);
        var report = RptParser.Parse(file).Report!;
        var child = report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Single(s => s.Name == "ByName").Report!;
        child.Groups.Add(new GroupDefinition { TableName = CustomerTable, FieldName = "CustomerCity" });
        child.Fields.Add(new ParameterField { Name = "Minimum subtotal", DataType = "Float64" });
        child.GroupSelectionFormula = $"Sum({{{CustomerTable}.CustomerID}}, {{{CustomerTable}.CustomerCity}}) >= {{?Minimum subtotal}}";
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        data["subreportParameters"] = new JsonObject { ["ByName"] = new JsonObject { [ChildKey] = "ParentA", ["Minimum subtotal"] = threshold } };
        string text = await ChildPrint(report, data);
        Assert.Equal("2,1,2,0", Counts(text));
        Assert.Equal(lines, Regex.Count(text, "LineOne"));
    }

    [Fact]
    public async Task AnUnlinkedChildCanInheritItsDeclaredParentParameter()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        byte[] saved = doc.SetSubreportLink(new(Placement(doc, "ByName").Id, ChildKey, null, "Remove"));
        using var file = new MemoryStream(saved);
        var report = RptParser.Parse(file).Report!;
        report.Fields.Add(new ParameterField { Name = ChildKey, DataType = "String" });
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        data["parameters"] = new JsonObject { [ChildKey] = "ParentA" };
        Assert.Equal("2,1,2,0", await ChildPrintCounts(report, data));
    }

    private static async Task<string> ChildPrintCounts(ReportDefinition report, JsonObject data) => Counts(await ChildPrint(report, data));

    private static string Counts(string text) => string.Join(",", Regex.Matches(text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value));

    private static async Task<string> ChildPrint(ReportDefinition report, JsonObject data)
    {
        var json = JsonSerializer.SerializeToElement(data);
        var overrides = PrintData.Read(json, report);
        PrintParameters.Apply(report, overrides, new(StringComparer.OrdinalIgnoreCase), json);
        var printed = await ModelPrinter.RenderAsync(report, overrides, new HashSet<string>());
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Theory]
    [InlineData("multi")]
    [InlineData("duplicateId")]
    public void AmbiguousAndMultipleValueParametersCannotGainOrLoseADirectLink(string reason)
    {
        var original = CreateLinkedSubreportSample();
        byte[] changed = NativeReportFixture.ReplaceContents(original, reason == "multi" ? "Subdocument 7" : "", envelope =>
        {
            byte[] data = ContentsCodec.Decode(envelope);
            var records = TslvReader.ReadAll(data);
            if (reason == "multi")
            {
                var p = records.Single(r => r.Tag == 122);
                var header = p.ParseChildren()[0];
                byte[] multiple = StringParameterDefinition(Frame(113, header.Data), ChildKey, "Parent key", CustomerPromptId, true);
                return ContentsCodec.Encode([..data.AsSpan(0, p.StreamOffset), ..multiple, ..data.AsSpan(p.StreamOffset + 8 + p.Data.Length)], envelope);
            }
            var child = TslvReader.ReadAll(ContentsCodec.Decode(NativeReportFixture.StreamBytes(original, "Subdocument 7", "Contents")));
            var parameter = child.Single(r => r.Tag == 122);
            var endFields = records.First(r => r.Tag == 112).StreamOffset;
            return ContentsCodec.Encode([..data.AsSpan(0, endFields), ..Frame(122, parameter.Data), ..data.AsSpan(endFields)], envelope);
        });
        var doc = ReportDocument.Open(changed);
        var byName = Placement(doc, "ByName");
        Assert.False(Assert.Single(byName.SubreportLinks!).CanRemove);
        Assert.Null(byName.SubreportLinkParameters);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(new(byName.Id, ChildKey, null, "Remove")));
    }
}
