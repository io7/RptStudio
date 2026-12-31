using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// SAP documents that a formula cannot divide by zero and stops the report. The print names the formula instead of the
// infinity sign or an empty field. A start position or a length that Crystal refuses does the same.
public sealed class ComputedOperandTests
{
    private const string Zero = "Division by zero.";
    private const string Start = "Start position is less than 1 or not an integer.";
    private const string Length = "String length is less than 0 or not an integer.";

    private static ReportDocument ColoredAnswer(string formula, string rule, string property = "FontColor", string syntax = "Crystal")
    {
        var doc = Formula(New, "Number", "WhilePrintingRecords; " + formula);
        int field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        return Open(doc.SetObjectFormat(new(new("", field), [new(property, Formula: rule, Syntax: syntax)])));
    }

    [Theory]
    [InlineData("NumberVar", "FontColor", "Crystal", "If {@Answer} > 0 Then crRed Else crBlack")]
    [InlineData("Local NumberVar", "FontColor", "Crystal", "If {@Answer} > 0 Then crRed Else crBlack")]
    [InlineData("Shared NumberVar", "BackColor", "Crystal", "If {@Answer} > 0 Then crRed Else crBlack")]
    [InlineData("NumberVar", "FontColor", "Basic", "If {@Answer} > 0 Then\nFormula = crRed\nElse\nFormula = crBlack\nEnd If")]
    public async Task AColorReadingThePrintedValueKeepsItsDivisionError(string declaration, string property, string syntax, string rule)
    {
        var doc = ColoredAnswer(declaration + " d := {Crew.Low}; {Crew.Units} / d", rule, property, syntax);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Fact]
    public async Task AColorReadingItsOwnSummaryKeepsTheTotal()
    {
        var doc = ColoredAnswer("Sum({Crew.Units})", "If {@Answer} > 0 Then crRed Else crBlack");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
        using var pdf = PdfDocument.Open(print.Pdf);
        var red = pdf.GetPage(1).GetWords().Where(w => w.Letters[0].Color.ToRGBValues() is (1, 0, 0));
        Assert.Equal(Enumerable.Repeat("63.00", 6), red.Select(w => w.Text.Replace(',', '.')));
    }

