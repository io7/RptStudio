using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// A linked subreport can run zero, one or many times for each parent. Collect the actual
// fixed-size formula cells after pagination, so selection, sorting and subreport parameters
// have already taken effect. Only the values in those cells change before PDF export.
internal sealed class PrintSharedVariables
{
    private sealed record Scope(string Stem, ReportDefinition Definition, ReportLayout Layout);
    private sealed record Formula(Scope Scope, string Name, ReportFormula Source, FormulaEngine.Check Check);
    private sealed record Input(string Name, string Expression, string Type);
    private readonly string prefix = "RptShared" + Guid.NewGuid().ToString("N") + "|";
    private readonly List<FormulaEngine.PrintScript> scripts = [];
    private readonly List<IReadOnlyDictionary<string, ReportFormula>> libraries = [];
    private readonly List<Input[]> inputs = [];

    internal static PrintSharedVariables? Mark(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, List<string> warnings)
    {
        if (layout == null || children is not { Count: > 0 }) return null;
        var candidates = new List<Formula>();
        Collect(new("Report", report, layout));
        var shared = candidates.SelectMany(f => f.Check.Variables.Where(v => v.Scope == 0).Select(v => (v.Name, f.Scope)))
            .GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(v => v.Scope.Stem).Distinct().Skip(1).Any())
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (shared.Count == 0) return null;

