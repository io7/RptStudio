using System.Globalization;
using System.Numerics;

namespace RptStudio.Core;

/// <summary>
/// A sum of doubles. Amounts add up exactly, so 0.1 + 0.2 is 0.3, and a debit is equal to its credits. An amount has at most 15 digits,
/// and a double keeps those. Another number, such as a third, already has an error in its last digit. Those add up as doubles do.
/// </summary>
internal sealed class ExactSum
{
    private decimal amounts;
    private double others;

    internal void Add(double value)
    {
        // The conversion keeps 15 digits. Closer to zero than this, a decimal has no room for them, and the sum of many larger ones has none.
        if (value == 0) return;
        if (Math.Abs(value) is < 1e-13 or >= 1e22) others += value;
        else if ((double)(decimal)value == value) amounts += (decimal)value;
        else if (Math.Truncate(value) == value) amounts += Exact(value);
        else others += value;
    }

    internal double Total
    {
        get
        {
            double nearest = Nearest(amounts);
            // Another number can cancel the amounts. Then the digits that their double has no room for count.
            return others == 0 ? nearest : nearest + others + (double)(amounts - Exact(nearest));
        }
    }

    /// <summary>A quotient below this has too few digits left in a decimal.</summary>
    internal double Average(int count) => others == 0 && amounts / count is var average && Math.Abs(average) >= 1e-10m ? Nearest(average) : Total / count;

    private static decimal Exact(double value) => (decimal)new BigInteger(value) + (decimal)(value - Math.Truncate(value));

    // The conversion of a long decimal can miss the nearest double, which is the one that a formula reads from the same digits.
    private static double Nearest(decimal number) => double.Parse(number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
