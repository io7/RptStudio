using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;

namespace RptStudio.Tests;

public class DuplicateFieldFormatTests
{
    private static byte[] Template => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private static FormatTarget Target(ReportDocument doc) => new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetName").FormatIndex!.Value);

    private static JsonElement Rows(params (string Name, string Tier)[] rows) => JsonSerializer.SerializeToElement(new
    {
        rows = rows.Select((row, index) => new Dictionary<string, object> {
            ["customer.name"] = row.Name, ["customer.tier"] = row.Tier, ["customer.account_code"] = $"C{index + 1}",
            ["customer.credit_limit"] = index + 2, ["customer.customer_id"] = index + 1
        })
    });

    private static async Task<PdfDocument> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PdfDocument.Open(printed.Pdf);
    }

    private static string[] VisibleNames(Page page)
    {
        var words = page.GetWords().ToArray();
        return words.Where(w => w.Text.StartsWith('C') && int.TryParse(w.Text.AsSpan(1), out _))
            .OrderByDescending(w => w.BoundingBox.Bottom)
            .Select(code => words.FirstOrDefault(w => w.Text is "Alder" or "ALDER" or "alder" or "Aldér" or "Birch" or "Cedar" &&
                Math.Abs(w.BoundingBox.Bottom - code.BoundingBox.Bottom) < 1)?.Text ?? "").ToArray();
    }

    [Theory]
    [InlineData("Crystal", "{customer.tier} = \"A\"")]
    [InlineData("Basic", "Formula = {customer.tier} = \"A\"")]
    public async Task AConditionalDuplicateUsesTheOriginalValueAndTheCurrentRecordsSetting(string syntax, string source)
    {
        var doc = ReportDocument.Open(Template);
        var target = Target(doc);
        var changed = doc.SetObjectFormat(new(target, [new("SuppressDuplicate", Value:"true", Formula:source, Syntax:syntax)]));
        var reopened = ReportDocument.Open(changed);
        var property = reopened.InspectFormat(target).Properties.Single(p => p.Key == "SuppressDuplicate");
        Assert.Equal((source, syntax, "true", "Boolean"), (property.Formula, property.Syntax, property.Value, property.ResultType));
        var rows = Rows(("Alder","A"),("Alder","A"),("Alder","B"),("Alder","A"),("Birch","A"),("Birch","B"),("Birch","A"),("Cedar","A"));
        using var conditional = await Print(changed, rows);
        Assert.Equal(["Alder","","Alder","","Birch","Birch","","Cedar"], VisibleNames(conditional.GetPage(1)));
        var cleared = reopened.SetObjectFormat(new(target, [new("SuppressDuplicate", Formula:"")]));
        using var fixedSetting = await Print(cleared, rows);
        Assert.Equal(["Alder","","","","Birch","","","Cedar"], VisibleNames(fixedSetting.GetPage(1)));
    }

    [Fact]
    public async Task AConditionWithoutAResultHidesNoDuplicate()
    {
        var doc = ReportDocument.Open(Template);
        var report = doc.SetObjectFormat(new(Target(doc), [new("SuppressDuplicate", Value: "true", Formula: "{customer.credit_limit} > 0", Syntax: "Crystal")]));
        var rows = JsonSerializer.SerializeToElement(new
        {
            rows = new int?[] { 1, null, 2 }.Select((limit, index) => new Dictionary<string, object?>
            {
                ["customer.name"] = "Alder", ["customer.tier"] = "A", ["customer.account_code"] = $"C{index + 1}", ["customer.credit_limit"] = limit, ["customer.customer_id"] = index + 1
            })
        });
        using var printed = await Print(report, rows);
        Assert.Equal(["Alder", "Alder", ""], VisibleNames(printed.GetPage(1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("True")]
    public async Task DuplicateFieldsStartAgainOnEachPageAndInEachGroup(string? formula)
    {
        var doc = ReportDocument.Open(Template);
        var field = doc.SetObjectFormat(new(Target(doc), [new("SuppressDuplicate", Value:"true", Formula:formula)]));
        using var pages = await Print(field, Rows(Enumerable.Repeat(("Alder","A"), 165).ToArray()));
        Assert.True(pages.NumberOfPages > 1);
        foreach (var page in pages.GetPages())
        {
            var shown = VisibleNames(page);
            if (shown.Length == 0) continue;
            Assert.Equal("Alder", shown[0]);
            Assert.All(shown.Skip(1), Assert.Empty);
        }
        var grouped = ReportDocument.Open(field).InsertGroup(new("", "customer.tier", "Ascending"));
        using var groups = await Print(grouped, Rows(("Alder","A"),("Alder","A"),("Alder","B"),("Alder","B")));
        Assert.Equal(["Alder","","Alder",""], VisibleNames(groups.GetPage(1)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("True")]
    public async Task DuplicateStringsIgnoreCaseAndTrailingWhitespace(string? formula)
    {
        var doc = ReportDocument.Open(Template);
        var file = doc.SetObjectFormat(new(Target(doc), [new("SuppressDuplicate", Value:"true", Formula:formula)]));
        var names = new[] {"Alder"," Alder","Alder","Alder ","Alder\t","Alder","Aldér","Alder","ALDER","Birch"};
        using var result = await Print(file, Rows(names.Select(name => (name, "A")).ToArray()));
        Assert.Equal(["Alder","Alder","Alder","","","","Aldér","Alder","","Birch"], VisibleNames(result.GetPage(1)));
    }

    [Theory]
    [InlineData("true", "")]
    [InlineData("false", "Alder")]
    public async Task DefaultAttributeUsesTheStoredDuplicateCheckbox(string setting, string repeated)
    {
        var doc = ReportDocument.Open(Template);
        var file = doc.SetObjectFormat(new(Target(doc), [new("SuppressDuplicate", Value:setting,
            Formula:"If {customer.tier} = \"B\" Then DefaultAttribute Else False")]));
        using var result = await Print(file, Rows(("Alder","A"),("Alder","B"),("Alder","A")));
        Assert.Equal(["Alder",repeated,"Alder"], VisibleNames(result.GetPage(1)));
    }

    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; \"Name\" & {customer.name}")]
    [InlineData("Basic", "WhilePrintingRecords\nFormula = \"Name\" & {customer.name}")]
    [InlineData("Crystal", "WhilePrintingRecords; \"Name\" & {customer.name} & ToText(Round(RecordNumber/10),0)")]
    public async Task CalculatedFieldsUseTheirRawPrintValueForDuplicateComparison(string syntax, string formula)
    {
        var doc = ReportDocument.Open(Template);
        var script = doc.Layout.Scripts.Single(s => s.Name == "BasicHello");
        doc = ReportDocument.Open(doc.SetScript(new("", script.Name, syntax, "String", formula) { Ordinal = script.Ordinal }));
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Binding == "@BasicHello");
        var file = doc.SetObjectFormat(new(new("", field.FormatIndex!.Value), [new("SuppressDuplicate", Formula:"True")]));
        using var result = await Print(file, Rows(("Alder","A"),("alder","B"),("Birch","A"),("Birch","B")));
        Assert.Equal(["NameAlder","NameBirch"], Regex.Matches(result.GetPage(1).Text, "Name(?:Alder|alder|Birch)").Select(m => m.Value));
    }

    [Fact]
    public async Task DuplicateComparisonUsesUnformattedNumbersBeforeApplyingDisplayStrings()
    {
        var doc = ReportDocument.Open(Template);
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "DetCreditLimit");
        var file = doc.SetObjectFormat(new(new("",field.FormatIndex!.Value), [
            new("SuppressDuplicate", Formula:"True"),
            new("DisplayString", Formula:"WhilePrintingRecords; \"Amount\" & ToText(RecordNumber,0)")]));
        var rows = new[] {37.001m,37.002m,37.002m}.Select(value => new Dictionary<string,decimal> { ["customer.credit_limit"] = value });
        using var result = await Print(file, JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal(["Amount1","Amount2"], Regex.Matches(result.GetPage(1).Text, @"Amount\d+").Select(m => m.Value));
    }

    [Fact]
    public async Task APrintedRecordConditionRestartsForRepeatedLinkedSubreports()
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.rpt")));
        var child = doc.Layout.Subreports.Single();
        var target = child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SubAmount");
        var file = doc.SetObjectFormat(new(new(child.Id, target.FormatIndex!.Value), [
            new("SuppressDuplicate", Formula:"WhilePrintingRecords; RecordNumber = 2"),
            new("DisplayString", Formula:"WhilePrintingRecords; \"Amount\" & ToText(RecordNumber,0)")]));
        var input = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!;
        var parents = input["rows"]!.AsArray();
        parents.Insert(1, parents[0]!.DeepClone());
        foreach (var row in input["subreports"]!["/1"]!.AsArray()) row!["invoice.amount_gross"] = 37;
        using var result = await Print(file, JsonSerializer.SerializeToElement(input));
        var shown = result.GetPages().SelectMany(p => p.GetWords()).Where(w => w.Text.StartsWith("Amount", StringComparison.Ordinal));
        Assert.Equal(["Amount1","Amount1","Amount1"], shown.Select(w => w.Text));
    }
}
