using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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
    private sealed record Alias(string Name, string Value, string Expression, bool CountsRecords, bool CountsGroups);

    private const int LongestName = 24; // Record Selection Formula
    private readonly string prefix = "RptStudioSpecial" + Guid.NewGuid().ToString("N") + "_";
    private readonly List<Alias> aliases = [];
    private readonly List<(ReportDefinition Report, FormulaField Field)> fields = [];
    // The names of all reports in the print. One pass replaces the temporary names in every one.
    private readonly HashSet<string> used;
    private readonly RdlConverter converter = new();
    private readonly List<(Section Band, int Index, ReportObject Original)> objects = [];
    private readonly List<(FormulaField Field, string Original)> formulas = [];

    private const string RdlType = "RptStudio.Printing.PrintSpecialFields";
    static PrintSpecialFields() => RdlEngineConfig.RegisterType(RdlType, typeof(PrintSpecialFields));

    // The RDL expression parser binds registered static methods by their public signatures. Its own CDate reads
    // a year in the calendar of the print's culture.
    public static DateTime At(string moment) => DateTime.ParseExact(moment, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    internal PrintSpecialFields(ReportDefinition main, IReadOnlyCollection<ReportDefinition> reports)
    {
        PrinterBound(converter) = main.PrinterName != null;
        used = reports.SelectMany(r => r.Fields).SelectMany(f => f is DatabaseField column ? new[] { column.ColumnName, f.Name } : [f.Name])
            .Select(n => n.TrimStart('@', '#', '?')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsName(string source) => Expression(null, source, null, null) != null || SpecialFieldFunction.FindAdded(source) != null;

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
                    (shared.Contains(source) || section.Type == SectionType.Details && IsName(source) && (item.RecordNumberIndex == null || Repeats(section, source))) &&
                    section.Objects.ElementAtOrDefault(index) is FieldObject field && field.Bounds == item.Bounds &&
                    field.FieldName.Equals(source, StringComparison.OrdinalIgnoreCase))
                    Replace(section, index, new FieldObject
                    {
                        Name = field.Name, Bounds = field.Bounds, Format = field.Format,
                        // A field whose stored declaration is damaged comes here with its name alone.
                        FieldName = "@" + Add(report, source, Value(source, layout, printed, field.Format.FormatString, addedOnly: true) ??
                            (IsDate(source) && field.Format.FormatString != null ? "Globals!ExecutionTime" : null)),
                        SuppressOverride = field.SuppressOverride, SuppressFormula = field.SuppressFormula
                    });
        }

        // The converter gives the cells of one field the settings of the first, also for the record number.
        static bool Repeats(Section section, string source) =>
            section.Objects.OfType<FieldObject>().Count(f => f.FieldName.Equals(source, StringComparison.OrdinalIgnoreCase)) > 1;

        bool Renamed(string source) => shared.Contains(source) || Value(source, layout, printed, null) != null || IsGroupNumber(source);
        // A text names a group that keeps its own number or date as an ordinary group does (see PrintGroupOrders.Caption).
        if (layout.Groups.Any(g => g.CaptionField != null))
        {
            PrintGroupNames.BindDescriptions(report, layout);
            MarkGroupCalls(report);
        }
        var captions = report.Groups.Select((g, i) => (Group: g, Level: i)).Where(g => PrintGroupOrders.For(g.Group)?.Own != null ||
                PrintTopN.Gathers(g.Group) || PrintGroupNames.Description(g.Group) != null)
            .Select(g => (g.Group, g.Level, Caption: PrintFieldNames.Convert(report, () => PrintGroupOrders.Caption(g.Group))!))
            .SelectMany(g => NativeGroupRecords.CaptionNames(g.Level).Select(n => KeyValuePair.Create(n, (g.Group, g.Caption))))
            .ToDictionary(StringComparer.OrdinalIgnoreCase);
        // Text names a parameter {?Name} and a formula {@Name}. Only a special field has a bare name.
        foreach (var section in report.Sections)
            for (int i = 0; i < section.Objects.Count; i++)
            {
                // The field of a group prints the value of a record, and its name that of the one group past N.
                if (section.Type is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details && section.Objects[i] is FieldObject { SummaryFunction: null } name &&
                    captions.TryGetValue(name.FieldName.Trim(), out var gathered) && PrintTopN.Gathers(gathered.Group))
                    Replace(section, i, new FieldObject
                    {
                        Name = name.Name, Bounds = name.Bounds, Format = name.Format, FieldName = "@" + Add(report, name.FieldName, gathered.Caption, records: true),
                        SuppressOverride = name.SuppressOverride, SuppressFormula = name.SuppressFormula
                    });
                if (section.Objects[i] is not TextObject text || !text.Text.Contains('{')) continue;
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                bool? fits = null;
                // The converter returns the text itself where it does not divide it, and nothing for one without height.
                bool Fits() => fits ??= !ReferenceEquals(LinesByFont(converter, text).FirstOrDefault(), text);
                var renamed = PrintRunningTotalNames.RenameFields(text, LongestName, source =>
                {
                    // A lone name takes the format of its box unless the group supplies a text description.
                    // The converter looks for the fields of a page band, so leave those to it.
                    string? caption = section.Type is SectionType.GroupHeader or SectionType.GroupFooter or SectionType.Details &&
                        captions.TryGetValue(source.Trim(), out var entry) &&
                        (text.Text.Length > source.Length + 2 || PrintGroupNames.Description(entry.Group) != null) ? entry.Caption : null;
                    if (caption == null && !Renamed(source)) return null;
                    if (names.TryGetValue(source, out string? known)) return known;
                    if (caption != null) return names[source] = "@" + Add(report, source, caption, NameInText(source, Fits()), records: true);
                    string? format = IsDate(source) ? StoredFormats(text, report)(source) : null;
                    return names[source] = "@" + Add(report, source, Value(source, layout, printed, format) ??
                        (format == null ? null : Formatted("Globals!ExecutionTime", format)), NameInText(source, Fits()));
                });
                if (!ReferenceEquals(renamed, text)) Replace(section, i, renamed);
            }
    }

    // A formula with a total goes through the converter. There GroupName would
    // read the raw key. Give just the call a temporary field, leaving the key of
    // Sum and other group arguments alone.
    private void MarkGroupCalls(ReportDefinition report)
    {
        var references = new Dictionary<GroupDefinition, string>();
        foreach (var field in report.Fields.OfType<FormulaField>().Where(f =>
            f.FormulaText.Contains("GroupName", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            string original = field.FormulaText;
            string rewritten = FormulaCalls.Replace(original, field.Syntax == FormulaSyntax.Basic, call =>
            {
                if (!call.Name.Equals("GroupName", StringComparison.OrdinalIgnoreCase) ||
                    call.Arguments is not [var argument] || FormulaCalls.Field(argument) is not { } source ||
                    PrintGroupNames.Matching(new(source, ""), report) is not [(var group, _)] ||
                    PrintGroupNames.Description(group) == null) return null;
                if (!references.TryGetValue(group, out var reference))
                    references[group] = reference = "{@" + Add(report, source, PrintGroupOrders.Caption(group), records: true) + "}";
                return reference;
            });
            if (rewritten == original) continue;
            formulas.Add((field, original));
            field.FormulaText = rewritten;
        }
    }

    internal static bool IsGroupNumber(string source) => source.Equals("Group Number", StringComparison.OrdinalIgnoreCase);

    // The converter prints the engine's clock for every date of the print, the data and the last save, and it
    // does not know the values of the file. A placed field has its own evaluation (see PlacedSpecialFields),
    // and a field in text takes its value here.
    internal static string? Value(string source, ReportLayout layout, DateTime printed, string? format, bool addedOnly = false)
    {
        if (SpecialFieldFunction.FindAdded(source) is { } added)
            return (layout.SpecialValues?.Constant(added.Name) ?? (added.Name == "RecordSelection" ? ConstantText(added.Name, layout) : null)) switch
            {
                DateOnly day => At(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 00:00:00", format ?? "d"),
                TimeOnly time => At("2000-01-01 " + time.ToString("HH:mm:ss", CultureInfo.InvariantCulture), format ?? "T"),
                string text => Literal(null, text),
                _ => null
            };
        if (addedOnly) return null;
        string? moment = source.ToLowerInvariant() switch
        {
            "print date" or "print time" => printed.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            "modification date" or "modification time" when layout.Inputs?.Modification is { } clock &&
                PrintDateAndTime.From(clock) is { Date: { } date, Time: { } time } => date + " " + time,
            _ => null
        };
        return moment == null ? null : At(moment, format ?? (source.EndsWith("date", StringComparison.OrdinalIgnoreCase) ? "d" : "T"));

        static string At(string moment, string format) => Formatted($"{RdlType}.At(\"{moment}\")", format);
    }

    private static string ConstantText(string function, ReportLayout layout) =>
        function == "RecordSelection" ? layout.Selections.Record ?? "" : layout.SpecialValues?.Constant(function) as string ?? "";

    // The formats of the fields in a text. The converter reads a date's stored format only for a date that it knows.
    internal static Func<string, string?> StoredFormats(TextObject text, ReportDefinition report)
    {
        var (known, added) = (EmbeddedFormats(null, text, report), EmbeddedFormats(null, text, addedDates));
        return reference => SpecialFieldFunction.FindAdded(reference) == null ? known(reference) : added(reference);
    }

    private static readonly ReportDefinition addedDates = new()
    {
        // The converter reads no format for a time, only the date format beside it.
        Fields = [.. SpecialFieldFunction.Added.Where(name => SpecialFieldFunction.FindAdded(name)!.Value.Type == 9)
            .Select(name => new FormulaField { Name = name, ResultType = "Date" })]
    };

    private static string Formatted(string value, string format) => $"Format({value}, \"{format.Replace("\"", "\"\"")}\")";

    private static bool IsDate(string source) => source.ToLowerInvariant() is
        "print date" or "data date" or "modification date" or "print time" or "data time" or "modification time" or "file creation date";

    private void Replace(Section band, int index, ReportObject replacement)
    {
        objects.Add((band, index, band.Objects[index]));
        band.Objects[index] = replacement;
    }

    // The converter prints each line of a text in its own font when the lines fit the box with the field names
    // in them. So a name in text is narrower than the special field's own name where they fit, and wider where
    // they do not. It keeps the mark of a formula. Without that a page footer would move into the table.
    private string NameInText(string source, bool fits)
    {
        string letters = fits ? "ijl" : "GMOQW";
        while (true)
        {
            string name = string.Concat(source.Skip(1).Select(_ => letters[Random.Shared.Next(letters.Length)]));
            if (used.Add(name)) return name;
        }
    }

    private string NextValue() => prefix + aliases.Count.ToString(CultureInfo.InvariantCulture) + "_";

    private string Add(ReportDefinition report, string source, string? expression, string? name = null, bool records = false)
    {
        string value = NextValue();
        name ??= value;
        // The number depends on the section that the converter puts the text in. Rewrite reads it there.
        bool counted = IsGroupNumber(source);
        expression ??= counted ? "" : Expression(null, source, report.ReportComments, report.ReportTitle)![1..];
        bool counts = expression.Contains("RowNumber(", StringComparison.Ordinal);
        // The converter keeps a formula that reads no data in its page band and moves one that counts
        // records into the table, as it does with the special fields themselves.
        var field = new FormulaField { Name = name, FormulaText = counts ? "Record Number" : "\"" + value + "\"" };
        report.Fields.Add(field);
        fields.Add((report, field));
        aliases.Add(new(name, value, expression, counts || records, counted));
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
        if (!aliases.Any(a => rdl.Contains(a.Name, StringComparison.Ordinal) || rdl.Contains(a.Value, StringComparison.Ordinal))) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        var ns = doc.Root!.Name.Namespace;
        var names = aliases.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        doc.Descendants(ns + "Field").Where(f => names.Contains((string?)f.Attribute("Name") ?? "")).Remove();
        var counters = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in doc.DescendantNodes().OfType<XText>().ToArray())
            foreach (var alias in aliases)
            {
                if (!text.Value.Contains(alias.Name, StringComparison.Ordinal) && !text.Value.Contains(alias.Value, StringComparison.Ordinal)) continue;
                string expression = alias.CountsGroups ? "CStr(" + PrintGroupNumbers.At(text.Parent!) + ")" : alias.Expression;
                string field = "Fields!" + alias.Name + ".Value", literal = "\"" + alias.Value + "\"", unread = "{@" + alias.Name + "}";
                if ((alias.CountsRecords || alias.CountsGroups) && text.Parent!.Ancestors(ns + "Textbox").FirstOrDefault()?.Attribute("Name") is { } box) counters.Add(box.Value + "_NoRows");
                // The converter writes the text in some cells of a group footer as it stands, with the field's name in it.
                if (text.Value.Contains(unread, StringComparison.Ordinal))
                {
                    if (!text.Value.StartsWith('=')) text.Value = "=\"" + text.Value.Replace("\"", "\"\"") + "\"";
                    text.Value = text.Value.Replace(unread, "\" & " + expression + " & \"", StringComparison.Ordinal);
                }
                // Beside other text the converter guards a field against null. A special field always has a value.
                // The parentheses of a call stay.
                text.Value = Regex.Replace(text.Value, @"(?<!\w)\(" + literal + @"\)", literal);
                foreach (string part in new[] { field, literal })
                    text.Value = text.Value.Replace($"IIf(IsNothing({part}), \"\", {part})", part, StringComparison.Ordinal);
                if (!text.Value.Contains(field, StringComparison.Ordinal) && !text.Value.Contains(literal, StringComparison.Ordinal)) continue;
                text.Value = text.Value == "=" + field || text.Value == "=" + literal ? "=" + expression
                    : text.Value.Replace(field, expression, StringComparison.Ordinal).Replace(literal, expression, StringComparison.Ordinal);
            }
        // The copy of a row for an empty result has no record or group to count or to name. The converter leaves it out.
        foreach (var box in doc.Descendants(ns + "Textbox").Where(b => (string?)b.Attribute("Name") is { } name && counters.Contains(name)))
            box.SetElementValue(ns + "Value", "");
        return doc.ToString(SaveOptions.DisableFormatting);
    }

    public void Dispose()
    {
        foreach (var (band, index, original) in objects) band.Objects[index] = original;
        foreach (var (field, original) in formulas) field.FormulaText = original;
        foreach (var (report, field) in fields) report.Fields.Remove(field);
    }

    internal static string QuoteLiteral(string text) => Literal(null, text);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "QuoteLiteral")]
    private static extern string Literal(RdlConverter? _, string text);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SpecialFieldExpression")]
    private static extern string? Expression(RdlConverter? _, string source, string? comments, string? title);
    // The text itself, or its lines as texts of their own.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "LinesByFont")]
    private static extern IEnumerable<ReportObject> LinesByFont(RdlConverter converter, ReportObject text);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_printerBound")]
    private static extern ref bool PrinterBound(RdlConverter converter);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "EmbeddedDateFormats")]
    private static extern Func<string, string?> EmbeddedFormats(RdlConverter? _, TextObject text, ReportDefinition report);
}
