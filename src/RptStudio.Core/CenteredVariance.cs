namespace RptStudio.Core;

// Shift the data before converting to double so the size of a common base amount
// does not erase the differences between neighboring decimal values.
internal struct CenteredVariance
{
    private decimal origin;
    private double mean, m2;

    internal int Count { get; private set; }
    internal readonly double Sample => Count < 2 ? 0 : m2 / (Count - 1);
    internal readonly double Population => Count == 0 ? 0 : m2 / Count;

    internal void Add(decimal value)
    {
        if (Count == 0) origin = value;
        Count++;
        // Opposite extremes can make the difference wider than a decimal.
        bool outside = origin < 0 && value > decimal.MaxValue + origin ||
            origin > 0 && value < decimal.MinValue + origin;
        double centered = outside ? (double)value - (double)origin : (double)(value - origin);
        double delta = centered - mean;
        mean += delta / Count;
        m2 += delta * (centered - mean);
    }
}
