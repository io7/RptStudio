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
// pass reads its value in the same section and record.
internal static partial class PrintedTotals
{
    private const string Prefix = "RptStudioPrintedTotal";

    internal static bool Is(ReportLayout layout, string name) => layout.SeparatedTotals.Contains(name.TrimStart('@'));

    /// <summary>The layout with these totals apart, and a warning for each printed formula where that is not possible.</summary>
    internal static ReportLayout Separate(ReportDefinition report, ReportLayout layout, List<string> warnings)
    {
        var separated = new Dictionary<ReportDefinition, ReportLayout>();
        return Visit(report, layout);

        ReportLayout Visit(ReportDefinition definition, ReportLayout scope)
        {
            if (separated.TryGetValue(definition, out var prior)) return prior;
            var result = SeparateOne(definition, scope, warnings);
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

    private static ReportLayout SeparateOne(ReportDefinition report, ReportLayout layout, List<string> warnings)
    {
        // The second one finds other calls with a field in them too.
        if (!layout.Formulas.Values.Any(FollowsPrint) || !layout.Formulas.Values.Any(f => f.Text.Contains("{#", StringComparison.Ordinal) || SummaryCall().IsMatch(f.Text)))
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
        var totals = names.Select(name => (Name: name, Read: Read(name))).Where(f => f.Read.Any(n => NeedsPrintedOrder(checks[n])))
            .Select(f => (f.Name, Read: f.Read.Where(n => ReadsTotal(checks[n])).ToArray())).Where(f => f.Read.Length > 0).ToArray();
        if (totals.Length == 0) return layout;

        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var helpers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var running = PrintRunningTotals.ResultKinds(report, layout);
        var whole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in totals.SelectMany(f => f.Read).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (source, check) = (formulas[name], checks[name]);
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
            var kinds = added.Keys.Zip(results.Skip(1), (total, result) => total[0] == '{' ? running.GetValueOrDefault(total[2..^1]) : result.ResultKind).ToArray();
            // What the scanner did not read as the formula engine does stays as it was, and so does a total of an unknown type.
            if (results[0].Error != null || ReadsTotal(results[0]) || results.Skip(1).Any(r => r.Error != null || !ReadsTotal(r)) || kinds.Any(kind => kind is < 1 or > 7))
            {
                whole.Add(name);
                continue;
            }
            formulas[name] = source with { Text = text };
            foreach (var ((total, helper), kind) in added.Zip(kinds))
            {
                helpers.Add(total, helper);
                formulas.Add(helper, new(total) { ResultKind = kind });
                report.Fields.Add(new FormulaField { Name = helper, FormulaText = total });
            }
        }
        foreach (var (name, _) in totals.Where(f => f.Read.Any(whole.Contains) && Prints(f.Name)))
            warnings.Add($"@{name}: print preview could not separate a total in this formula from the values that follow the printed order. The printed value can be wrong.");
        return helpers.Count == 0 ? layout : layout with { Formulas = formulas, SeparatedTotals = helpers.Values.ToHashSet(StringComparer.OrdinalIgnoreCase) };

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

    private static bool NeedsPrintedOrder(FormulaEngine.Check check) => check.Adjacent.Count > 0 || check.Identifiers.Contains("groupnumber");

    private static bool ReadsTotal(FormulaEngine.Check check) => check.References.Any(r => r.Summary != null || r.Name.StartsWith('#'));

    // The formula with a reference in the place of each summary and each running total. Sum([1, {field}]) is no summary.
    private static string Replace(ReportFormula formula, FormulaEngine.Check check, Func<string, string> helper)
    {
        var summaries = check.References.Select(r => r.Summary).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return FormulaCalls.Replace(formula.Text, formula.Basic,
            call => summaries.Contains(call.Name) && call.Arguments.Any(a => a.TrimStart('(', ' ').StartsWith('{')) ? "{@" + helper(call.Text) + "}" : null,
            field => field.StartsWith("{#", StringComparison.Ordinal) ? "{@" + helper(field) + "}" : null);
    }

    [GeneratedRegex(@"\b(?:Previous(?:Value|IsNull)?|Next(?:Value|IsNull)?|GroupNumber)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrintedOrder();

    // A summary has a field as its first or second argument. A comment or a bracket can stand before it.
    [GeneratedRegex(@"\([^{}]*\{", RegexOptions.CultureInvariant)]
    private static partial Regex SummaryCall();
}
