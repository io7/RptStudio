using System.Globalization;
using System.Text.Json;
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

    [Fact]
    public async Task MonthlySubtotalsSeparateTheSameMonthInDifferentYearsAndApplyInsideEachCarrier()
    {
        var saved = ReportDocument.Open(Sample("CarrierScorecard.rpt")).InsertGroup(Monthly);
        var text = await PageText(saved, JsonSerializer.Deserialize<JsonElement>(Sample("DateScorecards.json")));
        Assert.Matches(@"(?s)Apex Freight.*?2026-01\s+.*?20\.00\s+2025-01\s+.*?31\.00\s+Avg.*?Claims:\s*51\.00", text);
        Assert.Matches(@"(?s)Beacon Line\s+2025-01\s+.*?18\.00\s+Avg.*?Claims:\s*18\.00", text);
    }

    [Fact]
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

    private static async Task<string> PageText(byte[] file, JsonElement data)
    {
        var result = await PrintedReport.RenderAsync(file, data);
        var first = PrintedReport.ReadPage(result.Pdf, 1);
        return string.Join("\n", new[] { first.Text }.Concat(Enumerable.Range(2, first.Count - 1)
            .Select(n => PrintedReport.ReadPage(result.Pdf, n).Text)));
    }
}
