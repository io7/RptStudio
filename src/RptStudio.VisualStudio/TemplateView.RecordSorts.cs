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
    internal const string RecordSortNote = "As defined in the design. Rows saved with the report can be in another order.";

    private static readonly Dictionary<string, string> RecordSortKinds = new()
    {
        ["Group"] = "Group", ["Summary"] = "Group, summary sort", ["Database"] = "Record sort, database field",
        ["Formula"] = "Record sort, formula", ["Record"] = "Record sort"
    };

    internal static string RecordSortText(TemplateRecordSort key) =>
        string.Join(" · ", key.Field, RecordSortKinds.TryGetValue(key.Kind, out var kind) ? kind : key.Kind,
            key.Direction ?? "direction not recognized");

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
            var node = new TreeViewItem { Header = text, ToolTip = text };
            AutomationProperties.SetName(node, text);
            root.Items.Add(node);
        }
        if (sorts.Unreadable > 0)
            root.Items.Add(Note(sorts.Unreadable == 1 ? "1 stored sort entry is not listed: RptStudio cannot read it."
                : sorts.Unreadable.ToString(System.Globalization.CultureInfo.InvariantCulture) + " stored sort entries are not listed: RptStudio cannot read them."));
        tree.Items.Add(root);

        static TreeViewItem Note(string text)
        {
            var note = new TreeViewItem { Header = new TextBlock { Text = text, FontStyle = FontStyles.Italic, TextWrapping = TextWrapping.Wrap, MaxWidth = 260 } };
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
}
