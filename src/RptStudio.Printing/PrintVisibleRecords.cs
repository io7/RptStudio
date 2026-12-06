using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal counts the visible details on each physical page. The renderer checks a row's
// visibility when measuring it and again when printing it, possibly on the following page.
internal sealed class PrintVisibleRecords : IDisposable
{
    private sealed class Counter
    {
        private int firstPage, page, lastRow, visibleRows, beforeRow;
        private int breakPage, breakRow, breakLevel;
        private bool requested;
        private readonly List<(int Row, int FollowingPage)> openings = [];

        internal bool BreakBefore(int row, int physicalPage, int limit, bool visible, bool boundary, int headerLevel, int keptRows)
        {
            if (firstPage == 0) firstPage = physicalPage;
            if (page != physicalPage || row < lastRow)
            {
                // A break at the preceding row placed that record on the new page, even
                // when the renderer advanced directly to this row without rechecking it.
                visibleRows = physicalPage == page + 1 && row > lastRow && requested ? 1 : 0;
                page = physicalPage;
                lastRow = 0;
            }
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
            bool keep = physicalPage > firstPage && beforeRow > 0 && keptRows > limit - beforeRow;
            bool emit = keep || boundary && beforeRow >= limit && (headerLevel >= 0 || visible);
            if (emit)
            {
                requested = visible;
                (breakPage, breakRow, breakLevel) = (physicalPage, row, headerLevel < 0 ? int.MaxValue : headerLevel);
            }
            return emit;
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
    private readonly Dictionary<(string, int), Counter> counters = [];
    private const string RepeatingBreak = "RptStudioRepeatingBreak", KeptGroup = "RptStudioKeptVisibleGroup";
    private readonly HashSet<string> keptScopes = [];
    private readonly HashSet<string> orderedScopes = [];
    private readonly HashSet<string> numericScopes = [];
    private readonly record struct NaturalRow(int Page, bool Visible, bool OpensGroup);
    private readonly Dictionary<(string Scope, int Instance), (int Limit, List<NaturalRow> Rows)> measuredRows = [];
    private readonly Dictionary<(string, int), int[]> visiblePrefixes = [];
    internal bool NeedsNaturalPages => keptScopes.Count > 0;
    private bool MeasuringNaturalPages { get; set; }
    internal void BeginNaturalPages() => MeasuringNaturalPages = true;
    internal void EndNaturalPages()
    {
        MeasuringNaturalPages = false;
        foreach (var (key, measure) in measuredRows)
        {
            // The renderer may lay a kept group on one page and retry it on the next.
            // Only the last page observed for each record belongs to the printed group.
            var prefix = new int[measure.Rows.Count + 1];
            int page = 0, count = 0;
            bool reachedLimit = false;
            for (int i = 0; i < measure.Rows.Count; ++i)
            {
                var row = measure.Rows[i];
                if (page != row.Page) { page = row.Page; count = 0; }
                if (reachedLimit && (row.Visible || row.OpensGroup)) numericScopes.Add(key.Scope);
                if (row.Visible && ++count >= measure.Limit) reachedLimit = true;
                prefix[i + 1] = prefix[i] + (row.Visible ? 1 : 0);
            }
            visiblePrefixes.Add(key, prefix);
        }
        measuredRows.Clear();
        Reset();
    }

    private const string RdlType = "RptStudio.Printing.PrintVisibleRecords";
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

    private static string Position(string scope)
    {
        string instance = scope == "Report" ? "0" : $"CInt(First(Fields!{RdlConverter.RowSentinelDataSetName}.Value, \"{RdlConverter.RowSentinelDataSetName}\"))";
        return $"\"{scope.Replace("\"", "\"\"")}\", {instance}, CInt(RowNumber(\"Table1\")), Globals!OverallPageNumber";
    }

    internal static XElement Insert(XElement table, XElement[] rows, int detailBands, string scope, int limit, Func<string, XElement> makeBreak, Func<string> newName)
    {
        XNamespace ns = table.Name.Namespace;
        var hidden = rows.Take(detailBands).Select(r => r.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=')).ToArray();
        string visible = hidden.Any(h => h == null) ? "True" : $"Not ({string.Join(" AndAlso ", hidden.Select(h => $"({h})"))})";
        string arguments = $"{Position(scope)}, {limit}, {visible}";
        string At(string boundary, int level, string groupRows = "0") =>
            $"{RdlType}.BreakBefore({arguments}, {boundary}, {level}, {groupRows})";
        // The first group opening on this record owns the boundary. When every open
        // group began earlier, the detail opens the new page and its headers stay put.
        string boundary = "True";
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        bool repeat = groups.Any(g => (bool?)g.Element(ns + "Header")?.Element(ns + "RepeatOnNewPage") == true);
        int headerLevel = 0;
        foreach (var group in groups)
        {
            if (group.Element(ns + "Header")?.Element(ns + "TableRows") is not { } headers ||
                (string?)group.Element(ns + "Grouping")?.Attribute("Name") is not { } groupName) continue;
            bool kept = (bool?)group.Element(ns + "KeepTogether") == true;
            if (kept) group.SetAttributeValue(KeptGroup, "true");
            string condition = At(boundary, headerLevel++, kept ? $"CInt(CountRows(\"{groupName}\"))" : "0");
            var row = makeBreak(condition);
            if (repeat) row.SetAttributeValue(RepeatingBreak, newName());
            headers.AddFirst(row);
            boundary = $"RowNumber(\"{groupName}\") > 1";
        }
        var detailBreak = makeBreak(At(boundary, -1));
        rows[0].AddBeforeSelf(detailBreak);
        return detailBreak;
    }

    // GroupNumber, GroupName, selection and cross-tabs read the report's original group
    // list. Move the printed headers only after these expressions and probes are bound.
    internal string ApplyGroupLayout(string scope, string rdl)
    {
        if (!rdl.Contains(RepeatingBreak, StringComparison.Ordinal) && !rdl.Contains(KeptGroup, StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        foreach (var group in doc.Descendants(ns + "TableGroup").Where(g => g.Attribute(KeptGroup) != null))
        {
            keptScopes.Add(scope);
            group.Attribute(KeptGroup)!.Remove();
            if (numericScopes.Contains(scope)) group.Element(ns + "KeepTogether")?.Remove();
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
                {
                    var visibility = band.Element(ns + "Visibility");
                    if (visibility == null) band.Add(visibility = new XElement(ns + "Visibility"));
                    var hidden = (string?)visibility.Element(ns + "Hidden");
                    visibility.SetElementValue(ns + "Hidden", hidden == null ? "=" + outside :
                        $"=({hidden.TrimStart('=')}) OrElse ({outside})");
                }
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

    public static bool BreakBefore(string scope, int instance, int row, int page, int limit, bool visible, bool boundary, int headerLevel, int groupRows)
    {
        if (row < 1 || Active.Value is not { } state) return false;
        var key = (scope, instance);
        if (!state.counters.TryGetValue(key, out var counter)) state.counters[key] = counter = new();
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
        if (state.keptScopes.Contains(scope) && !state.numericScopes.Contains(scope)) return false;
        int keptRows = 0;
        if (groupRows > 0 && state.numericScopes.Contains(scope) && state.visiblePrefixes.TryGetValue(key, out var prefix) && row <= prefix.Length)
            keptRows = prefix[row - 1 + Math.Min(groupRows, prefix.Length - row)] - prefix[row - 1];
        return counter.BreakBefore(row, page, limit, visible, boundary, headerLevel, keptRows);
    }
}
