using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// In Crystal syntax, "NumberVar x" is a Global variable, but most formulas use it as one of their own: they set it before
// they read it, and no other formula has the name. Declare such a variable Local for the print. Then the formula needs
// only its record, and it does not have to wait for the order in which the report prints its fields.
internal static class PrintOwnVariables
{
    private static readonly HashSet<string> Types = new(StringComparer.OrdinalIgnoreCase)
        { "BooleanVar", "CurrencyVar", "DateTimeVar", "DateVar", "NumberVar", "StringVar", "TimeVar" };

    internal static ReportLayout Localize(ReportDefinition report, ReportLayout layout)
    {
        var visited = new Dictionary<ReportLayout, ReportLayout>(ReferenceEqualityComparer.Instance);
        return Visit([report], layout);

        // The places of one stored subreport share its layout. Each has a definition of its own.
        ReportLayout Visit(IReadOnlyCollection<ReportDefinition> places, ReportLayout scope)
        {
            if (visited.TryGetValue(scope, out var prior)) return prior;
            var result = Own(places, scope);
            var children = scope.Subreports.Select(child =>
            {
                var placed = places.SelectMany(d => d.Sections).SelectMany(s => s.Objects).OfType<SubreportObject>()
                    .Where(s => s.Report != null && child.Id.Split('/')[^1] == FormattableString.Invariant($"{s.SubdocumentIndex}")).Select(s => s.Report!).Distinct().ToArray();
                return placed.Length > 0 && Visit(placed, child.Layout) is var nested && !ReferenceEquals(nested, child.Layout) ? child with { Layout = nested } : child;
            }).ToArray();
            if (!children.SequenceEqual(scope.Subreports, ReferenceEqualityComparer.Instance)) result = result with { Subreports = children };
            visited.Add(scope, result);
            return result;
        }
    }

    private static ReportLayout Own(IReadOnlyCollection<ReportDefinition> places, ReportLayout layout)
    {
        var declaring = layout.Formulas.Where(f => Declares(f.Value.Text)).ToArray();
        if (declaring.Length == 0) return layout;
        var checks = FormulaEngine.CheckFormulas(declaring.Select(f => f.Value).ToArray(), layout.Inputs?.Types, layout.Functions);
        // Every text of the report that can have a variable, with the formula that it belongs to.
        var texts = layout.Formulas.Select(f => (Owner: f.Key, f.Value.Text, f.Value.Basic))
            .Concat(layout.Scripts.Where(s => s.Kind is not ("Formula field" or "Custom function")).Select(s => (Owner: "", s.Text, Basic: s.Syntax == "Basic")))
            .Concat(layout.Sections.SelectMany(s => (s.StoredFormatRules ?? []).Concat(s.Objects.SelectMany(o => o.AppliedFormatRules))).Select(r => (Owner: "", r.Expression.Text, r.Expression.Basic)))
            .Where(t => Declares(t.Text)).ToArray();
        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        foreach (var ((name, formula), check) in declaring.Zip(checks))
        {
            // Those of the print's own order keep it: they wait for a page or a neighbor in any case.
            if (check.Error != null || check.Variables.Count == 0 || !check.Variables.All(v => v is { Scope: 1, Own: true }) || FormulaDependencies.UsesRecord(check) || FormulaDependencies.UsesPage(check) ||
                check.Identifiers.Any(id => id is "whileprintingrecords" or "whilereadingrecords" or "beforereadingrecords") || check.References.Any(r => r.After)) continue;
            if (formula.Basic && Types.Any(type => Has(formula.Text, true, type)) || check.Variables.Any(v => texts.Any(t => !t.Owner.Equals(name, StringComparison.OrdinalIgnoreCase) && Has(t.Text, t.Basic, v.Name)))) continue;
            string local = FormulaCalls.Replace(formula.Text, formula.Basic, _ => null, word: word =>
                formula.Basic ? word.Equals("Global", StringComparison.OrdinalIgnoreCase) ? "Dim" : null
                : word.Equals("Global", StringComparison.OrdinalIgnoreCase) || word.Equals("Local", StringComparison.OrdinalIgnoreCase) ? ""
                : Types.Contains(word) ? "Local " + word : null);
            formulas[name] = formula with { Text = local };
            foreach (var field in places.SelectMany(p => p.Fields).OfType<FormulaField>().Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && f.FormulaText == formula.Text))
                field.FormulaText = local;
        }
        return layout with { Formulas = formulas };
    }

    private static bool Declares(string text) => text.Contains("var", StringComparison.OrdinalIgnoreCase) || text.Contains("global", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("shared", StringComparison.OrdinalIgnoreCase);

    private static bool Has(string text, bool basic, string name)
    {
        bool found = false;
        FormulaCalls.Replace(text, basic, call => { found |= call.Name.Equals(name, StringComparison.OrdinalIgnoreCase); return null; }, word: word =>
        {
            found |= word.Equals(name, StringComparison.OrdinalIgnoreCase);
            return null;
        });
        return found;
    }
}
