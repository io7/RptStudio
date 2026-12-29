using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// The engine compiles each subreport while it parses the report that places it. A subreport that
// does not compile (an error above severity 4) is dropped without stopping the parse, and printing
// it then dereferences the missing definition: a NullReferenceException in Subreport.RunPage. Every
// calculated field of a dataset compiles, used or not, so one formula the engine cannot compile
// takes the whole subreport down. SP40 prints such a subreport and does not evaluate a formula that
// nothing prints, so the calculated fields nothing names are left out of a subreport that does not
// compile. A subreport that still does not compile fails, where it prints, with an error that names
// it and the formula, as SP40 names the formula it cannot evaluate.
internal sealed partial class SubreportCompilation
{
    // Subreport.GetReport keeps a subreport whose worst error has at most this severity.
    private const int CompiledSeverity = 4;

    internal sealed record Failure(string Name, string? Field, string? Expression, string? Reason);

    private readonly List<Failure> _failures = [];

    // The placed subreports, by the name of their RDL file.
    internal IReadOnlyDictionary<string, SubreportObject> Placements { get; set; } = new Dictionary<string, SubreportObject>();

    // The placed subreports of a report, by the name of their RDL file, at every depth.
    internal static Dictionary<string, SubreportObject> PlacementsOf(Majorsilence.Crystal.Model.ReportDefinition report)
    {
        var placements = new Dictionary<string, SubreportObject>(StringComparer.Ordinal);
        Visit(report, "Report");
        return placements;

        void Visit(Majorsilence.Crystal.Model.ReportDefinition parent, string scope)
        {
            foreach (var placement in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>().Where(s => s.Report != null))
            {
                string name = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
                if (placements.TryAdd(name, placement)) Visit(placement.Report!, name);
            }
        }
    }

    internal async Task<Report> ParseAsync(string rdl, string folder, IEnumerable<string> subreports)
    {
        _failures.Clear();
        return await ParseAsync(rdl, folder, subreports, _failures);
    }

    // The error to raise instead of a NullReferenceException once the report places a subreport the
    // engine could not compile; null for any other exception. Rendering throws it from
    // Subreport.RunPage. Building pages logs that exception instead and leaves the report without a
    // definition, so the next use of the report throws it.
    internal InvalidDataException? Explain(Exception exception)
    {
        var stopped = exception as SubreportMessages.Stopped;
        // A missing definition is the only reason for this error.
        if (_failures.Count == 0 || exception is not NullReferenceException && stopped?.Message != new NullReferenceException().Message)
            return stopped == null ? null : new InvalidDataException(SubreportMessages.Prefix(Placements.GetValueOrDefault(stopped.Stem ?? "")) +
                "The print engine stopped before the end of the report. " + stopped.Message, exception);
        var failure = _failures[0];
        var placement = Placements.GetValueOrDefault(failure.Name);
        string subreport = placement == null ? failure.Name : SubreportMessages.Name(placement);
        string? formula = placement?.Report?.Fields.OfType<FormulaField>()
            .FirstOrDefault(f => failure.Field != null && (PrintFieldNames.Own(placement.Report, "@" + f.Name) ?? RdlConverter.SubreportRdlName("", f.Name)) == failure.Field)?.Name;
        string what = formula != null ? $"its formula @{formula}" : failure.Field != null ? $"its field {failure.Field}"
            : failure.Expression != null ? $"the expression {Excerpt(failure.Expression)}" : "it";
        string reason = failure.Reason is { Length: > 0 } text ? " " + text : "";
        return new InvalidDataException($"Subreport {subreport} cannot be printed: the print engine cannot compile {what}.{reason}", exception);
    }

    // Parse a report whose subreports are the named RDL files in the folder. When the engine reports
    // errors, each of those subreports that it cannot compile loses the calculated fields that
    // nothing in it names, and the report is parsed again. The subreports that still do not compile
    // go to failures.
    internal static async Task<Report> ParseAsync(string rdl, string folder, IEnumerable<string> subreports, ICollection<Failure>? failures)
    {
        var report = await Parse(rdl, folder);
        if (report.ErrorMaxSeverity <= CompiledSeverity) return report;
        bool rewritten = false;
        foreach (string name in subreports)
        {
            string path = Path.Combine(folder, name + ".rdl");
            if (!File.Exists(path)) continue;
            string child = await File.ReadAllTextAsync(path);
            var compiled = await Parse(child, folder);
            if (compiled.ErrorMaxSeverity > CompiledSeverity && WithoutUnusedFields(child) is var pruned && pruned != child)
            {
                await File.WriteAllTextAsync(path, ForEngine(pruned));
                rewritten = true;
                compiled.Dispose();
                compiled = await Parse(child = pruned, folder);
            }
            using (compiled)
                if (compiled.ErrorMaxSeverity > CompiledSeverity) failures?.Add(Describe(name, child, compiled.ErrorItems));
        }
        if (!rewritten) return report;
        report.Dispose();
        return await Parse(rdl, folder);
    }

