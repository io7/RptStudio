using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The report engine evaluates a formula that reads a summary or a print position, and it shows a division by zero as
// the infinity sign or as an empty field. While the converter runs, carry the condition for such a division beside
// the placed formula. The page that prints it then reports the formula, as for one evaluated for each record.
internal sealed partial class PrintDivisions : IDisposable
{
    internal const string Message = ": Division by zero.";
    private readonly List<(ReportDefinition Report, FormulaField Field)> fields = [];
    private readonly List<(Section Section, FieldObject Marker, ReportObject? Owner)> markers = [];

    internal bool Active => markers.Count > 0;

    internal void Mark(ReportDefinition report, ReportLayout layout, bool main, Dictionary<string, string>? totalNames, ref PrintConditionalFormats.Plan? formats)
    {
        if (!layout.Formulas.Values.Any(f => PrintScripts.MayNeedOperations(f.Text))) return;
        var placed = report.Sections.SelectMany(section => section.Objects.OfType<FieldObject>()
                .Where(o => o.SummaryFunction == null && o.FieldName.StartsWith('@')).Select(o => (Section: section, Name: o.FieldName[1..], o.Bounds)))
            .Concat(InText(report, layout)).Where(p => layout.Formulas.ContainsKey(p.Name)).ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (placed.Count == 0) return;

        // A null field ends a formula, unless the formula or the report takes it as zero or an empty text.
        // A running total has another name in the print when a column or a formula shares its own.
        var formulas = layout.Formulas.ToDictionary(p => p.Key, p => p.Value with { Text = PrintRunningTotalNames.Rename(p.Value.Text, p.Value.Basic, totalNames),
            DefaultValuesForNulls = p.Value.DefaultValuesForNulls || report.ConvertDatabaseNulls }, StringComparer.OrdinalIgnoreCase);
        var names = formulas.Keys.ToArray();
        var checks = names.Zip(FormulaEngine.CheckFormulas(names.Select(name => formulas[name]).ToArray(), layout.Inputs?.Types, layout.Functions))
            .ToDictionary(p => p.First, p => p.Second, StringComparer.OrdinalIgnoreCase);
        // The print pass has the value of these when it evaluates the formula that reads them.
        var separated = checks.Where(p => PrintedTotals.Is(layout, p.Key)).Select(p => p.Value).ToArray();
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var conditions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        foreach (var sites in placed)
        {
            var read = Closure(sites.Key).ToArray();
            // The formula engine reports the others with their row. It has no value for a subreport's parameter.
            if (!read.Any(PrintScripts.NeedsPrintContext) && (main || !read.Any(c => c.References.Any(r => r.Name.StartsWith('?')))) || read.Any(c => c.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords")) ||
                !read.Any(c => c.ZeroDivisor) || PrintsAfterLayout(read, sites.Any(s => s.Section.Type == SectionType.PageFooter)) || Condition(sites.Key) is not { } condition) continue;
            string marker = Add(sites.Key, "String", $"If {condition} Then \"@{sites.Key.Replace("\"", "\"\"", StringComparison.Ordinal)}{Message}\" Else \"\"");
            foreach (var (section, _, bounds) in sites.DistinctBy(s => s.Section))
            {
                var site = new FieldObject { Name = marker, FieldName = "@" + marker, Bounds = new(bounds.Left, bounds.Top, 1, 1), SuppressOverride = true };
                // The box of the formula, or of another object that prints when the formula is hidden.
                var shown = section.Objects.Where(o => o is FieldObject or TextObject && o.SuppressOverride != true && !markers.Any(m => m.Marker == o)).ToArray();
                var owner = shown.FirstOrDefault(o => o.Bounds == bounds) ?? shown.FirstOrDefault();
                section.Objects.Add(site);
                markers.Add((section, site, owner));
                (formats ??= new()).MarkRecordErrorValue(site);
            }
        }

        // The formula engine evaluates these on the finished pages, where the page count is known. It reports the division.
        bool PrintsAfterLayout(FormulaEngine.Check[] read, bool inFooter) =>
            read.Any(c => c.Identifiers.Any(id => id is "pagenofm" or "totalpagecount")) ||
            main && read.Any(FormulaDependencies.UsesPage) && (inFooter || read.Any(c => c.Identifiers.Contains("whileprintingrecords") || c.Calls.Any(layout.Functions.ContainsKey))) ||
            read.Any(c => FormulaDependencies.UsesRecord(c) || c.Variables.Count > 0) && !read.Except(separated).Any(c => c.References.Any(r => r.Summary != null || r.Name.StartsWith('#')));

