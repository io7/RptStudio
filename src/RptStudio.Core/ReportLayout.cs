using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;
using Majorsilence.Crystal.Model.Fields;

namespace RptStudio.Core;

public sealed record LayoutObject(string Name, string Kind, string Text, bool Editable,
    ObjectBounds Bounds, string? FontName, double? FontSize, bool Bold, bool Italic,
    bool Underline, string? Color, string? Background, string Alignment)
{
    public string Id { get; init; } = "";
    public string? GridId { get; init; }
    public bool CanSetBounds { get; init; }
    public string? BindingType { get; init; }
    public string? Binding { get; init; }
    public string? SubreportId { get; init; }
    public string? Detail { get; init; }
    public CrossTabDefinition? CrossTab { get; init; }
    public LayoutStroke? Stroke { get; init; }
}

public sealed record LayoutStroke(string? Color, int Twips, bool Rising, int? EndSection, int EndBottom);
public sealed record LayoutSection(string Name, int HeightTwips, bool Suppressed, IReadOnlyList<LayoutObject> Objects);
public sealed record LayoutBinding(string Source, string Type);
public sealed record LayoutSubreport(string Id, string Name, ReportLayout Layout);

public sealed record ReportLayout(int WidthTwips, IReadOnlyList<LayoutSection> Sections)
{
    public IReadOnlyList<LayoutBinding> Bindings { get; init; } = [];
    public IReadOnlyList<LayoutSubreport> Subreports { get; init; } = [];

    internal static ReportLayout From(ReportDefinition report, ReportDefinitionPart part)
    {
        var sections = report.Sections.OrderBy(section => section.Type switch
        {
            SectionType.ReportFooter => 5, SectionType.PageFooter => 6, _ => (int)section.Type
        }).ThenBy(section => section.Type == SectionType.GroupFooter ? -section.GroupLevel : section.GroupLevel).ToArray();
        var available = part.Controls.Where(c => c.GridId is null).ToLookup(c => (c.Section, c.Kind, c.Bounds));
        var fileOrder = report.Sections.Select((s, i) => (s, i)).ToDictionary(p => p.s, p => p.i);
        var fields = report.Fields.OfType<DatabaseField>().Where(f => !string.IsNullOrEmpty(f.TableName) && !string.IsNullOrEmpty(f.DataType))
            .ToLookup(f => f.TableName + "." + f.ColumnName, StringComparer.OrdinalIgnoreCase);
        var bindingTypes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in part.Controls.Where(c => c.BindingTailAt >= 0))
        {
            if (fields[c.Reference!].DistinctBy(f => (f.DataType, f.DateOnly, f.TimeOnly, f.Currency)).Count() != 1) continue;
            var f = fields[c.Reference!].First();
            bindingTypes[c.Reference!] = f.DateOnly ? "Date" : f.TimeOnly ? "Time" : f.Currency ? "Currency" : f.DataType;
        }
        var used = new HashSet<ControlRecord>();
        var children = new Dictionary<int, LayoutSubreport>();
        var gridCells = part.Controls.Where(c => c.GridId is not null).ToLookup(c => c.GridId);

        IEnumerable<LayoutObject> Describe(ReportObject obj, int sectionIndex)
        {
            var (kind, text) = obj switch
            {
                TextObject t => ("Text", t.Text), FieldObject f => ("Field", "{" + f.FieldName + "}"),
                LineObject => ("Line", ""), BoxObject => ("Box", ""), SubreportObject s => ("Subreport", s.SubreportName),
                ImageObject => ("Image", obj.Name), ChartObject => ("Chart", obj.Name),
                CrossTabObject => ("Cross-tab", obj.Name), _ => ("Object", obj.Name)
            };
            var candidates = available[(sectionIndex, kind, obj.Bounds)].AsEnumerable();
            if (obj is TextObject) candidates = candidates.Concat(available[(sectionIndex, "Field heading", obj.Bounds)]);
            var control = candidates.FirstOrDefault(c => !used.Contains(c) && c.Name == obj.Name)
                ?? candidates.FirstOrDefault(c => !used.Contains(c) && (obj.Name.Length == 0 || c.Name.Length == 0));
            if (control is not null) used.Add(control);
            var display = Make(control, obj.Name, kind, text, obj.Bounds, obj.Format);
            if (control is { BindingTailAt: >= 0, Reference: { } source } && bindingTypes.TryGetValue(source, out var type))
                display = display with { BindingType = type };
            if (obj is ShapeObject shape)
            {
                int tail = Array.IndexOf(sections, shape.EndSection);
                display = display with { Stroke = new(obj.Format.BorderColor, obj.Format.BorderWidthTwips,
                    control?.Rising ?? false, tail < 0 ? null : tail, shape.EndBottomTwips) };
            }
            if (obj is SubreportObject sub)
            {
                string name = sub.ReportName.Length > 0 ? sub.ReportName : sub.SubreportName;
                display = display with { Text = name, Detail = string.Join("\n", sub.Links.Select(p => p.Value + " → " + p.Key)) };
                if (sub.Report is not null && part.Children.TryGetValue(sub.SubdocumentIndex, out var child))
                {
                    if (!children.ContainsKey(sub.SubdocumentIndex))
                        children.Add(sub.SubdocumentIndex, new(child.Scope, name, From(sub.Report, child)));
                    display = display with { SubreportId = child.Scope };
                }
                else display = display with { Detail = "The embedded design is unavailable." };
            }
            if (obj is CrossTabObject grid && control is not null)
            {
                var cells = gridCells[control.Id].ToArray();
                var definition = CrossTabDefinition.Read(part.Records, control, grid, cells);
                yield return display with { CrossTab = definition, Text = "", Detail = definition.Description };
                foreach (var cell in cells)
                {
                    string value = cell.Kind == "Text" ? cell.Display : cell.Reference ?? "";
                    yield return Make(cell, "", cell.Kind, value, cell.Bounds, cell.CellFormat(part.Records));
                }
            }
            else yield return display;
        }

        var bands = sections.Select(section => new LayoutSection(section.Type switch
        {
            SectionType.ReportHeader => "Report header", SectionType.PageHeader => "Page header",
            SectionType.GroupHeader => $"Group header {section.GroupLevel}", SectionType.GroupFooter => $"Group footer {section.GroupLevel}",
            SectionType.ReportFooter => "Report footer", SectionType.PageFooter => "Page footer", _ => section.Type.ToString()
        }, section.HeightTwips, section.Suppress, section.Objects.SelectMany(obj => Describe(obj, fileOrder[section])).ToArray())).ToArray();
        var page = report.Page;
        return new(page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips, bands) { Subreports = children.Values.ToArray(),
            Bindings = bindingTypes.Select(b => new LayoutBinding(b.Key, b.Value)).ToArray() };
    }

    private static LayoutObject Make(ControlRecord? c, string name, string kind, string text, ObjectBounds bounds, ObjectFormat f) =>
        new(c?.Name ?? name, c?.Kind ?? kind, text, c?.Label is { } run && run.Text == text,
            bounds, f.FontName, f.FontSize, f.Bold, f.Italic, f.Underline, f.ForeColor, f.BackColor, f.HAlign.ToString())
        {
            Id = c?.Id ?? "", GridId = c?.GridId, Binding = c?.Reference,
            CanSetBounds = c is not null && c.Kind != "Cross-tab" && c.GridId is null
        };
}
