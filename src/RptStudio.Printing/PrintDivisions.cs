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
    internal const string Reason = "Division by zero.";
    internal const string Message = ": " + Reason;
    private readonly List<(ReportDefinition Report, FormulaField Field)> fields = [];
    private readonly List<(Section Section, FieldObject Marker, ReportObject? Owner)> markers = [];

    internal bool Active => markers.Count > 0;

    internal void Mark(ReportDefinition report, ReportLayout layout, string subreport, Dictionary<string, string>? totalNames, ReadTimeFormulas? reading, ref PrintConditionalFormats.Plan? formats)
    {
        if (!layout.Formulas.Values.Any(PrintScripts.MayNeedOperations)) return;
        bool main = subreport.Length == 0;
        var placed = report.Sections.SelectMany(section => section.Objects.OfType<FieldObject>()
                .Where(o => o.SummaryFunction == null && o.FieldName.StartsWith('@')).Select(o => (Section: section, Name: o.FieldName[1..], o.Bounds)))
            .Concat(InText(report, layout)).Where(p => layout.Formulas.ContainsKey(p.Name)).ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        if (placed.Count == 0) return;

        // A null field ends a formula, unless the formula or the report takes it as zero or an empty text.
        var formulas = layout.Formulas.ToDictionary(p => p.Key, p => p.Value with {
            DefaultValuesForNulls = p.Value.DefaultValuesForNulls || report.ConvertDatabaseNulls }, StringComparer.OrdinalIgnoreCase);
        var names = formulas.Keys.ToArray();
        var checks = Check(names).ToDictionary(p => p.First, p => p.Second, StringComparer.OrdinalIgnoreCase);
        // A condition has no place for a Basic comment or a joined line. The restated formula has none of them.
        var unread = names.Where(name => formulas[name].Basic && checks[name] is { Error: null } check && (check.ZeroDivisor || check.References.Any(r => r.Name.StartsWith('@'))) &&
            (check.ZeroDivision is not { } zero || !ReportEngineFormulas.CanRead(ReportEngineFormulas.Write(NestedFormula().Replace(zero, "False"), layout.Inputs)))).ToArray();
        foreach (string name in unread) formulas[name] = BasicFormulas.ForConverter(formulas[name], layout, name, readsBranches: false);
        foreach (var (name, check) in Check(unread)) checks[name] = check;
        IEnumerable<(string First, FormulaEngine.Check Second)> Check(string[] some) =>
            some.Zip(FormulaEngine.CheckFormulas(some.Select(name => formulas[name]).ToArray(), layout.Inputs?.Types, layout.Functions),
                (name, check) => (name, formulas[name].Basic && check.ZeroDivision is { } zero ? check with { ZeroDivision = BasicFormulas.Part(zero) } : check));
        // The print pass has the value of these when it evaluates the formula that reads them.
        var separated = checks.Where(p => PrintedTotals.Is(layout, p.Key)).Select(p => p.Value).ToArray();
        var used = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var conditions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // Checks for nested divisions are Boolean fields added after the layout was read.
        var booleanFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var numbers = new WholeNumbers(layout);
        PrintFormulaCalls.Plan? calls = null;
        int next = 0;
        foreach (var sites in placed)
        {
            var read = Closure(sites.Key).ToArray();
            // The formula engine reports the others with their row. It has no value for a subreport's parameter, or for a formula that
            // is calculated while the records of this opening are read.
            if (!read.Any(PrintScripts.NeedsPrintContext) && (main || !read.Any(c => c.References.Any(r => r.Name.StartsWith('?'))) && reading?.WaitsForOpening(layout.Formulas[sites.Key], layout) != true) || read.Any(c => c.Identifiers.Any(id => id is "whilereadingrecords" or "beforereadingrecords")) ||
                !read.Any(c => c.ZeroDivisor) || PrintsAfterLayout(sites.Key, read, sites.Any(s => s.Section.Type == SectionType.PageFooter)) || Condition(sites.Key) is not { } condition) continue;
            string marker = Add(sites.Key, "String", $"If {condition} Then \"{(subreport + "@" + sites.Key).Replace("\"", "\"\"", StringComparison.Ordinal)}{Message}\" Else \"\"");
            foreach (var (section, _, bounds) in sites.DistinctBy(s => s.Section))
            {
                var site = new FieldObject { Name = marker, FieldName = "@" + marker, Bounds = new(bounds.Left, bounds.Top, 1, 1), SuppressOverride = true };
                // The box of the formula, or of another object that prints when the formula is hidden.
                var shown = section.Objects.Where(o => (o is FieldObject || o is TextObject text && !string.IsNullOrWhiteSpace(text.Text)) &&
                        o.SuppressOverride != true && !markers.Any(m => m.Marker == o))
                    .OrderBy(o => o is FieldObject { FieldName: var source } && PrintSpecialFields.IsName(source)).ToArray();
                var owner = shown.FirstOrDefault(o => o.Bounds == bounds) ?? shown.FirstOrDefault();
                section.Objects.Add(site);
                markers.Add((section, site, owner));
                (formats ??= new()).MarkRecordErrorValue(site);
            }
        }

        // The formula engine evaluates these on the finished pages, where the page count is known. It reports the division.
        bool PrintsAfterLayout(string name, FormulaEngine.Check[] read, bool inFooter) =>
            read.Any(c => c.Identifiers.Any(id => id is "pagenofm" or "totalpagecount")) ||
            main && read.Any(FormulaDependencies.UsesPage) && (inFooter || read.Any(c => c.Identifiers.Contains("whileprintingrecords") || c.Calls.Any(layout.Functions.ContainsKey))) ||
            (read.Any(FormulaDependencies.UsesRecord) || UsesPrintVariable(name, read)) &&
                !read.Except(separated).Any(c => c.References.Any(r => r.Summary != null || r.Name.StartsWith('#')));

        // Separating a total prepares an input. A variable in a separately placed
        // field, or one assigned before use, need not put this caller in print order.
        bool UsesPrintVariable(string name, FormulaEngine.Check[] read)
        {
            if (!read.Any(c => c.Variables.Count > 0)) return false;
            if (!layout.VariableTotals.Contains(name)) return true;
            // Use the same call boundary as PrintVariables. WhilePrintingRecords
            // alone does not pull the variables of another placed field into this one.
            calls ??= new PrintFormulaCalls(layout, report.Sections.SelectMany(s => s.Objects)
                .Select(PrintFormulaCalls.ValueSource).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase), reading?.Columns)
                .ForPrinting(placed.Select(p => checks[p.Key]));
            var caller = calls.Resolve(checks[name])?.Check ?? checks[name];
            return caller.Variables.Any(v => v.Scope == 0 || !v.Own || caller.Identifiers.Contains("whileprintingrecords"));
        }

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
            if (!checks.TryGetValue(name, out var check) || check.Error != null) return null;
            if (check.ZeroDivision is not { } own)
            {
                // A local assignment or loop cannot be expressed as a separate divisor test.
                // Ask the same call at this placement, inside any guard from the caller.
                if (!check.ZeroDivisor || !check.References.Any(r => r.Summary != null)) return null;
                var field = report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                return conditions[name] = field == null ? null : PrintEngineCalls.DivisionCondition(field.FormulaText);
            }
            bool found = check.ZeroDivisor;
            string text = NestedFormula().Replace(own, match =>
            {
                if (Condition(match.Groups[1].Value) is not { } nested) return "False";
                found = true;
                return "{@" + Add(match.Groups[1].Value, "Boolean", nested) + "}";
            });
            if (!found) return null;
            // The report engine rounds a fractional Case value when the subject is
            // a Count. Give the test the same comparison rules as the formula.
            // Write handles the report's database-column setting separately.
            // Only the formula's own option also converts a missing summary.
            var guard = new ReportFormula(text) { DefaultValuesForNulls = layout.Formulas[name].DefaultValuesForNulls };
            if (!ReportEngineFormulas.Knows(guard, numbers) &&
                PrintEngineCalls.Write(guard, "Boolean", layout, booleanFields: booleanFields) is { } call)
                return conditions[name] = Bound(call);
            // A null is 0 with default values for nulls.
            if (formulas[name].DefaultValuesForNulls && !report.ConvertDatabaseNulls) text = ReportEngineFormulas.WithZeros(text, false, layout.Inputs);
            text = Bound(ReportEngineFormulas.Write(text, layout.Inputs));
            return conditions[name] = ReportEngineFormulas.CanRead(text) ? text : null;
        }

        // Only the layout's original name tells us that a running total is a Count.
        // Use the print alias once the guard has chosen its engine and input types.
        string Bound(string text) => PrintGroupOrders.Bind(report, PrintRunningTotalNames.Rename(text, false, totalNames));

        string Add(string source, string type, string text)
        {
            string name;
            do { name = "RptStudioDivision" + (++next).ToString(CultureInfo.InvariantCulture); } while (!used.Add(name));
            if (type == "Boolean") booleanFields.Add("@" + name);
            var field = new FormulaField { Name = name, ResultType = type, FormulaText = text, DefaultValuesForNulls = formulas[source].DefaultValuesForNulls };
            report.Fields.Add(field);
            fields.Add((report, field));
            return name;
        }
    }

    // The converter lays a band out from everything in it, so a field that looks for a zero would move the others. Once its
    // box is known it leaves the report, and the box goes into the finished layout.
    internal (string Main, Dictionary<string, string> Subreports) Convert(ReportDefinition report, Func<(string Main, Dictionary<string, string> Subreports)> convert, PrintConditionalFormats.Plan? formats)
    {
        if (markers.Count == 0) return convert();
        // The converter makes a section as high as its objects, and it would find that height the next time.
        var heights = report.Sections.Concat(report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().SelectMany(s => s.Report?.Sections ?? []))
            .Distinct().Select(s => (Section: s, s.HeightTwips)).ToArray();
        var found = Boxes(convert(), markers.Select(m => m.Marker.Format.ForeColor!));
        // A band that does not print has no box. In Details, a field beside hidden ones alone would still count as a column.
        foreach (var (section, marker, owner) in markers)
            if (owner != null || section.Type == SectionType.Details || !found[marker.Format.ForeColor!].Any()) section.Objects.Remove(marker);
        var held = markers.Where(m => m.Owner != null && found[m.Marker.Format.ForeColor!].Any()).ToArray();
        foreach (var (_, _, owner) in held) formats!.Target(owner!);
        var result = Again();
        var owners = Boxes(result, held.Select(m => m.Owner!.Format.ForeColor!));
        // The converter can show no box for an owner. The field takes its place in the band again, but not in Details.
        var lost = held.Where(m => found[m.Marker.Format.ForeColor!].Any(b => !owners[m.Owner!.Format.ForeColor!].Any(o => o.Report == b.Report))).ToArray();
        if (lost.Length > 0)
        {
            foreach (var (section, marker, _) in lost.Where(m => m.Section.Type != SectionType.Details)) section.Objects.Add(marker);
            held = held.Except(lost).ToArray();
            result = Again();
            owners = Boxes(result, held.Select(m => m.Owner!.Format.ForeColor!));
        }
        foreach (var (section, marker, owner) in held)
            // A band has a copy of its boxes for a report without records.
            foreach (var part in found[marker.Format.ForeColor!].GroupBy(b => (b.Report, Empty: IsCopy(b.Box))))
            {
                var all = owners[owner!.Format.ForeColor!].Where(o => o.Report == part.Key.Report).Select(o => o.Box).ToArray();
                var places = all.Where(b => IsCopy(b) == part.Key.Empty).ToArray();
                if (places.Length == 0) places = all;
                var boxes = part.Select(b => b.Box).ToArray();
                for (int n = 0; n < boxes.Length; n++) Put(boxes[n], places[n * places.Length / boxes.Length], section.Type == SectionType.PageFooter);
            }
        var changed = owners.SelectMany(o => o).DistinctBy(o => o.Report).ToDictionary(o => o.Report, o => o.Box.Document!.ToString(SaveOptions.DisableFormatting));
        return (changed.GetValueOrDefault("", result.Main), result.Subreports.ToDictionary(p => p.Key, p => changed.GetValueOrDefault(p.Key, p.Value), StringComparer.Ordinal));

        (string Main, Dictionary<string, string> Subreports) Again()
        {
            foreach (var (section, height) in heights) section.HeightTwips = height;
            return convert();
        }

        static bool IsCopy(XElement box) => ((string?)box.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true;
    }

    internal const string Held = "RptStudioDivision";

    // The box stands as deep as it did, so what hides or holds one object alone does not hide it. The cell of a table has room
    // for one box, which then keeps it until the formats are written. So does one alone in its frame, which gives the height of
    // a repeated header (see GroupDrawingPrint), and one in a page footer: a page that another record ends takes the values of
    // its own footer from the boxes that print (see PrintPageFooterRecords).
    private static void Put(XElement box, XElement owner, bool footer)
    {
        var ns = owner.Name.Namespace;
        var item = owner;
        for (int extra = owner.Ancestors().Count() - box.Ancestors().Count(); extra > 0 && item.Parent != null; extra--) item = item.Parent;
        box = new(box);
        if (item.Parent?.Name != ns + "ReportItems" || item.Parent.Parent?.Name == ns + "TableCell" ||
            footer || item == owner && item.Parent.Elements().Count() == 1)
        {
            owner.Add(new XElement(ns + Held, box));
            return;
        }
        foreach (string side in new[] { "Top", "Left" })
            if (box.Element(ns + side) == null) box.SetElementValue(ns + side, (string?)item.Element(ns + side) ?? "0pt");
        foreach (string size in new[] { "Width", "Height" })
            if (box.Element(ns + size) == null) box.SetElementValue(ns + size, "0.05pt");
        item.AddAfterSelf(box);
    }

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
