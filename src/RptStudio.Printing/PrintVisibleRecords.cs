using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal counts the visible details on each physical page. The renderer checks a row's
// visibility when measuring it and again when printing it, possibly on the following page.
internal sealed class PrintVisibleRecords : IDisposable
{
    private sealed class GroupSpan(int startRow, int startPage, int level, bool startedMidPage, bool kept)
    {
        internal int StartRow { get; } = startRow;
        internal int StartPage { get; set; } = startPage;
        internal int EndPage { get; set; } = startPage;
        internal int Level { get; } = level;
        internal bool StartedMidPage { get; set; } = startedMidPage;
        internal bool HadInternalCountedBreak { get; set; }
        internal bool Kept { get; } = kept;
    }

    private sealed class Counter
    {
        private int firstPage, page, lastRow, visibleRows, beforeRow, firstRowOnPage;
        private int breakPage, breakRow, breakLevel;
        private bool requested;
        private readonly List<(int Row, int FollowingPage)> openings = [];
        internal int ClosedFromLevel { get; set; } = int.MaxValue;
        private readonly Dictionary<int, GroupSpan> openGroups = [];
        private readonly List<GroupSpan> finishedGroups = [];

        internal bool BreakBefore(int row, int physicalPage, int limit, bool visible, bool boundary, int headerLevel, int keptRows,
            bool forcePhysicalKeep, bool recordSpans)
        {
            if (firstPage == 0) firstPage = physicalPage;
            if (page != physicalPage || row < lastRow)
            {
                // A break at the preceding row placed that record on the new page, even
                // when the renderer advanced directly to this row without rechecking it.
                visibleRows = physicalPage == page + 1 && row > lastRow && requested ? 1 : 0;
                page = physicalPage;
                lastRow = 0;
                firstRowOnPage = row;
            }
            if (firstRowOnPage == 0) firstRowOnPage = row;
            if (row != lastRow)
            {
                beforeRow = visibleRows;
                if (visible) visibleRows++;
                lastRow = row;
                requested = false;
            }
            // After a full page, an opening group starts the next page even when its
            // first detail is hidden. Trailing hidden details leave the closing footer in place.
            // The first page fills to its limit. A kept group that would overflow the
            // remaining records on a later page opens a new one before its own header.
            bool exceedsLimit = boundary && beforeRow >= limit && (headerLevel >= 0 || visible);
            bool keptOverflow = keptRows > 0 && physicalPage > firstPage && beforeRow > 0 && keptRows > limit - beforeRow;
            bool emit = forcePhysicalKeep || limit > 0 && (keptOverflow || exceedsLimit);
            if (emit)
            {
                requested = visible;
                (breakPage, breakRow, breakLevel) = (physicalPage, row, headerLevel < 0 ? int.MaxValue : headerLevel);
            }
            if (recordSpans)
            {
                int actualPage = emit ? physicalPage + 1 : physicalPage;
                if (headerLevel >= 0)
                {
                    if (openGroups.TryGetValue(headerLevel, out var same) && same.StartRow == row)
                    {
                        same.StartPage = actualPage;
                        if (actualPage > same.EndPage) same.EndPage = actualPage;
                        same.StartedMidPage = !emit && (beforeRow > 0 || row > firstRowOnPage);
                    }
                    else
                    {
                        foreach (int level in openGroups.Keys.Where(l => l >= headerLevel).ToArray())
                        {
                            finishedGroups.Add(openGroups[level]);
                            openGroups.Remove(level);
                        }
                        bool startedMidPage = !emit && (beforeRow > 0 || row > firstRowOnPage);
                        openGroups[headerLevel] = new GroupSpan(row, actualPage, headerLevel, startedMidPage, keptRows >= 0);
                    }
                    foreach (var ancestor in openGroups.Values.Where(g => g.Level < headerLevel))
                    {
                        if (emit && row > ancestor.StartRow) ancestor.HadInternalCountedBreak = true;
                        if (actualPage > ancestor.EndPage) ancestor.EndPage = actualPage;
                    }
                }
                else
                {
                    foreach (var open in openGroups.Values)
                    {
                        if (emit && row > open.StartRow) open.HadInternalCountedBreak = true;
                        if (actualPage > open.EndPage) open.EndPage = actualPage;
                    }
                }
            }
            return emit;
        }

