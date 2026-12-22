using System.Text.Json;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class TimeGroupInsertionTests
{
    // TemporalStamps stores since_date as a DateTime, TemporalTimes as a Time.
    private const string Field = "customer.since_date";
    private const string Id = "customer.customer_id";
    private static readonly string[] TimeIntervals = ["BySecond", "ByMinute", "ByHour", "ByAmPm"];
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));
    private static NewGroup Group(string? interval, string order = "Ascending") => new("", Field, order) { Interval = interval };

    private static byte[] Condition(byte[] file)
    {
        var record = TslvReader.ReadAll(Payload(file)).Last(r => r.Tag == 229);
        Assert.Equal(Field, record.ReadMutf8String(0, out int n));
        return record.Data[(n + 3)..(n + 6)];
    }

    [Theory]
    [InlineData("TemporalStamps.rpt", "BySecond", 8)]
    [InlineData("TemporalStamps.rpt", "ByMinute", 9)]
    [InlineData("TemporalStamps.rpt", "ByHour", 10)]
    [InlineData("TemporalStamps.rpt", "ByAmPm", 11)]
    [InlineData("TemporalTimes.rpt", "BySecond", 8)]
    [InlineData("TemporalTimes.rpt", "ByMinute", 9)]
    [InlineData("TemporalTimes.rpt", "ByHour", 10)]
    [InlineData("TemporalTimes.rpt", "ByAmPm", 11)]
    public void TimeOfDayGroupsStoreTheRuntimeDateConditionAndReopen(string report, string interval, byte code)
    {
        byte[] source = Sample(report);
        byte[] saved = ReportDocument.Open(source).InsertGroup(Group(interval, "Descending"));
        var group = Assert.Single(ReportDocument.Open(saved).Layout.Groups);
        Assert.Equal((Field, interval, "Descending"), (group.Field, group.Interval, group.Order));
        Assert.True(group.CanEditInterval);
        Assert.True(group.CanEditOrder);
        Assert.Equal(new byte[] { code, 1, 1 }, Condition(saved));
        Assert.Equal(StreamBytes(source, name: "QESession"), StreamBytes(saved, name: "QESession"));
        Assert.Equal(saved, ReportDocument.Open(saved).SaveDesign(new()));
    }

    [Fact]
    public void EachFieldTypeOffersOnlyItsOwnIntervals()
    {
        var times = ReportDocument.Open(Sample("TemporalTimes.rpt"));
        Assert.Equal([Field], times.Layout.GroupDateFields);
        Assert.Equal(TimeIntervals, times.Layout.GroupFieldIntervals[Field]);
        var stamps = ReportDocument.Open(Sample("TemporalStamps.rpt")).Layout.GroupFieldIntervals[Field];
        Assert.Equal(12, stamps.Count);
        Assert.Equal(("Daily", "ByAmPm"), (stamps[0], stamps[11]));
        var date = ReportDocument.Open(Sample("TemporalDates.rpt"));
        Assert.Equal(8, date.Layout.GroupFieldIntervals[Field].Count);
        Assert.False(date.Layout.GroupFieldIntervals.ContainsKey(Id));

        Assert.Throws<ArgumentException>(() => times.InsertGroup(Group("Daily")));
        Assert.Throws<ArgumentException>(() => date.InsertGroup(Group("ByHour")));
        // A Time column without a choice breaks on each second, its first interval.
        Assert.Equal("BySecond", Assert.Single(ReportDocument.Open(times.InsertGroup(Group(null))).Layout.Groups).Interval);

        var time = ReportDocument.Open(times.InsertGroup(Group("ByHour")));
        var group = Assert.Single(time.Layout.Groups);
        Assert.Equal(TimeIntervals, group.Intervals);
        Assert.Throws<ArgumentException>(() => time.SaveDesign(new() { GroupIntervals = { [group.Id] = "Monthly" } }));
        var daily = ReportDocument.Open(date.InsertGroup(Group("Daily")));
        Assert.Throws<ArgumentException>(() => daily.SaveDesign(new()
            { GroupIntervals = { [Assert.Single(daily.Layout.Groups).Id] = "ByMinute" } }));
    }

    [Theory]
    [InlineData("TemporalStamps.rpt", "Daily", "ByHour", 10)]
    [InlineData("TemporalStamps.rpt", "ByMinute", "Monthly", 4)]
    [InlineData("TemporalTimes.rpt", "ByHour", "ByAmPm", 11)]
    public void EditingTheIntervalOrTheOrderChangesOnlyThatValue(string report, string from, string to, byte code)
    {
        byte[] original = ReportDocument.Open(Sample(report)).InsertGroup(Group(from));
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        byte[] edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = to } });
        var reopened = ReportDocument.Open(edited);
        Assert.Equal(group with { Interval = to }, Assert.Single(reopened.Layout.Groups));
        byte[] expected = Payload(original);
        var condition = TslvReader.ReadAll(expected).Last(r => r.Tag == 229);
        condition.ReadMutf8String(0, out int used);
        expected[condition.StreamOffset + 8 + used + 3] = (byte)(229 ^ code);
        Assert.Equal(expected, Payload(edited));
        Assert.Equal(Payload(original), Payload(reopened.SaveDesign(new() { GroupIntervals = { [group.Id] = from } })));

        byte[] reversed = reopened.SaveDesign(new() { GroupOrders = { [group.Id] = "Descending" } });
        Assert.Equal(new byte[] { code, 1, 1 }, Condition(reversed));
    }

    // Both sides of an hour and of midnight, the same time on another date and one time twice.
    // Each customer number is a power of two, so a group's subtotal names its records.
    private static readonly (int Id, string Stamp)[] Stamps =
    [
        (1, "2024-01-03T08:59:59"), (2, "2024-01-03T09:00:00"), (4, "2024-01-03T09:00:00"),
        (8, "2024-01-03T23:59:59"), (16, "2024-01-04T00:00:00"), (32, "2024-01-04T09:00:00")
    ];

    [Fact, Culture("en-US")]
    public async Task HourGroupsBreakAtTheHourAndAtMidnightAndKeepDatesApart()
    {
        var expected = new[]
        {
            "1/3/2024 8:00AM=1", "1/3/2024 9:00AM=6", "1/3/2024 11:00PM=8", "1/4/2024 12:00AM=16", "1/4/2024 9:00AM=32"
        };
        Assert.Equal(expected, await Printed("TemporalStamps.rpt", "ByHour", "Ascending", ""));
        Assert.Equal(expected.Reverse(), await Printed("TemporalStamps.rpt", "ByHour", "Descending", ""));
    }

    // The converter writes a 12-hour time with AM or PM in every culture. What SP40 prints on a
    // 24-hour machine is unmeasured; the groups and their order do not depend on the caption.
    [Fact, Culture("nb-NO")]
    public async Task NorwegianCaptionsUseTheLocalDateAndTheSameGroups()
    {
        Assert.Equal(["03.01.2024 8:00AM=1", "03.01.2024 9:00AM=6", "03.01.2024 11:00PM=8",
                "04.01.2024 12:00AM=16", "04.01.2024 9:00AM=32"],
            await Printed("TemporalStamps.rpt", "ByHour", "Ascending", ""));
        Assert.Equal(["03.01.2024 12:00AM=7", "03.01.2024 12:00PM=8", "04.01.2024 12:00AM=48"],
            await Printed("TemporalStamps.rpt", "ByAmPm", "Ascending", ""));
    }

    [Theory, Culture("en-US")]
    [InlineData("ByHour", "12:00AM=16;8:00AM=1;9:00AM=38;11:00PM=8")]
    [InlineData("ByMinute", "12:00AM=16;8:59AM=1;9:00AM=38;11:59PM=8")]
    [InlineData("BySecond", "12:00:00AM=16;8:59:59AM=1;9:00:00AM=38;11:59:59PM=8")]
    [InlineData("ByAmPm", "12:00AM=55;12:00PM=8")]
    public async Task TimeColumnGroupsAreNamedByTheTimeAlone(string interval, string groups) =>
        Assert.Equal(groups.Split(';'), await Printed("TemporalTimes.rpt", interval, "Ascending", "1899-12-30"));

    // Each printed group name with the subtotal that follows its records. A time column takes
    // each stamp's time on the base date that stored times carry.
    private static async Task<string[]> Printed(string report, string interval, string order, string baseDate)
    {
        byte[] saved = ReportDocument.Open(Sample(report)).InsertGroup(Group(interval, order) with { SumField = Id });
        var rows = Stamps.Select(s => new Dictionary<string, object>
            { [Id] = s.Id, [Field] = baseDate.Length == 0 ? s.Stamp : baseDate + s.Stamp[10..] });
        var print = await PrintedReport.RenderAsync(saved, JsonSerializer.SerializeToElement(rows));
        int pages = PrintedReport.ReadPage(print.Pdf, 1).Count;
        var lines = Enumerable.Range(1, pages).SelectMany(n => PrintedReport.ReadPage(print.Pdf, n).Text
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var result = new List<string>();
        string? name = null;
        foreach (var line in lines)
        {
            if (Regex.IsMatch(line, @"^([\d./]+ )?\d+:\d\d(:\d\d)?(AM|PM)$")) name = line;
            else if (Regex.IsMatch(line, @"^\d+([.,]00)?$")) result.Add(name + "=" + line.Split('.', ',')[0]);
        }
        return result.ToArray();
    }

    [SavedOrdersTest]
    public void ATimeOfDayIntervalOnAGroupLeavesTheCrossTabOnTheSameFieldAlone()
    {
        var original = Sample("SavedOrders.rpt");
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        byte[] edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = "ByHour" } });
        var before = TslvReader.ReadAll(Payload(original)).Where(r => r.Tag == 229).ToArray();
        var after = TslvReader.ReadAll(Payload(edited)).Where(r => r.Tag == 229).ToArray();
        Assert.Equal(before[0].Data, after[0].Data);
        Assert.Single(before[1].Data.Zip(after[1].Data), p => p.First != p.Second);
        Assert.Equal("ByHour", Assert.Single(ReportDocument.Open(edited).Layout.Groups).Interval);
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(edited, name: "QESession"));
    }
}
