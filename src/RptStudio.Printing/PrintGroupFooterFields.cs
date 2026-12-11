using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// SP40 prints a text database field that a group footer places with no summary as the field's value on the
// group's last record. In review-135-a751a4c/sap-parity/limits/sap/la_gfrn_ghsup_npa_hide_first_b.pdf the
// footer of tier A (R1, R2) prints R2, of tier B (R3 hidden, R4) R4, and of tier C (R5) R5. Main printed none
// of them: the converter writes every database field of a group footer as an aggregate, a Sum when the field
// has no summary, and a Sum of text prints nothing. So in a group's footer the Sum of such a field becomes its
// Last, over the same group. Only the print changes.
//
// The records tell a placed field from a summary: a placed database field binds the database pool, which
// gives its layout object a binding type, and a summary binds the summary pool. The model cannot tell them
// apart for a summary whose function the parser does not read (it has no SummaryFunction either), so the
// rewrite takes the record's word. A field keeps its aggregate whenever any footer of its level places it
// otherwise. A number, date, time or Boolean with no summary keeps what main prints: no SP40 print on disk
// shows one placed so in a group of more than one record.
internal static class PrintGroupFooterFields
{
    private static readonly Regex SumOfField = new(@"\A=Sum\(Fields!([A-Za-z0-9_]+)\.Value\)\z", RegexOptions.CultureInvariant);

    internal static string Rewrite(ReportDefinition report, ReportLayout? layout, string rdl)
    {
        var fields = PlacedTextFields(report, layout);
        if (fields.Count == 0) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        XNamespace ns = doc.Root!.Name.Namespace;
        bool changed = false;
        // The converter writes one table group per report group, outermost first.
        foreach (var levels in doc.Descendants(ns + "TableGroups").Select(g => g.Elements(ns + "TableGroup").ToList())
                     .Where(l => l.Count == report.Groups.Count).ToList())
        {
            foreach (var (level, names) in fields)
            {
                foreach (var value in levels[level].Element(ns + "Footer")?.Descendants(ns + "Value") ?? [])
                {
                    if (SumOfField.Match(value.Value) is not { Success: true } sum || !names.Contains(sum.Groups[1].Value)) continue;
                    value.Value = $"=Last(Fields!{sum.Groups[1].Value}.Value)";
                    changed = true;
                }
            }
        }
        return changed ? doc.ToString(SaveOptions.DisableFormatting) : rdl;
    }

    // For each group level, the DataSet names of the text fields that its footers place only as plain database fields.
    private static Dictionary<int, HashSet<string>> PlacedTextFields(ReportDefinition report, ReportLayout? layout)
    {
        var placed = new Dictionary<int, HashSet<string>>();
        if (layout == null || report.Groups.Count == 0) return placed;
        var other = new HashSet<(int Level, string Name)>();
        foreach (var band in layout.Sections)
        {
            if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
            var section = report.Sections[band.FileIndex];
            if (section.Type != SectionType.GroupFooter || section.GroupLevel < 0 || section.GroupLevel >= report.Groups.Count) continue;
            foreach (var field in section.Objects.OfType<FieldObject>())
            {
                string name = DataSetName(field.FieldName);
                var controls = band.Objects.Where(o => o.Kind == "Field" && o.Name == field.Name && o.Bounds == field.Bounds).Take(2).ToArray();
                if (field.SummaryFunction == null && controls is [{ BindingType: "String" }])
                {
                    if (!placed.TryGetValue(section.GroupLevel, out var names)) placed[section.GroupLevel] = names = new(StringComparer.Ordinal);
                    names.Add(name);
                }
                else
                    other.Add((section.GroupLevel, name));
            }
        }
        foreach (var (level, name) in other)
            if (placed.TryGetValue(level, out var names)) names.Remove(name);
        foreach (int level in placed.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList()) placed.Remove(level);
        return placed;
    }

    // The converter's DataSet field name for a placed field: its name without a formula or running total
    // prefix, with every character outside A-Z, a-z, 0-9 and _ made _, and _ before a leading digit.
    private static string DataSetName(string fieldName)
    {
        string name = fieldName.Length > 1 && fieldName[0] is '@' or '#' ? fieldName[1..] : fieldName;
        if (string.IsNullOrWhiteSpace(name)) return "Item1";
        string sanitized = Regex.Replace(name, "[^A-Za-z0-9_]", "_", RegexOptions.CultureInvariant);
        return char.IsDigit(sanitized[0]) ? "_" + sanitized : sanitized;
    }
}
