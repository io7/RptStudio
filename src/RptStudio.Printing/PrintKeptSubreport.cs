using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintKeptSubreport
{
    // A kept placement in Details can move without taking the preceding parent
    // fields with it. A grouped child or a child with explicit breaks already
    // decides where its pages start. Do not add another break around it.
    internal static bool CanKeep(ReportDefinition parent, SubreportObject placement, ReportDefinition child, LayoutObject design) =>
        design.SubreportFormat?.CanGrow == true && placement.Links.Count == 0 &&
        // A styled frame belongs to the parent. Moving only its contents would
        // leave an empty outline or fill at the foot of the previous page.
        design.StoredFormatRules is not { Count: > 0 } &&
        placement.Format is null or { BorderLeft: 0, BorderRight: 0, BorderTop: 0, BorderBottom: 0, DropShadow: false, BackColor: null } &&
        parent.Groups.Count == 0 && parent.Sections.Any(s => s.Type == SectionType.Details && s.KeepTogether &&
            s.Objects.Contains(placement) && s.Objects.Count(o => o is SubreportObject) == 1) &&
        child.Groups.Count == 0 && string.IsNullOrWhiteSpace(child.RecordSelectionFormula) &&
        !child.Sections.Any(s => s.Objects.Any(o => o is SubreportObject));

    internal static string Apply(string rdl)
    {
        var doc = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Name.Namespace;
        var items = doc.Element(ns + "Body")?.Element(ns + "ReportItems");
        var width = doc.Element(ns + "Width")?.Value;
        if (items == null || width == null || !items.Elements(ns + "Table").Any(t =>
            t.Element(ns + "DataSetName")?.Value == "DataSet1" && t.Element(ns + "Details") != null)) return rdl;
        if (items.Descendants(ns + "PageBreak").Any() ||
            items.Descendants(ns + "PageBreakAtStart").Concat(items.Descendants(ns + "PageBreakAtEnd"))
                .Any(b => b.Value != "false")) return rdl;

        // The engine retries a kept table row once on a fresh page, then
        // allows it to split. A non-repeating header prints the child once
        // for the placement, using the same field scope as its detail table.
        var content = items.Elements().ToList();
        items.RemoveNodes();
        string prefix = "RptStudioKeep" + Guid.NewGuid().ToString("N");
        var band = new XElement(ns + "Rectangle", new XAttribute("Name", prefix + "Band"),
            new XElement(ns + "KeepTogether", true),
            new XElement(ns + "ReportItems", content));
        var row = new XElement(ns + "TableRow", new XElement(ns + "Height", "0pt"),
            new XElement(ns + "TableCells", new XElement(ns + "TableCell", new XElement(ns + "ReportItems", band))));
        items.Add(new XElement(ns + "Table", new XAttribute("Name", prefix),
            new XElement(ns + "DataSetName", "DataSet1"),
            new XElement(ns + "Width", width),
            new XElement(ns + "TableColumns", new XElement(ns + "TableColumn", new XElement(ns + "Width", width))),
            new XElement(ns + "Header", new XElement(ns + "TableRows", row))));
        return doc.ToString(SaveOptions.DisableFormatting);
    }
}
