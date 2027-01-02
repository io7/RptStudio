using System.Text.Json;
using Majorsilence.Crystal.Parser;
using Majorsilence.Crystal.Parser.Chunks;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class CrossTabDateTests
{
    private static readonly byte[] Invoice = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "InvoiceAging.rpt"));
    private static readonly string[] Dates = ["2026-03-17", "2026-01-02", "2025-12-29", "2026-03-03"];
    private static string Label(int month, int day, int year = 2026) => MachineFormats.Current.ShortDate(new DateTime(year, month, day));

    private static byte[] ByDueDate(byte option, int slot = 1)
    {
        var saved = ReportDocument.Open(Invoice).SetScript(new("", "AgingBucket", "Crystal", "Auto", "{invoice.due_date}") { Ordinal = 0 });
        return NativeReportFixture.ReplaceContents(saved, "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            foreach (var axis in TslvReader.ReadAll(payload).Where(r => r.Tag == 229).Reverse())
            {
                string? field = axis.ReadMutf8String(0, out int end);
                if (field is not ("region.name" or "@AgingBucket")) continue;
                var tail = axis.Data[end..];
                tail[3] = option;
                if (field == "region.name")
                {
                    field = "invoice.due_date";
                    tail[2] = (byte)slot;
                }
                byte[] replacement = NativeControlWriter.Frame(229, [..NativeControlWriter.String(field), ..tail]);
                payload = [..payload[..axis.StreamOffset], ..replacement, ..payload[(axis.StreamOffset + 8 + axis.Data.Length)..]];
            }
            return ContentsCodec.Encode(payload, envelope);
        });
    }

    private static JsonElement Data() => JsonSerializer.SerializeToElement(
        Dates.Select((date, index) => new { due_date = date, amount_gross = index + 1, invoice_id = index }));

    private static (CrossTabDefinition Grid, CrossTabPreview Preview) Preview(byte[] bytes, JsonElement data)
    {
        var doc = ReportDocument.Open(bytes);
        var obj = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.CrossTab != null);
        return (obj.CrossTab!, doc.PreviewCrossTab(obj.Id, data.GetRawText(), 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task GroupFormulaRowsAndDatabaseColumnsByDayInCalendarOrder(byte option)
    {
        byte[] bytes = ByDueDate(option);
        var data = Data();
        var (grid, table) = Preview(bytes, data);
        Assert.Null(Assert.Single(grid.Rows).Period);
        Assert.Null(Assert.Single(grid.Columns).Period);
        string[] expected = [Label(12, 29, 2025), Label(1, 2), Label(3, 3), Label(3, 17), "Total"];
        Assert.Equal(expected, table.Headers.Skip(1));
        Assert.Equal(expected, table.Rows.Select(row => row[0]));
        Assert.Equal(new[] { "3.00", "2.00", "4.00", "1.00", "10.00" }, table.Rows.Select(row => row[^1]));

        var printed = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(printed.Warnings);
        var lines = PrintedReport.ReadPage(printed.Pdf, 1).Text
            .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        Assert.Equal(string.Join(" ", expected), lines[0]);
        for (int i = 0; i < table.Rows.Count; i++)
            Assert.Equal(string.Join(" ", table.Rows[i]), lines[1 + i * 2]);
    }

    // CurrentFieldValue of a date heading is a date, for a date formula in the rows and a date field in the columns.
    [Theory]
    [InlineData("Row #1 Name")]
    [InlineData("Column #1 Name")]
    public async Task AFormulaAlignsDateHeadingsByTheirDate(string heading)
    {
        var doc = ReportDocument.Open(ByDueDate(0));
        int index = doc.Layout.Sections.SelectMany(s => s.Objects).Single(o => o.GridId != null && o.Text == heading).FormatIndex!.Value;
        async Task<UglyToad.PdfPig.Content.Word[]> Words(string condition)
        {
            var printed = await PrintedReport.RenderAsync(doc.SetObjectFormat(new(new("", index),
                [new("Alignment", "1", $"If {condition} Then crRightAligned Else DefaultAttribute", "Crystal")])), Data());
            Assert.Empty(printed.Warnings);
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(printed.Pdf);
            return pdf.GetPage(1).GetWords().OrderByDescending(w => Math.Round(w.Letters[0].StartBaseLine.Y)).ThenBy(w => w.BoundingBox.Left).ToArray();
        }
        var left = await Words("1 = 2");
        var words = await Words("CurrentFieldValue >= CDate(2026, 3, 1)");
        Assert.Equal(left.Select(w => w.Text), words.Select(w => w.Text));
        Assert.Equal([Label(3, 3), Label(3, 17)], words.Where((w, i) => w.BoundingBox.Left > left[i].BoundingBox.Left + 0.5).Select(w => w.Text));
    }

    [Fact]
    public void IgnoreANameThatDisagreesWithItsDatabaseSlot()
    {
        var (grid, _) = Preview(ByDueDate(0, 2), Data());
        Assert.False(Assert.Single(grid.Columns).IsDate);
        Assert.True(Assert.Single(grid.Rows).IsDate);
    }

    private static byte[] TimestampAxis(byte option, int slot = 1) =>
        NativeReportFixture.ReplaceContents(ByDueDate(option, slot), "", envelope =>
        {
            var payload = ContentsCodec.Decode(envelope);
            var declaration = Assert.Single(TslvReader.ReadAll(payload), r =>
                r.Tag == 115 && NativeDatabaseFields.StoredType(r.Data) == ("due_date", 9));
            // The type follows the three nested frame headers and the length-prefixed name.
            payload[declaration.StreamOffset + 3 * 8 + NativeControlWriter.String("due_date").Length] ^= 9 ^ 15;
            return ContentsCodec.Encode(payload, envelope);
        });

    [Theory]
    [InlineData(7, "Annually", "2025", "2026")]
    [InlineData(5, "Quarterly", "4/2025", "1/2026")]
    public async Task TimestampPeriodsGroupBeforeSummingAndSortByCalendar(byte option, string period, string first, string next)
    {
        var bytes = TimestampAxis(option);
        var (grid, table) = Preview(bytes, Data());
        Assert.Equal(period, Assert.Single(grid.Columns).Period);
        Assert.Equal(new[] { first, next, "Total" }, table.Headers.Skip(1));
        Assert.Equal(new[] { "Total", "3.00", "7.00", "10.00" }, table.Rows[^1]);
        var printed = await PrintedReport.RenderAsync(bytes, Data());
        Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains($"{first} {next} Total", page);
        Assert.Contains("Total 3.00 7.00 10.00", page);
    }

    [Fact]
    public async Task TimestampPeriodsIncludeTheLastEveningAndKeepMissingDatesSeparate()
    {
        var bytes = TimestampAxis(5);
        var data = JsonSerializer.SerializeToElement(new string?[]
        {
            "2026-10-01T00:00:00", "2026-06-30T23:59:59", "2026-04-01T09:15:00", null, "2026-09-30T23:59:59"
        }.Select((date, index) => new { due_date = date, amount_gross = index + 1, invoice_id = index }));
        var (_, table) = Preview(bytes, data);
        Assert.Equal(new[] { "", "2/2026", "3/2026", "4/2026", "Total" }, table.Headers.Skip(1));
        Assert.Equal(new[] { "Total", "4.00", "5.00", "5.00", "1.00", "15.00" }, table.Rows[^1]);
        var printed = await PrintedReport.RenderAsync(bytes, data);
        Assert.Empty(printed.Warnings);
        var page = PrintedReport.ReadPage(printed.Pdf, 1).Text;
        Assert.Contains("2/2026 3/2026 4/2026 Total", page);
        Assert.DoesNotContain("1/0001", page);
        Assert.Contains("Total 4.00 5.00 5.00 1.00 15.00", page);
    }

    [Fact]
    public void TimestampPeriodRequiresTheMatchingFieldSlot()
    {
        Assert.Null(Assert.Single(Preview(TimestampAxis(7, 2), Data()).Grid.Columns).Period);
    }

    [Fact]
    public void TreatDateLabelsAndMidnightAsOneDayForAStoredDate()
    {
        var data = JsonSerializer.SerializeToElement(new[] { "2026-03-03", "2026-03-03T00:00:00.000Z", "3/3/2026" }
            .Select((value, i) => new Dictionary<string, object>
            {
                ["@AgingBucket"] = value, ["due_date"] = value, ["amount_gross"] = 1, ["invoice_id"] = i + 1
            }));
        var (_, table) = Preview(ByDueDate(4), data);
        Assert.Equal(new[] { "@AgingBucket", Label(3, 3), "Total" }, table.Headers);
        Assert.Equal(new[] { Label(3, 3), "3.00", "3.00" }, table.Rows[0]);
    }

    [Fact]
    public void KeepDateLikeTextAsText()
    {
        string[] names = ["3/17/2026", "3/3/2026", "2026-03-03"];
        var data = JsonSerializer.SerializeToElement(names.Select((name, i) => new Dictionary<string, object>
        {
            ["@AgingBucket"] = name, ["name"] = name, ["amount_gross"] = 1, ["invoice_id"] = i
        }));
        var (_, table) = Preview(Invoice, data);
        string[] expected = ["2026-03-03", "3/17/2026", "3/3/2026", "Total"];
        Assert.Equal(expected, table.Headers.Skip(1));
        Assert.Equal(expected, table.Rows.Select(row => row[0]));
    }
}
