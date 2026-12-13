using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RptStudio.VisualStudio;

// Read only: the sort keys this scope's design defines, groups first by level, then record sorts in stored order.
internal sealed partial class TemplateView
{
    internal const string RecordSortNote = "Saved rows may have a different order.";

    private static readonly Dictionary<string, string> RecordSortKinds = new()
    {
        ["Group"] = "Group", ["Summary"] = "Summary", ["Database"] = "Database field",
        ["Formula"] = "Formula", ["Record"] = "Record sort"
    };

    private static string RecordSortText(TemplateRecordSort key)
    {
        string kind = RecordSortKinds.TryGetValue(key.Kind, out var label) ? label : key.Kind;
        string ranking = key.RankedBy == null ? "" : "\nRanked by " + key.RankedBy;
        return key.Field + "\n" + (key.Direction ?? "Unknown direction") + " · " + kind + ranking;
    }

    private void AddRecordSortOutline(TemplateLayout layout)
    {
        if (layout.RecordSorts is not { } sorts) return;
        var root = new TreeViewItem { Header = "Sort Order", IsExpanded = true, ToolTip = RecordSortNote };
        AutomationProperties.SetAutomationId(root, "RptStudioSortOrder");
        AutomationProperties.SetHelpText(root, RecordSortNote);
        root.Items.Add(Note(RecordSortNote));
        for (int i = 0; i < sorts.Keys.Length; i++)
        {
            string text = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ". " + RecordSortText(sorts.Keys[i]);
            var node = new TreeViewItem { Header = Wrapped(text), ToolTip = text };
            AutomationProperties.SetName(node, text);
            root.Items.Add(node);
        }
        if (sorts.Unreadable > 0)
            root.Items.Add(Note(sorts.Unreadable == 1 ? "Could not read 1 stored sort entry."
                : "Could not read " + sorts.Unreadable.ToString(System.Globalization.CultureInfo.InvariantCulture) + " stored sort entries."));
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
}

[DataContract]
internal sealed class TemplateRecordSortList
{
    [DataMember] public TemplateRecordSort[] Keys { get; set; } = Array.Empty<TemplateRecordSort>();
    [DataMember] public int Unreadable { get; set; }
}

[DataContract]
internal sealed class TemplateRecordSort
{
    [DataMember] public string Kind { get; set; } = "";
    [DataMember] public string Field { get; set; } = "";
    [DataMember] public string? Direction { get; set; }
    [DataMember] public string? RankedBy { get; set; }
}
