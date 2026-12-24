using System.Text.RegularExpressions;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// A selection that reads a running total, a summary or another value of the print runs before that value is known.
// The editor refuses such a selection. A later edit of a formula that the selection uses can still bring one in, so
// the print, where the wrong records would show, tells about it.
internal static partial class PrintLateSelections
{
    internal static IEnumerable<string> Warnings(ReportDefinition report, ReportLayout layout, bool savedSelection)
    {
        var visited = new HashSet<ReportLayout>(ReferenceEqualityComparer.Instance);
        return Visit(report, layout, "", "");

        IEnumerable<string> Visit(ReportDefinition definition, ReportLayout scope, string path, string owner)
        {
            if (!visited.Add(scope)) yield break;
            const string Records = " RptStudio selects the records before it knows that value, so this print can have the wrong records.";
            string? saved = savedSelection ? scope.Scripts.FirstOrDefault(s => s.Kind == "Saved data selection")?.Text : null;
            // The print joins the two in brackets, where the converter follows no variable.
            bool joined = !string.IsNullOrWhiteSpace(saved) && !string.IsNullOrWhiteSpace(scope.Selections.Record);
            bool Read(ReportFormula formula, bool selection) => !(selection && joined) && Settled(formula, selection ? definition : null);
            if (FormulaEvaluationTime.LateValue(scope, scope.Selections.Record, groups: false, Read) is { } record)
                yield return $"{owner}The record selection reads {record}.{Records}";
            if (saved != null && FormulaEvaluationTime.LateValue(scope, saved, groups: false, Read) is { } filter)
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
    // A string that only one path sets gets an empty text on the other, where Crystal has the text of an earlier record.
    // The converter gives up on a number there, so a string is tried as one.
    private static bool Settled(ReportFormula formula, ReportDefinition? selected)
    {
        string expression = FormulaTranspiler.ToRdlExpression(new FormulaField
        {
            Name = "", Syntax = formula.Basic ? FormulaSyntax.Basic : FormulaSyntax.Crystal,
            FormulaText = formula.Basic ? BasicString().Replace(formula.Text, "As Number") : CrystalString().Replace(formula.Text, "NumberVar")
        });
        // The converter makes a filter only of a selection that has one of these, or is a Boolean column.
        return expression != "=\"\"" && (selected == null || expression.IndexOfAny(['=', '<', '>'], 1) > 0 ||
            new[] { "Like", " And ", " Or " }.Any(word => expression.Contains(word, StringComparison.OrdinalIgnoreCase)) ||
            // Of two tables with such a column it knows only one.
            OneField().Match(expression) is { Success: true } column && selected.Fields.OfType<DatabaseField>().Where(f =>
                RdlConverter.SubreportRdlName("", f.ColumnName).Equals(column.Groups[1].Value, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [{ DataType: "Boolean" }]);
    }

    [GeneratedRegex(@"(?i)^=\(*\s*(?:Not\s*\(*\s*)?Fields!(\w+)\.Value\s*\)*$")]
    private static partial Regex OneField();

    // "As" can end a line that "_" continues.
    [GeneratedRegex(@"(?i)\bAs\s+(?:_\s+)?String\b")]
    private static partial Regex BasicString();

    [GeneratedRegex(@"(?i)\bStringVar\b")]
    private static partial Regex CrystalString();
}
