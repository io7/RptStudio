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
    private enum GroupSetting { Order, Interval }
    private readonly WrapPanel groupOptions = new(), intervalOptions = new();
    private readonly ComboBox calendarInterval = new();
    private readonly WrapPanel summaryOptions = new();
    private readonly ComboBox summaryFunction = new(), summaryField = new();
    private readonly Action<TemplateGroupSummary> insertSummary;
    private readonly RadioButton ascending = new() { Content = "_Ascending", Margin = new Thickness(0, 4, 12, 4) };
    private readonly RadioButton descending = new() { Content = "_Descending", Margin = new Thickness(0, 4, 0, 4) };
    private readonly Stack<(Func<bool> Undo, Func<bool> Redo)> undoGroups = new(), redoGroups = new();
    private TemplateGroup? selectedGroup;

    private void BuildGroupInspector(StackPanel inspector)
    {
        groupOptions.Children.Add(new Label { Content = "Group order", Target = ascending });
        AutomationProperties.SetAutomationId(ascending, "RptStudioOrderAscending");
        AutomationProperties.SetAutomationId(descending, "RptStudioOrderDescending");
        ascending.Checked += (_, _) => ChooseGroupSetting(GroupSetting.Order, "Ascending");
        descending.Checked += (_, _) => ChooseGroupSetting(GroupSetting.Order, "Descending");
        groupOptions.Children.Add(ascending);
        groupOptions.Children.Add(descending);
        inspector.Children.Add(groupOptions);
        intervalOptions.Children.Add(new Label { Content = "Calendar interval", Target = calendarInterval });
        AutomationProperties.SetAutomationId(calendarInterval, "RptStudioGroupInterval");
        calendarInterval.SelectionChanged += (_, _) =>
        {
            if (calendarInterval.SelectedItem is string value) ChooseGroupSetting(GroupSetting.Interval, value);
        };
        intervalOptions.Children.Add(calendarInterval);
        inspector.Children.Add(intervalOptions);
        AddSummaryChoice("Summary function", summaryFunction, "RptStudioSummaryFunction");
        AddSummaryChoice("Summary field", summaryField, "RptStudioSummaryField");
        summaryFunction.SelectionChanged += (_, _) => UpdateSummaryFields();
        var add = new Button { Content = "Add summary" };
        AutomationProperties.SetAutomationId(add, "RptStudioAddSummary");
        add.Click += (_, _) =>
        {
            if (selectedGroup is { CanAddSummary: true } group && !readOnly && !showingPreview &&
                summaryFunction.SelectedItem is TemplateSummaryFunction function && summaryField.SelectedItem is string field)
                insertSummary(new TemplateGroupSummary { GroupId = group.Id, Field = field, Function = function.Name });
        };
        summaryOptions.Children.Add(add);
        inspector.Children.Add(summaryOptions);

        void AddSummaryChoice(string text, ComboBox choice, string id)
        {
            var label = new Label { Content = text, Target = choice };
            AutomationProperties.SetLabeledBy(choice, label);
            AutomationProperties.SetAutomationId(choice, id);
            choice.MaxWidth = 300;
            summaryOptions.Children.Add(label);
            summaryOptions.Children.Add(choice);
        }
    }

    private void UpdateSummaryFields()
    {
        if (summaryFunction.SelectedItem is not TemplateSummaryFunction function) return;
        var previous = summaryField.SelectedItem as string;
        var fields = current.SummarySources.Where(f => f.Numeric || !function.NumericOnly).Select(f => f.Source).ToArray();
        summaryField.ItemsSource = fields;
        summaryField.SelectedIndex = Math.Max(0, Array.IndexOf(fields, previous));
    }

    private void ShowGroup(TemplateGroup? group)
    {
        groupOptions.Visibility = group == null ? Visibility.Collapsed : Visibility.Visible;
        summaryOptions.Visibility = group?.CanAddSummary == true ? Visibility.Visible : Visibility.Collapsed;
        if (group?.CanAddSummary == true)
        {
            summaryOptions.IsEnabled = !readOnly && !showingPreview;
            summaryFunction.ItemsSource = current.SummaryFunctions;
            summaryFunction.SelectedIndex = 0;
        }
        intervalOptions.Visibility = group?.CanEditInterval == true ? Visibility.Visible : Visibility.Collapsed;
        if (group == null) return;
        description.Text = "Group by " + group.Field;
        if (group.CanEditInterval)
        {
            calendarInterval.ItemsSource = current.GroupDateIntervals;
            calendarInterval.SelectedItem = GroupValue(group, GroupSetting.Interval);
            intervalOptions.IsEnabled = !readOnly && !showingPreview;
        }
        else if (group.Interval != null) description.Text += "\nInterval · " + group.Interval;
        if (!group.CanEditOrder)
        {
            groupOptions.Visibility = Visibility.Collapsed;
            string order = group.Order switch { "Formula" => "Determined by formula", "OriginalOrder" => "Original order", _ => group.Order };
            description.Text += "\nGroup order (read-only): " + order;
            return;
        }
        string activeOrder = GroupValue(group, GroupSetting.Order);
        ascending.IsChecked = activeOrder == "Ascending";
        descending.IsChecked = activeOrder == "Descending";
        groupOptions.IsEnabled = !readOnly && !showingPreview;
    }

    private Dictionary<string, string> GroupEdits(GroupSetting setting) =>
        setting == GroupSetting.Order ? edits.GroupOrders : edits.GroupIntervals;

    private static string StoredGroupValue(TemplateGroup group, GroupSetting setting) =>
        setting == GroupSetting.Order ? group.Order : group.Interval!;

    private string GroupValue(TemplateGroup group, GroupSetting setting) =>
        GroupEdits(setting).TryGetValue(group.Id, out var value) ? value : StoredGroupValue(group, setting);

    private void ChooseGroupSetting(GroupSetting setting, string value)
    {
        if (updating || readOnly || showingPreview || !IsEnabled || !ReferenceEquals(Content, designSurface) || selectedGroup is not { } group) return;
        if (!(setting == GroupSetting.Order ? group.CanEditOrder : group.CanEditInterval)) return;
        string before = GroupValue(group, setting);
        if (before == value || !SetGroupValue(group, setting, value)) return;
        string scope = Selection.Scope, id = group.Id;
        RecordGroupEdit(() => RestoreGroupValue(scope, id, setting, before), () => RestoreGroupValue(scope, id, setting, value));
    }

    internal void RecordGroupEdit(Func<bool> undo, Func<bool> redo)
    {
        // A caption change that is still open happened before this edit, so it goes in first.
        SealCaptionSession();
        PushHistory(undo, redo);
    }

    private void PushHistory(Func<bool> undo, Func<bool> redo)
    {
        undoGroups.Push((undo, redo));
        redoGroups.Clear();
    }

    private void ClearGroupHistory()
    {
        undoGroups.Clear();
        redoGroups.Clear();
        captionSession = null;
    }

    // Navigating the design preserves undo. A text box owns undo while it has focus.
    // Edits outside this history start a new undo boundary. A caption change that is not yet
    // in the history can be undone, and it makes the redo steps out of date.
    internal bool CanStepGroupEdit(bool redo) => !readOnly && !showingPreview &&
        IsEnabled && Keyboard.FocusedElement is not TextBoxBase && ReferenceEquals(Content, designSurface) &&
        (redo ? redoGroups.Count > 0 && !CaptionChanged : undoGroups.Count > 0 || CaptionChanged);

    internal void StepGroupEdit(bool redo)
    {
        if (!CanStepGroupEdit(redo)) return;
        // An open Edit Text Object box or sidebar caption change is one step. Close it first.
        CommitTextEdit();
        if (!CanStepGroupEdit(redo)) return;
        var from = redo ? redoGroups : undoGroups;
        var to = redo ? undoGroups : redoGroups;
        var edit = from.Peek();
        historyTargetMissing = false;
        bool done = redo ? edit.Redo() : edit.Undo();
        if (historyTargetMissing)
        {
            // The step's object is not in the design any more. Keeping the step would block every
            // earlier one, so the history starts again from the current design.
            ClearGroupHistory();
            description.Text = "Undo history was reset because an object of the next step is no longer in the design.";
            return;
        }
        if (!done) return;
        to.Push(from.Pop());
        HistoryStepped?.Invoke();
    }

    // Raised after an Undo or Redo step. The pane then checks whether the pending edits on the
    // working revision are the saved file again.
    internal event Action? HistoryStepped;

    // Set by a restore that cannot find its object, as opposed to a declined checkout.
    private bool historyTargetMissing;

    private bool MissingHistoryTarget()
    {
        historyTargetMissing = true;
        return false;
    }

    private bool RestoreGroupValue(string scopeId, string groupId, GroupSetting setting, string value)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == scopeId);
        if (scope == null) return MissingHistoryTarget();
        documents.SelectedItem = scope;
        var node = tree.Items.OfType<TreeViewItem>().FirstOrDefault(n => n.Tag is TemplateGroup group && group.Id == groupId);
        if (node == null) return MissingHistoryTarget();
        node.IsSelected = true;
        node.BringIntoView();
        return SetGroupValue((TemplateGroup)node.Tag, setting, value);
    }

    private bool SetGroupValue(TemplateGroup group, GroupSetting setting, string value)
    {
        bool wasDirty = IsDirty;
        string stored = StoredGroupValue(group, setting);
        if (!wasDirty && value != stored && !canEdit())
        {
            Select(null, group);
            return false;
        }
        var pending = GroupEdits(setting);
        if (stored == value) pending.Remove(group.Id);
        else pending[group.Id] = value;
        Select(null, group);
        if (wasDirty != IsDirty) dirtyChanged(IsDirty);
        return true;
    }
}
