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
    private int rowPreviewRevision;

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
        rowInput.TextChanged += (_, _) =>
        {
            rowPreviewRevision++;
            rowMessage.Text = "";
            if (showingPreview && !updating) Render(current, selected);
        };
        async Task CalculateAsync()
        {
            int request = ++rowPreviewRevision;
            var document = (TemplateSubreport)documents.SelectedItem;
            bool IsCurrent() => request == rowPreviewRevision && ReferenceEquals(documents.SelectedItem, document);
            run.IsEnabled = false;
            try
            {
                var result = await previewRow(document.Id, rowInput.Text);
                if (!IsCurrent()) return;
                Render(current, selected, result);
                rowMessage.Text = result.Diagnostics.Length == 0 ? "Row preview" : string.Join("\n", result.Diagnostics);
            }
            catch (Exception ex) { if (IsCurrent()) rowMessage.Text = ex.Message; }
            finally { run.IsEnabled = true; }
        }
        run.Click += (_, _) => _ = CalculateAsync();
        expander.Collapsed += (_, _) => Render(current, selected);
        design.Click += (_, _) => expander.IsExpanded = false;
        buttons.Children.Add(run); buttons.Children.Add(design); panel.Children.Add(buttons);
        UseDesignerTextColor(rowMessage);
        panel.Children.Add(rowMessage);
        return expander;
    }
}
