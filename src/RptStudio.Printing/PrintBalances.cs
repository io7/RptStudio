using System.Globalization;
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
    private readonly record struct Opening(decimal Value, bool Report, string? Header);

    [GeneratedRegex(@"^\s*(?:whileprintingrecords\s*;\s*)?(?:global\s+)?(?:number|currency)var\s+(\w+)\s*(?:;\s*\1\s*)?:=\s*(?<value>[^;]+)\s*(?:;\s*\1\s*)?;?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CrystalAssignment();

    [GeneratedRegex(@"^\s*(?:whileprintingrecords\s*[\r\n:]\s*)?global\s+(\w+)\s+as\s+(?:number|currency)\s*[\r\n:]\s*\1\s*=\s*(?<value>[^\r\n:]+)\s*(?:[\r\n:]\s*(?<result>formula\s*=\s*\1)\s*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BasicAssignment();

    internal static bool AddsRowValue(ReportFormula source)
    {
        // Mask the fields, parameters and comments. After "n := n +" only
        // numbers and arithmetic may remain. Any further name can read state.
        string text = FormulaCalls.Blanked(source.Text, source.Basic);
        var assignment = (source.Basic ? BasicAssignment() : CrystalAssignment()).Match(text);
        if (!assignment.Success) return false;
        string name = assignment.Groups[1].Value;
        string value = assignment.Groups["value"].Value.TrimStart();
        if (!value.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return false;
        string piece = value[name.Length..].TrimStart();
        return piece.StartsWith('+') && piece.All(c => char.IsWhiteSpace(c) || char.IsAsciiDigit(c) || c is '.' or '(' or ')' or '+' or '-' or '*' or '/');
    }

    // Only a literal assignment can be split from the running sum. In particular,
    // an unfamiliar reset is not evidence of a non-zero opening.
    internal static decimal? LiteralOpening(ReportFormula source, out bool basicResult)
    {
        string text = FormulaCalls.WithoutComments(source.Text, source.Basic);
        var reset = (source.Basic ? BasicAssignment() : CrystalAssignment()).Match(text);
        basicResult = source.Basic && reset.Groups["result"].Success;
        if (!reset.Success) return null;
        string literal = FormulaCalls.Unwrapped(reset.Groups["value"].Value.Trim());
        if (literal is ['+' or '-', ..]) literal = literal[..1] + literal[1..].TrimStart();
        return decimal.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal value) ? value : null;
    }

    [GeneratedRegex(@"^=(?:\(0\) \+ )?RunningValue\((?<piece>.+), Sum, (?:Nothing|""Group\d+"")\)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex RunningSum();

    [GeneratedRegex(@"^\s*(?:whileprintingrecords\s*;\s*)?(?:global\s+)?(?:number|currency)var\s+(?<name>\w+)\s*;\s*" +
        @"(?<start>if)\b(?![^;]*\belse\b)(?<condition>[^;]*?)\bthen\s+\k<name>\s*:=\s*\k<name>\s*\+(?<piece>[^;]+);\s*\k<name>\s*;?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalAdd();

    // A conditional addition followed by the variable itself displays the
    // balance on every row. Let RunningValue add zero on the other rows.
    private static string Contribution(string source)
    {
        string text = FormulaCalls.WithoutComments(source, false);
        var add = ConditionalAdd().Match(FormulaCalls.Blanked(text, false));
        if (!add.Success) return source;
        string Slice(Group group) => text.Substring(group.Index, group.Length).Trim();
        var condition = add.Groups["condition"];
        var piece = add.Groups["piece"];
        string name = add.Groups["name"].Value;
        return text[..add.Groups["start"].Index] + $"{name} := {name} + (If {Slice(condition)} Then ({Slice(piece)}) Else 0); {name}";
    }

    internal static bool FiltersGroups(ReportDefinition definition) => definition.Groups.Count > 0 &&
        (!string.IsNullOrWhiteSpace(definition.GroupSelectionFormula) || definition.Groups.Any(g => g.TopN is { DiscardOthers: true }));

    internal static (HashSet<(string Stem, string Name)> Resolved, HashSet<(string Stem, string Name)> Unresolved,
        HashSet<(string Stem, string Name)> PrintedFooters)
        Apply(ReportDefinition report, ref string main, Dictionary<string, string> subreports)
    {
        var resolved = new HashSet<(string Stem, string Name)>();
        var unresolved = new HashSet<(string Stem, string Name)>();
        var printedFooters = new HashSet<(string Stem, string Name)>();
        var plainReaders = new HashSet<(string Stem, string Name)>();
        var filtered = new HashSet<string>();
        var displays = new Dictionary<string, (string Name, string Expression, string[]? Readers, Opening Start, bool ExplicitDisplay)>();
        var hidden = new List<(string Stem, string Value, string Token)>();
        var undo = new List<Action>();
        var visited = new HashSet<ReportDefinition>();
        try
        {
            Visit(report, "Report");
            if (displays.Count == 0) return (resolved, unresolved, printedFooters);
            var (model, children) = PrintFieldNames.ConvertReport(report, () => RenderPrep.ConvertWithSubreports(report, omitConnections: true, keyedDescriptions: true, rowSentinel: true));
            main = Rewrite("Report", main, model);
            foreach (string key in subreports.Keys.ToArray())
                if (children.TryGetValue(key, out var candidate)) subreports[key] = Rewrite(key, subreports[key], candidate);
        }
        finally { foreach (var restore in undo) restore(); }
        resolved.ExceptWith(unresolved);
        return (resolved, unresolved, printedFooters);

        void Visit(ReportDefinition definition, string stem)
        {
            if (!visited.Add(definition)) return;
            if (FiltersGroups(definition)) filtered.Add(stem);
            var fields = definition.Fields.OfType<FormulaField>().Where(f => f.FormulaText.Contains("numbervar", StringComparison.OrdinalIgnoreCase) ||
                f.FormulaText.Contains("currencyvar", StringComparison.OrdinalIgnoreCase) || f.FormulaText.Contains("global", StringComparison.OrdinalIgnoreCase) ||
                f.FormulaText.Contains('+') && (f.FormulaText.Contains("whileprintingrecords", StringComparison.OrdinalIgnoreCase) ||
                    f.FormulaText.Contains("shared", StringComparison.OrdinalIgnoreCase))).ToArray();
            var sources = fields.Select(f => new ReportFormula(ReportEngineFormulas.ForFormulaEngine(f.FormulaText, f.Syntax == FormulaSyntax.Basic), f.Syntax == FormulaSyntax.Basic)).ToArray();
            var checks = FormulaEngine.CheckFormulas(sources);
            var objects = definition.Sections.SelectMany(s => s.Objects).ToArray();
            string Column(string name) => PrintFieldNames.Own(definition, name) ?? RdlConverter.SubreportRdlName("", name.TrimStart('@'));
            var writers = checks.Select(c => (!PrintVariables.HasEvaluationTime(c) || c.Identifiers.Contains("whileprintingrecords")) &&
                c.Variables is [{ Kind: 1 or 2, Scope: 1, Assigned: true } v] ? v : null).ToArray();
            var openings = new Dictionary<string, Opening>(StringComparer.OrdinalIgnoreCase);
            HashSet<string>? references = null;
            foreach (var group in Enumerable.Range(0, fields.Length).Where(i => writers[i]?.Own == true)
                .GroupBy(i => writers[i]!.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (group.ToArray() is not [var i] || LiteralOpening(sources[i], out bool basicResult) is not { } start) continue;
                string field = "@" + fields[i].Name.TrimStart('@');
                // A called reset may run again in Details. Keep it visible to the
                // converter's check for assignments outside the header.
                references ??= definition.Fields.OfType<FormulaField>()
                    .SelectMany(f => FormulaCalls.Fields(f.FormulaText, f.Syntax == FormulaSyntax.Basic))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (references.Contains(field)) continue;
                var sections = definition.Sections.Where(s => s.Objects.OfType<FieldObject>().Any(o =>
                    o.FieldName.Equals(field, StringComparison.OrdinalIgnoreCase))).Select(s => s.Type).Distinct().ToArray();
                if (sections is [SectionType.ReportHeader or SectionType.GroupHeader])
                    openings.Add(group.Key, new(start, sections[0] == SectionType.ReportHeader,
                        basicResult ? Column(field) : null));
            }
            var carried = writers.Where((v, i) => v is { Own: false } && fields[i].FormulaText.Contains('+'))
                .Select(v => v!.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var placements = objects.OfType<FieldObject>().ToLookup(o => o.FieldName.TrimStart('@'), StringComparer.OrdinalIgnoreCase);
            var readers = checks.SelectMany((c, i) => c.Variables.Where(v => v.Scope == 1 && !v.Assigned && carried.Contains(v.Name))
                .SelectMany(v => placements[fields[i].Name.TrimStart('@')].Select(o => (v.Name, Box: RdlConverter.SubreportRdlName("", o.Name)))))
                .ToLookup(r => r.Name, r => r.Box, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fields.Length; i++)
            {
                // Only a pure variable reader can have its matching sums replaced
                // together. A separate summary may intentionally use all records.
                if (checks[i].Variables is [{ Scope: 1, Assigned: false }] && checks[i].References.Count == 0)
                    foreach (var box in placements[fields[i].Name.TrimStart('@')])
                        plainReaders.Add((stem, RdlConverter.SubreportRdlName("", box.Name)));
                var balance = checks[i].Balance;
                bool convert = writers[i] is { } writer && carried.Contains(writer.Name);
                if (!convert && balance == null) continue;
                var field = fields[i];
                var placed = placements[field.Name.TrimStart('@')].ToArray();
                // Feed both the accumulator and its reset to the converter. Only the temporary
                // copy needs a directive for hidden rows and duplicate placements to count once.
                string directive = !convert || PrintVariables.HasEvaluationTime(checks[i]) ? "" :
                    field.Syntax == FormulaSyntax.Basic ? "WhilePrintingRecords\r\n" : "WhilePrintingRecords; ";
                if (convert && writers[i] is { Own: true } reset)
                {
                    string source = field.FormulaText;
                    var syntax = field.Syntax;
                    undo.Add(() => { field.FormulaText = source; field.Syntax = syntax; });
                    // Convert the contribution from zero. The report needs no reset
                    // and a group needs one only to give RunningValue its scope.
                    if (openings.TryGetValue(reset.Name, out var opening))
                    {
                        field.Syntax = FormulaSyntax.Crystal;
                        field.FormulaText = opening.Report ? "0" :
                            $"WhilePrintingRecords; Global {(reset.Kind == 2 ? "Currency" : "Number")}Var {reset.Name} := 0;";
                    }
                    else field.FormulaText = directive + source;
                    continue;
                }
                if (placed.Length == 0) continue;
                var expression = balance == null ? "=" + Placeholder : QuotedText.Restore(RdlCulture.Convert(() => FormulaTranspiler.ToRdlExpression(new FormulaField {
                    FormulaText = PrintFieldNames.Text(definition, balance.Display, field.Syntax == FormulaSyntax.Basic), Syntax = field.Syntax, ResultType = field.ResultType })));
                if (!expression.StartsWith('=') || !expression.Contains(Placeholder, StringComparison.OrdinalIgnoreCase)) continue;
                var start = convert ? openings.GetValueOrDefault(writers[i]!.Name) : default;
                var boxes = convert ? readers[writers[i]!.Name].ToArray() : null;
                string token = "__RPTSTUDIO_BALANCE_" + Guid.NewGuid().ToString("N") + "__";
                displays.Add(token, (field.Name, expression, boxes, start, balance != null && checks[i].Identifiers.Contains("whileprintingrecords")));
                // A suppressed field keeps its calculated column but may lose its
                // entire textbox. Match the column only inside its own report.
                if (convert && placed.All(o => PrintMissingColumns.Hidden(o) ||
                    definition.Sections.Any(s => PrintMissingColumns.Hidden(s) && s.Objects.Contains(o))))
                    hidden.Add((stem, "=Fields!" + Column("@" + field.Name.TrimStart('@')) + ".Value", token));
                string original = field.FormulaText;
                var type = field.ResultType;
                undo.Add(() => { field.FormulaText = original; field.ResultType = type; });
                string numeric = balance?.Source ?? (convert && field.Syntax == FormulaSyntax.Crystal ? Contribution(original) : original);
                field.FormulaText = directive + numeric;
                if (balance != null) field.ResultType = balance.Currency ? "Currency" : "Float64";
                foreach (var control in placed)
                {
                    var format = control.Format;
                    undo.Add(() => control.Format = format);
                    control.Format = format with { ForeColor = token };
                }
            }
            foreach (var sub in objects.OfType<SubreportObject>())
                if (sub.Report != null) Visit(sub.Report, RdlConverter.SubreportRdlName(stem + "_", sub.SubreportName));
        }

        string Rewrite(string stem, string original, string numeric)
        {
            if (!numeric.Contains("__RPTSTUDIO_BALANCE_", StringComparison.Ordinal) && !hidden.Any(k => k.Stem == stem)) return original;
            bool selected = filtered.Contains(stem);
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
                if (token == null || !displays.ContainsKey(token)) continue;
                string? aggregate = box.Element(ns + "Value")?.Value;
                // The renderer emits a separate, intentionally blank cell for an empty dataset.
                if (aggregate == "=Nothing" && ((string?)box.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true) continue;
                var target = targets[(string?)box.Attribute("Name")].ToArray();
                ApplyValue(token, aggregate, target.Length == 1 ? target[0].Element(ns + "Value") : null);
            }
            foreach (var field in hidden)
                if (field.Stem == stem) ApplyValue(field.Token, field.Value, null);
            return before.ToString(SaveOptions.DisableFormatting);

            void ApplyValue(string token, string? aggregate, XElement? value)
            {
                var display = displays[token];
                if (aggregate != null && calculated[aggregate].ToArray() is [var field])
                {
                    aggregate = field.Element(ns + "Value")!.Value;
                    var existing = originals[(string?)field.Attribute("Name")].ToArray();
                    if (existing.Length == 1 && existing[0].Element(ns + "Value") is { } column) value = column;
                }
                if (aggregate?.StartsWith('=') == true && (aggregate.Contains("RunningValue(", StringComparison.OrdinalIgnoreCase) ||
                    aggregate.Contains("RowNumber(", StringComparison.OrdinalIgnoreCase)) && value != null)
                {
                    string? opening = display.Start.Value == 0 ? null : display.Start.Value.ToString(CultureInfo.InvariantCulture);
                    var footers = Footers(display.Readers, aggregate, opening);
                    // An explicitly timed display can still print its own running
                    // value when a separate reader has no aggregate.
                    if (footers == null && !display.ExplicitDisplay) return;
                    foreach (var (name, cell, total) in footers ?? [])
                    {
                        cell.Value = total;
                        if (selected) printedFooters.Add((stem, name));
                    }
                    // A Basic reset returning the variable used to get its displayed
                    // value from the same print pass as the sum.
                    if (display.Start.Header != null && originals[display.Start.Header].ToArray() is [var header] &&
                        header.Element(ns + "Value") is { } start) start.Value = "=" + (opening ?? "0");
                    string sum = opening == null ? aggregate[1..] : opening + " + (" + aggregate[1..] + ")";
                    value.Value = display.Expression.Replace(Placeholder, "(" + sum + ")", StringComparison.OrdinalIgnoreCase);
                    // A standalone fallback leaves explicitly timed readers to
                    // the shared print pass.
                    if (footers != null) resolved.Add((stem, display.Name));
                }
                else if (display.Readers == null || display.ExplicitDisplay) unresolved.Add((stem, display.Name));
            }

            // A formatted writer's total may only appear in the numeric conversion.
            // Switch the writer and its readers together or keep the shared print pass.
            List<(string, XElement, string)>? Footers(string[]? names, string running, string? opening)
            {
                var updates = new List<(string, XElement, string)>();
                foreach (string name in names ?? [])
                {
                    if (targets[name].ToArray() is not [var reader] || reader.Element(ns + "Value") is not { } cell) return null;
                    // A top N can already have moved this total to the full dataset.
                    // Use the numeric conversion's original table or group scope.
                    if (opening == null && !selected && PrintTopN.Calls(cell.Value).Any()) continue;
                    if (converted[name].ToArray() is not [var footer] || footer.Element(ns + "Value") is not { } total ||
                        !PrintTopN.Calls(total.Value).Any()) return null;
                    string expression = total.Value;
                    if (opening != null || selected)
                    {
                        // Only the matching sum follows this running balance.
                        // Leave any surrounding display expression intact.
                        string piece = running == "=RowNumber(Nothing)" ? "1" : RunningSum().Match(running).Groups["piece"].Value;
                        var sums = PrintTopN.Calls(expression).ToArray();
                        if (piece.Length == 0 || sums.Length > 1 && !plainReaders.Contains((stem, name)) ||
                            sums.Any(sum => expression[sum.Start..sum.End] != "Sum(" + piece + ")")) return null;
                        if (opening != null)
                            foreach (var sum in sums.Reverse())
                                expression = expression.Insert(sum.End, ")").Insert(sum.Start, "(" + opening + " + ");
                    }
                    updates.Add((name, cell, expression));
                }
                return updates;
            }
        }
    }
}
