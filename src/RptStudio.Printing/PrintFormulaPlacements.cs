using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Majorsilence.Crystal.Converter;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter builds a simple Details table by field name. Give each repeated column
// its own binding during conversion so its native bounds and Format Editor settings survive.
internal sealed partial class PrintFormulaPlacements : IDisposable
{
    private readonly List<(Section Band, int Index, FieldObject Original)> objects = [];
    private readonly List<(ReportDefinition Report, ReportField Alias)> aliases = [];
    private readonly List<(string Name, ReportField Field, ReportDefinition Report)> copies = [];
    private readonly List<(ReportObject Picture, string Name)> renamed = [];
    private readonly List<(FormulaField Field, string Text)> footers = [];
    // No report has a field of this name.
    private readonly string copyPrefix = "RptStudioPlacement" + Guid.NewGuid().ToString("N") + "x";

    // A footer can add a report summary to a variable accumulated in details.
    // Both the original conversion and the numeric conversion of a formatted
    // balance need the summary over all records and the variable over printed rows.
    internal void MarkFooterTotals(ReportDefinition report, ReportLayout layout)
    {
        if (layout.VariableTotals.Count == 0 || !PrintTopN.DiscardsByOrder(report)) return;
        var readers = report.Sections.Where(s => s.Type == SectionType.ReportFooter)
            .SelectMany(s => s.Objects.OfType<FieldObject>()).Where(f => f.SummaryFunction == null && f.FieldName.StartsWith('@'))
            .Select(f => f.FieldName[1..]).Where(layout.VariableTotals.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var field in report.Fields.OfType<FormulaField>().Where(f => readers.Contains(f.Name.TrimStart('@'))))
        {
            var text = PrintedTotals.FromHelpers(layout, new(field.FormulaText, field.Syntax == FormulaSyntax.Basic)).Text;
            if (text == field.FormulaText) continue;
            footers.Add((field, field.FormulaText));
            field.FormulaText = text;
        }
    }

    internal void Mark(ReportDefinition report, ReportLayout layout, ref PrintConditionalFormats.Plan? formats)
    {
        // Track the native Record Number placement through conversion, including
        // the copy of a detail row or group header printed for an empty result.
        foreach (var band in layout.Sections)
            foreach (var item in band.Objects)
                if (item.RecordNumberIndex is int index &&
                    report.Sections[band.FileIndex].Objects.ElementAtOrDefault(index) is FieldObject { FieldName: "Record Number" } field &&
                    field.Bounds == item.Bounds)
                    (formats ??= new()).Target(field).RecordNumber = true;

        bool mayBeReferenced = formats?.WaitsForNamedFormula == true || layout.Formulas.Values.Any(f => f.Text.Contains("evaluateafter", StringComparison.OrdinalIgnoreCase));
        var positions = report.Sections.SelectMany((band, section) => band.Objects.Select((obj, index) => (obj, section, index)))
            .Where(p => p.obj is FieldObject { SummaryFunction: null } field && field.FieldName.StartsWith('@'))
            .Select(p => (Field: (FieldObject)p.obj, Section: p.section, Index: p.index));
        MarkFooterTotals(report, layout);
        // A page-header print formula needs to know if the next page starts in the same detail.
        // Carry the native Keep Object Together setting to the measurable growing fields.
        // A header field that only names an unplaced writer, as bare {@HiddenUpdate} does, is such a formula too.
        if (positions.Any(p => report.Sections[p.Section].Type == SectionType.PageHeader &&
                layout.Formulas.TryGetValue(p.Field.FieldName[1..], out var script) && PrintFormulaCalls.MayUsePrintState(report, layout, script.Text)) ||
            layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count && report.Sections[s.FileIndex].Type == SectionType.PageHeader)
                .SelectMany(s => s.Objects).Any(o => o.StoredSuppression is { } rule && PrintFormulaCalls.MayUsePrintState(report, layout, rule.Text)))
        {
            foreach (var band in layout.Sections.Where(s => s.FileIndex >= 0 && s.FileIndex < report.Sections.Count &&
                         report.Sections[s.FileIndex].Type == SectionType.Details))
            {
                var controls = band.Objects.ToLookup(o => (o.Name, o.Bounds));
                foreach (var obj in report.Sections[band.FileIndex].Objects.Where(o => o.Format.CanGrow && o is FieldObject or TextObject))
                    if (controls[(obj.Name, obj.Bounds)].Take(2).ToArray() is [var control])
                        (formats ??= new()).Target(obj).NeighborKeep ??= control.KeepObjectTogether;
            }
        }
        // Mark the grid after section formulas and subreport placements have copied
        // the band, before the converter gets aliases for its fields and parameters.
        if (formats != null)
            foreach (var section in report.Sections)
                if (section.Type == SectionType.Details && section.Objects.Any(formats.UsesObjectFlow))
                    PrintBandPlaces.MeasureCells(section);