        internal void ObservePage(int physicalPage, int headerLevel)
        {
            foreach (var open in openGroups.Values)
                if ((headerLevel < 0 || open.Level <= headerLevel) && physicalPage > open.EndPage)
                    open.EndPage = physicalPage;
        }

        internal GroupSpan? FindSpan(int level, int startRow) =>
            finishedGroups.Concat(openGroups.Values).FirstOrDefault(g => g.Level == level && g.StartRow == startRow);

        internal GroupSpan? EarliestPhysicalSplit(
            HashSet<(string Scope, int Instance, int Level, int Row)> existing,
            HashSet<(string Scope, int Instance, int Level, int Row)> rejected,
            bool allowTentativeFirstRow, string scope, int instance)
        {
            GroupSpan? best = null;
            foreach (var g in finishedGroups.Concat(openGroups.Values))
            {
                if (!g.Kept || g.HadInternalCountedBreak || g.EndPage <= g.StartPage) continue;
                if (!g.StartedMidPage && (!allowTentativeFirstRow || g.StartRow != 1)) continue;
                var key = (scope, instance, g.Level, g.StartRow);
                if (existing.Contains(key) || rejected.Contains(key)) continue;
                if (best == null || (g.StartPage, g.StartRow, g.Level).CompareTo((best.StartPage, best.StartRow, best.Level)) < 0)
                    best = g;
            }
            return best;
        }

        internal void Enter(int row, int page, int level)
        {
            // The original non-repeating group is entered before its real header.
            // Once a nested group or its detail was reached, a natural break at this
            // first record must not draw the ancestor again on the following page.
            for (int i = 0; i < openings.Count && (level < 0 || i < level); i++)
                if (openings[i] == (row, 0)) openings[i] = (row, page);
            if (level < 0) return;
            while (openings.Count <= level) openings.Add(default);
            openings[level] = (row, 0);
        }

        internal bool OpenedBelow(int row, int page, int level)
        {
            if (row == breakRow && page == breakPage + 1 && level < breakLevel) return true;
            if (level >= openings.Count) return false;
            var (openedRow, followingPage) = openings[level];
            return row == openedRow && followingPage > 0 && followingPage < page;
        }
    }

    private static readonly AsyncLocal<PrintVisibleRecords?> Active = new();
    private readonly PrintVisibleRecords? previous;
    private readonly Dictionary<(string Scope, int Instance), Counter> counters = [];
    private const string RepeatingBreak = "RptStudioRepeatingBreak", KeptGroup = "RptStudioKeptVisibleGroup";
    internal const string FinalGroup = "RptStudioFinalGroup";
    private readonly HashSet<string> keptScopes = [];
    private readonly HashSet<string> orderedScopes = [];
    private readonly HashSet<string> managedKeepScopes = [];
    private readonly HashSet<(string Scope, int Instance, int Level, int Row)> physicalKeepBreaks = [];
    private readonly HashSet<(string Scope, int Instance, int Level, int Row)> rejectedPhysicalKeepBreaks = [];
    private (string Scope, int Instance, int Level, int Row, int PreviousSpan)? pendingPhysicalKeep;
    private readonly record struct NaturalRow(int Page, bool Visible, bool OpensGroup);
    private readonly Dictionary<(string Scope, int Instance), (int Limit, List<NaturalRow> Rows)> measuredRows = [];
    internal bool NeedsNaturalPages => keptScopes.Count > 0;
    private bool MeasuringNaturalPages { get; set; }
    private bool MeasuringPhysicalKeep { get; set; }
    private int physicalKeepPasses;
    private const int MaxPhysicalKeepPasses = 64;
    internal bool NeedsPhysicalKeepPass => managedKeepScopes.Count > 0 && physicalKeepPasses < MaxPhysicalKeepPasses;
    internal void BeginNaturalPages() => MeasuringNaturalPages = true;
    internal void EndNaturalPages()
    {
        MeasuringNaturalPages = false;
        foreach (var (key, measure) in measuredRows)
        {
            if (measure.Limit == 0)
            {
                // A kept group that still spans pages after the renderer retried it
                // cannot fit on one sheet. Let it use the room on the current page.
                int start = 0, openingPage = 0;
                for (int index = 0; index < measure.Rows.Count; ++index)
                {
                    var observed = measure.Rows[index];
                    if (observed.OpensGroup) (start, openingPage) = (index + 1, observed.Page);
                    if (openingPage == 0 || observed.Page <= openingPage) continue;
                    rejectedPhysicalKeepBreaks.Add((key.Scope, key.Instance, 0, start));
                    managedKeepScopes.Add(key.Scope);
                    openingPage = 0;
                }
                continue;
            }
            // The renderer may lay a kept group on one page and retry it on the next.
            // Only the last page observed for each record belongs to the printed group.
            int page = 0, count = 0;
            // Once any full page has a following record, this report also needs
            // record-count breaks. Blank detail rows alone do not start another page.
            bool reachedLimit = false;
            foreach (var row in measure.Rows)
            {
                if (page != row.Page) { page = row.Page; count = 0; }
                if (reachedLimit && (row.Visible || row.OpensGroup)) managedKeepScopes.Add(key.Scope);
                if (row.Visible && ++count >= measure.Limit) reachedLimit = true;
            }
        }
        measuredRows.Clear();
        Reset();
    }