        // Include a helper variable used by a participating formula, even when its own
        // initializer and other readers are all in the same report.
        var users = candidates.SelectMany(f => f.Check.Variables.Where(v => v.Scope == 0).Select(v => (v.Name, Formula: f)))
            .ToLookup(v => v.Name, v => v.Formula, StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>(shared);
        while (pending.TryDequeue(out string? name))
            foreach (var variable in users[name].SelectMany(f => f.Check.Variables).Where(v => v.Scope == 0))
                if (shared.Add(variable.Name)) pending.Enqueue(variable.Name);

        var plan = new PrintSharedVariables();
        var changed = new Dictionary<string, string>();
        try
        {
            foreach (var group in candidates.Where(f => f.Check.Variables.Any(v => v.Scope == 0 && shared.Contains(v.Name))).GroupBy(f => f.Scope))
            {
                var scope = group.Key;
                var doc = XDocument.Parse(scope.Stem == "Report" ? main : children[scope.Stem], LoadOptions.PreserveWhitespace);
                int index = plan.libraries.Count;
                plan.libraries.Add(scope.Layout.Functions);
                foreach (var formula in group) plan.MarkCells(doc, formula, index);
                changed.Add(scope.Stem, doc.ToString(SaveOptions.DisableFormatting));
            }
        }
        catch (NotSupportedException ex)
        {
            warnings.Add("Shared print variables: " + ex.Message);
            return null;
        }
        foreach (var (stem, text) in changed)
            if (stem == "Report") main = text; else children[stem] = text;
        return plan;

        void Collect(Scope scope)
        {
            var placed = scope.Definition.Sections.SelectMany(s => s.Objects).ToArray();
            var fields = placed.OfType<FieldObject>().Select(o => o.FieldName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var formulas = scope.Layout.Formulas.Where(f => fields.Contains("@" + f.Key.TrimStart('@')) &&
                f.Value.Text.Contains("shared", StringComparison.OrdinalIgnoreCase)).ToArray();
            var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: scope.Layout.Functions);
            for (int i = 0; i < formulas.Length; i++) candidates.Add(new(scope, formulas[i].Key, formulas[i].Value, checks[i]));
            foreach (var sub in placed.OfType<SubreportObject>())
            {
                var stem = RdlConverter.SubreportRdlName(scope.Stem + "_", sub.SubreportName);
                if (sub.OnDemand || sub.Report == null || !children.ContainsKey(stem)) continue;
                var child = scope.Layout.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] == sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture));
                if (child != null) Collect(new(stem, sub.Report, child.Layout));
            }
        }
    }

    private void MarkCells(XDocument doc, Formula formula, int scope)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        NotSupportedException Unsupported(string message) => new($"@{formula.Name}: {message}");
        if (formula.Check.Error != null) throw Unsupported(formula.Check.Error);
        if (formula.Check.Variables.Any(v => v.Scope != 0) || formula.Check.References.Any(r => r.Summary != null))
            throw Unsupported("this combination of shared variables, globals or summaries requires another evaluation phase.");
        var slots = formula.Scope.Definition.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
            .Count(o => o.FieldName.Equals("@" + formula.Name.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
        if (slots != 1) throw Unsupported("the same shared formula has multiple placements in this report.");
        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(e => (string?)e.Attribute("Name") == "DataSet1")?
            .Element(ns + "Fields")?.Elements(ns + "Field").ToArray() ?? [];
        var calculated = FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = "{@" + formula.Name.TrimStart('@') + "}" });
        var boxes = doc.Descendants(ns + "Textbox").Where(b =>
            string.Equals(b.Element(ns + "Value")?.Value, calculated, StringComparison.OrdinalIgnoreCase) &&
            ((string?)b.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray();
        if (boxes.Length != 1 || boxes[0].Element(ns + "ToolTip") != null || boxes[0].Element(ns + "CanGrow")?.Value == "true")
            throw Unsupported("print preview needs one fixed-size formula field for this placement.");
        var bindings = new List<Input>();
        foreach (var name in formula.Check.References.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (name.StartsWith('?'))
            {
                var parameter = formula.Scope.Definition.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.TrimStart('?').Equals(name[1..], StringComparison.OrdinalIgnoreCase));
                var rdlName = parameter == null ? null : RdlConverter.ParameterRdlName(parameter);
                var xml = doc.Descendants(ns + "ReportParameter").FirstOrDefault(e => (string?)e.Attribute("Name") == rdlName);
                if (xml == null || xml.Element(ns + "MultiValue")?.Value == "true") throw Unsupported($"cannot read the scalar parameter {name}.");
                bindings.Add(new(name, "Parameters!" + rdlName + ".Value", xml.Element(ns + "DataType")?.Value ?? "String"));
                continue;
            }
            var matches = fields.Where(e => e.Element(ns + "DataField") is { } data &&
                (data.Value.Equals(name, StringComparison.OrdinalIgnoreCase) || !name.Contains('.') &&
                 data.Value.Split('.')[^1].Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (matches.Length != 1) throw Unsupported($"cannot resolve {name} to one database field in this report.");
            var field = matches[0];
            bindings.Add(new(name, "Fields!" + (string?)field.Attribute("Name") + ".Value", field.Element(ns + "TypeName")?.Value ?? "String"));
        }
        int id = scripts.Count;
        scripts.Add(new(formula.Name, formula.Source, scope));
        inputs.Add(bindings.ToArray());
        // Length-prefix the renderer's scalar inputs. Arbitrary text, including colons,
        // quotes and newlines, is data and never becomes part of an expression.
        string tag = $"=\"{prefix}{id.ToString(CultureInfo.InvariantCulture)}|\"";
        foreach (var binding in bindings)
        {
            string expr = binding.Expression;
            string value = binding.Type == "DateTime" ? $"Format({expr}, \"yyyy-MM-ddTHH:mm:ss\")" : $"CStr({expr})";
            tag += $" & IIf(IsNothing({expr}), \"-1:\", CStr(Len({value})) & \":\" & {value})";
        }
        boxes[0].Add(new XElement(ns + "ToolTip", tag));
    }

    internal void Apply(Pages pages, DateOnly date, List<string> warnings)
    {
        var events = new List<FormulaEngine.PrintEvent>();
        var placements = new List<PageText>();
        try
        {
            for (int n = 0; n < pages.Count; n++)
            {
                var cells = pages[n].OfType<PageText>().Where(p => p.Tooltip?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    .OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.ItemNumber);
                foreach (var cell in cells)
                {
                    var tag = cell.Tooltip.AsSpan(prefix.Length);
                    int separator = tag.IndexOf('|');
                    if (separator < 0 || !int.TryParse(tag[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || (uint)id >= (uint)inputs.Count)
                        throw new FormatException("The renderer could not identify a shared formula placement.");
                    tag = tag[(separator + 1)..];
                    var values = new Dictionary<string, object?>();
                    foreach (var input in inputs[id])
                    {
                        int colon = tag.IndexOf(':');
                        if (colon < 0 || !int.TryParse(tag[..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int length)
                            || length < -1 || length > tag.Length - colon - 1) throw new FormatException($"Could not read {input.Name} at its print position.");
                        tag = tag[(colon + 1)..];
                        values.Add(input.Name, length < 0 ? null : Scalar(tag[..length].ToString(), input.Type));
                        if (length >= 0) tag = tag[length..];
                    }
                    if (!tag.IsEmpty) throw new FormatException("The renderer returned unexpected shared formula inputs.");
                    events.Add(new(id, values));
                    placements.Add(cell);
                }
            }
            if (events.Count == 0) return;
            var results = FormulaEngine.EvaluatePrintEvents(scripts, libraries, events, date);
            var text = results.Select((v, i) => Format(v, placements[i])).ToArray();
            for (int i = 0; i < text.Length; i++) placements[i].Text = text[i];
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException or OverflowException)
        {
            warnings.Add("Shared print variables: " + ex.Message);
        }
        finally
        {
            // Tooltip strings can contain report data. Always discard these internal markers.
            for (int i = 0; i < pages.Count; i++)
                foreach (PageItem item in pages[i])
                    if (item.Tooltip?.StartsWith(prefix, StringComparison.Ordinal) == true) item.Tooltip = "";
        }
    }

    private static object Scalar(string value, string type) => type switch
    {
        "Byte" or "Int16" or "Int32" or "Int64" or "Integer" or "Single" or "Double" or "Float" or "Decimal" =>
            double.Parse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture),
        "Boolean" => bool.Parse(value),
        "DateTime" => new { date = value.Replace('T', ' ') },
        "String" => value,
        _ => throw new FormatException($"Unsupported shared formula input type {type}.")
    };

    private static string Format(JsonElement value, PageText cell)
    {
        var culture = string.IsNullOrWhiteSpace(cell.SI.Language) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(cell.SI.Language);
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble().ToString(cell.SI._Format, culture),
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Object when value.TryGetProperty("iso", out var iso) => string.IsNullOrEmpty(cell.SI._Format) ?
                value.GetProperty("display").GetString()! : DateTime.ParseExact(iso.GetString()!, "yyyy-MM-ddTHH:mm:ss",
                    CultureInfo.InvariantCulture).ToString(cell.SI._Format, culture),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            JsonValueKind.Null => "",
            _ => throw new FormatException("The placed shared formula must return a scalar value.")
        };
    }
}
