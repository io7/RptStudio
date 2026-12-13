using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Crystal computes a grid cell from its pool-2 slot, even when the display text
// still names a previous summary. A group summary uses a different trailer.
internal sealed record NativeCrossTabSummary(CrossTabMeasure Measure, string? Error = null)
{
    internal static NativeCrossTabSummary Missing { get; } =
        new(new("", "Unknown"), "Cannot find the stored definition for a cross-tab summary.");

    internal static NativeCrossTabSummary? Read(TslvRecord record, NativeDatabaseFields database, byte resultType)
    {
        if (!NativeDatabaseFields.Nested(record.Data, 126, out var body) ||
            record.Data.AsSpan(8 + body.Length) is not [0, 0, 0, 0x77] ||
            NativeSummaryDefinition.Read(body) is not { Name.Length: 0 } summary) return null;
        var source = summary.Summarized;
        if (source.Pool != 0 || database.FindDeclared(source.Name) is not { } field)
            return new(new(source.Name, "Unknown"), "Cannot find the source field for a cross-tab summary.");
        string? function = summary.Operation switch
        {
            0 => "Sum", 1 => "Average", 2 => "Variance", 3 => "StandardDeviation",
            4 => "Maximum", 5 => "Minimum", 6 => "Count", 7 => "PopulationVariance",
            8 => "PopulationStandardDeviation", 9 => "DistinctCount", 13 => "Median",
            14 => "Percentile", 15 => "NthLargest", 16 => "NthSmallest", 17 => "Mode",
            18 => "NthMostFrequent", _ => null
        };
        var measure = new CrossTabMeasure(field.Source, function ?? "Unsupported")
        {
            Parameter = summary.Operation is 14 or 15 or 16 or 18 ? summary.Parameter : null
        };
        if (field.Slot != source.Slot)
            return new(measure, "The cross-tab summary does not match its database field slot.");
        if (function == null || summary.Secondary is not { Name.Length: 0, Pool: 0, Slot: ushort.MaxValue })
            return new(measure, "This cross-tab uses an unsupported summary operation.");
        if (summary.Operation == 14 && summary.Parameter > 100 ||
            summary.Operation is 15 or 16 or 18 && summary.Parameter == 0)
            return new(measure, "This cross-tab has an invalid summary parameter.");
        if (summary.Operation is not (6 or 9) && (field.NativeType!.Type > 7 || resultType > 7))
            return new(measure, "This cross-tab summary requires a numeric source and result.");
        return new(measure);
    }
}
