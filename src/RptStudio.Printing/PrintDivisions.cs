using System.Globalization;
using System.Text.RegularExpressions;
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
    private readonly List<(Section Section, FieldObject Marker)> markers = [];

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
                var site = new FieldObject { Name = marker, FieldName = "@" + marker, Bounds = MarkerBounds(report, section, bounds), SuppressOverride = true };
                section.Objects.Add(site);
                markers.Add((section, site));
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

    // The converter makes a column of each field in Details, and the group bands follow those columns while no two share a
    // place. So a hidden field there comes after the last one: past everything that prints, or just before the next band's fields.
    internal static ObjectBounds MarkerBounds(ReportDefinition report, Section section, ObjectBounds site)
    {
        int left = site.Left;
        if (section.Type == SectionType.Details)
        {
            var fields = section.Objects.OfType<FieldObject>().ToArray();
            int last = fields.Where(f => f.Bounds.Width > 1).Select(f => f.Bounds.Left).DefaultIfEmpty(-1).Max();
            var next = report.Sections.SkipWhile(s => s != section).Skip(1).FirstOrDefault(s => s.Type == SectionType.Details && s.Objects.OfType<FieldObject>().Any());
            int before = next == null ? 0 : next.Objects.OfType<FieldObject>().Concat(fields.Where(f => f.Bounds.Width == 1)).Min(f => f.Bounds.Left) - 1;
            left = before > last ? before : report.Sections.SelectMany(s => s.Objects).Max(o => o.Bounds.Left + o.Bounds.Width);
        }
        return new(left, site.Top, 1, 1);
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
        foreach (var (section, marker) in markers) section.Objects.Remove(marker);
        foreach (var (report, field) in fields) report.Fields.Remove(field);
    }
}
