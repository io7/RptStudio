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
// break row ended gets a copy of the footer. A footer with a part that cannot be worked out here,
// such as a group summary, is copied only from the last page, and only for the same last record.
internal sealed partial class PrintPageFooterRecords
{
    private readonly string prefix = "RptStudioPageFooter" + Guid.NewGuid().ToString("N");
    private Plan? plan;

    // Between the tooltip and the bookmark of a copy.
    private const char PartEnd = '\uE0F6';
    // A longer page number expression is not repeated in the page header.
    private const int MaxHeaderExpression = 32_768;

    internal bool Active => plan != null;

    private sealed class Plan
    {
        internal float Height;
        // The items that show a record, with their parts that read it.
        internal readonly Dictionary<int, Parts> Records = [];
        // The texts that show a page number, and whether their bookmark has it as well.
        internal readonly Dictionary<int, (bool Text, bool Bookmark)> PageNumbers = [];
        // Every part that changes from page to page is in one of the two sets above.
        internal bool Known = true;
        // A page that a break row ended can get a copy of the footer.
        internal bool Breaks;
        // So can the page of a report header, which comes before the first record. SP40 is not measured
        // there, so only a footer of plain fields, page numbers and running totals goes on it: no
        // conditions, and no formulas that run while the report prints.
        internal bool Cover = true;
        // A value reads the record and the page number, and is known where the record's section printed.
        internal bool OnPage;
    }

    // The object flow, the formats, the drill-down links and the record errors keep their values for
    // a record in the tooltip and the bookmark.
    private sealed record Parts(bool Text, bool Style, bool Tooltip, bool Bookmark, bool Link, bool TextOnPage, bool BookmarkOnPage);
    private sealed record Shown(string Text, string Tooltip, string Bookmark, string? Hyperlink, string? BookmarkLink, StyleInfo Style);
    private sealed record Section(int Record, Dictionary<int, Shown> Texts)
    {
        // The page on which its texts printed.
        internal int Page { get; set; } = -1;
    }

    /// <summary>Each field of the records with its expression, or null for one that is stored.</summary>
    internal static Dictionary<string, string?> CalculatedFields(XElement report)
    {
        XNamespace ns = report.Name.Namespace;
        return report.Elements(ns + "DataSets").Elements(ns + "DataSet").Elements(ns + "Fields").Elements(ns + "Field")
            .Where(f => f.Attribute("Name") != null).GroupBy(f => (string)f.Attribute("Name")!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Element(ns + "Value")?.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The page header and the page footer have no fields, so a calculated field gives its expression there. Null when
    /// the result is too long: formulas that call each other several times multiply.</summary>
    internal static string? WithoutFields(string expression, IReadOnlyDictionary<string, string?> fields, int depth = 0)
    {
        int length = expression.Length;
        string result = FieldValue().Replace(expression, match =>
        {
            // A quoted text that looks like a field stays as it is.
            if (length > MaxHeaderExpression || !match.Groups[1].Success ||
                !fields.TryGetValue(match.Groups[1].Value, out var calculated) || calculated == null) return match.Value;
            string? value = !calculated.StartsWith('=') ? $"\"{calculated.Replace("\"", "\"\"")}\""
                : depth < 8 ? WithoutFields(calculated[1..], fields, depth + 1) : null;
            length = value == null ? int.MaxValue : length + value.Length;
            return $"({value})";
        });
        return length > MaxHeaderExpression ? null : result;
    }

    internal string Rewrite(string rdl, PrintVariables? variables = null)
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

