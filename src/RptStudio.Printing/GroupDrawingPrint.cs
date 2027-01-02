using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter draws a cross-group shape at its local height. Once the table is paginated
// its actual footer and source have absolute positions. Tag items of the converted report,
// never add a box to the Crystal model: that can change a section's layout and whether a
// blank band prints. A row is tagged on the band that holds its section's objects or on an
// empty cell. An empty cell can still print a fill or a border, and a conditional format
// can address it; later passes, such as the one for print-time formulas, refuse a placement
// that carries a tag, so a cell that a conditional format addresses is never tagged. Where a
// group footer row has no other empty cell, the text box of its first cell that holds one gets
// a styleless band around it, at the cell's size, and the band carries the tag: the text box
// keeps its name and prints what it printed. SP40 ends the drawings at such a footer where
// its first cell is a text box; where the first cell holds a picture or another object, it is
// not measured, and that SAP ends them there too is an inference. In a footer that can grow,
// a drawing ends at its stored offset below the printed top, and one that extends to the
// bottom of the section ends at the printed bottom. Only a row printed as one band gives its
// printed bottom: in a row of cells, a cell beside the one that grew keeps its design height,
// so there such a drawing keeps its local size.
// A group footer that holds a subreport or a table gets no tag, and its drawings
// keep their local size. So do a group footer with a background colour, printed as one band,
// and a footer row with no text box in any cell. SAP was not measured for any of these.
//
// A group whose footer is always suppressed ends its drawings at the bottom of the last row
// that it prints: SP40 shows that for one group (SuppressedFooter), where the row is a detail.
// In nested groups the row is the footer of the next group inside it that has one, or a
// detail. SAP was not measured for nested groups, or for a last row that can grow. There too
// the drawings end at the row's printed bottom, or keep their local size in a row of cells.
// They also keep it where a condition can hide the last row.
//
// A group that runs over a page break prints one piece of each drawing per page, as SAP
// Crystal Reports SP40 does: from the shape to the bottom of the body on the page where the
// group starts, over the whole body of every page between, and from the top of the body to
// the footer offset on the page where the group ends. The body ends at the top of the page
// footer or, where the report prints no page footer, at the bottom of the last section
// printed on the page. A single footer hidden by a page-number condition reserves room
// even where it does not print. The body starts below the page header sections that print
// on the page, at the top margin where none does. A piece of an inner group also starts
// below the rows of the headers its enclosing groups repeat on the page, and a group header
// repeated on a page starts that page's piece at the repeated shape. Where a repeated
// enclosing header has a row with nothing to tag, the inner drawings extend only on a page
// that holds their whole group. Inside an embedded subreport, the placement's extent on each
// page takes the place of the body. Every piece of a box is closed, whatever its Close
// Border on Page Break setting, and a box with a drop shadow casts it from every piece.
// A repeated header can have empty sections after its first section. In a main report with
// one nonrepeating group of two header sections, one visible detail section and no record or
// group selection, a drawing that starts in the second header section ends at its stored
// offset into the first detail row or the footer where the group prints on one page.
// A group header or footer section that is always suppressed prints no row, so the sections
// that print are counted without it, and a repeated header needs no mark for its row. SP40
// gives suppressed details, page headers and page footers no room (SuppressedDetail,
// PHSuppressed, PageFooterSuppressed); that it treats one section of a group band the same
// way is an inference. So is it that a footer of several sections, all always suppressed, ends
// its drawings where a single suppressed one does, whichever of the sections they end in.
// Other headers and footers of several sections keep their drawings at their local size. A word-1
// line can name a footer even though SP40 prints it horizontally. In a main
// report with one nonrepeating group, equal endpoints give a point in its
// header or on each printed detail row. Embedded reports retain the
// previous single-page behavior.
internal sealed partial class GroupDrawingPrint
{
    private readonly string prefix = Guid.NewGuid().ToString("N");
    private readonly List<ScopePlan> scopes = [];
    // The body top of a main report page where no page header row prints: the top margin
    // and any page header outside the table. Null when the body top is not known, which
    // keeps a main report drawing on its own page.
    private float? fixedBodyTop;
    private bool pageFooterPrints = true;
    private bool conditionalFooter;

    private enum SpanKind
    {
        HeaderToFooter, HeaderToDetail, DetailToFooter, HeaderToInnerFooter, InnerHeaderToFooter,
        HeaderPoint, DetailPoint
    }
    private sealed record DrawingSpan(SpanKind Kind, int Offset, int EndHeight, bool OnePageOnly,
        int DiagonalWidthTwips, float StartShiftPoints)
    {
        // Ends at the printed bottom of a row that can grow, not at a stored offset.
        internal bool ToPrintedBottom { get; init; }
    }
    private sealed class ScopePlan(bool embedded, int frame, int level, bool samePage)
    {
        internal bool Embedded { get; } = embedded;
        // The scope whose wrapper tag frames this scope: the first scope of the placement.
        internal int Frame { get; } = frame;
        internal int Level { get; } = level;
        // An enclosing group repeats a header row with nothing to tag, so the top of a
        // continued piece is not known: the drawings extend only where the whole group is on
        // one page.
        internal bool SamePage { get; } = samePage;
        internal bool EndAtLastRow { get; init; }
        // The design height of a row of cells that ends the drawings (GrowingCells).
        internal float EndCellsHeight { get; init; }
        internal List<DrawingSpan> Spans { get; } = [];
    }

    // MainLayout: the report has one group and no repeated group header, the only reports in
    // which main extends group drawings.
    // Row: the header section, by its row in the group header, that a candidate starts in.
    // End: the section whose printed row ends the drawings, in the footer of group EndLevel or,
    // where no group has that index, in the details.
    private sealed record Level(int Index, Section Footer, Section? Detail, List<(ShapeObject Shape, SpanKind Kind, int Row)> Candidates,
        bool MainLayout, int HeaderRows, bool CountedChild, Section End, int EndLevel, int ChildFooter = -1);

