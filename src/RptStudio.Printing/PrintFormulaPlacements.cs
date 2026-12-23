using System.Globalization;
using System.Runtime.CompilerServices;
using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Fields;
using Majorsilence.Crystal.Model.Objects;
using RptStudio.Core;

namespace RptStudio.Printing;

// The converter builds a simple Details table by field name. Give each repeated column
// its own binding during conversion so its native bounds and Format Editor settings survive.
internal sealed class PrintFormulaPlacements : IDisposable
{
    private readonly List<(Section Band, int Index, FieldObject Original)> objects = [];
    private readonly List<(ReportDefinition Report, FormulaField Alias)> aliases = [];
    private readonly List<(ReportObject Picture, string Name)> renamed = [];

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

        if (formats == null) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var picture in report.Sections.SelectMany(s => s.Objects).OfType<ImageObject>().Where(p => p.Name.Length > 0))
            if (!names.Add(formats.PictureName(picture)))
            {
                renamed.Add((picture, picture.Name));
                SetName(picture, formats.PictureNames[picture] = "RptStudioPicture" + renamed.Count.ToString(CultureInfo.InvariantCulture));
            }

        // A field that is turned, placed or indented in one place needs a cell of its own in each of them.
        var looks = formats.Looks;
        foreach (var band in report.Sections.Where(s => s.Type == SectionType.Details))
            foreach (var group in band.Objects.Select((obj, index) => (Field: obj as FieldObject, Index: index)).Where(p => p.Field is { SummaryFunction: null })
                .GroupBy(p => p.Field!.FieldName.TrimStart('@', '#'), StringComparer.OrdinalIgnoreCase).Where(g => g.Skip(1).Any()).ToArray())
            {
                if (!group.Any(p => looks.Marks(p.Field!))) continue;
                foreach (var (placed, index) in group.OrderBy(p => p.Field!.Bounds.Left).Skip(1))
                {
                    var field = placed!;
                    if (Copy(field.FieldName) is not { } alias) continue;
                    report.Fields.Add(alias);
                    aliases.Add((report, alias));
                    objects.Add((band, index, field));
                    band.Objects[index] = new FieldObject
                    {
                        Name = field.Name, Bounds = field.Bounds, FieldName = "@" + alias.Name, Format = field.Format,
                        SuppressOverride = field.SuppressOverride, SuppressFormula = field.SuppressFormula
                    };
                }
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
                    PrintConditionalFormats.ObjectSuppressExpression(field, report) is { } expr)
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

        // The converter reads a bare name as the first database field with that column.
        FormulaField? Copy(string source)
        {
            if (source.Length < 2) return null;
            bool Named(string name) => name.TrimStart('@', '#', '?').Equals(source[1..], StringComparison.OrdinalIgnoreCase);
            var (type, dateOnly) = source[0] switch
            {
                '@' when report.Fields.OfType<FormulaField>().FirstOrDefault(f => Named(f.Name)) is { } formula => (formula.ResultType, formula.DateOnly),
                '#' when report.Fields.OfType<RunningTotalField>().FirstOrDefault(f => Named(f.Name)) is { } total => (total.DataType, false),
                '?' when report.Fields.OfType<ParameterField>().FirstOrDefault(f => Named(f.Name)) is { } parameter => (parameter.DataType, parameter.DateOnly),
                _ => ((string?)null, false)
            };
            if (type == null && report.Fields.OfType<DatabaseField>().FirstOrDefault(f => f.ColumnName.Equals(source, StringComparison.OrdinalIgnoreCase)) is { } column)
            {
                if (column.TableName.Length > 0) source = column.TableName + "." + column.ColumnName;
                (type, dateOnly) = (column.DataType, column.DateOnly);
            }
            return type == null ? null : new FormulaField { Name = NewName(), FormulaText = "{" + source + "}", ResultType = type, DateOnly = dateOnly };
        }
    }

    public void Dispose()
    {
        foreach (var (band, index, original) in objects) band.Objects[index] = original;
        foreach (var (report, alias) in aliases) report.Fields.Remove(alias);
        foreach (var (picture, name) in renamed) SetName(picture, name);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Name")]
    private static extern void SetName(ReportObject picture, string name);
}
