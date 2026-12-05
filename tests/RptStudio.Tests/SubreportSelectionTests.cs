using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ControlTests
{
    private static SubreportLinkChange Filter(ReportDocument doc, string placement, string? field)
    {
        var obj = Placement(doc, placement);
        var link = Assert.Single(obj.SubreportLinks!);
        return new(obj.Id, link.Parameter, link.Source) { SelectData = field != null, SelectionField = field };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedChildFiltersKeepThePlacementSourcesAndPrintOnlyMatchingRows(bool useFormula)
    {
        var original = CreateLinkedSubreportSample();
        var doc = ReportDocument.Open(original);
        var rows = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "LinkedSubreport.json")))!.AsObject();
        var lines = rows["subreports"]!["OrderLines"]!.AsArray();
        lines[0]!["CustomerCountry"] = "ParentA";
        lines[1]!["CustomerCountry"] = "Elsewhere";
        lines[2]!["CustomerCountry"] = "CityA";
        async Task<string> Counts(byte[] bytes)
        {
            var result = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(rows));
            return string.Join(",", Regex.Matches(PrintedReport.ReadPage(result.Pdf, 1).Text, @"(?m)^[ \t]*(\d+)[ \t]*\r?$").Select(m => m.Groups[1].Value));
        }
        const string country = CustomerTable + ".CustomerCountry";
        string chosen = useFormula ? "@ChildCountry" : country;
        if (useFormula)
        {
            original = doc.SetScript(new(doc.Layout.Subreports.Single().Id, "ChildCountry", "Crystal", "String", "{" + country + "}"));
            doc = ReportDocument.Open(original);
        }
        var enabled = doc.SetSubreportLink(Filter(doc, "ByName", chosen));
        var filtered = ReportDocument.Open(enabled);
        var rule = Assert.Single(filtered.Layout.Subreports.Single().Layout.Scripts, s => s.Kind == "Record selection");
        Assert.Equal($" (  {{{chosen}}} = {{?{ChildKey}}}  )  ", rule.Text);
        foreach (string placement in new[] { "ByName", "ByCity" })
        {
            var before = Assert.Single(Placement(doc, placement).SubreportLinks!);
            var after = Assert.Single(Placement(filtered, placement).SubreportLinks!);
            Assert.Equal(before.Source, after.Source);
            Assert.True(after.SelectData);
            Assert.True(after.CanSetSelection);
            Assert.Equal(chosen, after.SelectionField);
        }
        Assert.Equal("2,1,0,0", await Counts(original));
        Assert.Equal("1,1,0,0", await Counts(enabled));
        byte[] disabled = filtered.SetSubreportLink(Filter(filtered, "ByCity", null));
        Assert.Equal("2,1,0,0", await Counts(disabled));
        var reopened = ReportDocument.Open(disabled);
        Assert.Equal("", Assert.Single(reopened.Layout.Subreports.Single().Layout.Scripts, s => s.Kind == "Record selection").Text);
        Assert.False(Assert.Single(Placement(reopened, "ByName").SubreportLinks!).SelectData);
        Assert.Throws<ArgumentException>(() => doc.SetSubreportLink(Filter(doc, "ByName", CustomerTable + ".CustomerID")));
        Assert.Throws<ArgumentException>(() => new NativeEdit(doc.Layout.Revision!, SetSubreportLinks:
            [Filter(doc, "ByName", chosen), Filter(doc, "ByCity", CustomerTable + ".CustomerName")]).Apply(doc));
        Assert.Equal(original, doc.SaveDesign(new()));
    }

    [Fact]
    public void RemovingTheLastFilteredPlacementRestoresTheOriginalFormula()
    {
        var doc = ReportDocument.Open(CreateLinkedSubreportSample());
        var child = doc.Layout.Subreports.Single();
        var rule = Assert.Single(child.Layout.Scripts, s => s.Kind == "Record selection");
        const string manual = "(True Or False)\r\n// keep the original rule";
        doc = ReportDocument.Open(doc.SetScript(new(child.Id, rule.Name, "Crystal", "Boolean", manual) { Ordinal = rule.Ordinal }));
        var filtered = ReportDocument.Open(doc.SetSubreportLink(Filter(doc, "ByCity", CustomerTable + ".CustomerName")));
        var first = filtered.SetSubreportLink(new(Placement(filtered, "ByName").Id, ChildKey, null, "Remove"));
        var remaining = ReportDocument.Open(first);
        Assert.True(Assert.Single(Placement(remaining, "ByCity").SubreportLinks!).SelectData);
        var last = remaining.SetSubreportLink(new(Placement(remaining, "ByCity").Id, ChildKey, null, "Remove"));
        var emptied = ReportDocument.Open(last);
        Assert.Equal(manual, Assert.Single(emptied.Layout.Subreports.Single().Layout.Scripts, s => s.Kind == "Record selection").Text);
        Assert.Null(Placement(emptied, "ByCity").SubreportLinks);
    }

    [Fact]
    public void FindingTheNativeComparisonPreservesOtherConditionsAndIgnoresComments()
    {
        const string f = "Orders.Region", p = "Region", first = "{Orders.Status}={?Status}";
        string comparison = "{" + f + "}={?" + p + "}";
        string source = first + "\r\nand\r\n" + comparison + "\r\nand\r\n{Orders.Group}={?Group}";
        var target = Assert.IsType<NativeSubreportSelection.Clause>(NativeSubreportSelection.Find(source, f, p));
        Assert.Equal(first + "\r\nand\r\n{Orders.Group}={?Group}", source.Remove(target.RemoveAt, target.RemoveLength));
        Assert.Null(NativeSubreportSelection.Find("True /*\r\nand\r\n"+comparison+"\r\nand\r\n*/", f, p));
    }
}
