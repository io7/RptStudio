using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private readonly Button scriptsButton = new() { Content = "Formula Workshop", Margin = new Thickness(3) };

    private void OpenWorkshop(Func<TemplateScript, Task<string>> check, Func<TemplateScript, bool> apply)
    {
        var report = current;
        string scope = Selection.Scope;
        var window = new Window { Title = "Formula Workshop", Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = Math.Min(760, SystemParameters.WorkArea.Width),
            Height = Math.Min(600, SystemParameters.WorkArea.Height), MinWidth = 380, MinHeight = 350 };
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(window, true);
        window.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        UseDesignerTextColor(window);
        var form = new DockPanel { Margin = new Thickness(18) };
        window.Content = form;
        var fields = new StackPanel();
        DockPanel.SetDock(fields, Dock.Top);
        form.Children.Add(fields);
        var scripts = new ComboBox();
        Labelled(fields, "Script", scripts, "RptStudioScriptList");
        if (report.CanCreateScript) scripts.Items.Add("New formula field");
        foreach (var item in report.Scripts) scripts.Items.Add(item);
        var name = new TextBox { MaxLength = 127 };
        Labelled(fields, "Name", name, "RptStudioScriptName");
        var settings = new WrapPanel();
        fields.Children.Add(settings);
        var language = new ComboBox { MinWidth = 120, ItemsSource = new[] { "Crystal", "Basic" } };
        var result = new ComboBox { MinWidth = 145, ItemsSource = new[] { "Auto", "Number", "Currency", "Boolean", "Date", "Time", "DateTime", "String" } };
        Labelled(settings, "Syntax", language, "RptStudioScriptSyntax");
        Labelled(settings, "Result type", result, "RptStudioScriptType");
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        form.Children.Add(buttons);
        var checkButton = Button("Check formula", "RptStudioScriptCheck");
        var applyButton = Button("Apply to report", "RptStudioScriptApply");
        var cancel = Button("Close", "RptStudioScriptClose");
        cancel.IsCancel = true;
        buttons.Children.Add(checkButton);
        buttons.Children.Add(applyButton);
        buttons.Children.Add(cancel);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4) };
        UseDesignerTextColor(message);
        AutomationProperties.SetAutomationId(message, "RptStudioScriptStatus");
        DockPanel.SetDock(message, Dock.Bottom);
        form.Children.Add(message);
        var source = new TextBox { AcceptsReturn = true, AcceptsTab = false, FontFamily = new FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(7), MaxLength = 65534, MinHeight = 64 };
        var caption = new Label { Content = "_Formula", Target = source };
        UseDesignerTextColor(caption);
        fields.Children.Add(caption);
        AutomationProperties.SetAutomationId(source, "RptStudioScriptText");
        AutomationProperties.SetLabeledBy(source, caption);
        form.Children.Add(source);
        TemplateScriptInfo? selectedScript = null;
        bool loading = false, changed = false;
        void Dirty()
        {
            if (!loading) { changed = true; message.Text = ""; }
        }
        name.TextChanged += (_, _) => Dirty();
        source.TextChanged += (_, _) => Dirty();
        language.SelectionChanged += (_, _) => Dirty();
        result.SelectionChanged += (_, _) => Dirty();
        scripts.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            if (changed && MessageBox.Show(window, "Discard this formula draft?", "Formula Workshop",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                loading = true; scripts.SelectedItem = (object?)selectedScript ?? "New formula field"; loading = false;
                return;
            }
            loading = true;
            selectedScript = scripts.SelectedItem as TemplateScriptInfo;
            name.Text = selectedScript?.Name ?? "";
            name.IsReadOnly = selectedScript != null;
            language.SelectedItem = selectedScript?.Syntax ?? "Crystal";
            result.SelectedItem = selectedScript?.ResultType ?? "Auto";
            bool selection = selectedScript?.Kind.EndsWith("selection", StringComparison.Ordinal) == true;
            language.IsEnabled = !selection;
            result.IsEnabled = selectedScript == null || selectedScript.Kind == "Formula field";
            source.Text = selectedScript?.Text ?? "";
            changed = false; loading = false; message.Text = "";
        };
        async Task SubmitAsync(bool commit)
        {
            var request = new TemplateScript { Scope = scope, Ordinal = selectedScript?.Ordinal, Name = name.Text,
                Syntax = (string)language.SelectedItem, ResultType = (string)result.SelectedItem, Text = source.Text };
            fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = false;
            try
            {
                message.Text = await check(request);
                if (commit && apply(request)) { changed = false; window.DialogResult = true; }
            }
            catch (Exception ex) { message.Text = ex.Message; }
            finally { fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = true; }
        }
        checkButton.Click += (_, _) => _ = SubmitAsync(false);
        applyButton.Click += (_, _) => _ = SubmitAsync(true);
        window.Closing += (_, e) =>
        {
            if (!buttons.IsEnabled && window.DialogResult != true) { e.Cancel = true; return; }
            if (changed && MessageBox.Show(window, "Discard this formula draft?", "Formula Workshop",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) e.Cancel = true;
        };
        scripts.SelectedIndex = 0;
        window.ShowDialog();
        scriptsButton.Focus();

        static Button Button(string text, string id)
        {
            var button = new Button { Content = text, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(4, 0, 0, 0) };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }
        static void Labelled(Panel parent, string title, Control field, string id)
        {
            var column = new StackPanel { Margin = new Thickness(0, 0, 8, 4) };
            var label = new Label { Content = title, Target = field, Padding = new Thickness(0, 3, 0, 3) };
            UseDesignerTextColor(label);
            AutomationProperties.SetAutomationId(field, id);
            AutomationProperties.SetLabeledBy(field, label);
            column.Children.Add(label); column.Children.Add(field);
            parent.Children.Add(column);
        }
    }
}
