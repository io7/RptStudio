using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Func<string, string, Task<TemplateRow>> previewRow;
    private readonly TextBox rowInput = new() { Text = "{}", MaxLength = 256 * 1024, AcceptsReturn = true,
        MinLines = 2, MaxLines = 5, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBlock rowMessage = new() { MaxHeight = 70, TextWrapping = TextWrapping.Wrap };

    private Expander BuildRowPreview()
    {
        var panel = new StackPanel { Margin = new Thickness(4) };
        panel.Children.Add(new Label { Content = "JSON row", Target = rowInput });
        AutomationProperties.SetName(rowInput, "JSON row");
        AutomationProperties.SetAutomationId(rowInput, "RptStudioRowInput");
        panel.Children.Add(rowInput);
        var buttons = new WrapPanel();
        var run = new Button { Content = "Calculate row" };
        var design = new Button { Content = "Return to design" };
        var expander = DesignerExpander("Preview a row…");
        expander.Content = panel;
        AutomationProperties.SetAutomationId(expander, "RptStudioRowPreview");
        AutomationProperties.SetAutomationId(run, "RptStudioCalculateRow");
        int revision = 0;
        async Task CalculateAsync()
        {
            int request = ++revision;
            var document = (TemplateSubreport)documents.SelectedItem;
            run.IsEnabled = false;
            try
            {
                var result = await previewRow(document.Id, rowInput.Text);
                if (request != revision || !ReferenceEquals(documents.SelectedItem, document)) return;
                Render(current, selected, result);
                rowMessage.Text = result.Diagnostics.Length == 0 ? "Row preview" : string.Join("\n", result.Diagnostics);
            }
            catch (Exception ex) { if (request == revision) rowMessage.Text = ex.Message; }
            finally { run.IsEnabled = true; }
        }
        run.Click += (_, _) => _ = CalculateAsync();
        expander.Collapsed += (_, _) => { revision++; Render(current, selected); };
        design.Click += (_, _) => expander.IsExpanded = false;
        buttons.Children.Add(run); buttons.Children.Add(design); panel.Children.Add(buttons);
        UseDesignerTextColor(rowMessage);
        panel.Children.Add(rowMessage);
        return expander;
    }
}
