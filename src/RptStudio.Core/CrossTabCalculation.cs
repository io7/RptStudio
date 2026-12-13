namespace RptStudio.Core;

// Operation codes and captions used by the grid's field manager. The caption
// is repeated on the detail, the two totals and the grand total.
internal sealed record CrossTabCalculation(byte Code, string Function, string Label, string Prefix)
{
    private static readonly CrossTabCalculation[] All =
    [
        new(0, "Sum", "Sum", "Sum"),
        new(1, "Average", "Average", "Avg"),
        new(2, "Variance", "Variance", "Var"),
        new(3, "StandardDeviation", "Standard deviation", "StdDev"),
        new(4, "Maximum", "Maximum", "Max"),
        new(5, "Minimum", "Minimum", "Min"),
        new(6, "Count", "Count", "Count"),
        new(7, "PopulationVariance", "Population variance", "PopVar"),
        new(8, "PopulationStandardDeviation", "Population standard deviation", "PopStdDev"),
        new(9, "DistinctCount", "Distinct count", "DistinctCount"),
        new(13, "Median", "Median", "Median"),
        new(14, "Percentile", "Percentile", "Pth percentile"),
        new(15, "NthLargest", "Nth largest", "Nth largest"),
        new(16, "NthSmallest", "Nth smallest", "Nth smallest"),
        new(17, "Mode", "Mode", "Mode"),
        new(18, "NthMostFrequent", "Nth most frequent", "Nth most freq")
    ];

    internal static CrossTabCalculation? Find(byte code) => All.FirstOrDefault(c => c.Code == code);
    internal static CrossTabCalculation? Find(string function) => All.FirstOrDefault(c => c.Function == function);
    internal static readonly IReadOnlyList<FormatChoice> Choices = Array.AsReadOnly(
        All.Select(c => new FormatChoice(c.Function, c.Label)).ToArray());

    internal bool UsesRank => Code is 15 or 16 or 18;
    internal bool UsesPercentile => Code == 14;
    internal bool Counts => Code is 6 or 9;

    internal string Caption(string field, int n)
    {
        string suffix = UsesRank ? FormattableString.Invariant($" (N = {n})") :
            UsesPercentile ? FormattableString.Invariant($" (P = {n})") : "";
        // The native Nth largest caption ends with a space.
        return Prefix + suffix + " of " + field + (Code == 15 ? " " : "");
    }
}
