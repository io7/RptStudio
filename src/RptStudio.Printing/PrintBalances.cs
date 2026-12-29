using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

// A wrapped running total still needs the renderer’s sorted, filtered and grouped record order.
// Let the converter resolve the numeric counter in a second, temporary conversion and use that
// expression inside the author's display formula. The original RDL retains all placement and style.
internal static class PrintBalances
{
    private const string Placeholder = "Fields!RptStudioCarriedValue.Value";

    internal static (HashSet<(string Stem, string Name)> Resolved, HashSet<(string Stem, string Name)> Unresolved)
        Apply(ReportDefinition report, ref string main, Dictionary<string, string> subreports)
    {
        var resolved = new HashSet<(string Stem, string Name)>();
        var unresolved = new HashSet<(string Stem, string Name)>();
        var displays = new Dictionary<string, (string Name, string Expression, bool Implicit)>();
        var undo = new List<Action>();
        var visited = new HashSet<ReportDefinition>();
        try
        {
            Visit(report);
            if (displays.Count == 0) return (resolved, unresolved);
            var (model, children) = PrintFieldNames.ConvertReport(report, () => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            main = Rewrite("Report", main, model);
            foreach (string key in subreports.Keys.ToArray())
                if (children.TryGetValue(key, out var candidate)) subreports[key] = Rewrite(key, subreports[key], candidate);
        }
        finally { foreach (var restore in undo) restore(); }
        resolved.ExceptWith(unresolved);
        return (resolved, unresolved);

        void Visit(ReportDefinition definition)
        {
            if (!visited.Add(definition)) return;
            var fields = definition.Fields.OfType<FormulaField>().Where(f => f.FormulaText.Contains("numbervar", StringComparison.OrdinalIgnoreCase) ||
                f.FormulaText.Contains("currencyvar", StringComparison.OrdinalIgnoreCase) || f.FormulaText.Contains("global", StringComparison.OrdinalIgnoreCase) ||
                f.FormulaText.Contains('+') && (f.FormulaText.Contains("whileprintingrecords", StringComparison.OrdinalIgnoreCase) ||
                    f.FormulaText.Contains("shared", StringComparison.OrdinalIgnoreCase))).ToArray();
            var checks = FormulaEngine.CheckFormulas(fields.Select(f => new ReportFormula(ReportEngineFormulas.ForFormulaEngine(f.FormulaText, f.Syntax == FormulaSyntax.Basic), f.Syntax == FormulaSyntax.Basic)).ToArray());
            var objects = definition.Sections.SelectMany(s => s.Objects).ToArray();
            // A converted balance can feed a converted footer total. Other fields reading
            // the same variable still need its assignments in the shared print pass.
            var writers = checks.Select(c => !PrintVariables.HasEvaluationTime(c) &&
                c.Variables is [{ Kind: 1 or 2, Scope: 1, Assigned: true } v] ? v : null).ToArray();
            var carried = writers.Where((v, i) => v is { Own: false } && fields[i].FormulaText.Contains('+'))
                .Select(v => v!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (carried.Count > 0)
            {
                var outsideFooters = definition.Sections.Where(s => s.Type is not (SectionType.GroupFooter or SectionType.ReportFooter))
                    .SelectMany(s => s.Objects.OfType<FieldObject>()).Select(o => o.FieldName.TrimStart('@')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                carried.ExceptWith(checks.Where((_, i) => outsideFooters.Contains(fields[i].Name.TrimStart('@')))
                    .SelectMany(c => c.Variables).Where(v => v.Scope == 1 && !v.Assigned).Select(v => v.Name));
            }
            for (int i = 0; i < fields.Length; i++)
            {
                var balance = checks[i].Balance;
                bool implicitPrint = writers[i] is { } writer && carried.Contains(writer.Name);
                if (!implicitPrint && balance == null) continue;
                var field = fields[i];
                // Feed both the accumulator and its reset to the converter. Only the temporary
                // copy needs a directive for hidden rows and duplicate placements to count once.
                string directive = !implicitPrint ? "" : field.Syntax == FormulaSyntax.Basic ? "WhilePrintingRecords\r\n" : "WhilePrintingRecords; ";
                if (implicitPrint && checks[i].Variables[0].Own)
                {
                    string reset = field.FormulaText;
                    undo.Add(() => field.FormulaText = reset);
                    field.FormulaText = directive + reset;
                    continue;
                }
                var placed = objects.OfType<FieldObject>().Where(o => o.FieldName.TrimStart('@').Equals(field.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (placed.Length == 0) continue;
                var expression = balance == null ? "=" + Placeholder : QuotedText.Restore(RdlCulture.Convert(() => FormulaTranspiler.ToRdlExpression(new FormulaField {
                    FormulaText = PrintFieldNames.Text(definition, balance.Display, field.Syntax == FormulaSyntax.Basic), Syntax = field.Syntax, ResultType = field.ResultType })));
                if (!expression.StartsWith('=') || !expression.Contains(Placeholder, StringComparison.OrdinalIgnoreCase)) continue;
                string token = "__RPTSTUDIO_BALANCE_" + Guid.NewGuid().ToString("N") + "__";
                displays.Add(token, (field.Name, expression, implicitPrint));
                string original = field.FormulaText;
                var type = field.ResultType;
                undo.Add(() => { field.FormulaText = original; field.ResultType = type; });
                field.FormulaText = directive + (balance?.Source ?? original);
                if (balance != null) field.ResultType = balance.Currency ? "Currency" : "Float64";
                foreach (var control in placed)
                {
                    var format = control.Format;
                    undo.Add(() => control.Format = format);
                    control.Format = format with { ForeColor = token };
                }
            }
            foreach (var sub in objects.OfType<SubreportObject>())
                if (sub.Report != null) Visit(sub.Report);
        }

        string Rewrite(string stem, string original, string numeric)
        {
            if (!numeric.Contains("__RPTSTUDIO_BALANCE_", StringComparison.Ordinal)) return original;
            var before = XDocument.Parse(original, LoadOptions.PreserveWhitespace);
            var after = XDocument.Parse(numeric);
            XNamespace ns = after.Root!.Name.Namespace;
            var targets = before.Descendants(ns + "Textbox").ToLookup(b => (string?)b.Attribute("Name"));
            var originals = before.Descendants(ns + "Field").ToLookup(f => (string?)f.Attribute("Name"));
            var calculated = after.Descendants(ns + "Field").Where(f => f.Element(ns + "Value") != null)
                .ToLookup(f => "=Fields!" + (string?)f.Attribute("Name") + ".Value", StringComparer.OrdinalIgnoreCase);
            foreach (var box in after.Descendants(ns + "Textbox"))
            {
                var token = box.Element(ns + "Style")?.Element(ns + "Color")?.Value;
                if (token == null || !displays.TryGetValue(token, out var display)) continue;
                string? aggregate = box.Element(ns + "Value")?.Value;
                // The renderer emits a separate, intentionally blank cell for an empty dataset.
                if (aggregate == "=Nothing" && ((string?)box.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true) continue;
                var target = targets[(string?)box.Attribute("Name")].ToArray();
                XElement? value = target.Length == 1 ? target[0].Element(ns + "Value") : null;
                if (aggregate != null && calculated[aggregate].ToArray() is [var field])
                {
                    aggregate = field.Element(ns + "Value")!.Value;
                    var existing = originals[(string?)field.Attribute("Name")].ToArray();
                    if (existing.Length == 1 && existing[0].Element(ns + "Value") is { } column) value = column;
                }
                if (aggregate?.StartsWith('=') == true && (aggregate.Contains("RunningValue(", StringComparison.OrdinalIgnoreCase) ||
                    aggregate.Contains("RowNumber(", StringComparison.OrdinalIgnoreCase)) && value != null)
                {
                    value.Value = display.Expression.Replace(Placeholder, "(" + aggregate[1..] + ")", StringComparison.OrdinalIgnoreCase);
                    resolved.Add((stem, display.Name));
                }
                else if (!display.Implicit) unresolved.Add((stem, display.Name));
            }
            return before.ToString(SaveOptions.DisableFormatting);
        }
    }
}