        var fields = CalculatedFields(xml);
        var items = bottom.SelectMany(r => r.Element(ns + "TableCells")!.Descendants())
            .Where(e => e.Name.LocalName is "Textbox" or "Rectangle" or "Line" or "Image").ToArray();
        var records = new List<(int Id, XElement Box)>();
        var numbers = new List<(int Id, XElement Box)>();
        string[] wholeTable = [table.Attribute("Name")!.Value, table.Element(ns + "DataSetName")?.Value ?? ""];
        foreach (string visibility in bottom.Concat(items).Select(Hidden).Where(h => h is not ("True" or "False")))
        {
            Judge(new(true, ReadsPage(visibility), false));
            next.Cover = false;
        }
        for (int id = 0; id < items.Length; id++)
        {
            var item = items[id];
            bool box = item.Name.LocalName == "Textbox";
            // The text, its style, its link, and the marks that other passes leave in the tooltip and
            // the bookmark. Each part is judged by itself, so one that is unknown leaves the others.
            var value = Look("Value");
            // PrintVariables works this text out from the tooltip, with the number of its page.
            string? tooltip = item.Element(ns + "ToolTip")?.Value;
            if (PrintVariables.IsMarked(tooltip)) next.Cover = false;
            if (variables?.ComputesText(tooltip) == true)
                value = value.Known ? value with { Page = false } : new(false, false, true);
            var bookmark = Look("Bookmark");
            var parts = new Parts(box && Shows(value, true), box && Shows(Look("Style"), false), Shows(Look("ToolTip"), false), Shows(bookmark, box),
                Shows(Look("Action"), false), value.Record && value.Page, bookmark.Record && bookmark.Page);
            if (!box)
                foreach (string part in new[] { "Value", "Style" }) Judge(Look(part));
            foreach (var other in item.Elements().Where(e => e.Name.LocalName is not ("Value" or "Style" or "ToolTip" or "Bookmark" or "Action" or "Visibility" or "ReportItems")))
                Judge(Look(other.Name.LocalName));
            if (parts.Text || parts.Style || parts.Tooltip || parts.Bookmark || parts.Link)
            {
                records.Add((id, item));
                next.Records.Add(id, parts);
                next.OnPage |= parts.Text && parts.TextOnPage || parts.Bookmark && parts.BookmarkOnPage;
            }
            var number = (Text: box && value is { Known: true, Page: true, Record: false }, Bookmark: box && bookmark is { Known: true, Page: true, Record: false });
            if (number.Text || number.Bookmark)
            {
                numbers.Add((id, item));
                next.PageNumbers.Add(id, number);
            }

            Part Look(string name)
            {
                string expression = string.Join(' ', item.Elements(ns + name).DescendantsAndSelf().Where(e => !e.HasElements && e.Value.StartsWith('=')).Select(e => e.Value));
                // The cover page comes before the first record, where a running total has no value yet.
                if (Accumulates(expression)) next.Cover = false;
                // A total of all records is the same on every page. The copies below print in another
                // scope, so one that names no scope stays unknown beside a value that changes.
                expression = WithoutTotals(expression, wholeTable, out bool local);
                bool record = Reads(expression), page = ReadsPage(expression);
                return new(record, page, !Summarizes(expression) && !expression.Contains("ReportItems!", StringComparison.OrdinalIgnoreCase) &&
                    !(local && (record || page)) && !(record && ReadsPageCount(expression)));
            }

            // Whether a section's copy tells this part. The value and the bookmark can show a page number too.
            bool Shows(Part part, bool pages)
            {
                if (!part.Known || part.Page && !pages) Judge(part);
                return part.Known && part.Record && (pages || !part.Page);
            }
        }
        if (records.Count == 0 && !next.Breaks) return rdl;

        int copies = 0;
        foreach (var row in bands.SelectMany(rows => rows).ToArray()) AddRecord(row);
        if (next.Breaks && numbers.Count > 0 && !AddPageNumbers()) next.Breaks = false;
        for (int id = 0; id < items.Length; id++) Tag(items[id], $"F{Number(id)}");
        if (next.Breaks)
            foreach (var rectangle in breaks) Tag(rectangle, rectangle.Element(ns + "PageBreakAtEnd")?.Value == "true" ? "E" : "S");
        plan = next;
        return xml.ToString(SaveOptions.DisableFormatting);

        // What the footer of another page tells about a part that is not corrected: nothing when the
        // part reads the page number, and else its value for the same last record.
        void Judge(Part part)
        {
            if (part.Page) next.Breaks = false;
            else if (part.Record || !part.Known) next.Known = false;
        }

        XElement[] Rows(XElement? band) => band?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray() ?? [];

        string Hidden(XElement item)
        {
            string hidden = item.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value.Trim().TrimStart('=').Trim() ?? "False";
            return hidden.Equals("true", StringComparison.OrdinalIgnoreCase) ? "True" : hidden.Equals("false", StringComparison.OrdinalIgnoreCase) ? "False" : hidden;
        }

        // The expression and the calculated fields that it reads, also through each other, each once.
        // Stored is true when one of them reads a field of the record.
        (List<string> Expressions, bool Stored) Follow(string expression)
        {
            var expressions = new List<string> { expression };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool stored = false;
            for (int i = 0; i < expressions.Count; i++)
            {
                foreach (Match match in FieldReference().Matches(expressions[i]))
                {
                    string name = match.Groups[1].Value;
                    if (!seen.Add(name)) continue;
                    if (fields.GetValueOrDefault(name) is { } calculated) expressions.Add(calculated);
                    else stored = true;
                }
            }
            return (expressions, stored);
        }