        var taken = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        var layoutPlan = formats;
        foreach (var group in positions.GroupBy(p => p.Field.FieldName[1..], StringComparer.OrdinalIgnoreCase))
        {
            // A growing textbox can wrap its binding in a multiline expression. Keep its native placement identity.
            if (!group.Skip(1).Any() && !group.Any(p => p.Field.SuppressOverride == true || p.Field.Format.CanGrow && layoutPlan?.UsesObjectFlow(p.Field) == true) ||
                !layout.Formulas.TryGetValue(group.Key, out var source) || !mayBeReferenced && !PrintFormulaCalls.MayUsePrintState(report, layout, source.Text)) continue;
            formats ??= new();
            var detailBands = new HashSet<int>();
            foreach (var (field, section, index) in group)
            {
                var band = report.Sections[section];
                bool hidden = field.SuppressOverride == true;
                formats.Target(field).FormulaField = new(group.Key, section, hidden, index);
                string binding = field.FieldName;
                if (band.Type == SectionType.Details && !detailBands.Add(section))
                {
                    string name = NewName();
                    var original = report.Fields.OfType<FormulaField>().FirstOrDefault(f => f.Name.TrimStart('@').Equals(group.Key, StringComparison.OrdinalIgnoreCase));
                    var alias = new FormulaField { Name = name, FormulaText = "{" + binding + "}", ResultType = original?.ResultType, DateOnly = original?.DateOnly == true };
                    report.Fields.Add(alias);
                    aliases.Add((report, alias));
                    binding = "@" + name;
                }
                if (!hidden && binding == field.FieldName) continue;
                objects.Add((band, index, field));
                band.Objects[index] = new FieldObject
                {
                    Name = field.Name, Bounds = field.Bounds, FieldName = binding,
                    Format = hidden ? new ObjectFormat { ForeColor = field.Format.ForeColor } : field.Format,
                    SuppressOverride = hidden ? null : field.SuppressOverride, SuppressFormula = hidden ? null : field.SuppressFormula
                };
            }
        }

        // The converter writes a simple Details row one column per field name: the second placement of a field has the
        // font, color and settings of the first, and a parameter, which is no field of the data, has nothing at all.
        // Such a placement needs a field of its own. PrintSpecialFields names the special fields, which can share the
        // name of a column. A date or time of the print has the name of a formula by now (PlacedReportClocks).
        var originals = new Dictionary<FieldObject, FieldObject>();
        var specials = layout.Sections.SelectMany(s => s.Objects, (s, o) => (s.FileIndex, o.PlacedSpecial?.ModelIndex, o.PlacedSpecial?.Source)).Where(p => p.ModelIndex != null).ToHashSet();
        foreach (var (section, band) in report.Sections.Index().Where(s => s.Item.Type == SectionType.Details))
            foreach (var group in band.Objects.Select((obj, index) => (Field: obj as FieldObject, Index: index))
                .Where(p => p.Field is { SummaryFunction: null } && !specials.Contains((section, p.Index, p.Field.FieldName)))
                .GroupBy(p => p.Field!.FieldName.TrimStart('@', '#'), StringComparer.OrdinalIgnoreCase).ToArray())
                foreach (var (placed, index) in group.OrderBy(p => p.Field!.Bounds.Left).Skip(group.Key.StartsWith('?') ? 0 : 1))
                {
                    var field = placed!;
                    if (Copied(field.FieldName) is not var (source, copy)) continue;
                    report.Fields.Add(copy);
                    aliases.Add((report, copy));
                    objects.Add((band, index, field));
                    band.Objects[index] = new FieldObject
                    {
                        Name = field.Name, Bounds = field.Bounds, FieldName = source, Format = field.Format,
                        SuppressOverride = field.SuppressOverride, SuppressFormula = field.SuppressFormula
                    };
                    originals.Add((FieldObject)band.Objects[index], field);
                }

