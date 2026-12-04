using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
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
