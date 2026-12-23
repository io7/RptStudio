using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Reporting.Rdl;

namespace RptStudio.Printing;

// A page footer that holds fields is written as the last rows of the details table, which the
// engine prints at the foot of each page. It gets two things wrong there.
//
// - A page that ends because a row did not fit prints the footer with that row's record, which is
//   on the next page. SP40 prints the record of the last section on the page (pf_overflow.pdf).
//   PrintRunningTotals follows the same rule for the totals.
// - A page that a break row ends (New Page Before or After, written as a rectangle that breaks the
//   page) gets no footer, because only the table itself prints those rows.
//
// So each section that prints also writes the footer's record texts, unseen, for its own record.
// After pagination every footer takes the texts of the last section on its page, and a page that a
// break row ended gets a copy of the footer. The copy comes from a page with the same last record
// where the footer has a text that cannot be worked out here, such as a summary.
internal sealed partial class PrintPageFooterRecords
{
    private readonly string prefix = "RptStudioPageFooter" + Guid.NewGuid().ToString("N");
    private Plan? plan;

    internal bool Active => plan != null;

    private sealed class Plan
    {
        internal float Height;
        // The texts that show a record, with whether their style reads it as well.
        internal readonly Dictionary<int, bool> Records = [];
        internal readonly HashSet<int> PageNumbers = [];
        // Every part that changes from page to page is in one of the two sets above.
        internal bool Known = true;
        // A page that a break row ended can get a copy of the footer.
        internal bool Breaks;
    }

    private sealed record Shown(string Text, string? Tooltip, StyleInfo Style);
    private sealed record Section(string Own, int Page, int Record, Dictionary<int, Shown> Texts);

