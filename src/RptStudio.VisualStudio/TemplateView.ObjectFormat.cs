using System.Globalization;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;

namespace RptStudio.VisualStudio;

[DataContract]
internal sealed class TemplateFormatTarget
{
    [DataMember] public string Scope { get; set; } = "";
    [DataMember] public int Index { get; set; } = -1;
    [DataMember(EmitDefaultValue = false)] public int? TextElement { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? Section { get; set; }
    [DataMember(EmitDefaultValue = false)] public int? Placement { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Declaration { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Group { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool ChartExpert { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool CrossTabExpert { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool FormatDialog { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool IncludeSections { get; set; }
}
[DataContract]
internal sealed class TemplateNumberStylePreset
{
    [DataMember] public string Id { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public bool SystemDefaults { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Negative { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Thousands { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? DecimalPlaces { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Rounding { get; set; }
}
[DataContract]
internal class TemplatePropertySheet
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateProperty[] Properties { get; set; } = Array.Empty<TemplateProperty>();
    [DataMember] public TemplateSectionFormatPage[]? Sections { get; set; }
    [DataMember] public TemplateNumberStylePreset[]? NumberStyles { get; set; }
}
[DataContract]
internal sealed class TemplateSectionFormatPage : TemplatePropertySheet
{
    [DataMember] public int Section { get; set; }
    public override string ToString() => Name;
}
[DataContract]
internal sealed class TemplateProperty
{
    [DataMember] public string Key { get; set; } = "";
    [DataMember] public string Tab { get; set; } = "";
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string? Value { get; set; }
    [DataMember] public string Input { get; set; } = "";
    [DataMember] public decimal? UnscaledTwips { get; set; }
    [DataMember] public bool Mixed { get; set; }
    [DataMember] public TemplateFormatChoice[]? Choices { get; set; }
    [DataMember] public string? ResultType { get; set; }
    [DataMember] public string? Formula { get; set; }
    [DataMember] public string? Syntax { get; set; }
    [DataMember] public bool? DefaultValuesForNulls { get; set; }
}
[DataContract]
internal sealed class TemplateFormatChoice
{
    [DataMember] public string Label { get; set; } = "";
    [DataMember] public string Value { get; set; } = "";
    public override string ToString() => Label;
}
[DataContract]
internal sealed class TemplatePropertyEdit
{
    [DataMember] public string Key { get; set; } = "";
    [DataMember(EmitDefaultValue = false)] public string? Value { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Formula { get; set; }
    [DataMember(EmitDefaultValue = false)] public string? Syntax { get; set; }
    [DataMember(EmitDefaultValue = false)] public bool? DefaultValuesForNulls { get; set; }
}
[DataContract]
internal sealed class TemplateObjectFormat
{
    [DataMember(EmitDefaultValue = false)] public bool AllowDiagonalLines { get; set; }
    [DataMember] public TemplateFormatTarget Target { get; set; } = new();
    [DataMember] public TemplatePropertyEdit[] Properties { get; set; } = Array.Empty<TemplatePropertyEdit>();
    [DataMember(EmitDefaultValue = false)] public TemplateSectionPropertyChange[]? OtherSections { get; set; }
}
[DataContract]
internal sealed class TemplateSectionPropertyChange
{
    [DataMember] public int Section { get; set; }
    [DataMember] public TemplatePropertyEdit[] Properties { get; set; } = Array.Empty<TemplatePropertyEdit>();
}

internal sealed partial class TemplateView
{
    private readonly Func<TemplateFormatTarget, Task<TemplatePropertySheet>> inspectFormat;
    private readonly Func<TemplateObjectFormat, Task<string>> validateObjectFormat;
    private readonly Func<TemplateObjectFormat, bool> setObjectFormat;
    private readonly Button formatObjectButton = new()
    {
        Content = "Format object…",
        HorizontalAlignment = HorizontalAlignment.Left,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 0, 0, 8)
    };
    private bool openingFormat;

    internal static readonly Lazy<ResourceDictionary> FormatStyles = new(() =>
    {
        using var stream = typeof(TemplateView).Assembly.GetManifestResourceStream("RptStudio.FormatEditorTheme.xaml");
        return (ResourceDictionary)System.Windows.Markup.XamlReader.Load(stream);
    });

    private static Window FormatWindow(Window? owner, string title, string id, double width, double height)
    {
        var window = new Window
        {
            Title = title,
            Owner = owner,
            Width = Math.Min(width, SystemParameters.WorkArea.Width),
            Height = Math.Min(height, SystemParameters.WorkArea.Height),
            MinWidth = 300,
            MinHeight = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            UseLayoutRounding = true
        };
        AutomationProperties.SetAutomationId(window, id);
        ThemedDialogStyleLoader.SetUseDefaultThemedDialogStyles(window, true);
        window.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        UseDesignerTextColor(window);
        return window;
    }

    private static Button DialogButton(string text, string id, bool cancel = false)
    {
        var b = new Button { Content = text, Padding = new Thickness(10, 3, 10, 3), MinWidth = 58, Margin = new Thickness(6, 0, 0, 0), IsCancel = cancel };
        AutomationProperties.SetAutomationId(b, id);
        return b;
    }

    internal bool SelectionReadOnly => readOnly || showingPreview;
    internal TemplateFormatTarget? FormatTargetForSelection()
    {
        if (documents.Items.Count == 0 || Content is PrintPreviewView) return null;
        string scope = Selection.Scope;
        if (selected?.FormatIndex is int index) return new TemplateFormatTarget { Scope = scope, Index = index, TextElement = SelectedTextElement?.Index };
        if (current.LegacyArchive != null && tree.SelectedItem is TreeViewItem { Tag: string declaration })
            return new TemplateFormatTarget { Scope = scope, Declaration = declaration };
        if (selectedGroup != null) return new TemplateFormatTarget { Scope = scope, Group = selectedGroup.Id };
        for (int section = 0; section < current.Sections.Length; section++)
        {
            var band = current.Sections[section];
            if (selected == null && selectedSection == band)
                return new TemplateFormatTarget { Scope = scope, Section = section };
            if (selected == null) continue;
            int placement = Array.IndexOf(band.Objects, selected);
            if (placement >= 0) return new TemplateFormatTarget { Scope = scope, Section = section, Placement = placement };
        }
        return null;
    }

    private enum FormatAction { FormatObject, ChartExpert, CrossTabExpert }

    private async Task OpenObjectFormatAsync(FormatAction action = FormatAction.FormatObject)
    {
        if (openingFormat || (action == FormatAction.ChartExpert && selected?.HasChartExpert != true) ||
            (action == FormatAction.CrossTabExpert && selected?.CrossTab == null)) return;
        // The Format Editor reads the pending edits. Apply an open caption edit first.
        CommitTextEdit();
        var target = FormatTargetForSelection();
        if (target == null) return;
        openingFormat = true;
        var selectedObject = selected;
        var sectionAtOpen = selectedSection;
        var originalNode = tree.SelectedItem as TreeViewItem;
        var revision = RootLayout.Revision;
        try
        {
            target.IncludeSections = target.Section.HasValue && !target.Placement.HasValue;
            target.ChartExpert = action == FormatAction.ChartExpert;
            target.CrossTabExpert = action == FormatAction.CrossTabExpert;
            target.FormatDialog = !target.ChartExpert && !target.CrossTabExpert;
            var model = await inspectFormat(target);
            target.FormatDialog = false;
            if (RootLayout.Revision != revision || selectedObject != selected || sectionAtOpen != selectedSection || target.TextElement != SelectedTextElement?.Index ||
                target.Scope != Selection.Scope || target.Group != selectedGroup?.Id || (target.Declaration != null && originalNode != tree.SelectedItem)) return;
            var sections = model.Sections;
            bool viewOnly = readOnly || showingPreview || (sections == null ? model.Properties.AsEnumerable() :
                sections.SelectMany(s => s.Properties)).All(p => p.Input == "readonly");
            string title = sections != null ? "Section Expert" : target.TextElement.HasValue ? "Text Format — " + model.Name : action switch {
                FormatAction.ChartExpert => "Chart Expert — " + model.Name,
                FormatAction.CrossTabExpert => "Cross-Tab Expert — " + model.Name,
                _ => "Format Editor"
            };
            bool fullFormatEditor = sections == null && action == FormatAction.FormatObject && !target.TextElement.HasValue &&
                target.Index >= 0 && target.Section == null && target.Placement == null && target.Declaration == null && target.Group == null;
            var dialog = FormatWindow(Window.GetWindow(this), title, "RptStudioFormatEditor", sections == null ? 580 : 785,
                fullFormatEditor && model.NumberStyles is { Length: > 0 } ? 520 : 465);
            var shell = new DockPanel { Margin = new Thickness(14) };
            var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var ok = DialogButton(viewOnly ? "Close" : "OK", "RptStudioFormatOK");
            ok.IsDefault = true;
            buttons.Children.Add(ok);
            if (!viewOnly) buttons.Children.Add(DialogButton("Cancel", "RptStudioFormatCancel", true));
            else ok.IsCancel = true;
            DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            UseDesignerTextColor(status); footer.Children.Add(status);
            DockPanel.SetDock(footer, Dock.Bottom); shell.Children.Add(footer);
            var drafts = new Dictionary<int, Dictionary<string, TemplatePropertyEdit>>();
            var pages = new Dictionary<int, TabControl>();
            var beforeApply = new List<Func<Action?>>();
            var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            int initial = target.Section ?? -1;
            void SelectPage(int index, TemplatePropertySheet sheet)
            {
                var active = (string?)((content.Content as TabControl)?.SelectedItem as TabItem)?.Header;
                if (!pages.TryGetValue(index, out var tabs))
                {
                    var pageTarget = sections == null ? target : new TemplateFormatTarget { Scope = target.Scope, Section = index };
                    drafts[index] = new Dictionary<string, TemplatePropertyEdit>();
                    pages[index] = tabs = CreateFormatTabs(sheet, pageTarget, drafts[index], viewOnly, dialog, status, fullFormatEditor, beforeApply);
                }
                content.Content = tabs;
                string? defaultTab = fullFormatEditor && sheet.NumberStyles is { Length: > 0 } &&
                    tabs.Items.Cast<TabItem>().Any(t => Equals(t.Header, "Number")) ? "Number" : null;
                tabs.SelectedItem = tabs.Items.Cast<TabItem>().FirstOrDefault(t => Equals(t.Header, active ?? defaultTab))
                    ?? tabs.Items.Cast<TabItem>().FirstOrDefault();
                status.Text = "";
            }
            if (sections != null)
            {
                var list = new ListBox { ItemsSource = sections, DisplayMemberPath = "Name", Margin = new Thickness(0, 0, 10, 0),
                    MinWidth = 105, MaxWidth = 185, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                list.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
                list.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
                UseDesignerTextColor(list);
                AutomationProperties.SetName(list, "Sections");
                AutomationProperties.SetAutomationId(list, "RptStudioSectionList");
                list.SelectionChanged += (_, _) =>
                {
                    if (list.SelectedItem is TemplateSectionFormatPage page) SelectPage(page.Section, page);
                };
                DockPanel.SetDock(list, Dock.Left); shell.Children.Add(list);
                list.SelectedItem = sections.Single(s => s.Section == initial);
            }
            else SelectPage(initial, model);
            shell.Children.Add(content); dialog.Content = shell;
            bool checking = false;
            bool confirming = false;
            dialog.Closing += (_, e) => { if (checking || confirming) e.Cancel = true; };
            async Task ApplyAsync()
            {
                if (checking || confirming) return;
                var rollbacks = new List<Action>();
                if (!viewOnly && beforeApply.Count > 0)
                {
                    confirming = true;
                    try
                    {
                        // Allow the invoking automation callback to return before showing an owned modal warning.
                        await Task.Yield();
                        foreach (var confirm in beforeApply)
                        {
                            var rollback = confirm();
                            if (rollback == null)
                            {
                                for (int i = rollbacks.Count - 1; i >= 0; i--) rollbacks[i]();
                                return;
                            }
                            rollbacks.Add(rollback);
                        }
                    }
                    finally { confirming = false; }
                }
                TemplatePropertyEdit[] Changes(int index) => drafts[index].Values.Where(d => d.Value != null || d.Formula != null).ToArray();
                var changes = Changes(initial);
                var others = drafts.Keys.Where(i => i != initial).Select(i => new TemplateSectionPropertyChange { Section = i, Properties = Changes(i) })
                    .Where(s => s.Properties.Length > 0).ToArray();
                if (changes.Length == 0 && others.Length == 0) { dialog.DialogResult = true; return; }
                checking = true; shell.IsEnabled = false;
                try
                {
                    if (RootLayout.Revision != revision) throw new InvalidOperationException("The report changed. Reopen the Format Editor.");
                    var request = new TemplateObjectFormat { Target = target, Properties = changes, OtherSections = others.Length > 0 ? others : null };
                    await validateObjectFormat(request);
                    if (RootLayout.Revision != revision) throw new InvalidOperationException("The report changed. Reopen the Format Editor.");
                    if (setObjectFormat(request)) { checking = false; dialog.DialogResult = true; }
                    else for (int i = rollbacks.Count - 1; i >= 0; i--) rollbacks[i]();
                }
                catch (Exception ex)
                {
                    for (int i = rollbacks.Count - 1; i >= 0; i--) rollbacks[i]();
                    status.Text = ex.Message;
                }
                finally { checking = false; shell.IsEnabled = true; }
            }
            ok.Click += (_, _) => _ = ApplyAsync();
            dialog.ShowDialog();
            if (selected != null && visuals.TryGetValue(selected, out var visual)) visual.Node.Focus();
            else originalNode?.Focus();
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { openingFormat = false; }
    }

    private TabControl CreateFormatTabs(TemplatePropertySheet model, TemplateFormatTarget target,
        Dictionary<string, TemplatePropertyEdit> drafts, bool viewOnly, Window dialog, TextBlock status,
        bool fullFormatEditor = false, List<Func<Action?>>? beforeApply = null)
    {
        var tabs = new TabControl { Style = (Style)FormatStyles.Value["FormatTabs"] };
        tabs.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        tabs.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        UseDesignerTextColor(tabs);
        AutomationProperties.SetAutomationId(tabs, "RptStudioFormatTabs");
        var dimensions = new Dictionary<string, TextBox>();
        var calculations = new Dictionary<string, ComboBox>();
        static bool NeedsParameter(object? operation, bool rank) => rank
            ? operation is "NthLargest" or "NthSmallest" or "NthMostFrequent" : operation is "Percentile";
        CheckBox? canGrow = null;
        TextBox? maxLines = null;
        ComboBox? linkType = null;
        Grid? linkTarget = null;
        foreach (var group in model.Properties.GroupBy(p => p.Tab))
        {
            var page = new StackPanel { Margin = new Thickness(12, 8, 12, 12) };
            var tab = new TabItem { Header = group.Key, Style = (Style)FormatStyles.Value["FormatTab"], Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            tab.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
            UseDesignerTextColor(tab);
            AutomationProperties.SetAutomationId(tab, "RptStudioFormatTab" + group.Key);
            tabs.Items.Add(tab);
            var items = group.ToArray();
            if (fullFormatEditor && group.Key == "Number" && model.NumberStyles is { Length: > 0 } presets && items.Any(p => p.Key != "SystemDefaults"))
            {
                AddNumberStyleTab(page, items, presets, target, drafts, viewOnly, dialog, status, beforeApply);
                continue;
            }
            foreach (var p in items)
            {
                bool rank = p.Key.StartsWith("SummaryRank", StringComparison.Ordinal);
                bool parameterRow = rank || p.Key.StartsWith("SummaryPercentile", StringComparison.Ordinal);
                string operationKey = parameterRow
                    ? "SummaryOperation" + p.Key.Substring(rank ? "SummaryRank".Length : "SummaryPercentile".Length) : "";
                if (viewOnly && parameterRow && !NeedsParameter(items.First(v => v.Key == operationKey).Value, rank)) continue;
                var draft = new TemplatePropertyEdit { Key = p.Key };
                drafts.Add(p.Key, draft);
                var input = AddFormatPropertyRow(page, p, draft, target, viewOnly, dialog, status, dimensions,
                    flag => canGrow = flag, field => maxLines = field, choice => linkType = choice, row => linkTarget = row);
                if (input is ComboBox choice && p.Key.StartsWith("SummaryOperation", StringComparison.Ordinal))
                    calculations.Add(p.Key, choice);
                if (parameterRow && input is TextBox parameter && parameter.Parent is Grid row)
                {
                    var operation = calculations[operationKey];
                    void ShowParameter()
                    {
                        bool visible = NeedsParameter(operation.SelectedValue, rank);
                        row.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                        if (!visible) parameter.Text = p.Value ?? "";
                    }
                    operation.SelectionChanged += (_, _) => ShowParameter();
                    ShowParameter();
                }
            }
        }
        if (linkType != null && linkTarget != null)
        {
            void UpdateTarget()
            {
                bool automatic = linkType.SelectedValue is "4" or "5" or "6";
                linkTarget.IsEnabled = !automatic;
            }
            linkType.SelectionChanged += (_, _) => UpdateTarget();
            UpdateTarget();
        }
        if (canGrow != null && maxLines != null)
            maxLines.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(CheckBox.IsChecked)) { Source = canGrow });
        LinkPictureDimensions(model, dimensions, drafts);
        return tabs;
    }

    private Control? AddFormatPropertyRow(Panel page, TemplateProperty p, TemplatePropertyEdit draft, TemplateFormatTarget target,
        bool viewOnly, Window owner, TextBlock status,
        Dictionary<string, TextBox>? dimensions = null,
        Action<CheckBox>? onCanGrow = null, Action<TextBox>? onMaxLines = null,
        Action<ComboBox>? onLinkType = null, Action<Grid>? onLinkTarget = null, Action? onChange = null)
    {
        var row = new Grid { MinHeight = 32, Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
        var label = new Label { Content = p.Label, Padding = new Thickness(0, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
        if (target.CrossTabExpert && p.Key.StartsWith("SummaryOperation", StringComparison.Ordinal))
            label.Content = new TextBlock { Text = p.Label, TextWrapping = TextWrapping.Wrap };
        UseDesignerTextColor(label); row.Children.Add(label);
        string? currentValue = draft.Value ?? p.Value;
        bool isMixed = p.Mixed && draft.Value == null;
        Control? input = null;
        void ShowMixed()
        {
            if (!p.Mixed || input == null) return;
            bool mixed = draft.Value == null;
            if (p.Choices == null && p.Input != "boolean") label.Content = mixed ? p.Label + " (multiple values)" : p.Label;
            AutomationProperties.SetItemStatus(input, mixed ? "Multiple values" : "");
        }
        void Update(string? value)
        {
            draft.Value = value == p.Value || p.Mixed && value == "" ? null : value;
            ShowMixed();
            status.Text = "";
            onChange?.Invoke();
        }
        if (viewOnly || p.Input == "readonly")
        {
            string? value = p.Choices?.FirstOrDefault(c => c.Value == currentValue)?.Label ??
                (p.Input == "boolean" && currentValue != null ? (currentValue == "true" ? "Yes" : "No") : currentValue);
            string text = string.Join("\n", new[] { isMixed ? "Multiple values" : value, draft.Formula ?? p.Formula }.Where(v => !string.IsNullOrEmpty(v)));
            var fact = new TextBox { Text = text.Length == 0 ? "—" : text, IsReadOnly = true,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap };
            UseDesignerTextColor(fact);
            label.Target = fact; AutomationProperties.SetName(fact, p.Label);
            AutomationProperties.SetAutomationId(fact, "RptStudioFormatValue_" + p.Key);
            Grid.SetColumn(fact, 1); Grid.SetColumnSpan(fact, 2); row.Children.Add(fact); page.Children.Add(row);
            return null;
        }
        if ((p.Value != null || p.Mixed) && p.Choices != null)
        {
            var values = p.Choices.ToList();
            if (p.Mixed) values.Insert(0, new TemplateFormatChoice { Value = "", Label = "Multiple values" });
            else if (currentValue != null && !values.Any(v => v.Value == currentValue)) values.Add(new TemplateFormatChoice { Value = currentValue, Label = "Stored value " + currentValue });
            var choice = new ComboBox { ItemsSource = values, DisplayMemberPath = "Label", SelectedValuePath = "Value", SelectedValue = isMixed ? "" : currentValue ?? "" };
            choice.SelectionChanged += (_, _) => Update(choice.SelectedValue as string); input = choice;
            if (p.Key == "HyperlinkType") onLinkType?.Invoke(choice);
        }
        else if (p.Input == "boolean" && (p.Value != null || p.Mixed))
        {
            var flag = new CheckBox { IsThreeState = p.Mixed, IsChecked = isMixed ? null : currentValue == "true", VerticalAlignment = VerticalAlignment.Center };
            flag.Checked += (_, _) => Update("true");
            flag.Unchecked += (_, _) => Update("false");
            flag.Indeterminate += (_, _) => Update(null);
            input = flag;
            if (p.Key == "CanGrow") onCanGrow?.Invoke(flag);
        }
        else if (p.Input == "font" && (p.Value != null || p.Mixed))
        {
            var face = new ComboBox
            {
                IsEditable = true,
                Text = isMixed ? "" : currentValue ?? "",
                ItemsSource = InstalledFonts.Keys.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray()
            };
            face.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Update(face.Text)));
            input = face;
        }
        else if (p.Value != null || p.Mixed)
        {
            var field = new TextBox { Text = isMixed ? "" : currentValue ?? "", MaxLength = 4096, ToolTip = p.Input is "fill" or "color" ? "#RRGGBB" : null };
            if (p.Key == "Caption" && p.Tab == "Text")
            {
                field.AcceptsReturn = true;
                field.TextWrapping = TextWrapping.Wrap;
                field.MinHeight = 64;
                field.MaxLength = 2048;
            }
            field.TextChanged += (_, _) => Update(field.Text); input = field;
            if (dimensions != null && p.Key is "Width" or "Height" or "ScaleWidth" or "ScaleHeight") dimensions[p.Key] = field;
            if (p.Key == "MaxLines") onMaxLines?.Invoke(field);
        }
        if (input != null)
        {
            ShowMixed();
            input.VerticalAlignment = VerticalAlignment.Center; label.Target = input;
            AutomationProperties.SetName(input, p.Label); AutomationProperties.SetAutomationId(input, "RptStudioFormatValue_" + p.Key);
            Grid.SetColumn(input, 1); row.Children.Add(input);
        }
        Button? formulaButton = null;
        if (p.ResultType != null)
        {
            var b = new Button
            {
                Content = "x+2",
                MinWidth = 36,
                FontStyle = FontStyles.Italic,
                Padding = new Thickness(2),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            AutomationProperties.SetAutomationId(b, "RptStudioFormatCondition_" + p.Key);
            void Mark()
            {
                bool has = !string.IsNullOrWhiteSpace(draft.Formula ?? p.Formula);
                b.FontWeight = has ? FontWeights.Bold : FontWeights.Normal;
                b.ToolTip = (has ? "Edit " : "Add ") + p.Label + " formula"; AutomationProperties.SetName(b, (string)b.ToolTip);
                AutomationProperties.SetItemStatus(b, has ? "Formula set" : "");
            }
            bool openingFormula = false;
            async Task OpenChildAsync()
            {
                if (openingFormula) return;
                openingFormula = true;
                // Allow the invoking menu or automation callback to return before showing the owned dialog.
                await Task.Yield();
                try
                {
                    OpenFormatFormula(owner, target, p, draft);
                    Mark();
                    onChange?.Invoke();
                    b.Focus();
                }
                catch (Exception ex) { status.Text = ex.Message; }
                finally { openingFormula = false; }
            }
            b.Click += (_, _) => _ = OpenChildAsync();
            Mark(); Grid.SetColumn(b, 2); row.Children.Add(b);
            formulaButton = b;
        }
        if (p.Key == "Hyperlink") onLinkTarget?.Invoke(row);
        page.Children.Add(row);
        return input ?? formulaButton;
    }

    private const string NumberSystemStyleId = "system";
    private const string NumberCustomStyleId = "custom";
    private const string NumberCustomStyleLabel = "Custom Style";
    private const string NumberFormulaWarningTitle = "Warning!";
    private const string NumberFormulaWarningMessage = "A new format without formulas was selected.  This will delete your previous formulas.";

    private void AddNumberStyleTab(Panel page, TemplateProperty[] properties, TemplateNumberStylePreset[] presets,
        TemplateFormatTarget target, Dictionary<string, TemplatePropertyEdit> drafts, bool viewOnly, Window dialog,
        TextBlock status, List<Func<Action?>>? beforeApply)
    {
        foreach (var p in properties) drafts.Add(p.Key, new TemplatePropertyEdit { Key = p.Key });
        var byKey = properties.ToDictionary(p => p.Key);
        byKey.TryGetValue("SystemDefaults", out var systemDefaults);
        var customProperties = properties.Where(p => p.Key != "SystemDefaults").ToArray();
        var presetById = presets.ToDictionary(p => p.Id);
        string[] ActiveFormulaLabels() => customProperties
            .Where(p => p.ResultType != null && !string.IsNullOrWhiteSpace(drafts[p.Key].Formula ?? p.Formula))
            .Select(p => p.Label).ToArray();
        bool HasActiveFormula() => ActiveFormulaLabels().Length > 0;
        void StageValue(string key, string? value)
        {
            if (!byKey.TryGetValue(key, out var prop) || prop.Input == "readonly") return;
            drafts[key].Value = value == null || (!prop.Mixed && value == prop.Value) ? null : value;
        }
        string currentStyle = ClassifyNumberStyle(presets, systemDefaults, customProperties, drafts);
        bool initialMixed = currentStyle == "";
        bool hasCustomOption = currentStyle == NumberCustomStyleId;
        var customSnapshot = new Dictionary<string, string?>();
        void CaptureCustomSnapshot()
        {
            customSnapshot.Clear();
            foreach (var p in properties) customSnapshot[p.Key] = drafts[p.Key].Value;
        }
        if (hasCustomOption) CaptureCustomSnapshot();

        var styleLabel = new Label { Content = "Style", Padding = new Thickness(0, 2, 8, 4) };
        UseDesignerTextColor(styleLabel);
        page.Children.Add(styleLabel);

        var styleList = new ListBox
        {
            DisplayMemberPath = "Label",
            SelectedValuePath = "Value",
            Height = 206,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsEnabled = !viewOnly && (systemDefaults == null || systemDefaults.Input != "readonly") && customProperties.Any(p => p.Input != "readonly")
        };
        styleList.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        styleList.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        VirtualizingPanel.SetIsVirtualizing(styleList, false);
        UseDesignerTextColor(styleList);
        AutomationProperties.SetName(styleList, "Style");
        AutomationProperties.SetAutomationId(styleList, "RptStudioFormatNumberStyle");
        styleLabel.Target = styleList;
        page.Children.Add(styleList);

        var actionRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var customize = DialogButton("Customize…", "RptStudioFormatNumberCustomize");
        customize.Margin = new Thickness(0);
        customize.MinWidth = 96;
        customize.HorizontalAlignment = HorizontalAlignment.Left;
        DockPanel.SetDock(customize, Dock.Left);
        actionRow.Children.Add(customize);
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        UseDesignerTextColor(summary);
        AutomationProperties.SetAutomationId(summary, "RptStudioFormatNumberSummary");
        actionRow.Children.Add(summary);
        page.Children.Add(actionRow);

        var sampleLabel = new Label { Content = "Sample:", Padding = new Thickness(0, 10, 8, 4) };
        UseDesignerTextColor(sampleLabel);
        page.Children.Add(sampleLabel);
        var sampleBox = new TextBox
        {
            IsReadOnly = true,
            TextAlignment = TextAlignment.Right,
            Padding = new Thickness(8, 6, 8, 6),
            MinHeight = 32,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        sampleBox.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        sampleBox.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        UseDesignerTextColor(sampleBox);
        sampleLabel.Target = sampleBox;
        AutomationProperties.SetName(sampleBox, "Sample");
        AutomationProperties.SetAutomationId(sampleBox, "RptStudioFormatNumberSample");
        page.Children.Add(sampleBox);

        bool syncingStyle = false;
        void RebuildModes(string selectedId)
        {
            var items = new List<TemplateFormatChoice>();
            if (initialMixed) items.Add(new TemplateFormatChoice { Value = "", Label = "Multiple values" });
            foreach (var preset in presets) items.Add(new TemplateFormatChoice { Value = preset.Id, Label = preset.Label });
            if (hasCustomOption) items.Add(new TemplateFormatChoice { Value = NumberCustomStyleId, Label = NumberCustomStyleLabel });
            syncingStyle = true;
            styleList.ItemsSource = items;
            styleList.SelectedValue = selectedId;
            syncingStyle = false;
        }
        void UpdatePreview()
        {
            bool useSystem = currentStyle == NumberSystemStyleId;
            sampleBox.Text = currentStyle == ""
                ? "Multiple values"
                : FormatNumberSample(useSystem, customProperties, drafts);
            summary.Text = FormatNumberSummary(currentStyle, presetById, ActiveFormulaLabels());
        }
        void ApplyStyleSelection(string chosen)
        {
            if (chosen == currentStyle) return;
            if (currentStyle == NumberCustomStyleId) CaptureCustomSnapshot();
            if (chosen == "")
            {
                foreach (var p in properties) drafts[p.Key].Value = null;
            }
            else if (chosen == NumberCustomStyleId)
            {
                foreach (var p in properties)
                    drafts[p.Key].Value = customSnapshot.TryGetValue(p.Key, out var saved) ? saved : null;
            }
            else if (presetById.TryGetValue(chosen, out var preset))
            {
                if (preset.SystemDefaults)
                {
                    StageValue("SystemDefaults", "true");
                    foreach (var p in customProperties) drafts[p.Key].Value = null;
                }
                else
                {
                    StageValue("SystemDefaults", "false");
                    StageValue("Negative", preset.Negative);
                    StageValue("Thousands", preset.Thousands);
                    StageValue("DecimalPlaces", preset.DecimalPlaces);
                    StageValue("Rounding", preset.Rounding);
                    StageValue("Zero", "false");
                    StageValue("LeadingZero", "true");
                    StageValue("ThousandsSymbol", ",");
                    StageValue("DecimalSymbol", ".");
                    StageValue("DisplayReverseSign", "false");
                    StageValue("ZeroValueString", "<Default Format>");
                }
            }
            currentStyle = chosen;
            status.Text = "";
            UpdatePreview();
        }
        styleList.SelectionChanged += (_, _) =>
        {
            if (syncingStyle) return;
            if (styleList.SelectedValue is string value) ApplyStyleSelection(value);
            else
            {
                syncingStyle = true;
                styleList.SelectedValue = currentStyle;
                syncingStyle = false;
            }
        };
        beforeApply?.Add(() =>
        {
            if (currentStyle == NumberCustomStyleId || currentStyle == "" || !HasActiveFormula())
                return () => { };
            if (!ConfirmFormulaDeletion(dialog)) return null;
            var savedFormulas = new List<(TemplatePropertyEdit Draft, string? Formula, string? Syntax, bool? Nulls)>();
            foreach (var p in customProperties)
            {
                if (p.ResultType == null) continue;
                var d = drafts[p.Key];
                if (string.IsNullOrWhiteSpace(d.Formula ?? p.Formula)) continue;
                savedFormulas.Add((d, d.Formula, d.Syntax, d.DefaultValuesForNulls));
                d.Formula = string.IsNullOrEmpty(p.Formula) ? null : "";
                d.Syntax = null;
                d.DefaultValuesForNulls = null;
            }
            return () =>
            {
                foreach (var item in savedFormulas)
                {
                    item.Draft.Formula = item.Formula;
                    item.Draft.Syntax = item.Syntax;
                    item.Draft.DefaultValuesForNulls = item.Nulls;
                }
            };
        });
        bool openingCustom = false;
        async Task OpenCustomAsync()
        {
            if (openingCustom) return;
            openingCustom = true;
            // Allow the invoking automation callback to return before showing the owned modal dialog.
            await Task.Yield();
            try
            {
                if (OpenNumberCustomStyle(dialog, target, customProperties, drafts, viewOnly, status) && !viewOnly)
                {
                    StageValue("SystemDefaults", "false");
                    string nextStyle = ClassifyNumberStyle(presets, systemDefaults, customProperties, drafts);
                    hasCustomOption = nextStyle == NumberCustomStyleId;
                    if (hasCustomOption) CaptureCustomSnapshot();
                    else customSnapshot.Clear();
                    currentStyle = nextStyle;
                    RebuildModes(currentStyle);
                    status.Text = "";
                    UpdatePreview();
                }
                customize.Focus();
            }
            catch (Exception ex) { status.Text = ex.Message; }
            finally { openingCustom = false; }
        }
        customize.Click += (_, _) => _ = OpenCustomAsync();
        RebuildModes(currentStyle);
        UpdatePreview();
    }

    private static bool ConfirmFormulaDeletion(Window owner)
    {
        var warning = FormatWindow(owner, NumberFormulaWarningTitle, "RptStudioFormatWarning", 420, 170);
        warning.MinHeight = 140;
        var shell = new DockPanel { Margin = new Thickness(14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = DialogButton("OK", "RptStudioFormatWarningOK");
        ok.IsDefault = true;
        var cancel = DialogButton("Cancel", "RptStudioFormatWarningCancel", true);
        actions.Children.Add(ok);
        actions.Children.Add(cancel);
        DockPanel.SetDock(actions, Dock.Bottom);
        shell.Children.Add(actions);
        var message = new TextBlock { Text = NumberFormulaWarningMessage, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(message);
        AutomationProperties.SetAutomationId(message, "RptStudioFormatWarningMessage");
        shell.Children.Add(message);
        warning.Content = shell;
        ok.Click += (_, _) => warning.DialogResult = true;
        warning.Loaded += (_, _) => Keyboard.Focus(ok);
        return warning.ShowDialog() == true;
    }

    private static string ClassifyNumberStyle(TemplateNumberStylePreset[] presets, TemplateProperty? systemDefaults,
        TemplateProperty[] customProperties, Dictionary<string, TemplatePropertyEdit> drafts)
    {
        if (customProperties.Any(p => p.ResultType != null && !string.IsNullOrWhiteSpace(drafts[p.Key].Formula ?? p.Formula)))
            return NumberCustomStyleId;
        string? Effective(TemplateProperty? p) => p == null ? null : drafts[p.Key].Value ?? (p.Mixed ? null : p.Value);
        if (systemDefaults != null)
        {
            string? sys = Effective(systemDefaults);
            if (sys == null) return "";
            if (sys == "true") return NumberSystemStyleId;
        }
        var byKey = customProperties.ToDictionary(p => p.Key);
        string? Read(string key, out bool mixed)
        {
            mixed = false;
            if (!byKey.TryGetValue(key, out var prop)) return null;
            string? val = Effective(prop);
            if (val == null && prop.Mixed) mixed = true;
            return val;
        }
        string? zero = Read("Zero", out bool m0);
        string? negative = Read("Negative", out bool m1);
        string? thousands = Read("Thousands", out bool m2);
        string? leadingZero = Read("LeadingZero", out bool m3);
        string? decimals = Read("DecimalPlaces", out bool m4);
        string? rounding = Read("Rounding", out bool m5);
        string? thousandsSymbol = Read("ThousandsSymbol", out bool m6);
        string? decimalSymbol = Read("DecimalSymbol", out bool m7);
        string? reverseSign = Read("DisplayReverseSign", out bool m8);
        string? zeroValueString = Read("ZeroValueString", out bool m9);
        if (m0 || m1 || m2 || m3 || m4 || m5 || m6 || m7 || m8 || m9) return "";
        if (zero is not (null or "false") || leadingZero is not (null or "true") ||
            thousandsSymbol is not (null or ",") || decimalSymbol is not (null or ".") ||
            reverseSign is not (null or "false") || zeroValueString is not (null or "<Default Format>"))
            return NumberCustomStyleId;
        foreach (var preset in presets)
        {
            if (preset.SystemDefaults) continue;
            if (preset.Negative == negative && preset.Thousands == thousands &&
                preset.DecimalPlaces == decimals && preset.Rounding == rounding)
                return preset.Id;
        }
        return NumberCustomStyleId;
    }

    private static string FormatNumberSummary(string currentStyle, Dictionary<string, TemplateNumberStylePreset> presetById, string[] activeFormulaLabels)
    {
        bool hasFormula = activeFormulaLabels.Length > 0;
        string formulaDesc = activeFormulaLabels.Length switch
        {
            0 => "",
            1 => activeFormulaLabels[0] + " formula",
            2 => activeFormulaLabels[0] + " and " + activeFormulaLabels[1] + " formulas",
            _ => string.Join(", ", activeFormulaLabels.Take(activeFormulaLabels.Length - 1)) + ", and " + activeFormulaLabels[activeFormulaLabels.Length - 1] + " formulas"
        };
        string verb = activeFormulaLabels.Length == 1 ? "is" : "are";
        if (currentStyle == "")
            return hasFormula ? $"Multiple number styles. {formulaDesc} {verb} set." : "Multiple number styles.";
        if (currentStyle == NumberCustomStyleId)
            return hasFormula ? $"{formulaDesc} {verb} set." : "Custom number style.";
        if (hasFormula)
            return $"{formulaDesc} will be removed on OK.";
        return currentStyle == NumberSystemStyleId ? "" : presetById.TryGetValue(currentStyle, out var preset) ? preset.Label : "";
    }

    private static string FormatNumberSample(bool useSystemDefaults, TemplateProperty[] customProperties,
        Dictionary<string, TemplatePropertyEdit> drafts)
    {
        var byKey = customProperties.ToDictionary(p => p.Key);
        string? Effective(string key, out bool mixed)
        {
            mixed = false;
            if (!byKey.TryGetValue(key, out var prop)) return null;
            string? val = drafts[prop.Key].Value ?? (prop.Mixed ? null : prop.Value);
            if (val == null && prop.Mixed) mixed = true;
            return val;
        }
        string? currencySymbolType = Effective("CurrencySymbolType", out bool m8);
        bool m9 = false, m10 = false;
        string? currencySymbol = currencySymbolType is "1" or "2" ? Effective("CurrencySymbol", out m9) : "";
        if (useSystemDefaults)
        {
            if (m8 || m9) return "Multiple values";
            return NumberFormatSample.Format(false, "1", true, true, 2, 9, ",", ".", currencySymbolType ?? "0", currencySymbol ?? "", "1");
        }
        string? currencyPosition = currencySymbolType is "1" or "2" ? Effective("CurrencyPosition", out m10) : "0";
        string? zero = Effective("Zero", out bool m0);
        string? negative = Effective("Negative", out bool m1);
        string? thousands = Effective("Thousands", out bool m2);
        string? leadingZero = Effective("LeadingZero", out bool m3);
        string? decStr = Effective("DecimalPlaces", out bool m4);
        string? rndStr = Effective("Rounding", out bool m5);
        string? thousandsSymbol = Effective("ThousandsSymbol", out bool m6);
        string? decimalSymbol = Effective("DecimalSymbol", out bool m7);
        string? reverseSign = Effective("DisplayReverseSign", out bool m11);
        string? zeroValueString = Effective("ZeroValueString", out bool m12);
        if (m0 || m1 || m2 || m3 || m4 || m5 || m6 || m7 || m8 || m9 || m10 || m11 || m12) return "Multiple values";
        int decimals = int.TryParse(decStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) ? d : 2;
        int rounding = int.TryParse(rndStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? r : 11 - decimals;
        return NumberFormatSample.Format(zero == "true", negative ?? "1", thousands != "false", leadingZero != "false",
            decimals, rounding, thousandsSymbol ?? ",", decimalSymbol ?? ".", currencySymbolType ?? "0", currencySymbol ?? "", currencyPosition ?? "0",
            reverseSign == "true", zeroValueString);
    }

    private bool OpenNumberCustomStyle(Window owner, TemplateFormatTarget target, TemplateProperty[] properties,
        Dictionary<string, TemplatePropertyEdit> outerDrafts, bool viewOnly, TextBlock outerStatus)
    {
        bool customReadOnly = viewOnly || properties.All(p => p.Input == "readonly");
        var workingDrafts = properties.ToDictionary(p => p.Key, p =>
        {
            var d = outerDrafts[p.Key];
            return new TemplatePropertyEdit
            {
                Key = d.Key,
                Value = d.Value,
                Formula = d.Formula,
                Syntax = d.Syntax,
                DefaultValuesForNulls = d.DefaultValuesForNulls
            };
        });
        var window = FormatWindow(owner, "Custom Style", "RptStudioNumberCustomStyle", 520, 500);
        var shell = new DockPanel { Margin = new Thickness(14) };
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var ok = DialogButton(customReadOnly ? "Close" : "OK", "RptStudioNumberCustomStyleOK");
        ok.IsDefault = true;
        buttons.Children.Add(ok);
        if (!customReadOnly) buttons.Children.Add(DialogButton("Cancel", "RptStudioNumberCustomStyleCancel", true));
        else ok.IsCancel = true;
        DockPanel.SetDock(buttons, Dock.Right); footer.Children.Add(buttons);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(status); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); shell.Children.Add(footer);

        var sampleBar = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var sampleLabel = new Label { Content = "Sample:", Padding = new Thickness(0, 2, 10, 2), VerticalAlignment = VerticalAlignment.Center };
        UseDesignerTextColor(sampleLabel);
        DockPanel.SetDock(sampleLabel, Dock.Left);
        sampleBar.Children.Add(sampleLabel);
        var sampleBox = new TextBox
        {
            IsReadOnly = true,
            TextAlignment = TextAlignment.Right,
            Padding = new Thickness(8, 5, 8, 5),
            MinHeight = 30,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        sampleBox.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        sampleBox.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        UseDesignerTextColor(sampleBox);
        sampleLabel.Target = sampleBox;
        AutomationProperties.SetName(sampleBox, "Sample");
        AutomationProperties.SetAutomationId(sampleBox, "RptStudioNumberCustomStyleSample");
        sampleBar.Children.Add(sampleBox);
        DockPanel.SetDock(sampleBar, Dock.Bottom);
        shell.Children.Add(sampleBar);

        void UpdateSample() => sampleBox.Text = FormatNumberSample(false, properties, workingDrafts);
        var page = new StackPanel { Margin = new Thickness(2, 0, 2, 4) };
        Control? firstFocus = null;
        foreach (var p in properties)
        {
            var focusable = AddFormatPropertyRow(page, p, workingDrafts[p.Key], target, customReadOnly, window, status, onChange: UpdateSample);
            firstFocus ??= focusable;
        }
        UpdateSample();
        shell.Children.Add(new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        window.Content = shell;
        ok.Click += (_, _) => { if (customReadOnly) window.Close(); else window.DialogResult = true; };
        window.Loaded += (_, _) => Keyboard.Focus(firstFocus ?? ok);
        bool accepted = window.ShowDialog() == true && !customReadOnly;
        if (!accepted) return false;
        bool changed = false;
        foreach (var p in properties)
        {
            var before = outerDrafts[p.Key];
            var edited = workingDrafts[p.Key];
            if (before.Value != edited.Value || before.Formula != edited.Formula ||
                before.Syntax != edited.Syntax || before.DefaultValuesForNulls != edited.DefaultValuesForNulls)
            {
                changed = true;
                break;
            }
        }
        if (!changed) return false;
        foreach (var p in properties)
        {
            var targetDraft = outerDrafts[p.Key];
            var edited = workingDrafts[p.Key];
            targetDraft.Value = edited.Value;
            targetDraft.Formula = edited.Formula;
            targetDraft.Syntax = edited.Syntax;
            targetDraft.DefaultValuesForNulls = edited.DefaultValuesForNulls;
        }
        outerStatus.Text = "";
        return true;
    }

    private static void LinkPictureDimensions(TemplatePropertySheet sheet, Dictionary<string, TextBox> fields,
        Dictionary<string, TemplatePropertyEdit> drafts)
    {
        foreach (var scale in sheet.Properties.Where(p => p.UnscaledTwips > 0 && p.Input == "percent"))
        {
            var size = sheet.Properties.Single(p => p.Key == scale.Key.Substring("Scale".Length));
            if (!fields.TryGetValue(scale.Key, out var scaleBox) || !fields.TryGetValue(size.Key, out var sizeBox)) continue;
            decimal natural = scale.UnscaledTwips!.Value;
            bool syncing = false;
            void Link(TemplateProperty from, TextBox source, TemplateProperty to, TextBox target, Func<decimal, decimal> convert)
            {
                source.TextChanged += (_, _) =>
                {
                    if (syncing) return;
                    syncing = true;
                    try
                    {
                        string value = source.Text;
                        target.Text = value == from.Value ? to.Value ?? "" :
                            decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
                            && n > 0 && n <= int.MaxValue ? convert(n).ToString("0.#", CultureInfo.InvariantCulture) : "";
                        drafts[to.Key].Value = null;
                    }
                    finally { syncing = false; }
                };
            }
            Link(scale, scaleBox, size, sizeBox, n => decimal.Round(n * natural / 100m, 0, MidpointRounding.AwayFromZero));
            Link(size, sizeBox, scale, scaleBox, n => decimal.Round(n * 100m / natural, 1, MidpointRounding.AwayFromZero));
        }
    }

    private void OpenFormatFormula(Window owner, TemplateFormatTarget target, TemplateProperty property, TemplatePropertyEdit draft)
    {
        var window = FormatWindow(owner, property.Label + " formula", "RptStudioPropertyFormula", 680, 490);
        var panel = new DockPanel { Margin = new Thickness(14) };
        var top = new StackPanel();
        var language = new ComboBox { ItemsSource = new[] { "Crystal", "Basic" }, SelectedItem = draft.Syntax ?? property.Syntax ?? "Crystal", MinWidth = 110 };
        var languages = new WrapPanel();
        AddPropertyField(languages, "Syntax", language);
        var nulls = new ComboBox { ItemsSource = NullTreatments, SelectedIndex = (draft.DefaultValuesForNulls ?? property.DefaultValuesForNulls) == true ? 1 : 0 };
        AutomationProperties.SetAutomationId(nulls, "RptStudioPropertyFormulaNulls");
        if (property.DefaultValuesForNulls.HasValue) AddPropertyField(languages, "Null treatment", nulls);
        bool? NullMode() => property.DefaultValuesForNulls.HasValue ? (bool?)(nulls.SelectedIndex == 1) : null;
        top.Children.Add(languages);
        top.Children.Add(new TextBlock
        {
            Text = property.Key == "Suppress" ? "Return True to hide this object." :
            property.Key == "Zero" ? "Return True to hide zero values, or False to display them." :
            property.Key == "Negative" ? "Return 0 (Unsigned), 1 (Leading minus), 2 (Trailing minus), or 3 (Parentheses), or use crNoNegativeSign, crLeadingMinus, crTrailingMinus, crBracketedNegatives." :
            property.Key == "Thousands" ? "Return True to show the thousands separator, or False to hide it." :
            property.Key == "LeadingZero" ? "Return True to show a leading zero before decimal values, or False to omit it." :
            property.Key == "ThousandsSymbol" ? "Return the thousands separator text, or DefaultAttribute." :
            property.Key == "DecimalSymbol" ? "Return the decimal separator text, or DefaultAttribute." :
            property.Key == "DecimalPlaces" ? "Return a whole number from 0 to 10." :
            property.Key == "Rounding" ? "Return a whole number from -6 to 10." :
            property.Key == "CurrencySymbolType" ? "Return 0 (No currency symbol), 1 (Fixed), or 2 (Floating), or use crNoCurrencySymbol, crFixedCurrencySymbol, crFloatingCurrencySymbol." :
            property.Key == "CurrencyPosition" ? "Return 0 ($-123), 1 (-$123), 2 (-123$ / (123)$), or 3 (-123$ / (123$)), or use crLeadingCurrencyOutsideNegative, crLeadingCurrencyInsideNegative, crTrailingCurrencyOutsideNegative, crTrailingCurrencyInsideNegative." :
            property.Key == "CurrencySymbol" ? "Return the currency symbol text, or DefaultAttribute." :
            property.Key == "OneCurrencySymbolPerPage" ? "Evaluated for each value: return True to leave the currency symbol off unless this is the field's first value on the page, False to show it, or DefaultAttribute." :
            property.Key == "DisplayReverseSign" ? "Return True to reverse the displayed sign, False to keep it, or DefaultAttribute." :
            property.Key == "BooleanOutput" ? "Return 0 (True / False), 1 (T / F), 2 (Yes / No), 3 (Y / N), or 4 (1 / 0), or use crTrueOrFalse, crTOrF, crYesOrNo, crYOrN, crOneOrZero." :
            property.Key == "DateOrder" ? "Return 0 (YMD), 1 (DMY), or 2 (MDY), or use crYearMonthDay, crDayMonthYear, crMonthDayYear." :
            property.Key == "Year" ? "Return 0 (Two digits), 1 (Four digits), or 2 (None), or use crShortYear, crLongYear, crNoYear." :
            property.Key == "Month" ? "Return 0 (Numeric), 1 (Leading zero), 2 (Short name), 3 (Full name), or 4 (None), or use crNumericMonth, crLeadingZeroMonth, crShortMonth, crLongMonth, crNoMonth." :
            property.Key == "Day" ? "Return 0 (Numeric), 1 (Leading zero), or 2 (None), or use crNumericDay, crLeadingZeroDay, crNoDay." :
            property.Key == "DayOfWeek" ? "Return 0 (Short name), 1 (Full name), or 2 (None), or use crShortDayOfWeek, crLongDayOfWeek, crNoDayOfWeek." :
            property.Key == "DateWindowsDefault" ? "Return 0 (Windows long), 1 (Windows short), or 2 (Custom), or use crWindowsLong, crWindowsShort, crCustom." :
            property.Key == "DayOfWeekPosition" ? "Return 0 (Leading) or 1 (Trailing), or use crLeadingDayOfWeek, crTrailingDayOfWeek." :
            property.Key == "TimeBase" ? "Return 0 (12 hour) or 1 (24 hour), or use crTwelveHour, crTwentyFourHour." :
            property.Key == "AmPmPosition" ? "Return 0 (Before) or 1 (After), or use crAMPMBefore, crAMPMAfter." :
            property.Key == "Hour" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroHour, crNumericHour, crNoHour." :
            property.Key == "Minute" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroMinute, crNumericMinute, crNoMinute." :
            property.Key == "Second" ? "Return 0 (Leading zero), 1 (Numeric), or 2 (None), or use crLeadingZeroSecond, crNumericSecond, crNoSecond." :
            property.Key == "DateTimeOrder" ? "Return 0 (Date then time), 1 (Time then date), 2 (Date only), or 3 (Time only), or use crDateThenTime, crTimeThenDate, crDateOnly, crTimeOnly." :
            property.Key == "DropShadow" ? "Return True to draw a drop shadow, False to omit it, or DefaultAttribute." :
            property.Key == "TightHorizontal" ? "Return True to tighten the border horizontally, False otherwise, or DefaultAttribute." :
            property.Key == "CloseAtPageBreak" ? "Return True to close the border on a page break, False otherwise, or DefaultAttribute." :
            property.Key == "DeltaX" ? "Return horizontal position adjustment in twips (1440 twips = 1 inch), or DefaultAttribute." :
            property.Key == "DeltaWidth" ? "Return width adjustment in twips (1440 twips = 1 inch), or DefaultAttribute." :
            property.Key == "KeepSectionTogether" ? "Return True to keep this section together on one page, or False." :
            property.Key == "SuppressBlankSection" ? "Return True to suppress this section when blank, or False." :
            property.Key == "ResetPageNumberAfter" ? "Return True to reset the page number after this section, or False." :
            property.Key == "PrintAtBottom" ? "Return True to print this section at the bottom of the page, or False." :
            property.Key == "Underlay" ? "Return True to underlay following sections, or False." :
            "Return " + property.ResultType + (property.Key == "FontSize" ? " in points." : "."),
            Margin = new Thickness(0, 3, 0, 8)
        });
        DockPanel.SetDock(top, Dock.Top); panel.Children.Add(top);
        var bottom = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap }; UseDesignerTextColor(message); bottom.Children.Add(message);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var check = DialogButton("Check", "RptStudioPropertyFormulaCheck");
        var ok = DialogButton("OK", "RptStudioPropertyFormulaOK");
        var remove = DialogButton("Remove formula", "RptStudioPropertyFormulaRemove");
        remove.Visibility = string.IsNullOrEmpty(draft.Formula ?? property.Formula) ? Visibility.Collapsed : Visibility.Visible;
        actions.Children.Add(remove); actions.Children.Add(check); actions.Children.Add(ok);
        actions.Children.Add(DialogButton("Cancel", "RptStudioPropertyFormulaCancel", true));
        bottom.Children.Add(actions); DockPanel.SetDock(bottom, Dock.Bottom); panel.Children.Add(bottom);
        var source = new TextBox
        {
            AcceptsReturn = true,
            Text = draft.Formula ?? property.Formula ?? "",
            MaxLength = 65534,
            FontFamily = new FontFamily("Consolas"),
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(source, property.Label + " formula"); AutomationProperties.SetAutomationId(source, "RptStudioPropertyFormulaText");
        AutomationProperties.SetAutomationId(language, "RptStudioPropertyFormulaSyntax");
        AutomationProperties.SetAutomationId(message, "RptStudioPropertyFormulaStatus");
        var components = AddFormulaComponents(top, source, () => current);
        void RefreshComponents() => components(language.SelectedItem as string ?? "Crystal", "Formatting", null);
        RefreshComponents();
        language.SelectionChanged += (_, _) => { RefreshComponents(); message.Text = ""; };
        source.TextChanged += (_, _) => message.Text = "";
        nulls.SelectionChanged += (_, _) => message.Text = "";
        panel.Children.Add(source); window.Content = panel;
        bool working = false;
        window.Closing += (_, e) => { if (working) e.Cancel = true; };
        void Finish(string text, string dialect)
        {
            bool same = text == (property.Formula ?? "") && (text == "" || dialect == (property.Syntax ?? "Crystal") &&
                NullMode() == property.DefaultValuesForNulls);
            draft.Formula = same ? null : text;
            draft.Syntax = same || text == "" ? null : dialect;
            draft.DefaultValuesForNulls = same || text == "" ? null : NullMode();
            working = false; window.DialogResult = true;
        }
        async Task SubmitAsync(bool save)
        {
            string text = source.Text, dialect = language.SelectedItem as string ?? "Crystal";
            working = true; panel.IsEnabled = false;
            try
            {
                if (!string.IsNullOrWhiteSpace(text)) message.Text = await validateObjectFormat(new TemplateObjectFormat
                {
                    Target = target,
                    Properties = new[] { new TemplatePropertyEdit { Key = property.Key, Formula = text, Syntax = dialect, DefaultValuesForNulls = NullMode() } }
                });
                else message.Text = "No formula.";
                if (save) Finish(text, dialect);
            }
            catch (Exception ex) { message.Text = ex.Message; }
            finally { working = false; panel.IsEnabled = true; }
        }
        check.Click += (_, _) => _ = SubmitAsync(false);
        ok.Click += (_, _) => _ = SubmitAsync(true);
        remove.Click += (_, _) => Finish("", language.SelectedItem as string ?? "Crystal");
        window.Loaded += (_, _) => Keyboard.Focus(source);
        window.ShowDialog();
    }
}
