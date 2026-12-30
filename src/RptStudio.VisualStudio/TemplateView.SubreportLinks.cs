using System;
using System.Collections.Generic;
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

    private sealed class DraftLink(TemplateSubreportFieldLink link, bool fixedLink, bool isNew = false)
    {
        public TemplateSubreportFieldLink Link { get; } = link;
        public bool Fixed { get; } = fixedLink;
        // The blank row becomes "Pm-<source>" when a source is added to it.
        public bool IsNew { get; } = isNew;
        public string Parameter => Link.Parameter;
        // An existing Int32 source feeds a Number parameter.
        public byte ParameterType => Link.Source != null && Link.Type == 4 ? (byte)6 : Link.Type;
        public string Label => !IsNew ? Parameter : Value == null ? "New parameter" : Parameter + " (new)";
        public string? Value { get; set; } = link.Source;
        public bool Filtered { get; set; } = link.SelectData == true;
        public string? Field { get; set; } = link.SelectionField;
        public bool ChangedFilter => Value != null && (Filtered != (Link.SelectData == true) || Field != Link.SelectionField);
    }

    private static DraftLink NewLinkRow(bool canSetSelection) =>
        new(new TemplateSubreportFieldLink { CanSetSelection = canSetSelection }, false, true);

    private void OpenSubreportLinks()
    {
        if (selected?.SubreportId == null) return;
        var original = selected;
        var originalNode = tree.SelectedItem as TreeViewItem;
        var revision = RootLayout.Revision;
        var viewOnly = SelectionReadOnly;
        var placements = current.Sections.SelectMany(s => s.Objects).Where(o => o.SubreportId != null).ToArray();
        var sources = current.SubreportLinkFields ?? [];
        var drafts = placements.ToDictionary(o => o, o =>
        {
            var list = (o.SubreportLinks ?? []).Concat(o.SubreportLinkParameters ?? []).Select(l => new DraftLink(l, false))
                .Concat((o.OtherSubreportLinks ?? []).Select(l => new DraftLink(l, true))).ToList();
            if (!viewOnly && o.CanLinkNewParameter && sources.Any(f => f.CreatesParameter))
                list.Add(NewLinkRow(current.Subreports.Any(s => s.Id == o.SubreportId && s.Layout.SubreportSelectionFields != null)));
            return list;
        });
        var tables = sources.Select(f => LinkSourceTable(f.Source)).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        string? soleTable = tables.Length == 1 ? tables[0] : null;
        var childFields = current.Subreports.ToDictionary(s => s.Id, s => s.Layout.SubreportSelectionFields ?? []);
        var window = FormatWindow(Window.GetWindow(this), "Subreport Links", "RptStudioSubreportLinks", 670, 510);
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
        var parameter = new ComboBox { DisplayMemberPath = nameof(DraftLink.Label) };
        body.Children.Add(LinkField("Subreport parameter field to use", parameter, "RptStudioLinkParameter"));
        var filter = new CheckBox { Content = "Select data in subreport based on field", Margin = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetAutomationId(filter, "RptStudioLinkFilter");
        body.Children.Add(filter);
        var field = new ComboBox { SelectedValuePath = "Tag" };
        var fieldPanel = LinkField("Subreport field", field, "RptStudioLinkSelectionField");
        body.Children.Add(fieldPanel);

        List<DraftLink> rows = [];
        bool updating = false;
        DraftLink[] SharedRows(DraftLink row)
        {
            var obj = (TemplateObject)((ComboBoxItem)placement.SelectedItem).Tag;
            return drafts.Where(g => g.Key.SubreportId == obj.SubreportId).SelectMany(g => g.Value)
                .Where(r => r.Parameter.Equals(row.Parameter, StringComparison.OrdinalIgnoreCase) && r.Value != null).ToArray();
        }
        void ShowFilter(DraftLink? row)
        {
            var obj = (TemplateObject)((ComboBoxItem)placement.SelectedItem).Tag;
            // A stored source that no new link can take is not listed, so its link gives the value type.
            byte? storedType = row?.Value != null && row.Value == row.Link.Source ? row.ParameterType : null;
            var type = sources.FirstOrDefault(f => f.Source == row?.Value)?.ParameterType ?? storedType;
            var choices = childFields[obj.SubreportId!].Where(f => f.ParameterType == type).ToArray();
            var tables = choices.Select(f => LinkSourceTable(f.Source)).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            field.Items.Clear();
            foreach (var choice in choices)
            {
                var item = new ComboBoxItem { Tag = choice.Source, Content = LinkSourceDisplay(choice.Source, tables.Length == 1 ? tables[0] : null), ToolTip = choice.Source };
                AutomationProperties.SetName(item, choice.Source);
                field.Items.Add(item);
            }
            if (row?.Field is string stored && !choices.Any(f => f.Source == stored))
                field.Items.Add(new ComboBoxItem { Tag = stored, Content = stored });
            field.SelectedValue = row?.Field ?? row?.Value;
            if (field.SelectedIndex < 0 && field.Items.Count > 0) field.SelectedIndex = 0;
            filter.Visibility = row?.Value != null && (row.Link.SelectData.HasValue || row.Link.CanSetSelection) ? Visibility.Visible : Visibility.Collapsed;
            filter.IsChecked = row?.Filtered == true;
            fieldPanel.Visibility = row?.Filtered == true ? Visibility.Visible : Visibility.Collapsed;
            filter.IsEnabled = field.IsEnabled = !viewOnly && row?.Link.CanSetSelection == true && choices.Length > 0 &&
                SharedRows(row).All(r => r.Link.CanSetSelection);
        }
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
            available.ItemsSource = sources.Where(f => row == null || row.Fixed || (row.IsNew ? f.CreatesParameter :
                f.ParameterType == row.ParameterType)).Select(f => LinkSourceItem(f.Source, f.Source, soleTable)).ToArray();
            available.SelectedValue = row?.Value;
            linked.ItemsSource = rows.Where(r => r.Value != null).Select(r => LinkSourceItem(r.Value!, r, soleTable)).ToArray();
            linked.SelectedValue = row?.Value == null ? null : row;
            ShowFilter(row);
            status.Text = rows.Count == 0 ? "This subreport has no linkable parameter fields." : row?.Fixed == true ? "This stored link is read-only." :
                row?.Filtered == true && SharedRows(row).Length > 1 ? "This field filters each placement that uses this subreport parameter." : "";
            UpdateActions();
            updating = false;
        }
        void Refresh(DraftLink? row)
        {
            updating = true;
            // A new row changes its label, so the list is bound again.
            parameter.ItemsSource = rows.ToArray();
            parameter.SelectedItem = row;
            if (parameter.SelectedIndex < 0 && rows.Count > 0) parameter.SelectedIndex = 0;
            parameter.IsEnabled = rows.Count > 0;
            ShowParameter();
        }
        placement.SelectionChanged += (_, _) =>
        {
            if (placement.SelectedItem is not ComboBoxItem { Tag: TemplateObject obj }) return;
            rows = drafts[obj];
            Refresh(null);
        };
        parameter.SelectionChanged += (_, _) => { if (!updating) ShowParameter(); };
        linked.SelectionChanged += (_, _) => { if (!updating && linked.SelectedValue is DraftLink row) parameter.SelectedItem = row; };
        available.SelectionChanged += (_, _) => { if (!updating) UpdateActions(); };
        void ChangeFilter()
        {
            if (updating || !filter.IsEnabled || parameter.SelectedItem is not DraftLink row) return;
            foreach (var sibling in SharedRows(row))
            {
                sibling.Filtered = filter.IsChecked == true;
                sibling.Field = sibling.Filtered ? (string?)field.SelectedValue : null;
            }
            ShowParameter();
        }
        filter.Checked += (_, _) => ChangeFilter();
        filter.Unchecked += (_, _) => ChangeFilter();
        field.SelectionChanged += (_, _) => ChangeFilter();
        void Assign()
        {
            if (!assign.IsEnabled || parameter.SelectedItem is not DraftLink row || available.SelectedValue is not string source) return;
            if (row.IsNew)
            {
                bool blank = row.Value == null;
                var target = NameNewRow(row, source);
                string? refused = target == row ? null :
                    target.Value != null || target.Fixed ? "This placement already links " + target.Parameter + "." :
                    target.Link.Type != sources.First(f => f.Source == source).ParameterType ?
                        "The subreport parameter " + target.Parameter + " takes another value type." : null;
                if (refused != null)
                {
                    Refresh(target);
                    status.Text = refused;
                    return;
                }
                if (target != row)
                {
                    if (!blank) rows.Remove(row);
                    row = target;
                }
                else if (blank && rows[rows.Count - 1] == row) rows.Add(NewLinkRow(row.Link.CanSetSelection));
            }
            // The placements of one subreport share its data selection. A row that takes a parameter shows what another one has.
            if ((row.Value == null || row.IsNew) && SharedRows(row).FirstOrDefault(r => r != row && !r.Fixed) is { } sibling)
            {
                row.Filtered = sibling.Filtered;
                row.Field = sibling.Field;
            }
            row.Value = source;
            Refresh(row);
        }
        // SP40's name for a link parameter is "Pm-" and the source. Its data selection starts on the child's column of the same name.
        DraftLink NameNewRow(DraftLink row, string source)
        {
            string name = "Pm-" + source;
            var existing = rows.FirstOrDefault(r => r != row && r.Parameter.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            row.Link.Parameter = name;
            var obj = (TemplateObject)((ComboBoxItem)placement.SelectedItem).Tag;
            var type = sources.First(f => f.Source == source).ParameterType;
            var fields = childFields[obj.SubreportId!].Where(f => f.ParameterType == type).ToArray();
            var matches = fields.Where(f => f.Source == source).ToArray();
            if (matches.Length == 0 && LinkSourceTable(source).Length > 0)
                matches = fields.Where(f => LinkSourceColumn(f.Source).Equals(LinkSourceColumn(source), StringComparison.OrdinalIgnoreCase)).ToArray();
            row.Filtered = row.Link.CanSetSelection && matches.Length == 1;
            row.Field = row.Filtered ? matches[0].Source : null;
            return row;
        }
        assign.Click += (_, _) => Assign();
        available.MouseDoubleClick += (_, _) => Assign();
        remove.Click += (_, _) =>
        {
            if (!remove.IsEnabled || parameter.SelectedItem is not DraftLink row) return;
            row.Value = null;
            row.Filtered = row.Link.SelectData == true;
            row.Field = row.Link.SelectionField;
            if (!row.IsNew) { Refresh(row); return; }
            // A new parameter that loses its link is not created.
            rows.Remove(row);
            Refresh(rows.LastOrDefault());
        };
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision) { status.Text = "The report changed. Reopen Subreport Links."; return; }
            var changes = drafts.SelectMany(group => group.Value.Where(row => row.Value != row.Link.Source || row.ChangedFilter).Select(row =>
                new TemplateSubreportLinkChange { Id = group.Key.Id, Parameter = row.Parameter, Source = row.Value,
                    Action = row.Value == null ? "Remove" : row.IsNew ? "Create" : row.Link.Source == null ? "Add" : "Change",
                    SelectData = row.ChangedFilter ? row.Filtered : null, SelectionField = row.ChangedFilter ? row.Field : null })).ToArray();
            if (changes.Length == 0 || setSubreportLinks(changes, original.FormatIndex)) window.DialogResult = true;
            else status.Text = "The report could not apply these links.";
        };
        placement.SelectedIndex = Array.IndexOf(placements, original);
        window.Content = shell;
        window.ContentRendered += (_, _) => available.Focus();
        window.ShowDialog();
        // OK rebuilt the outline, so the node to focus is the selected one.
        if (selected != null && visuals.TryGetValue(selected, out var visual)) FocusAfterDialog(visual.Node);
        else if ((tree.SelectedItem as TreeViewItem ?? originalNode) is { } node) FocusAfterDialog(node);
    }

    private static string LinkSourceTable(string source)
    {
        int dot = source.LastIndexOf('.');
        return dot > 0 && "@?#".IndexOf(source[0]) < 0 ? source.Substring(0, dot) : "";
    }

    private static string LinkSourceColumn(string source) => source.Substring(source.LastIndexOf('.') + 1);

    private static string LinkSourceDisplay(string source, string? soleTable)
    {
        string table = LinkSourceTable(source);
        if (table.Length == 0) return source;
        string name = source.Substring(table.Length + 1);
        return string.Equals(table, soleTable, StringComparison.OrdinalIgnoreCase) ? name : name + " — " + table;
    }

    private static ListBoxItem LinkSourceItem(string source, object tag, string? soleTable)
    {
        var item = new ListBoxItem { Content = LinkSourceDisplay(source, soleTable), Tag = tag, ToolTip = source };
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