        // Fields!X.Value reads the record unless X is a calculated field that does not. The record's
        // number is known in every section as well.
        bool Reads(string expression)
        {
            var (expressions, stored) = Follow(expression);
            return stored || expressions.Any(RecordNumber().IsMatch) || expressions.Skip(1).Any(Summary().IsMatch);
        }

        // The page number can be in a calculated field as well, and so can a running total.
        bool ReadsPage(string expression) => Follow(expression).Expressions.Any(PageGlobal().IsMatch);

        bool ReadsPageCount(string expression) => Follow(expression).Expressions.Any(OtherPageGlobal().IsMatch);

        bool Accumulates(string expression) => Follow(expression).Expressions.Any(RunningTotal().IsMatch);

        string Expression(XElement item, string name) => item.Element(ns + name)?.Value is { } text && text.StartsWith('=') ? text : "";

        bool Summarizes(string expression) => Summary().IsMatch(RecordNumber().Replace(expression, "0"));

        void Tag(XElement item, string mark, string? payload = null)
        {
            string? bookmark = item.Element(ns + "Bookmark")?.Value;
            string tag = prefix + mark + "|";
            string rest = bookmark?.StartsWith('=') == true ? $"({bookmark[1..]})" : $"\"{bookmark?.Replace("\"", "\"\"")}\"";
            item.SetElementValue(ns + "Bookmark", payload != null ? $"=\"{tag}\" & {payload} & {rest}"
                : bookmark?.StartsWith('=') == true ? $"=\"{tag}\" & {rest}" : tag + bookmark);
        }

        // The footer's record texts for the record of one section, in a row of no height below the
        // section's row. A hidden section is not on the page. A row that grows or holds a subreport can
        // end on a later page, so its first item tells where it starts.
        void AddRecord(XElement row)
        {
            string hidden = Hidden(row);
            if (hidden == "True" || PrintBreakExpressions.IsBreakRow(row, ns)) return;
            string own = Number(copies++);
            var boxes = new List<XElement> { Unseen(new XElement(ns + "Textbox", new XElement(ns + "Value", "")), $"A{own}", "CStr(RowNumber(Nothing))") };
            foreach (var (id, box) in records)
            {
                var parts = next.Records[id];
                string Part(bool read, string name) => read ? box.Element(ns + name)!.Value[1..] : "\"\"";
                // A picture or a line has no text. An empty text box takes its link and its marks.
                var source = box.Name.LocalName == "Textbox" ? box
                    : new XElement(ns + "Textbox", new XElement(ns + "Value", ""), box.Element(ns + "Action"));
                boxes.Add(Unseen(source, $"R{Number(id)}_{own}", parts.Tooltip || parts.Bookmark
                    ? $"({Part(parts.Tooltip, "ToolTip")}) & \"{PartEnd}\" & ({Part(parts.Bookmark, "Bookmark")})" : null));
            }
            bool child = row.Descendants(ns + "Subreport").Any();
            if (child || row.Descendants(ns + "CanGrow").Any(e => e.Value.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                var starts = row.Elements(ns + "TableCells").Elements(ns + "TableCell").Elements(ns + "ReportItems").Elements()
                    .Where(e => (e.Name == ns + "Rectangle" || !child && e.Name == ns + "Textbox") && Hidden(e) != "True").ToArray();
                // One that always prints is enough.
                foreach (var start in starts.FirstOrDefault(e => Hidden(e) == "False") is { } always ? [always] : starts)
                    Tag(start, $"B{own}", "CStr(RowNumber(Nothing)) & \"|\"");
            }
            int columns = table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Count();
            row.AddAfterSelf(new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
                hidden == "False" ? null : new XElement(ns + "Visibility", new XElement(ns + "Hidden", "=" + hidden)),
                new XElement(ns + "TableCells", new XElement(ns + "TableCell", columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
                    new XElement(ns + "ReportItems", new XElement(ns + "Rectangle", new XAttribute("Name", $"{prefix}L{own}"),
                        new XElement(ns + "ReportItems", boxes)))))));
        }

        XElement Unseen(XElement box, string mark, string? payload)
        {
            var copy = new XElement(box);
            foreach (var element in new[] { "Visibility", "ToolTip", "ToggleImage", "UserSort", "DocumentMapLabel", "HideDuplicates", "ZIndex" })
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
            var copies = new List<XElement>();
            foreach (var (id, box) in numbers)
            {
                var number = next.PageNumbers[id];
                string? text = number.Text ? WithoutFields(box.Element(ns + "Value")!.Value, fields) : "", bookmark = number.Bookmark ? WithoutFields(Expression(box, "Bookmark"), fields) : "";
                if (text == null || bookmark == null) return false;
                var copy = Unseen(box, "P" + Number(id), number.Bookmark ? $"({bookmark[1..]})" : null);
                copy.Element(ns + "Action")?.Remove();
                copy.SetElementValue(ns + "Value", text);
                foreach (var style in copy.Element(ns + "Style")?.Descendants().Where(e => !e.HasElements && e.Value.StartsWith('=')).ToArray() ?? [])
                {
                    if (!Reads(style.Value) && !Summarizes(style.Value) && WithoutFields(style.Value, fields) is { } plain) style.Value = plain;
                    else style.Remove();
                }
                copies.Add(copy);
            }
            if (header == null) xml.Add(header = new XElement(ns + "PageHeader", new XElement(ns + "Height", "0pt")));
            header.SetElementValue(ns + "PrintOnFirstPage", "true");
            header.SetElementValue(ns + "PrintOnLastPage", "true");
            var inside = header.Element(ns + "ReportItems");
            if (inside == null) header.Add(inside = new XElement(ns + "ReportItems"));
            inside.Add(copies);
            return true;
        }
    }

    // Run this after PrintSubreportContinuation, whose copies of the footer keep these marks.
    internal void Complete(Pages pages)
    {
        if (plan is not { } current) return;
        var footers = new List<(int Id, PageItem Item)>[pages.Count];
        var numbers = new Dictionary<int, (string Text, string Bookmark)>[pages.Count];
        // The last section of each row, the last one on each page, and the first of all.
        var printed = new Dictionary<string, Section>(StringComparer.Ordinal);
        var last = new Section?[pages.Count];
        Section? first = null;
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
        {
            if (n > 0) last[n] ??= last[n - 1];
            if (last[n] is { } section)
                foreach (var (id, item) in footers[n]) Show(id, item, section, n);
        }

        if (!current.Breaks) return;
        int final = pages.Count - 1;
        foreach (int target in ended)
        {
            // A page before the first section has only the report header, and the first record is its record.
            if (footers[target].Count > 0 || (last[target] ?? (current.Cover && first?.Record == 1 ? first : null)) is not { } section) continue;
            if (current.OnPage && section.Page != target) continue;
            // The engine printed the last page's footer with the last record. Above a row that did not
            // fit it used that row, which shows in the parts that are not corrected here.
            int source = -1;
            if (current.Known)
                source = Enumerable.Range(0, pages.Count).Where(n => footers[n].Count > 0).OrderBy(n => Math.Abs(n - target)).FirstOrDefault(-1);
            else if (footers[final].Count > 0 && last[final]?.Record == section.Record) source = final;
            if (source < 0) continue;
            float top = footers[source].Min(f => Top(f.Item));
            var items = Items(pages[target]);
            // The engine kept the footer's room free on every page of the table, not below a report header.
            if (items.Any(i => Top(i) < top + current.Height - .01f && Bottom(i) > top + .01f)) continue;
            foreach (var (id, item) in footers[source])
            {
                var copy = (PageItem)item.Clone();
                copy.Page = pages[target];
                Show(id, copy, section, target);
                if (copy is PageText text && current.PageNumbers.TryGetValue(id, out var parts) && numbers[target].TryGetValue(id, out var number))
                {
                    if (parts.Text)
                    {
                        text.Text = number.Text;
                        // The copy holds the runs that the engine measured on its own page.
                        if (text is PageTextHtml html) html.Reset();
                    }
                    if (parts.Bookmark) text.Bookmark = number.Bookmark;
                }
                items.Add(copy);
                footers[target].Add((id, copy));
            }
        }

        // Takes the marks off an item. True for an item that is only a mark. A band that breaks the page
        // and starts a section has two.
        bool Read(PageItem item, int page)
        {
            while (item.Bookmark?.StartsWith(prefix, StringComparison.Ordinal) == true)
            {
                string bookmark = item.Bookmark;
                int end = bookmark.IndexOf('|', prefix.Length);
                char kind = bookmark[prefix.Length];
                string key = bookmark[(prefix.Length + 1)..end], rest = bookmark[(end + 1)..];
                switch (kind)
                {
                    case 'A':
                        Start(key, rest);
                        return true;
                    case 'R':
                        end = key.IndexOf('_');
                        if (item is PageText text && printed.TryGetValue(key[(end + 1)..], out var own))
                        {
                            int part = rest.IndexOf(PartEnd);
                            own.Texts[Id(key[..end])] = new(text.Text, part < 0 ? "" : rest[..part], part < 0 ? "" : rest[(part + 1)..],
                                text.HyperLink, text.BookmarkLink, text.SI);
                            own.Page = page;
                        }
                        return true;
                    case 'P':
                        numbers[page][Id(key)] = ((item as PageText)?.Text ?? "", rest);
                        return true;
                    case 'B':
                        end = rest.IndexOf('|');
                        Start(key, rest[..end]);
                        rest = rest[(end + 1)..];
                        break;
                    case 'F':
                        footers[page].Add((Id(key), item));
                        break;
                    case 'E':
                        ended.Add(page);
                        break;
                    default:
                        if (page > 0) ended.Add(page - 1);
                        break;
                }
                item.Bookmark = rest.Length == 0 ? null! : rest;
            }
            return false;

            // A band with a subreport prints its rectangle on every page and its texts on the last.
            void Start(string own, string row)
            {
                int record = int.TryParse(row, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : 0;
                if (printed.TryGetValue(own, out var section) && section.Record == record) return;
                printed[own] = last[page] = section = new(record, []);
                first ??= section;
            }
        }

        void Show(int id, PageItem item, Section section, int page)
        {
            if (!current.Records.TryGetValue(id, out var parts) || !section.Texts.TryGetValue(id, out var shown)) return;
            bool here = section.Page == page;
            if (parts.Tooltip) item.Tooltip = shown.Tooltip;
            if (parts.Bookmark && (here || !parts.BookmarkOnPage)) item.Bookmark = shown.Bookmark.Length == 0 ? null! : shown.Bookmark;
            if (parts.Link) (item.HyperLink, item.BookmarkLink) = (shown.Hyperlink!, shown.BookmarkLink!);
            if (item is not PageText text) return;
            if (parts.Style) text.SI = shown.Style;
            if (!parts.Text || parts.TextOnPage && !here) return;
            text.Text = shown.Text;
            if (text is PageTextHtml html) html.Reset();
        }
    }

    // What an expression reads. A part that is not known in a section's row stays as the engine printed it.
    private readonly record struct Part(bool Record, bool Page, bool Known);

    // The expression without its totals of the whole table: aggregates with no scope, which in a table
    // footer cover the table, or with one of these scopes. Any other aggregate is left in. Local is
    // true when one of the totals had no scope. A running value of the whole table and a value of the
    // record before it go with the record, as the record's number does.
    private static string WithoutTotals(string expression, string[] scopes, out bool local)
    {
        local = false;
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
            bool running = RunningTotal().IsMatch(call.Value);
            if (scope == null && running || scope != null && !scopes.Contains(scope, StringComparer.OrdinalIgnoreCase) || Summary().IsMatch(inner) || PageGlobal().IsMatch(inner)) continue;
            local |= scope == null;
            string rest = running ? "RowNumber(Nothing)" : "0";
            expression = string.Concat(expression.AsSpan(0, call.Index), rest, expression.AsSpan(end));
            from = call.Index + rest.Length;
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

    // The number of pages is not known while a section prints.
    [GeneratedRegex(@"Globals!(TotalPages|OverallPageNumber|OverallTotalPages|PageName)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OtherPageGlobal();

    [GeneratedRegex(@"Fields!\s*([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase)]
    private static partial Regex FieldReference();

    [GeneratedRegex(@"""[^""]*""|Fields!\s*([A-Za-z_][A-Za-z0-9_]*)\.Value\b", RegexOptions.IgnoreCase)]
    private static partial Regex FieldValue();

    [GeneratedRegex(@"\b(Sum|Count|CountDistinct|CountRows|Avg|Min|Max|First|Last|RunningValue|RowNumber|Previous|Next|StDev|StDevP|Var|VarP|Aggregate)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Summary();

    [GeneratedRegex(@"\b(RunningValue|Previous)\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex RunningTotal();

    [GeneratedRegex(@"\bRowNumber\s*\(\s*Nothing\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex RecordNumber();

    // A total of PrintAllRecords is the first value of its column.
    [GeneratedRegex(@"\b(Sum|Count|CountDistinct|CountRows|Avg|Min|Max|StDev|StDevP|Var|VarP|RunningValue|Previous|First(?=\(Fields!RptStudioTotal\d))\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex Total();

    [GeneratedRegex(@"(?:^|,)\s*""([^""]*)""\s*$")]
    private static partial Regex LastScope();

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    private static extern ref List<PageItem> Items(Page page);
}
