using Majorsilence.Crystal.Parser.Chunks;

namespace RptStudio.Core;

/// <summary>
/// The totals and date groups that a formula field cannot leave behind when its result type changes. Summaries (tag 127, of
/// groups, cross-tabs and charts) and running totals (tag 128) store their calculation, and a
/// group on a date or time stores its period.
/// </summary>
internal static class SummaryTypes
{
    /// <summary>What cannot calculate with the new type of the formula, as the start of a message, or null.</summary>
    internal static string? Blocks(ReportDefinitionPart part, NativeFormula formula, byte newType, bool edited)
    {
        string own = edited ? "this formula" : $"{{@{formula.Name}}}";
        int old = ReportScripts.ResultKind(formula.ResultCode), next = ReportScripts.ResultKind(newType);
        if (old == next || Numeric(old) && Numeric(next)) return null;
        int summary = -1, manager = part.Records.FindIndex(r => r.Tag == 111), end = part.Records.FindIndex(r => r.Tag == 112);
        for (int i = 0; i < part.Records.Count; i++)
        {
            var record = part.Records[i];
            if (record.Tag == 229 && Period(record, formula) is int period && !HasPeriod(newType, period))
                return $"The group on {{@{formula.Name}}} is for a period of a date or time, and {own} would give no such value. Change the group first";
            if (record.Tag is not (127 or 128)) continue;
            bool listed = i > manager && i < end;
            if (record.Tag == 127 && listed) summary++;
            if (!NativeDatabaseFields.Nested(record.Data, 126, out var body) || NativeSummaryDefinition.Read(body) is not { } total) continue;
            bool first = Names(total.Summarized, formula), second = total.Operation is 10 or 11 or 12 && Names(total.Secondary, formula);
            if (!first && !second || total.Operation is 6 or 9) continue;
            // An object that is gone leaves its summary in the list, where nothing shows it. The caption of a summary of two
            // fields can name only the first.
            if (record.Tag == 127 && listed && !NativeFieldPool.HasReference(part.Payload, NativeFieldPool.Summary.Pool, summary, formula.Name) &&
                !NativeFieldPool.HasReference(part.Payload, NativeFieldPool.Summary.Pool, summary, total.Summarized.Name.TrimStart('@'))) continue;
            var (what, change) = record.Tag == 128 ? ($"The running total {{#{total.Name}}}", "the running total")
                : listed ? (total.Name.Length > 0 ? $"The summary {total.Name}" : $"A summary of {{@{formula.Name}}}", "the summary") : ($"The chart's {total.Name}", "the chart");
            // A placed ranked summary reads only numeric formulas, even for operations such as
            // Mode and Nth largest that a running total can apply to text.
            bool ranked = listed && record.Tag == 127 && total.Operation is >= 13 and <= 18 &&
                part.Controls.Any(c => c.SummarySlot == summary);
            if ((ranked || RunningTotalOptions.NeedsNumber(total.Operation)) && !Numeric(next))
                return $"{what} calculates with {own} and needs a number. Change {change} first";
        }
        return null;
    }

    private static bool Numeric(int kind) => kind is 1 or 2;

    // The print finds the formula by its name. A slot that an earlier edit left behind does not count.
    private static bool Names(NativeSummaryDefinition.Reference reference, NativeFormula formula) => reference.Pool == NativeFieldPool.Formula.Pool &&
        reference.Name.TrimStart('@').Equals(formula.Name, StringComparison.OrdinalIgnoreCase);

    // A group condition starts with its field and the period: 1 to 7 of a day, 8 and up of a time.
    private static int? Period(TslvRecord condition, NativeFormula formula)
    {
        int at = 0;
        return NativeSummaryDefinition.ReadReference(condition.Data, ref at) is { } field && Names(field, formula) && at < condition.Data.Length &&
            condition.Data[at] is > 0 and var period ? period : null;
    }

    private static bool HasPeriod(byte type, int period) => type == 15 || type == 9 && period < 8 || type == 10 && period >= 8;
}
