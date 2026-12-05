using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Printing;

internal static class PrintSectionPageBreaks
{
    // Use the same translation of Crystal/Basic, group names and null record neighbours as
    // the pinned converter already uses for the equivalent property on a group.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TranspileSectionFormula")]
    private static extern string? Condition(RdlConverter? converter, string? formula, string property, ReportDefinition report);

    internal static void Apply(ReportDefinition report, ref string main, Dictionary<string, string> children)
    {
        main = Rewrite(report, main);
        Visit(report, "Report");
        void Visit(ReportDefinition parent, string scope)
        {
            foreach (var placement in parent.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>()
                .Where(s => s.Report != null).DistinctBy(s => s.SubreportName, StringComparer.Ordinal))
            {
                var name = RdlConverter.SubreportRdlName(scope + "_", placement.SubreportName);
                if (!children.TryGetValue(name, out var rdl)) continue;
                children[name] = Rewrite(placement.Report!, rdl);
                Visit(placement.Report!, name);
            }
        }
    }

    private static string Rewrite(ReportDefinition report, string rdl)
    {
        var bands = report.Sections.Where(s => s.Type == SectionType.Details &&
            !(s.Suppress && s.SuppressFormula == null) && (s.HeightTwips > 0 || s.Objects.Count > 0)).ToArray();
        bool detailBreaks = bands.Any(s => s.NewPageBeforeFormula != null || s.NewPageAfterFormula != null);
        var dualGroups = report.Sections.Where(s => s.Type == SectionType.GroupFooter).GroupBy(s => s.GroupLevel)
            .Select(group => group.Last()).Where(footer => (footer.NewPageAfter || footer.NewPageAfterFormula != null) &&
                report.Sections.Any(s => s.Type == SectionType.GroupHeader && s.GroupLevel == footer.GroupLevel && s.NewPageBeforeFormula != null)).ToArray();
        if (!detailBreaks && dualGroups.Length == 0) return rdl;

        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        var table = doc.Descendants(ns + "Table").FirstOrDefault(t => (string?)t.Attribute("Name") == "Table1");
        var details = table?.Element(ns + "Details");
        var rows = details?.Element(ns + "TableRows")?.Elements(ns + "TableRow").ToArray();
        if (table == null) return rdl;
        int columns = table.Element(ns + "TableColumns")!.Elements(ns + "TableColumn").Count();
        var names = doc.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int id = 0;
        string NewName()
        {
            string name;
            do { name = "RptStudioDetailBreak" + ++id; } while (!names.Add(name));
            return name;
        }

        bool changed = false;
        // A grouping has one condition for both directions. Leave the header's condition
        // on its first record and test the footer's own condition on its final row.
        foreach (var footer in dualGroups)
        {
            var group = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").FirstOrDefault(g =>
                (string?)g.Element(ns + "Grouping")?.Attribute("Name") == $"Group{footer.GroupLevel + 1}");
            var rule = group?.Element(ns + "Grouping");
            if (rule?.Element(ns + "PageBreakAtStart") == null || rule.Element(ns + "PageBreakAtEnd") is not { } after) continue;
            var predicate = Condition(null, footer.NewPageAfterFormula, "SectionNewPageAfter", report);
            if (predicate == null && !footer.NewPageAfter || predicate == rule.Element(ns + "PageBreakCondition")?.Value) continue;
            var footerRows = group!.Element(ns + "Footer")?.Element(ns + "TableRows");
            if (footerRows == null)
            {
                footerRows = new XElement(ns + "TableRows");
                group.Add(new XElement(ns + "Footer", footerRows));
            }
            footerRows.Add(BreakRow(predicate?.TrimStart('=') ?? "True"));
            after.Remove();
            changed = true;
        }
        if (!detailBreaks || rows == null || rows.Length < bands.Length || rows.Length > bands.Length + 1)
            return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;

        // Each direction has its own Boolean expression. A zero-height row at the actual
        // band boundary preserves the surrounding group headers, footers and record order.
        // The pinned renderer uses the same kind of row for multi-section group footers.
        var boundaries = new string?[bands.Length + 1];
        for (int i = 0; i < bands.Length; ++i)
        {
            var band = bands[i];
            Add(i, band.NewPageBeforeFormula, band.NewPageBefore, "SectionNewPageBefore");
            Add(i + 1, band.NewPageAfterFormula, band.NewPageAfter, "SectionNewPageAfter");
            void Add(int boundary, string? source, bool fixedValue, string property)
            {
                var condition = Condition(null, source, property, report)?.TrimStart('=');
                if (condition == null && (source != null || !fixedValue)) return;
                condition ??= "True";
                if (Condition(null, band.SuppressFormula, "SectionSuppress", report) is { } hidden)
                    condition = $"({condition}) AndAlso Not ({hidden.TrimStart('=')})";
                boundaries[boundary] = boundaries[boundary] is { } previous ? $"({previous}) OrElse ({condition})" : condition;
            }
        }

        if (boundaries.All(condition => condition == null)) return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
        if (boundaries[0] is { } first && boundaries[^1] is { } last)
        {
            // With no band between two adjoining records, New Page After and New Page
            // Before request the same break. Group headers and footers can separate them.
            var fields = doc.Descendants(ns + "DataSet").First(ds =>
                (string?)ds.Attribute("Name") == (string?)table.Element(ns + "DataSetName")).Element(ns + "Fields")!;
            string previousBreak = NewName();
            fields.Add(new XElement(ns + "Field", new XAttribute("Name", previousBreak), new XElement(ns + "Value", "=" + last)));
            var inner = table.Element(ns + "TableGroups")?.Elements(ns + "TableGroup").LastOrDefault()?.Element(ns + "Grouping");
            string scope = inner?.Attribute("Name") is { } groupName ? "\"" + groupName.Value + "\"" : "Nothing";
            boundaries[0] = $"({first}) AndAlso (RowNumber({scope}) = 1 OrElse Not Previous(Fields!{previousBreak}.Value))";
        }
        var grouping = details!.Element(ns + "Grouping");
        if ((string?)grouping?.Attribute("Name") == "CrystalDetailRecord" &&
            !bands.Any(s => s.NewPageAfterRecords > 0 || s.NewPageAfterRecordsFormula != null)) grouping.Remove();
        for (int i = 0; i < boundaries.Length; ++i)
        {
            if (boundaries[i] is not { } condition) continue;
            var row = BreakRow(condition);
            if (i < bands.Length) rows[i].AddBeforeSelf(row);
            else rows[^1].AddAfterSelf(row);
        }
        return doc.ToString(SaveOptions.DisableFormatting);

        XElement BreakRow(string condition)
        {
            var cell = new XElement(ns + "TableCell",
                columns > 1 ? new XElement(ns + "ColSpan", columns) : null,
                new XElement(ns + "ReportItems", new XElement(ns + "Rectangle", new XAttribute("Name", NewName()),
                    new XElement(ns + "PageBreakAtEnd", true),
                    new XElement(ns + "ReportItems", new XElement(ns + "Textbox", new XAttribute("Name", NewName()), new XElement(ns + "Value", ""))))));
            return new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
                new XElement(ns + "Visibility", new XElement(ns + "Hidden", $"=Not ({condition})")),
                new XElement(ns + "TableCells", cell));
        }
    }
}
