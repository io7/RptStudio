using System.Text.Json;
using RptStudio.Core;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class GroupStatisticsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(100_000_000)]
    [InlineData(1_000_000_000)]
    [InlineData(100_000_000_000_000_000L)]
    public async Task SampleDeviationRetainsSmallDifferencesWithinEachGroup(long offset)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        string group = Assert.Single(doc.Layout.Groups).Id;
        byte[] saved = doc.InsertGroupSummary(new(group, "customer.credit_limit", "StandardDeviation"));
        var input = JsonSerializer.SerializeToElement(new[] { 4, 2, 7, 10, 8 }.Select((value, i) =>
            new Dictionary<string, object>
            {
                ["customer.name"] = $"Row{i}",
                ["customer.account_code"] = $"A{i}",
                ["customer.tier"] = i is 1 or 4 ? "South" : "North",
                ["customer.credit_limit"] = i is 1 or 4 ? value : (decimal)value + offset
            }));

        var result = await PrintedReport.RenderAsync(saved, input);
        Assert.Empty(result.Warnings);
        var page = PrintedReport.ReadPage(result.Pdf, 1);
        Assert.Equal(1, page.Count);
        Assert.Matches(@"(?s)North.*?\s+3\.00\s+South.*?\s+4\.24\s*$", page.Text);
    }

    [Fact]
    public void MissingObservationsDoNotCountTowardsTheSampleSize()
    {
        object?[] values = [null, DBNull.Value, double.NaN, 4m];
        Assert.Null(PrintGroupStatistics.Calculate(true, values));
        Assert.Equal(8d, PrintGroupStatistics.Calculate(false, values.Append(8m).ToArray()));
    }

    [Fact]
    public void TheRangeCanBeWiderThanADecimal()
    {
        decimal[] values = [decimal.MinValue, decimal.MaxValue];
        double expected = (double)decimal.MaxValue * Math.Sqrt(2);
        Assert.Equal(expected, PrintGroupStatistics.Calculate(true, values));
        Assert.Equal(expected, PrintGroupStatistics.Calculate(true, values.Reverse().ToArray()));
    }
}
