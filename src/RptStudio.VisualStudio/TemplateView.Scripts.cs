using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace RptStudio.VisualStudio;

internal sealed partial class TemplateView
{
    private static readonly string[] NullTreatments = { "Exceptions for Nulls", "Default Values for Nulls" };
    private Window? workshopWindow;
    private readonly Button scriptsButton = new() { Content = "Formula Workshop", Margin = new Thickness(3) };

    private async Task OpenWorkshopAsync(Func<TemplateScript, Task<string>> check, Func<TemplateScript, bool> apply,
        int? ordinal = null, bool fromOutline = false)
    {
        if (workshopWindow != null) { workshopWindow.Activate(); return; }
        var report = current;
        var revision = RootLayout.Revision;
        var initial = ordinal.HasValue ? report.Scripts.FirstOrDefault(s => s.Ordinal == ordinal && s.Kind == "Formula field") : null;
        if (ordinal.HasValue && initial == null) return;
        var placement = selected?.FormatIndex;
        string scope = Selection.Scope;
        var dialog = FormatWindow(Window.GetWindow(this) ?? Application.Current.MainWindow, "Formula Workshop", "RptStudioWorkshopDialog", 830, 585);
        dialog.MinWidth = Math.Min(520, dialog.Width);
        dialog.MinHeight = Math.Min(410, dialog.Height);
        var form = new DockPanel { Margin = new Thickness(18, 12, 18, 12) };
        var fields = new StackPanel();
        DockPanel.SetDock(fields, Dock.Top);
        form.Children.Add(fields);
        var identity = new Grid();
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        fields.Children.Add(identity);
        var scripts = new ComboBox();
        Labelled(identity, "Script", scripts, "RptStudioScriptList");
        var name = new TextBox { MaxLength = 127 };
        Grid.SetColumn(Labelled(identity, "Name", name, "RptStudioScriptName"), 1);
        var settings = new WrapPanel();
        fields.Children.Add(settings);
        var language = new ComboBox { MinWidth = 120, ItemsSource = new[] { "Crystal", "Basic" } };
        var result = new ComboBox { MinWidth = 145, ItemsSource = new[] { "Auto", "Number", "Currency", "Boolean", "Date", "Time", "DateTime", "String" } };
        Labelled(settings, "Syntax", language, "RptStudioScriptSyntax");
        Labelled(settings, "Result type", result, "RptStudioScriptType");
        var nulls = new ComboBox { MinWidth = 165, ItemsSource = NullTreatments };
        var nullColumn = Labelled(settings, "Null treatment", nulls, "RptStudioScriptNulls");
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        form.Children.Add(buttons);
        var checkButton = DialogButton("Check formula", "RptStudioScriptCheck");
        var save = DialogButton("Save", "RptStudioScriptSave");
        var applyButton = DialogButton("Save and close", "RptStudioScriptApply");
        var cancel = DialogButton("Close", "RptStudioScriptClose");
        buttons.Children.Add(checkButton);
        buttons.Children.Add(save);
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
        var components = AddFormulaComponents(fields, source, () => report);
        var caption = new Label { Content = "_Formula", Target = source };
        UseDesignerTextColor(caption);
        fields.Children.Add(caption);
        AutomationProperties.SetAutomationId(source, "RptStudioScriptText");
        AutomationProperties.SetLabeledBy(source, caption);
        form.Children.Add(source);
        TemplateScriptInfo? selectedScript = null;
        object? previousChoice = null;
        bool loading = false, changed = false, submitting = false;
        bool DiscardDraft() => !changed || MessageBox.Show(dialog, "Discard this formula draft?", "Formula Workshop",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        void RestoreFocus()
        {
            if (initial != null && Selection.Scope == scope && placement.HasValue)
            {
                var obj = visuals.Keys.FirstOrDefault(o => o.FormatIndex == placement && o.FormulaOrdinal == ordinal);
                if (obj != null)
                {
                    var entry = visuals[obj];
                    entry.Node.IsSelected = true;
                    if (fromOutline) FocusAfterDialog(entry.Node);
                    else paper.Focus();
                    return;
                }
            }
            scriptsButton.Focus();
        }
        void Dirty()
        {
            if (!loading) { changed = true; message.Text = ""; }
        }
        void PopulateScripts(TemplateScriptInfo? target)
        {
            loading = true;
            scripts.Items.Clear();
            if (report.CanCreateScript) { scripts.Items.Add("New formula field"); scripts.Items.Add("New custom function"); }
            foreach (var item in report.Scripts) scripts.Items.Add(item);
            loading = false;
            if (target == null) scripts.SelectedIndex = 0;
            else scripts.SelectedItem = target;
        }
        name.TextChanged += (_, _) => Dirty();
        source.TextChanged += (_, _) => Dirty();
        void RefreshComponents() => components(language.SelectedItem as string ?? "Crystal",
            selectedScript?.Kind ?? (Equals(scripts.SelectedItem, "New custom function") ? "Custom function" : "Formula field"), name.Text);
        language.SelectionChanged += (_, _) => { Dirty(); if (!loading) RefreshComponents(); };
        result.SelectionChanged += (_, _) => Dirty();
        nulls.SelectionChanged += (_, _) => Dirty();
        scripts.SelectionChanged += (_, _) =>
        {
            if (loading) return;
            if (!DiscardDraft())
            {
                loading = true; scripts.SelectedItem = previousChoice; loading = false;
                return;
            }
            loading = true;
            previousChoice = scripts.SelectedItem;
            selectedScript = scripts.SelectedItem as TemplateScriptInfo;
            dialog.Title = selectedScript == null ? "Formula Workshop"
                : selectedScript.Kind == "Formula field" ? "Formula Workshop — Formula Editor — " + selectedScript.Name
                : "Formula Workshop — " + selectedScript.Name;
            name.Text = selectedScript?.Name ?? "";
            name.IsReadOnly = selectedScript != null;
            language.SelectedItem = selectedScript?.Syntax ?? "Crystal";
            result.SelectedItem = selectedScript?.ResultType ?? "Auto";
            bool selection = selectedScript?.Kind.EndsWith("selection", StringComparison.Ordinal) == true;
            language.IsEnabled = !selection;
            result.IsEnabled = !Equals(scripts.SelectedItem, "New custom function") && (selectedScript == null || selectedScript.Kind == "Formula field");
            nullColumn.Visibility = Equals(scripts.SelectedItem, "New formula field") || selectedScript?.DefaultValuesForNulls != null
                ? Visibility.Visible : Visibility.Collapsed;
            nulls.SelectedIndex = selectedScript?.DefaultValuesForNulls == true ? 1 : 0;
            source.Text = selectedScript?.Text ?? (Equals(scripts.SelectedItem, "New custom function") ? "Function (NumberVar value)\r\nvalue" : "");
            changed = false; loading = false; message.Text = ""; RefreshComponents();
        };
        async Task SubmitAsync(bool commit, bool close = false)
        {
            if (submitting) return;
            if (commit && selectedScript != null && !changed)
            {
                if (close) dialog.Close();
                return;
            }
            var request = new TemplateScript { Scope = scope, Ordinal = selectedScript?.Ordinal, Name = selectedScript?.Name ?? name.Text.Trim(),
                Kind = Equals(scripts.SelectedItem, "New custom function") ? "Custom function" : selectedScript?.Kind ?? "Formula field",
                DefaultValuesForNulls = nullColumn.Visibility == Visibility.Visible ? (bool?)(nulls.SelectedIndex == 1) : null,
                Syntax = (string)language.SelectedItem, ResultType = (string)result.SelectedItem, Text = source.Text };
            submitting = true;
            fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = false;
            bool saved = false;
            try
            {
                if (RootLayout.Revision != revision) throw new InvalidOperationException("The report changed. Reopen the Formula Workshop.");
                message.Text = await check(request);
                if (RootLayout.Revision != revision) throw new InvalidOperationException("The report changed. Reopen the Formula Workshop.");
                if (commit && apply(request))
                {
                    saved = true;
                    changed = false;
                    if (!close)
                    {
                        report = current;
                        revision = RootLayout.Revision;
                        var item = report.Scripts.FirstOrDefault(s => request.Ordinal.HasValue ? s.Ordinal == request.Ordinal
                            : s.Kind == request.Kind && string.Equals(s.Name, request.Name, StringComparison.OrdinalIgnoreCase));
                        PopulateScripts(item);
                        message.Text = "Saved “" + request.Name + "” to the report.";
                    }
                }
            }
            catch (Exception ex) { message.Text = ex.Message; }
            finally { submitting = false; fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = true; }
            if (saved && close) dialog.Close();
            else source.Focus();
        }
        checkButton.Click += (_, _) => _ = SubmitAsync(false);
        save.Click += (_, _) => _ = SubmitAsync(true);
        applyButton.Click += (_, _) => _ = SubmitAsync(true, close: true);
        cancel.Click += (_, _) => dialog.Close();
        dialog.Closing += (_, e) => { if (submitting || !DiscardDraft()) e.Cancel = true; };
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                _ = SubmitAsync(true);
            }
            else if (e.Key == Key.Escape && !scripts.IsDropDownOpen && !language.IsDropDownOpen && !result.IsDropDownOpen && !nulls.IsDropDownOpen)
            {
                e.Handled = true;
                dialog.Close();
            }
        };
        PopulateScripts(initial);
        dialog.Content = form;
        dialog.ContentRendered += (_, _) => { if (initial == null) scripts.Focus(); else source.Focus(); };
        workshopWindow = dialog;
        // Return to the invoking context menu or UI Automation callback before starting the modal loop.
        try
        {
            await Task.Yield();
            if (IsLoaded) dialog.ShowDialog();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { workshopWindow = null; if (IsLoaded) RestoreFocus(); }

        static FrameworkElement Labelled(Panel parent, string title, Control field, string id)
        {
            var column = new StackPanel { Margin = new Thickness(0, 0, 8, 4) };
            var label = new Label { Content = title, Target = field, Padding = new Thickness(0, 3, 0, 3) };
            UseDesignerTextColor(label);
            AutomationProperties.SetAutomationId(field, id);
            AutomationProperties.SetLabeledBy(field, label);
            column.Children.Add(label); column.Children.Add(field);
            parent.Children.Add(column);
            return column;
        }
    }
}
