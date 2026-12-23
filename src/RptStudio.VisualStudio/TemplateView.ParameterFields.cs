using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

// Field Explorer > Parameter Fields: the outline node of the report on show, its New…, Edit…, Rename… and
// Delete commands, and Report > Parameter Fields…. Each command is one SetParameter edit, which the
// engine checks against the SAP rules. Its message shows in the dialog that sent the change.
internal sealed partial class TemplateView
{
    private static readonly object ParameterFieldsTag = new();
    private static readonly (string Value, string Text)[] ParameterTypes =
        { ("String", "String"), ("Number", "Number"), ("Currency", "Currency"), ("Boolean", "Boolean"), ("Date", "Date"), ("Time", "Time"), ("DateTime", "Date Time") };
    private static readonly (string Value, string Text)[] ParameterPanels = { ("None", "Do not show"), ("Editable", "Editable"), ("ReadOnly", "Read only") };
    private readonly Func<TemplateParameterChange, string?> setParameter;

    private sealed class ParameterValueRow
    {
        public Grid Panel = new() { Margin = new Thickness(0, 0, 0, 3) };
        public TextBox Value = new() { MaxLength = 65534, VerticalContentAlignment = VerticalAlignment.Center };
        public TextBox Description = new() { MaxLength = 65534, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        public Button Up = RowButton("↑"), Down = RowButton("↓"), Remove = RowButton("×");

        private static Button RowButton(string glyph) => new() { Content = glyph, MinWidth = 26, Padding = new Thickness(4, 0, 4, 0), Margin = new Thickness(3, 0, 0, 0) };
    }

    private string ParameterScope => (documents.SelectedItem as TemplateSubreport)?.Id ?? "";

    private static string ParameterTypeText(string? type) => ParameterTypes.FirstOrDefault(t => t.Value == type).Text ?? type ?? "";

