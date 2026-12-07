using System.Text.Json;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class ConditionalTemporalFormatTests
{
    private static readonly byte[] Sample = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "BasicSyntax.rpt"));
    private const string Rows = """
        [{"customer.name":"Aster","customer.tier":"A","customer.credit_limit":100,"customer.account_code":"A1"},
         {"customer.name":"Birch","customer.tier":"B","customer.credit_limit":200,"customer.account_code":"A2"}]
        """;

    private static FormatTarget Target(ReportDocument doc, string name) => new("",
        doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.Name == name).FormatIndex!.Value);

    private static FormatProperty Prop(ReportDocument doc, FormatTarget target, string key) =>
        doc.InspectFormat(target).Properties.Single(p => p.Key == key);

    private static async Task<string> Print(byte[] report, JsonElement data)
    {
        var printed = await PrintedReport.RenderAsync(report, data);
        Assert.Empty(printed.Warnings);
        return PrintedReport.ReadPage(printed.Pdf, 1).Text;
    }

    private static (ReportDocument Doc, FormatTarget Target, int Band, int Index) CreateTemporalField(
        string formulaName, string resultType, string formulaText, string controlName)
    {
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetScript(new("", formulaName, "Crystal", resultType, formulaText)));
        int details = doc.Layout.Sections.ToList().FindIndex(s => s.Name == "Details");
        var placed = ReportDocument.Open(doc.InsertControl(new("", details, "Field", controlName, new(10600, 20, 2400, 200))
        {
            BindingKind = "Formula",
            Binding = "@" + formulaName
        }));
        var target = Target(placed, controlName);
        int index = placed.Layout.Sections[details].Objects.ToList().FindIndex(o => o.Name == controlName);
        return (placed, target, details, index);
    }

    [Fact]
    public async Task DateConditionalHooksWriteExactSapTag243SlotsAndMatchSap()
    {
        var (doc, target, band, index) = CreateTemporalField("SampleDate", "Date", "Date(2026, 7, 4)", "DetSampleDate");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DateOrder", Value: "2", Formula: "If {customer.account_code} = \"A1\" Then crYearMonthDay Else crDayMonthYear", Syntax: "Crystal"),
            new("Year", Value: "1", Formula: "If {customer.account_code} = \"A1\" Then crLongYear Else crShortYear", Syntax: "Crystal"),
            new("Month", Value: "1", Formula: "If {customer.account_code} = \"A1\" Then crLeadingZeroMonth Else crShortMonth", Syntax: "Crystal"),
            new("Day", Value: "1", Formula: "If {customer.account_code} = \"A1\" Then crLeadingZeroDay Else crNumericDay", Syntax: "Crystal"),
            new("DayOfWeek", Value: "2", Formula: "If {customer.account_code} = \"A1\" Then crNoDayOfWeek Else crShortDayOfWeek", Syntax: "Crystal"),
            new("DayOfWeekSeparator", Value: "", Formula: "\", \"", Syntax: "Crystal"),
            new("DayOfWeekPosition", Value: "0", Formula: "crLeadingDayOfWeek", Syntax: "Crystal"),
            new("DatePrefix", Value: "", Formula: "If {customer.account_code} = \"A1\" Then \"[\" Else \"\"", Syntax: "Crystal"),
            new("FirstDateSeparator", Value: "/", Formula: "If {customer.account_code} = \"A1\" Then \"-\" Else \" \"", Syntax: "Crystal"),
            new("SecondDateSeparator", Value: "/", Formula: "If {customer.account_code} = \"A1\" Then \"-\" Else \", \"", Syntax: "Crystal"),
            new("DateSuffix", Value: "", Formula: "If {customer.account_code} = \"A1\" Then \"]\" Else \"\"", Syntax: "Crystal")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var hooks = records.Where(r => r.Tag == 243).SelectMany(r => NativeConditions.Hooks(r, 242, formulaPoolOnly: true)).ToArray();
        Assert.Equal(0, Assert.Single(hooks, h => h.Name == "Date_Order").Entry);
        Assert.Equal(1, Assert.Single(hooks, h => h.Name == "Year_Type").Entry);
        Assert.Equal(2, Assert.Single(hooks, h => h.Name == "Month_Type").Entry);
        Assert.Equal(3, Assert.Single(hooks, h => h.Name == "Day_Type").Entry);
        Assert.Equal(4, Assert.Single(hooks, h => h.Name == "Day_Of_Week_Type").Entry);
        Assert.Equal(8, Assert.Single(hooks, h => h.Name == "Date_Zero_Separator").Entry);
        Assert.Equal(9, Assert.Single(hooks, h => h.Name == "Date_First_Separator").Entry);
        Assert.Equal(10, Assert.Single(hooks, h => h.Name == "Date_Second_Separator").Entry);
        Assert.Equal(11, Assert.Single(hooks, h => h.Name == "Date_Third_Separator").Entry);
        Assert.Equal(12, Assert.Single(hooks, h => h.Name == "Day_Of_Week_Separator").Entry);
        Assert.Equal(13, Assert.Single(hooks, h => h.Name == "Day_Of_Week_Position").Entry);

        var reopened = ReportDocument.Open(bytes);
        Assert.Equal(bytes, reopened.SetObjectFormat(new(target, [
            new("DateOrder", Formula: "If {customer.account_code} = \"A1\" Then crYearMonthDay Else crDayMonthYear", Syntax: "Crystal")
        ])));

        using var input = JsonDocument.Parse(Rows);
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["[2026-07-04]", "Sat, 4 Jul, 26"], previewed);

        string printed = await Print(bytes, input.RootElement);
        Assert.Contains("[2026-07-04]", printed);
        Assert.Contains("Sat, 4 Jul, 26", printed);
    }

    [Fact]
    public async Task TimeConditionalHooksWriteSwappedSapTag247SlotsAndSupportCustomAmPm()
    {
        var (doc, target, band, index) = CreateTemporalField("SampleTime", "Time", "Time(13, 5, 9)", "DetSampleTime");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("TimeBase", Value: "0", Formula: "If {customer.account_code} = \"A1\" Then crTwentyFourHour Else crTwelveHour", Syntax: "Crystal"),
            new("AmPmPosition", Value: "1", Formula: "crAMPMAfter", Syntax: "Crystal"),
            new("Hour", Value: "0", Formula: "crLeadingZeroHour", Syntax: "Crystal"),
            new("Minute", Value: "0", Formula: "crLeadingZeroMinute", Syntax: "Crystal"),
            new("Second", Value: "0", Formula: "If {customer.account_code} = \"A1\" Then crLeadingZeroSecond Else crNoSecond", Syntax: "Crystal"),
            new("AM", Value: " a.m.", Formula: "\" a.m.\"", Syntax: "Crystal"),
            new("PM", Value: " p.m.", Formula: "\" p.m.\"", Syntax: "Crystal"),
            new("HourSeparator", Value: ":", Formula: "If {customer.account_code} = \"A1\" Then \".\" Else \":\"", Syntax: "Crystal"),
            new("MinuteSeparator", Value: ":", Formula: "\":\"", Syntax: "Crystal")
        ]));

        // Verify SAP SP40 swapped slots 5..8 on tag 247!
        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var hooks = records.Where(r => r.Tag == 247).SelectMany(r => NativeConditions.Hooks(r, 246, formulaPoolOnly: true)).ToArray();
        Assert.Equal(0, Assert.Single(hooks, h => h.Name == "Time_Base").Entry);
        Assert.Equal(1, Assert.Single(hooks, h => h.Name == "AM_PM_Type").Entry);
        Assert.Equal(2, Assert.Single(hooks, h => h.Name == "Hour_Type").Entry);
        Assert.Equal(3, Assert.Single(hooks, h => h.Name == "Minute_Type").Entry);
        Assert.Equal(4, Assert.Single(hooks, h => h.Name == "Second_Type").Entry);
        Assert.Equal(5, Assert.Single(hooks, h => h.Name == "Hour_Minute_Separator").Entry);
        Assert.Equal(6, Assert.Single(hooks, h => h.Name == "Minute_Second_Separator").Entry);
        Assert.Equal(7, Assert.Single(hooks, h => h.Name == "AM_String").Entry);
        Assert.Equal(8, Assert.Single(hooks, h => h.Name == "PM_String").Entry);

        var reopened = ReportDocument.Open(bytes);
        using var input = JsonDocument.Parse(Rows);
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["13.05:09", "01:05 p.m."], previewed);

        string printed = await Print(bytes, input.RootElement);
        Assert.Contains("13.05:09", printed);
        Assert.Contains("01:05 p.m.", printed);
    }

    [Fact]
    public async Task DateTimeConditionalOrderAndSeparatorWorkInBasicAndCrystal()
    {
        var (doc, target, band, index) = CreateTemporalField("SampleDT", "DateTime", "DateTime(2026, 7, 4, 13, 5, 9)", "DetSampleDT");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DateOrder", "0"),
            new("Year", "1"),
            new("Month", "1"),
            new("Day", "1"),
            new("FirstDateSeparator", "-"),
            new("SecondDateSeparator", "-"),
            new("TimeBase", "1"),
            new("Hour", "0"),
            new("Minute", "0"),
            new("Second", "2"),
            new("HourSeparator", ":"),
            new("DateTimeOrder", Value: "0", Formula: "If {customer.account_code} = \"A1\" Then\n  Formula = crDateThenTime\nElse\n  Formula = crTimeThenDate\nEnd If", Syntax: "Basic"),
            new("DateTimeSeparator", Value: " ", Formula: "If {customer.account_code} = \"A1\" Then\n  Formula = \" @ \"\nElse\n  Formula = \" | \"\nEnd If", Syntax: "Basic")
        ]));

        var records = TslvReader.ReadAll(NativeReportFixture.Payload(bytes));
        var hooks = records.Where(r => r.Tag == 245).SelectMany(r => NativeConditions.Hooks(r, 244, formulaPoolOnly: true)).ToArray();
        Assert.Equal(0, Assert.Single(hooks, h => h.Name == "Date_Time_Order").Entry);
        Assert.Equal(1, Assert.Single(hooks, h => h.Name == "Date_Time_Separator_String").Entry);

        var reopened = ReportDocument.Open(bytes);
        Assert.Equal("Basic", Prop(reopened, target, "DateTimeOrder").Syntax);
        using var input = JsonDocument.Parse(Rows);
        var previewed = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(reopened.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["2026-07-04 @ 13:05", "13:05 | 2026-07-04"], previewed);

        string printed = await Print(bytes, input.RootElement);
        Assert.Contains("2026-07-04 @ 13:05", printed);
        Assert.Contains("13:05 | 2026-07-04", printed);

        // DisplayString wins over temporal formatting.
        var withDisplay = reopened.SetObjectFormat(new(target, [new("DisplayString", Formula: "\"CUSTOM\"", Syntax: "Crystal")]));
        Assert.Contains("CUSTOM", await Print(withDisplay, input.RootElement));
    }

    [Theory]
    [InlineData("Date", "Date(2026, 7, 4)", "DateOrder", "9", "Date_Order")]
    [InlineData("Time", "Time(13, 5, 9)", "TimeBase", "5", "Time_Base")]
    [InlineData("DateTime", "DateTime(2026, 7, 4, 13, 5, 9)", "DateTimeOrder", "9", "Date_Time_Order")]
    public async Task TemporalOutOfRangeEnumFailsPrintEvenWhenSuppressed(
        string resultType, string formulaText, string key, string badExpr, string expectedHook)
    {
        var (doc, target, _, _) = CreateTemporalField("SampleBad", resultType, formulaText, "DetSampleBad");
        var bytes = doc.SetObjectFormat(new(target, [
            new("Suppress", "true"),
            new(key, Formula: badExpr, Syntax: "Crystal")
        ]));
        var reopened = ReportDocument.Open(bytes);
        using var input = JsonDocument.Parse(Rows);
        var preview = reopened.PreviewRow("", input.RootElement[0].GetRawText());
        Assert.Contains(preview.Diagnostics, d => d.Contains("Expected a whole number from 0 to", StringComparison.Ordinal));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrintedReport.RenderAsync(bytes, input.RootElement));
        Assert.Contains(expectedHook, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DateWindowsDefaultAndSystemDefaultsAndStaticCustomAmPmMatchSap()
    {
        // 1. DateWindowsDefault: crWindowsLong (0), crWindowsShort (1), crCustom (2)
        var (doc, target, band, index) = CreateTemporalField("SampleWinDate", "Date", "Date(2026, 7, 4)", "DetWinDate");
        var winBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DateOrder", "0"),
            new("Year", "1"),
            new("Month", "1"),
            new("Day", "1"),
            new("FirstDateSeparator", "-"),
            new("SecondDateSeparator", "-"),
            new("DateWindowsDefault", Formula: "If {customer.account_code} = \"A1\" Then crWindowsLong Else crCustom", Syntax: "Crystal")
        ]));
        var winDoc = ReportDocument.Open(winBytes);
        using var input = JsonDocument.Parse(Rows);
        var winPreview = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(winDoc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["Saturday, July 4, 2026", "2026-07-04"], winPreview);
        string winPrinted = await Print(winBytes, input.RootElement);
        Assert.Contains("Saturday, July 4, 2026", winPrinted);
        Assert.Contains("2026-07-04", winPrinted);

        // 2. Date under SystemDefaults = true with explicit override vs DefaultAttribute
        var sysBytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "true"),
            new("DateOrder", Formula: "If {customer.account_code} = \"A1\" Then crYearMonthDay Else DefaultAttribute", Syntax: "Crystal"),
            new("FirstDateSeparator", Formula: "If {customer.account_code} = \"A1\" Then \"-\" Else DefaultAttribute", Syntax: "Crystal")
        ]));
        var sysDoc = ReportDocument.Open(sysBytes);
        var sysPreview = input.RootElement.EnumerateArray()
            .Select(r => Assert.IsType<string>(sysDoc.PreviewRow("", r.GetRawText()).Sections[band].Objects[index].Text))
            .ToArray();
        Assert.Equal(["2026-7/4", "7/4/2026"], sysPreview);
        string sysPrinted = await Print(sysBytes, input.RootElement);
        Assert.Contains("2026-7/4", sysPrinted);
        Assert.Contains("7/4/2026", sysPrinted);

        // 3. Static custom AM/PM (" a.m." / " p.m.") with NO formulas prints and previews accurately.
        var (tDoc, tTarget, tBand, tIndex) = CreateTemporalField("SampleStaticTime", "Time", "Time(13, 5, 9)", "DetStaticTime");
        var tBytes = tDoc.SetObjectFormat(new(tTarget, [
            new("SystemDefaults", "false"),
            new("TimeBase", "0"),
            new("AmPmPosition", "1"),
            new("Hour", "0"),
            new("Minute", "0"),
            new("Second", "2"),
            new("AM", " a.m."),
            new("PM", " p.m."),
            new("HourSeparator", ":")
        ]));
        var tReopened = ReportDocument.Open(tBytes);
        Assert.Equal("01:05 p.m.", tReopened.PreviewRow("", input.RootElement[0].GetRawText()).Sections[tBand].Objects[tIndex].Text);
        Assert.Contains("01:05 p.m.", await Print(tBytes, input.RootElement));
    }

    [Fact]
    public async Task PlacedPrintDateSupportsConditionalDateFormatting()
    {
        var doc = ReportDocument.Open(Sample);
        doc = ReportDocument.Open(doc.SetPrintDateAndTime(new(false, "2026-07-04", "13:05:09")));
        doc = ReportDocument.Open(doc.InsertControl(new("", 0, "Field", "HdrPrintDate", new(10600, 0, 2200, 240))
        {
            BindingKind = "Special",
            Binding = "Print Date"
        }));
        var target = Target(doc, "HdrPrintDate");
        var bytes = doc.SetObjectFormat(new(target, [
            new("SystemDefaults", "false"),
            new("DateOrder", Formula: "crYearMonthDay", Syntax: "Crystal"),
            new("Year", "1"),
            new("Month", "1"),
            new("Day", "1"),
            new("FirstDateSeparator", Formula: "\"-\"", Syntax: "Crystal"),
            new("SecondDateSeparator", Formula: "\"-\"", Syntax: "Crystal")
        ]));
        var reopened = ReportDocument.Open(bytes);
        int objIndex = reopened.Layout.Sections[0].Objects.ToList().FindIndex(o => o.Name == "HdrPrintDate");
        using var input = JsonDocument.Parse(Rows);
        Assert.Equal("2026-07-04", reopened.PreviewRow("", input.RootElement[0].GetRawText()).Sections[0].Objects[objIndex].Text);
        Assert.Contains("2026-07-04", await Print(bytes, input.RootElement));
    }
}
