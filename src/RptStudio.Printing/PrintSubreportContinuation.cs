using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// Crystal prints the page header at the top of every page and a page footer that holds fields at
// the foot of every page. When a subreport in a section runs onto the next page, that page starts
// with the page header too, the subreport continues below it, and the page ends with the page
// footer. The converter writes the page header as the details table's repeated header and such a
// page footer as the table's bottom rows, so the engine prints them only on the pages the table
// itself starts and ends: a page the subreport starts begins at the top margin, and the pages it
// leaves have no footer.
//
// Before pagination, each subreport placed in the table's rows reads its page geometry from a
// copy of the report definition whose top margin includes the header band, so a page it starts
// leaves the band's room. After pagination, the bands the table printed are copied onto the pages
// a split subreport prints on that lack them. A page number in a band takes its text from a copy
// of its text box in a page header of no height, which the engine prints on every page. A field
// takes the record Crystal shows there, read from a copy of its text box in the details band: the
// page header the record that continues onto the page, the page footer the last record printed by
// the end of the page.
//
// Crystal also splits a section at a subreport that does not fit, whether or not the section's
// Keep Together is on, unless the subreport's own Keep Together is: a band whose subreports all
// have it off is not kept together. The next section starts right below the subreport's last
// line, on the page the subreport ends on; the engine adds the band's whole height there, so a
// band whose subreport ran onto another page ends at what it holds on that page.
internal sealed partial class PrintSubreportContinuation : IDisposable
{
    private const string RdlType = "RptStudio.Printing.PrintSubreportContinuation";
    private static readonly string[] Drawn = ["Textbox", "Rectangle", "Line", "Image", "Chart", "CustomReportItem"];
    private static readonly string[] Regions = ["Table", "List", "Matrix", "Subreport", "Tablix"];
    private static readonly Assembly Engine = typeof(ReportLink).Assembly;
    private static readonly FieldInfo DefinitionPlacement = typeof(ReportDefn).GetField("_Subreport", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo ItemName = Engine.GetType("Majorsilence.Reporting.Rdl.ReportItem")!
        .GetProperty("Name", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly Type TableRowType = Engine.GetType("Majorsilence.Reporting.Rdl.TableRow")!;
    private static readonly MethodInfo RowWork = TableRowType.GetMethod("GetWC", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo RowHeight = TableRowType.GetNestedType("WorkClass", BindingFlags.NonPublic)!
        .GetField("CalcHeight", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly AsyncLocal<PrintSubreportContinuation?> Running = new();

    private readonly PrintSubreportContinuation? previous;
    private readonly string prefix = "RptStudioContinue" + Guid.NewGuid().ToString("N");
    private Plan? plan;
    private Report? report;
    private Started? started;

    // The band row whose subreport is running, and the page the subreport started on.
    private sealed record Started(ReportLink Row, int Page);

    static PrintSubreportContinuation() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintSubreportContinuation));

    internal PrintSubreportContinuation() { previous = Running.Value; Running.Value = this; }
    public void Dispose() => Running.Value = previous;

    // True when pages need completing after pagination.
    internal bool Active => plan?.Header != null || plan?.Footer != null;

    // The subreports, by report name, whose own Keep Together is off.
    internal HashSet<string> Splitting { get; } = new(StringComparer.Ordinal);

    // Evaluated by a hidden text box at the foot of each band that holds a subreport, after the
    // subreport: when the subreport ended on a later page, the band ends where its contents end.
    public static bool Ended()
    {
        Running.Value?.End();
        return true;
    }

    private void End()
    {
        if (started is { } band && report != null && OverallPageNumber(report) > band.Page)
            RowHeight.SetValue(RowWork.Invoke(band.Row, [report]), 0f);
        started = null;
    }

    private sealed class Band
    {
        internal int Anchor;
        internal float Height;
    }

    private sealed class Plan
    {
        internal float Top;
        internal string? ChildTopMargin;
        internal Band? Header, Footer;
        internal readonly HashSet<string> Subreports = new(StringComparer.Ordinal);
        internal readonly HashSet<string> ReportHeaderChildren = new(StringComparer.Ordinal);
        internal readonly HashSet<int> PageTexts = [], RecordTexts = [];
    }

    private enum Kind { Page, Record }

    // A report header that reads fields gets a separate table. Drawing the
    // subreport can leave the engine on another page before it visits the
    // title. Start the fixed items together at the original band origin.
    private IEnumerable<XElement> AnchorReportHeaders(XElement body, XNamespace ns)
    {
        int index = 0;
        foreach (var table in body.Elements(ns + "Table"))
        {
            if (table.Attribute("Name")?.Value.StartsWith("TableReportHeader", StringComparison.Ordinal) != true ||
                table.Element(ns + "Width") is not { } width || table.Element(ns + "Height") != null ||
                table.Element(ns + "Header")?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() is not [var row] ||
                row.Element(ns + "Height") is not { } height || !Points(height.Value, out double extent) ||
                Cells(row, ns).FirstOrDefault()?.Element(ns + "Rectangle")?.Element(ns + "ReportItems") is not { } band ||
                band.Descendants(ns + "Subreport").Count() != 1) continue;

            var items = band.Elements().Where(item => !item.DescendantsAndSelf(ns + "Subreport").Any()).ToArray();
            if (items.Length == 0 || items.Any(item => !Drawn.Contains(item.Name.LocalName) ||
                item.Descendants(ns + "CanGrow").Any(grow => grow.Value == "true"))) continue;

            // The next table's Top includes the header, even when a graphic
            // extends below its stored height. Account for that space once.
            table.SetElementValue(ns + "Height", FormattableString.Invariant($"{Bottom(band, ns, extent):0.####}pt"));
            foreach (var item in items) item.Remove();
            band.AddFirst(new XElement(ns + "Rectangle",
                new XAttribute("Name", prefix + "Header" + (++index).ToString(CultureInfo.InvariantCulture)),
                new XElement(ns + "Top", "0pt"), new XElement(ns + "Left", "0pt"),
                new XElement(width), new XElement(height), new XElement(ns + "ReportItems", items)));
            yield return row;
        }
    }

    private static double Bottom(XElement items, XNamespace ns, double bottom)
    {
        foreach (var item in items.Elements())
            if (Points(item.Element(ns + "Top")?.Value ?? "0pt", out double top) && Points(item.Element(ns + "Height")?.Value ?? "0pt", out double height))
                bottom = Math.Max(bottom, top + height);
        return bottom;
    }

    internal string Rewrite(string rdl)
    {
        plan = null;
        var xml = XElement.Parse(rdl);
        XNamespace ns = xml.Name.Namespace;
        if (xml.Element(ns + "Body")?.Element(ns + "ReportItems") is not { } body) return rdl;
        var headers = AnchorReportHeaders(body, ns).ToArray();
        var table = body.Elements(ns + "Table")
            .FirstOrDefault(t => BodyRows(t, ns).Any(r => r.Descendants(ns + "Subreport").Any()));
        if (table == null && headers.Length == 0) return rdl;

        var next = new Plan();
        var frames = new List<XElement>();
        int hooks = 0;
        var bodyRows = table == null ? [] : BodyRows(table, ns).Where(r => r.Descendants(ns + "Subreport").Any());
        foreach (var row in headers.Concat(bodyRows))
        {
            if (row.Descendants(ns + "Subreport").All(s => Splitting.Contains(s.Element(ns + "ReportName")?.Value ?? "")))
                foreach (var keep in Cells(row, ns).Elements(ns + "Rectangle").Elements(ns + "KeepTogether").ToList()) keep.Remove();
            if (Cells(row, ns).FirstOrDefault()?.Element(ns + "Rectangle") is { } band && band.Element(ns + "ReportItems") is { } inside &&
                Points(band.Element(ns + "Height")?.Value ?? row.Element(ns + "Height")?.Value, out double bottom))
            {
                // A point below everything else in the band: the engine runs it after the subreport,
                // and places it below the item that ended last, on the page that item ended on.
                bottom = Bottom(inside, ns, bottom);
                inside.Add(new XElement(ns + "Textbox", new XAttribute("Name", prefix + "E" + (hooks++).ToString(CultureInfo.InvariantCulture)),
                    new XElement(ns + "Top", FormattableString.Invariant($"{bottom + 1:0.####}pt")), new XElement(ns + "Left", "0pt"),
                    new XElement(ns + "Width", "0.01pt"), new XElement(ns + "Height", "0pt"), new XElement(ns + "Value", ""),
                    new XElement(ns + "Visibility", new XElement(ns + "Hidden", $"={RdlType}.Ended()"))));
            }
            foreach (var subreport in row.Descendants(ns + "Subreport"))
            {
                // Report headers precede the page headings. Track the child
                // for the end-of-row hook without reserving a repeated band.
                bool reportHeader = headers.Contains(row);
                if ((string?)subreport.Attribute("Name") is { } name)
                {
                    next.Subreports.Add(name);
                    if (reportHeader) next.ReportHeaderChildren.Add(name);
                }
                if (reportHeader) continue;
                // The rectangle around a subreport prints on every page the subreport runs over.
                if (subreport.Ancestors(ns + "Rectangle").FirstOrDefault() is { } frame && frame.Ancestors().Contains(row) && !frames.Contains(frame))
                    frames.Add(frame);
            }
        }

        if (table == null)
        {
            plan = next;
            return xml.ToString(SaveOptions.DisableFormatting);
        }
        var pageHeader = xml.Element(ns + "PageHeader");
        bool pageOracles = pageHeader?.Element(ns + "ReportItems")?.HasElements != true ||
            pageHeader.Element(ns + "PrintOnFirstPage")?.Value == "true" && pageHeader.Element(ns + "PrintOnLastPage")?.Value == "true";
        var details = Cells(table.Element(ns + "Details")?.Element(ns + "TableRows")?.Elements(ns + "TableRow").FirstOrDefault(), ns)
            .FirstOrDefault()?.Element(ns + "Rectangle")?.Element(ns + "ReportItems");
        if (!Points(xml.Element(ns + "TopMargin")?.Value ?? "0pt", out double margin) ||
            !Points(pageHeader?.Element(ns + "Height")?.Value ?? "0pt", out double headerRoom))
            return xml.ToString(SaveOptions.DisableFormatting);
        next.Top = (float)(margin + headerRoom);

        var fields = (xml.Element(ns + "DataSets")?.Elements(ns + "DataSet").Elements(ns + "Fields").Elements(ns + "Field") ?? [])
            .Where(f => f.Attribute("Name") != null).GroupBy(f => (string)f.Attribute("Name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var pageCopies = new List<XElement>();
        var recordCopies = new List<XElement>();
        int id = 0;

        var header = table.Element(ns + "Header");
        if (header?.Element(ns + "RepeatOnNewPage")?.Value == "true")
            next.Header = Mark(header.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToList(), 'H');
        if (int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out int bottomRows) && bottomRows > 0 &&
            table.Element(ns + "Footer")?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToList() is { } footerRows && footerRows.Count >= bottomRows)
            next.Footer = Mark(footerRows.Skip(footerRows.Count - bottomRows).ToList(), 'F');
        if (next.Header == null && next.Footer == null)
        {
            plan = next;
            return xml.ToString(SaveOptions.DisableFormatting);
        }

        if (next.Header != null) next.ChildTopMargin = FormattableString.Invariant($"{margin + next.Header.Height:0.####}pt");
        for (int n = 0; n < frames.Count; n++)
        {
            string? bookmark = frames[n].Element(ns + "Bookmark")?.Value;
            string original = bookmark == null ? "\"\"" : bookmark.StartsWith('=') ? $"({bookmark[1..]})" : $"\"{bookmark.Replace("\"", "\"\"")}\"";
            frames[n].SetElementValue(ns + "Bookmark",
                $"=\"{prefix}S{n.ToString(CultureInfo.InvariantCulture)}|\" & CStr(RowNumber(Nothing)) & \"|\" & {original}");
        }
        if (pageCopies.Count > 0)
        {
            if (pageHeader == null) xml.Add(pageHeader = new XElement(ns + "PageHeader", new XElement(ns + "Height", "0pt")));
            pageHeader.SetElementValue(ns + "PrintOnFirstPage", "true");
            pageHeader.SetElementValue(ns + "PrintOnLastPage", "true");
            var items = pageHeader.Element(ns + "ReportItems");
            if (items == null) pageHeader.Add(items = new XElement(ns + "ReportItems"));
            items.Add(pageCopies);
        }
        details?.Add(recordCopies);
        plan = next;
        return xml.ToString(SaveOptions.DisableFormatting);

        Band? Mark(List<XElement>? rows, char kind)
        {
            if (rows == null) return null;
            var shown = rows.Where(r => Hidden(r.Element(ns + "Visibility")) != true).ToList();
            if (shown.Count == 0 || shown.Any(r => Hidden(r.Element(ns + "Visibility")) == null ||
                Cells(r, ns).Elements().Any(e => Hidden(e.Element(ns + "Visibility")) == null) ||
                Regions.Any(region => r.Descendants(ns + region).Any())))
                return null;
            double height = 0;
            foreach (var row in shown)
            {
                if (!Points(row.Element(ns + "Height")?.Value, out double h)) return null;
                height += h;
            }
            var boxes = shown.SelectMany(r => Cells(r, ns).Elements()).SelectMany(e => e.DescendantsAndSelf())
                .Where(e => e.Name.Namespace == ns && Drawn.Contains(e.Name.LocalName)).ToList();
            // The band's own rectangle comes first: it marks where the band starts on a page.
            if (boxes.Count == 0 || boxes[0].Name.LocalName != "Rectangle") return null;
            var texts = new List<(XElement Box, int Id, Kind Source)>();
            for (int i = 0; i < boxes.Count; i++)
                if (boxes[i].Name.LocalName == "Textbox" && Source(boxes[i]) is { } source)
                {
                    if (source == Kind.Page && !pageOracles) return null;
                    texts.Add((boxes[i], id + i, source));
                }
            var band = new Band { Anchor = id, Height = (float)height };
            foreach (var box in boxes)
            {
                string? bookmark = box.Element(ns + "Bookmark")?.Value;
                string tag = prefix + kind + (id++).ToString(CultureInfo.InvariantCulture) + "|";
                box.SetElementValue(ns + "Bookmark", bookmark?.StartsWith('=') == true ? $"=\"{tag}\" & ({bookmark[1..]})" : tag + bookmark);
            }
            foreach (var (box, textId, source) in texts)
            {
                if (source == Kind.Page)
                {
                    next.PageTexts.Add(textId);
                    pageCopies.Add(Copy(box, 'P', textId));
                }
                else if (details != null)
                {
                    next.RecordTexts.Add(textId);
                    recordCopies.Add(Copy(box, 'R', textId));
                }
            }
            return band;
        }

        // A text box whose text changes from page to page: with the page number, or with the
        // record. Text that reads both, a summary or a variable prints as on the page it is copied from.
        Kind? Source(XElement box)
        {
            string? value = box.Element(ns + "Value")?.Value;
            if (value == null || !value.StartsWith('=') || box.Element(ns + "Style")?.Element(ns + "Format")?.Value == "html" ||
                PrintVariables.IsMarked(box.Element(ns + "ToolTip")?.Value))
                return null;
            bool page = PageGlobal().IsMatch(value);
            bool record = Reads(value, 0);
            if (page == record || Summary().IsMatch(value) || value.Contains("ReportItems!", StringComparison.OrdinalIgnoreCase)) return null;
            return page ? Kind.Page : Kind.Record;
        }

        // Fields!X.Value reads the record unless X is a calculated field that does not.
        bool Reads(string expression, int depth)
        {
            foreach (Match match in FieldReference().Matches(expression))
            {
                if (depth > 8 || !fields.TryGetValue(match.Groups[1].Value, out var field) || field.Element(ns + "Value") is not { } calculated)
                    return true;
                if (Reads(calculated.Value, depth + 1) || Summary().IsMatch(calculated.Value)) return true;
            }
            return false;
        }

        XElement Copy(XElement box, char kind, int textId)
        {
            var copy = new XElement(box);
            string name = prefix + kind + textId.ToString(CultureInfo.InvariantCulture);
            copy.SetAttributeValue("Name", name);
            foreach (var element in new[] { "Visibility", "ToolTip", "Action", "ToggleImage", "UserSort", "DocumentMapLabel" })
                copy.Element(ns + element)?.Remove();
            copy.SetElementValue(ns + "Bookmark", name + "|");
            copy.SetElementValue(ns + "Top", "0pt");
            copy.SetElementValue(ns + "Left", "0pt");
            copy.SetElementValue(ns + "CanGrow", "false");
            if (kind == 'R') copy.SetElementValue(ns + "Height", "1pt");
            else
                // A page header cannot read the record: keep only the style that does not.
                foreach (var style in copy.Element(ns + "Style")?.Descendants().Where(e => !e.HasElements).ToList() ?? [])
                    if (style.Value.StartsWith('=') && (Reads(style.Value, 0) || Summary().IsMatch(style.Value))) style.Remove();
            return copy;
        }
    }

    // Every row of the table except its header: the details, the group headers and footers, the footer.
    private static IEnumerable<XElement> BodyRows(XElement table, XNamespace ns) =>
        table.Elements(ns + "Details").Concat(table.Elements(ns + "TableGroups").Elements(ns + "TableGroup")
            .SelectMany(g => g.Elements(ns + "Header").Concat(g.Elements(ns + "Footer")))).Concat(table.Elements(ns + "Footer"))
            .Elements(ns + "TableRows").Elements(ns + "TableRow");

    private static IEnumerable<XElement> Cells(XElement? row, XNamespace ns) => row == null ? [] :
        row.Elements(ns + "TableCells").Elements(ns + "TableCell").Elements(ns + "ReportItems");

    // True or false for a constant Hidden, null for one that is evaluated.
    private static bool? Hidden(XElement? visibility)
    {
        string? hidden = visibility?.Element(visibility.Name.Namespace + "Hidden")?.Value.Trim();
        if (hidden == null) return false;
        return hidden.TrimStart('=').Trim().ToLowerInvariant() switch { "true" => true, "false" => false, _ => null };
    }

    private static bool Points(string? value, out double points)
    {
        points = 0;
        return value?.EndsWith("pt", StringComparison.Ordinal) == true &&
            double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out points);
    }