    internal void BeginPhysicalKeepPass()
    {
        MeasuringPhysicalKeep = true;
        physicalKeepPasses++;
        Reset();
    }

    internal bool EndPhysicalKeepPass()
    {
        MeasuringPhysicalKeep = false;
        if (pendingPhysicalKeep is { } pending)
        {
            pendingPhysicalKeep = null;
            var moved = counters.TryGetValue((pending.Scope, pending.Instance), out var counter)
                ? counter.FindSpan(pending.Level, pending.Row) : null;
            if (moved == null || moved.EndPage - moved.StartPage >= pending.PreviousSpan)
            {
                var key = (pending.Scope, pending.Instance, pending.Level, pending.Row);
                physicalKeepBreaks.Remove(key);
                rejectedPhysicalKeepBreaks.Add(key);
                Reset();
                return true;
            }
        }
        bool allowTentative = physicalKeepPasses < MaxPhysicalKeepPasses - 1;
        (string Scope, int Instance, GroupSpan Span)? best = null;
        foreach (var (key, counter) in counters)
        {
            if (counter.EarliestPhysicalSplit(physicalKeepBreaks, rejectedPhysicalKeepBreaks, allowTentative, key.Scope, key.Instance) is not { } split) continue;
            if (best == null || (split.StartPage, key.Instance, split.StartRow, split.Level)
                .CompareTo((best.Value.Span.StartPage, best.Value.Instance, best.Value.Span.StartRow, best.Value.Span.Level)) < 0)
                best = (key.Scope, key.Instance, split);
        }
        Reset();
        if (best == null) return false;
        physicalKeepBreaks.Add((best.Value.Scope, best.Value.Instance, best.Value.Span.Level, best.Value.Span.StartRow));
        if (!best.Value.Span.StartedMidPage)
            pendingPhysicalKeep = (best.Value.Scope, best.Value.Instance, best.Value.Span.Level, best.Value.Span.StartRow,
                best.Value.Span.EndPage - best.Value.Span.StartPage);
        return true;
    }

    private const string RdlType = "RptStudio.Printing.PrintVisibleRecords";

    // The break inserted ahead of a single physical row has no drawing coordinates.
    internal static XElement? CountedBandRow(XElement? band, XNamespace ns) =>
        band?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() is [var probe, var row]
        && (string?)probe.Element(ns + "Height") == "0pt"
        && probe.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.StartsWith("=Not (" + RdlType + ".BreakBefore(", StringComparison.Ordinal) == true
            ? row : null;

