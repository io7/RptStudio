using System.Globalization;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine evaluates a formula that reads a summary or a print position, and it shows a division by zero as
// the infinity sign or as an empty field. Carry the condition for such a division beside the placed field, so that
// the page that prints it reports the formula, as for a formula that is evaluated for each record.
internal static class PrintDivisions
{
    internal static void Mark(ReportDefinition report, ReportLayout layout, ref PrintConditionalFormats.Plan? formats)
    {
        var plan = formats;
        var visited = new HashSet<ReportDefinition>();
        Visit(report, layout);
        formats = plan;

        void Visit(ReportDefinition definition, ReportLayout scope)
        {
            if (!visited.Add(definition)) return;
            var placed = definition.Sections.SelectMany(section => section.Objects.OfType<FieldObject>()
                    .Where(o => o.SummaryFunction == null && o.FieldName.StartsWith('@')).Select(o => (Section: section, Name: o.FieldName[1..])))
                .Where(p => scope.Formulas.TryGetValue(p.Name, out var source) && PrintScripts.MayNeedOperations(source.Text))
                .ToLookup(p => p.Name, p => p.Section, StringComparer.OrdinalIgnoreCase);
            if (placed.Count > 0)
            {
                var names = placed.Select(group => group.Key).ToArray();
                var checks = FormulaEngine.CheckFormulas(names.Select(name => scope.Formulas[name]).ToArray(), scope.Inputs?.Types, scope.Functions);
                var used = definition.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                int next = 0;
                foreach (var (name, check) in names.Zip(checks))
                {
                    if (check.Error != null || check.ZeroDivision is not { } reached || !PrintScripts.NeedsPrintContext(check) ||
                        check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords")) continue;
                    string marker;
                    do { marker = "RptStudioDivision" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(marker));
                    definition.Fields.Add(new FormulaField { Name = marker, ResultType = "String",
                        FormulaText = $"If {ReportEngineFormulas.Write(reached, scope.Inputs)} Then \"@{name.Replace("\"", "\"\"", StringComparison.Ordinal)}: Division by zero.\" Else \"\"" });
                    foreach (var section in placed[name].Distinct())
                    {
                        var site = new FieldObject { Name = marker, FieldName = "@" + marker, Bounds = new(0, 0, 1, 1), SuppressOverride = true };
                        section.Objects.Add(site);
                        (plan ??= new()).MarkRecordErrorValue(site);
                    }
                }
            }
            foreach (var sub in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().ToArray())
                if (sub.Report != null && scope.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] ==
                    sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture)) is { } child) Visit(sub.Report, child.Layout);
        }
    }
}