    // The RDL without the calculated fields that nothing else in it names. The engine evaluates a
    // field only where an expression names it (Fields!Name.Value), so a field whose name appears
    // nowhere else is never evaluated. Any other mention of the name keeps the field.
    internal static string WithoutUnusedFields(string rdl)
    {
        var xml = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = xml.Name.Namespace;
        bool changed = false;
        for (bool removed = true; removed;)
        {
            removed = false;
            var mentions = Mentions(xml);
            foreach (var field in xml.Elements(ns + "DataSets").Elements(ns + "DataSet").Elements(ns + "Fields")
                .Elements(ns + "Field").Where(f => f.Element(ns + "Value") != null).ToList())
            {
                if ((string?)field.Attribute("Name") is not { } name || !FieldName().IsMatch(name)) continue;
                if (mentions.GetValueOrDefault(name) > Mentions(field).GetValueOrDefault(name)) continue;
                field.Remove();
                removed = changed = true;
            }
        }
        return changed ? xml.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // The first error above the compiled severity: the expression it quotes, the calculated field
    // that holds the expression, and the engine's reason.
    // "Severity: 8 - Expression '=...' failed to parse: Function CDateTime is not known."
    private static Failure Describe(string name, string rdl, IList? errors)
    {
        const string opening = "Expression '", parseFailure = "' failed to parse: ";
        foreach (object? item in errors ?? Array.Empty<object>())
        {
            var match = Severity().Match(item?.ToString() ?? "");
            if (!match.Success || int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) <= CompiledSeverity) continue;
            string text = match.Groups[2].Value;
            int at = text.LastIndexOf(parseFailure, StringComparison.Ordinal);
            if (!text.StartsWith(opening, StringComparison.Ordinal) || at < opening.Length) return new(name, null, null, text);
            string expression = text[opening.Length..at];
            var xml = XElement.Parse(rdl);
            XNamespace ns = xml.Name.Namespace;
            string? field = xml.Descendants(ns + "Field").FirstOrDefault(f => (string?)f.Element(ns + "Value") == expression)?.Attribute("Name")?.Value;
            return new(name, field, expression, text[(at + parseFailure.Length)..]);
        }
        return new(name, null, null, null);
    }

    /// <summary>Why the engine cannot compile a report without subreports, or null when it can.</summary>
    internal static string? Problem(string rdl)
    {
        using var report = Parse(rdl, "").GetAwaiter().GetResult();
        return report.ErrorMaxSeverity > CompiledSeverity ? Describe("", rdl, report.ErrorItems).Reason ?? "The print engine cannot compile it." : null;
    }

    private static string Excerpt(string expression) => expression.Length <= 120 ? expression : expression[..117] + "...";

    // The XML writer uses the host's line endings. The engine keeps both characters of a Windows
    // line break inside a quoted expression, changing Len and character positions on that host.
    internal static string ForEngine(string rdl) => rdl.Replace("\r\n", "\n", StringComparison.Ordinal);

    internal static Task<Report> Parse(string rdl, string folder = "") =>
        new RDLParser(ForEngine(rdl)) { Folder = folder, SkipDatabaseSchemaValidation = true }.Parse();

    private static Dictionary<string, int> Mentions(XElement root)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var texts = root.DescendantNodesAndSelf().OfType<XText>().Select(t => t.Value)
            .Concat(root.DescendantsAndSelf().Attributes().Select(a => a.Value));
        foreach (string text in texts)
            foreach (Match word in Word().Matches(text))
                counts[word.Value] = counts.GetValueOrDefault(word.Value) + 1;
        return counts;
    }

    [GeneratedRegex(@"\w+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"\A\w+\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();

    [GeneratedRegex(@"\ASeverity: (\d+) - (.*)\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Severity();
}
