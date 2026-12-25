using RptStudio.Printing;
using Xunit;
using Output = RptStudio.Printing.RunningTotalAccumulator.Output;

namespace RptStudio.Tests;

public sealed class RunningTotalAccumulatorTests
{
    private static RunningTotalAccumulator Make(int operation, Output output, int parameter = 0, bool ignoreCase = true) =>
        new(operation, parameter, output, new RunningTotalAccumulator.ValueComparer(ignoreCase));

    private static RunningTotalAccumulator With(RunningTotalAccumulator accumulator, params object?[] values)
    {
        foreach (var value in values) accumulator.Add(value, null);
        return accumulator;
    }

    [Fact]
    public void EmptyTotalsPrintNullOrZeroCounts()
    {
        foreach (int operation in new[] { 0, 1, 2, 3, 4, 5, 7, 8, 13, 14, 15, 16, 17, 18 })
            Assert.Null(Make(operation, Output.Decimal, 1).Result());
        Assert.Equal(0, Assert.IsType<int>(Make(6, Output.Whole).Result()));
        Assert.Equal(0, Assert.IsType<int>(Make(9, Output.Whole).Result()));
        foreach (int operation in new[] { 10, 11, 12 })
            Assert.Null(Make(operation, Output.Decimal).Result());
    }

    [Fact]
    public void NullValuesAreSkipped()
    {
        var count = With(Make(6, Output.Whole), 1d, null, 2d);
        Assert.Equal(2, Assert.IsType<int>(count.Result()));
        var sum = With(Make(0, Output.Decimal), null, 1.5d, null);
        Assert.Equal(1.5m, Assert.IsType<decimal>(sum.Result()));
        // A weighted average skips a record without its weight.
        var weighted = Make(12, Output.Decimal);
        weighted.Add(10d, 1d);
        weighted.Add(99d, null);
        Assert.Equal(10m, Assert.IsType<decimal>(weighted.Result()));
    }

    [Fact]
    public void ResultChangesAfterEachAddedValue()
    {
        var sum = Make(0, Output.Decimal);
        sum.Add(1.5d, null);
        Assert.Equal(1.5m, Assert.IsType<decimal>(sum.Result()));
        sum.Add(2.25d, null);
        Assert.Equal(3.75m, Assert.IsType<decimal>(sum.Result()));
        sum.Add(-0.75d, null);
        Assert.Equal(3m, Assert.IsType<decimal>(sum.Result()));
    }

    [Fact]
    public void RepeatedReadsReturnTheCachedResult()
    {
        var sum = With(Make(0, Output.Decimal), 1d, 2d);
        var first = sum.Result();
        Assert.Same(first, sum.Result());
        // A skipped null leaves the result as it was.
        sum.Add(null, null);
        Assert.Same(first, sum.Result());
        sum.Add(3d, null);
        var second = sum.Result();
        Assert.NotSame(first, second);
        Assert.Equal(6m, Assert.IsType<decimal>(second));
        Assert.Same(second, sum.Result());

        var largest = With(Make(4, Output.Value), "b", "a");
        Assert.Same(largest.Result(), largest.Result());
    }

    [Fact]
    public void ClearStartsTheTotalOver()
    {
        var sum = With(Make(0, Output.Decimal), 1d, 2d);
        Assert.Equal(3m, Assert.IsType<decimal>(sum.Result()));
        sum.Clear();
        Assert.Null(sum.Result());
        sum.Add(5d, null);
        Assert.Equal(5m, Assert.IsType<decimal>(sum.Result()));

        var count = With(Make(6, Output.Whole), "x", "y");
        count.Clear();
        Assert.Equal(0, Assert.IsType<int>(count.Result()));

        var largest = With(Make(4, Output.Value), 9d);
        largest.Clear();
        Assert.Null(largest.Result());
        largest.Add(2d, null);
        Assert.Equal(2d, Assert.IsType<double>(largest.Result()));

        var distinct = With(Make(9, Output.Whole), "a", "b");
        distinct.Clear();
        distinct.Add("a", null);
        Assert.Equal(1, Assert.IsType<int>(distinct.Result()));

        var median = With(Make(13, Output.Decimal), 1d, 100d);
        median.Clear();
        median.Add(4d, null);
        Assert.Equal(4m, Assert.IsType<decimal>(median.Result()));
    }

