using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Core;

// Route placed special fields that a formula function or a constant of the print gives through the same
// typed evaluator as a Crystal formula. The generated names belong only to this preview. The designer and
// saved report keep their native special-field declarations, including separate format and condition
// records at each site.
internal static class PlacedSpecialFields
{
    internal static ReportLayout Project(ReportLayout layout, SpecialFieldValues values, ReportDefinition? report = null)
    {
        layout = layout with { SpecialValues = values };
        var sites = layout.Sections.SelectMany(band => band.Objects
            .Where(o => o.PlacedFunction.HasValue && o.Binding?.StartsWith('@') == false).Select(o => (band.FileIndex, Object: o))).ToArray();
        if (sites.Length == 0) return layout;

        var formulas = new Dictionary<string, ReportFormula>(layout.Formulas, StringComparer.OrdinalIgnoreCase);
        var scripts = layout.Scripts.ToList();
        var taken = layout.ReportFields.Select(f => f.Source.TrimStart('@', '?', '#'))
            .Concat(layout.DatabaseFields.Select(f => f.Split('.')[^1])).Concat(formulas.Keys)
            .Concat(layout.Scripts.Select(s => s.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (report != null) taken.UnionWith(report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')));
        // A simple Details table takes each column's format by its field name, so each repeated field there has its own name.
        var copies = new Dictionary<(int Section, int Object), int>();
        foreach (var repeated in sites.Where(s => report?.Sections[s.FileIndex].Type == SectionType.Details)
                     .GroupBy(s => (s.FileIndex, s.Object.PlacedFunction!.Value.Function)))
            foreach (var (site, copy) in repeated.Select((s, n) => (s, n)))
                copies.Add((site.FileIndex, site.Object.PlacedFunction!.Value.ModelIndex), copy);
        int Copy(int section, LayoutObject site) => copies.GetValueOrDefault((section, site.PlacedFunction!.Value.ModelIndex));
        var names = new Dictionary<(string Function, int Copy), string>();
        var constants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (function, copy) in sites.Select(s => (s.Object.PlacedFunction!.Value, Copy(s.FileIndex, s.Object))).DistinctBy(s => (s.Value.Function, s.Item2)))
        {
            string root = "RptStudio" + function.Function;
            string name = root;
            for (int n = 1; !taken.Add(name); n++) name = root + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            names.Add((function.Function, copy), "@" + name);
            var (expression, type) = (function.Function, function.Type);
            if (values.Constant(function.Function) is { } constant)
            {
                (expression, type) = SpecialFieldValues.Formula(constant);
                constants.Add(name, function.Function);
            }
            else if (function.Function == "RecordSelection") constants.Add(name, function.Function);
            string kind = type switch { <= 6 => "Number", 9 => "Date", 10 => "Time", _ => "String" };
            formulas.Add(name, new(expression) { ResultKind = ReportScripts.ResultKind(type) });
            scripts.Add(new(-1, name, "Formula field", "Crystal", kind, expression));
            report?.Fields.Add(new FormulaField { Name = name, FormulaText = expression, DateOnly = type == 9,
                ResultType = kind switch { "Number" => "Float64", "String" => "String", _ => "DateTime" } });
        }

        if (report != null)
        {
            foreach (var (section, site) in sites)
            {
                var objects = report.Sections[section].Objects;
                int index = site.PlacedFunction!.Value.ModelIndex;
                var field = (FieldObject)objects[index];
                objects[index] = new FieldObject { Name = field.Name, FieldName = names[(site.PlacedFunction!.Value.Function, Copy(section, site))],
                    Bounds = field.Bounds, SuppressFormula = field.SuppressFormula,
                    Format = site.NumberPattern is { } pattern ? field.Format with { FormatString = pattern } : field.Format,
                    SuppressOverride = field.SuppressOverride, PercentageOfGroupLevel = field.PercentageOfGroupLevel };
            }
        }
        return layout with { Formulas = formulas, Scripts = scripts, ConstantFormulas = constants, Sections = layout.Sections.Select(b => b with {
            Objects = b.Objects.Select(o => o.PlacedFunction is not { } function ? o : values.Constant(function.Function) is "" && function.Type is 9 or 10
                // Empty text takes no date or time format.
                ? o with { Binding = names[(function.Function, Copy(b.FileIndex, o))], TemporalFormat = null, TemporalDisplay = null }
                : o with { Binding = names[(function.Function, Copy(b.FileIndex, o))] }).ToArray()
        }).ToArray() };
    }

    internal static ReportLayout ForPrinting(ReportLayout layout, ReportDefinition report, SpecialFieldValues values)
    {
        // Each embedded definition can be placed more than once. Project all distinct parsed
        // instances, while choosing the same layout for repeated placements of one definition.
        var projected = new Dictionary<ReportDefinition, ReportLayout>();
        return Visit(layout, report, "");

        ReportLayout Visit(ReportLayout scope, ReportDefinition definition, string path)
        {
            if (projected.TryGetValue(definition, out var prior)) return prior;
            var result = Project(GroupCaptions(scope, definition), path.Length == 0 ? values : values.ForSubreport(), definition);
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

    // Project only the placed caption. Membership, ranking and summaries keep the group's key.
    // A gathered Others group has its own name and cannot take the first row's description.
    private static ReportLayout GroupCaptions(ReportLayout layout, ReportDefinition report)
    {
        if (!layout.Groups.Any(g => g.CaptionField != null)) return layout;
        var captions = layout.Groups.Where(g => g.CaptionField != null &&
                g.Ranking is not { Count: > 0, Discard: false, Source: not GroupRanking.Origin.None })
            .SelectMany(g => NativeGroupRecords.CaptionNames(g.Level).Select(name => KeyValuePair.Create(name, g.CaptionField!)))
            .ToDictionary(StringComparer.Ordinal);
        return layout with { Sections = layout.Sections.Select(b => b with
            { Objects = b.Objects.Select(o => Place(b.FileIndex, o)).ToArray() }).ToArray() };

        LayoutObject Place(int section, LayoutObject site)
        {
            if (site.Kind != "Field" || site.Binding == null || !captions.TryGetValue(site.Binding, out string? source)) return site;
            var objects = report.Sections[section].Objects;
            if (objects.OfType<FieldObject>().Where(f => f.Name == site.Name && f.Bounds == site.Bounds &&
                f.FieldName == site.Binding && f.SummaryFunction == null).Take(2).ToArray() is not [var field]) return site;
            // The print model uses the bare column. The placement retains its qualified
            // source for shared column names and for the missing-input check.
            objects[objects.IndexOf(field)] = new FieldObject { Name = field.Name, FieldName = source[(source.LastIndexOf('.') + 1)..],
                Bounds = field.Bounds, Format = field.Format, SuppressOverride = field.SuppressOverride, SuppressFormula = field.SuppressFormula };
            return site with { Binding = source };
        }
    }

    /// <summary>One message for each field, placed or in text, that prints nothing because its value is unknown.</summary>
    internal static IEnumerable<string> Warnings(ReportLayout layout) =>
        layout.Sections.SelectMany(s => s.Objects).SelectMany(Functions).Select(function => layout.SpecialValues?.Missing(function)).OfType<string>()
            .Concat(layout.Subreports.SelectMany(child => Warnings(child.Layout))).Distinct(StringComparer.Ordinal);

    private static IEnumerable<string> Functions(LayoutObject placed) => placed.PlacedFunction is { } function ? [function.Function]
        : placed.Kind == "Text" ? placed.Text?.Contains('{') != true ? []
            : Texts.Where(name => placed.Text.Contains("{" + name + "}", StringComparison.OrdinalIgnoreCase)).Select(Function)
        : FileTexts.Where(name => name.Equals(placed.Binding, StringComparison.OrdinalIgnoreCase)).Select(Function);

    // The converter prints these from the file's properties itself.
    private static readonly string[] FileTexts = ["Report Title", "Report Comments"], Texts = [.. SpecialFieldFunction.Added, .. FileTexts];

    private static string Function(string field) => SpecialFieldFunction.FindAdded(field)?.Name ?? field.Replace(" ", "");
}
