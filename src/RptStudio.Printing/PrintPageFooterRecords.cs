using System.Data;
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
// break row ended gets a copy of the footer. For a database picture the detail or group section
// supplies the image and the footer supplies its position. A footer with an unknown part is
// copied only from the last page, and only for the same last record.
//
// A page footer without a field is a band of the page, and prints outside the records. The result of a
// format formula is in the records all the same. A result that is the same in every record goes into the
// band as it is. An item with any other result takes the parts of the last section, as above.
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
        // Text boxes that have to stay in the footer until every page has its copy.
        internal readonly Dictionary<int, string> HideWhen = [];
        // Database pictures evaluated in detail and group rows, in print order.
        internal readonly HashSet<int> Pictures = [];
        // The texts that show a page number, and whether their bookmark has it as well.
        internal readonly Dictionary<int, (bool Text, bool Bookmark)> PageNumbers = [];
        // Every part that changes from page to page is accounted for above.
        internal bool Known = true;
        // A page that a break row ended can get a copy of the footer.
        internal bool Breaks;
        // So can the page of a report header, which comes before the first record. SP40 is not measured
        // there, so only a footer of plain fields, page numbers and running totals goes on it: no
        // conditions, and no formulas that run while the report prints.
        internal bool Cover = true;
        // A value reads the record and the page number, and is known where the record's section printed.
        internal bool OnPage;
        // The items from this one on are in the band of the page, which prints on every page by itself.
        internal int PageBand = int.MaxValue;
    }

    // The object flow, the formats, the drill-down links and the record errors keep their values for
    // a record in the tooltip and the bookmark.
    private sealed record Parts(bool Text, bool Style, bool Tooltip, bool Bookmark, bool Link, bool TextOnPage, bool BookmarkOnPage, bool MaskedCounter);
    private sealed record Shown(string Text, string Tooltip, string Bookmark, string? Hyperlink, string? BookmarkLink, StyleInfo Style, bool Visible);
    private sealed record Section(int Record, Dictionary<int, Shown> Texts)
    {
        // The page on which its texts printed.
        internal int Page { get; set; } = -1;
        internal Dictionary<int, PageImage>? Pictures { get; set; }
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

    internal string Rewrite(string rdl, PrintVariables? variables = null, DataTable? data = null,
        IReadOnlySet<string>? constants = null, List<string>? warnings = null)
    {
        plan = null;
        bool pageBand = rdl.Contains("<PageFooter", StringComparison.Ordinal) || rdl.Contains("<PageHeader", StringComparison.Ordinal);
        if (!pageBand && !rdl.Contains("FooterRowsAtBottomOfPage", StringComparison.Ordinal)) return rdl;
        var xml = XElement.Parse(rdl);
        XNamespace ns = xml.Name.Namespace;
        var fields = CalculatedFields(xml);
        XElement[] pageBands = pageBand ? [.. new[] { "PageHeader", "PageFooter" }.Select(name => xml.Element(ns + name)).OfType<XElement>()] : [];
        bool changed = false;
        foreach (var one in pageBands) changed |= Settle(one, fields, data, constants);
        var body = xml.Element(ns + "Body");
        var table = body?.Element(ns + "ReportItems")?.Elements(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        // Rows in columns side by side do not print from the top of the page to its foot.
        if ((int?)body?.Element(ns + "Columns") > 1) table = null;
        var next = new Plan();
        var footer = Rows(table?.Element(ns + "Footer"));
        var bottom = BottomRows();
        int count = bottom.Length;
        bottom = bottom.Where(r => Hidden(r) != "True").ToArray();
        var band = BandItems();
        // The items of the band that show the first record on each page.
        var first = new HashSet<XElement>(band);
        if (table == null || bottom.Length == 0 && band.All(OfHeader)) return Unchanged();
        var groups = table.Elements(ns + "TableGroups").Elements(ns + "TableGroup").ToArray();
        var groupScopes = groups.Elements(ns + "Grouping").Attributes("Name").Select(a => a.Value)
            .Where(name => PrintSummaryGroups.GroupName().IsMatch(name)).ToHashSet(StringComparer.Ordinal);
        var details = table.Element(ns + "Details");
        var bands = groups
            .SelectMany(g => new[] { Rows(g.Element(ns + "Header")), Rows(g.Element(ns + "Footer")) })
            .Append(Rows(details)).ToList();
        // Also the break after a report header, which prints above the table or in a table of its own.
        var breaks = body.Descendants(ns + "Rectangle").Where(r => r.Element(ns + "PageBreakAtEnd")?.Value == "true" ||
            r.Element(ns + "PageBreakAtStart")?.Value == "true").ToArray();
        // A report footer has the last record, which the section above it shows as well. Nothing may
        // print before its subreport: a page that holds anything takes the child's first page break.
        if (!footer[..^count].Descendants(ns + "Subreport").Any()) bands.Add(footer[..^count]);
        next.Breaks = bottom.Length > 0 && breaks.Length > 0;

        var items = bottom.SelectMany(r => r.Element(ns + "TableCells")!.Descendants()).Where(IsItem).ToArray();
        var records = new List<(int Id, XElement Box)>();
        var numbers = new List<(int Id, XElement Box)>();
        string[] wholeTable = [table.Attribute("Name")!.Value, table.Element(ns + "DataSetName")?.Value ?? ""];
        foreach (string visibility in bottom.Select(Hidden).Where(h => h is not ("True" or "False")))
        {
            JudgeRow(new(true, ReadsPage(visibility), false));
            next.Cover = false;
        }
        next.PageBand = items.Length;
        items = [.. items, .. band.Where(i => !OfHeader(i))];
        first.ExceptWith(items);
        for (int id = 0; id < items.Length; id++)
        {
            var item = items[id];
            bool box = item.Name.LocalName == "Textbox";
            string hidden = Hidden(item);
            bool conditional = id < next.PageBand && hidden is not ("True" or "False");
            // A hidden growing box must stay empty while the engine measures it.
            // SuppressTextbox keeps this condition on the value as well as on the box.
            bool measured = item.Element(ns + "CanGrow") is { } grow && !grow.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
            bool defer = conditional && data is not { Rows.Count: 0 } && box &&
                (!measured || Expression(item, "Value").StartsWith($"=IIF({hidden}, Nothing, ", StringComparison.Ordinal)) &&
                Look("Visibility") is { Known: true, Record: true, Page: false };
            // The text, its style, its link, and the marks that other passes leave in the tooltip and
            // the bookmark. Each part is judged by itself, so one that is unknown leaves the others.
            var value = Look("Value");
            // PrintVariables works this text out from the tooltip, with the number of its page.
            string? tooltip = item.Element(ns + "ToolTip")?.Value;
            bool marked = PrintVariables.IsMarked(tooltip);
            if (marked) next.Cover = false;
            bool maskedCounter = defer && value.Page && !marked && AddMaskedCounter(item, id, hidden);
            if (maskedCounter) value = new(false, false, true);
            if (variables?.ComputesText(tooltip) == true)
                value = value.Known ? value with { Page = false } : new(false, false, true);
            var bookmark = Look("Bookmark");
            var parts = new Parts(box && Shows(value, true), Shows(Look("Style"), false), Shows(Look("ToolTip"), false), Shows(bookmark, box),
                Shows(Look("Action"), false), value.Record && value.Page, bookmark.Record && bookmark.Page, maskedCounter);
            if ((details != null || groups.Length > 0) && id < next.PageBand && item.Name.LocalName == "Image" &&
                item.Element(ns + "Source")?.Value == "Database" && Hidden(item) == "False" &&
                value is { Known: true, Record: true, Page: false } &&
                PictureField().Match(Expression(item, "Value")) is { Success: true } field &&
                fields.TryGetValue(field.Groups[1].Value, out var calculated) && calculated == null)
                next.Pictures.Add(id);
            else if (!box) Judge(value);
            foreach (var other in item.Elements().Where(e => e.Name.LocalName is not ("Value" or "Style" or "ToolTip" or "Bookmark" or "Action" or "Visibility" or "ReportItems")))
                Judge(Look(other.Name.LocalName));
            if (id >= next.PageBand && ReadsField("=" + hidden)) first.Add(item);
            if (conditional)
            {
                next.Cover = false;
                if (defer && value.Known)
                {
                    next.HideWhen.Add(id, hidden);
                    item.Element(ns + "Visibility")!.Remove();
                }
                else JudgeRow(new(true, ReadsPage(hidden), false));
            }
            if (parts.Text || parts.Style || parts.Tooltip || parts.Bookmark || parts.Link || next.HideWhen.ContainsKey(id))
            {
                records.Add((id, item));
                next.Records.Add(id, parts);
                next.OnPage |= parts.Text && parts.TextOnPage || parts.Bookmark && parts.BookmarkOnPage;
            }
            if (id >= next.PageBand) continue;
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
                expression = WithoutTotals(FirstValue().Replace(expression, "0"), wholeTable,
                    id < next.PageBand ? groupScopes : null, out bool local, out bool grouped);
                if (grouped) next.Cover = false;
                bool record = grouped || Reads(expression), page = ReadsPage(expression);
                return new(record, page, !Summarizes(expression) && !expression.Contains("ReportItems!", StringComparison.OrdinalIgnoreCase) &&
                    !(local && (record || page)) && !(record && ReadsPageCount(expression)));
            }

            // What the footer of another page tells about a part that is not corrected: nothing when the
            // part reads the page number, and else its value for the same last record.
            void Judge(Part part)
            {
                if (id >= next.PageBand) { if (part.Record) first.Add(item); }
                else JudgeRow(part);
            }

            // Whether a section's copy tells this part. The value and the bookmark can show a page number too.
            bool Shows(Part part, bool pages)
            {
                if (!part.Known || part.Page && !pages) Judge(part);
                return part.Known && part.Record && (pages || !part.Page);
            }
        }
        if (!next.Known) next.Pictures.Clear();
        if (records.Count == 0 && next.Pictures.Count == 0 && !next.Breaks) return Unchanged();

        int copies = 0;
        foreach (var row in bands.SelectMany(rows => rows).ToArray()) AddRecord(row);
        ReadFirstRecord();
        if (next.Breaks && numbers.Count > 0 && !AddPageNumbers()) next.Breaks = false;
        for (int id = 0; id < items.Length; id++)
        {
            if (next.Pictures.Contains(id)) AddPictureSlot(items[id], Number(id));
            // Selection or suppression can leave no printed section. Keep the footer's own
            // visibility result alongside its bookmark until we know which record applies.
            Tag(items[id], $"F{Number(id)}", next.HideWhen.TryGetValue(id, out var condition)
                ? $"IIf({condition}, \"\", \"{prefix}V|\")" : null);
        }
        if (next.Breaks)
            foreach (var rectangle in breaks) Tag(rectangle, rectangle.Element(ns + "PageBreakAtEnd")?.Value == "true" ? "E" : "S");
        plan = next;
        return xml.ToString(SaveOptions.DisableFormatting);

        void JudgeRow(Part part)
        {
            if (part.Page) next.Breaks = false;
            else if (part.Record || !part.Known) next.Known = false;
        }

        string Unchanged()
        {
            ReadFirstRecord();
            return changed || band.Length > 0 ? xml.ToString(SaveOptions.DisableFormatting) : rdl;
        }

        // The rows at the foot of each page, unless one of them has a part that is not a plain item.
        XElement[] BottomRows()
        {
            if (!int.TryParse(table?.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out int count) || count <= 0 || footer.Length < count) return [];
            var found = footer[^count..];
            float height = 0;
            foreach (var row in found.Where(r => Hidden(r) != "True"))
            {
                if (!Points(row.Element(ns + "Height")?.Value, out double points) ||
                    row.Descendants().Any(e => e.Name.LocalName is "Subreport" or "Table" or "List" or "Matrix")) return [];
                height += (float)points;
            }
            next.Height = height;
            return found;
        }

        bool IsItem(XElement e) => e.Name.LocalName is "Textbox" or "Rectangle" or "Line" or "Image";

        bool OfHeader(XElement item) => item.Ancestors(ns + "PageHeader").Any();

        // The items of the page header and the page footer with a part that reads a record.
        XElement[] BandItems() => [.. pageBands.Descendants().Where(e => IsItem(e) && !e.Ancestors().Any(a => a.Name.LocalName is "Table" or "List" or "Matrix") &&
            Parts(e).Any(part => ReadsField(part.Value) || part.Value.StartsWith('=') && RecordNumber().IsMatch(part.Value)))];

        // The expressions and the fixed values of one item, without those of the items inside it.
        IEnumerable<XElement> Parts(XElement item) => item.Elements().Where(part => part.Name != ns + "ReportItems").DescendantsAndSelf().Where(part => !part.HasElements);

        // The band has no record of its own, and the engine writes an error for a field in it.
        void ReadFirstRecord()
        {
            foreach (string name in first.Where(i => Parts(i).Any(part => ReadsField(part.Value))).Select(i => (string?)i.Attribute("Name") ?? "")
                .Where(n => !n.StartsWith("RptStudioObjectLayout", StringComparison.Ordinal)))
            {
                string warning = $"{(name.StartsWith("Backdrop_", StringComparison.Ordinal) ? "Section color" : name)}: a page header or footer without a field has no record, so the format is that of the first record.";
                if (warnings?.Contains(warning) == false) warnings.Add(warning);
            }
            foreach (var text in band.SelectMany(Parts).Where(part => ReadsField(part.Value)))
                text.Value = BandValue().Replace(text.Value, match => match.Groups[1].Success ? First(match.Groups[1].Value) : match.Value);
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

        // A null value can leave no image at all on the source page. Keep its footprint
        // independently, without changing the picture the engine printed on that page.
        void AddPictureSlot(XElement item, string id)
        {
            var slot = new XElement(ns + "Textbox", new XAttribute("Name", prefix + "T" + id),
                new XElement(ns + "Value", ""), new XElement(ns + "CanGrow", "false"),
                item.Elements().Where(e => e.Name.LocalName is "Top" or "Left" or "Width" or "Height" or "ZIndex"));
            Tag(slot, "T" + id);
            // A table cell holds one item. The converter normally already provides
            // the rectangle that contains all the objects in a footer section.
            if (item.Parent?.Parent?.Name == ns + "TableCell")
            {
                var inside = new XElement(ns + "ReportItems");
                item.ReplaceWith(new XElement(ns + "Rectangle", new XAttribute("Name", prefix + "C" + id), inside));
                inside.Add(slot, item);
            }
            else item.AddBeforeSelf(slot);
        }

        // The footer's values for the record of one section, in a row of no height below the
        // section's row. A hidden section is not on the page. A row that grows or holds a subreport can
        // end on a later page, so its first item tells where it starts.
        void AddRecord(XElement row)
        {
            string hidden = Hidden(row);
            if (hidden == "True" || PrintBreakExpressions.IsBreakRow(row, ns)) return;
            string own = Number(copies++);
            // A group header supplies its first record and a group footer its last, just as for text.
            var section = row.Parent?.Parent;
            bool pictures = next.Pictures.Count > 0 && (section == details || section?.Parent?.Name == ns + "TableGroup");
            var boxes = new List<XElement> { Unseen(new XElement(ns + "Textbox", new XElement(ns + "Value", "")),
                (pictures ? "D" : "A") + own, "CStr(RowNumber(Nothing))") };
            if (pictures)
                foreach (int id in next.Pictures)
                {
                    // Let the engine bind the binary field in print order. No conversion to
                    // text or lookup by input row number, which can differ after a sort.
                    var image = new XElement(items[id]);
                    string mark = $"I{Number(id)}_{own}";
                    image.SetAttributeValue("Name", prefix + mark);
                    image.SetElementValue(ns + "Top", "0pt");
                    image.SetElementValue(ns + "Left", "0pt");
                    image.SetElementValue(ns + "Height", "0pt");
                    image.Element(ns + "ZIndex")?.Remove();
                    Tag(image, mark);
                    boxes.Add(image);
                }
            foreach (var (id, box) in records)
            {
                var parts = next.Records[id];
                string Part(bool read, string name) => read ? box.Element(ns + name)!.Value[1..] : "\"\"";
                // A picture or a line has no text. An empty text box takes its style, its link and its marks.
                var source = box.Name.LocalName == "Textbox" ? box
                    : new XElement(ns + "Textbox", new XElement(ns + "Value", ""), box.Element(ns + "Action"), parts.Style ? box.Element(ns + "Style") : null);
                var copy = Unseen(source, $"R{Number(id)}_{own}", parts.Tooltip || parts.Bookmark
                    ? $"({Part(parts.Tooltip, "ToolTip")}) & \"{PartEnd}\" & ({Part(parts.Bookmark, "Bookmark")})" : null);
                if (next.HideWhen.TryGetValue(id, out string? condition))
                    copy.SetElementValue(ns + "ToolTip", $"=IIf({condition}, \"0\", \"1\")");
                boxes.Add(copy);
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

        // SuppressTextbox also blanks the value. Only the condition reads the record in
        // these special fields. Read the unmasked counter in the page header, where the
        // final count is known, and leave the original expression in place for layout.
        bool AddMaskedCounter(XElement box, int id, string hidden)
        {
            string value = Expression(box, "Value"), mask = $"=IIF({hidden}, Nothing, ";
            if (!value.StartsWith(mask, StringComparison.Ordinal) || !value.EndsWith(')')) return false;
            string counter = value[mask.Length..^1];
            var bookmark = box.Element(ns + "Bookmark");
            if (bookmark != null && variables?.IsPlainPageLabel(bookmark.Value) != true) return false;
            if (counter is not ("Globals!PageNumber" or "Globals!TotalPages" or "\"Page \" & Globals!PageNumber & \" of \" & Globals!TotalPages") ||
                box.Element(ns + "Style")?.Descendants().Any(e => e.Value.StartsWith('=')) == true) return false;
            var copy = Unseen(box, "P" + Number(id), null);
            copy.Element(ns + "Action")?.Remove();
            copy.SetElementValue(ns + "Value", "=" + counter);
            if (!AddToHeader([copy])) return false;
            bookmark?.Remove();
            return true;
        }

        // A page number for each page, from copies in a page header of no height.
        bool AddPageNumbers()
        {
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
            return AddToHeader(copies);
        }

        bool AddToHeader(List<XElement> copies)
        {
            var header = xml.Element(ns + "PageHeader");
            if (header?.Element(ns + "ReportItems")?.HasElements == true &&
                (header.Element(ns + "PrintOnFirstPage")?.Value != "true" || header.Element(ns + "PrintOnLastPage")?.Value != "true")) return false;
            if (header == null) xml.Add(header = new XElement(ns + "PageHeader", new XElement(ns + "Height", "0pt")));
            header.SetElementValue(ns + "PrintOnFirstPage", "true");
            header.SetElementValue(ns + "PrintOnLastPage", "true");
            var inside = header.Element(ns + "ReportItems");
            if (inside == null) header.Add(inside = new XElement(ns + "ReportItems"));
            inside.Add(copies);
            return true;
        }
    }

    private static bool ReadsField(string expression) => expression.StartsWith('=') && BandValue().Matches(expression).Any(m => m.Groups[1].Success);

    // The value of a field in the first record of the report, which is the same on every page.
    private static string First(string field) => $"First(Fields!{field}.Value, \"DataSet1\")";

    /// <summary>Takes each value that is the same in every record out of the records, so that nothing has to follow them for it.
    /// One of these constants also holds when the selection leaves no record. True when something changed.</summary>
    private static bool Settle(XElement band, IReadOnlyDictionary<string, string?> fields, DataTable? data, IReadOnlySet<string>? constants)
    {
        if (data is not { Rows.Count: > 0 }) return false;
        var columns = band.Document?.Root ?? band.Parent!;
        var stored = columns.Descendants(band.Name.Namespace + "Field").Where(f => f.Element(band.Name.Namespace + "DataField") != null)
            .GroupBy(f => (string?)f.Attribute("Name") ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Element(band.Name.Namespace + "DataField")!.Value, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var text in band.DescendantNodes().OfType<XText>().Where(t => t.Value.StartsWith('=')).ToArray())
            text.Value = FieldValue().Replace(WithoutFields(text.Value, fields) ?? text.Value, match =>
            {
                if (!match.Groups[1].Success) return match.Value;
                string name = match.Groups[1].Value;
                if (!values.TryGetValue(name, out string? value)) values.Add(name, value = Constant(name));
                changed |= value != null;
                return value ?? match.Value;
            });
        return changed;

        string? Constant(string name)
        {
            if (data.Columns[stored.GetValueOrDefault(name, name)] is not { } column) return null;
            object first = data.Rows[0][column];
            if (!data.Rows.Cast<DataRow>().All(row => row[column].Equals(first))) return null;
            if (constants?.Contains(column.ColumnName) != true) return First(name);
            return first switch
            {
                DBNull => "Nothing",
                string text => "\"" + text.Replace("\"", "\"\"") + "\"",
                bool flag => flag ? "True" : "False",
                double or int => ((IFormattable)first).ToString(null, CultureInfo.InvariantCulture),
                _ => null
            };
        }
    }

    // Run this after PrintSubreportContinuation, whose copies of the footer keep these marks.
    internal void Complete(Pages pages)
    {
        if (plan is not { } current) return;
        var footers = new List<(int Id, PageItem Item)>[pages.Count];
        var visibleInFooter = new HashSet<PageItem>(ReferenceEqualityComparer.Instance);
        var bands = new List<(int Id, PageItem Item)>[pages.Count];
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
            bands[n] = [];
            numbers[n] = [];
            // The items are in the order in which the sections printed.
            Items(pages[n]).RemoveAll(item => Read(item, page));
        }

        for (int n = 0; n < pages.Count; n++)
        {
            if (n > 0) last[n] ??= last[n - 1];
            if (last[n] is { } section)
                foreach (var (id, item) in footers[n].Concat(bands[n])) Show(id, item, section, n);
        }

        // Only plans that can repeat the footer mark the breaks in ended.
        int final = pages.Count - 1;
        foreach (int target in ended)
        {
            // A page before the first section has only the report header, and the first record is its record.
            if (footers[target].Count > 0 || (last[target] ?? (current.Cover && first?.Record == 1 ? first : null)) is not { } section) continue;
            if (current.OnPage && section.Page != target) continue;
            // The engine printed the last page's footer with the last record. Above a row that did not
            // fit it used that row, which shows in the parts that are not corrected here.
            int source = -1;
            var pictures = section.Pictures;
            if (current.Known && (current.Pictures.Count == 0 || pictures != null))
                source = Enumerable.Range(0, pages.Count).Where(n => footers[n].Count > 0).OrderBy(n => Math.Abs(n - target)).FirstOrDefault(-1);
            else if (footers[final].Count > 0 && last[final]?.Record == section.Record) source = final;
            if (source < 0) continue;
            float top = footers[source].Min(f => Top(f.Item));
            var items = Items(pages[target]);
            // The engine kept the footer's room free on every page of the table, not below a report header.
            if (items.Any(i => Top(i) < top + current.Height - .01f && Bottom(i) > top + .01f)) continue;
            last[target] ??= section;
            foreach (var (id, item) in footers[source])
            {
                // The position survives even when the source page had no picture.
                if (pictures != null && current.Pictures.Contains(id) && item is PageImage) continue;
                var copy = (PageItem)item.Clone();
                footers[target].Add((id, copy));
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
            }
        }

        // Use the last printed section, even when the next row overflowed or the last
        // rows were suppressed. Replace the slot in place so overlaid text stays on top.
        if (current.Pictures.Count > 0)
            for (int n = 0; n < pages.Count; n++)
            {
                var items = Items(pages[n]);
                foreach (var (id, item) in footers[n])
                {
                    if (!current.Pictures.Contains(id)) continue;
                    if (item is PageImage)
                    {
                        if (last[n]?.Pictures != null) items.Remove(item);
                        continue;
                    }
                    int index = items.IndexOf(item);
                    if (index < 0) continue;
                    if (last[n] is not { Pictures: { } pictures } section || !pictures.TryGetValue(id, out var image))
                    {
                        items.RemoveAt(index);
                        continue;
                    }
                    var copy = (PageImage)image.Clone();
                    (copy.X, copy.Y, copy.W, copy.H, copy.ZIndex) = (item.X, item.Y, item.W, item.H, item.ZIndex);
                    copy.Page = pages[n];
                    Show(id, copy, section, n);
                    items[index] = copy;
                }
            }

        // A box hidden on the last page can still be the only template for an earlier page.
        // A page before the first detail has no section, but it still has a final page count.
        if (current.HideWhen.Count > 0)
            for (int n = 0; n < pages.Count; n++)
                foreach (var (id, item) in footers[n])
                {
                    if (!current.HideWhen.ContainsKey(id)) continue;
                    if (!(last[n]?.Texts.GetValueOrDefault(id)?.Visible ?? visibleInFooter.Contains(item)))
                        Items(pages[n]).Remove(item);
                    else if (current.Records[id].MaskedCounter && item is PageText text && numbers[n].TryGetValue(id, out var number))
                    {
                        text.Text = number.Text;
                        if (text is PageTextHtml html) html.Reset();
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
                    case 'D':
                        Start(key, rest);
                        // An empty set means the section printed with null pictures.
                        if (kind == 'D') printed[key].Pictures = [];
                        return true;
                    case 'I':
                        end = key.IndexOf('_');
                        if (item is PageImage image && printed.GetValueOrDefault(key[(end + 1)..])?.Pictures is { } pictures)
                        {
                            image.Bookmark = rest.Length == 0 ? null! : rest;
                            pictures[Id(key[..end])] = image;
                        }
                        return true;
                    case 'T':
                        footers[page].Add((Id(key), item));
                        break;
                    case 'R':
                        end = key.IndexOf('_');
                        if (item is PageText text && printed.TryGetValue(key[(end + 1)..], out var own))
                        {
                            int part = rest.IndexOf(PartEnd);
                            own.Texts[Id(key[..end])] = new(text.Text, part < 0 ? "" : rest[..part], part < 0 ? "" : rest[(part + 1)..],
                                text.HyperLink, text.BookmarkLink, text.SI, text.Tooltip == "1");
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
                        (Id(key) < current.PageBand ? footers : bands)[page].Add((Id(key), item));
                        break;
                    case 'V':
                        visibleInFooter.Add(item);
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
            if (parts.Style) item.SI = shown.Style;
            if (item is not PageText text) return;
            if (!parts.Text || parts.TextOnPage && !here) return;
            text.Text = shown.Text;
            if (text is PageTextHtml html) html.Reset();
        }
    }

    // What an expression reads. A part that is not known in a section's row stays as the engine printed it.
    private readonly record struct Part(bool Record, bool Page, bool Known);

    // The expression without its totals of the whole table: aggregates with no scope, which in a table
    // footer cover the table, or with one of these scopes. Local is true for a total with no scope.
    // A summary naming a group of this table follows the record just like a running value. The
    // section's copy keeps the original expression, so the engine totals the whole named group
    // even when the page ends partway through it.
    private static string WithoutTotals(string expression, string[] scopes, IReadOnlySet<string>? groups, out bool local, out bool grouped)
    {
        local = grouped = false;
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
            bool group = !running && scope != null && groups?.Contains(scope) == true;
            if (scope == null ? running : !group && !scopes.Contains(scope, StringComparer.OrdinalIgnoreCase)) continue;
            if (Summary().IsMatch(inner) || PageGlobal().IsMatch(inner)) continue;
            local |= scope == null;
            grouped |= group;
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

    [GeneratedRegex(@"^=Fields!([A-Za-z_][A-Za-z0-9_]*)\.Value$", RegexOptions.IgnoreCase)]
    private static partial Regex PictureField();

    [GeneratedRegex(@"""[^""]*""|Fields!\s*([A-Za-z_][A-Za-z0-9_]*)\.Value\b", RegexOptions.IgnoreCase)]
    private static partial Regex FieldValue();

    // A field of the record, and not a quoted text or a value of the first record.
    [GeneratedRegex(@"""[^""]*""|First\(Fields!\w+\.Value, ""DataSet1""\)|Fields!\s*([A-Za-z_][A-Za-z0-9_]*)\.Value\b", RegexOptions.IgnoreCase)]
    private static partial Regex BandValue();

    [GeneratedRegex(@"\bFirst\(Fields!\w+\.Value, ""DataSet1""\)")]
    private static partial Regex FirstValue();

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