        IEnumerable<FormulaEngine.Check> Closure(string name)
        {
            var pending = new Queue<string>([name]);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.TryDequeue(out var current))
                if (seen.Add(current) && checks.TryGetValue(current, out var check))
                {
                    yield return check;
                    foreach (var reference in check.References.Where(r => r.Name.StartsWith('@'))) pending.Enqueue(reference.Name[1..]);
                }
        }

        // A formula that reads another one reaches the divisions of that one too. Null: none, or they cannot be followed.
        string? Condition(string name)
        {
            if (conditions.TryGetValue(name, out var known)) return known;
            conditions.Add(name, null);
            if (!checks.TryGetValue(name, out var check) || check.Error != null || check.ZeroDivision is not { } own) return null;
            bool found = check.ZeroDivisor;
            string text = NestedFormula().Replace(own, match =>
            {
                if (Condition(match.Groups[1].Value) is not { } nested) return "False";
                found = true;
                return "{@" + Add(match.Groups[1].Value, "Boolean", nested) + "}";
            });
            text = PrintGroupOrders.Bind(report, ReportEngineFormulas.Write(text, layout.Inputs));
            return conditions[name] = found && ReportEngineFormulas.CanRead(text) ? text : null;
        }

        string Add(string source, string type, string text)
        {
            string name;
            do { name = "RptStudioDivision" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            var field = new FormulaField { Name = name, ResultType = type, FormulaText = text, DefaultValuesForNulls = formulas[source].DefaultValuesForNulls };
            report.Fields.Add(field);
            fields.Add((report, field));
            return name;
        }
    }

    // The converter lays a band out from everything in it, so a field that looks for a zero would move the others. Once its
    // expression is known it leaves the report, and the box of the formula holds it until the formats are written.
    internal (string Main, Dictionary<string, string> Subreports) Convert(Func<(string Main, Dictionary<string, string> Subreports)> convert, PrintConditionalFormats.Plan? formats)
    {
        var converted = convert();
        var held = markers.Where(m => m.Owner != null).ToArray();
        if (held.Length == 0) return converted;
        var found = Boxes(converted, held.Select(m => m.Marker.Format.ForeColor!));
        held = held.Where(m => found[m.Marker.Format.ForeColor!].Any()).ToArray();
        foreach (var (section, marker, owner) in held)
        {
            section.Objects.Remove(marker);
            formats!.Target(owner!);
        }
        var result = convert();
        var owners = Boxes(result, held.Select(m => m.Owner!.Format.ForeColor!));
        if (held.Any(m => found[m.Marker.Format.ForeColor!].Any(b => !owners[m.Owner!.Format.ForeColor!].Any(o => o.Report == b.Report))))
        {
            // The converter shows no box for one of the formulas.
            foreach (var (section, marker, _) in held) section.Objects.Add(marker);
            return convert();
        }
        int next = 0;
        foreach (var (_, marker, owner) in held)
            foreach (var report in owners[owner!.Format.ForeColor!].GroupBy(o => o.Report))
            {
                // A band without records can have a copy of its boxes.
                var values = found[marker.Format.ForeColor!].Where(b => b.Report == report.Key).ToArray();
                foreach (var (box, index) in report.Select((o, n) => (o.Box, n)))
                    if (values.Length > 0)
                    {
                        var copy = new XElement(values[Math.Min(index, values.Length - 1)].Box);
                        copy.SetAttributeValue("Name", marker.Name + "_" + (++next).ToString(CultureInfo.InvariantCulture));
                        box.Add(new XElement(box.Name.Namespace + Held, copy));
                    }
            }
        var changed = owners.SelectMany(o => o).Where(o => o.Box.Document != null).DistinctBy(o => o.Report).ToDictionary(o => o.Report, o => o.Box.Document!.ToString(SaveOptions.DisableFormatting));
        return (changed.GetValueOrDefault("", result.Main), result.Subreports.ToDictionary(p => p.Key, p => changed.GetValueOrDefault(p.Key, p.Value), StringComparer.Ordinal));
    }

    internal const string Held = "RptStudioDivision";

    // The text boxes with one of these colors, which are marks here, and the report of each. The main report has no name.
    private static ILookup<string, (string Report, XElement Box)> Boxes((string Main, Dictionary<string, string> Subreports) converted, IEnumerable<string> marks)
    {
        var sought = marks.Distinct(StringComparer.Ordinal).ToArray();
        return (from rdl in converted.Subreports.Prepend(KeyValuePair.Create("", converted.Main))
            where sought.Any(mark => rdl.Value.Contains(mark, StringComparison.Ordinal))
            from box in XDocument.Parse(rdl.Value, LoadOptions.PreserveWhitespace).Descendants().Where(e => e.Name.LocalName == "Textbox")
            from color in box.Elements(box.Name.Namespace + "Style").Elements(box.Name.Namespace + "Color")
            from mark in sought
            where color.Value.Contains(mark, StringComparison.Ordinal)
            select (Mark: mark, Report: rdl.Key, Box: box)).ToLookup(b => b.Mark, b => (b.Report, b.Box));
    }

    // The formulas that visible text objects show.
    internal static IEnumerable<(Section Section, string Name, ObjectBounds Bounds)> InText(ReportDefinition report, ReportLayout layout) =>
        from design in layout.Sections
        where design.FileIndex >= 0 && design.FileIndex < report.Sections.Count
        let section = report.Sections[design.FileIndex]
        from obj in design.Objects
        from name in obj.TextElements?.Select(PrintTextElements.NamedField).OfType<string>() ?? []
        where section.Objects.Any(o => o is TextObject { SuppressOverride: not true } && o.Name == obj.Name && o.Bounds == obj.Bounds)
        select (section, name, obj.Bounds);

    // The formula engine writes a formula that the condition depends on between these characters.
    [GeneratedRegex("\u0001@([^\u0001]*)\u0001", RegexOptions.CultureInvariant)]
    private static partial Regex NestedFormula();

    public void Dispose()
    {
        foreach (var (section, marker, _) in markers) section.Objects.Remove(marker);
        foreach (var (report, field) in fields) report.Fields.Remove(field);
    }
}
