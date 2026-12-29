using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

public sealed class GlobalBalanceTests
{
    [Theory]
    [InlineData("1", "n", "Number", "1.00 K0\n3.00 K2")]
    [InlineData("{Crew.Units}", "n", "Number", "1.00 K0\n7.00 K2")]
    [InlineData("{Crew.Units}", "ToText(n, 0)", "String", "1 K0\n7 K2")]
    public async Task HiddenDetailsStillCount(string piece, string result, string type, string expected)
    {
        var doc = Formula(New, type, $"Global NumberVar n; n := n + {piece}; {result}");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: "{Crew.Units} = 2", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData("1", "1.00 1.00 K0\n2.00 2.00 K1\n3.00 3.00 K2")]
    [InlineData("{Crew.Units}", "1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2")]
    public async Task ASecondPlacementShowsTheSameBalance(string piece, string expected)
    {
        var doc = Formula(New, "Number", $"Global NumberVar n; n := n + {piece}; n");
        doc = Place(doc, "Details", "Other", "@Answer", "Formula", 2000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("Trim(x)")]
    public async Task AListEndingInALineBreakTakesOnlyTwoLines(string output)
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith("Group " + band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "String", "Global StringVar x := \"\";"))),
            Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Formula(doc, "String", "Global StringVar x; x := x + {Crew.Name} + Chr(10);");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])));
        doc = Place(Open(doc.SetScript(new("", "ListOfNames", "Crystal", "String", "Global StringVar x; " + output))),
            Band("footer"), "NamesField", "@ListOfNames", "Formula", 6000);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "NamesField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")])));
        var list = doc.Layout.Scripts.Single(s => s.Name == "ListOfNames");
        var compare = Open(doc.SetScript(new("", list.Name, "Crystal", "String",
            "If {Crew.Low} = -1 Then 'Ada' & Chr(10) & 'Dag' Else 'Bea' & Chr(10) & 'Eva'") { Ordinal = list.Ordinal }));
        Assert.Equal(await Height(compare), await Height(doc), 1);

        static async Task<double> Height(ReportDocument doc)
        {
            var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPage(1).GetWords().ToArray();
            double Y(string text) => words.First(w => w.Text == text).BoundingBox.Bottom;
            return Y("Ada") - Y("Bea");
        }
    }

    [Fact]
    public async Task AReaderInDetailsSharesTheCurrentValue()
    {
        var doc = Place(Open(New.SetScript(new("", "WriteValue", "Crystal", "Number", "Global NumberVar n; n := n + {Crew.Units}; n"))),
            "Details", "WriteField", "@WriteValue", "Formula", 2000);
        doc = Formula(doc, "Number", "Global NumberVar n; n");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2", text);
    }

    [Fact]
    public async Task ASuppressedGroupHeaderStillResetsTheSum()
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith("Group " + band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number", "Global NumberVar x := 0;"))),
            Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, Band("header"))), [new("SectionSuppress", "true")])));
        doc = Formula(doc, "Number", "Global NumberVar x; x := x + {Crew.Units};");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar x; x"))),
            Band("footer"), "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc);
        Assert.Equal("1.00 K0\n9.00 K3\n9.00\n2.00 K1\n18.00 K4\n18.00\n4.00 K2\n36.00 K5\n36.00", text);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task AVisibleAccumulatorKeepsTheReportFooterTotal()
    {
        var doc = Formula(New, "Number", "Global NumberVar x; x := x + {Crew.Units};");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar x; x"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.EndsWith("7.00", text);
    }
}
