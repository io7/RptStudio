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

// Collect the placements that survived pagination, including each linked subreport instance.
// Shared variables span the print job. Globals belong to one main report or linked child invocation.
internal sealed class PrintVariables
{
    private sealed record Scope(string Stem, ReportDefinition Definition, ReportLayout Layout);
    private sealed record Formula(Scope Scope, string Name, ReportFormula Source, FormulaEngine.Check Check,
        PrintConditionalFormats.ConditionalCell? Cell = null, PrintConditionalFormats.PrintCondition? Condition = null);
    private sealed record VariableKey(string? Report, string Name);
    private sealed record Placement(int[] Scripts, Input[] Inputs, bool ChildGlobals);
    private static IEnumerable<VariableKey> Variables(Formula formula) => formula.Check.Variables.Select(v =>
        new VariableKey(v.Scope == 0 ? null : formula.Scope.Stem, v.Name.ToUpperInvariant()));

    internal static bool MayDeclareVariable(string source) => source.Contains("var", StringComparison.OrdinalIgnoreCase) ||
        source.Contains("global", StringComparison.OrdinalIgnoreCase) || source.Contains("shared", StringComparison.OrdinalIgnoreCase);
    private sealed record Input(string Name, string Expression, string Type);
    private readonly string prefix = "RptVariable" + Guid.NewGuid().ToString("N") + "|";
    private readonly List<FormulaEngine.PrintScript> scripts = [];
    private readonly List<IReadOnlyDictionary<string, ReportFormula>> libraries = [];
    private readonly List<Placement> placements = [];

