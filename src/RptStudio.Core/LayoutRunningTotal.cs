using System.Globalization;
using System.Text.Json.Serialization;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Core;

public sealed record LayoutRunningTotal(string Name, string Function, string Field, string EvaluateOn, string ResetOn)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Parameter { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SecondaryField { get; init; }
    internal string Detail { get; init; } = "";

    // The general parser maps unrecognized operations to Sum and drops the
    // table qualifier. The native definition retains all 19 operations, the
    // percentile or rank, and the second input of two-field statistics.
    internal static LayoutRunningTotal From(RunningTotalField field, NativeRunningTotal? native)
    {
        string source = native?.Summarized ?? field.SummarizedFieldName;
        string value = "{" + source + "}";
        string? second = native?.Operation is 10 or 11 or 12 ? native.Secondary : null;
        string other = string.IsNullOrEmpty(second) ? "(second field unavailable)" : "{" + second + "}";
        int? parameter = native?.Operation is 14 or 15 or 16 or 18 ? native.Parameter : null;
        // Some reports store N = 0 even when the name suggests a different rank.
        // Show the definition as saved. A zero percentile is valid.
        bool zeroRank = parameter == 0 && native?.Operation != 14;
        string rank = zeroRank ? "Nth" : parameter is int n ? Ordinal(n) : "";
        var (function, description) = native?.Operation switch
        {
            0 => ("Sum", $"sum of {value}"),
            1 => ("Average", $"average of {value}"),
            2 => ("Variance", $"sample variance of {value}"),
            3 => ("StandardDeviation", $"sample standard deviation of {value}"),
            4 => ("Maximum", $"maximum of {value}"),
            5 => ("Minimum", $"minimum of {value}"),
            6 => ("Count", $"count of {value}"),
            7 => ("PopulationVariance", $"population variance of {value}"),
            8 => ("PopulationStandardDeviation", $"population standard deviation of {value}"),
            9 => ("DistinctCount", $"distinct count of {value}"),
            10 => ("Correlation", $"correlation between {value} and {other}"),
            11 => ("Covariance", $"covariance between {value} and {other}"),
            12 => ("WeightedAverage", $"weighted average of {value} with weights from {other}"),
            13 => ("Median", $"median of {value}"),
            14 => ("Percentile", $"{rank} percentile of {value}"),
            15 => ("NthLargest", $"{rank} largest value of {value}"),
            16 => ("NthSmallest", $"{rank} smallest value of {value}"),
            17 => ("Mode", $"mode of {value}"),
            18 => ("NthMostFrequent", $"{rank} most frequent value of {value}"),
            _ => ("Unknown", $"total of {value} (operation unavailable)")
        };
        if (zeroRank) description += " (stored N = 0)";
        string evaluate = Condition(field.EvaluateOn, field.EvaluateCondition, field.EvaluateGroup, "every record");
        string reset = Condition(field.ResetOn, field.ResetCondition, field.ResetGroup, "never");
        return new(field.Name.TrimStart('#'), function, source, field.EvaluateOn.ToString(), field.ResetOn.ToString())
        {
            Parameter = parameter, SecondaryField = second,
            Detail = $"Running {description} · Evaluate {evaluate} · Reset {reset}"
        };
    }

    private static string Condition(RunningTotalCondition condition, string? text, int group, string fallback) => condition switch
    {
        RunningTotalCondition.OnChangeOfField => "on change of " + text,
        RunningTotalCondition.OnChangeOfGroup => "on change of group " + group,
        RunningTotalCondition.OnFormula => string.IsNullOrWhiteSpace(text) ? "by formula (unavailable)" : "when " + text,
        _ => fallback
    };

    private static string Ordinal(int number)
    {
        string suffix = number % 100 is 11 or 12 or 13 ? "th" : (number % 10) switch
        {
            1 => "st", 2 => "nd", 3 => "rd", _ => "th"
        };
        return number.ToString(CultureInfo.InvariantCulture) + suffix;
    }
}
