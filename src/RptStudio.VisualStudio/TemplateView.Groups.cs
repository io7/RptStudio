using System;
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
    private readonly Stack<(Func<bool> Undo, Func<bool> Redo)> undoGroups = new(), redoGroups = new();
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
        string scope = Selection.Scope, id = group.Id;
        RecordGroupEdit(() => RestoreGroupOrder(scope, id, before), () => RestoreGroupOrder(scope, id, order));
    }

    internal void RecordGroupEdit(Func<bool> undo, Func<bool> redo)
    {
        undoGroups.Push((undo, redo));
        redoGroups.Clear();
    }

    private void ClearGroupHistory()
    {
        undoGroups.Clear();
        redoGroups.Clear();
    }

    // Navigating the design preserves undo. A text box owns undo while it has focus.
    // Edits outside this history start a new undo boundary.
    internal bool CanStepGroupEdit(bool redo) => !readOnly && !showingPreview &&
        IsEnabled && Keyboard.FocusedElement is not TextBoxBase && ReferenceEquals(Content, designSurface) && (redo ? redoGroups : undoGroups).Count > 0;

    internal void StepGroupEdit(bool redo)
    {
        if (!CanStepGroupEdit(redo)) return;
        var from = redo ? redoGroups : undoGroups;
        var to = redo ? undoGroups : redoGroups;
        var edit = from.Peek();
        if (redo ? edit.Redo() : edit.Undo()) to.Push(from.Pop());
    }

    private bool RestoreGroupOrder(string scopeId, string groupId, string order)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().First(d => d.Id == scopeId);
        documents.SelectedItem = scope;
        var node = tree.Items.OfType<TreeViewItem>().First(n => n.Tag is TemplateGroup group && group.Id == groupId);
        node.IsSelected = true;
        node.BringIntoView();
        return SetGroupOrder((TemplateGroup)node.Tag, order);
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
