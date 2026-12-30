using System.Collections;
using System.Data;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;

namespace RptStudio.Printing;

internal static class PrintBlankSections
{
    internal sealed record Band(string Parent, string Column, string[] Children, IDictionary? Parameters);

    internal static List<Band> Prepare(ReportDefinition report, DataTable? root, IReadOnlyDictionary<string, DataTable> children, long cells)
    {
        foreach (var header in report.Sections.Where(s => s.Type == SectionType.PageHeader && s.Underlay &&
            s.Objects.Count == 0 && s.HeightTwips > 0 && (!s.Suppress || s.SuppressFormula != null)))
        {
            // The table row beneath the following sections is zero points tall.
            // Its rectangle inherits that height. Give the positioned object inside
            // it the actual band dimensions so the background can still print.
            if (header.BackColor == null && header.BackColorFormula == null)
            {
                header.HeightTwips = 0;
                continue;
            }
            var page = report.Page;
            long width = (long)page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips;
            header.Objects.Add(header.BackColorFormula == null && width is > 0 and <= int.MaxValue
                ? new TextObject
                {
                    Bounds = new(0, 0, (int)width, header.HeightTwips),
                    Format = new ObjectFormat { BackColor = header.BackColor }
                }
                : new TextObject { Bounds = new(0, 0, 1, 1) });
        }
        var bands = new List<Band>();
        Visit(report, "Report", root, null, true);
        return bands;

        static bool CanCollapse(ReportDefinition parent) => parent.Sections.Any(s => s.SuppressBlank &&
            s.Objects.Any(o => o is SubreportObject { SuppressBlank: true }));

        void Visit(ReportDefinition parent, string stem, DataTable? rows, IDictionary? parameters, bool knownParameters)
        {
            string ChildName(SubreportObject sub) => RdlConverter.SubreportRdlName(stem + "_", sub.SubreportName);
            for (int index = 0; index < parent.Sections.Count; index++)
            {
                var section = parent.Sections[index];
                if (!section.SuppressBlank || section.Suppress && section.SuppressFormula == null) continue;
                var visible = section.Objects.Where(o => o.SuppressOverride != true || o.SuppressFormula != null).ToArray();
                if (visible.Length == 0 || !visible.All(o => o is SubreportObject { SuppressBlank: true, OnDemand: false, Report: { } child }
                    && PrintData.TableAliases(child).Length > 0)) continue;
                var candidates = visible.Cast<SubreportObject>().Where(s => children.GetValueOrDefault(ChildName(s))?.Rows.Count > 0).ToArray();
                if (candidates.Length == 0)
                {
                    PrintConditionalFormats.ReplaceSection(parent, index, true, null, section.BackColorFormula);
                    continue;
                }
                if (rows is not { Rows.Count: > 0 } || !knownParameters || PrintData.TableAliases(parent).Length == 0) continue;
                if (candidates.Any(s => string.IsNullOrWhiteSpace(s.Report!.RecordSelectionFormula) &&
                    string.IsNullOrWhiteSpace(s.Report.GroupSelectionFormula) &&
                    !s.Report.Groups.Any(g => PrintTopN.Chooses(g) || PrintGroupOrders.For(g)?.Discard == true))) continue;

                string column = "RptStudioBlankSection" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                while (rows.Columns.Contains(column) || parent.Fields.Any(f => f.Name.Equals(column, StringComparison.OrdinalIgnoreCase)))
                    column += "_";
                if ((cells -= rows.Rows.Count) < 0) throw new ArgumentException("Use fewer preview rows for conditional sections.");
                parent.Fields.Add(new DatabaseField { Name = column, ColumnName = column, DataType = "Boolean" });
                string hide = "{" + column + "}";
                if (!string.IsNullOrWhiteSpace(section.SuppressFormula)) hide = "(" + new PrintNullGuards(parent).Condition(section.SuppressFormula) + ") Or " + hide;
                PrintConditionalFormats.ReplaceSection(parent, index, section.Suppress, hide, section.BackColorFormula);
                bands.Add(new(stem, column, candidates.Select(ChildName).ToArray(), parameters));
            }
            foreach (var sub in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
            {
                if (sub.OnDemand || sub.Report is not { } child) continue;
                string name = ChildName(sub);
                var supplied = sub.ParameterValueOverrides;
                var complete = CanCollapse(child) && child.Fields.OfType<ParameterField>().All(p => supplied.GetValueOrDefault(p.Name) != null);
                Visit(child, name, children.GetValueOrDefault(name), complete && supplied.Count > 0
                    ? ParameterCoercion.Coerce(child, supplied).Values : null, complete);
            }
        }
    }

    internal static string RepeatPageHeader(ReportDefinition report, string rdl)
    {
        var all = report.Sections.Where(s => s.Type == SectionType.PageHeader).ToArray();
        var headers = all.Where(s => !s.Suppress || s.SuppressFormula != null).ToArray();
        if (headers.Any(s => s.SuppressFormula != null || s.BackColorFormula != null || s.BackColor != null)) return rdl;
        bool captions = all is [{ Underlay: false, SuppressBlank: false, SuppressFormula: null, Objects.Count: > 0 } section] &&
            !report.Fields.OfType<DatabaseField>().Any() && section.Objects.All(o =>
                o is TextObject { SuppressFormula: null, SuppressOverride: not true } caption && !caption.Text.Contains('{'));
        if (!captions && headers.Any(s => s.Objects.Count != 0)) return rdl;
        double points = headers.Where(s => !s.Underlay).Sum(s => (double)s.HeightTwips) / 20d;
        if (points <= 0 && !captions) return rdl;
        var xml = XElement.Parse(rdl);
        XNamespace ns = xml.Name.Namespace;
        if (xml.Element(ns + "PageHeader") is { } existing)
        {
            // A statically suppressed heading has no body copy. The converter
            // still emitted a page band, which reserves space above the title.
            if (!captions || headers.Length != 0) return rdl;
            existing.Remove();
            return xml.ToString(SaveOptions.DisableFormatting);
        }
        if (points <= 0 || xml.Element(ns + "Body")?.Element(ns + "ReportItems") is not { } items) return rdl;
        var header = new XElement(ns + "PageHeader", new XElement(ns + "Height", FormattableString.Invariant($"{points:0.###}pt")));
        if (captions)
        {
            // Without a data table the converter puts the page heading in the
            // body below the report title. Keep it there on the first page.
            var bands = items.Elements(ns + "Rectangle").Where(r =>
                ((string?)r.Attribute("Name"))?.StartsWith("Band_PageHeader_", StringComparison.Ordinal) == true);
            if (bands.ToArray() is not [var band] || band.Element(ns + "ReportItems") is not { } content) return rdl;
            var copy = new XElement(content);
            var names = xml.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int id = 0;
            foreach (var name in copy.Descendants().Attributes("Name"))
            {
                string next;
                do { next = "RptStudioPageHeading" + ++id; } while (!names.Add(next));
                name.Value = next;
            }
            // The engine prints the header of a single page in any case. A subreport can start the page numbers again.
            foreach (var item in copy.Elements()) item.Add(new XElement(ns + "Visibility", new XElement(ns + "Hidden", "=Globals!OverallPageNumber = 1")));
            header.Add(new XElement(ns + "PrintOnFirstPage", false), new XElement(ns + "PrintOnLastPage", true), copy);
        }
        // The converter leaves the page header's height in the first-page body
        // positions, below the report header. Reserve it on every page and compensate
        // those first-page positions without changing the report's data regions.
        foreach (var item in items.Elements())
        {
            var top = item.Element(ns + "Top")?.Value ?? "0pt";
            if (!top.EndsWith("pt", StringComparison.Ordinal) || !double.TryParse(top.AsSpan(0, top.Length - 2),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)) return rdl;
            item.SetElementValue(ns + "Top", FormattableString.Invariant($"{y - points:0.###}pt"));
        }
        xml.Add(header);
        return xml.ToString(SaveOptions.DisableFormatting);
    }

    internal static async Task BindAsync(List<Band> bands, DataTable? root, IReadOnlyDictionary<string, DataTable> children,
        string mainRdl, IReadOnlyDictionary<string, string> rdls, IDictionary? rootParameters, string directory,
        IReadOnlyDictionary<string, PrintGroupSelection.Linked> linkedSelections)
    {
        foreach (var band in bands)
        {
            var rows = band.Parent == "Report" ? root : children.GetValueOrDefault(band.Parent);
            if (rows == null) continue;
            var hidden = Enumerable.Repeat(true, rows.Rows.Count).ToArray();
            var parent = XElement.Parse(band.Parent == "Report" ? mainRdl : rdls[band.Parent]);
            XNamespace ns = parent.Name.Namespace;
            foreach (string stem in band.Children)
            {
                if (children[stem].Rows.Count == 0) continue;
                var sub = parent.Descendants(ns + "Subreport").FirstOrDefault(s => (string?)s.Element(ns + "ReportName") == stem);
                if (sub == null || !rdls.TryGetValue(stem, out var rdl)) { Array.Fill(hidden, false); break; }
                var child = XElement.Parse(rdl);
                var data = child.Element(ns + "DataSets")?.Elements(ns + "DataSet").FirstOrDefault(d => (string?)d.Attribute("Name") == "DataSet1");
                var selection = linkedSelections.GetValueOrDefault(stem);
                // A specified group order keeps discarded records in the dataset, but filters them
                // out of Table1. Count the same rows in the presence probe. This copy of the RDL
                // belongs only to the probe, so report totals still see the complete dataset.
                var filters = child.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1")
                    ?.Element(ns + "Filters");
                if (data != null && filters != null)
                {
                    if (data.Element(ns + "Filters") is { } existing) existing.Add(filters.Elements(ns + "Filter"));
                    else data.Add(filters);
                }
                if (selection == null && data?.Element(ns + "Filters") == null) { Array.Fill(hidden, false); break; }
                var present = await SubreportPresence.ReadAsync(parent, sub, child, rows, children[stem],
                    band.Parent == "Report" ? rootParameters : band.Parameters, Path.Combine(directory, "presence"), selection);
                for (int i = 0; i < rows.Rows.Count; i++) hidden[i] &= !present[i];
            }
            var column = rows.Columns.Add(band.Column, typeof(bool));
            for (int i = 0; i < rows.Rows.Count; i++) rows.Rows[i][column] = hidden[i];
        }
    }
}