    static PrintVisibleRecords() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintVisibleRecords));
    internal PrintVisibleRecords() { previous = Active.Value; Active.Value = this; }
    public void Dispose() => Active.Value = previous;
    internal void Reset() => counters.Clear();

    internal static int GroupedLimit(ReportDefinition report, Section[] details)
    {
        if (details.FirstOrDefault() is not { NewPageAfterRecords: > 0, NewPageAfterRecordsFormula: null } first) return 0;
        // The converter already emits its boundary for reports without printed group headers.
        return report.Sections.Any(s => s.Type == SectionType.GroupHeader && (!s.Suppress || s.SuppressFormula != null) && s.HeightTwips > 0)
            ? first.NewPageAfterRecords : 0;
    }

    private static string Invocation(string scope)
    {
        string instance = scope == "Report" ? "0" : $"CInt(First(Fields!{RdlConverter.RowSentinelDataSetName}.Value, \"{RdlConverter.RowSentinelDataSetName}\"))";
        return $"\"{scope.Replace("\"", "\"\"")}\", {instance}";
    }

    private static string Position(string scope) =>
        $"{Invocation(scope)}, CInt(RowNumber(\"Table1\")), Globals!OverallPageNumber";

    internal static XElement Insert(XElement table, XElement[] rows, int detailBands, string scope, int limit, Func<string, XElement> makeBreak, Func<string> newName)
    {
        XNamespace ns = table.Name.Namespace;
        var hidden = rows.Take(detailBands).Select(r => r.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=')).ToArray();
        string visible = hidden.Any(h => h == null) ? "True" : $"Not ({string.Join(" AndAlso ", hidden.Select(h => $"({h})"))})";
        // The detail's level is -1: RDL takes it as "-1", whatever the machine's minus sign.
        string arguments = FormattableString.Invariant($"{Position(scope)}, {limit}, {visible}");
        string At(string boundary, int level, string groupRows = "0") =>
            FormattableString.Invariant($"{RdlType}.BreakBefore({arguments}, {boundary}, {level}, {groupRows})");
        // The first group opening on this record owns the boundary. When every open
        // group began earlier, the detail opens the new page and its headers stay put.
        string boundary = "True";
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        bool repeat = groups.Any(g => (bool?)g.Element(ns + "Header")?.Element(ns + "RepeatOnNewPage") == true);
        int headerLevel = 0;
        bool hasKeptAncestor = false;
        foreach (var group in groups)
        {
            if (group.Element(ns + "Header")?.Element(ns + "TableRows") is not { } headers ||
                (string?)group.Element(ns + "Grouping")?.Attribute("Name") is not { } groupName) continue;
            bool kept = (bool?)group.Element(ns + "KeepTogether") == true;
            if (kept) group.SetAttributeValue(KeptGroup, "true");
            hasKeptAncestor |= kept;
            // A kept child's size must come from its current, filtered group. The renderer
            // can retry a growing child on another page between measurement and printing.
            string groupSize = visible == "True" ? $"CountRows(\"{groupName}\")" :
                $"Sum(IIf({visible}, 1, 0), \"{groupName}\")";
            int level = headerLevel++;
            string condition = At(boundary, level, kept ? $"CInt({groupSize})" : "-1");
            var row = makeBreak(condition);
            if (repeat) row.SetAttributeValue(RepeatingBreak, newName());
            headers.AddFirst(row);
            if (hasKeptAncestor && group.Element(ns + "Footer")?.Element(ns + "TableRows") is { } footerRows)
                foreach (var footerRow in footerRows.Elements(ns + "TableRow"))
                    AttachPageObserver(footerRow, scope, level);
            boundary = $"RowNumber(\"{groupName}\") > 1";
        }
        if (groups.Any(g => g.Attribute(KeptGroup) != null))
            foreach (var detailRow in rows.Take(detailBands))
                AttachPageObserver(detailRow, scope, -1);
        var detailBreak = makeBreak(At(boundary, -1, "-1"));
        rows[0].AddBeforeSelf(detailBreak);
        return detailBreak;
    }

    private static void AttachPageObserver(XElement row, string scope, int level)
    {
        AddVisibilityCheck(row, FormattableString.Invariant($"{RdlType}.ObservePage({Invocation(scope)}, Globals!OverallPageNumber, {level})"));
    }

    private static void AddVisibilityCheck(XElement item, string observe)
    {
        var ns = item.Name.Namespace;
        var visibility = item.Element(ns + "Visibility");
        if (visibility == null) item.Add(visibility = new XElement(ns + "Visibility"));
        var hidden = (string?)visibility.Element(ns + "Hidden");
        visibility.SetElementValue(ns + "Hidden", hidden is null or "false" ? "=" + observe :
            $"=({hidden.TrimStart('=')}) OrElse {observe}");
    }

    // GroupNumber, GroupName, selection and cross-tabs read the report's original group
    // list. Move the printed headers only after these expressions and probes are bound.
    internal string ApplyGroupLayout(string scope, string rdl)
    {
        if (!rdl.Contains(RepeatingBreak, StringComparison.Ordinal) && !rdl.Contains(KeptGroup, StringComparison.Ordinal)
            && !rdl.Contains(FinalGroup, StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var table in doc.Descendants(ns + "Table").Where(t => t.Attribute(FinalGroup) != null))
            EndRepeatingHeaders(table, scope);
        foreach (var group in doc.Descendants(ns + "TableGroup").Where(g => g.Attribute(KeptGroup) != null))
        {
            keptScopes.Add(scope);
            group.Attribute(KeptGroup)!.Remove();
            if (managedKeepScopes.Contains(scope)) group.Element(ns + "KeepTogether")?.Remove();
        }
        var rows = doc.Descendants(ns + "TableRow").Where(row => row.Attribute(RepeatingBreak) != null).ToArray();
        bool repeatsBelow = false;
        for (int level = rows.Length - 1; level >= 0; level--)
        {
            var row = rows[level];
            var header = row.Parent!.Parent!;
            var group = header.Parent!;
            string name = (string)row.Attribute(RepeatingBreak)!;
            bool repeats = (bool?)header.Element(ns + "RepeatOnNewPage") == true;
            row.Attribute(RepeatingBreak)!.Remove();
            row.Remove();
            if (repeats && group.Element(ns + "Footer")?.Element(ns + "TableRows")?
                .Elements(ns + "TableRow").LastOrDefault()?.Element(ns + "TableCells")?
                .Elements(ns + "TableCell").Elements(ns + "ReportItems").Elements().FirstOrDefault() is { } footerItem)
            {
                // The renderer asks every repeating header to print when a later
                // footer overflows. Observe the printed cell, as the row itself is
                // measured before any of its details have run.
                string arguments = FormattableString.Invariant($"{Invocation(scope)}, {level}");
                AddVisibilityCheck(footerItem, $"{RdlType}.EndGroup({arguments})");
                foreach (var band in header.Element(ns + "TableRows")!.Elements(ns + "TableRow"))
                    AddVisibilityCheck(band, $"{RdlType}.GroupEnded({arguments})");
            }
            if (!repeats && repeatsBelow)
            {
                orderedScopes.Add(scope);
                string groupName = (string)group.Element(ns + "Grouping")!.Attribute("Name")!;
                // On a row break the renderer draws all repeating headers first. Include
                // this ancestor on its opening record, ahead of the repeating child, unless
                // the ancestor already printed before that child opened a new page.
                string outside = $"RowNumber(\"{groupName}\") > 1 OrElse {RdlType}.OpenedBelow({Position(scope)}, {level})";
                header.SetElementValue(ns + "RepeatOnNewPage", true);
                foreach (var band in header.Element(ns + "TableRows")!.Elements(ns + "TableRow"))
                    AddVisibilityCheck(band, $"({outside})");
            }
            repeatsBelow |= repeats;
            header.ReplaceWith(new XElement(ns + "Header", new XElement(ns + "TableRows", row)));
            group.AddAfterSelf(new XElement(ns + "TableGroup",
                new XElement(ns + "Grouping", new XAttribute("Name", name),
                    new XElement(ns + "GroupExpressions", new XElement(ns + "GroupExpression", "=1"))), header));
        }
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    public static bool OpenedBelow(string scope, int instance, int row, int page, int level) =>
        Active.Value?.counters.GetValueOrDefault((scope, instance))?.OpenedBelow(row, page, level) == true;

    // The renderer repeats the last group's headers when the report footer overflows.
    // Mark the end of the outer group even when it has no footer of its own. Only the
    // last group prints the marker, after any of its own footers have finished.
    private static void EndRepeatingHeaders(XElement table, string scope)
    {
        var ns = table.Name.Namespace;
        string name = (string)table.Attribute(FinalGroup)!;
        table.Attribute(FinalGroup)!.Remove();
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray();
        if (groups is not { Length: > 0 }) return;
        var headers = groups.Elements(ns + "Header").Where(h => (bool?)h.Element(ns + "RepeatOnNewPage") == true)
            .Elements(ns + "TableRows").Elements(ns + "TableRow").ToArray();
        if (headers.Length == 0) return;
        var footer = groups[0].Element(ns + "Footer");
        if (footer == null) groups[0].Add(footer = new XElement(ns + "Footer", new XElement(ns + "TableRows")));
        // Append only after drawings and other passes have matched each row to its section.
        // The engine measures row visibility before the details run, so observe the cell.
        var marker = new XElement(ns + "Textbox", new XAttribute("Name", name), new XElement(ns + "Value", ""));
        int columns = table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Count();
        var last = new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
            new XElement(ns + "Visibility", new XElement(ns + "Hidden", "=RowNumber(\"Table1\") <> CountRows(\"Table1\")")),
            new XElement(ns + "TableCells", new XElement(ns + "TableCell", columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
                new XElement(ns + "ReportItems", marker))));
        var rows = footer.Element(ns + "TableRows")!;
        if (rows.Elements().LastOrDefault() is { } end && PrintBreakExpressions.IsBreakRow(end, ns)) end.AddBeforeSelf(last);
        else rows.Add(last);
        var arguments = $"{Invocation(scope)}, 0";
        AddVisibilityCheck(marker, $"{RdlType}.EndGroup({arguments})");
        foreach (var header in headers)
            AddVisibilityCheck(header, $"{RdlType}.GroupEnded({arguments})");
    }

    public static bool EndGroup(string scope, int instance, int level)
    {
        if (Active.Value is { } state)
        {
            if (!state.counters.TryGetValue((scope, instance), out var counter)) state.counters[(scope, instance)] = counter = new();
            counter.ClosedFromLevel = level;
        }
        return false;
    }

    public static bool GroupEnded(string scope, int instance, int level) =>
        Active.Value?.counters.GetValueOrDefault((scope, instance))?.ClosedFromLevel <= level;

    public static bool ObservePage(string scope, int instance, int page, int level)
    {
        if (Active.Value is { MeasuringPhysicalKeep: true } state &&
            state.counters.TryGetValue((scope, instance), out var counter))
            counter.ObservePage(page, level);
        return false;
    }

    public static bool BreakBefore(string scope, int instance, int row, int page, int limit, bool visible, bool boundary, int headerLevel, int groupRows)
    {
        if (row < 1 || Active.Value is not { } state) return false;
        var key = (scope, instance);
        if (!state.counters.TryGetValue(key, out var counter)) state.counters[key] = counter = new();
        // A break at an outer opening prints the new inner headings before
        // their own break rows run. All levels belong to the next record.
        if (headerLevel >= 0) counter.ClosedFromLevel = int.MaxValue;
        if (state.orderedScopes.Contains(scope)) counter.Enter(row, page, headerLevel);
        if (state.MeasuringNaturalPages)
        {
            if (state.keptScopes.Contains(scope))
            {
                if (!state.measuredRows.TryGetValue(key, out var measure)) state.measuredRows.Add(key, measure = (limit, []));
                var rows = measure.Rows;
                while (rows.Count < row) rows.Add(default);
                rows[row - 1] = new(page, visible, rows[row - 1].OpensGroup || headerLevel >= 0 && boundary);
            }
            return false;
        }
        if (state.keptScopes.Contains(scope) && !state.managedKeepScopes.Contains(scope)) return false;
        bool forceKeep = headerLevel >= 0 && state.physicalKeepBreaks.Contains((scope, instance, headerLevel, row));
        return counter.BreakBefore(row, page, limit, visible, boundary, headerLevel, groupRows, forceKeep, state.MeasuringPhysicalKeep);
    }
}