    internal static PrintVariables? Mark(ReportDefinition report, ReportLayout? layout, ref string main,
        Dictionary<string, string>? children, PrintConditionalFormats.Plan? formats, List<string> warnings)
    {
        if (layout == null) return null;
        var candidates = new List<Formula>();
        Collect(new("Report", report, layout));
        var users = candidates.SelectMany(f => Variables(f).Select(variable => (variable, formula: f)))
            .ToLookup(pair => pair.variable, pair => pair.formula);
        var active = users.Where(group => group.Any(f => f.Condition != null) ||
            (group.Key.Report == null ? group.Select(f => f.Scope.Stem).Distinct().Skip(1).Any() :
                group.Any(f => f.Check.Balance == null && f.Check.Identifiers.Contains("whileprintingrecords"))))
            .Select(group => group.Key).ToHashSet();
        if (active.Count == 0) return null;

        // Pull in other writers and readers of each participating formula's helper variables.
        var pending = new Queue<VariableKey>(active);
        while (pending.TryDequeue(out var key))
            foreach (var variable in users[key].SelectMany(Variables))
                if (active.Add(variable)) pending.Enqueue(variable);

        var plan = new PrintVariables();
        var changed = new Dictionary<string, string>();
        try
        {
            foreach (var group in candidates.Where(f => Variables(f).Any(active.Contains)).GroupBy(f => f.Scope))
            {
                var scope = group.Key;
                var doc = XDocument.Parse(scope.Stem == "Report" ? main : children![scope.Stem], LoadOptions.PreserveWhitespace);
                int index = plan.libraries.Count;
                plan.libraries.Add(scope.Layout.Functions);
                plan.MarkCells(doc, group, index, formats?.Cells.GetValueOrDefault(scope.Stem) ?? []);
                changed.Add(scope.Stem, doc.ToString(SaveOptions.DisableFormatting));
            }
        }
        catch (NotSupportedException ex)
        {
            warnings.Add("Print variables: " + ex.Message);
            return null;
        }
        foreach (var (stem, text) in changed)
            if (stem == "Report") main = text; else children![stem] = text;
        return plan;

        void Collect(Scope scope)
        {
            var placed = scope.Definition.Sections.SelectMany(s => s.Objects).ToArray();
            var fields = placed.OfType<FieldObject>().Select(o => o.FieldName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var formulas = scope.Layout.Formulas.Where(f => fields.Contains("@" + f.Key.TrimStart('@')) &&
                MayDeclareVariable(f.Value.Text)).ToArray();
            var checks = FormulaEngine.CheckFormulas(formulas.Select(f => f.Value).ToArray(), functions: scope.Layout.Functions);
            for (int i = 0; i < formulas.Length; i++) candidates.Add(new(scope, formulas[i].Key, formulas[i].Value, checks[i]));
            foreach (var site in (formats?.Cells.GetValueOrDefault(scope.Stem) ?? []).Concat(formats?.Images.GetValueOrDefault(scope.Layout) ?? []))
                foreach (var rule in site.Rules)
                    candidates.Add(new(scope, site.Name + "." + rule.Property, rule.Source, rule.Check, site, rule));
            foreach (var sub in placed.OfType<SubreportObject>())
            {
                var stem = RdlConverter.SubreportRdlName(scope.Stem + "_", sub.SubreportName);
                if (sub.OnDemand || sub.Report == null || children?.ContainsKey(stem) != true) continue;
                var child = scope.Layout.Subreports.FirstOrDefault(s => s.Id.Split('/')[^1] == sub.SubdocumentIndex.ToString(CultureInfo.InvariantCulture));
                if (child != null) Collect(new(stem, sub.Report, child.Layout));
            }
        }
    }

    private void MarkCells(XDocument doc, IEnumerable<Formula> formulas, int scope,
        IReadOnlyList<PrintConditionalFormats.ConditionalCell> sites)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var cells = doc.Descendants(ns + "Textbox").Where(b =>
            ((string?)b.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray();
        var targets = new Dictionary<XElement, List<Formula>>();
        foreach (var formula in formulas)
        {
            string name = formula.Name;
            var matches = formula.Cell != null
                ? doc.Descendants(ns + formula.Cell.Element).Where(b => (string?)b.Attribute("Name") == formula.Cell.Name)
                : ValueCells();
            if (matches.Take(2).ToArray() is not [var cell] || cell.Element(ns + "ToolTip") != null ||
                cell.Element(ns + "CanGrow")?.Value == "true")
                throw new NotSupportedException($"@{name}: print preview needs one fixed-size field or text object at this placement.");
            if (!targets.TryGetValue(cell, out var list)) targets.Add(cell, list = []);
            list.Add(formula);

            IEnumerable<XElement> ValueCells()
            {
                string source = "@" + name.TrimStart('@');
                if (formula.Scope.Definition.Sections.SelectMany(s => s.Objects).OfType<FieldObject>()
                    .Count(o => o.FieldName.Equals(source, StringComparison.OrdinalIgnoreCase)) != 1)
                    throw new NotSupportedException($"@{name}: the same print formula has multiple placements in this report.");
                var value = FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = "{" + source + "}" });
                return cells.Where(b => string.Equals(b.Element(ns + "Value")?.Value, value, StringComparison.OrdinalIgnoreCase) ||
                    sites.Any(site => site.Name == (string?)b.Attribute("Name") && string.Equals(site.OriginalValue, value, StringComparison.OrdinalIgnoreCase)));
            }
        }

        var fields = doc.Root.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(e => (string?)e.Attribute("Name") == "DataSet1")?
            .Element(ns + "Fields")?.Elements(ns + "Field").ToArray() ?? [];
        foreach (var (cell, sources) in targets)
        {
            var bindings = new Dictionary<string, Input>(StringComparer.OrdinalIgnoreCase);
            var ordered = sources.OrderBy(f => f.Condition != null).ToArray();
            var ids = new List<int>();
            foreach (var formula in ordered)
            {
                if (formula.Check.Error != null) throw new NotSupportedException($"@{formula.Name}: {formula.Check.Error}");
                if (formula.Check.References.Any(r => r.Summary != null) || formula.Check.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords"))
                    throw new NotSupportedException($"@{formula.Name}: this script needs a record or summary evaluation phase before printing.");
                string? current = formula.Check.Identifiers.Contains("currentfieldvalue", StringComparer.OrdinalIgnoreCase) ? formula.Condition?.Field : null;
                var names = formula.Check.References.Select(r => r.Name);
                if (current != null && ordered[0].Condition != null) names = names.Append(current);
                foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
                    if (!bindings.ContainsKey(name)) bindings.Add(name, BindInput(formula.Scope, fields, ns, doc, name));
                ids.Add(scripts.Count);
                scripts.Add(new(formula.Name, formula.Source, scope, formula.Condition?.Property, current));
            }
            var inputs = bindings.Values.ToArray();
            int id = placements.Count;
            bool childGlobals = ordered.Any(f => f.Scope.Stem != "Report" && f.Check.Variables.Any(v => v.Scope == 1));
            placements.Add(new(ids.ToArray(), inputs, childGlobals));
            string tag = $"=\"{prefix}{id.ToString(CultureInfo.InvariantCulture)}|\"";
            if (childGlobals)
            {
                string sentinel = RdlConverter.RowSentinelDataSetName;
                tag += $" & CStr(First(Fields!{sentinel}.Value, \"{sentinel}\")) & \"|\"";
            }
            foreach (var input in inputs)
            {
                string expr = input.Expression;
                string value = input.Type == "DateTime" ? $"Format({expr}, \"yyyy-MM-ddTHH:mm:ss\")" : $"CStr({expr})";
                tag += $" & IIf(IsNothing({expr}), \"-1:\", CStr(Len({value})) & \":\" & {value})";
            }
            cell.Add(new XElement(ns + "ToolTip", tag));
        }
    }

    private static Input BindInput(Scope scope, XElement[] fields, XNamespace ns, XDocument doc, string name)
    {
        if (name.StartsWith('?'))
        {
            var parameter = scope.Definition.Fields.OfType<ParameterField>().FirstOrDefault(p => p.Name.TrimStart('?').Equals(name[1..], StringComparison.OrdinalIgnoreCase));
            var rdlName = parameter == null ? null : RdlConverter.ParameterRdlName(parameter);
            var xml = doc.Descendants(ns + "ReportParameter").FirstOrDefault(e => (string?)e.Attribute("Name") == rdlName);
            if (xml == null || xml.Element(ns + "MultiValue")?.Value == "true") throw new NotSupportedException($"Cannot read the scalar parameter {name}.");
            return new(name, "Parameters!" + rdlName + ".Value", xml.Element(ns + "DataType")?.Value ?? "String");
        }
        var matches = fields.Where(e => e.Element(ns + "DataField") is { } data &&
            (data.Value.Equals(name, StringComparison.OrdinalIgnoreCase) || !name.Contains('.') &&
             data.Value.Split('.')[^1].Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matches.Length != 1) throw new NotSupportedException($"Cannot resolve {name} to one database field in this report.");
        var field = matches[0];
        return new(name, "Fields!" + (string?)field.Attribute("Name") + ".Value", field.Element(ns + "TypeName")?.Value ?? "String");
    }

    internal void Apply(Pages pages, DateOnly date, List<string> warnings)
    {
        var events = new List<FormulaEngine.PrintEvent>();
        var cellsToFormat = new List<(PageItem Item, int Start, Placement Site)>();
        try
        {
            for (int n = 0; n < pages.Count; n++)
            {
                var cells = pages[n].Cast<PageItem>().Where(p => p.Tooltip?.StartsWith(prefix, StringComparison.Ordinal) == true)
                    .OrderBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.ItemNumber);
                foreach (var cell in cells)
                {
                    var tag = cell.Tooltip.AsSpan(prefix.Length);
                    int separator = tag.IndexOf('|');
                    if (separator < 0 || !int.TryParse(tag[..separator], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || (uint)id >= (uint)placements.Count)
                        throw new FormatException("The renderer could not identify a print formula placement.");
                    tag = tag[(separator + 1)..];
                    var values = new Dictionary<string, object?>();
                    var site = placements[id];
                    int instance = 0;
                    if (site.ChildGlobals)
                    {
                        int end = tag.IndexOf('|');
                        if (end < 0 || !int.TryParse(tag[..end], NumberStyles.None, CultureInfo.InvariantCulture, out instance) || instance < 1)
                            throw new FormatException("The renderer could not identify this subreport instance.");
                        tag = tag[(end + 1)..];
                    }
                    foreach (var input in site.Inputs)
                    {
                        int colon = tag.IndexOf(':');
                        if (colon < 0 || !int.TryParse(tag[..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int length)
                            || length < -1 || length > tag.Length - colon - 1) throw new FormatException($"Could not read {input.Name} at its print position.");
                        tag = tag[(colon + 1)..];
                        values.Add(input.Name, length < 0 ? null : Scalar(tag[..length].ToString(), input.Type));
                        if (length >= 0) tag = tag[length..];
                    }
                    if (!tag.IsEmpty) throw new FormatException("The renderer returned unexpected print formula inputs.");
                    cellsToFormat.Add((cell, events.Count, site));
                    bool hasValue = scripts[site.Scripts[0]].Property == null;
                    foreach (int script in site.Scripts)
                        events.Add(new(script, instance, values, hasValue && scripts[script].Current != null));
                }
            }
            if (events.Count == 0) return;
            var results = FormulaEngine.EvaluatePrintEvents(scripts, libraries, events, date);
            var changes = new List<Action>();
            foreach (var (cell, start, site) in cellsToFormat)
            {
                var format = new PrintedCellFormat(cell);
                for (int i = 0; i < site.Scripts.Length; i++)
                {
                    var property = scripts[site.Scripts[i]].Property;
                    if (property == null) format.Text = Format(results[start + i], (PageText)cell);
                    else format.Set(property, results[start + i]);
                }
                changes.Add(format.Apply);
            }
            foreach (var change in changes) change();
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException or OverflowException)
        {
            warnings.Add("Print variables: " + ex.Message);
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
        _ => throw new FormatException($"Unsupported print formula input type {type}.")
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
            _ => throw new FormatException("The placed print formula must return a scalar value.")
        };
    }
}
