using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;

namespace RptStudio.Printing;

internal sealed partial class PrintObjectFlow
{
    internal string Rewrite(string scope, string rdl, bool measure)
    {
        if (!rdl.Contains(GrowWhen, StringComparison.Ordinal) && !rdl.Contains(KeepWhen, StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var names = doc.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        string Name()
        {
            string name;
            do { name = "RptStudioObjectLayout" + ++next; } while (!names.Add(name));
            return name;
        }

        var targets = doc.Descendants(ns + "Textbox").Where(b => b.Attribute(GrowWhen) != null || b.Attribute(KeepWhen) != null).ToArray();
        var handled = new HashSet<XElement>();
        foreach (var row in targets.Select(b => b.Ancestors(ns + "TableRow").FirstOrDefault()).OfType<XElement>().Distinct())
        {
            if (row.Parent?.Parent?.Name != ns + "Details") continue;
            var cells = row.Element(ns + "TableCells")!.Elements(ns + "TableCell").ToArray();
            var fields = cells.Select((cell, index) => (Index: index, Box: cell.Element(ns + "ReportItems")?.Element(ns + "Textbox")))
                .Where(t => t.Box != null && (t.Box.Attribute(GrowWhen) != null || t.Box.Element(ns + "CanGrow")?.Value == "true")).ToArray();
            if (!fields.Any(t => t.Box!.Attribute(GrowWhen) != null || t.Box.Attribute(KeepWhen) != null)) continue;
            var key = (scope, (string)fields[0].Box!.Attribute("Name")!);
            if (!byName.TryGetValue(key, out var band))
            {
                var table = row.Ancestors(ns + "Table").First();
                double room = Length(doc.Root.Element(ns + "PageHeight")) - Length(doc.Root.Element(ns + "TopMargin")) -
                    Length(doc.Root.Element(ns + "BottomMargin")) - Length(doc.Root.Element(ns + "PageHeader")?.Element(ns + "Height")) -
                    Length(doc.Root.Element(ns + "PageFooter")?.Element(ns + "Height"));
                foreach (var header in table.Descendants(ns + "Header").Where(h => h.Element(ns + "RepeatOnNewPage")?.Value == "true"))
                    room -= header.Element(ns + "TableRows")?.Elements(ns + "TableRow").Sum(r => Length(r.Element(ns + "Height"))) ?? 0;
                band = new(bands.Count, room > 0 ? room : double.MaxValue, Length(row.Element(ns + "Height")));
                bands.Add(band);
                byName.Add(key, band);
            }
            string instance = scope == "Report" ? "0" : $"CInt(First(Fields!{RdlConverter.RowSentinelDataSetName}.Value, \"{RdlConverter.RowSentinelDataSetName}\"))";
            string position = $"{band.Id}, {instance}, CInt(RowNumber(Nothing))";
            var indexes = fields.Select(t => t.Index).ToHashSet();
            foreach (var (index, field) in fields)
            {
                var box = field!;
                handled.Add(box);
                string? grow = (string?)box.Attribute(GrowWhen);
                string keep = (string?)box.Attribute(KeepWhen) ?? (string?)box.Attribute(NeighborKeep) ?? "True";
                RemoveConditions(box);
                if (measure)
                {
                    box.SetElementValue(ns + "Bookmark", $"=\"{prefix}{band.Id}|{index}|\" & CStr({instance}) & \"|\" & CStr(RowNumber(Nothing)) & \"|\" & IIf({grow ?? "True"},\"1\",\"0\") & \"|\" & IIf({keep},\"1\",\"0\")");
                    if (grow != null) Alternatives(box, grow);
                }
                else if (box.Element(ns + "Value") is { } value)
                {
                    string original = value.Value.StartsWith('=') ? value.Value[1..] : "\"" + value.Value.Replace("\"", "\"\"") + "\"";
                    value.Value = $"={RdlType}.Whole({position}, {index}, {original})";
                    box.SetElementValue(ns + "CanGrow", "true");
                }
            }
            if (measure) continue;
            // Copy the row before adding markers to its unsplit fields.
            var template = new XElement(row);
            foreach (var (index, field) in fields) MarkFragment(field!, index, -1);
            if (band.Heights.Count == 0) continue;
            var owner = row.Ancestors(ns + "Table").First();
            var custom = owner.Element(ns + "Custom");
            if (custom == null) { custom = new XElement(ns + "Custom"); owner.Add(custom); }
            custom.SetElementValue(ns + "KeepDetailRowsTogether", "false");
            var after = row;
            foreach (var (part, sizes) in band.Heights)
                foreach (int height in sizes)
                {
                    var piece = new XElement(template);
                    foreach (var (cell, index) in piece.Element(ns + "TableCells")!.Elements(ns + "TableCell").Select((c, i) => (c, i)))
                    {
                        var items = cell.Element(ns + "ReportItems")!;
                        if (indexes.Contains(index))
                        {
                            var box = items.Element(ns + "Textbox")!;
                            box.SetElementValue(ns + "Value", $"={RdlType}.Part({position}, {index}, {part})");
                            box.SetElementValue(ns + "CanGrow", "false");
                            MarkFragment(box, index, part);
                            if (part > 0)
                            {
                                var mark = GroupDrawingPrint.PieceMark(box);
                                box.Element(ns + "ToolTip")?.Remove();
                                if (mark != null) box.Add(mark);
                                box.Element(ns + "Style")?.SetElementValue(ns + "PaddingTop", $"={RdlType}.PaddingTop({position}, {index}, {part})");
                                // Each further part of the text starts at its own top.
                                box.Element(ns + "Style")?.Element(ns + "VerticalAlign")?.Remove();
                            }
                        }
                        else if (part > 0)
                            items.ReplaceNodes(new XElement(ns + "Textbox", new XAttribute("Name", Name()), new XElement(ns + "Value", ""),
                                GroupDrawingPrint.PieceMark(items.Element(ns + "Textbox"))));
                    }
                    foreach (var named in piece.Descendants().Attributes("Name")) named.Value = Name();
                    piece.SetElementValue(ns + "Height", (height / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + "pt");
                    Hide(piece, $"Not {RdlType}.Show({position}, {part}, {height})");
                    after.AddAfterSelf(piece);
                    after = piece;
                }
            Hide(row, $"Not {RdlType}.Show({position}, -1, 0)");

            void MarkFragment(XElement box, int field, int part)
            {
                if (!PrintVariables.IsMarked(box.Element(ns + "ToolTip")?.Value)) return;
                string? bookmark = box.Element(ns + "Bookmark")?.Value;
                string original = bookmark?.StartsWith('=') == true ? bookmark[1..] : "\"" + bookmark?.Replace("\"", "\"\"") + "\"";
                box.SetElementValue(ns + "Bookmark", FormattableString.Invariant(
                    $"=\"{prefix}{band.Id}|{field}|\" & CStr({instance}) & \"|\" & CStr(RowNumber(Nothing)) & \"|{part}|\" & ({original})"));
            }
        }
        foreach (var box in targets.Where(b => !handled.Contains(b)))
        {
            string? grow = (string?)box.Attribute(GrowWhen);
            RemoveConditions(box);
            if (grow != null) Alternatives(box, grow);
        }
        return doc.ToString(SaveOptions.DisableFormatting);

        void Alternatives(XElement box, string grow)
        {
            var fixedBox = new XElement(box);
            fixedBox.SetAttributeValue("Name", Name());
            fixedBox.SetElementValue(ns + "CanGrow", "false");
            if (box.Parent?.Parent?.Name == ns + "TableCell")
            {
                double width = PrintLineLimits.FrameWidth(box);
                string height = box.Ancestors(ns + "TableRow").First().Element(ns + "Height")!.Value;
                var rect = new XElement(ns + "Rectangle", new XAttribute("Name", Name()));
                box.ReplaceWith(rect);
                foreach (var item in new[] { box, fixedBox })
                {
                    item.SetElementValue(ns + "Left", "0pt"); item.SetElementValue(ns + "Top", "0pt");
                    item.SetElementValue(ns + "Width", width.ToString("R", CultureInfo.InvariantCulture) + "pt");
                    item.SetElementValue(ns + "Height", height);
                }
                rect.Add(new XElement(ns + "ReportItems", box, fixedBox));
            }
            else box.AddAfterSelf(fixedBox);
            Hide(box, "Not (" + grow + ")");
            Hide(fixedBox, grow);
        }
    }

    private static void RemoveConditions(XElement box)
    {
        box.Attribute(GrowWhen)?.Remove();
        box.Attribute(KeepWhen)?.Remove();
        box.Attribute(NeighborKeep)?.Remove();
    }

    private static double Length(XElement? element) => element?.Value is { Length: > 2 } value &&
        double.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out double size)
        ? size * (value.EndsWith("in", StringComparison.Ordinal) ? 72 : 1) : 0;

    private static void Hide(XElement item, string condition)
    {
        XNamespace ns = item.Name.Namespace;
        var visibility = item.Element(ns + "Visibility");
        if (visibility == null) { visibility = new XElement(ns + "Visibility"); item.Add(visibility); }
        var old = visibility.Element(ns + "Hidden")?.Value;
        visibility.SetElementValue(ns + "Hidden", old is null or "false" ? "=" + condition : "=(" + old.TrimStart('=') + ") Or (" + condition + ")");
    }
}
