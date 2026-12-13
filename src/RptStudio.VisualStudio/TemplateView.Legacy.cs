using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private void ShowLegacyLayout(TemplateLegacyLayout layout)
    {
        string Count(int n, string label) => n + " " + label + (n == 1 ? "" : "s");
        var summary = new TextBlock
        {
            Text = layout.Problem ?? string.Join(" · ", Count(layout.Areas, "area"), Count(layout.Sections, "section"),
                Count(layout.Objects, "object")),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 0, 8, 8)
        };
        AutomationProperties.SetAutomationId(summary, "RptStudioLegacyLayout");
        paper.Children.Add(summary);
        if (layout.Problem != null || layout.SectionList is not { Length: > 0 } sections) return;
        var panel = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
        AutomationProperties.SetAutomationId(panel, "RptStudioLegacySections");
        panel.Children.Add(new TextBlock
        {
            Text = "Sections", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 4, 0, 4)
        });
        for (int i = 0; i < sections.Length; i++)
        {
            var section = sections[i];
            var parts = new List<string> { section.Id };
            if (section.Label is { Length: > 0 } label) parts.Add(label);
            parts.Add(section.Objects == 0 ? "Empty (0 objects)" : Count(section.Objects, "object"));
            if (section.HeightTwips is int height) parts.Add(height.ToString(CultureInfo.InvariantCulture) + " twips");
            var item = new TextBlock
            {
                Text = string.Join(" · ", parts),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 1)
            };
            AutomationProperties.SetAutomationId(item, "RptStudioLegacySection" + i.ToString(CultureInfo.InvariantCulture));
            panel.Children.Add(item);
        }
        paper.Children.Add(panel);
    }

    private void ShowLegacyFields(TemplateLegacyFields fields)
    {
        var panel = new StackPanel { Margin = new Thickness(8) };
        paper.Children.Add(panel);
        void Heading(string text) => panel.Children.Add(new TextBlock
        {
            Text = text, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 8, 0, 4)
        });
        Heading("Database fields");
        foreach (var field in fields.Database)
            panel.Children.Add(new TextBlock { Text = field.Source + " · " + field.Type, TextWrapping = TextWrapping.Wrap });
        Heading("Formulas");
        if (fields.Formulas == null || fields.Formulas.Length == 0)
        {
            panel.Children.Add(new TextBlock { Text = fields.Formulas == null
                ? "The formula records use an unsupported format." : "No stored formulas." });
            return;
        }
        for (int i = 0; i < fields.Formulas.Length; i++)
        {
            var formula = fields.Formulas[i];
            var source = new TextBox
            {
                Text = formula.Text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true, FontFamily = new FontFamily("Consolas"), MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AutomationProperties.SetName(source, "Formula source for @" + formula.Name);
            var expander = new Expander { Header = "@" + formula.Name + " · " + formula.Type, Content = source };
            string index = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            AutomationProperties.SetAutomationId(expander, "RptStudioLegacyFormula" + index);
            AutomationProperties.SetAutomationId(source, "RptStudioLegacySource" + index);
            panel.Children.Add(expander);
        }
    }
}
