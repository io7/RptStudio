using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.Shell;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Action<TemplateNewGroup> insertGroup;
    private readonly Button newGroupTool = new();
    private readonly WrapPanel newGroupForm = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(4) };
    private readonly ComboBox newGroupField = new(), newGroupInterval = new(), newGroupOrder = new(), newGroupSum = new();

    private void BuildInsertGroup()
    {
        AutomationProperties.SetAutomationId(newGroupTool, "RptStudioToolGroup");
        newGroupTool.SetResourceReference(StyleProperty, VsResourceKeys.ThemedDialogButtonStyleKey);
        SetToolCaption(newGroupTool, "Insert _group…");
        newGroupTool.Margin = new Thickness(4, 0, 0, 4);
        toolbar.Children.Add(newGroupTool);
        newGroupTool.Click += (_, _) =>
        {
            selectTool.IsChecked = true;
            newGroupField.ItemsSource = current.GroupFields;
            newGroupField.SelectedIndex = -1;
            newGroupField.SelectedIndex = 0;
            newGroupOrder.SelectedIndex = 0;
            newGroupSum.ItemsSource = new[] { "None" }.Concat(current.GroupSumFields ?? Array.Empty<string>()).ToArray();
            newGroupSum.SelectedIndex = 0;
            newGroupSum.IsEnabled = newGroupSum.Items.Count > 1;
            newGroupForm.Visibility = Visibility.Visible;
            newGroupField.Focus();
        };
        newGroupOrder.ItemsSource = new[] { "Ascending", "Descending" };
        AddChoice("_Group by", newGroupField, "RptStudioNewGroupField");
        var calendar = AddChoice("Inter_val", newGroupInterval, "RptStudioNewGroupInterval");
        calendar.Visibility = Visibility.Collapsed;
        newGroupField.SelectionChanged += (_, _) =>
        {
            var choices = newGroupField.SelectedItem is string field && current.GroupFieldIntervals?.TryGetValue(field, out var found) == true
                ? found : null;
            newGroupInterval.ItemsSource = choices;
            newGroupInterval.SelectedIndex = choices == null ? -1 : 0;
            calendar.Visibility = choices == null ? Visibility.Collapsed : Visibility.Visible;
        };
        AddChoice("_Order", newGroupOrder, "RptStudioNewGroupOrder");
        AddChoice("_Sum", newGroupSum, "RptStudioNewGroupSum");

        var insert = new Button { Content = "_Insert", Margin = new Thickness(2) };
        AutomationProperties.SetAutomationId(insert, "RptStudioInsertGroup");
        insert.Click += (_, _) =>
        {
            if (newGroupField.SelectedItem is string field && newGroupOrder.SelectedItem is string order)
                insertGroup(new TemplateNewGroup { Scope = Selection.Scope, Field = field, Order = order,
                    Interval = calendar.Visibility == Visibility.Visible ? newGroupInterval.SelectedItem as string : null,
                    SumField = newGroupSum.SelectedIndex > 0 ? newGroupSum.SelectedItem as string : null });
        };
        newGroupForm.Children.Add(insert);
        var cancel = new Button { Content = "_Cancel", Margin = new Thickness(2) };
        AutomationProperties.SetAutomationId(cancel, "RptStudioCancelGroup");
        cancel.Click += (_, _) => CloseForm();
        newGroupForm.Children.Add(cancel);
        newGroupForm.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            CloseForm();
            e.Handled = true;
        };

        void CloseForm()
        {
            newGroupForm.Visibility = Visibility.Collapsed;
            newGroupTool.Focus();
        }

        StackPanel AddChoice(string text, ComboBox choice, string id)
        {
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2) };
            var label = new Label { Content = text, Target = choice };
            pair.Children.Add(label);
            choice.MinWidth = 88;
            choice.MaxWidth = 300;
            AutomationProperties.SetLabeledBy(choice, label);
            AutomationProperties.SetAutomationId(choice, id);
            pair.Children.Add(choice);
            newGroupForm.Children.Add(pair);
            return pair;
        }
    }

    private void UpdateToolbar(TemplateLayout layout)
    {
        bool canPlace = layout.Sections.Any(s => s.CanInsert);
        bool canGroup = layout.GroupFields is { Length: > 0 };
        // Both panels inherit the disabled state of the surface during a save.
        // Set their local states from the design so they re-enable together.
        toolbar.IsEnabled = placementOptions.IsEnabled = !readOnly && !showingPreview && (canPlace || canGroup);
        foreach (var button in toolbar.Children.OfType<RadioButton>())
            button.IsEnabled = button == selectTool || (canPlace && (button != fieldTool || layout.DatabaseFields.Length > 0 || layout.ReportFields is { Length: > 0 }));
        bool main = documents.SelectedItem is TemplateSubreport { Id.Length: 0 };
        subreportTool.IsEnabled = canPlace && main;
        subreportTool.ToolTip = main ? "Create a blank subreport or import a local Crystal report" : "Crystal subreports cannot contain another subreport";
        ToolTipService.SetShowOnDisabled(subreportTool, true);
        chartTool.IsEnabled = canPlace && main;
        chartTool.ToolTip = main ? ChartToolTip : "RptStudio prints charts in the main report only";
        ToolTipService.SetShowOnDisabled(chartTool, true);
        newGroupTool.IsEnabled = canGroup;
        newGroupTool.ToolTip = canGroup ? (layout.Groups.Length > 0 ? "Add a group inside the innermost group" :
            "Group by a database field or stored numeric formula") : "This report’s stored design does not support group insertion";
        ToolTipService.SetShowOnDisabled(newGroupTool, true);
        UpdateCrossTabTool(layout);
    }

    internal void FocusOutline()
    {
        if (tree.SelectedItem is not TreeViewItem node) return;
        FocusAfterDialog(node);
        node.BringIntoView();
    }
}
