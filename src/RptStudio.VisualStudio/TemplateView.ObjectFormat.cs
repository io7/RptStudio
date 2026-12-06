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
internal class TemplatePropertySheet
{
    [DataMember] public string Name { get; set; } = "";
    [DataMember] public TemplateProperty[] Properties { get; set; } = Array.Empty<TemplateProperty>();
    [DataMember] public TemplateSectionFormatPage[]? Sections { get; set; }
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
            var dialog = FormatWindow(Window.GetWindow(this), title, "RptStudioFormatEditor", sections == null ? 580 : 785, 465);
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
            var content = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            int initial = target.Section ?? -1;
            void SelectPage(int index, TemplatePropertySheet sheet)
            {
                var active = (string?)((content.Content as TabControl)?.SelectedItem as TabItem)?.Header;
                if (!pages.TryGetValue(index, out var tabs))
                {
                    var pageTarget = sections == null ? target : new TemplateFormatTarget { Scope = target.Scope, Section = index };
                    drafts[index] = new Dictionary<string, TemplatePropertyEdit>();
                    pages[index] = tabs = CreateFormatTabs(sheet, pageTarget, drafts[index], viewOnly, dialog, status);
                }
                content.Content = tabs;
                tabs.SelectedItem = tabs.Items.Cast<TabItem>().FirstOrDefault(t => Equals(t.Header, active)) ?? tabs.Items.Cast<TabItem>().FirstOrDefault();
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
            dialog.Closing += (_, e) => { if (checking) e.Cancel = true; };
            async Task ApplyAsync()
            {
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
                }
                catch (Exception ex) { status.Text = ex.Message; }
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
        Dictionary<string, TemplatePropertyEdit> drafts, bool viewOnly, Window dialog, TextBlock status)
    {
        var tabs = new TabControl { Style = (Style)FormatStyles.Value["FormatTabs"] };
        tabs.SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);
        tabs.SetResourceReference(BorderBrushProperty, EnvironmentColors.ToolWindowBorderBrushKey);
        UseDesignerTextColor(tabs);
        AutomationProperties.SetAutomationId(tabs, "RptStudioFormatTabs");
        var dimensions = new Dictionary<string, TextBox>();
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
            foreach (var p in group)
            {
                var draft = new TemplatePropertyEdit { Key = p.Key };
                drafts.Add(p.Key, draft);
                var row = new Grid { MinHeight = 32, Margin = new Thickness(0, 1, 0, 1) };
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
                var label = new Label { Content = p.Label, Padding = new Thickness(0, 2, 8, 2), VerticalAlignment = VerticalAlignment.Center };
                UseDesignerTextColor(label); row.Children.Add(label);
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
                }
                if (viewOnly || p.Input == "readonly")
                {
                    string? value = p.Choices?.FirstOrDefault(c => c.Value == p.Value)?.Label ??
                        (p.Input == "boolean" && p.Value != null ? (p.Value == "true" ? "Yes" : "No") : p.Value);
                    string text = string.Join("\n", new[] { p.Mixed ? "Multiple values" : value, p.Formula }.Where(v => !string.IsNullOrEmpty(v)));
                    var fact = new TextBox { Text = text.Length == 0 ? "—" : text, IsReadOnly = true,
                        Background = Brushes.Transparent, BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap };
                    UseDesignerTextColor(fact);
                    label.Target = fact; AutomationProperties.SetName(fact, p.Label);
                    AutomationProperties.SetAutomationId(fact, "RptStudioFormatValue_" + p.Key);
                    Grid.SetColumn(fact, 1); Grid.SetColumnSpan(fact, 2); row.Children.Add(fact); page.Children.Add(row);
                    continue;
                }
                if ((p.Value != null || p.Mixed) && p.Choices != null)
                {
                    var values = p.Choices.ToList();
                    if (p.Mixed) values.Insert(0, new TemplateFormatChoice { Value = "", Label = "Multiple values" });
                    else if (!values.Any(v => v.Value == p.Value)) values.Add(new TemplateFormatChoice { Value = p.Value!, Label = "Stored value " + p.Value });
                    var choice = new ComboBox { ItemsSource = values, DisplayMemberPath = "Label", SelectedValuePath = "Value", SelectedValue = p.Value ?? "" };
                    choice.SelectionChanged += (_, _) => Update(choice.SelectedValue as string); input = choice;
                    if (p.Key == "HyperlinkType") linkType = choice;
                }
                else if (p.Input == "boolean" && (p.Value != null || p.Mixed))
                {
                    var flag = new CheckBox { IsThreeState = p.Mixed, IsChecked = p.Mixed ? null : p.Value == "true", VerticalAlignment = VerticalAlignment.Center };
                    flag.Checked += (_, _) => Update("true");
                    flag.Unchecked += (_, _) => Update("false");
                    flag.Indeterminate += (_, _) => Update(null);
                    input = flag;
                    if (p.Key == "CanGrow") canGrow = flag;
                }
                else if (p.Input == "font" && (p.Value != null || p.Mixed))
                {
                    var face = new ComboBox
                    {
                        IsEditable = true,
                        Text = p.Value ?? "",
                        ItemsSource = InstalledFonts.Keys.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray()
                    };
                    face.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => Update(face.Text)));
                    input = face;
                }
                else if (p.Value != null || p.Mixed)
                {
                    var field = new TextBox { Text = p.Value ?? "", MaxLength = 4096, ToolTip = p.Input is "fill" or "color" ? "#RRGGBB" : null };
                    if (p.Key == "Caption" && p.Tab == "Text")
                    {
                        field.AcceptsReturn = true;
                        field.TextWrapping = TextWrapping.Wrap;
                        field.MinHeight = 64;
                        field.MaxLength = 2048;
                    }
                    field.TextChanged += (_, _) => Update(field.Text); input = field;
                    if (p.Key is "Width" or "Height" or "ScaleWidth" or "ScaleHeight") dimensions[p.Key] = field;
                    if (p.Key == "MaxLines") maxLines = field;
                }
                if (input != null)
                {
                    ShowMixed();
                    input.VerticalAlignment = VerticalAlignment.Center; label.Target = input;
                    AutomationProperties.SetName(input, p.Label); AutomationProperties.SetAutomationId(input, "RptStudioFormatValue_" + p.Key);
                    Grid.SetColumn(input, 1); row.Children.Add(input);
                }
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
                    }
                    async Task OpenChildAsync()
                    {
                        // Allow the invoking menu or automation callback to return before showing the owned dialog.
                        await Task.Yield();
                        try
                        {
                            OpenFormatFormula(dialog, target, p, draft);
                            Mark();
                        }
                        catch (Exception ex) { status.Text = ex.Message; }
                    }
                    b.Click += (_, _) => _ = OpenChildAsync();
                    Mark(); Grid.SetColumn(b, 2); row.Children.Add(b);
                }
                if (p.Key == "Hyperlink") linkTarget = row;
                page.Children.Add(row);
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