    // formatCells: the cells a conditional format addresses, per report scope ("Report" or a
    // subreport's RDL name), as PrintConditionalFormats lists them. None of them is tagged.
    // Mark (GroupDrawingPrint.Footers.cs) runs this, then tags the drawings that end in a footer.
    private static GroupDrawingPrint? MarkGroups(ReportDefinition report, ref string rdl, Dictionary<string, string>? subreportRdls = null,
        IReadOnlyDictionary<string, List<PrintConditionalFormats.ConditionalCell>>? formatCells = null, string? hideFooter = null)
    {
        HashSet<string> Formatted(string stem) =>
            formatCells?.GetValueOrDefault(stem)?.Select(c => c.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        var mainLevels = FindCandidates(report, clipWidth: 0);
        var embeddedCandidates = new List<(SubreportObject Sub, string Stem, int Groups, List<Level> Levels)>();
        if (report.DetailColumns is null && subreportRdls is { Count: > 0 })
        {
            foreach (var section in report.Sections.Where(s => s.Type == SectionType.Details && !s.Underlay))
            {
                foreach (var sub in section.Objects.OfType<SubreportObject>())
                {
                    if (sub.Report is not { } child || sub.OnDemand || (sub.SuppressOverride == true && sub.SuppressFormula is null))
                        continue;
                    string stem = RdlConverter.SubreportRdlName("Report_", sub.SubreportName);
                    if (!subreportRdls.ContainsKey(stem)) continue;
                    if (FindCandidates(child, sub.Bounds.Width, sub.Links.Count == 1) is { Count: > 0 } levels)
                        embeddedCandidates.Add((sub, stem, child.Groups.Count, levels));
                }
            }
        }
        var background = hideFooter == null ? PageBackground(report) : null;
        if (mainLevels.Count == 0 && embeddedCandidates.Count == 0 && background == null) return null;

        var mainDoc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace mainNs = mainDoc.Root!.Name.Namespace;
        var plan = new GroupDrawingPrint();
        bool mainChanged = background != null && plan.MarkPageBackground(mainDoc, background, Formatted("Report"));

        if (mainLevels.Count > 0
            && plan.MarkScopes(mainDoc, report.Groups.Count, mainLevels, embedded: false, clipWidth: 0, rowParam: null, Formatted("Report")) is { Count: > 0 })
        {
            mainChanged = true;
            plan.MarkBody(mainDoc, hideFooter);
        }

        string rowParam = "RptStudioRow_" + plan.prefix;
        foreach (var (sub, stem, groups, childLevels) in embeddedCandidates)
        {
            var subElement = Only(mainDoc.Descendants(mainNs + "Details")
                .Descendants(mainNs + "Subreport")
                .Where(e => e.Element(mainNs + "ReportName")?.Value == stem));
            if (subElement is null || subElement.Ancestors(mainNs + "Table").Count() != 1) continue;
            var wrapper = subElement.Parent?.Name == mainNs + "ReportItems" ? subElement.Parent.Parent : null;
            if (wrapper is null || wrapper.Name != mainNs + "Rectangle" || wrapper.Element(mainNs + "ToolTip") != null)
                continue;

            var childDoc = XDocument.Parse(subreportRdls![stem], LoadOptions.PreserveWhitespace);
            if (plan.MarkScopes(childDoc, groups, childLevels, embedded: true, clipWidth: sub.Bounds.Width, rowParam, Formatted(stem), stem) is not [var frame, ..])
                continue;

            subreportRdls[stem] = childDoc.ToString(SaveOptions.DisableFormatting);
            wrapper.Add(new XElement(mainNs + "ToolTip",
                $"=\"{plan.prefix}W|{frame.ToString(CultureInfo.InvariantCulture)}|\" & RowNumber(Nothing)"));
            var parameters = subElement.Element(mainNs + "Parameters");
            if (parameters is null)
            {
                parameters = new XElement(mainNs + "Parameters");
                subElement.Element(mainNs + "ReportName")!.AddAfterSelf(parameters);
            }
            parameters.Add(new XElement(mainNs + "Parameter",
                new XAttribute("Name", rowParam),
                new XElement(mainNs + "Value", "=RowNumber(Nothing)")));
            mainChanged = true;
        }

        if (!mainChanged) return null;
        rdl = mainDoc.ToString(SaveOptions.DisableFormatting);
        return plan;
    }

    // SapAuthored shows the two directions involving Details in a main report.
    // SapGroupedSub also shows a line from a child header to the first detail.
    private static List<Level> FindCandidates(ReportDefinition report, int clipWidth, bool linked = false)
    {
        if (report.Groups.Count == 0 || report.DetailColumns is not null) return [];
        for (int i = 0; i < report.Groups.Count; i++)
        {
            if (report.Groups[i] is not { Condition: GroupCondition.EachValue, TopN: null,
                    SortOrder: GroupSortOrder.Ascending or GroupSortOrder.Descending } group
                || group.Level != i || !string.IsNullOrWhiteSpace(group.SortOrderFormula))
                return [];
        }

        var bands = report.Sections.Where(s => s.Type is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details).ToList();
        // SapGroupedSub prints a linked child with a repeating group header
        // and a record limit in Details. Its drawings stay within one frame.
        var details = bands.Where(s => s.Type == SectionType.Details).ToArray();
        bool countedChild = linked && clipWidth > 0 && report.Groups.Count == 1 && bands.Count == 3
            && bands.Any(s => s.Type == SectionType.GroupHeader && s.RepeatGroupHeader)
            && bands.All(s => !s.Suppress && s.SuppressFormula == null && s.HeightTwips > 0)
            && details.Length == 1 && PrintVisibleRecords.GroupedLimit(report, details) > 0;
        if (bands.Any(s => s.Underlay || s.PrintAtBottomOfPage || s.SuppressBlank ||
                (s.NewPageBefore && s.Type != SectionType.GroupHeader) || s.NewPageAfter ||
                (s.NewPageAfterRecords > 0 && !(countedChild && s.Type == SectionType.Details)) ||
                s.NewPageBeforeFormula != null || s.NewPageAfterFormula != null || s.NewPageAfterRecordsFormula != null))
            return [];

        bool mainLayout = report.Groups is [{ RepeatGroupHeader: false }] && !bands.Any(s => s.RepeatGroupHeader);
        var levels = new List<Level>();
        // The sections of a group band that can print. A band in which none can keeps them all:
        // a footer with only suppressed sections ends its drawings at the last row above it.
        static bool NeverPrints(Section s) => s.Suppress && s.SuppressFormula == null;
        Section[] BandOf(SectionType type, int level)
        {
            var all = bands.Where(s => s.Type == type && s.GroupLevel == level).ToArray();
            return all.Where(s => !NeverPrints(s)).ToArray() is { Length: > 0 } printing ? printing : all;
        }
        Section[] FootersOf(int level) => BandOf(SectionType.GroupFooter, level);
        for (int level = 0; level < report.Groups.Count; level++)
        {
            var headers = BandOf(SectionType.GroupHeader, level);
            // A main report group header of two sections, neither suppressed nor repeated, over
            // one visible detail section, in a report with no record or group selection: SP40
            // ends a drawing that starts in the second section at its stored offset into the
            // first detail row or the group footer, as it does for a header of one section.
            bool split = headers.Length == 2 && mainLayout && clipWidth == 0
                && string.IsNullOrWhiteSpace(report.RecordSelectionFormula) && string.IsNullOrWhiteSpace(report.GroupSelectionFormula)
                && bands.Where(s => s.Type == SectionType.Details).ToArray() is [{ Suppress: false, SuppressFormula: null }]
                && headers.All(s => !s.Suppress && s.SuppressFormula == null && s.HeightTwips > 0);
            // OuterTwoSectionRepeat: the source is still the first positioned row.
            // Later empty sections only add space above the inner group.
            if (headers.Length > 1 && !split && (clipWidth != 0 || !report.Groups[level].RepeatGroupHeader ||
                headers.Any(s => !s.RepeatGroupHeader || s.Suppress || s.SuppressFormula != null || s.HeightTwips <= 0) ||
                headers.Skip(1).Any(s => s.Objects.Count != 0))) continue;
            var footers = FootersOf(level);
            if (headers is not [var header, ..]
                || footers is not [var footer, ..]
                || footers.Length > 1 && !footers.All(NeverPrints)
                || header.Suppress || header.SuppressFormula != null || footer.SuppressFormula != null)
                continue;

            var candidates = new List<(ShapeObject, SpanKind, int)>();
            Section? detail = (mainLayout && clipWidth == 0 || countedChild)
                && details is [{ Suppress: false, SuppressFormula: null } row] ? row : null;
            // SuppressedFooter: SP40 ends the frame at the last printed row. A section that can
            // be hidden or repeated by a condition does not tell which row that is.
            var (end, endLevel) = (footer, level);
            if (footer.Suppress)
            {
                if (split) continue;
                do endLevel++;
                while (endLevel < report.Groups.Count && FootersOf(endLevel) is { Length: > 0 } hidden && hidden.All(NeverPrints));
                var last = endLevel < report.Groups.Count ? FootersOf(endLevel) : details;
                if (last is not [{ Suppress: false, SuppressFormula: null } row2]) continue;
                end = row2;
            }
            // A split header keeps the drawings of its first section at their local size.
            var starts = split ? headers.Skip(1).Select((s, i) => (Section: s, Row: i + 1)).ToArray() : [(header, 0)];
            // With several suppressed footer sections a drawing can end in any of them.
            foreach (var (from, headerRow) in starts)
                foreach (var to in footers) Collect(from, to, SpanKind.HeaderToFooter, headerRow);
            // With two nonrepeating levels SP40 prints one cross-level drawing per
            // outer group. Only the first inner header or footer participates.
            if (level == 0 && clipWidth == 0 && report.Groups.Count == 2 && !report.Groups.Any(g => g.RepeatGroupHeader)
                && string.IsNullOrWhiteSpace(report.RecordSelectionFormula) && string.IsNullOrWhiteSpace(report.GroupSelectionFormula)
                && bands.Count == 5 && headers.Length == 1 && bands.Count(s => s.Type == SectionType.Details) == 1
                && bands.Where(s => s.Type == SectionType.GroupHeader && s.GroupLevel == 1).ToArray() is [var innerHeader]
                && FootersOf(1) is [{ Objects.Count: 0 } innerFooter]
                && bands.All(s => !s.RepeatGroupHeader && !s.NewPageBefore && !s.Suppress && s.SuppressFormula == null && s.HeightTwips > 0))
            {
                Collect(header, innerFooter, SpanKind.HeaderToInnerFooter, 0);
                Collect(innerHeader, footer, SpanKind.InnerHeaderToFooter, 0);
            }
            if (detail != null && !footer.Suppress)
            {
                foreach (var (from, headerRow) in starts) Collect(from, detail, SpanKind.HeaderToDetail, headerRow);
                if (!split && !countedChild) Collect(detail, footer, SpanKind.DetailToFooter, 0);
            }
            if (candidates.Count > 0) levels.Add(new(level, footer, detail, candidates, mainLayout, headers.Length, countedChild, end, endLevel));
            if (countedChild)
            {
                // Each report footer occurs once per parent row. Give it its
                // own scope so it cannot end a line in another placement.
                var ends = report.Sections.Where(s => s.Type == SectionType.ReportFooter).ToArray();
                if (PrintReportFooterBreaks.HasFooterRules(report, ends))
                    for (int i = 0; i < ends.Length; i++)
                    {
                        candidates = [];
                        Collect(header, ends[i], SpanKind.HeaderToFooter, 0);
                        if (candidates.Count > 0) levels.Add(new(level, ends[i], detail, candidates, mainLayout, headers.Length, true, ends[i], level, i));
                    }
            }

            void Collect(Section from, Section to, SpanKind kind, int startRow)
            {
                var shapes = from.Objects.OfType<ShapeObject>()
                    .Where(s => clipWidth <= 0 || s.Bounds.Left < clipWidth)
                    .GroupBy(s => Placement(s, clipWidth));
                foreach (var shape in shapes.Where(g => g.Count() == 1).Select(g => g.First()))
                {
                    if (countedChild && (shape.ExtendToBottomOfSection || shape.SuppressOverride == true || shape.SuppressFormula != null
                        || shape.Bounds.Height == 0 || NativeShapeModel.EndsAtItsTopInSap(shape)
                        || shape is BoxObject && (to != footer || shape.Format?.DropShadow == true))) continue;
                    if (footer.Suppress && (NativeShapeModel.IsDiagonalInSap(shape) || NativeShapeModel.EndsAtItsTopInSap(shape))) continue;
                    // A word-1 point needs the source row and a real group, but
                    // no position from its named destination. Collect it once
                    // on the pass over each source for the group footer.
                    if (!split && detail != null && to == footer && shape is LineObject { Bounds.Width: 0, Bounds.Height: > 0 }
                        && NativeShapeModel.IsHorizontalPoint(shape) && !shape.ExtendToBottomOfSection
                        && shape.SuppressOverride != true && shape.SuppressFormula == null
                        && shape.EndSection is { } end && shape.EndBottomTwips >= 0 && shape.EndBottomTwips <= end.HeightTwips)
                    {
                        if (from == header && (end == detail || end.Type == SectionType.PageFooter))
                        {
                            candidates.Add((shape, SpanKind.HeaderPoint, startRow));
                            continue;
                        }
                        if (from == detail && end == footer)
                        {
                            candidates.Add((shape, SpanKind.DetailPoint, startRow));
                            continue;
                        }
                    }
                    if (shape.EndSection != to || shape.EndBottomTwips < 0 || shape.EndBottomTwips > to.HeightTwips ||
                        !(shape is LineObject && (shape.Bounds.Width == 0 ||
                            kind == SpanKind.HeaderToFooter && clipWidth == 0 && NativeShapeModel.IsDiagonalInSap(shape))
                          || shape is BoxObject && ClippedWidth(shape, clipWidth) > 0))
                        continue;
                    if (kind != SpanKind.HeaderToFooter && (shape.ExtendToBottomOfSection || NativeShapeModel.EndsAtItsTopInSap(shape)
                        || shape.SuppressOverride == true || shape.SuppressFormula != null || shape.Bounds.Height == 0
                        || kind is SpanKind.DetailToFooter or SpanKind.HeaderToInnerFooter && shape is not LineObject
                        || kind == SpanKind.InnerHeaderToFooter && shape is BoxObject && shape.Format?.DropShadow == true)) continue;
                    // From a later header section, only an upright line or a box without a
                    // shadow that prints unconditionally to its stored offset.
                    if (startRow > 0 && (shape.ExtendToBottomOfSection || shape.SuppressOverride == true || shape.SuppressFormula != null
                        || shape.Bounds.Height == 0 || NativeShapeModel.IsDiagonalInSap(shape) || NativeShapeModel.EndsAtItsTopInSap(shape)
                        || shape is BoxObject && shape.Format?.DropShadow == true)) continue;
                    candidates.Add((shape, kind, startRow));
                }
            }
        }
        return levels;
    }

    private List<int> MarkScopes(XDocument doc, int groupCount, List<Level> levels, bool embedded, int clipWidth, string? rowParam,
        HashSet<string> formatted, string? stem = null)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        var marked = new List<int>();
        var tableGroups = doc.Descendants(ns + "TableGroup").ToList();
        if (tableGroups.Count != groupCount || tableGroups.Select(g => g.Parent).Distinct().Count() != 1)
            return marked;

        if (rowParam is not null
            && doc.Root.Element(ns + "ReportParameters")?.Elements(ns + "ReportParameter")
                .Any(p => (string?)p.Attribute("Name") == rowParam) == true)
            return marked;

        // A nested group's value repeats under other outer values, so its key includes them.
        var keys = new List<string>();
        foreach (var tableGroup in tableGroups)
        {
            var expressions = tableGroup.Element(ns + "Grouping")?.Element(ns + "GroupExpressions");
            var parts = expressions?.Elements(ns + "GroupExpression").Select(e => e.Value).ToArray() ?? [];
            if (parts.Length == 0 || parts.Any(key => !key.StartsWith("=Fields!", StringComparison.Ordinal) || !key.EndsWith(".Value", StringComparison.Ordinal)
                || key.Length <= 14 || !key[8..^6].All(c => char.IsAsciiLetterOrDigit(c) || c == '_')))
                break;
            // A group that is not one of the named ones has its rank and its value.
            keys.Add(GroupValues(parts.Select(key => key[1..])));
        }

        // A group header that repeats prints at the top of every page its group continues on,
        // above the pieces of the groups inside it. Each of its rows is tagged. Where a row has
        // nothing to tag, the top of an inner group's continued piece is not known, so the
        // drawings of the inner groups extend only on a page that holds their whole group.
        var repeatBands = new List<XElement>?[tableGroups.Count];
        var unknownRepeat = new bool[tableGroups.Count];
        for (int g = 0; g < tableGroups.Count; g++)
        {
            var header = tableGroups[g].Element(ns + "Header");
            if (!Repeats(header, ns)) continue;
            if (RowMarks(header!, ns, formatted, embedded) is { } bands) repeatBands[g] = bands;
            else unknownRepeat[g] = true;
        }

        foreach (var level in levels)
        {
            if (level.Index >= keys.Count) continue;
            string key = level.ChildFooter >= 0 ? "\"\"" : GroupValues(keys.Take(level.Index + 1));
            var tableGroup = tableGroups[level.Index];
            var repeated = repeatBands[level.Index];
            // Split: a nonrepeating header of several sections, one table row for each.
            bool split = level.HeaderRows > 1 && level.MainLayout;
            if (level.HeaderRows > 1 && !split && repeated?.Count != level.HeaderRows) continue;
            var startBand = level.HeaderRows > 1 && !split ? repeated![0] : PositionedBand(tableGroup.Element(ns + "Header"), ns);
            var headerRows = PrintingRows(tableGroup.Element(ns + "Header"), ns).ToArray();
            if (level.CountedChild)
                startBand = PositionedRow(PrintVisibleRecords.CountedBandRow(tableGroup.Element(ns + "Header"), ns), ns);
            if (split && headerRows.Length != level.HeaderRows) continue;
            var rowSources = split ? headerRows.Select(r => Sources(PositionedRow(r, ns), ns)).ToArray() : null;
            var table = tableGroup.Parent?.Parent;
            var details = table?.Element(ns + "Details");
            bool lastRow = level.Footer.Suppress;
            int endHeight = level.End.HeightTwips;
            bool wrap = false;
            var endRows = level.EndLevel < tableGroups.Count ? tableGroups[level.EndLevel].Element(ns + "Footer") : details;
            // A hidden footer can share its end with a group inside it, which is then marked twice.
            var shared = level.ChildFooter >= 0 ? null : EndMark(endRows, ns);
            var endBand = level.ChildFooter >= 0 ? ChildFooterBand(tableGroup, ns, level.ChildFooter, endHeight)
                : shared ?? EndpointBand(endRows, ns, endHeight, formatted, out wrap, growing: true);
            var growingRow = endBand == null && level.ChildFooter < 0 ? GrowingCells(endRows, ns, endHeight, formatted) : null;
            if (growingRow == null && (endBand == null || (shared == null && (endBand.Element(ns + "ToolTip") != null || endBand.Element(ns + "ZIndex") != null)) ||
                endBand.DescendantsAndSelf().Any(n => n.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix")))
                continue;
            var endRow = growingRow?.Row ?? endBand!.Ancestors(ns + "TableRow").First();
            bool grows = Unsized(endRow);
            bool printedBottom = growingRow?.HeightKnown ??
                (grows && endBand!.Name == ns + "Rectangle" && endRow.Element(ns + "TableCells")?.Elements().Count() == 1);
            if (grows && lastRow && !printedBottom) continue;

            bool wrapDetail = false;
            var detailMark = level.Detail != null && level.Candidates.Any(c => c.Kind == SpanKind.HeaderToDetail)
                ? EndpointBand(details, ns, level.Detail.HeightTwips, formatted, out wrapDetail, level.CountedChild) : null;
            if (detailMark?.Element(ns + "ToolTip") != null) detailMark = null;
            // A second empty cell in the inner footer can carry the outer group key.
            // Leave its first cell for drawings entirely within the inner group.
            XElement? innerMark = null;
            if (level.Candidates.Any(c => c.Kind == SpanKind.HeaderToInnerFooter)
                && Only(tableGroups[1].Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow")) is { } innerRow)
                innerMark = RowMark(innerRow, ns, formatted, spareCell: true);
            var sources = Sources(startBand, ns);
            var detailSources = Sources(PositionedBand(details, ns), ns);
            var innerSources = level.Candidates.Any(c => c.Kind == SpanKind.InnerHeaderToFooter)
                ? Sources(PositionedBand(tableGroups[1].Element(ns + "Header"), ns), ns) : null;

            int scopeId = scopes.Count;
            var scope = new ScopePlan(embedded, marked.Count > 0 ? marked[0] : scopeId, level.Index,
                samePage: unknownRepeat.Take(level.Index).Any(u => u))
                { EndAtLastRow = lastRow, EndCellsHeight = growingRow == null ? 0 : endHeight / 20f };
            bool footerOfCells = FooterOfCells(tableGroup.Element(ns + "Footer"), ns);
            var matched = new List<(XElement Source, DrawingSpan Span, XElement[] Shadow)>();
            foreach (var (shape, kind, startRow) in level.Candidates)
            {
                if (embedded && kind is SpanKind.HeaderPoint or SpanKind.DetailPoint) continue;
                if (kind == SpanKind.HeaderToDetail && detailMark == null) continue;
                if (kind == SpanKind.HeaderToInnerFooter && innerMark == null) continue;
                // SP40 samples cover a single nonrepeating group and a footer printed
                // as one band or one cell. Keep the local size in other layouts.
                bool endsAtItsTop = NativeShapeModel.EndsAtItsTopInSap(shape);
                bool toPrintedBottom = grows && kind is not (SpanKind.HeaderToDetail or SpanKind.HeaderToInnerFooter)
                    && (lastRow || shape.ExtendToBottomOfSection);
                if (toPrintedBottom && !printedBottom) continue;
                if (endsAtItsTop && (!level.MainLayout || footerOfCells || shape.ExtendToBottomOfSection)) continue;
                var bandSources = kind switch
                {
                    SpanKind.DetailToFooter or SpanKind.DetailPoint => detailSources,
                    SpanKind.InnerHeaderToFooter => innerSources!,
                    _ => rowSources?[startRow] ?? sources,
                };
                var source = Only(bandSources[Placement(shape, clipWidth, table)]);
                if (source == null || source.Element(ns + "ToolTip") != null || source.Element(ns + "ZIndex") != null)
                    continue;
                XElement[] shadow = [];
                if (shape is BoxObject && shape.Format?.DropShadow == true)
                {
                    // The converter casts a drop shadow as two strips written just before the box.
                    shadow = source.ElementsBeforeSelf().Reverse().Take(2).Reverse().ToArray();
                    if (shadow.Length != 2 || shadow.Any(s => s.Name != ns + "Rectangle" || s.Element(ns + "ReportItems") != null
                            || s.Element(ns + "ToolTip") != null || ((string?)s.Attribute("Name"))?.StartsWith("shadow_", StringComparison.Ordinal) != true))
                        continue;
                }
                // When the group footer is suppressed, its stored offset no longer applies.
                // Both that case and Extend to Bottom of Section use the entire end band.
                int height = lastRow ? endHeight : shape.EndSection!.HeightTwips;
                int diagonal = NativeShapeModel.IsDiagonalInSap(shape) ? shape.Bounds.Width : 0;
                var printedKind = kind == SpanKind.HeaderToFooter && endsAtItsTop && !embedded && shape.Bounds.Height > 0
                    && NativeShapeModel.IsHorizontalPoint(shape) ? SpanKind.HeaderPoint : kind;
                matched.Add((source, new(printedKind, lastRow || shape.ExtendToBottomOfSection ? height : shape.EndBottomTwips, height,
                    // Only non-repeating main groups have measured diagonal continuations.
                    // A split header or counted child keeps its span in one frame.
                    endsAtItsTop || kind != SpanKind.HeaderToFooter || (diagonal > 0 && !level.MainLayout) || split || level.CountedChild,
                    diagonal, (float)StartShiftTwips(shape) / 20) { ToPrintedBottom = toPrintedBottom }, shadow));
            }
            if (matched.Count == 0) continue;
            if (wrap)
            {
                // The cell's text box prints a value or a conditional format addresses it, so
                // it takes no tag of its own: a styleless band wraps it, as the converter
                // writes a footer printed as one band, and carries the tag.
                if (WrapInBand(endBand!, ns) is not { } band) continue;
                endBand = band;
            }

            if (wrapDetail && matched.Any(m => m.Span.Kind == SpanKind.HeaderToDetail))
            {
                detailMark = WrapInBand(detailMark!, ns);
                if (detailMark == null) matched.RemoveAll(m => m.Span.Kind == SpanKind.HeaderToDetail);
                if (matched.Count == 0) continue;
            }
            foreach (var (source, span, shadow) in matched)
            {
                string index = scope.Spans.Count.ToString(CultureInfo.InvariantCulture);
                Tag(source, "S" + index, scopeId, rowParam, key);
                foreach (var strip in shadow) Tag(strip, "D" + index, scopeId, rowParam, key);
                // As for the footer band below: a temporary layer makes every page with a
                // drawing sort its items, so an extended drawing can move behind text.
                source.Add(new XElement(ns + "ZIndex", 1));
                scope.Spans.Add(span);
            }

            if (scope.Spans.Any(s => s.Kind == SpanKind.HeaderToDetail))
                Tag(detailMark!, "T", scopeId, rowParam, key);
            if (scope.Spans.Any(s => s.Kind == SpanKind.HeaderToInnerFooter))
                Tag(innerMark!, "T", scopeId, rowParam, key);
            if (growingRow != null) cellMarks.AddRange(growingRow.Cells.Select(cell => new CellMark(stem, cell, scopeId, rowParam, key)));
            else Tag(endBand!, "F", scopeId, rowParam, key);
            // A styleless band or an empty cell that no conditional format addresses. Its
            // temporary layer enables the page engine to reorder a successfully extended shape
            // behind overlapping text.
            if (shared == null) endBand?.Add(new XElement(ns + "ZIndex", 1));
            scopes.Add(scope);
            marked.Add(scopeId);
        }

        if (marked.Count > 0)
        {
            int innermost = marked.Max(id => scopes[id].Level);
            for (int g = 0; g < innermost && g < keys.Count; g++)
                foreach (var band in repeatBands[g] ?? [])
                    Tag(band, "R" + g.ToString(CultureInfo.InvariantCulture), marked[0], rowParam, GroupValues(keys.Take(g + 1)));
            // A subreport's table repeats its header rows at the top of each page its placement
            // continues on; the pieces start below them rather than across them.
            if (rowParam is not null && tableGroups[0].Parent?.Parent is { } table && table.Element(ns + "Header") is { } header
                && Repeats(header, ns) && HeaderRowBands(header, ns) is { } rows)
            {
                foreach (var row in rows) Tag(row, "H", marked[0], rowParam, "\"\"");
            }
        }

        if (marked.Count > 0 && rowParam is not null)
        {
            var reportParams = doc.Root.Element(ns + "ReportParameters");
            if (reportParams is null)
            {
                reportParams = new XElement(ns + "ReportParameters");
                var anchor = doc.Root.Element(ns + "DataSets") ?? doc.Root.Element(ns + "DataSources");
                if (anchor is not null) anchor.AddAfterSelf(reportParams);
                else doc.Root.AddFirst(reportParams);
            }
            reportParams.Add(new XElement(ns + "ReportParameter",
                new XAttribute("Name", rowParam),
                new XElement(ns + "DataType", "Integer"),
                new XElement(ns + "Nullable", "true")));
        }
        return marked;
    }

    // A filled box can start in the repeated page header and end inside the page
    // footer. Its local height can differ between saves of the same design. Keep
    // the header row at its original size and extend the paint after pagination.
    private static BoxObject? PageBackground(ReportDefinition report)
    {
        if (report.DetailColumns != null || report.Page.Orientation != PageOrientation.Portrait ||
            report.Sections.Where(s => s.Type == SectionType.PageHeader).ToArray() is not [var header] ||
            report.Sections.Where(s => s.Type == SectionType.PageFooter).ToArray() is not [var footer] ||
            !Fixed(header) || !Fixed(footer) ||
            header.Objects.OfType<BoxObject>().Where(b => b.EndSection == footer).ToArray() is not [var box] ||
            box.SuppressOverride == true || box.SuppressFormula != null || box.ExtendToBottomOfSection ||
            box.EndBottomTwips < 0 || box.EndBottomTwips > footer.HeightTwips ||
            box.Bounds.Width <= 0 || box.Bounds.Height <= 0 || box.Bounds.Top < 0 || box.Bounds.Top >= header.HeightTwips ||
            box.Format is not { BackColor: { Length: > 0 }, DropShadow: false, BorderTop: 0, BorderBottom: 0,
                BorderLeft: 0, BorderRight: 0, Conditions.Count: 0 })
            return null;
        return box;

        static bool Fixed(Section section) => !section.Suppress && section.SuppressFormula == null &&
            !section.SuppressBlank && !section.Underlay && section.HeightTwips > 0;
    }

    private bool MarkPageBackground(XDocument doc, BoxObject box, HashSet<string> formatted)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        if (doc.Root.Element(ns + "PageHeader") != null || Only(doc.Descendants(ns + "Table")) is not { } table ||
            table.Element(ns + "Custom")?.Elements().Any(e => e.Name.LocalName == "FooterRowsAtBottomOfPage") == true ||
            table.Element(ns + "Header") is not { } header || !Repeats(header, ns) ||
            PositionedBand(header, ns) is not { } band || Unsized(header) ||
            doc.Root.Element(ns + "PageFooter") is not { } footer || Unsized(footer) ||
            Twips(footer, "Height") != box.EndSection!.HeightTwips) return false;

        var item = Only(Sources(band, ns)[Placement(box, 0, table)]);
        if (item == null || formatted.Contains((string?)item.Attribute("Name") ?? "") ||
            item.Element(ns + "ToolTip") != null || item.Element(ns + "Visibility") != null ||
            item.Element(ns + "ZIndex") != null || !string.Equals(item.Element(ns + "Style")?.Element(ns + "BackgroundColor")?.Value,
                box.Format.BackColor, StringComparison.OrdinalIgnoreCase)) return false;
        item.Add(new XElement(ns + "ToolTip", prefix + "Fill|" + box.EndBottomTwips.ToString(CultureInfo.InvariantCulture)));
        return true;
    }

    private static ILookup<(string, decimal?, decimal?, decimal?, decimal?), XElement> Sources(XElement? band, XNamespace ns) =>
        (band?.Element(ns + "ReportItems")?.Elements() ?? [])
        .Where(e => e.Name.LocalName is "Line" or "Rectangle" && e.Element(ns + "ReportItems") == null)
        .ToLookup(e => (e.Name.LocalName, Twips(e, "Left"), Twips(e, "Top"), Twips(e, "Width"), Twips(e, "Height")));

    // The main report's body starts below the page header rows that its table repeats on
    // every page, and at the top margin (below a page header outside the table) on a page
    // where none of them prints. Rows kept at the bottom of each page move the body bottom,
    // so such a report keeps drawings on one page. A row that cannot grow ends at its own
    // height even where a drawing in it reaches lower: a page header box drawn into the page
    // footer prints taller than its row, and the body still starts below the row (SP40 case
    // S2-head-x60 of the review of PR #141 at f71025b starts the frame's piece at 52.1).
    private void MarkBody(XDocument doc, string? hideFooter)
    {
        XNamespace ns = doc.Root!.Name.Namespace;
        if (doc.Descendants(ns + "TableGroup").FirstOrDefault()?.Parent?.Parent is not { } table || table.Name != ns + "Table"
            || table.Element(ns + "Custom")?.Elements().Any(e => e.Name.LocalName == "FooterRowsAtBottomOfPage") == true)
            return;
        var pageHeader = doc.Root.Element(ns + "PageHeader");
        if (Twips(doc.Root, "TopMargin") is not { } top || (pageHeader is null ? 0 : Twips(pageHeader, "Height")) is not { } height)
            return;
        if (table.Element(ns + "Header") is { } header)
        {
            if (!Repeats(header, ns) || HeaderRowBands(header, ns) is not { } rows) return;
            foreach (var row in rows)
            {
                var tableRow = row.Ancestors(ns + "TableRow").First();
                string fixedHeight = !Unsized(tableRow) && Twips(tableRow, "Height") is { } rowTwips
                    ? (rowTwips / 20).ToString(CultureInfo.InvariantCulture) : "";
                row.Add(new XElement(ns + "ToolTip", prefix + "P|" + fixedHeight));
            }
        }
        fixedBodyTop = (float)((top + height) / 20);
        var pageFooter = doc.Root.Element(ns + "PageFooter");
        pageFooterPrints = pageFooter != null && Twips(pageFooter, "Height") > 0;
        if (pageFooter != null && pageFooterPrints && hideFooter != null)
        {
            // Let the engine evaluate the section condition with the page's own
            // logical number and total, independently of individual object visibility.
            conditionalFooter = true;
            var items = pageFooter.Element(ns + "ReportItems");
            if (items == null) pageFooter.Add(items = new XElement(ns + "ReportItems"));
            items.Add(new XElement(ns + "Textbox", new XAttribute("Name", "RptStudioFooter_" + prefix),
                new XElement(ns + "Width", "0.01pt"), new XElement(ns + "Height", "0pt"),
                new XElement(ns + "Value", ""), new XElement(ns + "ToolTip", prefix + "B|"),
                new XElement(ns + "Visibility", new XElement(ns + "Hidden", hideFooter))));
        }
    }

    private static bool Repeats(XElement? header, XNamespace ns) =>
        string.Equals(header?.Element(ns + "RepeatOnNewPage")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    // The item that spans each row of a table header: a positioned band, or the text box an
    // empty section prints as. Null when a row is laid out as a grid of cells.
    private static List<XElement>? HeaderRowBands(XElement header, XNamespace ns)
    {
        var bands = new List<XElement>();
        foreach (var row in header.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [])
        {
            var item = Only(Only(row.Element(ns + "TableCells")?.Elements(ns + "TableCell"))?.Element(ns + "ReportItems")?.Elements());
            if (item is null || item.Element(ns + "ToolTip") != null || item.Element(ns + "Top") is { } && Twips(item, "Top") != 0
                || item.Name == ns + "Textbox" && item.Element(ns + "Height") != null || item.Name != ns + "Rectangle" && item.Name != ns + "Textbox")
                return null;
            bands.Add(item);
        }
        return bands.Count > 0 ? bands : null;
    }

    private static int ClippedWidth(ShapeObject s, int clipWidth) =>
        clipWidth > 0 && s.Bounds.Left + s.Bounds.Width > clipWidth
            ? Math.Max(0, clipWidth - s.Bounds.Left)
            : s.Bounds.Width;

    // Locate the line as the converter emitted it. A wide line was flattened and its
    // top moved down by half a stroke. Leave that fallback alone until both ends print.
    private static decimal StartShiftTwips(ShapeObject s) =>
        NativeShapeModel.IsDiagonalInSap(s) && s.Bounds.Width >= s.Bounds.Height
            ? Math.Max(5, s.Format.BorderWidthTwips) / 2m : 0;

    private static (string, decimal?, decimal?, decimal?, decimal?) Placement(ShapeObject s, int clipWidth, XElement? table = null)
    {
        // Free-form rows store the left edge relative to the table. The source design,
        // clipping boundary and objects in the report body use the report's origin.
        decimal left = table == null ? s.Bounds.Left : Math.Max(0, s.Bounds.Left - (Twips(table, "Left") ?? 0));
        int width = ClippedWidth(s, clipWidth);
        if (NativeShapeModel.IsDiagonalInSap(s) && width >= s.Bounds.Height)
            return ("Line", left, s.Bounds.Top + StartShiftTwips(s), width, 0);
        return (s is LineObject ? "Line" : "Rectangle", left, s.Bounds.Top,
            s is LineObject && s.Bounds.Height > width ? 0 : width, s.Bounds.Height);
    }

    // A single positioned table row maps its sole inner rectangle to the section origin.
    // Grid cells, split bands and different converter layouts retain their native fallback.
    private static XElement? PositionedBand(XElement? band, XNamespace ns) =>
        PositionedRow(Only(PrintingRows(band, ns)), ns);

    // The rows of a table band without those of its suppressed sections. The converter hides
    // such a row outright; a row that a condition hides can print and stays.
    private static IEnumerable<XElement> PrintingRows(XElement? band, XNamespace ns) =>
        (band?.Element(ns + "TableRows")?.Elements(ns + "TableRow") ?? [])
        .Where(row => row.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value != "true");

    private static XElement? ChildFooterBand(XElement tableGroup, XNamespace ns, int index, int height)
    {
        // The same table footer also holds the empty-data fallback rows.
        // Match only the two positioned rows with their own horizontal rule.
        var rows = tableGroup.Parent?.Parent?.Element(ns + "Footer")?.Element(ns + "TableRows")?
            .Elements(ns + "TableRow").Where(row => PositionedRow(row, ns)?.Element(ns + "ReportItems")?
                .Elements(ns + "Line").ToArray() is [var line] && Twips(line, "Height") == 0 && Twips(line, "Width") > 0
                && ((string?)line.Attribute("Name"))?.EndsWith("_NoRows", StringComparison.Ordinal) != true).ToArray();
        return rows?.Length == 2 && Twips(rows[index], "Height") == height ? PositionedRow(rows[index], ns) : null;
    }

    private static XElement? PositionedRow(XElement? row, XNamespace ns)
    {
        var cell = Only(row?.Element(ns + "TableCells")?.Elements(ns + "TableCell"));
        var item = Only(cell?.Element(ns + "ReportItems")?.Elements());
        return item?.Name == ns + "Rectangle" && item.Element(ns + "ReportItems") != null &&
            (item.Element(ns + "Top") == null || Twips(item, "Top") == 0) ? item : null;
    }

    // The item that marks a single-row footer or detail: its positioned band or an empty cell that
    // no conditional format addresses (RowMark). A footer with objects is a positioned band
    // (PrintBandPlaces); one without an object and a detail are rows of cells. Where the row has no such cell, and no
    // cell can grow or holds a subreport or table, wrap is set and the text box of the first
    // cell that holds one, filling the cell, is returned: the band that wraps it marks the
    // footer (WrapInBand). SP40 draws the drawings to a footer in which every cell prints (the
    // review of a8a7a1f, fixes-vs-sap/sap: TwoColumnTotal, FullFooterCounter and
    // FullFooterCounterSpan), each with a text box in its first cell. A footer whose first cell
    // holds a picture is not measured; that SP40 draws to it as well is an inference.
    // With growing set, an empty cell gives the printed top of a row that can grow. A cell that prints
    // does not: in a band of the design height it would lose its place, fill and borders in the grown row.
    private static XElement? EndpointBand(XElement? band, XNamespace ns, int heightTwips, HashSet<string> formatted, out bool wrap,
        bool countedChild = false, bool growing = false)
    {
        wrap = false;
        var row = countedChild ? PrintVisibleRecords.CountedBandRow(band, ns) : Only(PrintingRows(band, ns));
        if (PositionedRow(row, ns) is { } rectangle) return rectangle;
        if (row is null || Twips(row, "Height") != heightTwips) return null;
        if (RowMark(row, ns, formatted, growing: growing) is { } mark) return mark;
        if (Unsized(row)) return null;
        var item = row.Element(ns + "TableCells")?.Elements(ns + "TableCell")
            .Select(cell => Only(cell.Element(ns + "ReportItems")?.Elements()))
            .FirstOrDefault(box => box?.Name == ns + "Textbox" && box.Element(ns + "Top") == null && box.Element(ns + "Height") == null);
        wrap = item is not null;
        return item;
    }

    // A group footer without an object, printed as a row of two or more empty cells. Main extends
    // drawings only to a footer printed as one band or as one cell.
    private static bool FooterOfCells(XElement? band, XNamespace ns) =>
        PositionedBand(band, ns) is null
        && Only(PrintingRows(band, ns))?.Element(ns + "TableCells")?.Elements(ns + "TableCell").Skip(1).Any() == true;

    private const string CellBand = "RptStudioGroupFooter";

    // The text box that WrapInBand put in a band. It keeps the cell's fill, the band has none.
    internal static XElement? CellInBand(XElement item) =>
        ((string?)item.Attribute("Name"))?.StartsWith(CellBand, StringComparison.Ordinal) == true
            ? Only(item.Element(item.Name.Namespace + "ReportItems")?.Elements()) : null;

    // Put a styleless band in the place of a text box that fills its table cell, and the text
    // box inside it at the cell's size, so the text prints where it printed in the cell. This
    // is the layout the converter writes for a section printed as one band. Null, with nothing
    // changed, when the cell's size is not known.
    private static XElement? WrapInBand(XElement box, XNamespace ns)
    {
        double width = PrintLineLimits.FrameWidth(box);
        if (width <= 0 || box.Ancestors(ns + "TableRow").FirstOrDefault()?.Element(ns + "Height")?.Value is not { } height)
            return null;
        var names = box.Document!.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        string name;
        do name = CellBand + (++next).ToString(CultureInfo.InvariantCulture); while (names.Contains(name));
        var band = new XElement(ns + "Rectangle", new XAttribute("Name", name));
        box.ReplaceWith(band);
        box.SetElementValue(ns + "Left", "0pt");
        box.SetElementValue(ns + "Top", "0pt");
        box.SetElementValue(ns + "Width", width.ToString("R", CultureInfo.InvariantCulture) + "pt");
        box.SetElementValue(ns + "Height", height);
        band.Add(new XElement(ns + "ReportItems", box));
        return band;
    }

    // The item to tag in each row of a table band that can print. Null when one of them has
    // nothing to tag, empty when none can print.
    private static List<XElement>? RowMarks(XElement band, XNamespace ns, HashSet<string> formatted, bool embedded)
    {
        var marks = new List<XElement>();
        var rows = PrintingRows(band, ns).ToArray();
        foreach (var row in rows)
        {
            if (RowMark(row, ns, formatted, singleHeader: !embedded && rows.Length == 1) is not { } mark) return null;
            marks.Add(mark);
        }
        return marks;
    }

    // An item that spans a table row and can carry a tag: the rectangle that holds the objects
    // of a section printed as one band or, in a row of cells, the first empty cell that no
    // conditional format addresses, a text box with no value, link, bookmark, tooltip or
    // visibility. In a single repeated header the cell around a growing name can instead
    // mark its printed height. An empty cell can still print a fill or a border, its own or
    // its section's colour; the tag changes neither. A cell that a conditional format addresses
    // is never chosen: the pass for print-time formulas refuses a placement that carries a tag,
    // and would then print none of the report's print-time values. Null when the row has none.
    private static XElement? RowMark(XElement row, XNamespace ns, HashSet<string> formatted, bool singleHeader = false, bool spareCell = false,
        bool growing = false)
    {
        var items = row.Element(ns + "TableCells")?.Elements(ns + "TableCell")
            .Select(cell => Only(cell.Element(ns + "ReportItems")?.Elements())).ToArray() ?? [];
        if (items is [{ } band] && band.Name == ns + "Rectangle" && band.Element(ns + "ReportItems") != null
            && (band.Element(ns + "Top") == null || Twips(band, "Top") == 0))
            return !spareCell && band.Element(ns + "ToolTip") == null ? band : null;
        if (Unsized(row) && (!growing || HoldsRegion(row)))
        {
            // OuterGridRepeatCanGrow: an empty neighbour keeps the design height.
            // Only the cell that contains the growing name gives its printed bottom.
            if (!singleHeader) return null;
            var content = items.Where(i => i?.Name != ns + "Textbox" ||
                !string.IsNullOrEmpty(i.Element(ns + "Value")?.Value)).ToArray();
            if (content is not [{ } cell] || cell.Name != ns + "Rectangle" ||
                cell.Elements().Any(e => e.Name != ns + "ReportItems") ||
                formatted.Contains((string?)cell.Attribute("Name") ?? "") ||
                Only(cell.Element(ns + "ReportItems")?.Elements()) is not { } text || text.Name != ns + "Textbox" ||
                !string.Equals(text.Element(ns + "CanGrow")?.Value, "true", StringComparison.OrdinalIgnoreCase)) return null;
            return cell;
        }
        return items.Where(item => item is not null && item.Name == ns + "Textbox"
            && string.IsNullOrEmpty(item.Element(ns + "Value")?.Value)
            && !formatted.Contains((string?)item.Attribute("Name") ?? "")
            && !item.Elements().Any(e => e.Name.LocalName is "Top" or "Height" or "ToolTip" or "Bookmark" or "Action"
                or "Visibility" or "ZIndex")).Skip(spareCell ? 1 : 0).FirstOrDefault();
    }

    // A row with a cell that can grow or holds a subreport or table: its printed height is not
    // the converter's. A fixed-height endpoint cannot be inferred from its design height.
    private static bool Unsized(XElement row) =>
        HoldsRegion(row) || row.Descendants().Any(n => n.Name.LocalName == "CanGrow" && n.Value.Equals("true", StringComparison.OrdinalIgnoreCase));

    private static bool HoldsRegion(XElement row) =>
        row.Descendants().Any(n => n.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix");

    // The item of a single-row band that already ends the drawings of another group.
    private XElement? EndMark(XElement? band, XNamespace ns) =>
        Only(PrintingRows(band, ns))?.Element(ns + "TableCells")?.Elements(ns + "TableCell")
            .Select(cell => Only(cell.Element(ns + "ReportItems")?.Elements()))
            .FirstOrDefault(item => item?.Element(ns + "ToolTip")?.Value.StartsWith("=\"" + prefix + "F|", StringComparison.Ordinal) == true);

    private static decimal? Twips(XElement item, string name)
    {
        var value = item.Element(item.Name.Namespace + name)?.Value;
        return value != null && value.EndsWith("pt", StringComparison.Ordinal) &&
            decimal.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var points) ? points * 20 : null;
    }

    private static XElement? Only(IEnumerable<XElement>? items) => items?.Take(2).ToArray() is [var single] ? single : null;

    private void Tag(XElement item, string role, int scopeId, string? rowParam, string key)
    {
        string scopeText = scopeId.ToString(CultureInfo.InvariantCulture);
        string expression = rowParam is null
            ? $"=\"{prefix}{role}|{scopeText}|0|\" & {key}"
            : $"=\"{prefix}{role}|{scopeText}|\" & Parameters!{rowParam}.Value & \"|\" & {key}";
        if (item.Element(item.Name.Namespace + "ToolTip") is { } first) first.Value += $" & \"{NextMark}\" & {expression[1..]}";
        else item.Add(new XElement(item.Name.Namespace + "ToolTip", expression));
    }

    private readonly record struct ScopeRow(int Frame, int ParentRow);
    private readonly record struct GroupKey(int ScopeId, int ParentRow, string Key);
    // Separates the marks of two groups whose drawings end at the same item.
    private const char NextMark = '\uE0F4';
    // Separates the values of nested groups. The values A|B and C differ from A and B|C.
    private const char NextValue = '\uE0F5';
    private static string GroupValues(IEnumerable<string> keys) => string.Join($" & \"{NextValue}\" & ", keys);
    private const int FooterAnchor = -1, FirstRowAnchor = -2;
    private sealed record Anchor(Page Page, int PageIndex, PageItem Item, int Shape);
    // A repeated header printed on a page: its group level, or -1 for a header row of a
    // subreport's table, and the value of its group.
    private sealed record HeaderBand(int Level, string Key, float Bottom);

    internal void Extend(Pages pages, PrintPaintOrder? paintOrder = null)
    {
        var wrappers = new Dictionary<ScopeRow, List<(int PageIndex, PageRectangle Item)>>();
        var groups = new Dictionary<GroupKey, List<Anchor>>();
        var points = new List<PageLine>();
        var shadows = new Dictionary<(GroupKey Group, int Shape), List<(int PageIndex, PageItem Item)>>();
        var headers = new Dictionary<(ScopeRow Table, int PageIndex), List<HeaderBand>>();
        var bodyTops = new Dictionary<int, float>();
        var bodyBottoms = new Dictionary<int, float>();
        var visibleFooters = conditionalFooter ? new bool[pages.Count] : null;
        var sortedPages = new HashSet<Page>();
        for (int n = 0; n < pages.Count; n++)
        {
            var page = pages[n];
            PageItem? footerMarker = null;
            foreach (PageItem item in page)
            {
                float itemBottom = item is PageLine edge ? Math.Max(edge.Y, edge.Y2) : item.Y + item.H;
                if (float.IsFinite(itemBottom) && (!bodyBottoms.TryGetValue(n, out float lowest) || itemBottom > lowest))
                    bodyBottoms[n] = itemBottom;
                string? tip = item.Tooltip;
                if (tip?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                item.Tooltip = string.Empty;
                foreach (string mark in tip[prefix.Length..].Split(NextMark + prefix))
                {
                    ReadOnlySpan<char> rest = mark;
                    int first = rest.IndexOf('|');
                    if (first <= 0) continue;
                    var role = rest[..first];
                    rest = rest[(first + 1)..];
                    if (visibleFooters != null && role.SequenceEqual("B"))
                    {
                        visibleFooters[n] = true;
                        footerMarker = item;
                        continue;
                    }
                    if (role.SequenceEqual("Fill") && item is PageRectangle background &&
                        int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int offset))
                    {
                        float height = pages.BottomOfPage + offset / 20f - background.Y;
                        if (float.IsFinite(height) && height > 0) background.H = height;
                        continue;
                    }
                    if (role.SequenceEqual("P"))
                    {
                        float rowBottom = float.TryParse(rest, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out float rowHeight)
                            ? item.Y + Math.Min(item.H, rowHeight) : item.Y + item.H;
                        if (item is PageRectangle or PageText && float.IsFinite(rowBottom))
                            bodyTops[n] = bodyTops.TryGetValue(n, out float above) ? Math.Max(above, rowBottom) : rowBottom;
                        continue;
                    }
                    if (role[0] is 'S' or 'F')
                    {
                        // Every drawing and footer band leaves its temporary layer, sorted below.
                        item.ZIndex = 0;
                        sortedPages.Add(page);
                    }

                    int second = rest.IndexOf('|');
                    if (second <= 0 || !int.TryParse(rest[..second], NumberStyles.None, CultureInfo.InvariantCulture, out int scopeId)
                        || (uint)scopeId >= (uint)scopes.Count)
                        continue;
                    rest = rest[(second + 1)..];

                    var scope = scopes[scopeId];
                    if (role.SequenceEqual("W"))
                    {
                        if (scope.Embedded && item is PageRectangle frame
                            && int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out int wrapperRow) && wrapperRow > 0)
                        {
                            var rowKey = new ScopeRow(scopeId, wrapperRow);
                            if (!wrappers.TryGetValue(rowKey, out var frames)) wrappers.Add(rowKey, frames = []);
                            frames.Add((n, frame));
                        }
                        continue;
                    }

                    int shape = role.SequenceEqual("T") ? FirstRowAnchor : FooterAnchor, level = -1;
                    bool header = role[0] is 'R' or 'H';
                    if (role[0] == 'R')
                    {
                        if (!int.TryParse(role[1..], NumberStyles.None, CultureInfo.InvariantCulture, out level)) continue;
                    }
                    else if (!role.SequenceEqual("H") && !role.SequenceEqual("F") && !role.SequenceEqual("T")
                        && (role.Length < 2 || role[0] is not ('S' or 'D')
                            || !int.TryParse(role[1..], NumberStyles.None, CultureInfo.InvariantCulture, out shape)
                            || (uint)shape >= (uint)scope.Spans.Count))
                    {
                        continue;
                    }

                    int third = rest.IndexOf('|');
                    if (third < 0) continue;
                    var rowSpan = rest[..third];
                    int parentRow = 0;
                    if (scope.Embedded)
                    {
                        if (!int.TryParse(rowSpan, NumberStyles.None, CultureInfo.InvariantCulture, out parentRow) || parentRow <= 0)
                            continue;
                    }
                    string key = rest[(third + 1)..].ToString();
                    if (header)
                    {
                        var at = (new ScopeRow(scopeId, parentRow), n);
                        if (item is not (PageRectangle or PageText) || !float.IsFinite(item.Y + item.H)) continue;
                        if (!headers.TryGetValue(at, out var bands)) headers.Add(at, bands = []);
                        bands.Add(new(level, key, item.Y + item.H));
                        continue;
                    }
                    var groupKey = new GroupKey(scopeId, parentRow, key);
                    if (role[0] == 'D')
                    {
                        if (!shadows.TryGetValue((groupKey, shape), out var strips)) shadows.Add((groupKey, shape), strips = []);
                        strips.Add((n, item));
                        continue;
                    }
                    if (!groups.TryGetValue(groupKey, out var anchors)) groups.Add(groupKey, anchors = []);
                    if (shape >= 0 && item is PageLine point && point.X == point.X2 && point.Y == point.Y2)
                        points.Add(point);
                    anchors.Add(new(page, n, item, shape));
                }
            }
            if (footerMarker != null) PrintedCellFormat.RemoveObject(page, footerMarker);
        }

        foreach (var (key, end) in CellEnds())
            if (groups.TryGetValue(key, out var anchors)) anchors.Add(end);

        // RDL sizes are quantized to 1/2540 inch. A native endpoint on the footer edge or
        // placement frame edge belongs on the actual edge even when rounding nudges it.
        const float rdlUnit = 72f / 2540;
        const float frameTolerance = rdlUnit * 1.5f;
        var extended = new Dictionary<Page, HashSet<PageItem>>();
        void Extended(Page page, PageItem item)
        {
            if (!extended.TryGetValue(page, out var drawings)) extended.Add(page, drawings = []);
            drawings.Add(item);
        }

        foreach (var (groupKey, group) in groups)
        {
            var scope = scopes[groupKey.ScopeId];
            List<(int PageIndex, PageRectangle Item)>? frames = null;
            if (scope.Embedded && !wrappers.TryGetValue(new ScopeRow(scope.Frame, groupKey.ParentRow), out frames)) continue;
            // A normal footer has one marker. With a hidden footer each printed row that
            // can be the group's last carries the marker, so use the last one in page order.
            var ends = group.Where(a => a.Shape == FooterAnchor);
            var footer = scope.EndAtLastRow ? ends.MaxBy(a => (a.PageIndex, a.Item.Y)) :
                ends.Take(2).ToArray() is [var single] ? single : null;
            if (footer?.Item is not (PageRectangle or PageText)) continue;
            var firstRow = group.Where(a => a.Shape == FirstRowAnchor).MinBy(a => (a.PageIndex, a.Item.Y));

            // The placement frame on a page: the parent row's subreport piece printed there.
            PageRectangle? FrameOn(int pageIndex) =>
                frames?.Where(f => f.PageIndex == pageIndex).Take(2).ToArray() is [var only] ? only.Item : null;
            bool Inside(PageItem item, PageRectangle box, float top, float bottom)
            {
                float right = item is PageLine l ? l.X2 : item.X + item.W;
                return top >= box.Y - frameTolerance && item.X >= box.X - frameTolerance
                    && right <= box.X + box.W + frameTolerance && bottom <= box.Y + box.H + frameTolerance;
            }
            // The bottom of the lowest header repeated on a page above this group: one of an
            // enclosing group of the same values, or a header row of the subreport's table.
            float HeadersAbove(int pageIndex)
            {
                float lowest = float.NegativeInfinity;
                if (headers.TryGetValue((new ScopeRow(scope.Frame, groupKey.ParentRow), pageIndex), out var bands))
                {
                    foreach (var band in bands)
                    {
                        if (band.Level < scope.Level && (band.Level < 0 || groupKey.Key.StartsWith(band.Key + NextValue, StringComparison.Ordinal)))
                            lowest = Math.Max(lowest, band.Bottom);
                    }
                }
                return lowest;
            }

            foreach (var matching in group.Where(a => a.Shape >= 0).GroupBy(a => a.Shape))
            {
                var starts = matching.OrderBy(a => a.PageIndex).ThenBy(a => a.Item.Y).ToArray();
                var start = starts[0];
                var span = scope.Spans[start.Shape];
                if (span.Kind is SpanKind.HeaderPoint or SpanKind.DetailPoint)
                {
                    // Only collapse a guide once its group has a real footer. The
                    // empty-data fallback above has no group to resolve.
                    if (span.Kind == SpanKind.DetailPoint || starts.Length == 1)
                        foreach (var anchor in starts)
                            if (anchor.Item is PageLine guide && guide.X == guide.X2) guide.Y2 = guide.Y;
                    continue;
                }
                var end = span.Kind is SpanKind.HeaderToDetail or SpanKind.HeaderToInnerFooter ? firstRow : footer;
                if (end == null || end.PageIndex != footer.PageIndex) continue;
                float offset = span.Offset / 20f;
                if (span.ToPrintedBottom || span.Offset == span.EndHeight && Math.Abs(offset - end.Item.H) <= rdlUnit)
                    offset = end.Item.H;
                float bottom = end.Item.Y + offset;
                if (offset > end.Item.H || !float.IsFinite(bottom)) continue;

                // A drop shadow's strips printed on a page with the box, or copies of the
                // first ones for a page that has none. They lie outside the box and meet only
                // its border, which has their colour, so whether they paint before or after
                // the box does not show.
                var shadow = shadows.GetValueOrDefault((groupKey, start.Shape));
                List<PageItem>? StripsOn(int pageIndex)
                {
                    if (shadow is not [var below, var right, ..]) return null;
                    var printed = shadow.Where(s => s.PageIndex == pageIndex).Select(s => s.Item).ToList();
                    return printed.Count switch
                    {
                        0 => [AddPiece(pages[pageIndex], below.Item, paintOrder), AddPiece(pages[pageIndex], right.Item, paintOrder)],
                        2 => printed,
                        _ => null,
                    };
                }
                void Shade(int pageIndex, PageItem box, List<PageItem>? strips)
                {
                    if (strips is null || !CastShadow(box, strips)) return;
                    foreach (var strip in strips) Extended(pages[pageIndex], strip);
                }

                // A drawing from a detail or an inner header starts only once. Keep
                // every original stroke unless the entire span resolves on one page.
                if (span.Kind is SpanKind.DetailToFooter or SpanKind.InnerHeaderToFooter)
                {
                    if (bottom <= start.Item.Y || starts.Any(a => a.PageIndex != footer.PageIndex ||
                        a.Item.X != start.Item.X || a.Item.Y >= footer.Item.Y || a.Item.GetType() != start.Item.GetType() ||
                        a.Item is PageLine l && l.X != l.X2)) continue;
                    if (start.Item is PageLine guide) guide.Y2 = bottom;
                    else if (start.Item is PageRectangle && span.Kind == SpanKind.InnerHeaderToFooter) start.Item.H = bottom - start.Item.Y;
                    else continue;
                    Extended(start.Page, start.Item);
                    foreach (var copy in starts.Skip(1)) PrintedCellFormat.RemoveObject(copy.Page, copy.Item);
                    continue;
                }

                if (starts.Length == 1 && start.PageIndex == footer.PageIndex)
                {
                    var item = start.Item;
                    if (bottom <= item.Y) continue;
                    if (scope.Embedded && (FrameOn(footer.PageIndex) is not { } box || !Inside(item, box, item.Y, bottom)))
                        continue;
                    // Embedded legacy guides follow a footer only in an unsplit placement.
                    if (span.OnePageOnly && frames is { Count: not 1 }) continue;
                    if (item is PageLine line && span.DiagonalWidthTwips > 0)
                    {
                        line.Y -= span.StartShiftPoints;
                        line.X2 = line.X + span.DiagonalWidthTwips / 20f;
                        line.Y2 = bottom;
                    }
                    else if (item is PageLine uprightLine && uprightLine.X == uprightLine.X2) uprightLine.Y2 = bottom;
                    else if (item is PageRectangle) item.H = bottom - item.Y;
                    else continue;
                    Extended(start.Page, item);
                    if (item is PageRectangle) Shade(start.PageIndex, item, StripsOn(start.PageIndex));
                    continue;
                }

                if (scope.SamePage || span.OnePageOnly || start.PageIndex >= footer.PageIndex || starts[^1].PageIndex > footer.PageIndex
                    || starts.Select(a => a.PageIndex).Distinct().Count() != starts.Length
                    || (span.DiagonalWidthTwips > 0
                        ? starts.Any(a => a.Item is not PageLine)
                        : start.Item is not (PageRectangle or PageLine) || start.Item is PageLine { } upright && upright.X != upright.X2))
                    continue;
                var pieces = new List<(int PageIndex, PageItem? Item, float Top, float Bottom)>();
                for (int n = start.PageIndex; n <= footer.PageIndex; n++)
                {
                    var anchor = starts.FirstOrDefault(a => a.PageIndex == n);
                    float top, pieceBottom;
                    if (scope.Embedded)
                    {
                        if (FrameOn(n) is not { } box) break;
                        top = anchor is not null ? anchor.Item.Y - span.StartShiftPoints : Math.Max(box.Y, HeadersAbove(n));
                        pieceBottom = n == footer.PageIndex ? bottom : box.Y + box.H;
                        if (!Inside(start.Item, box, top, pieceBottom)) break;
                    }
                    else
                    {
                        if (anchor is not null) top = anchor.Item.Y - span.StartShiftPoints;
                        else if (bodyTops.TryGetValue(n, out float bodyTop)) top = Math.Max(bodyTop, HeadersAbove(n));
                        else if (fixedBodyTop is { } fixedTop) top = Math.Max(fixedTop, HeadersAbove(n));
                        else break;
                        if (n == footer.PageIndex) pieceBottom = bottom;
                        else if (pageFooterPrints && (visibleFooters == null || visibleFooters[n])) pieceBottom = pages.BottomOfPage;
                        else if (!bodyBottoms.TryGetValue(n, out pieceBottom)) break;
                    }
                    if (!float.IsFinite(top) || !float.IsFinite(pieceBottom) || pieceBottom <= top) break;
                    pieces.Add((n, anchor?.Item, top, pieceBottom));
                }
                if (pieces.Count != footer.PageIndex - start.PageIndex + 1) continue;

                foreach (var (n, existing, top, pieceBottom) in pieces)
                {
                    var page = pages[n];
                    var strips = start.Item is PageRectangle ? StripsOn(n) : null;
                    var item = existing ?? AddPiece(page, start.Item, paintOrder);
                    if (item is PageLine line)
                    {
                        if (span.DiagonalWidthTwips > 0) line.X2 = line.X + span.DiagonalWidthTwips / 20f;
                        line.Y = top;
                        line.Y2 = pieceBottom;
                    }
                    else
                    {
                        item.Y = top;
                        item.H = pieceBottom - top;
                    }
                    Extended(page, item);
                    Shade(n, item, strips);
                }
            }
        }

        // A recovered W0 H0 line has no local stroke to fall back to.
        // Omit its point if the printer could not resolve the span.
        foreach (var point in points.Where(p => p.Y == p.Y2))
            PrintedCellFormat.RemoveObject(point.Page, point);

        foreach (var page in sortedPages.Union(extended.Keys))
            page.SortPageItems();
        ExtendToFooters(pages);
    }

    // A copy of the drawing for a page that holds none of its own. Its passing layer makes
    // the page sort its items, so the copy can move behind the text it overlaps.
    private static PageItem AddPiece(Page page, PageItem source, PrintPaintOrder? paintOrder)
    {
        var piece = (PageItem)source.Clone();
        int layer = piece.ZIndex;
        piece.ZIndex = layer == int.MaxValue ? int.MinValue : int.MaxValue;
        page.AddObject(piece);
        piece.ZIndex = layer;
        piece.X = source.X;
        if (piece is PageLine line && source is PageLine sourceLine) line.X2 = sourceLine.X2;
        paintOrder?.CopyMark(source, piece);
        return piece;
    }

    // Crystal casts a box's drop shadow from each of its pieces: the piece moved 3pt right
    // and down, in the box's line colour, where the box does not cover it. That is a strip
    // below the piece and one to its right.
    private static bool CastShadow(PageItem box, List<PageItem> strips)
    {
        const float offset = 3;
        if (box.SI is not { } boxStyle || strips is not [var below, var right] || below.SI is null || right.SI is null)
            return false;
        foreach (var strip in strips)
        {
            strip.SI = (StyleInfo)strip.SI.Clone();
            strip.SI.BackgroundColor = boxStyle.BColorLeft;
        }
        (below.X, below.Y, below.W, below.H) = (box.X + offset, box.Y + box.H, box.W, offset);
        (right.X, right.Y, right.W, right.H) = (box.X + box.W, box.Y + offset, offset, box.H);
        return true;
    }
}
