using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// A selection that reads a running total, a summary or another value of the print runs before that value is known.
// The editor refuses such a selection. A later edit of a formula that the selection uses can still bring one in, so
// the print, where the wrong records would show, tells about it.
internal static class PrintLateSelections
{
    internal static IEnumerable<string> Warnings(ReportDefinition report, ReportLayout layout, bool savedSelection)
    {
        var visited = new HashSet<ReportLayout>(ReferenceEqualityComparer.Instance);
        return Visit(report, layout, "", "");

        IEnumerable<string> Visit(ReportDefinition definition, ReportLayout scope, string path, string owner)
        {
            if (!visited.Add(scope)) yield break;
            const string Records = " RptStudio selects the records before it knows that value, so this print can have the wrong records.";
            if (FormulaEvaluationTime.LateValue(scope, scope.Selections.Record, groups: false, Settled) is { } record)
                yield return $"{owner}The record selection reads {record}.{Records}";
            if (savedSelection && scope.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text is { } saved &&
                FormulaEvaluationTime.LateValue(scope, saved, groups: false, Settled) is { } filter)
                yield return $"{owner}The saved data selection reads {filter}.{Records}";
            if (FormulaEvaluationTime.LateValue(scope, scope.Selections.Group, groups: true) is { } group)
                yield return $"{owner}The group selection reads {group}. RptStudio selects the groups before it knows that value, so this print can have the wrong groups.";
            foreach (var sub in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                // The page has only the link. The preview that it opens gives its own warnings.
                string childPath = PrintData.ChildScope(path, sub);
                if (sub.OnDemand || sub.Report == null || scope.Subreports.FirstOrDefault(s => s.Id == childPath) is not { } child) continue;
                foreach (string warning in Visit(sub.Report, child.Layout, childPath,
                    $"Subreport {(sub.SubreportName.Length > 0 ? sub.SubreportName : sub.ReportName)} ({childPath}): ")) yield return warning;
            }
        }
    }

    // A formula can use a global variable for its own steps only: "NumberVar x := {t.a} * 2; x". The converter then
    // makes one expression of it, which the selection reads. It has an empty text for a formula that it cannot follow.
    private static bool Settled(ReportFormula formula) => FormulaTranspiler.ToRdlExpression(new FormulaField
        { Name = "", FormulaText = formula.Text, Syntax = formula.Basic ? FormulaSyntax.Basic : FormulaSyntax.Crystal }) != "=\"\"";
}
