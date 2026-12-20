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
        double populationExpected = (double)decimal.MaxValue;
        Assert.Equal(populationExpected, PrintGroupStatistics.CalculatePopulation(true, values));
        Assert.Equal(populationExpected, PrintGroupStatistics.CalculatePopulation(true, values.Reverse().ToArray()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100_000_000)]
    [InlineData(1_000_000_000)]
    [InlineData(100_000_000_000_000_000L)]
    public async Task PopulationDeviationAndVarianceRetainSmallDifferencesWithinEachGroup(long offset)
    {
        var doc = ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "GroupDrawings.rpt")));
        string group = Assert.Single(doc.Layout.Groups).Id;
        byte[] saved = doc.InsertGroupSummary(new(group, "customer.credit_limit", "PopulationStandardDeviation"));
        saved = ReportDocument.Open(saved).InsertGroupSummary(new(group, "customer.credit_limit", "PopulationVariance"));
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
        Assert.Matches(@"(?s)North.*?\s+2\.45\s+6\.00\s+South.*?\s+3\.00\s+9\.00\s*$", page.Text);
    }

    [Fact]
    public void PopulationStatisticsReturnNullWhenEmptyAndZeroForOneObservation()
    {
        object?[] empty = [null, DBNull.Value, double.NaN];
        Assert.Null(PrintGroupStatistics.CalculatePopulation(true, empty));
        Assert.Null(PrintGroupStatistics.CalculatePopulation(false, empty));
        object?[] single = [null, DBNull.Value, double.NaN, 4m];
        Assert.Equal(0d, PrintGroupStatistics.CalculatePopulation(true, single));
        Assert.Equal(0d, PrintGroupStatistics.CalculatePopulation(false, single));
        object?[] pair = [..single, 8m];
        Assert.Equal(2d, PrintGroupStatistics.CalculatePopulation(true, pair));
        Assert.Equal(4d, PrintGroupStatistics.CalculatePopulation(false, pair));
    }

    [Fact]
    public void StyleHighlightingAndBorderExpressionsFollowRewrittenGroupStatistics()
    {
        var field = new Majorsilence.Crystal.Model.Objects.FieldObject { Name = "GroupSummary1", FieldName = "credit_limit" };
        var plan = new PrintConditionalFormats.Plan();
        plan.Target(field).PopulationStatistic = true;
        string token = field.Format.ForeColor!;

        string rdl = $"""
            <Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2005/01/reportdefinition">
              <Body><ReportItems>
                <Textbox Name="PopVarBox">
                  <Value>=Var(Fields!credit_limit.Value)</Value>
                  <Style>
                    <Color>=IIf(Var(Fields!credit_limit.Value) &gt; 6, "#FF0000", "{token}")</Color>
                    <BackgroundColor>=IIf(Var(Fields!credit_limit.Value) &gt; 6, "#FFFF00", "Transparent")</BackgroundColor>
                    <BorderStyle><Default>=IIf(IsNothing(Var(Fields!credit_limit.Value)), "None", "Solid")</Default></BorderStyle>
                  </Style>
                </Textbox>
                <Textbox Name="SampleBox">
                  <Value>=StDev(Fields!credit_limit.Value)</Value>
                  <Style>
                    <Color>=IIf(StDev(Fields!credit_limit.Value) &gt; 6, "#FF0000", "#000000")</Color>
                  </Style>
                </Textbox>
              </ReportItems></Body>
            </Report>
            """;

        string rewritten = PrintGroupStatistics.Rewrite(rdl, plan);
        const string popExpr = "RptStudio.Printing.PrintGroupStatistics.CalculatePopulation(False, Aggregate(Fields!credit_limit.Value))";
        const string sampleExpr = "RptStudio.Printing.PrintGroupStatistics.Calculate(True, Aggregate(Fields!credit_limit.Value))";
        Assert.DoesNotContain("Var(Fields!credit_limit.Value)", rewritten);
        Assert.DoesNotContain("StDev(Fields!credit_limit.Value)", rewritten);
        Assert.Contains($"<Value>={popExpr}</Value>", rewritten);
        Assert.Contains($"<Color>=IIf({popExpr} &gt; 6, \"#FF0000\", \"{token}\")</Color>", rewritten);
        Assert.Contains($"<BackgroundColor>=IIf({popExpr} &gt; 6, \"#FFFF00\", \"Transparent\")</BackgroundColor>", rewritten);
        Assert.Contains($"<Default>=IIf(IsNothing({popExpr}), \"None\", \"Solid\")</Default>", rewritten);
        Assert.Contains($"<Value>={sampleExpr}</Value>", rewritten);
        Assert.Contains($"<Color>=IIf({sampleExpr} &gt; 6, \"#FF0000\", \"#000000\")</Color>", rewritten);
    }
}
