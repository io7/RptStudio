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
    private readonly List<(SubreportObject Original, string Stem, string Scope)> placements = [];
    private int next;
    private const string Prefix = "RptSlot";
    private readonly HashSet<int> reserved = [];
    internal ReportDefinition Report { get; }
    internal string PlacementName(string stem) => placements.First(p => p.Stem == stem).Original.SubreportName;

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
            foreach (var (sub, stem, scope) in placements)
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
        placements.Add((original, stem, scope));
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
