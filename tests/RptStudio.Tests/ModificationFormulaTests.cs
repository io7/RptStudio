using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;

namespace RptStudio.Tests;

// The expected text is SP40's on en-US; system-default dates follow the machine's locale.
[InvariantCulture]
public sealed partial class ModificationFormulaTests
{
    // Native clocks are local to the Contents stream of each report.
    internal static byte[] WithClock(byte[] report, string storage, int day, int seconds) =>
        NativeReportFixture.ReplaceContents(report, storage, envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var root = TslvReader.ReadAll(payload)[0];
            Assert.Equal(100, root.Tag);
            var header = root.Data.AsSpan();
            int frame = header.IndexOf(new byte[] { 0xf8, 0, 7, 0 });
            Assert.InRange(frame, 0, header.Length - 16);
            BinaryPrimitives.WriteInt32BigEndian(header[(frame + 8)..], day);
            BinaryPrimitives.WriteInt32BigEndian(header[(frame + 12)..], seconds);
            NativeControlWriter.Frame(root.Tag, root.Data).CopyTo(payload, root.StreamOffset);
            return ContentsCodec.Encode(payload, envelope);
        });

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"));

    private static ScriptChange Placed(ReportDocument doc, string scope, string field, string syntax, string source)
    {
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        return new(scope, field, syntax, "String", source) { Ordinal = layout.Scripts.Single(s => s.Name == field).Ordinal };
    }

    [Theory]
    [InlineData("Crystal")]
    [InlineData("Basic")]
    public async Task SavedDateAndTimeKeepTheirTypesThroughANamedReferenceAndReopen(string syntax)
    {
        string assign = syntax == "Basic" ? "Formula = " : "";
        int day = new DateOnly(2002, 3, 4).DayNumber + 1_721_425;
        var bytes = WithClock(Fixture("BasicSyntax"), "", day, 11_045);
        bytes = ReportDocument.Open(bytes).SetScript(new("", "StoredDate", syntax, "Auto", assign + "ModificationDate"));
        bytes = ReportDocument.Open(bytes).SetScript(new("", "StoredTime", syntax, "Auto", assign + "ModificationTime()"));
        var doc = ReportDocument.Open(bytes);
        Assert.Equal("Date", doc.Layout.Scripts.Single(s => s.Name == "StoredDate").ResultType);
        Assert.Equal("Time", doc.Layout.Scripts.Single(s => s.Name == "StoredTime").ResultType);

        foreach (string invalid in new[] { "ModificationDate(1)", "ModificationTime(1)", "Day({@StoredTime})", "Hour({@StoredDate})" })
        {
            var change = Placed(doc, "", "BasicHello", syntax, assign + "ToText(" + invalid + ")");
            Assert.Throws<ArgumentException>(() => doc.CheckScript(change));
        }

        var placed = Placed(doc, "", "BasicHello", syntax, assign + """ToText({@StoredDate} + {@StoredTime}, "yyyy-MM-dd HH:mm:ss")""");
        bytes = doc.SetScript(placed);
        doc = ReportDocument.Open(bytes);
        Assert.Equal(placed.Text, doc.Layout.Scripts.Single(s => s.Name == placed.Name).Text);
        const string row = """{"customer.name":"Marker","customer.tier":"A","customer.credit_limit":12,"reportDate":"2050-09-08"}""";
        const string expected = "2002-03-04 03:04:05";
        Assert.Contains(doc.PreviewRow("", row).Sections.SelectMany(s => s.Objects), o => o.Text == expected);
        using var data = JsonDocument.Parse("""{"reportDate":"2050-09-08","rows":[""" + row + "]}");
        var printed = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(printed.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(printed.Pdf, 1).Text);
    }

    [Theory]
    [InlineData(0, 90_000, -4713, 1, 1, 25, 0, 0)]
    [InlineData(1_721_423, 0, 1, 1, 1, 0, 0, 0)]
    [InlineData(2_299_159, 1, 1582, 10, 4, 0, 0, 1)]
    [InlineData(2_299_160, 86_399, 1582, 10, 15, 23, 59, 59)]
    public void RawClockUsesCrystalsCalendarAndRetainsStoredHours(int day, int seconds, int year, int month, int date, int hour, int minute, int second)
    {
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", day, seconds));
        string expression = FormattableString.Invariant($"If Year(ModificationDate) = {year} And Month(ModificationDate) = {month} And Day(ModificationDate) = {date} And Hour(ModificationTime) = {hour} And Minute(ModificationTime) = {minute} And Second(ModificationTime) = {second} Then \"ClockMatches\" Else \"OtherClock\"");
        doc = ReportDocument.Open(doc.SetScript(Placed(doc, "", "BasicHello", "Crystal", expression)));
        Assert.Contains(doc.PreviewRow("", """{"customer.name":"Marker"}""").Sections.SelectMany(s => s.Objects), o => o.Text == "ClockMatches");
    }

    [Theory]
    [InlineData("Crystal")]
    [InlineData("Basic")]
    public async Task SectionConditionUsesTheSavedClockWhenItFiltersIndividualRows(string syntax)
    {
        int day = new DateOnly(2002, 3, 4).DayNumber + 1_721_425;
        var bytes = WithClock(Fixture("ReportCustomer"), "", day, 11_045);
        var doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(new("", "StoredDay", "Crystal", "Date", "ModificationDate()"));
        doc = ReportDocument.Open(bytes);
        var target = new FormatTarget("", Section: 2);
        string source = (syntax == "Basic" ? "Formula = " : "") +
            """Year({@StoredDay}) = 2002 And Hour(ModificationTime) = 3 And {CReport_Models_Customer.CustomerName} = "Alder Cycles" """;
        bytes = doc.SetObjectFormat(new(target, [new("SectionSuppress", Formula: source, Syntax: syntax)]));
        var data = JsonSerializer.SerializeToElement(new { reportDate = "2050-09-08", rows = new[] {
            new { CustomerID = 1, CustomerName = "Alder Cycles" }, new { CustomerID = 2, CustomerName = "Pine Leaf" } } });
        async Task<string> Print(byte[] report)
        {
            var pdf = await PrintedReport.RenderAsync(report, data);
            Assert.Empty(pdf.Warnings);
            return PrintedReport.ReadPage(pdf.Pdf, 1).Text;
        }
        string first = await Print(bytes);
        Assert.DoesNotContain("Alder Cycles", first);
        Assert.Contains("Pine Leaf", first);
        Assert.Contains("Alder Cycles", await Print(WithClock(bytes, "", day, 0)));
    }

    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Crystal", true)]
    [InlineData("Basic", false)]
    [InlineData("Basic", true)]
    public async Task HeaderSuppressionUsesItsSavedClockEvenWithoutSelectedRecords(string syntax, bool named)
    {
        int day = new DateOnly(2002, 3, 4).DayNumber + 1_721_425;
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", day, 11_045));
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Text", "HeaderMarker", new(0, 0, 3000, 240), "Saved clock header")));
        string assign = syntax == "Basic" ? "Formula = " : "";
        doc = ReportDocument.Open(doc.SetScript(new("", "StoredDate", syntax, "Date", assign + "ModificationDate")));
        string clock = named ? "{@StoredDate}" : "ModificationDate";
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        doc = ReportDocument.Open(doc.SetScript(new("", selection.Name, "Crystal", "Boolean", """{customer.name} = "Included" """)
            { Kind = selection.Kind, Ordinal = selection.Ordinal }));
        foreach (bool hidden in new[] { true, false })
        {
            string formula = assign + $"Year({clock}) {(hidden ? "=" : "<>")} 2002";
            var report = doc.SetObjectFormat(new(new("", Section: 0), [new("SectionSuppress", Formula: formula, Syntax: syntax)]));
            foreach (var data in new[] { "{}", """{"rows":[]}""", """{"rows":[{"customer.name":"Excluded"}]}""", """{"rows":[{"customer.name":"Included"}]}""" })
                Assert.Equal(!hidden, (await PrintHeading(report, data)).Contains("Saved clock header"));
        }
    }

    [Theory]
    [InlineData("Crystal", false)]
    [InlineData("Basic", true)]
    public async Task LinkedChildHeaderFollowsTheChildClockWhenTheParentLinkMatchesNoRows(string syntax, bool named)
    {
        int day = new DateOnly(2002, 3, 4).DayNumber + 1_721_425;
        int childDay = new DateOnly(2013, 4, 5).DayNumber + 1_721_425;
        var bytes = WithClock(WithClock(Fixture("SharedInvoices"), "", day, 11_045), "Subdocument 1", childDay, 22_089);
        var doc = ReportDocument.Open(bytes);
        doc = ReportDocument.Open(doc.InsertControl(new("/1", 0, "Text", "ChildMarker", new(0, 0, 3400, 230), "Child clock header")));
        doc = ReportDocument.Open(doc.InsertControl(new("/1", 3, "Text", "FooterMarker", new(0, 0, 3400, 230), "Child clock footer")));
        string assign = syntax == "Basic" ? "Formula = " : "";
        doc = ReportDocument.Open(doc.SetScript(new("/1", "StoredDate", syntax, "Date", assign + "ModificationDate")));
        string clock = named ? "{@StoredDate}" : "ModificationDate";
        const string data = """
            {"reportDate":"2050-09-08","rows":[{"customer.customer_id":1,"customer.name":"Example","customer.account_code":"EX"}],
             "subreports":{"/1":[{"invoice.invoice_id":85,"invoice.customer_id":99,"invoice.amount_gross":100}]}}
            """;
        foreach (bool hidden in new[] { true, false })
        {
            string formula = assign + $"Year({clock}) {(hidden ? "=" : "<>")} 2013";
            bytes = doc.SetObjectFormat(new(new("/1", Section: 0), [new("SectionSuppress", Formula: formula, Syntax: syntax)]));
            var text = await PrintHeading(bytes, data);
            Assert.Contains("Child clock footer", text);
            Assert.Equal(!hidden, text.Contains("Child clock header"));
        }
    }

    [Theory]
    [InlineData("Crystal")]
    [InlineData("Basic")]
    public async Task HeaderColorAndPageBreakUseTheSavedClockOnAnEmptyReport(string syntax)
    {
        var doc = ReportDocument.Open(Fixture("BasicSyntax"));
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Text", "HeaderMarker", new(0, 0, 3000, 240), "Saved clock header")));
        string condition = "Year(ModificationDate) = 2002";
        string color = syntax == "Basic" ? $"Formula = IIf({condition}, crRed, crBlue)" : $"If {condition} Then crRed Else crBlue";
        byte[] report = doc.SetObjectFormat(new(new("", Section: 0),
            [new("SectionBackColor", Formula: color, Syntax: syntax),
             new("NewPageAfter", Formula: (syntax == "Basic" ? "Formula = " : "") + condition, Syntax: syntax)]));
        using var data = JsonDocument.Parse("""{"rows":[],"reportDate":"2050-09-08"}""");
        foreach (int year in new[] { 2002, 2013 })
        {
            var bytes = WithClock(report, "", new DateOnly(year, 3, 4).DayNumber + 1_721_425, 11_045);
            var result = await PrintedReport.RenderAsync(bytes, data.RootElement);
            Assert.Empty(result.Warnings);
            using var pdf = PdfDocument.Open(result.Pdf);
            Assert.Equal(year == 2002 ? 2 : 1, pdf.NumberOfPages);
            Assert.Contains(pdf.GetPage(1).Paths, path => path.IsFilled && path.FillColor?.ToRGBValues() is { } rgb &&
                rgb.g < 0.01 && (year == 2002 ? rgb.r > 0.99 && rgb.b < 0.01 : rgb.r < 0.01 && rgb.b > 0.99));
        }
    }

    [Theory]
    [InlineData("Crystal")]
    [InlineData("Basic")]
    public async Task TypedHeadingsKeepTheSavedClockWithZeroRowsOrAfterFiltering(string syntax)
    {
        string assign = syntax == "Basic" ? "Formula = " : "";
        var bytes = WithClock(Fixture("BasicSyntax"), "", new DateOnly(2002, 3, 4).DayNumber + 1_721_425, 11_045);
        var doc = ReportDocument.Open(bytes);
        foreach (var (name, formula, left) in new[] {
            ("StoredDate", "ModificationDate", 0), ("StoredTime", "ModificationTime", 2600), ("StoredPair", "{@StoredDate} + {@StoredTime}", 5200) })
        {
            doc = ReportDocument.Open(doc.SetScript(new("", name, syntax, "Auto", assign + formula)));
            doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", "Heading" + name, new(left, 0, 3000, 270))
                { BindingKind = "Formula", Binding = "@" + name }));
        }
        foreach (var rows in new[] { "{}", """{"rows":[]}""", """{"rows":[{"customer.name":"Example"}]}""" })
        {
            var report = doc.SaveDesign(new());
            Assert.Contains("3/4/2002 3:04:05AM", await PrintHeading(report, rows));
        }
        var selection = doc.Layout.Scripts.Single(s => s.Kind == "Record selection");
        var filtered = doc.SetScript(new("", selection.Name, "Crystal", "Boolean", """{customer.name} = "FilteredOnly" """)
            { Ordinal = selection.Ordinal, Kind = selection.Kind });
        var text = await PrintHeading(filtered, """{"rows":[{"customer.name":"Example"}]}""");
        Assert.Contains("3/4/2002 3:04:05AM", text);
        Assert.DoesNotContain("Example", text);
    }

    [Theory]
    [InlineData(0, 90_000, "-4713-Jan-01", "1.00.00", "1:00:00AM")]
    [InlineData(2_452_337, 11_045, "2002-Mar-04", "3.04.05", "3:04:05AM")]
    public async Task EachTypedHeadingUsesItsOwnNativeDisplayFormat(int day, int seconds, string date, string time, string defaultTime)
    {
        var doc = ReportDocument.Open(WithClock(Fixture("BasicSyntax"), "", day, seconds));
        foreach (var (name, expression, left) in new[] { ("StoredDate", "ModificationDate", 0), ("StoredTime", "ModificationTime", 3600) })
        {
            doc = ReportDocument.Open(doc.SetScript(new("", name, "Crystal", "Auto", expression)));
            doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", name + "Heading", new(left, 0, 3000, 240))
                { BindingKind = "Formula", Binding = "@" + name }));
            var target = new FormatTarget("", doc.Layout.Sections[0].Objects.Single(o => o.Name == name + "Heading").FormatIndex!.Value);
            doc = ReportDocument.Open(doc.SetObjectFormat(new(target, name == "StoredDate" ?
                [new("SystemDefaults", "false"), new("DateOrder", "0"), new("Month", "2"), new("FirstDateSeparator", "-"), new("SecondDateSeparator", "-")] :
                [new("SystemDefaults", "false"), new("TimeBase", "1"), new("HourSeparator", "."), new("MinuteSeparator", ".")])));
        }
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", "SecondTimeHeading", new(7100, 0, 3000, 240))
            { BindingKind = "Formula", Binding = "@StoredTime" }));
        var text = await PrintHeading(doc.SaveDesign(new()), """{"rows":[]}""");
        Assert.Contains(date, text);
        Assert.Contains(time, text);
        Assert.Contains(defaultTime, text);
    }

    private static async Task<string> PrintHeading(byte[] report, string json)
    {
        using var data = JsonDocument.Parse(json);
        var printed = await PrintedReport.RenderAsync(report, data.RootElement);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    [Fact]
    public async Task RecordTimeCurrencyAndSavedClockSurviveInTheSamePrintFormula()
    {
        var bytes = WithClock(Fixture("BasicSyntax"), "", new DateOnly(2002, 3, 4).DayNumber + 1_721_425, 11_045);
        var doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(new("", "CapturedRate", "Crystal", "Currency", "WhileReadingRecords; CCur({customer.credit_limit})"));
        doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(Placed(doc, "", "BasicHello", "Crystal",
            """If Year(ModificationDate) = 2002 Then "Rate " & {@CapturedRate} Else "WrongClock" """));
        using var data = JsonDocument.Parse("""
            {"reportDate":"2050-09-08","rows":[{"customer.name":"A","customer.tier":"A","customer.credit_limit":12.34},
                                                {"customer.name":"B","customer.tier":"B","customer.credit_limit":56.78}]}
            """);
        var printed = await PrintedReport.RenderAsync(bytes, data.RootElement);
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("Rate $12.34", text);
        Assert.Contains("Rate $56.78", text);
    }

    [Fact]
    public async Task LinkedChildAndMainPrintUsingTheirOwnSavedClocks()
    {
        var bytes = WithClock(Fixture("SharedInvoices"), "", new DateOnly(2002, 3, 4).DayNumber + 1_721_425, 11_045);
        bytes = WithClock(bytes, "Subdocument 1", new DateOnly(2013, 4, 5).DayNumber + 1_721_425, 22_089);
        var doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(new("", "PrintedDay", "Crystal", "Number", "WhilePrintingRecords; Year(ModificationDate) + PageNumber"));
        doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(Placed(doc, "", "SharedRead", "Crystal",
            """WhilePrintingRecords; If {@PrintedDay} = 2003 And Hour(ModificationTime) = 3 Then "MainClock" Else "WrongMain" """));
        doc = ReportDocument.Open(bytes);
        bytes = doc.SetScript(Placed(doc, "/1", "SharedAccumulate", "Basic",
            "WhilePrintingRecords\nIf Year(ModificationDate) = 2013 And Second(ModificationTime) = 9 Then\nFormula = \"ChildClock\"\nElse\nFormula = \"WrongChild\"\nEnd If"));
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();
        data["reportDate"] = "2050-09-08";
        var printed = await PrintedReport.RenderAsync(bytes, JsonSerializer.SerializeToElement(data));
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("MainClock", text);
        Assert.Contains("ChildClock", text);
        Assert.DoesNotContain("Wrong", text);
    }
}
