using System.Text.RegularExpressions;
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
internal static partial class PrintBalances
{
    private const string Placeholder = "Fields!RptStudioCarriedValue.Value";

    [GeneratedRegex(@"^\s*(?:whileprintingrecords\s*;\s*)?(?:global\s+)?(?:number|currency)var\s+(\w+)\s*(?:;\s*\1\s*)?:=\s*0+(?:\.0+)?\s*(?:;\s*\1\s*)?;?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex ZeroReset();

    // RunningBalances includes a group opening in the running expression.
    // FooterExpressions emits only Sum of the per-record piece.
    [GeneratedRegex(@"^=\((?<start>-?\d+(?:\.\d+)?)\) \+ RunningValue\((?<piece>.+), Sum, ""Group\d+""\)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex GroupBalance();

    internal static (HashSet<(string Stem, string Name)> Resolved, HashSet<(string Stem, string Name)> Unresolved)
        Apply(ReportDefinition report, ref string main, Dictionary<string, string> subreports)
    {
        var resolved = new HashSet<(string Stem, string Name)>();
        var unresolved = new HashSet<(string Stem, string Name)>();
        var displays = new Dictionary<string, (string Name, string Expression, string[]? Readers)>();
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
            var writers = checks.Select(c => !PrintVariables.HasEvaluationTime(c) &&
                c.Variables is [{ Kind: 1 or 2, Scope: 1, Assigned: true } v] ? v : null).ToArray();
            var carried = writers.Where((v, i) => v is { Own: false } && fields[i].FormulaText.Contains('+'))
                .Select(v => v!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var placements = objects.OfType<FieldObject>().ToLookup(o => o.FieldName.TrimStart('@'), StringComparer.OrdinalIgnoreCase);
            var readers = checks.SelectMany((c, i) => c.Variables.Where(v => v.Scope == 1 && !v.Assigned && carried.Contains(v.Name))
                .SelectMany(v => placements[fields[i].Name.TrimStart('@')].Select(o => (v.Name, Box: RdlConverter.SubreportRdlName("", o.Name)))))
                .ToLookup(r => r.Name, r => r.Box, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fields.Length; i++)
            {
                var balance = checks[i].Balance;
                bool implicitPrint = writers[i] is { } writer && carried.Contains(writer.Name);
                if (!implicitPrint && balance == null) continue;
                var field = fields[i];
                var placed = placements[field.Name.TrimStart('@')].ToArray();
                // Feed both the accumulator and its reset to the converter. Only the temporary
                // copy needs a directive for hidden rows and duplicate placements to count once.
                string directive = !implicitPrint ? "" : field.Syntax == FormulaSyntax.Basic ? "WhilePrintingRecords\r\n" : "WhilePrintingRecords; ";
                if (implicitPrint && checks[i].Variables[0].Own)
                {
                    string reset = field.FormulaText;
                    undo.Add(() => field.FormulaText = reset);
                    // Starting at zero in the report header is already the default.
                    // A running value only needs a reset when a new group begins.
                    field.FormulaText = placed.Length > 0 && ZeroReset().IsMatch(reset) && placed.All(o =>
                        definition.Sections.Any(s => s.Type == SectionType.ReportHeader && s.Objects.Contains(o))) ? "0" : directive + reset;
                    continue;
                }
                if (placed.Length == 0) continue;
                var expression = balance == null ? "=" + Placeholder : QuotedText.Restore(RdlCulture.Convert(() => FormulaTranspiler.ToRdlExpression(new FormulaField {
                    FormulaText = PrintFieldNames.Text(definition, balance.Display, field.Syntax == FormulaSyntax.Basic), Syntax = field.Syntax, ResultType = field.ResultType })));
                if (!expression.StartsWith('=') || !expression.Contains(Placeholder, StringComparison.OrdinalIgnoreCase)) continue;
                string token = "__RPTSTUDIO_BALANCE_" + Guid.NewGuid().ToString("N") + "__";
                displays.Add(token, (field.Name, expression, implicitPrint ? readers[writers[i]!.Name].ToArray() : null));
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
            var converted = after.Descendants(ns + "Textbox").ToLookup(b => (string?)b.Attribute("Name"));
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
                    if (Footers(display.Readers, aggregate) is not { } footers) continue;
                    foreach (var (cell, total) in footers) cell.Value = total;
                    value.Value = display.Expression.Replace(Placeholder, "(" + aggregate[1..] + ")", StringComparison.OrdinalIgnoreCase);
                    resolved.Add((stem, display.Name));
                }
                else if (display.Readers == null) unresolved.Add((stem, display.Name));
            }
            return before.ToString(SaveOptions.DisableFormatting);

            // A formatted writer's total may only appear in the numeric conversion.
            // Switch the writer and its readers together or keep the shared print pass.
            List<(XElement, string)>? Footers(string[]? names, string running)
            {
                var updates = new List<(XElement, string)>();
                var group = GroupBalance().Match(running);
                bool hasOpening = group.Success && group.Groups["start"].Value.Any(c => c is >= '1' and <= '9');
                foreach (string name in names ?? [])
                {
                    if (targets[name].ToArray() is not [var reader] || reader.Element(ns + "Value") is not { } cell) return null;
                    if (!hasOpening && PrintTopN.Calls(cell.Value).Any()) continue;
                    if (converted[name].ToArray() is not [var footer] || footer.Element(ns + "Value") is not { } total ||
                        !PrintTopN.Calls(total.Value).Any()) return null;
                    string expression = total.Value;
                    if (hasOpening)
                    {
                        // Use the same opening only when the footer has the matching
                        // sum. A larger display expression still formats that value.
                        if (PrintTopN.Calls(expression).ToArray() is not [var sum] ||
                            expression[sum.Start..sum.End] != "Sum(" + group.Groups["piece"].Value + ")") return null;
                        expression = expression.Insert(sum.End, ")").Insert(sum.Start, "(" + group.Groups["start"].Value + " + ");
                    }
                    updates.Add((cell, expression));
                }
                return updates;
            }
        }
    }
}
