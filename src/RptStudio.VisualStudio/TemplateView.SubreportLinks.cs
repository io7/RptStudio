using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Func<TemplateSubreportLinkChange[], int?, bool> setSubreportLinks;
    private readonly Button openLinks = new() { Content = "Change subreport links…", HorizontalAlignment = HorizontalAlignment.Left };

    private sealed class DraftLink(TemplateSubreportFieldLink link, bool fixedLink)
    {
        public TemplateSubreportFieldLink Link { get; } = link;
        public bool Fixed { get; } = fixedLink;
        public string Parameter => Link.Parameter;
        public string? Value { get; set; } = link.Source;
    }

    private void OpenSubreportLinks()
    {
        if (selected?.SubreportId == null) return;
        var original = selected;
        var originalNode = tree.SelectedItem as TreeViewItem;
        var revision = RootLayout.Revision;
        var viewOnly = SelectionReadOnly;
        var placements = current.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId != null).ToArray();
        var drafts = placements.ToDictionary(o => o, o =>
            (o.SubreportLinks ?? []).Concat(o.SubreportLinkParameters ?? []).Select(l => new DraftLink(l, false))
            .Concat((o.OtherSubreportLinks ?? []).Select(l => new DraftLink(l, true))).ToArray());
        var sources = current.SubreportLinkFields ?? [];
        var tables = sources.Select(f => LinkSourceTable(f.Source)).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        string? soleTable = tables.Length == 1 ? tables[0] : null;
        var window = FormatWindow(Window.GetWindow(this), "Subreport Links", "RptStudioSubreportLinks", 670, 465);
        var shell = new DockPanel { Margin = new Thickness(16) };
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = DialogButton(viewOnly ? "Close" : "OK", "RptStudioLinksOK");
        buttons.Children.Add(ok);
        if (!viewOnly) buttons.Children.Add(DialogButton("Cancel", "RptStudioLinksCancel", true));
        else ok.IsCancel = true;
        DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(status); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); shell.Children.Add(footer);
        var body = new StackPanel();
        shell.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

        var placement = new ComboBox { IsEnabled = placements.Length > 1 };
        foreach (var obj in placements)
        {
            string name = string.IsNullOrEmpty(obj.Text) ? obj.Name : obj.Text;
            placement.Items.Add(new ComboBoxItem { Tag = obj, Content = placements.Count(p => p.Text == obj.Text) > 1 ? name + " — " + obj.Name : name });
        }
        body.Children.Add(LinkField("For subreport", placement, "RptStudioLinkPlacement"));
        var lists = new Grid { Margin = new Thickness(0, 8, 0, 4) };
        lists.ColumnDefinitions.Add(new ColumnDefinition());
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lists.ColumnDefinitions.Add(new ColumnDefinition());
        var available = new ListBox { MinHeight = 115, MaxHeight = 165, SelectedValuePath = "Tag" };
        var linked = new ListBox { MinHeight = 115, MaxHeight = 165, SelectedValuePath = "Tag" };
        foreach (var list in new[] { available, linked })
        {
            list.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            list.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
            UseDesignerTextColor(list);
        }
        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 14, 8, 0) };
        var assign = DialogButton("Add →", "RptStudioApplyLink");
        var remove = DialogButton("← Remove", "RptStudioRemoveLink");
        assign.Margin = remove.Margin = new Thickness(0, 3, 0, 3);
        actions.Children.Add(assign); actions.Children.Add(remove);
        var linkedBox = LinkField("Fields to link to", linked, "RptStudioLinkedFields");
        lists.Children.Add(LinkField("Available fields", available, "RptStudioLinkSource"));
        Grid.SetColumn(actions, 1); lists.Children.Add(actions);
        Grid.SetColumn(linkedBox, 2); lists.Children.Add(linkedBox);
        body.Children.Add(lists);
        var parameter = new ComboBox { DisplayMemberPath = nameof(DraftLink.Parameter) };
        body.Children.Add(LinkField("Subreport parameter field to use", parameter, "RptStudioLinkParameter"));
        var filter = new CheckBox { IsEnabled = false, Margin = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetAutomationId(filter, "RptStudioLinkFilter");
        body.Children.Add(filter);

        DraftLink[] rows = [];
        bool updating = false;
        void UpdateActions()
        {
            var row = parameter.SelectedItem as DraftLink;
            string? source = available.SelectedValue as string;
            assign.Content = row?.Value == null ? "Add →" : "Replace →";
            AutomationProperties.SetName(assign, row?.Value == null ? "Add link" : "Change link");
            assign.IsEnabled = !viewOnly && row is { Fixed: false } && source != null && source != row.Value;
            remove.IsEnabled = !viewOnly && row?.Value != null && (row.Link.CanRemove || row.Link.Source == null);
        }
        void ShowParameter()
        {
            updating = true;
            var row = parameter.SelectedItem as DraftLink;
            available.ItemsSource = sources.Where(f => row == null || row.Fixed ||
                (row.Link.Source == null ? f.ParameterType : f.Type) == row.Link.Type).Select(f => LinkSourceItem(f.Source, f.Source, soleTable)).ToArray();
            available.SelectedValue = row?.Value;
            linked.ItemsSource = rows.Where(r => r.Value != null).Select(r => LinkSourceItem(r.Value!, r, soleTable)).ToArray();
            linked.SelectedValue = row?.Value == null ? null : row;
            filter.Visibility = row?.Value != null && row.Link.SelectData.HasValue ? Visibility.Visible : Visibility.Collapsed;
            filter.IsChecked = row?.Link.SelectData == true;
            filter.Content = "Select data in subreport based on field" + (row?.Link.SelectionField is string field ? "   " + field : "");
            status.Text = rows.Length == 0 ? "This subreport has no linkable parameter fields." : row?.Fixed == true ? "This stored link is read-only." : "";
            UpdateActions();
            updating = false;
        }
        placement.SelectionChanged += (_, _) =>
        {
            if (placement.SelectedItem is not ComboBoxItem { Tag: TemplateObject obj }) return;
            updating = true;
            rows = drafts[obj];
            parameter.ItemsSource = rows;
            parameter.SelectedIndex = rows.Length == 0 ? -1 : 0;
            parameter.IsEnabled = rows.Length > 0;
            ShowParameter();
        };
        parameter.SelectionChanged += (_, _) => { if (!updating) ShowParameter(); };
        linked.SelectionChanged += (_, _) => { if (!updating && linked.SelectedValue is DraftLink row) parameter.SelectedItem = row; };
        available.SelectionChanged += (_, _) => { if (!updating) UpdateActions(); };
        void Assign()
        {
            if (!assign.IsEnabled || parameter.SelectedItem is not DraftLink row || available.SelectedValue is not string source) return;
            row.Value = source;
            ShowParameter();
        }
        assign.Click += (_, _) => Assign();
        available.MouseDoubleClick += (_, _) => Assign();
        remove.Click += (_, _) => { if (remove.IsEnabled && parameter.SelectedItem is DraftLink row) { row.Value = null; ShowParameter(); } };
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision) { status.Text = "The report changed. Reopen Subreport Links."; return; }
            var changes = drafts.SelectMany(group => group.Value.Where(row => row.Value != row.Link.Source).Select(row =>
                new TemplateSubreportLinkChange { Id = group.Key.Id, Parameter = row.Parameter, Source = row.Value,
                    Action = row.Value == null ? "Remove" : row.Link.Source == null ? "Add" : "Change" })).ToArray();
            if (changes.Length == 0 || setSubreportLinks(changes, original.FormatIndex)) window.DialogResult = true;
            else status.Text = "The report could not apply these links.";
        };
        placement.SelectedIndex = Array.IndexOf(placements, original);
        window.Content = shell;
        window.ContentRendered += (_, _) => available.Focus();
        window.ShowDialog();
        if (selected != null && visuals.TryGetValue(selected, out var visual)) visual.Node.Focus();
        else originalNode?.Focus();
    }

    private static string LinkSourceTable(string source)
    {
        int dot = source.LastIndexOf('.');
        return dot > 0 && "@?#".IndexOf(source[0]) < 0 ? source.Substring(0, dot) : "";
    }

    private static ListBoxItem LinkSourceItem(string source, object tag, string? soleTable)
    {
        string table = LinkSourceTable(source);
        string display = table.Length == 0 ? source : source.Substring(table.Length + 1);
        if (table.Length > 0 && !string.Equals(table, soleTable, StringComparison.OrdinalIgnoreCase)) display += " — " + table;
        var item = new ListBoxItem { Content = display, Tag = tag, ToolTip = source };
        AutomationProperties.SetName(item, source);
        return item;
    }

    private static StackPanel LinkField(string name, Control input, string id)
    {
        var panel = new StackPanel();
        var label = new Label { Content = name, Target = input, Padding = new Thickness(0, 4, 0, 3) };
        UseDesignerTextColor(label);
        AutomationProperties.SetName(input, name);
        AutomationProperties.SetLabeledBy(input, label);
        AutomationProperties.SetAutomationId(input, id);
        panel.Children.Add(label); panel.Children.Add(input);
        return panel;
    }
}
