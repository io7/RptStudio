using System.Globalization;
using RptStudio.Printing;
using Xunit;

namespace RptStudio.Tests;

public sealed class NestedChartLabelsTests
{
    [Fact]
    public void OuterCaptionUsesWholeWordsAndRequiresAllThreeLines()
    {
        const string caption = "North Coast Market Hall District";
        Assert.Equal(new[] { "North Coast", "Market Hall", "District" }, NestedChartLabels.Wrap(caption, 49, 7, 3));
        Assert.Null(NestedChartLabels.Wrap(caption, 49, 7, 2));
        Assert.Null(NestedChartLabels.Wrap("North WWWWWWWW", 49, 7, 3));
    }

    [Fact]
    public void ExactFitIncludesTheSpacesBetweenWords()
    {
        const string caption = "Hill  Mill";
        double width = PrintUserColumnChart.Width(caption, 7);
        Assert.Equal(new[] { caption }, NestedChartLabels.Wrap(caption, width, 7, 1));
        Assert.Equal(new[] { "Hill", "Mill" }, NestedChartLabels.Wrap(caption, width - 0.01, 7, 2));
    }

    [Fact]
    public void MonthlyLegendFitsTwoColumnsWithOneEntryInTheLastRow()
    {
        var labels = Enumerable.Range(0, 71).Select(i => new DateTime(2010, 1, 1).AddMonths(i)
            .ToString("M/yyyy", CultureInfo.InvariantCulture)).ToArray();
        var layout = NestedChartLabels.Legend(labels, 216, 59, 4);
        Assert.NotNull(layout);
        var (columns, rows, width, pitch) = layout.Value;
        Assert.Equal((2, 36), (columns, rows));
        Assert.Equal(6, pitch);
        Assert.InRange(width, 58, 59);
        Assert.Null(NestedChartLabels.Legend(labels, 216, width - 0.01, 4));
        Assert.Null(NestedChartLabels.Legend(labels, 215, 59, 4));
    }

    [Fact]
    public void RepeatedMonthsStillOccupySeparateCells()
    {
        string[] labels = ["1/2020", "1/2020", "1/2020"];
        var layout = NestedChartLabels.Legend(labels, 12, 60, 4);
        Assert.NotNull(layout);
        Assert.Equal((2, 2), (layout.Value.Columns, layout.Value.Rows));
        Assert.Null(NestedChartLabels.Legend(labels, 5, 100, 4));
    }

    [Fact]
    public void ExtremeLabelIsRejectedBeforeSummingItsAdvances()
    {
        string extreme = new('@', 3_000_000);
        Assert.Null(NestedChartLabels.Wrap(extreme, 49, 7, 3));
        Assert.Null(NestedChartLabels.Legend(["1/2020", extreme], 216, 59, 4));
    }
}
