using System.Text.Json;

namespace RptStudio.Core;

// Use the contributing records for every intersection, including both sets
// of totals. An average of averages need not be the average of the rows.
internal sealed class CrossTabStatistics(CrossTabMeasure measure)
{
    private decimal sum, min, max, origin;
    private double mean, m2;
    private int count;
    private List<decimal>? sorted;
    private HashSet<object>? distinct;
    private Dictionary<decimal, int>? frequencies;

    internal static bool Supports(CrossTabMeasure measure) => measure.Function switch
    {
        "Sum" or "Average" or "Count" or "DistinctCount" or "Minimum" or "Maximum" or
        "Variance" or "StandardDeviation" or "PopulationVariance" or "PopulationStandardDeviation" or
        "Median" or "Mode" => true,
        "Percentile" => measure.Parameter is >= 0 and <= 100,
        "NthSmallest" or "NthLargest" or "NthMostFrequent" => measure.Parameter > 0,
        _ => false
    };

    internal void Add(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return;
        if (measure.Function == "Count") { count++; return; }
        if (measure.Function == "DistinctCount")
        {
            object key = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number when value.TryGetDecimal(out var number) => number,
                JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
                _ => throw new ArgumentException("Distinct count requires text, numbers, booleans or null.")
            };
            (distinct ??= []).Add(key);
            return;
        }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out decimal n))
            throw new ArgumentException("The summary field must contain JSON numbers.");
        Add(n);
    }

    internal void Add(decimal value)
    {
        count++;
        switch (measure.Function)
        {
            case "Sum" or "Average": sum += value; break;
            case "Minimum": min = count == 1 ? value : Math.Min(min, value); break;
            case "Maximum": max = count == 1 ? value : Math.Max(max, value); break;
            case "Variance" or "StandardDeviation" or "PopulationVariance" or "PopulationStandardDeviation":
                // Center before converting to double so a large common offset cannot
                // erase small differences between decimal amounts.
                if (count == 1) origin = value;
                double centered = (double)(value - origin);
                double delta = centered - mean;
                mean += delta / count;
                m2 += delta * (centered - mean);
                break;
            case "Median" or "Percentile" or "NthLargest" or "NthSmallest":
                (sorted ??= []).Add(value);
                break;
            case "Mode" or "NthMostFrequent":
                frequencies ??= [];
                frequencies[value] = frequencies.GetValueOrDefault(value) + 1;
                break;
            default: throw new ArgumentException("This summary function is unsupported.");
        }
    }

    internal decimal? Result()
    {
        if (measure.Function == "Count") return count;
        if (measure.Function == "DistinctCount") return distinct?.Count ?? 0;
        if (count == 0) return null;
        if (frequencies != null)
        {
            int rank = measure.Parameter ?? 1;
            return rank > frequencies.Count ? null :
                frequencies.OrderByDescending(p => p.Value).ThenBy(p => p.Key).ElementAt(rank - 1).Key;
        }
        if (sorted != null)
        {
            sorted.Sort();
            int n = measure.Parameter ?? 50;
            return measure.Function switch
            {
                "NthLargest" => n > count ? null : sorted[^n],
                "NthSmallest" => n > count ? null : sorted[n - 1],
                _ => Percentile(sorted, n)
            };
        }
        return measure.Function switch
        {
            "Sum" => sum,
            "Average" => sum / count,
            "Minimum" => min,
            "Maximum" => max,
            "Variance" => count == 1 ? 0 : (decimal)(m2 / (count - 1)),
            "StandardDeviation" => count == 1 ? 0 : (decimal)Math.Sqrt(m2 / (count - 1)),
            "PopulationVariance" => (decimal)(m2 / count),
            "PopulationStandardDeviation" => (decimal)Math.Sqrt(m2 / count),
            _ => throw new ArgumentException("This summary function is unsupported.")
        };
    }

    // Crystal uses the same ranks for a percentile as for a running total.
    private static decimal Percentile(List<decimal> values, int p)
    {
        long scaled = (values.Count + 1L) * p;
        int rank = (int)(scaled / 100);
        if (rank < 1) return values[0];
        if (rank >= values.Count) return values[^1];
        return scaled % 100 == 0 ? values[rank - 1] : values[rank - 1] / 2 + values[rank] / 2;
    }
}
