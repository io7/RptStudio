using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

// The sort keys this scope's design defines, groups first by level, then record sorts in stored order.
// Plain database record sorts can toggle Ascending/Descending with undo; all other keys remain read-only.
internal sealed partial class TemplateView
{
    internal const string RecordSortNote = "Saved rows may have a different order.";

    private static readonly Dictionary<string, string> RecordSortKinds = new()
    {
        ["Group"] = "Group", ["Summary"] = "Summary", ["Database"] = "Database field",
        ["Formula"] = "Formula", ["Record"] = "Record sort"
    };

    private readonly WrapPanel recordSortOptions = new();
    private readonly RadioButton recordSortAscending = new() { Content = "_Ascending", GroupName = "RptStudioRecordSortOrder", Margin = new Thickness(0, 4, 12, 4) };
    private readonly RadioButton recordSortDescending = new() { Content = "_Descending", GroupName = "RptStudioRecordSortOrder", Margin = new Thickness(0, 4, 0, 4) };
    private readonly Dictionary<string, (TreeViewItem Node, TextBlock Label, int Ordinal, TemplateRecordSort Key)> recordSortNodes = new(StringComparer.Ordinal);
    private TemplateRecordSort? selectedRecordSort;

    private void BuildRecordSortInspector(StackPanel inspector)
    {
        recordSortOptions.Children.Add(new Label { Content = "Sort direction", Target = recordSortAscending });
        AutomationProperties.SetAutomationId(recordSortAscending, "RptStudioRecordSortAscending");
        AutomationProperties.SetAutomationId(recordSortDescending, "RptStudioRecordSortDescending");
        recordSortAscending.Checked += (_, _) => ChooseRecordSortDirection("Ascending");
        recordSortDescending.Checked += (_, _) => ChooseRecordSortDirection("Descending");
        recordSortOptions.Children.Add(recordSortAscending);
        recordSortOptions.Children.Add(recordSortDescending);
        recordSortOptions.Visibility = Visibility.Collapsed;
        inspector.Children.Add(recordSortOptions);
    }

    private string? RecordSortDirection(TemplateRecordSort key) =>
        key.Id != null && edits.RecordSortOrders.TryGetValue(key.Id, out var pending) ? pending : key.Direction;

    private string RecordSortText(TemplateRecordSort key)
    {
        string kind = RecordSortKinds.TryGetValue(key.Kind, out var label) ? label : key.Kind;
        string ranking = key.RankedBy == null ? "" : "\nRanked by " + key.RankedBy;
        return key.Field + "\n" + (RecordSortDirection(key) ?? "Unknown direction") + " · " + kind + ranking;
    }

    private void AddRecordSortOutline(TemplateLayout layout)
    {
        recordSortNodes.Clear();
        if (layout.RecordSorts is not { } sorts) return;
        var root = new TreeViewItem { Header = "Sort Order", IsExpanded = true, ToolTip = RecordSortNote };
        AutomationProperties.SetAutomationId(root, "RptStudioSortOrder");
        AutomationProperties.SetHelpText(root, RecordSortNote);
        root.Items.Add(Note(RecordSortNote));
        for (int i = 0; i < sorts.Keys.Length; i++)
        {
            var key = sorts.Keys[i];
            string text = (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + RecordSortText(key);
            var label = Wrapped(text);
            var node = new TreeViewItem { Header = label, ToolTip = text, Tag = key };
            AutomationProperties.SetName(node, text);
            AutomationProperties.SetAutomationId(node, "RptStudioRecordSort" + i.ToString(CultureInfo.InvariantCulture));
            if (key.Id != null) recordSortNodes[key.Id] = (node, label, i + 1, key);
            root.Items.Add(node);
        }
        if (sorts.Unreadable > 0)
            root.Items.Add(Note(sorts.Unreadable == 1 ? "Could not read 1 stored sort entry."
                : "Could not read " + sorts.Unreadable.ToString(CultureInfo.InvariantCulture) + " stored sort entries."));
        tree.Items.Add(root);

        static TextBlock Wrapped(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 138 };

        static TreeViewItem Note(string text)
        {
            var label = Wrapped(text);
            label.FontStyle = FontStyles.Italic;
            var note = new TreeViewItem { Header = label };
            AutomationProperties.SetName(note, text);
            return note;
        }
    }

    private void ShowRecordSort(TemplateRecordSort? sort)
    {
        recordSortOptions.Visibility = sort is { CanEditDirection: true, Id: not null } ? Visibility.Visible : Visibility.Collapsed;
        if (sort == null) return;
        string kind = RecordSortKinds.TryGetValue(sort.Kind, out var label) ? label : sort.Kind;
        description.Text = "Sort by " + sort.Field + "\n" + kind;
        if (sort.RankedBy != null) description.Text += "\nRanked by " + sort.RankedBy;
        if (!sort.CanEditDirection || sort.Id == null)
        {
            description.Text += "\nSort direction (read-only): " + (sort.Direction ?? "Unknown direction");
            return;
        }
        string? active = RecordSortDirection(sort);
        recordSortAscending.IsChecked = active == "Ascending";
        recordSortDescending.IsChecked = active == "Descending";
        recordSortOptions.IsEnabled = !readOnly && !showingPreview;
    }

    private void ChooseRecordSortDirection(string value)
    {
        if (updating || readOnly || showingPreview || !IsEnabled || !ReferenceEquals(Content, designSurface) ||
            selectedRecordSort is not { CanEditDirection: true, Id: { } id } sort) return;
        string before = RecordSortDirection(sort) ?? sort.Direction ?? "Ascending";
        if (before == value || !SetRecordSortDirection(sort, value)) return;
        string scope = Selection.Scope;
        RecordGroupEdit(() => RestoreRecordSortDirection(scope, id, before), () => RestoreRecordSortDirection(scope, id, value));
    }

    private bool RestoreRecordSortDirection(string scopeId, string sortId, string value)
    {
        var scope = documents.Items.Cast<TemplateSubreport>().FirstOrDefault(d => d.Id == scopeId);
        if (scope == null) return MissingHistoryTarget();
        documents.SelectedItem = scope;
        if (!recordSortNodes.TryGetValue(sortId, out var entry)) return MissingHistoryTarget();
        entry.Node.IsSelected = true;
        entry.Node.BringIntoView();
        return SetRecordSortDirection(entry.Key, value);
    }

    private bool SetRecordSortDirection(TemplateRecordSort sort, string value)
    {
        if (sort.Id is not { } id) return false;
        bool wasDirty = IsDirty;
        if (!wasDirty && value != sort.Direction && !canEdit())
        {
            Select(null, null, null, sort);
            return false;
        }
        if (sort.Direction == value) edits.RecordSortOrders.Remove(id);
        else edits.RecordSortOrders[id] = value;
        if (recordSortNodes.TryGetValue(id, out var entry))
        {
            string text = entry.Ordinal.ToString(CultureInfo.InvariantCulture) + ". " + RecordSortText(sort);
            entry.Label.Text = text;
            entry.Node.ToolTip = text;
            AutomationProperties.SetName(entry.Node, text);
        }
        Select(null, null, null, sort);
        if (IsDirty != wasDirty) dirtyChanged(IsDirty);
        return true;
    }
}
