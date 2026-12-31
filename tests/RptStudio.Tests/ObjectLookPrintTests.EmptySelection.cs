using System.Data;
using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed partial class ObjectLookPrintTests
{
    public static TheoryData<string, bool> EmptySelections()
    {
        var data = new TheoryData<string, bool>();
        foreach (var section in new[] { "Report header", "Page header", "Page footer", "Report footer" })
        {
            data.Add(section, false);
            data.Add(section, true);
        }
        return data;
    }

    private static ReportDocument EmptyBand(string section, bool groups, params PropertyEdit[] edits)
    {
        var doc = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", edits);
        if (!groups) return CrewReport.Select(doc, "{sales.amount} < 0");
        doc = CrewReport.Open(doc.InsertGroup(new("", "sales.city", "Ascending")));
        return CrewReport.Select(doc, "Sum({sales.amount}, {sales.city}) < 0", "Group selection");
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionLeavesARecordDependentSideOff(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, Formula("BottomLine", "If {sales.amount} > 2 Then crSingleLine Else crNoLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Empty(Inks(pdf));
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionKeepsAConstantDisplayAndFill(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, Formula("DisplayString", "\"<all>\""), Formula("BackColor", "crYellow"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Equal("<all>", Assert.Single(Lines(pdf)).Text);
        Assert.Equal("FFFF00", Assert.Single(Inks(pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionUsesTheStoredColorWhenTheRecordIsMissing(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BackColor", "#FF0000"));
        doc = Format(doc, "Heading", Formula("BackColor", "If {sales.amount} > 0 Then crYellow Else crBlue"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Equal("FF0000", Assert.Single(Inks(pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionAppliesAParameterAndKeepsQuotes(string section, bool groups)
    {
        var doc = CrewReport.Parameter(EmptyBand(section, groups), new() { Name = "Label", Type = "String" });
        doc = Format(doc, "Heading", Formula("DisplayString", "\"[\" + {?Label} + \"]\""),
            Formula("BackColor", "If Length({?Label}) > 0 Then crBlue Else crRed"));
        var data = JsonSerializer.SerializeToElement(new
        {
            parameters = new { Label = "A\"B" },
            rows = new[] { new Dictionary<string, object> { ["sales.city"] = "R1", ["sales.amount"] = 1 } }
        });
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data);
        Assert.Empty(print.Warnings);
        Assert.Equal("[A\"B]", Assert.Single(Lines(print.Pdf)).Text);
        Assert.Equal("0000FF", Assert.Single(Inks(print.Pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionWithAConstantNoLineOverridesTheStoredSide(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BottomLine", "1"));
        doc = Format(doc, "Heading", Formula("BottomLine", "crNoLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Inks(pdf));
    }

    [Theory]
    [InlineData("Report header", "first", "0000FF")]
    [InlineData("Page header", "first", "0000FF")]
    [InlineData("Page footer", "last", "FFFF00")]
    [InlineData("Report footer", "last", "FFFF00")]
    public async Task SelectionWithRecordsKeepsTheSelectedBandValues(string section, string word, string fill)
    {
        var doc = CrewReport.Place(FramedParent.Value, section, "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", Formula("DisplayString", "If {sales.amount} = 2 Then \"first\" Else \"last\""),
            Formula("BackColor", "If {sales.amount} = 3 Then crYellow Else crBlue"),
            Formula("BottomLine", "If {sales.amount} = 2 Then crSingleLine Else crNoLine"));
        doc = CrewReport.Select(doc, "{sales.amount} In 2 To 3");
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Contains(Lines(pdf), l => l.Text == word);
        Assert.Equal(fill, Assert.Single(Inks(pdf), i => i.Fill != null).Fill);
        Assert.Equal(word == "first" ? 1 : 0, Inks(pdf).Count(i => i.Stroke != null));
    }

    [Theory]
    [InlineData("Record selection", true)]
    [InlineData("Saved data selection", false)]
    [InlineData("Saved data selection", true)]
    public async Task EmptySelectionAppliesColorsWhenNullsConvertToDefaults(string kind, bool convert)
    {
        var doc = CrewReport.Place(FramedParent.Value, "Report header", "Heading", "sales.city", null, 0);
        doc = Format(doc, "Heading", Formula("DisplayString", "\"Title\""), Formula("FontColor", "crRed"),
            Formula("BottomLine", "crSingleLine"), Formula("BorderColor", "crBlue"), Formula("BackColor", "crYellow"));
        doc = CrewReport.Select(doc, "{sales.amount} < 0", kind);
        var file = doc.SaveDesign(new());
        if (convert) file = ConvertDatabaseNulls(file);
        var data = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["sales.city"] = "R1", ["sales.amount"] = 1 } }
        });
        var print = await PrintedReport.RenderAsync(file, data, applySavedSelection: true);
        Assert.Empty(print.Warnings);
        Assert.Equal("Title", Assert.Single(Lines(print.Pdf)).Text);
        var ink = Inks(print.Pdf);
        Assert.Contains(ink, i => i.Fill == "FFFF00");
        Assert.Contains(ink, i => i.Stroke == "0000FF");
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(print.Pdf);
        Assert.All(pdf.GetPage(1).Letters, l => Assert.Equal((1d, 0d, 0d), l.Color.ToRGBValues()));
    }

    [Theory]
    [InlineData("Select Count({Crew.Key}) Case Is < 6.4: 4 / Sum({Crew.Low}) Default: 3")]
    [InlineData("If Count({Crew.Key}) < 6.4 Then 4 / Sum({Crew.Low}) Else 3")]
    public async Task DatabaseNullConversionKeepsAnEmptySumDistinctFromAZeroTotal(string formula)
    {
        var doc = CrewReport.Formula(CrewReport.New, "Number", formula, section: "Report footer");
        var file = ConvertDatabaseNulls(doc.SaveDesign(new()));
        Assert.Empty((await CrewReport.PrintAsync(file, CrewReport.Data(rows: []))).Text);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => CrewReport.PrintAsync(file, CrewReport.Data()));
        Assert.Equal("@Answer: Division by zero.", error.Message);
    }

    private static byte[] ConvertDatabaseNulls(byte[] file) =>
        NativeReportFixture.ReplaceContents(file, "", stored =>
        {
            var payload = ContentsCodec.Decode(stored);
            var options = TslvReader.ReadAll(payload).First(r => r.Tag == 352);
            Assert.Equal(0, options.Data[4]);
            payload[options.StreamOffset + 8 + 4] ^= 1;
            return ContentsCodec.Encode(payload, stored);
        });

    [Fact]
    public async Task EmptySelectionKeepsTheDisplayStringOfAStandalonePageFooter()
    {
        var doc = CrewReport.Open(FramedParent.Value.SetScript(new("", "Fixed", "Crystal", "Number", "12")));
        doc = CrewReport.Place(doc, "Page footer", "Heading", "@Fixed", "Formula", 0);
        doc = Format(doc, "Heading", Formula("DisplayString", "\"fixed\""));
        doc = CrewReport.Open(doc.InsertGroup(new("", "sales.city", "Ascending")));
        doc = CrewReport.Select(doc, "Sum({sales.amount}, {sales.city}) < 0", "Group selection");
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Equal("fixed", Assert.Single(Lines(pdf)).Text);
    }

    [Fact]
    public async Task SelectionWithRecordsKeepsAnExistingHighlight()
    {
        var doc = CrewReport.Place(FramedParent.Value, "Report header", "Heading", "sales.amount", null, 0);
        doc = CrewReport.Select(Format(doc, "Heading", Formula("BackColor", "crYellow")), "{sales.amount} > 0");
        using var stream = new MemoryStream(doc.SaveDesign(new()));
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(stream).Report!;
        report.RecordSelectionFormula = doc.Layout.Selections.Record;
        var field = report.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Heading");
        field.Format = field.Format with { Conditions = [new(ConditionalOperator.GreaterThan, 0, null, "#0000FF")] };
        var originals = new Dictionary<DataRow, JsonElement>();
        var data = PrintData.Read(JsonSerializer.SerializeToElement(new[] {
            new Dictionary<string, object> { ["sales.city"] = "R1", ["sales.amount"] = 1 }
        }), report, originals);
        var clock = PrintClock.Read();
        var plan = PrintConditionalFormats.Apply(report, doc.Layout, data, originals, clock);
        var printed = await ModelPrinter.RenderAsync(report, data, new HashSet<string>(), plan, clock, doc.Layout);
        Assert.Empty(printed.Warnings);
        Assert.Contains(Inks(printed.Pdf), i => i.Fill == "0000FF");
    }

    [Fact]
    public void SelectionWithRecordsKeepsRoomForTheFinalFormatColumn()
    {
        var doc = CrewReport.Place(FramedParent.Value, "Report header", "Heading", "sales.city", null, 0);
        doc = CrewReport.Select(Format(doc, "Heading", Formula("BackColor", "crYellow")), "{sales.amount} > 0");
        using var stream = new MemoryStream(doc.SaveDesign(new()));
        var report = Majorsilence.Crystal.Parser.RptParser.Parse(stream).Report!;
        report.RecordSelectionFormula = doc.Layout.Selections.Record;
        Assert.NotEmpty(report.RecordSelectionFormula);
        using var rows = new DataTable();
        rows.Columns.Add("sales.city", typeof(string));
        rows.Columns.Add("sales.amount", typeof(double));
        const int count = 10000;
        while (rows.Columns.Count < PrintData.MaxCells / count - 1) rows.Columns.Add();
        for (int i = 0; i < count; i++) rows.Rows.Add("One", 1d);
        var data = new Majorsilence.Crystal.Runtime.RuntimeOverrides { Data = rows };
        PrintConditionalFormats.Apply(report, doc.Layout, data, null, PrintClock.Read());
        Assert.Equal(0, PrintData.AvailableCells(data));
        Assert.Equal("#FFFF00", rows.Rows[count - 1][rows.Columns.Count - 1]);
    }

    [Fact]
    public async Task EmptySelectionWithOnlyAColorAndNullConversion()
    {
        var doc = EmptyBand("Report header", false, Formula("BackColor", "crYellow"));
        var (pdf, warnings) = await PrintFramed(ReportDocument.Open(ConvertDatabaseNulls(doc.SaveDesign(new()))));
        Assert.Empty(warnings);
        Assert.Equal("FFFF00", Assert.Single(Inks(pdf)).Fill);
    }

    [Theory]
    [MemberData(nameof(EmptySelections))]
    public async Task EmptySelectionAppliesAConstantSideAndItsChosenColor(string section, bool groups)
    {
        var doc = EmptyBand(section, groups, new PropertyEdit("BorderColor", "#FF0000"), Formula("BottomLine", "crSingleLine"));
        var (pdf, warnings) = await PrintFramed(doc);
        Assert.Empty(warnings);
        Assert.Empty(Lines(pdf));
        Assert.Equal("FF0000", Assert.Single(Inks(pdf)).Stroke);
    }
}