    [Fact]
    public void ClearBeforeAnyReadStillComputes()
    {
        var count = Make(6, Output.Whole);
        count.Clear();
        Assert.Equal(0, Assert.IsType<int>(count.Result()));
        count.Add(1d, null);
        Assert.Equal(1, Assert.IsType<int>(count.Result()));
    }

    [Fact]
    public void StatisticsFollowWelfordsUpdate()
    {
        double[] values = [1, 2, 3, 4];
        Assert.Equal(2.5m, Assert.IsType<decimal>(With(Make(1, Output.Decimal), values.Cast<object?>().ToArray()).Result()));
        // Some compilers fold a constant double-to-decimal cast at higher precision than the runtime conversion.
        Assert.Equal(1.66666666666667m, Assert.IsType<decimal>(With(Make(2, Output.Decimal), values.Cast<object?>().ToArray()).Result()));
        Assert.Equal((decimal)Math.Sqrt(5d / 3), Assert.IsType<decimal>(With(Make(3, Output.Decimal), values.Cast<object?>().ToArray()).Result()));
        Assert.Equal(1.25m, Assert.IsType<decimal>(With(Make(7, Output.Decimal), values.Cast<object?>().ToArray()).Result()));
        Assert.Equal((decimal)Math.Sqrt(1.25), Assert.IsType<decimal>(With(Make(8, Output.Decimal), values.Cast<object?>().ToArray()).Result()));
        // A sample variance of one value is 0.
        Assert.Equal(0m, Assert.IsType<decimal>(With(Make(2, Output.Decimal), 7d).Result()));
        Assert.Equal(0m, Assert.IsType<decimal>(With(Make(3, Output.Decimal), 7d).Result()));
    }

    [Fact]
    public void MedianAndPercentileSortTheValues()
    {
        Assert.Equal(2m, Assert.IsType<decimal>(With(Make(13, Output.Decimal), 3d, 1d, 2d).Result()));
        Assert.Equal(2.5m, Assert.IsType<decimal>(With(Make(13, Output.Decimal), 4d, 1d, 3d, 2d).Result()));
        Assert.Equal(1.5m, Assert.IsType<decimal>(With(Make(14, Output.Decimal, 25), 4d, 1d, 3d, 2d).Result()));
        Assert.Equal(4m, Assert.IsType<decimal>(With(Make(14, Output.Decimal, 100), 4d, 1d, 3d, 2d).Result()));
        Assert.Equal(1m, Assert.IsType<decimal>(With(Make(14, Output.Decimal, 0), 4d, 1d, 3d, 2d).Result()));
    }

    [Fact]
    public void WeightedOperationsReadTheSecondField()
    {
        var weighted = Make(12, Output.Decimal);
        weighted.Add(10d, 1d);
        weighted.Add(20d, 3d);
        Assert.Equal(17.5m, Assert.IsType<decimal>(weighted.Result()));

        // Weights that sum to 0 print nothing.
        var zero = Make(12, Output.Decimal);
        zero.Add(10d, 0d);
        Assert.Null(zero.Result());

        var correlation = Make(10, Output.Decimal);
        correlation.Add(1d, 2d);
        // One pair has no spread: the correlation prints 1.
        Assert.Equal(1m, Assert.IsType<decimal>(correlation.Result()));
        correlation.Add(2d, 4d);
        correlation.Add(3d, 6d);
        Assert.Equal(1m, Assert.IsType<decimal>(correlation.Result()));

        var covariance = Make(11, Output.Decimal);
        covariance.Add(1d, 2d);
        covariance.Add(2d, 4d);
        covariance.Add(3d, 6d);
        Assert.Equal(1.33333333333333m, Assert.IsType<decimal>(covariance.Result()));
    }

