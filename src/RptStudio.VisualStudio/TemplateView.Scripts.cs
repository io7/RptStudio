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
    private readonly Button scriptsButton = new() { Content = "Formula Workshop", Margin = new Thickness(3) };

    private void OpenWorkshop(Func<TemplateScript, Task<string>> check, Func<TemplateScript, bool> apply,
        int? ordinal = null, bool fromOutline = false)
    {
        var report = current;
        var initial = ordinal.HasValue ? report.Scripts.FirstOrDefault(s => s.Ordinal == ordinal && s.Kind == "Formula field") : null;
        if (ordinal.HasValue && initial == null) return;
        var placement = selected?.FormatIndex;
        string scope = Selection.Scope;
        var form = new DockPanel { Margin = new Thickness(18, 12, 18, 12) };
        var fields = new StackPanel();
        DockPanel.SetDock(fields, Dock.Top);
        form.Children.Add(fields);
        var heading = new TextBlock { Text = "Formula Workshop", FontSize = 18,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
        UseDesignerTextColor(heading);
        fields.Children.Add(heading);
        var scripts = new ComboBox();
        Labelled(fields, "Script", scripts, "RptStudioScriptList");
        if (report.CanCreateScript) { scripts.Items.Add("New formula field"); scripts.Items.Add("New custom function"); }
        foreach (var item in report.Scripts) scripts.Items.Add(item);
        var name = new TextBox { MaxLength = 127 };
        Labelled(fields, "Name", name, "RptStudioScriptName");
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
        var checkButton = Button("Check formula", "RptStudioScriptCheck");
        var applyButton = Button("Apply to report", "RptStudioScriptApply");
        var cancel = Button("Close", "RptStudioScriptClose");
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
        var components = AddFormulaComponents(fields, source, report);
        var caption = new Label { Content = "_Formula", Target = source };
        UseDesignerTextColor(caption);
        fields.Children.Add(caption);
        AutomationProperties.SetAutomationId(source, "RptStudioScriptText");
        AutomationProperties.SetLabeledBy(source, caption);
        form.Children.Add(source);
        TemplateScriptInfo? selectedScript = null;
        object? previousChoice = null;
        bool loading = false, changed = false;
        bool DiscardDraft() => !changed || MessageBox.Show("Discard this formula draft?", "Formula Workshop",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        void CloseWorkshop()
        {
            Content = designSurface;
            if (initial != null && Selection.Scope == scope && placement.HasValue)
            {
                var obj = visuals.Keys.FirstOrDefault(o => o.FormatIndex == placement && o.FormulaOrdinal == ordinal);
                if (obj != null)
                {
                    var entry = visuals[obj];
                    entry.Node.IsSelected = true;
                    if (fromOutline) entry.Node.Focus();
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
        async Task SubmitAsync(bool commit)
        {
            var request = new TemplateScript { Scope = scope, Ordinal = selectedScript?.Ordinal, Name = name.Text,
                Kind = Equals(scripts.SelectedItem, "New custom function") ? "Custom function" : selectedScript?.Kind ?? "Formula field",
                DefaultValuesForNulls = nullColumn.Visibility == Visibility.Visible ? (bool?)(nulls.SelectedIndex == 1) : null,
                Syntax = (string)language.SelectedItem, ResultType = (string)result.SelectedItem, Text = source.Text };
            fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = false;
            try
            {
                message.Text = await check(request);
                if (commit && apply(request)) CloseWorkshop();
            }
            catch (Exception ex) { message.Text = ex.Message; }
            finally { fields.IsEnabled = source.IsEnabled = buttons.IsEnabled = true; }
        }
        checkButton.Click += (_, _) => _ = SubmitAsync(false);
        applyButton.Click += (_, _) => _ = SubmitAsync(true);
        cancel.Click += (_, _) => { if (DiscardDraft()) CloseWorkshop(); };
        form.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && buttons.IsEnabled && !scripts.IsDropDownOpen && !language.IsDropDownOpen && !result.IsDropDownOpen && !nulls.IsDropDownOpen)
            {
                e.Handled = true;
                if (DiscardDraft()) CloseWorkshop();
            }
        };
        if (initial == null) scripts.SelectedIndex = 0;
        else scripts.SelectedItem = initial;
        Content = form;
        if (initial == null) scripts.Focus();
        else source.Focus();

        static Button Button(string text, string id)
        {
            var button = new Button { Content = text, Padding = new Thickness(9, 4, 9, 4), Margin = new Thickness(4, 0, 0, 0) };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }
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
