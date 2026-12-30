using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// A formatting formula has the value that the same formula has in a field at the same place. One that read a summary did
// nothing in Details, and one that called a formula with Previous or Next took the neighbor from the order of the data.
[InvariantCulture]
public sealed class FormatFormulaTests
{
    private static readonly Dictionary<string, object>[] Ledger = new[] { ("South", 30), ("South", 5), ("West", 20), ("North", -50), ("North", 80), ("East", 7) }
        .Select((row, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.region"] = row.Item1, ["ledger.amount"] = row.Item2, ["ledger.zone"] = row.Item1 is "South" or "West" ? "B" : "A" }).ToArray();

    // Printed order of the ids: East 6, North 4 and 5, South 1 and 2, West 3, with the amounts 7, -50, 80, 30, 5 and 20.
    // The sums are 7, 30, 35 and 20, and 92 for all. The running totals are 7, -43, 37, 67, 72 and 92.
    private static readonly Lazy<ReportDocument> Grouped = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(Open(doc.InsertGroup(new("", "ledger.region", "Ascending"))).InsertRunningTotal(new("", "Run", "ledger.amount", "Sum")));
        foreach (var (name, type, text) in new[] {
            ("Total", "Number", "Sum({ledger.amount}, {ledger.region})"), ("Large", "Boolean", "{@Total} > 25"), ("Share", "Number", "100 * {ledger.amount} / {@Total}"),
            ("Before", "Number", "Previous({ledger.id})"), ("Again", "Number", "{@Before}"), ("Twice", "Number", "{ledger.id} * 2"), ("Place", "Number", "GroupNumber"),
            ("Up", "Boolean", "Not PreviousIsNull({ledger.amount}) And {ledger.amount} > Previous({ledger.amount})"),
            ("Down", "Boolean", "Not NextIsNull({ledger.amount}) And {ledger.amount} > Next({ledger.amount})"),
            ("First", "Boolean", "OnFirstRecord"), ("Last", "Boolean", "OnLastRecord"), ("Number", "Number", "RecordNumber") })
            doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        return doc;
    });