    [Fact]
    public void TiesKeepTheFirstPrintedValue()
    {
        Assert.Equal("b", Assert.IsType<string>(With(Make(4, Output.Value), "b", "B", "a").Result()));
        Assert.Equal("a", Assert.IsType<string>(With(Make(5, Output.Value), "b", "a", "A").Result()));
        // An Nth value among equal strings shows the first printed spelling.
        Assert.Equal("apple", Assert.IsType<string>(With(Make(16, Output.Value, 2), "apple", "APPLE").Result()));
        Assert.Equal("apple", Assert.IsType<string>(With(Make(15, Output.Value, 1), "apple", "Apple").Result()));
        // Of equally frequent values the smallest is the mode; each shows its first spelling.
        Assert.Equal("a", Assert.IsType<string>(With(Make(17, Output.Value), "b", "B", "a", "A").Result()));
        Assert.Equal("b", Assert.IsType<string>(With(Make(18, Output.Value, 2), "b", "B", "a", "A").Result()));
        Assert.Null(With(Make(18, Output.Value, 0), "b").Result());
        Assert.Null(With(Make(18, Output.Value, 3), "b", "a").Result());
    }

    [Fact]
    public void CaseSensitiveComparerKeepsSpellingsApart()
    {
        Assert.Equal(1, Assert.IsType<int>(With(Make(9, Output.Whole), "a", "A", "a").Result()));
        Assert.Equal(3, Assert.IsType<int>(With(Make(9, Output.Whole, ignoreCase: false), "a", "A", "b").Result()));
    }

    [Fact]
    public void NthValuesCountFromOne()
    {
        var values = new object?[] { 5d, 1d, 3d };
        Assert.Equal(5m, Assert.IsType<decimal>(With(Make(15, Output.Decimal, 0), values).Result()));
        Assert.Equal(3m, Assert.IsType<decimal>(With(Make(15, Output.Decimal, 2), values).Result()));
        Assert.Equal(1m, Assert.IsType<decimal>(With(Make(16, Output.Decimal, 1), values).Result()));
        Assert.Null(With(Make(16, Output.Decimal, 4), values).Result());
    }

    [Fact]
    public void DatesKeepTheirType()
    {
        DateTime early = new(2026, 1, 15), late = new(2026, 3, 1);
        Assert.Equal(late, Assert.IsType<DateTime>(With(Make(4, Output.Value), early, late).Result()));
        Assert.Equal(early, Assert.IsType<DateTime>(With(Make(5, Output.Value), late, early).Result()));
        Assert.Equal(late, Assert.IsType<DateTime>(With(Make(15, Output.Value, 1), late, early).Result()));
        Assert.Equal(2, Assert.IsType<int>(With(Make(9, Output.Whole), early, late, early).Result()));
    }

    // A thousand times 0.1 is 100, and weights of 0.1, 0.2 and -0.3 are none.
    [Fact]
    public void AmountsAddUpExactly()
    {
        var tenths = Enumerable.Repeat((object)0.1, 1000).ToArray();
        Assert.Equal(100m, With(Make(0, Output.Decimal), tenths).Result());
        Assert.Equal(0.1m, With(Make(1, Output.Decimal), tenths).Result());
        var weighted = Make(12, Output.Decimal);
        foreach (var (value, weight) in new[] { (3d, 0.1), (2d, 0.2), (1d, -0.3) }) weighted.Add(value, weight);
        Assert.Null(weighted.Result());
    }

    [Fact]
    public void ResultsConvertToTheOutputType()
    {
        // A whole result rounds half to even.
        Assert.Equal(2, Assert.IsType<int>(With(Make(4, Output.Whole), 2.5d).Result()));
        Assert.Equal(2.5d, Assert.IsType<double>(With(Make(4, Output.Value), 2.5d).Result()));
        // A decimal result past decimal's range or not finite prints nothing.
        Assert.Null(With(Make(0, Output.Decimal), 8e27).Result());
        Assert.Null(With(Make(0, Output.Decimal), double.PositiveInfinity).Result());
        Assert.Null(With(Make(4, Output.Whole), double.NaN).Result());
        Assert.True(Assert.IsType<bool>(With(Make(4, Output.Value), false, true).Result()));
    }

    [Fact]
    public void ComparerTellsNullsApart()
    {
        var comparer = new RunningTotalAccumulator.ValueComparer(true);
        Assert.True(comparer.Same(null, null));
        Assert.False(comparer.Same(null, "a"));
        Assert.False(comparer.Same(1d, null));
        Assert.True(comparer.Same("A", "a"));
        Assert.False(new RunningTotalAccumulator.ValueComparer(false).Same("A", "a"));
    }
}
