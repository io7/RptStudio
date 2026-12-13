using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Func<TemplateNewRunningTotal, string?> insertRunningTotal;

    private void AddRunningTotalOutline(TemplateLayout layout)
    {
        var fields = layout.ReportFields.Where(f => f.Kind == "Running total").ToArray();
        if (layout.RunningTotalOptions == null && fields.Length == 0) return;
        var root = new TreeViewItem { Header = "Running Total Fields", IsExpanded = true };
        AutomationProperties.SetAutomationId(root, "RptStudioRunningTotalFields");
        if (layout.RunningTotalOptions != null)
        {
            var create = DialogButton("New running total…", "RptStudioNewRunningTotal");
            create.IsEnabled = !SelectionReadOnly;
            create.Click += (_, _) => CreateRunningTotal();
            root.Items.Add(create);
        }
        foreach (var field in fields)
        {
            var node = new TreeViewItem { Header = field.Source, IsEnabled = !SelectionReadOnly && fieldTool.IsEnabled };
            AutomationProperties.SetHelpText(node, "Double-click or press Enter to place this running total.");
            node.MouseDoubleClick += (_, e) => { e.Handled = true; ChooseRunningTotal(field.Source); };
            node.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                ChooseRunningTotal(field.Source);
            };
            root.Items.Add(node);
        }
        tree.Items.Add(root);
    }

    private void ChooseRunningTotal(string source)
    {
        if (SelectionReadOnly || !fieldTool.IsEnabled) return;
        var choice = fieldPicker.Items.OfType<TemplateFieldChoice>().FirstOrDefault(f => f.Kind == "Running total" && f.Source == source);
        if (choice == null) return;
        fieldPicker.SelectedItem = choice;
        fieldTool.IsChecked = true;
        fieldPicker.Focus();
    }

    private void CreateRunningTotal()
    {
        if (SelectionReadOnly || current.RunningTotalOptions is not { } options) return;
        CommitTextEdit();
        string scope = ParameterScope;
        string? revision = RootLayout.Revision;
        const string id = "RptStudioRunningTotal";
        var (window, content, ok, status) = ParameterDialog(ParameterOwner, "Create Running Total", id, 460, 570, "Create");
        var name = Named(new TextBox { MaxLength = 255 }, "Running total name", id + "Name");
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

        ComboBox Condition(string caption, string initial)
        {
            var choice = Named(new ComboBox(), caption, id + caption);
            choice.Items.Add(new ComboBoxItem { Content = initial });
            for (int i = 0; i < current.Groups.Length; i++)
                choice.Items.Add(new ComboBoxItem { Content = $"On change of group {i + 1} · {current.Groups[i].Field}",
                    Tag = new TemplateRunningTotalWhen { Group = i + 1 } });
            foreach (var source in options.Sources)
                choice.Items.Add(new ComboBoxItem { Content = "On change of " + source.Source,
                    Tag = new TemplateRunningTotalWhen { Field = source.Source } });
            choice.SelectedIndex = 0;
            choice.SelectionChanged += (_, _) => status("");
            Add("_" + caption, choice);
            return choice;
        }
        var evaluate = Condition("Evaluate", "For each record");
        var reset = Condition("Reset", "Never");
        if (fieldTool.IsEnabled)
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
        field.SelectedIndex = Math.Max(0, Array.FindIndex(options.Sources, s => s.Numeric));
        TemplateRunningTotalWhen? Read(ComboBox choice) => (choice.SelectedItem as ComboBoxItem)?.Tag as TemplateRunningTotalWhen;
        ok.Click += (_, _) =>
        {
            if (revision != RootLayout.Revision || scope != ParameterScope)
            {
                status("The report changed. Reopen Create Running Total.");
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
            if (insertRunningTotal(total) is string error) { status(error); name.Focus(); return; }
            window.DialogResult = true;
        };
        window.ContentRendered += (_, _) => name.Focus();
        if (window.ShowDialog() == true) ChooseRunningTotal("#" + name.Text.Trim());
    }
}
