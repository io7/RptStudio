using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private Action<string, string, string?> AddFormulaComponents(Panel parent, TextBox source, Func<TemplateLayout> report)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        parent.Children.Add(grid);
        var actions = new DockPanel { Margin = new Thickness(0, 0, 6, 4) };
        var insert = new Button { Content = "Insert", Padding = new Thickness(7, 1, 7, 1), IsEnabled = false };
        AutomationProperties.SetAutomationId(insert, "RptStudioFormulaInsert");
        DockPanel.SetDock(insert, Dock.Right); actions.Children.Add(insert);
        var hint = new TextBlock { Text = "Double-click or press Enter to insert.", VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(hint); actions.Children.Add(hint); parent.Children.Add(actions);
        TreeViewItem? selectedLeaf = null;
        insert.Click += (_, _) => { if (selectedLeaf?.Tag is TemplateComponent component) Insert(component.Insert); };
        var panes = new Dictionary<string, TreeView>();
        foreach (string name in new[] { "Report Fields", "Functions", "Operators" })
        {
            var column = new DockPanel { Margin = new Thickness(0, 0, 6, 0) };
            Grid.SetColumn(column, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(name == "Report Fields" ? 1.25 : 1, GridUnitType.Star) });
            grid.Children.Add(column);
            var treeView = new TreeView { Height = 112, ToolTip = "Double-click or press Enter to insert" };
            treeView.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            UseDesignerTextColor(treeView);
            AutomationProperties.SetName(treeView, name);
            AutomationProperties.SetAutomationId(treeView, "RptStudioFormula" + name.Replace(" ", ""));
            var heading = new Label { Content = name, Target = treeView, Padding = new Thickness(0, 2, 0, 3), FontWeight = FontWeights.SemiBold };
            UseDesignerTextColor(heading); DockPanel.SetDock(heading, Dock.Top); column.Children.Add(heading);
            column.Children.Add(treeView);
            treeView.SelectedItemChanged += (_, e) =>
            {
                var item = e.NewValue as TreeViewItem;
                if (selectedLeaf != null && !ReferenceEquals(item, selectedLeaf)) selectedLeaf.IsSelected = false;
                selectedLeaf = item?.Tag is TemplateComponent ? item : null;
                insert.IsEnabled = selectedLeaf != null;
            };
            treeView.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && treeView.SelectedItem is TreeViewItem { Tag: TemplateComponent component })
                {
                    e.Handled = true; Insert(component.Insert);
                }
            };
            panes.Add(name, treeView);
        }
        void Insert(string text)
        {
            int start = source.SelectionStart;
            if (source.MaxLength > 0 && source.Text.Length - source.SelectionLength + text.Length > source.MaxLength) return;
            source.Focus();
            source.SelectedText = text;
            source.Select(start + text.Length - (text.EndsWith("()", StringComparison.Ordinal) ? 1 : 0), 0);
        }
        return (syntax, kind, name) =>
        {
            var groups = (report().FormulaReferences ?? Array.Empty<TemplateComponentGroup>())
                .Concat(RootLayout.FormulaVocabulary ?? Array.Empty<TemplateComponentGroup>()).ToArray();
            selectedLeaf = null; insert.IsEnabled = false;
            bool custom = kind == "Custom function";
            string? self = custom ? name + "()" : kind == "Formula field" ? "{@" + name + "}" : null;
            foreach (var pane in panes)
            {
                pane.Value.Items.Clear();
                foreach (var group in groups.Where(g => g.Pane == pane.Key && (g.Syntax == null || g.Syntax == syntax)
                    && (!custom || g.Pane != "Report Fields" && !g.ReportOnly)))
                {
                    var category = new TreeViewItem { Header = group.Name };
                    foreach (var component in group.Items.Where(c => !string.Equals(c.Insert, self, StringComparison.OrdinalIgnoreCase)))
                    {
                        var leaf = new TreeViewItem { Header = component.Name, Tag = component, ToolTip = component.Insert.Trim() };
                        leaf.MouseDoubleClick += (_, e) => { if (e.ChangedButton == MouseButton.Left) { e.Handled = true; Insert(component.Insert); } };
                        category.Items.Add(leaf);
                    }
                    if (category.HasItems) pane.Value.Items.Add(category);
                }
                if (!pane.Value.HasItems)
                    pane.Value.Items.Add(new TextBlock { Text = custom && pane.Key == "Report Fields"
                        ? "Pass report fields as function arguments." : "No fields in this report.", TextWrapping = TextWrapping.Wrap });
            }
        };
    }
}
