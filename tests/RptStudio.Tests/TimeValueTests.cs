using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using UglyToad.PdfPig;
using Xunit;
using static RptStudio.Tests.CrewReport;

namespace RptStudio.Tests;

// Invented records with a time of day each: K0 17:30, K1 midnight, K2 noon, K3 08:00 and K4 the last second of the day.
// Every expected key follows from comparing these by hand. The print day has a change to summer time.
[InvariantCulture]
public sealed class TimeValueTests
{
    private static readonly TimeSpan?[] Times = [new(17, 30, 0), TimeSpan.Zero, new(12, 0, 0), new(8, 0, 0), new(23, 59, 59)];
    private const string Calculated = "Time({Shift.Hour}, {Shift.Minute}, {Shift.Second})";
    private const string Read = "WhileReadingRecords; " + Calculated;
    private const string Column = "{customer.since_date}";

    private static ReportDocument Shifts(string at = Calculated)
    {
        var doc = Open(ReportDocument.CreateFromTable("Shift", [new("Key", TableColumnType.Text), new("Hour", TableColumnType.Number),
            new("Minute", TableColumnType.Number), new("Second", TableColumnType.Number)]));
        doc = Script(Parameter(doc, new() { Name = "Hour", Type = "Time" }), "At", "Time", at);
        return Place(doc, "Details", "KeyField", "Shift.Key", null, 9000);
    }