    internal string Rewrite(string rdl)
    {
        plan = null;
        if (!rdl.Contains("FooterRowsAtBottomOfPage", StringComparison.Ordinal)) return rdl;
        var xml = XElement.Parse(rdl);
        XNamespace ns = xml.Name.Namespace;
        var body = xml.Element(ns + "Body");
        var table = body?.Element(ns + "ReportItems")?.Elements(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        // Rows in columns side by side do not print from the top of the page to its foot.
        if (table == null || (int?)body!.Element(ns + "Columns") > 1 ||
            !int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out int count) || count <= 0)
            return rdl;
        var footer = Rows(table.Element(ns + "Footer"));
        if (footer.Length < count) return rdl;
        var bottom = footer[^count..].Where(r => Hidden(r) != "True").ToArray();
        if (bottom.Length == 0 || bottom.Any(r => r.Descendants().Any(e => e.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix"))) return rdl;

        var next = new Plan();
        foreach (var row in bottom)
        {
            if (!Points(row.Element(ns + "Height")?.Value, out double height)) return rdl;
            next.Height += (float)height;
        }
        var bands = (table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup") ?? [])
            .SelectMany(g => new[] { Rows(g.Element(ns + "Header")), Rows(g.Element(ns + "Footer")) })
            .Append(Rows(table.Element(ns + "Details"))).ToList();
        // Also the break after a report header, which prints above the table or in a table of its own.
        var breaks = body.Descendants(ns + "Rectangle").Where(r => r.Element(ns + "PageBreakAtEnd")?.Value == "true" ||
            r.Element(ns + "PageBreakAtStart")?.Value == "true").ToArray();
        // A report footer has the last record, which the section above it shows as well. Nothing may
        // print before its subreport: a page that holds anything takes the child's first page break.
        if (!footer[..^count].Descendants(ns + "Subreport").Any()) bands.Add(footer[..^count]);
        next.Breaks = breaks.Length > 0;

        var fields = xml.Elements(ns + "DataSets").Elements(ns + "DataSet").Elements(ns + "Fields").Elements(ns + "Field")
            .Where(f => f.Attribute("Name") != null).GroupBy(f => (string)f.Attribute("Name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Element(ns + "Value")?.Value, StringComparer.OrdinalIgnoreCase);
        var items = bottom.SelectMany(r => r.Element(ns + "TableCells")!.Descendants())
            .Where(e => e.Name.LocalName is "Textbox" or "Rectangle" or "Line" or "Image").ToArray();
        var records = new List<(int Id, XElement Box)>();
        var numbers = new List<(int Id, XElement Box)>();
        foreach (string visibility in bottom.Concat(items).Select(Hidden)) Judge(visibility, constant: visibility is "True" or "False");
        for (int id = 0; id < items.Length; id++)
        {
            var item = items[id];
            // A format rule, and the mark that PrintVariables leaves for one.
            string rules = string.Join(' ', item.Elements().Where(e => e.Name.LocalName is not ("ReportItems" or "Value" or "Visibility"))
                .DescendantsAndSelf().Where(e => !e.HasElements && e.Value.StartsWith('=')).Select(e => e.Value));
            string value = item.Element(ns + "Value")?.Value is { } text && text.StartsWith('=') ? text : "";
            if (item.Name.LocalName != "Textbox")
            {
                Judge(value + rules, constant: !Reads(value + rules, 0) && !Summary().IsMatch(value + rules));
                continue;
            }
            // A total of all records is the same on every page. Beside a value that changes it stays unknown:
            // the copies below print in another scope.
            string varies = WithoutTotals(value, [table.Attribute("Name")!.Value, table.Element(ns + "DataSetName")?.Value ?? ""]);
            bool page = PageGlobal().IsMatch(varies), record = Reads(varies + rules, 0);
            if (Summary().IsMatch(varies) || varies.Contains("ReportItems!", StringComparison.OrdinalIgnoreCase) || (page || record) && varies != value)
                Judge(varies + rules, constant: false);
            else if (page && record || PageGlobal().IsMatch(rules)) next.Breaks = false;
            else if (record) records.Add((id, item));
            else if (page) numbers.Add((id, item));
        }
        if (records.Count == 0 && !next.Breaks) return rdl;

        foreach (var (id, box) in records)
            next.Records.Add(id, box.Element(ns + "Style")?.Descendants().Any(e => !e.HasElements && e.Value.StartsWith('=') && Reads(e.Value, 0)) == true);
        int copies = 0;
        foreach (var rows in bands) AddRecord(rows);
        for (int id = 0; id < items.Length; id++) Tag(items[id], $"F{Number(id)}");
        if (next.Breaks)
        {
            foreach (var rectangle in breaks) Tag(rectangle, rectangle.Element(ns + "PageBreakAtEnd")?.Value == "true" ? "E" : "S");
            if (numbers.Count > 0 && !AddPageNumbers()) next.Known = next.Breaks = false;
        }
        plan = next;
        return xml.ToString(SaveOptions.DisableFormatting);

        // What the footer of another page tells about a part that changes: nothing when the part reads
        // the page number, and else its value for the same last record.
        void Judge(string expression, bool constant)
        {
            if (PageGlobal().IsMatch(expression)) next.Breaks = false;
            else if (!constant) next.Known = false;
        }

        XElement[] Rows(XElement? band) => band?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() ?? [];

        string Hidden(XElement item)
        {
            string hidden = item.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim().TrimStart('=').Trim() ?? "False";
            return hidden.Equals("true", StringComparison.OrdinalIgnoreCase) ? "True" : hidden.Equals("false", StringComparison.OrdinalIgnoreCase) ? "False" : hidden;
        }

        // Fields!X.Value reads the record unless X is a calculated field that does not.
        bool Reads(string expression, int depth) => FieldReference().Matches(expression).Any(match =>
            depth > 8 || !fields.TryGetValue(match.Groups[1].Value, out var calculated) || calculated == null ||
            Summary().IsMatch(calculated) || Reads(calculated, depth + 1));

        void Tag(XElement item, string mark, string? payload = null)
        {
            string? bookmark = item.Element(ns + "Bookmark")?.Value;
            string tag = prefix + mark + "|";
            string rest = bookmark?.StartsWith('=') == true ? $"({bookmark[1..]})" : $"\"{bookmark?.Replace("\"", "\"\"")}\"";
            item.SetElementValue(ns + "Bookmark", payload != null ? $"=\"{tag}\" & {payload} & {rest}"
                : bookmark?.StartsWith('=') == true ? $"=\"{tag}\" & {rest}" : tag + bookmark);
        }

        // The footer's record texts for the record of one section, in a row of no height below the
        // section's first row. The row prints where that row ends. A band that holds a subreport
        // can end on a later page, so its rectangle tells where it starts.
        void AddRecord(XElement[] rows)
        {
            var section = rows.Where(r => !PrintBreakExpressions.IsBreakRow(r, ns)).ToArray();
            if (section.Length == 0) return;
            string own = Number(copies++);
            var boxes = new List<XElement> { Unseen(new XElement(ns + "Textbox", new XElement(ns + "Value", "")), $"A{own}", "CStr(RowNumber(Nothing))") };
            foreach (var (id, box) in records)
            {
                string? tip = box.Element(ns + "ToolTip")?.Value;
                boxes.Add(Unseen(box, $"R{Number(id)}_{own}", tip?.StartsWith('=') == true ? tip[1..] : null));
            }
            if (section[0].Descendants(ns + "Subreport").Any() &&
                section[0].Elements(ns + "TableCells").Elements(ns + "TableCell").Elements(ns + "ReportItems").Elements(ns + "Rectangle").FirstOrDefault() is { } band)
                Tag(band, $"B{own}", "CStr(RowNumber(Nothing)) & \"|\"");
            int columns = table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Count();
            var hidden = section.Select(Hidden).ToArray();
            section[0].AddAfterSelf(new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
                hidden.Contains("False") ? null : new XElement(ns + "Visibility", new XElement(ns + "Hidden",
                    hidden.All(h => h == "True") ? "true" : "=" + string.Join(" AndAlso ", hidden.Where(h => h != "True").Select(h => $"({h})")))),
                new XElement(ns + "TableCells", new XElement(ns + "TableCell", columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
                    new XElement(ns + "ReportItems", new XElement(ns + "Rectangle", new XAttribute("Name", $"{prefix}L{own}"),
                        new XElement(ns + "ReportItems", boxes)))))));
        }

        XElement Unseen(XElement box, string mark, string? payload)
        {
            var copy = new XElement(box);
            foreach (var element in new[] { "Visibility", "ToolTip", "Action", "ToggleImage", "UserSort", "DocumentMapLabel", "HideDuplicates", "ZIndex" })
                copy.Element(ns + element)?.Remove();
            copy.SetAttributeValue("Name", prefix + mark);
            copy.SetElementValue(ns + "Bookmark", payload == null ? $"{prefix}{mark}|" : $"=\"{prefix}{mark}|\" & {payload}");
            copy.SetElementValue(ns + "Top", "0pt");
            copy.SetElementValue(ns + "Left", "0pt");
            if (copy.Element(ns + "Width") == null) copy.SetElementValue(ns + "Width", "1pt");
            copy.SetElementValue(ns + "Height", "0pt");
            copy.SetElementValue(ns + "CanGrow", "false");
            return copy;
        }

        // A page number for each page, from copies in a page header of no height.
        bool AddPageNumbers()
        {
            var header = xml.Element(ns + "PageHeader");
            if (header?.Element(ns + "ReportItems")?.HasElements == true &&
                (header.Element(ns + "PrintOnFirstPage")?.Value != "true" || header.Element(ns + "PrintOnLastPage")?.Value != "true")) return false;
            if (header == null) xml.Add(header = new XElement(ns + "PageHeader", new XElement(ns + "Height", "0pt")));
            header.SetElementValue(ns + "PrintOnFirstPage", "true");
            header.SetElementValue(ns + "PrintOnLastPage", "true");
            var inside = header.Element(ns + "ReportItems");
            if (inside == null) header.Add(inside = new XElement(ns + "ReportItems"));
            foreach (var (id, box) in numbers)
            {
                next.PageNumbers.Add(id);
                var copy = Unseen(box, "P" + Number(id), null);
                foreach (var style in copy.Element(ns + "Style")?.Descendants().Where(e => !e.HasElements).ToArray() ?? [])
                    if (style.Value.StartsWith('=') && (Reads(style.Value, 0) || Summary().IsMatch(style.Value))) style.Remove();
                inside.Add(copy);
            }
            return true;
        }
    }

    // Run this after PrintSubreportContinuation, whose copies of the footer keep these marks.
    internal void Complete(Pages pages)
    {
        if (plan is not { } current) return;
        var footers = new List<(int Id, PageItem Item)>[pages.Count];
        var numbers = new Dictionary<int, string>[pages.Count];
        var sections = new List<Section>();
        var ended = new SortedSet<int>();
        for (int n = 0; n < pages.Count; n++)
        {
            int page = n;
            footers[n] = [];
            numbers[n] = [];
            // The items are in the order in which the sections printed.
            Items(pages[n]).RemoveAll(item => Read(item, page));
        }

        for (int n = 0; n < pages.Count; n++)
            if (sections.LastOrDefault(s => s.Page <= n) is { } last)
                foreach (var (id, item) in footers[n]) Show(id, item, last);

        if (!current.Breaks) return;
        foreach (int target in ended)
        {
            // A page before the first section has only the report header. The first record is its record.
            if (footers[target].Count > 0 || (sections.LastOrDefault(s => s.Page <= target) ?? sections.FirstOrDefault()) is not { } last) continue;
            bool Same(int n) => sections.LastOrDefault(s => s.Page <= n)?.Record == last.Record;
            var printed = Enumerable.Range(0, pages.Count).Where(n => footers[n].Count > 0 && !ended.Contains(n) || n < target && footers[n].Count > 0)
                .OrderBy(n => Math.Abs(n - target)).ToArray();
            int source = Array.Find(printed, Same) is var same && printed.Any(Same) ? same : current.Known && printed.Length > 0 ? printed[0] : -1;
            if (source < 0) continue;
            float top = footers[source].Min(f => Top(f.Item));
            var items = Items(pages[target]);
            // The engine kept the footer's room free on every page of the table, not below a report header.
            if (items.Any(i => Top(i) < top + current.Height - .01f && Bottom(i) > top + .01f)) continue;
            foreach (var (id, item) in footers[source])
            {
                var copy = (PageItem)item.Clone();
                copy.Page = pages[target];
                Show(id, copy, last);
                if (copy is PageText text && current.PageNumbers.Contains(id) && numbers[target].TryGetValue(id, out var number)) text.Text = number;
                items.Add(copy);
                footers[target].Add((id, copy));
            }
        }

        // Takes the mark off an item. True for an item that is only a mark.
        bool Read(PageItem item, int page)
        {
            if (item.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) != true) return false;
            string bookmark = item.Bookmark;
            int end = bookmark.IndexOf('|', prefix.Length);
            char kind = bookmark[prefix.Length];
            string key = bookmark[(prefix.Length + 1)..end], rest = bookmark[(end + 1)..];
            switch (kind)
            {
                case 'A':
                    Start(key, rest);
                    return true;
                case 'B':
                    end = rest.IndexOf('|');
                    Start(key, rest[..end]);
                    item.Bookmark = end == rest.Length - 1 ? null! : rest[(end + 1)..];
                    return false;
                case 'R':
                    end = key.IndexOf('_');
                    if (item is PageText text && sections.FindLast(s => s.Own == key[(end + 1)..]) is { } own)
                        own.Texts[Id(key[..end])] = new(text.Text, rest.Length > 0 ? rest : null, text.SI);
                    return true;
                case 'P':
                    numbers[page][Id(key)] = (item as PageText)?.Text ?? "";
                    return true;
            }
            item.Bookmark = rest.Length == 0 ? null! : rest;
            if (kind == 'F') footers[page].Add((Id(key), item));
            else if (kind == 'E') ended.Add(page);
            else if (page > 0) ended.Add(page - 1);
            return false;

            // A band with a subreport prints its rectangle on every page and its texts on the last.
            void Start(string own, string row)
            {
                int record = int.TryParse(row, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 0;
                if (sections.FindLast(s => s.Own == own)?.Record != record) sections.Add(new(own, page, record, []));
            }
        }

        void Show(int id, PageItem item, Section section)
        {
            if (item is not PageText text || !current.Records.TryGetValue(id, out bool style) || !section.Texts.TryGetValue(id, out var shown)) return;
            text.Text = shown.Text;
            if (shown.Tooltip != null) text.Tooltip = shown.Tooltip;
            if (style) text.SI = shown.Style;
            if (text is PageTextHtml html) html.Reset();
        }
    }

    // The expression without its totals of the whole table: aggregates with no scope, which in a table
    // footer cover the table, or with one of these scopes. Any other aggregate is left in.
    private static string WithoutTotals(string expression, string[] scopes)
    {
        for (int from = 0; Total().Match(expression, from) is { Success: true } call;)
        {
            int depth = 1, end = call.Index + call.Length;
            bool quoted = false;
            for (; end < expression.Length && depth > 0; end++)
                if (expression[end] == '"') quoted = !quoted;
                else if (!quoted) depth += expression[end] switch { '(' => 1, ')' => -1, _ => 0 };
            from = call.Index + call.Length;
            if (depth > 0) break;
            string inner = expression[from..(end - 1)];
            string? scope = LastScope().Match(inner) is { Success: true } named ? named.Groups[1].Value : null;
            if (scope != null && !scopes.Contains(scope, StringComparer.OrdinalIgnoreCase) || Summary().IsMatch(inner) || PageGlobal().IsMatch(inner)) continue;
            expression = string.Concat(expression.AsSpan(0, call.Index), "0", expression.AsSpan(end));
            from = call.Index;
        }
        return expression;
    }

    private static int Id(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
    private static string Number(int id) => id.ToString(CultureInfo.InvariantCulture);
    private static float Top(PageItem item) => item is PageLine line ? Math.Min(line.Y, line.Y2) : item.Y;
    private static float Bottom(PageItem item) => item is PageLine line ? Math.Max(line.Y, line.Y2) : item.Y + item.H;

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

    [GeneratedRegex(@"\b(Sum|Count|CountDistinct|CountRows|Avg|Min|Max|StDev|StDevP|Var|VarP)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Total();

    [GeneratedRegex(@"(?:^|,)\s*""([^""]*)""\s*$")]
    private static partial Regex LastScope();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
