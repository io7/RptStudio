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

    internal void Mark(ReportDefinition report, ReportLayout layout, ref PrintConditionalFormats.Plan? formats)
    {
        // A tabular detail row has no data column for the native Record Number field.
        // Keep the placement identity so the printer can number the selected, sorted rows.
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
                    string name;
                    do { name = "RptStudioFormulaPlacement" + ++next; } while (!taken.Add(name));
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
    }

    public void Dispose()
    {
        foreach (var (band, index, original) in objects) band.Objects[index] = original;
        foreach (var (report, alias) in aliases) report.Fields.Remove(alias);
    }
}
