using static RptStudio.Core.FormatProperties;
using static RptStudio.Core.ObjectPropertySheet;

namespace RptStudio.Core;

internal static class SectionFormatting
{
    private static readonly PropertySpec[] Specs = [
        new("SectionSuppress", "Common", "Suppress (No Drill-Down)", 255, 3, 0, "Section_Visibility", "inverse", Result: "Boolean"),
        new("KeepSectionTogether", "Common", "Keep Together", 255, 7, 4, "Keep_Area_Or_Section_Together", "boolean", Result: "Boolean"),
        new("SuppressBlankSection", "Common", "Suppress Blank Section", 255, 8, 5, "Suppress_Blank_Section", "boolean", Result: "Boolean"),
        new("PrintAtBottom", "Common", "Print at Bottom of Page", 255, 10, 7, "Print_At_Bottom_Of_Page", "boolean", Result: "Boolean"),
        new("Underlay", "Common", "Underlay Following Sections", 255, 11, 8, "Underlay_Section", "boolean", Result: "Boolean"),
        new("NewPageBefore", "Paging", "New Page Before", 255, 5, 2, "New_Page_Before", "boolean", Result: "Boolean"),
        new("NewPageAfter", "Paging", "New Page After", 255, 6, 3, "New_Page_After", "boolean", Result: "Boolean"),
        new("ResetPageNumberAfter", "Paging", "Reset Page Number After", 255, 9, 6, "Reset_Page_N_After", "boolean", Result: "Boolean"),
        new("SectionBackColor", "Color", "Background Color", 255, 12, 9, "Section_Back_Color", "fill", Result: "Number")
    ];

    internal static IEnumerable<ObjectFormatting.Entry> Entries(ReportDefinitionPart part, LayoutSection section, bool? allowCreate = null)
    {
        if (!part.SectionFormats.TryGetValue(section.FileIndex, out var record) ||
            Block.Read(part, record) is not { } block || block.Cells.ElementAtOrDefault(2)?.Value != "1") yield break;
        bool canCreate = allowCreate ?? ReportScripts.Pool(part) is { Count: < short.MaxValue };
        foreach (var spec in Specs)
            if (ObjectFormatting.Describe(part, spec, block, canCreate, spec.Tab) is { } entry) yield return entry;
    }

    internal static IReadOnlyList<SectionFormatPage> Pages(ReportDefinitionPart part, ReportLayout layout)
    {
        bool canCreate = ReportScripts.Pool(part) is { Count: < short.MaxValue };
        var counts = layout.Sections.GroupBy(s => s.Name).ToDictionary(g => g.Key, g => g.Count());
        var occurrences = new Dictionary<string, int>();
        return layout.Sections.Select((section, index) =>
        {
            string name = section.Name;
            if (counts[name] > 1)
            {
                int n = occurrences[name] = occurrences.GetValueOrDefault(name) + 1;
                string suffix = "";
                for (; n > 0; n /= 26) { n--; suffix = (char)('a' + n % 26) + suffix; }
                name += " " + suffix;
            }
            return new SectionFormatPage(index, name, Inspect(part, section, canCreate).Properties);
        }).ToArray();
    }

    private const string InheritedAreaNewPageBefore =
        "Enabled on area (read-only). Unchecking New Page Before here does not clear it; formulas or suppression may still affect paging.";
    private const string InheritedAreaNewPageAfter =
        "Enabled on area (read-only). Unchecking New Page After here does not clear it; formulas or suppression may still affect paging.";

    internal static ObjectFormatEditor Inspect(ReportDefinitionPart part, LayoutSection section, bool? canCreate = null)
    {
        var rows = Entries(part, section, canCreate).Select(e => e.Property).ToList();
        if (rows.Count == 0)
        {
            rows.Add(Row("Suppressed", "Common", "Suppressed", YesNo(section.Suppressed)));
            if (section.BackColor != null) rows.Add(Row("BackColor", "Color", "Background Color", section.BackColor));
            if (!string.IsNullOrWhiteSpace(section.SuppressFormula)) rows.Add(Row("SuppressFormula", "Common", "Suppress formula", section.SuppressFormula));
            if (!string.IsNullOrWhiteSpace(section.BackColorFormula)) rows.Add(Row("BackColorFormula", "Color", "Background formula", section.BackColorFormula));
        }
        if (part.AreaPaging.TryGetValue(section.FileIndex, out var areaPaging))
        {
            if (areaPaging.NewPageBefore)
                rows.Add(Row("AreaNewPageBefore", "Paging", "Area New Page Before", InheritedAreaNewPageBefore));
            if (areaPaging.NewPageAfter)
                rows.Add(Row("AreaNewPageAfter", "Paging", "Area New Page After", InheritedAreaNewPageAfter));
        }
        rows.Add(Row("Height", "Common", "Height (twips)", Number(section.HeightTwips)));
        rows.Add(Row("ObjectCount", "Common", "Controls", Number(section.Objects.Count)));
        return new(section.Name, rows);
    }
}

public sealed partial class ReportDocument
{
    private byte[] SetSectionProperties(ObjectFormatChange change)
    {
        var (_, layout) = WritableScope(change.Target.Scope);
        var requested = new[] { new SectionPropertyChange(change.Target.Section!.Value, change.Properties) }
            .Concat(change.OtherSections ?? []);
        var seen = new HashSet<int>();
        var current = this;
        foreach (var section in requested)
        {
            if (section?.Properties == null || (uint)section.Section >= layout.Sections.Count || !seen.Add(section.Section))
                throw new ArgumentException("Choose each section once within the current report.");
            var target = change.Target with { Section = section.Section };
            var keys = new HashSet<string>();
            foreach (var edit in section.Properties)
            {
                if (edit == null || !keys.Add(edit.Key) || edit.Value == null && !edit.ChangesFormula)
                    throw new ArgumentException("Specify one change per section property.");
                if (edit.Value != null) current = current.ChangeFormat(target, edit, formula: false);
                if (edit.ChangesFormula) current = current.ChangeFormat(target, edit, formula: true);
            }
        }
        return current.original;
    }
}
