using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Action<TemplateSubreportLinkChange> setSubreportLink;
    private readonly GroupBox linkPanel = new() { Header = "Change subreport link", Visibility = Visibility.Collapsed };
    private readonly ComboBox linkParameter = new(), linkSource = new();
    private readonly Button applyLink = new() { Content = "_Apply link", HorizontalAlignment = HorizontalAlignment.Left };

    private void BuildSubreportLinks(StackPanel inspector)
    {
        var fields = new StackPanel { Margin = new Thickness(4) };
        linkPanel.Content = fields;
        AddChoice("Child _parameter", linkParameter, "RptStudioLinkParameter");
        AddChoice("Parent _field", linkSource, "RptStudioLinkSource");
        AutomationProperties.SetAutomationId(applyLink, "RptStudioApplyLink");
        fields.Children.Add(applyLink);
        inspector.Children.Add(linkPanel);
        linkParameter.SelectionChanged += (_, _) =>
        {
            if (linkParameter.SelectedItem is not TemplateSubreportFieldLink link) return;
            linkSource.ItemsSource = current.SubreportLinkFields?.Where(f => f.Type == link.Type).Select(f => f.Source).ToArray();
            linkSource.SelectedItem = link.Source;
            // Reopening the edited model can keep the same selected string without raising SelectionChanged.
            applyLink.IsEnabled = false;
        };
        linkSource.SelectionChanged += (_, _) => applyLink.IsEnabled =
            linkParameter.SelectedItem is TemplateSubreportFieldLink link && linkSource.SelectedItem is string name && name != link.Source;
        applyLink.Click += (_, _) =>
        {
            if (readOnly || showingPreview || selected == null || linkParameter.SelectedItem is not TemplateSubreportFieldLink link ||
                linkSource.SelectedItem is not string source || source == link.Source) return;
            setSubreportLink(new() { Id = selected.Id, Parameter = link.Parameter, Source = source });
        };

        void AddChoice(string text, ComboBox choice, string id)
        {
            var label = new Label { Content = text, Target = choice };
            AutomationProperties.SetLabeledBy(choice, label);
            AutomationProperties.SetAutomationId(choice, id);
            fields.Children.Add(label);
            fields.Children.Add(choice);
        }
    }

    private void ShowSubreportLinks(TemplateObject? obj)
    {
        var links = obj?.SubreportLinks;
        bool editable = !readOnly && !showingPreview && links is { Length: > 0 };
        linkPanel.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        linkParameter.ItemsSource = editable ? links : null;
        if (editable) linkParameter.SelectedIndex = 0;
    }
}
