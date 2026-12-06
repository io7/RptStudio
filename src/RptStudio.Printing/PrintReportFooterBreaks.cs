using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal sealed class PrintReportFooterBreaks : IDisposable
{
    private readonly Dictionary<ReportDefinition, Dictionary<string, Section>> bands = [];
    private readonly Dictionary<Section, string> blankVisibility = [];
    private readonly HashSet<ReportDefinition> affected = [];
    private readonly List<(Section Band, TextObject Marker)> markers = [];

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BlankSectionHidden")]
    private static extern string? BlankHidden(RdlConverter converter, Section section, ReportDefinition report);

    internal PrintReportFooterBreaks(ReportDefinition report)
    {
        var visited = new HashSet<ReportDefinition>();
        void Visit(ReportDefinition definition)
        {
            if (!visited.Add(definition)) return;
            var footers = definition.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray();
            if (footers.Any(s => s.NewPageBefore || s.NewPageBeforeFormula != null))
            {
                // The converter joins plain captions and drops blank footers. A field reference
                // routes each section through its positioned table row, in its original order.
                var objects = definition.Sections.SelectMany(s => s.Objects);
                var taken = objects.Select(o => RdlConverter.SubreportRdlName("", o.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var names = bands[definition] = [];
                int next = 0;
                foreach (var footer in footers)
                {
                    string name;
                    do { name = "RptStudioFooter" + ++next; } while (!taken.Add(name));
                    // Preserve the real fields' blank visibility before adding the marker.
                    if (footer.SuppressBlank && BlankHidden(new RdlConverter(), footer, definition) is { } hidden)
                        blankVisibility.Add(footer, hidden);
                    var marker = new TextObject { Name = name, Text = "{PageNumber}", Bounds = new(0, 0, 1, 1) };
                    footer.Objects.Add(marker);
                    names.Add(name, footer);
                    markers.Add((footer, marker));
                }
                affected.Add(definition);
            }
            foreach (var placement in definition.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                if (placement.OnDemand || placement.Report is not { } child) continue;
                Visit(child);
                if (affected.Contains(child)) affected.Add(definition);
            }
        }
        Visit(report);
    }

    internal bool Affects(ReportDefinition report) => affected.Contains(report);

    internal bool Rewrite(ReportDefinition report, XElement table, string scope, ReportLayout? layout, Func<string, bool, XElement> boundary, Func<string> name, Dictionary<int, string> groupEnds)
    {
        if (!Affects(report)) return false;
        XNamespace ns = table.Name.Namespace;
        var collapsed = layout?.Sections.Where(s => s.CollapsedBlankFooter).Select(s => report.Sections[s.FileIndex]).ToHashSet();
        bool changed = false;
        if (bands.TryGetValue(report, out var sections))
        {
            // A group break belongs to the grouping and can run even if its own footer
            // is hidden. Some last-record predicates become a break before the *next*
            // group: that emitted boundary does not run after the final group.
            foreach (var group in table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup") ?? [])
            {
                var grouping = group.Element(ns + "Grouping");
                if ((bool?)grouping?.Element(ns + "PageBreakAtEnd") != true ||
                    (string?)grouping?.Attribute("Name") is not { } groupName || !groupName.StartsWith("Group", StringComparison.Ordinal) ||
                    !int.TryParse(groupName.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out int number)) continue;
                groupEnds.TryAdd(number - 1, grouping.Element(ns + "PageBreakCondition")?.Value.TrimStart('=') ?? "True");
            }
            var order = NativeShapeModel.PrintOrder(report).Where(s => s.Type is not (SectionType.PageHeader or SectionType.PageFooter)
                && (!s.Suppress || s.SuppressFormula != null || collapsed?.Contains(s) == true ||
                    s.Type == SectionType.GroupFooter && groupEnds.ContainsKey(s.GroupLevel))).ToList();
            foreach (var box in table.Descendants(ns + "Textbox").Where(t => sections.ContainsKey((string?)t.Attribute("Name") ?? "")).ToArray())
            {
                var band = sections[(string)box.Attribute("Name")!];
                var row = box.Ancestors(ns + "TableRow").First();
                var holder = box.Parent!;
                holder.Parent?.Element(ns + "PageBreakAtStart")?.Remove();
                if (holder.Elements().Count() == 1) box.SetElementValue(ns + "Value", "");
                else box.Remove();
                if (blankVisibility.TryGetValue(band, out var hidden) && row.Element(ns + "Visibility") == null)
                    row.Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden", hidden)));
                changed = true;
                if (PageBreak(band, false) is not { } condition) continue;
                int index = order.IndexOf(band);
                // The converter emits detail/group after-breaks when those records exist.
                // A report footer's default New Page After does not emit a break.
                if (index > 0 && order[index - 1] is { Type: not SectionType.ReportFooter } previousBand
                    && (previousBand.Type == SectionType.GroupFooter ? groupEnds.GetValueOrDefault(previousBand.GroupLevel)
                        : PageBreak(previousBand, true)) is { } previous)
                {
                    if (previousBand.Type is SectionType.GroupFooter or SectionType.Details &&
                        table.Element(ns + "DataSetName") is { } data)
                        previous = $"CountRows(\"{data.Value}\") > 0 AndAlso ({previous})";
                    condition = $"({condition}) AndAlso Not ({previous})";
                }
                row.AddBeforeSelf(boundary(condition, true));
                // A collapsed band still opens the new page. Retain it when this is
                // the last section and the renderer would discard its empty final page.
                if (collapsed?.Contains(band) == true || hidden != null)
                {
                    string blank = hidden == null ? condition : $"({condition}) AndAlso ({hidden.TrimStart('=')})";
                    row.AddBeforeSelf(boundary(blank, false));
                }
            }
        }

        var splitting = SplittingChildren(report, scope, layout);
        if (splitting.Count == 0) return changed;
        return PositionChildren(table, splitting, boundary, name) || changed;

        string? PageBreak(Section band, bool after)
        {
            string? formula = after ? band.NewPageAfterFormula : band.NewPageBeforeFormula;
            var condition = PrintSectionPageBreaks.Condition(null, formula, after ? "SectionNewPageAfter" : "SectionNewPageBefore", report)?.TrimStart('=');
            if (condition == null && (formula != null || !(after ? band.NewPageAfter : band.NewPageBefore))) return null;
            var hidden = PrintSectionPageBreaks.Condition(null, band.SuppressFormula, "SectionSuppress", report)?.TrimStart('=');
            if (hidden == null && band.Suppress && collapsed?.Contains(band) != true) return null;
            condition ??= "True";
            return hidden == null ? condition : $"({condition}) AndAlso Not ({hidden})";
        }
    }

    private Dictionary<string, bool?> SplittingChildren(ReportDefinition report, string scope, ReportLayout? layout)
    {
        var splitting = new Dictionary<string, bool?>(StringComparer.Ordinal);
        for (int i = 0; i < report.Sections.Count; i++)
        {
            var design = layout?.Sections.FirstOrDefault(section => section.FileIndex == i)?.Objects.Where(o => o.Kind == "Subreport").ToArray();
            var placements = report.Sections[i].Objects.OfType<SubreportObject>().ToArray();
            for (int j = 0; j < placements.Length; j++)
            {
                var placement = placements[j];
                if (placement.OnDemand || placement.Report == null || !Affects(placement.Report)) continue;
                string stem = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
                splitting[stem] = design?.ElementAtOrDefault(j) is { FormatIndex: not null } item ? item.KeepObjectTogether : null;
            }
        }
        return splitting;
    }

    private static bool PositionChildren(XElement table, Dictionary<string, bool?> splitting, Func<string, bool, XElement> boundary, Func<string> name)
    {
        XNamespace ns = table.Name.Namespace;
        bool changed = false;
        bool keptDetail = false;
        var childBands = table.Descendants(ns + "Subreport").Where(s => splitting.ContainsKey((string?)s.Element(ns + "ReportName") ?? ""))
            .GroupBy(sub => sub.Ancestors(ns + "Rectangle").LastOrDefault(r => r.Parent?.Parent?.Name == ns + "TableCell"));
        foreach (var placements in childBands.ToArray())
        {
            var band = placements.Key;
            if (band?.Element(ns + "ReportItems") is not { } items) continue;
            bool keep = placements.Any(sub => splitting[(string)sub.Element(ns + "ReportName")!] ?? (bool?)band.Element(ns + "KeepTogether") == true);
            // A child report's own Keep Object Together flag controls how the parent
            // places its initial page, independently of the containing section's flag.
            band.SetElementValue(ns + "KeepTogether", keep);
            changed = true;
            if (keep && band.Ancestors(ns + "TableRow").First().Parent?.Parent?.Name == ns + "Details") keptDetail = true;
            foreach (var sub in placements) PositionNeighbours(items, sub, name);
        }
        var header = table.Parent?.Elements(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "TableReportHeader");
        if (keptDetail && header?.Element(ns + "Header")?.Element(ns + "TableRows") is { } headerRows)
        {
            // The renderer discounts all prior items when it finishes repeating its page
            // headings. Count the authored report header for the first kept detail, so a
            // split child moves the detail to the next page without discarding that header.
            string occupied = "False";
            foreach (var row in headerRows.Elements(ns + "TableRow"))
            {
                string hidden = row.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=') ?? "False";
                bool breaks = row.Descendants(ns + "PageBreakAtEnd").Any(e => (bool)e);
                occupied = $"IIf(({hidden}), ({occupied}), {(breaks ? "False" : "True")})";
            }
            table.Element(ns + "Details")?.Element(ns + "TableRows")?.AddFirst(boundary($"RowNumber(Nothing) = 1 AndAlso ({occupied})", false));
            changed = true;
        }
        return changed;
    }

    private static void PositionNeighbours(XElement items, XElement sub, Func<string> name)
    {
        XNamespace ns = items.Name.Namespace;
        var room = sub.AncestorsAndSelf().First(r => r.Parent == items);
        double left = Size(room, "Left"), right = left + Size(room, "Width");
        double top = Size(room, "Top"), bottom = top + Size(room, "Height");
        // RDL lays out items top-to-bottom. A child that spans pages would take a
        // slightly lower neighbouring field with it to its last page. Place the
        // neighbours first, keeping their original offsets within the Crystal band.
        var beside = items.Elements().Where(o => o.Name == ns + "Textbox" || o.Name == ns + "Image")
            .Where(o => Size(o, "Top") >= top && Size(o, "Top") < bottom &&
                (Size(o, "Left") >= right || Size(o, "Left") + Size(o, "Width") <= left)).ToArray();
        if (beside.Length == 0) return;
        var group = new XElement(ns + "Rectangle", new XAttribute("Name", name()),
            new XElement(ns + "Top", "0pt"), new XElement(ns + "Left", "0pt"),
            new XElement(ns + "Width", Points(beside.Max(o => Size(o, "Left") + Size(o, "Width")))),
            new XElement(ns + "Height", Points(beside.Max(o => Size(o, "Top") + Size(o, "Height")))));
        foreach (var obj in beside) obj.Remove();
        group.Add(new XElement(ns + "ReportItems", beside));
        items.AddFirst(group);

        double Size(XElement item, string key) => (string?)item.Element(ns + key) is { Length: > 2 } value
            && double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var points) ? points : 0;
        static string Points(double size) => FormattableString.Invariant($"{size:0.###}pt");
    }

    public void Dispose()
    {
        foreach (var (band, marker) in markers) band.Objects.Remove(marker);
    }
}
