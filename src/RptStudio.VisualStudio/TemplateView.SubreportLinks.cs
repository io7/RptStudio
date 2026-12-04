using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Action<TemplateSubreportLinkChange> setSubreportLink;
    private readonly GroupBox linkPanel = new() { Header = "Subreport links", Visibility = Visibility.Collapsed };
    private readonly ComboBox linkParameter = new(), linkSource = new();
    private readonly Button applyLink = new() { Content = "_Apply link", HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button removeLink = new() { Content = "_Remove link", Margin = new Thickness(6, 0, 0, 0) };
    private (string? Placement, string? Parameter) lastLinkParameter;

    private void BuildSubreportLinks(StackPanel inspector)
    {
        var fields = new StackPanel { Margin = new Thickness(4) };
        linkPanel.Content = fields;
        AddChoice("Child _parameter", linkParameter, "RptStudioLinkParameter");
        AddChoice("Parent _source", linkSource, "RptStudioLinkSource");
        AutomationProperties.SetAutomationId(applyLink, "RptStudioApplyLink");
        AutomationProperties.SetAutomationId(removeLink, "RptStudioRemoveLink");
        var buttons = new WrapPanel();
        buttons.Children.Add(applyLink);
        buttons.Children.Add(removeLink);
        fields.Children.Add(buttons);
        inspector.Children.Add(linkPanel);
        linkParameter.SelectionChanged += (_, _) =>
        {
            if (linkParameter.SelectedItem is not TemplateSubreportFieldLink link) return;
            lastLinkParameter = (selected?.Id, link.Parameter);
            linkSource.ItemsSource = current.SubreportLinkFields?.Where(f => (link.Source == null ? f.ParameterType : f.Type) == link.Type)
                .Select(f => f.Source).ToArray();
            linkSource.SelectedItem = link.Source;
            applyLink.Content = link.Source == null ? "_Add link" : "_Apply link";
            // Reopening the edited model can keep the same selected string without raising SelectionChanged.
            applyLink.IsEnabled = false;
            removeLink.Visibility = link.CanRemove ? Visibility.Visible : Visibility.Collapsed;
        };
        linkSource.SelectionChanged += (_, _) => applyLink.IsEnabled =
            linkParameter.SelectedItem is TemplateSubreportFieldLink link && linkSource.SelectedItem is string name && name != link.Source;
        applyLink.Click += (_, _) =>
        {
            if (readOnly || showingPreview || selected == null || linkParameter.SelectedItem is not TemplateSubreportFieldLink link ||
                linkSource.SelectedItem is not string source || source == link.Source) return;
            setSubreportLink(new() { Id = selected.Id, Parameter = link.Parameter, Source = source, Action = link.Source == null ? "Add" : "Change" });
        };
        removeLink.Click += (_, _) =>
        {
            if (!readOnly && !showingPreview && selected != null && linkParameter.SelectedItem is TemplateSubreportFieldLink { CanRemove: true } link)
                setSubreportLink(new() { Id = selected.Id, Parameter = link.Parameter, Action = "Remove" });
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
        var links = (obj?.SubreportLinks ?? Array.Empty<TemplateSubreportFieldLink>())
            .Concat(obj?.SubreportLinkParameters ?? Array.Empty<TemplateSubreportFieldLink>()).ToArray();
        bool editable = !readOnly && !showingPreview && links.Length > 0;
        string? previous = lastLinkParameter.Placement == obj?.Id ? lastLinkParameter.Parameter : null;
        linkPanel.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        linkParameter.ItemsSource = editable ? links : null;
        if (editable) linkParameter.SelectedItem = links.FirstOrDefault(link => link.Parameter == previous) ?? links[0];
    }
}
