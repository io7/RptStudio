using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

// Crystal computes a grid cell from its pool-2 slot, even when the display text
// still names a previous summary. The definition ends in a big-endian Int32 with
// the number of the grid that owns it. That number differs between reports.
// A group summary has 1 in the high word instead, followed by the group level.
internal sealed record NativeCrossTabSummary(CrossTabMeasure Measure, string? Error = null)
{
    internal int Owner { get; init; }

    internal static NativeCrossTabSummary Missing { get; } =
        new(new("", "Unknown"), "Cannot find the stored definition for a cross-tab summary.");

    internal static NativeCrossTabSummary? Read(TslvRecord record, NativeDatabaseFields database, byte resultType)
    {
        if (!NativeDatabaseFields.Nested(record.Data, 126, out var body) ||
            record.Data.AsSpan(8 + body.Length) is not [0, 0, var high, var low] || (high | low) == 0 ||
            NativeSummaryDefinition.Read(body) is not { Name.Length: 0 } summary) return null;
        return Definition(summary, database, resultType) with { Owner = high << 8 | low };
    }

    private static NativeCrossTabSummary Definition(NativeSummaryDefinition summary, NativeDatabaseFields database,
        byte resultType)
    {
        var source = summary.Summarized;
        if (source.Pool != 0 || database.FindDeclared(source.Name) is not { } field)
            return new(new(source.Name, "Unknown"), "Cannot find the source field for a cross-tab summary.");
        string? function = CrossTabCalculation.Find(summary.Operation)?.Function;
        var measure = new CrossTabMeasure(field.Source, function ?? "Unsupported")
        {
            Parameter = summary.Operation is 14 or 15 or 16 or 18 ? summary.Parameter : null
        };
        if (field.Slot != source.Slot)
            return new(measure, "The cross-tab summary does not match its database field slot.");
        if (function == null || summary.Secondary is not { Name.Length: 0, Pool: 0, Slot: ushort.MaxValue })
            return new(measure, CrossTabCalculation.Unsupported(summary.Operation, field.Source));
        // The six-byte percentage form with result type 7 divides each Sum by the total down
        // its column, including at intermediate row levels. A group percentage flag alone has no effect here.
        if (summary.GridShare != 0)
        {
            if (!summary.ColumnPercentage || summary.Operation != 0 || summary.Parameter != 0 || resultType != 7)
            {
                string label = measure.Label + " as a percentage";
                return new(measure with { UnsupportedLabel = label }, $"This cross-tab shows {label}. RptStudio cannot tell which total it divides by.");
            }
            measure = measure with { ColumnPercentage = true };
        }
        if (summary.Operation == 14 && summary.Parameter > 100 ||
            summary.Operation is 15 or 16 or 18 && summary.Parameter == 0)
            return new(measure, "This cross-tab has an invalid summary parameter.");
        if (summary.Operation is not (6 or 9) && (field.NativeType!.Type > 7 || resultType > 7))
            return new(measure, "This cross-tab summary requires a numeric source and result.");
        return new(measure);
    }
}
