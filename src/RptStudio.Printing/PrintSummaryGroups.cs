using System.Globalization;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// A formula names the group of a summary by its field: Sum({sale.amount}, {sale.day}, "monthly"). The converter finds
// only a group on each value of a field. It dropped the field and the interval of any other one, so the formula
// printed the total of the whole report as that of the group.
//
// So the formula gets the group's own name in the report engine before the converter reads it (see PrintFieldNames).
// A summary of a group that the report does not have stops the print.
internal static partial class PrintSummaryGroups
{
    // Where the group stands among the arguments of the summaries that the converter gives a group.
    private static int? GroupArgument(FormulaCalls.Call call) => call.Name.ToLowerInvariant() switch
    {
        "sum" or "count" or "distinctcount" or "average" or "avg" or "minimum" or "min" or "maximum" or "max" or "stddev" or "variance" => 1,
        // The converter reads the largest value as a maximum.
        "nthlargest" when decimal.TryParse(FormulaCalls.Unwrapped(call.Arguments[0]), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rank) && rank == 1 => 2,
        _ => null
    };

    /// <summary>The formula with the report engine's name for each group that the converter would not find.</summary>
    /// <param name="every">The name for the other groups too. The converter finds them only while it converts a whole report.</param>
    internal static string Bind(ReportDefinition report, string text, bool basic, bool every = false) => !text.Contains('{') ? text :
        FormulaCalls.Replace(text, basic, call =>
        {
            if (Statistic(report, call, out _) is { } statistic) return statistic;
            if (GroupArgument(call) is not int at || Find(report, call, at) is not (var group, int level) || !every && call.Arguments.Length == at + 1 && Known(group, call.Arguments[at])) return null;
            return $"{(at == 1 ? call.Name : "Maximum")}({call.Arguments[at - 1]}, \"Group{(level + 1).ToString(CultureInfo.InvariantCulture)}\")";
        });

    internal static int StatisticOperation(string name) => name.ToLowerInvariant() switch
    {
        "variance" => 2, "stddev" => 3, "populationvariance" => 7, "populationstddev" => 8,
        "median" => 13, "nthlargest" => 15, "nthsmallest" => 16, "mode" => 17, "nthmostfrequent" => 18,
        "percentofsum" => 0, _ => -1
    };

