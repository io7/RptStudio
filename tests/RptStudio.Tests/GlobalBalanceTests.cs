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
    [InlineData("x", " + Chr(9) + {Crew.Key}")]
    [InlineData("Trim(x)", " + Chr(9) + {Crew.Key}")]
    [InlineData("x", "", true)]
    public async Task AListEndingInALineBreakTakesOnlyTwoLines(string output, string extra = "", bool basic = false)
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith("Group " + band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "String", "Global StringVar x := \"\";"))),
            Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = basic
            ? Formula(doc, "String", "WhilePrintingRecords\nGlobal x As String\nx = x + {Crew.Name} + Chr(10)\nformula = x", "Basic")
            : Formula(doc, "String", $"Global StringVar x; x := x + {{Crew.Name}}{extra} + Chr(10);");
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
            double Y(string text) => words.First(w => w.Text.StartsWith(text, StringComparison.Ordinal)).BoundingBox.Bottom;
            return Y("Ada") - Y("Bea");
        }
    }

    [Theory]
    [InlineData("Number", "{Crew.Units}; n", "1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2")]
    [InlineData("String", "1; ToText(n, 0)", "1 1.00 K0\n2 2.00 K1\n3 3.00 K2")]
    public async Task AReaderInDetailsSharesTheCurrentValue(string type, string expression, string expected)
    {
        var doc = Place(Open(New.SetScript(new("", "WriteValue", "Crystal", type, "Global NumberVar n; n := n + " + expression))),
            "Details", "WriteField", "@WriteValue", "Formula", 2000);
        doc = Formula(doc, "Number", "Global NumberVar n; n");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData("Details")]
    [InlineData("Page footer")]
    [InlineData("Group footer")]
    public async Task AnExplicitFormattedWriterKeepsItsBalanceBesideAReader(string band)
    {
        var doc = band == "Group footer" ? Open(New.InsertGroup(new("", "Crew.Low", "Ascending"))) : New;
        doc = Place(Open(doc.SetScript(new("", "WriteValue", "Crystal", "String",
            "WhilePrintingRecords; Global NumberVar n; n := n + {Crew.Units}; ToText(n, 0)"))),
            "Details", "WriteField", "@WriteValue", "Formula", 2000);
        string section = doc.Layout.Sections.Single(s => s.Name.StartsWith(band, StringComparison.Ordinal)).Name;
        doc = Formula(doc, "Number", "Global NumberVar n; n", section: section);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        var lines = text.Split('\n').Where(line => line.Contains('K')).ToArray();
        Assert.Collection(lines, first => Assert.StartsWith("1 ", first), second => Assert.StartsWith("3 ", second), third => Assert.StartsWith("7 ", third));
    }

    [Fact]
    public async Task AnUnresolvedFormattedGroupHeaderReportsItsEvaluationOrder()
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string header = doc.Layout.Sections.Single(s => s.Name.StartsWith("Group header", StringComparison.Ordinal)).Name;
        doc = Formula(doc, "String", "WhilePrintingRecords; NumberVar n; n := n + 1; \"Visit \" & ToText(n, 0)", section: header);
        var (_, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Contains("@Answer: print preview could not resolve the evaluation order for this running variable.", warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACalledReportResetStillRunsFromDetails(bool embedded)
    {
        const string declare = "WhilePrintingRecords; Global NumberVar n";
        var doc = Place(Open(New.SetScript(new("", "Reset", "Crystal", "Number", declare + " := 0;"))),
            "Report header", "ResetField", "@Reset", "Formula", 6000);
        if (embedded)
        {
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Message", new(2000, 0, 1700, 240)) { Text = "Label" }));
            var font = new ReportFont("Arial", 10, false, false, false, false);
            doc = Open(TextContentTests.Set(doc, "Message", new TextContentParagraph(
                [new("Reset ", font), new("", font) { FieldKind = "Formula", Field = "@Reset" }])));
        }
        else doc = Place(Open(doc.SetScript(new("", "Caller", "Crystal", "Number", "If {Crew.Units} = 2 Then {@Reset} Else 0"))),
            "Details", "CallField", "@Caller", "Formula", 2000);
        doc = Formula(doc, "Number", declare + "; n := n + {Crew.Units}; n");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", declare + "; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        // A referenced formula runs at its caller's placement even on rows
        // where the expression chooses the other branch.
        // The embedded text follows the current culture. Placed amounts use the saved format.
        string reset = embedded ? $"Reset {0:N2}" : "0.00";
        Assert.Equal($"0.00\n{reset} 1.00 K0\n{reset} 2.00 K1\n{reset} 4.00 K2\n4.00", text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Suppress", "If {Crew.Units} = 2 Then ({@Reset}; False) Else False", "4.00")]
    [InlineData("Suppress", "WhilePrintingRecords; If {Crew.Units} = 2 Then ({@Reset}; False) Else False", "4.00")]
    [InlineData("Suppress", "WhilePrintingRecords; Global NumberVar n; If {Crew.Units} = 2 Then (n := 0; False) Else False", "6.00")]
    [InlineData("FontColor", "WhilePrintingRecords; Global NumberVar n; If {Crew.Units} = 2 Then (n := 0; crBlack) Else crBlack", "6.00")]
    [InlineData("Text", "Global NumberVar n; If {Crew.Units} = 2 Then n := 0; n", "6.00")]
    public async Task AFooterIncludesWritesFromOtherObjectsInDetails(string property, string expression, string last)
    {
        const string declare = "WhilePrintingRecords; Global NumberVar n";
        var doc = Place(Open(New.SetScript(new("", "Reset", "Crystal", "Number", declare + " := 0;"))),
            "Report header", "ResetField", "@Reset", "Formula", 6000);
        if (property == "Text")
        {
            doc = Open(doc.SetScript(new("", "Adjust", "Crystal", "Number", "WhilePrintingRecords; " + expression)));
            doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Message", new(2000, 0, 1700, 240)) { Text = "Label" }));
            var font = new ReportFont("Arial", 10, false, false, false, false);
            doc = Open(TextContentTests.Set(doc, "Message", new TextContentParagraph(
                [new("Start ", font), new("", font) { FieldKind = "Formula", Field = "@Adjust" }])));
        }
        else
        {
            doc = Place(doc, "Details", "NameField", "Crew.Name", null, 2000);
            int index = TextContentTests.Named(doc, "NameField").FormatIndex!.Value;
            doc = Open(doc.SetObjectFormat(new(new("", index), [new(property, Formula: expression, Syntax: "Crystal")])));
        }
        doc = Formula(doc, "Number", declare + "; n := n + {Crew.Units}; n");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", declare + "; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.EndsWith($"{last} K2\n{last}", text);
    }

    [Fact]
    public async Task AHiddenDetailBandWithoutACellStillAddsToTheOpening()
    {
        var doc = Place(Open(New.SetScript(new("", "Start", "Crystal", "Number", "Global NumberVar n := 10;"))),
            "Report header", "StartField", "@Start", "Formula", 6000);
        doc = Formula(doc, "Number", "Global NumberVar n; n := n + {Crew.Units};");
        int details = Section(doc, "Details");
        doc = Open(doc.InsertControl(new("", details, "Text", "Caption", new(1000, 0, 1600, 240)) { Text = "Units" }));
        doc = Open(doc.SetObjectFormat(new(new("", Section: details), [new("SectionSuppress", "true")])));
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Equal("10.00\n17.00", text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("String", "Global NumberVar n; n := n + {Crew.Units}; ToText(n, 0)", "1 K0\n3 K1\n7 K2")]
    [InlineData("Number", "Global NumberVar n; n := n + {Crew.Units}; n * 2", "2.00 K0\n6.00 K1\n14.00 K2")]
    [InlineData("Number", "Global n As Number\nn = n + {Crew.Units}\nformula = n", "1.00 K0\n3.00 K1\n7.00 K2", "Basic")]
    [InlineData("Number", "Global NumberVar n; n := n + {Crew.Units}; n", "1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2", "Crystal", true)]
    public async Task AComputedBalanceReachesTheReportFooter(string type, string formula, string expected, string syntax = "Crystal", bool twice = false)
    {
        var doc = Formula(New, type, formula, syntax);
        if (twice) doc = Place(doc, "Details", "Other", "@Answer", "Formula", 2000);
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected + "\n7.00", text);
    }

    [Fact]
    public async Task AGroupFooterReadsTheCumulativeBalanceWithoutAReset()
    {
        var doc = Formula(Open(New.InsertGroup(new("", "Crew.Low", "Ascending"))), "Number", "Global NumberVar n; n := n + {Crew.Units}; n");
        string footer = doc.Layout.Sections.Single(s => s.Name.StartsWith("Group footer", StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar n; n"))),
            footer, "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc);
        Assert.Empty(warnings);
        Assert.Equal($"{-1}\n1.00 K0\n9.00 K3\n9.00\n0\n11.00 K1\n27.00 K4\n27.00\n1\n31.00 K2\n63.00 K5\n63.00", text);
    }

    [Theory]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; ToText(n, 0)", "String", "1 K0\n7 K2\n7.00")]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; n", "Number", "1.00 K0\n7.00 K2\n7.00")]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; n", "Number", "1.00 K0\n7.00 K2\n7.00", "WhilePrintingRecords; ")]
    [InlineData("Global NumberVar n; n := n + {Crew.Units}; ToText(n, 0)", "String", "1 K0\n7 K2\n7.00", "WhilePrintingRecords; ")]
    [InlineData("WhilePrintingRecords; Global NumberVar n; n := n + {Crew.Units}; n", "Number", "1.00 K0\n7.00 K2\n7.00")]
    [InlineData("WhilePrintingRecords; Global NumberVar n; n := n + {Crew.Units}; n", "Number", "1.00 K0\n7.00 K2\n7.00", "WhilePrintingRecords; ")]
    public async Task AFooterCountsConditionallyHiddenDetails(string expression, string type, string expected, string directive = "")
    {
        var doc = Formula(New, type, expression);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: "{Crew.Units} = 2", Syntax: "Crystal")])));
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", directive + "Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData(false, null, "0.00 K0\n6.00 K2\n6.00")]
    [InlineData(true, null, "0.00 K0\n6.00 K2\n6.00")]
    [InlineData(true, 100, "100.00\n100.00 K0\n106.00 K2\n106.00")]
    [InlineData(false, 0, "0.00\n0.00 K0\n6.00 K2\n6.00")]
    [InlineData(true, null, "0.00 K0\n6.00 K2", false)]
    public async Task AConditionalBalanceCountsHiddenContributions(bool timed, int? opening, string expected, bool reader = true)
    {
        string prefix = (timed ? "WhilePrintingRecords; " : "") + "Global NumberVar n";
        var doc = New;
        if (opening != null)
            doc = Place(Open(doc.SetScript(new("", "Start", "Crystal", "Number", $"{prefix} := {opening};"))),
                "Report header", "StartField", "@Start", "Formula", 6000);
        doc = Formula(doc, "Number", prefix + "; If {Crew.Units} > 1 Then n := n + {Crew.Units}; n");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: "{Crew.Units} = 2", Syntax: "Crystal")])));
        if (reader)
            doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", prefix + "; n"))),
                "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Equal(expected, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("{Crew.Units} = 2", true)]
    [InlineData("{Crew.Units} = 4", true)]
    [InlineData("{Crew.Units} > 0", true)]
    [InlineData("{Crew.Units} = 8", false)]
    public async Task APrintOnlyUpdateWarnsWhenTheRendererOmitsItsRows(string suppression, bool missing)
    {
        const string prefix = "WhilePrintingRecords; Global NumberVar n; ";
        var doc = Formula(New, "Number", prefix + "n := n * 2 + {Crew.Units}; n");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: suppression, Syntax: "Crystal")])));
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", prefix + "n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        if (missing)
            Assert.Contains("@Answer: print preview could not update this running variable on suppressed detail rows.", warnings);
        else
        {
            Assert.Empty(warnings);
            Assert.Equal("1.00 K0\n4.00 K1\n12.00 K2\n12.00", text);
        }
    }

    [Theory]
    [InlineData(0, "1.00 K0\n9.00 K3\n9.00\n2.00 K1\n18.00 K4\n18.00\n4.00 K2\n36.00 K5\n36.00")]
    [InlineData(100, "101.00 K0\n109.00 K3\n109.00\n102.00 K1\n118.00 K4\n118.00\n104.00 K2\n136.00 K5\n136.00")]
    [InlineData(100, "101.00 K0\n109.00 K3\n218.00\n102.00 K1\n118.00 K4\n236.00\n104.00 K2\n136.00 K5\n272.00", "x * 2")]
    public async Task ASuppressedGroupHeaderStillResetsTheSum(int start, string expected, string result = "x")
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith("Group " + band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number", $"Global NumberVar x := {start};"))),
            Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, Band("header"))), [new("SectionSuppress", "true")])));
        doc = Formula(doc, "Number", "Global NumberVar x; x := x + {Crew.Units};");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar x; " + result))),
            Band("footer"), "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc);
        Assert.Equal(expected, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("0", "Report footer", "0.00\n1.00 K0\n9.00 K3\n0 0.00\n2.00 K1\n18.00 K4\n1 0.00\n4.00 K2\n36.00 K5\n36.00")]
    [InlineData("100", "Group footer", "100.00\n101.00 K0\n109.00 K3\n109.00\n0 100.00\n102.00 K1\n118.00 K4\n118.00\n1 100.00\n104.00 K2\n136.00 K5\n136.00")]
    [InlineData("{Crew.Low}", "Group footer", "-1.00\n0.00 K0\n8.00 K3\n8.00\n0 0.00\n2.00 K1\n18.00 K4\n18.00\n1 1.00\n5.00 K2\n37.00 K5\n37.00")]
    public async Task AFooterReadsTheBalanceAfterAGroupReset(string start, string section, string expected)
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith(band, StringComparison.Ordinal)).Name;
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number", "Global NumberVar x := " + start + ";"))),
            Band("Group header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Formula(doc, "Number", "Global NumberVar x; x := x + {Crew.Units}; x");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar x; x"))),
            Band(section), "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc);
        Assert.Empty(warnings);
        // Only the group caption uses the current culture's negative sign.
        Assert.Equal($"{-1} {expected}", text);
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

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("WhilePrintingRecords; ", false)]
    [InlineData("WhilePrintingRecords; ", true)]
    public async Task ADynamicDivisorDoesNotRemoveSuppressedContributions(string timing, bool hideBand)
    {
        string prefix = timing + "Global NumberVar n; ";
        var doc = Formula(New, "Number", prefix + "n := n + {Crew.Units} / {Crew.Units}; n");
        int details = Section(doc, "Details");
        if (hideBand)
        {
            doc = Open(doc.InsertControl(new("", details, "Text", "Caption", new(1000, 0, 1600, 240)) { Text = "Units" }));
            doc = Open(doc.SetObjectFormat(new(new("", Section: details), [new("SectionSuppress", "true")])));
        }
        else
            doc = Open(doc.SetObjectFormat(new(new("", Section: details),
                [new("SectionSuppress", Formula: "{Crew.Units} = 2", Syntax: "Crystal")])));
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", prefix + "n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Equal(hideBand ? "3.00" : "1.00 K0\n3.00 K2\n3.00", text);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task AConvertedAdditionSkipsAnUnreachedDivision()
    {
        var doc = Formula(New, "Number", "WhilePrintingRecords; Global NumberVar n; If {Crew.Units} > 2 Then n := n + {Crew.Units} / {Crew.Low}; n");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("0.00 K0\n0.00 K1\n4.00 K2", text);
    }

    [Theory]
    [InlineData("n := n + Round({Crew.Units} / {Crew.Low}, 2)", "-1.00 K0\n0.00 K1\n4.00 K2")]
    [InlineData("If {Crew.Units} > 1 Then n := n + {Crew.Units} / {Crew.Low}", "0.00 K0\n1.00 K1\n5.00 K2")]
    [InlineData("n := n + {@Amount} / {Crew.Low}", "-3.00 K0\n0.00 K1\n12.00 K2", "{Crew.Units} * 3")]
    [InlineData("n := n + {@Amount} / {Crew.Low}", "3.00 -3.00 K0\n6.00 0.00 K1\n12.00 12.00 K2", "{Crew.Units} * 3 // previous rate", true)]
    [InlineData("n := n + ({Crew.Units} * 3) / {@Amount}", "-3.00 -1.00 K0\n6.00 0.00 K1\n3.00 4.00 K2", "{Crew.Low} * 3", true)]
    public async Task AConvertedAdditionNamesTheFormulaOnDivisionByZero(string addition, string expected, string? amount = null, bool placed = false)
    {
        var doc = amount == null ? New : Open(New.SetScript(new("", "Amount", "Crystal", "Number", amount)));
        if (placed) doc = Place(doc, "Details", "AmountField", "@Amount", "Formula", 2000);
        doc = Formula(doc, "Number", "WhilePrintingRecords; Global NumberVar n; " + addition + "; n");
        var rows = Rows().Take(3).ToArray();
        rows[1]["Crew.Low"] = 2;
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
        rows[1]["Crew.Low"] = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Fact]
    public async Task AConvertedAdditionNamesTheHelperOnDivisionByZero()
    {
        var doc = Open(New.SetScript(new("", "Rate", "Crystal", "Number", "{Crew.Units} / {Crew.Low}")));
        doc = Formula(doc, "Number", "WhilePrintingRecords; Global NumberVar n; n := n + {@Rate}; n");
        var rows = Rows().Take(3).ToArray();
        rows[1]["Crew.Low"] = 2;
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal("-1.00 K0\n0.00 K1\n4.00 K2", text);
        rows[1]["Crew.Low"] = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows));
        Assert.Equal("@Rate: Division by zero.", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConvertedAdditionInheritsTheHelpersPrintTiming(bool placed)
    {
        var doc = Open(New.SetScript(new("", "Amount", "Crystal", "Number", "WhilePrintingRecords; {Crew.Units} * 3")));
        if (placed) doc = Place(doc, "Details", "AmountField", "@Amount", "Formula", 2000);
        doc = Formula(doc, "Number", "Global NumberVar n; n := n + {@Amount} / {Crew.Low}; n");
        var rows = Rows().Take(3).ToArray();
        rows[1]["Crew.Low"] = 2;
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal(placed ? "3.00 -3.00 K0\n6.00 0.00 K1\n12.00 12.00 K2" : "-3.00 K0\n0.00 K1\n12.00 K2", text);
        rows[1]["Crew.Low"] = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("WhilePrintingRecords; ")]
    public async Task AFormattedBalanceKeepsAmountsAboveTheIntegerRange(string timing)
    {
        var doc = Formula(New, "String", timing + "Global NumberVar n; n := n + {Crew.Units}; ToText(n, 2)");
        var row = Rows().First();
        row["Crew.Units"] = 2147483648.25m;
        var (text, warnings) = await PrintAsync(doc, rows: [row]);
        Assert.Empty(warnings);
        Assert.Equal($"{2147483648.25m:F2} K0", text);
    }

    [Theory]
    [InlineData("", "Number", false)]
    [InlineData("WhilePrintingRecords; ", "Number", false)]
    [InlineData("", "Currency", false)]
    [InlineData("WhilePrintingRecords; ", "Currency", false)]
    [InlineData("", "Number", true)]
    [InlineData("WhilePrintingRecords; ", "Number", true)]
    [InlineData("", "Currency", true)]
    [InlineData("WhilePrintingRecords; ", "Currency", true)]
    public async Task AFormattedBalanceKeepsFractionalAmounts(string timing, string kind, bool opening)
    {
        string declaration = timing + "Global " + kind + "Var n";
        var doc = opening ? Place(Open(New.SetScript(new("", "Opening", "Crystal", kind, declaration + " := 10;"))),
            "Report header", "OpeningField", "@Opening", "Formula", 6000) : New;
        doc = Formula(doc, "String", declaration + "; n := n + {Crew.Units}; ToText(n, 2)");
        decimal[] units = [opening ? -9.75m : 0.25m, 1.50m, -1.75m, -0.25m, 0.25m];
        var rows = Rows().Take(units.Length).ToArray();
        for (int i = 0; i < rows.Length; i++) rows[i]["Crew.Units"] = units[i];
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        string header = kind == "Currency" ? "Rs10.00\n" : "10.00\n";
        string details = kind == "Currency"
            ? "$0.25 K0\n$1.75 K1\n$0.00 K2\n($0.25) K3\n$0.00 K4"
            : $"{0.25m:F2} K0\n{1.75m:F2} K1\n{0:F2} K2\n{-0.25m:F2} K3\n{0:F2} K4";
        Assert.Equal(opening ? header + details : details, text);
    }

    [Fact]
    public async Task AFormattedBalanceKeepsTheFractionForAComparison()
    {
        var doc = Formula(New, "String", "Global NumberVar n; n := n + {Crew.Units} / 4; If n = 0.75 Then \"exact\" Else \"other\"");
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal("other K0\nexact K1\nother K2", text);
    }

    [Fact]
    public async Task AConvertedDisplayUsesTheOpeningWhenCheckingADivision()
    {
        const string prefix = "WhilePrintingRecords; Global NumberVar n";
        var doc = Place(Open(New.SetScript(new("", "Opening", "Crystal", "Number", prefix + " := 10;"))),
            "Report header", "OpeningField", "@Opening", "Formula", 6000);
        doc = Formula(doc, "Number", prefix + "; n := n + {Crew.Low} / {Crew.Units}; 100 / n");
        var rows = Rows().Take(3).ToArray();
        rows[2]["Crew.Low"] = 4;
        // Without the opening the last row would divide by zero in the display.
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal("10.00\n11.11 K0\n11.11 K1\n10.00 K2", text);
        rows[1]["Crew.Low"] = 1;
        rows[1]["Crew.Units"] = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task APrintedVariableAlsoChecksTheContribution(bool opening, bool directive, bool formatted)
    {
        const string prefix = "WhilePrintingRecords; Global NumberVar n";
        var doc = opening ? Place(Open(New.SetScript(new("", "Reset", "Crystal", "Number", prefix + " := 0;"))),
            "Report header", "ResetField", "@Reset", "Formula", 6000) : New;
        doc = Formula(doc, formatted ? "String" : "Number", (directive ? "WhilePrintingRecords; " : "") +
            "Global NumberVar n; n := n + {Crew.Units} / {Crew.Low}; " + (formatted ? "ToText(n, 2)" : "n"));
        if (!opening)
            doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", prefix + "; n"))),
                "Report footer", "TotalField", "@Total", "Formula", 6000);
        var rows = Rows().Take(3).ToArray();
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows));
        Assert.Equal("@Answer: Division by zero.", error.Message);
        rows[1]["Crew.Low"] = 2;
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        string details = formatted ? $"{-1:N2} K0\n{0:N2} K1\n{4:N2} K2" : "-1.00 K0\n0.00 K1\n4.00 K2";
        Assert.Equal(opening ? "0.00\n" + details : details + "\n4.00", text);
    }

    [Fact]
    public async Task AHiddenRowContributesToTheDivisor()
    {
        var doc = Formula(New, "Number", "WhilePrintingRecords; Global NumberVar n; n := n + {Crew.Low}; 100 / n");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
            [new("SectionSuppress", Formula: "{Crew.Units} = 1", Syntax: "Crystal")])));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(2));
        Assert.Empty(warnings);
        Assert.Equal("-100.00 K1", text);
    }

    [Theory]
    [InlineData(false, "10.00\n11.11 K0\n11.11 K1\n10.00 K2")]
    [InlineData(true, "K0 0.00\n20.00 K0\nK1 0.00\n-20.00 K1")]
    public async Task BalanceAsDivisorIncludesTheOpening(bool grouped, string expected)
    {
        const string prefix = "WhilePrintingRecords; Global NumberVar n";
        var doc = New;
        var rows = Rows().Take(grouped ? 2 : 3).ToArray();
        string header = "Report header";
        if (grouped)
        {
            rows[0]["Crew.Low"] = 5;
            rows[1]["Crew.Low"] = -5;
            doc = Open(doc.InsertGroup(new("", "Crew.Key", "Ascending")));
            header = doc.Layout.Sections.Single(s => s.Name.StartsWith("Group header", StringComparison.Ordinal)).Name;
        }
        doc = Place(Open(doc.SetScript(new("", "Opening", "Crystal", "Number", prefix + (grouped ? " := 0;" : " := 10;")))),
            header, "OpeningField", "@Opening", "Formula", 6000);
        doc = Formula(doc, "Number", prefix + "; n := n + {Crew.Low}; 100 / n");
        var (text, warnings) = await PrintAsync(doc, rows: rows);
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Theory]
    [InlineData(true, "ToText(n, 0)", "String", "K0 1 1 K0\nK0K1 2 2 K1\nK0K1K2 3 3 K2")]
    [InlineData(false, "ToText(n, 0)", "String", "K0 1 K0\nK0K1 2 K1\nK0K1K2 3 K2")]
    [InlineData(true, "n", "Number", "K0 1.00 1.00 K0\nK0K1 2.00 2.00 K1\nK0K1K2 3.00 3.00 K2")]
    [InlineData(false, "n", "Number", "K0 1.00 K0\nK0K1 2.00 K1\nK0K1K2 3.00 K2")]
    public async Task DivisionPlacementKeepsOtherPrintVariables(bool twice, string display, string type, string expected)
    {
        var doc = Formula(New, type, "WhilePrintingRecords; Global NumberVar n; n := n + {Crew.Units} / {Crew.Units}; " + display);
        if (twice)
            doc = Place(doc, "Details", "Duplicate", "@Answer", "Formula", 3000);
        else
        {
            int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
            doc = Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")])));
        }
        doc = Place(Open(doc.SetScript(new("", "List", "Crystal", "String", "WhilePrintingRecords; StringVar s; s := s & {Crew.Key}; s"))),
            "Details", "ListField", "@List", "Formula", 500);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Empty(warnings);
        Assert.Equal(expected, text);
    }

    [Fact]
    public async Task AnUnavailableGroupResetLeavesOtherPrintValuesAlone()
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        var header = doc.Layout.Sections.Single(s => s.Name.StartsWith("Group header", StringComparison.Ordinal)).Name;
        const string accepted = "(1 = 1              )";
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number",
            "Global NumberVar x; If Not " + accepted + " Then x := 0"))), header, "ResetField", "@Reset", "Formula", 6000);
        doc = Place(Open(doc.SetScript(new("", "Count", "Crystal", "Number", "Global NumberVar x; x := x + {Crew.Units}; x"))),
            "Details", "CountField", "@Count", "Formula", 2000);
        doc = Formula(doc, "String", "WhilePrintingRecords; StringVar s; s := s & {Crew.Key}; s");
        doc = Open(NativeReportFixture.ReplaceText(doc.SaveDesign(new()), accepted, "InRepeatedGroupHeader"));
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Contains("K0K1K2 K2", text);
        Assert.Contains(warnings, w => w.Contains("InRepeatedGroupHeader", StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("dropped", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("ToText(n,0)", "String", "1 K0\n3 K1\n7 K2\n7.00")]
    [InlineData("n", "Number", "1.00 K0\n3.00 K1\n7.00 K2\n7.00")]
    [InlineData("n", "Number", "7.00", true)]
    [InlineData("n", "Number", "1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2\n7.00", false, true)]
    public async Task AnExplicitPrintFooterReadsAnImplicitWriter(string result, string type, string expected, bool hidden = false, bool twice = false)
    {
        var doc = Formula(New, type, "Global NumberVar n; n := n + {Crew.Units}; " + result);
        if (hidden) doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])));
        if (twice) doc = Place(doc, "Details", "Other", "@Answer", "Formula", 2000);
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", "WhilePrintingRecords; Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Equal(expected, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Global NumberVar n := 0;", false, "1.00 K0\n3.00 K1\n7.00 K2\n7.00")]
    [InlineData("Global NumberVar n := 0;", true, "1.00 K0\n3.00 K1\n7.00 K2\n7.00")]
    [InlineData("// start\nGlobal NumberVar n := 0;", true, "1.00 K0\n3.00 K1\n7.00 K2\n7.00")]
    [InlineData("Global NumberVar n := 10;", false, "11.00 K0\n13.00 K1\n17.00 K2\n17.00")]
    [InlineData("WhilePrintingRecords; Global NumberVar n := 10;", false, "11.00 K0\n13.00 K1\n17.00 K2\n17.00", false, "WhilePrintingRecords; ")]
    [InlineData("WhileReadingRecords; Global NumberVar n := 10; n", false, "11 K0\n13 K1\n17 K2\n17.00", true)]
    [InlineData("WhileReadingRecords; Global NumberVar n := 10; n", false, "11.00 K0\n13.00 K1\n17.00 K2\n17.00")]
    public async Task AReportResetAndAConvertedFooter(string reset, bool hidden, string expected, bool formatted = false, string directive = "")
    {
        var doc = Place(Open(New.SetScript(new("", "StartValue", "Crystal", "Number", reset))),
            "Report header", "StartField", "@StartValue", "Formula", 6000);
        if (hidden) doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Report header")), [new("SectionSuppress", "true")])));
        doc = formatted
            ? Formula(doc, "String", "Global NumberVar n; n := n + {Crew.Units}; ToText(n,0)")
            : Formula(doc, "Number", directive + "Global NumberVar n; n := n + {Crew.Units};");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", directive + "Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.EndsWith(expected, text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Global NumberVar n := 0; // start", "Crystal", "1.00", "7.00")]
    [InlineData("Global NumberVar n; // reset\nn := (-0.00); n", "Crystal", "1.00", "7.00")]
    [InlineData("WhilePrintingRecords; Global NumberVar n := 0; // start", "Crystal", "1.00", "7.00", true)]
    [InlineData("Global n As Number\nn = 0\nformula = n", "Basic", "1.00", "7.00")]
    [InlineData("WhilePrintingRecords\nGlobal n As Number\nn = 0 ' reset\nformula = n", "Basic", "1.00", "7.00", true)]
    [InlineData("Global NumberVar n := 10;", "Crystal", "11.00", "17.00")]
    [InlineData("Global NumberVar n; n := -1.50; n // start", "Crystal", "-0.50", "5.50")]
    [InlineData("WhilePrintingRecords; Global NumberVar n := 10; // opening", "Crystal", "11.00", "17.00", true)]
    [InlineData("Global n As Number\nn = 10 ' start\nformula = n", "Basic", "11.00", "17.00")]
    [InlineData("WhilePrintingRecords\nGlobal n As Number\nn = 10\nformula = n", "Basic", "11.00", "17.00", true)]
    [InlineData("Global n As Number: n = (0.00): formula = n", "Basic", "1.00", "7.00")]
    [InlineData("Global NumberVar n := 10; // count", "Crystal", "11.00", "13.00", false, "1")]
    public async Task AReportOpeningKeepsSuppressedContributions(string reset, string language, string first, string total, bool printing = false, string piece = "{Crew.Units}")
    {
        string directive = printing ? "WhilePrintingRecords; " : "";
        var doc = Place(Open(New.SetScript(new("", "StartValue", language, "Number", reset))),
            "Report header", "StartField", "@StartValue", "Formula", 6000);
        doc = Formula(doc, "Number", directive + "Global NumberVar n; n := n + " + piece + ";");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", directive + "Global NumberVar n; n"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        foreach (bool all in new[] { true, false })
        {
            var hidden = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), all
                ? [new("SectionSuppress", "true")]
                : [new("SectionSuppress", Formula: "{Crew.Units} = 2", Syntax: "Crystal")])));
            var (text, warnings) = await PrintAsync(hidden, rows: Rows().Take(3));
            if (all) Assert.Equal(total, text.Split('\n')[^1]);
            else Assert.EndsWith(first + " K0\n" + total + " K2\n" + total, text);
            if (language == "Basic") Assert.StartsWith(first == "1.00" ? "0.00\n" : "10.00\n", text);
            Assert.Empty(warnings);
        }
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        var invisible = Open(doc.SetObjectFormat(new(new("", field), [new("Suppress", "true")])));
        var (records, messages) = await PrintAsync(invisible, rows: Rows().Take(3));
        Assert.EndsWith("K0\nK1\nK2\n" + total, records);
        Assert.Empty(messages);
    }

    [Theory]
    [InlineData("// start\nGlobal NumberVar x := 0;")]
    [InlineData("Global NumberVar x; If Not InRepeatedGroupHeader Then x := 0;")]
    [InlineData("WhilePrintingRecords; Global NumberVar x := 0; // group", true)]
    public async Task AConvertedGroupSumDoesNotNeedHiddenPrintEvents(string reset, bool printing = false)
    {
        var doc = Open(New.InsertGroup(new("", "Crew.Low", "Ascending")));
        string Band(string band) => doc.Layout.Sections.Single(s => s.Name.StartsWith("Group " + band, StringComparison.Ordinal)).Name;
        string directive = printing ? "WhilePrintingRecords; " : "";
        const string flag = "InRepeatedGroupHeader", accepted = "(1 = 1              )";
        doc = Place(Open(doc.SetScript(new("", "Reset", "Crystal", "Number", reset.Replace(flag, accepted)))),
            Band("header"), "ResetField", "@Reset", "Formula", 6000);
        doc = Formula(doc, "Number", directive + "Global NumberVar x; x := x + {Crew.Units};");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])));
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", "Number", directive + "Global NumberVar x; x"))),
            Band("footer"), "SumField", "@Total", "Formula", 6000);
        if (reset.Contains(flag, StringComparison.Ordinal))
            doc = Open(NativeReportFixture.ReplaceText(doc.SaveDesign(new()), accepted, flag));
        var (text, warnings) = await PrintAsync(doc);
        Assert.Contains("9.00", text);
        Assert.Contains("18.00", text);
        Assert.Contains("36.00", text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("", "{@Total} * 2")]
    [InlineData("", "{@Indirect} * 2")]
    [InlineData("WhilePrintingRecords; ", "{@Total} * 2")]
    public async Task AFooterCanCallTheGlobalReader(string directive, string expression)
    {
        var doc = Formula(New, "Number", directive + "Global NumberVar n; n := n + {Crew.Units}; n");
        doc = Open(doc.SetScript(new("", "Total", "Crystal", "Number", "Global NumberVar n; n")));
        if (expression.Contains("Indirect", StringComparison.Ordinal))
            doc = Open(doc.SetScript(new("", "Indirect", "Crystal", "Number", "{@Total}")));
        doc = Place(Open(doc.SetScript(new("", "Doubled", "Crystal", "Number", expression))),
            "Report footer", "DoubleField", "@Doubled", "Formula", 6000);
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.Equal("1.00 K0\n3.00 K1\n7.00 K2\n14.00", text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("String", "Global StringVar x; x := x + {Crew.Name} + Chr(10);", "Ada\nBea\nCia")]
    [InlineData("Number", "Global NumberVar x; If {Crew.Units} > 1 Then x := x + {Crew.Units};", "6.00")]
    [InlineData("Number", "Global NumberVar x; x := x + {Crew.Units};", "1.00 1.00 K0\n3.00 3.00 K1\n7.00 7.00 K2\n7.00", true)]
    public async Task AConvertedFooterWithAnUnconvertedWriter(string type, string expression, string expected, bool reader = false)
    {
        var doc = Place(Open(New.SetScript(new("", "WriteValue", "Crystal", type, expression))),
            "Details", "WriteField", "@WriteValue", "Formula", 2000);
        if (reader) doc = Formula(doc, "Number", "Global NumberVar x; x");
        doc = Place(Open(doc.SetScript(new("", "Total", "Crystal", type, "Global " + type + "Var x; x"))),
            "Report footer", "SumField", "@Total", "Formula", 6000);
        if (type == "String")
        {
            int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "SumField").FormatIndex!.Value;
            doc = Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")])));
        }
        var (text, warnings) = await PrintAsync(doc, rows: Rows().Take(3));
        Assert.EndsWith(expected, text);
        Assert.Empty(warnings);
    }
}