    private void AddParameterOutline(TemplateLayout layout)
    {
        if (layout.ParameterDefinitions is not { } parameters) return;
        var root = new TreeViewItem { Header = "Parameter Fields", IsExpanded = true, Tag = ParameterFieldsTag };
        AutomationProperties.SetAutomationId(root, "RptStudioParameterFields");
        root.ContextMenu = ParameterMenu(root, null);
        root.Selected += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, root)) return;
            description.Text = parameters.Length > 0 ? "Parameter Fields · " + parameters.Length.ToString(CultureInfo.InvariantCulture)
                : layout.ParameterReadOnlyReason ?? "The report has no parameter fields.";
        };
        foreach (var parameter in parameters)
        {
            var node = new TreeViewItem { Header = parameter.Definition.Name, Tag = parameter };
            AutomationProperties.SetAutomationId(node, "RptStudioParameter" + parameter.Definition.Name);
            AutomationProperties.SetHelpText(node, DescribeParameter(parameter));
            node.ContextMenu = ParameterMenu(node, parameter);
            node.Selected += (_, e) => { if (ReferenceEquals(e.OriginalSource, node)) description.Text = parameter.Definition.Name + "\n" + DescribeParameter(parameter); };
            node.MouseDoubleClick += (_, e) =>
            {
                if (!node.IsSelected || SelectionReadOnly || !parameter.CanEdit) return;
                e.Handled = true;
                EditParameterInOutline(parameter);
            };
            root.Items.Add(node);
        }
        // Enter edits, F2 renames and Delete deletes the selected parameter, as in Field Explorer.
        root.KeyDown += (_, e) =>
        {
            if (tree.SelectedItem is not TreeViewItem { Tag: TemplateParameterInfo parameter } node || !node.IsKeyboardFocused || SelectionReadOnly) return;
            if (e.Key == Key.Enter && parameter.CanEdit) EditParameterInOutline(parameter);
            else if (e.Key == Key.F2 && parameter.CanRename) RenameParameterInOutline(parameter);
            else if (e.Key == Key.Delete && parameter.CanDelete) DeleteParameterInOutline(parameter);
            else return;
            e.Handled = true;
        };
        tree.Items.Add(root);
    }

    private ContextMenu ParameterMenu(TreeViewItem node, TemplateParameterInfo? parameter)
    {
        var menu = new ContextMenu();
        var items = new List<(MenuItem Item, Func<bool> Enabled)>();
        void Add(string header, string id, Func<bool> enabled, Action action)
        {
            var item = new MenuItem { Header = header };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            items.Add((item, enabled));
        }
        if (parameter != null)
        {
            Add("_Edit…", "RptStudioEditParameter", () => parameter.CanEdit, () => EditParameterInOutline(parameter));
            Add("_Rename…", "RptStudioRenameParameter", () => parameter.CanRename, () => RenameParameterInOutline(parameter));
            Add("_Delete", "RptStudioDeleteParameter", () => parameter.CanDelete, () => DeleteParameterInOutline(parameter));
            menu.Items.Add(new Separator());
        }
        Add("_New…", "RptStudioNewParameter", () => current.CanCreateParameter, () => EditParameterInOutline(null));
        menu.Opened += (_, _) =>
        {
            node.IsSelected = true;
            foreach (var (item, enabled) in items) item.IsEnabled = !SelectionReadOnly && enabled();
        };
        return menu;
    }

    private Window ParameterOwner => Window.GetWindow(this) ?? Application.Current.MainWindow;

    private void EditParameterInOutline(TemplateParameterInfo? parameter)
    {
        if (ShowParameterDefinition(parameter, ParameterOwner) is string name) FocusParameter(name);
    }

    private void RenameParameterInOutline(TemplateParameterInfo parameter)
    {
        if (ShowParameterRename(parameter, ParameterOwner) is string name) FocusParameter(name);
    }

    private void DeleteParameterInOutline(TemplateParameterInfo parameter)
    {
        if (ShowParameterDelete(parameter, ParameterOwner)) FocusParameter(null);
    }

    // After an edit the outline is new. Select the parameter again, or the Parameter Fields node.
    private void FocusParameter(string? name)
    {
        var root = tree.Items.OfType<TreeViewItem>().FirstOrDefault(n => ReferenceEquals(n.Tag, ParameterFieldsTag));
        if (root == null) return;
        var node = root.Items.OfType<TreeViewItem>().FirstOrDefault(n => n.Tag is TemplateParameterInfo p && p.Definition.Name == name) ?? root;
        node.IsSelected = true;
        FocusAfterDialog(node);
        node.BringIntoView();
    }

    private static string DescribeParameter(TemplateParameterInfo entry)
    {
        var d = entry.Definition;
        var lines = new List<string>();
        if (entry.CanEdit)
        {
            string line = ParameterTypeText(d.Type) + (d.ValueKind switch { "Range" => " · Range values", "DiscreteAndRange" => " · Discrete and range values", _ => "" });
            if (d.AllowMultipleValues) line += " · Multiple values";
            lines.Add(line);
            if (!string.IsNullOrEmpty(d.PromptText)) lines.Add("Prompt: " + d.PromptText);
        }
        lines.Add(entry.Uses is { Length: > 0 } uses ? "Used by: " + string.Join(", ", uses) + "." : "Not used in the report.");
        if (entry.ReadOnlyReason != null) lines.Add(entry.ReadOnlyReason);
        else if (entry.Restriction != null) lines.Add(entry.Restriction);
        return string.Join("\n", lines);
    }

    private string ParameterTitle(string title) =>
        documents.SelectedIndex > 0 && documents.SelectedItem is TemplateSubreport sub ? title + " · " + sub.Name : title;

    // A modal parameter dialog: content, a status line for the engine's message, and the buttons.
    private static (Window Window, StackPanel Content, Button Ok, Action<string> Status) ParameterDialog(Window? owner, string title, string id,
        double width, double height, string okText)
    {
        var window = FormatWindow(owner, title, id, width, height);
        var body = new DockPanel { Margin = new Thickness(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var ok = DialogButton(okText, id + "OK");
        ok.IsDefault = true;
        actions.Children.Add(ok);
        actions.Children.Add(DialogButton("Cancel", id + "Cancel", true));
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(status, id + "Status");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);
        UseDesignerTextColor(status);
        DockPanel.SetDock(status, Dock.Bottom);
        body.Children.Add(status);
        var content = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        window.Content = body;
        void ShowStatus(string message)
        {
            status.Text = message;
            if (message.Length > 0 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                UIElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        return (window, content, ok, ShowStatus);
    }

    private static Label ParameterLabel(string text, Control target, Thickness? margin = null)
    {
        var label = new Label { Content = text, Target = target, Padding = new Thickness(0, 2, 0, 2), Margin = margin ?? new Thickness(0, 6, 0, 0) };
        UseDesignerTextColor(label);
        return label;
    }

    private static T Named<T>(T element, string name, string id) where T : FrameworkElement
    {
        AutomationProperties.SetName(element, name);
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    private bool ParameterReportChanged(string? revision, string scope, Action<string> status)
    {
        if (RootLayout.Revision == revision && ParameterScope == scope) return false;
        status("The report changed. Reopen Parameter Fields.");
        return true;
    }

    // The Create New Parameter and Edit Parameter dialog. Returns the parameter's name after a change.
    private string? ShowParameterDefinition(TemplateParameterInfo? entry, Window? owner)
    {
        if (SelectionReadOnly || (entry == null ? !current.CanCreateParameter : !entry.CanEdit)) return null;
        CommitTextEdit();
        var original = entry?.Definition;
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        var (window, content, ok, status) = ParameterDialog(owner, original == null ? "Create New Parameter" : "Edit Parameter",
            "RptStudioParameterDialog", 600, 720, "OK");

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Rename changes the name, and the references to it, as one command.
        var name = Named(new TextBox { MaxLength = 255, Text = original?.Name ?? "", IsReadOnly = original != null }, "Name", "RptStudioParameterName");
        var type = Named(new ComboBox { MinWidth = 140 }, "Type", "RptStudioParameterType");
        foreach (var (value, text) in ParameterTypes) type.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        type.SelectedIndex = Math.Max(0, Array.FindIndex(ParameterTypes, t => t.Value == (original?.Type ?? "String")));
        var nameBlock = new StackPanel();
        nameBlock.Children.Add(ParameterLabel("_Name", name, new Thickness(0)));
        nameBlock.Children.Add(name);
        var typeBlock = new StackPanel();
        typeBlock.Children.Add(ParameterLabel("_Type", type, new Thickness(0)));
        typeBlock.Children.Add(type);
        Grid.SetColumn(typeBlock, 2);
        head.Children.Add(nameBlock);
        head.Children.Add(typeBlock);
        content.Children.Add(head);

        // List of Values: Value and Description rows that move up and down.
        var listPanel = new StackPanel { Margin = new Thickness(6) };
        content.Children.Add(new GroupBox { Header = "List of Values", Content = listPanel, Margin = new Thickness(0, 10, 0, 0) });
        var rowsPanel = new StackPanel();
        var rows = new List<ParameterValueRow>();
        var addValue = Named(new Button { Content = "Add va_lue", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 3, 0, 0) },
            "Add value", "RptStudioParameterAddValue");
        var valueHint = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        UseDesignerTextColor(valueHint);
        // Fetch and Import add rows to the list, or replace it. A refused or cancelled attempt leaves the rows as they are.
        Button ListButton(string text, string name, string id) =>
            Named(new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 3, 0, 0) }, name, id);
        var fetchSqlite = ListButton("Fetch from S_QLite…", "Fetch from SQLite", "RptStudioParameterFetchSqlite");
        var fetchSqlServer = ListButton("Fetch from SQL _Server…", "Fetch from SQL Server", "RptStudioParameterFetchSqlServer");
        var importFile = ListButton("Import CSV _file…", "Import CSV file", "RptStudioParameterImport");
        var replaceList = new CheckBox { Content = "Repl_ace the list instead of adding to it", Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetAutomationId(replaceList, "RptStudioParameterReplace");
        UseDesignerTextColor(replaceList);
        var listTools = new WrapPanel();
        listTools.Children.Add(addValue);
        listTools.Children.Add(fetchSqlite);
        listTools.Children.Add(fetchSqlServer);
        listTools.Children.Add(importFile);
        listPanel.Children.Add(rowsPanel);
        listPanel.Children.Add(listTools);
        listPanel.Children.Add(replaceList);
        listPanel.Children.Add(valueHint);
        void LayoutRows()
        {
            rowsPanel.Children.Clear();
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                string number = (i + 1).ToString(CultureInfo.InvariantCulture);
                Named(row.Value, "Value " + number, "RptStudioParameterValue" + number);
                Named(row.Description, "Description " + number, "RptStudioParameterDescription" + number);
                Named(row.Up, "Move value " + number + " up", "RptStudioParameterValueUp" + number);
                Named(row.Down, "Move value " + number + " down", "RptStudioParameterValueDown" + number);
                Named(row.Remove, "Remove value " + number, "RptStudioParameterValueRemove" + number);
                row.Up.IsEnabled = i > 0;
                row.Down.IsEnabled = i < rows.Count - 1;
                rowsPanel.Children.Add(row.Panel);
            }
        }
        void AddRow(string value, string? text, bool layout = true)
        {
            var row = new ParameterValueRow();
            row.Value.Text = value;
            row.Description.Text = text ?? "";
            foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto })
                row.Panel.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            UIElement[] cells = { row.Value, row.Description, row.Up, row.Down, row.Remove };
            for (int c = 0; c < cells.Length; c++) { Grid.SetColumn(cells[c], c); row.Panel.Children.Add(cells[c]); }
            row.Up.Click += (_, _) => Move(row, -1, row.Up);
            row.Down.Click += (_, _) => Move(row, 1, row.Down);
            row.Remove.Click += (_, _) =>
            {
                int index = rows.IndexOf(row);
                rows.RemoveAt(index);
                LayoutRows();
                if (rows.Count == 0) addValue.Focus();
                else rows[Math.Min(index, rows.Count - 1)].Value.Focus();
            };
            rows.Add(row);
            if (layout) LayoutRows();
        }
        void Move(ParameterValueRow row, int step, Button focus)
        {
            int index = rows.IndexOf(row);
            if (index + step < 0 || index + step >= rows.Count) return;
            rows.RemoveAt(index);
            rows.Insert(index + step, row);
            LayoutRows();
            if (focus.IsEnabled) focus.Focus();
            else row.Value.Focus();
        }
        foreach (var value in original?.Values ?? Array.Empty<TemplateParameterValue>()) AddRow(value.Value, value.Description, layout: false);
        LayoutRows();
        addValue.Click += (_, _) => { AddRow("", null); rows[rows.Count - 1].Value.Focus(); };

        // Value Options, in the order of SAP's dialog.
        var options = new Grid { Margin = new Thickness(6) };
        options.ColumnDefinitions.Add(new ColumnDefinition());
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        options.ColumnDefinitions.Add(new ColumnDefinition());
        content.Children.Add(new GroupBox { Header = "Value Options", Content = options, Margin = new Thickness(0, 10, 0, 0) });
        int optionRow = 0;
        void Place(FrameworkElement left, FrameworkElement? right = null, bool wide = false)
        {
            options.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(left, optionRow);
            if (wide) Grid.SetColumnSpan(left, 3);
            options.Children.Add(left);
            if (right != null) { Grid.SetRow(right, optionRow); Grid.SetColumn(right, 2); options.Children.Add(right); }
            optionRow++;
        }
        StackPanel Field(string label, Control control)
        {
            var block = new StackPanel();
            block.Children.Add(ParameterLabel(label, control));
            block.Children.Add(control);
            return block;
        }
        CheckBox Check(string text, string id, bool value)
        {
            var box = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 8, 0, 0) };
            AutomationProperties.SetAutomationId(box, id);
            UseDesignerTextColor(box);
            return box;
        }
        var panel = Named(new ComboBox(), "Show on (Viewer) Panel", "RptStudioParameterPanel");
        foreach (var (value, text) in ParameterPanels) panel.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        panel.SelectedIndex = Math.Max(0, Array.FindIndex(ParameterPanels, p => p.Value == (original?.ShowOnPanel ?? "None")));
        var prompt = Named(new TextBox { MaxLength = 65534, Text = original?.PromptText ?? "" }, "Prompt Text", "RptStudioParameterPrompt");
        var descriptionOnly = Check("Prompt With _Description Only", "RptStudioParameterDescriptionOnly", original?.DescriptionOnly == true);
        var optional = Check("_Optional Prompt", "RptStudioParameterOptional", original?.Optional == true);
        var defaultValue = Named(new TextBox { MaxLength = 65534, Text = original?.DefaultValue ?? "" }, "Default Value", "RptStudioParameterDefault");
        var custom = Check("Allow _custom values", "RptStudioParameterCustom", original?.AllowCustomValues ?? true);
        var multiple = Check("Allow _multiple values", "RptStudioParameterMultiple", original?.AllowMultipleValues == true);
        var discrete = Check("Allow d_iscrete values", "RptStudioParameterDiscrete", original?.ValueKind != "Range");
        var range = Check("Allow _range values", "RptStudioParameterRange", original?.ValueKind is "Range" or "DiscreteAndRange");
        string Whole(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        var minLength = Named(new TextBox { Text = Whole(original?.MinLength) }, "Min Length", "RptStudioParameterMinLength");
        var maxLength = Named(new TextBox { Text = Whole(original?.MaxLength) }, "Max Length", "RptStudioParameterMaxLength");
        var mask = Named(new TextBox { MaxLength = 65534, Text = original?.EditMask ?? "" }, "Edit Mask", "RptStudioParameterEditMask");
        var minValue = Named(new TextBox { MaxLength = 65534, Text = original?.MinValue ?? "" }, "Min Value", "RptStudioParameterMinValue");
        var maxValue = Named(new TextBox { MaxLength = 65534, Text = original?.MaxValue ?? "" }, "Max Value", "RptStudioParameterMaxValue");
        Place(Field("Show on (Vie_wer) Panel", panel), Field("_Prompt Text", prompt));
        Place(descriptionOnly, optional);
        var defaultBlock = Field("Default _Value", defaultValue);
        Place(defaultBlock, wide: true);
        if (entry?.StoredDefaultsNotice is string notice)
        {
            var note = new TextBlock { Text = notice, TextWrapping = TextWrapping.Wrap };
            UseDesignerTextColor(note);
            Place(note, wide: true);
        }
        Place(custom, multiple);
        Place(discrete, range);
        var lengthBlocks = (Field("Min Len_gth", minLength), Field("Max Lengt_h", maxLength));
        Place(lengthBlocks.Item1, lengthBlocks.Item2);
        var maskBlock = Field("_Edit Mask", mask);
        Place(maskBlock);
        var limitBlocks = (Field("Min Val_ue", minValue), Field("Ma_x Value", maxValue));
        Place(limitBlocks.Item1, limitBlocks.Item2);

        string TypeValue() => (type.SelectedItem as ComboBoxItem)?.Tag as string ?? "String";
        // A parameter of range values only has no default value.
        void KindChanged() => defaultBlock.IsEnabled = !(range.IsChecked == true && discrete.IsChecked != true);
        void TypeChanged()
        {
            string kind = TypeValue();
            bool allowsRange = ParameterTypeRules.AllowsRange(kind);
            lengthBlocks.Item1.Visibility = lengthBlocks.Item2.Visibility =
                ParameterTypeRules.AllowsLengthLimits(kind) ? Visibility.Visible : Visibility.Collapsed;
            maskBlock.Visibility = ParameterTypeRules.AllowsEditMask(kind) ? Visibility.Visible : Visibility.Collapsed;
            limitBlocks.Item1.Visibility = limitBlocks.Item2.Visibility =
                ParameterTypeRules.AllowsValueBounds(kind) ? Visibility.Visible : Visibility.Collapsed;
            range.IsEnabled = allowsRange;
            if (!allowsRange) { range.IsChecked = false; discrete.IsChecked = true; }
            valueHint.Text = kind switch
            {
                "Number" or "Currency" => "Enter numbers with a period, for example 1.5.",
                "Boolean" => "Enter true or false.",
                "Date" => "Enter dates as yyyy-MM-dd, for example 2024-01-15.",
                "Time" => "Enter times as HH:mm:ss, for example 08:30:00.",
                "DateTime" => "Enter dates and times as yyyy-MM-ddTHH:mm:ss, for example 2024-01-15T08:30:00.",
                _ => ""
            };
            valueHint.Visibility = valueHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            KindChanged();
            status("");
        }
        TypeChanged();
        type.SelectionChanged += (_, _) => TypeChanged();
        discrete.Click += (_, _) => KindChanged();
        range.Click += (_, _) => KindChanged();

        // One Fetch or Import at a time. Stop, Cancel and a refusal end it with the rows as they were.
        CancellationTokenSource? filling = null;
        var stop = Named(new Button { Content = "Stop", MinWidth = 75, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed }, "Stop fetching", "RptStudioParameterFetchStop");
        (ok.Parent as Panel)?.Children.Insert(0, stop);
        stop.Click += (_, _) => filling?.Cancel();
        window.Closed += (_, _) => filling?.Cancel();
        async Task FillAsync(string kind, Button origin)
        {
            if (filling != null) return;
            // Read the dialog before it is disabled: a disabled panel also disables the fields inside it.
            string valueType = TypeValue();
            bool lengths = ParameterTypeRules.AllowsLengthLimits(valueType), limits = ParameterTypeRules.AllowsValueBounds(valueType);
            if (!WholeNumber(minLength, "minimum length", lengths, out int? shortest) || !WholeNumber(maxLength, "maximum length", lengths, out int? longest)) return;
            var request = new TemplateParameterListRequest
            {
                Type = valueType, Replace = replaceList.IsChecked == true,
                Current = rows.Select(r => new TemplateParameterValue { Value = r.Value.Text, Description = r.Description.Text.Length == 0 ? null : r.Description.Text }).ToArray(),
                DefaultValue = defaultBlock.IsEnabled && defaultValue.Text.Length > 0 ? defaultValue.Text : null,
                MinValue = Bound(minValue), MaxValue = Bound(maxValue), MinLength = shortest, MaxLength = longest
            };
            string? Bound(TextBox box) => limits && box.Text.Length > 0 ? box.Text : null;
            using var pending = new CancellationTokenSource();
            filling = pending;
            content.IsEnabled = ok.IsEnabled = false;
            stop.Visibility = Visibility.Visible;
            status("");
            try
            {
                var source = kind switch
                {
                    "csv" => ChooseListFile(window),
                    "sqlite" => await ChooseSqliteListAsync(window, pending.Token),
                    _ => ChooseSqlServerList(window, pending.Token)
                };
                if (pending.IsCancellationRequested) { status("Fetch stopped. The list is unchanged."); return; }
                if (source == null) { status("Nothing was added. The list is unchanged."); return; }
                status(kind == "csv" ? "Reading the file…" : "Reading values…");
                request.Source = source;
                var answer = await EngineClient.FillParameterListAsync(request, pending.Token);
                if (pending.IsCancellationRequested) { status("Fetch stopped. The list is unchanged."); return; }
                rows.Clear();
                foreach (var value in answer.Values) AddRow(value.Value, value.Description, layout: false);
                LayoutRows();
                status(answer.Message);
            }
            catch (OperationCanceledException) { status("Fetch stopped. The list is unchanged."); }
            catch (Exception ex) { status(pending.IsCancellationRequested ? "Fetch stopped. The list is unchanged." : ex.Message); }
            finally
            {
                filling = null;
                content.IsEnabled = ok.IsEnabled = true;
                stop.Visibility = Visibility.Collapsed;
                if (window.IsVisible) origin.Focus();
            }
        }
        fetchSqlite.Click += (_, _) => _ = FillAsync("sqlite", fetchSqlite);
        fetchSqlServer.Click += (_, _) => _ = FillAsync("sqlserver", fetchSqlServer);
        importFile.Click += (_, _) => _ = FillAsync("csv", importFile);

        string? result = null;
        ok.Click += (_, _) =>
        {
            string kind = TypeValue();
            if (discrete.IsChecked != true && range.IsChecked != true) { status("Allow discrete values, range values, or both."); discrete.Focus(); return; }
            bool lengths = ParameterTypeRules.AllowsLengthLimits(kind), masks = ParameterTypeRules.AllowsEditMask(kind), limits = ParameterTypeRules.AllowsValueBounds(kind);
            if (!WholeNumber(minLength, "minimum length", lengths, out int? shortest) || !WholeNumber(maxLength, "maximum length", lengths, out int? longest)) return;
            string? Optional(TextBox box) => box.Text.Length == 0 ? null : box.Text;
            var definition = new TemplateParameterDefinition
            {
                Name = name.Text, Type = kind, PromptText = prompt.Text, DescriptionOnly = descriptionOnly.IsChecked == true,
                Optional = optional.IsChecked == true, AllowCustomValues = custom.IsChecked == true, AllowMultipleValues = multiple.IsChecked == true,
                ValueKind = range.IsChecked == true ? (discrete.IsChecked == true ? "DiscreteAndRange" : "Range") : "Discrete",
                Values = rows.Where(r => r.Value.Text.Length > 0 || r.Description.Text.Length > 0)
                    .Select(r => new TemplateParameterValue { Value = r.Value.Text, Description = r.Description.Text.Length == 0 ? null : r.Description.Text }).ToArray(),
                DefaultValue = defaultBlock.IsEnabled ? Optional(defaultValue) : null,
                MinLength = shortest, MaxLength = longest, EditMask = masks ? mask.Text : "",
                MinValue = limits ? Optional(minValue) : null, MaxValue = limits ? Optional(maxValue) : null,
                ShowOnPanel = (panel.SelectedItem as ComboBoxItem)?.Tag as string ?? "None"
            };
            if (original != null && definition.SameAs(original)) { window.DialogResult = false; return; }
            if (ParameterReportChanged(revision, scope, status)) return;
            var change = new TemplateParameterChange { Scope = scope, Action = original == null ? "Create" : "Edit", Name = original?.Name, Definition = definition };
            if (setParameter(change) is string error) { status(error); (original == null ? (Control)name : type).Focus(); return; }
            result = definition.Name;
            window.DialogResult = true;
        };
        bool WholeNumber(TextBox box, string what, bool used, out int? value)
        {
            value = null;
            if (!used || box.Text.Trim().Length == 0) return true;
            if (int.TryParse(box.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number)) { value = number; return true; }
            status("Enter the " + what + " as a whole number.");
            box.Focus();
            return false;
        }
        window.ContentRendered += (_, _) => { if (original == null) name.Focus(); else type.Focus(); };
        window.ShowDialog();
        return result;
    }

    // Rename Parameter Field. Returns the new name after a change.
    private string? ShowParameterRename(TemplateParameterInfo entry, Window? owner)
    {
        if (SelectionReadOnly || !entry.CanRename) return null;
        CommitTextEdit();
        string oldName = entry.Definition.Name, scope = ParameterScope;
        string? revision = RootLayout.Revision;
        var (window, content, ok, status) = ParameterDialog(owner, "Rename Parameter Field", "RptStudioRenameParameterDialog", 420, 230, "OK");
        var name = Named(new TextBox { MaxLength = 255, Text = oldName }, "Name", "RptStudioRenameParameterName");
        content.Children.Add(ParameterLabel("_Name", name, new Thickness(0)));
        content.Children.Add(name);
        if (entry.Uses is { Length: > 0 })
        {
            var note = new TextBlock { Text = "The formulas, selection formulas and placed fields that use the parameter keep using it under the new name.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            UseDesignerTextColor(note);
            content.Children.Add(note);
        }
        string? result = null;
        ok.Click += (_, _) =>
        {
            if (name.Text == oldName) { window.DialogResult = false; return; }
            if (ParameterReportChanged(revision, scope, status)) return;
            if (setParameter(new TemplateParameterChange { Scope = scope, Action = "Rename", Name = oldName, NewName = name.Text }) is string error)
            { status(error); name.Focus(); return; }
            result = name.Text;
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => { name.Focus(); name.SelectAll(); };
        window.ShowDialog();
        return result;
    }

    // Delete Parameter Field. The engine deletes the parameter's placed fields with it.
    private bool ShowParameterDelete(TemplateParameterInfo entry, Window? owner)
    {
        if (SelectionReadOnly || !entry.CanDelete) return false;
        CommitTextEdit();
        string name = entry.Definition.Name, scope = ParameterScope;
        string? revision = RootLayout.Revision;
        var (window, content, ok, status) = ParameterDialog(owner, "Delete Parameter Field", "RptStudioDeleteParameterDialog", 420, 210, "Delete");
        var question = new TextBlock { Text = "Delete the parameter field " + name + "?", TextWrapping = TextWrapping.Wrap };
        UseDesignerTextColor(question);
        content.Children.Add(question);
        if (entry.PlacedCount > 0)
        {
            var placed = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
                Text = entry.PlacedCount == 1 ? "Its field on the report is deleted with it."
                    : "Its " + entry.PlacedCount.ToString(CultureInfo.InvariantCulture) + " fields on the report are deleted with it." };
            UseDesignerTextColor(placed);
            content.Children.Add(placed);
        }
        bool deleted = false;
        ok.Click += (_, _) =>
        {
            if (ParameterReportChanged(revision, scope, status)) return;
            if (setParameter(new TemplateParameterChange { Scope = scope, Action = "Delete", Name = name }) is string error) { status(error); return; }
            deleted = true;
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => ok.Focus();
        window.ShowDialog();
        return deleted;
    }

    // Report > Parameter Fields…: the list of the report on show with New…, Edit…, Rename… and Delete.
    private void OpenParameterFields()
    {
        if (current.ParameterDefinitions == null) return;
        CommitTextEdit();
        var window = FormatWindow(ParameterOwner, ParameterTitle("Parameter Fields"), "RptStudioParameterFieldsWindow", 440, 380);
        var body = new DockPanel { Margin = new Thickness(14) };
        var close = DialogButton("Close", "RptStudioParameterFieldsClose", true);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.Margin = new Thickness(0, 10, 0, 0);
        DockPanel.SetDock(close, Dock.Bottom);
        body.Children.Add(close);
        var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(detail, "RptStudioParameterDetail");
        AutomationProperties.SetLiveSetting(detail, AutomationLiveSetting.Polite);
        UseDesignerTextColor(detail);
        DockPanel.SetDock(detail, Dock.Bottom);
        body.Children.Add(detail);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(commands, Dock.Bottom);
        body.Children.Add(commands);
        var list = Named(new ListBox { MinHeight = 120 }, "Parameter fields", "RptStudioParameterList");
        body.Children.Add(list);
        window.Content = body;
        Button Command(string text, string id)
        {
            var button = DialogButton(text, id);
            button.Margin = new Thickness(0, 0, 6, 0);
            commands.Children.Add(button);
            return button;
        }
        var create = Command("_New…", "RptStudioParameterFieldsNew");
        var edit = Command("_Edit…", "RptStudioParameterFieldsEdit");
        var rename = Command("_Rename…", "RptStudioParameterFieldsRename");
        var remove = Command("_Delete", "RptStudioParameterFieldsDelete");
        TemplateParameterInfo? Selected() => (list.SelectedItem as ListBoxItem)?.Tag as TemplateParameterInfo;
        void Update()
        {
            var entry = Selected();
            bool editable = !SelectionReadOnly;
            create.IsEnabled = editable && current.CanCreateParameter;
            edit.IsEnabled = editable && entry?.CanEdit == true;
            rename.IsEnabled = editable && entry?.CanRename == true;
            remove.IsEnabled = editable && entry?.CanDelete == true;
            detail.Text = entry != null ? DescribeParameter(entry)
                : current.CanCreateParameter ? "The report has no parameter fields." : current.ParameterReadOnlyReason ?? "";
        }
        void Refresh(string? name, bool focus = true)
        {
            int previous = list.SelectedIndex;
            list.Items.Clear();
            foreach (var entry in current.ParameterDefinitions ?? Array.Empty<TemplateParameterInfo>())
            {
                string text = entry.Definition.Name + (entry.CanEdit ? " · " + ParameterTypeText(entry.Definition.Type) : " · read only");
                var item = new ListBoxItem { Content = text, Tag = entry };
                AutomationProperties.SetName(item, text);
                list.Items.Add(item);
            }
            int index = list.Items.Cast<ListBoxItem>().ToList().FindIndex(i => ((TemplateParameterInfo)i.Tag).Definition.Name == name);
            list.SelectedIndex = index >= 0 ? index : Math.Min(Math.Max(previous, 0), list.Items.Count - 1);
            Update();
            if (focus) FocusList();
        }
        void FocusList()
        {
            // Refresh replaced the items, often just after a nested dialog closed. A new item joins the
            // visual tree only in the next layout pass and cannot take keyboard focus before it.
            if (list.SelectedItem is ListBoxItem selected) { list.UpdateLayout(); selected.Focus(); list.ScrollIntoView(selected); }
            else if (create.IsEnabled) create.Focus();
            else close.Focus();
        }
        void Run(Func<string?> command)
        {
            string? name = command();
            if (name != null) Refresh(name);
            else (list.SelectedItem as ListBoxItem)?.Focus();
        }
        create.Click += (_, _) => Run(() => ShowParameterDefinition(null, window));
        edit.Click += (_, _) => { if (Selected() is { } entry) Run(() => ShowParameterDefinition(entry, window)); };
        rename.Click += (_, _) => { if (Selected() is { } entry) Run(() => ShowParameterRename(entry, window)); };
        remove.Click += (_, _) =>
        {
            if (Selected() is not { } entry) return;
            var names = (current.ParameterDefinitions ?? Array.Empty<TemplateParameterInfo>()).Select(p => p.Definition.Name).ToList();
            int index = names.IndexOf(entry.Definition.Name);
            string? next = index + 1 < names.Count ? names[index + 1] : index > 0 ? names[index - 1] : null;
            if (ShowParameterDelete(entry, window)) Refresh(next);
            else (list.SelectedItem as ListBoxItem)?.Focus();
        };
        list.SelectionChanged += (_, _) => Update();
        list.MouseDoubleClick += (_, _) => { if (edit.IsEnabled) edit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
        list.KeyDown += (_, e) =>
        {
            Button? target = e.Key switch { Key.Enter => edit, Key.Delete => remove, Key.F2 => rename, _ => null };
            if (target is not { IsEnabled: true }) return;
            e.Handled = true;
            target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        Refresh(null, false);
        window.ContentRendered += (_, _) => FocusList();
        window.ShowDialog();
    }
}