    [GeneratedRegex(@"Globals!(PageNumber|TotalPages|OverallPageNumber|OverallTotalPages|PageName)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PageGlobal();

    [GeneratedRegex(@"Fields!\s*([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase)]
    private static partial Regex FieldReference();

    [GeneratedRegex(@"\b(Sum|Count|CountDistinct|CountRows|Avg|Min|Max|First|Last|RunningValue|RowNumber|Previous|Next|StDev|StDevP|Var|VarP|Aggregate)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Summary();

    // Each subreport placed in the table's rows reads its page geometry from the main report:
    // give those placements a copy whose top margin includes the header band. Note the band row
    // and page each starts on, for Ended.
    internal void Attach(Report engineReport)
    {
        report = engineReport;
        started = null;
        if (plan is not { Subreports.Count: > 0 } current) return;
        var main = engineReport.ReportDefinition;
        ReportDefn? reserved = null;
        engineReport.SubreportDataRetrieval += (_, e) =>
        {
            if (DefinitionPlacement.GetValue(e.Report.ReportDefinition) is not ReportLink placement) return;
            var owner = OwnerReport(placement);
            if (owner != main && (reserved == null || owner != reserved) || ItemName.GetValue(placement)?.ToString() is not { } name ||
                !current.Subreports.Contains(name))
                return;
            if (current.ChildTopMargin is { } margin && owner == main && !current.ReportHeaderChildren.Contains(name))
            {
                if (reserved == null)
                {
                    reserved = (ReportDefn)MemberwiseClone(main);
                    TopMargin(reserved) = Size(main, margin);
                }
                OwnerReport(placement) = reserved;
            }
            var row = placement;
            while (row != null && !TableRowType.IsInstanceOfType(row)) row = Parent(row);
            // A second subreport in the same band keeps the page the first started on.
            if (row != null && started?.Row != row) started = new(row, OverallPageNumber(e.Report));
        };
    }

    internal void Complete(Pages pages)
    {
        if (plan is not { } current || !Active) return;
        int count = pages.Count;
        var header = new List<(int Id, PageItem Item)>?[count];
        var footer = new List<(int Id, PageItem Item)>?[count];
        var pageTexts = new Dictionary<int, string>?[count];
        var records = new Dictionary<int, List<(int Page, float Y, string Text)>>();
        var spans = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        for (int n = 0; n < count; n++)
        {
            int page = n;
            Items(pages[n]).RemoveAll(item =>
            {
                if (item.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) return false;
                string bookmark = item.Bookmark;
                char kind = bookmark[prefix.Length];
                int end = bookmark.IndexOf('|', prefix.Length);
                // A frame's tag also holds the row it prints for.
                if (kind == 'S' && end >= 0) end = bookmark.IndexOf('|', end + 1);
                if (end < 0) return false;
                string key = bookmark[(prefix.Length + 1)..end];
                item.Bookmark = end == bookmark.Length - 1 ? null! : bookmark[(end + 1)..];
                if (kind == 'S')
                {
                    if (!spans.TryGetValue(key, out var on)) spans[key] = on = [];
                    on.Add(page);
                    return false;
                }
                if (!int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int id)) return false;
                string text = (item as PageText)?.Text ?? "";
                switch (kind)
                {
                    case 'P': (pageTexts[page] ??= new())[id] = text; return true;
                    case 'R':
                        if (!records.TryGetValue(id, out var list)) records[id] = list = [];
                        list.Add((page, item.Y, text));
                        return true;
                    case 'H': (header[page] ??= []).Add((id, item)); return false;
                    case 'F': (footer[page] ??= []).Add((id, item)); return false;
                    default: return false;
                }
            });
        }
        foreach (var list in records.Values) list.Sort((a, b) => a.Page != b.Page ? a.Page.CompareTo(b.Page) : a.Y.CompareTo(b.Y));

        // A page number the table printed itself is that of its page as well.
        for (int n = 0; n < count; n++)
            foreach (var (id, item) in (header[n] ?? []).Concat(footer[n] ?? []))
                if (item is PageText text && current.PageTexts.Contains(id) && pageTexts[n]?.TryGetValue(id, out var value) == true)
                    text.Text = value;

        // The pages a split subreport prints on, and those it continues onto.
        var spanned = new SortedSet<int>();
        var continued = new SortedSet<int>();
        foreach (var on in spans.Values.Where(s => s.Count > 1))
        {
            spanned.UnionWith(on);
            continued.UnionWith(on.Skip(1));
        }
        if (current.Header != null) Fill(header, current.Header, continued, top: true);
        if (current.Footer != null) Fill(footer, current.Footer, spanned, top: false);

        void Fill(List<(int Id, PageItem Item)>?[] printed, Band band, SortedSet<int> targets, bool top)
        {
            foreach (int target in targets)
            {
                if (printed[target] != null || Source(printed, band, target) is not { } source) continue;
                float sourceTop = source.First(p => p.Id == band.Anchor).Item.Y;
                float y = top ? current.Top : sourceTop;
                var items = Items(pages[target]);
                // Copies go only where the page left the band's room free.
                if (items.Any(item => Overlaps(item, y, y + band.Height))) continue;
                var copies = new List<PageItem>();
                foreach (var (id, item) in source)
                {
                    if (item is PageTextHtml) continue;
                    var copy = Shift((PageItem)item.Clone(), y - sourceTop);
                    copy.Page = pages[target];
                    if (copy is PageText text && Text(id, target, top) is { } value) text.Text = value;
                    copies.Add(copy);
                }
                if (top) items.InsertRange(0, copies);
                else items.AddRange(copies);
            }
        }

        string? Text(int id, int page, bool top)
        {
            if (current.PageTexts.Contains(id)) return pageTexts[page]?.GetValueOrDefault(id);
            if (!current.RecordTexts.Contains(id) || !records.TryGetValue(id, out var list)) return null;
            // The page header shows the record that continues onto the page, the page footer the
            // last record printed by the end of the page.
            string? text = null;
            foreach (var record in list)
            {
                if (record.Page > page || top && record.Page == page) break;
                text = record.Text;
            }
            return text;
        }
    }

    // The nearest earlier page that printed the band, else the nearest later one.
    private static List<(int Id, PageItem Item)>? Source(List<(int Id, PageItem Item)>?[] printed, Band band, int target)
    {
        for (int n = target - 1; n >= 0; n--)
            if (printed[n]?.Any(p => p.Id == band.Anchor) == true) return printed[n];
        for (int n = target + 1; n < printed.Length; n++)
            if (printed[n]?.Any(p => p.Id == band.Anchor) == true) return printed[n];
        return null;
    }

    private static bool Overlaps(PageItem item, float top, float bottom)
    {
        float y = item is PageLine line ? Math.Min(line.Y, line.Y2) : item.Y;
        float end = item is PageLine other ? Math.Max(other.Y, other.Y2) : item.Y + item.H;
        return y < bottom - 0.01f && end > top + 0.01f;
    }

    private static PageItem Shift(PageItem item, float dy)
    {
        item.Y += dy;
        switch (item)
        {
            case PageLine line: line.Y2 += dy; break;
            case PagePolygon polygon: polygon.Points = polygon.Points.Select(p => new System.Drawing.PointF(p.X, p.Y + dy)).ToArray(); break;
            case PageCurve curve: curve.Points = curve.Points.Select(p => new System.Drawing.PointF(p.X, p.Y + dy)).ToArray(); break;
        }
        return item;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "OwnerReport")]
    private static extern ref ReportDefn OwnerReport(ReportLink link);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "Parent")]
    private static extern ref ReportLink Parent(ReportLink link);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "OverallPageNumber")]
    private static extern ref int OverallPageNumber(Report report);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_TopMargin")]
    private static extern ref RSize TopMargin(ReportDefn report);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern RSize Size(ReportDefn report, string size);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
    private static extern object MemberwiseClone(object value);
}
