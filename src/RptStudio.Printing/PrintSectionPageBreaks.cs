using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintSectionPageBreaks
{
    // Use the same translation of Crystal/Basic, group names and null record neighbours as
    // the pinned converter already uses for the equivalent property on a group.
    // The converter writes a formula's decimal numbers in the current culture (RdlCulture).
    internal static string? Condition(RdlConverter? converter, string? formula, string property, ReportDefinition report) =>
        RdlCulture.Convert(() => TranspileCondition(converter, new PrintNullGuards(report).Condition(formula) is { } guarded ? PrintFieldNames.Text(report, guarded) : null, property, report)) is { } written
            ? QuotedText.Restore(written) : null;

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TranspileSectionFormula")]
    private static extern string? TranspileCondition(RdlConverter? converter, string? formula, string property, ReportDefinition report);

    internal static Section[] DetailBands(ReportDefinition report) => report.Sections.Where(s => s.Type == SectionType.Details &&
        !(s.Suppress && s.SuppressFormula == null) && (s.HeightTwips > 0 || s.Objects.Count > 0)).ToArray();

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ContainsAggregateCall")]
    private static extern bool ContainsAggregateCall(RdlConverter? converter, string expr);

    // A section that prints with nothing in it: its height is kept and nothing can hide it.
    private static bool PrintsBlank(Section section) => section.Objects.Count == 0 && section.HeightTwips > 0 &&
        !section.Suppress && section.SuppressFormula == null && !section.SuppressBlank;

    /// <summary>
    /// The condition, read on the last record, under which a New Page After breaks the page
    /// after the last section before the report footer, or null when the rule does not apply.
    /// SAP SP40 then prints the report footer on a page of its own, under the page header,
    /// also when the footer holds nothing (a stored New Page After on the Details or on the
    /// group footer; a group footer's breaks also when the footer is suppressed). A New Page
    /// After formula that is false on the last record ("Not OnLastRecord") prints no such
    /// page. The converter writes no row for an empty report footer, so the page is only kept
    /// here for one with height that nothing hides; a footer with objects already has its row.
    /// A group header's New Page Before or After is written as a break after every group but
    /// the last, so with one the rule is left out. So are breaks whose formula needs an aggregate.
    /// </summary>
    private static string? ReportEndBreak(ReportDefinition report, Section[] bands)
    {
        var footers = report.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray();
        if (footers.Any(s => s.Objects.Count > 0 || s.NewPageBefore || s.NewPageBeforeFormula != null) || !footers.Any(PrintsBlank) ||
            report.Sections.Any(s => s.Type == SectionType.GroupHeader && (s.NewPageBefore || s.NewPageBeforeFormula != null ||
                s.NewPageAfter || s.NewPageAfterFormula != null)))
            return null;
        var conditions = new List<string>();
        foreach (var section in bands.TakeLast(1).Concat(report.Sections.Where(s => s.Type == SectionType.GroupFooter)))
        {
            if (section.NewPageAfterFormula == null)
            {
                if (section.NewPageAfter) conditions.Add("True");
                continue;
            }
            if (Condition(null, section.NewPageAfterFormula, "SectionNewPageAfter", report)?.TrimStart('=') is { } condition &&
                !ContainsAggregateCall(null, condition))
                conditions.Add(condition);
        }
        return conditions.Count == 0 ? null : string.Join(" OrElse ", conditions.Select(c => $"({c})"));
    }

    /// <summary>
    /// The section that starts page 2 after the main report header. SAP SP40 prints the
    /// report header alone on page 1, without the page header, when the first section after
    /// it has a stored New Page Before: the first group's header (also when it is suppressed),
    /// or the first record's Details in a report without groups. Measured for empty report
    /// headers and for a plain title before a single group. A cover page has its own break.
    /// </summary>
    private static Section? StartsAfterReportHeader(ReportDefinition report, Section[] bands)
    {
        var headers = report.Sections.Where(s => s.Type == SectionType.ReportHeader).ToArray();
        var first = report.Sections.Any(s => s.Type == SectionType.GroupHeader)
            ? report.Sections.FirstOrDefault(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 0)
            : bands.FirstOrDefault();
        if (first is not { NewPageBefore: true, NewPageBeforeFormula: null } ||
            headers.Any(s => s.NewPageAfter || s.NewPageAfterFormula != null)) return null;
        if (headers.All(s => s.Objects.Count == 0)) return headers.Any(PrintsBlank) ? first : null;
        if (first.Type != SectionType.GroupHeader || report.Groups.Count != 1 ||
            headers is not [{ HeightTwips: > 0, Suppress: false, SuppressFormula: null, SuppressBlank: false,
                Underlay: false } title]) return null;
        return title.Objects.Any(o => o is TextObject { SuppressOverride: not true, SuppressFormula: null } text &&
            !string.IsNullOrWhiteSpace(text.Text) && !text.Text.Contains('{')) ? first : null;
    }

    internal static string Rewrite(ReportDefinition report, string rdl, PrintReportFooterBreaks footers, string reportScope, ReportLayout? layout)
    {
        var bands = DetailBands(report);
        bool detailBreaks = bands.Any(s => s.NewPageBeforeFormula != null || s.NewPageAfterFormula != null);
        int pageLimit = footers.CountsRecords(report) ? PrintVisibleRecords.GroupedLimit(report, bands) : 0;
        var dualGroups = report.Sections.Where(s => s.Type == SectionType.GroupFooter).GroupBy(s => s.GroupLevel)
            .Select(group => group.Last()).Where(footer => (footer.NewPageAfter || footer.NewPageAfterFormula != null) &&
                report.Sections.Any(s => s.Type == SectionType.GroupHeader && s.GroupLevel == footer.GroupLevel && s.NewPageBeforeFormula != null)).ToArray();
        bool main = reportScope == "Report";
        bool measureGrowth = main && report.DetailColumns == null &&
            report.Groups is [{ KeepTogether: true, RepeatGroupHeader: true }] &&
            bands is [{ NewPageAfterRecords: 0, NewPageAfterRecordsFormula: null, SuppressFormula: null } detail] &&
            detail.Objects.Any(o => o.Format.CanGrow) &&
            !report.Sections.Any(s => s.Type is (SectionType.Details or SectionType.GroupHeader or SectionType.GroupFooter) &&
                (s.NewPageBefore || s.NewPageAfter || s.NewPageBeforeFormula != null || s.NewPageAfterFormula != null));
        var startsPageTwo = main ? StartsAfterReportHeader(report, bands) : null;
        bool splitGroups = (!main || startsPageTwo?.Type == SectionType.GroupHeader) && report.Groups.Count == 1 &&
            report.Sections.Where(s => s.Type == SectionType.GroupHeader).ToArray() is
                [{ NewPageBefore: true, NewPageBeforeFormula: null, NewPageAfter: false, NewPageAfterFormula: null }] &&
            !report.Sections.Any(s => s.Type == SectionType.GroupFooter && (s.NewPageAfter || s.NewPageAfterFormula != null));
        string? endBreak = main ? ReportEndBreak(report, bands) : null;
        bool emptyGroupBreak = main && report.Groups.Count == 1 &&
            report.Sections.Where(s => s.Type == SectionType.GroupFooter).ToArray() is
                [{ NewPageAfter: true, NewPageAfterFormula: null, Suppress: false, SuppressFormula: null }] &&
            report.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray() is
                [{ Objects.Count: > 0, Suppress: false, SuppressFormula: null, NewPageBefore: false, NewPageBeforeFormula: null }];
        bool separateFooter = main && (report.Groups.Count == 0 || report.Sections.Any(s => s.RepeatGroupHeader)) &&
            report.Sections.Any(s => s.Type == SectionType.ReportFooter && s.Objects.Count > 0 && (!s.Suppress || s.SuppressFormula != null));
        if (!separateFooter && !splitGroups && !detailBreaks && !measureGrowth && pageLimit == 0 && dualGroups.Length == 0 && !footers.Affects(report) &&
            endBreak == null && startsPageTwo == null && !emptyGroupBreak) return rdl;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        var details = table?.Element(ns + "Details");
        var rows = details?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray();
        if (table == null) return rdl;
        int columns = table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Count();
        var names = doc.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int id = 0;
        string NewName()
        {
            string name;
            do { name = "RptStudioDetailBreak" + ++id; } while (!names.Add(name));
            return name;
        }

        bool changed = false;
        // An end-of-group break can separate the report footer or following parent
        // fields from the last group. Break on the first row of each later group.
        // A grouping condition cannot contain RowNumber directly.
        if (splitGroups && table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() is [var level] &&
            level.Element(ns + "Grouping") is { } groupRule && (bool?)groupRule.Element(ns + "PageBreakAtEnd") == true &&
            groupRule.Element(ns + "PageBreakAtStart") == null && groupRule.Element(ns + "PageBreakCondition") == null &&
            table.Element(ns + "DataSetName") is { } groupSet &&
            doc.Descendants(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == groupSet.Value)?
                .Element(ns + "Fields") is { } groupFields)
        {
            string next = NewName();
            groupFields.Add(new XElement(ns + "Field", new XAttribute("Name", next),
                new XElement(ns + "Value", "=RowNumber(Nothing) > 1")));
            groupRule.Element(ns + "PageBreakAtEnd")!.ReplaceWith(new XElement(ns + "PageBreakAtStart", true),
                new XElement(ns + "PageBreakCondition", $"=Fields!{next}.Value"));
            changed = true;
        }
        var groupEnds = new Dictionary<int, string>();
        // A grouping has one condition for both directions. Leave the header's condition
        // on its first record and test the footer's own condition on its final row.
        foreach (var footer in dualGroups)
        {
            var group = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").FirstOrDefault(g =>
                (string?)g.Element(ns + "Grouping")?.Attribute("Name") == $"Group{footer.GroupLevel + 1}");
            var rule = group?.Element(ns + "Grouping");
            if (rule?.Element(ns + "PageBreakAtStart") == null || rule.Element(ns + "PageBreakAtEnd") is not { } after) continue;
            var predicate = Condition(null, footer.NewPageAfterFormula, "SectionNewPageAfter", report);
            if (predicate == null && !footer.NewPageAfter || predicate == rule.Element(ns + "PageBreakCondition")?.Value) continue;
            var footerRows = group!.Element(ns + "Footer")?.Element(ns + "TableRows");
            if (footerRows == null)
            {
                footerRows = new XElement(ns + "TableRows");
                group.Add(new XElement(ns + "Footer", footerRows));
            }
            string atEnd = predicate?.TrimStart('=') ?? "True";
            footerRows.Add(BreakRow(atEnd));
            groupEnds[footer.GroupLevel] = atEnd;
            after.Remove();
            changed = true;
        }
        string? dataSet = (string?)table.Element(ns + "DataSetName");
        int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value,
            NumberStyles.None, CultureInfo.InvariantCulture, out int bottomRows);
        bool firstDetailStartsPage = dataSet != null && startsPageTwo?.Type == SectionType.Details;
        changed |= footers.Rewrite(report, table, reportScope, layout, BreakRow, NewName, groupEnds, firstDetailStartsPage,
            out bool placedBelow, out bool leadingBreak);
        // A fitting final record stays on its page. When a break still travels with
        // the footer, preserve the renderer's handling to avoid breaking twice.
        if (separateFooter && report.Groups.Count == 0 && !leadingBreak && table.Element(ns + "Custom") is { } custom)
        {
            custom.SetElementValue(ns + "KeepGroupFootersWithLastRow", "false");
            changed = true;
        }
        var countRow = (pageLimit > 0 || measureGrowth) && rows is { Length: > 0 }
            ? PrintVisibleRecords.Insert(table, rows, bands.Length, reportScope, pageLimit, condition => BreakRow(condition), NewName) : null;
        changed |= countRow != null;
        if (separateFooter && report.Groups.Count > 0 && countRow == null)
        {
            table.SetAttributeValue(PrintVisibleRecords.FinalGroup, true);
            changed = true;
        }
        if (emptyGroupBreak && dataSet != null)
        {
            // Without a record the grouping never runs. The converter prints one copy
            // of the group and details at the start of the table footer instead.
            var lastCopy = table.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow")
                .LastOrDefault(row => row.Descendants(ns + "Textbox").Any(t =>
                    ((string?)t.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) == true));
            if (lastCopy != null)
            {
                lastCopy.AddAfterSelf(BreakRow($"CountRows(\"{dataSet}\") = 0"));
                changed = true;
            }
        }
        if (endBreak != null && dataSet != null)
        {
            // The renderer drops a last page that nothing is placed on. A row of no height,
            // shown when the final New Page After is true, keeps the report footer's page.
            var footer = table.Element(ns + "Footer");
            if (footer == null) table.Add(footer = new XElement(ns + "Footer"));
            var footerRows = footer.Element(ns + "TableRows");
            if (footerRows == null) footer.Add(footerRows = new XElement(ns + "TableRows"));
            // The last rows belong to the physical page footer. Its row count
            // must still address the same fields after adding the report footer.
            var marker = BreakRow($"CountRows(\"{dataSet}\") > 0 AndAlso ({endBreak})", false);
            var existing = footerRows.Elements(ns + "TableRow").ToArray();
            if (bottomRows > 0 && bottomRows <= existing.Length)
                existing[^bottomRows].AddBeforeSelf(marker);
            else
                footerRows.Add(marker);
            changed = true;
        }
        if (startsPageTwo != null && dataSet != null)
        {
            // A table of its own between the report header and the page header ends page 1
            // when there are records: with none, no group header or record starts a page.
            var header = BreakRow($"CountRows(\"{dataSet}\") > 0");
            header.Descendants(ns + "ColSpan").Remove();
            table.AddBeforeSelf(new XElement(ns + "Table", new XAttribute("Name", NewName()),
                table.Element(ns + "Top") is { } top ? new XElement(ns + "Top", top.Value) : null,
                new XElement(ns + "DataSetName", dataSet),
                new XElement(ns + "Width", "1pt"),
                new XElement(ns + "TableColumns", new XElement(ns + "TableColumn", new XElement(ns + "Width", "1pt"))),
                new XElement(ns + "Header", new XElement(ns + "RepeatOnNewPage", false), new XElement(ns + "TableRows", header)),
                new XElement(ns + "Details", new XElement(ns + "TableRows", new XElement(ns + "TableRow",
                    new XElement(ns + "Height", "0pt"), new XElement(ns + "Visibility", new XElement(ns + "Hidden", true)),
                    new XElement(ns + "TableCells", new XElement(ns + "TableCell", new XElement(ns + "ReportItems",
                        new XElement(ns + "Textbox", new XAttribute("Name", NewName()), new XElement(ns + "Value", ""))))))))));
            changed = true;
        }
        if (!detailBreaks || rows == null || rows.Length < bands.Length || rows.Length > bands.Length + 1)
            return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;

        // Each direction has its own Boolean expression. A zero-height row at the actual
        // band boundary preserves the surrounding group headers, footers and record order.
        // The pinned renderer uses the same kind of row for multi-section group footers.
        // A record that its band's Suppress formula hides still breaks the page after it when
        // its New Page After formula is true: SAP SP40 prints R1 on page 1 and R3 on page 2
        // when the formula hides R2 and breaks after it. But a break right after another, with
        // nothing printed between, starts no page: the hidden R2 does not break when R1 did.
        // Measured after an earlier record of the group, without New Page Before: elsewhere a
        // hidden band still does not break.
        var fields = doc.Descendants(ns + "DataSet").FirstOrDefault(ds =>
            (string?)ds.Attribute("Name") == (string?)table.Element(ns + "DataSetName"))?.Element(ns + "Fields");
        var inner = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").LastOrDefault()?.Element(ns + "Grouping");
        string scope = inner?.Attribute("Name") is { } groupName ? "\"" + groupName.Value + "\"" : "Nothing";
        bool hiddenBreaks = fields != null && !bands.Any(b => b.NewPageBefore || b.NewPageBeforeFormula != null);
        string? previousAfter = null;
        var boundaries = new string?[bands.Length + 1];
        for (int i = 0; i < bands.Length; ++i)
        {
            var band = bands[i];
            string? hidden = Condition(null, band.SuppressFormula, "SectionSuppress", report)?.TrimStart('=');
            Add(i, band.NewPageBeforeFormula, band.NewPageBefore, "SectionNewPageBefore", before: true);
            Add(i + 1, band.NewPageAfterFormula, band.NewPageAfter, "SectionNewPageAfter", before: false);
            void Add(int boundary, string? source, bool fixedValue, string property, bool before)
            {
                var condition = Condition(null, source, property, report)?.TrimStart('=');
                if (condition == null && (source != null || !fixedValue)) return;
                condition ??= "True";
                if (hidden != null && (before || !hiddenBreaks)) condition = $"({condition}) AndAlso Not ({hidden})";
                else if (hidden != null) condition = $"({condition}) AndAlso (Not ({hidden}) OrElse ({NoBreakBefore(i)}))";
                boundaries[boundary] = boundaries[boundary] is { } previous ? $"({previous}) OrElse ({condition})" : condition;
            }
        }
        // Whether band i follows a record of its group, or a band of its own record, that did
        // not break the page after itself.
        string NoBreakBefore(int i)
        {
            if (i > 0) return boundaries[i] is { } broke ? $"Not ({broke})" : "True";
            if (previousAfter == null)
            {
                var last = bands[^1];
                var after = Condition(null, last.NewPageAfterFormula, "SectionNewPageAfter", report)?.TrimStart('=');
                previousAfter = NewName();
                fields!.Add(new XElement(ns + "Field", new XAttribute("Name", previousAfter), new XElement(ns + "Value",
                    "=" + (after ?? (last.NewPageAfter && last.NewPageAfterFormula == null ? "True" : "False")))));
            }
            return $"RowNumber({scope}) > 1 AndAlso Not Previous(Fields!{previousAfter}.Value)";
        }

        if (boundaries.All(condition => condition == null)) return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
        if (boundaries[0] is { } first && boundaries[^1] is { } last)
        {
            // With no band between two adjoining records, New Page After and New Page
            // Before request the same break. Group headers and footers can separate them.
            string previousBreak = NewName();
            fields!.Add(new XElement(ns + "Field", new XAttribute("Name", previousBreak), new XElement(ns + "Value", "=" + last)));
            boundaries[0] = $"({first}) AndAlso (RowNumber({scope}) = 1 OrElse Not Previous(Fields!{previousBreak}.Value))";
        }
        var grouping = details!.Element(ns + "Grouping");
        // A break rectangle starts the next page while the old record is still
        // current and skips the table's bottom rows. For one visible detail row,
        // the converter's record grouping runs the footer with the last record
        // and the repeated header with the next one (SP40 pf_field, ph_rf_fields).
        if (main && report.Groups.Count == 0 && report.DetailColumns == null && rows.Length == 1 &&
            bands is [{ Suppress: false, SuppressFormula: null, NewPageBefore: false, NewPageBeforeFormula: null,
                NewPageAfterFormula: not null, NewPageAfterRecords: 0, NewPageAfterRecordsFormula: null }] &&
            (string?)grouping?.Attribute("Name") == "CrystalDetailRecord" &&
            (bool?)grouping.Element(ns + "PageBreakAtEnd") == true && grouping.Element(ns + "PageBreakCondition") != null &&
            (bottomRows > 0 || layout?.Sections.Any(s => report.Sections.ElementAtOrDefault(s.FileIndex)?.Type == SectionType.PageHeader &&
                s.Objects.Any(o => o.BindingType != null)) == true))
            return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
        if ((string?)grouping?.Attribute("Name") == "CrystalDetailRecord" &&
            !bands.Any(s => s.NewPageAfterRecords > 0 || s.NewPageAfterRecordsFormula != null)) grouping.Remove();
        for (int i = 0; i < boundaries.Length; ++i)
        {
            if (boundaries[i] is not { } condition) continue;
            var row = BreakRow(condition);
            // Count from the page opened by a detail's own New Page Before.
            if (i == 0 && countRow != null) countRow.AddBeforeSelf(row);
            else if (i < bands.Length) rows[i].AddBeforeSelf(row);
            // A kept, growing child below its parent fields may occupy a separate
            // final physical row of the same detail section.
            else
            {
                var end = rows[^1].Parent!;
                end.Add(row);
                if (placedBelow)
                    end.Add(BreakRow($"({condition}) AndAlso RowNumber(\"Table1\") = CountRows(\"Table1\")", false));
            }
        }
        return doc.ToString(SaveOptions.DisableFormatting);

        XElement BreakRow(string condition, bool newPage = true)
        {
            var cell = new XElement(ns + "TableCell",
                columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
                new XElement(ns + "ReportItems", new XElement(ns + "Rectangle", new XAttribute("Name", NewName()),
                    newPage ? new XElement(ns + "PageBreakAtEnd", true) : null,
                    new XElement(ns + "ReportItems", new XElement(ns + "Textbox", new XAttribute("Name", NewName()), new XElement(ns + "Value", ""))))));
            return new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
                new XElement(ns + "Visibility", new XElement(ns + "Hidden", $"=Not ({condition})")),
                new XElement(ns + "TableCells", cell));
        }
    }
}
