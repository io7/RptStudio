using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Core;

// Route placed print and modification fields through the same typed evaluator as a Crystal formula.
// The generated names belong only to this preview. The designer and saved report keep their
// native special-field declarations, including separate format and condition records at each site.
internal static class PlacedReportClocks
{
    internal static ReportLayout Project(ReportLayout layout, ReportDefinition? report = null)
    {
        var sites = layout.Sections.SelectMany(band => band.Objects
            .Where(o => o.PlacedClock.HasValue && o.Binding?.StartsWith('@') == false).Select(o => (band.FileIndex, Object: o))).ToArray();
        if (sites.Length == 0) return layout;

        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var scripts = layout.Scripts.ToList();
        var taken = layout.ReportFields.Select(f => f.Source.TrimStart('@', '?', '#'))
            .Concat(layout.DatabaseFields.Select(f => f.Split('.')[^1])).Concat(formulas.Keys)
            .Concat(layout.Scripts.Select(s => s.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (report != null) taken.UnionWith(report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')));
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var clock in sites.Select(s => s.Object.PlacedClock!.Value).DistinctBy(c => c.Function))
        {
            string kind = clock.Type == 9 ? "Date" : "Time";
            string root = "RptStudio" + clock.Function;
            string name = root;
            for (int n = 1; !taken.Add(name); n++) name = root + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            names.Add(clock.Function, "@" + name);
            string expression = clock.Function;
            formulas.Add(name, new(expression) { ResultKind = ReportScripts.ResultKind(clock.Type) });
            scripts.Add(new(-1, name, "Formula field", "Crystal", kind, expression));
            report?.Fields.Add(new FormulaField { Name = name, FormulaText = expression, ResultType = "DateTime", DateOnly = clock.Type == 9 });
        }

        if (report != null)
        {
            foreach (var (section, site) in sites)
            {
                var objects = report.Sections[section].Objects;
                int index = site.PlacedClock!.Value.ModelIndex;
                var field = (FieldObject)objects[index];
                objects[index] = new FieldObject { Name = field.Name, FieldName = names[site.PlacedClock!.Value.Function],
                    Bounds = field.Bounds, Format = field.Format, SuppressFormula = field.SuppressFormula,
                    SuppressOverride = field.SuppressOverride, PercentageOfGroupLevel = field.PercentageOfGroupLevel };
            }
        }
        return layout with { Formulas = formulas, Scripts = scripts, Sections = layout.Sections.Select(b => b with {
            Objects = b.Objects.Select(o => o.PlacedClock is { } clock ? o with { Binding = names[clock.Function] } : o).ToArray()
        }).ToArray() };
    }

    internal static ReportLayout ForPrinting(ReportLayout layout, ReportDefinition report)
    {
        // Each embedded definition can be placed more than once. Project all distinct parsed
        // instances, while choosing the same layout for repeated placements of one definition.
        var projected = new Dictionary<ReportDefinition, ReportLayout>();
        return Visit(layout, report, "");

        ReportLayout Visit(ReportLayout scope, ReportDefinition definition, string path)
        {
            if (projected.TryGetValue(definition, out var prior)) return prior;
            var result = Project(scope, definition);
            if (scope.Subreports.Count > 0)
            {
                var placements = definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                    .Where(s => s.Report != null).ToLookup(s => FormattableString.Invariant($"{path}/{s.SubdocumentIndex}"));
                var children = scope.Subreports.Select(child =>
                {
                    var nested = child.Layout;
                    foreach (var placed in placements[child.Id]) nested = Visit(child.Layout, placed.Report!, child.Id);
                    return ReferenceEquals(nested, child.Layout) ? child : child with { Layout = nested };
                }).ToArray();
                if (!children.SequenceEqual(scope.Subreports, ReferenceEqualityComparer.Instance)) result = result with { Subreports = children };
            }
            projected.Add(definition, result);
            return result;
        }
    }
}