        if (formats == null) return;
        var pictures = report.Sections.SelectMany(s => s.Objects).OfType<ImageObject>().Where(p => p.Name.Length > 0).ToArray();
        var known = pictures.Select(formats.PictureName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int number = 0;
        foreach (var picture in pictures)
            if (!names.Add(formats.PictureName(picture)))
            {
                string name;
                do { name = "RptStudioPicture" + (++number).ToString(CultureInfo.InvariantCulture); } while (!known.Add(name));
                renamed.Add((picture, picture.Name));
                SetName(picture, formats.PictureNames[picture] = name);
            }

        // Crystal evaluates numeric formatting hooks for a placed numeric field before applying its object's Suppress.
        // Keep hidden numeric objects in the conversion pass without altering section suppression.
        foreach (var band in report.Sections)
        {
            for (int index = 0; index < band.Objects.Count; index++)
            {
                if (band.Objects[index] is not FieldObject field || !formats.TryGetNumericFormatTarget(field, out var target) ||
                    target.FormulaField is { Suppressed: true }) continue;
                if (field.SuppressOverride == true || target.RecordErrorSuppressed)
                {
                    target.Suppressed = true;
                    objects.Add((band, index, field));
                    band.Objects[index] = new FieldObject
                    {
                        Name = field.Name, Bounds = field.Bounds, FieldName = field.FieldName,
                        SummaryFunction = field.SummaryFunction, PercentageOfGroupLevel = field.PercentageOfGroupLevel,
                        Format = new ObjectFormat { ForeColor = field.Format.ForeColor },
                        SuppressOverride = null, SuppressFormula = null
                    };
                }
                else if (field.SuppressFormula is { Length: > 0 } &&
                    PrintConditionalFormats.ObjectSuppressExpression(originals.GetValueOrDefault(field, field), report, band.Type is SectionType.PageHeader or SectionType.PageFooter) is { } expr)
                {
                    if (expr.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        target.Suppressed = true;
                        objects.Add((band, index, field));
                        band.Objects[index] = new FieldObject
                        {
                            Name = field.Name, Bounds = field.Bounds, FieldName = field.FieldName,
                            SummaryFunction = field.SummaryFunction, PercentageOfGroupLevel = field.PercentageOfGroupLevel,
                            Format = new ObjectFormat { ForeColor = field.Format.ForeColor },
                            SuppressOverride = null, SuppressFormula = null
                        };
                    }
                    else if (expr.StartsWith('='))
                    {
                        string inner = expr[1..];
                        target.SuppressedExpression = $"IIf(IsNothing({inner}), False, CBool({inner}))";
                        objects.Add((band, index, field));
                        band.Objects[index] = new FieldObject
                        {
                            Name = field.Name, Bounds = field.Bounds, FieldName = field.FieldName,
                            SummaryFunction = field.SummaryFunction, PercentageOfGroupLevel = field.PercentageOfGroupLevel,
                            Format = field.Format, SuppressOverride = null, SuppressFormula = null
                        };
                    }
                }
            }
        }

        string NewName()
        {
            string name;
            do { name = "RptStudioFormulaPlacement" + ++next; } while (!taken.Add(name));
            return name;
        }

        // The field that the converter reads for a placement, and a copy of it with a name of its own.
        // The copy keeps all that the converter looks at, so both cells are written alike.
        (string Source, ReportField Copy)? Copied(string source)
        {
            string name = copyPrefix + (copies.Count + 1).ToString(CultureInfo.InvariantCulture);
            bool Named(ReportField field, char mark) => source.TrimStart(mark).Equals(field.Name.TrimStart(mark), StringComparison.OrdinalIgnoreCase);
            var field = source.FirstOrDefault() switch
            {
                '@' => (ReportField?)report.Fields.OfType<FormulaField>().FirstOrDefault(f => Named(f, '@')),
                '#' => report.Fields.OfType<RunningTotalField>().FirstOrDefault(f => Named(f, '#')),
                '?' => report.Fields.OfType<ParameterField>().FirstOrDefault(f => Named(f, '?')),
                _ => null
            } ?? report.Fields.OfType<DatabaseField>().FirstOrDefault(f => f.ColumnName.Equals(source, StringComparison.OrdinalIgnoreCase));
            var copy = field switch
            {
                DatabaseField f => (ReportField)new DatabaseField { Name = name, ColumnName = name, TableName = f.TableName, DataType = f.DataType, DateOnly = f.DateOnly, Kind = f.Kind },
                // A second writer of a variable would change what the first one prints.
                FormulaField f => new FormulaField { Name = name, Kind = f.Kind, ResultType = f.ResultType, DateOnly = f.DateOnly, DefaultValuesForNulls = f.DefaultValuesForNulls,
                    Syntax = f.Syntax, FormulaText = UsesVariables(f) ? "{@" + f.Name.TrimStart('@') + "}" : f.FormulaText },
                RunningTotalField f => new RunningTotalField { Name = name, Kind = f.Kind, DataType = f.DataType, SummarizedFieldName = f.SummarizedFieldName, Function = f.Function,
                    EvaluateOn = f.EvaluateOn, EvaluateCondition = f.EvaluateCondition, EvaluateGroup = f.EvaluateGroup,
                    ResetOn = f.ResetOn, ResetCondition = f.ResetCondition, ResetGroup = f.ResetGroup },
                ParameterField f => new FormulaField { Name = name, ResultType = f.DataType, DateOnly = f.DateOnly, FormulaText = "{?" + f.Name.TrimStart('?') + "}" },
                _ => null
            };
            if (field == null || copy == null) return null;
            copies.Add((name, field, report));
            string mark = copy switch { FormulaField => "@", RunningTotalField => "#", _ => "" };
            return (mark + name, copy);
        }
    }