    // The converter passes these calls through verbatim. Carry the numeric field and
    // the two group levels through conversion, so a formula uses the same aggregate
    // and the same scope as a summary placed directly on the report.
    private static string? Statistic(ReportDefinition report, FormulaCalls.Call call, out bool missingGroup)
    {
        missingGroup = false;
        int operation = StatisticOperation(call.Name);
        if (operation < 0) return null;
        var args = call.Arguments;
        int at = 0, rank = 0;
        if (operation is 15 or 16 or 18)
        {
            if (!int.TryParse(FormulaCalls.Unwrapped(args[at++]), NumberStyles.None, CultureInfo.InvariantCulture, out rank) || rank < 1) return null;
            // The converter already emits a maximum in this case.
            if (operation == 15 && rank == 1) return null;
        }
        if (at >= args.Length || FormulaCalls.Field(args[at]) is not { } name) return null;
        string field = args[at++];

        int group = 0, outer = 0;
        if (at < args.Length && !ReadGroup(out group, out missingGroup)) return null;
        if (operation == 0 && (group == 0 || at < args.Length && (!ReadGroup(out outer, out missingGroup) || outer >= group))) return null;
        if (at != args.Length) return null;
        // A missing group still needs its diagnostic if the column is text or
        // the source is a formula that cannot use the numeric summary below.
        var columns = report.Fields.OfType<DatabaseField>();
        var column = columns.FirstOrDefault(f => (f.TableName + "." + f.ColumnName).Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? PlacedFieldBindings.PhysicalField(report, name);
        if (column == null && !name.Contains('.') && !name.StartsWith('@') &&
            columns.Where(f => f.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var single])
            column = single;
        if (column?.DataType is not ("Int16" or "Int32" or "Int64" or "Float32" or "Float64" or "Decimal" or "Currency")) return null;
        // As in PrintEngineCalls, keep the converter from adding a null test of the
        // current row. A summary reads the column across the entire scope.
        return FormattableString.Invariant($"(If 1 = 1 Then RptStudioStatistic({operation}, {rank}, {field}, {group}, {outer}))");

        bool ReadGroup(out int level, out bool missing)
        {
            level = 0;
            missing = false;
            if (FormulaCalls.Field(args[at++]) is not { } fieldName) return false;
            string interval = "";
            if (at < args.Length && FormulaCalls.Field(args[at]) == null)
            {
                if (FormulaCalls.Unwrapped(args[at++]) is not ['"' or '\'', .., '"' or '\''] period) return false;
                interval = period[1..^1];
            }
            if (Find(report, fieldName, interval) is not (_, int index))
            {
                missing = true;
                return false;
            }
            level = index + 1;
            return true;
        }
    }

    /// <summary>Whether a quoted text is a name that Bind gave.</summary>
    [GeneratedRegex(@"\AGroup[0-9]+\z", RegexOptions.CultureInvariant)]
    internal static partial Regex GroupName();

    // The converter's own rule.
    private static bool Known(GroupDefinition group, string argument) => group.Condition == GroupCondition.EachValue && group.SortOrder != GroupSortOrder.Specified &&
        FormulaCalls.Field(argument) is { } field && (field.StartsWith('@') ? field : field[(field.LastIndexOf('.') + 1)..]).Equals(group.FieldName, StringComparison.OrdinalIgnoreCase);

    private static (GroupDefinition Group, int Level)? Find(ReportDefinition report, FormulaCalls.Call call, int at)
    {
        if (call.Arguments.Length <= at || FormulaCalls.Field(call.Arguments[at]) is not { } field) return null;
        string interval = call.Arguments.Length > at + 1 ? FormulaCalls.Unwrapped(call.Arguments[at + 1]).Trim('"', '\'') : "";
        return Find(report, field, interval);
    }

    private static (GroupDefinition Group, int Level)? Find(ReportDefinition report, string field, string interval)
    {
        var found = PrintGroupNames.Matching(new(field, interval), report);
        if (found.Length > 0) return interval.Length > 0 || found.Length == 1 || found.All(g => g.Group.Condition == found[0].Group.Condition) ? found[0]
            : found.Where(g => g.Group.Condition == GroupCondition.EachValue).Select(g => ((GroupDefinition, int)?)g).FirstOrDefault();
        // A group on a Boolean field prints each of its values, whatever its own interval is.
        return Enum.GetValues<GroupCondition>().Any(c => PrintGroupNames.IsPeriod(c, interval)) ? null
            : PrintGroupNames.Matching(new(field, ""), report).Where(g => g.Group.Condition == GroupCondition.EachValue).Select(g => ((GroupDefinition, int)?)g).FirstOrDefault();
    }

    /// <summary>Stops the print of a report that shows a formula with a summary of a group that it does not have.</summary>
    internal static void Check(ReportDefinition report, ReportLayout layout)
    {
        foreach (var (definition, scope) in Opened(report, layout))
        {
            var used = PrintScripts.Used(definition, scope);
            foreach (var (name, formula) in scope.Formulas.Where(f => used.Contains(f.Key))) Require(definition, "@" + name, formula.Text, formula.Basic);
            foreach (var section in definition.Sections)
            {
                foreach (string? text in new[] { section.SuppressFormula, section.BackColorFormula, section.NewPageBeforeFormula, section.NewPageAfterFormula })
                    if (text != null) Require(definition, $"A format formula of the section {section.Type}", text, scope.BasicConditions.Contains(text));
                foreach (var placed in section.Objects.Where(o => o.SuppressFormula != null)) Require(definition, $"The Suppress formula of {placed.Name}", placed.SuppressFormula!, scope.BasicConditions.Contains(placed.SuppressFormula!));
            }
        }
    }

    private static void Require(ReportDefinition report, string owner, string text, bool basic)
    {
        if (Missing(report, new(text, basic)) is { } missing)
            throw new ArgumentException($"{owner}: {missing}");
    }

    /// <summary>What is wrong with a summary of a group that the report does not have, or null.</summary>
    internal static string? Missing(ReportDefinition report, ReportFormula formula)
    {
        string? found = null;
        FormulaCalls.Replace(formula.Text, formula.Basic, call =>
        {
            if (found != null || call.Arguments.Length < 2) return null;
            bool missing;
            if (GroupArgument(call) is int at)
                missing = call.Arguments.Length > at && FormulaCalls.Field(call.Arguments[at - 1]) != null && Find(report, call, at) == null;
            // Statistics can have a rank before their field or a second group after the first.
            else Statistic(report, call, out missing);
            if (missing) found = $"this report has no group for {call.Text}. Change the formula or add the group.";
            return null;
        });
        return found;
    }

    // An on-demand subreport is checked when someone opens it.
    private static IEnumerable<(ReportDefinition Report, ReportLayout Layout)> Opened(ReportDefinition report, ReportLayout layout)
    {
        var seen = new HashSet<ReportDefinition>();
        var pending = new Stack<(ReportDefinition, ReportLayout)>([(report, layout)]);
        while (pending.TryPop(out var next))
        {
            if (!seen.Add(next.Item1)) continue;
            yield return next;
            foreach (var sub in next.Item1.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null && !s.OnDemand))
                if (next.Item2.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] == sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child)
                    pending.Push((sub.Report!, child.Layout));
        }
    }
}
