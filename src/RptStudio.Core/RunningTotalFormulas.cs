using Majorsilence.Crystal.Parser.Chunks;
using StorageType = RptStudio.Core.NativeDatabaseFields.StorageType;

namespace RptStudio.Core;

/// <summary>
/// The formulas of running totals: a formula field as the summarized value, and a condition formula
/// (Crystal or Basic) that decides when a record is added or the total starts over. Print preview
/// computes a running total record by record from the values each record reads, so a formula is
/// accepted only when it can be read that way: no variable, print-state value, page value, running
/// total or summary, also not through the formulas it calls. Crystal itself reads
/// some of these while it prints; RptStudio does not compute such a total.
/// </summary>
internal static class RunningTotalFormulas
{
    private static readonly string[] Types = ["", "Number", "Currency", "Boolean", "Date", "Time", "DateTime", "String"];

    /// <summary>The formula fields of a scope that a running total can name, sorted by name. Every
    /// report's layout asks for this list when it opens, so it asks nothing of the formula engine:
    /// a formula that print preview cannot compute record by record is refused when a total is saved.</summary>
    internal static IEnumerable<SummarySource> Sources(ReportDefinitionPart part) =>
        Named(part).Values.Where(f => ReportScripts.ResultKind(f.ResultCode) != 0 && IsPrintable(f.Name))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => new SummarySource("@" + f.Name, ReportScripts.ResultKind(f.ResultCode) is 1 or 2)).ToArray();

    /// <summary>Refuses a formula field as the value a running total sums when print preview cannot
    /// compute it record by record, and names the value it cannot read.</summary>
    internal static void CheckOperand(ReportDefinitionPart part, string source)
    {
        if (!source.StartsWith('@') || !Named(part).TryGetValue(source[1..], out var formula)) return;
        var check = FormulaEvaluationTime.CheckAll(part, [formula.Expression])[0];
        if (check.Error is { } error)
            throw new ArgumentException($"A running total cannot sum {{@{formula.Name}}}: the formula is not valid: {error.TrimEnd('.')}.");
        if (FormulaEvaluationTime.Unavailable(part, formula.Expression, check, RecordByRecord) is { } value)
            throw new ArgumentException($"A running total cannot sum {{@{formula.Name}}}, which uses {value}. " +
                "RptStudio computes a running total record by record and cannot read that value there.");
    }

    /// <summary>The stored reference and value type of a summarized formula field, or null for another source.</summary>
    internal static (NativeSummaryDefinition.Reference Reference, StorageType Type)? Operand(ReportDefinitionPart part, string source)
    {
        if (!source.StartsWith('@') || !Named(part).TryGetValue(source[1..], out var formula)) return null;
        var (code, width, bytes) = formula.Storage;
        return (new("@" + formula.Name, NativeFieldPool.Formula.Pool, formula.Ordinal), new StorageType(code, (ushort)width, bytes));
    }

    /// <summary>A condition as the editors show it, or null when the stored condition formula cannot be edited.</summary>
    // An edit stores and finds the formula by the name SP40 gives it.
    internal static RunningTotalWhen? Condition(ReportDefinitionPart part, RunningTotalTrigger trigger) =>
        trigger is { Kind: 3, Formula: { } formula } && part.Formulas.ElementAtOrDefault(trigger.FormulaSlot) is NativeFormula
        { Purpose: ReportScripts.RunningTotalCondition, Name: ReportScripts.RunningTotalConditionName } stored && stored.Text == formula.Text
            ? new() { Formula = stored.Text, Syntax = stored.Syntax } : null;

    /// <summary>The condition with its formula text stored as the design stores it, so an unchanged condition compares equal.</summary>
    internal static RunningTotalWhen? Normalize(RunningTotalWhen? when) =>
        when?.Formula is { } text ? when with { Formula = NativeFormula.NormalizeLineBreaks(text), Syntax = when.Syntax ?? "Crystal" } : when;

    /// <summary>Refuses a condition formula that cannot decide a running total record by record. The
    /// message names the condition and the value it cannot use.</summary>
    internal static void CheckCondition(ReportDefinitionPart part, IReadOnlyList<LayoutGroup> groups, RunningTotalWhen when, string label)
    {
        if (when.Field != null || when.Group != null)
            throw new ArgumentException($"Choose a field, a group or a formula for the {label} condition, not more than one.");
        if (when.Syntax is not ("Crystal" or "Basic")) throw new ArgumentException($"Choose Crystal or Basic syntax for the {label} formula.");
        string text = when.Formula ?? "";
        if (string.IsNullOrWhiteSpace(text) || NativeFormula.IsCommentsOnly(text, when.Syntax == "Basic"))
            throw new ArgumentException($"Enter the {label} formula.");
        var formula = new ReportFormula(text, when.Syntax == "Basic");
        var check = FormulaEvaluationTime.CheckAll(part, [formula])[0];
        if (check.Error is { } error) throw new ArgumentException($"The {label} formula is not valid: {error.TrimEnd('.')}.");
        if (check.ResultKind is not (0 or 3))
            throw new ArgumentException($"The {label} formula must return True or False. It returns {(check.ResultKind < Types.Length ? Types[check.ResultKind] : "a list")}.");
        // The print reads each record's group names in one pass; a name of no group stops it.
        if (check.Groups.FirstOrDefault(name => groups.Count(g => Names(part, g, name)) != 1) is { } unknown)
            throw new ArgumentException($"The {label} formula cannot use GroupName({{{unknown.Name}}}{(unknown.Period.Length == 0 ? "" : $", \"{unknown.Period}\"")}). " +
                "Choose a field that the report groups by once, or the interval of one of its groups.");
        if (FormulaEvaluationTime.Unavailable(part, formula, check, RecordByRecord) is { } value)
            throw new ArgumentException($"The {label} formula cannot use {value}. RptStudio computes a running total record by record and cannot read that value there.");
    }

    // The group a GroupName names, as print preview finds it: by its field and, when the name gives
    // one, the interval the report groups by.
    private static bool Names(ReportDefinitionPart part, LayoutGroup group, FormulaEngine.GroupField name)
    {
        string period = name.Period.Replace(" ", "").Replace("/", "");
        return (group.Field.Equals(name.Name, StringComparison.OrdinalIgnoreCase) || group.Field.EndsWith("." + name.Name, StringComparison.OrdinalIgnoreCase)) &&
            (period.Length == 0 || string.Equals(part.GroupConditions.GetValueOrDefault(group.Id), period, StringComparison.OrdinalIgnoreCase));
    }

    // Print preview reads each record's group names and numbers for a running total, but not a
    // value that is set while it prints.
    private const FormulaEvaluationTime.Allow RecordByRecord = FormulaEvaluationTime.Allow.Groups;

    // Formula fields with one definition per name.
    internal static Dictionary<string, NativeFormula> Named(ReportDefinitionPart part) => part.Formulas.OfType<NativeFormula>()
        .Where(f => f.Purpose == 0).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private static bool IsPrintable(string name) =>
        name.IndexOfAny(['{', '}']) < 0 && TextRecord.IsSupported("@" + name) && !name.Any(char.IsControl);
}
