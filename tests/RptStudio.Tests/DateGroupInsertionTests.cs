using System.Globalization;
using System.Text.Json;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;
using static RptStudio.Tests.NativeReportFixture;

namespace RptStudio.Tests;

public sealed class DateGroupInsertionTests
{
    private const string DateField = "carrier_scorecard.period_month";
    private const string Timestamp = "tracking_event.event_time";
    private static readonly NewGroup Monthly = new("", DateField, "Descending", "carrier_scorecard.claims_count") { Interval = "Monthly" };
    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name));

    [Fact, InvariantCulture]
    public async Task DailyCaptionsUseTheSameShortDateAsTheDetailOnAnInvariantHost()
    {
        Assert.Equal(["1/2/2026", "1/2/2026", "1/2/2026"], await DailyPage(MachineFormats.Current.ShortDatePattern));
    }

    [Fact, Culture("nb-NO")]
    public async Task DailyCaptionsKeepTheLocalDateAndLeaveExplicitDetailFormattingAlone()
    {
        string local = new DateTime(2026, 1, 2).ToString("d", CultureInfo.CurrentCulture);
        Assert.Equal([local, "2026-01-02", "2026-01-02"], await DailyPage("yyyy-MM-dd"));
    }

    [Theory, InvariantCulture]
    [InlineData("Daily", "2/21/2026")]
    [InlineData("Weekly", "02/15/2026")]
    [InlineData("Semimonthly", "02/16/2026")]
    [InlineData("Monthly", "2/2026")]
    [InlineData("Quarterly", "2026-01")]
    [InlineData("Semiannually", "2026-01")]
    [InlineData("Annually", "2026")]
    public async Task AnUndatedGroupHasNoDateCaption(string interval, string caption)
    {
        Assert.Equal([caption, "2026-02-21"], await DailyPage("yyyy-MM-dd", Enum.Parse<GroupCondition>(interval), [null, "2026-02-21"]));
    }

    [Theory, InvariantCulture]
    [InlineData(GroupCondition.Biweekly)]
    [InlineData(GroupCondition.ByHour)]
    [InlineData(GroupCondition.ByMinute)]
    [InlineData(GroupCondition.BySecond)]
    [InlineData(GroupCondition.ByAmPm)]
    public async Task AGroupWithoutATimestampHasNoCaption(GroupCondition interval)
    {
        const string when = "2026-02-21T17:22:33";
        var known = await DailyPage("yyyy-MM-dd", interval, [when], stamp: true);
        Assert.Equal(2, known.Length);
        Assert.Equal(known, await DailyPage("yyyy-MM-dd", interval, [null, when], stamp: true));
    }

    [Fact, InvariantCulture]
    public async Task AnEmbeddedCaptionLeavesItsSurroundingTextAlone() =>
        Assert.Equal(["Month", "Month 2026-02", "2026-02-21"],
            await DailyPage("yyyy-MM-dd", GroupCondition.Monthly, [null, "2026-02-21"], embedded: true));

    private static async Task<string[]> DailyPage(string detailPattern, GroupCondition interval = GroupCondition.Daily, string?[]? dates = null,
        bool stamp = false, bool embedded = false)
    {
        var report = new ReportDefinition
        {
            DataSources = [new() { Tables = [new() { Name = "Orders", Columns = [new() { Name = "Placed", DataType = "DateTime" }] }] }],
            Fields = [new DatabaseField { Name = "Placed", TableName = "Orders", ColumnName = "Placed", DataType = "DateTime", DateOnly = !stamp }],
            Groups = [new GroupDefinition { TableName = "Orders", FieldName = "Placed", Condition = interval }],
            Sections = [
                new Section { Type = SectionType.GroupHeader, HeightTwips = 300, Objects = [
                    embedded ? new TextObject { Name = "Label", Text = "Month {Group #1 Name}", Bounds = new(0, 0, 5400, 280) } :
                    new FieldObject { Name = "Day", FieldName = "Group #1 Name", Bounds = new(0, 0, 5400, 280) }] },
                new Section { Type = SectionType.Details, HeightTwips = 300, Objects = [
                    new FieldObject { Name = "Date", FieldName = "Placed", Bounds = new(0, 0, 2400, 280),
                        Format = new() { FormatString = detailPattern } }] }
            ]
        };
        var rows = JsonSerializer.SerializeToElement((dates ?? ["2026-01-02", "2026-01-02"]).Select(day => new { Placed = day }));
        var print = await ModelPrinter.RenderAsync(report, PrintData.Read(rows, report), new HashSet<string>());
        Assert.Empty(print.Warnings);
        return PrintedReport.ReadPage(print.Pdf, 1).Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    [Theory]
    [InlineData(null, 0, "Daily")]
    [InlineData("Daily", 0, "Daily")]
    [InlineData("Weekly", 1, "Weekly")]
    [InlineData("Biweekly", 2, "Biweekly")]
    [InlineData("Semimonthly", 3, "Semimonthly")]
    [InlineData("Monthly", 4, "Monthly")]
    [InlineData("Quarterly", 5, "Quarterly")]
    [InlineData("Semiannually", 6, "Semiannually")]
    [InlineData("Annually", 7, "Annually")]
    public void DateGroupWritesTheStoredCalendarOrdinalAndKeepsItsOrderIndependent(string? interval, byte code, string expected)
    {
        byte[] source = Sample("CarrierScorecard.rpt");
        var doc = ReportDocument.Open(source);
        Assert.Equal([DateField], doc.Layout.GroupDateFields);
        Assert.DoesNotContain(DateField, doc.Layout.GroupSumFields);
        var saved = doc.InsertGroup(Monthly with { Interval = interval });
        var reopened = ReportDocument.Open(saved);
        var group = reopened.Layout.Groups.Last();
        Assert.Equal((DateField, expected, "Descending"), (group.Field, group.Interval, group.Order));
        Assert.Null(reopened.Layout.Groups.First().Interval);
        Assert.True(group.CanEditOrder);
        var record = TslvReader.ReadAll(Payload(saved)).Last(r => r.Tag == 229);
        Assert.Equal(DateField, record.ReadMutf8String(0, out int n));
        Assert.Equal(new byte[] {code, 1, 1}, record.Data[(n + 3)..(n + 6)]);
        var reversed = reopened.SaveDesign(new() { GroupOrders = { [group.Id] = "Ascending" } });
        var active = ReportDocument.Open(reversed).Layout.Groups.Last();
        Assert.Equal((expected, "Ascending"), (active.Interval, active.Order));
        Assert.Equal(StreamBytes(source, name: "QESession"), StreamBytes(reversed, name: "QESession"));
    }

    [Fact, Culture("nb-NO")]
    public async Task MonthlySubtotalsSeparateTheSameMonthInDifferentYearsAndApplyInsideEachCarrier()
    {
        var saved = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var text = await PageText(saved, JsonSerializer.Deserialize<JsonElement>(Sample("DateScorecards.json")));
        Assert.Matches(@"(?s)Apex Freight.*?2026-01\s+.*?20\.00\s+2025-01\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00", text);
        Assert.Matches(@"(?s)Beacon Line\s+2025-01\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00", text);
    }

    [Fact, Culture("en-US")]
    public async Task MonthFirstCaptionsKeepTotalsAndSortByPeriod()
    {
        var saved = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var text = await PageText(saved, JsonSerializer.Deserialize<JsonElement>(Sample("DateScorecards.json")));
        Assert.Matches(@"(?s)Apex Freight.*?\b1/2026\s+.*?20\.00\s+1/2025\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00", text);
        Assert.Matches(@"(?s)Beacon Line\s+1/2025\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00", text);
    }

    // The expected subtotal follows the machine's culture, but a field object prints its number in the
    // report's ("25.00" under nb-NO). Which SP40 does is unmeasured.
    [Fact, InvariantCulture]
    public async Task SaturdayAndSundayTimestampsHaveSeparateWeeklySubtotalsInTheInnermostManifestGroup()
    {
        var doc = ReportDocument.Open(Sample("OperationalManifest.rpt"));
        Assert.Contains(Timestamp, doc.Layout.GroupDateFields);
        byte[] saved = doc.InsertGroup(new("", Timestamp, "Ascending", "shipment.freight_cost") { Interval = "Weekly" });
        var groups = ReportDocument.Open(saved).Layout.Groups;
        Assert.Equal(doc.Layout.Groups, groups.Take(doc.Layout.Groups.Count));
        Assert.Equal((Timestamp, "Weekly"), (groups.Last().Field, groups.Last().Interval));
        var records = new[] {
            Event("2023-01-07T23:59:00", 1, 25), Event("2023-01-08T00:01:00", 2, 10), Event("2023-01-08T21:45:00", 3, 7)
        };
        var text = await PageText(saved, JsonSerializer.SerializeToElement(new { rows = records }));
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        int first = Array.IndexOf(lines, new DateTime(2023, 1, 1).ToString("d", CultureInfo.CurrentCulture));
        int second = Array.IndexOf(lines, new DateTime(2023, 1, 8).ToString("d", CultureInfo.CurrentCulture));
        Assert.True(first >= 0 && second > first, text);
        Assert.Contains(25m.ToString("F2", CultureInfo.CurrentCulture), lines[(first + 1)..second]);
        Assert.Contains(17m.ToString("F2", CultureInfo.CurrentCulture), lines[(second + 1)..]);

        static Dictionary<string, object> Event(string date, int id, int cost) => new()
        {
            ["region.name"] = "North", ["country.name"] = "Fiction", ["province.name"] = "North Coast",
            ["city.name"] = "Harbor", ["facility.name"] = "Main depot", ["carrier.name"] = "Apex Freight",
            ["service_level.name"] = "Standard", [Timestamp] = date, ["tracking_event.event_type"] = "Event",
            ["shipment.booked_date"] = "2023-01-05", ["shipment_status.code"] = "OPEN",
            ["shipment.shipment_id"] = id, ["sales_order.order_id"] = 101, ["customer.name"] = "Fictional customer",
            ["shipment.weight_kg"] = 10, ["shipment.freight_cost"] = cost
        };
    }

    [Fact]
    public void InvalidFieldsAndIntervalsLeaveTheSourceIntact()
    {
        var source = Sample("CarrierScorecard.rpt");
        var doc = ReportDocument.Open(source);
        foreach (var request in new[] { Monthly with { Field = "carrier.name" }, Monthly with { Field = "@TargetPct" },
            Monthly with { Field = "carrier_scorecard.claims_count" }, Monthly with { Interval = "ByHour" }, Monthly with { Interval = "" } })
            Assert.Throws<ArgumentException>(() => doc.InsertGroup(request));
        Assert.Equal(source, doc.SaveDesign(new()));
    }

    [SavedOrdersTest]
    public void NativeGroupNameAndMonthlyConditionMatchTheOriginalMonthlyOrdersGroup()
    {
        var original = TslvReader.ReadAll(Payload(Sample("SavedOrders.rpt")));
        var newFile = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly with { Order = "Ascending" });
        var created = TslvReader.ReadAll(Payload(newFile));
        Assert.Equal(original.First(r => r.Tag == 121).ParseChildren()[0].Data, created.Last(r => r.Tag == 121).ParseChildren()[0].Data);
        static byte[] Codes(TslvRecord r)
        {
            r.ReadMutf8String(0, out int n);
            return r.Data[(n + 3)..(n + 6)];
        }
        Assert.Equal(Codes(original.First(r => r.Tag == 229)), Codes(created.Last(r => r.Tag == 229)));
    }

    [Theory]
    [InlineData("Daily", 0)]
    [InlineData("Weekly", 1)]
    [InlineData("Biweekly", 2)]
    [InlineData("Semimonthly", 3)]
    [InlineData("Monthly", 4)]
    [InlineData("Quarterly", 5)]
    [InlineData("Semiannually", 6)]
    [InlineData("Annually", 7)]
    public void EditingACalendarIntervalChangesOnlyTheIntervalByte(string interval, byte ordinal)
    {
        var original = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var doc = ReportDocument.Open(original);
        var group = doc.Layout.Groups.Last();
        Assert.True(group.CanEditInterval);
        Assert.False(doc.Layout.Groups.First().CanEditInterval);
        var edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = interval } });
        if (interval == "Monthly") Assert.Equal(original, edited);
        var after = ReportDocument.Open(edited);
        Assert.Equal(group with { Interval = interval }, after.Layout.Groups.Last());
        Assert.Equal(doc.Layout.Groups.First(), after.Layout.Groups.First());
        byte[] before = Payload(original), expected = (byte[])before.Clone();
        var condition = TslvReader.ReadAll(before).Last(r => r.Tag == 229);
        condition.ReadMutf8String(0, out int used);
        expected[condition.StreamOffset + 8 + used + 3] = (byte)(229 ^ ordinal);
        Assert.Equal(expected, Payload(edited));
        Assert.Equal(before, Payload(after.SaveDesign(new() { GroupIntervals = { [group.Id] = "Monthly" } })));
    }

    [SavedOrdersTest]
    public async Task ChangingAnExistingTimestampGroupKeepsItsSeparateGridDimensionAndSavedRows()
    {
        var original = Sample("SavedOrders.rpt");
        var doc = ReportDocument.Open(original);
        var group = Assert.Single(doc.Layout.Groups);
        Assert.True(group.CanEditInterval);
        var edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = "Weekly" } });
        var before = TslvReader.ReadAll(Payload(original)).Where(r => r.Tag == 229).ToArray();
        var after = TslvReader.ReadAll(Payload(edited)).Where(r => r.Tag == 229).ToArray();
        Assert.Equal(2, before.Length);
        Assert.Equal(before[0].Data, after[0].Data);
        Assert.Single(before[1].Data.Zip(after[1].Data), p => p.First != p.Second);
        Assert.Equal(group with { Interval = "Weekly" }, Assert.Single(ReportDocument.Open(edited).Layout.Groups));
        Assert.Equal(StreamBytes(original, name: "QESession"), StreamBytes(edited, name: "QESession"));
        var monthly = await PrintedReport.RenderAsync(original, default, useSavedRows: true);
        var weekly = await PrintedReport.RenderAsync(edited, default, useSavedRows: true);
        Assert.Equal(30, weekly.SavedRowCount);
        Assert.Equal(monthly.RefreshedData, weekly.RefreshedData);
    }

    [Fact]
    public async Task ChangingMonthlyToDailyPrintsEachDatesSubtotalAndPreservesTheOuterGroup()
    {
        var doc = ReportDocument.Open(ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly));
        var group = doc.Layout.Groups.Last();
        var edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = "Daily" } });
        string text = await PageText(edited, JsonSerializer.Deserialize<JsonElement>(Sample("DateScorecards.json")));
        Assert.Matches(@"(?s)Apex Freight.*?\s20\.00\s.*?\s19\.00\s.*?\s12\.00\s.*?Claims:\s*51\.00", text);
        Assert.Matches(@"(?s)Beacon Line.*?\s18\.00\s.*?Claims:\s*18\.00", text);
        Assert.DoesNotMatch(@"(?m)^\s*31\.00\s*$", text);
    }

    [Fact]
    public void IntervalEditsKeepTheirReportScopeAndCombineWithAnOrderEdit()
    {
        var source = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var parent = ReportDocument.Open(source);
        var insertion = new NewControl("", 0, "Subreport", "Scorecards", new(0, 0, 8000, 600)) { Report = source, ReportName = "Carrier periods.rpt" };
        var original = parent.InsertControl(insertion);
        var doc = ReportDocument.Open(original);
        var child = Assert.Single(doc.Layout.Subreports);
        var parentGroup = doc.Layout.Groups.Last();
        var group = child.Layout.Groups.Last();
        Assert.True(group.CanEditInterval);
        byte[] edited = doc.SaveDesign(new() { GroupIntervals = { [group.Id] = "Quarterly" }, GroupOrders = { [group.Id] = "Ascending" } });
        var reopened = ReportDocument.Open(edited);
        Assert.Equal(parentGroup, reopened.Layout.Groups.Last());
        Assert.Equal(group with { Interval = "Quarterly", Order = "Ascending" }, Assert.Single(reopened.Layout.Subreports).Layout.Groups.Last());
        Assert.Equal(StreamBytes(original), StreamBytes(edited));
    }

    [Fact]
    public void InvalidCalendarEditsCannotSaveAnyOtherPendingChanges()
    {
        var bytes = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var doc = ReportDocument.Open(bytes);
        var outer = doc.Layout.Groups.First();
        var dated = doc.Layout.Groups.Last();
        foreach (var (id, interval) in new[] { (outer.Id, "Weekly"), (dated.Id, "ByHour"), ("missing", "Daily") })
        {
            var changes = new DesignChanges { GroupIntervals = { [id] = interval }, GroupOrders = { [dated.Id] = "Ascending" } };
            Assert.Throws<ArgumentException>(() => new NativeEdit(doc.Layout.Revision!, changes).Apply(doc));
        }
        Assert.Equal(bytes, doc.SaveDesign(new()));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 128)]
    public void AnAmbiguousSourceOrUnknownStoredIntervalIsReadOnly(int handleOffset, int mask)
    {
        var original = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var changed = ReplaceContents(original, "", envelope =>
        {
            var data = ContentsCodec.Decode(envelope);
            var group = TslvReader.ReadAll(data).Last(r => r.Tag == 229);
            group.ReadMutf8String(0, out int n);
            data[group.StreamOffset + 8 + n + handleOffset] ^= (byte)mask;
            return ContentsCodec.Encode(data, envelope);
        });
        var doc = ReportDocument.Open(changed);
        var group = doc.Layout.Groups.Last();
        Assert.False(group.CanEditInterval);
        Assert.Throws<ArgumentException>(() => doc.SaveDesign(new() { GroupIntervals = { [group.Id] = "Weekly" } }));
        Assert.Equal(changed, doc.SaveDesign(new()));
    }

    private static async Task<string> PageText(byte[] file, JsonElement data)
    {
        var result = await PrintedReport.RenderAsync(file, data);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        return string.Join("\n", new[] { first.Text }.Concat(Enumerable.Range(2, first.Count - 1)
            .Select(n => PrintedReport.ReadPage(result.Pdf, n).Text)));
    }
}