    // The same records with the time in a Time column of the data.
    private static ReportDocument Clocks()
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalTimes.rpt")));
        foreach (string old in doc.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToArray())
            doc = Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id));
        doc = Script(Parameter(doc, new() { Name = "Hour", Type = "Time" }), "Key", "String", "\"K\" + ToText({customer.customer_id}, 0)");
        return Place(Script(doc, "At", "Time", Column), "Details", "KeyField", "@Key", "Formula", 9000);
    }

    private static ReportDocument Script(ReportDocument doc, string name, string type, string text) => Open(doc.SetScript(new("", name, "Crystal", type, text)));

    private static ReportDocument Hide(ReportDocument doc, string condition) => Open(doc.SetObjectFormat(new(new("", Section: Section(doc, "Details")),
        [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])));

    private static Dictionary<string, object?>[] ShiftRows(IEnumerable<TimeSpan?>? times = null) => (times ?? Times).Select((t, i) => new Dictionary<string, object?>
        { ["Shift.Key"] = "K" + i, ["Shift.Hour"] = t?.Hours, ["Shift.Minute"] = t?.Minutes, ["Shift.Second"] = t?.Seconds }).ToArray();

    private static Dictionary<string, object?>[] ClockRows() => Times.Select((t, i) => new Dictionary<string, object?>
        { ["customer.customer_id"] = i, ["customer.since_date"] = t?.ToString(@"hh\:mm\:ss") }).ToArray();

    private static object Input(object rows, object? parameters = null) =>
        new { rows, parameters = parameters ?? new { Hour = "12:00:00" }, reportDate = "2026-03-29", reportTime = "12:00:00" };

    private static async Task<(string Text, IReadOnlyList<string> Warnings)> Print(ReportDocument doc, object input) =>
        await PrintAsync(doc.SaveDesign(new()), JsonSerializer.SerializeToElement(input));

    private static async Task<string> Keys(ReportDocument doc, object input)
    {
        var (text, warnings) = await Print(doc, input);
        Assert.Empty(warnings);
        return string.Join(" ", Enumerable.Range(0, Times.Length + 1).Select(i => "K" + i).Where(text.Contains));
    }

    // The report as the subreport Lines of a main report with one record. The answer comes from the input, or from a link.
    private static async Task<string> KeysInSubreport(ReportDocument child, Dictionary<string, object?>[] rows, bool linked = false)
    {
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number), new("Hour", TableColumnType.Number)]));
        main = Script(main, "Start", "Time", "Time({Main.Hour}, 0, 0)");
        if (linked) child = Parameter(child, new() { Name = "Limit", Type = "Number" });
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "Lines", new(0, 0, 11000, 3000)) { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        if (linked) main = Open(main.SetSubreportLink(new(main.Layout.Sections[details].Objects.Single(o => o.Name == "Lines").Id, "Limit", "Main.Id", "Add")));
        return await Keys(main, new
        {
            rows = new[] { new Dictionary<string, object> { ["Main.Id"] = 1, ["Main.Hour"] = 12 } }, subreports = new { Lines = rows },
            subreportParameters = new { Lines = new { Hour = "12:00:00" } }, reportDate = "2026-03-29", reportTime = "12:00:00"
        });
    }

    public static TheoryData<string, string> Conditions => new()
    {
        { "{@At} > Time(12, 0, 0)", "K0 K4" },
        { "{@At} <= Time(12, 0, 0)", "K1 K2 K3" },
        { "{@At} = Time(0, 0, 0)", "K1" },
        { "{@At} = Time(23, 59, 59)", "K4" },
        { "{@At} < {?Hour}", "K1 K3" },
        { "{@At} <> {?Hour}", "K0 K1 K3 K4" },
        { "{@At} In Time(8, 0, 0) To {?Hour}", "K2 K3" },
        { "{@At} In [Time(8, 0, 0), {?Hour}]", "K2 K3" },
        { "{@At} > PrintTime", "K0 K4" },
        { "{@At} > Time(DateTime(2026, 7, 1, 12, 0, 0))", "K0 K4" },
        { "{@At} > TimeValue(\"12:00:00\")", "K0 K4" },
        { "{@At} - Time(12, 0, 0) > 0", "K0 K4" },
        { "{?Hour} - {@At} >= 4 * 3600", "K1 K3" },
        { "({@At} - {?Hour}) - 60 > (Time(8, 0, 0) - Time(8, 1, 0))", "K0 K4" },
        { "{@At} + 3600 > Time(18, 0, 0)", "K0" },
    };

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task ASectionIsHiddenByTheTimeOfItsRecord(string condition, string hidden)
    {
        string shown = string.Join(" ", Enumerable.Range(0, Times.Length).Select(i => "K" + i).Except(hidden.Split(' ')));
        foreach (string at in new[] { Calculated, Read })
        {
            Assert.Equal(shown, await Keys(Hide(Shifts(at), condition), Input(ShiftRows())));
            Assert.Equal(shown, await KeysInSubreport(Hide(Shifts(at), condition), ShiftRows()));
        }
        Assert.Equal(shown, await Keys(Hide(Clocks(), condition), Input(ClockRows())));
        Assert.Equal(shown, await Keys(Hide(Clocks(), condition.Replace("{@At}", Column, StringComparison.Ordinal)), Input(ClockRows())));
        Assert.Equal(shown, await KeysInSubreport(Hide(Clocks(), condition), ClockRows(), linked: true));
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task ASelectionTakesTheRecordsOfItsTimes(string condition, string selected)
    {
        foreach (string at in new[] { Calculated, Read, "If {Shift.Hour} < 100 Then " + Calculated + " Else {?Hour}" })
        {
            Assert.Equal(selected, await Keys(Select(Shifts(at), condition), Input(ShiftRows())));
            Assert.Equal(selected, await KeysInSubreport(Select(Shifts(at), condition), ShiftRows()));
            Assert.Equal(selected, await KeysInSubreport(Select(Shifts(at), condition), ShiftRows(), linked: true));
        }
        Assert.Equal(selected, await KeysInSubreport(Select(Clocks(), condition.Replace("{@At}", Column, StringComparison.Ordinal)), ClockRows()));
    }

    // Finnish writes a time with dots. The comparison does not read that text.
    [Theory]
    [InlineData("fi-FI")]
    [InlineData("nb-NO")]
    [InlineData("en-US")]
    public async Task TheLanguageOfThePrintDoesNotChangeAComparison(string culture)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        foreach (string condition in new[] { "{@At} > Time(12, 0, 0)", "{@At} > {?Hour}", "{@At} > PrintTime", "{@At} - {?Hour} > 0", "{@At} > #12:00 PM#" })
        {
            Assert.Equal("K1 K2 K3", await Keys(Hide(Shifts(), condition), Input(ShiftRows())));
            Assert.Equal("K1 K2 K3", await KeysInSubreport(Hide(Clocks(), condition), ClockRows()));
            Assert.Equal("K0 K4", await KeysInSubreport(Select(Shifts(Read), condition), ShiftRows()));
        }
    }

    [Theory]
    [InlineData("Select {@At} Case Time(0, 0, 0) To Time(8, 0, 0) : True Case {?Hour} : True Default : False", "K1 K2 K3")]
    [InlineData("If {@At} >= {?Hour} Then {@At} < Time(18, 0, 0) Else {@At} = Time(8, 0, 0)", "K0 K2 K3")]
    public async Task AChoiceTakesTheBranchOfTheTime(string condition, string taken)
    {
        string rest = string.Join(" ", Enumerable.Range(0, Times.Length).Select(i => "K" + i).Except(taken.Split(' ')));
        Assert.Equal(rest, await Keys(Hide(Shifts(), condition), Input(ShiftRows())));
        Assert.Equal(rest, await KeysInSubreport(Hide(Clocks(), condition), ClockRows()));
        Assert.Equal(taken, await Keys(Select(Shifts(), condition), Input(ShiftRows())));
    }

    // The hours 17, 0, 12, 8 and 23 give the days 18, 1, 13, 9 and 24 March, and hours of the day before the change to summer time.
    [Theory]
    [InlineData("{@Day} - Date(2026, 3, 9) > 4", "K0 K4")]
    [InlineData("{@Day} + 14 >= Date(2026, 4, 1)", "K0 K4")]
    [InlineData("{@Day} - 10 < Date(2026, 3, 1)", "K1 K3")]
    [InlineData("{@Moment} + 0.5 > DateTime(2026, 3, 29, 0, 0, 0)", "K0 K4")]
    [InlineData("DateTime(2026, 3, 29, 12, 0, 0) - {@Moment} <= 1", "K0 K2 K4")]
    public async Task DatesDifferByDays(string condition, string taken)
    {
        var doc = Script(Script(Shifts(), "Day", "Date", "Date(2026, 3, 1 + {Shift.Hour})"), "Moment", "DateTime", "DateTime(2026, 3, 28, {Shift.Hour}, 0, 0)");
        Assert.Equal(string.Join(" ", Enumerable.Range(0, Times.Length).Select(i => "K" + i).Except(taken.Split(' '))), await Keys(Hide(doc, condition), Input(ShiftRows())));
        Assert.Equal(taken, await Keys(Select(doc, condition), Input(ShiftRows())));
    }

    [Theory]
    [InlineData("#1/2/2026 10:30 AM#", "2026-01-02 10:30:00")]
    [InlineData("#1/2/2026 12:00 AM#", "2026-01-02 00:00:00")]
    [InlineData("#1/2/2026 10:30:15 PM#", "2026-01-02 22:30:15")]
    [InlineData("#2026-01-02 14:05:06#", "2026-01-02 14:05:06")]
    [InlineData("#January 2, 2026#", "2026-01-02")]
    [InlineData("#1/2/2026#", "2026-01-02")]
    public async Task ADateLiteralIsTheMomentThatItNames(string literal, string moment)
    {
        bool date = !literal.Contains(':');
        string mask = date ? "\"yyyy-MM-dd\"" : "\"yyyy-MM-dd HH:mm:ss\"";
        foreach (string syntax in new[] { "Crystal", "Basic" })
        {
            string basic = syntax == "Basic" ? "formula = " : "";
            var doc = Open(Shifts().SetScript(new("", "Named", syntax, date ? "Date" : "DateTime", basic + literal)));
            doc = Script(doc, "Shown", "String", $"\"[\" + ToText({{@Named}}, {mask}) + \"]\"");
            doc = Open(doc.SetScript(new("", "Own", syntax, "String", $"{basic}\"<\" + ToText({literal}, {mask}) + \">\"")));
            doc = Place(Place(doc, "Report footer", "Shown", "@Shown", "Formula", 0), "Report footer", "Own", "@Own", "Formula", 5000);
            string text = (await Print(doc, Input(ShiftRows()))).Text;
            Assert.Contains($"[{moment}]", text);
            Assert.Contains($"<{moment}>", text);
        }
        string next = date ? "Date(2026, 1, 2)" : $"DateTime(2026, 1, 2, {moment[11..13]}, {moment[14..16]}, {moment[17..]})";
        Assert.Equal("", await Keys(Hide(Shifts(), $"{literal} = {next}"), Input(ShiftRows())));
        Assert.Equal("K0 K1 K2 K3 K4", await Keys(Hide(Shifts(), $"{literal} < {next}"), Input(ShiftRows())));
        Assert.Equal("K0 K1 K2 K3 K4", await Keys(Select(Shifts(), $"{literal} = {next}"), Input(ShiftRows())));
    }

    [Theory]
    [InlineData("\"#1/2/2026#\" & 'at #10:30#'", "\"#1/2/2026#\" & 'at #10:30#'")]
    [InlineData("{a#b.c} + {d#e.f} // #1/2/2026#", "{a#b.c} + {d#e.f} // #1/2/2026#")]
    [InlineData("#10:30 PM# > #1/2/2026# And #1/2/2026 1:02:03 AM#", "Time(22, 30, 0) > Date(2026, 1, 2) And DateTime(2026, 1, 2, 1, 2, 3)")]
    [InlineData("#not a date# + 1", "#not a date# + 1")]
    public void OnlyADateLiteralIsWrittenAsAFunction(string formula, string written) => Assert.Equal(written, PrintTimeFunctions.WithDates(formula));

    // A prompt without an answer is empty, and the print warns about it. An empty time compares as an empty number does.
    [Theory]
    [InlineData(">")]
    [InlineData(">=")]
    [InlineData("=")]
    [InlineData("<")]
    public async Task AMissingAnswerComparesAsAMissingNumber(string sign)
    {
        var doc = Parameter(Parameter(Shifts(), new() { Name = "Late", Type = "Time" }), new() { Name = "Size", Type = "Number" });
        doc = Script(doc, "Seconds", "Number", "{Shift.Hour} * 3600 + {Shift.Minute} * 60 + {Shift.Second}");
        var times = await Print(Hide(doc, "{@At} " + sign + " {?Late}"), Input(ShiftRows()));
        var numbers = await Print(Hide(doc, "{@Seconds} " + sign + " {?Size}"), Input(ShiftRows()));
        Assert.Equal(numbers.Text, times.Text);
        Assert.Contains(times.Warnings, w => w.StartsWith("Parameters: 'Late' is required", StringComparison.Ordinal));
        Assert.Equal(numbers.Warnings, times.Warnings);
    }

    // A formula with a total is calculated by the report engine, which has a date in each time.
    [Theory]
    // A date and a time have the form of the computer, as the field of a date has. A date with its time prints as before.
    [InlineData("ToText(Maximum({@At}))", "11:59:59PM", "23:59:59")]
    [InlineData("\"(\" & Minimum({@At}) & \")\"", "(12:00:00AM)", "(00:00:00)")]
    [InlineData("CStr((Maximum({@At}))) + ToText(Count({Shift.Key}), 0)", "11:59:59PM5", "23:59:595")]
    [InlineData("(Maximum({@At})) & \" \" & ({?Hour})", "11:59:59PM 12:00:00PM", "23:59:59 12:00:00")]
    [InlineData("ToText(Maximum({@At}) - 60) & Count({Shift.Key})", "11:58:59PM5", "23:58:595")]
    [InlineData("ToText(Maximum({@At}), \"HH:mm\")", "23:59", "23:59")]
    [InlineData("\"to \" & Maximum({@Day})", "to 3/24/2026", "to 24.03.2026")]
    [InlineData("If Maximum({@Day}) > Date(2026, 1, 1) Then ToText(Maximum({@Day})) Else \"\"", "3/24/2026", "24.03.2026")]
    [InlineData("If Maximum({@Day}) > Date(2026, 1, 1) Then ToText({@Day}) Else \"\"", "3/24/2026", "24.03.2026")]
    [InlineData("ToText(Minimum({@Day}) + 30) & Count({Shift.Key})", "3/31/20265", "31.03.20265")]
    [InlineData("CStr(Maximum({@Moment}))", "3/28/2026 11:05:09 PM", "28.03.2026 23:05:09")]
    [InlineData("\"at \" & Maximum({@Moment})", "at 3/28/2026 11:05:09 PM", "at 28.03.2026 23:05:09")]
    [InlineData("ToText(Maximum({@Moment}), \"yyyy-MM-dd\")", "2026-03-28", "2026-03-28")]
    [InlineData("ToText(((Maximum({@Moment})) - (Minimum({@Moment}))) * 24, 0)", "23", "23")]
    [InlineData("ToText((Maximum({@Moment}) - (Minimum({@Moment}) + 0.5)) * 24, 0)", "11", "11")]
    [InlineData("ToText(Maximum({@Moment}) - Minimum({@Moment}))", "0.96", "0,96")]
    [InlineData("Maximum({@At}) - Minimum({@At}) & \" s\"", "86,399.00 s", "86 399,00 s")]
    [InlineData("ToText(Maximum({@At}) - 0.5)", "11:59:59PM", "23:59:59")]
    [InlineData("ToText(60 + (Minimum({@At})))", "12:01:00AM", "00:01:00")]
    [InlineData("ToText(1 + Maximum({@Day}))", "3/25/2026", "25.03.2026")]
    public async Task TheTextOfATimeHasNoDateAndThatOfADateNoTime(string formula, string printed, string norwegian)
    {
        foreach (var (culture, expected) in new[] { ("en-US", printed), ("nb-NO", norwegian) })
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (string moment in new[] { "", "WhilePrintingRecords; " })
            {
                var doc = Script(Script(Shifts(), "Day", "Date", "Date(2026, 3, 1 + {Shift.Hour})"), "Moment", "DateTime", "DateTime(2026, 3, 28, {Shift.Hour}, 5, 9)");
                doc = Place(Script(doc, "Shown", "String", $"{moment}\"[\" & ({formula}) & \"]\""), "Report footer", "Shown", "@Shown", "Formula", 0);
                string text = (await Print(doc, Input(ShiftRows()))).Text;
                Assert.Contains($"[{expected}]", string.Concat(text.Select(c => char.IsWhiteSpace(c) ? ' ' : c)));
            }
        }
    }

    // The reader opens the subreport from the main print, which gives its time in the link.
    [Theory]
    [InlineData("en-US")]
    [InlineData("fi-FI")]
    public async Task ASubreportOnDemandComparesTheTimeOfItsRecord(string culture)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        var main = Shifts();
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "Lines", new(0, 300, 9000, 300)) { ReportName = "Lines.rpt", Report = Select(Shifts(), "{@At} < {?Hour}").SaveDesign(new()) }));
        LayoutObject Lines() => main.Layout.Sections[details].Objects.Single(o => o.Name == "Lines");
        main = Open(main.SetSubreportLink(new(Lines().Id, "Hour", "@At", "Add")));
        byte[] file = main.SetObjectFormat(new(new("", Lines().FormatIndex!.Value), [new("OnDemand", "true")]));
        var input = JsonSerializer.SerializeToElement(new { rows = ShiftRows([new(9, 0, 0)]), subreports = new { Lines = ShiftRows() }, parameters = new { Hour = "00:00:00" } });
        var target = Assert.Single((await PrintedReport.RenderAsync(file, input)).Links).Target;
        string text = PrintedReport.ReadPage((await SubreportPreview.RenderAsync(file, input, [target])).Pdf, 1).Text;
        Assert.Equal(["K1", "K3"], Enumerable.Range(0, Times.Length).Select(i => "K" + i).Where(text.Contains));
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public async Task AFormulaWhilePrintingComparesTheTimeOfItsRecord(string condition, string marked)
    {
        foreach (string at in new[] { Calculated, Read, "WhilePrintingRecords; Shared TimeVar last := " + Calculated + "; last" })
        {
            var doc = Script(Shifts(at), "Mark", "String", "WhilePrintingRecords; If " + condition + " Then {Shift.Key} Else \"\"");
            doc = Place(Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").Id)), "Details", "MarkField", "@Mark", "Formula", 0);
            Assert.Equal(marked, await Keys(doc, Input(ShiftRows())));
            Assert.Equal(marked, await KeysInSubreport(doc, ShiftRows(), linked: true));
        }
    }

    [Theory]
    [InlineData(Calculated)]
    [InlineData(Read)]
    [InlineData("TimeValue(ToText({Shift.Hour}, 0) + \":\" + ToText({Shift.Minute}, 0))")]
    public async Task TheFirstAndTheLastTimeCompareWithATime(string at)
    {
        var doc = Script(Shifts(at), "Span", "String", "If Maximum({@At}) > Time(23, 0, 0) And Minimum({@At}) = Time(0, 0, 0) And " +
            "Maximum({@At}) - {?Hour} > 11 * 3600 Then \"whole\" Else \"part\"");
        Assert.Contains("whole", (await Print(Place(doc, "Report footer", "Span", "@Span", "Formula", 0), Input(ShiftRows()))).Text);
    }

    // Nothing else in these reports asks for another engine.
    [Theory]
    [InlineData("Number", "Maximum({@At}) - Minimum({@At})", "86,399.00")]
    [InlineData("Time", "Maximum({@At}) - 60", "11:58:59PM")]
    [InlineData("String", "ToText(Maximum({@At}))", "11:59:59PM")]
    public async Task ASingleFormulaCalculatesWithTheTimes(string type, string formula, string printed)
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalTimes.rpt")));
        foreach (string old in doc.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToArray())
            doc = Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id));
        foreach (var own in doc.Layout.Scripts.Where(s => s.Kind == "Formula field").ToArray())
            doc = Open(doc.SetScript(new("", own.Name, "Crystal", "Number", "1") { Kind = own.Kind, Ordinal = own.Ordinal }));
        doc = Place(Script(doc, "Only", type, formula.Replace("{@At}", Column, StringComparison.Ordinal)), "Report footer", "Only", "@Only", "Formula", 0);
        Assert.Equal(printed, (await Print(doc, new { rows = ClockRows() })).Text.Trim());
    }

    // The text that a time prints as does not depend on the date that it has inside the report engine.
    [Fact]
    public async Task ATimePrintsAlone()
    {
        var doc = Place(Shifts(), "Details", "AtField", "@At", "Formula", 0);
        doc = Place(Script(doc, "Asked", "Time", "{?Hour}"), "Report footer", "Asked", "@Asked", "Formula", 0);
        doc = Place(Script(doc, "Last", "Time", "Maximum({@At})"), "Report footer", "Last", "@Last", "Formula", 3000);
        var (text, warnings) = await Print(doc, Input(ShiftRows()));
        Assert.Empty(warnings);
        Assert.Equal("5:30:00PM K0 12:00:00AM K1 12:00:00PM K2 8:00:00AM K3 11:59:59PM K4 12:00:00PM 11:59:59PM",
            text.Replace("\n", " ", StringComparison.Ordinal)[text.IndexOf("5:30", StringComparison.Ordinal)..]);
    }

    [Theory]
    [InlineData("{@At} In {?Several}", "K0 K1 K2")]
    [InlineData("Not ({@At} In {?Several})", "K3 K4")]
    [InlineData("{@At} In {?Between}", "K1 K4")]
    public async Task AParameterCanHoldSeveralTimesOrARangeOfThem(string condition, string shown)
    {
        string selected = string.Join(" ", Enumerable.Range(0, Times.Length).Select(i => "K" + i).Except(shown.Split(' ')));
        var doc = Parameter(Parameter(Shifts(), new() { Name = "Several", Type = "Time", AllowMultipleValues = true }), new() { Name = "Between", Type = "Time", ValueKind = "Range" });
        var input = Input(ShiftRows(), new { Hour = "12:00:00", Several = new[] { "08:00:00", "23:59:59" }, Between = new { lower = "08:00:00", upper = "17:30:00" } });
        // The report engine decides the section, and it has no list.
        if (!condition.Contains("Several", StringComparison.Ordinal)) Assert.Equal(shown, await Keys(Hide(doc, condition), input));
        Assert.Equal(selected, await Keys(Select(doc, condition), input));
    }

    // A date and time has no bound without a date.
    [Fact]
    public async Task ARangeOfDatesDoesNotTakeATimeAlone()
    {
        var doc = Parameter(Shifts(), new() { Name = "Window", Type = "DateTime", ValueKind = "Range" });
        doc = Select(Script(doc, "Moment", "DateTime", "DateTime(2026, 3, 28, {Shift.Hour}, 0, 0)"), "{@Moment} In {?Window}");
        var error = await Assert.ThrowsAsync<ArgumentException>(() => Print(doc, Input(ShiftRows(), new { Hour = "12:00:00", Window = new { lower = "08:00:00", upper = "17:00:00" } })));
        Assert.Contains("Window", error.Message);
        Assert.Equal("K0 K2", await Keys(doc, Input(ShiftRows(), new { Hour = "12:00:00", Window = new { lower = "2026-03-28T09:00:00", upper = "2026-03-28T17:30:00" } })));
    }

    [Theory]
    [InlineData("12:00:00", "1899-12-30T12:00:00")]
    [InlineData("00:00", "1899-12-30T00:00:00")]
    [InlineData("2026-03-28T12:00:00", "2026-03-28T12:00:00")]
    [InlineData("0001-01-01T00:00:00", "0001-01-01T00:00:00")]
    public void AnAnswerWithATimeAloneIsNotOfToday(string text, string value) =>
        Assert.Equal(DateTime.Parse(value, CultureInfo.InvariantCulture), ParameterAnswer.Read("DateTime", text));

    // The data can hold the value of a formula itself, for some records.
    [Fact]
    public async Task ATimeThatTheDataGivesForAFormulaHasTheDateOfTheOthers()
    {
        var rows = ShiftRows([new(8, 0, 0), new(17, 0, 0)]);
        rows[0]["@At"] = "08:00:00";
        var doc = Script(Shifts(), "Last", "String", "\"last \" + ToText(Hour(Maximum({@At})), 0)");
        Assert.Contains("last 17", (await Print(Place(doc, "Report footer", "Last", "@Last", "Formula", 0), Input(rows))).Text);
    }

    private static ReportDocument Script(ReportDocument doc, string name, string type, string text, int _)
    {
        var own = doc.Layout.Scripts.Single(s => s.Name == name);
        return Open(doc.SetScript(new("", name, "Crystal", type, text) { Ordinal = own.Ordinal }));
    }

    // A null has no time. Before midnight comes nothing, and a group of both would hide one of them.
    [Fact]
    public async Task ARecordWithoutATimeIsNotInTheGroupOfMidnight()
    {
        var doc = Open(Clocks().InsertGroup(new("", "customer.since_date", "Ascending", null) { Interval = "BySecond" }));
        doc = Place(Script(doc, "Size", "String", "\"size\" + ToText(Count({customer.customer_id}, {customer.since_date}), 0)"), "Group footer 0", "Size", "@Size", "Formula", 0);
        var rows = ClockRows().Append(new() { ["customer.customer_id"] = 5, ["customer.since_date"] = null }).ToArray();
        string text = (await Print(doc, Input(rows))).Text;
        Assert.Equal(6, text.Split("size1").Length - 1);
        Assert.Equal(["K5", "K1", "K3", "K2", "K0", "K4"], text.Split([' ', '\n']).Where(w => w is ['K', _]));
    }

    // SP40 names a group of a Time column by the time alone. A formula of the same type has no date either.
    [Fact]
    public async Task AGroupOfATimeFormulaIsNamedByTheTimeAlone()
    {
        string text = (await Print(GroupedByHour(), Input(ShiftRows()))).Text;
        Assert.Contains("5:00PM", text);
        Assert.Contains("12:00AM", text);
        Assert.DoesNotContain("1899", text);
        // An order formula puts another group in the place of the first.
        var ordered = GroupedByHour();
        ordered = Open(ordered.SetGroupOrder(new("", ordered.Layout.Groups[0].Id, "Formula", new() { Formula = "crDescendingOrder" })));
        string descending = (await Print(ordered, Input(ShiftRows()))).Text;
        Assert.DoesNotContain("1899", descending);
        Assert.True(descending.IndexOf("11:00PM", StringComparison.Ordinal) < descending.IndexOf("8:00AM", StringComparison.Ordinal), descending);
        Assert.DoesNotContain(DateTime.Today.Year.ToString(CultureInfo.InvariantCulture), text);
    }

    // The editor gives a group on a formula no interval. A group on a Time column shows which byte of the record holds it.
    private static ReportDocument GroupedByHour()
    {
        static (byte[] Payload, int Start, int End) Record(byte[] payload) => TslvReader.ReadAll(payload).Where(r => r.Tag == 229)
            .Select(r => (payload, r.StreamOffset, r.StreamOffset + 8 + r.Data.Length)).Last();
        static byte[] Grouped(string interval) => NativeReportFixture.Payload(Clocks().InsertGroup(new("", "customer.since_date", "Ascending", null) { Interval = interval }));
        var (hours, start, end) = Record(Grouped("ByHour"));
        byte[] seconds = Record(Grouped("BySecond")).Payload;
        int at = end - Enumerable.Range(start, end - start).Single(i => hours[i] != seconds[i]);
        var doc = Script(Shifts(), "At", "Number", "{Shift.Hour}", 0);
        doc = Script(Open(doc.InsertGroup(new("", "@At", "Ascending", null))), "At", "Time", Calculated, 0);
        return Open(NativeReportFixture.ReplaceContents(doc.SaveDesign(new()), "", envelope =>
        {
            var own = Record(ContentsCodec.Decode(envelope));
            own.Payload[own.End - at] ^= 10; // 0 is each day and 10 each hour
            TextRecord.ValidateFrames(own.Payload);
            return ContentsCodec.Encode(own.Payload, envelope);
        }));
    }

    // The formula engine decides a group selection. It gets the sums and the texts of the author, also when the answers
    // have taken a branch out of the formula.
    [Theory]
    [InlineData("\"at \" & {customer.since_date}")]
    [InlineData("If HasValue({?Tag}) Then {?Tag} Else \"at \" & {customer.since_date}")]
    [InlineData("If HasValue({?Tag}) Then {?Tag} Else \"at \" & (3600 + ({customer.since_date} - 60) + 60) - 3600")]
    public async Task AGroupSelectionReadsAFormulaWithTheTextOfATime(string label)
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        var doc = Script(Parameter(Clocks(), new() { Name = "Tag", Type = "String", Optional = true }), "Label", "String", label);
        doc = Open(doc.InsertGroup(new("", "customer.customer_id", "Ascending", null)));
        doc = Place(doc, "Details", "LabelField", "@Label", "Formula", 0);
        doc = Select(doc, "Maximum({@Label}, {customer.customer_id}) < \"at 6\" And Count({@Label}, {customer.customer_id}) > 0", "Group selection");
        var (text, warnings) = await Print(doc, Input(ClockRows()));
        Assert.All(warnings, warning => Assert.StartsWith("Parameters: 'Tag' is required", warning, StringComparison.Ordinal));
        Assert.Contains("at 5:30:00PM K0", text);
        Assert.DoesNotContain("K3", text);
    }

    // The conditions of a section with the clock of the print, and a record without a time.
    private static ReportDocument Days()
    {
        var doc = Script(Shifts(), "Day", "Date", "Date(2026, 3, 1 + {Shift.Hour})");
        return Script(doc, "Overdue", "Boolean", "WhilePrintingRecords; {@Day} < PrintDate");
    }

    private static object OnTheTenth() => new { rows = ShiftRows(Times.Append(null)), parameters = new { Hour = "12:00:00" }, reportDate = "2026-03-10", reportTime = "18:00:00" };

    [Theory]
    [InlineData("{@Overdue}")]
    [InlineData("{@Overdue} Or False")]
    [InlineData("{@Day} < PrintDate")]
    [InlineData("{@Day} < CurrentDate And RecordNumber > 0")]
    [InlineData("{@Day} < Today And Maximum({@Day}) > PrintDate")]
    [InlineData("Maximum({@Day}) > PrintDate And {@Day} + 3 < Date(2026, 3, 13)")]
    [InlineData("{@Day} < CurrentDate And RecordNumber > 0 // hide the old ones")]
    [InlineData("(({@Day}) < CurrentDate // old\n) And (RecordNumber > 0)")]
    [InlineData("If {@Day} < CurrentDate Then RecordNumber > 0")]
    [InlineData("Not ({@Day} >= CurrentDate Or RecordNumber < 1)")]
    [InlineData("Not IsNull({Shift.Key}) And {@Day} < CurrentDate And RecordNumber > 0")]
    public async Task ASectionWithTheClockOfThePrintShowsARecordWithoutADate(string condition) =>
        Assert.Equal("K0 K2 K4 K5", await Keys(Hide(Days(), condition), OnTheTenth()));

    [Fact]
    public async Task ASubreportWithTheClockOfThePrintShowsARecordWithoutADate()
    {
        var rows = ShiftRows(Times.Append(null));
        string shown = await KeysInSubreport(Hide(Days(), "{@Day} < CurrentDate - 10 And {?Hour} = Time(12, 0, 0)"), rows);
        Assert.Equal("K4 K5", shown); // the print day is 29 March
    }

    // The clock is in a formula that the print has calculated already, and the subreport has an answer of its own.
    [Fact]
    public async Task ASubreportReadsANamedClockBesideItsOwnAnswer()
    {
        var doc = Script(Days(), "PrintYear", "Number", "Year(PrintDate)");
        Assert.Equal("K1 K2 K3", await KeysInSubreport(Hide(doc, "{@PrintYear} = 2026 And {?Hour} = Time(12, 0, 0) And {Shift.Hour} > 12"), ShiftRows()));
    }

    // The read pass leaves out the record of midnight as the print does, so that nothing divides by its hour.
    [Fact]
    public async Task AReadTimeFormulaSkipsTheRecordsThatTheClockLeavesOut()
    {
        var doc = Script(Select(Shifts(), "Hour(PrintTime) = 12 And ToText({Shift.Hour}) <> \"0.00\""), "Part", "Number", "WhileReadingRecords; 24 / {Shift.Hour}");
        string text = (await Print(Place(doc, "Details", "Part", "@Part", "Formula", 0), Input(ShiftRows([Times[1], Times[2], Times[3]])))).Text;
        Assert.Equal(["2.00", "K1", "3.00", "K2"], text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public async Task AGroupHeaderWithTheClockOfThePrintShowsAGroupWithoutADate()
    {
        var doc = Open(Days().InsertGroup(new("", "Shift.Key", "Ascending", null)));
        doc = Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").Id));
        int header = Section(doc, "Group header 0");
        doc = Place(doc, "Group header 0", "Own", "Shift.Key", null, 9000);
        doc = Open(doc.SetObjectFormat(new(new("", Section: header), [new("SectionSuppress", Formula: "Maximum({@Day}, {Shift.Key}) < CurrentDate", Syntax: "Crystal")])));
        Assert.Equal("K0 K2 K4 K5", await Keys(doc, OnTheTenth()));
    }

    // With the clock and the number of a record, the report engine decides the section. A null ends the condition there too.
    // The hours are 17, 0, 12, 8, 23 and none.
    [Theory]
    [InlineData("{Shift.Hour} < 13", "K0 K4 K5")]
    [InlineData("Not ({Shift.Hour} < 13)", "K1 K2 K3 K5")]
    [InlineData("{Shift.Key} = \"K5\" Or {Shift.Hour} < 13", "K0 K4")]
    [InlineData("{Shift.Hour} < 13 Or {Shift.Key} = \"K5\"", "K0 K4 K5")]
    [InlineData("Not ({Shift.Key} = \"K4\" Or {Shift.Hour} < 13)", "K1 K2 K3 K4 K5")]
    [InlineData("Not ({Shift.Hour} < 13 And {Shift.Key} <> \"K1\")", "K2 K3 K5")]
    [InlineData("If {Shift.Key} = \"K5\" Then True Else {Shift.Hour} < 13", "K0 K4")]
    [InlineData("If {Shift.Hour} < 13 Then False Else True", "K1 K2 K3 K5")]
    [InlineData("Not (If {Shift.Key} = \"K2\" Then {Shift.Hour} > 13)", "")]
    [InlineData("IsNull({Shift.Hour}) Or {Shift.Hour} < 13", "K0 K4")]
    [InlineData("Not (IsNull({Shift.Hour}) Or {Shift.Hour} < 13)", "K1 K2 K3 K5")]
    [InlineData("IsNull({Shift.Minute}) And {Shift.Hour} < 13", "K0 K1 K2 K3 K4 K5")]
    [InlineData("{Shift.Hour} In [0, 12]", "K0 K3 K4 K5")]
    [InlineData("Not ({Shift.Hour} In 0 To 12)", "K1 K2 K3 K5")]
    [InlineData("({Shift.Hour} + 1) * 2 < (13 + {Shift.Minute})", "K2 K3 K5")]
    [InlineData("{Shift.Minute} = 0", "K0 K4 K5")]
    public async Task ANullEndsAConditionAlsoWithTheClock(string condition, string shown)
    {
        Assert.Equal(shown, await Keys(Hide(Shifts(), $"RecordNumber > 0 And CurrentDate = Date(2026, 3, 10) And ({condition})"), OnTheTenth()));
        Assert.Equal(shown, await Keys(Hide(Shifts(), $"({condition}) And RecordNumber > 0 And CurrentDate = Date(2026, 3, 10)"), OnTheTenth()));
    }

    // A count has a value when every record has a null, and also without a record.
    [Fact]
    public async Task ACountOfNullsIsNotANullBesideTheClock()
    {
        var doc = Open(Days().InsertGroup(new("", "Shift.Key", "Ascending", null)));
        doc = Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").Id));
        doc = Place(doc, "Group header 0", "Own", "Shift.Key", null, 9000);
        Assert.Equal("K0 K1 K2 K3 K4", await Keys(HideIn(doc, "Group header 0", "Count({Shift.Hour}, {Shift.Key}) = 0 And CurrentDate > Date(2000, 1, 1)"), OnTheTenth()));

        doc = Place(Script(Days(), "End", "String", "\"end\""), "Report footer", "End", "@End", "Formula", 0);
        var none = new { rows = Array.Empty<object>(), parameters = new { Hour = "12:00:00" }, reportDate = "2026-03-10", reportTime = "18:00:00" };
        Assert.DoesNotContain("end", (await Print(HideIn(doc, "Report footer", "Count({Shift.Key}) = 0 And CurrentDate > Date(2000, 1, 1)"), none)).Text);
        Assert.Contains("end", (await Print(HideIn(doc, "Report footer", "Count({Shift.Key}) > 0 And CurrentDate > Date(2000, 1, 1)"), none)).Text);
    }

    private static ReportDocument HideIn(ReportDocument doc, string section, string condition) =>
        Open(doc.SetObjectFormat(new(new("", Section: Section(doc, section)), [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])));

    // The read pass takes the records that the subreport selects, with the clock of the print.
    [Fact]
    public async Task AReadTimeFormulaCountsTheRecordsOfThePrintTime()
    {
        var child = Script(Select(Clocks(), Column + " >= CurrentTime"), "Number", "String", "WhileReadingRecords; NumberVar n; n := n + 1; ToText(n, 0)");
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 3000))
            { ReportName = "Lines.rpt", Report = Place(child, "Details", "NumberField", "@Number", "Formula", 0).SaveDesign(new()) }));
        var (text, _) = await Print(main, new { rows = new[] { new Dictionary<string, object> { ["Main.Id"] = 1 } }, subreports = new { Lines = ClockRows() },
            subreportParameters = new { Lines = new { Hour = "12:00:00" } }, reportDate = "2026-03-29", reportTime = "23:59:59" });
        Assert.Equal("1 K4", text.Trim());
    }

    [Theory]
    [InlineData("{@Day} = CurrentDate And {?Hour} = Time(12, 0, 0)")]
    [InlineData("{@Day} = CurrentDate")]
    [InlineData("{@Day} = PrintDate And Time({Shift.Hour}, 0, 0) < CurrentTime")]
    public async Task AReadTimeFormulaSeesTheRecordsOfThePrintDay(string selection)
    {
        var doc = Script(Shifts(), "Day", "Date", "Date(2026, 3, 29 - {Shift.Hour})");
        doc = Script(doc, "ReadKey", "String", "WhileReadingRecords; \"R\" + Mid({Shift.Key}, 2)");
        doc = Place(Select(doc, selection), "Details", "ReadField", "@ReadKey", "Formula", 0);
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 3000)) { ReportName = "Lines.rpt", Report = doc.SaveDesign(new()) }));
        var (text, _) = await Print(main, new { rows = new[] { new Dictionary<string, object> { ["Main.Id"] = 1 } }, subreports = new { Lines = ShiftRows() },
            subreportParameters = new { Lines = new { Hour = "12:00:00" } }, reportDate = "2026-03-29", reportTime = "12:00:00" });
        Assert.Equal("R1 K1", text.Trim());
    }

    [Theory]
    [InlineData("Today.Units > 1 And CurrentDate = {Today.Day} And today() > PrintDate", "Today.Units > 1 And Date(2026, 3, 29) = {Today.Day} And Date(2026, 3, 29) > Date(2026, 3, 29)")]
    [InlineData("\"PrintTime\" & PrintTime // PrintTime", "\"PrintTime\" & Time(14, 30, 5) // PrintTime")]
    [InlineData("CurrentDateTime > {A.PrintDate}", "DateTime(2026, 3, 29, 14, 30, 5) > {A.PrintDate}")]
    public void TheClockOfThePrintIsWrittenOnlyWhereItIsRead(string formula, string written) =>
        Assert.Equal(written, PrintTimeFunctions.WithClock(formula, new(new DateOnly(2026, 3, 29), new TimeOnly(14, 30, 5), default)));

    // Two reports: the main report gives its own time to the parameter of the subreport.
    [Fact]
    public async Task ASubreportComparesTheTimeThatItsMainReportGives()
    {
        var main = Shifts();
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "Lines", new(0, 300, 11000, 300))
            { ReportName = "Lines.rpt", Report = Select(Shifts(), "{@At} < {?Hour}").SaveDesign(new()) }));
        main = Open(main.SetSubreportLink(new(main.Layout.Sections[details].Objects.Single(o => o.Name == "Lines").Id, "Hour", "@At", "Add")));
        var (text, warnings) = await Print(main, new { rows = ShiftRows([new(9, 0, 0)]), subreports = new { Lines = ShiftRows() }, parameters = new { Hour = "00:00:00" } });
        Assert.Empty(warnings);
        // The key of the main record, then those before nine.
        Assert.Equal(["K0", "K1", "K3"], text.Split([' ', '\n']).Where(w => w is ['K', _]));
    }

    [Fact]
    public void TheReportTextKeepsOneDateHoweverOftenItIsWritten()
    {
        string once = PrintTimeFunctions.Expression("=Time(8, 30, 0) < TimeValue(Fields!At.Value) And CTime(\"12:00\") > Fields!Time.Value");
        Assert.Equal("=DateAdd(\"s\", (8) * 3600 + (30) * 60 + (0), DateSerial(1899, 12, 30)) < DateAdd(\"d\", 693593, TimeValue(Fields!At.Value)) And " +
            "DateAdd(\"d\", 693593, TimeValue(\"12:00\")) > Fields!Time.Value", once);
        Assert.Equal(once, PrintTimeFunctions.Expression(once));
        Assert.Equal(new DateTime(1899, 12, 30), new DateTime(1, 1, 1).AddDays(693593));
    }
}
