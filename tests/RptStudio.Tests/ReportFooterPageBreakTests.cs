using System.Text.Json;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ReportFooterPageBreakTests
{
    private static ReportDocument Open(string name) =>
        ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt")));

    private static ReportDocument Label(ReportDocument doc, string scope, int section, string text) =>
        ReportDocument.Open(doc.InsertControl(new(scope, section, "Text", text, new(0, 0, 2000, 220), text)));

    private static byte[] Set(ReportDocument doc, string scope, int section, params PropertyEdit[] properties) =>
        doc.SetObjectFormat(new(new(scope, Section: section), properties));

    private static JsonElement Rows(params string[] names) => JsonSerializer.SerializeToElement(new
    {
        rows = names.Select(name => new Dictionary<string, string> { ["customer.name"] = name, ["customer.tier"] = "A" })
    });

    private static async Task<string> Pages(byte[] report, JsonElement input)
    {
        var result = await PrintedReport.RenderAsync(report, input);
        Assert.Empty(result.Warnings);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        const string anchors = "ReportStart|FooterAnchor|AlphaAnchor|ZuluAnchor|ChildStart|ChildEnd|GroupEnd|FooterSecond|FooterAccount|Alder Workshop|Birch Workshop";
        return string.Join("|", Enumerable.Range(1, first.Count).Select(page =>
            string.Join("/", Regex.Matches((page == 1 ? first : PrintedReport.ReadPage(result.Pdf, page)).Text, anchors)
                .Select(m => m.Value))));
    }

    [Theory]
    [InlineData(false, false, "ReportStart")]
    [InlineData(false, true, "ReportStart|")]
    [InlineData(true, false, "ReportStart/FooterAnchor")]
    [InlineData(true, true, "ReportStart|FooterAnchor")]
    public async Task EmptyReportBreaksBeforeAnEmptyOrLabelledFooter(bool label, bool enabled, string expected)
    {
        var doc = Label(Open("BasicSyntax"), "", 0, "ReportStart");
        if (label) doc = Label(doc, "", 3, "FooterAnchor");
        var report = Set(doc, "", 3, new PropertyEdit("NewPageBefore", enabled ? "true" : "false"));
        Assert.Equal(expected, await Pages(report, Rows()));
    }

    [Fact]
    public async Task BlankFooterAfterHiddenObjectStillBreaksUnlessTheSectionIsSuppressed()
    {
        var doc = Label(Label(Open("BasicSyntax"), "", 0, "ReportStart"), "", 3, "FooterAnchor");
        int label = doc.Layout.Sections[3].Objects.Single(o => o.Name == "FooterAnchor").FormatIndex!.Value;
        doc = ReportDocument.Open(doc.SetObjectFormat(new(new("", label), [new("Suppress", "true")])));
        var visible = Set(doc, "", 3, new("SuppressBlankSection", "true"), new("NewPageBefore", "true"));
        Assert.True(ReportDocument.Open(visible).Layout.Sections[3].CollapsedBlankFooter);
        Assert.Equal("ReportStart|", await Pages(visible, Rows()));
        var suppressed = Set(ReportDocument.Open(visible), "", 3, new PropertyEdit("SectionSuppress", "true"));
        Assert.Equal("ReportStart", await Pages(suppressed, Rows()));
    }

    [Fact]
    public async Task BlankDatabaseFieldFooterRetainsItsPageAndFilledValueUsesTheLastRecord()
    {
        var doc = Label(Open("BasicSyntax"), "", 0, "ReportStart");
        doc = ReportDocument.Open(doc.InsertControl(new("", 3, "Field", "PrintedAccount", new(0, 0, 2200, 230))
            { Binding = "customer.account_code" }));
        var report = Set(doc, "", 3, new("SuppressBlankSection", "true"), new("NewPageBefore", "true"));
        foreach (string? value in new[] { "", null, "FooterAccount" })
        {
            var data = JsonSerializer.SerializeToElement(new { rows = new[] {
                new Dictionary<string, string?> { ["customer.name"] = "AlphaAnchor", ["customer.account_code"] = value, ["customer.tier"] = "A" } } });
            Assert.Equal(value == "FooterAccount" ? "ReportStart/AlphaAnchor/FooterAccount|FooterAccount" : "ReportStart/AlphaAnchor|",
                await Pages(report, data));
        }
        Assert.Equal("ReportStart|", await Pages(report, Rows()));
    }

    [Theory]
    [InlineData("Crystal", "")]
    [InlineData("Basic", "Formula = ")]
    public async Task FooterConditionUsesLastSelectedRecordAndRespectsSuppression(string syntax, string assignment)
    {
        var doc = Label(Label(Open("BasicSyntax"), "", 0, "ReportStart"), "", 3, "FooterAnchor");
        var rule = new PropertyEdit("NewPageBefore", Formula: assignment + "{customer.name} = \"ZuluAnchor\"", Syntax: syntax);
        var report = Set(doc, "", 3, rule);
        Assert.Equal("ReportStart/AlphaAnchor/ZuluAnchor|FooterAnchor", await Pages(report, Rows("AlphaAnchor", "ZuluAnchor")));
        Assert.Equal("ReportStart/ZuluAnchor/AlphaAnchor/FooterAnchor", await Pages(report, Rows("ZuluAnchor", "AlphaAnchor")));
        Assert.Equal("ReportStart/FooterAnchor", await Pages(report, Rows()));
        var hidden = Set(doc, "", 3, rule, new("SectionSuppress", Formula: assignment + "True", Syntax: syntax));
        Assert.Equal("ReportStart/AlphaAnchor/ZuluAnchor", await Pages(hidden, Rows("AlphaAnchor", "ZuluAnchor")));
    }

    [Fact]
    public async Task FinalDetailAfterAndFooterBeforeShareAnAlreadyOpenPage()
    {
        var doc = Label(Label(Open("BasicSyntax"), "", 0, "ReportStart"), "", 3, "FooterAnchor");
        doc = ReportDocument.Open(Set(doc, "", 3, new PropertyEdit("NewPageBefore", "true")));
        var fixedAfter = Set(doc, "", 2, new PropertyEdit("NewPageAfter", "true"));
        Assert.Equal("ReportStart/AlphaAnchor|ZuluAnchor|FooterAnchor", await Pages(fixedAfter, Rows("AlphaAnchor", "ZuluAnchor")));
        Assert.Equal("ReportStart|FooterAnchor", await Pages(fixedAfter, Rows()));
        var lastAfter = Set(doc, "", 2, new PropertyEdit("NewPageAfter", Formula: "OnLastRecord", Syntax: "Crystal"));
        Assert.Equal("ReportStart/AlphaAnchor/ZuluAnchor|FooterAnchor", await Pages(lastAfter, Rows("AlphaAnchor", "ZuluAnchor")));
    }

    [Theory]
    [InlineData(null, false, "ReportStart/AlphaAnchor/GroupEnd|ZuluAnchor/GroupEnd|FooterAnchor")]
    [InlineData(null, true, "ReportStart/AlphaAnchor|ZuluAnchor|FooterAnchor")]
    [InlineData("OnLastRecord", false, "ReportStart/AlphaAnchor/GroupEnd/ZuluAnchor/GroupEnd|FooterAnchor")]
    [InlineData("Not OnLastRecord", false, "ReportStart/AlphaAnchor/GroupEnd|ZuluAnchor/GroupEnd|FooterAnchor")]
    public async Task ReportFooterSharesOnlyAnEmittedFinalGroupBreak(string? condition, bool hidden, string expected)
    {
        var doc = Label(Label(Open("BasicSyntax"), "", 0, "ReportStart"), "", 3, "FooterAnchor");
        doc = ReportDocument.Open(doc.InsertGroup(new("", "customer.tier", "Ascending")));
        doc = Label(doc, "", 4, "GroupEnd");
        var after = condition == null ? new PropertyEdit("NewPageAfter", "true") : new("NewPageAfter", Formula: condition, Syntax: "Crystal");
        doc = ReportDocument.Open(Set(doc, "", 4, after, new("SectionSuppress", hidden ? "true" : "false")));
        var report = Set(doc, "", 5, new PropertyEdit("NewPageBefore", "true"));
        using var data = JsonDocument.Parse("""{"rows":[{"customer.name":"AlphaAnchor","customer.tier":"A"},{"customer.name":"ZuluAnchor","customer.tier":"B"}]}""");
        Assert.Equal(expected, await Pages(report, data.RootElement));
    }

    [Theory]
    [InlineData("True", "|Alder Workshop/ChildStart|ChildEnd|Birch Workshop/ChildStart|ChildEnd")]
    [InlineData("{invoice.amount_gross} > 30", "Alder Workshop/ChildStart/ChildEnd|Birch Workshop/ChildStart|ChildEnd")]
    [InlineData("False", "Alder Workshop/ChildStart/ChildEnd/Birch Workshop/ChildStart/ChildEnd")]
    public async Task LinkedChildBreakKeepsParentFieldsBesideItsFirstPage(string formula, string expected)
    {
        var doc = Label(Label(Open("SharedInvoices"), "/1", 0, "ChildStart"), "/1", 3, "ChildEnd");
        var report = Set(doc, "/1", 3, new PropertyEdit("NewPageBefore", Formula: formula, Syntax: "Crystal"));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        Assert.Equal(expected, await Pages(report, data.RootElement));
    }

    [Theory]
    [InlineData(false, false, "Alder Workshop/ChildStart|ChildEnd/Birch Workshop/ChildStart|ChildEnd")]
    [InlineData(true, false, "Alder Workshop/ChildStart|ChildEnd/Birch Workshop/ChildStart|ChildEnd")]
    [InlineData(false, true, "|Alder Workshop/ChildStart|ChildEnd|Birch Workshop/ChildStart|ChildEnd")]
    [InlineData(true, true, "|Alder Workshop/ChildStart|ChildEnd|Birch Workshop/ChildStart|ChildEnd")]
    public async Task LinkedChildUsesItsOwnKeepTogetherFlag(bool sectionKeep, bool objectKeep, string expected)
    {
        var doc = Label(Label(Open("SharedInvoices"), "/1", 0, "ChildStart"), "/1", 3, "ChildEnd");
        doc = ReportDocument.Open(Set(doc, "/1", 3, new PropertyEdit("NewPageBefore", "true")));
        doc = ReportDocument.Open(Set(doc, "", 2, new PropertyEdit("KeepSectionTogether", sectionKeep ? "true" : "false")));
        int index = doc.Layout.Sections[2].Objects.Single(o => o.Kind == "Subreport").FormatIndex!.Value;
        var report = doc.SetObjectFormat(new(new("", index), [new("KeepTogether", objectKeep ? "true" : "false")]));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        Assert.Equal(expected, await Pages(report, data.RootElement));
    }

    [Fact]
    public async Task ConsecutiveChildFooterSectionsKeepTheirOwnBoundary()
    {
        var doc = Label(Label(Label(Open("SharedInvoices"), "/1", 0, "ChildStart"), "/1", 3, "ChildEnd"), "/1", 4, "FooterSecond");
        doc = ReportDocument.Open(Set(doc, "/1", 3, new("NewPageBefore", "true"), new("NewPageAfter", "true")));
        var report = Set(doc, "/1", 4, new PropertyEdit("NewPageBefore", "true"));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        Assert.Equal("|Alder Workshop/ChildStart|ChildEnd|FooterSecond|Birch Workshop/ChildStart|ChildEnd|FooterSecond",
            await Pages(report, data.RootElement));
    }
}
