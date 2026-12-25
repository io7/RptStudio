using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

/// <summary>
/// The file stores what each formula is for. A formula field can have any name, also one that a selection or a condition of
/// a format has, and a condition is no field.
/// </summary>
public sealed class FormulaPurposeTests
{
    private static readonly JsonElement Rows = JsonSerializer.SerializeToElement(new { rows = new[]
        { new Dictionary<string, object> { ["sales.city"] = "Oslo", ["sales.amount"] = 10 }, new() { ["sales.city"] = "Bergen", ["sales.amount"] = 20 } } });

    private static ReportDocument Open(byte[] report) => ReportDocument.Open(report);

    private static ReportDocument Table()
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        return Place(doc, "Amount", "sales.amount", null, 100);
    }

    private static ReportDocument Place(ReportDocument doc, string name, string binding, string? kind, int left) => Open(doc.InsertControl(
        new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details"), "Field", name, new(left, 0, 2500, 240)) { Binding = binding, BindingKind = kind }));

    private static ReportDocument Script(ReportDocument doc, string name, string text, string type = "Auto", string kind = "Formula field")
    {
        var stored = doc.Layout.Scripts.SingleOrDefault(s => s.Kind == kind && (kind != "Formula field" || s.Name == name));
        return Open(doc.SetScript(new("", stored?.Name ?? name, "Crystal", type, text) { Kind = kind, Ordinal = stored?.Ordinal }));
    }

    private static ReportDocument Underline(ReportDocument doc, string formula) => Open(doc.SetObjectFormat(new(
        new("", doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Amount").FormatIndex!.Value) { FormatDialog = true },
        [new("Underline", null, formula)])));

    private static async Task<string> Print(ReportDocument doc)
    {
        var printed = await PrintedReport.RenderAsync(doc.SaveCopy(new Dictionary<string, string>()), Rows);
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        return string.Join(" ", pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text));
    }

    [Theory]
    [InlineData("Plain")]
    [InlineData("Record Selection")]
    [InlineData("Group Selection")]
    [InlineData("Total_Visibility")]
    [InlineData("Group # of items")]
    [InlineData("Font_Size")]
    [InlineData("Hyperlink_Text")]
    [InlineData("Running Total Condition Formula")]
    public async Task AFormulaFieldPrintsWhateverItsName(string name)
    {
        var doc = Script(Table(), name, "\"abc\"");
        Assert.Empty(doc.Layout.Selections!.Record + doc.Layout.Selections.Group);
        Assert.Contains(doc.Layout.ReportFields, f => f.Source == "@" + name);
        // Another formula and a condition read it as any other field.
        doc = Underline(Script(doc, "Reads", "{@" + name + "} & \"def\""), "{@" + name + "} = \"abc\"");
        doc = Place(Place(doc, "F", "@" + name, "Formula", 3000), "R", "@Reads", "Formula", 6000);
        string text = await Print(doc);
        Assert.Equal(2, text.Split("abcdef").Length - 1);
        Assert.Equal(4, text.Split("abc").Length - 1);
    }

    // The parser gives a placed field the format of its type.
    [Fact]
    public async Task AFieldWithTheNameOfAConditionPrintsAsAnyOtherOfItsType()
    {
        var doc = Script(Script(Table(), "Plain", "{sales.amount} * 100"), "Font_Size", "{sales.amount} * 100");
        doc = Place(Place(doc, "P", "@Plain", "Formula", 3000), "F", "@Font_Size", "Formula", 6000);
        string text = await Print(doc);
        Assert.Contains("1,000.00 1,000.00", text);
        Assert.Contains("2,000.00 2,000.00", text);
        LayoutObject Placed(string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        Assert.Equal(Placed("P").NumberDisplay, Placed("F").NumberDisplay);
        Assert.Equal(Placed("P").Alignment, Placed("F").Alignment);
    }

    // The report engine has no functions of the report. The parser writes the call out, also when a condition has the field's name.
    [Theory]
    [InlineData("Plain")]
    [InlineData("Font_Underline")]
    [InlineData("Font_Size")]
    [InlineData("Total_Visibility")]
    public async Task ACustomFunctionOfATotalPrints(string name)
    {
        var doc = Open(Table().SetScript(new("", "Twice", "Crystal", "Auto", "Function (NumberVar n) n * 2") { Kind = "Custom function" }));
        doc = Script(doc, name, "Twice(Sum({sales.amount}))");
        doc = Place(Underline(doc, "Twice({sales.amount}) > 15"), "T", "@" + name, "Formula", 3000);
        Assert.Contains("60.00", await Print(doc));
    }

    // A condition with the name of the field changes nothing for a formula that reads the field: its type gives the value for a null.
    [Theory]
    [InlineData("Plain")]
    [InlineData("Font_Underline")]
    public async Task AFieldKeepsItsTypeBesideAConditionOfTheSameName(string name)
    {
        var doc = Script(Underline(Script(Table(), name, "Length({sales.city})"), "{sales.amount} > 15"), "Next", "{@" + name + "} + 1");
        var stored = doc.Layout.Scripts.Single(s => s.Name == "Next" && s.Kind == "Formula field");
        doc = Open(doc.SetScript(new("", "Next", "Crystal", "Number", stored.Text) { Ordinal = stored.Ordinal, DefaultValuesForNulls = true }));
        Assert.Equal(1, doc.Layout.Formulas[name].ResultKind);
        var row = Place(doc, "N", "@Next", "Formula", 3000).PreviewRow("", """{"row":{"sales.city":null,"sales.amount":10}}""");
        Assert.Contains("1.00", row.Sections.SelectMany(s => s.Objects).Select(o => o.Text));
    }

    // The parser writes no body with an assignment out. RptStudio's engine calculates the function from the stored text.
    [Theory]
    [InlineData("Plain")]
    [InlineData("Font_Underline")]
    public async Task ACustomFunctionWithAVariablePrintsBesideAConditionOfTheSameName(string name)
    {
        var doc = Open(Table().SetScript(new("", "Twice", "Crystal", "Auto", "Function (NumberVar n) Local NumberVar r := n * 2; r") { Kind = "Custom function" }));
        doc = Place(Underline(Script(doc, name, "Twice({sales.amount})"), "{sales.amount} > 15"), "T", "@" + name, "Formula", 3000);
        string text = await Print(doc);
        Assert.Contains("10.00 20.00", text);
        Assert.Contains("20.00 40.00", text);
    }

    [Fact]
    public async Task AFormulaFieldNamedRecordSelectionFiltersNothing()
    {
        var doc = Script(Table(), "Record Selection", "{sales.amount} > 15", "Boolean");
        string text = await Print(doc);
        Assert.Contains("10.00", text);
        Assert.Contains("20.00", text);

        // The selection itself works beside it.
        text = await Print(Script(doc, "", "{sales.amount} < 15", "Boolean", "Record selection"));
        Assert.Contains("10.00", text);
        Assert.DoesNotContain("20.00", text);
    }

    [Fact]
    public async Task TheConditionOfAFormatIsNoField()
    {
        var plain = Table();
        var doc = Underline(plain, "{sales.amount} > 15");
        Assert.Equal(plain.Layout.ReportFields.Select(f => f.Source), doc.Layout.ReportFields.Select(f => f.Source));
        Assert.Throws<ArgumentException>(() => Place(doc, "C", "@Font_Underline", "Formula", 6000));

        Assert.Contains("Unknown field {@Font_Underline}", Assert.Throws<ArgumentException>(() => Script(doc, "Reads", "{@Font_Underline}", "Boolean")).Message);

        // A field with the same name is one, and stays when the condition goes.
        doc = Underline(Place(Script(plain, "Font_Underline", "\"abc\""), "C", "@Font_Underline", "Formula", 6000), "{sales.amount} > 15");
        Assert.Equal(2, (await Print(doc)).Split("abc").Length - 1);
        Assert.Equal(2, (await Print(Underline(doc, ""))).Split("abc").Length - 1);
    }

    // The conditions and the formulas that Crystal keeps for itself in a report that Crystal saved.
    [Fact]
    public void AStoredReportOffersItsFormulaFieldsOnly()
    {
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.rpt"))
        {
            ReportDocument doc;
            try { doc = Open(File.ReadAllBytes(file)); }
            catch (InvalidDataException) { continue; }
            var fields = doc.Layout.Scripts.Where(s => s.Kind == "Formula field").Select(s => "@" + s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.All(doc.Layout.ReportFields.Where(f => f.Kind == "Formula"), f => Assert.Contains(f.Source, fields));
        }
    }
}
