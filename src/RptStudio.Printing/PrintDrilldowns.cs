using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

public sealed record SubreportTarget(int Section, int Placement, Dictionary<string, string?> Parameters)
{
    public long? StartedAtUnixSeconds { get; init; }
}
public sealed record SubreportLink(int Page, float X, float Y, float Width, float Height, string Caption, SubreportTarget Target);

// A bookmark is evaluated on the actual paginated row. Removing it before PDF export
// keeps the interactive viewer's parameters and navigation out of the printed document.
internal sealed class PrintDrilldowns
{
    private sealed record Site(Section Section, int Index, SubreportObject Original, int SectionIndex,
        int Placement, LayoutObject Design, string Name, Dictionary<string, string> Parameters);
    private readonly string prefix = "RptStudioDrill" + Guid.NewGuid().ToString("N");
    private readonly List<Site> sites = [];
    internal sealed record TabField(string Field, string Cell, int Section);
    internal List<TabField> TabFields { get; } = [];
    internal Dictionary<PageItem, string> CalculatedCaptions { get; } = new(ReferenceEqualityComparer.Instance);

    internal bool UsesCaption(PageItem cell, string field)
    {
        if (cell.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) return false;
        var tag = cell.Bookmark.AsSpan(prefix.Length);
        int end = tag.IndexOf('|');
        return end > 0 && int.TryParse(tag[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int id) && (uint)id < sites.Count &&
            string.Equals(sites[id].Design.PreviewTabCaptionField, "@" + field.TrimStart('@'), StringComparison.OrdinalIgnoreCase);
    }

    // Reuse the pinned converter's binding rules, including named, inherited and formula links.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SubreportParameterBindings")]
    private static extern List<(string ChildParam, string ParentExpr)> Bindings(RdlConverter? converter, SubreportObject sub, ReportDefinition report);

    internal static PrintDrilldowns? Mark(ReportDefinition report, ReportLayout? layout, ref string rdl)
    {
        if (layout == null || !report.Sections.Any(s => s.Objects.Any(o => o is SubreportObject { OnDemand: true, Report: not null }))) return null;
        var plan = new PrintDrilldowns();
        for (int s = 0; s < report.Sections.Count; s++)
        {
            var section = report.Sections[s];
            var objects = layout.Sections.FirstOrDefault(b => b.FileIndex == s)?.Objects.Where(o => o.Kind == "Subreport").ToArray() ?? [];
            int ordinal = -1;
            for (int i = 0; i < section.Objects.Count; i++)
            {
                if (section.Objects[i] is not SubreportObject sub) continue;
                ordinal++;
                if (!sub.OnDemand || sub.Report == null || ordinal >= objects.Length || objects[ordinal].SubreportId == null) continue;
                var design = objects[ordinal];
                var fields = sub.Report.Fields.OfType<ParameterField>().ToDictionary(RdlConverter.ParameterRdlName, StringComparer.OrdinalIgnoreCase);
                var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (key, expression) in PrintFieldNames.Convert(report, () => Bindings(null, sub, report)))
                    if (fields.TryGetValue(key, out var field) && !sub.ParameterValueOverrides.ContainsKey(field.Name))
                    {
                        string value = expression.TrimStart('=');
                        if (field.DataType is "Date" or "DateTime" or "Time") value = $"Format({value}, \"yyyy-MM-ddTHH':'mm':'ss\")";
                        bindings[field.Name] = value;
                    }
                plan.sites.Add(new(section, i, sub, s, ordinal, design, design.Text, bindings));
            }
        }
        if (plan.sites.Count == 0) return null;

        // A detail-table cell can have an anonymous name. Locate it with a second conversion
        // of the same layout so duplicate captions and multiple placements stay independent.
        XDocument probe;
        try
        {
            for (int i = 0; i < plan.sites.Count; i++)
            {
                var site = plan.sites[i];
                var sub = site.Original;
                var marker = new SubreportObject { Name = sub.Name, SubreportName = sub.SubreportName, ReportName = plan.Tag(i),
                    Report = sub.Report, SubdocumentIndex = sub.SubdocumentIndex, OnDemand = true, SuppressBlank = sub.SuppressBlank,
                    Bounds = sub.Bounds, Format = sub.Format, SuppressFormula = sub.SuppressFormula, SuppressOverride = sub.SuppressOverride };
                foreach (var pair in sub.Links) marker.Links.Add(pair.Key, pair.Value);
                foreach (var pair in sub.ParameterValueOverrides) marker.ParameterValueOverrides.Add(pair.Key, pair.Value);
                site.Section.Objects[site.Index] = marker;
            }
            probe = XDocument.Parse(PrintFieldNames.ConvertReport(report, () => new RdlConverter { OmitConnections = true }.Convert(report, "Report_")));
        }
        finally
        {
            foreach (var site in plan.sites) site.Section.Objects[site.Index] = site.Original;
        }
        var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = document.Root!.Name.Namespace;
        var byName = document.Descendants(ns + "Textbox").ToLookup(b => (string?)b.Attribute("Name"));
        var tagged = probe.Descendants(ns + "Textbox").ToLookup(b => b.Element(ns + "Value")?.Value);
        for (int i = 0; i < plan.sites.Count; i++)
        {
            var site = plan.sites[i];
            string title = site.Design.PreviewTabCaptionField is string field
                ? FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = PrintFieldNames.Text(report, "{" + field + "}") }).TrimStart('=')
                : "\"" + site.Name.Replace("\"", "\"\"") + "\"";
            string bookmark = "=\"" + plan.Tag(i) + "|\"" + Encoded(title);
            foreach (string value in site.Parameters.Values) bookmark += Encoded(value);
            foreach (var hit in tagged[plan.Tag(i)].SelectMany(b => byName[(string?)b.Attribute("Name")]))
            {
                if (hit.Element(ns + "Bookmark") != null) continue;
                hit.Add(new XElement(ns + "Bookmark", bookmark));
                if ((string?)hit.Attribute("Name") is string name && !name.EndsWith("_NoRows", StringComparison.Ordinal) &&
                    site.Design.PreviewTabCaptionField is string tab && !tab.Equals(site.Original.OnDemandCaptionFormula, StringComparison.OrdinalIgnoreCase))
                    plan.TabFields.Add(new(tab, name, site.SectionIndex));
            }
        }
        rdl = document.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    private string Tag(int index) => prefix + index.ToString(CultureInfo.InvariantCulture);
    private static string Encoded(string expr) => $" & IIf(IsNothing({expr}), \"-1:\", CStr(Len(CStr({expr}))) & \":\" & CStr({expr}))";

    internal IReadOnlyList<SubreportLink> Read(Pages pages, DateTime startedAt)
    {
        long startedAtUnixSeconds = new DateTimeOffset(startedAt).ToUnixTimeSeconds();
        var result = new List<SubreportLink>();
        for (int page = 0; page < pages.Count; page++)
            foreach (PageItem cell in pages[page])
            {
                if (cell.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                var tag = cell.Bookmark.AsSpan(prefix.Length);
                cell.Bookmark = null!;
                int end = tag.IndexOf('|');
                if (end < 0 || !int.TryParse(tag[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int id) || (uint)id >= sites.Count) continue;
                tag = tag[(end + 1)..];
                var site = sites[id];
                string? renderedTitle = Next(ref tag);
                string caption = CalculatedCaptions.GetValueOrDefault(cell) ?? renderedTitle ?? site.Name;
                var values = new Dictionary<string, string?>();
                foreach (string key in site.Parameters.Keys) values.Add(key, Next(ref tag));
                if (cell.W <= 0 || cell.H <= 0 || pages.PageWidth <= 0 || pages.PageHeight <= 0) continue;
                result.Add(new(page + 1, cell.X / pages.PageWidth, cell.Y / pages.PageHeight, cell.W / pages.PageWidth,
                    cell.H / pages.PageHeight, caption, new(site.SectionIndex, site.Placement, values) { StartedAtUnixSeconds = startedAtUnixSeconds }));
            }
        return result;
    }

    private static string? Next(ref ReadOnlySpan<char> value)
    {
        int colon = value.IndexOf(':');
        if (colon < 1 || !int.TryParse(value[..colon], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) || n < -1 || n > value.Length - colon - 1)
            throw new InvalidDataException("The renderer returned an invalid subreport link.");
        value = value[(colon + 1)..];
        if (n == -1) return null;
        string s = value[..n].ToString();
        value = value[n..];
        return s;
    }
}