    // The copies have done their work once the cells are written. Each cell reads the field itself again.
    internal void Rewrite(ref string main, Dictionary<string, string> children)
    {
        if (copies.Count == 0) return;
        main = Rewrite(main);
        foreach (string name in children.Keys.ToArray()) children[name] = Rewrite(children[name]);
    }

    private string Rewrite(string rdl)
    {
        if (!rdl.Contains(copyPrefix, StringComparison.Ordinal)) return rdl;
        var doc = XDocument.Parse(rdl, LoadOptions.PreserveWhitespace);
        var ns = doc.Root!.Name.Namespace;
        static string Name(XElement item) => (string?)item.Attribute("Name") ?? "";
        doc.Descendants().Where(e => e.Name == ns + "Field" && Name(e).StartsWith(copyPrefix, StringComparison.Ordinal)).Remove();
        var fields = doc.Descendants(ns + "Field").ToArray();
        var read = new Dictionary<string, string>();
        foreach (var text in doc.DescendantNodes().OfType<XText>().Where(t => t.Value.Contains(copyPrefix, StringComparison.Ordinal)).ToArray())
            text.Value = Regex.Replace(text.Value, $@"\bFields!({copyPrefix}\d+)\b", match =>
            {
                string name = match.Groups[1].Value;
                if (!read.TryGetValue(name, out string? field)) read.Add(name, field = Original(copies.Find(c => c.Name == name)));
                return field;
            });
        return doc.ToString(SaveOptions.DisableFormatting);

        string Original((string Name, ReportField Field, ReportDefinition Report) copy)
        {
            var field = copy.Field;
            if (field is ParameterField parameter) return "Parameters!" + RdlConverter.ParameterRdlName(parameter);
            if (field is not DatabaseField column)
            {
                string name = PrintFieldNames.Own(copy.Report, (field is FormulaField ? "@" : "#") + field.Name.TrimStart('@', '#')) ?? RdlConverter.SubreportRdlName("", field.Name);
                return "Fields!" + (fields.Select(Name).FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name);
            }
            string source = DataField(null, column);
            string stored = fields.Where(f => (string?)f.Element(ns + "DataField") == source).Select(Name).FirstOrDefault() ?? RdlConverter.SubreportRdlName("", column.ColumnName);
            // A report that converts nulls reads the column under another name.
            return "Fields!" + (fields.Where(f => ((string?)f.Element(ns + "Value"))?.StartsWith($"=IIf(Fields!{stored}.Value <> Nothing,", StringComparison.Ordinal) == true).Select(Name).FirstOrDefault() ?? stored);
        }
    }

    public void Dispose()
    {
        // A placement can be replaced twice.
        foreach (var (band, index, original) in Enumerable.Reverse(objects)) band.Objects[index] = original;
        foreach (var (report, alias) in aliases) report.Fields.Remove(alias);
        foreach (var (picture, name) in renamed) SetName(picture, name);
        foreach (var (field, text) in footers) field.FormulaText = text;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Name")]
    private static extern void SetName(ReportObject picture, string name);
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "QualifiedDataField")]
    private static extern string DataField(RdlConverter? _, DatabaseField field);

    internal static bool UsesVariables(FormulaField formula) =>
        Variable().IsMatch(FormulaEvaluationTime.WithoutLiterals(new ReportFormula(formula.FormulaText, formula.Syntax == FormulaSyntax.Basic)));
    // A declaration, outside the name of a field.
    [GeneratedRegex(@"(?:var\b|\b(?:dim|local|global|shared)\b)(?![^{}]*\})", RegexOptions.IgnoreCase)]
    private static partial Regex Variable();
}
