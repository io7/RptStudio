using System.Data;
using System.Globalization;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Runtime;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter replaces non-ASCII letters and punctuation with underscores in filenames.
// A companion is compiled for a particular placement's width, links and blank suppression.
// Two placements therefore need different files even when they share one child definition.
internal sealed class SubreportCompanions
{
    private readonly Dictionary<SubreportObject, (SubreportObject Original, string Stem, string Scope)> placements = new(ReferenceEqualityComparer.Instance);

    // A companion has a generated RDL name. Application data and diagnostics use the native placement.
    internal SubreportObject Source(SubreportObject copy) => placements.TryGetValue(copy, out var placement) ? placement.Original : copy;
    private int next;
    private const string Prefix = "RptSlot";
    private readonly HashSet<int> reserved = [];
    internal ReportDefinition Report { get; }
    internal ReportDefinition? Original(string stem) => placements.Values.FirstOrDefault(p => p.Stem == stem).Original?.Report;

    internal string PlacementName(string stem) => placements.Values.First(p => p.Stem == stem).Original.SubreportName;

    private SubreportCompanions(ReportDefinition source)
    {
        // A generated subreport and its _Frame must not shadow an existing RDL item.
        // The prefix contains only ASCII letters, so sanitization cannot introduce it.
        foreach (string name in Names(source))
        {
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = name.AsSpan(Prefix.Length);
            int length = 0;
            while (length < rest.Length && char.IsAsciiDigit(rest[length])) length++;
            if (int.TryParse(rest[..length], NumberStyles.None, CultureInfo.InvariantCulture, out int slot))
                reserved.Add(slot);
        }
        Report = CopyReport(source, "Report", "");
    }

