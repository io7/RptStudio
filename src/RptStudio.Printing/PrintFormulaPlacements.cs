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
        bool mayBeReferenced = formats?.WaitsForNamedFormula == true || layout.Formulas.Values.Any(f => f.Text.Contains("evaluateafter", StringComparison.OrdinalIgnoreCase));
        var positions = report.Sections.SelectMany((band, section) => band.Objects.Select((obj, index) => (obj, section, index)))
            .Where(p => p.obj is FieldObject { SummaryFunction: null } field && field.FieldName.StartsWith('@'))
            .Select(p => (Field: (FieldObject)p.obj, Section: p.section, Index: p.index));
        var taken = report.Fields.Select(f => f.Name.TrimStart('@', '?', '#')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 0;
        var layoutPlan = formats;
        foreach (var group in positions.GroupBy(p => p.Field.FieldName[1..], StringComparer.OrdinalIgnoreCase))
        {
            // A growing textbox can wrap its binding in a multiline expression. Keep its native placement identity.
            if (!group.Skip(1).Any() && !group.Any(p => p.Field.SuppressOverride == true || p.Field.Format.CanGrow && layoutPlan?.UsesObjectFlow(p.Field) == true) ||
                !layout.Formulas.TryGetValue(group.Key, out var source) || !mayBeReferenced && !PrintVariables.MayUsePrintState(source.Text)) continue;
            formats ??= new();
            var detailBands = new HashSet<int>();
            foreach (var (field, section, index) in group)
            {
                var band = report.Sections[section];
                bool hidden = field.SuppressOverride == true;
                formats.Target(field).FormulaField = new(group.Key, section, hidden);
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
    }

    public void Dispose()
    {
        foreach (var (band, index, original) in objects) band.Objects[index] = original;
        foreach (var (report, alias) in aliases) report.Fields.Remove(alias);
    }
}
