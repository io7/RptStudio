using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private enum GroupSetting { Order, Interval }
    private readonly WrapPanel groupOptions = new(), intervalOptions = new();
    private readonly ComboBox calendarInterval = new();
    private readonly Label intervalLabel = new();
    private readonly WrapPanel summaryOptions = new();
    private readonly ComboBox summaryFunction = new(), summaryField = new();
    private readonly Label summaryArgumentLabel = new();
    private readonly TextBox summaryArgument = new() { MinWidth = 60, MaxLength = 5 };
    private readonly Label summaryWeightLabel = new() { Content = "Weight field" };
    private readonly ComboBox summaryWeight = new() { MaxWidth = 300 };
    private readonly Label summaryShowLabel = new() { Content = "Show as" };
    private readonly ComboBox summaryShow = new() { MaxWidth = 300 };
    private readonly Button addSummary = new() { Content = "Add summary" }, addReportTotal = new() { Content = "Add report total" };
    private readonly Action<TemplateGroupSummary> insertSummary;
    private readonly RadioButton ascending = new() { Content = "_Ascending", Margin = new Thickness(0, 4, 12, 4) };
    private readonly RadioButton descending = new() { Content = "_Descending", Margin = new Thickness(0, 4, 0, 4) };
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
        AutomationProperties.SetAutomationId(changeGroupOrder, "RptStudioGroupOrder");
        changeGroupOrder.Click += (_, _) => ShowGroupOrder();
        inspector.Children.Add(changeGroupOrder);
        AutomationProperties.SetAutomationId(changeGroupRanking, "RptStudioGroupRanking");
        changeGroupRanking.Click += (_, _) => ShowGroupRanking();
        inspector.Children.Add(changeGroupRanking);
        intervalLabel.Target = calendarInterval;
        intervalOptions.Children.Add(intervalLabel);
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
        summaryArgumentLabel.Target = summaryArgument;
        AutomationProperties.SetLabeledBy(summaryArgument, summaryArgumentLabel);
        AutomationProperties.SetAutomationId(summaryArgument, "RptStudioSummaryArgument");
        summaryOptions.Children.Add(summaryArgumentLabel);
        summaryOptions.Children.Add(summaryArgument);
        summaryWeightLabel.Target = summaryWeight;
        AutomationProperties.SetLabeledBy(summaryWeight, summaryWeightLabel);
        AutomationProperties.SetAutomationId(summaryWeight, "RptStudioSummaryWeight");
        summaryOptions.Children.Add(summaryWeightLabel);
        summaryOptions.Children.Add(summaryWeight);
        summaryShowLabel.Target = summaryShow;
        AutomationProperties.SetLabeledBy(summaryShow, summaryShowLabel);
        AutomationProperties.SetAutomationId(summaryShow, "RptStudioSummaryShow");
        summaryShow.SelectionChanged += (_, _) => addReportTotal.IsEnabled = SummaryTotal() == null;
        summaryOptions.Children.Add(summaryShowLabel);
        summaryOptions.Children.Add(summaryShow);
        AutomationProperties.SetAutomationId(addSummary, "RptStudioAddSummary");
        AutomationProperties.SetAutomationId(addReportTotal, "RptStudioAddReportTotal");
        addSummary.Click += (_, _) => AddSummary(wholeReport: false);
        addReportTotal.Click += (_, _) => AddSummary(wholeReport: true);
        summaryOptions.Children.Add(addSummary);
        summaryOptions.Children.Add(addReportTotal);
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

    // The total that a percentage divides by: the whole report or a group outside this one. Null shows the value.
    private sealed class SummaryDisplay(string label, string? total)
    {
        public string? Total { get; } = total;
        public override string ToString() => label;
    }

    private string? SummaryTotal() => summaryShow.Visibility == Visibility.Visible ? (summaryShow.SelectedItem as SummaryDisplay)?.Total : null;

    private void AddSummary(bool wholeReport)
    {
        if (selectedGroup is not { } group || !(wholeReport ? current.CanSummarizeReport : group.CanAddSummary) || readOnly || showingPreview ||
            summaryFunction.SelectedItem is not TemplateSummaryFunction function || summaryField.SelectedItem is not string field) return;
        var summary = new TemplateGroupSummary { GroupId = group.Id, Field = field, Function = function.Name, WholeReport = wholeReport,
            PercentageOf = wholeReport ? null : SummaryTotal() };
        if (function.Argument == "Weight")
        {
            if (summaryWeight.SelectedItem is not string weight) return;
            summary.SecondaryField = weight;
        }
        else if (function.Argument != null)
        {
            var (minimum, maximum) = function.Argument == "Rank" ? (1, 65535) : (0, 100);
            if (!int.TryParse(summaryArgument.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < minimum || n > maximum)
            {
                MessageBox.Show(FormattableString.Invariant($"Enter a whole number from {minimum} to {maximum}."), "RptStudio");
                summaryArgument.Focus();
                return;
            }
            summary.Parameter = n;
        }
        insertSummary(summary);
    }

    private void UpdateSummaryFields()
    {
        if (summaryFunction.SelectedItem is not TemplateSummaryFunction function) return;
        bool weighted = function.Argument == "Weight", number = function.Argument != null && !weighted;
        summaryArgumentLabel.Visibility = summaryArgument.Visibility = number ? Visibility.Visible : Visibility.Collapsed;
        summaryWeightLabel.Visibility = summaryWeight.Visibility = weighted ? Visibility.Visible : Visibility.Collapsed;
        summaryShowLabel.Visibility = summaryShow.Visibility = function.CanBePercentage && selectedGroup?.CanAddSummary == true ? Visibility.Visible : Visibility.Collapsed;
        addReportTotal.IsEnabled = SummaryTotal() == null;
        if (number && !Equals(summaryArgument.Tag, function.Argument))
        {
            summaryArgument.Tag = function.Argument;
            summaryArgumentLabel.Content = function.Argument == "Rank" ? "Rank" : "Percentile (0–100)";
            summaryArgument.Text = function.Argument == "Rank" ? "2" : "50";
        }
        var numbers = current.SummarySources.Where(f => f.Numeric && !f.RankedOnly).Select(f => f.Source).ToArray();
        var previousWeight = summaryWeight.SelectedItem as string;
        summaryWeight.ItemsSource = numbers;
        if (numbers.Length > 0) summaryWeight.SelectedIndex = Math.Max(0, Array.IndexOf(numbers, previousWeight));
        var previous = summaryField.SelectedItem as string;
        var fields = current.SummarySources.Where(function.Takes).Select(f => f.Source).ToArray();
        summaryField.ItemsSource = fields;
        summaryField.SelectedIndex = Math.Max(0, Array.IndexOf(fields, previous));
    }

    private void ShowGroup(TemplateGroup? group)
    {
        groupOptions.Visibility = group == null ? Visibility.Collapsed : Visibility.Visible;
        changeGroupOrder.Visibility = group?.CanSetOrder == true ? Visibility.Visible : Visibility.Collapsed;
        changeGroupOrder.IsEnabled = !readOnly && !showingPreview;
        bool canEditRanking = group != null && EditableRankDirection(group) != null;
        bool canCreateRanking = group != null && CanCreateRanking(group);
        changeGroupRanking.Content = canCreateRanking ? "_Rank groups…" : "_Top N or Bottom N…";
        changeGroupRanking.Visibility = canEditRanking || canCreateRanking ? Visibility.Visible : Visibility.Collapsed;
        changeGroupRanking.IsEnabled = !readOnly && !showingPreview;
        bool summaries = group != null && (group.CanAddSummary || current.CanSummarizeReport && current.SummaryFunctions.Length > 0);
        summaryOptions.Visibility = summaries ? Visibility.Visible : Visibility.Collapsed;
        if (summaries)
        {
            addSummary.Visibility = group!.CanAddSummary ? Visibility.Visible : Visibility.Collapsed;
            addReportTotal.Visibility = current.CanSummarizeReport ? Visibility.Visible : Visibility.Collapsed;
            summaryOptions.IsEnabled = !readOnly && !showingPreview;
            summaryShow.ItemsSource = new[] { new SummaryDisplay("Value", null), new SummaryDisplay("Percentage of the report total", "Report") }
                .Concat(current.Groups.Where(g => g.Level < group.Level)
                    .Select(g => new SummaryDisplay("Percentage of the total for each " + g.Label, g.Id))).ToArray();
            summaryShow.SelectedIndex = 0;
            summaryFunction.ItemsSource = current.SummaryFunctions;
            summaryFunction.SelectedIndex = 0;
            // The first function can already be the selected one, with another group's choices.
            UpdateSummaryFields();
        }
        intervalOptions.Visibility = group?.CanEditInterval == true ? Visibility.Visible : Visibility.Collapsed;
        if (group == null) return;
        description.Text = "Group by " + group.Field;
        if (group.CanEditInterval)
        {
            intervalLabel.Content = group.Intervals!.Contains("Daily") ? "Calendar interval" : "Time interval";
            calendarInterval.ItemsSource = group.Intervals;
            calendarInterval.SelectedItem = GroupValue(group, GroupSetting.Interval);
            intervalOptions.IsEnabled = !readOnly && !showingPreview;
        }
        else if (group.Interval != null) description.Text += "\nInterval · " + group.Interval;
        if (!group.CanEditOrder)
        {
            groupOptions.Visibility = Visibility.Collapsed;
            description.Text += (group.CanSetOrder || canEditRanking ? "\nGroup order: " : "\nGroup order (read-only): ") + GroupOrderText(group);
            foreach (var named in group.Order == "Specified" ? group.OrderDetails?.Named ?? Array.Empty<TemplateNamedGroup>() : Array.Empty<TemplateNamedGroup>())
                description.Text += "\n    " + named.Name;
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
