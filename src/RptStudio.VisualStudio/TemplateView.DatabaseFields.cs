using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private static readonly object DatabaseFieldsTag = new();
    private TreeViewItem? pressedDatabaseField;

    private sealed class DatabaseFieldNode : TreeViewItem
    {
        private readonly TemplateView view;
        private readonly string source;

        public DatabaseFieldNode(TemplateView view, DatabaseFieldOutline.FieldEntry entry)
        {
            this.view = view;
            source = entry.Source;
            Header = entry.DisplayName;
            Tag = entry;
            ToolTip = entry.Source;
            AutomationProperties.SetAutomationId(this, DatabaseFieldOutline.FieldAutomationId(entry.Source));
            AutomationProperties.SetHelpText(this, "Click or press Enter to arm " + entry.Source + " for placement.");
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        private sealed class Peer : TreeViewItemAutomationPeer, IInvokeProvider
        {
            private readonly DatabaseFieldNode node;

            public Peer(DatabaseFieldNode owner) : base(owner) => node = owner;

            public override object GetPattern(PatternInterface patternInterface) =>
                patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

            public void Invoke()
            {
                if (!node.IsEnabled) throw new ElementNotEnabledException();
                node.IsSelected = true;
                node.view.ChooseDatabaseField(node.source);
            }
        }
    }

    private bool CanShowDatabaseFieldsOutline(TemplateLayout layout) =>
        DatabaseFieldOutline.CanShow(
            readOnly,
            showingPreview,
            layout.LegacyArchive != null,
            layout.Sections.Any(s => s.CanInsert),
            layout.DatabaseFields);

    private bool CanArmDatabaseField() =>
        !SelectionReadOnly && IsEnabled && toolbar.IsEnabled && fieldTool.IsEnabled &&
        ReferenceEquals(Content, designSurface) && current.LegacyArchive == null;

    private void AddDatabaseFieldsOutline(TemplateLayout layout)
    {
        if (CreateDatabaseFieldsOutlineRoot(layout) is { } root)
            tree.Items.Add(root);
    }

    private void SyncDatabaseFieldsOutline(TemplateLayout layout)
    {
        var existing = tree.Items.OfType<TreeViewItem>().FirstOrDefault(n => ReferenceEquals(n.Tag, DatabaseFieldsTag));
        if (!CanShowDatabaseFieldsOutline(layout))
        {
            if (existing != null) tree.Items.Remove(existing);
            return;
        }
        if (existing != null) return;
        if (CreateDatabaseFieldsOutlineRoot(layout) is not { } root) return;
        int insertAt = tree.Items.Count;
        for (int i = 0; i < tree.Items.Count; i++)
        {
            if (tree.Items[i] is TreeViewItem item &&
                (ReferenceEquals(item.Tag, ParameterFieldsTag) ||
                 AutomationProperties.GetAutomationId(item) == "RptStudioRunningTotalFields"))
            {
                insertAt = i;
                break;
            }
        }
        tree.Items.Insert(insertAt, root);
    }

    private TreeViewItem? CreateDatabaseFieldsOutlineRoot(TemplateLayout layout)
    {
        if (!CanShowDatabaseFieldsOutline(layout)) return null;
        var model = DatabaseFieldOutline.Build(layout.DatabaseFields);
        if (model.IsEmpty) return null;

        var root = new TreeViewItem
        {
            Header = "Database Fields",
            IsExpanded = false,
            Tag = DatabaseFieldsTag,
            ToolTip = "Database Fields · " + model.TotalCount.ToString(CultureInfo.InvariantCulture)
        };
        AutomationProperties.SetAutomationId(root, "RptStudioDatabaseFields");
        root.Selected += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, root)) return;
            description.Text = "Database Fields · " + model.TotalCount.ToString(CultureInfo.InvariantCulture);
        };

        bool expandSingleTable = model.Tables.Length == 1;
        foreach (var table in model.Tables)
        {
            var tableNode = new TreeViewItem
            {
                Header = table.Name,
                IsExpanded = expandSingleTable,
                Tag = table,
                ToolTip = table.Name + " · " + table.Fields.Length.ToString(CultureInfo.InvariantCulture) +
                    (table.Fields.Length == 1 ? " field" : " fields")
            };
            AutomationProperties.SetAutomationId(tableNode, DatabaseFieldOutline.TableAutomationId(table.Name));
            tableNode.Selected += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, tableNode)) return;
                description.Text = table.Name + " · " + table.Fields.Length.ToString(CultureInfo.InvariantCulture) +
                    (table.Fields.Length == 1 ? " field" : " fields");
            };
            foreach (var field in table.Fields)
                tableNode.Items.Add(CreateDatabaseFieldLeaf(field));
            root.Items.Add(tableNode);
        }

        foreach (var field in model.Ungrouped)
            root.Items.Add(CreateDatabaseFieldLeaf(field));

        return root;
    }

    private DatabaseFieldNode CreateDatabaseFieldLeaf(DatabaseFieldOutline.FieldEntry entry)
    {
        var leaf = new DatabaseFieldNode(this, entry);
        leaf.Selected += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, leaf)) return;
            description.Text = entry.Source + "\nDatabase field · Click or press Enter to place in a section.";
        };
        leaf.PreviewMouseLeftButtonDown += (_, _) => pressedDatabaseField = leaf;
        leaf.MouseLeave += (_, _) =>
        {
            if (ReferenceEquals(pressedDatabaseField, leaf)) pressedDatabaseField = null;
        };
        leaf.MouseLeftButtonUp += (_, e) =>
        {
            if (!ReferenceEquals(pressedDatabaseField, leaf)) return;
            pressedDatabaseField = null;
            e.Handled = true;
            ChooseDatabaseField(entry.Source);
        };
        leaf.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || !leaf.IsSelected) return;
            e.Handled = true;
            ChooseDatabaseField(entry.Source);
        };
        return leaf;
    }

    private void ChooseDatabaseField(string source)
    {
        if (!CanArmDatabaseField()) return;
        CommitTextEdit();
        if (!CanArmDatabaseField()) return;
        if (!current.DatabaseFields.Contains(source, StringComparer.Ordinal)) return;
        var choices = fieldPicker.Items.OfType<TemplateFieldChoice>().ToArray();
        int index = DatabaseFieldOutline.FindChoiceIndex(
            choices.Select(c => (c.Kind, c.Source)).ToArray(),
            source);
        if (index < 0) return;
        fieldPicker.SelectedItem = choices[index];
        fieldTool.IsChecked = true;
        fieldPicker.Visibility = Visibility.Visible;
        fieldPicker.Focus();
    }
}
