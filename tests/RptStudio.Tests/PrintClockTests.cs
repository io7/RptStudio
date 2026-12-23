using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class PrintClockTests
{
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"));

    private static ReportDocument Change(ReportDocument doc, string scope, string name, string syntax, string text)
    {
        var layout = scope.Length == 0 ? doc.Layout : doc.Layout.Subreports.Single(s => s.Id == scope).Layout;
        var field = layout.Scripts.Single(s => s.Name == name);
        return ReportDocument.Open(doc.SetScript(new(scope, name, syntax, "String", text) { Ordinal = field.Ordinal }));
    }

    [Theory]
    [InlineData("Crystal", "00:00:07")]
    [InlineData("Basic", "14:07:09")]
    public async Task ReopenedNamedFormulasUseTheSameClockForRowsAndPrinting(string syntax, string time)
    {
        var doc = ReportDocument.Open(Fixture("BasicSyntax"));
        string assign = syntax == "Basic" ? "Formula = " : "";
        foreach (var (name, function, type) in new[] { ("DayOfPrint", "PrintDate", "Date"), ("TimeOfPrint", "CurrentTime", "Time"),
            ("Stamp", "CurrentDateTime", "DateTime"), ("TimeText", "Now", "String") })
        {
            doc = ReportDocument.Open(doc.SetScript(new("", name, syntax, "Auto", assign + function)));
            Assert.Equal(type, doc.Layout.Scripts.Single(s => s.Name == name).ResultType);
        }
        var bad = new ScriptChange("", "BadClock", syntax, "Auto", assign + "Hour(Now)");
        Assert.Contains("A time is required", Assert.Throws<ArgumentException>(() => doc.CheckScript(bad)).Message);
        foreach (string function in new[] { "CurrentDate", "CurrentDateTime", "CurrentTime", "Now", "PrintDate", "PrintTime", "Today" })
        {
            Assert.Equal("Formula checked.", doc.CheckScript(bad with { Text = assign + function + "()" }));
            var invalid = bad with { Text = assign + function + "(1)" };
            Assert.Contains("Too many arguments", Assert.Throws<ArgumentException>(() => doc.CheckScript(invalid)).Message);
        }
        string length = syntax == "Basic" ? "Len" : "Length";
        foreach (string value in new[] { "Today", "PrintTime", "CurrentDateTime", "1", "True" })
        {
            var invalid = bad with { Text = assign + $"{length}({value})" };
            Assert.Contains("A string is required", Assert.Throws<ArgumentException>(() => doc.CheckScript(invalid)).Message);
        }
        Assert.Equal("Formula checked.", doc.CheckScript(bad with { Text = assign + $"{length}(Now)" }));
        doc = Change(doc, "", "BasicHello", syntax, assign + """ToText({@DayOfPrint} + {@TimeOfPrint}, "yyyy-MM-dd HH:mm:ss")""");
        doc = Change(doc, "", "BasicTierLabel", syntax, assign + """
            ToText(Hour(PrintTime), 0, "") & "|" & ToText(Day(Today), 0, "") & "|" & ToText(Second({@Stamp}), 0, "")
            """);
        using var input = JsonDocument.Parse("""{"customer.name":"Example","customer.account_code":"Fixture","customer.tier":"A","customer.credit_limit":3}""");
        var row = input.RootElement;
        const string date = "2004-02-29";
        var clock = TimeOnly.ParseExact(time, "HH:mm:ss", CultureInfo.InvariantCulture);
        string stamp = date + " " + time, parts = $"{clock.Hour}|29|{clock.Second}";
        var preview = doc.PreviewRow("", JsonSerializer.Serialize(new { reportDate = date, reportTime = time, row }));
        Assert.Empty(preview.Diagnostics);
        var objects = preview.Sections.SelectMany(s => s.Objects).ToArray();
        Assert.Contains(objects, o => o.Text == stamp);
        Assert.Contains(objects, o => o.Text == parts);
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(new {
            reportDate = date, reportTime = time, rows = new[] { row } }));
        Assert.Empty(printed.Warnings);
        var text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains(time, text);
        Assert.Contains(parts, text);

        doc = Change(doc, "", "BasicHello", syntax, assign + """ "N" & {@TimeText} & "X" """);
        var started = DateTime.Now;
        var timeOnly = doc.PreviewRow("", JsonSerializer.Serialize(new { reportTime = time, row }));
        var completed = DateTime.Now;
        var shown = timeOnly.Sections.SelectMany(s => s.Objects).Single(o => o.Text is { } text && text.StartsWith("N") && text.EndsWith("X")).Text;
        var possibleTimes = Enumerable.Range(0, (int)(completed - started).TotalSeconds + 2)
            .Select(s => "N" + Majorsilence.Crystal.Parser.MachineFormats.Current.ClockText(started.AddSeconds(s)) + "X");
        Assert.Contains(shown, possibleTimes);
    }

    [Fact]
    public void LegacyNowUsesTheLocalStartTimeWhenTheReportHasAFixedClock()
    {
        var local = new DateTime(2026, 12, 6, 5, 34, 32);
        var clock = new PrintClock(new(2004, 7, 14), new(13, 24, 36), local);
        using var data = JsonDocument.Parse("{}");
        var rules = new List<FormulaEngine.Rule> {
            new("text", new("Now")), new("hour", new("Hour(PrintTime)")), new("year", new("Year(CurrentDateTime)")) };
        var results = FormulaEngine.EvaluateRows([data.RootElement], new Dictionary<string, ReportFormula>(), rules, clock, false)[0];
        Assert.Equal(Majorsilence.Crystal.Parser.MachineFormats.Current.ClockText(local), results["text"].Value.GetString());
        Assert.Equal(13, results["hour"].Value.GetDouble());
        Assert.Equal(2004, results["year"].Value.GetDouble());
    }

    // SP40 printed "N6:41:47 AMX" for "N" & Now & "X" on an en-US workstation (the SET-PRINT-DATE-AND-TIME
    // archive of 6 December 2026, six designs): the workstation's own time format, with an ordinary space.
    // A machine without a culture prints en-US's formats, as its placed times do. Other cultures are unmeasured.
    [Theory]
    [InlineData("", 6, "6:41:47 AM")]
    [InlineData("en-US", 6, "6:41:47 AM")]
    [InlineData("", 0, "12:41:47 AM")]
    [InlineData("en-US", 18, "6:41:47 PM")]
    [InlineData("nb-NO", 6, "06:41:47")]
    [InlineData("de-DE", 18, "18:41:47")]
    public void NowIsTheWorkstationsTimeFormat(string culture, int hour, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            var clock = new PrintClock(new(2004, 7, 14), new(13, 24, 36), new DateTime(2026, 12, 6, hour, 41, 47));
            var rules = new List<FormulaEngine.Rule> { new("text", new("Now")), new("hour", new("Hour(CTime(Now))")) };
            var results = FormulaEngine.EvaluateRows([JsonSerializer.SerializeToElement(new { })], new Dictionary<string, ReportFormula>(), rules, clock, false)[0];
            Assert.Equal(expected, results["text"].Value.GetString());
            Assert.Null(results["hour"].Error);
            Assert.Equal(hour, results["hour"].Value.GetDouble());
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void InvalidStoredTimeOnlyAffectsFormulasThatReadIt()
    {
        var local = new DateTime(2026, 12, 6, 5, 34, 32);
        var clock = new PrintClock(null, null, local, new(new DateOnly(2004, 7, 14).DayNumber + 1_721_425, -1));
        var rules = new List<FormulaEngine.Rule> {
            new("number", new("6 * 7")), new("day", new("Year(Today)")), new("now", new("Now")),
            new("time", new("PrintTime")), new("both", new("CurrentDateTime")) };
        var answers = FormulaEngine.EvaluateRows([JsonSerializer.SerializeToElement(new { })], new Dictionary<string, ReportFormula>(), rules, clock, false)[0];
        Assert.Equal(42, answers["number"].Value.GetDouble());
        Assert.Equal(2004, answers["day"].Value.GetDouble());
        Assert.Equal(Majorsilence.Crystal.Parser.MachineFormats.Current.ClockText(local), answers["now"].Value.GetString());
        Assert.Contains("out of range", answers["time"].Error);
        Assert.Contains("out of range", answers["both"].Error);
    }

    [Fact]
    public async Task PrintTimeAndRecordNumberShareTheParentClockWithEachChild()
    {
        var doc = ReportDocument.Open(Fixture("SharedInvoices"));
        doc = Change(doc, "", "LblTitle", "Crystal", """ "Owner" & ToText(Hour(CurrentDateTime),0,"") """);
        doc = Change(doc, "/1", "SharedAccumulate", "Crystal", """
            WhilePrintingRecords;
            "Child" & ToText(Hour(PrintTime),0,"") & "At" & ToText(RecordNumber,0,"")
            """);
        var rows = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();
        rows["reportDate"] = "2033-01-02";
        rows["reportTime"] = "23:04:05";
        var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(rows));
        Assert.Empty(printed.Warnings);
        string text = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("Owner23", text);
        Assert.Contains("Child23At1", text);
    }

    internal static byte[] SetNativePrintClock(byte[] bytes, string storage, DateOnly day, TimeOnly time, bool useFixed) =>
        NativeReportFixture.ReplaceContents(bytes, storage, envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var header = TslvReader.ReadAll(payload)[0];
            int frame = header.Data.AsSpan().IndexOf(new byte[] { 0xf8, 0, 7, 0 });
            Assert.InRange(frame, 16, header.Data.Length - 26);
            var clock = header.Data.AsSpan(frame - 16);
            BinaryPrimitives.WriteInt32BigEndian(clock, day.DayNumber + 1_721_425);
            BinaryPrimitives.WriteInt32BigEndian(clock[4..], time.Hour * 3600 + time.Minute * 60 + time.Second);
            BinaryPrimitives.WriteUInt16BigEndian(clock[8..], useFixed ? (ushort)1 : (ushort)0);
            NativeControlWriter.Frame(header.Tag, header.Data).CopyTo(payload, header.StreamOffset);
            return ContentsCodec.Encode(payload, envelope);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TheMainReportsPrintDateAlsoAppliesToEveryEmbeddedReport(bool mainFixed, bool childFixed)
    {
        var native = SetNativePrintClock(Fixture("SharedInvoices"), "", new(2004, 7, 14), new(13, 24, 36), mainFixed);
        native = SetNativePrintClock(native, "Subdocument 1", new(2011, 2, 3), new(19, 42, 55), childFixed);
        var doc = ReportDocument.Open(native);
        const string year = """ToText(Year(PrintDate),0,"")""";
        doc = Change(doc, "", "LblTitle", "Crystal", "\"Owner\" & " + year);
        doc = Change(doc, "/1", "SharedAccumulate", "Crystal", "WhilePrintingRecords; \"Child\" & " + year);
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        var childRow = data.RootElement.GetProperty("subreports").GetProperty("/1")[0];
        int firstYear = DateTime.Now.Year;
        var result = await PrintedReport.RenderAsync(doc.SaveDesign(new()), data.RootElement);
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1).Text;
        var printedYear = Assert.Single(mainFixed ? [2004] : Enumerable.Range(firstYear, DateTime.Now.Year - firstYear + 1),
            candidate => page.Contains("Owner" + candidate));
        Assert.Contains("Child" + printedYear, page);
        int previewStart = DateTime.Now.Year;
        var preview = doc.PreviewRow("/1", childRow.GetRawText());
        var possible = mainFixed ? [2004] : Enumerable.Range(previewStart, DateTime.Now.Year - previewStart + 1);
        Assert.Contains(preview.Sections.SelectMany(s => s.Objects), f => possible.Any(y => f.Text == "Child" + y));
    }

    [Theory]
    [InlineData(null, null, "2004|13")]
    [InlineData("2010-08-15", null, "2010|13")]
    [InlineData(null, "23:04:05", "2004|23")]
    [InlineData("2010-08-15", "23:04:05", "2010|23")]
    public async Task OnDemandSubreportUsesTheMainReportsClock(string? date, string? time, string expected)
    {
        var native = SetNativePrintClock(Fixture("SharedInvoices"), "", new(2004, 7, 14), new(13, 24, 36), true);
        native = SetNativePrintClock(native, "Subdocument 1", new(2011, 2, 3), new(19, 42, 55), true);
        var doc = Change(ReportDocument.Open(native), "/1", "SharedAccumulate", "Crystal",
            """WhilePrintingRecords; ToText(Year(PrintDate),0,"") & "|" & ToText(Hour(PrintTime),0,"")""");
        var sub = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        var template = doc.SetObjectFormat(new(new("", sub.FormatIndex!.Value), [new("OnDemand", "true")]));
        var input = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")))!.AsObject();
        if (date != null) input["reportDate"] = date;
        if (time != null) input["reportTime"] = time;
        var data = JsonSerializer.SerializeToElement(input);
        var main = await PrintedReport.RenderAsync(template, data);
        Assert.NotEmpty(main.Links);
        var child = await SubreportPreview.RenderAsync(template, data, [main.Links[0].Target]);
        Assert.Empty(child.Warnings);
        Assert.Contains(expected, PrintedReport.ReadPage(child.Pdf, 1).Text);
    }

    [Fact]
    public async Task CurrentModeInAnOnDemandTabUsesTheTimeFromItsPrintedPage()
    {
        var template = SetNativePrintClock(Fixture("SharedInvoices"), "", new(2004, 7, 14), new(13, 24, 36), false);
        var doc = Change(ReportDocument.Open(template), "/1", "SharedAccumulate", "Crystal",
            """WhilePrintingRecords; "S" & ToText(Second(CurrentDateTime),0,"") & "N" & Now & "Z" """);
        var placement = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.Kind == "Subreport");
        template = doc.SetObjectFormat(new(new("", placement.FormatIndex!.Value), [new("OnDemand", "true")]));
        using var data = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "SharedInvoices.json")));
        long start = DateTimeOffset.Now.ToUnixTimeSeconds();
        var main = await PrintedReport.RenderAsync(template, data.RootElement);
        var link = main.Links.First().Target;
        Assert.InRange(link.StartedAtUnixSeconds!.Value, start, DateTimeOffset.Now.ToUnixTimeSeconds());

        // Reopen a link from an earlier render without changing the machine's clock.
        var earlier = new DateTime(2013, 8, 15, 18, 19, 20, DateTimeKind.Local);
        var restored = link with { StartedAtUnixSeconds = new DateTimeOffset(earlier).ToUnixTimeSeconds() };
        var opened = DateTime.Now;
        var child = await SubreportPreview.RenderAsync(template, data.RootElement, [restored]);
        var completed = DateTime.Now;
        Assert.Empty(child.Warnings);
        string text = PrintedReport.ReadPage(child.Pdf, 1).Text;
        var possible = Enumerable.Range(0, (int)(completed - opened).TotalSeconds + 2)
            .Select(i => "S20N" + Majorsilence.Crystal.Parser.MachineFormats.Current.ClockText(opened.AddSeconds(i)) + "Z");
        Assert.Contains(possible, marker => text.Contains(marker));
    }

    [Fact]
    public void CrossTabGroupsUseTheSavedPrintTimeAndThePreviewOverride()
    {
        var native = SetNativePrintClock(Fixture("InvoiceAging"), "", new(2004, 7, 14), new(13, 24, 36), true);
        var doc = Change(ReportDocument.Open(native), "", "AgingBucket", "Crystal", """ToText(CurrentDateTime,"yyyy-MM-dd HH:mm:ss")""");
        var grid = Assert.Single(doc.Layout.Sections.SelectMany(s => s.Objects), o => o.CrossTab != null);
        var data = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "AgingInvoices.json")))!.AsObject();
        data.Remove("reportDate");
        Assert.Equal("2004-07-14 13:24:36", doc.PreviewCrossTab(grid.Id, data.ToJsonString()).Rows[0][0]);
        data["reportTime"] = "23:04:05";
        Assert.Equal("2004-07-14 23:04:05", doc.PreviewCrossTab(grid.Id, data.ToJsonString()).Rows[0][0]);
    }

    [Fact]
    public async Task ExplicitDateOrTimeReplacesJustThatPartOfTheStoredPrintClock()
    {
        var native = SetNativePrintClock(Fixture("BasicSyntax"), "", new(2004, 7, 14), new(13, 24, 36), true);
        var doc = Change(ReportDocument.Open(native), "", "BasicHello", "Crystal",
            """ToText(CurrentDateTime,"yyyy-MM-dd HH:mm:ss")""");
        using var row = JsonDocument.Parse("""{"customer.name":"Example","customer.tier":"A","customer.credit_limit":3}""");
        foreach (var (data, expected) in new[] {
            (new JsonObject(), "2004-07-14 13:24:36"),
            (new JsonObject { ["reportDate"] = "2011-02-03" }, "2011-02-03 13:24:36"),
            (new JsonObject { ["reportTime"] = "19:42:55" }, "2004-07-14 19:42:55") })
        {
            data["rows"] = new JsonArray(JsonNode.Parse(row.RootElement.GetRawText()));
            var printed = await PrintedReport.RenderAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(data));
            Assert.Empty(printed.Warnings);
            Assert.Contains(expected, PrintedReport.ReadPage(printed.Pdf, 1).Text);
            data.Remove("rows");
            data["row"] = JsonNode.Parse(row.RootElement.GetRawText());
            var preview = doc.PreviewRow("", data.Count == 1 ? row.RootElement.GetRawText() : data.ToJsonString());
            Assert.Contains(preview.Sections.SelectMany(s => s.Objects), f => f.Text == expected);
        }
    }

    [Theory]
    [InlineData("24:01:00")]
    [InlineData("12:07")]
    [InlineData("14:27:05Z")]
    public async Task InvalidTimeIsReportedInBothPreviewEntryPoints(string time)
    {
        var bytes = Fixture("BasicSyntax");
        var wrap = JsonSerializer.Serialize(new { reportTime = time, row = new { } });
        Assert.Contains("HH:mm:ss", Assert.Throws<ArgumentException>(() => ReportDocument.Open(bytes).PreviewRow("", wrap)).Message);
        var data = JsonSerializer.SerializeToElement(new { reportTime = time, rows = Array.Empty<object>() });
        Assert.Contains("HH:mm:ss", (await Assert.ThrowsAsync<ArgumentException>(() => PrintedReport.RenderAsync(bytes, data))).Message);
    }
}
