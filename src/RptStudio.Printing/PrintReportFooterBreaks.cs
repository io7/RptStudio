using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal sealed class PrintReportFooterBreaks : IDisposable
{
    /// <summary>The start of the field that is true on the last record that prints. The number of those records follows.</summary>
    internal const string IsLastRecord = "=RowNumber(Nothing) = ";

    private readonly Dictionary<ReportDefinition, Dictionary<string, Section>> bands = [];
    private readonly Dictionary<Section, string> blankVisibility = [];
    private readonly HashSet<ReportDefinition> splittingReports = [];
    private readonly HashSet<ReportDefinition> recordPages = [];
    private readonly List<(Section Band, TextObject Marker)> markers = [];

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "BlankSectionHidden")]
    private static extern string? BlankHidden(RdlConverter converter, Section section, ReportDefinition report);

    internal PrintReportFooterBreaks(ReportDefinition report, Func<ReportDefinition, ReportLayout?> layoutFor)
    {
        recordPages.Add(report);
        var visited = new HashSet<ReportDefinition>();
        void Visit(ReportDefinition definition, bool canExtend, bool linked = false)
        {
            if (!visited.Add(definition)) return;
            var layout = layoutFor(definition);
            var footers = definition.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray();
            bool breaks = footers.Any(s => s.NewPageBefore || s.NewPageBeforeFormula != null);
            if (breaks || definition != report && HasFormerPageFooterContent(definition, layout, footers, linked))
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
                    if (footer.SuppressBlank && PrintFieldNames.Convert(definition, () => BlankHidden(new RdlConverter(), footer, definition)) is { } hidden)
                        blankVisibility.Add(footer, hidden);
                    var marker = new TextObject { Name = name, Text = "{PageNumber}", Bounds = new(0, 0, 1, 1) };
                    footer.Objects.Add(marker);
                    names.Add(name, footer);
                    markers.Add((footer, marker));
                }
                if (breaks) splittingReports.Add(definition);
            }
            foreach (var (placement, child, design) in Placements(definition, layout))
            {
                bool childCanExtend = canExtend && design?.SubreportFormat?.CanGrow == true;
                if (childCanExtend &&
                    PrintVisibleRecords.GroupedLimit(child, PrintSectionPageBreaks.DetailBands(child)) > 0)
                {
                    // A fixed child clips its later pages inside the parent frame. A growing
                    // placement can move following objects and open physical pages.
                    recordPages.Add(child);
                    splittingReports.Add(child);
                }
                Visit(child, childCanExtend, placement.Links.Count == 1);
                if (splittingReports.Contains(child)) splittingReports.Add(definition);
            }
        }
        Visit(report, true);
    }

    // A child's former page footer is its second report footer. The converter takes
    // plain text from the first one only. Give both their own rows in the child's
    // detail table, even when the first is empty, without splitting the parent.
    private static bool HasFormerPageFooterContent(ReportDefinition child, ReportLayout? layout, Section[] footers, bool linked)
    {
        if (footers.Length != 2 || footers[1].Objects.Count == 0) return false;
        // A suppression formula deferred to print time has already left the model.
        // Check the saved layout as well so conditional footers keep their old path.
        if (layout?.Sections.Any(s => child.Sections.ElementAtOrDefault(s.FileIndex)?.Type == SectionType.ReportFooter &&
            (s.Suppressed || s.SuppressFormula != null || s.StoredFormatRules?.Any(r => r.Property == "SectionSuppress") == true ||
             s.Objects.Any(o => o.Suppressed || o.SuppressFormula != null || o.StoredSuppression != null))) == true) return false;
        return footers.All(s => s.HeightTwips > 0 && !s.Suppress && s.SuppressFormula == null && !s.SuppressBlank &&
                !s.Underlay && !s.PrintAtBottomOfPage) &&
            (footers.All(s => s.Objects.All(PlainCaption)) || linked && HasFooterRules(child, footers)) &&
            child.Fields.OfType<DatabaseField>().Any() &&
            child.Sections.Any(s => s.Type == SectionType.Details && s.Objects.Count > 0);
    }

    private static bool PlainCaption(ReportObject o) =>
        o is TextObject { SuppressOverride: not true, SuppressFormula: null } t && !t.Text.Contains('{');

    // SP40 SapSubFooters prints one fixed horizontal line in each child footer.
    internal static bool HasFooterRules(ReportDefinition child, Section[] footers) =>
        footers.Length == 2 && child.Groups.Count == 1 && PrintVisibleRecords.GroupedLimit(child, PrintSectionPageBreaks.DetailBands(child)) > 0
        && footers.All(s => s.Objects.Where(o => !PlainCaption(o)).ToArray() is
            [LineObject { EndSection: null, Bounds.Width: > 0, Bounds.Height: 0, SuppressOverride: not true,
                SuppressFormula: null, ExtendToBottomOfSection: false } line]
            && !NativeShapeModel.HasNoStrokeInSap(line));

    internal bool CountsRecords(ReportDefinition report) => recordPages.Contains(report);
    internal bool Affects(ReportDefinition report) => splittingReports.Contains(report) || bands.ContainsKey(report);

    internal bool Rewrite(ReportDefinition report, XElement table, string scope, ReportLayout? layout, Func<string, bool, XElement> boundary,
        Func<string> name, Dictionary<int, string> groupEnds, bool firstDetailStartsPage, out bool placedBelow, out bool leadingBreak)
    {
        leadingBreak = false;
        placedBelow = false;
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
            int first = order.FindIndex(s => s.Type == SectionType.ReportFooter);
            // Display strings, decoration rules and print-time variables bind after
            // this pass. Their empty placeholders must print so those passes can
            // supply the final content. Keep the original grouping with the last row.
            int lastBreak = order.FindLastIndex(s => s.Type == SectionType.ReportFooter && (s.NewPageBefore || s.NewPageBeforeFormula != null));
            bool keepFooters = scope == "Report" && report.Groups.Count == 0 && lastBreak > first &&
                order.Take(lastBreak).Any(s => s.Type == SectionType.ReportFooter && NeedsPrintedValues(report, layout, s));
            var hiddenFooters = new List<string>();
            var spacers = new List<XElement>();
            foreach (var box in table.Descendants(ns + "Textbox").Where(t => sections.ContainsKey((string?)t.Attribute("Name") ?? "")).ToArray())
            {
                var band = sections[(string)box.Attribute("Name")!];
                var row = box.Ancestors(ns + "TableRow").First();
                var holder = box.Parent!;
                holder.Parent?.Element(ns + "PageBreakAtStart")?.Remove();
                if (holder.Elements().Count() == 1) box.SetElementValue(ns + "Value", "");
                else box.Remove();
                var predicate = PageBreak(band, false);
                int index = order.IndexOf(band);
                bool canLead = first >= 0 && index == first + hiddenFooters.Count;
                bool checkVisibility = !keepFooters && canLead && scope == "Report" && report.Groups.Count == 0;
                if (blankVisibility.TryGetValue(band, out var hidden) && row.Element(ns + "Visibility") == null)
                    row.Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden", hidden)));
                // With only our marker a blank section would otherwise keep its height.
                else if (checkVisibility && predicate == null && band.SuppressBlank && band.Objects.Count == 1 &&
                    row.Element(ns + "Visibility") == null)
                    row.Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden", true)));
                changed = true;
                // The first visible footer may follow sections hidden for this record.
                // Use their row conditions so visible sections stay before the break.
                string? earlierHidden = checkVisibility && predicate != null && hiddenFooters.Count > 0
                    ? string.Join(" AndAlso ", hiddenFooters) : null;
                int earlierSpacers = spacers.Count;
                if (checkVisibility && index < order.Count - 1 && (predicate == null || hidden == null && collapsed?.Contains(band) != true))
                {
                    string? absent = row.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=');
                    if ((predicate == null || band.NewPageBeforeFormula != null) && EmptyTextRow(band, row) is { } empty)
                    {
                        // An empty section with its own active break still opens a page.
                        if (predicate != null) empty = $"Not ({predicate}) AndAlso ({empty})";
                        absent = absent == null ? empty : $"({absent}) OrElse ({empty})";
                        spacers.Add(row);
                    }
                    if (absent != null) hiddenFooters.Add($"({absent})");
                }
                if (predicate is not { } condition) continue;
                bool followsBreak = false;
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
                    followsBreak = true;
                }
                // A table-bound page footer or a report footer that does not fit can
                // move the break to a fresh page. It would then open yet another page.
                // End the last group instead. With no records keep the original break row.
                string before = condition;
                if (!keepFooters && scope == "Report" && canLead && groupEnds.Count == 0 && !followsBreak &&
                    (sections.Count == 1 || report.Groups.Count == 0) &&
                    BreakAfterLastGroup(report, table, band, name, boundary, condition, earlierHidden) is { } source)
                {
                    string inFooter = $"CountRows(\"{source}\") = 0";
                    if (earlierHidden != null)
                    {
                        inFooter += $" OrElse Not ({earlierHidden})";
                        // Empty rows still reserve space between printed sections. Only
                        // discard the trailing space left behind by a break we moved.
                        for (int i = 0; i < earlierSpacers; i++)
                            Hide(spacers[i], $"Not ({inFooter}) AndAlso ({condition})");
                    }
                    before = $"({inFooter}) AndAlso ({condition})";
                }
                else if (canLead || keepFooters) leadingBreak = true;
                row.AddBeforeSelf(boundary(before, true));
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
        string? freshDetail = null;
        var details = PrintSectionPageBreaks.DetailBands(report);
        if (details.Length > 0 && splitting.Values.Any(s => s.Counted))
        {
            string? before = PageBreak(details[0], false), after = PageBreak(details[^1], true);
            if (after != null && after is not ("True" or "False"))
            {
                var dataSet = table.Document?.Descendants(ns + "DataSet").FirstOrDefault(d =>
                    (string?)d.Attribute("Name") == (string?)table.Element(ns + "DataSetName"));
                if (dataSet?.Element(ns + "Fields") is { } fields)
                {
                    string field = name();
                    fields.Add(new XElement(ns + "Field", new XAttribute("Name", field), new XElement(ns + "Value", "=" + after)));
                    after = $"Previous(Fields!{field}.Value)";
                }
                else after = null;
            }
            // A stored New Page Before on Details can leave the report header alone
            // on page 1. Then even the first record shares a fresh page with its child.
            if (firstDetailStartsPage)
                freshDetail = "True";
            else if (before != null || after != null)
                freshDetail = $"RowNumber(\"Table1\") > 1 AndAlso (({before ?? "False"}) OrElse ({after ?? "False"}))";
        }
        return PositionChildren(table, splitting, boundary, name, freshDetail, out placedBelow) || changed;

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

    private static bool NeedsPrintedValues(ReportDefinition report, ReportLayout? layout, Section footer)
    {
        if (footer.Objects.OfType<FieldObject>().Any(f => f.SummaryFunction != null || f.FieldName.StartsWith('@') ||
                f.FieldName.StartsWith('#') || f.FieldName.StartsWith('?')) ||
            footer.Objects.OfType<TextObject>().Any(t => t.Text.Contains("{@", StringComparison.Ordinal)))
            return true;
        if (layout == null) return false;
        var saved = layout.Sections.FirstOrDefault(s => report.Sections.ElementAtOrDefault(s.FileIndex) == footer);
        return saved == null || saved.StoredFormatRules is { Count: > 0 } ||
            saved.Objects.Any(o => o.StoredFormatRules is { Count: > 0 } || o.StoredSuppression != null || o.FormulaOrdinal != null ||
                o.Kind == "Field" && o.BindingType != "String" || o.PrintedElements?.Any(e => e.IsField || e.FontRules.Count > 0) == true);
    }

    // An unsuppressed row can still be empty. Use the converted textboxes so object
    // suppression and field bindings match the values that would print on this row.
    private static string? EmptyTextRow(Section band, XElement row)
    {
        XNamespace ns = row.Name.Namespace;
        if (band.BackColor != null || band.BackColorFormula != null || band.Underlay ||
            band.Objects.Any(o => o is not (TextObject or FieldObject) || o.Format is not
                { BackColor: null, BorderTop: 0, BorderRight: 0, BorderBottom: 0, BorderLeft: 0, DropShadow: false })) return null;
        var tests = new List<string>();
        foreach (var item in row.Descendants(ns + "ReportItems").Elements())
        {
            if (item.Name == ns + "Rectangle") continue;
            if (item.Name != ns + "Textbox" || item.Element(ns + "Value")?.Value is not { } value) return null;
            if (string.IsNullOrWhiteSpace(value)) continue;
            string? hidden = item.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=');
            if (value.Length > 14 && value.StartsWith("=Fields!", StringComparison.Ordinal) && value.EndsWith(".Value", StringComparison.Ordinal) &&
                value[8..^6].All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                string blank = $"IsNothing({value[1..]}) OrElse CStr({value[1..]}) = \"\"";
                hidden = hidden == null ? blank : $"({hidden}) OrElse ({blank})";
            }
            if (hidden == null) return null;
            tests.Add($"({hidden})");
        }
        return tests.Count == 0 ? "True" : string.Join(" AndAlso ", tests);
    }

    private static string? BreakAfterLastGroup(ReportDefinition report, XElement table, Section footer, Func<string> name,
        Func<string, bool, XElement> boundary, string condition, string? earlierHidden)
    {
        if (report.Sections.Any(s => (s.Type is SectionType.Details or SectionType.GroupFooter) &&
                (s.NewPageAfter || s.NewPageAfterFormula != null || s.NewPageAfterRecords > 0 || s.NewPageAfterRecordsFormula != null)))
            return null;
        XNamespace ns = table.Name.Namespace;
        bool pageFooter = int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0;
        if (!pageFooter && report.Groups.Count > 0 && !report.Sections.Any(s => s.RepeatGroupHeader)) return null;
        if (table.Element(ns + "DataSetName")?.Value is not { } source ||
            table.Document?.Descendants(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == source)?
                .Element(ns + "Fields") is not { } fields) return null;

        // An ungrouped report can test the first footer's condition on the last
        // detail itself. A synthetic group would change the scope of running totals.
        if (report.Groups.Count == 0 && table.Element(ns + "TableGroups") == null && !footer.Objects.Any(o => o is SubreportObject) &&
            table.Element(ns + "Details") is { } list && list.Element(ns + "Grouping") == null && list.Element(ns + "TableRows") is { } rows)
        {
            if (earlierHidden != null)
            {
                // Moving the break must not change the page used to decide visibility.
                if (earlierHidden.Contains("Globals!", StringComparison.OrdinalIgnoreCase) ||
                    condition.Contains("Globals!", StringComparison.OrdinalIgnoreCase)) return null;
                condition = $"({earlierHidden}) AndAlso ({condition})";
            }
            rows.Add(boundary($"RowNumber(\"Table1\") = CountRows(\"Table1\") AndAlso ({condition})", true));
            return source;
        }
        // A grouping can only take a single, unconditional boundary.
        if (earlierHidden != null || !footer.NewPageBefore || footer.NewPageBeforeFormula != null || footer.Suppress || footer.SuppressBlank ||
            footer.SuppressFormula != null && !string.Equals(footer.SuppressFormula.Trim(), "false", StringComparison.OrdinalIgnoreCase))
            return null;
        // A growing child needs the group to keep the parent's data-bound page
        // footer on each page.
        if (pageFooter && table.Element(ns + "TableGroups") == null && footer.Objects.Any(o => o is SubreportObject) &&
            table.Element(ns + "Details") is { } details && details.Element(ns + "Grouping") == null)
        {
            var all = new XElement(ns + "Grouping", new XAttribute("Name", name()),
                new XElement(ns + "GroupExpressions", new XElement(ns + "GroupExpression", "=1")),
                new XElement(ns + "PageBreakAtEnd", true));
            details.AddBeforeSelf(new XElement(ns + "TableGroups", new XElement(ns + "TableGroup", all)));
            return source;
        }
        if (table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() is not [var group] ||
            group.Element(ns + "Grouping") is not { } rule ||
            rule.Elements().Any(e => e.Name.LocalName is "PageBreakAtStart" or "PageBreakAtEnd" or "PageBreakCondition")) return null;

        // Grouping conditions cannot use aggregates directly. The calculated field
        // is read on the last record of each group, in print order.
        // The table can leave records out, those of the groups after a top or bottom N.
        string records = $"CountRows(\"{source}\")";
        if (table.Element(ns + "Filters")?.Elements(ns + "Filter").ToArray() is { Length: > 0 } filters)
            records = $"Sum(IIf({string.Join(" AndAlso ", filters.Select(f => $"({f.Element(ns + "FilterExpression")!.Value.TrimStart('=')}) <= {f.Descendants(ns + "FilterValue").First().Value.TrimStart('=')}"))}, 1, 0), \"{source}\")";
        string last = name();
        fields.Add(new XElement(ns + "Field", new XAttribute("Name", last),
            new XElement(ns + "Value", IsLastRecord + records)));
        rule.Add(new XElement(ns + "PageBreakAtEnd", true), new XElement(ns + "PageBreakCondition", $"=Fields!{last}.Value"));
        return source;
    }

    internal static IEnumerable<(SubreportObject Placement, ReportDefinition Child, LayoutObject? Design)> Placements(ReportDefinition report, ReportLayout? layout,
        bool includeOnDemand = false)
    {
        for (int i = 0; i < report.Sections.Count; i++)
        {
            var design = layout?.Sections.FirstOrDefault(s => s.FileIndex == i)?.Objects.Where(o => o.Kind == "Subreport").ToArray();
            int index = 0;
            foreach (var placement in report.Sections[i].Objects.OfType<SubreportObject>())
            {
                var item = design?.ElementAtOrDefault(index++);
                if ((includeOnDemand || !placement.OnDemand) && placement.Report is { } child) yield return (placement, child, item);
            }
        }
    }

    private Dictionary<string, (bool? Keep, bool Counted)> SplittingChildren(ReportDefinition report, string scope, ReportLayout? layout)
    {
        var splitting = new Dictionary<string, (bool? Keep, bool Counted)>(StringComparer.Ordinal);
        foreach (var (placement, child, design) in Placements(report, layout))
        {
            if (!splittingReports.Contains(child)) continue;
            string stem = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
            splitting[stem] = (design?.FormatIndex != null ? design.KeepObjectTogether : null, CountsRecords(child));
        }
        return splitting;
    }

    private static bool PositionChildren(XElement table, Dictionary<string, (bool? Keep, bool Counted)> splitting, Func<string, bool, XElement> boundary, Func<string> name, string? freshDetail, out bool placedBelow)
    {
        placedBelow = false;
        XNamespace ns = table.Name.Namespace;
        bool changed = false;
        bool keptDetail = false;
        var childBands = table.Descendants(ns + "Subreport").Where(s => splitting.ContainsKey((string?)s.Element(ns + "ReportName") ?? ""))
            .GroupBy(sub => sub.Ancestors(ns + "Rectangle").LastOrDefault(r => r.Parent?.Parent?.Name == ns + "TableCell"));
        foreach (var placements in childBands.ToArray())
        {
            var band = placements.Key;
            if (band?.Element(ns + "ReportItems") is not { } items) continue;
            bool keep = placements.Any(sub => splitting[(string)sub.Element(ns + "ReportName")!].Keep ?? (bool?)band.Element(ns + "KeepTogether") == true);
            // A child report's own Keep Object Together flag controls how the parent
            // places its initial page, independently of the containing section's flag.
            band.SetElementValue(ns + "KeepTogether", keep);
            changed = true;
            var first = placements.First();
            if (keep && placements.Count() == 1 && splitting[(string)first.Element(ns + "ReportName")!].Counted &&
                PlaceBelowFields(band, items, first, name, freshDetail))
            {
                placedBelow = true;
                continue;
            }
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

    private static bool PlaceBelowFields(XElement band, XElement items, XElement sub, Func<string> name, string? freshDetail)
    {
        XNamespace ns = items.Name.Namespace;
        var row = band.Ancestors(ns + "TableRow").First();
        var frame = sub.AncestorsAndSelf().First(item => item.Parent == items);
        double top = Size(frame, "Top");
        var above = items.Elements().Where(item => item != frame).ToArray();
        if (row.Parent?.Parent?.Name != ns + "Details" || top <= 0 || above.Length == 0 ||
            above.Any(item => Size(item, "Top") + Size(item, "Height") > top)) return false;

        // The fields above a kept child can print on this page even when the child
        // continues onto a later page. Let the renderer move only the child row.
        var tail = new XElement(row);
        var tailBand = tail.Descendants(ns + "Rectangle").First();
        tailBand.SetAttributeValue("Name", name());
        tailBand.Element(ns + "PageBreakAtStart")?.Remove();
        band.Element(ns + "PageBreakAtEnd")?.Remove();
        tailBand.Element(ns + "ReportItems")!.RemoveNodes();
        frame.Remove();
        frame.SetElementValue(ns + "Top", "0pt");
        tailBand.Element(ns + "ReportItems")!.Add(frame);
        tail.SetElementValue(ns + "Height", Points(Math.Max(0, Size(row, "Height") - top)));
        row.SetElementValue(ns + "Height", Points(top));
        row.AddAfterSelf(tail);
        if (freshDetail != null)
        {
            // When a parent detail explicitly starts its own fresh page, the fields
            // and the child's first page fit together there. On an occupied page,
            // Crystal can keep the child by moving it below those fields.
            var fresh = new XElement(tail);
            // Only the copied report items need new identities. Parameter names
            // still have to match the definitions in the child report.
            foreach (var id in fresh.Descendants(ns + "ReportItems").Elements().Attributes("Name")) id.Value = name();
            fresh.Descendants(ns + "Rectangle").First().SetElementValue(ns + "KeepTogether", false);
            Hide(tail, freshDetail);
            Hide(fresh, $"Not ({freshDetail})");
            tail.AddAfterSelf(fresh);
        }
        return true;
    }

    private static void Hide(XElement section, string condition)
    {
        XNamespace ns = section.Name.Namespace;
        var visibility = section.Element(ns + "Visibility");
        if (visibility == null) section.Add(visibility = new XElement(ns + "Visibility"));
        var prior = (string?)visibility.Element(ns + "Hidden");
        visibility.SetElementValue(ns + "Hidden", prior == null ? "=" + condition : $"=({prior.TrimStart('=')}) OrElse ({condition})");
    }

    private static double Size(XElement item, string key) => (string?)item.Element(item.Name.Namespace + key) is { Length: > 2 } value
        && double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out var points) ? points : 0;
    private static string Points(double size) => FormattableString.Invariant($"{size:0.###}pt");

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
    }

    public void Dispose()
    {
        foreach (var (band, marker) in markers) band.Objects.Remove(marker);
    }
}
