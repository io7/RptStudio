using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Parser;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintGroupNames
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "GroupNameExpression")]
    internal static extern string Caption(RdlConverter? _, GroupDefinition group);

    // The native group-name formula describes a group. Never substitute it for the
    // group expression, which also controls breaks, ranks and the scope of totals.
    private sealed record GroupDescription(string Field, string Expression);
    private static readonly ConditionalWeakTable<GroupDefinition, GroupDescription> Descriptions = new();

    internal static string? Description(GroupDefinition group) => Descriptions.TryGetValue(group, out var value) ? value.Expression : null;
    internal static string? DescriptionField(GroupDefinition group) => Descriptions.TryGetValue(group, out var value) ? value.Field : null;

    internal static void BindDescriptions(ReportDefinition report, ReportLayout layout)
    {
        Dictionary<string, string>? columns = null;
        foreach (var group in layout.Groups)
        {
            if (group.CaptionField is not { } source || group.Level >= report.Groups.Count) continue;
            columns ??= PrintFieldNames.PrintColumns(report);
            string reference = PrintFieldNames.Reference(report, source);
            string column = columns.GetValueOrDefault(reference) ?? RdlConverter.SubreportRdlName("", reference[(reference.LastIndexOf('.') + 1)..]);
            Descriptions.AddOrUpdate(report.Groups[group.Level], new(source, PrintTopN.Text($"Fields!{column}.Value")));
        }
    }

    internal static string MonthlyPattern =>
        MachineFormats.Current.ShortDatePattern is "M/d/yyyy" or "M'/'d'/'yyyy" ? "M'/'yyyy" : "yyyy-MM";

    // Only native captions use these patterns. Keep group keys, chart labels and
    // GroupName formulas independent of the printed caption.
    internal static string DateCaptions(ReportDefinition report, string rdl)
    {
        var captions = new Dictionary<string, string>(StringComparer.Ordinal);
        var embedded = new Dictionary<string, string>(StringComparer.Ordinal);
        var times = new List<(string Dated, string Time)>();
        // A date that no named group takes prints like an ordinary group of its interval, inside a longer expression.
        foreach (var own in report.Groups.Select(g => PrintGroupOrders.For(g)?.Own).OfType<GroupDefinition>().Where(g => g.Condition == GroupCondition.Monthly && MonthlyPattern != "yyyy-MM"))
            times.Add((Caption(null, own), Caption(null, own).Replace("\"yyyy-MM\"", $"\"{MonthlyPattern}\"", StringComparison.Ordinal)));
        foreach (var group in report.Groups)
        {
            bool timeOfDay = group.Condition is GroupCondition.BySecond or GroupCondition.ByMinute or
                GroupCondition.ByHour or GroupCondition.ByAmPm;
            // A time has no date of its own, so its interval is named by the time alone
            // instead of the date that every time has in the report engine and the time.
            if (timeOfDay && TimeOnly(report, group))
            {
                var caption = PrintFieldNames.Convert(report, () => Caption(null, group));
                // Cut the date and the space after it: Format(start, "d") & " <rest>.
                const string date = ", \"d\") & \" ";
                int end = caption.IndexOf(date, StringComparison.Ordinal);
                // A text object holds the name inside a longer expression.
                if (end > 0) times.Add((caption, "\"" + caption[(end + date.Length)..]));
            }
            else if (group.Condition != GroupCondition.EachValue)
            {
                var caption = PrintFieldNames.Convert(report, () => Caption(null, group))!;
                string printed = caption;
                // On an invariant host the engine's "d" pads month and day.
                if ((group.Condition == GroupCondition.Daily || timeOfDay) && CultureInfo.CurrentCulture.Name.Length == 0)
                    printed = printed.Replace("\"d\"", $"\"{MachineFormats.Current.ShortDatePattern}\"", StringComparison.Ordinal);
                if (group.Condition == GroupCondition.Monthly)
                    printed = printed.Replace("\"yyyy-MM\"", $"\"{MonthlyPattern}\"", StringComparison.Ordinal);

                // DateSerial turns a missing date into the first day of year one.
                // Test the original column before displaying the interval start.
                if (group.Condition is GroupCondition.Daily or GroupCondition.Semimonthly or GroupCondition.Monthly or
                    GroupCondition.Quarterly or GroupCondition.Semiannually or GroupCondition.Annually)
                {
                    var field = PrintFieldNames.Convert(report, () => Caption(null,
                        PrintGroupOrders.Copy(group, group.TableName, group.FieldName, group.SortOrder, GroupCondition.EachValue)));
                    // Top N supplies its own complete expression, including the
                    // date pattern. Other embedded captions keep the raw pattern.
                    if (!PrintTopN.Gathers(group))
                        embedded[caption] = $"IIf(IsNothing({field}), \"\", {caption})";
                    printed = $"IIf(IsNothing({field}), \"\", {printed})";
                }
                if (printed != caption) Replace(group, caption, printed);
            }
        }
        if (captions.Count == 0 && times.Count == 0) return rdl;
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        bool changed = false;
        foreach (var value in document.Descendants(ns + "Textbox").Elements(ns + "Value"))
        {
            var replacement = captions.GetValueOrDefault(value.Value, value.Value);
            bool inText = replacement == value.Value && replacement.Contains(" & ", StringComparison.Ordinal);
            foreach (var (dated, time) in times) replacement = replacement.Replace(dated, time, StringComparison.Ordinal);
            if (inText)
                foreach (var (caption, printed) in embedded) replacement = replacement.Replace(caption, printed, StringComparison.Ordinal);
            if (replacement == value.Value) continue;
            value.Value = replacement;
            changed = true;
        }
        return changed ? document.ToString(SaveOptions.DisableFormatting) : rdl;

        // The name of a group past N is a longer expression.
        void Replace(GroupDefinition group, string caption, string printed)
        {
            captions["=" + caption] = "=" + printed;
            if (PrintTopN.Gathers(group)) times.Add((PrintTopN.Named(group, caption), PrintTopN.Named(group, printed)));
        }
    }

    // The model has one type for a time and for a date and time, and only a column of the data says which it is.
    private static readonly ConditionalWeakTable<GroupDefinition, object> TimeFormulas = new();

    internal static void NoteTimeFormulas(ReportDefinition report, ReportLayout layout)
    {
        foreach (var group in report.Groups)
            if (group.FieldName.StartsWith('@') && layout.Formulas.GetValueOrDefault(group.FieldName[1..])?.ResultKind == TimeValues.Kind)
                TimeFormulas.AddOrUpdate(group, group);
    }

    /// <summary>A group that takes the place of another one on the same field has values of the same type.</summary>
    internal static GroupDefinition Replacing(GroupDefinition group, GroupDefinition replacement)
    {
        if (replacement.FieldName == group.FieldName && TimeFormulas.TryGetValue(group, out _)) TimeFormulas.AddOrUpdate(replacement, replacement);
        return replacement;
    }

    private static bool TimeOnly(ReportDefinition report, GroupDefinition group) => TimeFormulas.TryGetValue(group, out _) || report.Fields.OfType<DatabaseField>().Any(f =>
        f.TimeOnly && f.ColumnName.Equals(group.FieldName, StringComparison.OrdinalIgnoreCase) &&
        f.TableName.Equals(group.TableName, StringComparison.OrdinalIgnoreCase));

    // Read the same key the converted table groups on. For dates this is the start of the
    // interval, for a formula group it is the evaluated formula column of this report.
    // The report's groups that GroupName({field}) can name.
    internal static (GroupDefinition Group, int Level)[] Matching(FormulaEngine.GroupField field, ReportDefinition report)
    {
        return report.Groups.Select((group, index) => (group, index)).Where(pair =>
        {
            var (g, named) = (pair.group, PrintGroupOrders.For(pair.group));
            // Formulas that are bound to the columns of the print already name the group by its own column.
            if (named != null && field.Name.Equals(g.FieldName, StringComparison.OrdinalIgnoreCase)) return true;
            string qualified = named?.Field ?? (g.TableName.Length == 0 ? g.FieldName : g.TableName + "." + g.FieldName);
            string column = qualified.StartsWith('@') ? qualified : qualified[(qualified.IndexOf('.') + 1)..];
            return (field.Name.Equals(qualified, StringComparison.OrdinalIgnoreCase) || field.Name.Equals(column, StringComparison.OrdinalIgnoreCase)) &&
                IsPeriod(named?.Condition ?? g.Condition, field.Period);
        }).ToArray();
    }

    // RptStudio's formula editor writes "byhour"; "by hour" and "by AM/PM" name the same interval. A blank one names any.
    internal static bool IsPeriod(GroupCondition condition, string period)
    {
        period = string.Concat(period.Where(c => c != '/' && !char.IsWhiteSpace(c)));
        return period.Length == 0 || condition.ToString().Equals(period, StringComparison.OrdinalIgnoreCase);
    }

    internal static string Expression(FormulaEngine.GroupField field, ReportDefinition report, XElement table)
    {
        XNamespace ns = table.Name.Namespace;
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        var matching = Matching(field, report);
        if (matching.Length != 1 || matching[0].Level >= groups.Length)
            throw new NotSupportedException($"GroupName needs one report group matching {{{field.Name}}}" +
                (field.Period.Length == 0 ? "." : $" with the '{field.Period}' interval."));
        var (definition, level) = matching[0];
        var named = PrintGroupOrders.For(definition);
        string name = Caption(null, definition);
        var grouping = groups[level].Element(ns + "Grouping");
        // A group selection names the groups before a top N gathers some.
        string Named(string own) => grouping != null && PrintTopN.IsGathered(definition, grouping) ? PrintTopN.Named(definition, own) : own;
        if (Description(definition) is { } description) return Named(description);
        if (named is { Own: null }) return Named(PrintTopN.Text(name));
        var expression = grouping?.Element(ns + "GroupExpressions")?
            .Elements(ns + "GroupExpression").LastOrDefault()?.Value.TrimStart('=');
        if (string.IsNullOrEmpty(expression)) throw new NotSupportedException($"Cannot read the group key for {{{field.Name}}}.");
        string date = TimeOnly(report, definition) ? "" : "yyyy-MM-dd ";
        string value = (named?.Condition ?? definition.Condition) switch
        {
            GroupCondition.Monthly => $"Format({expression}, \"MMMM - yyyy\")",
            GroupCondition.Quarterly or GroupCondition.Semiannually or GroupCondition.Daily or GroupCondition.Weekly or
                GroupCondition.Biweekly or GroupCondition.Semimonthly => $"Format({expression}, \"yyyy-MM-dd\")",
            GroupCondition.Annually => $"Format({expression}, \"yyyy\")",
            GroupCondition.ByHour or GroupCondition.ByMinute or GroupCondition.ByAmPm => $"Format({expression}, \"{date}h:mmtt\")",
            GroupCondition.BySecond => $"Format({expression}, \"{date}h:mm:sstt\")",
            _ => $"CStr({expression})"
        };
        value = $"IIf(IsNothing({expression}), \"\", {value})";
        // The last key of a group with named ones is the value of a record that keeps its own group.
        if (named != null) value = $"IIf(Fields!{named.Rank}.Value > {named.Count.ToString(CultureInfo.InvariantCulture)}, {value}, {name})";
        return Named(value);
    }
}
