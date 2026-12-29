using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// The converter edits the text of a formula before it reads it, and did so inside quotes too.
public sealed class QuotedTextPrintTests
{
    private static readonly Lazy<ReportDocument> Plain = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("sales", [new("city", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        return Parameter(doc, new() { Name = "Who", Type = "String" });
    });

    private static readonly Dictionary<string, object>[] Sales =
        [new() { ["sales.city"] = "Oslo", ["sales.amount"] = 10 }, new() { ["sales.city"] = "No. 5. x", ["sales.amount"] = 40 }];

    private static async Task<string> Print(ReportDocument doc, int rows = 1)
    {
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Sales.Take(rows), parameters = new { Who = "Ada" } }));
        Assert.Empty(warnings);
        return text;
    }

    private static ReportDocument Shown(ReportDocument doc, string text, string syntax = "Crystal", string section = "Details")
    {
        doc = Open(doc.SetScript(new("", "Shown", syntax, "String", text)));
        return Open(doc.InsertControl(new("", Section(doc, section), "Field", "Shown", new(0, 0, 10000, 240)) { Binding = "@Shown", BindingKind = "Formula" }));
    }

    [Theory]
    // The period after a number.
    [InlineData("2025. Final")]
    [InlineData("1. x")]
    [InlineData("12.")]
    [InlineData("5.% of 1.2.")]
    [InlineData("it's 5. now")]
    // The decimals that ToText of a number gets.
    [InlineData("a ToText( b")]
    [InlineData("see ToText(12) here")]
    [InlineData("CStr ({sales.amount}) too")]
    // Words that the converter takes for something else.
    [InlineData("CurrentFieldValue is one")]
    [InlineData("the end if done")]
    [InlineData("end select it")]
    [InlineData("formula = 3")]
    [InlineData("if a then b else c")]
    [InlineData("NumberVar x := 5")]
    [InlineData("http://example.com/1.")]
    [InlineData("a.b {sales.city} {?Who} {@Shown} @c #d ?e")]
    [InlineData("ÆØÅ 5. é")]
    public async Task AFormulaPrintsItsTextAsWritten(string text)
    {
        string quoted = "\"" + text + "\"";
        Assert.Equal(text, await Print(Shown(Plain.Value, quoted)));
        Assert.Equal("Oslo " + text, await Print(Shown(Plain.Value, "{sales.city} & \" \" & " + quoted)));
        Assert.Equal(text + " Ada", await Print(Shown(Plain.Value, "If {sales.amount} > 5 Then " + quoted + " & \" \" & {?Who} Else \"\"")));
        Assert.Equal(text, await Print(Shown(Plain.Value, "StringVar t := " + quoted + "; t")));
        Assert.Equal(text, await Print(Shown(Plain.Value, "formula = " + quoted, "Basic")));
        Assert.Equal(text, await Print(Shown(Plain.Value, "If {sales.amount} > 5 Then\n formula = " + quoted + "\nElse\n formula = \"\"\nEnd If", "Basic")));
    }

    [Fact]
    public async Task ADoubledQuoteAndTheOtherQuoteStay()
    {
        Assert.Equal("say \"5.\" now", await Print(Shown(Plain.Value, "\"say \"\"5.\"\" now\"")));
        Assert.Equal("say \"5.\" now, it's 6.", await Print(Shown(Plain.Value, "'say \"5.\" now, it''s 6.'")));
        Assert.Equal("7. a", await Print(Shown(Plain.Value, "\"\" & '7. a' // it's a comment with \"8. b\"")));
        Assert.Equal("7. a", await Print(Shown(Plain.Value, "' it's a comment with \"8. b\"\nformula = \"7. a\"", "Basic")));
    }

    // Outside the quotes the converter still does what it did.
    [Fact]
    public async Task TheFormulaAroundTheTextIsReadAsBefore()
    {
        string expected = $"5. {15:F2} 17 {1234:N2}".Replace('\u00a0', ' ').Replace('\u202f', ' ');
        Assert.Equal(expected, await Print(Shown(Plain.Value, "\"5. \" & ToText({sales.amount} + 5.) & \" \" & ToText(17., 0) & \" \" & CStr(1234)")));
        Assert.Equal("a yes", await Print(Shown(Plain.Value, "If \"5. A\" = \"5. a\" And \"x  \" = \"x\" Then \"a yes\" Else \"no\"")));
    }

    [Theory]
    [InlineData("{sales.city} = \"No. 5. x\"")]
    [InlineData("{sales.city} In [\"no. 5. x\", \"2. b\"]")]
    [InlineData("{sales.city} Like \"*5. *\"")]
    [InlineData("Not ({sales.city} StartsWith \"Os\") And \"CurrentFieldValue\" <> \"\"")]
    public async Task ASelectionComparesWithTheTextAsWritten(string selection) =>
        Assert.Equal("40.00", await Print(Select(Place(Plain.Value, "Details", "Amount", "sales.amount", null, 1000), selection), rows: 2));

    [Fact]
    public async Task AConditionOfASectionOrAnObjectReadsTheTextAsWritten()
    {
        var doc = Shown(Plain.Value, "\"seen 1. \" & {sales.city}");
        Assert.Equal("seen 1. Oslo", await Print(doc));
        var definition = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(doc.SaveDesign(new()))).Report!;
        const string condition = "{sales.city} = \"No. 5. x\"";
        Assert.Contains("\"No. 5. x\"", PrintSectionPageBreaks.Condition(new(), condition, "NewPageBefore", definition));
        var placed = definition.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Shown");
        placed.SuppressFormula = condition;
        Assert.Contains("\"No. 5. x\"", PrintConditionalFormats.ObjectSuppressExpression(placed, definition));
        Assert.Equal(condition, placed.SuppressFormula);
    }

    [Fact]
    public async Task ASubreportPrintsItsTextAsWritten()
    {
        var doc = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 0, 11000, 600)) { ReportName = "Lines.rpt", Report = Shown(Plain.Value, "{sales.city} & \" 1. x ToText(2)\"").SaveDesign(new()) }));
        var (text, _) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } },
            subreports = new { Lines = Sales.Take(1) }, subreportParameters = new { Lines = new { Who = "Ada" } } }));
        Assert.Equal("Oslo 1. x ToText(2)", text);
    }

    [Theory]
    [InlineData("\"5. a\" & {t.c}", false)]
    [InlineData("'5. a' & \"\"", false)]
    [InlineData("\"say \"\"5.\"\" \"\"\"", false)]
    [InlineData("formula = \"5. a\" ' it's", true)]
    [InlineData("\"{t.c}\"", false)]
    public void TheMarksComeOutAgain(string formula, bool basic)
    {
        string marked = QuotedText.Protect(formula, basic);
        Assert.NotEqual(formula, marked);
        Assert.Equal(marked, QuotedText.Protect(marked, basic));
        Assert.Equal(formula, QuotedText.Restore(marked));
    }

    // A letter outside the basic plane takes two characters. XML takes neither of them alone.
    [Fact]
    public void AMarkSplitsNoLetter() => Assert.Contains("\U0001D7CF\uFDD0.", QuotedText.Protect("\"5\U0001D7CF.\"", false));

    // Without a quoted text, or where the quotes do not end, the converter gets the formula as it is.
    [Theory]
    [InlineData("{t.a} + 5.", false)]
    [InlineData("\"\" & {t.a}", false)]
    [InlineData("\"5. a", false)]
    [InlineData("' it is \"5.\"\nformula = 'x", false)]
    [InlineData("formula = 5 ' it's 5.", true)]
    public void AFormulaWithoutSuchATextStays(string formula, bool basic) => Assert.Equal(formula, QuotedText.Protect(formula, basic));
}
