using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly WrapPanel groupOptions = new();
    private readonly RadioButton ascending = new() { Content = "_Ascending", Margin = new Thickness(0, 4, 12, 4) };
    private readonly RadioButton descending = new() { Content = "_Descending", Margin = new Thickness(0, 4, 0, 4) };
    private readonly Stack<(string Scope, string Id, string Before, string After)> undoGroupOrders = new(), redoGroupOrders = new();
    private TemplateGroup? selectedGroup;

    private void BuildGroupInspector(StackPanel inspector)
    {
        groupOptions.Children.Add(new Label { Content = "Group order", Target = ascending });
        AutomationProperties.SetAutomationId(ascending, "RptStudioOrderAscending");
        AutomationProperties.SetAutomationId(descending, "RptStudioOrderDescending");
        ascending.Checked += (_, _) => ChooseGroupOrder("Ascending");
        descending.Checked += (_, _) => ChooseGroupOrder("Descending");
        groupOptions.Children.Add(ascending);
        groupOptions.Children.Add(descending);
        inspector.Children.Add(groupOptions);
    }

    private void ShowGroup(TemplateGroup? group)
    {
        groupOptions.Visibility = group == null ? Visibility.Collapsed : Visibility.Visible;
        if (group == null) return;
        description.Text = "Group by " + group.Field;
        if (!group.CanEditOrder)
        {
            groupOptions.Visibility = Visibility.Collapsed;
            string order = group.Order switch { "Formula" => "Determined by formula", "OriginalOrder" => "Original order", _ => group.Order };
            description.Text += "\nGroup order (read-only): " + order;
            return;
        }
        string activeOrder = GroupOrder(group);
        ascending.IsChecked = activeOrder == "Ascending";
        descending.IsChecked = activeOrder == "Descending";
        groupOptions.IsEnabled = !readOnly && !showingPreview;
    }

    private string GroupOrder(TemplateGroup group) =>
        edits.GroupOrders.TryGetValue(group.Id, out var order) ? order : group.Order;

    private bool CanChangeGroupOrder => selectedGroup?.CanEditOrder == true && !readOnly && !showingPreview
        && IsEnabled && ReferenceEquals(Content, designSurface);

    private void ChooseGroupOrder(string order)
    {
        if (updating || !CanChangeGroupOrder || selectedGroup is not { } group) return;
        string before = GroupOrder(group);
        if (before == order || !SetGroupOrder(group, order)) return;
        var scope = (TemplateSubreport)documents.SelectedItem;
        undoGroupOrders.Push((scope.Id, group.Id, before, order));
        redoGroupOrders.Clear();
    }

    private void ClearGroupHistory()
    {
        undoGroupOrders.Clear();
        redoGroupOrders.Clear();
    }

    // Navigating the design preserves undo. A text box owns undo while it has focus.
    // Edits outside this history start a new undo boundary.
    internal bool CanStepGroupOrder(bool redo) => !readOnly && !showingPreview &&
        IsEnabled && Keyboard.FocusedElement is not TextBoxBase && ReferenceEquals(Content, designSurface) && (redo ? redoGroupOrders : undoGroupOrders).Count > 0;

    internal void StepGroupOrder(bool redo)
    {
        if (!CanStepGroupOrder(redo)) return;
        var from = redo ? redoGroupOrders : undoGroupOrders;
        var to = redo ? undoGroupOrders : redoGroupOrders;
        var edit = from.Peek();
        var scope = documents.Items.Cast<TemplateSubreport>().First(d => d.Id == edit.Scope);
        documents.SelectedItem = scope;
        var node = tree.Items.OfType<TreeViewItem>().First(n => n.Tag is TemplateGroup group && group.Id == edit.Id);
        node.IsSelected = true;
        node.BringIntoView();
        if (!SetGroupOrder((TemplateGroup)node.Tag, redo ? edit.After : edit.Before)) return;
        to.Push(from.Pop());
    }

    private bool SetGroupOrder(TemplateGroup group, string order)
    {
        bool wasDirty = IsDirty;
        if (!wasDirty && order != group.Order && !canEdit())
        {
            Select(null, group);
            return false;
        }
        if (group.Order == order) edits.GroupOrders.Remove(group.Id);
        else edits.GroupOrders[group.Id] = order;
        Select(null, group);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
        return true;
    }
}