    internal static SubreportCompanions? Resolve(ReportDefinition source, bool scopedData = false)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenReports = new HashSet<ReportDefinition>(ReferenceEqualityComparer.Instance);
        return scopedData || Placements(source).Any(p => !used.Add(p.Stem) || !seenReports.Add(p.Placement.Report!))
            ? new(source) : null;
    }

    private static IEnumerable<(string Stem, SubreportObject Placement)> Placements(ReportDefinition report, string parent = "Report")
    {
        foreach (var sub in report.Sections.SelectMany(s => s.Objects).OfType<SubreportObject>())
        {
            if (sub.Report is null) continue;
            string stem = RdlConverter.SubreportRdlName(parent + "_", sub.SubreportName);
            yield return (stem, sub);
            foreach (var nested in Placements(sub.Report, stem)) yield return nested;
        }
    }

    // A static heading or picture can sit alongside the child's detail table. The table's
    // no-record pass does not cover it. Count the actual dataset after this placement's links.
    internal static void ApplyBlankSuppression(ReportDefinition report, Dictionary<string, string> rdls)
    {
        foreach (var (stem, placement) in Placements(report))
        {
            if (!placement.SuppressBlank || placement.OnDemand || PrintData.TableAliases(placement.Report!).Length == 0 ||
                !rdls.TryGetValue(stem, out string? rdl)) continue;
            var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = document.Root!.Name.Namespace;
            var items = document.Root.Element(ns + "Body")?.Element(ns + "ReportItems");
            if (items == null) continue;
            foreach (var item in items.Elements())
            {
                const string empty = "CountRows(\"DataSet1\") = 0";
                var visibility = item.Element(ns + "Visibility");
                if (visibility == null) item.Add(visibility = new XElement(ns + "Visibility"));
                string? hidden = visibility.Element(ns + "Hidden")?.Value.Trim();
                if (hidden == "true") continue;
                visibility.SetElementValue(ns + "Hidden", hidden is null or "false" ? "=" + empty :
                    "=(" + hidden.TrimStart('=') + ") Or (" + empty + ")");
            }
            rdls[stem] = document.ToString(SaveOptions.DisableFormatting);
        }
    }

    // Crystal prints a subreport's report footer and its page footer once each, after its last
    // record, and a blank one still takes its height there, above the parent's next section.
    // The converter writes nothing for a blank report footer, and reads a subreport's page
    // footer as one more, so the subreport ended that much higher. Each blank footer that
    // prints becomes an empty row of its height at the end of the subreport's last table, where
    // the subreport ends, ahead of the room the converter leaves for a bottom border. Crystal
    // places them one by one, so the last record stays on its page whether or not they fit.
    internal static void ApplyFooterRoom(ReportDefinition report, Dictionary<string, string> rdls, ReportLayout? layout)
    {
        var growing = PrintReportFooterBreaks.Placements(report, layout)
            .Where(p => p.Design?.SubreportFormat?.CanGrow == true &&
                p.Design.StoredFormatRules?.Any(r => r.Property is "CanGrow" or "Height") != true)
            .Select(p => p.Placement).ToHashSet();
        foreach (var (stem, placement) in Placements(report))
        {
            var footers = placement.Report!.Sections.Where(s => s.Type == SectionType.ReportFooter).ToList();
            // Footers that start a new page print as rows of their own (PrintReportFooterBreaks).
            if (placement.OnDemand || footers.Any(s => s.NewPageBefore || s.NewPageBeforeFormula != null)) continue;
            var blank = footers.Where(s => s.Objects.Count == 0 && s.HeightTwips > 0 && !s.Suppress && s.SuppressFormula == null &&
                !s.SuppressBlank && !s.Underlay && !s.PrintAtBottomOfPage).ToList();
            if (blank.Count == 0 || !rdls.TryGetValue(stem, out string? rdl)) continue;
            var document = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
            XNamespace ns = document.Root!.Name.Namespace;
            if (document.Root.Element(ns + "Body")?.Element(ns + "ReportItems")?.Elements(ns + "Table").LastOrDefault() is not { } table ||
                table.Element(ns + "Custom")?.Element(ns + "FooterRowsAtBottomOfPage") != null)
                continue;
            var footer = table.Element(ns + "Footer");
            if (footer == null)
                (table.Element(ns + "Details") ?? table.Element(ns + "TableGroups") ?? table.Elements().Last()).AddAfterSelf(footer = new XElement(ns + "Footer"));
            var rows = footer.Element(ns + "TableRows");
            if (rows == null) footer.AddFirst(rows = new XElement(ns + "TableRows"));
            var border = rows.Elements(ns + "TableRow").LastOrDefault(r => r.Descendants(ns + "Textbox")
                .Any(t => ((string?)t.Attribute("Name"))?.EndsWith("_Room", StringComparison.Ordinal) == true));
            var written = rows.Descendants(ns + "Textbox").Select(t => (string?)t.Attribute("Name")).ToHashSet(StringComparer.Ordinal);
            var names = document.Descendants().Attributes("Name").Select(a => a.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int columns = table.Element(ns + "TableColumns")?.Elements(ns + "TableColumn").Count() ?? 1, next = 0;
            if (blank.Count > 1 && blank.Count == footers.Count && border == null && growing.Contains(placement) &&
                // The former page footer can retain its trailing page break flag.
                !blank.SkipLast(1).Any(s => s.NewPageAfter || s.NewPageAfterFormula != null) &&
                SeparateFooterRows(table, names) is { } separate)
            {
                if (!rows.HasElements) footer.Remove();
                rows = separate;
                columns = 1;
            }
            foreach (var section in blank.Where(s => !written.Contains(PrintBandPlaces.EmptyText(placement.Report, s))))
            {
                string name;
                do name = "RptStudioFooterRoom" + (++next).ToString(CultureInfo.InvariantCulture); while (!names.Add(name));
                var cell = new XElement(ns + "TableCell");
                if (columns > 1) cell.Add(new XElement(ns + "ColSpan", columns));
                cell.Add(new XElement(ns + "ReportItems", new XElement(ns + "Textbox", new XAttribute("Name", name), new XElement(ns + "Value", ""))));
                var row = new XElement(ns + "TableRow", new XElement(ns + "Height", FormattableString.Invariant($"{section.HeightTwips / 20d:0.###}pt")),
                    new XElement(ns + "TableCells", cell));
                if (border != null) border.AddBeforeSelf(row);
                else rows.Add(row);
            }
            var custom = table.Element(ns + "Custom");
            if (custom == null) table.Add(custom = new XElement(ns + "Custom"));
            custom.SetElementValue(ns + "KeepGroupFootersWithLastRow", "false");
            rdls[stem] = document.ToString(SaveOptions.DisableFormatting);
        }
    }

    // The engine tests the combined height of a table's Footer before it tries to
    // place any row, even with KeepFooterRowsTogether off. In R-006 Subreport2 this
    // moves two blank sections together and pushes three details off the next page.
    // In a growing grouped child, put them in separate detail rows of a following
    // table. Its one sentinel record makes the rows print once per placement.
    private static XElement? SeparateFooterRows(XElement table, HashSet<string> names)
    {
        XNamespace ns = table.Name.Namespace;
        if (table.Element(ns + "TableGroups") == null || table.ElementsAfterSelf().Any() ||
            table.Element(ns + "Height") != null || table.Element(ns + "Width") is not { } width ||
            table.Document?.Root?.Element(ns + "DataSets")?.Elements(ns + "DataSet")
                .Any(d => (string?)d.Attribute("Name") == RdlConverter.RowSentinelDataSetName) != true)
            return null;

        string position = table.Element(ns + "Top")?.Value ?? "0pt";
        if (!position.EndsWith("pt", StringComparison.Ordinal) ||
            !decimal.TryParse(position.AsSpan(0, position.Length - 2), NumberStyles.Number, CultureInfo.InvariantCulture, out var top))
            return null;

        // The engine links siblings at their design edges. A nominal height with
        // the next Top exactly at its end puts the first blank at the table's
        // actual printed bottom, even when the table has grown onto another page.
        table.Add(new XElement(ns + "Height", "1pt"));
        string name = "RptStudioBlankFooters";
        while (!names.Add(name)) name += "_";
        var rows = new XElement(ns + "TableRows");
        table.AddAfterSelf(new XElement(ns + "Table", new XAttribute("Name", name),
            new XElement(ns + "Top", FormattableString.Invariant($"{top + 1}pt")),
            new XElement(ns + "DataSetName", RdlConverter.RowSentinelDataSetName),
            width, new XElement(ns + "TableColumns", new XElement(ns + "TableColumn", width)),
            new XElement(ns + "Details", rows),
            new XElement(ns + "Custom", new XElement(ns + "KeepDetailRowsTogether", "false"))));
        return rows;
    }

    private static IEnumerable<string> Names(ReportDefinition report)
    {
        foreach (var obj in report.Sections.SelectMany(s => s.Objects))
        {
            yield return obj.Name;
            if (obj is SubreportObject { Report: { } child })
                foreach (var name in Names(child)) yield return name;
        }
    }

    internal Dictionary<string, DataTable> Bind(RuntimeOverrides overrides, List<string> warnings)
    {
        var data = new Dictionary<string, DataTable>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, table) in overrides.SubreportData)
        {
            bool found = false;
            foreach (var (sub, stem, scope) in placements.Values)
            {
                if (!PrintData.Matches(sub, scope, name)) continue;
                data[stem] = TableJoiner.QualifyColumns(sub.Report!, table);
                found = true;
            }
            if (!found) warnings.Add($"SubreportData: no subreport named '{name}'");
        }
        return data;
    }

    private ReportDefinition CopyReport(ReportDefinition source, string parent, string scope)
    {
        // Conversion can grow sections, temporarily narrow the child page, discard
        // off-page objects and shorten drawings. Each occurrence gets its own layout.
        var sections = source.Sections.ToDictionary(s => s, s => new Section
        {
            Type = s.Type, GroupLevel = s.GroupLevel, HeightTwips = s.HeightTwips,
            Suppress = s.Suppress, SuppressFormula = s.SuppressFormula, SuppressBlank = s.SuppressBlank,
            NewPageBefore = s.NewPageBefore, NewPageBeforeFormula = s.NewPageBeforeFormula,
            NewPageAfter = s.NewPageAfter, NewPageAfterFormula = s.NewPageAfterFormula,
            NewPageAfterRecords = s.NewPageAfterRecords, NewPageAfterRecordsFormula = s.NewPageAfterRecordsFormula,
            ResetPageNumber = s.ResetPageNumber, PrintAtBottomOfPage = s.PrintAtBottomOfPage,
            Underlay = s.Underlay, KeepTogether = s.KeepTogether, RepeatGroupHeader = s.RepeatGroupHeader,
            BackColor = s.BackColor, BackColorFormula = s.BackColorFormula
        });
        foreach (var section in source.Sections)
            foreach (var obj in section.Objects)
                sections[section].Objects.Add(obj switch
                {
                    SubreportObject { Report: not null } sub => CopyPlacement(sub, parent, PrintData.ChildScope(scope, sub)),
                    ShapeObject shape => CopyShape(shape, sections),
                    _ => obj
                });
        return new ReportDefinition
        {
            ReportTitle = source.ReportTitle, Author = source.Author, ReportComments = source.ReportComments,
            CrVersion = source.CrVersion, Language = source.Language, Page = source.Page, PrinterName = source.PrinterName,
            DataSources = source.DataSources, TableLinks = source.TableLinks,
            Fields = source.Fields.Select(f => f is Majorsilence.Crystal.Model.Fields.FormulaField ff
                ? new Majorsilence.Crystal.Model.Fields.FormulaField
                {
                    Name = ff.Name, FormulaText = ff.FormulaText, Syntax = ff.Syntax,
                    ResultType = ff.ResultType, DateOnly = ff.DateOnly, DefaultValuesForNulls = ff.DefaultValuesForNulls
                }
                : f).ToList(),
            Groups = source.Groups, SortFields = source.SortFields, Sections = source.Sections.Select(s => sections[s]).ToList(),
            RecordSelectionFormula = source.RecordSelectionFormula, GroupSelectionFormula = source.GroupSelectionFormula,
            ConvertDatabaseNulls = source.ConvertDatabaseNulls, ConvertOtherNulls = source.ConvertOtherNulls,
            CaseInsensitiveStrings = source.CaseInsensitiveStrings, DetailColumns = source.DetailColumns
        };
    }

    private SubreportObject CopyPlacement(SubreportObject original, string parent, string scope)
    {
        do { next++; } while (reserved.Contains(next));
        string alias = Prefix + next.ToString(CultureInfo.InvariantCulture);
        string stem = RdlConverter.SubreportRdlName(parent + "_", alias);
        var copy = new SubreportObject
        {
            Name = alias, SubreportName = alias, SubdocumentIndex = original.SubdocumentIndex,
            // This is the human-readable fallback caption of an on-demand subreport.
            ReportName = original.ReportName.Length > 0 ? original.ReportName : original.SubreportName,
            OnDemand = original.OnDemand, OnDemandCaptionFormula = original.OnDemandCaptionFormula,
            SuppressBlank = original.SuppressBlank, Bounds = original.Bounds, Format = original.Format,
            SuppressOverride = original.SuppressOverride, SuppressFormula = original.SuppressFormula,
            Report = CopyReport(original.Report!, stem, scope)
        };
        placements.Add(copy, (original, stem, scope));
        foreach (var pair in original.Links) copy.Links.Add(pair.Key, pair.Value);
        foreach (var pair in original.ParameterValueOverrides) copy.ParameterValueOverrides.Add(pair.Key, pair.Value);
        return copy;
    }

    private static ShapeObject CopyShape(ShapeObject source, Dictionary<Section, Section> sections)
    {
        ShapeObject copy = source is LineObject ? new LineObject { Name = source.Name } : new BoxObject { Name = source.Name };
        copy.Bounds = source.Bounds;
        copy.Format = source.Format;
        copy.SuppressOverride = source.SuppressOverride;
        copy.SuppressFormula = source.SuppressFormula;
        copy.EndSection = source.EndSection == null ? null : sections.GetValueOrDefault(source.EndSection);
        copy.EndBottomTwips = source.EndBottomTwips;
        copy.ExtendToBottomOfSection = source.ExtendToBottomOfSection;
        NativeShapeModel.CopyPrintReading(source, copy);
        return copy;
    }
}
