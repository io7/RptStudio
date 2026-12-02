using Majorsilence.Crystal.Model;
using Majorsilence.Crystal.Model.Objects;

namespace RptStudio.Core;

public sealed record LayoutObject(string Name, string Kind, string Text, bool Editable,
    ObjectBounds Bounds, string? FontName, double? FontSize, bool Bold, bool Italic,
    bool Underline, string? Color, string? Background, string Alignment);

public sealed record LayoutSection(string Name, int HeightTwips, bool Suppressed, IReadOnlyList<LayoutObject> Objects);

public sealed record ReportLayout(int WidthTwips, IReadOnlyList<LayoutSection> Sections)
{
    internal static ReportLayout From(ReportDefinition report, Dictionary<string, TextRecord> records)
    {
        var sections = report.Sections.OrderBy(section => section.Type switch
        {
            SectionType.ReportFooter => 5,
            SectionType.PageFooter => 6,
            _ => (int)section.Type
        }).ThenBy(section => section.Type == SectionType.GroupFooter ? -section.GroupLevel : section.GroupLevel);

        LayoutObject Describe(ReportObject obj)
        {
            var (kind, text) = obj switch
            {
                TextObject t => ("Text", t.Text),
                FieldObject field => ("Field", "{" + field.FieldName + "}"),
                LineObject => ("Line", ""),
                BoxObject => ("Box", ""),
                SubreportObject => ("Subreport", obj.Name),
                ImageObject => ("Image", obj.Name),
                ChartObject => ("Chart", obj.Name),
                CrossTabObject => ("Cross-tab", obj.Name),
                _ => ("Object", obj.Name)
            };
            bool editable = obj is TextObject && records.TryGetValue(obj.Name, out var record) && record.Text == text;
            var format = obj.Format;
            return new(obj.Name, kind, text, editable, obj.Bounds, format.FontName, format.FontSize,
                format.Bold, format.Italic, format.Underline, format.ForeColor, format.BackColor, format.HAlign.ToString());
        }

        var bands = sections.Select(section => new LayoutSection(section.Type switch
        {
            SectionType.ReportHeader => "Report header",
            SectionType.PageHeader => "Page header",
            SectionType.GroupHeader => $"Group header {section.GroupLevel}",
            SectionType.GroupFooter => $"Group footer {section.GroupLevel}",
            SectionType.ReportFooter => "Report footer",
            SectionType.PageFooter => "Page footer",
            _ => section.Type.ToString()
        }, section.HeightTwips, section.Suppress, section.Objects.Select(Describe).ToArray())).ToArray();
        var page = report.Page;
        return new(page.WidthTwips - page.LeftMarginTwips - page.RightMarginTwips, bands);
    }
}
