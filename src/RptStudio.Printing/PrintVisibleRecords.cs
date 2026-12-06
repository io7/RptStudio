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
        private int page, lastRow, visibleRows;
        private bool due, requested;

        internal bool BreakBefore(int row, int physicalPage, int limit, bool visible, bool boundary, bool groupHeader)
        {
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
                due = visibleRows >= limit;
                if (visible) visibleRows++;
                lastRow = row;
                requested = false;
            }
            // After a full page, an opening group starts the next page even when its
            // first detail is hidden. Trailing hidden details leave the closing footer in place.
            bool emit = boundary && due && (groupHeader || visible);
            if (emit) requested = visible;
            return emit;
        }
    }

    private static readonly AsyncLocal<PrintVisibleRecords?> Active = new();
    private readonly PrintVisibleRecords? previous;
    private readonly Dictionary<(string, int), Counter> counters = [];
    private readonly Dictionary<string, bool> groupStarts = [];
    private const string RdlType = "RptStudio.Printing.PrintVisibleRecords";
    static PrintVisibleRecords() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintVisibleRecords));
    internal PrintVisibleRecords() { previous = Active.Value; Active.Value = this; }
    public void Dispose() => Active.Value = previous;
    internal void Reset()
    {
        counters.Clear();
        groupStarts.Clear();
    }

    internal static int GroupedLimit(ReportDefinition report, Section[] details)
    {
        if (details.FirstOrDefault() is not { NewPageAfterRecords: > 0, NewPageAfterRecordsFormula: null } first) return 0;
        // The converter already emits its boundary for reports without printed group headers.
        return report.Sections.Any(s => s.Type == SectionType.GroupHeader && (!s.Suppress || s.SuppressFormula != null) && s.HeightTwips > 0)
            ? first.NewPageAfterRecords : 0;
    }

    internal static XElement Insert(XElement table, XElement[] rows, int detailBands, string scope, int limit, Func<string, XElement> makeBreak, Func<string> newName)
    {
        XNamespace ns = table.Name.Namespace;
        var hidden = rows.Take(detailBands).Select(r => r.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.TrimStart('=')).ToArray();
        string visible = hidden.Any(h => h == null) ? "True" : $"Not ({string.Join(" AndAlso ", hidden.Select(h => $"({h})"))})";
        string instance = scope == "Report" ? "0" : $"CInt(First(Fields!{RdlConverter.RowSentinelDataSetName}.Value, \"{RdlConverter.RowSentinelDataSetName}\"))";
        string arguments = $"\"{scope.Replace("\"", "\"\"")}\", {instance}, CInt(RowNumber(\"Table1\")), Globals!OverallPageNumber, {limit}, {visible}";
        string At(string boundary, bool groupHeader) => $"{RdlType}.BreakBefore({arguments}, {boundary}, {groupHeader})";
        // The first group opening on this record owns the boundary. When every open
        // group began earlier, the detail opens the new page and its headers stay put.
        string boundary = "True";
        var groups = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").ToArray() ?? [];
        bool repeat = groups.Any(g => (bool?)g.Element(ns + "Header")?.Element(ns + "RepeatOnNewPage") == true);
        foreach (var group in groups)
        {
            if (group.Element(ns + "Header")?.Element(ns + "TableRows") is not { } headers ||
                (string?)group.Element(ns + "Grouping")?.Attribute("Name") is not { } groupName) continue;
            string condition = At(boundary, true);
            var header = headers.Parent!;
            if (repeat)
            {
                // A break in a repeating header is ignored, and a row break in its parent
                // repeats the child before the parent. Break before the group header instead.
                string name = newName();
                string key = (scope + "/" + name).Replace("\"", "\"\"");
                // RowNumber and the child-instance aggregate need a row scope. Evaluate
                // them in the outer header immediately before the inner grouping's break.
                header.ReplaceWith(new XElement(ns + "Header", new XElement(ns + "TableRows",
                    makeBreak($"{RdlType}.SetGroupStart(\"{key}\", {condition})"))));
                group.AddAfterSelf(new XElement(ns + "TableGroup",
                    new XElement(ns + "Grouping", new XAttribute("Name", name),
                        new XElement(ns + "GroupExpressions", new XElement(ns + "GroupExpression", "=1")),
                        new XElement(ns + "PageBreakAtStart", "true"),
                        new XElement(ns + "PageBreakCondition", $"={RdlType}.GroupStart(\"{key}\")")), header));
            }
            else headers.AddFirst(makeBreak(condition));
            boundary = $"RowNumber(\"{groupName}\") > 1";
        }
        var detailBreak = makeBreak(At(boundary, false));
        rows[0].AddBeforeSelf(detailBreak);
        return detailBreak;
    }

    public static bool SetGroupStart(string key, bool start)
    {
        if (Active.Value is { } state) state.groupStarts[key] = start;
        return false;
    }

    public static bool GroupStart(string key) => Active.Value?.groupStarts.GetValueOrDefault(key) == true;

    public static bool BreakBefore(string scope, int instance, int row, int page, int limit, bool visible, bool boundary, bool groupHeader)
    {
        if (row < 1 || Active.Value is not { } state) return false;
        if (!state.counters.TryGetValue((scope, instance), out var counter)) state.counters[(scope, instance)] = counter = new();
        return counter.BreakBefore(row, page, limit, visible, boundary, groupHeader);
    }
}
