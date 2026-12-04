using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Func<string, string, Task<string>> checkSuppress;
    private readonly StackPanel suppressPanel = new() { Margin = new Thickness(0, 6, 0, 4), Visibility = Visibility.Collapsed };
    private readonly Label suppressCaption = new() { Padding = new Thickness(0, 0, 0, 2) };
    private readonly TextBox suppressFormula = new() { AcceptsReturn = true, MaxLength = 65534, MinLines = 2, MaxLines = 4,
        MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly Button applySuppress = new() { Content = "Apply suppress formula", Margin = new Thickness(0, 4, 6, 0) };
    private readonly Button revertSuppress = new() { Content = "Revert formula", Margin = new Thickness(0, 4, 0, 0) };
    private readonly TextBlock suppressError = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };

    private void BuildSuppressInspector(Panel inspector)
    {
        suppressCaption.Target = suppressFormula;
        AutomationProperties.SetName(suppressFormula, "Suppress formula");
        AutomationProperties.SetAutomationId(suppressFormula, "RptStudioSuppressFormula");
        AutomationProperties.SetAutomationId(applySuppress, "RptStudioApplySuppress");
        AutomationProperties.SetAutomationId(revertSuppress, "RptStudioRevertSuppress");
        AutomationProperties.SetAutomationId(suppressError, "RptStudioSuppressError");
        applySuppress.Click += (_, _) => _ = ApplySuppressAsync();
        revertSuppress.Click += (_, _) => RevertSuppress();
        var actions = new WrapPanel();
        actions.Children.Add(applySuppress);
        actions.Children.Add(revertSuppress);
        suppressPanel.Children.Add(suppressCaption);
        suppressPanel.Children.Add(suppressFormula);
        suppressPanel.Children.Add(actions);
        UseDesignerTextColor(suppressError);
        suppressPanel.Children.Add(suppressError);
        inspector.Children.Add(suppressPanel);
    }

    private string? ActiveSuppressFormula(TemplateObject? obj) =>
        obj == null ? null : edits.SuppressFormulas.TryGetValue(obj.Id, out var changed) ? changed : obj.SuppressFormula;

    private void ShowSuppress(TemplateObject? obj)
    {
        suppressPanel.Visibility = obj?.SuppressSyntax == null ? Visibility.Collapsed : Visibility.Visible;
        suppressError.Text = "";
        if (obj?.SuppressSyntax == null) return;
        suppressCaption.Content = "Suppress formula (" + obj.SuppressSyntax + ")";
        suppressFormula.Text = ActiveSuppressFormula(obj) ?? "";
        suppressFormula.IsReadOnly = readOnly;
        applySuppress.IsEnabled = !readOnly;
        revertSuppress.IsEnabled = !readOnly && edits.SuppressFormulas.ContainsKey(obj.Id);
    }

    private void RevertSuppress()
    {
        if (readOnly || selected?.SuppressSyntax == null) return;
        var obj = selected;
        suppressError.Text = "";
        suppressFormula.Text = obj.SuppressFormula ?? "";
        if (!edits.SuppressFormulas.ContainsKey(obj.Id)) return;
        bool wasDirty = IsDirty;
        ClearGroupHistory();
        edits.SuppressFormulas.Remove(obj.Id);
        Select(obj);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
    }

    private async Task ApplySuppressAsync()
    {
        if (readOnly || selected?.SuppressSyntax == null) return;
        var obj = selected;
        string candidate = suppressFormula.Text;
        applySuppress.IsEnabled = false;
        suppressError.Text = "";
        try
        {
            string normalized = await checkSuppress(obj.Id, candidate);
            if (!ReferenceEquals(obj, selected)) return;
            string currentFormula = ActiveSuppressFormula(obj) ?? "";
            if (normalized == currentFormula)
            {
                suppressFormula.Text = normalized;
                revertSuppress.IsEnabled = !readOnly && edits.SuppressFormulas.ContainsKey(obj.Id);
                return;
            }
            bool original = normalized == obj.SuppressFormula, dirty = IsDirty;
            if (!dirty && !original && !canEdit()) { Select(obj); return; }
            ClearGroupHistory();
            if (original) edits.SuppressFormulas.Remove(obj.Id); else edits.SuppressFormulas[obj.Id] = normalized;
            Select(obj);
            if (dirty != IsDirty) dirtyChanged(IsDirty);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(obj, selected)) suppressError.Text = ex.Message;
        }
        finally
        {
            applySuppress.IsEnabled = !readOnly;
        }
    }
}
