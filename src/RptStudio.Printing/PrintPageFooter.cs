using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
    internal static string? Apply(ReportDefinition report, ref string rdl, List<string>? warnings = null, ReportLayout? layout = null)
    {
        string? hidden = ApplySingleFooter(report, ref rdl, out var handledFooter);
        if (warnings != null)
            WarnUnsupportedPageSections(report, rdl, layout, handledFooter, warnings);
        return hidden;
    }

    // The engine reads the background of a page header and a page footer and does not paint it. A box behind the
    // items takes the colour, fixed or by formula. The converter writes the same box when there are two footers, and hides
    // it with its section. It does not say which section a band is: a footer with a field goes into the table instead.
    // So each color carries the index of its section through the conversion.
    internal static (string Main, Dictionary<string, string> Subreports) PaintBands(ReportDefinition report, Func<(string Main, Dictionary<string, string> Subreports)> convert)
    {
        var sections = report.Sections.Where(s => s.Type is SectionType.PageHeader or SectionType.PageFooter && s.BackColor != null).ToArray();
        if (sections.Length == 0) return convert();
        var colors = sections.Select(s => s.BackColor).ToArray();
        string mark = "\uE0F7" + Guid.NewGuid().ToString("N") + ":";
        try
        {
            for (int i = 0; i < sections.Length; i++) SetBackColor(sections[i], FormattableString.Invariant($"{colors[i]}{mark}{i};"));
            var (main, children) = convert();
            return (Regex.Replace(PaintBands(report, main, sections, mark), mark + "[0-9]+;", ""), children);
        }
        finally { for (int i = 0; i < sections.Length; i++) SetBackColor(sections[i], colors[i]); }
    }

    private static string PaintBands(ReportDefinition report, string rdl, Section[] sections, string mark)
    {
        var doc = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Name.Namespace;
        var names = new Lazy<HashSet<string>>(() => doc.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
        bool changed = false;
        foreach (var band in new[] { "PageHeader", "PageFooter" }.Select(name => doc.Element(ns + name)).OfType<XElement>())
        {
            if (band.Element(ns + "Style")?.Element(ns + "BackgroundColor") is not { } color || Points("PageWidth") is not (> 0 and var width)) continue;
            var section = sections[int.Parse(color.Value.AsSpan(color.Value.IndexOf(mark, StringComparison.Ordinal) + mark.Length).TrimEnd(';'), NumberStyles.None, CultureInfo.InvariantCulture)];
            string? hidden = Hidden(null, section.SuppressFormula, report) ?? (section.Suppress ? "true" : null);
            width -= Points("LeftMargin") + Points("RightMargin");
            var items = band.Element(ns + "ReportItems");
            if (items == null) band.Add(items = new XElement(ns + "ReportItems"));
            string name;
            int number = 0;
            do { name = FormattableString.Invariant($"Backdrop_{band.Name.LocalName}_{number++}"); } while (!names.Value.Add(name));
            items.AddFirst(new XElement(ns + "Rectangle", new XAttribute("Name", name), new XElement(ns + "Top", "0pt"), new XElement(ns + "Left", "0pt"),
                new XElement(ns + "Width", FormattableString.Invariant($"{width:0.###}pt")), new XElement(ns + "Height", band.Element(ns + "Height")!.Value),
                hidden is null or "false" ? null : new XElement(ns + "Visibility", new XElement(ns + "Hidden", hidden)), new XElement(ns + "Style", new XElement(color))));
            color.Remove();
            changed = true;
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;

        double Points(string name) => doc.Element(ns + name)?.Value is { } value && value.EndsWith("pt", StringComparison.Ordinal) &&
            double.TryParse(value.AsSpan(0, value.Length - 2), NumberStyles.Float, CultureInfo.InvariantCulture, out double points) ? points : 0;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_BackColor")]
    private static extern void SetBackColor(Section section, string? color);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "TranspileSuppressFormula")]
    private static extern string? Hidden(RdlConverter? _, string? formula, ReportDefinition? report);

    private static string? ApplySingleFooter(ReportDefinition report, ref string rdl, out Section? handledFooter)
    {
        handledFooter = null;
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
        handledFooter = footer;
        return hidden;
    }

    private static void WarnUnsupportedPageSections(ReportDefinition report, string rdl, ReportLayout? layout,
        Section? handledFooter, List<string> warnings)
    {
        XElement? doc = null;
        XNamespace ns = XNamespace.None;
        bool hasRdlPageFooter = false, hasTableFooterRows = false, hasRdlPageHeader = false, hasTableHeader = false;

        void EnsureRdl()
        {
            if (doc != null) return;
            doc = XElement.Parse(rdl, LoadOptions.PreserveWhitespace);
            ns = doc.Name.Namespace;
            hasRdlPageFooter = doc.Element(ns + "PageFooter") != null;
            hasRdlPageHeader = doc.Element(ns + "PageHeader") != null;
            foreach (var table in doc.Descendants(ns + "Table"))
            {
                if (table.Element(ns + "Header") != null) hasTableHeader = true;
                if (int.TryParse(table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage")?.Value,
                        NumberStyles.None, CultureInfo.InvariantCulture, out int count) && count > 0)
                    hasTableFooterRows = true;
            }
        }

        for (int index = 0; index < report.Sections.Count; index++)
        {
            var section = report.Sections[index];
            if (section.Type is not (SectionType.PageHeader or SectionType.PageFooter) || section.HeightTwips <= 0)
                continue;
            if (ReferenceEquals(section, handledFooter))
                continue;
            var source = section.SuppressFormula;
            var layoutSection = layout?.Sections.FirstOrDefault(s => s.FileIndex == index);
            var storedRule = layoutSection?.StoredFormatRules?.FirstOrDefault(r => r.Property == "SectionSuppress");
            // A condition in Basic syntax is restated in Crystal syntax for the print where that can be done.
            bool basic = storedRule?.Syntax == "Basic" && layout!.BasicConditions.Contains(source ?? "");
            bool defaultNulls = storedRule?.DefaultValuesForNulls == true;
            if (string.IsNullOrWhiteSpace(source) || NativeFormula.IsCommentsOnly(source.ReplaceLineEndings("\n"), basic: basic))
                continue;
            // Synthetic columns created by PrintConditionalFormats are already resolved or warned there.
            if (source.StartsWith("{RptStudioFormatValue", StringComparison.Ordinal) && source.EndsWith("}", StringComparison.Ordinal))
                continue;

            var root = new ReportFormula(ReportEngineFormulas.ForFormulaEngine(source, basic), basic) { DefaultValuesForNulls = defaultNulls };
            var checks = Dependencies(root, layout);
            if (!checks.Any(FormulaDependencies.UsesPage))
                continue;

            string sectionName = layoutSection?.Name
                ?? (section.Type == SectionType.PageHeader ? "Page header" : "Page footer");

            string? warning = null;
            if (section.Type == SectionType.PageFooter && section.Objects.Count == 0 && !section.SuppressBlank)
            {
                warning = $"{sectionName} suppress condition was skipped. An empty page footer supports only page number conditions.";
            }
            else if (checks.Any(c => c.Variables.Any(v => v.Scope != 2)))
            {
                warning = $"{sectionName} suppress condition combines a shared or global variable with page numbers. Print preview may not preserve the variable's value across sections.";
            }
            else if (checks.Any(c => c.Identifiers.Any(id => id is "onfirstrecord" or "onlastrecord" or "recordnumber")))
            {
                warning = $"{sectionName} suppress condition combines record position with page numbers. Print preview cannot evaluate this combination.";
            }
            else if (checks.Any(c => c.Identifiers.Any(id => id is "totalpagecount" or "pagenofm")))
            {
                EnsureRdl();
                bool hasFieldReference = checks.Any(c => c.References.Any(r => !r.Name.StartsWith('?')));
                bool tableBound = section.Type == SectionType.PageFooter
                    ? hasTableFooterRows && (!hasRdlPageFooter || hasFieldReference)
                    : hasTableHeader && (!hasRdlPageHeader || hasFieldReference);
                if (tableBound)
                    warning = $"{sectionName} suppress condition uses the total page count. Print preview lays out this section before it knows the final count.";
            }
            if (warning == null && (basic || defaultNulls || (layout != null && PrintScripts.UsesReportClock(root, layout)) ||
                checks.Any(c => c.Error != null)))
            {
                warning = $"{sectionName} suppress condition was skipped. Print preview could not evaluate the formula.";
            }

            if (warning != null && !warnings.Contains(warning))
                warnings.Add(warning);
        }
    }

    private static List<FormulaEngine.Check> Dependencies(ReportFormula root, ReportLayout? layout)
    {
        var results = new List<FormulaEngine.Check>();
        var pending = new Queue<ReportFormula>();
        var visited = new HashSet<ReportFormula>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var formula))
        {
            if (!visited.Add(formula)) continue;
            var check = FormulaEngine.CheckFormulas([formula], functions: layout?.Functions)[0];
            results.Add(check);
            if (layout == null) continue;
            foreach (var name in check.Calls)
                if (layout.Functions.TryGetValue(name, out var callee)) pending.Enqueue(callee);
            foreach (var reference in check.References)
                if (reference.Name.StartsWith('@') && layout.Formulas.TryGetValue(reference.Name[1..], out var field))
                    pending.Enqueue(field);
        }
        return results;
    }
}
