using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;
using Xunit;

namespace RptStudio.Tests;

public sealed class RunningTotalDescriptionTests
{
    private static ReportLayout Load(string name) =>
        ReportDocument.Open(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name + ".rpt"))).Layout;

    private static string Detail(ReportLayout layout, string name) =>
        layout.Sections.SelectMany(s => s.Objects).First(o => o.Binding == "#" + name).Detail!;

    [Fact]
    public void AllNineteenNumberOperationsKeepTheirOwnNamesAndSource()
    {
        var report = Load("runningtotals/E1C-Number");
        string[] functions = ["Sum", "Average", "Variance", "StandardDeviation", "Maximum", "Minimum", "Count",
            "PopulationVariance", "PopulationStandardDeviation", "DistinctCount", "Correlation", "Covariance",
            "WeightedAverage", "Median", "Percentile", "NthLargest", "NthSmallest", "Mode", "NthMostFrequent"];
        Assert.Equal(functions, report.RunningTotals.Select(t => t.Function));
        Assert.All(report.RunningTotals, t => Assert.Equal("customer.credit_limit", t.Field));
        string[] labels = ["sum", "average", "sample variance", "sample standard deviation", "maximum", "minimum",
            "count", "population variance", "population standard deviation", "distinct count", "correlation",
            "covariance", "weighted average", "median", "25th percentile", "2nd largest", "3rd smallest",
            "mode", "2nd most frequent"];
        for (int i = 0; i < labels.Length; i++)
        {
            string detail = Detail(report, report.RunningTotals[i].Name);
            Assert.StartsWith("Running " + labels[i] + " ", detail);
            Assert.Contains("{customer.credit_limit}", detail);
            Assert.EndsWith(" · Evaluate every record · Reset never", detail);
        }
    }

    [Theory]
    [InlineData("NumberCorr", "correlation between {customer.credit_limit} and {customer.customer_id}")]
    [InlineData("NumberCov", "covariance between {customer.credit_limit} and {customer.customer_id}")]
    [InlineData("NumberWAvg", "weighted average of {customer.credit_limit} with weights from {customer.customer_id}")]
    public void TwoFieldOperationsShowBothInputs(string name, string description)
    {
        var report = Load("runningtotals/E2-Number");
        Assert.StartsWith("Running " + description + " · ", Detail(report, name));
        var total = report.RunningTotals.Single(t => t.Name == name);
        Assert.Equal("customer.customer_id", total.SecondaryField);
        Assert.Null(total.Parameter);
    }

    [Fact]
    public void LedgerReportsPercentileAndRankInsteadOfSum()
    {
        var ledger = Load("ledger/Ledger");
        Assert.StartsWith("Running 40th percentile of {Entry.Units}", Detail(ledger, "UnitsPct40"));
        Assert.StartsWith("Running 90th percentile of {Entry.Amount}", Detail(ledger, "AmountPct90"));
        Assert.StartsWith("Running 3rd smallest value of {Entry.Item}", Detail(ledger, "ItemSm3"));
        Assert.StartsWith("Running mode of {Entry.Item}", Detail(ledger, "ItemMode"));
        Assert.Equal("Running sum of {Entry.Amount} · Evaluate every record · Reset on change of group 1",
            Detail(ledger, "BranchSum"));
    }

    [Fact]
    public void UseTheStoredRankEvenWhenTheNameSuggestsAnotherValue()
    {
        var report = Load("runningtotals/RtOpsNumber-placed");
        var sum = report.RunningTotals.Single(t => t.Name == "NumberSum");
        Assert.Null(sum.Parameter);
        Assert.Null(sum.SecondaryField);
        Assert.Equal(0, report.RunningTotals.Single(t => t.Name == "NumberLg2").Parameter);
        Assert.StartsWith("Running Nth largest value of {customer.credit_limit} (stored N = 0)", Detail(report, "NumberLg2"));
        Assert.StartsWith("Running 0th percentile of {customer.credit_limit}", Detail(report, "NumberPct25"));
    }

    [Theory]
    [InlineData(1, "1st")]
    [InlineData(11, "11th")]
    [InlineData(12, "12th")]
    [InlineData(13, "13th")]
    [InlineData(21, "21st")]
    [InlineData(22, "22nd")]
    [InlineData(23, "23rd")]
    [InlineData(113, "113th")]
    public void RankUsesTheStoredNumber(int rank, string ordinal)
    {
        var field = new RunningTotalField { Name = "Rank", SummarizedFieldName = "Amount" };
        var native = new NativeRunningTotal("Rank", 18, rank, "Entry.Amount", "Entry.Amount", new(0), new(0));
        var total = LayoutRunningTotal.From(field, native);
        Assert.Equal(rank, total.Parameter);
        Assert.Null(total.SecondaryField);
        Assert.StartsWith($"Running {ordinal} most frequent value of {{Entry.Amount}}", total.Detail);
    }

    [Fact]
    public void AnUnavailableOperationDoesNotClaimToBeSum()
    {
        var field = new RunningTotalField { Name = "Unknown", SummarizedFieldName = "Amount" };
        var total = LayoutRunningTotal.From(field, null);
        Assert.Equal("Unknown", total.Function);
        Assert.Contains("operation unavailable", total.Detail);
    }

    [Fact]
    public void AFormulaSourceKeepsItsConditionAndReset()
    {
        var report = Load("ScriptRunningTotal");
        Assert.Equal("Running sum of {@Balance} · Evaluate when {invoice.invoice_id} = 12 · Reset on change of group 1",
            Detail(report, "RTBalance"));
    }
}
