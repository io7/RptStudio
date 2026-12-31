using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// Previous, Next and GroupNumber follow the printed order, which only the print pass knows. A summary and a running
// total come from the report engine. A formula with both ran whole in the report engine, which took the neighbor from
// the order of the data, printed the smallest number there is where it found none, and has no GroupNumber.
//
// So each total in such a formula becomes a formula of its own. The report engine still calculates it, and the print
// pass reads its value in the same section and record. So does each total that a format formula reads: the formula engine
// decides that one, and it has no totals.
internal static partial class PrintedTotals
{
    private const string Prefix = "RptStudioPrintedTotal";

    internal static bool Is(ReportLayout layout, string name) => layout.SeparatedTotals.ContainsKey(name.TrimStart('@'));

    /// <summary>The layout with these totals apart, and a warning for each printed formula where that is not possible.</summary>
    internal static ReportLayout Separate(ReportDefinition report, ReportLayout layout, List<string> warnings)
    {
        var separated = new Dictionary<ReportDefinition, ReportLayout>();
        return Visit(report, layout);

        ReportLayout Visit(ReportDefinition definition, ReportLayout scope)
        {
            if (separated.TryGetValue(definition, out var prior)) return prior;
            var result = ForFormats(definition, SeparateOne(definition, scope, warnings, definition == report));
            var children = scope.Subreports.Select(child =>
            {
                var nested = child.Layout;
                foreach (var placed in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
                    if (placed.Report != null && child.Id.Split('/')[^1] == placed.SubdocumentIndex.ToString(CultureInfo.InvariantCulture))
                        nested = Visit(placed.Report, child.Layout);
                return ReferenceEquals(nested, child.Layout) ? child : child with { Layout = nested };
            }).ToArray();
            if (!children.SequenceEqual(scope.Subreports, ReferenceEqualityComparer.Instance)) result = result with { Subreports = children };
            separated.Add(definition, result);
            return result;
        }
    }

    private static ReportLayout SeparateOne(ReportDefinition report, ReportLayout layout, List<string> warnings, bool main)
    {
        // The quick scan also finds calls that are not summaries.
        if (!layout.Formulas.Values.Any(MayReadTotal) ||
            !layout.Formulas.Values.Any(f => FormulaDependencies.MayUsePrintState(f.Text)) && !WritesAmounts(layout))
            return layout;
        // The formula engine finds no summary in Sum(({field})).
        var unwrapped = layout.Formulas.Select(f => (f.Key, Text: Unbracketed(f.Value))).Where(f => f.Text != layout.Formulas[f.Key].Text).ToArray();
        if (unwrapped.Length > 0)
        {
            var written = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, text) in unwrapped) written[name] = written[name] with { Text = text };
            layout = layout with { Formulas = written };
        }
        var names = layout.Formulas.Keys.ToArray();
        var checks = names.Zip(FormulaEngine.CheckFormulas(layout.Formulas.Values.ToArray(), layout.Inputs?.Types, layout.Functions))
            .ToDictionary(p => p.First, p => p.Second, StringComparer.OrdinalIgnoreCase);
        // The formulas with a total that each of these names or has itself.
        var totals = names.Select(name => (Name: name, Read: Read(name)))
            .Select(f => (f.Name, f.Read, Variable: f.Read.Any(UsesVariable), Neighbor: f.Read.Any(UsesNeighbor),
                Amount: WritesAmount(f.Read) && Prints(f.Name)))
            .Where(f => f.Variable || f.Neighbor || f.Amount || main && f.Read.Any(UsesPageCount) && PrintsInBody(f.Name))
            .Select(f => (f.Name, f.Variable, f.Neighbor, f.Amount, Read: f.Read.Where(n => ReadsTotal(checks[n])).ToArray())).Where(f => f.Read.Length > 0).ToArray();
        if (totals.Length == 0) return layout;

        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var helpers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var running = PrintRunningTotals.ResultKinds(report, layout);
        var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in totals.SelectMany(f => f.Read).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Apart(report, layout, formulas[name], checks[name], running, helpers, formulas) is { } text) formulas[name] = text;
            else whole.Add(name);
        }
        foreach (var name in totals.Where(f => f.Read.Any(whole.Contains) && Prints(f.Name)).Select(f => f.Name))
            warnings.Add($"@{name}: print preview could not separate a total in this formula from the values that follow the printed order. The printed value can be wrong.");
        return helpers.Count == 0 ? layout : With(layout, formulas, helpers) with
        {
            VariableTotals = totals.Where(f => f.Variable && !f.Read.Any(whole.Contains)).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            AmountTexts = totals.Where(f => f.Amount && !f.Neighbor).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };

        // A field, a caller or a format can bring a variable into the print pass.
        // Prepare its inputs here and leave the scheduling to PrintVariables.
        bool UsesNeighbor(string name) => checks[name].Adjacent.Count > 0 || checks[name].Identifiers.Contains("groupnumber");
        // The page count in a body expression is provisional. Give the final
        // print pass its total, so it can choose the branch and check the divisor.
        bool UsesPageCount(string name) => checks[name].Identifiers.Any(id => id is "totalpagecount" or "pagenofm");
        bool PrintsInBody(string name) => report.Sections.Where(s => s.Type is not (SectionType.PageHeader or SectionType.PageFooter) &&
                (!s.Suppress || !string.IsNullOrWhiteSpace(s.SuppressFormula)))
            .SelectMany(s => s.Objects).OfType<FieldObject>().Any(o => o.SummaryFunction == null &&
                o.FieldName.Equals("@" + name, StringComparison.OrdinalIgnoreCase));
        bool UsesVariable(string name) => checks[name].Variables.Any(v => v.Scope is 0 or 1) &&
            !checks[name].Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords");

        // The report engine writes an amount as a plain number.
        bool WritesAmount(HashSet<string> read) => read.Any(n => WritesText(checks[n])) && read.Any(n => checks[n].Calls.Contains("ccur") || checks[n].References.Any(IsAmount));
        bool IsAmount(FormulaEngine.Reference r) => r.Summary is not ("count" or "distinctcount") &&
            (r.Name.StartsWith('@') ? layout.Formulas.GetValueOrDefault(r.Name[1..])?.ResultKind : layout.Inputs?.Types.GetValueOrDefault(r.Name.ToLowerInvariant())) == 2;

        bool Prints(string name) => report.Sections.SelectMany(s => s.Objects).Any(o => o is TextObject text
            ? text.Text.Contains("{@" + name + "}", StringComparison.OrdinalIgnoreCase) : ("@" + name).Equals(PrintFormulaCalls.ValueSource(o), StringComparison.OrdinalIgnoreCase));

        // The formula and those it names, directly or through another one.
        HashSet<string> Read(string name)
        {
            var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>([name]);
            while (pending.TryPop(out var next))
                if (checks.TryGetValue(next, out var check) && read.Add(next))
                    foreach (var reference in check.References.Where(r => r.Name.StartsWith('@') && r.Summary == null)) pending.Push(reference.Name[1..]);
            return read;
        }
    }

    private static bool WritesText(FormulaEngine.Check check) => check.NumericText || check.Calls.Any(call => call is "totext" or "cstr");

    private static bool WritesAmounts(ReportLayout layout) => layout.Formulas.Values.Any(f => f.ResultKind == 2 || f.Text.Contains("ccur", StringComparison.OrdinalIgnoreCase)) || layout.Inputs?.Types.Values.Contains(2) == true;

    /// <summary>Whether a formula needs the print pass to write an amount with its currency.</summary>
    internal static bool HoldsCurrency(ReportLayout layout, string name) => layout.AmountTexts.Contains(name);

    private static ReportLayout With(ReportLayout layout, Dictionary<string, ReportFormula> formulas, Dictionary<string, string> helpers) =>
        layout with { Formulas = formulas, SeparatedTotals = helpers.ToDictionary(h => h.Value, h => h.Key, StringComparer.OrdinalIgnoreCase) };

    // The formula with a reference to a helper in the place of each total. A new helper goes into the report, the formulas and the
    // known helpers. Null when a total stays: what the scanner did not read as the formula engine does, and a total of an unknown type.
    private static ReportFormula? Apart(ReportDefinition report, ReportLayout layout, ReportFormula source, FormulaEngine.Check check,
        Dictionary<string, int> running, Dictionary<string, string> helpers, Dictionary<string, ReportFormula> formulas)
    {
        var added = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int next = helpers.Count;
        string text = Replace(source, check, total =>
        {
            if (helpers.TryGetValue(total, out var known) || added.TryGetValue(total, out known)) return known;
            string helper;
            do { helper = Prefix + (++next).ToString(CultureInfo.InvariantCulture); } while (formulas.ContainsKey(helper));
            added.Add(total, helper);
            return helper;
        });
        var parts = added.Keys.Select(total => new ReportFormula(total)).ToArray();
        var results = FormulaEngine.CheckFormulas([source with { Text = text }, .. parts], layout.Inputs?.Types, layout.Functions);
        var kinds = added.Keys.Zip(results.Skip(1), (total, result) =>
        {
            if (total[0] == '{') return running.GetValueOrDefault(total[2..^1]);
            // The checker leaves these summary types open. Shares are numbers
            // even for money, while ranked values retain the unit of the column.
            // Only infer a type when the converter can bind the call. Otherwise
            // a helper would hide the warning for an unsupported summary.
            if (result.ResultKind == 0 && result.References.FirstOrDefault(r => r.Summary != null) is { } input &&
                layout.Inputs?.Types.GetValueOrDefault(input.Name.ToLowerInvariant()) is int kind && kind is 1 or 2 &&
                PrintSummaryGroups.Bind(report, total, basic: false) != total)
                return PrintSummaryGroups.StatisticOperation(input.Summary!) switch
                {
                    0 => 1,
                    >= 13 => kind,
                    _ => result.ResultKind
                };
            return result.ResultKind;
        }).ToArray();
        if (results[0].Error != null || ReadsTotal(results[0]) || results.Skip(1).Any(r => r.Error != null || !ReadsTotal(r)) || kinds.Any(kind => kind is < 1 or > 7)) return null;
        foreach (var ((total, helper), kind) in added.Zip(kinds))
        {
            helpers.Add(total, helper);
            formulas.Add(helper, new(total) { ResultKind = kind });
            report.Fields.Add(new FormulaField { Name = helper, FormulaText = total });
        }
        return source with { Text = text };
    }

    // A format formula reads its totals from the helpers too, and so do the formulas that it names. The text of those stays as it
    // is here, because a field can print them. What cannot be separated gives a warning where the format is applied.
    private static ReportLayout ForFormats(ReportDefinition report, ReportLayout layout)
    {
        var sources = new List<ReportFormula>();
        var pending = new Stack<ReportFormula>(PrintConditionalFormats.Formulas(layout));
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var formula))
        {
            if (MayReadTotal(formula)) sources.Add(formula with { Text = Unbracketed(formula) });
            foreach (string field in FormulaCalls.Fields(formula.Text, formula.Basic))
                if (field.StartsWith('@') && read.Add(field) && layout.Formulas.TryGetValue(field[1..], out var named)) pending.Push(named);
        }
        // A summary of a group that the report does not have has no value.
        sources = sources.Distinct().Where(f => PrintSummaryGroups.Missing(report, f) == null).ToList();
        if (sources.Count == 0) return layout;
        var checks = FormulaEngine.CheckFormulas(sources, layout.Inputs?.Types, layout.Functions);
        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var helpers = layout.SeparatedTotals.ToDictionary(h => h.Value, h => h.Key, StringComparer.OrdinalIgnoreCase);
        var running = PrintRunningTotals.ResultKinds(report, layout);
        for (int i = 0; i < sources.Count; i++)
            if (checks[i].Error == null && ReadsTotal(checks[i])) Apart(report, layout, sources[i], checks[i], running, helpers, formulas);
        return helpers.Count == layout.SeparatedTotals.Count ? layout : With(layout, formulas, helpers);
    }

    /// <summary>The formula with a reference to the helper of each total that has one.</summary>
    internal static ReportFormula FromHelpers(ReportLayout layout, ReportFormula formula)
    {
        if (layout.SeparatedTotals.Count == 0 || !MayReadTotal(formula)) return formula;
        var helpers = layout.SeparatedTotals.ToDictionary(h => h.Value, h => h.Key, StringComparer.OrdinalIgnoreCase);
        formula = formula with { Text = Unbracketed(formula) };
        string? Helper(string total) => helpers.TryGetValue(total, out var helper) ? "{@" + helper + "}" : null;
        return formula with { Text = FormulaCalls.Replace(formula.Text, formula.Basic, call => Helper(TotalText(call, formula.Basic)), Helper) };
    }

    // The report engine reads the helper as Crystal. Basic can join lines within the call.
    private static string TotalText(FormulaCalls.Call call, bool basic) =>
        basic ? FormulaCalls.WithoutComments(call.Text, basic: true) : call.Text;

    /// <summary>Whether a formula can read a summary or a running total.</summary>
    internal static bool MayReadTotal(ReportFormula formula) => formula.Text.Contains("{#", StringComparison.Ordinal) || SummaryCall().IsMatch(formula.Text);

    /// <summary>Whether a formula reads a value that follows the printed order.</summary>
    internal static bool FollowsPrint(ReportFormula formula) =>
        PrintedOrder().IsMatch(formula.Text) && PrintedOrder().Matches(FormulaCalls.Words(formula.Text, formula.Basic))
            // In Basic, the word alone closes a loop. The function is NextValue.
            .Any(word => !formula.Basic || !word.ValueSpan.Equals("Next", StringComparison.OrdinalIgnoreCase));

    // Sum(({field})) as Sum({field}).
    private static string Unbracketed(ReportFormula formula) => FormulaCalls.Replace(formula.Text, formula.Basic, call =>
        Summaries.Contains(call.Name) && call.Arguments.Any(a => a.StartsWith('(') && FormulaCalls.Field(a) != null)
            ? $"{call.Name}({string.Join(", ", call.Arguments.Select(a => FormulaCalls.Field(a) != null ? FormulaCalls.Unwrapped(a) : a))})" : null);

    private static readonly HashSet<string> Summaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sum", "Count", "DistinctCount", "Average", "Avg", "Maximum", "Max", "Minimum", "Min", "StdDev", "PopulationStdDev", "Variance", "PopulationVariance",
        "Median", "Mode", "NthLargest", "NthSmallest", "NthMostFrequent", "PthPercentile", "Correlation", "Covariance", "WeightedAverage",
        "PercentOfSum", "PercentOfAverage", "PercentOfCount", "PercentOfMaximum", "PercentOfMinimum", "PercentOfDistinctCount"
    };

    private static readonly ConditionalWeakTable<ReportLayout, HashSet<string>> followers = [];

    /// <summary>The formulas that read such a value, themselves or through another formula.</summary>
    internal static IReadOnlySet<string> FollowPrint(ReportLayout layout) => followers.GetValue(layout, static scope =>
    {
        var found = scope.Formulas.Where(f => FollowsPrint(f.Value)).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int before = 0; before < found.Count;)
        {
            before = found.Count;
            foreach (var (name, formula) in scope.Formulas)
                if (!found.Contains(name) && FormulaCalls.Fields(formula.Text, formula.Basic).Any(f => f.StartsWith('@') && found.Contains(f[1..]))) found.Add(name);
        }
        return found;
    });

    internal static bool ReadsTotal(FormulaEngine.Check check) => check.References.Any(r => r.Summary != null || r.Name.StartsWith('#'));

    // The formula with a reference in the place of each summary and each running total. Sum([1, {field}]) is no summary.
    private static string Replace(ReportFormula formula, FormulaEngine.Check check, Func<string, string> helper)
    {
        var summaries = check.References.Select(r => r.Summary).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return FormulaCalls.Replace(formula.Text, formula.Basic,
            call => summaries.Contains(call.Name) && call.Arguments.Any(a => a.TrimStart('(', ' ').StartsWith('{')) ? "{@" + helper(TotalText(call, formula.Basic)) + "}" : null,
            field => field.StartsWith("{#", StringComparison.Ordinal) ? "{@" + helper(field) + "}" : null);
    }

    [GeneratedRegex(@"\b(?:Previous(?:Value|IsNull)?|Next(?:Value|IsNull)?|GroupNumber)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrintedOrder();

    // A summary has a field as its first or second argument. A comment or a bracket can stand before it.
    [GeneratedRegex(@"\([^{}]*\{", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryCall();
}