    [Fact]
    public async Task AFailedColorKeepsThePrintedAnswer()
    {
        var doc = ColoredAnswer("NumberVar d := {Crew.Units}; d", "If {@Answer} / {Crew.Low} > 0 Then crRed Else crBlack");
        var (text, warnings) = await PrintAsync(doc);
        Assert.Equal(63, Marked(text));
        Assert.Contains(warnings, w => w.Contains(Zero, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AColorUsesTheValueOfTheBranchThatRan()
    {
        var doc = ColoredAnswer("NumberVar d := {Crew.Low}; If d = 0 Then 0 Else {Crew.Units} / d",
            "If {@Answer} > 0 Then crRed Else crBlack");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data());
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var amounts = pdf.GetPage(1).GetWords().Where(w => !w.Text.StartsWith('K')).OrderByDescending(w => w.BoundingBox.Bottom)
            .Select(w => w.Text.Replace(',', '.').Replace('\u2212', '-') + (w.Letters[0].Color.ToRGBValues() is (1, 0, 0) ? "*" : ""));
        Assert.Equal(["-1.00", "0.00", "4.00*", "-8.00", "0.00", "32.00*"], amounts);
    }

    // Low is -1, 0, 1, -1, 0, 1.
    [Theory]
    [InlineData("{Crew.Units} / {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} \\ {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} Mod {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} % {Crew.Low}", "Crystal", "row 2")]
    [InlineData("{Crew.Units} Mod 0.4", "Crystal", "row 1")]
    [InlineData("5 / 0", "Crystal", "row 1")]
    [InlineData("Formula = {Crew.Units} / {Crew.Low}", "Basic", "row 2")]
    public async Task ADivisionByZeroNamesTheFormulaAndItsRow(string formula, string syntax, string row)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", formula, syntax)));
        Assert.Equal($"@Answer on {row}: {Zero}", error.Message);
    }

    [Theory]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})")]
    [InlineData("Sum({Crew.Units}) % Sum({Crew.Low})")]
    [InlineData("If Sum({Crew.Units}) > 0 Then 1 / Sum({Crew.Low}) Else 0")]
    [InlineData("If Sum({Crew.Low}) <> 0 Or 5 / Sum({Crew.Low}) > 1 Then 1 Else 0")]
    [InlineData("WhilePrintingRecords; {Crew.Units} / Sum({Crew.Low})")]
    [InlineData("Choose(Count({Crew.Key}) - 4, 7, 1 / Sum({Crew.Low}))")]
    [InlineData("RecordNumber / (RecordNumber - 6)")]
    [InlineData("PageNumber / (PageNumber - 1)")]
    [InlineData("If ({Crew.Units} > 0) Or ({Crew.Low} = 5) Then 100 / Sum({Crew.Low}) Else 5")]
    [InlineData("Formula = Sum({Crew.Units}) / Sum({Crew.Low})", "Basic")]
    [InlineData("Formula = 1 ' It's a start\r\nIf Sum({Crew.Units}) _\r\n > 0 Then\r\n Formula = 1 _\r\n / Sum({Crew.Low})\r\nEnd If", "Basic")]
    public async Task ASummaryThatIsZeroCannotDivide(string formula, string syntax = "Crystal")
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", formula, syntax, "Report footer")));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    // Only the branch that the formula takes divides, also when its condition has brackets around each part.
    [Theory]
    [InlineData("If ({Crew.Units} > 0) Or ({Crew.Low} = 5) Then 100 / Sum({Crew.Units}) Else 5", "1.59")]
    [InlineData("If ({Crew.Units} < 0) Or ({Crew.Low} = 5) Then 100 / Sum({Crew.Low}) Else 5", "5.00")]
    [InlineData("If (StrCmp({Crew.Key}, \"K\") > 0) Or ({Crew.Key} StartsWith \"K\") Then 100 / Sum({Crew.Units}) Else 5", "1.59")]
    public async Task ADivisionThatIsNoZeroPrints(string formula, string expected) =>
        Assert.EndsWith(expected, (await PrintAsync(Formula(New, "Number", formula, section: "Report footer"))).Text);

    // The restated formula reads {@Rate} first and keeps the last value alone. The check follows the author's statements.
    [Theory]
    [InlineData("If Sum({Crew.Low}) <> 0 Then\n Formula = {@Rate}\nElse\n Formula = 7\nEnd If", "7.00")]
    [InlineData("If Sum({Crew.Low}) <> 0 Then ' It's safe\n Formula = {@Rate}\nElse\n Formula = 7\nEnd If", "7.00")]
    [InlineData("If Sum({Crew.Low}) = 0 Then\n Formula = 100 / Sum({Crew.Low})\nElse\n Formula = 1\nEnd If\nFormula = 7", null)]
    // Units adds up to 63 and Low to 0.
    [InlineData("Formula = Sum({Crew.Units})\nIf Formula > 1000 Then Formula = Formula / Sum({Crew.Low})", "63.00")]
    [InlineData("Formula = Sum({Crew.Low})\nFormula = 100 / Formula", null)]
    [InlineData("If {Crew.Key}(1) > \" \" Then Formula = 100 / Sum({Crew.Low}) Else Formula = 7", null)]
    [InlineData("If {Crew.Key} In Array(\"K1\", \"none\") Then Formula = 100 / Sum({Crew.Low}) Else Formula = 7", "7.00")]
    [InlineData("If Not ({Crew.Key} In Array(\"K1\", \"none\")) Then Formula = 100 / Sum({Crew.Low}) Else Formula = 7", null)]
    public async Task ABasicDivisionStopsOnlyWhereItRuns(string formula, string? expected)
    {
        var doc = Formula(Open(New.SetScript(new("", "Rate", "Crystal", "Number", "100 / Sum({Crew.Low})"))), "Number", formula, "Basic", "Report footer");
        if (expected != null) Assert.EndsWith(expected, (await PrintAsync(doc)).Text);
        else Assert.Equal("@Answer: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
    }

    // An average over the steps that count: no row has as many units.
    [Fact]
    public async Task AScoreOfManyStepsNamesItsDivisionByZero()
    {
        string steps = string.Join("\n", Enumerable.Range(100, 140).Select(units => $"If {{Crew.Units}} > {units} Then Formula = Formula + 1"));
        var doc = Formula(New, "Number", $"Formula = 0\n{steps}\nFormula = Sum({{Crew.Units}}) / Formula", "Basic", "Report footer");
        Assert.Equal("@Answer: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
    }

    // The converter gets a hidden field that looks for the zero. It has no place in the layout: 63 is the sum of the units.
    [Theory]
    [InlineData("100 * {Crew.Units} / Sum({Crew.Units})", false)]
    [InlineData("If Sum({Crew.Units}) = 0 Then 0 Else 100 * {Crew.Units} / Sum({Crew.Units})", false)]
    [InlineData("100 * {Crew.Units} / Sum({Crew.Units})", true)]
    public async Task AShareOfATotalLeavesTheGroupBandsInPlace(string formula, bool wide)
    {
        async Task<string[]> Words(string text)
        {
            var doc = Place(Open(New.InsertGroup(new("", "Crew.Low", "Ascending", null))), "Details", "NameField", "Crew.Name", null, 0);
            doc = Formula(doc, "Number", text);
            doc = Open(doc.InsertControl(new("", Section(doc, "Report header"), "Text", "Heading", new(0, 0, 11000, 240), "Shares")));
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.Ordinal));
            doc = Open(doc.InsertControl(new("", footer, "Text", "Caption", new(wide ? 5000 : 6100, 0, wide ? 7000 : 1500, 240), "Ends {Group #1 Name}")));
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data())).Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords()).Select(w => FormattableString.Invariant($"{w.Text} {w.BoundingBox.Left:0} {w.BoundingBox.Bottom:0}")).ToArray();
        }
        var words = await Words(formula);
        Assert.Equal(await Words(formula.Replace("Sum({Crew.Units})", "63", StringComparison.Ordinal)), words);
        Assert.Contains(words, w => w.StartsWith("Ends ", StringComparison.Ordinal));
    }

    // Every word stands where it does with the sum typed as a number, also when the band or the formula is hidden.
    [Theory]
    [InlineData("hidden section")]
    [InlineData("hidden fields")]
    [InlineData("one column")]
    [InlineData("two sections")]
    [InlineData("page count")]
    [InlineData("page count in a text")]
    [InlineData("page count in a group")]
    [InlineData("page footer")]
    [InlineData("many formulas")]
    [InlineData("blank text")]
    public async Task ACheckForAZeroMovesNoWord(string design)
    {
        async Task<string[]> Words(string sum)
        {
            byte[] start = New.SaveDesign(new());
            if (design is "one column" or "two sections") start = Open(start).DeleteControl(Open(start).Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").Id);
            if (design == "two sections") start = SectionAreaPagingTests.WithAreaNewPage(start, "", sectionTag: 149, duplicateSectionCount: 2);
            if (design is not ("page count" or "page count in a text" or "page footer")) start = Open(start).InsertGroup(new("", "Crew.Low", "Ascending", null));
            var doc = Open(Open(start).SetScript(new("", "Answer", "Crystal", "Number", "100 * " + (design.StartsWith("page", StringComparison.Ordinal) ? "7" : "{Crew.Units}") + $" / {sum}")));
            int footer = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group footer", StringComparison.Ordinal));
            int last = Section(doc, "Report footer");
            switch (design)
            {
                case "hidden section":
                    Field("Details", "Answer", 6000, 1900);
                    Text(footer, "Ends {Group #1 Name}", 6100, 1500);
                    doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")), [new("SectionSuppress", "true")])));
                    break;
                case "hidden fields":
                    Field("Details", "Answer", 6000, 1900);
                    Text(footer, "Ends {Group #1 Name}", 0, 1500);
                    foreach (string name in new[] { "KeyField", "Answer" }) Hide(name);
                    break;
                case "one column":
                    Field("Details", "Answer", 0, 2000);
                    Text(footer, "Total", 0, 2000);
                    doc = Open(doc.SetObjectFormat(new(new("", Object("Text").FormatIndex!.Value), [new("Alignment", "3")])));
                    Text(Section(doc, "Report header"), "Shares", 0, 8000);
                    break;
                case "two sections":
                    int first = doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Details", StringComparison.Ordinal));
                    Field(doc.Layout.Sections[first].Name, "Answer", 0, 4800);
                    Field(doc.Layout.Sections[first + 1].Name, "Name", 1600, 3200);
                    Text(footer, "Ends {Group #1 Name}", 5400, 1500);
                    break;
                case "page count":
                    doc = Open(doc.InsertControl(new("", last, "Field", "Pages", new(0, 0, 3000, 240)) { Binding = "Page N of M", BindingKind = "Special" }));
                    Field("Report footer", "Answer", 6000, 1900);
                    Hide("Answer");
                    break;
                case "blank text":
                    // The converter shows no box for the blank text, and the check of the footer has no other object.
                    Field("Details", "Name", 0, 1900);
                    Field("Details", "Answer", 4000, 1900);
                    Text(doc.Layout.Sections.ToList().FindIndex(s => s.Name.StartsWith("Group header", StringComparison.Ordinal)), "Ends", 4000, 1500);
                    doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", $"100 / {sum}")));
                    doc = Open(doc.InsertControl(new("", footer, "Text", "Blank", new(0, 0, 1500, 240), " ")));
                    doc = Open(doc.InsertControl(new("", footer, "Field", "Rate", new(0, 0, 1500, 240)) { Binding = "@Rate", BindingKind = "Formula" }));
                    Hide("Rate");
                    break;
                case "page footer":
                    int bottom = Section(doc, "Page footer");
                    Text(bottom, "Foot", 0, 3000);
                    doc = Open(doc.InsertControl(new("", bottom, "Text", "Below", new(4000, 0, 3000, 2 * doc.Layout.Sections[bottom].HeightTwips), "Below")));
                    Hide("Below");
                    Field("Report footer", "Answer", 6000, 1900);
                    break;
                case "many formulas":
                    for (int n = 1; n <= 28; n++) doc = Open(doc.SetScript(new("", "Part" + n, "Crystal", "Number", $"{n} * 945 / {sum}")));
                    Text(footer, "Ends", 0, 11000);
                    Embed([.. Enumerable.Range(1, 28).Select(n => "@Part" + n)]);
                    break;
                case "page count in a text":
                    Text(last, "Ends", 0, 6000);
                    Embed("@Answer", "Page N of M");
                    break;
                default:
                    Text(footer, "Ends", 9000, 2500);
                    Embed("@Answer", "Page N of M");
                    break;
            }
            using var pdf = PdfDocument.Open((await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(rows: Enumerable.Range(0, 15).SelectMany(_ => Rows())))).Pdf);
            return pdf.GetPages().SelectMany(p => p.GetWords().Select(w => FormattableString.Invariant($"{p.Number}: {w.Text} {w.BoundingBox.Left:0} {w.BoundingBox.Bottom:0}"))).ToArray();

            void Field(string section, string name, int left, int width) =>
                doc = Open(doc.InsertControl(new("", Section(doc, section), "Field", name, new(left, 0, width, 240))
                    { Binding = name == "Answer" ? "@Answer" : "Crew." + name, BindingKind = name == "Answer" ? "Formula" : null }));
            void Text(int section, string text, int left, int width) => doc = Open(doc.InsertControl(new("", section, "Text", text == "Total" ? "Text" : "Label", new(left, 0, width, 240), text)));
            void Embed(params string[] fields) => doc = Open(TextContentTests.Set(doc, "Label", new TextContentParagraph([.. fields.SelectMany(f => new TextContentRun[]
            {
                new(" Ends ", new("Arial", 6, false, false, false, false)) { Color = "#000000" },
                new("", new("Arial", 6, false, false, false, false)) { FieldKind = f[0] == '@' ? "Formula" : "Special", Field = f, Color = "#000000" }
            })])));
            void Hide(string name) => doc = Open(doc.SetObjectFormat(new(new("", Object(name).FormatIndex!.Value), [new("Suppress", "true")])));
            LayoutObject Object(string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name);
        }
        var words = await Words("Sum({Crew.Units})");
        Assert.Equal(await Words("945"), words);
        // What a hidden Details prints has no check, as before.
        if (!design.StartsWith("hidden", StringComparison.Ordinal))
            Assert.EndsWith(": " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => Words("Sum({Crew.Low})"))).Message);
        Assert.Contains(words, w => w.Contains(design.StartsWith("page", StringComparison.Ordinal) ? design == "page footer" ? " Foot " : " of " : design == "one column" ? " Total " : " Ends ", StringComparison.Ordinal));
    }

    // Low is 1 in the last record, which hides the text and its frame.
    [Fact]
    public async Task AFrameThatHidesATextDoesNotHideTheZero()
    {
        var doc = Formula(New, "Number", "100 / Sum({Crew.Low})", section: "Report footer");
        doc = Open(doc.InsertControl(new("", Section(doc, "Report footer"), "Text", "Label", new(0, 0, 3000, 240), "Ends")));
        int Index(string name) => doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", Index("AnswerField")), [new("Suppress", "true")])));
        doc = Open(doc.SetObjectFormat(new(new("", Index("Label")), [new("CanGrow", "true"), new("BackColor", "#FFFF00"), new("Suppress", Formula: "{Crew.Low} = 1", Syntax: "Crystal")])));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    // Only a division that the formula reaches counts, and only one that prints.
    [Theory, InvariantCulture]
    [InlineData("Select Sum({Crew.Low}) Case 0: Sum({Crew.Units}) / Sum({Crew.Low}) Default: 7", null)]
    [InlineData("Select Sum({Crew.Low}) Case 1: Sum({Crew.Units}) / Sum({Crew.Low}) Default: 7", "7.00")]
    [InlineData("Select Sum({Crew.Units}) Case 2: 3 Case 63: 4 / Sum({Crew.Low}) Default: 7", null)]
    [InlineData("Select Sum({Crew.Units}) Case 63: 3 Case 63: 4 / Sum({Crew.Low}) Default: 7", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case 62: 3 Default: 4 / Sum({Crew.Low})", null)]
    [InlineData("Select Sum({Crew.Units}) Case 1, 63: 3 Default: 4 / Sum({Crew.Low})", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case 60 To 65: 3 Default: 4 / Sum({Crew.Low})", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case Is > 50: 3 Default: 4 / Sum({Crew.Low})", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case Is <> 60: 4 / Sum({Crew.Low}) Default: 3", null)]
    [InlineData("Select Sum({Crew.Units}) Case Is <= 63: 4 / Sum({Crew.Low}) Default: 3", null)]
    [InlineData("Select Sum({Crew.Units}) Case 1, 63, 78: 4 / Sum({Crew.Low}) Default: 3", null)]
    [InlineData("Select Sum({Crew.Units}) Case (60 + 1) To (63 + 1): 4 / Sum({Crew.Low}) Default: 3", null)]
    [InlineData("Select Sum({Crew.Units}) Case 63: 4 / Sum({Crew.Low})", null)]
    [InlineData("Select Sum({Crew.Units}) Case 63: (Select Sum({Crew.Low}) Case 1: 4 / Sum({Crew.Low}) Default: 3) Default: 1", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case 63: (Select Sum({Crew.Low}) Case 0: 4 / Sum({Crew.Low}) Default: 3) Default: 1", null)]
    [InlineData("Select Sum({Crew.Units}) Case 63: Sum({Crew.Units}) / Count({Crew.Key}) Default: 4 / Sum({Crew.Low})", "10.50")]
    [InlineData("Select Sum({Crew.Units}) Case 1, 61 To 65: 4 / Sum({Crew.Low}) Default: 3", null)]
    [InlineData("Select Sum({Crew.Units}) Case 1, 61 To 65: 3 Default: 4 / Sum({Crew.Low})", "3.00")]
    [InlineData("Select Sum({Crew.Units}) Case 60 To 62: 4 / Sum({Crew.Low}) Default: 3", "3.00")]
    [InlineData("Select Sum({Crew.Low}) Case 0: 3 Case Is >= 0: 4 / Sum({Crew.Low}) Default: 5", "3.00")]
    [InlineData("Select Count({Crew.Key}) Case 5.6: 4 / Sum({Crew.Low}) Default: 3", "3.00")]
    [InlineData("Select Count({Crew.Key}) Case Is < 6.4: 3 Default: 4 / Sum({Crew.Low})", "3.00")]
    [InlineData("Select Count({Crew.Key}) Case 5.6: 3 Default: 4 / Sum({Crew.Low})", null)]
    [InlineData("Select Count({Crew.Key}) Case Is < 6.4: 4 / Sum({Crew.Low}) Default: 3", null)]
    public async Task ASelectDividesOnlyInTheChosenCase(string formula, string? expected)
    {
        var doc = Formula(New, "Number", formula, section: "Report footer");
        if (expected == null)
            Assert.Equal("@Answer: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
        else
        {
            var result = await PrintAsync(doc);
            Assert.Empty(result.Warnings);
            Assert.EndsWith("\n" + expected, result.Text);
        }
    }

    [Theory]
    [InlineData("If Sum({Crew.Low}) = 0 Then 0 Else Sum({Crew.Units}) / Sum({Crew.Low})", "0.00")]
    [InlineData("IIf(Sum({Crew.Low}) = 0, 7, Sum({Crew.Units}) / Sum({Crew.Low}))", "7.00")]
    [InlineData("If Sum({Crew.Low}) <> 0 And 5 / Sum({Crew.Low}) > 1 Then 1 Else 2", "2.00")]
    [InlineData("Sum({Crew.Low}) / Sum({Crew.Units})", "0.00")]
    [InlineData("((Sum({Crew.Units}) - 1) + 1) % (Count({Crew.Key}) + (2 - 1))", "900.00")]
    [InlineData("Switch(Sum({Crew.Low}) = 0, 7, True, 1 / Sum({Crew.Low}))", "7.00")]
    [InlineData("Choose(Count({Crew.Key}) - 5, 7, 1 / Sum({Crew.Low}))", "7.00")]
    [InlineData("Sum({Crew.Units}) / Count({Crew.Key})", "10.50")]
    [InlineData("Sum({Crew.Units}) % 50", "126.00")]
    [InlineData("2 + Sum({Crew.Units}) % (Count({Crew.Key}) + 4) * 2 // 50 % off", "1,262.00")]
    [InlineData("If Sum({Crew.Low}) = 0 Then Formula = 3 Else Formula = Sum({Crew.Units}) / Sum({Crew.Low})", "3.00", "Basic")]
    public async Task AGuardedSummaryPrintsItsValue(string formula, string expected, string syntax = "Crystal")
    {
        var (text, warnings) = await PrintAsync(Formula(New, "Number", formula, syntax, "Report footer"));
        Assert.Empty(warnings);
        Assert.Equal(expected, text.Split('\n')[^1]);
    }

    // A formula divides by zero too when a formula that it reads does.
    [Theory]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "{@Margin} * 100", "@Answer: ")]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "If Sum({Crew.Low}) <> 1 Then {@Margin} Else 0", "@Answer: ")]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "If Sum({Crew.Low}) = 0 Then 0 Else {@Margin}", null)]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Sum({Crew.Low}) Case 0: {@Margin} Default: 0", "@Answer: ")]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Sum({Crew.Low}) Case 1: {@Margin} Default: 0", null)]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Count({Crew.Key}) Case Is <= 5.6: {@Margin} Default: 0", null)]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Count({Crew.Key}) Case 1, 5.6: {@Margin} Default: 0", null)]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Count({Crew.Key}) Case Is < 6.4: {@Margin} Default: 0", "@Answer: ")]
    [InlineData("Sum({Crew.Units}) / Sum({Crew.Low})", "Select Count({Crew.Key}) Case 5.6: 0 Default: {@Margin}", "@Answer: ")]
    [InlineData("If Sum({Crew.Low}) = 0 Then 0 Else Sum({Crew.Units}) / Sum({Crew.Low})", "{@Margin} * 100", null)]
    [InlineData("{Crew.Units} / ({Crew.Low} - 1)", "{@Margin} * 100", "@Answer on row 3: ")]
    [InlineData("WhilePrintingRecords; 1 / (RecordNumber - 6)", "WhilePrintingRecords; {@Margin} * 2", "@Margin: ")]
    public async Task ADivisionInsideAnotherFormulaCounts(string margin, string formula, string? error)
    {
        var doc = Formula(Open(New.SetScript(new("", "Margin", "Crystal", "Number", margin))), "Number", formula, section: "Report footer");
        if (margin.StartsWith('{')) doc = Formula(Open(New.SetScript(new("", "Margin", "Crystal", "Number", margin))), "Number", formula);
        if (error == null) Assert.EndsWith("\n0.00", (await PrintAsync(doc)).Text);
        else Assert.Equal(error + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
    }

    // The same formula inside a text object.
    [Theory]
    [InlineData("100 / ({customer.customer_id} - 1)", "@SelectedSequence on row 1: ")]
    [InlineData("100 / (Count({customer.customer_id}) - 2)", "@SelectedSequence: ")]
    [InlineData("100 / Count({customer.customer_id})", null)]
    public async Task ATextObjectReportsTheDivisionThatItShows(string formula, string? error)
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "EmbeddedSingleCounter.rpt")));
        var script = doc.Layout.Scripts.Single(s => s.Name == "SelectedSequence");
        byte[] file = doc.SetScript(new("", script.Name, "Crystal", "Number", formula) { Ordinal = script.Ordinal });
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { 1, 2 }.Select(id => new Dictionary<string, object> { ["customer.customer_id"] = id }),
            subreports = new Dictionary<string, object[]> { ["/1"] = [] }
        });
        if (error == null) Assert.Contains(50.ToString("N2", System.Globalization.CultureInfo.CurrentCulture), (await PrintAsync(file, data)).Text);
        else Assert.Equal(error + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(file, data))).Message);
    }

    // A text shows the value that the formula had when its record was read.
    [Fact]
    public async Task ATextShowsAFormulaThatRunsWhileRecordsAreRead()
    {
        async Task<string> Text(string formula)
        {
            var doc = TextContentTests.Letter();
            doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", "WhileReadingRecords; " + formula)));
            var font = new ReportFont("Arial", 10, false, false, false, false);
            byte[] file = TextContentTests.Set(doc, "Letter", new TextContentParagraph([new("Rate ", font) { Color = "#000000" }, new("", font) { FieldKind = "Formula", Field = "@Rate", Color = "#000000" }]));
            var rows = new[] { 10, 0, 50 }.Select((limit, i) => new Dictionary<string, object> { ["customer.name"] = "N" + i, ["customer.credit_limit"] = limit, ["customer.tier"] = "Gold" });
            return (await PrintAsync(file, System.Text.Json.JsonSerializer.SerializeToElement(new { rows }))).Text;
        }
        string counted = await Text("NumberVar n; n := n + {customer.credit_limit}; n");
        Assert.Equal(["10", "10", "60"], System.Text.RegularExpressions.Regex.Matches(counted, @"Rate (\d+)").Select(m => m.Groups[1].Value));
        Assert.Equal("@Rate: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => Text("100 / {customer.credit_limit}"))).Message);
    }

    // A total in a text reads every record, as a placed one does.
    [Fact]
    public async Task ATextShowsTheTotalOfAFormula()
    {
        async Task<string> Total(string formula, string text, params int[] limits)
        {
            var doc = TextContentTests.Letter();
            doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", formula)));
            doc = Open(doc.InsertControl(new("", doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Report footer"), "Text", "Total", new(0, 0, 4000, 240), "Total " + text)));
            var rows = limits.Select((limit, i) => new Dictionary<string, object> { ["customer.name"] = "N" + i, ["customer.credit_limit"] = limit, ["customer.tier"] = "Gold" });
            string print = (await PrintAsync(doc.SaveDesign(new()), System.Text.Json.JsonSerializer.SerializeToElement(new { rows }))).Text;
            return System.Text.RegularExpressions.Regex.Match(print, @"Total (.*)").Groups[1].Value.Trim();
        }
        // The amounts 10 and 20 are 10 and 30 while records are read.
        const string running = "WhileReadingRecords; NumberVar n; n := n + {customer.credit_limit}; n";
        Assert.Equal("40", await Total(running, "{Sum of @Rate}", 10, 20));
        Assert.Equal("40", await Total(running, "{Sum of @Rate }", 10, 20));
        Assert.Equal("1", await Total("If StrCmp({customer.name}, \"n1\", 1) = 0 Then 1 Else 0", "{Sum of @Rate}", 10, 20));
        foreach (string stage in new[] { "", "WhileReadingRecords; " })
            Assert.Contains(Zero, (await Assert.ThrowsAsync<ArgumentException>(() => Total(stage + "100 / {customer.credit_limit}", "{Sum of @Rate}", 10, 0))).Message);
        // These words are no total.
        Assert.Equal("{Copy of @Rate}", await Total("WhileReadingRecords; 100 / {customer.credit_limit}", "{Copy of @Rate}", 10, 0));
    }

    // The words of a text with fields of its own are no fields.
    [Fact]
    public async Task ANameInTheWordsOfATextDoesNotRunItsFormula()
    {
        var doc = TextContentTests.Letter();
        doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", "WhileReadingRecords; 100 / {customer.credit_limit}")));
        var font = new ReportFont("Arial", 10, false, false, false, false);
        byte[] file = TextContentTests.Set(doc, "Letter", new TextContentParagraph([new("Type {@Rate} for ", font) { Color = "#FF0000" }, new("", font) { FieldKind = "Database", Field = "customer.name", Color = "#000000" }]));
        var rows = new[] { new Dictionary<string, object> { ["customer.name"] = "Ada", ["customer.credit_limit"] = 0, ["customer.tier"] = "Gold" } };
        Assert.Contains("Type {@Rate} for Ada", (await PrintAsync(file, System.Text.Json.JsonSerializer.SerializeToElement(new { rows }))).Text);
    }

    // Crystal calculates a hidden field too. A formula for its format does not change that.
    [Theory]
    [InlineData("Negative", "If {Crew.Low} < 0 Then crBracketed Else crLeadingMinus")]
    [InlineData("DecimalPlaces", "If {Crew.Low} < 0 Then 1 Else 2")]
    public async Task AHiddenDivisionWithAFormatFormulaStopsThePrint(string property, string formula)
    {
        var doc = Formula(New, "Number", "{Crew.Units} / {Crew.Low}");
        var field = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", field), [new("Suppress", "true"), new(property, Formula: formula, Syntax: "Crystal")])));
        Assert.Equal("@Answer on row 2: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc))).Message);
    }

    // The report engine still divides, and catches the processor's fault. Before, the formula engine's library had
    // taken over that fault, and a garbage collection after it could hang or end the process.
    [Fact]
    public async Task AFaultInTheReportEngineLeavesTheProcessIntact()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", "{Crew.Units} \\ {Crew.Low}")));
        object zero = 0;
        int caught = 0;
        for (int round = 0; round < 800; round++)
        {
            await Task.Yield();
            Below(round % 40, () => { try { _ = 5 / (int)zero; } catch (DivideByZeroException) { caught++; } });
            Below(round % 59, () => GC.Collect(0));
        }
        Assert.Equal(800, caught);

        static void Below(int depth, Action act)
        {
            object[] frame = [depth, act];
            if (depth == 0) act(); else Below(depth - 1, act);
            GC.KeepAlive(frame);
        }
    }

    // The report engine lacks Log, so the formula engine calculates this. That is no division.
    [Fact]
    public async Task AFunctionThatTheReportEngineLacksIsNoDivision() =>
        Assert.EndsWith("\n7.00", (await PrintAsync(Formula(New, "Number",
            "If Log({Crew.Units}) <> 0 Then 7 Else 1 / Sum({Crew.Low})", section: "Report footer"))).Text);

    [Theory]
    [InlineData("Sum({Crew.Units}) / (TotalPageCount - 1)")]
    [InlineData("If TotalPageCount = 1 Then Sum({Crew.Units}) / Sum({Crew.Low}) Else 7")]
    public async Task ATotalDividedAfterPaginationReportsTheFailingFormula(string formula)
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", formula, section: "Report footer")));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Fact, InvariantCulture]
    public async Task ATotalUsesTheFinalPageCountAndOnlyTheChosenBranch()
    {
        const string guarded = "If TotalPageCount > 1 Then Sum({Crew.Units}) / (TotalPageCount - 1) Else 7";
        var doc = Formula(New, "Number", guarded, section: "Report footer");
        Assert.EndsWith("\n7.00", (await PrintAsync(doc)).Text);
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(null, rows));
        Assert.Empty(printed.Warnings);
        using var pdf = PdfDocument.Open(printed.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        string expected = (80m * 63m / (pdf.NumberOfPages - 1)).ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(pdf.GetPage(pdf.NumberOfPages).GetWords(), word => word.Text == expected);
    }

    [Theory, InvariantCulture]
    [InlineData(false, "Sum({Crew.Units}) / (TotalPageCount - 1)")]
    [InlineData(true, "Sum({Crew.Units}) / (TotalPageCount - 1)")]
    [InlineData(false, "Select Sum({Crew.Low}) Case 0: 4 / Sum({Crew.Low}) Default: 3")]
    [InlineData(true, "Select Sum({Crew.Low}) Case 0: 4 / Sum({Crew.Low}) Default: 3")]
    public async Task ATotalSkipsAHiddenBand(bool label, string formula)
    {
        var doc = Formula(New, "Number", formula, section: "Report footer");
        int footer = Section(doc, "Report footer");
        if (label) doc = Open(doc.InsertControl(new("", footer, "Text", "Label", new(0, 0, 3000, 240), "Ends")));
        var hidden = Open(doc.SetObjectFormat(new(new("", Section: footer), [new("SectionSuppress", "true")])));
        var result = await PrintAsync(hidden);
        Assert.Equal((await PrintAsync(New)).Text, result.Text);
        Assert.Empty(result.Warnings);
        int index = doc.Layout.Sections[footer].Objects.Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        var suppressed = Open(doc.SetObjectFormat(new(new("", index), [new("Suppress", "true")])));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(suppressed));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountInAGrowingFieldCanUseALocalVariable()
    {
        var doc = Formula(New, "Number", "Local NumberVar p := TotalPageCount; Sum({Crew.Units}) / p", section: "Report footer");
        int index = doc.Layout.Sections[Section(doc, "Report footer")].Objects.Single().FormatIndex!.Value;
        var growing = Open(doc.SetObjectFormat(new(new("", index), [new("CanGrow", "true")])));
        var (text, warnings) = await PrintAsync(growing);
        Assert.Empty(warnings);
        Assert.EndsWith("63.00", text);
    }

    [Theory, InvariantCulture]
    [InlineData("Details")]
    [InlineData("Report footer")]
    public async Task ATotalWithPageCountHiddenBesideAVisibleLabelNeedsNoWarning(string section)
    {
        var doc = Formula(New, "Number", "Sum({Crew.Units}) / TotalPageCount", section: section);
        int band = Section(doc, section);
        doc = Open(doc.InsertControl(new("", band, "Text", "Label", new(0, 0, 3000, 240), "Ends")));
        int index = doc.Layout.Sections[band].Objects.Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        var hidden = Open(doc.SetObjectFormat(new(new("", index), [new("Suppress", "true")])));
        var (text, warnings) = await PrintAsync(hidden);
        Assert.Empty(warnings);
        Assert.Contains("Ends", text);
        Assert.DoesNotContain("63.00", text);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountInAGrowingFieldStillChecksItsDivisor()
    {
        var doc = Formula(New, "Number", "Sum({Crew.Units}) / (TotalPageCount - 1)", section: "Report footer");
        int index = doc.Layout.Sections[Section(doc, "Report footer")].Objects.Single().FormatIndex!.Value;
        var growing = Open(doc.SetObjectFormat(new(new("", index), [new("CanGrow", "true")])));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(growing));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Theory, InvariantCulture]
    [InlineData("Report header")]
    [InlineData("Details")]
    public async Task ATotalWithPageCountInAnOmittedSectionNeedsNoPlacement(string section)
    {
        var doc = Formula(New, "Number", "Sum({Crew.Units}) / (TotalPageCount - 1)", section: section);
        var hidden = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, section)), [new("SectionSuppress", "true")])));
        var (text, warnings) = await PrintAsync(hidden);
        Assert.Empty(warnings);
        Assert.DoesNotContain("∞", text);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountInAGrowingTextFieldKeepsItsValue()
    {
        var doc = Formula(New, "String", "\"Total \" & ToText(Sum({Crew.Units}), 2) & \" (\" & PageNofM & \")\"", section: "Report footer");
        int index = doc.Layout.Sections[Section(doc, "Report footer")].Objects.Single().FormatIndex!.Value;
        var growing = Open(doc.SetObjectFormat(new(new("", index), [new("CanGrow", "true")])));
        var (text, warnings) = await PrintAsync(growing);
        Assert.Empty(warnings);
        Assert.Contains("Total 63.00", text);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountHandlesAnEmptyInput()
    {
        var doc = Formula(New, "Number", "If Count({Crew.Units}) = 0 Then 7 Else Sum({Crew.Units}) / (TotalPageCount - 1)", section: "Report footer");
        var (text, warnings) = await PrintAsync(doc, rows: []);
        Assert.Empty(warnings);
        Assert.Equal("7.00", text);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountReadsAHelper()
    {
        var start = Open(New.SetScript(new("", "AllUnits", "Crystal", "Number", "Sum({Crew.Units})")));
        var doc = Formula(start, "Number", "{@AllUnits} / (TotalPageCount - 1)", section: "Report footer");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountInAnOmittedHeaderKeepsTheFootersPageCount()
    {
        var doc = Open(New.SetScript(new("", "Pages", "Crystal", "Number", "TotalPageCount")));
        doc = Place(doc, "Report footer", "PagesField", "@Pages", "Formula", 1200);
        doc = Formula(doc, "String", "\"Of \" & ToText({@Pages}, 0)", section: "Report header");
        doc = Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Report header")), [new("SectionSuppress", "true")])));
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(null, rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        var words = pdf.GetPage(pdf.NumberOfPages).GetWords().Select(w => w.Text);
        Assert.EndsWith($"{pdf.NumberOfPages}.00", string.Join(" ", words));
    }

    [Fact, InvariantCulture]
    public async Task ATotalWithPageCountHelperInAGrowingCaptionKeepsBothValues()
    {
        var doc = Open(New.SetScript(new("", "Pages", "Crystal", "Number", "TotalPageCount")));
        doc = Place(doc, "Report footer", "PagesField", "@Pages", "Formula", 1200);
        doc = Formula(doc, "String", "\"Of \" & ToText({@Pages}, 0)", section: "Report footer");
        int index = doc.Layout.Sections[Section(doc, "Report footer")].Objects.Single(o => o.Name == "AnswerField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", index), [new("CanGrow", "true")])));
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(null, rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        var words = pdf.GetPage(pdf.NumberOfPages).GetWords().Select(w => w.Text);
        Assert.EndsWith($"{pdf.NumberOfPages}.00 Of {pdf.NumberOfPages}", string.Join(" ", words));
    }

    [Theory, InvariantCulture]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATotalWithPageCountUsesTheFinalValueOfAPageCountHelper(bool placed)
    {
        var start = Open(New.SetScript(new("", "Pages", "Crystal", "Number", "TotalPageCount")));
        if (placed) start = Place(start, "Report footer", "PagesField", "@Pages", "Formula", 1200);
        var doc = Formula(start, "Number", "Sum({Crew.Units}) / ({@Pages} - 1)", section: "Report footer");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Equal("@Answer: " + Zero, error.Message);
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(null, rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        string expected = (80m * 63m / (pdf.NumberOfPages - 1)).ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(pdf.GetPage(pdf.NumberOfPages).GetWords(), word => word.Text == expected);
    }

    [Theory, InvariantCulture]
    [InlineData("Sum({Crew.Units}) / TotalPageCount")]
    [InlineData("Local NumberVar p := TotalPageCount; Sum({Crew.Units}) / p")]
    public async Task ATotalWithPageCountCanAlsoAppearInAPageBand(string expression)
    {
        var doc = Formula(New, "Number", expression, section: "Report footer");
        var both = Place(doc, "Page footer", "PageValue", "@Answer", "Formula", 6000);
        var (text, warnings) = await PrintAsync(both);
        Assert.Empty(warnings);
        Assert.EndsWith("63.00\n63.00", text);
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var result = await PrintedReport.RenderAsync(both.SaveDesign(new()), Data(null, rows));
        Assert.Empty(result.Warnings);
        using var pdf = PdfDocument.Open(result.Pdf);
        Assert.True(pdf.NumberOfPages > 1);
        string value = (80m * 63m / pdf.NumberOfPages).ToString("N2", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(pdf.NumberOfPages + 1, pdf.GetPages().SelectMany(p => p.GetWords()).Count(w => w.Text == value));
    }

    // The page count is known only when the pages are done.
    [Fact]
    public async Task APageCountDividesWhenThePagesAreDone()
    {
        var rows = Enumerable.Range(0, 80).SelectMany(_ => Rows()).ToArray();
        var (text, warnings) = await PrintAsync(Formula(New, "Number", "100 / (TotalPageCount - 1)", section: "Report footer"), rows: rows);
        Assert.Empty(warnings);
        Assert.DoesNotContain("∞", text);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", "100 / (TotalPageCount - 1)", section: "Report footer")));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    // Crystal rounds both operands of Mod and \ first, half away from zero, and x % y is x as a percentage of y.
    [Theory]
    [InlineData("If {Crew.Low} = 0 Then 0 Else {Crew.Units} / {Crew.Low}", "-1.00 0.00 4.00 -8.00 0.00 32.00")]
    // The value keeps the rounding of the amount as it is written: 1.005 is 1.01.
    [InlineData("Round({Crew.Units} + 0.005, 2) / 0.25", "4.04 8.04 16.04 32.04 64.04 128.04")]
    [InlineData("Round({Crew.Units} + 0.005, 2) / ({Crew.Low} + 2)", "1.01 1.01 1.34 8.01 8.01 10.67")]
    [InlineData("If {Crew.Name} In [\"ADA\", \"IRIS\"] Then Round({Crew.Units} + 0.005, 2) Else 0", "1.01 0.00 0.00 0.00 0.00 32.01")]
    [InlineData("{Crew.Units} % 4", "25.00 50.00 100.00 200.00 400.00 800.00")]
    [InlineData("{Crew.Units} Mod ({Crew.Low} + 2.5)", "1.00 2.00 0.00 0.00 1.00 0.00")]
    [InlineData("({Crew.Units} + 0.5) \\ ({Crew.Low} + 2.5)", "1.00 1.00 1.00 4.00 5.00 8.00")]
    public async Task ADivisionPrintsCrystalsValueForEachRecord(string formula, string expected)
    {
        var (text, warnings) = await PrintAsync(Formula(New, "Number", formula));
        Assert.Empty(warnings);
        Assert.Equal(expected.Split(' '), text.Split('\n').Select(line => line.Split(' ')[0]));
    }

    [Fact]
    public async Task ASelectionOrASuppressionThatDividesByZeroNamesTheRow()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Select(New, "{Crew.Units} / {Crew.Low} > 0")));
        Assert.Equal("Record selection on row 2: " + Zero, error.Message);
        Assert.Equal(36, Marked((await PrintAsync(Select(New, "{Crew.Low} <> 0 And {Crew.Units} / {Crew.Low} > 0"))).Text));
        var suppressed = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: "{Crew.Units} / {Crew.Low} > 0", Syntax: "Crystal")])));
        error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(suppressed));
        Assert.EndsWith(Zero, error.Message);
        Assert.Contains("on row 2", error.Message);
        // Units as a percentage of 40: only the last one is above 50.
        suppressed = Open(New.SetObjectFormat(new(new("", Section: Section(New, "Details")), [new("SectionSuppress", "false", Formula: "{Crew.Units} % 40 > 50", Syntax: "Crystal")])));
        Assert.Equal(31, Marked((await PrintAsync(suppressed)).Text));
    }

    [Theory]
    [InlineData("{Crew.Units} / {Crew.Low} > 0")]
    [InlineData("{Crew.Name} = {?Who} And {Crew.Units} / {Crew.Low} > 0")]
    public async Task ASubreportSelectionThatDividesByZeroNamesTheRow(string selection)
    {
        var child = Select(Parameter(New, new() { Name = "Who", Type = "String" }), selection);
        var doc = Place(Open(ReportDocument.CreateFromTable("Lead", [new("Who", TableColumnType.Text)])), "Details", "WhoField", "Lead.Who", null, 9000);
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 300, 11000, 1200)) { Report = child.SaveDesign(new()), ReportName = "Lines.rpt" }));
        if (selection.Contains("Who", StringComparison.Ordinal))
            doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Who", "Lead.Who", "Add")]));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc.SaveDesign(new()), System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["Lead.Who"] = "BEA" } }, subreports = new Dictionary<string, object?> { ["Lines"] = Rows() }
        })));
        Assert.EndsWith("ecord selection on row 2: " + Zero, error.Message);
    }

    // The records of an on-demand subreport count when someone opens it.
    [Fact]
    public async Task AnOnDemandSubreportDoesNotStopItsParent()
    {
        var doc = Place(Open(ReportDocument.CreateFromTable("Lead", [new("Who", TableColumnType.Text)])), "Details", "WhoField", "Lead.Who", null, 9000);
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 300, 11000, 1200))
            { Report = Select(New, "{Crew.Units} / {Crew.Low} > 0").SaveDesign(new()), ReportName = "Lines.rpt" }));
        var placement = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines");
        byte[] file = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["Lead.Who"] = "BEA" } }, subreports = new Dictionary<string, object?> { ["Lines"] = Rows() }
        });
        var link = Assert.Single((await RptStudio.Printing.PrintedReport.RenderAsync(file, data)).Links);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RptStudio.Printing.SubreportPreview.RenderAsync(file, data, [link.Target]));
        Assert.Equal("Record selection on row 2: " + Zero, error.Message);
    }

    [Theory, InvariantCulture]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACountComparedWithAFractionKeepsItsValueAfterRenaming(bool collision, bool divides)
    {
        var doc = Open(New.InsertRunningTotal(new("", "Rows", "Crew.Key", "Count")));
        if (collision) doc = Open(doc.SetScript(new("", "Rows", "Crystal", "Number", "{Crew.Low}")));
        string formula = divides ? "Select {#Rows} Case 5.6: 3 Default: 4 / Sum({Crew.Low})"
            : "Select {#Rows} Case 5.6: 4 / Sum({Crew.Low}) Default: 3";
        var footer = Formula(doc, "Number", formula, section: "Report footer");
        if (divides)
            Assert.Equal("@Answer: Division by zero.", (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(footer))).Message);
        else Assert.EndsWith("\n3.00", (await PrintAsync(footer)).Text);
    }

    // The running total Share is never zero. The formula Share is, on row 2.
    [Fact]
    public async Task ARunningTotalIsNotTheFormulaOfTheSameName()
    {
        var doc = Open(Open(New.InsertRunningTotal(new("", "Share", "Crew.Units", "Sum"))).SetScript(new("", "Share", "Crystal", "Number", "{Crew.Low}")));
        var (text, _) = await PrintAsync(Formula(doc, "Number", "RecordNumber / {#Share}"));
        Assert.Equal(["1.00", "0.67", "0.43", "0.27", "0.16", "0.10"], text.Split('\n').Select(line => line.Split(' ')[0]));
    }

    // One failure loses the results of the formulas before it too. The value in the footer is the one that failed.
    [Fact]
    public async Task AFormulaThatWorkedDoesNotHideTheOneThatFailed()
    {
        var doc = Place(Open(New.SetScript(new("", "Counter", "Crystal", "Number", "WhilePrintingRecords; RecordNumber"))), "Details", "CounterField", "@Counter", "Formula", 9000);
        doc = Formula(doc, "Number", "WhilePrintingRecords; 1 / (RecordNumber - 6)", section: "Report footer");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Contains(Zero, error.Message);
    }

    // The value in the header worked. The condition of an object calls the same formula and fails on row 2.
    [Fact]
    public async Task AValueThatWorkedIsNotTheFailureOfACondition()
    {
        var doc = Open(New.SetScript(new("", "Ratio", "Crystal", "Number", "WhilePrintingRecords; 1 / (RecordNumber - 2)")));
        doc = Formula(doc, "Number", "WhilePrintingRecords; {@Ratio} * 8", section: "Report header");
        int key = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", key), [new("Suppress", "false", Formula: "WhilePrintingRecords; {@Ratio} > 5", Syntax: "Crystal")])));
        Assert.Contains((await PrintAsync(doc)).Warnings, w => w.Contains(Zero, StringComparison.Ordinal));
    }

    // A detail field shows the page header's later run of the formula that both call. Its own first run is the one that fails.
    [Fact]
    public async Task AValueThatTheHeaderRunsAgainStillStopsThePrint()
    {
        var doc = Open(New.SetScript(new("", "Share", "Crystal", "Number", "WhilePrintingRecords; Shared NumberVar n; n := n + 1; 6 / (n - 1)")));
        doc = Place(Open(doc.SetScript(new("", "Top", "Crystal", "Number", "WhilePrintingRecords; {@Share}"))), "Page header", "TopField", "@Top", "Formula", 6000);
        doc = Formula(doc, "Number", "WhilePrintingRecords; {@Share}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc));
        Assert.Equal("@Share: " + Zero, error.Message);
    }

    // The failed condition loses the divisor that the header set. That does not make the footer's value a division by zero.
    [Fact]
    public async Task AVariableLostWithAFailedConditionIsNotADivisionByZero()
    {
        var doc = Place(Open(New.SetScript(new("", "Setup", "Crystal", "Number", "WhilePrintingRecords; Shared NumberVar share := 2; share"))),
            "Report header", "SetupField", "@Setup", "Formula", 6000);
        doc = Formula(doc, "Number", "WhilePrintingRecords; Shared NumberVar share; 1 / share", section: "Report footer");
        int key = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", key), [new("Suppress", "false", Formula: "WhilePrintingRecords; 1 / (RecordNumber - 2) > 5", Syntax: "Crystal")])));
        // More records than one request holds.
        var print = await PrintAsync(doc, rows: Rows(Enumerable.Repeat("Ada", 600)));
        Assert.Contains(print.Warnings, w => w.Contains(Zero, StringComparison.Ordinal));
    }

    // The condition of an object fails on row 2, and the value in the footer does not.
    [Fact]
    public async Task AFailedConditionIsNotTheFailureOfAValue()
    {
        var doc = Open(New.SetScript(new("", "Ratio", "Crystal", "Number", "WhilePrintingRecords; 1 / (RecordNumber - 2)")));
        doc = Formula(doc, "Number", "WhilePrintingRecords; {@Ratio} * 8", section: "Report footer");
        int key = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", key), [new("Suppress", "false", Formula: "WhilePrintingRecords; {@Ratio} > 5", Syntax: "Crystal")])));
        Assert.Contains((await PrintAsync(doc)).Warnings, w => w.Contains(Zero, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("4 / Count({Crew.Key})")]
    [InlineData("If Count({Crew.Key}) = 0 Then 4 / Count({Crew.Key}) Else 3")]
    [InlineData("Select Count({Crew.Key}) Case 0: 4 / Count({Crew.Key}) Default: 3")]
    public async Task AnEmptyReportCanStillDivideByAZeroCount(string formula)
    {
        var doc = Formula(New, "Number", formula, section: "Report footer");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: []));
        Assert.Equal("@Answer: " + Zero, error.Message);
    }

    [Theory]
    [InlineData("4 / Sum({Crew.Low})", "")]
    [InlineData("If Count({Crew.Key}) = 0 Then 4 / Sum({Crew.Low}) Else 3", "")]
    [InlineData("Select Count({Crew.Key}) Case 0: 4 / Sum({Crew.Low}) Default: 3", "")]
    [InlineData("Select Count({Crew.Key}) Case 1: 4 / Sum({Crew.Low}) Default: 3", "3.00")]
    [InlineData("Select Count({Crew.Key}) Case 1: 4 / Count({Crew.Key}) Default: 3", "3.00")]
    [InlineData("If IsNull(Sum({Crew.Low})) Then 7 Else 4 / Sum({Crew.Low})", "7.00")]
    public async Task AnEmptySumHasNoValueWhenUsedAsADivisor(string formula, string expected)
    {
        var doc = Formula(New, "Number", formula, section: "Report footer");
        var result = await PrintAsync(doc, rows: []);
        Assert.Empty(result.Warnings);
        Assert.Equal(expected, result.Text);
    }

    // No record supplies an amount. A constant division still runs.
    [Fact]
    public async Task AReportWithoutRecordsHasNoAmountToDivideBy()
    {
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "Number", "5 / (3 - 3)", section: "Report header"), rows: []));
        Assert.Equal("@Answer: " + Zero, error.Message);
        foreach (string formula in new[] { "{Crew.Units} / {Crew.Low}", "Sum({Crew.Units}) / Sum({Crew.Low})",
            "Select Count({Crew.Key}) Case 0: 4 / Sum({Crew.Low}) Default: 3",
            "Select Count({Crew.Key}) Case 1: 4 / Count({Crew.Key}) Default: 3" })
            Assert.DoesNotContain("∞", (await PrintAsync(Formula(New, "Number", formula, section: "Report footer"), rows: [])).Text);
    }

    // The option Default Values for Nulls takes a null amount as zero, and the formula goes on to divide.
    [Fact]
    public async Task ANullAmountThatCountsAsZeroIsDivided()
    {
        var rows = Rows().Select(row => new Dictionary<string, object?>(row) { ["Crew.Units"] = null });
        var doc = Place(Open(New.SetScript(new("", "Answer", "Crystal", "Number", "{Crew.Units} / (Sum({Crew.Low}) - Sum({Crew.Low}))") { DefaultValuesForNulls = true })),
            "Details", "AnswerField", "@Answer", "Formula", 6000);
        Assert.Equal("@Answer: " + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc, rows: rows))).Message);
    }

    // A null amount ends the formula before it divides.
    [Theory]
    [InlineData("{Crew.Units} / Sum({Crew.Low})")]
    [InlineData("{Crew.Units} / {Crew.Low}")]
    public async Task ANullAmountIsNotDivided(string formula)
    {
        var rows = Rows().Select(row => new Dictionary<string, object?>(row) { ["Crew.Units"] = null });
        Assert.Equal(63, Marked((await PrintAsync(Formula(New, "Number", formula), rows: rows)).Text));
    }

    // A subreport divides by its own parameter, whatever the main report's parameter of that name holds.
    [Theory]
    [InlineData(2, null)]
    [InlineData(0, "Subreport Lines.rpt: @Answer: ")]
    public async Task ASubreportDividesByItsOwnParameter(int rate, string? error)
    {
        var child = Formula(Parameter(New, new() { Name = "Rate", Type = "Number" }), "Number", "{Crew.Units} / {?Rate}");
        if (rate != 0) child = Open(child.SetObjectFormat(new(new("", Section: Section(child, "Details")), [new("SectionSuppress", "false", Formula: "{Crew.Units} / {?Rate} > 5", Syntax: "Crystal")])));
        var doc = Place(Open(ReportDocument.CreateFromTable("Lead", [new("Share", TableColumnType.Number)])), "Details", "ShareField", "Lead.Share", null, 9000);
        doc = Parameter(doc, new() { Name = "Rate", Type = "Number" });
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Subreport", "Lines", new(0, 300, 11000, 1200)) { Report = child.SaveDesign(new()), ReportName = "Lines.rpt" }));
        doc = Open(doc.SetSubreportLinks([new(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id, "Rate", "Lead.Share", "Add")]));
        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object?> { ["Lead.Share"] = rate } }, parameters = new { Rate = 0 },
            subreports = new Dictionary<string, object?> { ["Lines"] = Rows() }
        });
        if (error != null) Assert.Equal(error + Zero, (await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(doc.SaveDesign(new()), data))).Message);
        else Assert.Equal(15, Marked((await PrintAsync(doc.SaveDesign(new()), data)).Text));
    }

    // Each formula with a value of its own takes a column of the two million cells. One that nothing reads takes none.
    [Fact]
    public void AnUnusedFormulaIsNotCalculated()
    {
        var doc = Formula(New, "String", "If {Crew.Name} In [\"ADA\"] Then \"YES\" Else \"NO\"");
        foreach (var (name, text) in new[] { ("Unused", "{Crew.Name} In [\"ADA\"]"), ("Ratio", "{Crew.Units} / {Crew.Low}"), ("Inner", "{Crew.Name} < \"BEA\"") })
            doc = Open(doc.SetScript(new("", name, "Crystal", name == "Ratio" ? "Number" : "Boolean", text)));
        // The converter gets no expression of this one, so the formula engine would calculate it.
        doc = Open(doc.SetScript(new("", "Long", "Basic", "String", "Formula = {Crew.Name}" + string.Concat(Enumerable.Repeat("\nIf {Crew.Units} > 0 Then Formula = \"x\" & Formula", 16)))));
        doc = Place(Open(doc.SetScript(new("", "Shown", "Crystal", "Boolean", "RecordNumber > 0 And {@Inner}"))), "Details", "ShownField", "@Shown", "Formula", 3000);
        byte[] file = doc.SaveDesign(new());
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(new MemoryStream(file)).Report!;
        var names = RptStudio.Printing.PrintScripts.Configure(report, ReportDocument.OpenForPrint(file), false)[report];
        Assert.Equal(["Answer", "Inner"], names.Order());
        Assert.Empty(names.Divided);
    }

    // A running total skips the failed operand and says so, as it does for any formula that fails.
    [Fact]
    public async Task ARunningTotalOverAFailedDivisionWarns()
    {
        var doc = Open(New.SetScript(new("", "Ratio", "Crystal", "Number", "{Crew.Units} / {Crew.Low}")));
        doc = Place(Open(doc.InsertRunningTotal(new("", "Total", "@Ratio", "Sum"))), "Report footer", "TotalField", "#Total", "Running total", 0);
        var (text, warnings) = await PrintAsync(doc);
        Assert.StartsWith("#Total: print preview cannot compute this running total", Assert.Single(warnings));
        Assert.DoesNotContain("∞", text);
    }

    // Units are 1, 2, 4, 8, 16, 32. A position after the end gives an empty text.
    [Theory]
    [InlineData("Mid(\"abcdef\", {Crew.Units})", "[abcdef] [bcdef] [def] [] [] []")]
    [InlineData("Mid(\"abcdef\", {Crew.Units}, {Crew.Low} + 1)", "[] [b] [de] [] [] []")]
    [InlineData("Mid({Crew.Key}, Len({Crew.Key}))", "[0] [1] [2] [3] [4] [5]")]
    [InlineData("Mid(\"a-bc\", InStr(\"a-bc\", \"-\") + 1)", "[bc] [bc] [bc] [bc] [bc] [bc]")]
    [InlineData("Left(\"abcdef\", {Crew.Low} + 1)", "[] [a] [ab] [] [a] [ab]")]
    [InlineData("Right(\"abcdef\", {Crew.Low} + 1)", "[] [f] [ef] [] [f] [ef]")]
    [InlineData("ToText(InStr({Crew.Units}, \"abcabc\", \"a\"), 0)", "[1] [4] [4] [0] [0] [0]")]
    [InlineData("ToText(InStr(\"abcABC\", \"C\", 1), 0)", "[3] [3] [3] [3] [3] [3]")]
    [InlineData("ToText(InStr(1, \"abcABC\", \"C\"), 0)", "[6] [6] [6] [6] [6] [6]")]
    [InlineData("ToText(InStrRev(\"abcabc\", \"a\", {Crew.Units}), 0)", "[1] [1] [4] [4] [4] [4]")]
    [InlineData("ToText(InStrRev(\"abcabc\", \"a\", -1), 0)", "[4] [4] [4] [4] [4] [4]")]
    public async Task AComputedPositionCutsTheSameTextInBothSyntaxes(string call, string expected)
    {
        string text = $"\"[\" + {call} + \"]\"";
        foreach (var (syntax, formula) in new[] { ("Crystal", text), ("Basic", "Formula = " + text) })
        {
            var print = await PrintAsync(Formula(New, "String", formula, syntax));
            Assert.Empty(print.Warnings);
            Assert.Equal((syntax, expected), (syntax, string.Join(' ', print.Text.Split('\n').Select(line => line.Split(' ')[0]))));
        }
    }

    [Theory]
    [InlineData("Mid(\"abcdef\", {Crew.Units} - 2, 2)", Start)]
    [InlineData("Mid(\"abcdef\", {Crew.Units} / 2)", Start)]
    [InlineData("Mid(\"abcdef\", 0, 2)", Start)]
    [InlineData("Mid(\"abcdef\", {Crew.Units}, {Crew.Low})", Length)]
    [InlineData("Left(\"abcdef\", {Crew.Low})", Length)]
    [InlineData("Left(\"abcdef\", {Crew.Units} / 2)", Length)]
    [InlineData("Right(\"abcdef\", {Crew.Low})", Length)]
    [InlineData("ToText(InStr({Crew.Low}, \"abcabc\", \"a\"), 0)", Start)]
    public async Task APositionThatCrystalRefusesNamesTheFormula(string call, string message)
    {
        foreach (var (syntax, formula) in new[] { ("Crystal", call), ("Basic", "Formula = " + call) })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => PrintAsync(Formula(New, "String", formula, syntax)));
            Assert.Equal($"@Answer on row 1: {message}", error.Message);
        }
    }
}
