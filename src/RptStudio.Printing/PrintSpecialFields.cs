using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Reporting.Rdl;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter looks a placed name up among the report's parameters, formulas, running totals and
// columns before the special fields. A field with the name of a special field would print in its
// place, and would move the page footer it stands in into the table. So such a placement gets a name
// of its own during the conversion. The expression that the converter writes for the special field
// then replaces that name, which leaves the same report as without the other field. The converter
// also leaves out a special field in a row of Details cells, where only the report's own fields
// become a column. The same name gives it one.
internal sealed class PrintSpecialFields : IDisposable
{
    private sealed record Alias(string Name, string Expression, bool CountsRecords);

    private const int LongestName = 17; // Modification Date
    private readonly string prefix = "RptStudioSpecial" + Guid.NewGuid().ToString("N") + "_";
    private readonly List<Alias> aliases = [];
    private readonly List<(ReportDefinition Report, FormulaField Field)> fields = [];
    // The names and texts of all reports in the print. One pass replaces the temporary names in every one.
    private readonly HashSet<string> used;
    private readonly string[] texts;
    private readonly List<(Section Band, int Index, ReportObject Original)> objects = [];

    private const string RdlType = "RptStudio.Printing.PrintSpecialFields";
    static PrintSpecialFields() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintSpecialFields));

    // The RDL expression parser binds registered static methods by their public signatures. Its own CDate reads
    // a year in the calendar of the print's culture.
    public static DateTime At(string moment) => DateTime.ParseExact(moment, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    internal PrintSpecialFields(IReadOnlyCollection<ReportDefinition> reports)
    {
        used = reports.SelectMany(r => r.Fields).SelectMany(f => f is DatabaseField column ? new[] { column.ColumnName, f.Name } : [f.Name])
            .Select(n => n.TrimStart('@', '#', '?')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        texts = reports.SelectMany(r => r.Sections).SelectMany(s => s.Objects).OfType<TextObject>().Select(t => t.Text).ToArray();
    }

    internal static bool IsName(string source) => Expression(null, source, null, null) != null;

    internal void Mark(ReportDefinition report, ReportLayout layout, DateTime printed)
    {
        var taken = report.Fields.SelectMany(f => f is DatabaseField column ? new[] { column.ColumnName, f.Name } : [f.Name])
            .Select(n => n.TrimStart('@', '#', '?')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var shared = taken.Where(IsName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var band in layout.Sections)
        {
            if (band.FileIndex < 0 || band.FileIndex >= report.Sections.Count) continue;
            var section = report.Sections[band.FileIndex];
            foreach (var item in band.Objects)
                if (item.PlacedSpecial is (var source, var index) &&
                    (shared.Contains(source) || section.Type == SectionType.Details && IsName(source) && item.RecordNumberIndex == null) &&
                    section.Objects.ElementAtOrDefault(index) is FieldObject field && field.Bounds == item.Bounds &&
                    field.FieldName.Equals(source, StringComparison.OrdinalIgnoreCase))
                    Replace(section, index, new FieldObject
                    {
                        Name = field.Name, Bounds = field.Bounds, Format = field.Format,
                        FieldName = "@" + Add(report, source, IsDate(source) && field.Format.FormatString != null ? "Globals!ExecutionTime" : null),
                        SuppressOverride = field.SuppressOverride, SuppressFormula = field.SuppressFormula
                    });
        }

        bool Renamed(string source) => shared.Contains(source) || Moment(source, layout, printed, null) != null;
        // Text names a parameter {?Name} and a formula {@Name}. Only a special field has a bare name.
        foreach (var section in report.Sections)
            for (int i = 0; i < section.Objects.Count; i++)
            {
                if (section.Objects[i] is not TextObject text || !text.Text.Contains('{')) continue;
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var renamed = PrintRunningTotalNames.RenameFields(text, LongestName, source =>
                {
                    if (!Renamed(source)) return null;
                    if (names.TryGetValue(source, out string? known)) return known;
                    string? format = IsDate(source) ? EmbeddedFormats(null, text, report)(source) : null;
                    return names[source] = "@" + Add(report, source, Moment(source, layout, printed, format) ??
                        (format == null ? null : Formatted("Globals!ExecutionTime", format)), NameInText(text, source));
                });
                if (!ReferenceEquals(renamed, text)) Replace(section, i, renamed);
            }
    }

    // The converter prints the engine's clock for the date of the print and of the last save. A placed
    // field has its own evaluation (see PlacedReportClocks), and a field in text takes its value here.
    // The data is read during the print, so its date and time stay the engine's.
    internal static string? Moment(string source, ReportLayout layout, DateTime printed, string? format)
    {
        string? moment = source.ToLowerInvariant() switch
        {
            "print date" or "print time" => printed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            "modification date" or "modification time" when layout.Inputs?.Modification is { } clock &&
                PrintDateAndTime.From(clock) is { Date: { } date, Time: { } time } => date + " " + time,
            _ => null
        };
        return moment == null ? null : Formatted($"{RdlType}.At(\"{moment}\")", format ?? (source.EndsWith("date", StringComparison.OrdinalIgnoreCase) ? "d" : "T"));
    }

    private static string Formatted(string value, string format) => $"Format({value}, \"{format.Replace("\"", "\"\"")}\")";

    private static bool IsDate(string source) => source.ToLowerInvariant() is
        "print date" or "data date" or "modification date" or "print time" or "data time" or "modification time";

    private void Replace(Section band, int index, ReportObject replacement)
    {
        objects.Add((band, index, band.Objects[index]));
        band.Objects[index] = replacement;
    }

    // The converter measures a text with its field names to see whether a line fits its box. So a name in
    // text has as many letters as the special field's own name and, with its mark @, the same width in the
    // fonts that it stands in. Without the mark the converter would move a page footer into the table.
    private string NameInText(TextObject text, string source)
    {
        var fonts = text.Runs.Where(r => r.Text.Contains("{" + source + "}", StringComparison.OrdinalIgnoreCase))
            .Select(r => (Family: r.FontName ?? text.Format.FontName, r.Bold, r.Italic)).Distinct().ToArray();
        while (true)
        {
            // The mark takes the place of a small letter.
            char[] letters = source.Remove(1, 1).Select(Letter).ToArray();
            double miss = Miss(letters);
            for (int i = 0; miss > 0 && i < 2000; i++)
            {
                int at = Random.Shared.Next(letters.Length);
                char known = letters[at];
                letters[at] = Letter(known);
                double next = Miss(letters);
                if (next <= miss) miss = next;
                else letters[at] = known;
            }
            string name = new(letters);
            if (used.Add(name) && !texts.Any(t => t.Contains(name, StringComparison.OrdinalIgnoreCase))) return name;
        }

        static char Letter(char like) => (char)((char.IsUpper(like) ? 'A' : 'a') + Random.Shared.Next(26));
        // Every font in the converter's table has 2048 units in its em.
        double Miss(char[] letters) => fonts.Sum(f => Math.Abs(
            PrintNumberSpacing.Points(f.Family, 2048, f.Bold, f.Italic, "@" + new string(letters)) - PrintNumberSpacing.Points(f.Family, 2048, f.Bold, f.Italic, source) ?? 0));
    }

    private string Add(ReportDefinition report, string source, string? expression, string? name = null)
    {
        name ??= prefix + aliases.Count.ToString(CultureInfo.InvariantCulture);
        expression ??= Expression(null, source, report.ReportComments, report.ReportTitle)![1..];
        bool counts = expression.Contains("RowNumber(", StringComparison.Ordinal);
        // The converter keeps a formula that reads no data in its page band and moves one that counts
        // records into the table, as it does with the special fields themselves.
        var field = new FormulaField { Name = name, FormulaText = counts ? "Record Number" : "\"" + name + "\"" };
        report.Fields.Add(field);
        fields.Add((report, field));
        aliases.Add(new(name, expression, counts));
        return name;
    }

    internal void Rewrite(ref string main, Dictionary<string, string> children)
    {
        if (aliases.Count == 0) return;
        main = Rewrite(main);
        foreach (string name in children.Keys.ToArray()) children[name] = Rewrite(children[name]);
    }

    private string Rewrite(string rdl)
    {
        if (!aliases.Any(a => rdl.Contains(a.Name, StringComparison.Ordinal))) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        var ns = doc.Root!.Name.Namespace;
        var names = aliases.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        doc.Descendants(ns + "Field").Where(f => names.Contains((string?)f.Attribute("Name") ?? "")).Remove();
        var counters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in doc.DescendantNodes().OfType<XText>().ToArray())
            foreach (var alias in aliases)
            {
                if (!text.Value.Contains(alias.Name, StringComparison.Ordinal)) continue;
                string field = "Fields!" + alias.Name + ".Value", literal = "(\"" + alias.Name + "\")", unread = "{@" + alias.Name + "}";
                // The converter writes the text in some cells of a group footer as it stands, with the field's name in it.
                if (text.Value.Contains(unread, StringComparison.Ordinal))
                {
                    if (!text.Value.StartsWith('=')) text.Value = "=\"" + text.Value.Replace("\"", "\"\"") + "\"";
                    text.Value = text.Value.Replace(unread, "\" & " + alias.Expression + " & \"", StringComparison.Ordinal);
                }
                // Beside other text the converter guards a field against null. A special field always has a value.
                foreach (string part in new[] { field, literal })
                    text.Value = text.Value.Replace($"IIf(IsNothing({part}), \"\", {part})", part, StringComparison.Ordinal);
                if (!text.Value.Contains(field, StringComparison.Ordinal) && !text.Value.Contains(literal, StringComparison.Ordinal)) continue;
                if (alias.CountsRecords && text.Parent!.Ancestors(ns + "Textbox").FirstOrDefault()?.Attribute("Name") is { } box) counters.Add(box.Value + "_NoRows");
                text.Value = text.Value == "=" + field || text.Value == "=" + literal ? "=" + alias.Expression
                    : text.Value.Replace(field, alias.Expression, StringComparison.Ordinal).Replace(literal, alias.Expression, StringComparison.Ordinal);
            }
        // The copy of a row for an empty result has no record to count. The converter leaves its number out.
        foreach (var box in doc.Descendants(ns + "Textbox").Where(b => (string?)b.Attribute("Name") is { } name && counters.Contains(name)))
            box.SetElementValue(ns + "Value", "");
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    public void Dispose()
    {
        foreach (var (band, index, original) in objects) band.Objects[index] = original;
        foreach (var (report, field) in fields) report.Fields.Remove(field);
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SpecialFieldExpression")]
    private static extern string? Expression(RdlConverter? _, string source, string? comments, string? title);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EmbeddedDateFormats")]
    private static extern Func<string, string?> EmbeddedFormats(RdlConverter? _, TextObject text, ReportDefinition report);
}
