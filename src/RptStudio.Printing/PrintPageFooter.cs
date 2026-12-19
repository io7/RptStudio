using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using RptStudio.Core;

namespace RptStudio.Printing;

internal static class PrintPageFooter
{
    // A statically suppressed footer takes no room. One with a page condition keeps
    // its room on every page, even if there are no objects to put in the RDL band.
    // Return its Hidden expression so group drawings can stop at the last printed row
    // on the pages where the footer does not print.
    internal static string? Apply(ReportDefinition report, ref string rdl)
    {
        if (report.Sections.Where(s => s.Type == SectionType.PageFooter).ToArray() is not [var footer] ||
            footer.HeightTwips <= 0) return null;
        var source = footer.SuppressFormula;
        // A comment on a checked Suppress box does not turn it into a page condition.
        if (string.IsNullOrWhiteSpace(source) || NativeFormula.IsCommentsOnly(source.ReplaceLineEndings("\n"), basic: false))
        {
            if (!footer.Suppress || footer.Objects.Count == 0) return null;
            // Leave table-bound fields and objects with their own visibility rules alone.
            var doc = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = doc.Name.Namespace;
            if (doc.Element(ns + "PageFooter") is { } band &&
                band.Element(ns + "ReportItems")?.Elements().All(item =>
                    item.Element(ns + "Visibility")?.Element(ns + "Hidden")?.Value == "true") == true)
            {
                band.Remove();
                rdl = doc.ToString(SaveOptions.DisableFormatting);
            }
            return null;
        }

        // A record, parameter or variable can have a different value by the time the
        // page footer runs. Only repeat conditions that depend on page numbers alone.
        if (footer.SuppressBlank || !source.Contains("PageNumber", StringComparison.OrdinalIgnoreCase) &&
            !source.Contains("TotalPageCount", StringComparison.OrdinalIgnoreCase)) return null;
        var check = FormulaEngine.CheckFormulas([new(source)])[0];
        const int boolean = 3; // rpt-formula ResultKind.Boolean
        if (check.Error != null || check.ResultKind != boolean || !FormulaDependencies.UsesPage(check) || check.References.Count != 0 ||
            check.Variables.Count != 0 || check.Calls.Count != 0 ||
            check.Identifiers.Any(id => id is not ("pagenumber" or "totalpagecount" or "whileprintingrecords"
                or "mod" or "and" or "or" or "not"))) return null;
        string hidden = RdlCulture.Convert(() => FormulaTranspiler.ToRdlExpression(new FormulaField { FormulaText = source }));
        if (!hidden.Contains("Globals!", StringComparison.Ordinal)) return null;
        if (footer.Objects.Count == 0)
        {
            var doc = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = doc.Name.Namespace;
            if (doc.Element(ns + "PageFooter") == null)
            {
                doc.Add(new XElement(ns + "PageFooter",
                    new XElement(ns + "Height", FormattableString.Invariant($"{footer.HeightTwips / 20m}pt")),
                    new XElement(ns + "PrintOnFirstPage", "true"), new XElement(ns + "PrintOnLastPage", "true")));
                rdl = doc.ToString(SaveOptions.DisableFormatting);
            }
        }
        return hidden;
    }
}
