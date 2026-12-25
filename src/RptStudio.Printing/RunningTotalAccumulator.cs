using System.Globalization;
using RptStudio.Core;

namespace RptStudio.Printing;

/// <summary>
/// Accumulates one running total between resets. The print pass decides which records to add.
/// Operation uses the stored running-total code. Parameter supplies the rank or percentile.
/// A repeated read returns the cached result until the next addition or reset.
/// </summary>
internal sealed class RunningTotalAccumulator
{
    /// <summary>Conversion to apply when returning a numeric result.</summary>
    internal enum Output { Value, Whole, Decimal }

    private readonly int operation;
    private readonly int parameter;
    private readonly Output output;
    private readonly ValueComparer comparer;
    private readonly List<object> sorted = [];
    private readonly Dictionary<object, int> frequency;
    private int count;
    private ExactSum sum = new(), sumY = new();
    private double mean, m2, meanY, comoment, m2Y, weighted;
    private object? extreme;
    private bool changed = true;
    private object? last;

    internal RunningTotalAccumulator(int operation, int parameter, Output output, ValueComparer comparer)
    {
        (this.operation, this.parameter, this.output, this.comparer) = (operation, parameter, output, comparer);
        frequency = new(comparer);
    }

    /// <summary>Starts the total over, as a reset does.</summary>
    internal void Clear()
    {
        sorted.Clear();
        frequency.Clear();
        count = 0;
        (sum, sumY) = (new(), new());
        mean = m2 = meanY = comoment = m2Y = weighted = 0;
        extreme = null;
        changed = true;
    }

    /// <summary>Adds a record's value: a double for the operations that need numbers, or the
    /// field's own value (double, bool, DateTime or string). A correlation, covariance or
    /// weighted average also takes the second field's value as a double.</summary>
    internal void Add(object? x, object? y)
    {
        if (x == null || operation is 10 or 11 or 12 && y == null) return;
        changed = true;
        count++;
        switch (operation)
        {
            // Of equal values the first printed one shows.
            case 4: if (extreme == null || comparer.Compare(x, extreme) > 0) extreme = x; return;
            case 5: if (extreme == null || comparer.Compare(x, extreme) < 0) extreme = x; return;
            case 6: return;
            case 9 or 17 or 18: frequency[x] = frequency.GetValueOrDefault(x) + 1; return;
            case 13 or 14 or 15 or 16:
                // After the equal values already added, as the first of them: an Nth value
                // among equal strings shows the first printed spelling, as SP40 prints it.
                int at = sorted.BinarySearch(x, comparer);
                if (at < 0) at = ~at;
                else
                {
                    x = sorted[at];
                    while (at < sorted.Count && comparer.Compare(sorted[at], x) == 0) at++;
                }
                sorted.Insert(at, x);
                return;
        }
        double value = (double)x;
        sum.Add(value);
        // Welford's update keeps the variances exact enough for two printed decimals.
        double delta = value - mean;
        mean += delta / count;
        m2 += delta * (value - mean);
        if (y is double second)
        {
            double deltaY = second - meanY;
            meanY += deltaY / count;
            comoment += delta * (second - meanY);
            m2Y += deltaY * (second - meanY);
            sumY.Add(second);
            weighted += value * second;
        }
    }

    /// <summary>The value the total prints now, in its output type, or null.</summary>
    internal object? Result()
    {
        if (!changed) return last;
        changed = false;
        return last = Convert(Compute());
    }

    private object? Compute()
    {
        if (operation == 6) return count;
        if (operation == 9) return frequency.Count;
        if (count == 0) return null;
        int n = parameter;
        return operation switch
        {
            0 => sum.Total,
            1 => sum.Average(count),
            2 => count > 1 ? m2 / (count - 1) : 0d,
            3 => count > 1 ? Math.Sqrt(m2 / (count - 1)) : 0d,
            4 or 5 => extreme,
            7 => m2 / count,
            8 => Math.Sqrt(m2 / count),
            10 => m2 * m2Y is > 0 and var product ? comoment / Math.Sqrt(product) : 1d,
            11 => comoment / count,
            12 => sumY.Total == 0 ? null : weighted / sumY.Total,
            13 => Percentile(sorted, 50),
            14 => Percentile(sorted, n),
            // N 0 is the first.
            15 => Math.Max(n, 1) <= sorted.Count ? sorted[^Math.Max(n, 1)] : null,
            16 => Math.Max(n, 1) <= sorted.Count ? sorted[Math.Max(n, 1) - 1] : null,
            // The most frequent value; of equally frequent values, the smallest.
            17 => Frequent(1),
            18 => n == 0 ? null : Frequent(n),
            _ => null
        };
    }

    private object? Frequent(int n) => frequency.OrderByDescending(p => p.Value).ThenBy(p => p.Key, comparer)
        .Skip(n - 1).Select(p => p.Key).FirstOrDefault();

    private object? Convert(object? value) => value switch
    {
        null => null,
        int whole => whole,
        double number when output is Output.Whole => double.IsFinite(number) ? (object)(int)Math.Round(number) : null,
        double number when output is Output.Decimal =>
            double.IsFinite(number) && Math.Abs(number) < 7.9e27 ? (decimal)number : null,
        _ => value
    };

    /// <summary>SP40's Pth percentile of sorted numbers. The rank is r = (N + 1)·P/100: below
    /// rank 1 the smallest value, from rank N the largest, at a whole rank that value, and between
    /// two ranks the mean of their two values. The 50th percentile is the median.</summary>
    internal static double Percentile(IReadOnlyList<object> sorted, int p)
    {
        int n = sorted.Count, scaled = (n + 1) * Math.Clamp(p, 0, 100), rank = scaled / 100;
        if (rank < 1) return (double)sorted[0];
        if (rank >= n) return (double)sorted[n - 1];
        return scaled % 100 == 0 ? (double)sorted[rank - 1] : ((double)sorted[rank - 1] + (double)sorted[rank]) / 2;
    }

    private static readonly CompareInfo Collation = CultureInfo.GetCultureInfo("en-US").CompareInfo;

    /// <summary>Values as Crystal compares them: strings without case when the report compares
    /// strings without case (its default), as SP40 does.</summary>
    internal sealed class ValueComparer(bool ignoreCase) : IComparer<object>, IEqualityComparer<object>
    {
        private readonly CompareOptions options = ignoreCase ? CompareOptions.IgnoreCase : CompareOptions.None;

        public int Compare(object? a, object? b) => (a, b) switch
        {
            (double x, double y) => x.CompareTo(y),
            (bool x, bool y) => x.CompareTo(y),
            (DateTime x, DateTime y) => x.CompareTo(y),
            (string x, string y) => Collation.Compare(x, y, options),
            _ => string.CompareOrdinal(System.Convert.ToString(a, CultureInfo.InvariantCulture), System.Convert.ToString(b, CultureInfo.InvariantCulture))
        };

        public new bool Equals(object? x, object? y) => Compare(x, y) == 0;

        public int GetHashCode(object value) => value switch
        {
            string text => Collation.GetHashCode(text, options),
            double number => number.GetHashCode(),
            _ => value.GetHashCode()
        };

        internal bool Same(object? a, object? b) => a == null || b == null ? a == null && b == null : Compare(a, b) == 0;
    }
}
