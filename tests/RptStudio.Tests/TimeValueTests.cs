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
    private static ReportDocument Clocks(string file = "TemporalTimes.rpt")
    {
        var doc = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, file)));
        foreach (string old in doc.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToArray())
            doc = Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id));
        doc = Script(Parameter(doc, new() { Name = "Hour", Type = "Time" }), "Key", "String", "\"K\" + ToText({customer.customer_id}, 0)");
        return Place(Script(doc, "At", file == "TemporalStamps.rpt" ? "DateTime" : "Time", Column), "Details", "KeyField", "@Key", "Formula", 9000);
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
        { "CurrentTime >= {@At}", "K1 K2 K3" },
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
            // A condition with the clock is calculated before a subreport with a parameter opens, and a read-time formula has no value yet.
            if (at == Calculated || !condition.Contains("PrintTime", StringComparison.Ordinal) && !condition.Contains("CurrentTime", StringComparison.Ordinal))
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

    [Theory]
    [InlineData("Date(2026, 1, {Line.Day}) > #1/2/2026#", false)]
    [InlineData("Date(2026, 1, {Line.Day}) > #1/2/2026#", true)]
    [InlineData("Time({Line.Day}, 0, 0) + 60 > #2:30 AM#", false)]
    [InlineData("Time({Line.Day}, 0, 0) + 60 > #2:30 AM#", true)]
    [InlineData("DateTime(2026, 1, {Line.Day}, 9, 0, 0) > #1/2/2026 10:30 AM#", false)]
    [InlineData("DateTime(2026, 1, {Line.Day}, 9, 0, 0) > #1/2/2026 10:30 AM#", true)]
    public async Task DatesInASubreportConditionAllowAnEmptyTable(string condition, bool suppress)
    {
        var child = Lines();
        if (suppress) child = Hide(child, condition);
        else child = Select(child, condition);
        Assert.Equal("Finished", await PrintedLines(child, 0));
        Assert.Equal(suppress ? "K1 K2 Finished" : "K3 Finished", await PrintedLines(child, 3));
    }

    [Theory]
    [InlineData("SectionBackColor", "If Date(2026, 1, {Line.Day}) > #1/2/2026# Then crRed Else crWhite", "Crystal")]
    [InlineData("NewPageBefore", "Date(2026, 1, {Line.Day}) > #1/2/2026#", "Crystal")]
    [InlineData("NewPageAfter", "Time({Line.Day}, 0, 0) + 60 > #2:30 AM#", "Crystal")]
    [InlineData("SectionSuppress", "Formula = CDate(2026, 1, {Line.Day}) > #1/2/2026#", "Basic")]
    [InlineData("NewPageBefore", "' After 2 January\nFormula = CDate(2026, 1, {Line.Day}) > #1/2/2026#", "Basic")]
    [InlineData("NewPageAfter", "' After 2 January\nFormula = CDate(2026, 1, {Line.Day}) > #1/2/2026#", "Basic")]
    [InlineData("NewPageBefore", "Formula = {Line.Key} > \"A\" And CDate(2026, 1, {Line.Day}) > #1/2/2026#", "Basic")]
    [InlineData("SectionBackColor", "If CTime({Line.Day}, 0, 0) + 60 > #2:30 AM# Then\nFormula = crRed\nElse\nFormula = crWhite\nEnd If", "Basic")]
    [InlineData("SectionBackColor", "' After 2 January\nFormula = IIf(CDate(2026, 1, {Line.Day}) > #1/2/2026#, crRed, crWhite)", "Basic")]
    public async Task DatesInSectionRulesAllowAnEmptyLinkedSubreport(string property, string formula, string syntax)
    {
        var child = Lines();
        child = Open(child.SetObjectFormat(new(new("", Section: Section(child, "Details")), [new(property, Formula: formula, Syntax: syntax)])));
        Assert.Equal("Finished", await PrintedLines(child, 0, linked: true));
    }

    [Theory]
    [InlineData("#1/2/2026# > #1/1/2026#", "Finished")]
    [InlineData("Date(2026, 1, {Line.Day}) > #1/2/2026#", "Marker Finished")]
    public async Task AnEmptySubreportCanStillHideItsHeader(string condition, string expected)
    {
        var child = Formula(Lines(), "String", "\"Marker\"", section: "Report header");
        child = Open(child.SetObjectFormat(new(new("", Section: Section(child, "Report header")),
            [new("SectionSuppress", Formula: condition, Syntax: "Crystal")])));
        Assert.Equal(expected, await PrintedLines(child, 0));
    }

    [Theory]
    [InlineData("Formula = crWhite\nIf #1/2/2026# > #1/1/2026# Then\nFormula = crRed\nEnd If")]
    [InlineData("If #1/2/2026# > #1/1/2026# Then ' cutoff\nFormula = crRed\nElse\nFormula = crWhite\nEnd If")]
    [InlineData("If #1/2/2026# > #1/1/2026# Then\nFormula = crRed\nEnd If")]
    public async Task AnEmptySubreportKeepsItsHeaderColor(string formula)
    {
        var child = Formula(Lines(), "String", "\"Marker\"", section: "Report header");
        child = Open(child.SetObjectFormat(new(new("", Section: Section(child, "Report header")),
            [new("SectionBackColor", Formula: formula, Syntax: "Basic")])));
        var (file, input) = LineReport(child, 0);
        var print = await PrintedReport.RenderAsync(file, input);
        Assert.Empty(print.Warnings);
        using var pdf = PdfDocument.Open(print.Pdf);
        Assert.Contains(pdf.GetPages().SelectMany(page => page.Paths), p => p.IsFilled && p.FillColor!.ToRGBValues() is (1, 0, 0));
    }

    private static ReportDocument Lines()
    {
        var child = Open(ReportDocument.CreateFromTable("Line", [new("Day", TableColumnType.Number), new("Key", TableColumnType.Text)]));
        return Place(child, "Details", "KeyField", "Line.Key", null, 0);
    }

    private static async Task<string> PrintedLines(ReportDocument child, int count, bool linked = false)
    {
        var (file, input) = LineReport(child, count, linked);
        var (text, warnings) = await PrintAsync(file, input);
        Assert.Empty(warnings);
        return text.ReplaceLineEndings(" ");
    }

    private static (byte[] File, JsonElement Input) LineReport(ReportDocument child, int count, bool linked = false)
    {
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Title", TableColumnType.Text), new("Id", TableColumnType.Number)]));
        main = Place(main, "Report footer", "End", "Main.Title", null, 0);
        if (linked) child = Parameter(child, new() { Name = "Limit", Type = "Number" });
        int details = Section(main, "Details");
        main = Open(main.InsertControl(new("", details, "Subreport", "Lines", new(0, 0, 11000, 3000))
            { ReportName = "Lines.rpt", Report = child.SaveDesign(new()) }));
        if (linked) main = Open(main.SetSubreportLink(new(main.Layout.Sections[details].Objects.Single(o => o.Name == "Lines").Id, "Limit", "Main.Id", "Add")));
        var lines = Enumerable.Range(1, count).Select(day => new Dictionary<string, object> { ["Line.Day"] = day, ["Line.Key"] = "K" + day });
        var input = JsonSerializer.SerializeToElement(new
        {
            rows = new[] { new Dictionary<string, object> { ["Main.Title"] = "Finished", ["Main.Id"] = 1 } },
            subreports = new { Lines = lines }
        });
        return (main.SaveDesign(new()), input);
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
    [InlineData("{@Moment} - {@Day} = 0.5", "K2")]
    [InlineData("{@Day} - {@Moment} < -0.5", "K0 K4")]
    [InlineData("({@Moment} - DateTime(2026, 3, 28, 7, 0, 0)) * 24 = 1", "K3")]
    public async Task ADateIsMidnightInADifferenceWithAMoment(string condition, string taken)
    {
        var doc = Script(Script(Shifts(), "Day", "Date", "Date(2026, 3, 28)"), "Moment", "DateTime",
            "DateTime(2026, 3, 28, {Shift.Hour}, {Shift.Minute}, {Shift.Second})");
        doc = Script(doc, "Match", "Boolean", "WhileReadingRecords; " + condition);
        Assert.Equal(taken, await Keys(Select(doc, "{@Match}"), Input(ShiftRows())));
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
    [InlineData("'Cutoff #1/2/2026#\n(continued' & #1/2/2026#", "'Cutoff #1/2/2026#\n(continued' & Date(2026, 1, 2)")]
    [InlineData("#January 2 2026 10:30 AM#", "DateTime(2026, 1, 2, 10, 30, 0)")]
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
    [InlineData("ToText(Maximum({@At}) - 60) & Count({Shift.Key})", "11:58:59PM5.00", "23:58:595,00")]
    [InlineData("ToText(Maximum({@At}), \"HH:mm\")", "23:59", "23:59")]
    [InlineData("\"to \" & Maximum({@Day})", "to 3/24/2026", "to 24.03.2026")]
    [InlineData("If Maximum({@Day}) > Date(2026, 1, 1) Then ToText(Maximum({@Day})) Else \"\"", "3/24/2026", "24.03.2026")]
    [InlineData("If Maximum({@Day}) > Date(2026, 1, 1) Then ToText({@Day}) Else \"\"", "3/24/2026", "24.03.2026")]
    [InlineData("ToText(Minimum({@Day}) + 30) & Count({Shift.Key})", "3/31/20265.00", "31.03.20265,00")]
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

    // The report engine has no Xor. It asks the formula engine, and gives it the time as it has it.
    [Theory]
    [MemberData(nameof(Conditions))]
    [InlineData("{@At} > #12:00 PM#", "K0 K4")]
    public async Task ACallToTheFormulaEngineComparesTheTimeOfItsRecord(string condition, string taken)
    {
        if (condition.Contains("PrintTime", StringComparison.Ordinal) || condition.Contains("CurrentTime", StringComparison.Ordinal)) return;
        string called = "(" + condition + ") Xor False", shown = string.Join(" ", Enumerable.Range(0, Times.Length).Select(i => "K" + i).Except(taken.Split(' ')));
        foreach (string at in new[] { Calculated, Read })
        {
            Assert.Equal(shown, await Keys(Hide(Shifts(at), called), Input(ShiftRows())));
            Assert.Equal(shown, await KeysInSubreport(Hide(Shifts(at), called), ShiftRows(), linked: true));
            Assert.Equal(taken, await Keys(Select(Shifts(at), called), Input(ShiftRows())));
            Assert.Equal(taken, await KeysInSubreport(Select(Shifts(at), called), ShiftRows(), linked: true));
            var doc = Script(Shifts(at), "Mark", "String", "WhilePrintingRecords; If " + called + " Then {Shift.Key} Else \"\"");
            doc = Place(Open(doc.DeleteControl(doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == "KeyField").Id)), "Details", "MarkField", "@Mark", "Formula", 0);
            Assert.Equal(taken, await Keys(doc, Input(ShiftRows())));
            Assert.Equal(taken, await KeysInSubreport(doc, ShiftRows(), linked: true));
        }
    }

    // The first day of year 1 stands for a null in the report engine, and no time has that date.
    [Fact]
    public async Task ARecordWithoutATimeIsNotMidnightInACall()
    {
        var doc = Script(Clocks(), "Mark", "String", "WhilePrintingRecords; If ({customer.since_date} = Time(0, 0, 0)) Xor False Then \"midnight\" Else \"later\"");
        var rows = ClockRows().Append(new() { ["customer.customer_id"] = 5, ["customer.since_date"] = null }).ToArray();
        string[] lines = (await Print(Place(doc, "Details", "Mark", "@Mark", "Formula", 0), Input(rows))).Text.Split('\n');
        Assert.Equal(["later K0", "midnight K1", "later K2", "later K3", "later K4", "K5"], lines.Select(line => line.Trim()));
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
    // The report engine rounds what stands beside a whole number.
    [InlineData("Number", "If Count({@At}) > 99 Then Maximum({@At}) - Minimum({@At}) Else 2.6", "2.60")]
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

    // The names of the functions differ in Basic. A formula that waits for the read pass is calculated in the group selection.
    [Fact]
    public async Task AGroupSelectionReadsADateLiteralInBasic()
    {
        var doc = Script(Clocks(), "ReadId", "Number", "WhileReadingRecords; {customer.customer_id}");
        doc = Open(doc.SetScript(new("", "Score", "Basic", "Number", "Formula = {@ReadId} + Year(#1/2/2026#) + Hour(#10:30 AM#)")));
        doc = Place(Open(doc.InsertGroup(new("", "customer.customer_id", "Ascending", null))), "Details", "ReadField", "@ReadId", "Formula", 0);
        var (text, _) = await Print(Select(doc, "Sum({@Score}, {customer.customer_id}) = 2038", "Group selection"), Input(ClockRows()));
        Assert.Contains("2.00 K2", text);
        Assert.DoesNotContain("K1", text);
        Assert.DoesNotContain("K3", text);
    }

    // One minute after 23:59:59 is a time of the same day, 0:00:59.
    [Theory]
    [InlineData("Crystal", "WhilePrintingRecords; Shared NumberVar late; late := late + (If {@At} + 60 > Time(12, 0, 0) Then 1 Else 0); \"late \" & ToText(late, 0)", "late 1 K0 late 1 K1 late 2 K2 late 2 K3 late 2 K4")]
    [InlineData("Crystal", "WhilePrintingRecords; Shared NumberVar late; late := late + (If {@At} > #12:00 PM# Then 1 Else 0); \"late \" & ToText(late, 0)", "late 1 K0 late 1 K1 late 1 K2 late 1 K3 late 2 K4")]
    [InlineData("Basic", "WhilePrintingRecords\nShared late As Number\nlate = late + IIf({@At} > #12:00 PM#, 1, 0)\nFormula = \"late \" & ToText(late, 0)", "late 1 K0 late 1 K1 late 1 K2 late 1 K3 late 2 K4")]
    public async Task ARunningTotalCountsTheLateTimes(string syntax, string formula, string printed)
    {
        var doc = Open(Shifts().SetScript(new("", "Late", syntax, "String", formula)));
        Assert.Equal(printed, (await Print(Place(doc, "Details", "LateField", "@Late", "Formula", 0), Input(ShiftRows()))).Text.Trim().Replace("\n", " ", StringComparison.Ordinal));
    }

    // A variable of this name is a text here, and Time(1) its first character.
    [Fact]
    public async Task AGroupSelectionReadsAPartOfATextNamedTime()
    {
        var doc = Script(Clocks(), "ReadLabel", "String", "WhileReadingRecords; \"AM\"");
        doc = Open(doc.SetScript(new("", "Score", "Basic", "Number", "Dim Time As String\nTime = {@ReadLabel}\nFormula = Len(Time(1)) + {customer.customer_id}")));
        doc = Place(Open(doc.InsertGroup(new("", "customer.customer_id", "Ascending", null))), "Details", "ReadField", "@ReadLabel", "Formula", 0);
        var (text, _) = await Print(Select(doc, "Sum({@Score}, {customer.customer_id}) = 3", "Group selection"), Input(ClockRows()));
        Assert.Contains("AM K2", text);
        Assert.DoesNotContain("K1", text);
    }

    // The brackets are in a text over two lines, and nothing prints the formula.
    [Fact]
    public async Task ATextWithBracketsOverTwoLinesDoesNotStopThePrint()
    {
        var doc = Script(Shifts(), "Unused", "String", "Time(Count({Shift.Key}), 0, Length('a))\nb')) & \"\"");
        Assert.Equal("K0 K1 K2 K3 K4", await Keys(doc, Input(ShiftRows())));
    }

    // The read pass and the print both leave out the record without a time: nothing counts it, and nothing divides by its number.
    [Theory]
    [InlineData("{customer.since_date} < Time(17, 0, 0) - 3600", "1 of 100 K1 2 of 50 K2")]
    [InlineData("{customer.since_date} < CurrentTime - 60", "1 of 100 K1")]
    [InlineData("{customer.since_date} < Time(17, 0, 0)", "1 of 100 K1 2 of 50 K2")]
    [InlineData("{customer.since_date} + 60 < Time(17, 0, 0)", "1 of 100 K1 2 of 50 K2")]
    [InlineData("Not ({customer.since_date} In [Time(8, 0, 0), {?Hour}])", "1 of 33 K3")]
    public async Task AReadTimeFormulaSkipsARecordWithoutATime(string selection, string printed)
    {
        var doc = Script(Select(Clocks(), selection), "Number", "String", "WhileReadingRecords; NumberVar n; n := n + 1; ToText(n, 0) + \" of \" + ToText(100 / {customer.customer_id}, 0)");
        var rows = new[] { null, "08:00:00", "12:00:00", "23:00:00" }.Select((time, i) => new Dictionary<string, object?> { ["customer.customer_id"] = i, ["customer.since_date"] = time });
        Assert.Equal(printed, (await Print(Place(doc, "Details", "NumberField", "@Number", "Formula", 0), Input(rows))).Text.Trim().Replace("\n", " ", StringComparison.Ordinal));
    }

    // The formula engine selects by the text, and a null ends the selection in both passes.
    [Theory]
    [InlineData("Not ({Shift.Key} In [\"K1\", \"K7\"]) And #1/1/2026# <= #1/1/2026#")]
    [InlineData("HasValue({?Only}) Or Not ({Shift.Key} In [\"K1\", \"K7\"]) And #1/1/2026# <= #1/1/2026#")]
    public async Task AReadTimeFormulaSkipsARecordWithoutATextBesideADateLiteral(string selection)
    {
        var doc = Script(Select(Parameter(Shifts(), new() { Name = "Only", Type = "String", Optional = true }), selection), "Number", "Number", "WhileReadingRecords; NumberVar n; n := n + 1; n");
        var rows = ShiftRows();
        rows[0]["Shift.Key"] = null;
        Assert.Equal("1.00 K2 2.00 K3 3.00 K4", (await Print(Place(doc, "Details", "NumberField", "@Number", "Formula", 0), Input(rows))).Text.Trim().Replace("\n", " ", StringComparison.Ordinal));
    }

    // The report engine selects by the seconds between two values. The days of each one alone are no exact numbers.
    [Theory]
    [InlineData("({customer.since_date} + 1 / 24 - {customer.since_date}) * 24 = 1", "K0 K1 K2")]
    [InlineData("{customer.since_date} - {?Start} > 0.05", "K1")]
    [InlineData("{?Start} + 1 / 24 = {customer.since_date}", "K0")]
    public async Task ASelectionTakesTheRecordsOfAnExactDuration(string selection, string selected)
    {
        var doc = Parameter(Clocks("TemporalStamps.rpt"), new() { Name = "Start", Type = "DateTime" });
        var rows = new[] { "2026-01-02T09:00:00", "2026-01-03T12:00:00", "2026-01-02T08:30:00" }.Select((at, i) => new Dictionary<string, object> { ["customer.customer_id"] = i, ["customer.since_date"] = at });
        Assert.Equal(selected, await Keys(Select(doc, selection), Input(rows, new { Hour = "12:00:00", Start = "2026-01-02T08:00:00" })));
    }

    // Each branch is a call inside the one before it.
    [Fact]
    public void ManyBranchesAroundATimeDoNotMultiplyTheWork()
    {
        string expression = "RptStudioText5(Fields!At.Value)";
        for (int i = 0; i < 60; i++) expression = $"IIf(Fields!Key.Value = {i}, \"{i}\", {expression})";
        string written = PrintTimeFunctions.Expression("=" + expression);
        Assert.StartsWith("=IIf(Fields!Key.Value = 59, \"59\", IIf(", written, StringComparison.Ordinal);
        Assert.Contains("IIf(IsNothing(Fields!At.Value), \"\", Format(Fields!At.Value, ", written, StringComparison.Ordinal);
    }

    // The read pass leaves out the record of midnight as the print does, so that nothing divides by its hour.
    [Fact]
    public async Task AReadTimeFormulaSkipsTheRecordsThatTheClockLeavesOut()
    {
        var doc = Script(Select(Shifts(), "Hour(PrintTime) = 12 And ToText({Shift.Hour}) <> \"0.00\""), "Part", "Number", "WhileReadingRecords; 24 / {Shift.Hour}");
        string text = (await Print(Place(doc, "Details", "Part", "@Part", "Formula", 0), Input(ShiftRows([Times[1], Times[2], Times[3]])))).Text;
        Assert.Equal(["2.00", "K1", "3.00", "K2"], text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // The read pass takes the records that the subreport selects: from the day of the print, not from today.
    [Theory]
    [InlineData("{customer.since_date} >= CurrentDate")]
    [InlineData("{customer.since_date} >= PrintDate And {customer.since_date} < Today + 5")]
    public async Task AReadTimeFormulaCountsTheRecordsFromThePrintDay(string selection)
    {
        var child = Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TemporalDates.rpt")));
        foreach (string old in child.Layout.Sections.SelectMany(s => s.Objects).Select(o => o.Name).ToArray())
            child = Open(child.DeleteControl(child.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == old).Id));
        child = Script(Select(child, selection), "Number", "String", "WhileReadingRecords; NumberVar n; n := n + 1; ToText(n, 0) + \" of \" + ToText({customer.customer_id}, 0)");
        var main = Open(ReportDocument.CreateFromTable("Main", [new("Id", TableColumnType.Number)]));
        main = Open(main.InsertControl(new("", Section(main, "Details"), "Subreport", "Lines", new(0, 0, 11000, 3000))
            { ReportName = "Lines.rpt", Report = Place(child, "Details", "NumberField", "@Number", "Formula", 0).SaveDesign(new()) }));
        var rows = new[] { "2020-03-28", "2020-03-29", "2020-04-02" }.Select((day, i) => new Dictionary<string, object> { ["customer.customer_id"] = i + 7, ["customer.since_date"] = day });
        var (text, _) = await Print(main, new { rows = new[] { new Dictionary<string, object> { ["Main.Id"] = 1 } }, subreports = new { Lines = rows }, reportDate = "2020-03-29", reportTime = "12:00:00" });
        Assert.Equal("1 of 8\n2 of 9", text.Trim());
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
    [InlineData("@Today > Today And 'Today\nToday' > \"\"", "@Today > Date(2026, 3, 29) And 'Today\nToday' > \"\"")]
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