    // The regions in zones, which keep the printed order: zone A has 6, 4 and 5 with the sum 37, and zone B 1, 2 and 3 with 55.
    private static readonly Lazy<ReportDocument> Zoned = new(() =>
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number), new("zone", TableColumnType.Text)]));
        doc = Open(Open(doc.InsertGroup(new("", "ledger.zone", "Ascending"))).InsertGroup(new("", "ledger.region", "Ascending")));
        Assert.Equal(["ledger.zone", "ledger.region"], doc.Layout.Groups.Select(g => g.Field));
        doc = Open(Open(doc.SetScript(new("", "Place", "Crystal", "Number", "GroupNumber"))).SetScript(new("", "Before", "Crystal", "Number", "Previous({ledger.id})")));
        return Open(doc.SetScript(new("", "Zone", "Crystal", "Number", "Sum({ledger.amount}, {ledger.zone})")));
    });

    private const int Step = 1250;
    private static readonly (string Property, string Yes, string No)[] Properties =
    [
        ("FontColor", "crRed", "crBlack"), ("Suppress", "", ""), ("DisplayString", "\"yes\"", "\"no\""), ("FontStyle", "crBold", "crRegular"),
        ("DecimalPlaces", "3", "0"), ("FontSize", "14", "8"), ("FontName", "\"Courier New\"", "\"Arial\"")
    ];

    private static string Rule(string condition, string yes, string no, bool basic = false) =>
        yes == "" ? basic ? "formula = " + condition : condition
        : basic ? $"If {condition} Then\nformula = {yes}\nElse\nformula = {no}\nEnd If" : Split(condition) is var (before, last) ? $"{before}If {last} Then {yes} Else {no}" : "";

    // What stands before the last semicolon goes before the If.
    private static (string Before, string Last) Split(string condition) =>
        condition.LastIndexOf(';') is >= 0 and var at ? (condition[..(at + 1)] + " ", condition[(at + 1)..].Trim()) : ("", condition);

    private static ReportDocument Format(ReportDocument doc, string name, string property, string rule, bool basic = false)
    {
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value;
        return Open(doc.SetObjectFormat(new(new("", at), [new(property, Formula: rule, Syntax: basic ? "Basic" : "Crystal")])));
    }

    private static ReportDocument FormatSection(ReportDocument doc, string section, string property, string rule) =>
        Open(doc.SetObjectFormat(new(new("", Section: Section(doc, section)), [new(property, Formula: rule, Syntax: "Crystal")])));

    // The id of each record at the left, and beside it one time for each property.
    private static ReportDocument Marked(ReportDocument doc, string section, string condition, bool basic = false, string binding = "ledger.id", string? kind = null)
    {
        doc = Open(doc.InsertControl(new("", Section(doc, section), "Field", "Id", new(1500, 0, Step - 50, 240)) { Binding = "ledger.id" }));
        for (int i = 0; i < Properties.Length; i++)
        {
            var (property, yes, no) = Properties[i];
            doc = Open(doc.InsertControl(new("", Section(doc, section), "Field", property, new(1500 + Step * (i + 1), 0, Step - 50, 300)) { Binding = binding, BindingKind = kind }));
            doc = Format(doc, property, property, Rule(condition, yes, no, basic), basic);
        }
        return doc;
    }

    private static async Task<PrintedReport> Print(ReportDocument doc, bool child = false)
    {
        if (!child) return await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Ledger }));
        var main = Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 12000, 6000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
        return await PrintedReport.RenderAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Ledger } }));
    }

    private static bool Red(Word word) => word.Letters[0].Color.ToRGBValues() is var (r, g, b) && r > 0.9 && g < 0.1 && b < 0.1;

    // The word of each property beside the id of its record, in the printed order. The words of a large font stand lower.
    private static List<(string Id, Dictionary<string, Word> Words)> Records(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var records = new List<(string, Dictionary<string, Word>)>();
        foreach (var page in document.GetPages())
        {
            var words = page.GetWords().Where(w => w.Text is "yes" or "no" || char.IsDigit(w.Text[0])).ToArray();
            if (words.Length == 0) continue;
            // Numbers stand at the right of their box and texts at the left.
            double right = words.Min(w => w.BoundingBox.Right), start = right - (Step - 50) / 20d;
            foreach (var id in words.Where(w => w.BoundingBox.Right < right + 2).OrderByDescending(w => w.Letters[0].StartBaseLine.Y))
                records.Add((id.Text.Split('.')[0], words.Where(w => w != id && Math.Abs(w.Letters[0].StartBaseLine.Y - id.Letters[0].StartBaseLine.Y) < 7)
                    .ToDictionary(w => Properties[(int)((w.BoundingBox.Left + w.BoundingBox.Right) / 2 - start) * 20 / Step - 1].Property)));
        }
        return records;
    }

    // The ids of the records that each property marks.
    private static Dictionary<string, string> Marks(byte[] pdf)
    {
        var records = Records(pdf);
        return Properties.ToDictionary(p => p.Property, p => string.Join(" ", records.Where(record => record.Words.GetValueOrDefault(p.Property) is var word && p.Property switch
        {
            "Suppress" => word == null,
            "FontColor" => Red(word!),
            "DisplayString" => word!.Text == "yes",
            "FontStyle" => word!.Letters[0].FontName!.Contains("Bold", StringComparison.Ordinal),
            "DecimalPlaces" => word!.Text.EndsWith(".000", StringComparison.Ordinal),
            "FontSize" => word!.Letters[0].PointSize > 11,
            _ => word!.Letters[0].FontName!.Contains("Mono", StringComparison.Ordinal) || word.Letters[0].FontName!.Contains("Courier", StringComparison.Ordinal)
        }).Select(record => record.Id)));
    }

    private static void Same(string expected, byte[] pdf)
    {
        var marks = Marks(pdf);
        Assert.Equal(string.Join("\n", Properties.Select(p => p.Property + ": " + expected)), string.Join("\n", Properties.Select(p => p.Property + ": " + marks[p.Property])));
    }

    [Theory]
    [InlineData("{ledger.amount} > Average({ledger.amount})", "5 1 3")]
    [InlineData("{ledger.amount} > Median({ledger.amount})", "5 1 3")]
    [InlineData("{ledger.amount} > StdDev({ledger.amount})", "5")]
    [InlineData("{ledger.amount} > NthLargest(2, {ledger.amount})", "5")]
    [InlineData("PercentOfSum({ledger.amount}, {ledger.region}) > 35", "1 2")]
    [InlineData("Sum({ledger.amount}, {ledger.region}) > 25", "4 5 1 2")]
    [InlineData("{@Total} > 25", "4 5 1 2")]
    [InlineData("{@Large}", "4 5 1 2")]
    [InlineData("{@Share} > 90", "6 5 3")]
    [InlineData("{ledger.amount} = Maximum({ledger.amount}, {ledger.region})", "6 5 1 3")]
    [InlineData("{ledger.region} = Minimum({ledger.region})", "6")]
    [InlineData("{@Twice} > Average({@Twice})", "6 4 5")]
    [InlineData("{#Run} > 40", "1 2 3")]
    [InlineData("{@Before} > 3", "4 5 1")]
    [InlineData("{@Again} > 3", "4 5 1")]
    [InlineData("{@Up}", "5 3")]
    [InlineData("{@Down}", "6 5 1")]
    [InlineData("{@First}", "6")]
    [InlineData("{@Last}", "3")]
    [InlineData("{@Number} > 4", "2 3")]
    [InlineData("{@Place} = 2", "4 5")]
    [InlineData("Previous({ledger.id}) > 3", "4 5 1")]
    [InlineData("RecordNumber Mod 2 = 0", "4 1 3")]
    [InlineData("GroupNumber = 2", "4 5")]
    [InlineData("Not OnFirstRecord And Previous({ledger.id}) > 3 And Sum({ledger.amount}, {ledger.region}) > 30", "1")]
    [InlineData("Not OnFirstRecord And Previous({@Total}) > 25", "5 1 2 3")]
    [InlineData("CurrentFieldValue > DistinctCount({ledger.region})", "6 5")]
    [InlineData("WhilePrintingRecords; {ledger.amount} > Average({ledger.amount})", "5 1 3")]
    [InlineData("WhilePrintingRecords; {@Again} > 3", "4 5 1")]
    [InlineData("{ledger.amount} > Average({ledger.amount})", "5 1 3", true)]
    [InlineData("{@Again} > 3", "4 5 1", true)]
    public async Task EveryPropertyHasTheValueOfTheFormula(string condition, string marked, bool basic = false)
    {
        var doc = Marked(Grouped.Value, "Details", condition, basic);
        foreach (bool child in new[] { false, true })
        {
            var print = await Print(doc, child);
            Assert.Empty(print.Warnings);
            Same(marked, print.Pdf);
        }
    }

    // A group header has the first record of its group and a group footer the last, as for a field.
    [Theory]
    [InlineData("Group header 0", "Sum({ledger.amount}, {ledger.region}) > 25", "4 1")]
    [InlineData("Group footer 0", "Sum({ledger.amount}, {ledger.region}) > 25", "5 2")]
    [InlineData("Group header 0", "{@Again} > 3", "4 1")]
    [InlineData("Group footer 0", "{@Again} > 3", "5")]
    [InlineData("Group header 0", "{@Down}", "6 1")]
    [InlineData("Group footer 0", "{@Down}", "6 5")]
    [InlineData("Group header 0", "{#Run} > 40", "1 3")]
    [InlineData("Group footer 0", "{#Run} > 40", "2 3")]
    [InlineData("Group header 0", "{@Place} > 2", "1 3")]
    [InlineData("Report footer", "Sum({ledger.amount}) > 90", "3")]
    [InlineData("Report footer", "{@Last}", "3")]
    [InlineData("Report footer", "{@First}", "")]
    [InlineData("Report footer", "{#Run} = 92", "3")]
    [InlineData("Page header", "{@First}", "6")]
    [InlineData("Page header", "Sum({ledger.amount}) > 90", "6")]
    [InlineData("Page footer", "{@Last}", "3")]
    [InlineData("Page footer", "Sum({ledger.amount}) > 90", "3")]
    public async Task EverySectionReadsItsOwnRecord(string section, string condition, string marked)
    {
        var print = await Print(Marked(Grouped.Value, section, condition));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("Sum({ledger.amount}, {ledger.region}) = 7")]
    [InlineData("{#Run} = 7")]
    public async Task AReportHeaderKeepsTheFirstPrintedGroupAndRunningTotal(string condition)
    {
        // The input starts with South, but the first group in the report is East.
        var doc = Place(Grouped.Value, "Report header", "TopField", "ledger.region", null, 500);
        doc = Format(doc, "TopField", "FontColor", $"If {condition} Then crRed Else crBlack");
        var print = await Print(doc);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var header = pdf.GetPage(1).GetWords().OrderByDescending(w => w.BoundingBox.Top).First();
        Assert.Equal("South", header.Text);
        Assert.True(Red(header));
    }

    [Theory]
    [InlineData("CurrentFieldValue = \"K0\"", "Ascending", false, true)]
    [InlineData("CurrentFieldValue = \"K1\"", "Ascending", false, false)]
    [InlineData("{Crew.Key} = \"K0\"", "Descending", false, true)]
    [InlineData("{Crew.Key} = \"K2\"", "Descending", false, false)]
    [InlineData("CurrentFieldValue = \"K0\"", "Ascending", true, true)]
    [InlineData("RecordNumber = 1", "Ascending", false, true)]
    public async Task AReportHeaderColorWithATotalTestsTheDisplayedField(string condition, string order, bool filter, bool expected)
    {
        var doc = Place(New, "Report header", "TopField", "Crew.Key", null, 500);
        doc = Open(doc.InsertGroup(new("", "Crew.Low", order)));
        doc = Format(doc, "TopField", "FontColor", $"If Count({{Crew.Key}}) = 3 And {condition} Then crRed Else crBlack");
        var rows = Rows().Take(3).ToList();
        rows[0]["Crew.Low"] = 2;
        rows[1]["Crew.Low"] = 1;
        rows[2]["Crew.Low"] = 3;
        if (filter)
        {
            rows.Insert(0, Rows().ElementAt(3));
            doc = Select(doc, "{Crew.Key} <> \"K3\"");
        }
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), Data(rows: rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        var header = pdf.GetPage(1).GetWords().OrderByDescending(w => w.BoundingBox.Top).First();
        Assert.Equal("K0", header.Text);
        Assert.Equal(expected, Red(header));
    }

    [Theory]
    [InlineData("Details", "Sum({ledger.amount}, {ledger.zone}) > 40", "1 2 3")]
    [InlineData("Details", "PercentOfSum({ledger.amount}, {ledger.region}, {ledger.zone}) > 50", "4 5 1 2")]
    [InlineData("Details", "{@Zone} > 40 And Sum({ledger.amount}, {ledger.region}) > 25", "1 2")]
    [InlineData("Details", "{ledger.amount} = Maximum({ledger.amount}, {ledger.zone})", "5 1")]
    [InlineData("Group header 0", "{@Zone} > 40", "1")]
    [InlineData("Group header 1", "Sum({ledger.amount}, {ledger.zone}) > 40", "1 3")]
    [InlineData("Group footer 1", "{@Zone} > 40", "2 3")]
    [InlineData("Group footer 0", "{@Zone} > 40", "3")]
    public async Task ATotalOfAnOuterGroupIsThatOfTheRecord(string section, string condition, string marked)
    {
        var print = await Print(Marked(Zoned.Value, section, condition));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    private static ReportDocument WithId(ReportDocument doc, string section) =>
        Open(doc.InsertControl(new("", Section(doc, section), "Field", "Id", new(1500, 0, Step - 50, 240)) { Binding = "ledger.id" }));

    // The ids on each page, and the ids that stand on a red area.
    private static (string Pages, string Red) Ids(byte[] pdf)
    {
        using var document = PdfDocument.Open(pdf);
        var pages = new List<string>();
        var red = new List<string>();
        foreach (var page in document.GetPages())
        {
            var areas = page.Paths.Where(p => p.IsFilled && p.FillColor?.ToRGBValues() is var (r, g, b) && r > 0.9 && g < 0.1 && b < 0.1).Select(p => p.GetBoundingRectangle()!.Value).ToArray();
            var ids = page.GetWords().Where(w => char.IsDigit(w.Text[0])).OrderByDescending(w => w.Letters[0].StartBaseLine.Y).ToArray();
            pages.Add(string.Join(" ", ids.Select(Id)));
            red.AddRange(ids.Where(w => areas.Any(a => w.BoundingBox.Centroid is var at && a.Left <= at.X && at.X <= a.Right && a.Bottom <= at.Y && at.Y <= a.Top)).Select(Id));
        }
        return (string.Join(" | ", pages), string.Join(" ", red));

        static string Id(Word word) => word.Text.Split('.')[0];
    }

    [Theory]
    [InlineData("Details", "SectionSuppress", "Sum({ledger.amount}, {ledger.region}) > 25", "6 3")]
    [InlineData("Details", "SectionSuppress", "{ledger.amount} > Average({ledger.amount})", "6 4 2")]
    [InlineData("Details", "SectionSuppress", "{@Again} > 3", "6 2 3")]
    [InlineData("Details", "SectionSuppress", "{#Run} > 40", "6 4 5")]
    [InlineData("Details", "SectionSuppress", "{ledger.id} <> Next({ledger.id}) And CurrentDate > Date(2000, 1, 1)", "3")]
    // The report engine has no Sgn.
    [InlineData("Details", "SectionSuppress", "Count({ledger.id}) > 0 And Sgn({ledger.amount}) = 1", "4")]
    [InlineData("Details", "NewPageAfter", "{@Large}", "6 4 | 5 | 1 | 2 | 3")]
    // The footers of the last group and of the report follow on a page of their own, as with a condition on a field.
    [InlineData("Details", "NewPageAfter", "{@Up}", "6 4 5 | 1 2 3 | ")]
    [InlineData("Details", "NewPageAfter", "{ledger.id} In [5, 3]", "6 4 5 | 1 2 3 | ")]
    [InlineData("Details", "NewPageBefore", "{@Up}", "6 4 | 5 1 2 | 3")]
    [InlineData("Group footer 0", "NewPageAfter", "Sum({ledger.amount}, {ledger.region}) > 25", "6 4 5 | 1 2 | 3")]
    [InlineData("Group footer 0", "NewPageAfter", "{@Again} > 3", "6 4 5 | 1 2 3")]
    [InlineData("Group header 0", "NewPageBefore", "{@Large}", "6 | 4 5 | 1 2 3")]
    public async Task ASectionFollowsTheValueOfItsFormula(string section, string property, string condition, string pages)
    {
        var doc = FormatSection(WithId(Grouped.Value, "Details"), section, property, condition);
        foreach (bool child in new[] { false, true })
        {
            // The page breaks of a subreport do not break the page of the main report.
            if (child && property != "SectionSuppress") continue;
            var print = await Print(doc, child);
            Assert.Equal(pages, Ids(print.Pdf).Pages);
            Assert.Empty(print.Warnings);
        }
    }

    [Theory]
    [InlineData("Details", "{ledger.amount} > Average({ledger.amount})", "5 1 3")]
    [InlineData("Details", "{@Again} > 3", "4 5 1")]
    [InlineData("Details", "{#Run} > 40", "1 2 3")]
    [InlineData("Group header 0", "{@Large}", "4 1")]
    [InlineData("Group footer 0", "{@Again} > 3", "5")]
    [InlineData("Report footer", "Sum({ledger.amount}) = 92", "3")]
    public async Task TheColorOfASectionAndOfAnObjectHasTheValueOfItsFormula(string section, string condition, string red)
    {
        var plain = WithId(Grouped.Value, section);
        string rule = $"If {condition} Then crRed Else crWhite";
        foreach (var doc in new[] { FormatSection(plain, section, "SectionBackColor", rule), Format(plain, "Id", "BackColor", rule) })
            foreach (bool child in new[] { false, true })
            {
                var print = await Print(doc, child);
                Assert.Equal(red, Ids(print.Pdf).Red);
                Assert.Empty(print.Warnings);
            }
    }

    [Theory]
    [InlineData("{ledger.amount} > Average({ledger.amount})", "5 1 3")]
    [InlineData("{@Up}", "5 3")]
    public async Task ABorderHasTheValueOfItsFormula(string condition, string marked)
    {
        var doc = Format(WithId(Grouped.Value, "Details"), "Id", "LeftLine", $"If {condition} Then crSingleLine Else crNoLine");
        var print = await Print(doc);
        using var pdf = PdfDocument.Open(print.Pdf);
        var page = pdf.GetPage(1);
        var lines = page.Paths.Where(p => p.IsStroked).Select(p => p.GetBoundingRectangle()!.Value).ToArray();
        Assert.Equal(marked, string.Join(" ", page.GetWords().Where(w => char.IsDigit(w.Text[0]) && lines.Any(l => l.Bottom <= w.BoundingBox.Centroid.Y && l.Top >= w.BoundingBox.Centroid.Y))
            .OrderByDescending(w => w.BoundingBox.Bottom).Select(w => w.Text.Split('.')[0])));
        Assert.Empty(print.Warnings);
    }

    // A record that a section leaves out is still the neighbor of the next one and counts in a total. One that the selection leaves out does not.
    [Theory]
    [InlineData("suppress", "{@Again} > 3", "4 1")]
    [InlineData("suppress", "{@Before} = 5", "1")]
    [InlineData("suppress", "Sum({ledger.amount}) = 92", "6 4 1 2 3")]
    [InlineData("select", "{@Before} = 4", "1")]
    [InlineData("select", "{@Number} = 3", "1")]
    [InlineData("select", "Sum({ledger.amount}) = 12", "6 4 1 2 3")]
    [InlineData("select", "{ledger.amount} > Average({ledger.amount})", "6 1 2 3")]
    public async Task ARecordThatIsLeftOutKeepsItsPlaceOnlyWhenASectionHidesIt(string how, string condition, string marked)
    {
        var doc = Marked(Grouped.Value, "Details", condition);
        doc = how == "select" ? Select(doc, "{ledger.id} <> 5") : FormatSection(doc, "Details", "SectionSuppress", "{ledger.id} = 5");
        var print = await Print(doc);
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // Each placement of a linked subreport has its own records.
    [Theory]
    [InlineData("{ledger.amount} > Average({ledger.amount})", "5 1 3")]
    [InlineData("{@Again} > 3", "4 5")]
    [InlineData("{@First}", "6 1")]
    [InlineData("{#Run} > 34", "5 2 3")]
    [InlineData("Sum({ledger.amount}) > {?Least}", "1 2 3")]
    public async Task ALinkedSubreportReadsItsOwnRecords(string condition, string marked)
    {
        var child = Parameter(Parameter(Grouped.Value, new() { Name = "Regions", Type = "String" }), new() { Name = "Least", Type = "Number" });
        child = Select(Marked(child, "Details", condition), "InStr({?Regions}, {ledger.region}) > 0");
        var main = Open(ReportDocument.CreateFromTable("area", [new("regions", TableColumnType.Text), new("least", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 12000, 6000)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        string id = main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id!;
        main = Open(Open(main.SetSubreportLink(new(id, "Regions", "area.regions", "Add"))).SetSubreportLink(new(id, "Least", "area.least", "Add")));
        var print = await PrintedReport.RenderAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new
        {
            rows = new[] { ("East North", 40), ("South West", 50) }.Select(a => new Dictionary<string, object> { ["area.regions"] = a.Item1, ["area.least"] = a.Item2 }),
            subreports = new Dictionary<string, object> { ["Lines.rpt"] = Ledger }
        }));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // The report prints with the stored settings. A Suppress formula that names a group which is not there has its own message.
    [Theory]
    [InlineData("{ledger.amount} / (Sum({ledger.amount}) - 92) > 1", true)]
    [InlineData("Sum({ledger.amount}, {ledger.id}) > 25", false)]
    public async Task AFormulaWithoutAValueGivesAWarningThatNamesIt(string condition, bool suppress)
    {
        foreach (var (property, yes, no) in Properties.Where(p => suppress || p.Property != "Suppress"))
        {
            var doc = Open(WithId(Grouped.Value, "Details").InsertControl(new("", Section(Grouped.Value, "Details"), "Field", "Mark", new(4000, 0, 1200, 300)) { Binding = "ledger.amount" }));
            var print = await Print(Format(doc, "Mark", property, Rule(condition, yes, no)));
            Assert.Equal(["6 7", "4 -50", "5 80", "1 30", "2 5", "3 20"], PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries)
                .Where(line => line.Any(char.IsDigit)).Select(line => line.Replace(".00", "", StringComparison.Ordinal)));
            string warning = Assert.Single(print.Warnings);
            Assert.Contains("Mark." + property, warning);
            Assert.Contains(condition, warning);
        }
    }

    [Fact]
    public async Task ACurrencyFormatReadsATotal()
    {
        var doc = Open(Grouped.Value.InsertControl(new("", Section(Grouped.Value, "Details"), "Field", "Amount", new(1500, 0, 2000, 240)) { Binding = "ledger.amount" }));
        doc = Format(Format(Format(doc, "Amount", "CurrencySymbolType", "If Sum({ledger.amount}, {ledger.region}) > 25 Then 2 Else 0"), "Amount", "CurrencySymbol", "If {@Again} > 3 Then \"kr\" Else \"USD\""),
            "Amount", "Rounding", "If {ledger.amount} > Average({ledger.amount}) Then -2 Else 0");
        var print = await Print(doc);
        string[] amounts = [.. PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries).Where(line => line.Any(char.IsDigit))];
        Assert.Equal(["7.00", "kr50.00", "kr100.00", "kr0.00", "USD5.00", "0.00"], amounts.Select(a => a.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)));
        Assert.Empty(print.Warnings);
    }

    // The report engine cannot compare a number or a date with a list. The ids in printed order are 6 4 5 1 2 3.
    [Theory]
    [InlineData("Number", "{ledger.id} In {?Limit}", "6 4 5 2")]
    [InlineData("Number", "{ledger.id} = {?Limit}", "6 4 5 2")]
    [InlineData("Number", "Not ({ledger.id} In {?Limit})", "1 3")]
    [InlineData("Number", "{@Hidden}", "6 4 5 2")]
    [InlineData("Date", "Date(2024, 3, {ledger.id}) In {?Limit}", "6 4 5 2")]
    [InlineData("String", "ToText({ledger.id}, 0) In {?Limit}", "6 4 5 2")]
    [InlineData("Time", "Time({ledger.id}, 0, 0) In {?Limit}", "6 4 5 2")]
    [InlineData("Time", "{@Hour} In {?Limit}", "6 4 5 2")]
    [InlineData("Range", "{ledger.id} In {?Limit}", "6 5 1")]
    [InlineData("Ranges", "Not ({ledger.id} In {?Limit})", "6 1 3")]
    public async Task ASectionIsHiddenByAListOrARange(string kind, string condition, string printed)
    {
        foreach (bool read in new[] { false, true }) await Check(read);
        async Task Check(bool read)
        {
            bool range = kind is "Range" or "Ranges";
            object limit = kind switch
            {
                "Date" => new[] { "2024-03-01", "2024-03-03" }, "String" => new[] { "1", "3" }, "Time" => new[] { "01:00:00", "03:00:00" }, "Range" => new { lower = 2, upper = 4 },
                "Ranges" => new[] { new { lower = 1, upper = 1 }, new { lower = 3, upper = 3 }, new { lower = 6, upper = 9 } }, _ => new[] { 1, 3 }
            };
            var doc = Parameter(WithId(Grouped.Value, "Details"), new() { Name = "Limit", Type = range ? "Number" : kind, AllowMultipleValues = kind != "Range", ValueKind = range ? "Range" : "Discrete" });
            doc = Open(doc.SetScript(new("", "Hidden", "Crystal", "Boolean", range || kind != "Number" ? "False" : "{ledger.id} In {?Limit}")));
            doc = Open(doc.SetScript(new("", "Hour", "Crystal", "Time", "Time({ledger.id}, 0, 0)")));
            doc = FormatSection(doc, "Details", "SectionSuppress", condition);
            // A formula that is calculated while the records are read takes the prompts out of the layout.
            if (read) doc = Place(Open(doc.SetScript(new("", "Read", "Crystal", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n"))), "Report header", "ReadField", "@Read", "Formula", 9500);
            // A list or a range of a subreport is the answer of the main report.
            var main = Parameter(Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)])), new() { Name = "Limit", Type = range ? "Number" : kind, AllowMultipleValues = kind != "Range", ValueKind = range ? "Range" : "Discrete" });
            main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 12000, 6000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
            foreach (var (report, data) in new (ReportDocument, object)[] { (doc, new { rows = Ledger, parameters = new { Limit = limit } }),
                (main, new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Ledger }, parameters = new { Limit = limit } }) })
            {
                var print = await PrintedReport.RenderAsync(report.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
                Assert.Equal(printed, string.Join(" ", Ids(print.Pdf).Pages.Split(' ').Skip(read ? 1 : 0)));
                Assert.Empty(print.Warnings);
            }
        }
    }

    // A formula that is calculated while the records are read takes the prompts out of the layout. The answers keep their types.
    [Theory]
    [InlineData("Date(2024, 3, {ledger.id}) > {?From} And Sum({ledger.amount}) = 92", "6 4 5 3")]
    [InlineData("ToText({?Price}) = \"$2.50\" And {@Again} > 3", "4 5 1")]
    [InlineData("{ledger.id} In {?List} And {ledger.amount} > Average({ledger.amount})", "1 3")]
    public async Task AnAnswerKeepsItsTypeBesideAReadTimeFormula(string condition, string marked)
    {
        ReportDocument Ask(ReportDocument doc) => Parameter(Parameter(Parameter(doc, new() { Name = "From", Type = "Date" }), new() { Name = "Price", Type = "Currency" }), new() { Name = "List", Type = "Number", AllowMultipleValues = true });
        var parameters = new { From = "2024-03-02", Price = 2.5, List = new[] { 1, 3, 4 } };
        foreach (string? read in new[] { null, "WhileReadingRecords; NumberVar n; n := n + 1; n" })
        {
            var doc = Marked(Ask(Grouped.Value), "Details", condition);
            if (read != null) doc = Place(Open(doc.SetScript(new("", "Read", "Crystal", "Number", read))), "Report header", "ReadField", "@Read", "Formula", 9500);
            var main = Ask(Open(ReportDocument.CreateFromTable("main", [new("id", TableColumnType.Number)])));
            main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 12000, 6000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
            foreach (var (report, data) in new (ReportDocument, object)[] { (doc, new { rows = Ledger, parameters }),
                (main, new { rows = new[] { new Dictionary<string, object> { ["main.id"] = 1 } }, subreports = new { Lines = Ledger }, parameters }) })
            {
                var print = await PrintedReport.RenderAsync(report.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
                var marks = Records(print.Pdf).Where(r => r.Words.TryGetValue("DisplayString", out var word) && word.Text == "yes").Select(r => r.Id);
                Assert.Equal(marked, string.Join(" ", marks));
                Assert.Empty(print.Warnings);
            }
        }
    }

    // The amount of the second record is null, so the formula has no value there and the stored setting stays. A null stopped the print.
    [Theory]
    [InlineData("DecimalPlaces", "1", "If {t.amount} > 0 Then 3 Else 0", "1.500 1.5")]
    [InlineData("Rounding", "10", "If {t.amount} > 0 Then 0 Else -1", "2.00 1.50")]
    [InlineData("SuppressDuplicate", "false", "{t.amount} > 0", "1.50 1.50")]
    [InlineData("SuppressDuplicate", "true", "{t.amount} < 0", "1.50")]
    [InlineData("Suppress", "false", "(If IsNull({t.amount}) Then 1 Else {t.amount}) = 1 And CurrentDate > Date(2000, 1, 1)", "1.50")]
    [InlineData("Suppress", "false", "(If IsNull({t.amount}) Then 1 Else {t.amount}) = 1 And Count({t.value}) = 2", "1.50")]
    public async Task ANullInAFormattingFormulaKeepsTheStoredSetting(string property, string stored, string rule, string printed)
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("value", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Place(doc, "Details", "Value", "t.value", null, 0);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Value").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("SystemDefaults", "false"), new(property, stored, rule, "Crystal")])));
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = new[] { 5, (int?)null }.Select(a => new Dictionary<string, object?> { ["t.value"] = 1.5, ["t.amount"] = a }) }));
        Assert.Equal(printed, text.Replace("\n", " ", StringComparison.Ordinal));
        Assert.Empty(warnings);
    }

    // A null in the formula gives no text, so the field prints as it does without a Display String. A null value prints nothing.
    [Theory]
    [InlineData("t.amount", "If {t.amount} > 0 Then \"plus\" Else \"minus\"", "plus minus")]
    [InlineData("t.value", "If {t.amount} > 0 Then \"plus\" Else \"minus\"", "plus minus 4.50")]
    [InlineData("@Day", "If {t.amount} > 0 Then \"plus\" Else \"minus\"", "plus minus 12/25/2026")]
    [InlineData("t.value", "If Sum({t.amount}) = {t.amount} + 5 Then \"plus\" Else \"minus\"", "minus plus 4.50")]
    public async Task ANullInADisplayStringLeavesTheFieldAsItIs(string field, string rule, string printed)
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("value", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Open(doc.SetScript(new("", "Day", "Crystal", "Date", "Date(2026, 12, 25)")));
        doc = Format(Place(doc, "Details", "Mark", field, field.StartsWith('@') ? "Formula" : null, 0), "Mark", "DisplayString", rule);
        var rows = new[] { 5, -2, (int?)null }.Select(a => new Dictionary<string, object?> { ["t.value"] = 4.5, ["t.amount"] = a });
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal(printed, text.Replace("\n", " ", StringComparison.Ordinal));
        Assert.Empty(warnings);
    }

    // The print pass cannot follow a field that can grow. Its condition keeps the stored setting, and the counter keeps its values.
    [Theory]
    [InlineData("total", "If CurrentFieldValue > 25 Then crRed Else crBlack")]
    [InlineData("total", "If CurrentFieldValue > 25 And PageNumber = 1 Then crRed Else crBlack")]
    [InlineData("region", "If {@FirstPage} Then crRed Else crBlack")]
    [InlineData("region", "If PageNumber = 1 Then crRed Else crBlack")]
    [InlineData("region", "WhilePrintingRecords; NumberVar c; If c Mod 2 = 0 Then crRed Else crBlack")]
    public async Task AConditionOnAFieldThatCanGrowLeavesTheOtherFormulasAlone(string on, string rule)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Place(Open(doc.SetScript(new("", "FirstPage", "Crystal", "Boolean", "PageNumber = 1"))), "Details", "CountField", "@Count", "Formula", 1500);
        doc = on == "total" ? Open(doc.InsertGroupSummary(new(doc.Layout.Groups[0].Id, "ledger.amount", "Sum"))) : Place(doc, "Details", "Mark", "ledger.region", null, 4000);
        var mark = doc.Layout.Sections.SelectMany(s => s.Objects).Last(o => on == "total" ? o.PlacedSummary != null : o.Name == "Mark");
        doc = Format(Open(doc.SetObjectFormat(new(new("", mark.FormatIndex!.Value), [new("CanGrow", "true")]))), mark.Name, "FontColor", rule);
        var print = await Print(doc);
        string[] words = PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["1.00", "2.00", "3.00", "4.00", "5.00", "6.00"], words.Where(w => w is ['1' or '2' or '3' or '4' or '5' or '6', '.', '0', '0']));
        string warning = Assert.Single(print.Warnings);
        Assert.Contains(mark.Name + ".FontColor", warning);
        Assert.Contains(rule, warning);
    }

    // The counter has other values without the condition that counts too, so it has a message. The text prints on every page.
    [Theory]
    [InlineData("FontColor", "WhilePrintingRecords; NumberVar c; c := c + 1; If c > 2 Then crRed Else crBlack", "Print preview uses the stored setting.")]
    [InlineData("Suppress", "WhilePrintingRecords; NumberVar c; c := c + 1; c > 2", "Print preview prints without this formula.")]
    public async Task AFormulaThatNeedsAConditionWithoutAValueIsNamed(string property, string rule, string then)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Place(Place(doc, "Details", "CountField", "@Count", "Formula", 1500), "Details", "Mark", "ledger.region", null, 4000);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        var print = await Print(Format(Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")]))), "Mark", property, rule));
        Assert.Collection(print.Warnings, w => Assert.StartsWith($"Print variables: Mark.{property} (", w), w => Assert.EndsWith("they need one of the formulas above: @Count.", w));
        Assert.EndsWith(then, print.Warnings[0]);
        // The group header has the name too.
        Assert.Equal(3, PrintedReport.ReadPage(print.Pdf, 1).Text.Split("South").Length - 1);
    }

    // A formula in Basic syntax that only reads the counter takes nothing along when it leaves.
    [Fact]
    public async Task AFormulaThatReadsACounterLeavesAlone()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Place(Place(doc, "Details", "CountField", "@Count", "Formula", 1500), "Details", "Mark", "ledger.region", null, 4000);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        var print = await Print(Format(Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")]))), "Mark", "FontColor",
            "WhilePrintingRecords\nGlobal c As Number\nIf c > 2 Then\nFormula = crRed\nElse\nFormula = crBlack\nEnd If", true));
        Assert.StartsWith("Print variables: Mark.FontColor (", Assert.Single(print.Warnings));
        Assert.Contains("6.00", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    // The counter stands in a text here, and the text cannot count without the formula that leaves.
    [Fact]
    public async Task AFormulaInATextThatLeavesIsNamed()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Open(doc.InsertControl(new("", Section(doc, "Details"), "Text", "Row", new(1500, 0, 1900, 240), "Row")));
        var font = new ReportFont("Arial", 8, false, false, false, false);
        doc = Open(TextContentTests.Set(doc, "Row", new TextContentParagraph([new("Row ", font) { Color = "#000000" }, new("", font) { FieldKind = "Formula", Field = "@Count", Color = "#000000" }])));
        doc = Place(doc, "Details", "Mark", "ledger.region", null, 4000);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        var print = await Print(Format(Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")]))), "Mark", "FontColor", "WhilePrintingRecords; NumberVar c; c := c + 1; If c > 2 Then crRed Else crBlack"));
        Assert.Collection(print.Warnings, w => Assert.StartsWith("Print variables: Mark.FontColor (", w), w => Assert.EndsWith("they need one of the formulas above: @Count.", w));
    }

    // The declaration gives the array its size, so the formula that reads the array cannot stay without it.
    [Fact]
    public async Task AFormulaThatReadsAnArrayLeavesWithItsSize()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Hit", "Crystal", "Number", "WhilePrintingRecords; Global NumberVar Array hits; hits[1]")));
        doc = Open(doc.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Place(Place(doc, "Details", "HitField", "@Hit", "Formula", 1500), "Details", "Mark", "ledger.region", null, 4000);
        doc = Place(doc, "Details", "CountField", "@Count", "Formula", 6500);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Mark").FormatIndex!.Value;
        var print = await Print(Format(Open(doc.SetObjectFormat(new(new("", at), [new("CanGrow", "true")]))), "Mark", "FontColor",
            "WhilePrintingRecords\nGlobal hits(2) As Number\nIf hits(1) > 2 Then\nFormula = crRed\nElse\nFormula = crBlack\nEnd If", true));
        Assert.Collection(print.Warnings, w => Assert.StartsWith("Print variables: Mark.FontColor (", w), w => Assert.EndsWith("they need one of the formulas above: @Hit.", w));
        Assert.Contains("6.00", PrintedReport.ReadPage(print.Pdf, 1).Text);
    }

    // The South has 35 of 92. The other regions are not printed, but the percentage of the report counts them.
    [Theory]
    [InlineData("")]
    [InlineData("If OnFirstRecord Then crRed Else crBlack")]
    [InlineData("If {ledger.amount} > Average({ledger.amount}) Then crRed Else crBlack")]
    public async Task ARegionThatIsLeftOutCountsInAPercentageOfALinkedSubreport(string rule)
    {
        var child = Open(GroupOrderAuthoringTests.WithOthers(GroupOrderPrintTests.SetOrder(Grouped.Value.SaveDesign(new()), "Specified",
            GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("South", "Equal", "South"))), 1));
        child = Open(child.InsertGroupSummary(new(child.Layout.Groups[0].Id, "ledger.amount", "Sum", PercentageOf: NewGroupSummary.Report)));
        child = Place(Parameter(child, new() { Name = "Least", Type = "Number" }), "Details", "Mark", "ledger.amount", null, 4000);
        if (rule != "") child = Format(child, "Mark", "FontColor", rule);
        child = Select(child, "{ledger.id} >= {?Least}");
        var main = Open(ReportDocument.CreateFromTable("area", [new("least", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 12000, 6000)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        main = Open(main.SetSubreportLink(new(main.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Lines").Id!, "Least", "area.least", "Add")));
        var print = await PrintedReport.RenderAsync(main.SaveDesign(new()), JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["area.least"] = 0 } }, subreports = new Dictionary<string, object> { ["Lines.rpt"] = Ledger }
        }));
        Assert.Contains("38.04%", PrintedReport.ReadPage(print.Pdf, 1).Text);
        Assert.Empty(print.Warnings);
    }

    // The second record has no amount at all. No record is negative, so the stored setting is the answer.
    [Theory]
    [InlineData("FontColor", "If {t.amount} < 0 Then crRed Else DefaultAttribute")]
    [InlineData("SectionBackColor", "If {t.amount} < 0 Then crRed Else crYellow")]
    public async Task AnAnswerForOneRecordNeedsNoWarning(string property, string rule)
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("id", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Place(doc, "Details", "Id", "t.id", null, 0);
        doc = property == "FontColor" ? Format(doc, "Id", property, rule) : FormatSection(doc, "Details", property, rule);
        var rows = new[] { new Dictionary<string, object> { ["t.id"] = 1, ["t.amount"] = 5 }, new Dictionary<string, object> { ["t.id"] = 2 } };
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal("1.00 2.00", text.Replace("\n", " ", StringComparison.Ordinal));
        Assert.Empty(warnings);
    }

    // The report has no group on the amount, so this condition has no value. The others still have theirs.
    [Theory]
    [InlineData("GroupName({ledger.amount}) = \"5\" And {@Twice} > Average({ledger.id})")]
    [InlineData("Median({ledger.id}, {ledger.amount}) > 1")]
    [InlineData("NthLargest(2, {ledger.id}, {ledger.amount}) > 1")]
    public async Task AConditionWithTheNameOfAnotherGroupLeavesTheOthersAlone(string condition)
    {
        var doc = Place(Marked(Grouped.Value, "Details", "{@Total} > 25"), "Details", "Lost", "ledger.region", null, 0);
        var print = await Print(Format(doc, "Lost", "FontColor", $"If {condition} Then crRed Else crBlack"));
        Same("4 5 1 2", print.Pdf);
        Assert.StartsWith("Lost.FontColor (", Assert.Single(print.Warnings));
    }

    // Crystal has no value for the name of a group that the report does not have. The records stay, with a warning.
    [Theory]
    [InlineData("", false)]
    [InlineData("", false, false)]
    [InlineData(" Or Average({ledger.amount}) > 100", false)]
    [InlineData(" Or Average({ledger.amount}) > 100", true)]
    [InlineData(" Or Average({ledger.amount}) > 100", true, false)]
    public async Task ASuppressionWithTheNameOfAnotherGroupIsNamed(string more, bool onObject, bool other = true)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        // The other formula has its answer on every record.
        doc = Place(doc, "Details", "Id", "ledger.id", null, 1500);
        if (other) doc = Format(doc, "Id", "FontColor", "If {ledger.amount} > Average({ledger.amount}) Then crRed Else crBlack");
        string rule = "GroupName({ledger.region}) = \"South\"" + more;
        doc = onObject ? Format(doc, "Id", "Suppress", rule) : FormatSection(doc, "Details", "SectionSuppress", rule);
        foreach (bool nulls in new[] { false, true })
        {
            var print = await Print(nulls ? Open(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()))) : doc);
            Assert.Equal("1 2 3 4 5 6", string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsDigit(w[0])).Select(w => w.Split('.')[0])));
            Assert.Contains($"({rule}): GroupName needs one report group matching {{ledger.region}}.", Assert.Single(print.Warnings));
        }
    }

    // Without a total the print pass has this one, and says that it cannot follow it.
    [Fact]
    public async Task ASuppressionOfAnObjectWithTheNameOfAnotherGroupIsNamed()
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text)]));
        var print = await Print(Format(Place(doc, "Details", "Id", "ledger.id", null, 1500), "Id", "Suppress", "GroupName({ledger.region}) = \"South\""));
        Assert.StartsWith("Print variables: Id.Suppress (GroupName({ledger.region}) = \"South\"): ", Assert.Single(print.Warnings));
    }

    // A condition that reads the printed order itself and names a formula too.
    [Theory]
    [InlineData("Previous({ledger.id}) > 3 And {@Twice} < 8", "1")]
    [InlineData("Next({ledger.amount}) < 25 And {@Twice} > 1 And {@Large}", "1 2")]
    [InlineData("RecordNumber > 2 And {@Twice} > 4", "5 3")]
    [InlineData("WhilePrintingRecords; OnFirstRecord Or {@Twice} = 4", "6 2")]
    public async Task AConditionOnTheOrderCanNameAFormula(string condition, string marked)
    {
        foreach (bool child in new[] { false, true })
        {
            var print = await Print(Marked(Grouped.Value, "Details", condition), child);
            Same(marked, print.Pdf);
            Assert.Empty(print.Warnings);
        }
    }

    // A field in a subreport that reads the page has no value here. The others in the subreport keep theirs.
    [Fact]
    public async Task AFormulaOnThePageInASubreportLeavesTheOthersAlone()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "OnPage", "Crystal", "String", "If PageNumber = 1 And Previous({ledger.id}) > 0 Then \"p\" Else \"q\"")));
        doc = Open(doc.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Place(Place(doc, "Details", "OnPageField", "@OnPage", "Formula", 6000), "Details", "CountField", "@Count", "Formula", 1500);
        var print = await Print(doc, child: true);
        string[] words = PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["1.00", "2.00", "3.00", "4.00", "5.00", "6.00"], words.Where(w => w.EndsWith(".00", StringComparison.Ordinal)));
        Assert.Contains("@OnPage", Assert.Single(print.Warnings));
    }

    // Previous takes the value that a formula has for the record before the last one, also in a footer.
    [Theory]
    [InlineData("Details", "Previous({@Twice}) = 4", "3")]
    [InlineData("Report footer", "Previous({@Twice}) = 4", "3")]
    [InlineData("Details", "Previous({@Total}) = 35", "2 3")]
    [InlineData("Report footer", "Previous({@Total}) = 35", "3")]
    // The first record of the print is 6, and the one after it is 4. A field in the report header prints the first record of the data, which is 1.
    [InlineData("Report header", "Next({@Total}) = 30", "1")]
    [InlineData("Report header", "Next({@Twice}) = 8", "1")]
    [InlineData("Details", "{@Twice} > Previous({@Twice})", "5 2 3")]
    [InlineData("Report footer", "{@Twice} > Previous({@Twice})", "3")]
    [InlineData("Details", "{@Total} <> Previous({@Total})", "4 1 3")]
    [InlineData("Report footer", "{@Total} < Previous ( {@Total} )", "3")]
    [InlineData("Details", "Previous({@Money}) = 35 And {@Money} > 0", "2 3")]
    [InlineData("Details", "Next({@Money}) = {@Money}", "4 1")]
    [InlineData("Details", "PreviousIsNull({@Money}) And {@Money} = 7", "6")]
    [InlineData("Details", "Previous({@Day}) = Date(2026, 2, 5)", "2 3")]
    [InlineData("Details", "Previous({@Clock}) = Time(9, 0, 0)", "2 3")]
    [InlineData("Details", "{@Money} = 35 And Previous({@Money}) = 35", "2")]
    [InlineData("Details", "{@Printed} = 5 And Previous({@Printed}) = 30", "2")]
    [InlineData("Details", "Previous({@Printed}) = 30 And {@Printed} = 5", "2")]
    public async Task ANeighborHasTheValueOfItsOwnRecord(string section, string condition, string marked)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Money", "Crystal", "Currency", "CCur({@Total})")));
        doc = Open(doc.SetScript(new("", "Day", "Crystal", "Date", "Date(2026, 1, 1) + {@Total}")));
        doc = Open(doc.SetScript(new("", "Clock", "Crystal", "Time", "If {@Total} > 30 Then Time(9, 0, 0) Else Time(8, 0, 0)")));
        doc = Open(doc.SetScript(new("", "Printed", "Crystal", "Number", "WhilePrintingRecords; {ledger.amount}")));
        var print = await Print(Marked(doc, section, "PageNumber > 0 And Count({ledger.id}) = 6 And " + condition));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // The other properties give the neighbor its column first, so this one stands alone.
    [Fact]
    public async Task ASuppressionAloneReadsTheRecordBefore()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Printed", "Crystal", "Number", "WhilePrintingRecords; {ledger.amount}")));
        doc = Format(Place(doc, "Details", "Id", "ledger.id", null, 1500), "Id", "Suppress", "PageNumber > 0 And Count({ledger.id}) = 6 And Previous({@Printed}) = 30 And {@Printed} = 5");
        var print = await Print(doc);
        Assert.Equal("6 4 5 1 3", string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsDigit(w[0])).Select(w => w.Split('.')[0])));
        Assert.Empty(print.Warnings);
    }

    // The first record has an answer of its own, and the others have the one of the report.
    [Theory]
    [InlineData("{?On} And {ledger.id} > 0", "1")]
    [InlineData("{?On} And Count({ledger.id}) = 6", "1")]
    [InlineData("{@Price} = 30 And Count({ledger.id}) = 6", "1")]
    [InlineData("PageNumber > 0 And Previous({@Price}) = 30", "2")]
    public async Task AConditionReadsTheAnswerOfItsRecord(string condition, string marked)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(Parameter(doc, new() { Name = "On", Type = "Boolean" }).SetScript(new("", "Price", "Crystal", "Currency", "If {?On} Then CCur({ledger.amount}) Else CCur(0)")));
        var rows = Ledger.Select((row, i) => i == 0 ? new Dictionary<string, object>(row) { ["?On"] = true } : row).ToArray();
        var print = await PrintedReport.RenderAsync(Marked(doc, "Details", condition).SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows, parameters = new { On = false } }));
        // Without a total the print pass writes the number format, with the answer of the report.
        if (condition.Contains('(') || condition.Contains("Page", StringComparison.Ordinal)) Same(marked, print.Pdf);
        else Assert.Equal(marked, Marks(print.Pdf)["FontColor"]);
        Assert.Empty(print.Warnings);
    }

    // The record that divides by zero has no record after it, or before it.
    [Theory]
    [InlineData("Details", "Previous", "2", 5, 2, 0)]
    [InlineData("Details", "Next", "1", 0, 5, 2)]
    [InlineData("Report footer", "Previous", "3", 0, 5, 2)]
    public async Task ANeighborThatNoRecordReadsGivesNoWarning(string section, string function, string marked, params int[] amounts)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Marked(Open(doc.SetScript(new("", "Unit", "Crystal", "Number", "10 / {ledger.amount}"))), section, $"PageNumber > 0 And {function}({{@Unit}}) = 2");
        var rows = amounts.Select((amount, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.amount"] = amount }).ToArray();
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // A report that converts nulls has an empty text or 0 in the record beside this one too.
    [Theory]
    [InlineData("NextIsNull({ledger.region})", "6")]
    [InlineData("{ledger.region} = Previous({ledger.region})", "2 5")]
    [InlineData("(PreviousIsNull({ledger.amount}) Or Previous({ledger.amount}) = 0)", "1 4 5")]
    public async Task ANeighborWithANullHasItsDefaultValue(string condition, string marked)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        var rows = new (string? Region, int? Amount)[] { ("A", 1), ("A", 2), ("B", null), (null, 0), (null, 5), ("C", 6) }
            .Select((row, i) => new Dictionary<string, object?> { ["ledger.id"] = i + 1, ["ledger.region"] = row.Region, ["ledger.amount"] = row.Amount }).ToArray();
        var marks = await PrintedReport.RenderAsync(GroupOrderPrintTests.ConvertNulls(Marked(doc, "Details", "Count({ledger.id}) = 6 And " + condition).SaveDesign(new())), JsonSerializer.SerializeToElement(new { rows }));
        Same(marked, marks.Pdf);
        // A section reads its neighbors in the same way.
        doc = FormatSection(Place(doc, "Details", "Id", "ledger.id", null, 1500), "Details", "SectionSuppress", condition);
        var print = await PrintedReport.RenderAsync(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new())), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal(string.Join(" ", Enumerable.Range(1, 6).Where(id => !marked.Split(' ').Contains(id.ToString(CultureInfo.InvariantCulture)))),
            string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsDigit(w[0])).Select(w => w.Split('.')[0])));
    }

    [Theory]
    [InlineData("NextIsNull({Crew.Name})", false)]
    [InlineData("PageNumber > 0 And PreviousIsNull({Crew.Units})", false)]
    [InlineData("PageNumber > 0 And NextIsNull( _\n {Crew.Name})", true)]
    [InlineData("NextIsNull({Crew.Units}) Or Next({Crew.Units}) = 0", false, "Report header")]
    [InlineData("PageNumber > 0 And (PreviousIsNull({Crew.Units}) Or PreviousValue({Crew.Units}) = 0)", true, "Report footer")]
    public async Task EmptyReportKeepsTheColorOfAMissingNeighbor(string condition, bool basic, string section = "Details")
    {
        var doc = Open(New.InsertControl(new("", Section(New, section), "Text", "Note", new(0, 0, 1900, 240), "Marker")));
        doc = Format(Select(doc, "{Crew.Units} > 100"), "Note", "BackColor", Rule(condition, "crRed", "crWhite", basic), basic);
        byte[] file = GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()));
        foreach (var data in new[] { Data(rows: []), Data() })
        {
            var print = await PrintedReport.RenderAsync(file, data);
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var page = Assert.Single(pdf.GetPages());
            var marker = Assert.Single(page.GetWords(), w => w.Text == "Marker");
            var area = Assert.Single(page.Paths, p => p.IsFilled && p.FillColor?.ToRGBValues() is (1, 0, 0));
            var bounds = area.GetBoundingRectangle()!.Value;
            Assert.InRange(marker.BoundingBox.Centroid.Y, bounds.Bottom, bounds.Top);
        }
    }

    [Theory]
    [InlineData("Report header", "Next")]
    [InlineData("Report footer", "Previous")]
    public async Task NeighborColorsReadTheRecordBesideTheReportBand(string section, string direction)
    {
        var plain = Place(New, section, "Edge", "Crew.Key", null, 0);
        var running = Open(plain.InsertRunningTotal(new("", "Run", "Crew.Units", "Sum")));
        foreach (var (source, prefix) in new[] { (plain, "Count({Crew.Key}) = 3 And "), (plain, ""), (plain, "PageNumber > 0 And "),
                     (running, "PageNumber > 0 And {#Run} >= 0 And ") })
        {
            string condition = $"{prefix}({direction}IsNull({{Crew.Units}}) Or {direction}({{Crew.Units}}) = 0)";
            var doc = Format(source, "Edge", "FontColor", Rule(condition, "crRed", "crBlack"));
            byte[] file = GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()));
            foreach (var (neighbor, own) in new (int?, int)[] { (0, 5), (5, 0), (null, 5) })
            {
                var rows = Rows().Take(3).ToArray();
                for (int i = 0; i < rows.Length; i++) rows[i]["Crew.Units"] = i == 1 ? neighbor : own;
                var print = await PrintedReport.RenderAsync(file, Data(rows: rows));
                Assert.Empty(print.Warnings);
                using var pdf = PdfDocument.Open(print.Pdf);
                var edge = Assert.Single(pdf.GetPage(1).GetWords(), w => w.Text.StartsWith('K') && w.BoundingBox.Left < 200);
                Assert.Equal(direction == "Next" ? "K0" : "K2", edge.Text);
                Assert.Equal(neighbor is null or 0, Red(edge));
            }
        }
    }

    [Theory]
    [InlineData("NextIsNull", "K2", "Units", false)]
    [InlineData("PreviousIsNull", "K0", "Units", false)]
    [InlineData("NextIsNull", "K2", "Name", false)]
    [InlineData("NextIsNull", "K2", "Units", true)]
    [InlineData("PreviousIsNull", "K0", "Name", true)]
    public async Task AColorTreatsAnOmittedNeighborFieldAsADatabaseNull(string operation, string red, string column, bool bare)
    {
        var rows = Rows().Take(3).ToArray();
        string field = "Crew." + column;
        rows[1].Remove(field);
        foreach (bool filter in new[] { false, true })
        foreach (string prefix in new[] { "", "PageNumber > 0 And ", "Count({Crew.Key}) >= 2 And " })
        {
            var doc = filter ? Select(New, "{Crew.Key} <> \"K1\"") : New;
            doc = Format(doc, "KeyField", "FontColor", Rule($"{prefix}{operation}({{{field}}})", "crRed", "crBlack"));
            byte[] file = GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()));
            // Imported formulas may omit the table name where the authoring UI requires it.
            if (bare) file = NativeReportFixture.ReplaceText(file, "{" + field + "}", "{" + column + "}     ");
            var print = await PrintedReport.RenderAsync(file, Data(rows: rows));
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var words = pdf.GetPage(1).GetWords().ToList();
            Assert.Equal(filter ? 2 : 3, words.Count);
            Assert.Equal(red, Assert.Single(words, Red).Text);
        }
    }

    // The report header reads its own data before the detail table leaves out the North.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHeaderColorCanReadANeighborOutsideThePrintedGroups(bool top)
    {
        var doc = Place(Open(New.InsertGroup(new("", "Crew.Name", "Ascending", "Crew.Units"))), "Report header", "Edge", "Crew.Key", null, 0);
        foreach (var (condition, checksZero) in new[] { ("NextIsNull({Crew.Units})", false),
                     ("PageNumber > 0 And (NextIsNull({Crew.Units}) Or Next({Crew.Units}) = 0)", true) })
        {
            var formatted = Format(doc, "Edge", "FontColor", Rule(condition, "crRed", "crBlack"));
            byte[] file = GroupOrderPrintTests.ConvertNulls(formatted.SaveDesign(new()));
            file = top ? TopNPrintTests.Rank(file, 1, field: "Crew.Units")
                : GroupOrderAuthoringTests.WithOthers(GroupOrderPrintTests.SetOrder(file, "Specified",
                    GroupOrderPrintTests.Named("Together", GroupOrderPrintTests.Group("South", "Equal", "South"))), 1);
            var rows = Rows(["South", "North", "South"]).ToArray();
            rows[0]["Crew.Units"] = rows[2]["Crew.Units"] = 5;
            foreach (int units in new[] { 3, 0 })
            {
                rows[1]["Crew.Units"] = units;
                var print = await PrintedReport.RenderAsync(file, Data(rows: rows));
                Assert.Empty(print.Warnings);
                using var pdf = PdfDocument.Open(print.Pdf);
                var words = pdf.GetPage(1).GetWords().ToList();
                Assert.DoesNotContain(words, w => w.Text == "K1");
                var edge = Assert.Single(words, w => w.Text == "K0" && w.BoundingBox.Left < 200);
                Assert.Equal(checksZero && units == 0, Red(edge));
            }
        }
    }

    [Theory]
    [InlineData("NextIsNull", 3)]
    [InlineData("PreviousIsNull", 0)]
    public async Task ColorsOfOnDemandCaptionsReadThePrintedNeighbors(string function, int red)
    {
        var doc = Open(New.InsertControl(new("", Section(New, "Details"), "Subreport", "Caption", new(0, 0, 4800, 250))
            { ReportName = "Detail", Report = ReportDocument.CreateBlank() }));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Caption").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", index), [new("OnDemand", "true")])));
        doc = Format(doc, "Caption", "FontColor", $"If {function}({{Crew.Name}}) Then crRed Else crBlack");
        var print = await PrintedReport.RenderAsync(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new())),
            Data(rows: Rows(["A", null, "C", ""])));
        Assert.Empty(print.Warnings);
        Assert.Equal(4, print.Links.Count);
        using var pdf = PdfDocument.Open(print.Pdf);
        var captions = pdf.GetPage(1).GetWords().Where(w => w.Text == "Detail").OrderByDescending(w => w.BoundingBox.Bottom).ToArray();
        Assert.Equal(4, captions.Length);
        Assert.Same(captions[red], Assert.Single(captions, Red));
    }

    [Theory]
    [InlineData("0 To 10")]
    [InlineData("[0,1,4]")]
    public async Task AColorCanCallAStoredCollectionAndCheckTheNextRecord(string collection)
    {
        // Build a stored collection directly because the editor creates only scalar formula fields.
        var file = New.SetScript(new("", "Band", "Crystal", "Number", "1 + 123"));
        var doc = Open(NativeReportFixture.ReplaceText(file, "1 + 123", collection));
        doc = Format(doc, "KeyField", "FontColor", "If {Crew.Units} In {@Band} And NextIsNull({Crew.Name}) Then crRed Else crBlack");
        var rows = Rows(["A", null, "C", ""]).ToArray();
        rows[3]["Crew.Units"] = 0;
        var print = await PrintedReport.RenderAsync(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new())), Data(rows: rows));
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal("K3", Assert.Single(pdf.GetPage(1).GetWords(), Red).Text);
    }

    // K1 holds database nulls, K3 holds actual defaults. A missing record at either end has no default.
    [Theory]
    [InlineData("NextIsNull({Crew.Name})", "K0 K3", "K3")]
    [InlineData("NextIsNull({Crew.Units})", "K0 K3", "K3")]
    [InlineData("PreviousIsNull({Crew.Name})", "K0 K2", "K0")]
    [InlineData("PreviousIsNull({Crew.Units})", "K0 K2", "K0")]
    [InlineData("(PreviousIsNull({Crew.Units}) Or Previous({Crew.Units}) = 0)", "K0 K2", "K0 K2")]
    [InlineData("(NextIsNull({Crew.Units}) Or Next({Crew.Units}) = 0)", "K0 K2 K3", "K0 K2 K3")]
    [InlineData("(PreviousIsNull({Crew.Units}) Or PreviousValue({Crew.Units}) = 0)", "K0 K2", "K0 K2", true)]
    [InlineData("(NextIsNull({Crew.Units}) Or NextValue({Crew.Units}) = 0)", "K0 K2 K3", "K0 K2 K3", true)]
    [InlineData("(PreviousIsNull({Crew.Name}) Or Previous({Crew.Name}) <> {Crew.Name})", "K0 K2 K3", "K0 K1 K2 K3")]
    [InlineData("(NextIsNull({Crew.Name}) Or NextValue({Crew.Name}) <> {Crew.Name})", "K0 K2 K3", "K0 K1 K2 K3", true)]
    public async Task ColorUsesTheSameNeighborWithOrWithoutACount(string condition, string stored, string converted, bool basic = false)
    {
        var rows = Rows(["A", null, "C", ""]).ToArray();
        rows[1]["Crew.Units"] = null;
        rows[3]["Crew.Units"] = 0;
        var data = Data(rows: rows);
        var running = Open(New.InsertRunningTotal(new("", "Run", "Crew.Units", "Sum")));
        foreach (var (source, prefix) in new[] { (New, "Count({Crew.Key}) = 4 And "), (New, ""), (New, "PageNumber > 0 And "),
                     (running, "PageNumber > 0 And {#Run} > 0 And ") })
        {
            var doc = Format(source, "KeyField", "FontColor", Rule(prefix + condition, "crRed", "crBlack", basic), basic);
            doc = Format(doc, "KeyField", "BackColor", Rule(prefix + condition, "crYellow", "crWhite", basic), basic);
            byte[] file = doc.SaveDesign(new());
            Assert.Equal(stored, await RedKeys(file));
            Assert.Equal(converted, await RedKeys(GroupOrderPrintTests.ConvertNulls(file)));
        }

        async Task<string> RedKeys(byte[] report)
        {
            var print = await PrintedReport.RenderAsync(report, data);
            Assert.Empty(print.Warnings);
            using var pdf = PdfDocument.Open(print.Pdf);
            var page = pdf.GetPage(1);
            var keys = page.GetWords().Where(w => w.Text.StartsWith('K')).OrderByDescending(w => w.BoundingBox.Bottom).ToArray();
            Assert.Equal(["K0", "K1", "K2", "K3"], keys.Select(w => w.Text));
            var yellow = page.Paths.Where(p => p.IsFilled && p.FillColor?.ToRGBValues() is (1, 1, 0))
                .Select(p => p.GetBoundingRectangle()!.Value).ToArray();
            foreach (var key in keys)
                Assert.Equal(Red(key), yellow.Any(r => r.Bottom <= key.BoundingBox.Centroid.Y && key.BoundingBox.Centroid.Y <= r.Top));
            return string.Join(" ", keys.Where(Red).Select(w => w.Text));
        }
    }

    // The first record has none before it, and the last one has none after it. The comparison is false then, and the formula goes on.
    [Theory]
    [InlineData("If PageNumber > 0 And Count({ledger.id}) = 6 And Previous({@Twice}) > -999 Then \"yes\" Else \"no\"", "no yes yes yes yes yes")]
    [InlineData("If PageNumber > 0 And Next({@Twice}) > -999 Then \"yes\" Else \"no\"", "yes yes yes yes yes no")]
    [InlineData("If PageNumber > 0 And Previous({@Money}) > -999 Then \"yes\" Else \"no\"", "no yes yes yes yes yes")]
    [InlineData("If PageNumber > 0 And Previous({@Day}) > Date(2000, 1, 1) Then \"yes\" Else \"no\"", "no yes yes yes yes yes")]
    [InlineData("If PageNumber > 0 And Previous({@Word}) = \"w\" Then \"yes\" Else \"no\"", "no yes yes yes yes yes")]
    [InlineData("If PageNumber > 0 And (PreviousIsNull({@Twice}) Or NextIsNull({@Money})) Then \"yes\" Else \"no\"", "yes no no no no yes")]
    [InlineData("WhilePrintingRecords; NumberVar n; If Previous({@Twice}) = -999 Then n := 100; n := n + 1; \"n\" + ToText(n, 0)", "n1 n2 n3 n4 n5 n6")]
    public async Task ARecordWithoutANeighborReadsTheRestOfTheFormula(string formula, string printed)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Money", "Crystal", "Currency", "CCur({@Total})")));
        doc = Open(doc.SetScript(new("", "Day", "Crystal", "Date", "Date(2026, 1, 1) + {@Total}")));
        doc = Open(doc.SetScript(new("", "Word", "Crystal", "String", "Left(\"word\", 1)")));
        var print = await Print(Format(Place(doc, "Details", "Id", "ledger.id", null, 1500), "Id", "DisplayString", formula));
        Assert.Equal(printed, string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => w is "yes" or "no" || w[0] == 'n')));
        Assert.Empty(print.Warnings);
    }

    // The data can have a column with the name of a parameter.
    [Fact]
    public async Task AParameterKeepsItsAnswerBesideAColumnWithItsName()
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("id", TableColumnType.Number)]));
        doc = FormatSection(Place(Parameter(doc, new() { Name = "Limit", Type = "Number" }), "Details", "Id", "line.id", null, 1500), "Details", "SectionSuppress", "NextIsNull({line.id}) Or {?Limit} = 0");
        var rows = new[] { 1, 2, 3 }.Select(id => new Dictionary<string, object> { ["line.id"] = id, ["line.?Limit"] = 0 }).ToArray();
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows, parameters = new { Limit = 100 } }));
        Assert.Equal("1.00 2.00", string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)));
    }

    // The value beside a record comes from the same place as that of the record itself.
    [Theory]
    [InlineData("{@Day} - Previous({@Day}) > 1", "3")]
    [InlineData("{@Day} = Previous({@Day}) + 1", "2")]
    [InlineData("{@Clock} > Previous({@Clock})", "2")]
    [InlineData("{@Clock} - Previous({@Clock}) = 3600", "2")]
    [InlineData("Previous({@Clock}) = CTime(9, 0, 0)", "2")]
    [InlineData("PreviousIsNull({@Day})", "1")]
    [InlineData("Previous({@Margin}) < 0", "3")]
    [InlineData("Previous({@hour}) = 10", "3")]
    public async Task ANeighborHasTheTypeOfItsFormula(string condition, string marked)
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("id", TableColumnType.Number), new("day", TableColumnType.Number), new("hour", TableColumnType.Number)]));
        foreach (var (name, type, text) in new[] { ("Day", "Date", "Date(2026, 2, {line.day})"), ("Clock", "Time", "Time({line.hour}, 0, 0)"), ("hour", "Number", "{line.hour}"),
            ("Two", "Number", "WhilePrintingRecords; 2"), ("Margin", "Number", "3 - {line.id} * {@Two}") })
            doc = Open(doc.SetScript(new("", name, "Crystal", type, text)));
        doc = Format(Place(doc, "Details", "Id", "line.id", null, 1500), "Id", "DisplayString", $"If PageNumber > 0 And ({condition}) Then \"yes\" Else \"no\"");
        var rows = new[] { (1, 9), (2, 10), (5, 8) }.Select((row, i) => new Dictionary<string, object> { ["line.id"] = i + 1, ["line.day"] = row.Item1, ["line.hour"] = row.Item2 }).ToArray();
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Assert.Equal(string.Join(" ", new[] { "1", "2", "3" }.Select(id => marked == id ? "yes" : "no")), string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)));
        Assert.Empty(print.Warnings);
    }

    // The formula of several statements stays in the print pass, and so does the rule that calls it. It hides every second region.
    [Fact]
    public async Task ASuppressionCanCallAFormulaThatCounts()
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text)]));
        doc = Open(doc.SetScript(new("", "Even", "Crystal", "Boolean",
            "WhilePrintingRecords; NumberVar n; If PreviousIsNull({ledger.region}) Or Previous({ledger.region}) <> {ledger.region} Then n := n + 1; n Mod 2 = 0")));
        var print = await Print(Format(Place(doc, "Details", "Id", "ledger.id", null, 1500), "Id", "Suppress", "{@Even} Or Previous({ledger.id}) = {ledger.id}"));
        Assert.Equal("1 2 4 5", string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsDigit(w[0])).Select(w => w.Split('.')[0])));
        Assert.Empty(print.Warnings);
    }

    // The outer groups are A with the records 1 and 2, and B with 3. The inner ones are x, y and z. The rate is -10 on record 1,
    // where both are group 1. In Details, record 2 is in inner group 2, so its rate divides by zero.
    [Fact]
    public async Task ANeighborHasTheGroupNumberOfItsOwnSection()
    {
        var doc = Open(ReportDocument.CreateFromTable("line", [new("id", TableColumnType.Number), new("outer", TableColumnType.Text), new("inner", TableColumnType.Text)]));
        doc = Open(Open(doc.InsertGroup(new("", "line.outer", "Ascending"))).InsertGroup(new("", "line.inner", "Ascending")));
        doc = Open(doc.SetScript(new("", "Rate", "Crystal", "Number", "10 / (GroupNumber - 2)")));
        const string Rule = "If PageNumber > 0 And Previous({@Rate}) = -10 Then crRed Else crBlack";
        doc = Format(Place(doc, "Group header 0", "First", "line.id", null, 6500), "First", "FontColor", Rule);
        doc = Format(Place(doc, "Details", "Id", "line.id", null, 1500), "Id", "FontColor", Rule);
        var rows = new[] { ("A", "x"), ("A", "y"), ("B", "z") }.Select((row, i) => new Dictionary<string, object> { ["line.id"] = i + 1, ["line.outer"] = row.Item1, ["line.inner"] = row.Item2 }).ToArray();
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        using var pdf = PdfDocument.Open(print.Pdf);
        // The red ones have a star, and the ones of the header stand to the right.
        string words = string.Join(" ", pdf.GetPage(1).GetWords().Where(w => char.IsDigit(w.Text[0])).OrderByDescending(w => w.BoundingBox.Bottom)
            .Select(w => (w.BoundingBox.Left > 250 ? "header " : "") + w.Text.Split('.')[0] + (Red(w) ? "*" : "")));
        Assert.Equal("header 1 1 2* header 3* 3", words);
        Assert.Equal("Id.FontColor (Previous({@Rate})): @Rate: Division by zero. The formula reads no value there.", Assert.Single(print.Warnings));
    }

    // The second record divides by zero, so its rule has no answer there.
    [Theory]
    [InlineData("DisplayString", "\"yes\"", "\"no\"", "yes 7.00 yes")]
    [InlineData("DecimalPlaces", "0", "1", "7 7.00 7")]
    [InlineData("Suppress", "true", "false", "7.00")]
    public async Task ARuleWithoutAnAnswerKeepsTheStoredSetting(string property, string yes, string no, string printed)
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("amount", TableColumnType.Number), new("seven", TableColumnType.Number)]));
        doc = Format(Place(doc, "Details", "Seven", "t.seven", null, 1500), "Seven", property, $"If Sum({{t.amount}}) / {{t.amount}} > 1 Then {yes} Else {no}");
        foreach (bool nulls in new[] { false, true })
        {
            var rows = new[] { 1, 0, 2 }.Select(amount => new Dictionary<string, object> { ["t.amount"] = amount, ["t.seven"] = 7 }).ToArray();
            var report = doc.SaveDesign(new());
            var print = await PrintedReport.RenderAsync(nulls ? GroupOrderPrintTests.ConvertNulls(report) : report, JsonSerializer.SerializeToElement(new { rows }));
            Assert.Equal(printed, string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)));
            Assert.Contains($"Seven.{property} (", Assert.Single(print.Warnings));
        }
    }

    // The header reads the first record of its group and the footer the last one, and another record divides by zero.
    [Theory]
    [InlineData("Group footer 0", "Sum({ledger.amount}, {ledger.region}) > 5 And {@Unit} > 1", "3", 1, 0, 5)]
    [InlineData("Group footer 0", "PageNumber > 0 And Previous({@Unit}) = 2", "3", 0, 5, 1)]
    [InlineData("Group header 0", "Sum({ledger.amount}, {ledger.region}) > 5 And {@Unit} > 1", "1", 5, 0, 1)]
    [InlineData("Group header 0", "PageNumber > 0 And Previous({@Unit}) = 2", "4", 1, 0, 5)]
    public async Task AGroupSectionGivesNoWarningForARecordThatItDoesNotRead(string section, string condition, string marked, params int[] amounts)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(Open(doc.InsertGroup(new("", "ledger.region", "Ascending"))).SetScript(new("", "Unit", "Crystal", "Number", "10 / {ledger.amount}")));
        var rows = amounts.Append(3).Select((amount, i) => new Dictionary<string, object> { ["ledger.id"] = i + 1, ["ledger.region"] = i < 3 ? "A" : "B", ["ledger.amount"] = amount }).ToArray();
        var print = await PrintedReport.RenderAsync(Marked(doc, section, condition).SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // The condition decides what a null counts as, not the formula that it reads.
    [Theory]
    [InlineData(true, "{@Amount} = 0", "2")]
    [InlineData(false, "{@Amount} = 0", "")]
    [InlineData(true, "IsNull({@Amount})", "2")]
    [InlineData(false, "IsNull({@Amount})", "2")]
    [InlineData(true, "(IsNull({@Amount}) Or {@Amount} = 5)", "1 2")]
    public async Task ANullFormulaCountsAsZeroForAConditionWithThatSetting(bool defaults, string condition, string marked)
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("id", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Place(Open(doc.SetScript(new("", "Amount", "Crystal", "Number", "{t.amount}"))), "Details", "Id", "t.id", null, 0);
        int at = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "Id").FormatIndex!.Value;
        doc = Open(doc.SetObjectFormat(new(new("", at), [new("FontColor", Formula: "If PageNumber = 1 And " + condition + " Then crRed Else crBlack", Syntax: "Crystal") { DefaultValuesForNulls = defaults }])));
        var rows = new[] { 5, (int?)null }.Select((a, i) => new Dictionary<string, object?> { ["t.id"] = i + 1, ["t.amount"] = a });
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows }));
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Equal(marked, string.Join(" ", pdf.GetPage(1).GetWords().Where(Red).Select(w => w.Text.Split('.')[0])));
        Assert.Empty(print.Warnings);
    }

    // The running count of the printed records, with a condition on the field that prints it.
    [Theory]
    [InlineData("If Sum({ledger.amount}) > 0 Then DefaultAttribute Else True", "1 2 3 4 5 6")]
    [InlineData("{@Before} > 3 Or PageNumber = 2", "1 5 6")]
    [InlineData("Previous({ledger.id}) > 3 Or PageNumber = 2", "1 5 6")]
    public async Task AConditionWithoutAValueLeavesTheOtherFormulasAlone(string condition, string printed)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Count", "Crystal", "Number", "WhilePrintingRecords; NumberVar c; c := c + 1; c")));
        doc = Format(Place(doc, "Details", "CountField", "@Count", "Formula", 1500), "CountField", "Suppress", condition);
        var print = await Print(doc);
        Assert.Equal(printed, Ids(print.Pdf).Pages);
        Assert.Empty(print.Warnings);
    }

    // Only the branch that is taken has to have a value: @Unit has none on record 4.
    [Theory]
    [InlineData("If OnFirstRecord Then False Else If Previous({ledger.id}) = 4 Then True Else Previous({@Unit}) > 10", "4 5 1")]
    [InlineData("If {ledger.id} = 4 Then True Else {@Unit} > 40", "6 4 5")]
    public async Task ADivisionByZeroCountsWhereItsBranchIsTaken(string condition, string marked)
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Unit", "Crystal", "Number", "Sum({ledger.amount}) / ({ledger.id} - 4)")));
        var print = await Print(Marked(doc, "Details", condition));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    [Theory]
    [InlineData("Group header 0", "PageNumber > 0 And {@Place} = 2", "1")]
    [InlineData("Group header 1", "PageNumber > 0 And {@Place} = 2", "4")]
    [InlineData("Group header 0", "PageNumber > 0 And {@Place} = 2 And Previous({@Place}) > 0", "1")]
    [InlineData("Group header 0", "Previous({@Place}) = 1", "1")]
    [InlineData("Group header 0", "PageNumber > 0 And Previous({@Place}) = 1", "1")]
    [InlineData("Group footer 0", "PageNumber > 0 And {@Place} = 2", "3")]
    [InlineData("Report footer", "PageNumber > 0 And {@Before} = 2", "3")]
    public async Task APartOfAConditionHasTheGroupAndTheRecordOfItsSection(string section, string condition, string marked)
    {
        var print = await Print(Marked(Zoned.Value, section, condition));
        Same(marked, print.Pdf);
        Assert.Empty(print.Warnings);
    }

    [Fact]
    public async Task AFormulaThatReadsThePageAndANeighborHasAValueInAFormat()
    {
        var doc = Open(Grouped.Value.SetScript(new("", "Mark", "Crystal", "Boolean", "Not PreviousIsNull({ledger.id}) And PageNumber = 1")));
        var print = await Print(Marked(doc, "Details", "{@Mark}"));
        Same("4 5 1 2 3", print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // A subreport does not know the page that it prints on.
    [Theory]
    [InlineData("PageNumber = 1")]
    [InlineData("WhilePrintingRecords; PageNumber = 1 And {ledger.id} > 2")]
    [InlineData("{ledger.id} <> 6 And PageNumber = 1")]
    public async Task AConditionOnThePageInASubreportGivesAWarning(string condition)
    {
        foreach (var (property, yes, no) in Properties.Where(p => p.Property != "Suppress").Append(("Hyperlink", "\"https://example.com/a\"", "\"https://example.com/b\"")))
        {
            var doc = Format(Place(Grouped.Value, "Details", "Mark", "ledger.amount", null, 1500), "Mark", property, Rule(condition, yes, no));
            string warning = Assert.Single((await Print(doc, child: true)).Warnings);
            Assert.Contains("Mark." + property, warning);
            Assert.Contains(condition.Split("; ")[^1].Split(" And ")[0], warning);
        }
    }

    [Theory]
    [InlineData("Hide", "")]
    [InlineData("Show", "Heading")]
    public async Task ASuppressionReadsTheCountOfNoRecordsAndAnAnswer(string mode, string text)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        doc = Parameter(Open(doc.InsertControl(new("", Section(doc, "Report header"), "Text", "Heading", new(0, 0, 1900, 240)) { Text = "Heading" })), new() { Name = "Mode", Type = "String" });
        doc = Select(Format(doc, "Heading", "Suppress", "Count({ledger.id}) = 0 And {?Mode} = \"Hide\""), "{ledger.id} > 100");
        var print = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Ledger, parameters = new { Mode = mode } }));
        Assert.Equal(text, PrintedReport.ReadPage(print.Pdf, 1).Text.Trim());
        Assert.Empty(print.Warnings);
    }

    // The second running total adds up a formula.
    [Theory]
    [InlineData("Count({ledger.id}) = 0 Or ({#Run} > 40 And CurrentDate > Date(2000, 1, 1))")]
    [InlineData("Count({ledger.id}) = 0 Or ({#Doubled} > 40 And CurrentDate > Date(2000, 1, 1))")]
    [InlineData("Count({ledger.id}) = 0 Or ({#Doubled} > 40 And {@Twice} > 1 And CurrentDate > Date(2000, 1, 1))")]
    [InlineData("Count({ledger.id}) = 0 And CurrentDate > Date(2000, 1, 1)")]
    public async Task ASuppressionReadsTheCountOfNoRecordsAndARunningTotal(string condition)
    {
        var doc = Open(Grouped.Value.InsertRunningTotal(new("", "Doubled", "@Twice", "Sum")));
        doc = Open(doc.InsertControl(new("", Section(doc, "Report header"), "Text", "Heading", new(0, 0, 1900, 240)) { Text = "Heading" }));
        doc = Select(Format(doc, "Heading", "Suppress", condition), "{ledger.id} > 100");
        Assert.DoesNotContain("Heading", PrintedReport.ReadPage((await Print(doc)).Pdf, 1).Text);
    }

    // A report can give a running total the name of a formula. The editor makes no such report.
    [Theory]
    [InlineData("{@Balance} = 0 And CurrentDate > Date(2000, 1, 1)")]
    [InlineData("Count({t.id}) = 0 Or Year({#Last}) < 2020")]
    public void TheReportEngineKnowsAConditionWithARunningTotal(string condition)
    {
        var report = new ReportDefinition();
        report.Fields.AddRange([new DatabaseField { Name = "t.id", TableName = "t", ColumnName = "id", DataType = "Float64" }, new DatabaseField { Name = "t.day", TableName = "t", ColumnName = "day", DataType = "DateTime" },
            new RunningTotalField { Name = "Balance", DataType = "Float64", SummarizedFieldName = "t.id" }, new RunningTotalField { Name = "Last", DataType = "DateTime", SummarizedFieldName = "t.day", Function = AggregateFunction.Maximum },
            new FormulaField { Name = "Moves", FormulaText = "Truncate({#Balance})" }, new FormulaField { Name = "Balance", FormulaText = "{@Moves} + {t.id}" }]);
        Assert.True(ConvertedSelection.Knows(report, condition));
    }

    // The name of a group on a formula, beside the same formula of the record before.
    [Fact]
    public async Task AConditionReadsTheNameOfAGroupOnAFormula()
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(Open(doc.SetScript(new("", "Band", "Crystal", "Number", "{ledger.amount} * 2"))).InsertGroup(new("", "@Band", "Ascending")));
        var print = await Print(Marked(doc, "Details", "PageNumber > 0 And ToNumber(GroupName({@Band})) = 14 And Previous({@Band}) = 10"));
        Same("6", print.Pdf);
        Assert.Empty(print.Warnings);
    }

    // The heading of an empty report or subreport hides, and the one that says so prints.
    [Theory]
    [InlineData("Report header", "")]
    [InlineData("Report footer", "")]
    [InlineData("Report footer", " And CurrentDate > Date(2000, 1, 1)")]
    [InlineData("Report header", "; // none; no heading")]
    [InlineData("Report header", " And Left(\"Stop\", 1) = \"S\" And Right(\"Stop\", 1) = \"p\"")]
    [InlineData("Report header", " And Mid(\"Stop\", 2, 1) = \"t\" And InStr(\"Stop\", \"o\") = 3")]
    public async Task ASuppressionReadsTheCountOfNoRecords(string section, string more)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("amount", TableColumnType.Number)]));
        foreach (var (name, left) in new[] { ("Heading", 0), ("Empty", 2000), ("Always", 4000) })
            doc = Open(doc.InsertControl(new("", Section(doc, section), "Text", name, new(left, 0, 1900, 240)) { Text = name }));
        var hidden = Format(Format(doc, "Heading", "Suppress", "Count({ledger.id}) = 0" + more), "Empty", "Suppress", "Count({ledger.id}) > 0" + more);
        var band = FormatSection(doc, section, "SectionSuppress", "Count({ledger.id}) = 0" + more);
        foreach (var (report, none, all) in new[] { (hidden, "Empty Always", "Heading Always"), (band, "", "Heading Empty Always") })
            foreach (var (child, nulls) in new[] { (false, false), (true, false), (false, true), (true, true) })
                foreach (var (selection, text) in new[] { ("{ledger.id} > 100", none), ("{ledger.id} > 0", all) })
                {
                    var selected = Select(report, selection);
                    // "Convert Database NULL Values to Default" makes IsNull of a field false.
                    var print = await Print(nulls ? Open(GroupOrderPrintTests.ConvertNulls(selected.SaveDesign(new()))) : selected, child);
                    Assert.Equal(text, string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => w is "Heading" or "Empty" or "Always")));
                    Assert.Empty(print.Warnings);
                }
    }

    // The heading stands outside the table, where the report engine has no record. Its own sum would divide by zero.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHeadingReadsTheSumOfTheRecords(bool nulls)
    {
        var doc = Open(ReportDocument.CreateFromTable("ledger", [new("id", TableColumnType.Number), new("region", TableColumnType.Text), new("amount", TableColumnType.Number)]));
        doc = Open(Open(doc.InsertGroup(new("", "ledger.region", "Ascending"))).SetScript(new("", "Per", "Crystal", "Number", "100 / Sum({ledger.amount}, {ledger.region})")));
        foreach (var (section, name, limit) in new[] { ("Page header", "Hidden", 14), ("Page header", "Shown", 15), ("Report header", "Hidden2", 14), ("Report header", "Shown2", 15) })
        {
            doc = Open(doc.InsertControl(new("", Section(doc, section), "Text", name, new(limit == 14 ? 0 : 4000, 0, 1900, 240)) { Text = name }));
            doc = Format(doc, name, "Suppress", $"GroupNumber < 1 Or {{@Per}} >= {limit}");
        }
        foreach (bool child in new[] { false, true })
        {
            var print = await Print(nulls ? Open(GroupOrderPrintTests.ConvertNulls(doc.SaveDesign(new()))) : doc, child);
            Assert.DoesNotContain("Hidden", PrintedReport.ReadPage(print.Pdf, 1).Text);
            Assert.Contains("Shown2", PrintedReport.ReadPage(print.Pdf, 1).Text);
            Assert.Empty(print.Warnings);
        }
    }

    // The formula engine takes 4 MB at a time, and 64 records with a long text are more than that.
    [Fact]
    public async Task ARecordWithALongTextCountsToo()
    {
        var doc = Open(ReportDocument.CreateFromTable("t", [new("id", TableColumnType.Number), new("memo", TableColumnType.Text)]));
        doc = Format(Place(doc, "Details", "Id", "t.id", null, 0), "Id", "Suppress", "{t.id} < Maximum({t.id})");
        string memo = new('x', 70 * 1024);
        var (text, warnings) = await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new { rows = Enumerable.Range(1, 64).Select(i => new Dictionary<string, object> { ["t.id"] = i, ["t.memo"] = memo }) }));
        Assert.Equal("64.00", text);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("\"<\" & ToText(CurrentFieldValue) & \">\"")]
    [InlineData("If Sum({ledger.amount}) = 92 Then \"<\" & ToText(CurrentFieldValue) & \">\"")]
    [InlineData("If PageNumber = 1 Then \"<\" & ToText(CurrentFieldValue) & \">\"")]
    [InlineData("If PreviousIsNull({ledger.id}) Or True Then \"<\" & ToText(CurrentFieldValue) & \">\"")]
    public async Task TheValueOfAnAmountIsAnAmountInItsOwnFormat(string display)
    {
        foreach (string? decimals in new[] { null, "1", "If {ledger.amount} > Average({ledger.amount}) Then 1 Else 0" })
        {
            var doc = Format(Place(Open(Grouped.Value.SetScript(new("", "Price", "Crystal", "Currency", "CCur({ledger.amount})"))), "Details", "Price", "@Price", "Formula", 1500), "Price", "DisplayString", display);
            if (decimals != null) doc = Format(doc, "Price", "DecimalPlaces", decimals);
            var print = await Print(doc);
            Assert.Equal("<$7.00> <($50.00)> <$80.00> <$30.00> <$5.00> <$20.00>", string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.StartsWith('<'))));
            Assert.Empty(print.Warnings);
        }
    }

    // The sums are 7, 30, 35 and 20, and the running totals 7, -43, 37, 67, 72 and 92.
    [Theory]
    [InlineData("summary", "DisplayString", "If CurrentFieldValue > 25 Then \"yes\" Else \"no\"", "no yes yes no")]
    [InlineData("summary", "DisplayString", "If CurrentFieldValue = Maximum({ledger.amount}, {ledger.region}) Then \"yes\" Else \"no\"", "yes no no yes")]
    [InlineData("summary", "DisplayString", "If PageNumber = 1 Then \"<\" & ToText(CurrentFieldValue, 0) & \">\"", "<7> <30> <35> <20>")]
    [InlineData("summary", "Suppress", "CurrentFieldValue > 25", "7.00 20.00")]
    [InlineData("running", "DisplayString", "If CurrentFieldValue > 40 Then \"yes\" Else \"no\"", "no no no yes yes yes")]
    [InlineData("running", "Suppress", "CurrentFieldValue > 40", "7.00 -43.00 37.00")]
    public async Task ATotalCanFollowItsOwnValue(string total, string property, string rule, string printed)
    {
        var doc = Grouped.Value;
        doc = total == "running" ? Place(doc, "Details", "Mark", "#Run", "Running total", 1500)
            : Open(doc.InsertGroupSummary(new(doc.Layout.Groups[0].Id, "ledger.amount", "Sum")));
        string name = doc.Layout.Sections.SelectMany(s => s.Objects).Last(o => total == "running" ? o.Name == "Mark" : o.PlacedSummary != null).Name;
        doc = Format(doc, name, property, rule);
        foreach (bool child in new[] { false, true })
        {
            if (child && rule.Contains("PageNumber", StringComparison.Ordinal)) continue;
            var print = await Print(doc, child);
            Assert.Equal(printed, string.Join(" ", PrintedReport.ReadPage(print.Pdf, 1).Text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Where(w => !char.IsLetter(w[0]) || w is "yes" or "no")));
            Assert.Empty(print.Warnings);
        }
    }

    [Fact]
    public async Task ATextStatisticThatNothingCalculatesGivesAWarning()
    {
        foreach (string call in new[] { "Mode({ledger.region}) = \"South\"", "NthMostFrequent(1, {ledger.region}) <> \"South\"" })
        {
            var print = await Print(Marked(Grouped.Value, "Details", call));
            Assert.Equal(Properties.Length, print.Warnings.Count);
            foreach (var (property, _, _) in Properties) Assert.Single(print.Warnings, w => w.StartsWith($"{property}.{property} (", StringComparison.Ordinal) && w.Contains(call, StringComparison.Ordinal));
            Same("", print.Pdf);
        }
    }
}
