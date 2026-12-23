using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private static readonly object RunningTotalFieldsTag = new();
    private readonly Func<TemplateNewRunningTotal, string?> insertRunningTotal;
    private readonly Func<TemplateRunningTotalChange, string?> setRunningTotal;

    private void AddRunningTotalOutline(TemplateLayout layout)
    {
        var fields = layout.ReportFields.Where(f => f.Kind == "Running total").ToArray();
        var entries = layout.RunningTotalEntries ?? Array.Empty<TemplateRunningTotalEntry>();
        if (layout.RunningTotalOptions == null && fields.Length == 0 && entries.Length == 0) return;
        var entryByName = entries.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        var root = new TreeViewItem { Header = "Running Total Fields", IsExpanded = true, Tag = RunningTotalFieldsTag };
        AutomationProperties.SetAutomationId(root, "RptStudioRunningTotalFields");
        root.ContextMenu = RunningTotalMenu(root, null);
        if (layout.RunningTotalOptions != null)
        {
            var create = DialogButton("New running total…", "RptStudioNewRunningTotal");
            create.IsEnabled = !SelectionReadOnly;
            create.Click += (_, _) => CreateRunningTotal();
            root.Items.Add(create);
        }
        foreach (var field in fields)
        {
            string rawName = field.Source.TrimStart('#');
            entryByName.TryGetValue(rawName, out var entry);
            var node = new TreeViewItem
            {
                Header = field.Source,
                Tag = entry ?? (object)field.Source,
                IsEnabled = !SelectionReadOnly && (fieldTool.IsEnabled || entry is { CanEdit: true } or { CanRename: true } or { CanDelete: true })
            };
            AutomationProperties.SetAutomationId(node, "RptStudioRunningTotal" + rawName);
            AutomationProperties.SetHelpText(node, entry != null ? DescribeRunningTotal(entry) : "Double-click or press Enter to place this running total.");
            node.ContextMenu = RunningTotalMenu(node, entry, field.Source);
            node.Selected += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, node)) return;
                description.Text = entry != null ? field.Source + "\n" + DescribeRunningTotal(entry) : field.Source;
            };
            node.MouseDoubleClick += (_, e) => { e.Handled = true; ChooseRunningTotal(field.Source); };
            node.KeyDown += (_, e) =>
            {
                if (SelectionReadOnly) return;
                if (e.Key == Key.Enter) { e.Handled = true; ChooseRunningTotal(field.Source); }
                else if (e.Key == Key.F2 && entry is { CanRename: true }) { e.Handled = true; RenameRunningTotal(entry); }
                else if (e.Key == Key.Delete && entry is { CanDelete: true }) { e.Handled = true; DeleteRunningTotal(entry); }
            };
            root.Items.Add(node);
        }
        tree.Items.Add(root);
    }

    private static string DescribeRunningTotal(TemplateRunningTotalEntry entry)
    {
        var lines = new List<string> { entry.Function + " · " + entry.Field };
        lines.Add(entry.Uses is { Length: > 0 } uses ? "Used by: " + string.Join(", ", uses) + "." : "Not used in the report.");
        if (entry.ReadOnlyReason is { Length: > 0 } readOnlyReason) lines.Add(readOnlyReason);
        if (entry.Restriction is { Length: > 0 } restriction) lines.Add(restriction);
        return string.Join("\n", lines);
    }

    private ContextMenu RunningTotalMenu(TreeViewItem node, TemplateRunningTotalEntry? entry, string? source = null)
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
        if (source != null)
            Add("_Place field", "RptStudioPlaceRunningTotal", () => fieldTool.IsEnabled, () => ChooseRunningTotal(source));
        if (entry != null)
        {
            Add("_Edit…", "RptStudioEditRunningTotal", () => entry.CanEdit && current.RunningTotalOptions != null, () => EditRunningTotal(entry));
            Add("_Rename…", "RptStudioRenameRunningTotal", () => entry.CanRename, () => RenameRunningTotal(entry));
            Add("_Delete", "RptStudioDeleteRunningTotal", () => entry.CanDelete, () => DeleteRunningTotal(entry));
            menu.Items.Add(new Separator());
        }
        Add("_New…", "RptStudioNewRunningTotalMenu", () => current.RunningTotalOptions != null, CreateRunningTotal);
        menu.Opened += (_, _) =>
        {
            node.IsSelected = true;
            foreach (var (item, enabled) in items) item.IsEnabled = !SelectionReadOnly && enabled();
        };
        return menu;
    }

    private void FocusRunningTotal(string? name)
    {
        var root = tree.Items.OfType<TreeViewItem>().FirstOrDefault(n => ReferenceEquals(n.Tag, RunningTotalFieldsTag));
        if (root == null) return;
        var node = name == null ? root : root.Items.OfType<TreeViewItem>()
            .FirstOrDefault(n => n.IsEnabled && n.Tag is TemplateRunningTotalEntry e && e.Name == name) ?? root;
        node.IsSelected = true;
        FocusAfterDialog(node);
    }

    private bool ChooseRunningTotal(string source)
    {
        if (SelectionReadOnly || !fieldTool.IsEnabled) return false;
        var choice = fieldPicker.Items.OfType<TemplateFieldChoice>().FirstOrDefault(f => f.Kind == "Running total" && f.Source == source);
        if (choice == null) return false;
        fieldPicker.SelectedItem = choice;
        fieldTool.IsChecked = true;
        return fieldPicker.Focus();
    }

    private void CreateRunningTotal() => ShowRunningTotalDialog(null);

    private void EditRunningTotal(TemplateRunningTotalEntry entry) => ShowRunningTotalDialog(entry);

    private void ShowRunningTotalDialog(TemplateRunningTotalEntry? existing)
    {
        if (SelectionReadOnly || current.RunningTotalOptions is not { } options) return;
        CommitTextEdit();
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        bool editing = existing != null;
        const string id = "RptStudioRunningTotal";
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, editing ? "Edit Running Total" : "Create Running Total",
            id, 460, 640, editing ? "Save" : "Create");
        var name = Named(new TextBox { MaxLength = 255, Text = existing?.Name ?? "", IsReadOnly = editing }, "Running total name", id + "Name");
        var field = Named(new ComboBox { ItemsSource = options.Sources, DisplayMemberPath = "Source" }, "Field to summarize", id + "Field");
        var operation = Named(new ComboBox(), "Type of summary", id + "Function");
        var parameter = Named(new TextBox(), "Rank", id + "Parameter");
        var second = Named(new ComboBox
        {
            ItemsSource = options.Sources.Where(s => s.Numeric).Select(s => s.Source).ToArray(), SelectedIndex = 0
        }, "Second field", id + "SecondField");
        void Add(string caption, Control control)
        {
            content.Children.Add(ParameterLabel(caption, control));
            content.Children.Add(control);
        }
        Add("Running total _name", name);
        Add("_Field to summarize", field);
        Add("_Type of summary", operation);
        var argument = ParameterLabel("", parameter);
        content.Children.Add(argument);
        content.Children.Add(parameter);
        content.Children.Add(second);

        // The formula item of a condition, with its text and syntax boxes.
        var formulas = new Dictionary<ComboBox, (ComboBoxItem Item, TextBox Text, ComboBox Syntax)>();
        ComboBox Condition(string caption, string initial, TemplateRunningTotalWhen? initialWhen)
        {
            var choice = Named(new ComboBox(), caption, id + caption);
            choice.Items.Add(new ComboBoxItem { Content = initial });
            int selectedIndex = 0;
            for (int i = 0; i < current.Groups.Length; i++)
            {
                var item = new ComboBoxItem { Content = $"On change of group {i + 1} · {current.Groups[i].Field}",
                    Tag = new TemplateRunningTotalWhen { Group = i + 1 } };
                if (initialWhen?.Group == i + 1) selectedIndex = choice.Items.Count;
                choice.Items.Add(item);
            }
            // A change of a formula field is not offered.
            foreach (var source in options.Sources.Where(s => !s.Source.StartsWith("@", StringComparison.Ordinal)))
            {
                var item = new ComboBoxItem { Content = "On change of " + source.Source,
                    Tag = new TemplateRunningTotalWhen { Field = source.Source } };
                if (initialWhen?.Field != null && string.Equals(initialWhen.Field, source.Source, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = choice.Items.Count;
                choice.Items.Add(item);
            }
            // A condition formula returns True for each record that counts or starts the total over.
            var formulaItem = new ComboBoxItem { Content = "Use a formula" };
            if (initialWhen?.Formula != null) selectedIndex = choice.Items.Count;
            choice.Items.Add(formulaItem);
            choice.SelectedIndex = selectedIndex;
            Add("_" + caption, choice);
            var text = Named(new TextBox
            {
                AcceptsReturn = true, MaxLength = 65534, MinLines = 2, MaxLines = 4, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Text = initialWhen?.Formula ?? ""
            }, caption + " formula", id + caption + "Formula");
            var syntax = Named(new ComboBox { ItemsSource = new[] { "Crystal", "Basic" } }, caption + " syntax", id + caption + "Syntax");
            syntax.SelectedItem = initialWhen?.Syntax == "Basic" ? "Basic" : "Crystal";
            var textLabel = ParameterLabel(caption + " formula", text);
            var syntaxLabel = ParameterLabel(caption + " syntax", syntax);
            content.Children.Add(textLabel);
            content.Children.Add(text);
            content.Children.Add(syntaxLabel);
            content.Children.Add(syntax);
            void Show()
            {
                var visibility = ReferenceEquals(choice.SelectedItem, formulaItem) ? Visibility.Visible : Visibility.Collapsed;
                foreach (var element in new FrameworkElement[] { textLabel, text, syntaxLabel, syntax }) element.Visibility = visibility;
            }
            choice.SelectionChanged += (_, _) => { status(""); Show(); };
            text.TextChanged += (_, _) => status("");
            Show();
            formulas[choice] = (formulaItem, text, syntax);
            return choice;
        }
        var evaluate = Condition("Evaluate", "For each record", existing?.Evaluate);
        var reset = Condition("Reset", "Never", existing?.Reset);
        if (!editing && fieldTool.IsEnabled)
        {
            var note = new TextBlock { Text = "After you create the total, click a report section to place it.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            UseDesignerTextColor(note);
            content.Children.Add(note);
        }
        name.TextChanged += (_, _) => status("");
        parameter.TextChanged += (_, _) => status("");
        second.SelectionChanged += (_, _) => status("");
        operation.SelectionChanged += (_, _) =>
        {
            if (operation.SelectedItem is not TemplateSummaryFunction function) return;
            status("");
            bool number = function.Argument is "Rank" or "Percentile";
            var caption = function.Argument switch
            {
                "Weight" => "Weight field", "SecondField" => "Second field", "Rank" => "Rank",
                "Percentile" => "Percentile (0–100)", _ => ""
            };
            argument.Content = caption;
            argument.Visibility = caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            argument.Target = number ? parameter : second;
            AutomationProperties.SetName(argument.Target, caption);
            parameter.Visibility = number ? Visibility.Visible : Visibility.Collapsed;
            second.Visibility = !number ? argument.Visibility : Visibility.Collapsed;
            if (number && !Equals(parameter.Tag, function.Argument))
            {
                parameter.Tag = function.Argument;
                parameter.Text = function.Argument == "Rank" ? "2" : "50";
            }
        };
        field.SelectionChanged += (_, _) =>
        {
            if (field.SelectedItem is not TemplateSummarySource source) return;
            var selected = operation.SelectedItem as TemplateSummaryFunction;
            var choices = options.Functions.Where(f => source.Numeric || !f.NumericOnly).ToArray();
            operation.ItemsSource = choices;
            operation.SelectedItem = choices.FirstOrDefault(f => f == selected) ?? choices[0];
        };
        if (existing != null)
        {
            int fieldIndex = Array.FindIndex(options.Sources, s => string.Equals(s.Source, existing.Field, StringComparison.OrdinalIgnoreCase));
            field.SelectedIndex = Math.Max(0, fieldIndex);
            var existingFn = operation.Items.OfType<TemplateSummaryFunction>().FirstOrDefault(f => f.Name == existing.Function);
            if (existingFn != null) operation.SelectedItem = existingFn;
            if (existing.Parameter is int p) parameter.Text = p.ToString(CultureInfo.InvariantCulture);
            if (existing.SecondaryField != null) second.SelectedItem = existing.SecondaryField;
        }
        else
        {
            field.SelectedIndex = Math.Max(0, Array.FindIndex(options.Sources, s => s.Numeric));
        }
        TemplateRunningTotalWhen? Read(ComboBox choice) =>
            formulas.TryGetValue(choice, out var formula) && ReferenceEquals(choice.SelectedItem, formula.Item)
                ? new TemplateRunningTotalWhen { Formula = formula.Text.Text, Syntax = formula.Syntax.SelectedItem as string ?? "Crystal" }
                : (choice.SelectedItem as ComboBoxItem)?.Tag as TemplateRunningTotalWhen;
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision || scope != ParameterScope)
            {
                status($"The report changed. Reopen {(editing ? "Edit" : "Create")} Running Total.");
                return;
            }
            if (field.SelectedItem is not TemplateSummarySource source || operation.SelectedItem is not TemplateSummaryFunction function) return;
            var total = new TemplateNewRunningTotal { Scope = scope, Name = name.Text.Trim(), Field = source.Source,
                Function = function.Name, Evaluate = Read(evaluate), Reset = Read(reset) };
            if (function.Argument is "Rank" or "Percentile")
            {
                if (!int.TryParse(parameter.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                {
                    status("Enter a whole number.");
                    parameter.Focus();
                    return;
                }
                total.Parameter = n;
            }
            if (function.Argument is "SecondField" or "Weight") total.SecondaryField = second.SelectedItem as string;
            string? error = editing
                ? setRunningTotal(new TemplateRunningTotalChange { Scope = scope, Action = "Edit", Name = existing!.Name, Definition = total })
                : insertRunningTotal(total);
            if (error is string message) { status(message); (editing ? (Control)field : name).Focus(); return; }
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => (editing ? (Control)field : name).Focus();
        if (window.ShowDialog() == true)
        {
            if (editing) FocusRunningTotal(existing!.Name);
            else if (!ChooseRunningTotal("#" + name.Text.Trim())) FocusRunningTotal(name.Text.Trim());
        }
    }

    private void RenameRunningTotal(TemplateRunningTotalEntry entry)
    {
        if (SelectionReadOnly || !entry.CanRename) return;
        CommitTextEdit();
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        const string id = "RptStudioRenameRunningTotal";
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, "Rename Running Total", id, 420, 230, "OK");
        var input = Named(new TextBox { MaxLength = 255, Text = entry.Name }, "Name", id + "Name");
        content.Children.Add(ParameterLabel("_Name", input));
        content.Children.Add(input);
        if (entry.Uses is { Length: > 0 })
        {
            var note = new TextBlock { Text = "The formulas, formatting formulas and placed fields that use this running total keep using it under the new name.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            UseDesignerTextColor(note);
            content.Children.Add(note);
        }
        input.TextChanged += (_, _) => status("");
        string? renamed = null;
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision || scope != ParameterScope)
            {
                status("The report changed. Reopen Rename Running Total.");
                return;
            }
            string next = input.Text.Trim();
            if (next == entry.Name) { window.DialogResult = false; return; }
            if (setRunningTotal(new TemplateRunningTotalChange { Scope = scope, Action = "Rename", Name = entry.Name, NewName = next }) is string error)
            {
                status(error);
                input.Focus();
                return;
            }
            renamed = next;
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => { input.Focus(); input.SelectAll(); };
        if (window.ShowDialog() == true && renamed != null) FocusRunningTotal(renamed);
    }

    private void DeleteRunningTotal(TemplateRunningTotalEntry entry)
    {
        if (SelectionReadOnly) return;
        CommitTextEdit();
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        const string id = "RptStudioDeleteRunningTotal";
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, "Delete Running Total", id, 420, 220, "Delete");
        var prompt = new TextBlock { Text = $"Delete the running total {entry.Name}?", TextWrapping = TextWrapping.Wrap };
        UseDesignerTextColor(prompt);
        content.Children.Add(prompt);
        if (entry.PlacedCount > 0)
        {
            var note = new TextBlock
            {
                Text = entry.PlacedCount == 1 ? "Its field on the report is deleted with it."
                    : $"Its {entry.PlacedCount} fields on the report are deleted with it.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };
            UseDesignerTextColor(note);
            content.Children.Add(note);
        }
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision || scope != ParameterScope)
            {
                status("The report changed. Reopen Delete Running Total.");
                return;
            }
            if (setRunningTotal(new TemplateRunningTotalChange { Scope = scope, Action = "Delete", Name = entry.Name }) is string error)
            {
                status(error);
                ok.Focus();
                return;
            }
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => ok.Focus();
        if (window.ShowDialog() == true) FocusRunningTotal(null);
    }
}
